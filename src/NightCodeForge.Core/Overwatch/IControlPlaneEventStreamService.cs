namespace NightCodeForge.Core.Overwatch;

/// <summary>
/// Redacted live control-plane event multiplexed to SSE watch subscribers.
/// </summary>
public sealed record ControlPlaneEventRecord(
    string EventType,
    DateTimeOffset TimestampUtc,
    int? WorkspaceId,
    int? TaskId,
    string? StageId,
    string Summary,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Cohesive Core contract multiplexing redacted domain events to passive SSE subscribers
/// with bounded per-subscriber buffers so slow readers never block producers.
/// </summary>
public interface IControlPlaneEventStreamService
{
    void Publish(ControlPlaneEventRecord eventRecord);

    IAsyncEnumerable<ControlPlaneEventRecord> SubscribeAsync(
        int? workspaceId,
        IReadOnlySet<string>? eventTypes,
        CancellationToken cancellationToken);
}
