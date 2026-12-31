using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Streaming;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Default implementation of <see cref="ITaskMergeAndCascadeCoordinator"/> handling DAG readiness,
/// conflict resolution verification and initiation, squash-and-merge execution, and downstream DAG cascade unblocking.
/// </summary>
public class TaskMergeAndCascadeCoordinator : ITaskMergeAndCascadeCoordinator
{
    private readonly ITaskRepository _taskRepository;
    private readonly ITaskWorkspacePreparer _workspacePreparer;
    private readonly IDependencyResolutionEngine _dependencyEngine;
    private readonly ITaskDependencyStore _dependencyStore;
    private readonly ITaskJobQueue _jobQueue;
    private readonly IWorkflowPipelineProvider _pipelineProvider;
    private readonly IConflictResolutionVerifier _conflictResolutionVerifier;
    private readonly IAgentActivityStreamer _streamer;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly ILogger<TaskMergeAndCascadeCoordinator> _logger;

    public TaskMergeAndCascadeCoordinator(
        ITaskRepository taskRepository,
        ITaskWorkspacePreparer workspacePreparer,
        IDependencyResolutionEngine dependencyEngine,
        ITaskDependencyStore dependencyStore,
        ITaskJobQueue jobQueue,
        IWorkflowPipelineProvider pipelineProvider,
        IConflictResolutionVerifier conflictResolutionVerifier,
        IAgentActivityStreamer streamer,
        IOperationsTelemetryService telemetryService,
        ILogger<TaskMergeAndCascadeCoordinator> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workspacePreparer = workspacePreparer ?? throw new ArgumentNullException(nameof(workspacePreparer));
        _dependencyEngine = dependencyEngine ?? throw new ArgumentNullException(nameof(dependencyEngine));
        _dependencyStore = dependencyStore ?? throw new ArgumentNullException(nameof(dependencyStore));
        _jobQueue = jobQueue ?? throw new ArgumentNullException(nameof(jobQueue));
        _pipelineProvider = pipelineProvider ?? throw new ArgumentNullException(nameof(pipelineProvider));
        _conflictResolutionVerifier = conflictResolutionVerifier ?? throw new ArgumentNullException(nameof(conflictResolutionVerifier));
        _streamer = streamer ?? throw new ArgumentNullException(nameof(streamer));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IWorkflowPipeline> GetPipelineAsync(ForgeTask task, CancellationToken cancellationToken = default) =>
        _pipelineProvider.GetPipelineAsync(task, cancellationToken);

    public Task<bool> IsReadyForExecutionAsync(int taskId, CancellationToken cancellationToken = default) =>
        _dependencyEngine.IsReadyForExecutionAsync(taskId, cancellationToken);

    public Task<TaskReadinessEvaluation> EvaluateReadinessAsync(int taskId, CancellationToken cancellationToken = default) =>
        _dependencyEngine.EvaluateReadinessAsync(taskId, cancellationToken);

    public async Task<IReadOnlyList<int>> GetUnclosedPrerequisiteIdsAsync(
        int taskId,
        IEnumerable<int>? candidatePrerequisiteIds = null,
        CancellationToken cancellationToken = default)
    {
        var prerequisiteIds = new HashSet<int>();

        if (candidatePrerequisiteIds != null)
        {
            foreach (var depId in candidatePrerequisiteIds)
            {
                if (depId > 0)
                {
                    prerequisiteIds.Add(depId);
                }
            }
        }

        var storeDeps = await _dependencyStore.GetPrerequisiteTaskIdsAsync(taskId, cancellationToken);
        if (storeDeps != null)
        {
            foreach (var depId in storeDeps)
            {
                if (depId > 0)
                {
                    prerequisiteIds.Add(depId);
                }
            }
        }

        var repoDeps = await _taskRepository.GetDependenciesAsync(taskId, cancellationToken);
        if (repoDeps != null)
        {
            foreach (var depId in repoDeps)
            {
                if (depId > 0)
                {
                    prerequisiteIds.Add(depId);
                }
            }
        }

        if (prerequisiteIds.Count == 0)
        {
            return Array.Empty<int>();
        }

        var unclosed = new List<int>();
        foreach (var prereqId in prerequisiteIds.OrderBy(id => id))
        {
            var status = await _dependencyStore.GetTaskStatusAsync(prereqId, cancellationToken)
                ?? await _taskRepository.GetStatusAsync(prereqId, cancellationToken);
            if (status != TaskOverallStatus.Closed)
            {
                unclosed.Add(prereqId);
            }
        }

        return unclosed;
    }

    public Task SetTaskDependenciesAsync(
        int workspaceId,
        int taskId,
        IEnumerable<int> prerequisiteTaskIds,
        CancellationToken cancellationToken = default) =>
        _dependencyStore.SetTaskDependenciesAsync(workspaceId, taskId, prerequisiteTaskIds, cancellationToken);

    public Task<IReadOnlyList<int>> GetPrerequisiteTaskIdsFromStoreAsync(int taskId, CancellationToken cancellationToken = default) =>
        _dependencyStore.GetPrerequisiteTaskIdsAsync(taskId, cancellationToken);

    public Task<TaskOverallStatus?> GetTaskStatusFromStoreAsync(int taskId, CancellationToken cancellationToken = default) =>
        _dependencyStore.GetTaskStatusAsync(taskId, cancellationToken);

    public Task<bool> IsTaskWaitingForHumanInStoreAsync(int taskId, CancellationToken cancellationToken = default) =>
        _dependencyStore.IsTaskWaitingForHumanAsync(taskId, cancellationToken);

    public async Task<bool> EnsureReadyForExecutionAsync(ForgeTask task, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);

        var evaluation = await _dependencyEngine.EvaluateReadinessAsync(task.Id, cancellationToken);
        if (evaluation.IsReady)
        {
            return true;
        }

        string reason = evaluation.DescribeBlockReason();

        _logger.LogInformation("ForgeTask #{TaskId} is not ready for execution ({Reason}); waiting.", task.Id, reason);
        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Message = $"ForgeTask #{task.Id} is {reason}.",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        return false;
    }

    public Task UpdateTaskStatusInStoreAsync(int taskId, TaskOverallStatus status, CancellationToken cancellationToken = default) =>
        _dependencyStore.UpdateTaskStatusAsync(taskId, status, cancellationToken);

    public Task SetWaitingForHumanInStoreAsync(int taskId, bool isWaiting, CancellationToken cancellationToken = default) =>
        _dependencyStore.SetWaitingForHumanAsync(taskId, isWaiting, cancellationToken);

    public string EnqueueStage(int taskId, StageQueueTier tier, int priority, DateTime? originalEnqueuedAt = null) =>
        _jobQueue.EnqueueStage(taskId, tier, priority, originalEnqueuedAt);

    public bool IsJobActive(string? jobId) =>
        _jobQueue.IsJobActive(jobId);

    public Task<bool> HasUrgentJobsWaitingAsync(CancellationToken cancellationToken = default) =>
        _jobQueue.HasUrgentJobsWaitingAsync(cancellationToken);

    public async Task<ConflictVerificationOutcome> VerifyAndHandleImplementationConflictsAsync(
        ForgeTask task,
        Workspace workspace,
        PipelineContext pipelineContext,
        IWorkflowPipeline pipeline,
        CancellationToken cancellationToken = default)
    {
        if (pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.ConflictFiles) is not { Count: > 0 } activeConflictFiles)
        {
            return ConflictVerificationOutcome.VerifiedOrNone;
        }

        var verifierResult = await _conflictResolutionVerifier.VerifyResolutionAsync(
            workspace,
            task.Id,
            task.BaseBranch,
            activeConflictFiles,
            pipelineContext.DataBag,
            cancellationToken);

        if (!verifierResult.IsSuccess)
        {
            var attempts = (pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.ConflictResolutionAttempts) ?? 0) + 1;
            pipelineContext.DataBag.Set(PipelineDataBagKeys.ConflictResolutionAttempts, attempts);

            var totalAttempts = (pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.TotalConflictResolutionAttempts) ?? 0) + 1;
            pipelineContext.DataBag.Set(PipelineDataBagKeys.TotalConflictResolutionAttempts, totalAttempts);

            var conflictTargetStage = pipeline.ResolveConflictResolutionTargetStage();

            if (attempts >= ConflictResolutionConstants.MaxConflictResolutionAttempts ||
                totalAttempts >= ConflictResolutionConstants.MaxTotalConflictResolutionAttempts)
            {
                _logger.LogWarning("Conflict resolution budget exhausted for task #{TaskId} ({Attempts} immediate attempts, {TotalAttempts} total attempts). Escalating to maintainer.",
                    task.Id, attempts, totalAttempts);

                task.IsWaitingForHuman = true;
                task.InterruptedStageId = conflictTargetStage.StageId;
                pipelineContext.SyncDataBagToTask();

                await _taskRepository.UpdateWithHistoryAsync(
                    task,
                    dependsOn: null,
                    changedBy: AuditActors.TaskOrchestrator,
                    reason: ConflictResolutionConstants.AuditConflictResolutionBudgetExhausted,
                    cancellationToken: cancellationToken);
                await _dependencyStore.SetWaitingForHumanAsync(task.Id, true, cancellationToken);
                await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
                await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, "waiting-for-human", cancellationToken);

                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = task.Id,
                    Level = LogLevel.Warning,
                    Message = ConflictResolutionConstants.AuditConflictResolutionBudgetExhausted,
                    Timestamp = DateTime.UtcNow
                }, cancellationToken);

                return ConflictVerificationOutcome.EscalatedToHuman;
            }

            var errorToReport = !string.IsNullOrWhiteSpace(verifierResult.CompilerErrors)
                ? verifierResult.CompilerErrors
                : verifierResult.ErrorMessage;

            if (!string.IsNullOrWhiteSpace(errorToReport))
            {
                pipelineContext.DataBag.Set(PipelineDataBagKeys.CompilerErrors, new List<string> { errorToReport });
            }
            else
            {
                pipelineContext.DataBag.Remove(PipelineDataBagKeys.CompilerErrors);
            }

            // Preserve worktree state and MERGE_HEAD; re-enqueue to conflict target stage directly without incrementing quality gate retries
            task.CurrentStageId = conflictTargetStage.StageId;
            task.Status = TaskOverallStatus.Open;
            pipelineContext.SyncDataBagToTask();

            var retryMsg = $"Conflict resolution verification failed ({verifierResult.ErrorMessage}). Looping back to '{conflictTargetStage.StageId}' (attempt {attempts}/{ConflictResolutionConstants.MaxConflictResolutionAttempts}, total: {totalAttempts}/{ConflictResolutionConstants.MaxTotalConflictResolutionAttempts}).";
            _logger.LogWarning("Task #{TaskId}: {Message}", task.Id, retryMsg);

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: AuditActors.TaskOrchestrator,
                reason: retryMsg,
                cancellationToken: cancellationToken);
            await _dependencyStore.UpdateTaskStatusAsync(task.Id, task.Status, cancellationToken);
            await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                Level = LogLevel.Warning,
                Message = retryMsg,
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            task.LastHangfireJobId = _jobQueue.EnqueueStage(task.Id, conflictTargetStage.QueueTier, task.Priority);
            await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
            return ConflictVerificationOutcome.LoopedBackToImplementation;
        }

        // Verified successfully!
        pipelineContext.DataBag.Set(PipelineDataBagKeys.ConflictResolutionAttempts, 0);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.ConflictFiles);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.ConflictBaseBranch);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.ConflictDetectedAt);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.CompilerErrors);
        pipelineContext.DataBag.Set(PipelineDataBagKeys.HasResolvedConflict, true);
        pipelineContext.SyncDataBagToTask();

        var resolvedMsg = string.Format(ConflictResolutionConstants.AuditConflictResolvedByAgentFormat, activeConflictFiles.Count, string.Join(", ", activeConflictFiles));
        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: AuditActors.TaskOrchestrator,
            reason: resolvedMsg,
            cancellationToken: cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Message = resolvedMsg,
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        return ConflictVerificationOutcome.VerifiedOrNone;
    }

    public async Task<Gate2MergeabilityOutcome> CheckAndSyncGate2MergeabilityAsync(
        ForgeTask task,
        Workspace workspace,
        PipelineContext pipelineContext,
        string stageId,
        CancellationToken cancellationToken = default)
    {
        // 1. Commit any pending worktree output
        await _workspacePreparer.CreateWipCheckpointAsync(
            workspace,
            task.Id,
            stageId,
            "WIP checkpoint before Gate 2 mergeability check",
            cancellationToken);

        // Refresh base branch
        await _workspacePreparer.PullMirrorFromHostLockedAsync(workspace, task.BaseBranch, cancellationToken);

        var mergeCheck = await _workspacePreparer.CheckMergeableAsync(workspace, task.Id, task.BaseBranch, cancellationToken);
        if (mergeCheck != null && !mergeCheck.IsMergeable)
        {
            _logger.LogWarning("Gate 2 detected merge conflict for task #{TaskId} with '{BaseBranch}' in {Count} files",
                task.Id, task.BaseBranch, mergeCheck.ConflictedFiles.Count);
            await InitiateConflictResolutionAsync(task, workspace, pipelineContext, mergeCheck.ConflictedFiles, cancellationToken);
            return new Gate2MergeabilityOutcome(DispatchedConflictResolution: true, BaseHadAdvanced: false);
        }

        // Mergeable: sync from base branch in worktree
        var syncResult = await _workspacePreparer.SyncFromBaseBranchAsync(workspace, task.Id, task.BaseBranch, cancellationToken);
        if (syncResult != null && syncResult.HasConflict)
        {
            await InitiateConflictResolutionAsync(task, workspace, pipelineContext, syncResult.ConflictedFiles, cancellationToken);
            return new Gate2MergeabilityOutcome(DispatchedConflictResolution: true, BaseHadAdvanced: false);
        }

        var baseHadAdvanced = syncResult != null && syncResult.MergeCommitSha != null && mergeCheck != null && syncResult.MergeCommitSha != mergeCheck.FeatureBranchSha;
        return new Gate2MergeabilityOutcome(DispatchedConflictResolution: false, BaseHadAdvanced: baseHadAdvanced);
    }

    public Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(
        int taskId,
        string finalCommitMessage,
        CancellationToken cancellationToken = default) =>
        CompleteTaskAndCascadeAsync(taskId, finalCommitMessage, AuditActors.TaskOrchestrator, cancellationToken);

    public async Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(
        int taskId,
        string finalCommitMessage,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = string.IsNullOrWhiteSpace(changedBy) ? AuditActors.TaskOrchestrator : changedBy.Trim();
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");
        }

        CompleteTaskResult result;
        using (await _workspacePreparer.AcquireWorkspaceLockAsync(task.WorkspaceId, cancellationToken))
        {
            var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
            if (workspace == null)
            {
                throw new InvalidOperationException($"Workspace #{task.WorkspaceId} not found.");
            }

            result = await CompleteTaskAndCascadeInternalAsync(task, workspace, finalCommitMessage, effectiveActor, cancellationToken);
        }

        // Re-evaluate parent Epic strictly AFTER releasing WorkspaceLock to avoid AB-BA deadlock with TaskLock(epic) -> WorkspaceLock.
        if (result.Status == CompleteTaskStatus.Completed && task.ParentTaskId.HasValue && task.ParentTaskId.Value > 0)
        {
            await TryReevaluateParentEpicAsync(task.ParentTaskId.Value, cancellationToken);
        }

        return result;
    }

    public Task<CompleteTaskResult> CompleteTaskAndCascadeInternalAsync(
        ForgeTask task,
        Workspace workspace,
        string finalCommitMessage,
        CancellationToken cancellationToken = default) =>
        CompleteTaskAndCascadeInternalAsync(task, workspace, finalCommitMessage, AuditActors.TaskOrchestrator, cancellationToken);

    public async Task<CompleteTaskResult> CompleteTaskAndCascadeInternalAsync(
        ForgeTask task,
        Workspace workspace,
        string finalCommitMessage,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = string.IsNullOrWhiteSpace(changedBy) ? AuditActors.TaskOrchestrator : changedBy.Trim();
        int pushRetries = 0;
        while (true)
        {
            var preSquashSha = await _workspacePreparer.GetBranchShaAsync(workspace, task.BaseBranch, cancellationToken);

            string squashSha;
            try
            {
                // Critical Section: SquashAndMerge must be atomic and non-cancellable by pause
                squashSha = await _workspacePreparer.SquashAndMergeAsync(
                    workspace,
                    task.Id,
                    task.BaseBranch,
                    finalCommitMessage,
                    CancellationToken.None);
            }
            catch (MergeConflictException ex)
            {
                _logger.LogWarning(ex, "Squash and merge failed for ForgeTask #{TaskId} due to merge conflict with '{BaseBranch}'.", task.Id, task.BaseBranch);

                var pipelineContext = new PipelineContext(task, workspace);
                await InitiateConflictResolutionAsync(task, workspace, pipelineContext, ex.ConflictedFiles, cancellationToken, discardApproval: task.MergeMode != MergeMode.Automatic);

                return new CompleteTaskResult(CompleteTaskStatus.ConflictResolutionDispatched, ConflictedFiles: ex.ConflictedFiles);
            }

            // If ext4 mirror is active, push the merged base branch back to host-origin so developer host repository is updated!
            if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
            {
                var pushResult = await (!string.IsNullOrWhiteSpace(workspace.WslDistribution)
                    ? _workspacePreparer.PushBaseBranchToHostAsync(
                        workspace.Ext4MirrorPath,
                        task.BaseBranch,
                        workspace.WslDistribution,
                        CancellationToken.None)
                    : _workspacePreparer.PushBaseBranchToHostAsync(
                        workspace.Ext4MirrorPath,
                        task.BaseBranch,
                        CancellationToken.None));

                if (pushResult.IsNonFastForward)
                {
                    if (pushRetries < ConflictResolutionConstants.MaxPushRetries)
                    {
                        pushRetries++;
                        _logger.LogWarning("Non-fast-forward push rejection for task #{TaskId}. Resetting to pre-squash SHA {PreSquashSha}, pulling from host and retrying (attempt {Attempt}/{Max}).",
                            task.Id, preSquashSha, pushRetries, ConflictResolutionConstants.MaxPushRetries);

                        if (!string.IsNullOrEmpty(preSquashSha))
                        {
                            await _workspacePreparer.ResetCanonicalBranchAsync(workspace, task.BaseBranch, preSquashSha, CancellationToken.None);
                        }
                        await (!string.IsNullOrWhiteSpace(workspace.WslDistribution)
                            ? _workspacePreparer.PullMirrorFromHostUnlockedAsync(workspace.Ext4MirrorPath, task.BaseBranch, workspace.WslDistribution, CancellationToken.None)
                            : _workspacePreparer.PullMirrorFromHostUnlockedAsync(workspace.Ext4MirrorPath, task.BaseBranch, CancellationToken.None));
                        continue;
                    }

                    _logger.LogError("Mirror push rejected as non-fast-forward after {MaxRetries} retries for task #{TaskId}.",
                        ConflictResolutionConstants.MaxPushRetries, task.Id);
                    if (!string.IsNullOrEmpty(preSquashSha))
                    {
                        await _workspacePreparer.ResetCanonicalBranchAsync(workspace, task.BaseBranch, preSquashSha, CancellationToken.None);
                    }
                    throw new MirrorPushRejectedException(task.BaseBranch, workspace.Ext4MirrorPath, pushResult.WarningMessage ?? "Non-fast-forward push rejection.");
                }
                else if (!pushResult.Success)
                {
                    if (!string.IsNullOrEmpty(preSquashSha))
                    {
                        await _workspacePreparer.ResetCanonicalBranchAsync(workspace, task.BaseBranch, preSquashSha, CancellationToken.None);
                    }
                    throw new GitCommandException(workspace.Ext4MirrorPath, new[] { "push", "host-origin", task.BaseBranch }, 1, string.Empty, pushResult.WarningMessage ?? "Push failed");
                }
            }

            task.SquashCommitSha = squashSha;
            task.Status = TaskOverallStatus.Closed;
            task.CurrentStageId = string.Empty;

            var closedBag = PipelineDataBag.FromJson(task.PipelineDataJson);
            closedBag.Remove(PipelineDataBagKeys.HasResolvedConflict);
            closedBag.Remove(PipelineDataBagKeys.ConflictResolutionAttempts);
            closedBag.Remove(PipelineDataBagKeys.TotalConflictResolutionAttempts);
            closedBag.Remove(PipelineDataBagKeys.LifetimeConflictDetections);
            task.PipelineDataJson = closedBag.ToJson();

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: effectiveActor,
                reason: $"ForgeTask #{task.Id} completed and squash-merged to {task.BaseBranch}.",
                cancellationToken: cancellationToken);
            await _dependencyStore.UpdateTaskStatusAsync(task.Id, TaskOverallStatus.Closed, cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

            // Push succeeded and Closed status persisted! Remove task worktree now
            await _workspacePreparer.RemoveWorktreeSafeAsync(workspace, task.Id, "completed", CancellationToken.None);

            break;
        }

        await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, "completed", cancellationToken);

        try
        {
            await _streamer.BroadcastAsync(new AgentActivityEvent(
                Guid.NewGuid().ToString("N"),
                task.Id,
                StandardStageIds.Merge,
                AgentActivityKind.StageCompleted,
                $"ForgeTask #{task.Id} completed and squash-merged.",
                DateTime.UtcNow,
                new Dictionary<string, object?> { ["StageKind"] = "Deterministic" }), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to publish merge completion event for task #{TaskId}", task.Id);
        }

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Source = effectiveActor,
            Message = $"ForgeTask #{task.Id} completed and squash-merged to {task.BaseBranch}.",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        // 3. Cascade unblocking to dependent DAG tasks
        await CascadeUnblockDependentTasksAsync(task, cancellationToken);

        await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
        await _workspacePreparer.ArchiveTaskMarkdownSafeAsync(workspace, task, cancellationToken);
        await _workspacePreparer.MirrorTaskClosedAsync(task, workspace, cancellationToken);

        return new CompleteTaskResult(CompleteTaskStatus.Completed);
    }

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(
        int taskId,
        CancellationToken cancellationToken = default) =>
        CloseExternallyMergedTaskInternalAsync(taskId, AuditActors.User, cancelActiveExecution: null, cancellationToken);

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(
        int taskId,
        string changedBy,
        CancellationToken cancellationToken = default) =>
        CloseExternallyMergedTaskInternalAsync(
            taskId,
            string.IsNullOrWhiteSpace(changedBy) ? AuditActors.User : changedBy,
            cancelActiveExecution: null,
            cancellationToken);

    private async Task<CompleteTaskResult> CloseExternallyMergedTaskInternalAsync(
        int taskId,
        string changedBy,
        Action<int>? cancelActiveExecution,
        CancellationToken cancellationToken)
    {
        var initialTask = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");

        if (initialTask.Status is TaskOverallStatus.Rejected or TaskOverallStatus.Cancelled)
        {
            throw new TaskCannotBeModifiedException(
                initialTask.Id,
                $"ForgeTask #{initialTask.Id} cannot be closed because it is already in terminal status {initialTask.Status}.");
        }

        int? parentEpicIdToReevaluate = null;
        CompleteTaskResult closeResult;
        using (await _workspacePreparer.AcquireWorkspaceLockAsync(initialTask.WorkspaceId, cancellationToken))
        {
            var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
                ?? throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");

            if (task.Status == TaskOverallStatus.Closed)
            {
                return new CompleteTaskResult(CompleteTaskStatus.Completed);
            }

            if (task.Status is TaskOverallStatus.Rejected or TaskOverallStatus.Cancelled)
            {
                throw new TaskCannotBeModifiedException(
                    task.Id,
                    $"ForgeTask #{task.Id} cannot be closed because it is already in terminal status {task.Status}.");
            }

            var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
            if (workspace == null)
            {
                throw new InvalidOperationException($"Workspace #{task.WorkspaceId} not found.");
            }

            var pr = await _workspacePreparer.VerifyAndSyncExternallyMergedPullRequestAsync(task, workspace, cancellationToken);

            // Cancel active execution only AFTER confirming the PR is actually merged on GitHub.
            cancelActiveExecution?.Invoke(taskId);

            if (!string.IsNullOrWhiteSpace(pr.MergeCommitSha))
            {
                task.SquashCommitSha = pr.MergeCommitSha;
            }

            if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
            {
                try
                {
                    _jobQueue.Delete(task.LastHangfireJobId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Failed to delete Hangfire job {JobId} while closing externally merged Task #{TaskId}", task.LastHangfireJobId, task.Id);
                }
                task.LastHangfireJobId = null;
            }

            TaskTerminalStateHelper.ApplyTerminalState(task, TaskOverallStatus.Closed, clearCurrentStageId: true);

            var reason = $"ForgeTask #{task.Id} closed after GitHub Pull Request #{task.PullRequestNumber} was merged.";

            var conversations = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken)
                ?? Array.Empty<Conversation>();
            foreach (var conversation in conversations.Where(c =>
                c.Status is StageExecutionStatus.Running or StageExecutionStatus.WaitingForHuman or StageExecutionStatus.Interrupted or StageExecutionStatus.Pending))
            {
                await _taskRepository.CompleteConversationAsync(
                    conversation.Id,
                    StageExecutionStatus.Cancelled,
                    summary: reason,
                    cancellationToken: cancellationToken);
            }

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: changedBy,
                reason: reason,
                cancellationToken: cancellationToken);
            await _dependencyStore.UpdateTaskStatusAsync(task.Id, TaskOverallStatus.Closed, cancellationToken);
            await _dependencyStore.SetWaitingForHumanAsync(task.Id, false, cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

            await _workspacePreparer.RemoveWorktreeSafeAsync(workspace, task.Id, "completed", CancellationToken.None);
            await _workspacePreparer.DeleteTaskBranchSafeAsync(workspace, task.Id, "completed", CancellationToken.None);
            await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, "completed", cancellationToken);

            try
            {
                await _streamer.BroadcastAsync(new AgentActivityEvent(
                    Guid.NewGuid().ToString("N"),
                    task.Id,
                    StandardStageIds.Merge,
                    AgentActivityKind.StageCompleted,
                    reason,
                    DateTime.UtcNow,
                    new Dictionary<string, object?> { ["StageKind"] = "Deterministic" }), cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to publish external merge closure event for task #{TaskId}", task.Id);
            }

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                Level = LogLevel.Information,
                Source = changedBy,
                Message = reason,
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            await CascadeUnblockDependentTasksAsync(task, cancellationToken);

            await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
            await _workspacePreparer.ArchiveTaskMarkdownSafeAsync(workspace, task, cancellationToken);
            await _workspacePreparer.MirrorTaskClosedAsync(task, workspace, cancellationToken);

            parentEpicIdToReevaluate = task.ParentTaskId;
            closeResult = new CompleteTaskResult(CompleteTaskStatus.Completed);
        }

        // Re-evaluate parent Epic strictly AFTER releasing WorkspaceLock to avoid AB-BA deadlock with TaskLock(epic) -> WorkspaceLock.
        if (parentEpicIdToReevaluate.HasValue && parentEpicIdToReevaluate.Value > 0)
        {
            await TryReevaluateParentEpicAsync(parentEpicIdToReevaluate.Value, cancellationToken);
        }

        return closeResult;
    }

    public Task<CompleteTaskResult> ApproveAndCloseEpicAsync(
        int epicTaskId,
        string? reviewComment,
        CancellationToken cancellationToken = default) =>
        ApproveAndCloseEpicAsync(epicTaskId, reviewComment, AuditActors.User, cancellationToken);

    public async Task<CompleteTaskResult> ApproveAndCloseEpicAsync(
        int epicTaskId,
        string? reviewComment,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = string.IsNullOrWhiteSpace(changedBy) ? AuditActors.User : changedBy.Trim();
        var initialEpic = await _taskRepository.GetByIdAsync(epicTaskId, cancellationToken)
            ?? throw new TaskNotFoundException(epicTaskId, $"Epic task #{epicTaskId} was not found.");

        ForgeTask closedEpic;
        using (await _workspacePreparer.AcquireTaskLockAsync(initialEpic.WorkspaceId, epicTaskId, cancellationToken))
        {
            var epic = await _taskRepository.GetByIdAsync(epicTaskId, cancellationToken)
                ?? throw new TaskNotFoundException(epicTaskId, $"Epic task #{epicTaskId} was not found.");

            if (epic.Kind != TaskKind.Epic)
            {
                throw new TaskHierarchyValidationException(
                    $"ApproveAndCloseEpicAsync only applies to Epic tasks, but task #{epic.Id} has kind '{epic.Kind}'.",
                    taskId: epic.Id);
            }

            var pipeline = await _pipelineProvider.GetPipelineAsync(epic, cancellationToken);
            if (pipeline.ExecutionMode != WorkflowExecutionMode.VerifyOnBaseBranch)
            {
                throw new WorkflowValidationException(
                    $"Epic #{epic.Id} cannot be approved via ApproveAndCloseEpicAsync because its workflow executes with mode '{pipeline.ExecutionMode}' instead of '{WorkflowExecutionMode.VerifyOnBaseBranch}'.");
            }

            if (epic.Status != TaskOverallStatus.Ready)
            {
                throw new InvalidOperationException(
                    $"Epic #{epic.Id} cannot be approved and closed because its status is '{epic.Status}' (expected '{TaskOverallStatus.Ready}').");
            }

            var workspace = await _workspacePreparer.GetWorkspaceAsync(epic, cancellationToken)
                ?? throw new InvalidOperationException($"Workspace #{epic.WorkspaceId} not found.");

            if (!string.IsNullOrWhiteSpace(epic.LastHangfireJobId))
            {
                try
                {
                    _jobQueue.Delete(epic.LastHangfireJobId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Failed to delete Hangfire job {JobId} while approving Epic #{EpicId}", epic.LastHangfireJobId, epic.Id);
                }
                epic.LastHangfireJobId = null;
            }

            var reason = string.IsNullOrWhiteSpace(reviewComment)
                ? $"Epic #{epic.Id} approved and closed after passing business-goal verification."
                : $"Epic #{epic.Id} approved and closed after passing business-goal verification. Comment: {reviewComment.Trim()}";

            var stageRunConversations = await _taskRepository.GetConversationsAsync(epic.Id, cancellationToken)
                ?? Array.Empty<Conversation>();
            foreach (var conversation in stageRunConversations.Where(c =>
                c.ConversationType == ConversationType.StageRun
                && c.Status is StageExecutionStatus.Running or StageExecutionStatus.WaitingForHuman or StageExecutionStatus.Interrupted or StageExecutionStatus.Pending))
            {
                await _taskRepository.CompleteConversationAsync(
                    conversation.Id,
                    StageExecutionStatus.Cancelled,
                    summary: reason,
                    cancellationToken: cancellationToken);
            }

            TaskTerminalStateHelper.ApplyTerminalState(epic, TaskOverallStatus.Closed, clearCurrentStageId: true);

            await _taskRepository.UpdateWithHistoryAsync(
                epic,
                dependsOn: null,
                changedBy: effectiveActor,
                reason: reason,
                cancellationToken: cancellationToken);
            await _dependencyStore.UpdateTaskStatusAsync(epic.Id, TaskOverallStatus.Closed, cancellationToken);
            await _dependencyStore.SetWaitingForHumanAsync(epic.Id, false, cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

            await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, epic.Id, "epic-approved", cancellationToken);
            await _workspacePreparer.RemoveWorktreeSafeAsync(workspace, epic.Id, "epic-approved", CancellationToken.None);

            await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, epic, cancellationToken);
            await _workspacePreparer.ArchiveTaskMarkdownSafeAsync(workspace, epic, cancellationToken);

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = epic.Id,
                Level = LogLevel.Information,
                Source = effectiveActor,
                Message = reason,
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            closedEpic = epic;
        }

        // Cascade unblock dependents strictly outside locks.
        await CascadeUnblockDependentTasksAsync(closedEpic, cancellationToken);
        return new CompleteTaskResult(CompleteTaskStatus.Completed);
    }

    public Task CascadeUnblockDependentsAsync(ForgeTask task, CancellationToken cancellationToken = default) =>
        CascadeUnblockDependentTasksAsync(task, cancellationToken);

    public Task<IReadOnlyList<int>> SyncMergedPullRequestsAsync(
        int workspaceId,
        CancellationToken cancellationToken = default) =>
        SyncMergedPullRequestsAsync(workspaceId, cancelActiveExecution: null, cancellationToken);

    public Task<IReadOnlyList<int>> SyncMergedPullRequestsAsync(
        int workspaceId,
        Action<int>? cancelActiveExecution,
        CancellationToken cancellationToken = default) =>
        _workspacePreparer.SyncMergedPullRequestsAsync(
            workspaceId,
            (mergedTaskId, ct) => CloseExternallyMergedTaskInternalAsync(mergedTaskId, AuditActors.System, cancelActiveExecution, ct),
            cancellationToken);

    private async Task CascadeUnblockDependentTasksAsync(ForgeTask task, CancellationToken cancellationToken)
    {
        var unblocked = await _dependencyEngine.ResolveCascadeUnblockedTasksAsync(task.Id);
        if (unblocked.Count > 0)
        {
            var unblockedTasks = await _taskRepository.GetByIdsAsync(unblocked, cancellationToken);
            var foundIds = unblockedTasks.Select(t => t.Id).ToHashSet();
            var missingIds = unblocked.Where(id => !foundIds.Contains(id)).ToList();
            if (missingIds.Count > 0)
            {
                var missingList = string.Join(", ", missingIds);
                _logger.LogCritical("ForgeTask #{PrereqId} cascade unblocking failed: dependent task(s) [{MissingIds}] not found in task repository.", task.Id, missingList);
                throw new TaskNotFoundException(missingIds[0], $"Dependent task #{missingIds[0]} unblocked by task #{task.Id} was not found in task repository.");
            }

            var orderedUnblocked = unblockedTasks
                .OrderBy(t => t.Priority)     // 1 (Highest) first
                .ThenBy(t => t.CreatedAt)    // Older tasks first on priority tie
                .ToList();

            foreach (var unblockedTask in orderedUnblocked)
            {
                if (unblockedTask.Status != TaskOverallStatus.Open || unblockedTask.IsWaitingForHuman)
                {
                    _logger.LogDebug(
                        "ForgeTask #{PrereqId} completed; skipping cascade enqueue for dependent task #{UnblockedId} because status is {Status} (WaitingForHuman: {IsWaitingForHuman}).",
                        task.Id, unblockedTask.Id, unblockedTask.Status, unblockedTask.IsWaitingForHuman);
                    continue;
                }

                if (unblockedTask.HasExecutionRun)
                {
                    _logger.LogInformation(
                        "ForgeTask #{PrereqId} completed; skipping cascade enqueue for dependent task #{UnblockedId} because it is already in-flight.",
                        task.Id, unblockedTask.Id);
                    continue;
                }

                if (_jobQueue.IsJobActive(unblockedTask.LastHangfireJobId))
                {
                    _logger.LogInformation(
                        "ForgeTask #{PrereqId} completed; skipping cascade enqueue for dependent task #{UnblockedId} because job '{JobId}' is already active.",
                        task.Id, unblockedTask.Id, unblockedTask.LastHangfireJobId);
                    continue;
                }

                _logger.LogInformation(
                    "ForgeTask #{PrereqId} completed; unblocked dependent task #{UnblockedId} (Priority: {Priority}).",
                    task.Id, unblockedTask.Id, unblockedTask.Priority);

                var unblockedPipeline = await _pipelineProvider.GetPipelineAsync(unblockedTask, cancellationToken);
                var initialStage = unblockedPipeline.InitialStage
                    ?? throw new WorkflowValidationException($"Workflow does not contain an initial stage for unblocked task #{unblockedTask.Id}.");
                if (!string.IsNullOrWhiteSpace(unblockedTask.LastHangfireJobId))
                {
                    await _taskRepository.UpdateLastHangfireJobIdAsync(unblockedTask.Id, null, cancellationToken);
                    unblockedTask.LastHangfireJobId = null;
                }
                var jobId = _jobQueue.EnqueueStage(unblockedTask.Id, initialStage.QueueTier, unblockedTask.Priority);
                unblockedTask.IsDeferredByPause = false;
                unblockedTask.LastHangfireJobId = jobId;
                await _taskRepository.UpdateSchedulingStateAsync(unblockedTask.Id, jobId, isDeferredByPause: false, cancellationToken);
            }
        }
    }

    public async Task<bool> TryReevaluateParentEpicAsync(
        int parentEpicTaskId,
        CancellationToken cancellationToken = default)
    {
        if (parentEpicTaskId <= 0)
        {
            return false;
        }

        var initialEpic = await _taskRepository.GetByIdAsync(parentEpicTaskId, cancellationToken);
        if (initialEpic == null)
        {
            throw new TaskNotFoundException(parentEpicTaskId, $"Parent Epic task #{parentEpicTaskId} was not found in task repository.");
        }

        if (initialEpic.Kind != TaskKind.Epic)
        {
            _logger.LogWarning("Skipping parent Epic re-evaluation for task #{TaskId} because its kind is {Kind}.", initialEpic.Id, initialEpic.Kind);
            return false;
        }

        using var lockReleaser = await _workspacePreparer.AcquireTaskLockAsync(initialEpic.WorkspaceId, initialEpic.Id, cancellationToken);

        var epicTask = await _taskRepository.GetByIdAsync(parentEpicTaskId, cancellationToken);
        if (epicTask == null)
        {
            throw new TaskNotFoundException(parentEpicTaskId, $"Parent Epic task #{parentEpicTaskId} was not found in task repository.");
        }

        if (epicTask.Kind != TaskKind.Epic)
        {
            _logger.LogWarning("Skipping parent Epic re-evaluation for task #{TaskId} because its kind is {Kind}.", epicTask.Id, epicTask.Kind);
            return false;
        }

        if (epicTask.Status != TaskOverallStatus.Open || epicTask.IsWaitingForHuman)
        {
            _logger.LogDebug(
                "Skipping auto-enqueue for parent Epic #{EpicId} because status is {Status} (WaitingForHuman: {IsWaitingForHuman}).",
                epicTask.Id, epicTask.Status, epicTask.IsWaitingForHuman);
            return false;
        }

        if (epicTask.HasExecutionRun)
        {
            _logger.LogInformation(
                "Skipping auto-enqueue for parent Epic #{EpicId} because it is already in-flight.",
                epicTask.Id);
            return false;
        }

        if (_jobQueue.IsJobActive(epicTask.LastHangfireJobId))
        {
            _logger.LogInformation(
                "Skipping auto-enqueue for parent Epic #{EpicId} because job '{JobId}' is already active.",
                epicTask.Id, epicTask.LastHangfireJobId);
            return false;
        }

        var isReady = await _dependencyEngine.IsReadyForExecutionAsync(epicTask.Id, cancellationToken);
        if (!isReady)
        {
            return false;
        }

        _logger.LogInformation(
            "All gating conditions satisfied for parent Epic #{EpicId} (Priority: {Priority}); auto-enqueueing initial verification stage.",
            epicTask.Id, epicTask.Priority);

        var epicPipeline = await _pipelineProvider.GetPipelineAsync(epicTask, cancellationToken);
        var initialStage = epicPipeline.InitialStage
            ?? throw new WorkflowValidationException($"Workflow does not contain an initial stage for Epic #{epicTask.Id}.");

        if (!string.IsNullOrWhiteSpace(epicTask.LastHangfireJobId))
        {
            await _taskRepository.UpdateLastHangfireJobIdAsync(epicTask.Id, null, cancellationToken);
            epicTask.LastHangfireJobId = null;
        }

        var jobId = _jobQueue.EnqueueStage(epicTask.Id, initialStage.QueueTier, epicTask.Priority);
        epicTask.IsDeferredByPause = false;
        epicTask.LastHangfireJobId = jobId;
        await _taskRepository.UpdateSchedulingStateAsync(epicTask.Id, jobId, isDeferredByPause: false, cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = epicTask.Id,
            StageId = initialStage.StageId,
            Level = LogLevel.Information,
            Source = AuditActors.TaskOrchestrator,
            Message = $"Epic #{epicTask.Id} unblocked after all active child tasks closed; auto-enqueued to stage '{initialStage.StageId}' ({initialStage.QueueTier}, JobId: {jobId}).",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        return true;
    }

    public async Task InitiateConflictResolutionAsync(
        ForgeTask task,
        Workspace workspace,
        PipelineContext pipelineContext,
        IReadOnlyList<string> conflictedFiles,
        CancellationToken cancellationToken = default,
        bool discardApproval = false)
    {
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);

        var lifetimeDetections = (pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.LifetimeConflictDetections) ?? 0) + 1;
        pipelineContext.DataBag.Set(PipelineDataBagKeys.LifetimeConflictDetections, lifetimeDetections);
        pipelineContext.DataBag.Set(PipelineDataBagKeys.ConflictResolutionAttempts, 0);

        var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
        var conflictTargetStage = pipeline.ResolveConflictResolutionTargetStage();

        if (lifetimeDetections >= ConflictResolutionConstants.MaxLifetimeConflictDetections)
        {
            var escalationMsg = $"Task has experienced {ConflictResolutionConstants.MaxLifetimeConflictDetections} distinct merge conflicts against advancing base branch. Escalated to maintainer to rebase manually.";
            _logger.LogWarning("Task #{TaskId}: {Message}", task.Id, escalationMsg);

            task.IsWaitingForHuman = true;
            task.InterruptedStageId = conflictTargetStage.StageId;
            pipelineContext.SyncDataBagToTask();

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: AuditActors.System,
                reason: escalationMsg,
                cancellationToken: cancellationToken);
            await _dependencyStore.SetWaitingForHumanAsync(task.Id, true, cancellationToken);
            await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
            await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, "waiting-for-human", cancellationToken);

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                Level = LogLevel.Warning,
                Message = escalationMsg,
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            return;
        }

        pipelineContext.DataBag.Set(PipelineDataBagKeys.ConflictFiles, conflictedFiles.ToList());
        pipelineContext.DataBag.Set(PipelineDataBagKeys.ConflictBaseBranch, task.BaseBranch);
        pipelineContext.DataBag.Set(PipelineDataBagKeys.ConflictDetectedAt, DateTime.UtcNow);

        task.Status = TaskOverallStatus.Open;
        task.CurrentStageId = conflictTargetStage.StageId;
        task.IsWaitingForHuman = false;
        pipelineContext.SyncDataBagToTask();

        var reason = discardApproval
            ? string.Format(ConflictResolutionConstants.AuditApprovalDiscardedFormat, task.BaseBranch)
            : string.Format(ConflictResolutionConstants.AuditConflictResolutionRoutedFormat, task.BaseBranch);

        task.LastHangfireJobId = _jobQueue.EnqueueStage(task.Id, conflictTargetStage.QueueTier, task.Priority);

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: AuditActors.TaskOrchestrator,
            reason: reason,
            cancellationToken: cancellationToken);

        await _dependencyStore.UpdateTaskStatusAsync(task.Id, TaskOverallStatus.Open, cancellationToken);
        await _dependencyStore.SetWaitingForHumanAsync(task.Id, false, cancellationToken);
        await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Warning,
            Message = reason,
            Timestamp = DateTime.UtcNow
        }, cancellationToken);
    }
}

