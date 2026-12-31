using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Configuration;

namespace NightCodeForge.Infrastructure.BackgroundJobs;

/// <summary>
/// Thread-safe runtime manager for flat <c>NCF-LLM-Inference-Worker</c> concurrency scaling (1..16).
/// Enforces processing-only idle gating (preserving enqueued inference jobs), Handoff Standby refusal,
/// strict mutual exclusion to prevent overlapping old/new workers, deferred ApplyWhenIdle execution,
/// configuration persistence, and structured audit logging.
/// </summary>
public sealed class LlmWorkerConcurrencyManager : ILlmWorkerConcurrencyManager, IDisposable
{
    public static readonly TimeSpan DefaultPendingPollInterval = TimeSpan.FromMilliseconds(250);
    public const int DefaultMaxDeferredConsecutiveFailures = 5;
    public static readonly TimeSpan DefaultMaxDeferredBackoff = TimeSpan.FromSeconds(10);

    private readonly ILlmInferenceHangfireServerHandle _serverHandle;
    private readonly IHangfireInferenceQueueCountsProbe _queueCountsProbe;
    private readonly IWorkerStateService _workerStateService;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly IOptionsMonitor<LlmProviderOptions> _llmOptions;
    private readonly ILlmConfigurationWriter _configWriter;
    private readonly ITaskCancellationManager _cancellationManager;
    private readonly ILogger<LlmWorkerConcurrencyManager> _logger;

    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _stateLock = new();
    private readonly IDisposable? _optionsSubscription;

    private int _activeWorkerCount;
    private int _configuredWorkerCount;
    private int? _pendingTargetWorkerCount;
    private string? _pendingRequestedBy;
    private DateTimeOffset? _pendingRequestedAtUtc;
    private int _consecutiveDeferredFailures;
    private DateTimeOffset? _nextDeferredAttemptUtc;
    private CancellationTokenSource? _pendingMonitorCts;
    private int _activeGateUsers;
    private int _disposed;

    public LlmWorkerConcurrencyManager(
        ILlmInferenceHangfireServerHandle serverHandle,
        IHangfireInferenceQueueCountsProbe queueCountsProbe,
        IWorkerStateService workerStateService,
        IOperationsTelemetryService telemetryService,
        IInstanceOwnershipStore ownershipStore,
        IOptionsMonitor<LlmProviderOptions> llmOptions,
        ILlmConfigurationWriter configWriter,
        ITaskCancellationManager cancellationManager,
        ILogger<LlmWorkerConcurrencyManager> logger)
    {
        _serverHandle = serverHandle ?? throw new ArgumentNullException(nameof(serverHandle));
        _queueCountsProbe = queueCountsProbe ?? throw new ArgumentNullException(nameof(queueCountsProbe));
        _workerStateService = workerStateService ?? throw new ArgumentNullException(nameof(workerStateService));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _llmOptions = llmOptions ?? throw new ArgumentNullException(nameof(llmOptions));
        _configWriter = configWriter ?? throw new ArgumentNullException(nameof(configWriter));
        _cancellationManager = cancellationManager ?? throw new ArgumentNullException(nameof(cancellationManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var initialCount = Math.Clamp(
            _serverHandle.InitialWorkerCount,
            LlmProviderOptions.MinConcurrentInferenceTasks,
            LlmProviderOptions.MaxConcurrentInferenceTasksLimit);
        _activeWorkerCount = initialCount;
        _configuredWorkerCount = initialCount;

        _optionsSubscription = _llmOptions.OnChange(OnLlmOptionsChanged);
        _telemetryService.OnActiveTasksChanged += OnActiveTasksChanged;
        _telemetryService.OnActiveTaskChanged += OnActiveTaskChanged;
    }

    internal TimeSpan PendingPollInterval { get; set; } = DefaultPendingPollInterval;
    internal int MaxDeferredConsecutiveFailures { get; set; } = DefaultMaxDeferredConsecutiveFailures;
    internal TimeSpan MaxDeferredBackoff { get; set; } = DefaultMaxDeferredBackoff;

    public event Action<LlmWorkerConcurrencySnapshot>? ConcurrencyChanged;

    public LlmWorkerConcurrencySnapshot GetSnapshot()
    {
        var counts = _queueCountsProbe.GetInferenceQueueCounts();
        var activeTaskCount = _workerStateService.ActiveTaskIds.Count;
        var processingCount = Math.Max(counts.ProcessingJobCount, activeTaskCount);
        var isStandby = _ownershipStore.IsStandby;

        lock (_stateLock)
        {
            return BuildSnapshotLocked(processingCount, counts.EnqueuedJobCount, isStandby);
        }
    }

    public async Task<LlmConcurrencyChangeResult> RequestConcurrencyChangeAsync(
        int workerCount,
        bool applyWhenIdle,
        string changedBy,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        LlmWorkerConcurrencyValidation.ValidateWorkerCount(workerCount);
        if (string.IsNullOrWhiteSpace(changedBy))
        {
            throw new ArgumentException("Audit actor 'changedBy' cannot be empty.", nameof(changedBy));
        }

        var normalizedActor = changedBy.Trim();
        var mode = applyWhenIdle ? LlmConcurrencyChangeMode.ApplyWhenIdle : LlmConcurrencyChangeMode.Immediate;

        LlmWorkerConcurrencySnapshot? eventSnapshot = null;
        LlmConcurrencyChangeResult result;

        var acquired = false;
        Interlocked.Increment(ref _activeGateUsers);
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            try
            {
                await _mutationGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                acquired = true;
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(LlmWorkerConcurrencyManager));
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            EnsureNotStandby();
            EnsureNotShuttingDown();

            var (processingCount, enqueuedCount) = ReadLiveQueueCounts();
            if (processingCount == 0)
            {
                var (previousActive, appliedSnapshot) = await ApplyRecycleAndPersistLockedAsync(
                    workerCount,
                    mode,
                    normalizedActor,
                    enqueuedCount,
                    s => eventSnapshot = s,
                    cancellationToken).ConfigureAwait(false);

                eventSnapshot = appliedSnapshot;
                result = new LlmConcurrencyChangeResult(
                    Status: LlmConcurrencyChangeStatus.Applied,
                    PreviousWorkerCount: previousActive,
                    TargetWorkerCount: workerCount,
                    Mode: mode,
                    Snapshot: appliedSnapshot,
                    Message: $"Inference worker concurrency scaled from {previousActive} to {workerCount} without restart.");
            }
            else if (!applyWhenIdle)
            {
                throw new LlmConcurrencyUpdateBlockedException(processingCount, enqueuedCount);
            }
            else
            {
                int previousActive;
                int? replacedPending;
                lock (_stateLock)
                {
                    previousActive = _activeWorkerCount;
                    replacedPending = _pendingTargetWorkerCount;
                    _pendingTargetWorkerCount = workerCount;
                    _pendingRequestedBy = normalizedActor;
                    _pendingRequestedAtUtc = DateTimeOffset.UtcNow;
                    _consecutiveDeferredFailures = 0;
                    _nextDeferredAttemptUtc = null;
                    eventSnapshot = BuildSnapshotLocked(processingCount, enqueuedCount, _ownershipStore.IsStandby);
                }

                EnsurePendingMonitorStarted();

                _logger.LogInformation(
                    "Audit: LLM inference concurrency change queued (Actor={ChangedBy}, Previous={PreviousWorkerCount}, Target={TargetWorkerCount}, ReplacedPending={ReplacedPending}, Mode={Mode}, Processing={ProcessingJobCount}, Enqueued={EnqueuedJobCount}).",
                    normalizedActor,
                    previousActive,
                    workerCount,
                    replacedPending,
                    mode,
                    processingCount,
                    enqueuedCount);

                result = new LlmConcurrencyChangeResult(
                    Status: LlmConcurrencyChangeStatus.Pending,
                    PreviousWorkerCount: previousActive,
                    TargetWorkerCount: workerCount,
                    Mode: mode,
                    Snapshot: eventSnapshot,
                    Message: $"Queued inference worker scaling from {previousActive} to {workerCount} once {processingCount} active job(s) finish.");
            }
        }
        finally
        {
            if (acquired)
            {
                ReleaseMutationGate();
            }
            ReleaseGateUser();

            if (eventSnapshot != null && acquired)
            {
                RaiseConcurrencyChanged(eventSnapshot);
            }
        }

        return result;
    }

    public async Task<LlmConcurrencyCancelResult> CancelPendingChangeAsync(
        string changedBy,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(changedBy))
        {
            throw new ArgumentException("Audit actor 'changedBy' cannot be empty.", nameof(changedBy));
        }

        var normalizedActor = changedBy.Trim();
        LlmWorkerConcurrencySnapshot eventSnapshot;
        int cancelledTarget;
        int currentActive;

        var acquired = false;
        Interlocked.Increment(ref _activeGateUsers);
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            try
            {
                await _mutationGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                acquired = true;
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(LlmWorkerConcurrencyManager));
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            EnsureNotStandby();

            lock (_stateLock)
            {
                if (!_pendingTargetWorkerCount.HasValue)
                {
                    throw new NoPendingConcurrencyChangeException();
                }

                cancelledTarget = _pendingTargetWorkerCount.Value;
                currentActive = _activeWorkerCount;
                ClearPendingStateLocked();
            }

            StopPendingMonitor();

            var (processingCount, enqueuedCount) = ReadLiveQueueCounts();
            lock (_stateLock)
            {
                eventSnapshot = BuildSnapshotLocked(processingCount, enqueuedCount, _ownershipStore.IsStandby);
            }

            _logger.LogInformation(
                "Audit: LLM inference concurrency pending change cancelled (Actor={ChangedBy}, Active={ActiveWorkerCount}, CancelledTarget={CancelledTargetWorkerCount}).",
                normalizedActor,
                currentActive,
                cancelledTarget);
        }
        finally
        {
            if (acquired)
            {
                ReleaseMutationGate();
            }
            ReleaseGateUser();
        }

        RaiseConcurrencyChanged(eventSnapshot);

        return new LlmConcurrencyCancelResult(
            Cancelled: true,
            CancelledTargetWorkerCount: cancelledTarget,
            Snapshot: eventSnapshot,
            Message: $"Cancelled pending inference worker scaling to {cancelledTarget}; running at {currentActive}.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _telemetryService.OnActiveTasksChanged -= OnActiveTasksChanged;
        _telemetryService.OnActiveTaskChanged -= OnActiveTaskChanged;
        _optionsSubscription?.Dispose();
        StopPendingMonitor();

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "LLM concurrency dispose CTS was already disposed.");
        }

        // Only dispose the gate and dispose CTS when no active async operations hold references.
        if (Volatile.Read(ref _activeGateUsers) == 0)
        {
            _mutationGate.Dispose();
            _disposeCts.Dispose();
        }
    }

    private async Task<(int PreviousActive, LlmWorkerConcurrencySnapshot Snapshot)> ApplyRecycleAndPersistLockedAsync(
        int targetWorkerCount,
        LlmConcurrencyChangeMode mode,
        string changedBy,
        int enqueuedCount,
        Action<LlmWorkerConcurrencySnapshot> onPostRecycleSnapshot,
        CancellationToken cancellationToken)
    {
        EnsureNotStandby();
        EnsureNotShuttingDown();

        int previousActive;
        int previousConfigured;
        lock (_stateLock)
        {
            previousActive = _activeWorkerCount;
            previousConfigured = _configuredWorkerCount;
        }

        var didRecycle = previousActive != targetWorkerCount;
        if (didRecycle)
        {
            await _serverHandle.RecycleAsync(targetWorkerCount, cancellationToken).ConfigureAwait(false);
        }

        // Clear pending state and stop monitor immediately once recycle succeeds — BEFORE SaveProviderConfigurationAsync —
        // so IOptionsMonitor.OnChange never broadcasts a stale PendingTargetWorkerCount and persistence failures never trigger retry loops.
        LlmWorkerConcurrencySnapshot postRecycleSnapshot;
        lock (_stateLock)
        {
            if (didRecycle)
            {
                _activeWorkerCount = targetWorkerCount;
            }
            ClearPendingStateLocked();
            postRecycleSnapshot = BuildSnapshotLocked(0, enqueuedCount, _ownershipStore.IsStandby);
        }

        StopPendingMonitor();
        onPostRecycleSnapshot(postRecycleSnapshot);

        if (previousConfigured != targetWorkerCount || didRecycle)
        {
            try
            {
                await _configWriter.SaveProviderConfigurationAsync(
                    opts => opts.MaxConcurrentInferenceTasks = targetWorkerCount,
                    cancellationToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    _configuredWorkerCount = targetWorkerCount;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to persist MaxConcurrentInferenceTasks={TargetWorkerCount} after live recycle (Recycled={DidRecycle}). Active worker count remains {ActiveWorkerCount}; pending change was cleared.",
                    targetWorkerCount,
                    didRecycle,
                    targetWorkerCount);
                throw;
            }
        }

        LlmWorkerConcurrencySnapshot snapshot;
        lock (_stateLock)
        {
            snapshot = BuildSnapshotLocked(0, enqueuedCount, _ownershipStore.IsStandby);
        }

        _logger.LogInformation(
            "Audit: LLM inference concurrency applied (Actor={ChangedBy}, Previous={PreviousWorkerCount}, Target={TargetWorkerCount}, Mode={Mode}, Recycled={DidRecycle}, EnqueuedPreserved={EnqueuedJobCount}).",
            changedBy,
            previousActive,
            targetWorkerCount,
            mode,
            didRecycle,
            enqueuedCount);

        return (previousActive, snapshot);
    }

    private void OnLlmOptionsChanged(LlmProviderOptions options)
    {
        if (Volatile.Read(ref _disposed) != 0 || options == null)
        {
            return;
        }

        var updatedConfigured = Math.Clamp(
            options.MaxConcurrentInferenceTasks,
            LlmProviderOptions.MinConcurrentInferenceTasks,
            LlmProviderOptions.MaxConcurrentInferenceTasksLimit);

        bool changed = false;
        lock (_stateLock)
        {
            if (_configuredWorkerCount != updatedConfigured)
            {
                _configuredWorkerCount = updatedConfigured;
                changed = true;
            }
        }

        if (changed)
        {
            try
            {
                RaiseConcurrencyChanged(GetSnapshot());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to publish concurrency snapshot after LlmProviderOptions reload.");
            }
        }
    }

    private void OnActiveTasksChanged(IReadOnlyList<ActiveTaskSummary> _)
    {
        SchedulePendingEvaluation();
    }

    private void OnActiveTaskChanged(ActiveTaskSummary? _)
    {
        SchedulePendingEvaluation();
    }

    private void SchedulePendingEvaluation()
    {
        if (Volatile.Read(ref _disposed) != 0 || _cancellationManager.IsHostShuttingDown)
        {
            return;
        }

        bool hasPending;
        lock (_stateLock)
        {
            hasPending = _pendingTargetWorkerCount.HasValue &&
                         (!_nextDeferredAttemptUtc.HasValue || DateTimeOffset.UtcNow >= _nextDeferredAttemptUtc.Value);
        }

        if (!hasPending)
        {
            return;
        }

        _ = Task.Run(TryExecutePendingIfIdleAsync);
    }

    private void EnsurePendingMonitorStarted()
    {
        lock (_stateLock)
        {
            if (_pendingMonitorCts != null && !_pendingMonitorCts.IsCancellationRequested)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _pendingMonitorCts = cts;
            _ = RunPendingMonitorAsync(cts);
        }
    }

    private void StopPendingMonitor()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _pendingMonitorCts;
            _pendingMonitorCts = null;
        }

        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogDebug(ex, "Pending concurrency monitor CTS was already disposed.");
            }
        }
    }

    private async Task RunPendingMonitorAsync(CancellationTokenSource cts)
    {
        try
        {
            using var timer = new PeriodicTimer(PendingPollInterval);
            while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
            {
                await TryExecutePendingIfIdleAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Normal cancellation when pending target is applied, cancelled, or manager is disposed.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected failure in deferred LLM inference concurrency monitor loop.");
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_pendingMonitorCts, cts))
                {
                    _pendingMonitorCts = null;
                }
            }
            cts.Dispose();
        }
    }

    internal async Task TryExecutePendingIfIdleAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_cancellationManager.IsHostShuttingDown)
        {
            StopPendingMonitor();
            return;
        }

        var acquired = false;
        LlmWorkerConcurrencySnapshot? eventSnapshot = null;
        Interlocked.Increment(ref _activeGateUsers);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            acquired = await _mutationGate.WaitAsync(0).ConfigureAwait(false);
            if (!acquired)
            {
                return;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_cancellationManager.IsHostShuttingDown)
            {
                StopPendingMonitor();
                return;
            }

            if (_ownershipStore.IsStandby)
            {
                return;
            }

            int? targetWorkerCount;
            string actor;
            DateTimeOffset? nextAttemptUtc;
            lock (_stateLock)
            {
                targetWorkerCount = _pendingTargetWorkerCount;
                actor = _pendingRequestedBy ?? Core.Domain.AuditActors.System;
                nextAttemptUtc = _nextDeferredAttemptUtc;
            }

            if (!targetWorkerCount.HasValue)
            {
                StopPendingMonitor();
                return;
            }

            if (nextAttemptUtc.HasValue && DateTimeOffset.UtcNow < nextAttemptUtc.Value)
            {
                return;
            }

            var (processingCount, enqueuedCount) = ReadLiveQueueCounts();
            if (processingCount > 0)
            {
                return;
            }

            var (_, appliedSnapshot) = await ApplyRecycleAndPersistLockedAsync(
                targetWorkerCount.Value,
                LlmConcurrencyChangeMode.ApplyWhenIdle,
                actor,
                enqueuedCount,
                s => eventSnapshot = s,
                _disposeCts.Token).ConfigureAwait(false);
            eventSnapshot = appliedSnapshot;
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "Deferred LLM inference concurrency evaluation skipped after disposal.");
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested || _cancellationManager.IsHostShuttingDown)
        {
            StopPendingMonitor();
        }
        catch (Exception ex)
        {
            // Only apply retry backoff if the pending target is still set (i.e. recycle failed before clearing pending).
            // If persistence failed after recycle succeeded, eventSnapshot is already populated and pending is already cleared.
            if (eventSnapshot == null)
            {
                eventSnapshot = RecordDeferredFailureAndMaybeAbort(ex);
            }
            else
            {
                _logger.LogError(ex, "Deferred LLM inference concurrency apply recycled server but failed to persist config.json; pending target was cleared.");
            }
        }
        finally
        {
            if (acquired)
            {
                ReleaseMutationGate();
            }
            ReleaseGateUser();
        }

        if (eventSnapshot != null)
        {
            RaiseConcurrencyChanged(eventSnapshot);
        }
    }

    private LlmWorkerConcurrencySnapshot? RecordDeferredFailureAndMaybeAbort(Exception ex)
    {
        bool shouldAbort;
        int failures;
        int? target;
        TimeSpan backoff = TimeSpan.Zero;

        lock (_stateLock)
        {
            if (!_pendingTargetWorkerCount.HasValue)
            {
                return null;
            }

            target = _pendingTargetWorkerCount;
            _consecutiveDeferredFailures++;
            failures = _consecutiveDeferredFailures;
            shouldAbort = failures >= MaxDeferredConsecutiveFailures;

            if (shouldAbort)
            {
                ClearPendingStateLocked();
            }
            else
            {
                var scale = Math.Pow(2, Math.Min(failures - 1, 10));
                var scaledMs = Math.Min(PendingPollInterval.TotalMilliseconds * scale, MaxDeferredBackoff.TotalMilliseconds);
                backoff = TimeSpan.FromMilliseconds(scaledMs);
                _nextDeferredAttemptUtc = DateTimeOffset.UtcNow + backoff;
            }
        }

        if (shouldAbort)
        {
            StopPendingMonitor();
            _logger.LogError(
                ex,
                "Deferred LLM inference concurrency scaling to {TargetWorkerCount} aborted after {Failures} consecutive failures.",
                target,
                failures);
            var (processingCount, enqueuedCount) = ReadLiveQueueCounts();
            lock (_stateLock)
            {
                return BuildSnapshotLocked(processingCount, enqueuedCount, _ownershipStore.IsStandby);
            }
        }

        _logger.LogWarning(
            ex,
            "Deferred LLM inference concurrency scaling to {TargetWorkerCount} failed (attempt {Failures}/{MaxFailures}); backing off for {BackoffMs}ms.",
            target,
            failures,
            MaxDeferredConsecutiveFailures,
            (int)backoff.TotalMilliseconds);
        return null;
    }

    private void ClearPendingStateLocked()
    {
        _pendingTargetWorkerCount = null;
        _pendingRequestedBy = null;
        _pendingRequestedAtUtc = null;
        _consecutiveDeferredFailures = 0;
        _nextDeferredAttemptUtc = null;
    }

    private (int ProcessingCount, int EnqueuedCount) ReadLiveQueueCounts()
    {
        var counts = _queueCountsProbe.GetInferenceQueueCounts();
        var activeTaskCount = _workerStateService.ActiveTaskIds.Count;
        return (Math.Max(counts.ProcessingJobCount, activeTaskCount), counts.EnqueuedJobCount);
    }

    private LlmWorkerConcurrencySnapshot BuildSnapshotLocked(int processingCount, int enqueuedCount, bool isStandby) =>
        new(
            ActiveWorkerCount: _activeWorkerCount,
            ConfiguredWorkerCount: _configuredWorkerCount,
            PendingTargetWorkerCount: _pendingTargetWorkerCount,
            ProcessingJobCount: processingCount,
            EnqueuedJobCount: enqueuedCount,
            CanApplyImmediately: !isStandby && processingCount == 0,
            IsStandby: isStandby,
            MinWorkerCount: LlmProviderOptions.MinConcurrentInferenceTasks,
            MaxWorkerCount: LlmProviderOptions.MaxConcurrentInferenceTasksLimit,
            PendingRequestedBy: _pendingRequestedBy,
            PendingRequestedAtUtc: _pendingRequestedAtUtc);

    private void EnsureNotStandby()
    {
        if (_ownershipStore.IsStandby)
        {
            var current = _ownershipStore.GetCurrent();
            throw new InstanceStandbyException(current.TargetPeerLabel, current.HandedOffAtUtc);
        }
    }

    private void EnsureNotShuttingDown()
    {
        if (_cancellationManager.IsHostShuttingDown)
        {
            throw new InvalidOperationException("Cannot change LLM inference concurrency while the host is shutting down.");
        }
    }

    private void ReleaseMutationGate()
    {
        try
        {
            _mutationGate.Release();
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "LLM concurrency mutation gate was already disposed.");
        }
    }

    private void ReleaseGateUser()
    {
        var remaining = Interlocked.Decrement(ref _activeGateUsers);
        if (remaining == 0 && Volatile.Read(ref _disposed) != 0)
        {
            try
            {
                _mutationGate.Dispose();
                _disposeCts.Dispose();
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogDebug(ex, "LLM concurrency synchronization primitives were already disposed.");
            }
        }
    }

    private void RaiseConcurrencyChanged(LlmWorkerConcurrencySnapshot snapshot)
    {
        var handlers = ConcurrencyChanged;
        if (handlers == null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<Action<LlmWorkerConcurrencySnapshot>>())
        {
            try
            {
                handler(snapshot);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Subscriber threw while handling ConcurrencyChanged notification.");
            }
        }
    }
}
