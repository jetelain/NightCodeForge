namespace NightCodeForge.Core.Security;

/// <summary>
/// Parsed structured stdout access log entry emitted by an Envoy egress proxy sidecar container.
/// </summary>
public sealed record EgressConnectionLogEntry(
    string EntryId,
    DateTimeOffset Timestamp,
    string Protocol,
    string? Sni,
    string Destination,
    string Action,
    int? WorkspaceId = null,
    int? TaskId = null,
    string? SidecarContainerName = null);

/// <summary>
/// High-priority security telemetry alert emitted whenever an opted-in sandbox container
/// attempts an outbound connection blocked by the Envoy egress whitelist.
/// </summary>
public sealed record EgressBlockedEvent(
    string EventId,
    DateTimeOffset Timestamp,
    string Protocol,
    string? Sni,
    string Destination,
    string DisplayTarget,
    string Message,
    int? WorkspaceId = null,
    int? TaskId = null,
    string? SidecarContainerName = null);
