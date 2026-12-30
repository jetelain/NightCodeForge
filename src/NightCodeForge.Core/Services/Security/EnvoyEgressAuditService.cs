using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Defensively parses Envoy JSON stdout access log lines, stores recent outbound connection
/// entries in a bounded thread-safe ring buffer, and dispatches blocked-connection alerts to
/// <see cref="IOperationsTelemetryService"/>.
/// </summary>
public sealed class EnvoyEgressAuditService : IEnvoyEgressAuditService
{
    private const string TimestampProperty = "timestamp";
    private const string ProtocolProperty = "protocol";
    private const string SniProperty = "sni";
    private const string DestinationProperty = "destination";
    private const string ActionProperty = "action";
    private const string EnvoyEmptyValueMarker = "-";
    private const string UnknownProtocol = "UNKNOWN";
    private const int MaxLogLineLength = 65_536;
    private const int MinPort = 1;
    private const int MaxPort = 65535;

    private readonly IOperationsTelemetryService _telemetryService;
    private readonly ILogger<EnvoyEgressAuditService> _logger;
    private readonly object _lock = new();
    private readonly List<EgressConnectionLogEntry> _entries = new();

    public event Action<EgressConnectionLogEntry>? OnEntryRecorded;
    public event Action<EgressBlockedEvent>? OnBlockedConnectionDetected;

    public EnvoyEgressAuditService(
        IOperationsTelemetryService telemetryService,
        ILogger<EnvoyEgressAuditService> logger)
    {
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public EgressConnectionLogEntry? ParseLogLine(
        string rawLine,
        int? workspaceId,
        int? taskId,
        string? sidecarContainerName)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return null;
        }

        if (rawLine.Length > MaxLogLineLength)
        {
            _logger.LogDebug(
                "Skipping oversized Envoy sidecar log line ({Length} chars > {MaxLength}) for sidecar '{SidecarContainerName}'.",
                rawLine.Length,
                MaxLogLineLength,
                sidecarContainerName);
            return null;
        }

        var trimmed = rawLine.Trim();
        if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}'))
        {
            _logger.LogDebug(
                "Skipping non-JSON Envoy sidecar log line for sidecar '{SidecarContainerName}'.",
                sidecarContainerName);
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                _logger.LogDebug(
                    "Skipping non-object JSON Envoy sidecar log line for sidecar '{SidecarContainerName}'.",
                    sidecarContainerName);
                return null;
            }

            var action = TryReadNormalizedString(root, ActionProperty);
            if (!IsSupportedAction(action))
            {
                _logger.LogDebug(
                    "Skipping Envoy JSON line without recognized egress action for sidecar '{SidecarContainerName}'.",
                    sidecarContainerName);
                return null;
            }

            var destination = TryReadNormalizedString(root, DestinationProperty);
            var sni = TryReadNormalizedString(root, SniProperty);
            if (string.IsNullOrWhiteSpace(destination) && string.IsNullOrWhiteSpace(sni))
            {
                _logger.LogDebug(
                    "Skipping Envoy JSON line missing both destination and sni for sidecar '{SidecarContainerName}'.",
                    sidecarContainerName);
                return null;
            }

            var rawTimestamp = TryReadRawString(root, TimestampProperty);
            var timestamp = ParseTimestamp(rawTimestamp);
            var protocol = TryReadNormalizedString(root, ProtocolProperty)?.ToUpperInvariant() ?? UnknownProtocol;

            return new EgressConnectionLogEntry(
                EntryId: Guid.NewGuid().ToString("N"),
                Timestamp: timestamp,
                Protocol: protocol,
                Sni: sni,
                Destination: destination ?? string.Empty,
                Action: action!.ToUpperInvariant(),
                WorkspaceId: workspaceId,
                TaskId: taskId,
                SidecarContainerName: sidecarContainerName);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(
                ex,
                "Skipping malformed JSON Envoy sidecar log line for sidecar '{SidecarContainerName}'.",
                sidecarContainerName);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogDebug(
                ex,
                "Skipping unexpected Envoy JSON value shape for sidecar '{SidecarContainerName}'.",
                sidecarContainerName);
            return null;
        }
    }

    public EgressConnectionLogEntry? IngestLogLine(
        string rawLine,
        int? workspaceId,
        int? taskId,
        string? sidecarContainerName)
    {
        var entry = ParseLogLine(rawLine, workspaceId, taskId, sidecarContainerName);
        if (entry is null)
        {
            return null;
        }

        lock (_lock)
        {
            _entries.Insert(0, entry);
            while (_entries.Count > ContainerEgressConstants.DefaultAuditRingBufferCapacity)
            {
                _entries.RemoveAt(_entries.Count - 1);
            }
        }

        if (string.Equals(entry.Action, ContainerEgressConstants.ActionBlocked, StringComparison.OrdinalIgnoreCase))
        {
            var blockedEvent = BuildBlockedEvent(entry);
            _telemetryService.RecordEgressBlocked(blockedEvent);
            InvokeSafely(OnEntryRecorded, entry, nameof(OnEntryRecorded));
            InvokeSafely(OnBlockedConnectionDetected, blockedEvent, nameof(OnBlockedConnectionDetected));
        }
        else
        {
            InvokeSafely(OnEntryRecorded, entry, nameof(OnEntryRecorded));
        }

        return entry;
    }

    private void InvokeSafely<T>(Action<T>? handlers, T payload, string eventName)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<Action<T>>())
        {
            try
            {
                handler(payload);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Subscriber for {EventName} threw an exception while handling egress audit payload.",
                    eventName);
            }
        }
    }

    public IReadOnlyList<EgressConnectionLogEntry> GetRecentEntries(
        int? workspaceId = null,
        int? taskId = null,
        int count = ContainerEgressConstants.DefaultAuditRingBufferCapacity)
    {
        if (count <= 0)
        {
            return [];
        }

        lock (_lock)
        {
            IEnumerable<EgressConnectionLogEntry> query = _entries;
            if (workspaceId.HasValue)
            {
                query = query.Where(e => e.WorkspaceId == workspaceId.Value);
            }

            if (taskId.HasValue)
            {
                query = query.Where(e => e.TaskId == taskId.Value);
            }

            return query.Take(count).ToList();
        }
    }

    public void Clear(int? workspaceId = null, int? taskId = null)
    {
        lock (_lock)
        {
            if (!workspaceId.HasValue && !taskId.HasValue)
            {
                _entries.Clear();
                return;
            }

            _entries.RemoveAll(e =>
                (!workspaceId.HasValue || e.WorkspaceId == workspaceId.Value) &&
                (!taskId.HasValue || e.TaskId == taskId.Value));
        }
    }

    public static string FormatDisplayTarget(string? sni, string destination)
    {
        var trimmedDestination = (destination ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sni))
        {
            return trimmedDestination;
        }

        var trimmedSni = sni.Trim();
        if (HasExplicitPort(trimmedSni))
        {
            return trimmedSni;
        }

        var port = TryExtractPort(trimmedDestination);
        if (!port.HasValue)
        {
            return trimmedSni;
        }

        var formattedHost = !trimmedSni.StartsWith('[') &&
            IPAddress.TryParse(trimmedSni, out var ip) &&
            ip.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{trimmedSni}]"
                : trimmedSni;

        return $"{formattedHost}:{port.Value.ToString(CultureInfo.InvariantCulture)}";
    }

    private static EgressBlockedEvent BuildBlockedEvent(EgressConnectionLogEntry entry)
    {
        var displayTarget = FormatDisplayTarget(entry.Sni, entry.Destination);
        var message = $"{ContainerEgressConstants.BlockedAlertPrefix} Attempted to reach '{displayTarget}' (not in allowed whitelist).";

        return new EgressBlockedEvent(
            EventId: Guid.NewGuid().ToString("N"),
            Timestamp: entry.Timestamp,
            Protocol: entry.Protocol,
            Sni: entry.Sni,
            Destination: entry.Destination,
            DisplayTarget: displayTarget,
            Message: message,
            WorkspaceId: entry.WorkspaceId,
            TaskId: entry.TaskId,
            SidecarContainerName: entry.SidecarContainerName);
    }

    private static bool IsSupportedAction(string? action) =>
        string.Equals(action, ContainerEgressConstants.ActionAllowed, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(action, ContainerEgressConstants.ActionBlocked, StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset ParseTimestamp(string? rawTimestamp)
    {
        if (!string.IsNullOrWhiteSpace(rawTimestamp) &&
            DateTimeOffset.TryParse(
                rawTimestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        return DateTimeOffset.UtcNow;
    }

    private static string? TryReadRawString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return element.GetString();
    }

    private static string? TryReadNormalizedString(JsonElement root, string propertyName)
    {
        var value = TryReadRawString(root, propertyName)?.Trim();
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value, EnvoyEmptyValueMarker, StringComparison.Ordinal))
        {
            return null;
        }

        return value;
    }

    private static bool HasExplicitPort(string endpoint)
    {
        return TryExtractPort(endpoint).HasValue;
    }

    private static int? TryExtractPort(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        var trimmed = endpoint.Trim();
        string portText;

        if (trimmed.StartsWith('['))
        {
            var closingBracket = trimmed.IndexOf(']');
            if (closingBracket < 0 || closingBracket + 1 >= trimmed.Length || trimmed[closingBracket + 1] != ':')
            {
                return null;
            }

            portText = trimmed[(closingBracket + 2)..];
        }
        else
        {
            // Bare IPv6 literals contain multiple colons without brackets and therefore have no port suffix.
            if (IPAddress.TryParse(trimmed, out _))
            {
                return null;
            }

            var colonIndex = trimmed.LastIndexOf(':');
            if (colonIndex <= 0 || colonIndex + 1 >= trimmed.Length)
            {
                return null;
            }

            portText = trimmed[(colonIndex + 1)..];
        }

        if (int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
            port >= MinPort &&
            port <= MaxPort)
        {
            return port;
        }

        return null;
    }
}
