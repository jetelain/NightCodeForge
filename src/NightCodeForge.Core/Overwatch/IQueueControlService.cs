using Hangfire.Common;
using Hangfire.Storage.Monitoring;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Overwatch;

/// <summary>
/// Single Hangfire job entry projected for overwatch control-plane responses.
/// </summary>
public sealed record QueueJobEntry(
    string JobId,
    int TaskId,
    int? WorkspaceId,
    string TaskTitle,
    string StageId,
    string QueueName,
    int Priority,
    string Status,
    DateTime EnqueuedAtUtc,
    long AgeSeconds);

/// <summary>
/// Grouped snapshot of Hangfire queues including any draining legacy <c>llm-inference</c> jobs.
/// </summary>
public sealed record QueueControlSnapshot(
    DateTimeOffset CapturedAtUtc,
    IReadOnlyList<QueueJobEntry> Urgent,
    IReadOnlyList<QueueJobEntry> CodeReview,
    IReadOnlyList<QueueJobEntry> Implementation,
    IReadOnlyList<QueueJobEntry> TaskReview,
    IReadOnlyList<QueueJobEntry> Legacy,
    IReadOnlyList<QueueJobEntry> Utility,
    IReadOnlyList<QueueJobEntry> Processing,
    IReadOnlyList<QueueJobEntry> Failed);

/// <summary>
/// Raw Hangfire monitoring read used by <c>DevQueueService</c> so it does not hold
/// direct <see cref="Hangfire.JobStorage"/>, <see cref="Hangfire.IBackgroundJobClient"/>, or queue dependencies.
/// </summary>
public sealed record QueueRawSnapshot(
    JobList<EnqueuedJobDto> Urgent,
    JobList<EnqueuedJobDto> CodeReview,
    JobList<EnqueuedJobDto> Implementation,
    JobList<EnqueuedJobDto> TaskReview,
    JobList<EnqueuedJobDto> LegacyInference,
    JobList<EnqueuedJobDto> Default,
    JobList<ProcessingJobDto> Processing,
    JobList<FailedJobDto> Failed,
    IReadOnlySet<string> ActiveServerIds);

/// <summary>
/// Outcome of promoting a task's queued inference job to <c>llm-urgent</c>.
/// </summary>
public sealed record PromoteUrgentResult(
    int TaskId,
    string? JobId,
    string TargetQueue,
    bool AlreadyUrgent,
    string Message);

/// <summary>
/// Outcome of reordering waiting Hangfire inference jobs by priority and creation time.
/// </summary>
public sealed record QueueReorderResult(
    int ReorderedCount,
    int SkippedCount,
    string Message);

/// <summary>
/// Callback hooks used by <c>DevQueueService</c> when coordinating skip-registry updates during reorder.
/// </summary>
public sealed record QueueReorderCallbacks(
    Action<string, string, int, string, DateTime> OnSkipped,
    Action<string> OnClearedSkip);

/// <summary>
/// Cohesive Core contract for Hangfire queue inspection, urgent promotion, priority reordering,
/// and low-level job state transitions shared by Web UI, <c>/api/v1/queue</c>, and future Night Watch.
/// </summary>
public interface IQueueControlService
{
    Task<QueueControlSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);

    Task<PromoteUrgentResult> PromoteUrgentAsync(int taskId, string changedBy, CancellationToken cancellationToken);

    Task<QueueReorderResult> ReorderAsync(string changedBy, CancellationToken cancellationToken);

    // ---- Low-level Hangfire queue primitives reused by DevQueueService ----

    QueueRawSnapshot ReadRawSnapshot(int enqueuedLimit, int processingLimit, int failedLimit);

    bool MoveJobToUrgent(string jobId);

    string EnqueueUrgentTask(int taskId, DateTime? originalEnqueuedAtUtc);

    string EnqueueStageTask(int taskId, StageQueueTier tier, int priority, DateTime? originalEnqueuedAtUtc);

    bool DeleteJob(string jobId);

    bool DeleteEnqueuedJob(string jobId);

    bool RequeueJob(string jobId);

    string? GetJobParameter(string jobId, string name);

    Task<QueueReorderResult> ReorderWithCallbacksAsync(
        string changedBy,
        QueueReorderCallbacks callbacks,
        CancellationToken cancellationToken);
}
