using NightCodeForge.Agents.Inference;

namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when a requested LLM inference worker count falls outside the allowed range
/// [<see cref="LlmProviderOptions.MinConcurrentInferenceTasks"/>, <see cref="LlmProviderOptions.MaxConcurrentInferenceTasksLimit"/>].
/// </summary>
public sealed class InvalidLlmWorkerCountException : ArgumentOutOfRangeException
{
    public int WorkerCount { get; }
    public int MinWorkerCount { get; }
    public int MaxWorkerCount { get; }

    public InvalidLlmWorkerCountException(int workerCount, int minWorkerCount, int maxWorkerCount)
        : base(
            nameof(workerCount),
            workerCount,
            $"LLM inference worker count must be between {minWorkerCount} and {maxWorkerCount} (received {workerCount}).")
    {
        WorkerCount = workerCount;
        MinWorkerCount = minWorkerCount;
        MaxWorkerCount = maxWorkerCount;
    }
}

/// <summary>
/// Thrown when an immediate LLM inference concurrency change is requested while one or more
/// inference jobs are actively processing.
/// </summary>
public sealed class LlmConcurrencyUpdateBlockedException : InvalidOperationException
{
    public int ProcessingJobCount { get; }
    public int EnqueuedJobCount { get; }

    public LlmConcurrencyUpdateBlockedException(int processingJobCount, int enqueuedJobCount)
        : base(
            $"Cannot resize LLM inference workers immediately while {processingJobCount} inference job(s) are actively processing " +
            $"({enqueuedJobCount} enqueued). Wait for active inference to finish or request deferred apply (applyWhenIdle=true).")
    {
        ProcessingJobCount = processingJobCount;
        EnqueuedJobCount = enqueuedJobCount;
    }
}

/// <summary>
/// Thrown when cancelling a pending deferred LLM inference concurrency change while none is queued.
/// </summary>
public sealed class NoPendingConcurrencyChangeException : InvalidOperationException
{
    public NoPendingConcurrencyChangeException()
        : base("There is no pending LLM inference concurrency change to cancel.")
    {
    }
}
