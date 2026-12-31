using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Web.Tests.Fixtures;

public sealed class FakeLlmWorkerConcurrencyManager : ILlmWorkerConcurrencyManager
{
    private int _activeWorkerCount;
    private int _configuredWorkerCount;
    private int? _pendingTargetWorkerCount;
    private string? _pendingRequestedBy;
    private DateTimeOffset? _pendingRequestedAtUtc;
    private int _processingJobCount;
    private int _enqueuedJobCount;
    private bool _isStandby;

    public FakeLlmWorkerConcurrencyManager(int initialWorkerCount = 1)
    {
        _activeWorkerCount = initialWorkerCount;
        _configuredWorkerCount = initialWorkerCount;
    }

    public int RequestCallCount { get; private set; }
    public int? LastRequestedWorkerCount { get; private set; }
    public bool? LastRequestedApplyWhenIdle { get; private set; }
    public string? LastChangedBy { get; private set; }
    public int CancelCallCount { get; private set; }

    public event Action<LlmWorkerConcurrencySnapshot>? ConcurrencyChanged;

    public void SetState(
        int? active = null,
        int? configured = null,
        int? processing = null,
        int? enqueued = null,
        int? pendingTarget = null,
        bool clearPending = false,
        bool? isStandby = null)
    {
        if (active.HasValue) _activeWorkerCount = active.Value;
        if (configured.HasValue) _configuredWorkerCount = configured.Value;
        if (processing.HasValue) _processingJobCount = processing.Value;
        if (enqueued.HasValue) _enqueuedJobCount = enqueued.Value;
        if (clearPending)
        {
            _pendingTargetWorkerCount = null;
            _pendingRequestedBy = null;
            _pendingRequestedAtUtc = null;
        }
        else if (pendingTarget.HasValue)
        {
            _pendingTargetWorkerCount = pendingTarget.Value;
            _pendingRequestedBy = "User";
            _pendingRequestedAtUtc = DateTimeOffset.UtcNow;
        }
        if (isStandby.HasValue) _isStandby = isStandby.Value;

        ConcurrencyChanged?.Invoke(GetSnapshot());
    }

    public LlmWorkerConcurrencySnapshot GetSnapshot() => new(
        ActiveWorkerCount: _activeWorkerCount,
        ConfiguredWorkerCount: _configuredWorkerCount,
        PendingTargetWorkerCount: _pendingTargetWorkerCount,
        ProcessingJobCount: _processingJobCount,
        EnqueuedJobCount: _enqueuedJobCount,
        CanApplyImmediately: !_isStandby && _processingJobCount == 0,
        IsStandby: _isStandby,
        MinWorkerCount: LlmProviderOptions.MinConcurrentInferenceTasks,
        MaxWorkerCount: LlmProviderOptions.MaxConcurrentInferenceTasksLimit,
        PendingRequestedBy: _pendingRequestedBy,
        PendingRequestedAtUtc: _pendingRequestedAtUtc);

    public Task<LlmConcurrencyChangeResult> RequestConcurrencyChangeAsync(
        int workerCount,
        bool applyWhenIdle,
        string changedBy,
        CancellationToken cancellationToken)
    {
        LlmWorkerConcurrencyValidation.ValidateWorkerCount(workerCount);
        if (_isStandby)
        {
            throw new InstanceStandbyException("peer", DateTimeOffset.UtcNow);
        }

        RequestCallCount++;
        LastRequestedWorkerCount = workerCount;
        LastRequestedApplyWhenIdle = applyWhenIdle;
        LastChangedBy = changedBy;

        var mode = applyWhenIdle ? LlmConcurrencyChangeMode.ApplyWhenIdle : LlmConcurrencyChangeMode.Immediate;
        var previous = _activeWorkerCount;

        if (_processingJobCount == 0)
        {
            _activeWorkerCount = workerCount;
            _configuredWorkerCount = workerCount;
            _pendingTargetWorkerCount = null;
            _pendingRequestedBy = null;
            _pendingRequestedAtUtc = null;
            var snapshot = GetSnapshot();
            ConcurrencyChanged?.Invoke(snapshot);
            return Task.FromResult(new LlmConcurrencyChangeResult(
                LlmConcurrencyChangeStatus.Applied,
                previous,
                workerCount,
                mode,
                snapshot,
                $"Inference worker concurrency scaled from {previous} to {workerCount} without restart."));
        }

        if (!applyWhenIdle)
        {
            throw new LlmConcurrencyUpdateBlockedException(_processingJobCount, _enqueuedJobCount);
        }

        _pendingTargetWorkerCount = workerCount;
        _pendingRequestedBy = changedBy;
        _pendingRequestedAtUtc = DateTimeOffset.UtcNow;
        var pendingSnapshot = GetSnapshot();
        ConcurrencyChanged?.Invoke(pendingSnapshot);
        return Task.FromResult(new LlmConcurrencyChangeResult(
            LlmConcurrencyChangeStatus.Pending,
            previous,
            workerCount,
            mode,
            pendingSnapshot,
            $"Queued inference worker scaling from {previous} to {workerCount} once {_processingJobCount} active job(s) finish."));
    }

    public Task<LlmConcurrencyCancelResult> CancelPendingChangeAsync(string changedBy, CancellationToken cancellationToken)
    {
        if (_isStandby)
        {
            throw new InstanceStandbyException("peer", DateTimeOffset.UtcNow);
        }

        if (!_pendingTargetWorkerCount.HasValue)
        {
            throw new NoPendingConcurrencyChangeException();
        }

        CancelCallCount++;
        var cancelled = _pendingTargetWorkerCount.Value;
        _pendingTargetWorkerCount = null;
        _pendingRequestedBy = null;
        _pendingRequestedAtUtc = null;
        var snapshot = GetSnapshot();
        ConcurrencyChanged?.Invoke(snapshot);
        return Task.FromResult(new LlmConcurrencyCancelResult(
            true,
            cancelled,
            snapshot,
            $"Cancelled pending inference worker scaling to {cancelled}; running at {_activeWorkerCount}."));
    }
}
