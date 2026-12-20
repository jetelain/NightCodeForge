using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Outcome produced when attempting to recover a single active task.
/// </summary>
public enum ActiveTaskRecoveryOutcome
{
    Skipped,
    BlockedByPrerequisites,
    DeferredByPause,
    ReEnqueued
}

/// <summary>
/// Options governing recovery behavior for a single task.
/// </summary>
/// <param name="RecoverySource">Auditable source label included in logs and execution log entries.</param>
/// <param name="StaleJobIdToDelete">Optional Hangfire job ID to delete after blocked/paused cleanup or after re-enqueueing completes.</param>
/// <param name="DeleteExistingLastHangfireJobId">Whether to delete <see cref="ForgeTask.LastHangfireJobId"/> directly via <see cref="Workflow.ITaskJobQueue"/>.</param>
/// <param name="DeleteStaleJobViaQueue">Whether this service should call <see cref="Workflow.ITaskJobQueue.Delete"/> on <paramref name="StaleJobIdToDelete"/> (false when the caller owns deletion, e.g. via <c>IBackgroundJobClient</c>).</param>
public sealed record ActiveTaskRecoveryOptions(
    string RecoverySource,
    string? StaleJobIdToDelete = null,
    bool DeleteExistingLastHangfireJobId = false,
    bool DeleteStaleJobViaQueue = true);

/// <summary>
/// Result of recovering a single active task.
/// </summary>
/// <param name="Outcome">Outcome of the recovery attempt.</param>
/// <param name="StageId">Resolved workflow stage ID when applicable.</param>
/// <param name="NewJobId">Newly enqueued Hangfire job ID when <see cref="ActiveTaskRecoveryOutcome.ReEnqueued"/>.</param>
public sealed record ActiveTaskRecoveryResult(
    ActiveTaskRecoveryOutcome Outcome,
    string? StageId = null,
    string? NewJobId = null);

/// <summary>
/// Shared service consolidating active-task crash recovery, DAG prerequisite checks,
/// blocked-task cleanup, agentic conversation rehydration, deterministic metric reset,
/// pause deferral, and stage-tier priority re-enqueue across startup and runtime recovery paths.
/// </summary>
public interface IActiveTaskRecoveryService
{
    /// <summary>
    /// Returns true if the task has any prerequisite task whose status is not <see cref="TaskOverallStatus.Closed"/>.
    /// </summary>
    Task<bool> HasUnclosedPrerequisitesAsync(ForgeTask task, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears stale scheduling state (and deletes any stale Hangfire job reference) on a DAG-blocked task
    /// and transitions any dangling <see cref="StageExecutionStatus.Running"/> conversations to
    /// <see cref="StageExecutionStatus.Interrupted"/>.
    /// </summary>
    Task CleanupBlockedTaskAsync(
        ForgeTask task,
        string recoverySource,
        string? staleJobIdToDelete = null,
        bool deleteViaQueue = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Recovers all eligible active tasks (<see cref="TaskOverallStatus.Open"/>, legacy
    /// <see cref="TaskOverallStatus.Implemented"/>, and legacy <see cref="TaskOverallStatus.Reviewed"/>)
    /// that are not waiting for human input, ordered furthest-along first.
    /// </summary>
    Task<int> RecoverAllActiveTasksAsync(string recoverySource, CancellationToken cancellationToken = default);

    /// <summary>
    /// Recovers a single task that the caller has already locked and freshly loaded from persistence.
    /// </summary>
    Task<ActiveTaskRecoveryResult> RecoverSingleTaskAsync(
        ForgeTask task,
        ActiveTaskRecoveryOptions options,
        CancellationToken cancellationToken = default);
}
