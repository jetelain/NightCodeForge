using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Core.Concurrency;

/// <summary>
/// Mode requested when updating flat LLM inference worker concurrency.
/// </summary>
public enum LlmConcurrencyChangeMode
{
    Immediate,
    ApplyWhenIdle
}

/// <summary>
/// Outcome status of a concurrency change request.
/// </summary>
public enum LlmConcurrencyChangeStatus
{
    Applied,
    Pending
}

/// <summary>
/// Point-in-time snapshot of live and configured flat LLM inference worker concurrency.
/// </summary>
public sealed record LlmWorkerConcurrencySnapshot(
    int ActiveWorkerCount,
    int ConfiguredWorkerCount,
    int? PendingTargetWorkerCount,
    int ProcessingJobCount,
    int EnqueuedJobCount,
    bool CanApplyImmediately,
    bool IsStandby,
    int MinWorkerCount,
    int MaxWorkerCount,
    string? PendingRequestedBy = null,
    DateTimeOffset? PendingRequestedAtUtc = null);

/// <summary>
/// Result returned when applying or queueing a concurrency change.
/// </summary>
public sealed record LlmConcurrencyChangeResult(
    LlmConcurrencyChangeStatus Status,
    int PreviousWorkerCount,
    int TargetWorkerCount,
    LlmConcurrencyChangeMode Mode,
    LlmWorkerConcurrencySnapshot Snapshot,
    string Message);

/// <summary>
/// Result returned when cancelling a pending deferred concurrency change.
/// </summary>
public sealed record LlmConcurrencyCancelResult(
    bool Cancelled,
    int? CancelledTargetWorkerCount,
    LlmWorkerConcurrencySnapshot Snapshot,
    string Message);

/// <summary>
/// Strict validation helpers for flat LLM inference worker counts (1..16).
/// </summary>
public static class LlmWorkerConcurrencyValidation
{
    public static int ValidateWorkerCount(int workerCount)
    {
        if (workerCount < LlmProviderOptions.MinConcurrentInferenceTasks ||
            workerCount > LlmProviderOptions.MaxConcurrentInferenceTasksLimit)
        {
            throw new InvalidLlmWorkerCountException(
                workerCount,
                LlmProviderOptions.MinConcurrentInferenceTasks,
                LlmProviderOptions.MaxConcurrentInferenceTasksLimit);
        }

        return workerCount;
    }
}

/// <summary>
/// Manages restart-free live scaling of the flat <c>NCF-LLM-Inference-Worker</c> Hangfire server pool.
/// </summary>
public interface ILlmWorkerConcurrencyManager
{
    /// <summary>
    /// Returns the current live concurrency snapshot including active, configured, pending, processing, and enqueued counts.
    /// </summary>
    LlmWorkerConcurrencySnapshot GetSnapshot();

    /// <summary>
    /// Requests a live concurrency change to <paramref name="workerCount"/> (strictly 1..16).
    /// When <paramref name="applyWhenIdle"/> is <see langword="false"/> and inference jobs are actively processing,
    /// throws <see cref="LlmConcurrencyUpdateBlockedException"/> without mutating the running server.
    /// </summary>
    Task<LlmConcurrencyChangeResult> RequestConcurrencyChangeAsync(
        int workerCount,
        bool applyWhenIdle,
        string changedBy,
        CancellationToken cancellationToken);

    /// <summary>
    /// Cancels a pending deferred concurrency change without modifying the running worker count or configuration file.
    /// Throws <see cref="NoPendingConcurrencyChangeException"/> when no change is pending.
    /// </summary>
    Task<LlmConcurrencyCancelResult> CancelPendingChangeAsync(
        string changedBy,
        CancellationToken cancellationToken);

    /// <summary>
    /// Fired whenever active, configured, or pending concurrency state changes.
    /// </summary>
    event Action<LlmWorkerConcurrencySnapshot>? ConcurrencyChanged;
}
