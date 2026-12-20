namespace NightCodeForge.Core.Services;

/// <summary>
/// Periodic runtime service that detects runnable tasks orphaned without an active Hangfire job
/// (e.g. after in-process Hangfire server restarts, sleep/resume cycles, or expired/purged jobs)
/// and safely rehydrates and re-enqueues them using shared active-task recovery logic.
/// </summary>
public interface IRuntimeOrphanTaskReconciliationService
{
    /// <summary>
    /// Scans active runnable tasks, clears stale job state on DAG-blocked tasks, and safely
    /// rehydrates and re-enqueues unblocked orphaned tasks. Returns the number of re-enqueued tasks.
    /// </summary>
    Task<int> ReconcileOrphanedTasksAsync(CancellationToken cancellationToken = default);
}
