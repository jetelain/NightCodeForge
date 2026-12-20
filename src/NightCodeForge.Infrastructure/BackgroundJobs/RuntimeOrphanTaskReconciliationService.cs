using Hangfire;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Infrastructure.BackgroundJobs;

/// <summary>
/// Recurring runtime reconciler that detects runnable tasks orphaned without an active Hangfire job
/// and safely rehydrates and re-enqueues them using <see cref="IActiveTaskRecoveryService"/>.
/// </summary>
public sealed class RuntimeOrphanTaskReconciliationService : IRuntimeOrphanTaskReconciliationService
{
    public const string RecurringJobId = "runtime-orphan-task-reconciliation";
    public const string CronSchedule = "* * * * *";
    public const int ConcurrentTimeoutSeconds = 30;
    public const string RecoverySourceLabel = "Runtime orphan reconciliation";

    private const string PhaseEntry = "entry";
    private const string PhaseLoop = "loop";

    private static readonly TaskOverallStatus[] ActiveStatuses =
    [
        TaskOverallStatus.Open,
        TaskOverallStatus.Implemented,
        TaskOverallStatus.Reviewed
    ];

    private readonly ITaskRepository _taskRepository;
    private readonly IActiveTaskRecoveryService _activeTaskRecoveryService;
    private readonly IWorkspaceLockProvider _lockProvider;
    private readonly ITaskJobQueue _jobQueue;
    private readonly IOperationsControlService _operationsControlService;
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly ILogger<RuntimeOrphanTaskReconciliationService> _logger;

    public RuntimeOrphanTaskReconciliationService(
        ITaskRepository taskRepository,
        IActiveTaskRecoveryService activeTaskRecoveryService,
        IWorkspaceLockProvider lockProvider,
        ITaskJobQueue jobQueue,
        IOperationsControlService operationsControlService,
        IInstanceOwnershipStore ownershipStore,
        ILogger<RuntimeOrphanTaskReconciliationService> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _activeTaskRecoveryService = activeTaskRecoveryService ?? throw new ArgumentNullException(nameof(activeTaskRecoveryService));
        _lockProvider = lockProvider ?? throw new ArgumentNullException(nameof(lockProvider));
        _jobQueue = jobQueue ?? throw new ArgumentNullException(nameof(jobQueue));
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Registers or updates the recurring Hangfire job for runtime orphan task reconciliation on <see cref="HangfireQueues.Default"/>.
    /// </summary>
    public static void RegisterRecurringJob(IRecurringJobManager recurringJobManager)
    {
        ArgumentNullException.ThrowIfNull(recurringJobManager);

        recurringJobManager.AddOrUpdate<IRuntimeOrphanTaskReconciliationService>(
            RecurringJobId,
            HangfireQueues.Default,
            service => service.ReconcileOrphanedTasksAsync(CancellationToken.None),
            CronSchedule,
            new RecurringJobOptions
            {
                TimeZone = TimeZoneInfo.Utc
            });
    }

    /// <inheritdoc />
    [DisableConcurrentExecution(timeoutInSeconds: ConcurrentTimeoutSeconds)]
    public async Task<int> ReconcileOrphanedTasksAsync(CancellationToken cancellationToken = default)
    {
        if (ShouldSkip(PhaseEntry))
        {
            return 0;
        }

        var lockedTaskKeys = _lockProvider.GetActiveLocks()
            .Where(l => l.TaskId.HasValue && l.TaskId.Value > 0)
            .Select(l => (l.WorkspaceId, TaskId: l.TaskId!.Value))
            .ToHashSet();

        var candidates = new List<ForgeTask>();
        var seenTaskIds = new HashSet<int>();

        foreach (var status in ActiveStatuses)
        {
            var tasks = await _taskRepository.GetByStatusAsync(status, cancellationToken);
            foreach (var task in tasks.Where(t => t.IsRunnable() && seenTaskIds.Add(t.Id)))
            {
                candidates.Add(task);
            }
        }

        if (candidates.Count == 0)
        {
            return 0;
        }

        var orderedCandidates = candidates
            .OrderBy(t => t.Priority)
            .ThenByDescending(t => t.MaxExecutedStageOrder)
            .ThenBy(t => t.UpdatedAt)
            .ToList();

        var reconciledCount = 0;

        foreach (var candidate in orderedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ShouldSkip(PhaseLoop))
            {
                break;
            }

            if (lockedTaskKeys.Contains((candidate.WorkspaceId, candidate.Id)))
            {
                continue;
            }

            try
            {
                var isBlocked = candidate.Status == TaskOverallStatus.Open
                    && await _activeTaskRecoveryService.HasUnclosedPrerequisitesAsync(candidate, cancellationToken);

                if (!isBlocked && _jobQueue.IsJobActive(candidate.LastHangfireJobId))
                {
                    continue;
                }

                // For blocked tasks with no stale job reference and no deferred flag, skip locking unless dangling Running conversations might exist.
                if (isBlocked && string.IsNullOrWhiteSpace(candidate.LastHangfireJobId) && !candidate.IsDeferredByPause)
                {
                    var convs = await _taskRepository.GetConversationsAsync(candidate.Id, cancellationToken) ?? Array.Empty<Conversation>();
                    if (!convs.Any(c => c.Status == StageExecutionStatus.Running))
                    {
                        continue;
                    }
                }

                if (!_lockProvider.TryAcquireTaskLock(candidate.WorkspaceId, candidate.Id, out var lockReleaser))
                {
                    continue;
                }

                using (lockReleaser)
                {
                    if (ShouldSkip(PhaseLoop))
                    {
                        break;
                    }

                    var freshTask = await _taskRepository.GetByIdAsync(candidate.Id, cancellationToken);
                    if (freshTask == null || !freshTask.IsRunnable())
                    {
                        continue;
                    }

                    var freshIsBlocked = freshTask.Status == TaskOverallStatus.Open
                        && await _activeTaskRecoveryService.HasUnclosedPrerequisitesAsync(freshTask, cancellationToken);

                    if (freshIsBlocked)
                    {
                        await _activeTaskRecoveryService.CleanupBlockedTaskAsync(
                            freshTask,
                            RecoverySourceLabel,
                            cancellationToken: cancellationToken);
                        continue;
                    }

                    if (_jobQueue.IsJobActive(freshTask.LastHangfireJobId))
                    {
                        continue;
                    }

                    var recoveryResult = await _activeTaskRecoveryService.RecoverSingleTaskAsync(
                        freshTask,
                        new ActiveTaskRecoveryOptions(
                            RecoverySource: RecoverySourceLabel,
                            StaleJobIdToDelete: null,
                            DeleteExistingLastHangfireJobId: false,
                            DeleteStaleJobViaQueue: true),
                        cancellationToken);

                    if (recoveryResult.Outcome == ActiveTaskRecoveryOutcome.ReEnqueued)
                    {
                        reconciledCount++;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Runtime orphan reconciliation failed for Task #{TaskId}.", candidate.Id);
            }
        }

        if (reconciledCount > 0)
        {
            _logger.LogInformation("Runtime orphan reconciliation re-enqueued {Count} task(s).", reconciledCount);
        }

        return reconciledCount;
    }

    private bool ShouldSkip(string phase)
    {
        if (_ownershipStore.IsStandby)
        {
            _logger.LogDebug("Skipping runtime orphan task reconciliation ({Phase}): instance is in Standby mode.", phase);
            return true;
        }

        if (_operationsControlService.IsPaused)
        {
            _logger.LogDebug("Skipping runtime orphan task reconciliation ({Phase}): global operations are currently paused.", phase);
            return true;
        }

        return false;
    }
}
