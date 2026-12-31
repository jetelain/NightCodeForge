using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Overwatch;

/// <summary>
/// Multiplexes redacted live domain events to passive SSE watch subscribers using bounded
/// <see cref="BoundedChannelFullMode.DropOldest"/> per-subscriber channels so slow readers
/// never block producers.
/// </summary>
public sealed class ControlPlaneEventStreamService : IControlPlaneEventStreamService, IDisposable
{
    private sealed class Subscriber
    {
        public Channel<ControlPlaneEventRecord> Channel { get; }
        public int? WorkspaceId { get; }
        public IReadOnlySet<string>? EventTypes { get; }

        public Subscriber(int? workspaceId, IReadOnlySet<string>? eventTypes, int capacity)
        {
            WorkspaceId = workspaceId;
            EventTypes = eventTypes;
            Channel = System.Threading.Channels.Channel.CreateBounded<ControlPlaneEventRecord>(
                new BoundedChannelOptions(capacity)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false
                });
        }

        public bool Matches(ControlPlaneEventRecord record)
        {
            if (WorkspaceId.HasValue && record.WorkspaceId.HasValue && record.WorkspaceId.Value != WorkspaceId.Value)
            {
                return false;
            }

            if (WorkspaceId.HasValue && !record.WorkspaceId.HasValue)
            {
                return false;
            }

            if (EventTypes is { Count: > 0 } && !EventTypes.Contains(record.EventType))
            {
                return false;
            }

            return true;
        }
    }

    private readonly IAgentActivityStreamer _activityStreamer;
    private readonly IEnvoyEgressAuditService _egressAuditService;
    private readonly ILlmWorkerConcurrencyManager _concurrencyManager;
    private readonly IOperationsControlService _operationsControlService;
    private readonly ISecretRedactor _secretRedactor;
    private readonly ILogger<ControlPlaneEventStreamService> _logger;
    private readonly int _channelCapacity;

    private readonly ConcurrentDictionary<Guid, Subscriber> _subscribers = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _activityPumpTask;
    private int _disposed;

    public ControlPlaneEventStreamService(
        IAgentActivityStreamer activityStreamer,
        IEnvoyEgressAuditService egressAuditService,
        ILlmWorkerConcurrencyManager concurrencyManager,
        IOperationsControlService operationsControlService,
        ISecretRedactor secretRedactor,
        ILogger<ControlPlaneEventStreamService> logger)
    {
        _activityStreamer = activityStreamer ?? throw new ArgumentNullException(nameof(activityStreamer));
        _egressAuditService = egressAuditService ?? throw new ArgumentNullException(nameof(egressAuditService));
        _concurrencyManager = concurrencyManager ?? throw new ArgumentNullException(nameof(concurrencyManager));
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _channelCapacity = OverwatchConstants.DefaultEventChannelCapacity;

        _egressAuditService.OnBlockedConnectionDetected += HandleEgressBlocked;
        _concurrencyManager.ConcurrencyChanged += HandleConcurrencyChanged;
        _operationsControlService.OnOperationsStateChanged += HandleOperationsStateChanged;

        _activityPumpTask = Task.Run(() => PumpAgentActivityAsync(_disposeCts.Token));
    }

    public int SubscriberCount => _subscribers.Count;

    public void Publish(ControlPlaneEventRecord eventRecord)
    {
        ArgumentNullException.ThrowIfNull(eventRecord);
        if (Volatile.Read(ref _disposed) != 0 || _subscribers.IsEmpty)
        {
            return;
        }

        var redacted = RedactEvent(eventRecord);
        foreach (var subscriber in _subscribers.Values)
        {
            if (!subscriber.Matches(redacted))
            {
                continue;
            }

            subscriber.Channel.Writer.TryWrite(redacted);
        }
    }

    public async IAsyncEnumerable<ControlPlaneEventRecord> SubscribeAsync(
        int? workspaceId,
        IReadOnlySet<string>? eventTypes,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            yield break;
        }

        var normalizedTypes = eventTypes is { Count: > 0 }
            ? new HashSet<string>(eventTypes, StringComparer.OrdinalIgnoreCase)
            : null;

        var id = Guid.NewGuid();
        var subscriber = new Subscriber(workspaceId, normalizedTypes, _channelCapacity);
        _subscribers[id] = subscriber;

        CancellationTokenSource? linkedCts = null;
        try
        {
            try
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogDebug(ex, "Event stream service was disposed before subscriber could link cancellation token.");
                yield break;
            }

            await foreach (var item in subscriber.Channel.Reader.ReadAllAsync(linkedCts.Token).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            linkedCts?.Dispose();
            _subscribers.TryRemove(id, out _);
            subscriber.Channel.Writer.TryComplete();
        }
    }

    private async Task PumpAgentActivityAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var ev in _activityStreamer.SubscribeAsync(taskId: null, cancellationToken).ConfigureAwait(false))
            {
                var mapped = MapActivityEvent(ev);
                if (mapped is not null)
                {
                    Publish(mapped);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Control-plane event stream activity pump stopped unexpectedly.");
        }
    }

    private ControlPlaneEventRecord? MapActivityEvent(AgentActivityEvent ev)
    {
        int? workspaceId = null;
        if (ev.Metadata is not null &&
            ev.Metadata.TryGetValue(AgentActivityMetadataKeys.WorkspaceId, out var wsObj) &&
            wsObj is not null &&
            int.TryParse(wsObj.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedWs))
        {
            workspaceId = parsedWs;
        }

        var eventType = ev.Kind switch
        {
            AgentActivityKind.StageStarted => ControlPlaneEventTypes.StageStarted,
            AgentActivityKind.StageCompleted => ControlPlaneEventTypes.StageCompleted,
            AgentActivityKind.Error => ControlPlaneEventTypes.StageFailed,
            AgentActivityKind.Interrupted when ev.Content.StartsWith(AgentActivityConstants.OperationsPausedPrefix, StringComparison.OrdinalIgnoreCase)
                => ControlPlaneEventTypes.OperationsPaused,
            AgentActivityKind.Interrupted => ControlPlaneEventTypes.WaitingForHuman,
            AgentActivityKind.Notice when ev.Metadata is not null &&
                                          ev.Metadata.TryGetValue(AgentActivityMetadataKeys.ActionType, out var actionObj) &&
                                          string.Equals(actionObj?.ToString(), AgentActivityConstants.ActionTypeTaskSuspended, StringComparison.OrdinalIgnoreCase)
                => ControlPlaneEventTypes.TaskStatusChanged,
            _ => null
        };

        if (eventType is null)
        {
            return null;
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["kind"] = ev.Kind.ToString()
        };
        if (ev.Metadata is not null)
        {
            foreach (var (key, value) in ev.Metadata)
            {
                if (value is not null)
                {
                    metadata[key] = value.ToString() ?? string.Empty;
                }
            }
        }

        return new ControlPlaneEventRecord(
            EventType: eventType,
            TimestampUtc: ev.Timestamp.Kind == DateTimeKind.Utc
                ? new DateTimeOffset(ev.Timestamp)
                : new DateTimeOffset(ev.Timestamp.ToUniversalTime(), TimeSpan.Zero),
            WorkspaceId: workspaceId,
            TaskId: ev.TaskId > 0 ? ev.TaskId : null,
            StageId: string.IsNullOrWhiteSpace(ev.StageId) ? null : ev.StageId,
            Summary: ev.Content,
            Metadata: metadata);
    }

    private void HandleEgressBlocked(EgressBlockedEvent blocked)
    {
        Publish(new ControlPlaneEventRecord(
            EventType: ControlPlaneEventTypes.EgressBlocked,
            TimestampUtc: blocked.Timestamp.ToUniversalTime(),
            WorkspaceId: blocked.WorkspaceId,
            TaskId: blocked.TaskId,
            StageId: null,
            Summary: blocked.Message,
            Metadata: new Dictionary<string, string>
            {
                ["protocol"] = blocked.Protocol,
                ["destination"] = blocked.DisplayTarget,
                ["entryId"] = blocked.EventId
            }));
    }

    private void HandleConcurrencyChanged(LlmWorkerConcurrencySnapshot snapshot)
    {
        Publish(new ControlPlaneEventRecord(
            EventType: ControlPlaneEventTypes.ConcurrencyChanged,
            TimestampUtc: DateTimeOffset.UtcNow,
            WorkspaceId: null,
            TaskId: null,
            StageId: null,
            Summary: $"LLM worker concurrency updated: active={snapshot.ActiveWorkerCount}, configured={snapshot.ConfiguredWorkerCount}" +
                     (snapshot.PendingTargetWorkerCount.HasValue ? $", pending={snapshot.PendingTargetWorkerCount.Value}" : string.Empty),
            Metadata: new Dictionary<string, string>
            {
                ["activeWorkerCount"] = snapshot.ActiveWorkerCount.ToString(CultureInfo.InvariantCulture),
                ["configuredWorkerCount"] = snapshot.ConfiguredWorkerCount.ToString(CultureInfo.InvariantCulture),
                ["pendingTargetWorkerCount"] = snapshot.PendingTargetWorkerCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["processingJobCount"] = snapshot.ProcessingJobCount.ToString(CultureInfo.InvariantCulture),
                ["enqueuedJobCount"] = snapshot.EnqueuedJobCount.ToString(CultureInfo.InvariantCulture)
            }));
    }

    private void HandleOperationsStateChanged(bool isPaused)
    {
        Publish(new ControlPlaneEventRecord(
            EventType: ControlPlaneEventTypes.OperationsPaused,
            TimestampUtc: DateTimeOffset.UtcNow,
            WorkspaceId: null,
            TaskId: null,
            StageId: null,
            Summary: isPaused ? "Operations paused." : "Operations resumed.",
            Metadata: new Dictionary<string, string>
            {
                ["isPaused"] = isPaused ? "true" : "false"
            }));
    }

    private ControlPlaneEventRecord RedactEvent(ControlPlaneEventRecord record)
    {
        Dictionary<string, string>? safeMetadata = null;
        if (record.Metadata is { Count: > 0 })
        {
            safeMetadata = new Dictionary<string, string>(record.Metadata.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in record.Metadata)
            {
                safeMetadata[k] = _secretRedactor.Redact(v) ?? string.Empty;
            }
        }

        return record with
        {
            Summary = _secretRedactor.Redact(record.Summary) ?? string.Empty,
            Metadata = safeMetadata
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _egressAuditService.OnBlockedConnectionDetected -= HandleEgressBlocked;
        _concurrencyManager.ConcurrencyChanged -= HandleConcurrencyChanged;
        _operationsControlService.OnOperationsStateChanged -= HandleOperationsStateChanged;

        _disposeCts.Cancel();
        foreach (var kvp in _subscribers)
        {
            if (_subscribers.TryRemove(kvp.Key, out var sub))
            {
                sub.Channel.Writer.TryComplete();
            }
        }

        _disposeCts.Dispose();
        _ = _activityPumpTask;
    }
}
