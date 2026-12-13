using System.Collections.Concurrent;
using System.Threading.Channels;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Streaming;

/// <summary>
/// Thread-safe in-memory activity broadcaster with fan-out channels for real-time UI streaming
/// and sliding-window secret redaction across split token deltas and structured payloads.
/// </summary>
public class InMemoryAgentActivityStreamer : IAgentActivityStreamer
{
    private readonly ISecretRedactor _secretRedactor;
    private readonly ConcurrentDictionary<Guid, Subscription> _subscriptions = new();
    private readonly ConcurrentDictionary<DeltaBufferKey, DeltaBufferState> _deltaBuffers = new();

    public InMemoryAgentActivityStreamer(ISecretRedactor secretRedactor)
    {
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
    }

    public int ActiveSubscriptionsCount => _subscriptions.Count;

    public Task BroadcastAsync(AgentActivityEvent activityEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activityEvent);

        var sessionKey = activityEvent.SessionId ?? string.Empty;
        var sanitizedMetadata = SecretRedactor.RedactMetadata(_secretRedactor, activityEvent.Metadata);

        if (activityEvent.Kind is AgentActivityKind.ThinkingDelta or AgentActivityKind.MessageDelta)
        {
            var oppositeKind = activityEvent.Kind == AgentActivityKind.ThinkingDelta
                ? AgentActivityKind.MessageDelta
                : AgentActivityKind.ThinkingDelta;

            FlushBuffer(sessionKey, activityEvent.TaskId, oppositeKind, activityEvent.StageId, activityEvent.Timestamp, removeEntry: true);

            var entry = _deltaBuffers.GetOrAdd(
                new DeltaBufferKey(sessionKey, activityEvent.TaskId, activityEvent.Kind),
                _ => new DeltaBufferState(new StreamingSecretRedactorBuffer(_secretRedactor), activityEvent.StageId));

            string emitted;
            lock (entry.Gate)
            {
                entry.LastStageId = activityEvent.StageId;
                entry.LastTimestamp = activityEvent.Timestamp;
                entry.LastMetadata = sanitizedMetadata;
                emitted = entry.Buffer.Append(activityEvent.Content);
            }

            if (emitted.Length > 0)
            {
                FanOut(activityEvent with { Content = emitted, Metadata = sanitizedMetadata });
            }

            return Task.CompletedTask;
        }

        var removeBuffers = activityEvent.Kind is AgentActivityKind.StageCompleted
            or AgentActivityKind.TurnCompleted
            or AgentActivityKind.Error
            or AgentActivityKind.Interrupted;
        FlushBuffer(sessionKey, activityEvent.TaskId, AgentActivityKind.ThinkingDelta, activityEvent.StageId, activityEvent.Timestamp, removeBuffers);
        FlushBuffer(sessionKey, activityEvent.TaskId, AgentActivityKind.MessageDelta, activityEvent.StageId, activityEvent.Timestamp, removeBuffers);

        var redactedContent = _secretRedactor.Redact(activityEvent.Content) ?? string.Empty;
        FanOut(activityEvent with { Content = redactedContent, Metadata = sanitizedMetadata });

        return Task.CompletedTask;
    }

    private void FlushBuffer(
        string sessionKey,
        int taskId,
        AgentActivityKind kind,
        string fallbackStageId,
        DateTime fallbackTimestamp,
        bool removeEntry)
    {
        var key = new DeltaBufferKey(sessionKey, taskId, kind);
        var found = removeEntry
            ? _deltaBuffers.TryRemove(key, out var state)
            : _deltaBuffers.TryGetValue(key, out state);
        if (!found || state == null)
        {
            return;
        }

        string flushed;
        string deltaStageId;
        DateTime deltaTimestamp;
        IReadOnlyDictionary<string, object?>? deltaMetadata;
        lock (state.Gate)
        {
            flushed = state.Buffer.Flush();
            deltaStageId = state.LastStageId;
            deltaTimestamp = state.LastTimestamp == default ? fallbackTimestamp : state.LastTimestamp;
            deltaMetadata = state.LastMetadata;
        }

        if (flushed.Length > 0)
        {
            FanOut(new AgentActivityEvent(
                sessionKey,
                taskId,
                string.IsNullOrEmpty(deltaStageId) ? fallbackStageId : deltaStageId,
                kind,
                flushed,
                deltaTimestamp,
                deltaMetadata));
        }
    }

    private void FanOut(AgentActivityEvent activityEvent)
    {
        foreach (var (_, sub) in _subscriptions)
        {
            if (sub.TaskId == null || sub.TaskId == activityEvent.TaskId)
            {
                sub.Channel.Writer.TryWrite(activityEvent);
            }
        }
    }

    private readonly record struct DeltaBufferKey(string SessionId, int TaskId, AgentActivityKind Kind);

    private sealed class DeltaBufferState(StreamingSecretRedactorBuffer buffer, string initialStageId)
    {
        public object Gate { get; } = new();
        public StreamingSecretRedactorBuffer Buffer { get; } = buffer;
        public string LastStageId { get; set; } = initialStageId;
        public DateTime LastTimestamp { get; set; }
        public IReadOnlyDictionary<string, object?>? LastMetadata { get; set; }
    }

    public async IAsyncEnumerable<AgentActivityEvent> SubscribeAsync(
        int? taskId = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var subId = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<AgentActivityEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        var subscription = new Subscription(taskId, channel);
        _subscriptions[subId] = subscription;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                AgentActivityEvent evt;
                try
                {
                    evt = await channel.Reader.ReadAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                yield return evt;
            }
        }
        finally
        {
            _subscriptions.TryRemove(subId, out _);
            channel.Writer.TryComplete();
        }
    }

    private record Subscription(int? TaskId, Channel<AgentActivityEvent> Channel);
}
