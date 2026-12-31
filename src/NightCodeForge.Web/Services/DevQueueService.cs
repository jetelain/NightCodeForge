using System.Collections.Concurrent;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Service implementing dev-queue observability, task reprioritization,
/// job cancellation, and concurrency lock inspection.
/// </summary>
public class DevQueueService : IDevQueueService
{
    private const int EnqueuedJobsSnapshotLimit = 100;
    private const int ProcessingJobsSnapshotLimit = 50;
    private const int FailedJobsSnapshotLimit = 50;
    private const int StaleProcessingPurgeLimit = 100;
    private const int ReorderEnqueuedScanLimit = 1000;
    private const string ProcessingQueueName = QueuedJobItem.ProcessingQueueName;
    private const string ProcessingFallbackStage = "Processing";
    private const string RunningJobStatus = "Running";

    private readonly IWorkspaceLockProvider _lockProvider;
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly ITaskJobQueue _taskJobQueue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly JobStorage _jobStorage;
    private readonly ITaskCancellationManager _cancellationManager;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IDevQueueSkippedJobRegistry _skippedJobRegistry;
    private readonly ITaskOrchestrator _taskOrchestrator;
    private readonly ILogger<DevQueueService> _logger;

    public DevQueueService(
        IWorkspaceLockProvider lockProvider,
        IBackgroundJobClient backgroundJobClient,
        ITaskJobQueue taskJobQueue,
        IServiceScopeFactory scopeFactory,
        JobStorage jobStorage,
        ITaskCancellationManager cancellationManager,
        IWorkspacePathResolver pathResolver,
        IDevQueueSkippedJobRegistry skippedJobRegistry,
        ITaskOrchestrator taskOrchestrator,
        ILogger<DevQueueService> logger)
    {
        _lockProvider = lockProvider ?? throw new ArgumentNullException(nameof(lockProvider));
        _backgroundJobClient = backgroundJobClient ?? throw new ArgumentNullException(nameof(backgroundJobClient));
        _taskJobQueue = taskJobQueue ?? throw new ArgumentNullException(nameof(taskJobQueue));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _jobStorage = jobStorage ?? throw new ArgumentNullException(nameof(jobStorage));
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
            var monitoring = _jobStorage.GetMonitoringApi();

            var raw = DevQueueMappingHelper.ReadRawQueues(
                monitoring,
                EnqueuedJobsSnapshotLimit,
                ProcessingJobsSnapshotLimit,
                FailedJobsSnapshotLimit);
            var activeServerIds = GetActiveServerIds(monitoring);

            var taskIds = DevQueueMappingHelper.CollectTaskIds(raw);

            var taskLookup = await LoadTasksAsync(taskIds, cancellationToken);

            mapped = DevQueueMappingHelper.MapEnqueuedAndFailedJobs(raw, taskLookup);
            processingJobs.AddRange(await MapProcessingAsync(raw.Processing, taskLookup, activeServerIds, cancellationToken));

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
                _backgroundJobClient.ChangeState(jobId, new EnqueuedState(HangfireQueues.LlmUrgent));
                _logger.LogInformation("Promoted Hangfire job {JobId} for Task #{TaskId} to llm-urgent", jobId, taskId);
                return true;
            }

            if (taskId > 0)
            {
                _taskJobQueue.EnqueueUrgent(taskId);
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
            if (taskId.HasValue && taskId.Value > 0)
            {
                _cancellationManager.Cancel(taskId.Value);
            }

            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _backgroundJobClient.Delete(jobId);
                _skippedJobRegistry.RemoveSkippedJob(jobId);
                _logger.LogInformation("Cancelled Hangfire job {JobId}", jobId);
            }

            if (taskId.HasValue && taskId.Value > 0)
            {
                using var scope = _scopeFactory.CreateScope();
                var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
                var task = await taskRepo.GetByIdAsync(taskId.Value, cancellationToken);
                if (task != null && task.Status != TaskOverallStatus.Closed && task.Status != TaskOverallStatus.Cancelled)
                {
                    task.Status = TaskOverallStatus.Cancelled;
                    task.IsWaitingForHuman = false;
                    foreach (var q in task.Questions.Where(q => q.Status == QuestionStatus.Pending))
                    {
                        q.Status = QuestionStatus.Skipped;
                    }
                    await taskRepo.UpdateWithHistoryAsync(
                        task,
                        dependsOn: null,
                        changedBy: AuditActors.User,
                        reason: "Job cancelled via DevQueue",
                        cancellationToken: cancellationToken);
                    _logger.LogInformation("Marked Task #{TaskId} status as Cancelled after job cancellation", taskId.Value);

                    if (task.ParentTaskId.HasValue && task.ParentTaskId.Value > 0)
                    {
                        var cascadeCoordinator = scope.ServiceProvider.GetRequiredService<ITaskMergeAndCascadeCoordinator>();
                        await cascadeCoordinator.TryReevaluateParentEpicAsync(task.ParentTaskId.Value, cancellationToken);
                    }

                    var telemetryService = scope.ServiceProvider.GetRequiredService<IOperationsTelemetryService>();
                    await TaskBadgeCounter.SynchronizeBadgeCountsAsync(taskRepo, telemetryService, cancellationToken);

                    var convs = await taskRepo.GetConversationsAsync(task.Id, cancellationToken);
                    foreach (var c in convs.Where(c =>
                        c.Status == StageExecutionStatus.Running ||
                        c.Status == StageExecutionStatus.WaitingForHuman ||
                        c.Status == StageExecutionStatus.Interrupted))
                    {
                        await taskRepo.CompleteConversationAsync(c.Id, StageExecutionStatus.Cancelled, summary: "Execution was cancelled.", cancellationToken: cancellationToken);
                    }

                    var workspaceRepo = scope.ServiceProvider.GetService<IWorkspaceRepository>();
                    var markdownSync = scope.ServiceProvider.GetService<ITaskMarkdownSyncService>();
                    if (workspaceRepo != null && markdownSync != null)
                    {
                        var workspace = await workspaceRepo.GetByIdAsync(task.WorkspaceId, cancellationToken);
                        if (workspace != null && !string.IsNullOrWhiteSpace(workspace.RepositoryPath))
                        {
                            var deps = await taskRepo.GetDependenciesAsync(task.Id, cancellationToken);
                            await markdownSync.SyncTaskToDiskAsync(task, workspace.RepositoryPath, deps, cancellationToken: cancellationToken);
                            await markdownSync.ArchiveOrCleanupTaskFileAsync(task, workspace.RepositoryPath, archive: true, cancellationToken);
                            _logger.LogInformation("Archived task file for cancelled Task #{TaskId}", taskId.Value);
                        }
                    }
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
                _backgroundJobClient.Requeue(jobId);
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
                    var newJobId = _taskJobQueue.EnqueueStage(task.Id, stage.QueueTier, task.Priority);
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

    public async Task<bool> RetryCurrentStageAsync(int taskId, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
        var initialTask = await taskRepo.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"Task #{taskId} not found.");
        if (initialTask.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage execution sessions are not pipeline tasks and cannot be retried.");
        }

        if (_cancellationManager.IsRegistered(taskId))
        {
            _cancellationManager.Cancel(taskId);
        }

        using var lockReleaser = await _lockProvider.AcquireTaskLockAsync(initialTask.WorkspaceId, taskId, cancellationToken);

        var task = await taskRepo.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"Task #{taskId} not found.");
        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage execution sessions are not pipeline tasks and cannot be retried.");
        }

        var workspaceRepo = scope.ServiceProvider.GetRequiredService<IWorkspaceRepository>();
        var workspace = task.Workspace ?? await workspaceRepo.GetByIdAsync(task.WorkspaceId, cancellationToken)
            ?? throw new KeyNotFoundException($"Workspace #{task.WorkspaceId} for task #{taskId} not found.");

        if (task.Status == TaskOverallStatus.Failed || task.Status == TaskOverallStatus.Cancelled)
        {
            task.Status = TaskOverallStatus.Open;
        }

        task.IsWaitingForHuman = false;
        task.InterruptedAgentProfileId = null;
        task.InterruptedStageId = null;
        task.IsDeferredByPause = false;
        task.UpdatedAt = DateTime.UtcNow;

        if (task.Questions != null)
        {
            foreach (var question in task.Questions.Where(q =>
                q.Status == QuestionStatus.Pending ||
                (q.Status == QuestionStatus.Answered &&
                 !string.IsNullOrWhiteSpace(q.BatchId) &&
                 q.BatchId.StartsWith(GitHubClaimConflictConstants.ClaimConflictBatchPrefix, StringComparison.OrdinalIgnoreCase) &&
                 GitHubClaimConflictConstants.IsCancelAnswer(q.Answer))))
            {
                question.Status = QuestionStatus.Skipped;
            }
        }

        if (task.Checkpoints != null)
        {
            foreach (var checkpoint in task.Checkpoints.Where(c => !string.IsNullOrEmpty(c.SerializedMemory)))
            {
                checkpoint.SerializedMemory = string.Empty;
            }
        }

        var pipelineContext = new PipelineContext(task, workspace);
        pipelineContext.ResetRetries();
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.RecoveredSerializedMemory);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.SerializedMemory);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswer);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswerJson);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.CompilerErrors);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.FailedTests);
        pipelineContext.SyncDataBagToTask();

        var convs = await taskRepo.GetConversationsAsync(task.Id, cancellationToken) ?? Array.Empty<Conversation>();
        foreach (var c in convs.Where(c =>
            c.Status == StageExecutionStatus.Running ||
            c.Status == StageExecutionStatus.WaitingForHuman ||
            c.Status == StageExecutionStatus.Interrupted ||
            c.Status == StageExecutionStatus.Pending))
        {
            await taskRepo.CompleteConversationAsync(
                c.Id,
                StageExecutionStatus.Superseded,
                summary: "Stage restarted; previous conversation superseded.",
                cancellationToken: cancellationToken);
        }

        // Delete dangling/previous Hangfire job and clear LastHangfireJobId before saving so that
        // if a Hangfire worker picks up the newly enqueued job before UpdateAsync completes,
        // it does not read the old LastHangfireJobId and self-abort as superseded.
        if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
        {
            _taskJobQueue.Delete(task.LastHangfireJobId);
            task.LastHangfireJobId = null;
        }

        var rescheduleReason = $"Rescheduled task execution via DevQueue (Status: {task.Status})";

        await taskRepo.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: AuditActors.User,
            reason: rescheduleReason,
            cancellationToken: cancellationToken);

        var dependencyStore = scope.ServiceProvider.GetRequiredService<ITaskDependencyStore>();
        await dependencyStore.UpdateTaskStatusAsync(task.Id, task.Status, cancellationToken);
        await dependencyStore.SetWaitingForHumanAsync(task.Id, false, cancellationToken);

        var telemetryService = scope.ServiceProvider.GetRequiredService<IOperationsTelemetryService>();
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(taskRepo, telemetryService, cancellationToken);

        var pipelineProvider = scope.ServiceProvider.GetRequiredService<IWorkflowPipelineProvider>();
        var pipeline = await pipelineProvider.GetPipelineAsync(task, cancellationToken);
        var stage = (!string.IsNullOrWhiteSpace(task.CurrentStageId) ? pipeline.GetStage(task.CurrentStageId) : null)
            ?? pipeline.InitialStage
            ?? throw new InvalidOperationException($"Task #{task.Id} has no initial or active stage.");

        var jobId = _taskJobQueue.EnqueueStage(taskId, stage.QueueTier, task.Priority);
        task.LastHangfireJobId = jobId;
        await taskRepo.UpdateAsync(task, cancellationToken: cancellationToken);

        if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath))
        {
            var markdownSync = scope.ServiceProvider.GetRequiredService<ITaskMarkdownSyncService>();
            var deps = await taskRepo.GetDependenciesAsync(task.Id, cancellationToken: cancellationToken);
            try
            {
                await markdownSync.SyncTaskToDiskAsync(task, workspace.RepositoryPath, deps, cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to sync retried task #{TaskId} markdown to disk in {Path}", task.Id, workspace.RepositoryPath);
            }
        }

        _logger.LogInformation("Retried stage for Task #{TaskId} (Stage: {StageId}, JobId: {JobId}, Tier: {Tier})",
            taskId, stage.StageId, jobId, stage.QueueTier);
        return true;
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
            var monitoring = _jobStorage.GetMonitoringApi();
            await PurgeStaleProcessingJobsAsync(monitoring, cancellationToken);

            var targetQueues = new[]
            {
                HangfireQueues.LlmCodeReview,
                HangfireQueues.LlmImplementation,
                HangfireQueues.LlmTaskReview,
                HangfireQueues.LlmInference
            };

            var allRawJobs = new List<(string CurrentQueue, string JobId, EnqueuedJobDto Dto)>();
            var taskIds = new HashSet<int>();

            foreach (var q in targetQueues)
            {
                var enqueued = monitoring.EnqueuedJobs(q, 0, ReorderEnqueuedScanLimit);
                foreach (var (key, dto) in enqueued)
                {
                    if (string.Equals(dto.State, "Deleted", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var (taskId, _, _) = DevQueueMappingHelper.ParseJobInfo(dto.Job);
                    if (taskId <= 0) continue;

                    allRawJobs.Add((q, key, dto));
                    taskIds.Add(taskId);
                }
            }

            if (allRawJobs.Count == 0)
            {
                return 0;
            }

            var tasks = await LoadTasksAsync(taskIds, cancellationToken);
            using var scope = _scopeFactory.CreateScope();
            var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
            var pipelineProvider = scope.ServiceProvider.GetRequiredService<IWorkflowPipelineProvider>();

            var candidateJobs = new List<(string JobId, string CurrentQueue, int TaskId, ForgeTask Task, StageQueueTier Tier, DateTime OriginalEnqueuedAt)>();

            using (var conn = _jobStorage.GetConnection())
            {
                foreach (var (currentQueue, jobId, dto) in allRawJobs)
                {
                    var (taskId, _, _) = DevQueueMappingHelper.ParseJobInfo(dto.Job);
                    if (!tasks.TryGetValue(taskId, out var task) || task == null)
                    {
                        _logger.LogCritical("Orphaned Hangfire job {JobId} in queue {Queue} references Task #{TaskId} which does not exist in the task repository; deleting orphaned job.", jobId, currentQueue, taskId);
                        _backgroundJobClient.ChangeState(jobId, new DeletedState(), "Enqueued");
                        _skippedJobRegistry.RemoveSkippedJob(jobId);
                        continue;
                    }

                    var originalEnqueuedStr = conn.GetJobParameter(jobId, "OriginalEnqueuedAt");
                    DateTime originalEnqueuedAt;
                    if (!string.IsNullOrWhiteSpace(originalEnqueuedStr) && DateTimeOffset.TryParse(originalEnqueuedStr, out var parsedOffset))
                    {
                        originalEnqueuedAt = parsedOffset.UtcDateTime;
                    }
                    else
                    {
                        originalEnqueuedAt = dto.EnqueuedAt ?? DateTime.UtcNow;
                    }

                    IWorkflowPipeline pipeline;
                    try
                    {
                        pipeline = await pipelineProvider.GetPipelineAsync(task, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogCritical(ex, "Failed to resolve workflow pipeline for Task #{TaskId} during dev queue reordering; skipping job {JobId}.", task.Id, jobId);
                        _skippedJobRegistry.RecordSkippedJob(new SkippedJobItem(jobId, currentQueue, task.Id, $"Pipeline resolution failed: {ex.Message}", originalEnqueuedAt));
                        continue;
                    }

                    var stage = string.IsNullOrWhiteSpace(task.CurrentStageId)
                        ? pipeline.InitialStage
                        : pipeline.GetStage(task.CurrentStageId);

                    if (stage == null)
                    {
                        _logger.LogCritical("No workflow stage resolved for Task #{TaskId} (CurrentStageId: '{StageId}') during dev queue reordering; skipping job {JobId}.", task.Id, task.CurrentStageId, jobId);
                        _skippedJobRegistry.RecordSkippedJob(new SkippedJobItem(jobId, currentQueue, task.Id, $"Stage '{task.CurrentStageId}' could not be resolved in workflow pipeline", originalEnqueuedAt));
                        continue;
                    }

                    _skippedJobRegistry.RemoveSkippedJob(jobId);
                    candidateJobs.Add((jobId, currentQueue, task.Id, task, stage.QueueTier, originalEnqueuedAt));
                }
            }

            int reorderedCount = 0;
            var reorderExceptions = new List<Exception>();

            // Group by expected target queue
            var jobsByTargetQueue = candidateJobs
                .GroupBy(j => j.Task.Priority <= TaskPriority.Critical
                    ? HangfireQueues.LlmUrgent
                    : j.Tier switch
                    {
                        StageQueueTier.CodeReview => HangfireQueues.LlmCodeReview,
                        StageQueueTier.Implementation => HangfireQueues.LlmImplementation,
                        StageQueueTier.TaskReview => HangfireQueues.LlmTaskReview,
                        _ => throw new ArgumentOutOfRangeException(nameof(j.Tier), j.Tier, $"Unsupported stage queue tier: {j.Tier}")
                    })
                .ToDictionary(g => g.Key, g => g.OrderBy(j => j.Task.Priority).ThenBy(j => j.OriginalEnqueuedAt).ToList());

            foreach (var (targetQueue, targetJobs) in jobsByTargetQueue)
            {
                var currentJobsInQueue = candidateJobs.Where(j => j.CurrentQueue == targetQueue).ToList();
                bool needsReorder = targetJobs.Any(j => j.CurrentQueue != targetQueue);

                if (!needsReorder && currentJobsInQueue.Count == targetJobs.Count)
                {
                    for (int i = 0; i < targetJobs.Count; i++)
                    {
                        if (currentJobsInQueue[i].JobId != targetJobs[i].JobId)
                        {
                            needsReorder = true;
                            break;
                        }
                    }
                }
                else
                {
                    needsReorder = true;
                }

                if (!needsReorder)
                {
                    continue;
                }

                // Enqueue-First Pattern:
                // Enqueue the new job first so that if enqueuing fails (e.g. invalid tier, storage outage),
                // the old job remains untouched in the queue and no work is ever lost.
                foreach (var item in targetJobs)
                {
                    string newJobId;
                    try
                    {
                        if (item.Task.Priority <= TaskPriority.Critical)
                        {
                            newJobId = _taskJobQueue.EnqueueUrgent(item.TaskId, item.OriginalEnqueuedAt);
                        }
                        else
                        {
                            newJobId = _taskJobQueue.EnqueueStage(item.TaskId, item.Tier, item.Task.Priority, item.OriginalEnqueuedAt);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to re-enqueue Task #{TaskId} (Tier {Tier}, Priority {Priority}) to queue {TargetQueue}. Old job {JobId} remains untouched in queue.",
                            item.TaskId, item.Tier, item.Task.Priority, targetQueue, item.JobId);
                        reorderExceptions.Add(ex);
                        continue;
                    }

                    // Delete the old job atomically only if it is still in Enqueued state
                    var oldJobDeleted = _backgroundJobClient.ChangeState(item.JobId, new DeletedState(), "Enqueued");
                    if (!oldJobDeleted)
                    {
                        // Old job was already fetched by a worker concurrently. Delete the new job to prevent duplicate execution.
                        var newJobDeleted = _backgroundJobClient.ChangeState(newJobId, new DeletedState(), "Enqueued");
                        if (!newJobDeleted)
                        {
                            _logger.LogError("CRITICAL: Old job {OldJobId} for Task #{TaskId} was already fetched by a worker, and rollback cancellation of newly enqueued job {NewJobId} failed! Task may run twice.",
                                item.JobId, item.TaskId, newJobId);
                        }
                        else
                        {
                            _logger.LogInformation("Old job {OldJobId} for Task #{TaskId} was already fetched by a worker; cancelled newly enqueued job {NewJobId}.", item.JobId, item.TaskId, newJobId);
                        }
                        continue;
                    }

                    try
                    {
                        await taskRepo.UpdateLastHangfireJobIdAsync(item.TaskId, newJobId, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to update LastHangfireJobId for Task #{TaskId} to {NewJobId} after reorder.", item.TaskId, newJobId);
                        throw;
                    }

                    reorderedCount++;

                    _logger.LogInformation("Reordered/migrated Task #{TaskId} (Priority {Priority}, Tier {Tier}) to {Queue} (JobId: {JobId})",
                        item.TaskId, item.Task.Priority, item.Tier, targetQueue, newJobId);
                }
            }

            if (reorderExceptions.Count > 0)
            {
                throw new AggregateException("One or more jobs failed to re-enqueue during queue reordering.", reorderExceptions);
            }

            _logger.LogInformation("Reordered/migrated {Count} queue jobs by priority.", reorderedCount);
            return reorderedCount;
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
        using var scope = _scopeFactory.CreateScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();

        var tasks = await taskRepo.GetByIdsAsync(taskIds, cancellationToken);
        foreach (var task in tasks)
        {
            result[task.Id] = task;
        }

        return result;
    }

    private static HashSet<string> GetActiveServerIds(IMonitoringApi monitoring)
    {
        var rawServers = monitoring.Servers();
        if (rawServers == null || rawServers.Count == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return new HashSet<string>(
            rawServers
                .Where(s => s != null && !string.IsNullOrWhiteSpace(s.Name))
                .Select(s => s.Name),
            StringComparer.OrdinalIgnoreCase);
    }

    private async Task PurgeStaleProcessingJobsAsync(IMonitoringApi monitoring, CancellationToken cancellationToken)
    {
        var rawProcessing = monitoring.ProcessingJobs(0, StaleProcessingPurgeLimit);
        if (rawProcessing == null || rawProcessing.Count == 0)
        {
            return;
        }

        var procTaskIds = new HashSet<int>();
        DevQueueMappingHelper.ExtractTaskIdsFromProcessing(rawProcessing, procTaskIds);
        var procTasks = await LoadTasksAsync(procTaskIds, cancellationToken);
        var activeServerIds = GetActiveServerIds(monitoring);
        _ = await MapProcessingAsync(rawProcessing, procTasks, activeServerIds, cancellationToken);
    }

    private async Task<List<QueuedJobItem>> MapProcessingAsync(
        JobList<ProcessingJobDto> jobs,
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
            _backgroundJobClient.Delete(jobId);
            _skippedJobRegistry.RemoveSkippedJob(jobId);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort cleanup of stale Hangfire Processing job {JobId} failed.", jobId);
        }
    }
}
