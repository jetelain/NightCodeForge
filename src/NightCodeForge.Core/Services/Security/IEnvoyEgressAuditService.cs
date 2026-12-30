using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// Parses structured JSON access logs emitted by Envoy egress proxy sidecars, maintains a
/// thread-safe bounded audit ring buffer, and publishes blocked-connection security alerts
/// to live operations telemetry.
/// </summary>
public interface IEnvoyEgressAuditService
{
    event Action<EgressConnectionLogEntry>? OnEntryRecorded;
    event Action<EgressBlockedEvent>? OnBlockedConnectionDetected;

    EgressConnectionLogEntry? ParseLogLine(
        string rawLine,
        int? workspaceId,
        int? taskId,
        string? sidecarContainerName);

    EgressConnectionLogEntry? IngestLogLine(
        string rawLine,
        int? workspaceId,
        int? taskId,
        string? sidecarContainerName);

    IReadOnlyList<EgressConnectionLogEntry> GetRecentEntries(
        int? workspaceId = null,
        int? taskId = null,
        int count = ContainerEgressConstants.DefaultAuditRingBufferCapacity);

    void Clear(int? workspaceId = null, int? taskId = null);
}
