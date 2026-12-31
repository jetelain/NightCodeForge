using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Service implementing dev-queue observability, task reprioritization,
/// job cancellation, and concurrency lock inspection.
/// Delegates Hangfire queue primitives to <see cref="IQueueControlService"/>.
/// </summary>
public class DevQueueService : IDevQueueService
{
    private const int EnqueuedJobsSnapshotLimit = 100;
    private const int ProcessingJobsSnapshotLimit = 50;
    private const int FailedJobsSnapshotLimit = 50;
    private const int StaleProcessingPurgeLimit = 100;
    private const string ProcessingQueueName = QueuedJobItem.ProcessingQueueName;
    private const string ProcessingFallbackStage = "Processing";
    private const string RunningJobStatus = "Running";

    private readonly IWorkspaceLockProvider _lockProvider;
    private readonly IQueueControlService _queueControl;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ITaskCancellationManager _cancellationManager;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IDevQueueSkippedJobRegistry _skippedJobRegistry;
    private readonly ITaskOrchestrator _taskOrchestrator;
    private readonly ILogger<DevQueueService> _logger;

    public DevQueueService(
        IWorkspaceLockProvider lockProvider,
        IQueueControlService queueControl,
        IServiceScopeFactory scopeFactory,
        ITaskCancellationManager cancellationManager,
        IWorkspacePathResolver pathResolver,
        IDevQueueSkippedJobRegistry skippedJobRegistry,
        ITaskOrchestrator taskOrchestrator,
        ILogger<DevQueueService> logger)
    {
        _lockProvider = lockProvider ?? throw new ArgumentNullException(nameof(lockProvider));
        _queueControl = queueControl ?? throw new ArgumentNullException(nameof(queueControl));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _cancellationManager = cancellationManager ?? throw new ArgumentNullException(nameof(cancellationManager));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _skippedJobRegistry = skippedJobRegistry ?? throw new ArgumentNullException(nameof(skippedJobRegistry));
        _taskOrchestrator = taskOrchestrator ?? throw new ArgumentNullException(nameof(taskOrchestrator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<DevQueueSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var activeLocks = _lockProvider.GetActiveLocks();

        var mapped = MappedEnqueuedAndFailedJobs.CreateEmpty();
        var processingJobs = new List<QueuedJobItem>();

        try
        {
            var rawSnapshot = _queueControl.ReadRawSnapshot(
                EnqueuedJobsSnapshotLimit,
                ProcessingJobsSnapshotLimit,
                FailedJobsSnapshotLimit);

            var raw = new RawHangfireQueueSnapshot(
                rawSnapshot.Urgent,
                rawSnapshot.CodeReview,
                rawSnapshot.Implementation,
                rawSnapshot.TaskReview,
                rawSnapshot.LegacyInference,
                rawSnapshot.Default,
                rawSnapshot.Processing,
                rawSnapshot.Failed);

            var taskIds = DevQueueMappingHelper.CollectTaskIds(raw);
            var taskLookup = await LoadTasksAsync(taskIds, cancellationToken);

            mapped = DevQueueMappingHelper.MapEnqueuedAndFailedJobs(raw, taskLookup);
            processingJobs.AddRange(await MapProcessingAsync(raw.Processing, taskLookup, rawSnapshot.ActiveServerIds, cancellationToken));

            // Clean up any skipped jobs that are no longer present in Hangfire queues
            _skippedJobRegistry.PruneActiveJobIds(DevQueueMappingHelper.CollectEnqueuedJobIds(raw));
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "JobStorage was disposed while querying Hangfire monitoring API.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to query Hangfire monitoring API");
        }

        return new DevQueueSnapshot(
            mapped.Urgent,
            mapped.CodeReview,
            mapped.Implementation,
            mapped.TaskReview,
            mapped.Inference,
            mapped.Utility,
            processingJobs,
            mapped.Failed,
            activeLocks,
            _skippedJobRegistry.GetSkippedJobs());
    }

    public async Task<bool> PromoteToUrgentAsync(string jobId, int taskId, CancellationToken cancellationToken = default)
    {
        try
        {
            if (taskId > 0)
            {
                await EnsureTaskPriorityEscalatedAsync(taskId, cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _queueControl.MoveJobToUrgent(jobId);
                _logger.LogInformation("Promoted Hangfire job {JobId} for Task #{TaskId} to llm-urgent", jobId, taskId);
                return true;
            }

            if (taskId > 0)
            {
                _queueControl.EnqueueUrgentTask(taskId, originalEnqueuedAtUtc: null);
                _logger.LogInformation("Enqueued Task #{TaskId} directly to llm-urgent", taskId);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to promote job {JobId} for Task #{TaskId} to llm-urgent", jobId, taskId);
            return false;
        }
    }

    public async Task<bool> PromoteToUrgentAsync(int taskId, CancellationToken cancellationToken = default)
    {
        if (taskId <= 0) return false;

        try
        {
            var snapshot = await GetSnapshotAsync(cancellationToken);
            var queuedJob = snapshot.CodeReviewJobs.FirstOrDefault(j => j.TaskId == taskId)
                         ?? snapshot.ImplementationJobs.FirstOrDefault(j => j.TaskId == taskId)
                         ?? snapshot.TaskReviewJobs.FirstOrDefault(j => j.TaskId == taskId)
                         ?? snapshot.InferenceJobs.FirstOrDefault(j => j.TaskId == taskId)
                         ?? snapshot.UtilityJobs.FirstOrDefault(j => j.TaskId == taskId);

            if (queuedJob != null && !string.IsNullOrWhiteSpace(queuedJob.JobId))
            {
                return await PromoteToUrgentAsync(queuedJob.JobId, taskId, cancellationToken);
            }

            if (snapshot.UrgentJobs.Any(j => j.TaskId == taskId))
            {
                await EnsureTaskPriorityEscalatedAsync(taskId, cancellationToken);
                return true;
            }

            // Task is not currently queued in Hangfire (e.g. Suggested, DAG-blocked, or Closed).
            // Escalate DB priority, but do not enqueue to workers to avoid bypassing triage/DAG rules.
            await EnsureTaskPriorityEscalatedAsync(taskId, cancellationToken);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to query snapshot when resolving job for Task #{TaskId}", taskId);
            return false;
        }
    }

    private async Task EnsureTaskPriorityEscalatedAsync(int taskId, CancellationToken cancellationToken)
    {
        if (taskId <= 0) return;

        using var scope = _scopeFactory.CreateScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
        var task = await taskRepo.GetByIdAsync(taskId, cancellationToken);
        if (task != null && task.Priority != TaskPriority.Critical)
        {
            var oldPriority = task.Priority;
            task.Priority = TaskPriority.Critical;
            task.UpdatedAt = DateTime.UtcNow;

            await taskRepo.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: AuditActors.User,
                reason: $"Updated Priority from P{oldPriority} to P{TaskPriority.Critical} (llm-urgent promotion)",
                cancellationToken: cancellationToken);

            var workspaceRepo = scope.ServiceProvider.GetService<IWorkspaceRepository>();
            var markdownSync = scope.ServiceProvider.GetService<ITaskMarkdownSyncService>();
            if (workspaceRepo != null && markdownSync != null)
            {
                var workspace = await workspaceRepo.GetByIdAsync(task.WorkspaceId, cancellationToken);
                if (workspace != null && !string.IsNullOrWhiteSpace(workspace.RepositoryPath))
                {
                    var deps = await taskRepo.GetDependenciesAsync(task.Id, cancellationToken);
                    await markdownSync.SyncTaskToDiskAsync(task, workspace.RepositoryPath, deps, cancellationToken: cancellationToken);
                    _logger.LogInformation("Synced promoted task markdown to disk for Task #{TaskId}", taskId);
                }
            }
        }
    }

    public async Task<bool> CancelJobAsync(string jobId, int? taskId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _queueControl.DeleteJob(jobId);
                _skippedJobRegistry.RemoveSkippedJob(jobId);
                _logger.LogInformation("Cancelled Hangfire job {JobId}", jobId);
            }

            if (taskId.HasValue && taskId.Value > 0)
            {
                try
                {
                    await _taskOrchestrator.CancelTaskAsync(
                        taskId.Value,
                        reason: "Job cancelled via DevQueue",
                        changedBy: AuditActors.User,
                        cancellationToken: cancellationToken);
                }
                catch (TaskNotFoundException ex)
                {
                    _cancellationManager.Cancel(taskId.Value);
                    _logger.LogDebug(ex, "Task #{TaskId} not found when cancelling Hangfire job {JobId}.", taskId.Value, jobId);
                }
                catch (InvalidOperationException ex)
                {
                    // Task already in a terminal state (Closed / Rejected / Cancelled); Hangfire job cleanup already ran.
                    _cancellationManager.Cancel(taskId.Value);
                    _logger.LogDebug(ex, "Task #{TaskId} already terminal when cancelling Hangfire job {JobId}.", taskId.Value, jobId);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cancel job {JobId} for Task #{TaskId}", jobId, taskId);
            return false;
        }
    }

    public async Task<bool> RequeueJobAsync(string jobId, int? taskId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _queueControl.RequeueJob(jobId);
                _logger.LogInformation("Requeued Hangfire job {JobId}", jobId);
                return true;
            }

            if (taskId.HasValue && taskId.Value > 0)
            {
                using var scope = _scopeFactory.CreateScope();
                var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
                var pipelineProvider = scope.ServiceProvider.GetRequiredService<IWorkflowPipelineProvider>();
                var task = await taskRepo.GetByIdAsync(taskId.Value, cancellationToken);
                if (task != null)
                {
                    var pipeline = await pipelineProvider.GetPipelineAsync(task, cancellationToken);
                    var stage = (!string.IsNullOrWhiteSpace(task.CurrentStageId) ? pipeline.GetStage(task.CurrentStageId) : null)
                        ?? pipeline.InitialStage
                        ?? throw new InvalidOperationException($"Task #{task.Id} has no initial or active stage.");

                    task.IsDeferredByPause = false;
                    var newJobId = _queueControl.EnqueueStageTask(task.Id, stage.QueueTier, task.Priority, originalEnqueuedAtUtc: null);
                    task.LastHangfireJobId = newJobId;
                    await taskRepo.UpdateAsync(task, cancellationToken: cancellationToken);
                    _logger.LogInformation("Re-enqueued Task #{TaskId} to stage tier {Tier} (JobId: {JobId})", taskId.Value, stage.QueueTier, newJobId);
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to requeue job {JobId} for Task #{TaskId}", jobId, taskId);
            return false;
        }
    }

    public async Task<bool> EmergencyReleaseLockAsync(int workspaceId, int? taskId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var released = _lockProvider.EmergencyRelease(workspaceId, taskId);

            using var scope = _scopeFactory.CreateScope();
            var workspaceRepo = scope.ServiceProvider.GetRequiredService<IWorkspaceRepository>();
            var workspace = await workspaceRepo.GetByIdAsync(workspaceId, cancellationToken);
            if (workspace != null)
            {
                if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath))
                {
                    GitLockPurgeHelper.PurgeDanglingLocks(workspace.RepositoryPath, workspaceId, _pathResolver, _logger);
                }

                if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
                {
                    GitLockPurgeHelper.PurgeDanglingLocks(workspace.Ext4MirrorPath, workspaceId, _pathResolver, _logger, workspace.WslDistribution);
                }
            }

            return released;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error executing emergency release for Workspace #{WorkspaceId}", workspaceId);
            return false;
        }
    }

    public Task<bool> RetryCurrentStageAsync(int taskId, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Delegating stage retry for Task #{TaskId} to TaskOrchestrator", taskId);
        return _taskOrchestrator.RestartCurrentStageAsync(
            taskId,
            new StageRestartOptions(
                ChangedBy: AuditActors.User,
                Reason: "Rescheduled task execution via DevQueue",
                RecoveryHint: null,
                PurgeGitLocks: false,
                RecreateContainer: false,
                ReleaseSessionAffinity: true,
                ResetRetryCounters: true),
            cancellationToken);
    }

    public async Task<bool> RestartPipelineAsync(
        int taskId,
        TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Delegating pipeline restart for Task #{TaskId} (Mode: {GitMode}) to TaskOrchestrator", taskId, gitMode);
        return await _taskOrchestrator.RestartTaskPipelineAsync(taskId, gitMode, cancellationToken);
    }

    public async Task<int> ReorderInferenceQueueByPriorityAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await PurgeStaleProcessingJobsAsync(cancellationToken);

            var callbacks = new QueueReorderCallbacks(
                OnSkipped: (jobId, queue, taskId, reason, enqueuedAt) =>
                    _skippedJobRegistry.RecordSkippedJob(new SkippedJobItem(jobId, queue, taskId, reason, enqueuedAt)),
                OnClearedSkip: jobId => _skippedJobRegistry.RemoveSkippedJob(jobId));

            var result = await _queueControl.ReorderWithCallbacksAsync(AuditActors.User, callbacks, cancellationToken);
            return result.ReorderedCount;
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogDebug(ex, "JobStorage was disposed while reordering inference queue.");
            return 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reorder inference queue by priority: {Message}", ex.Message);
            throw;
        }
    }

    private async Task<Dictionary<int, ForgeTask>> LoadTasksAsync(IEnumerable<int> taskIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, ForgeTask>();
        var idList = taskIds.Where(id => id > 0).Distinct().ToList();
        if (idList.Count == 0)
        {
            return result;
        }

        using var scope = _scopeFactory.CreateScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();

        var tasks = await taskRepo.GetByIdsAsync(idList, cancellationToken);
        foreach (var task in tasks)
        {
            result[task.Id] = task;
        }

        return result;
    }

    private async Task PurgeStaleProcessingJobsAsync(CancellationToken cancellationToken)
    {
        var rawSnapshot = _queueControl.ReadRawSnapshot(0, StaleProcessingPurgeLimit, 0);
        if (rawSnapshot.Processing == null || rawSnapshot.Processing.Count == 0)
        {
            return;
        }

        var procTaskIds = new HashSet<int>();
        DevQueueMappingHelper.ExtractTaskIdsFromProcessing(rawSnapshot.Processing, procTaskIds);
        var procTasks = await LoadTasksAsync(procTaskIds, cancellationToken);
        _ = await MapProcessingAsync(rawSnapshot.Processing, procTasks, rawSnapshot.ActiveServerIds, cancellationToken);
    }

    private async Task<List<QueuedJobItem>> MapProcessingAsync(
        Hangfire.Storage.Monitoring.JobList<Hangfire.Storage.Monitoring.ProcessingJobDto> jobs,
        IReadOnlyDictionary<int, ForgeTask> tasks,
        IReadOnlySet<string> activeServerIds,
        CancellationToken cancellationToken)
    {
        var result = new List<QueuedJobItem>();
        var seenTaskIds = new HashSet<int>();
        foreach (var (key, dto) in jobs)
        {
            if (dto == null || !dto.InProcessingState)
            {
                continue;
            }

            var (taskId, fallbackTitle, fallbackStage) = DevQueueMappingHelper.ParseJobInfo(dto.Job);
            var isServerDead = activeServerIds.Count > 0
                && !string.IsNullOrWhiteSpace(dto.ServerId)
                && !activeServerIds.Contains(dto.ServerId);

            if (isServerDead)
            {
                await HandleDeadServerProcessingJobAsync(key, taskId, dto.ServerId, tasks, cancellationToken);
                continue;
            }

            var isFromActiveServer = activeServerIds.Count > 0
                && !string.IsNullOrWhiteSpace(dto.ServerId)
                && activeServerIds.Contains(dto.ServerId);

            var title = fallbackTitle;
            var stage = fallbackStage;
            var priority = TaskPriority.Normal;

            if (taskId > 0)
            {
                if (!tasks.TryGetValue(taskId, out var task) || task == null)
                {
                    if (!isFromActiveServer)
                    {
                        TryDeleteStaleProcessingJob(key, taskId, "Task not found in repository");
                    }
                    continue;
                }

                if (!task.IsRunnable())
                {
                    if (!isFromActiveServer)
                    {
                        TryDeleteStaleProcessingJob(
                            key,
                            taskId,
                            $"Task status '{task.Status}' (WaitingForHuman={task.IsWaitingForHuman}, DeferredByPause={task.IsDeferredByPause}) is not runnable");
                    }
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId)
                    && !string.IsNullOrWhiteSpace(key)
                    && !string.Equals(task.LastHangfireJobId, key, StringComparison.Ordinal))
                {
                    if (!isFromActiveServer)
                    {
                        TryDeleteStaleProcessingJob(
                            key,
                            taskId,
                            $"Superseded by newer Hangfire job '{task.LastHangfireJobId}'");
                    }
                    continue;
                }

                if (!seenTaskIds.Add(taskId))
                {
                    continue;
                }

                title = task.Title;
                stage = !string.IsNullOrWhiteSpace(task.CurrentStageId) ? task.CurrentStageId : ProcessingFallbackStage;
                priority = task.Priority;
            }

            result.Add(new QueuedJobItem(
                key,
                ProcessingQueueName,
                taskId,
                title,
                stage,
                dto.StartedAt ?? DateTime.UtcNow,
                RunningJobStatus,
                priority));
        }

        return result;
    }

    private async Task HandleDeadServerProcessingJobAsync(
        string jobId,
        int taskId,
        string? serverId,
        IReadOnlyDictionary<int, ForgeTask> tasks,
        CancellationToken cancellationToken)
    {
        var deadServerReason = $"Dead Hangfire server '{serverId}'";

        if (taskId <= 0 || !tasks.TryGetValue(taskId, out var task) || task == null)
        {
            TryDeleteStaleProcessingJob(jobId, taskId, $"{deadServerReason} (task not found in repository)");
            return;
        }

        if (!task.IsRunnable())
        {
            TryDeleteStaleProcessingJob(
                jobId,
                taskId,
                $"{deadServerReason} (task not runnable: Status={task.Status}, WaitingForHuman={task.IsWaitingForHuman}, DeferredByPause={task.IsDeferredByPause})");
            return;
        }

        if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId)
            && !string.IsNullOrWhiteSpace(jobId)
            && !string.Equals(task.LastHangfireJobId, jobId, StringComparison.Ordinal))
        {
            TryDeleteStaleProcessingJob(
                jobId,
                taskId,
                $"{deadServerReason} (superseded by newer Hangfire job '{task.LastHangfireJobId}')");
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var ownershipStore = scope.ServiceProvider.GetRequiredService<IInstanceOwnershipStore>();
        if (ownershipStore.IsStandby)
        {
            _logger.LogDebug(
                "Skipping dead-server processing job {JobId} recovery for Task #{TaskId}: instance is in Standby mode.",
                jobId,
                taskId);
            return;
        }

        if (!_lockProvider.TryAcquireTaskLock(task.WorkspaceId, task.Id, out var lockReleaser))
        {
            _logger.LogDebug(
                "Skipping dead-server processing job {JobId} recovery for Task #{TaskId}: task lock is currently held.",
                jobId,
                taskId);
            return;
        }

        using (lockReleaser)
        {
            if (ownershipStore.IsStandby)
            {
                return;
            }

            var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
            var freshTask = await taskRepo.GetByIdAsync(task.Id, cancellationToken);
            if (freshTask == null)
            {
                TryDeleteStaleProcessingJob(jobId, taskId, $"{deadServerReason} (task no longer exists)");
                return;
            }

            if (!freshTask.IsRunnable())
            {
                TryDeleteStaleProcessingJob(
                    jobId,
                    taskId,
                    $"{deadServerReason} (task no longer runnable: Status={freshTask.Status}, WaitingForHuman={freshTask.IsWaitingForHuman}, DeferredByPause={freshTask.IsDeferredByPause})");
                return;
            }

            if (!string.IsNullOrWhiteSpace(freshTask.LastHangfireJobId)
                && !string.IsNullOrWhiteSpace(jobId)
                && !string.Equals(freshTask.LastHangfireJobId, jobId, StringComparison.Ordinal))
            {
                TryDeleteStaleProcessingJob(
                    jobId,
                    taskId,
                    $"{deadServerReason} (superseded by newer Hangfire job '{freshTask.LastHangfireJobId}')");
                return;
            }

            var recoveryService = scope.ServiceProvider.GetRequiredService<IActiveTaskRecoveryService>();
            ActiveTaskRecoveryResult recoveryResult;
            try
            {
                recoveryResult = await recoveryService.RecoverSingleTaskAsync(
                    freshTask,
                    new ActiveTaskRecoveryOptions(
                        RecoverySource: $"Dead-server recovery ({serverId})",
                        StaleJobIdToDelete: jobId,
                        DeleteExistingLastHangfireJobId: false,
                        DeleteStaleJobViaQueue: false),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to recover runnable Task #{TaskId} from dead Hangfire server job {JobId}; leaving job untouched to avoid orphaning.",
                    taskId,
                    jobId);
                return;
            }

            switch (recoveryResult.Outcome)
            {
                case ActiveTaskRecoveryOutcome.ReEnqueued:
                    if (!string.Equals(jobId, recoveryResult.NewJobId, StringComparison.Ordinal))
                    {
                        TryDeleteStaleProcessingJob(
                            jobId,
                            taskId,
                            $"{deadServerReason} (recovered and re-enqueued as job '{recoveryResult.NewJobId}')");
                    }
                    break;
                case ActiveTaskRecoveryOutcome.DeferredByPause:
                    TryDeleteStaleProcessingJob(
                        jobId,
                        taskId,
                        $"{deadServerReason} (operations paused; task deferred)");
                    break;
                case ActiveTaskRecoveryOutcome.BlockedByPrerequisites:
                    TryDeleteStaleProcessingJob(
                        jobId,
                        taskId,
                        $"{deadServerReason} (blocked by unclosed prerequisites; stale job cleared)");
                    break;
                default:
                    _logger.LogDebug(
                        "Dead-server processing job {JobId} for Task #{TaskId} returned recovery outcome {Outcome}; leaving job untouched.",
                        jobId,
                        taskId,
                        recoveryResult.Outcome);
                    break;
            }
        }
    }

    private void TryDeleteStaleProcessingJob(string jobId, int taskId, string reason)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return;
        }

        try
        {
            _logger.LogWarning(
                "Purging stale Hangfire Processing job {JobId} for Task #{TaskId}: {Reason}.",
                jobId,
                taskId,
                reason);
            _queueControl.DeleteJob(jobId);
            _skippedJobRegistry.RemoveSkippedJob(jobId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort cleanup of stale Hangfire Processing job {JobId} failed.", jobId);
        }
    }
}
