using System.Text;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Central implementation of <see cref="ITaskOrchestrator"/> orchestrating stage and cohort pipeline execution,
/// delegating workspace/Git/markdown preparation to <see cref="ITaskWorkspacePreparer"/>,
/// merge gate and DAG cascade unblocking to <see cref="ITaskMergeAndCascadeCoordinator"/>,
/// and human interaction lifecycle mutations to <see cref="ITaskLifecycleMutationCoordinator"/>.
/// </summary>
public class TaskOrchestrator : ITaskOrchestrator
{
    private readonly ITaskRepository _taskRepository;
    private readonly ITaskWorkspacePreparer _workspacePreparer;
    private readonly ITaskMergeAndCascadeCoordinator _mergeAndCascadeCoordinator;
    private readonly ITaskLifecycleMutationCoordinator _lifecycleMutationCoordinator;
    private readonly IHarnessRegistry _harnessRegistry;
    private readonly IAgentActivityStreamer _streamer;
    private readonly IOperationsControlService _operationsControlService;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly ITaskAttachmentRepository _attachmentRepository;
    private readonly ILogger<TaskOrchestrator> _logger;

    private static readonly TimeSpan PauseAbortTimeout = TimeSpan.FromSeconds(5);

    public TaskOrchestrator(
        ITaskRepository taskRepository,
        ITaskWorkspacePreparer workspacePreparer,
        ITaskMergeAndCascadeCoordinator mergeAndCascadeCoordinator,
        ITaskLifecycleMutationCoordinator lifecycleMutationCoordinator,
        IHarnessRegistry harnessRegistry,
        IAgentActivityStreamer streamer,
        IOperationsControlService operationsControlService,
        IOperationsTelemetryService telemetryService,
        ITaskAttachmentRepository attachmentRepository,
        ILogger<TaskOrchestrator> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workspacePreparer = workspacePreparer ?? throw new ArgumentNullException(nameof(workspacePreparer));
        _mergeAndCascadeCoordinator = mergeAndCascadeCoordinator ?? throw new ArgumentNullException(nameof(mergeAndCascadeCoordinator));
        _lifecycleMutationCoordinator = lifecycleMutationCoordinator ?? throw new ArgumentNullException(nameof(lifecycleMutationCoordinator));
        _harnessRegistry = harnessRegistry ?? throw new ArgumentNullException(nameof(harnessRegistry));
        _streamer = streamer ?? throw new ArgumentNullException(nameof(streamer));
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _attachmentRepository = attachmentRepository ?? throw new ArgumentNullException(nameof(attachmentRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    [Hangfire.AutomaticRetry(Attempts = 0, OnAttemptsExceeded = Hangfire.AttemptsExceededAction.Fail)]
    public async Task ProcessTaskAsync(int taskId, CancellationToken cancellationToken = default)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            _logger.LogError("ForgeTask #{TaskId} not found for processing.", taskId);
            return;
        }

        if (task.Status is TaskOverallStatus.Triage or TaskOverallStatus.Draft or TaskOverallStatus.Suggested or TaskOverallStatus.Cancelled or TaskOverallStatus.Closed or TaskOverallStatus.Rejected or TaskOverallStatus.Failed)
        {
            _logger.LogInformation("ForgeTask #{TaskId} is in non-runnable {Status} status; aborting execution.", taskId, task.Status);
            return;
        }

        if (_operationsControlService.IsPaused)
        {
            _logger.LogInformation("Task #{TaskId} execution deferred: operations are globally paused.", taskId);
            if (task.Status == TaskOverallStatus.Open)
            {
                task.IsDeferredByPause = true;
                await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
            }
            return;
        }

        // The cancellation source is registered only once the task lock is held, so that a duplicate job
        // waiting on the lock can never cancel the execution that is already running.
        CancellationTokenSource? taskCts = null;
        IWorkflowStage? currentExecutingStage = null;
        AgentProfile? currentExecutingProfile = null;
        PipelineContext? pipelineContext = null;
        var cohortSw = System.Diagnostics.Stopwatch.StartNew();
        CohortExitReason cohortExitReason = CohortExitReason.Aborted;
        var lockAcquired = false;
        int? parentEpicIdToReevaluate = null;
        ForgeTask? verifiedEpicToCascade = null;

        try
        {
            var initialJobId = task.LastHangfireJobId;

            // 1. ForgeTask Lock Acquisition (Enables concurrent execution of different tasks on the same workspace)
            using var lockReleaser = await _workspacePreparer.AcquireTaskLockAsync(task.WorkspaceId, task.Id, cancellationToken);
            lockAcquired = true;

            cancellationToken.ThrowIfCancellationRequested();

            // Re-read task state after acquiring the lock to guarantee we have the latest persisted state
            var reloadedTask = await _taskRepository.GetByIdAsync(task.Id, cancellationToken);
            if (reloadedTask == null)
            {
                _logger.LogError("ForgeTask #{TaskId} not found after acquiring lock.", taskId);
                return;
            }

            // The task may be non-runnable or have been cancelled, closed, rejected, failed, or returned to Suggested while waiting for the lock.
            if (reloadedTask.Status is TaskOverallStatus.Triage or TaskOverallStatus.Draft or TaskOverallStatus.Suggested or TaskOverallStatus.Cancelled or TaskOverallStatus.Closed or TaskOverallStatus.Rejected or TaskOverallStatus.Failed)
            {
                _logger.LogInformation("ForgeTask #{TaskId} is now in {Status} status; aborting execution.", taskId, reloadedTask.Status);
                if (reloadedTask.Status == TaskOverallStatus.Cancelled)
                {
                    cohortExitReason = CohortExitReason.Cancelled;
                }
                else if (reloadedTask.Status == TaskOverallStatus.Failed)
                {
                    cohortExitReason = CohortExitReason.Failed;
                }
                return;
            }

            // Detect if this execution was superseded by a restart or re-enqueue while waiting for the lock.
            if (!string.IsNullOrWhiteSpace(initialJobId) && !string.IsNullOrWhiteSpace(reloadedTask.LastHangfireJobId) && !string.Equals(reloadedTask.LastHangfireJobId, initialJobId, StringComparison.Ordinal))
            {
                _logger.LogInformation("ForgeTask #{TaskId} execution was superseded while waiting for lock (Old JobId: '{OldJobId}', New JobId: '{NewJobId}'); aborting stale execution.",
                    taskId, initialJobId, reloadedTask.LastHangfireJobId);
                lockAcquired = false;
                return;
            }

            task = reloadedTask;

            if (_operationsControlService.IsPaused)
            {
                _logger.LogInformation("Task #{TaskId} execution deferred after acquiring lock: operations are globally paused.", taskId);
                cohortExitReason = CohortExitReason.Paused;
                if (task.Status == TaskOverallStatus.Open)
                {
                    task.IsDeferredByPause = true;
                    await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
                }
                return;
            }

            // 2. DAG Readiness Check (under the task lock so clearing a stale LastHangfireJobId
            //    is linearizable with TryScheduleOpenTaskIfReadyAsync and cannot clobber a superseding job)
            if (!await _mergeAndCascadeCoordinator.EnsureReadyForExecutionAsync(task, cancellationToken))
            {
                if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
                {
                    await _taskRepository.UpdateLastHangfireJobIdAsync(task.Id, null, cancellationToken);
                    task.LastHangfireJobId = null;
                }
                lockAcquired = false;
                return;
            }

            taskCts = _lifecycleMutationCoordinator.RegisterExecutionCancellation(task.Id, cancellationToken);
            cancellationToken = taskCts.Token;

            var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
            if (workspace == null)
            {
                var err = $"Workspace #{task.WorkspaceId} not found for task #{taskId}.";
                _logger.LogError(err);
                cohortExitReason = CohortExitReason.Failed;
                task.Status = TaskOverallStatus.Failed;
                await _taskRepository.UpdateWithHistoryAsync(
                    task,
                    dependsOn: null,
                    changedBy: AuditActors.TaskOrchestrator,
                    reason: err,
                    cancellationToken: cancellationToken);
                await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Failed, cancellationToken);
                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = task.Id,
                    Level = LogLevel.Error,
                    Message = err,
                    Timestamp = DateTime.UtcNow
                }, cancellationToken);
                return;
            }

            // BareHost workspaces run directly on the host filesystem: serialize task execution per workspace using the
            // workspace-wide sentinel task lock (orthogonal to the non-reentrant canonical Git lock acquired later).
            using var bareHostExecutionLock = workspace.ExecutionMode == ExecutionMode.BareHost
                && task.Id != NightCodeForge.Core.Concurrency.WorkspaceLockProvider.WorkspaceExecutionSentinelTaskId
                ? await _workspacePreparer.AcquireTaskLockAsync(workspace.Id, NightCodeForge.Core.Concurrency.WorkspaceLockProvider.WorkspaceExecutionSentinelTaskId, cancellationToken)
                : null;

            if (bareHostExecutionLock != null)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var reloadedAfterBareHost = await _taskRepository.GetByIdAsync(task.Id, cancellationToken);
                if (reloadedAfterBareHost == null)
                {
                    _logger.LogError("ForgeTask #{TaskId} not found after acquiring BareHost workspace lock.", taskId);
                    return;
                }

                if (reloadedAfterBareHost.Status is TaskOverallStatus.Triage or
                    TaskOverallStatus.Draft or
                    TaskOverallStatus.Suggested or
                    TaskOverallStatus.Cancelled or
                    TaskOverallStatus.Closed or
                    TaskOverallStatus.Rejected or
                    TaskOverallStatus.Failed)
                {
                    _logger.LogInformation("ForgeTask #{TaskId} is now in {Status} status after acquiring BareHost workspace lock; aborting execution.", taskId, reloadedAfterBareHost.Status);
                    if (reloadedAfterBareHost.Status == TaskOverallStatus.Cancelled)
                    {
                        cohortExitReason = CohortExitReason.Cancelled;
                    }
                    else if (reloadedAfterBareHost.Status == TaskOverallStatus.Failed)
                    {
                        cohortExitReason = CohortExitReason.Failed;
                    }
                    return;
                }

                if (!string.IsNullOrWhiteSpace(initialJobId) &&
                    !string.IsNullOrWhiteSpace(reloadedAfterBareHost.LastHangfireJobId) &&
                    !string.Equals(reloadedAfterBareHost.LastHangfireJobId, initialJobId, StringComparison.Ordinal))
                {
                    _logger.LogInformation("ForgeTask #{TaskId} execution was superseded while waiting for BareHost workspace lock (Old JobId: '{OldJobId}', New JobId: '{NewJobId}'); aborting stale execution.",
                        taskId, initialJobId, reloadedAfterBareHost.LastHangfireJobId);
                    lockAcquired = false;
                    return;
                }

                task = reloadedAfterBareHost;

                if (_operationsControlService.IsPaused)
                {
                    _logger.LogInformation("Task #{TaskId} execution deferred after acquiring BareHost workspace lock: operations are globally paused.", taskId);
                    cohortExitReason = CohortExitReason.Paused;
                    if (task.Status == TaskOverallStatus.Open)
                    {
                        task.IsDeferredByPause = true;
                        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
                    }
                    return;
                }
            }

            // Resolve workflow pipeline before GitHub issue claim so non-task-review initial stages still trigger first-run claim.
            var pipeline = await _mergeAndCascadeCoordinator.GetPipelineAsync(task, cancellationToken);
            var isVerifyOnBaseBranch = pipeline.ExecutionMode == WorkflowExecutionMode.VerifyOnBaseBranch;

            var isGitHubLinkedTask = string.Equals(task.ExternalSource, GitHubSyncConstants.ExternalSourceGitHub, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(task.ExternalReferenceId);
            var canAutoCreateGitHubIssue = workspace.GitHubSettings is { Enabled: true, TaskMirroringEnabled: true, CreateGitHubIssuesForLocalTasks: true }
                && string.IsNullOrWhiteSpace(task.ExternalReferenceId);
            if (!isVerifyOnBaseBranch
                && !task.HasExecutionRun
                && (string.IsNullOrWhiteSpace(task.CurrentStageId) || string.Equals(task.CurrentStageId, pipeline.InitialStage?.StageId, StringComparison.OrdinalIgnoreCase))
                && (isGitHubLinkedTask || canAutoCreateGitHubIssue))
            {
                var claimAllowed = await _workspacePreparer.TryClaimIssueForExecutionAsync(task, workspace, cancellationToken);
                if (!claimAllowed)
                {
                    await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
                    if (task.Status == TaskOverallStatus.Cancelled)
                    {
                        await _workspacePreparer.ArchiveTaskMarkdownSafeAsync(workspace, task, cancellationToken);
                    }
                    cohortExitReason = task.Status == TaskOverallStatus.Cancelled
                        ? CohortExitReason.Cancelled
                        : CohortExitReason.WaitingForHuman;
                    return;
                }
            }

            // 3. Branch & Environment Setup
            try
            {
                Task OnBaseBranchResolvedAsync(string previousBaseBranch, string resolvedBaseBranch, CancellationToken ct) =>
                    _taskRepository.UpdateWithHistoryAsync(
                        task,
                        dependsOn: null,
                        changedBy: AuditActors.TaskOrchestrator,
                        reason: $"Resolved BaseBranch from \"{previousBaseBranch}\" to workspace default \"{resolvedBaseBranch}\"",
                        cancellationToken: ct);

                if (isVerifyOnBaseBranch)
                {
                    await _workspacePreparer.PrepareVerificationCheckoutAsync(
                        workspace,
                        task,
                        OnBaseBranchResolvedAsync,
                        cancellationToken);
                }
                else
                {
                    await _workspacePreparer.PrepareTaskBranchAndMirrorAsync(
                        workspace,
                        task,
                        OnBaseBranchResolvedAsync,
                        cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed checking out feature branch for task #{TaskId}", taskId);
                cohortExitReason = CohortExitReason.Failed;
                task.Status = TaskOverallStatus.Failed;
                await _taskRepository.UpdateWithHistoryAsync(
                    task,
                    dependsOn: null,
                    changedBy: AuditActors.TaskOrchestrator,
                    reason: $"Failed checkout branch: {ex.Message}",
                    cancellationToken: cancellationToken);
                await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Failed, cancellationToken);
                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = task.Id,
                    Level = LogLevel.Error,
                    Message = $"Failed checkout branch: {ex.Message}",
                    Timestamp = DateTime.UtcNow
                }, cancellationToken);
                return;
            }

            // 4. Resolve Stage & Pipeline
            IWorkflowStage? stage;

            if (string.IsNullOrWhiteSpace(task.CurrentStageId))
            {
                stage = pipeline.Stages.FirstOrDefault();
                if (stage != null)
                {
                    task.CurrentStageId = stage.StageId;
                }
            }
            else
            {
                stage = pipeline.GetStage(task.CurrentStageId);
            }

            if (stage == null)
            {
                var err = $"Stage '{task.CurrentStageId}' not found in pipeline for task #{taskId}.";
                _logger.LogError(err);
                cohortExitReason = CohortExitReason.Failed;
                task.Status = TaskOverallStatus.Failed;
                await _taskRepository.UpdateWithHistoryAsync(
                    task,
                    dependsOn: null,
                    changedBy: AuditActors.TaskOrchestrator,
                    reason: err,
                    cancellationToken: cancellationToken);
                await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Failed, cancellationToken);
                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = task.Id,
                    Level = LogLevel.Error,
                    Message = err,
                    Timestamp = DateTime.UtcNow
                }, cancellationToken);
                return;
            }

            currentExecutingStage = stage;

            bool isResumedRun = task.IsWaitingForHuman || !string.IsNullOrWhiteSpace(task.InterruptedStageId);
            string? activeInterruptedStageId = task.InterruptedStageId ?? (task.IsWaitingForHuman ? task.CurrentStageId : null);
            if (task.IsWaitingForHuman)
            {
                task.IsWaitingForHuman = false;
                await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
            }
            if (!string.IsNullOrWhiteSpace(task.InterruptedStageId))
            {
                task.InterruptedStageId = null;
            }
            if (task.IsDeferredByPause)
            {
                task.IsDeferredByPause = false;
                await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
            }

            var resolvedPaths = _workspacePreparer.ResolveWorkspacePaths(workspace, task.Id);
            var taskWorkingPath = resolvedPaths.TaskWorkingPath;
            var hostRepoPath = resolvedPaths.HostRepoPath;
            var targetSyncPath = resolvedPaths.TargetSyncPath;

            pipelineContext = new PipelineContext(task, workspace)
            {
                WorkingDirectory = taskWorkingPath,
                Pipeline = pipeline
            };

            // Explicit maintainer resume after an escalation: grant a fresh conflict-resolution budget.
            if (isResumedRun &&
                (pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.ConflictResolutionAttempts) ?? 0) >= ConflictResolutionConstants.MaxConflictResolutionAttempts)
            {
                pipelineContext.DataBag.Set(PipelineDataBagKeys.ConflictResolutionAttempts, 0);
            }

            var isFirstIteration = true;

            while (!cancellationToken.IsCancellationRequested)
            {
                // 1. Check Global Pause
                if (_operationsControlService.IsPaused)
                {
                    _logger.LogInformation("Task #{TaskId} execution deferred: operations are globally paused.", taskId);
                    task.IsDeferredByPause = true;
                    task.CurrentStageId = stage.StageId;
                    task.InterruptedStageId = activeInterruptedStageId ?? stage.StageId;
                    pipelineContext.SyncDataBagToTask();
                    await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
                    cohortExitReason = CohortExitReason.Paused;
                    return;
                }

                // 2. Check Urgent Preemption (skipped on the first iteration)
                if (!isFirstIteration && await _mergeAndCascadeCoordinator.HasUrgentJobsWaitingAsync(cancellationToken))
                {
                    _logger.LogInformation("Cooperatively yielding task #{TaskId} before stage '{StageId}' (not yet executed; CurrentStageId == StageId, resume re-enters here) for pending P1 Urgent job.", task.Id, stage.StageId);
                    task.CurrentStageId = stage.StageId;
                    task.InterruptedStageId = activeInterruptedStageId;
                    pipelineContext.SyncDataBagToTask();
                    task.LastHangfireJobId = _mergeAndCascadeCoordinator.EnqueueStage(task.Id, stage.QueueTier, task.Priority);
                    await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
                    cohortExitReason = CohortExitReason.Yielded;
                    return;
                }

                isFirstIteration = false;

                currentExecutingStage = stage;
                task.CurrentStageId = stage.StageId;

                // Persist current stage immediately so UI / Kanban / DAG shows task is actively executing
                var stageIndex = pipeline.Stages.ToList().FindIndex(s => string.Equals(s.StageId, stage.StageId, StringComparison.OrdinalIgnoreCase));
                var stageOrder = stageIndex >= 0 ? stageIndex + 1 : 1;
                task.HasExecutionRun = true;
                task.MaxExecutedStageOrder = Math.Max(task.MaxExecutedStageOrder, stageOrder);
                await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);

                // Resolve Agent Profile matching interrupted profile or current stage, or fallback to first
                var profile = await _workspacePreparer.ResolveAgentProfileAsync(workspace, task, stage.StageId, cancellationToken);
                currentExecutingProfile = profile;
                pipelineContext.CurrentProfile = profile;

                // Record active executing task authoritatively in telemetry
                var isDeterministic = stage.Kind == WorkflowStageKind.Deterministic;
                var queueName = isDeterministic
                    ? DeterministicStageConstants.CpuDeterministicQueue
                    : DeterministicStageConstants.LlmInferenceQueue;
                var hardwareTarget = isDeterministic
                    ? "Deterministic CPU"
                    : (string.Equals(profile?.HarnessId, StandardHarnessIds.Acp, StringComparison.OrdinalIgnoreCase)
                        ? "Antigravity ACP"
                        : "Local GPU");

                _telemetryService.RecordActiveTask(new ActiveTaskSummary(
                    task.Id,
                    task.Title ?? string.Empty,
                    stage.StageId,
                    task.Priority,
                    queueName,
                    DateTime.UtcNow,
                    hardwareTarget));

                if (stage.Kind == WorkflowStageKind.Agentic && profile != null && task.Difficulty > TaskDifficulty.Standard)
                {
                    await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                    {
                        TaskId = task.Id,
                        StageId = stage.StageId,
                        Level = LogLevel.Information,
                        Source = AuditActors.TaskOrchestrator,
                        Message = $"Task #{task.Id} [{task.Difficulty}]: running stage '{stage.StageId}' with harness '{profile.HarnessId}', model '{profile.ModelName}' (thinking: {profile.ThinkingEffort}).",
                        Timestamp = DateTime.UtcNow
                    }, cancellationToken);
                }

                if (stage.Kind == WorkflowStageKind.Agentic && !HasCustomHandler(stage))
                {
                    if (profile == null)
                    {
                        var notFoundEx = new AgentProfileNotFoundException(stage.StageId, workspace.Id);
                        _logger.LogError(notFoundEx, "Agent profile not found for stage '{StageId}' in workspace #{WorkspaceId}", stage.StageId, workspace.Id);
                        task.Status = TaskOverallStatus.Failed;
                        await _taskRepository.UpdateWithHistoryAsync(
                            task,
                            dependsOn: null,
                            changedBy: AuditActors.TaskOrchestrator,
                            reason: notFoundEx.Message,
                            cancellationToken: cancellationToken);
                        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Failed, cancellationToken);
                        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                        {
                            TaskId = task.Id,
                            Level = LogLevel.Error,
                            Message = notFoundEx.Message,
                            Timestamp = DateTime.UtcNow
                        }, cancellationToken);

                        cohortExitReason = CohortExitReason.Failed;
                        throw notFoundEx;
                    }
                }

                // Start Conversation immediately for deterministic stages so Task Inspector tracks active run and progression in real-time
                Conversation? deterministicConv = null;
                bool deterministicConvFinalized = false;
                string? deterministicFailureSummary = null;
                IReadOnlyDictionary<int, Services.TaskBaselineEntry>? baselineSnapshot = null;
                bool wasResumedStageRun = isResumedRun;
                bool modifiedDuringPreResumeSync = false;
                StageExecutionResult? result = null;
                StageExecutionRecord? record = null;
                var startedAt = DateTime.UtcNow;
                int durationMs = 0;

                if (stage.Kind == WorkflowStageKind.Deterministic)
                {
                    try
                    {
                        var existingStageConvs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
                        var maxExistingAttempt = (existingStageConvs ?? Array.Empty<Conversation>())
                            .Where(c => string.Equals(c.StageId, stage.StageId, StringComparison.OrdinalIgnoreCase))
                            .Select(c => c.AttemptIndex)
                            .DefaultIfEmpty(0)
                            .Max();
                        int attemptIndex = Math.Max(
                            (pipelineContext.StageRetries.GetValueOrDefault(stage.StageId, 0)) + 1,
                            maxExistingAttempt + 1);
                        deterministicConv = await _taskRepository.StartConversationAsync(
                            task.Id,
                            stage.StageId,
                            WorkflowStageKind.Deterministic,
                            attemptIndex,
                            agentProfileId: null,
                            harnessId: StandardHarnessIds.NativeCli,
                            modelName: DeterministicStageConstants.CpuModelName,
                            cancellationToken: cancellationToken);

                        pipelineContext.CurrentConversation = deterministicConv;

                        // Turn 1: User prompt
                        await _taskRepository.AddConversationTurnAsync(
                            deterministicConv.Id,
                            StageTurnRole.User,
                            content: $"Execute deterministic gate '{stage.DisplayName}' ({stage.StageId})",
                            cancellationToken: cancellationToken);
                    }
                    catch (Exception dex)
                    {
                        _logger.LogWarning(dex, "Failed starting deterministic conversation for task #{TaskId}, stage '{StageId}'", task.Id, stage.StageId);
                    }
                }

                try
                {
                    try
                    {
                        var stageStartedMetadata = new Dictionary<string, object?>
                        {
                            [AgentActivityMetadataKeys.StageKind] = stage.Kind.ToString(),
                            [AgentActivityMetadataKeys.TaskTitle] = task.Title,
                            [AgentActivityMetadataKeys.Priority] = task.Priority,
                            [AgentActivityMetadataKeys.QueueType] = stage.Kind == WorkflowStageKind.Deterministic
                                ? DeterministicStageConstants.CpuDeterministicQueue
                                : DeterministicStageConstants.LlmInferenceQueue
                        };
                        if (stage.Kind == WorkflowStageKind.Agentic && profile != null)
                        {
                            stageStartedMetadata[AgentActivityMetadataKeys.HarnessId] = profile.HarnessId;
                            stageStartedMetadata[AgentActivityMetadataKeys.ModelName] = profile.ModelName;
                            if (task.Difficulty > TaskDifficulty.Standard)
                            {
                                stageStartedMetadata[AgentActivityMetadataKeys.Difficulty] = task.Difficulty.ToString();
                            }
                        }

                        await _streamer.BroadcastAsync(new AgentActivityEvent(
                            Guid.NewGuid().ToString("N"),
                            task.Id,
                            stage.StageId,
                            AgentActivityKind.StageStarted,
                            $"Starting stage '{stage.StageId}'",
                            DateTime.UtcNow,
                            stageStartedMetadata), cancellationToken);
                    }
                    catch (Exception sex)
                    {
                        _logger.LogDebug(sex, "Failed broadcasting stage started event for task #{TaskId}", task.Id);
                    }

                    var preSyncOutcome = await _workspacePreparer.SyncPreStageMarkdownAsync(
                        workspace,
                        task,
                        pipelineContext,
                        stage,
                        targetSyncPath,
                        hostRepoPath,
                        isResumedRun,
                        cancellationToken);
                    baselineSnapshot = preSyncOutcome.BaselineSnapshot;
                    modifiedDuringPreResumeSync = preSyncOutcome.ModifiedDuringPreResumeSync;
                    isResumedRun = false;

                    // Gate 1: Pre-Implementation Baseline Synchronization
                    if (string.Equals(stage.StageId, StandardStageIds.PreImplementationBaseline, StringComparison.OrdinalIgnoreCase))
                    {
                        await ExecuteGate1BaselineSyncAsync(workspace, task, stage, deterministicConv, v => deterministicConvFinalized = v, cancellationToken);
                    }

                    // Marker Materialization at conflict resolution / implementation stage start
                    if (IsConflictTargetStage(pipeline, stage))
                    {
                        await _workspacePreparer.MaterializeConflictMarkersForImplementationAsync(workspace, task, pipelineContext, cancellationToken);
                    }

                    startedAt = DateTime.UtcNow;

                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (stage.Kind == WorkflowStageKind.Agentic && !HasCustomHandler(stage))
                        {
                            var harnessId = profile!.HarnessId;
                            if (_harnessRegistry.TryGetHarness(harnessId, out var harness) && harness != null)
                            {
                                var lastCheckpoint = task.Checkpoints?.OrderByDescending(c => c.CreatedAt).FirstOrDefault();
                                bool isInterruptedStage = !string.IsNullOrWhiteSpace(activeInterruptedStageId) &&
                                    string.Equals(stage.StageId, activeInterruptedStageId, StringComparison.OrdinalIgnoreCase);

                                string? pendingHumanAnswer = null;
                                string? pendingHumanAnswerJson = null;

                                if (isInterruptedStage)
                                {
                                    pendingHumanAnswer = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.LastHumanAnswer);
                                    pendingHumanAnswerJson = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.LastHumanAnswerJson);
                                }
                                else if (string.IsNullOrWhiteSpace(activeInterruptedStageId))
                                {
                                    // Defensive: ensure stale keys are purged if there is no pending interrupted stage waiting to consume them
                                    pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswer);
                                    pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswerJson);
                                }

                                var defaultDirective = (profile.StageDirectives != null && profile.StageDirectives.TryGetValue(stage.StageId, out var customDirective) && !string.IsNullOrWhiteSpace(customDirective))
                                    ? customDirective
                                    : stage.StageDirective;

                                var stageDirective = WorkspacePromptResolver.ResolveStageDirective(taskWorkingPath, stage.StageId, defaultDirective);
                                var isTriageStage = string.Equals(stage.StageId, StandardStageIds.Triage, StringComparison.OrdinalIgnoreCase);
                                var effectiveTools = StageDirectiveRenderer.ResolveEffectivePermittedTools(harnessId, profile, stage.RequiredMode, isTriageStage);
                                stageDirective = StageDirectiveRenderer.Render(stageDirective, effectiveTools);

                                bool isModeMismatch = profile.Mode == AgentMode.ReadOnly &&
                                    (stage.RequiredMode == AgentMode.Full || stage.RequiredMode == AgentMode.Review);

                                if (isModeMismatch)
                                {
                                    var errorMsg = $"Stage '{stage.StageId}' requires AgentMode.{stage.RequiredMode} capabilities, but profile '{profile.Id}' is configured as AgentMode.ReadOnly.";
                                    _logger.LogError(errorMsg);
                                    result = StageExecutionResult.Failure(errorMsg);
                                }
                                else
                                {
                                    var resumeMemory = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.RecoveredSerializedMemory);
                                    if (string.IsNullOrEmpty(resumeMemory))
                                    {
                                        IEnumerable<Conversation>? latestStageConvs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
                                        latestStageConvs ??= task.Conversations?.Where(c => c.ConversationType == ConversationType.StageRun);
                                        if (_lifecycleMutationCoordinator.CanRestoreCheckpointMemory(latestStageConvs, lastCheckpoint, stage.StageId))
                                        {
                                            resumeMemory = lastCheckpoint!.SerializedMemory;
                                        }
                                    }

                                    var reviewDiffStat = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.ReviewDiffStat);
                                    if (!isVerifyOnBaseBranch &&
                                        string.IsNullOrWhiteSpace(reviewDiffStat) &&
                                        (IsReviewStage(stage) || IsPostReviewDeterministicStage(pipeline, stage)))
                                    {
                                        await _workspacePreparer.PopulateReviewDiffsAsync(workspace, task, pipelineContext, cancellationToken);
                                        reviewDiffStat = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.ReviewDiffStat);
                                    }

                                    if (isVerifyOnBaseBranch)
                                    {
                                        await PopulateEpicVerificationContextAsync(task, workspace, pipelineContext.DataBag, cancellationToken);
                                    }

                                    SyntheticPrimingExecution? syntheticPriming = null;
                                    var pendingPriming = pipelineContext.DataBag.Get<SyntheticPrimingExecution>(PipelineDataBagKeys.PendingSyntheticPriming);
                                    if (pendingPriming != null)
                                    {
                                        var conflictFiles = pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.ConflictFiles);
                                        var hasActiveConflict = conflictFiles is { Count: > 0 };
                                        if (!pendingPriming.IsEligibleForStage(stage.StageId, hasActiveConflict))
                                        {
                                            pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
                                            pendingPriming = null;
                                        }
                                    }

                                    var bootstrapPrompt = stage.BuildBootstrapPrompt(task, pipelineContext, stageDirective);

                                    // Inject one-shot recovery notice (from RetryCurrentStageAsync / RestartTaskPipelineAsync) into bootstrap prompt.
                                    var recoveryHint = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.RecoveryHint);
                                    if (!string.IsNullOrWhiteSpace(recoveryHint))
                                    {
                                        var recoveryNotice = $"[Recovery Notice]\n{recoveryHint.Trim()}";
                                        bootstrapPrompt = string.IsNullOrWhiteSpace(bootstrapPrompt)
                                            ? recoveryNotice
                                            : $"{recoveryNotice}\n\n{bootstrapPrompt}";
                                    }

                                    var effectiveOptimizationFlags = pipelineContext.DataBag.Get<LocalOptimizationFlags>(PipelineDataBagKeys.OptimizationFlags)
                                        ?? profile.OptimizationFlags ?? new LocalOptimizationFlags();

                                    if (pendingPriming != null && effectiveOptimizationFlags.SyntheticConversationPriming)
                                    {
                                        syntheticPriming = pendingPriming;
                                    }

                                    var taskAttachments = await LoadStageTaskAttachmentsAsync(task, stage.StageId, cancellationToken);

                                    var agentContext = new AgentSessionContext
                                    {
                                        ForgeTask = task,
                                        Workspace = workspace,
                                        Profile = profile,
                                        StageId = stage.StageId,
                                        StageDirective = stageDirective,
                                        RequiredMode = stage.RequiredMode,
                                        WorkspacePath = taskWorkingPath,
                                        SerializedStateJson = resumeMemory,
                                        PendingHumanAnswer = pendingHumanAnswer,
                                        PendingHumanAnswerJson = pendingHumanAnswerJson,
                                        SyntheticPriming = syntheticPriming,
                                        TaskMarkdownPath = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.TaskMarkdownPath),
                                        ReviewDiffStat = reviewDiffStat,
                                        ApprovedPlan = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.ApprovedPlan)
                                            ?? pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageSummary(StandardStageIds.TaskReview)),
                                        ReviewerFeedback = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.ReviewerFeedback),
                                        PriorDiagnostics = pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.CompilerErrors),
                                        BootstrapPrompt = bootstrapPrompt,
                                        OptimizationFlags = effectiveOptimizationFlags,
                                        DiscoveredSymbols = pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.DiscoveredSymbols),
                                        PipelineContext = pipelineContext,
                                        TaskAttachments = taskAttachments
                                    };

                                    var runResult = await harness.RunStageAsync(agentContext, cancellationToken);

                                    // Consume once after non-cancelled execution: a failed/completed run must not replay stale recovered history, answers, priming, or recovery hints later.
                                    if (runResult.Status != AgentRunStatus.Cancelled)
                                    {
                                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.RecoveredSerializedMemory);
                                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
                                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.RecoveryHint);
                                        if (isInterruptedStage)
                                        {
                                            pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswer);
                                            pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswerJson);
                                            activeInterruptedStageId = null;
                                            task.InterruptedStageId = null;
                                        }
                                    }

                                    if (!string.IsNullOrEmpty(runResult.UpdatedState))
                                    {
                                        pipelineContext.DataBag.Set(PipelineDataBagKeys.SerializedMemory, runResult.UpdatedState);
                                    }

                                    if (!string.IsNullOrEmpty(runResult.Summary))
                                    {
                                        pipelineContext.DataBag.Set(PipelineDataBagKeys.StageSummary(stage.StageId), runResult.Summary);
                                        if (string.Equals(stage.StageId, StandardStageIds.TaskReview, StringComparison.OrdinalIgnoreCase))
                                        {
                                            pipelineContext.DataBag.Set(PipelineDataBagKeys.ApprovedPlan, runResult.Summary);
                                        }
                                    }

                                    if (!string.IsNullOrEmpty(runResult.ReviewerFeedback))
                                    {
                                        pipelineContext.DataBag.Set(PipelineDataBagKeys.ReviewerFeedback, runResult.ReviewerFeedback);
                                    }

                                    if (runResult.Proposals is { Count: > 0 })
                                    {
                                        var existingProposals = pipelineContext.DataBag.Get<List<TaskProposal>>(PipelineDataBagKeys.PendingProposals) ?? new List<TaskProposal>();
                                        existingProposals.AddRange(runResult.Proposals);
                                        pipelineContext.DataBag.Set(PipelineDataBagKeys.PendingProposals, existingProposals);
                                    }

                                    result = MapAgentRunResultToStageResult(runResult, stage, profile, startedAt);
                                }
                            }
                            else
                            {
                                result = await stage.ExecuteAsync(pipelineContext, cancellationToken);
                            }
                        }
                        else
                        {
                            bool isStandaloneDeterministic = stage.Kind == WorkflowStageKind.Deterministic && stage is not Stages.CompositeDeterministicStage;
                            if (isStandaloneDeterministic)
                            {
                                try
                                {
                                    await _streamer.BroadcastAsync(new AgentActivityEvent(
                                        Guid.NewGuid().ToString("N"),
                                        task.Id,
                                        stage.StageId,
                                        AgentActivityKind.ToolStarted,
                                        $"{stage.StageId}: Running {stage.DisplayName}...",
                                        DateTime.UtcNow,
                                        new Dictionary<string, object?>
                                        {
                                            [AgentActivityMetadataKeys.ToolName] = stage.StageId
                                        }), cancellationToken);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogDebug(ex, "Failed broadcasting standalone deterministic tool started for task #{TaskId}", task.Id);
                                }

                                if (deterministicConv != null)
                                {
                                    try
                                    {
                                        await _taskRepository.AddConversationTurnAsync(
                                            deterministicConv.Id,
                                            StageTurnRole.Tool,
                                            content: $"Execute {stage.DisplayName}",
                                            toolName: stage.StageId,
                                            toolArguments: stage.DisplayName,
                                            cancellationToken: cancellationToken);
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogWarning(ex, "Failed adding standalone deterministic tool turn for task #{TaskId}", task.Id);
                                    }
                                }
                            }

                            if (isStandaloneDeterministic)
                            {
                                pipelineContext.DataBag.Remove(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId));
                            }

                            result = await stage.ExecuteAsync(pipelineContext, cancellationToken);

                            if (isStandaloneDeterministic && deterministicConv != null)
                            {
                                var standaloneOut = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(stage.StageId))
                                    ?? (result.IsSuccess ? "Completed successfully." : result.ErrorMessage ?? "Deterministic step failed.");
                                var standaloneMetadataJson = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId));
                                var standaloneDuration = (int)(DateTime.UtcNow - startedAt).TotalMilliseconds;

                                try
                                {
                                    await _taskRepository.AddConversationTurnAsync(
                                        deterministicConv.Id,
                                        StageTurnRole.ToolResult,
                                        content: standaloneOut,
                                        toolName: stage.StageId,
                                        toolResult: standaloneOut,
                                        durationMs: standaloneDuration,
                                        isError: !result.IsSuccess,
                                        metadataJson: standaloneMetadataJson,
                                        cancellationToken: cancellationToken);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Failed adding standalone deterministic tool result turn for task #{TaskId}", task.Id);
                                }

                                try
                                {
                                    await _streamer.BroadcastAsync(new AgentActivityEvent(
                                        Guid.NewGuid().ToString("N"),
                                        task.Id,
                                        stage.StageId,
                                        AgentActivityKind.ToolCompleted,
                                        $"{stage.StageId}: {standaloneOut}",
                                        DateTime.UtcNow,
                                        new Dictionary<string, object?>
                                        {
                                            [AgentActivityMetadataKeys.ToolName] = stage.StageId,
                                            [AgentActivityMetadataKeys.DurationMs] = standaloneDuration
                                        }), cancellationToken);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogDebug(ex, "Failed broadcasting standalone deterministic tool completed for task #{TaskId}", task.Id);
                                }
                            }
                        }
                    }
                    catch (HumanInterruptionException hex)
                    {
                        var summaryPrompt = string.Join("; ", hex.Questions.Select(q => q.Prompt));
                        _logger.LogInformation("Stage '{StageId}' triggered HumanInterruptionException: {Prompt}", stage.StageId, summaryPrompt);
                        result = StageExecutionResult.WaitingForHuman(hex.Questions);
                    }
                    catch (OperationsPausedException opex)
                    {
                        _logger.LogInformation(opex, "Stage '{StageId}' for task #{TaskId} was paused by global operations pause.", stage.StageId, taskId);
                        result = StageExecutionResult.Cancelled("Operations paused by user (GPU VRAM reclaimed).");
                    }
                    catch (OperationCanceledException ocex)
                        when (cancellationToken.IsCancellationRequested ||
                              _lifecycleMutationCoordinator.IsCancelRequested(task.Id) ||
                              _lifecycleMutationCoordinator.IsPauseRequested(task.Id) ||
                              _operationsControlService.IsPaused)
                    {
                        _logger.LogInformation(ocex, "Stage '{StageId}' for task #{TaskId} was cancelled.", stage.StageId, taskId);
                        result = StageExecutionResult.Cancelled();
                    }
                    catch (MergeConflictException mex)
                    {
                        task.Status = TaskOverallStatus.Failed;
                        await _taskRepository.UpdateWithHistoryAsync(
                            task,
                            dependsOn: null,
                            changedBy: AuditActors.TaskOrchestrator,
                            reason: mex.Message,
                            cancellationToken: cancellationToken);
                        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Failed, cancellationToken);
                        throw;
                    }
                    catch (Exception sex) when (sex is SecurityScanExecutionException or SecurityToolUnavailableException or SecurityConfigurationException or SarifParseException)
                    {
                        _logger.LogError(sex, "Security tool/configuration failure in stage '{StageId}' for task #{TaskId}. Failing fast without LLM loopback.", stage.StageId, taskId);
                        cohortExitReason = CohortExitReason.Failed;
                        deterministicFailureSummary = sex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Stage '{StageId}' failed with unhandled exception for task #{TaskId}", stage.StageId, taskId);
                        result = StageExecutionResult.Failure(HttpErrorDetailHelper.FormatLlmInvocationError(ex));
                    }

                    if (result == null)
                    {
                        throw new InvalidOperationException($"Stage execution for '{stage.StageId}' did not produce a result.");
                    }

                    var completedAt = DateTime.UtcNow;
                    durationMs = (int)(completedAt - startedAt).TotalMilliseconds;

                    // Save execution metrics record
                    record = result.ExecutionRecord ?? new StageExecutionRecord();
                    record.TaskId = task.Id;
                    record.StageId = stage.StageId;
                    record.StageKind = stage.Kind.ToString();
                    record.AgentProfileId = profile?.Id ?? string.Empty;
                    record.HarnessId = profile?.HarnessId ?? string.Empty;
                    record.ModelName = profile?.ModelName ?? string.Empty;
                    record.StartedAt = startedAt;
                    record.CompletedAt = completedAt;
                    record.DurationMs = durationMs;
                    record.Status = result.NeedsClarification
                        ? StageExecutionStatus.Completed
                        : (result.IsCancelled ? StageExecutionStatus.Cancelled : (result.IsSuccess ? StageExecutionStatus.Completed : StageExecutionStatus.Failed));

                    using (var saveTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(DeterministicStageConstants.DefaultPersistTimeoutSeconds)))
                    {
                        var saveToken = result.IsCancelled ? saveTimeoutCts.Token : cancellationToken;
                        try
                        {
                            await _taskRepository.AddExecutionRecordAsync(record, saveToken);
                        }
                        catch (Exception rex)
                        {
                            _logger.LogWarning(rex, "Failed to record stage execution record for task #{TaskId}", task.Id);
                        }
                    }

                    // Finalize Conversation for deterministic stages
                    if (stage.Kind == WorkflowStageKind.Deterministic && !deterministicConvFinalized)
                    {
                        try
                        {
                            using var finishCts = new CancellationTokenSource(TimeSpan.FromSeconds(DeterministicStageConstants.DefaultPersistTimeoutSeconds));
                            var finishToken = finishCts.Token;

                            if (deterministicConv == null)
                            {
                                var existingStageConvs = await _taskRepository.GetConversationsAsync(task.Id, finishToken);
                                var maxExistingAttempt = (existingStageConvs ?? Array.Empty<Conversation>())
                                    .Where(c => string.Equals(c.StageId, stage.StageId, StringComparison.OrdinalIgnoreCase))
                                    .Select(c => c.AttemptIndex)
                                    .DefaultIfEmpty(0)
                                    .Max();
                                int attemptIndex = Math.Max(
                                    (pipelineContext.StageRetries.GetValueOrDefault(stage.StageId, 0)) + 1,
                                    maxExistingAttempt + 1);
                                deterministicConv = await _taskRepository.StartConversationAsync(
                                    task.Id,
                                    stage.StageId,
                                    WorkflowStageKind.Deterministic,
                                    attemptIndex,
                                    agentProfileId: null,
                                    harnessId: StandardHarnessIds.NativeCli,
                                    modelName: DeterministicStageConstants.CpuModelName,
                                    cancellationToken: finishToken);

                                // Turn 1: User prompt
                                await _taskRepository.AddConversationTurnAsync(
                                    deterministicConv.Id,
                                    StageTurnRole.User,
                                    content: $"Execute deterministic gate '{stage.DisplayName}' ({stage.StageId})",
                                    cancellationToken: finishToken);
                            }

                            if (!result.IsCancelled)
                            {
                                var existingTurns = (await _taskRepository.GetConversationWithTurnsAsync(deterministicConv.Id, finishToken))?.Turns;
                                var existingToolNames = existingTurns?
                                    .Where(t => t.Role == StageTurnRole.Tool && !string.IsNullOrWhiteSpace(t.ToolName))
                                    .Select(t => t.ToolName!)
                                    .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                                // Turn 2: Tool execution(s)
                                var commandExecutions = pipelineContext.DataBag.Get<List<StageCommandExecution>>(PipelineDataBagKeys.StageCommands(stage.StageId));
                                if (commandExecutions != null && commandExecutions.Count > 0)
                                {
                                    foreach (var exec in commandExecutions)
                                    {
                                        var toolStageName = !string.IsNullOrWhiteSpace(exec.StageName)
                                            ? $"{stage.StageId}-{exec.StageName}"
                                            : stage.StageId;

                                        // Prevent duplicate turn if this sub-stage was already persisted live
                                        if (existingToolNames.Contains(toolStageName))
                                        {
                                            continue;
                                        }

                                        await _taskRepository.AddConversationTurnAsync(
                                            deterministicConv.Id,
                                            StageTurnRole.Tool,
                                            content: $"Execute {exec.Command}",
                                            toolName: toolStageName,
                                            toolArguments: exec.Command,
                                            toolResult: exec.Output,
                                            durationMs: exec.DurationMs > 0 ? exec.DurationMs : durationMs,
                                            isError: !exec.IsSuccess,
                                            cancellationToken: finishToken);

                                        existingToolNames.Add(toolStageName);
                                    }
                                }
                                else if (!existingToolNames.Contains(stage.StageId))
                                {
                                    var cmd = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageCommand(stage.StageId))
                                        ?? pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.BuildCommand)
                                        ?? DeterministicStageConstants.DefaultBuildCommand;
                                    var output = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(stage.StageId))
                                        ?? (result.IsSuccess ? "Verification completed successfully with exit code 0." : result.ErrorMessage ?? "Deterministic step failed");
                                    await _taskRepository.AddConversationTurnAsync(
                                        deterministicConv.Id,
                                        StageTurnRole.Tool,
                                        content: $"Execute {cmd}",
                                        toolName: stage.StageId,
                                        toolArguments: cmd,
                                        toolResult: output,
                                        durationMs: durationMs,
                                        isError: !result.IsSuccess,
                                        cancellationToken: finishToken);

                                    existingToolNames.Add(stage.StageId);
                                }

                                // Turn 3: Assistant result summary
                                var summary = result.IsSuccess
                                    ? $"Deterministic gate '{stage.DisplayName}' passed successfully."
                                    : $"Deterministic gate '{stage.DisplayName}' failed: {result.ErrorMessage}";
                                await _taskRepository.AddConversationTurnAsync(
                                    deterministicConv.Id,
                                    StageTurnRole.Assistant,
                                    content: summary,
                                    cancellationToken: finishToken);

                                await _taskRepository.CompleteConversationAsync(
                                    deterministicConv.Id,
                                    result.IsSuccess ? StageExecutionStatus.Completed : StageExecutionStatus.Failed,
                                    summary: summary,
                                    cancellationToken: finishToken);
                                deterministicConvFinalized = true;

                                if (result.IsSuccess)
                                {
                                    try
                                    {
                                        await _streamer.BroadcastAsync(new AgentActivityEvent(
                                            Guid.NewGuid().ToString("N"),
                                            task.Id,
                                            stage.StageId,
                                            AgentActivityKind.StageCompleted,
                                            summary,
                                            DateTime.UtcNow,
                                            new Dictionary<string, object?> { [AgentActivityMetadataKeys.StageKind] = nameof(WorkflowStageKind.Deterministic) }), finishToken);
                                    }
                                    catch (Exception sex)
                                    {
                                        _logger.LogDebug(sex, "Failed broadcasting deterministic stage completion event for task #{TaskId}", task.Id);
                                    }
                                }
                            }
                            else
                            {
                                await _taskRepository.CompleteConversationAsync(
                                    deterministicConv.Id,
                                    StageExecutionStatus.Cancelled,
                                    summary: "Deterministic execution was cancelled.",
                                    cancellationToken: finishToken);
                                deterministicConvFinalized = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to persist deterministic Conversation for task #{TaskId}, stage '{StageId}'", task.Id, stage.StageId);
                        }
                    }
                }
                finally
                {
                    if (stage.Kind == WorkflowStageKind.Deterministic && deterministicConv != null && !deterministicConvFinalized)
                    {
                        try
                        {
                            bool isCancelled = cancellationToken.IsCancellationRequested || (result?.IsCancelled == true);
                            var status = isCancelled ? StageExecutionStatus.Cancelled : StageExecutionStatus.Failed;
                            var summary = isCancelled
                                ? "Deterministic execution was cancelled."
                                : (deterministicFailureSummary ?? "Deterministic execution terminated unexpectedly.");

                            await _taskRepository.CompleteConversationAsync(
                                deterministicConv.Id,
                                status,
                                summary: summary,
                                cancellationToken: CancellationToken.None);
                            deterministicConvFinalized = true;
                        }
                        catch (Exception fex)
                        {
                            _logger.LogWarning(fex, "Failed completing dangling deterministic conversation #{ConversationId} for task #{TaskId}", deterministicConv.Id, task.Id);
                        }
                    }
                }

                var isStageCancelledOrPaused = result.IsCancelled || (cancellationToken.IsCancellationRequested && !result.IsSuccess);

                // Auto-persist any backlog proposals emitted by triage or discovery agents (propose_tasks)
                IReadOnlyList<int> createdProposalIds = Array.Empty<int>();
                var pendingProposals = !isStageCancelledOrPaused
                    ? pipelineContext.DataBag.Get<List<TaskProposal>>(PipelineDataBagKeys.PendingProposals)
                    : null;
                if (pendingProposals != null && pendingProposals.Count > 0)
                {
                    createdProposalIds = await PersistPendingProposalsAsync(
                        pendingProposals,
                        workspace,
                        task,
                        stage,
                        isVerifyOnBaseBranch,
                        cancellationToken);
                    pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingProposals);
                }

                var stageActor = AuditActors.GetActorForStage(stage.StageId);
                var diskSyncRan = false;
                var hasAuthoritativeDiskSync = false;

                // Read back all disk modifications to tasks using single authority (TaskMarkdownSyncService)
                if (!isVerifyOnBaseBranch && !isStageCancelledOrPaused && !string.IsNullOrWhiteSpace(targetSyncPath) && Directory.Exists(targetSyncPath))
                {
                    var stageReason = result.NeedsClarification
                        ? $"Stage '{stage.StageId}' pausing for human clarification"
                        : $"Stage '{stage.StageId}' completed disk synchronization";

                    IReadOnlyList<ForgeTask>? refreshedTasks = null;
                    const int maxConflictRetries = 5;
                    int conflictRetries = 0;

                    while (true)
                    {
                        try
                        {
                            refreshedTasks = await _workspacePreparer.SyncAllTasksFromDiskAsync(
                                workspace,
                                targetSyncPath,
                                hostRepoPath,
                                baselineSnapshot,
                                stageActor,
                                stageReason,
                                currentTaskId: task.Id,
                                cancellationToken: cancellationToken);
                            break;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (TaskConcurrencyException cex)
                        {
                            conflictRetries++;
                            _logger.LogWarning(cex, "Post-stage disk synchronization detected a concurrency conflict for task #{TaskId}. Retaining authoritative database state and continuing pipeline.", cex.TaskId);
                            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                            {
                                TaskId = task.Id,
                                Level = LogLevel.Warning,
                                Message = $"Post-stage disk synchronization detected a concurrency conflict for task #{cex.TaskId}: {cex.Message}. Retaining authoritative database state and continuing pipeline.",
                                Timestamp = DateTime.UtcNow
                            }, cancellationToken);

                            if (cex.TaskId == task.Id)
                            {
                                var authoritativeDbTask = await _taskRepository.GetByIdAsync(task.Id, cancellationToken);
                                if (authoritativeDbTask != null)
                                {
                                    TaskWorkspacePreparer.CopyTaskMetadata(task, authoritativeDbTask);
                                    hasAuthoritativeDiskSync = true;
                                }

                                await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);

                                if (!string.IsNullOrWhiteSpace(targetSyncPath) &&
                                    !string.Equals(targetSyncPath, hostRepoPath, StringComparison.OrdinalIgnoreCase) &&
                                    Directory.Exists(targetSyncPath))
                                {
                                    await _workspacePreparer.SyncTaskToWorktreeSafeAsync(task, targetSyncPath, cancellationToken);
                                }

                                if (conflictRetries >= maxConflictRetries)
                                {
                                    _logger.LogWarning("Exceeded max retries ({MaxRetries}) resolving task #{TaskId} concurrency conflicts; continuing pipeline.", maxConflictRetries, task.Id);
                                    break;
                                }
                            }
                            else
                            {
                                var otherConflictedTask = await _taskRepository.GetByIdAsync(cex.TaskId, cancellationToken);
                                if (otherConflictedTask != null)
                                {
                                    await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(otherConflictedTask, workspace, cancellationToken);
                                    if (!string.IsNullOrWhiteSpace(targetSyncPath) &&
                                        !string.Equals(targetSyncPath, hostRepoPath, StringComparison.OrdinalIgnoreCase) &&
                                        Directory.Exists(targetSyncPath))
                                    {
                                        await _workspacePreparer.SyncTaskToWorktreeSafeAsync(otherConflictedTask, targetSyncPath, cancellationToken);
                                    }
                                }

                                if (conflictRetries >= maxConflictRetries)
                                {
                                    _logger.LogWarning("Exceeded max retries ({MaxRetries}) resolving foreign task concurrency conflicts; continuing pipeline.", maxConflictRetries);
                                    break;
                                }
                            }
                        }
                        catch (Exception syncEx) when (result.NeedsClarification && syncEx is not OperationCanceledException)
                        {
                            _logger.LogWarning(syncEx, "Failed syncing disk tasks to database upon interruption for task #{TaskId}", task.Id);
                            break;
                        }
                        catch (TaskMarkdownSyncException)
                        {
                            throw;
                        }
                        catch (AttachmentNotFoundException attEx)
                        {
                            _logger.LogWarning(
                                attEx,
                                "Ignoring missing attachment reference during post-stage disk sync for stage '{StageId}' on task #{TaskId}.",
                                stage.StageId,
                                task.Id);
                            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                            {
                                TaskId = task.Id,
                                Level = LogLevel.Warning,
                                Message = $"Post-stage disk synchronization skipped due to missing attachment reference (#{attEx.AttachmentId}) during stage '{stage.StageId}': {attEx.Message}",
                                Timestamp = DateTime.UtcNow
                            }, cancellationToken);
                            break;
                        }
                        catch (Exception ex)
                        {
                            throw new TaskMarkdownSyncException(
                                $"Post-stage disk synchronization failed for stage '{stage.StageId}' on task #{task.Id}: {ex.Message}",
                                ex,
                                taskId: task.Id);
                        }
                    }

                    var refreshedTask = refreshedTasks?.FirstOrDefault(t => t.Id == task.Id);
                    if (refreshedTask != null)
                    {
                        TaskWorkspacePreparer.CopyTaskMetadata(task, refreshedTask);
                        hasAuthoritativeDiskSync = true;
                    }

                    if (hasAuthoritativeDiskSync)
                    {
                        var syncedDepIds = task.Dependencies?
                            .Select(d => d.DependsOnTaskId)
                            .Where(id => id > 0)
                            .Distinct()
                            .ToList() ?? new List<int>();
                        await _mergeAndCascadeCoordinator.SetTaskDependenciesAsync(task.WorkspaceId, task.Id, syncedDepIds, cancellationToken);
                    }

                    diskSyncRan = true;
                }

                // Unconditional Stage 1 unclosed prerequisite audit before missing-doc, clarification, or checkpoint handling
                if (string.Equals(stage.StageId, StandardStageIds.TaskReview, StringComparison.OrdinalIgnoreCase) &&
                    !isStageCancelledOrPaused &&
                    !_lifecycleMutationCoordinator.IsCancelRequested(task.Id))
                {
                    var unclosedPrerequisites = await _mergeAndCascadeCoordinator.GetUnclosedPrerequisiteIdsAsync(
                        task.Id,
                        task.Dependencies?.Select(d => d.DependsOnTaskId),
                        cancellationToken);

                    if (unclosedPrerequisites.Count > 0)
                    {
                        var persistedStatus = await _taskRepository.GetStatusAsync(task.Id, CancellationToken.None);
                        if (persistedStatus == TaskOverallStatus.Cancelled)
                        {
                            _logger.LogInformation("ForgeTask #{TaskId} was cancelled out-of-band; skipping prerequisite suspension.", task.Id);
                            task.Status = TaskOverallStatus.Cancelled;
                            task.IsWaitingForHuman = false;
                            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Cancelled, CancellationToken.None);
                            await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, CancellationToken.None);
                            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, CancellationToken.None);
                            cohortExitReason = CohortExitReason.Cancelled;
                            return;
                        }

                        if (persistedStatus is TaskOverallStatus.Rejected or TaskOverallStatus.Closed)
                        {
                            _logger.LogInformation("ForgeTask #{TaskId} transitioned out-of-band to terminal status {Status}; skipping prerequisite suspension.", task.Id, persistedStatus);
                            cohortExitReason = CohortExitReason.Aborted;
                            return;
                        }

                        await SuspendTaskForUnclosedPrerequisitesAsync(
                            task,
                            workspace,
                            pipelineContext,
                            stage,
                            unclosedPrerequisites,
                            hasAuthoritativeDiskSync,
                            cancellationToken);
                        cohortExitReason = CohortExitReason.Yielded;
                        return;
                    }
                }

                if (diskSyncRan && string.Equals(stage.StageId, StandardStageIds.TaskReview, StringComparison.OrdinalIgnoreCase) && result.IsSuccess && !result.IsCancelled && !result.NeedsClarification)
                {
                        bool modifiedInThisStage = false;
                        if (baselineSnapshot != null && baselineSnapshot.TryGetValue(task.Id, out var baseEntry))
                        {
                            var baselineDifficulty = Services.TaskMarkdownSyncService.ParseDifficulty(baseEntry.Frontmatter.Difficulty) ?? TaskDifficulty.Standard;
                            if (task.Version > baseEntry.Version ||
                                task.Difficulty != baselineDifficulty ||
                                !string.Equals(task.Description?.Trim(), baseEntry.Description?.Trim(), StringComparison.Ordinal) ||
                                !string.Equals(task.Title?.Trim(), baseEntry.Frontmatter.Title?.Trim(), StringComparison.Ordinal))
                            {
                                modifiedInThisStage = true;
                            }
                        }

                        // Only an earlier modification by this stage during the current pipeline cycle excuses an unchanged resumed run.
                        bool alreadyModifiedByEarlierRun = modifiedDuringPreResumeSync;
                        if (!modifiedInThisStage && !alreadyModifiedByEarlierRun && wasResumedStageRun)
                        {
                            var history = await _taskRepository.GetHistoryAsync(task.Id, cancellationToken);
                            if (history != null && history.Count > 0)
                            {
                                var lastRestartIndex = -1;
                                for (int i = history.Count - 1; i >= 0; i--)
                                {
                                    var reason = history[i].ChangeReason;
                                    if (reason != null &&
                                        (reason.Contains("Pipeline restarted", StringComparison.OrdinalIgnoreCase) ||
                                         reason.StartsWith(AgentActivityConstants.SuspendedAuditReasonPrefix, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        lastRestartIndex = i;
                                        break;
                                    }
                                }

                                for (int i = lastRestartIndex + 1; i < history.Count; i++)
                                {
                                    if (string.Equals(history[i].ChangedBy, stageActor, StringComparison.OrdinalIgnoreCase))
                                    {
                                        alreadyModifiedByEarlierRun = true;
                                        break;
                                    }
                                }
                            }
                        }

                        var remediationRetryKey = $"{stage.StageId}:missing-doc";
                        if (modifiedInThisStage || alreadyModifiedByEarlierRun)
                        {
                            pipelineContext.ResetStageRetry(remediationRetryKey);
                        }
                        else
                        {
                            var remediationMaxRetries = pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.MaxRetries) ?? (stage.MaxRetries > 0 ? stage.MaxRetries : WorkflowDefaults.DefaultMaxStageRetries);
                            var outcome = await RemediateStageAsync(
                                task,
                                pipelineContext,
                                stage,
                                remediationRetryKey,
                                remediationMaxRetries,
                                StageRemediationMessages.MissingSpecificationPrompt,
                                "Awaiting task specification document update",
                                "prompted agent to update task specification document",
                                $"Stage '{stage.StageId}' completed without producing a modified task specification document after {remediationMaxRetries} conversational remediation attempts.",
                                "document remediation budget",
                                cancellationToken);

                            if (outcome.ShouldResume)
                            {
                                isResumedRun = true;
                                activeInterruptedStageId = stage.StageId;
                                continue;
                            }

                            var failureResult = StageExecutionResult.Failure(outcome.FailureMessage, record: record);
                            await HandleStageFatalFailureAsync(task, workspace, pipelineContext, stage, failureResult, cancellationToken, remediationRetryKey);
                            cohortExitReason = CohortExitReason.Failed;
                            return;
                        }
                }

                // Non-empty diff artifact gate: a stage requiring repository changes that "succeeds" with an empty diff is a false completion.
                if (!isVerifyOnBaseBranch &&
                    stage.RequiresNonEmptyDiff &&
                    result.IsSuccess && !isStageCancelledOrPaused && !result.NeedsClarification &&
                    pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.ConflictFiles) is not { Count: > 0 })
                {
                    var emptyDiffRetryKey = $"{stage.StageId}:empty-diff";
                    if (await _workspacePreparer.HasImplementationChangesAsync(workspace, task, cancellationToken))
                    {
                        pipelineContext.ResetStageRetry(emptyDiffRetryKey);
                    }
                    else
                    {
                        var emptyDiffMaxRetries = pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.MaxRetries) ?? (stage.MaxRetries > 0 ? stage.MaxRetries : WorkflowDefaults.DefaultMaxStageRetries);
                        var emptyDiffOutcome = await RemediateStageAsync(
                            task,
                            pipelineContext,
                            stage,
                            emptyDiffRetryKey,
                            emptyDiffMaxRetries,
                            StageRemediationMessages.EmptyImplementationPrompt,
                            "Awaiting code implementation",
                            "prompted agent to implement the required code changes",
                            $"Stage '{stage.StageId}' completed without modifying any repository source or test files after {emptyDiffMaxRetries} conversational remediation attempts.",
                            "implementation remediation budget",
                            cancellationToken);

                        if (emptyDiffOutcome.ShouldResume)
                        {
                            isResumedRun = true;
                            activeInterruptedStageId = stage.StageId;
                            continue;
                        }

                        var emptyDiffFailure = StageExecutionResult.Failure(emptyDiffOutcome.FailureMessage, record: record);
                        await HandleStageFatalFailureAsync(task, workspace, pipelineContext, stage, emptyDiffFailure, cancellationToken, emptyDiffRetryKey);
                        cohortExitReason = CohortExitReason.Failed;
                        return;
                    }
                }

                // 5. Result Evaluation
                if (result.IsCancelled || (cancellationToken.IsCancellationRequested && !result.IsSuccess))
                {
                    _logger.LogInformation("Processing of task #{TaskId} at stage '{StageId}' was cancelled or paused.", task.Id, stage.StageId);

                    using var timeoutCts = new CancellationTokenSource(PauseAbortTimeout);
                    var ct = timeoutCts.Token;

                    var isPause = _lifecycleMutationCoordinator.IsPauseRequested(task.Id) || _operationsControlService.IsPaused;
                    if (isPause)
                    {
                        _logger.LogInformation("Task #{TaskId} paused at stage '{StageId}' due to global operations suspension.", task.Id, stage.StageId);
                        await CloseActiveConversationsAsync(task.Id, StageExecutionStatus.Interrupted, "Operations paused by user (GPU VRAM reclaimed).", ct);

                        var currentTask = await _taskRepository.GetByIdAsync(task.Id, ct);
                        if (currentTask != null && currentTask.Status != TaskOverallStatus.Closed && currentTask.Status != TaskOverallStatus.Rejected)
                        {
                            currentTask.Status = TaskOverallStatus.Open;
                            currentTask.InterruptedStageId = stage.StageId;
                            currentTask.InterruptedAgentProfileId = profile?.Id ?? currentTask.InterruptedAgentProfileId;
                            currentTask.IsWaitingForHuman = false;
                            currentTask.IsDeferredByPause = true;

                            pipelineContext.SyncDataBagToTask();
                            currentTask.PipelineDataJson = task.PipelineDataJson;
                            await _taskRepository.UpdateWithHistoryAsync(
                                currentTask,
                                dependsOn: null,
                                changedBy: AuditActors.User,
                                reason: "Operations paused by user (GPU reclaimed).",
                                cancellationToken: ct);
                            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Open, ct);
                        }

                        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                        {
                            TaskId = task.Id,
                            Level = LogLevel.Information,
                            Message = $"Stage '{stage.StageId}' was paused.",
                            Timestamp = DateTime.UtcNow
                        }, ct);

                        cohortExitReason = CohortExitReason.Paused;
                        return;
                    }

                    var isExplicitUserCancel = _lifecycleMutationCoordinator.IsCancelRequested(task.Id);
                    var isHostShuttingDown = _lifecycleMutationCoordinator.IsHostShuttingDown;
                    var isRecoverableInterruption = !isExplicitUserCancel;
                    var targetConvStatus = isRecoverableInterruption
                        ? StageExecutionStatus.Interrupted
                        : StageExecutionStatus.Cancelled;

                    var cancellationReason = !string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? result.ErrorMessage
                        : (isExplicitUserCancel
                            ? $"Stage '{stage.StageId}' was cancelled by user."
                            : (isHostShuttingDown
                                ? $"Stage '{stage.StageId}' execution interrupted by application shutdown."
                                : $"Stage '{stage.StageId}' execution interrupted unexpectedly; preserving state for recovery."));

                    try
                    {
                        await CloseActiveConversationsAsync(task.Id, targetConvStatus, cancellationReason, ct);
                    }
                    catch (Exception cex)
                    {
                        _logger.LogWarning(cex, "Failed to mark active conversation as {TargetStatus} for task #{TaskId}", targetConvStatus, task.Id);
                    }

                    // Only an explicit cancel request is terminal; shutdown and unexpected worker cancellations preserve resumable state.
                    if (isExplicitUserCancel)
                    {
                        var persistedTask = await _taskRepository.GetByIdAsync(task.Id, ct);
                        if (persistedTask?.Status != TaskOverallStatus.Closed && persistedTask?.Status != TaskOverallStatus.Rejected)
                        {
                            task.Status = TaskOverallStatus.Cancelled;
                            task.IsWaitingForHuman = false;
                            if (task.Questions != null)
                            {
                                foreach (var q in task.Questions.Where(q => q.Status == QuestionStatus.Pending))
                                {
                                    q.Status = QuestionStatus.Skipped;
                                }
                            }
                            pipelineContext.SyncDataBagToTask();
                            await _taskRepository.UpdateWithHistoryAsync(
                                task,
                                dependsOn: null,
                                changedBy: AuditActors.User,
                                reason: cancellationReason,
                                cancellationToken: ct);
                            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, ct);
                            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, ct);
                            if (task.ParentTaskId.HasValue && task.ParentTaskId.Value > 0)
                            {
                                parentEpicIdToReevaluate = task.ParentTaskId;
                            }
                        }

                        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                        {
                            TaskId = task.Id,
                            Level = LogLevel.Information,
                            Message = cancellationReason,
                            Timestamp = DateTime.UtcNow
                        }, ct);

                        cohortExitReason = CohortExitReason.Cancelled;
                        return;
                    }
                    else
                    {
                        if (isHostShuttingDown)
                        {
                            _logger.LogInformation("Task #{TaskId} execution interrupted by host application shutdown at stage '{StageId}'.", task.Id, stage.StageId);
                        }
                        else
                        {
                            _logger.LogWarning("Task #{TaskId} stage '{StageId}' interrupted unexpectedly (non-user, non-pause cancellation); preserving state for recovery. Reason: {Reason}", task.Id, stage.StageId, cancellationReason);
                        }

                        var persistedTask = await _taskRepository.GetByIdAsync(task.Id, ct);
                        if (persistedTask != null &&
                            persistedTask.Status != TaskOverallStatus.Closed &&
                            persistedTask.Status != TaskOverallStatus.Rejected &&
                            persistedTask.Status != TaskOverallStatus.Cancelled &&
                            persistedTask.Status != TaskOverallStatus.Failed)
                        {
                            pipelineContext.SyncDataBagToTask();
                            persistedTask.PipelineDataJson = task.PipelineDataJson;
                            persistedTask.InterruptedStageId = stage.StageId;
                            persistedTask.InterruptedAgentProfileId = profile?.Id ?? persistedTask.InterruptedAgentProfileId;
                            task.InterruptedStageId = persistedTask.InterruptedStageId;
                            task.InterruptedAgentProfileId = persistedTask.InterruptedAgentProfileId;
                            await _taskRepository.UpdateAsync(persistedTask, cancellationToken: ct);
                            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, persistedTask.Status, ct);
                        }

                        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                        {
                            TaskId = task.Id,
                            StageId = stage.StageId,
                            Level = isHostShuttingDown ? LogLevel.Information : LogLevel.Warning,
                            Message = cancellationReason,
                            Timestamp = DateTime.UtcNow
                        }, ct);

                        cohortExitReason = CohortExitReason.Cancelled;
                        return;
                    }
                }

                if (result.NeedsClarification)
                {
                    if (result.ClarificationQuestions == null || result.ClarificationQuestions.Count == 0)
                    {
                        throw new InvalidOperationException($"Stage '{stage.StageId}' signaled clarification required but provided no questions.");
                    }

                    var batchId = Guid.NewGuid().ToString("N");
                    foreach (var question in result.ClarificationQuestions)
                    {
                        question.TaskId = task.Id;
                        question.StageId = stage.StageId;
                        question.Status = QuestionStatus.Pending;
                        question.AgentProfileId = profile?.Id;
                        question.AskedAt = DateTime.UtcNow;
                        question.BatchId = batchId;
                        task.Questions.Add(question);
                    }

                    var summaryPrompt = string.Join("; ", result.ClarificationQuestions.Select(q => q.Prompt));

                    string commitHash = string.Empty;
                    if (!isVerifyOnBaseBranch)
                    {
                        try
                        {
                            commitHash = await _workspacePreparer.CreateWipCheckpointAsync(
                                workspace,
                                task.Id,
                                stage.StageId,
                                $"WIP checkpoint before human clarification ({result.ClarificationQuestions.Count} question(s)): {summaryPrompt}",
                                cancellationToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogWarning(ex, "Failed creating WIP checkpoint commit for task #{TaskId}", task.Id);
                        }
                    }

                    var checkpoint = new StageCheckpoint
                    {
                        TaskId = task.Id,
                        StageId = stage.StageId,
                        GitCommitHash = commitHash,
                        SerializedMemory = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.SerializedMemory) ?? string.Empty,
                        CreatedAt = DateTime.UtcNow
                    };
                    await _taskRepository.AddCheckpointAsync(checkpoint, cancellationToken);
                    task.Checkpoints ??= new List<StageCheckpoint>();
                    if (!task.Checkpoints.Contains(checkpoint))
                    {
                        task.Checkpoints.Add(checkpoint);
                    }

                    // Universal Interruption: human interruption NEVER mutates task.Status!
                    task.IsWaitingForHuman = true;
                    task.InterruptedStageId = stage.StageId;
                    task.InterruptedAgentProfileId = profile?.Id;

                    pipelineContext.SyncDataBagToTask();
                    await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
                    await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, cancellationToken);
                    await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, true, cancellationToken);
                    if (isVerifyOnBaseBranch)
                    {
                        await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
                    }
                    else
                    {
                        await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
                    }
                    await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

                    await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                    {
                        TaskId = task.Id,
                        Level = LogLevel.Information,
                        Message = $"ForgeTask #{task.Id} paused waiting for human input ({result.ClarificationQuestions.Count} question(s), batch {batchId}): {summaryPrompt}",
                        Timestamp = DateTime.UtcNow
                    }, cancellationToken);

                    cohortExitReason = CohortExitReason.WaitingForHuman;
                    return;
                }

                // Finding L4: Re-verify cancellation token and persisted (untracked) status to ensure we never overwrite cancellation
                if (cancellationToken.IsCancellationRequested)
                {
                    if (_lifecycleMutationCoordinator.IsCancelRequested(task.Id))
                    {
                        var persistedStatusAfterStage = await _taskRepository.GetStatusAsync(task.Id, CancellationToken.None);
                        if (persistedStatusAfterStage != TaskOverallStatus.Closed && persistedStatusAfterStage != TaskOverallStatus.Rejected)
                        {
                            task.Status = TaskOverallStatus.Cancelled;
                            task.IsWaitingForHuman = false;
                            if (task.Questions != null)
                            {
                                foreach (var q in task.Questions.Where(q => q.Status == QuestionStatus.Pending))
                                {
                                    q.Status = QuestionStatus.Skipped;
                                }
                            }
                            pipelineContext.SyncDataBagToTask();
                            await _taskRepository.UpdateWithHistoryAsync(
                                task,
                                dependsOn: null,
                                changedBy: AuditActors.User,
                                reason: $"Execution cancelled after stage '{stage.StageId}'.",
                                cancellationToken: CancellationToken.None);
                            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Cancelled, CancellationToken.None);
                            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, CancellationToken.None);
                            if (task.ParentTaskId.HasValue && task.ParentTaskId.Value > 0)
                            {
                                parentEpicIdToReevaluate = task.ParentTaskId;
                            }
                        }
                        cohortExitReason = CohortExitReason.Cancelled;
                        return;
                    }

                    if (_lifecycleMutationCoordinator.IsPauseRequested(task.Id) || _operationsControlService.IsPaused)
                    {
                        var persistedStatusAfterStage = await _taskRepository.GetStatusAsync(task.Id, CancellationToken.None);
                        if (persistedStatusAfterStage != TaskOverallStatus.Closed && persistedStatusAfterStage != TaskOverallStatus.Rejected)
                        {
                            task.Status = TaskOverallStatus.Open;
                            if (!result.IsSuccess)
                            {
                                task.InterruptedStageId = stage.StageId;
                                task.InterruptedAgentProfileId = profile?.Id;
                            }
                            else
                            {
                                var nextStage = !string.IsNullOrWhiteSpace(result.TargetRoutingStageId)
                                    ? pipeline.GetStage(result.TargetRoutingStageId)
                                    : pipeline.GetNextStage(stage.StageId);
                                task.InterruptedStageId = nextStage?.StageId;
                                task.InterruptedAgentProfileId = null;
                            }
                            task.IsWaitingForHuman = false;
                            task.IsDeferredByPause = true;
                            pipelineContext.SyncDataBagToTask();
                            await _taskRepository.UpdateWithHistoryAsync(
                                task,
                                dependsOn: null,
                                changedBy: AuditActors.User,
                                reason: $"Execution paused after stage '{stage.StageId}'.",
                                cancellationToken: CancellationToken.None);
                            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Open, CancellationToken.None);
                        }
                        cohortExitReason = CohortExitReason.Paused;
                        return;
                    }

                    // Parent cancellation (e.g. shutdown): leave status untouched so the task stays recoverable.
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var persistedStageStatus = await _taskRepository.GetStatusAsync(task.Id, CancellationToken.None);
                if (persistedStageStatus == TaskOverallStatus.Cancelled)
                {
                    _logger.LogInformation("ForgeTask #{TaskId} was cancelled out-of-band; aborting stage completion.", task.Id);
                    task.Status = TaskOverallStatus.Cancelled;
                    task.IsWaitingForHuman = false;
                    await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Cancelled, CancellationToken.None);
                    await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, CancellationToken.None);
                    cohortExitReason = CohortExitReason.Cancelled;
                    return;
                }

                if (result.IsSuccess && IsConflictTargetStage(pipeline, stage))
                {
                    var conflictOutcome = await _mergeAndCascadeCoordinator.VerifyAndHandleImplementationConflictsAsync(
                        task,
                        workspace,
                        pipelineContext,
                        pipeline,
                        cancellationToken);

                    if (conflictOutcome == ConflictVerificationOutcome.EscalatedToHuman)
                    {
                        cohortExitReason = CohortExitReason.WaitingForHuman;
                        return;
                    }

                    if (conflictOutcome == ConflictVerificationOutcome.LoopedBackToImplementation)
                    {
                        cohortExitReason = CohortExitReason.Failed;
                        return;
                    }
                }

                if (result.IsSuccess)
                {
                    if (stage.Kind == WorkflowStageKind.Deterministic)
                    {
                        await SetSyntheticPrimingFromDeterministicStageAsync(
                            workspace,
                            task,
                            stage,
                            pipelineContext,
                            result,
                            durationMs,
                            explicitTargetStageId: null,
                            cancellationToken);
                    }

                    // Case B: Stage Completed
                    pipelineContext.ResetStageRetry(stage.StageId);
                    if (stage.Kind == WorkflowStageKind.Deterministic)
                    {
                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.PathScopeViolations);
                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.PathScopeRemediationFeedback);
                    }
                    if (string.Equals(stage.StageId, StandardStageIds.PostImplementationGates, StringComparison.OrdinalIgnoreCase))
                    {
                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.CompilerErrors);
                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.FailedTests);
                    }

                    if (stage.Kind != WorkflowStageKind.Deterministic)
                    {
                        try
                        {
                            await _streamer.BroadcastAsync(new AgentActivityEvent(
                                Guid.NewGuid().ToString("N"),
                                task.Id,
                                stage.StageId,
                                AgentActivityKind.StageCompleted,
                                $"Stage '{stage.StageId}' completed successfully.",
                                DateTime.UtcNow,
                                new Dictionary<string, object?> { ["StageKind"] = stage.Kind.ToString() }), cancellationToken);
                        }
                        catch (Exception sex)
                        {
                            _logger.LogDebug(sex, "Failed broadcasting stage completion event for task #{TaskId}", task.Id);
                        }
                    }

                    string commitHash = string.Empty;
                    if (!isVerifyOnBaseBranch)
                    {
                        try
                        {
                            commitHash = await _workspacePreparer.CreateWipCheckpointAsync(
                                workspace,
                                task.Id,
                                stage.StageId,
                                $"Completed stage '{stage.StageId}'",
                                cancellationToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogWarning(ex, "Failed creating stage completion checkpoint commit for task #{TaskId}", task.Id);
                        }
                    }

                    var checkpoint = new StageCheckpoint
                    {
                        TaskId = task.Id,
                        StageId = stage.StageId,
                        GitCommitHash = commitHash,
                        SerializedMemory = string.Empty,
                        CreatedAt = DateTime.UtcNow
                    };
                    await _taskRepository.AddCheckpointAsync(checkpoint, cancellationToken);
                    task.Checkpoints ??= new List<StageCheckpoint>();
                    if (!task.Checkpoints.Contains(checkpoint))
                    {
                        task.Checkpoints.Add(checkpoint);
                    }
                    pipelineContext.DataBag.Remove(PipelineDataBagKeys.SerializedMemory);
                    if (string.IsNullOrWhiteSpace(activeInterruptedStageId))
                    {
                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswer);
                        pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswerJson);
                    }

                    if (!isVerifyOnBaseBranch && IsConflictTargetStage(pipeline, stage))
                    {
                        await _workspacePreparer.PopulateReviewDiffsAsync(workspace, task, pipelineContext, cancellationToken);
                    }

                    if (string.Equals(stage.StageId, StandardStageIds.TaskReview, StringComparison.OrdinalIgnoreCase))
                    {
                        var specificationSummary =
                            pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.ApprovedPlan)
                            ?? pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageSummary(StandardStageIds.TaskReview))
                            ?? task.Description;
                        await _workspacePreparer.MirrorTaskReviewCompletedAsync(task, workspace, specificationSummary, cancellationToken);
                    }
                    else if (string.Equals(stage.StageId, StandardStageIds.PostImplementationGates, StringComparison.OrdinalIgnoreCase))
                    {
                        pipelineContext.SyncDataBagToTask();
                        await _workspacePreparer.MirrorPostImplementationGatesCompletedAsync(task, workspace, cancellationToken);
                    }

                    var nextStageId = result.TargetRoutingStageId;
                    IWorkflowStage? nextStage;
                    if (!string.IsNullOrWhiteSpace(nextStageId))
                    {
                        nextStage = pipeline.GetStage(nextStageId)
                            ?? throw new WorkflowValidationException($"Task #{task.Id} stage '{stage.StageId}' routed dynamically to unknown target stage '{nextStageId}'.");
                    }
                    else
                    {
                        nextStage = pipeline.GetNextStage(stage.StageId);
                    }

                    if (nextStage != null)
                    {
                        task.CurrentStageId = nextStage.StageId;
                        currentExecutingStage = nextStage;
                        currentExecutingProfile = null;

                        if (!isVerifyOnBaseBranch && (IsReviewStage(nextStage) || IsPostReviewDeterministicStage(pipeline, nextStage)))
                        {
                            await _workspacePreparer.PopulateReviewDiffsAsync(workspace, task, pipelineContext, cancellationToken);
                        }

                        pipelineContext.SyncDataBagToTask();
                        await _taskRepository.UpdateWithHistoryAsync(
                            task,
                            dependsOn: null,
                            changedBy: AuditActors.TaskOrchestrator,
                            reason: $"Stage '{stage.StageId}' completed. Advanced to '{nextStage.StageId}'. Status: {task.Status}",
                            cancellationToken: cancellationToken);
                        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, cancellationToken);
                        if (isVerifyOnBaseBranch)
                        {
                            await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
                        }
                        else
                        {
                            await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
                        }

                        bool isSameCohort = IsSameCohort(stage.QueueTier, nextStage.QueueTier);
                        if (isSameCohort)
                        {
                            _logger.LogInformation("Chaining stage '{CurrentStage}' -> '{NextStage}' in-process for task #{TaskId} (QueueTier: {Tier})",
                                stage.StageId, nextStage.StageId, task.Id, stage.QueueTier);
                            stage = nextStage;
                            continue;
                        }
                        else
                        {
                            // Cohort Boundary: Enqueue next stage and exit worker turn
                            _logger.LogInformation("Cohort boundary reached after '{CurrentStage}' for task #{TaskId}. Enqueuing next stage '{NextStage}' to {Tier}.",
                                stage.StageId, task.Id, nextStage.StageId, nextStage.QueueTier);
                            task.LastHangfireJobId = _mergeAndCascadeCoordinator.EnqueueStage(task.Id, nextStage.QueueTier, task.Priority);
                            await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
                            cohortExitReason = CohortExitReason.CohortCompleted;
                            return;
                        }
                    }
                    else
                    {
                        if (isVerifyOnBaseBranch)
                        {
                            verifiedEpicToCascade = await HandleVerifyOnBaseBranchTerminalCompletionAsync(
                                task,
                                workspace,
                                pipeline,
                                pipelineContext,
                                stage,
                                currentExecutingProfile?.ModelName,
                                createdProposalIds,
                                cancellationToken);
                            cohortExitReason = CohortExitReason.CohortCompleted;
                            return;
                        }

                        // Gate 2: Pre-Review / Ready Gate Verification
                        var gate2Outcome = await _mergeAndCascadeCoordinator.CheckAndSyncGate2MergeabilityAsync(
                            task,
                            workspace,
                            pipelineContext,
                            stage.StageId,
                            cancellationToken);

                        if (gate2Outcome.DispatchedConflictResolution)
                        {
                            cohortExitReason = task.IsWaitingForHuman ? CohortExitReason.WaitingForHuman : CohortExitReason.Failed;
                            return;
                        }

                        if (gate2Outcome.BaseHadAdvanced)
                        {
                            _logger.LogInformation("Base branch advanced during task #{TaskId} execution. Re-running deterministic verification gates before Ready.", task.Id);
                            var reverifyResult = await ExecuteGate2ReverificationStageAsync(task, pipelineContext, stage, cancellationToken);
                            if (!reverifyResult.IsSuccess)
                            {
                                _logger.LogWarning("Re-verification after sync failed for task #{TaskId}: {Error}. Routing back to Implementation.",
                                    task.Id, reverifyResult.ErrorMessage);
                                var loopBackStageId = ResolveLoopBackStageId(pipeline, stage, reverifyResult.TargetRoutingStageId);
                                var reverifyRetryKey = $"{stage.StageId}:gate2-reverify";
                                var reverifyRetries = pipelineContext.IncrementRetry(reverifyRetryKey);
                                var reverifyMaxRetries = pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.MaxRetries) ?? WorkflowDefaults.DefaultMaxStageRetries;
                                var reverifyDurationMs = (int)(DateTime.UtcNow - startedAt).TotalMilliseconds;

                                if (!string.IsNullOrWhiteSpace(loopBackStageId) && reverifyRetries <= reverifyMaxRetries)
                                {
                                    var targetStage = pipeline.GetStage(loopBackStageId);
                                    if (targetStage != null && IsSameCohort(stage.QueueTier, targetStage.QueueTier))
                                    {
                                        await PrepareInProcessLoopBackAsync(task, workspace, pipelineContext, stage, targetStage, reverifyRetries, reverifyMaxRetries, reverifyResult, reverifyDurationMs, cancellationToken);
                                        currentExecutingStage = targetStage;
                                        currentExecutingProfile = null;
                                        stage = targetStage;
                                        continue;
                                    }
                                    else if (targetStage != null)
                                    {
                                        await HandleCrossCohortLoopBackAsync(task, workspace, pipelineContext, stage, targetStage, reverifyRetries, reverifyMaxRetries, reverifyResult, reverifyDurationMs, cancellationToken);
                                        cohortExitReason = CohortExitReason.Failed;
                                        return;
                                    }
                                }

                                await HandleStageFatalFailureAsync(task, workspace, pipelineContext, stage, reverifyResult, cancellationToken, reverifyRetryKey);
                                cohortExitReason = CohortExitReason.Failed;
                                return;
                            }
                        }

                        var diffStat = await _workspacePreparer.GenerateDiffStatSafeAsync(workspace, task.Id, task.BaseBranch, cancellationToken);
                        pipelineContext.DataBag.Set(PipelineDataBagKeys.ReviewDiffStat, diffStat);

                        var guardrailReport = pipelineContext.DataBag.Get<SecurityScannerReport>(PipelineDataBagKeys.SecurityGuardrailReport);
                        var pathScopeReport = pipelineContext.DataBag.Get<PathScopeReport>(PipelineDataBagKeys.PathScopeReport);
                        var downgradeReasons = new List<string>();
                        if (guardrailReport is { BlockingCount: > 0 } && task.MergeMode == MergeMode.Automatic)
                        {
                            task.MergeMode = MergeMode.ManualReviewRequired;
                            pipelineContext.DataBag.Set(
                                PipelineDataBagKeys.SecurityGuardrailReport,
                                guardrailReport with { AutoMergeDowngraded = true });

                            var downgradeLogMessage =
                                $"🛡️ Security guardrail detected {guardrailReport.BlockingCount} risk(s) requiring human review. Downgraded MergeMode from Automatic to ManualReviewRequired.";
                            downgradeReasons.Add($"Security guardrail detected {guardrailReport.BlockingCount} risk(s)");
                            _logger.LogWarning("{Message} (Task #{TaskId})", downgradeLogMessage, task.Id);
                            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                            {
                                TaskId = task.Id,
                                StageId = stage.StageId,
                                Level = LogLevel.Warning,
                                Source = AuditActors.TaskOrchestrator,
                                Message = downgradeLogMessage,
                                Timestamp = DateTime.UtcNow
                            }, cancellationToken);
                        }

                        if (pathScopeReport is { Passed: false } && task.MergeMode == MergeMode.Automatic)
                        {
                            task.MergeMode = MergeMode.ManualReviewRequired;
                            pipelineContext.DataBag.Set(
                                PipelineDataBagKeys.PathScopeReport,
                                pathScopeReport with { AutoMergeDowngraded = true });

                            var scopeDowngradeMessage =
                                $"🚧 Path-scope guardrail recorded {pathScopeReport.Violations.Count} violating file(s). Downgraded MergeMode from Automatic to ManualReviewRequired.";
                            downgradeReasons.Add($"Path-scope guardrail recorded {pathScopeReport.Violations.Count} violating file(s)");
                            _logger.LogWarning("{Message} (Task #{TaskId})", scopeDowngradeMessage, task.Id);
                            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                            {
                                TaskId = task.Id,
                                StageId = stage.StageId,
                                Level = LogLevel.Warning,
                                Source = AuditActors.TaskOrchestrator,
                                Message = scopeDowngradeMessage,
                                Timestamp = DateTime.UtcNow
                            }, cancellationToken);
                        }

                        if (task.MergeMode == MergeMode.Automatic)
                        {
                            _logger.LogInformation("ForgeTask #{TaskId} completed all stages with MergeMode.Automatic; executing auto-merge.", task.Id);
                            pipelineContext.SyncDataBagToTask();
                            CompleteTaskResult mergeResult;
                            using (await _workspacePreparer.AcquireWorkspaceLockAsync(workspace.Id, cancellationToken))
                            {
                                mergeResult = await _mergeAndCascadeCoordinator.CompleteTaskAndCascadeInternalAsync(task, workspace, $"Auto-merge task #{task.Id}: {task.Title}", cancellationToken);
                            }

                            if (mergeResult.Status == CompleteTaskStatus.ConflictResolutionDispatched)
                            {
                                cohortExitReason = task.IsWaitingForHuman ? CohortExitReason.WaitingForHuman : CohortExitReason.Failed;
                                return;
                            }

                            // Defer parent Epic re-evaluation until finally (after WorkspaceLock, BareHost execution lock, and TaskLock(child) are all released).
                            if (mergeResult.Status == CompleteTaskStatus.Completed && task.ParentTaskId.HasValue && task.ParentTaskId.Value > 0)
                            {
                                parentEpicIdToReevaluate = task.ParentTaskId;
                            }
                        }
                        else
                        {
                            pipelineContext.SyncDataBagToTask();

                            if (task.MergeMode == MergeMode.ExternalPullRequest)
                            {
                                try
                                {
                                    GitHubPullRequest pr;
                                    using (await _workspacePreparer.AcquireWorkspaceLockAsync(workspace.Id, cancellationToken))
                                    {
                                        pr = await _workspacePreparer.DeliverPullRequestAsync(task, workspace, cancellationToken);
                                        var refreshedDiffStat = await _workspacePreparer.GenerateDiffStatSafeAsync(workspace, task.Id, task.BaseBranch, cancellationToken);
                                        pipelineContext.DataBag.Set(PipelineDataBagKeys.ReviewDiffStat, refreshedDiffStat);
                                        pipelineContext.SyncDataBagToTask();
                                    }

                                    await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                                    {
                                        TaskId = task.Id,
                                        Level = LogLevel.Information,
                                        Message = $"Delivered GitHub Pull Request #{pr.Number} ({pr.HtmlUrl}) for task #{task.Id}.",
                                        Timestamp = DateTime.UtcNow
                                    }, cancellationToken);
                                }
                                catch (Exception prEx) when (prEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                                {
                                    var redactedError = NightCodeForge.Core.Security.GitCredentialRedactor.Redact(prEx.Message);
                                    _logger.LogWarning(
                                        prEx,
                                        "Automatic GitHub Pull Request delivery failed for task #{TaskId}: {Error}. Transitioning task to Ready for manual retry.",
                                        task.Id, redactedError);

                                    await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                                    {
                                        TaskId = task.Id,
                                        Level = LogLevel.Warning,
                                        Message = $"Automatic GitHub Pull Request delivery failed for task #{task.Id}: {redactedError}. Task transitioned to Ready; use 'Create GitHub Pull Request' or 'Sync Pull Request' in the Review Room to retry.",
                                        Timestamp = DateTime.UtcNow
                                    }, cancellationToken);
                                }
                            }

                            task.Status = TaskOverallStatus.Ready;
                            var hasResolvedConflict = pipelineContext.DataBag.Get<bool?>(PipelineDataBagKeys.HasResolvedConflict) == true;
                            var readyReason = downgradeReasons.Count > 0
                                ? $"{string.Join("; ", downgradeReasons)}; downgraded MergeMode from Automatic to ManualReviewRequired. Status: {task.Status}"
                                : (hasResolvedConflict
                                    ? ConflictResolutionConstants.AuditPostReviewVerificationPassedReopened
                                    : $"Pipeline completed all stages at '{stage.StageId}'. Status: {task.Status}");

                            await _taskRepository.UpdateWithHistoryAsync(
                                task,
                                dependsOn: null,
                                changedBy: AuditActors.TaskOrchestrator,
                                reason: readyReason,
                                cancellationToken: cancellationToken);
                            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Ready, cancellationToken);

                            await _workspacePreparer.MirrorTaskReadyAsync(task, workspace, cancellationToken);
                            await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
                            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
                            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                            {
                                TaskId = task.Id,
                                Level = LogLevel.Information,
                                Message = $"Pipeline completed all stages for task #{task.Id}. Awaiting maintainer manual review to merge.",
                                Timestamp = DateTime.UtcNow
                            }, cancellationToken);
                        }

                        cohortExitReason = CohortExitReason.CohortCompleted;
                        return;
                    }
                }

                // Loopback / Retry Routing (e.g. deterministic build, test, or lint quality gate failed and routed back to implementation)
                var targetLoopBackId = result.TargetRoutingStageId ?? stage.LoopBackStageId;
                var retries = pipelineContext.IncrementRetry(stage.StageId);
                var effectiveMaxRetries = pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.MaxRetries) ?? (stage.MaxRetries > 0 ? stage.MaxRetries : WorkflowDefaults.DefaultMaxStageRetries);

                if (!string.IsNullOrWhiteSpace(targetLoopBackId) && retries <= effectiveMaxRetries)
                {
                    var targetStage = pipeline.GetStage(targetLoopBackId);
                    if (targetStage != null && IsSameCohort(stage.QueueTier, targetStage.QueueTier))
                    {
                        // IN-PROCESS LOOPBACK
                        await PrepareInProcessLoopBackAsync(task, workspace, pipelineContext, stage, targetStage, retries, effectiveMaxRetries, result, durationMs, cancellationToken);
                        currentExecutingStage = targetStage;
                        currentExecutingProfile = null;
                        stage = targetStage;
                        continue;
                    }
                    else if (targetStage != null)
                    {
                        // CROSS-COHORT LOOPBACK
                        await HandleCrossCohortLoopBackAsync(task, workspace, pipelineContext, stage, targetStage, retries, effectiveMaxRetries, result, durationMs, cancellationToken);
                        cohortExitReason = CohortExitReason.Failed;
                        return;
                    }
                }

                // Case C: Permanent Failure
                await HandleStageFatalFailureAsync(task, workspace, pipelineContext, stage, result, cancellationToken);
                cohortExitReason = CohortExitReason.Failed;
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ocex) when (ocex is OperationCanceledException or OperationsPausedException)
        {
            _logger.LogInformation(ocex, "ForgeTask #{TaskId} processing was cancelled or interrupted.", taskId);
            using var timeoutCts = new CancellationTokenSource(PauseAbortTimeout);
            var ct = timeoutCts.Token;
            try
            {
                if (_lifecycleMutationCoordinator.IsCancelRequested(taskId))
                {
                    cohortExitReason = CohortExitReason.Cancelled;
                    _logger.LogInformation("Task #{TaskId} execution cancelled by user.", taskId);
                    await CloseActiveConversationsAsync(taskId, StageExecutionStatus.Cancelled, "Task cancelled by user.", ct);

                    var currentTask = await _taskRepository.GetByIdAsync(taskId, ct);
                    if (currentTask != null && currentTask.Status != TaskOverallStatus.Closed && currentTask.Status != TaskOverallStatus.Rejected)
                    {
                        currentTask.Status = TaskOverallStatus.Cancelled;
                        currentTask.IsWaitingForHuman = false;
                        if (currentTask.Questions != null)
                        {
                            foreach (var q in currentTask.Questions.Where(q => q.Status == QuestionStatus.Pending))
                            {
                                q.Status = QuestionStatus.Skipped;
                            }
                        }
                        await _taskRepository.UpdateWithHistoryAsync(
                            currentTask,
                            dependsOn: null,
                            changedBy: AuditActors.User,
                            reason: "Cancelled by user.",
                            cancellationToken: ct);
                        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(taskId, TaskOverallStatus.Cancelled, ct);
                        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, ct);
                        if (currentTask.ParentTaskId.HasValue && currentTask.ParentTaskId.Value > 0)
                        {
                            parentEpicIdToReevaluate = currentTask.ParentTaskId;
                        }
                    }
                    return;
                }

                if (_lifecycleMutationCoordinator.IsPauseRequested(taskId) || _operationsControlService.IsPaused)
                {
                    cohortExitReason = CohortExitReason.Paused;
                    _logger.LogInformation("Task #{TaskId} paused due to global operations suspension.", taskId);

                    await CloseActiveConversationsAsync(taskId, StageExecutionStatus.Interrupted, "Operations paused by user (GPU VRAM reclaimed).", ct);

                    var currentTask = await _taskRepository.GetByIdAsync(taskId, ct);
                    if (currentTask != null && currentTask.Status != TaskOverallStatus.Closed && currentTask.Status != TaskOverallStatus.Rejected)
                    {
                        if (pipelineContext != null)
                        {
                            pipelineContext.SyncDataBagToTask();
                            currentTask.PipelineDataJson = task.PipelineDataJson;
                        }
                        currentTask.Status = TaskOverallStatus.Open;
                        currentTask.InterruptedStageId = currentExecutingStage?.StageId ?? currentTask.InterruptedStageId ?? currentTask.CurrentStageId;
                        currentTask.InterruptedAgentProfileId = currentExecutingProfile?.Id ?? currentTask.InterruptedAgentProfileId;
                        currentTask.IsWaitingForHuman = false;
                        currentTask.IsDeferredByPause = true;

                        await _taskRepository.UpdateWithHistoryAsync(
                            currentTask,
                            dependsOn: null,
                            changedBy: AuditActors.User,
                            reason: "Operations paused by user (GPU reclaimed).",
                            cancellationToken: ct);
                        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(taskId, TaskOverallStatus.Open, ct);
                    }
                    return;
                }

                var isHostShuttingDown = _lifecycleMutationCoordinator.IsHostShuttingDown;
                var cancellationReason = isHostShuttingDown
                    ? "Execution interrupted by application shutdown."
                    : $"Execution interrupted unexpectedly; preserving state for recovery: {ocex.Message}";

                cohortExitReason = CohortExitReason.Cancelled;
                if (isHostShuttingDown)
                {
                    _logger.LogInformation("Task #{TaskId} execution interrupted by host shutdown. Reason: {Reason}", taskId, cancellationReason);
                }
                else
                {
                    _logger.LogWarning("Task #{TaskId} execution interrupted unexpectedly (non-user, non-pause cancellation); preserving state for recovery. Reason: {Reason}", taskId, cancellationReason);
                }

                await CloseActiveConversationsAsync(
                    taskId,
                    StageExecutionStatus.Interrupted,
                    cancellationReason,
                    ct);

                var interruptedTask = await _taskRepository.GetByIdAsync(taskId, ct);
                if (interruptedTask != null &&
                    interruptedTask.Status != TaskOverallStatus.Closed &&
                    interruptedTask.Status != TaskOverallStatus.Rejected &&
                    interruptedTask.Status != TaskOverallStatus.Cancelled &&
                    interruptedTask.Status != TaskOverallStatus.Failed)
                {
                    if (pipelineContext != null && task != null)
                    {
                        pipelineContext.SyncDataBagToTask();
                        interruptedTask.PipelineDataJson = task.PipelineDataJson;
                    }
                    interruptedTask.InterruptedStageId = currentExecutingStage?.StageId ?? interruptedTask.InterruptedStageId ?? interruptedTask.CurrentStageId;
                    interruptedTask.InterruptedAgentProfileId = currentExecutingProfile?.Id ?? interruptedTask.InterruptedAgentProfileId;
                    await _taskRepository.UpdateAsync(interruptedTask, cancellationToken: ct);
                    await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(taskId, interruptedTask.Status, ct);
                }

                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = taskId,
                    StageId = currentExecutingStage?.StageId,
                    Level = isHostShuttingDown ? LogLevel.Information : LogLevel.Warning,
                    Message = cancellationReason,
                    Timestamp = DateTime.UtcNow
                }, ct);
            }
            catch (Exception cex)
            {
                _logger.LogWarning(cex, "Failed to update active conversation and status during cancellation/pause for task #{TaskId}", taskId);
            }
        }
        catch (Exception sex) when (sex is SecurityScanExecutionException or SecurityToolUnavailableException or SecurityConfigurationException or SarifParseException)
        {
            cohortExitReason = CohortExitReason.Failed;
            _logger.LogError(sex, "ForgeTask #{TaskId} security scanner/configuration failed in stage '{StageId}'. Failing fast without LLM loopback.", taskId, currentExecutingStage?.StageId);
            try
            {
                await CloseActiveConversationsAsync(taskId, StageExecutionStatus.Failed, sex.Message, CancellationToken.None);

                var failedTask = await _taskRepository.GetByIdAsync(taskId, CancellationToken.None);
                if (failedTask != null &&
                    failedTask.Status != TaskOverallStatus.Closed &&
                    failedTask.Status != TaskOverallStatus.Rejected &&
                    failedTask.Status != TaskOverallStatus.Cancelled)
                {
                    if (pipelineContext != null && task != null)
                    {
                        pipelineContext.SyncDataBagToTask();
                        failedTask.PipelineDataJson = task.PipelineDataJson;
                    }

                    failedTask.Status = TaskOverallStatus.Failed;
                    failedTask.IsWaitingForHuman = false;
                    await _taskRepository.UpdateWithHistoryAsync(
                        failedTask,
                        dependsOn: null,
                        changedBy: AuditActors.TaskOrchestrator,
                        reason: sex.Message,
                        cancellationToken: CancellationToken.None);
                    await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(taskId, TaskOverallStatus.Failed, CancellationToken.None);
                    await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(taskId, false, CancellationToken.None);
                    await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, CancellationToken.None);
                }

                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = taskId,
                    StageId = currentExecutingStage?.StageId,
                    Level = LogLevel.Error,
                    Source = AuditActors.TaskOrchestrator,
                    Message = sex.Message,
                    Timestamp = DateTime.UtcNow
                }, CancellationToken.None);
            }
            catch (Exception fallbackEx)
            {
                _logger.LogError(fallbackEx, "Failed recording security failure state for task #{TaskId}", taskId);
            }
            throw;
        }
        catch (Exception ex)
        {
            cohortExitReason = CohortExitReason.Failed;
            _logger.LogError(ex, "ForgeTask #{TaskId} execution failed with an unhandled exception.", taskId);
            try
            {
                await CloseActiveConversationsAsync(taskId, StageExecutionStatus.Failed, $"Pipeline failed unexpectedly: {ex.Message}", CancellationToken.None);

                var failedTask = await _taskRepository.GetByIdAsync(taskId, CancellationToken.None);
                if (failedTask != null && failedTask.Status != TaskOverallStatus.Closed && failedTask.Status != TaskOverallStatus.Rejected && failedTask.Status != TaskOverallStatus.Cancelled)
                {
                    failedTask.Status = TaskOverallStatus.Failed;
                    failedTask.IsWaitingForHuman = false;
                    await _taskRepository.UpdateWithHistoryAsync(
                        failedTask,
                        dependsOn: null,
                        changedBy: AuditActors.TaskOrchestrator,
                        reason: $"Unexpected pipeline failure: {ex.Message}",
                        cancellationToken: CancellationToken.None);
                    await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(taskId, TaskOverallStatus.Failed, CancellationToken.None);
                    await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(taskId, false, CancellationToken.None);
                    await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, CancellationToken.None);
                }

                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = taskId,
                    Level = LogLevel.Error,
                    Message = $"Pipeline failed unexpectedly: {ex.Message}",
                    Timestamp = DateTime.UtcNow
                }, CancellationToken.None);
            }
            catch (Exception fallbackEx)
            {
                _logger.LogError(fallbackEx, "Failed recording unhandled exception failure state for task #{TaskId}", taskId);
            }
            throw;
        }
        finally
        {
            _logger.LogInformation("Task #{TaskId} cohort execution completed in {DurationMs}ms with reason '{ExitReason}'.", taskId, cohortSw.ElapsedMilliseconds, cohortExitReason);
            _telemetryService.ClearActiveTask(taskId);
            if (taskCts != null)
            {
                _lifecycleMutationCoordinator.UnregisterExecutionCancellation(taskId, taskCts);
                taskCts.Dispose();
            }

            if (lockAcquired)
            {
                try
                {
                    var finalTask = await _taskRepository.GetByIdAsync(taskId, CancellationToken.None);
                    if (finalTask is not null && NightCodeForge.Core.Services.TaskContainerReaper.ShouldReapTaskContainer(finalTask))
                    {
                        var ws = await _workspacePreparer.GetWorkspaceAsync(finalTask, CancellationToken.None);
                        if (ws != null)
                        {
                            await _workspacePreparer.CleanupTaskContainerSafeAsync(ws, taskId, finalTask.Status.ToString().ToLowerInvariant(), CancellationToken.None);
                        }
                    }
                }
                catch (Exception cleanupEx)
                {
                    _logger.LogDebug(cleanupEx, "Failed to clean up container for non-executing task #{TaskId}", taskId);
                }
            }

            // Re-evaluate parent Epic strictly AFTER TaskLock(child), BareHost sentinel lock, and WorkspaceLock are all released.
            if (parentEpicIdToReevaluate.HasValue && parentEpicIdToReevaluate.Value > 0)
            {
                try
                {
                    await _mergeAndCascadeCoordinator.TryReevaluateParentEpicAsync(parentEpicIdToReevaluate.Value, CancellationToken.None);
                }
                catch (Exception epicEx)
                {
                    _logger.LogWarning(epicEx, "Failed re-evaluating parent Epic #{EpicId} after task #{TaskId} exited.", parentEpicIdToReevaluate.Value, taskId);
                }
            }

            // Cascade unblock dependents of a directly-closed verified Epic strictly AFTER releasing locks.
            if (verifiedEpicToCascade != null)
            {
                try
                {
                    await _mergeAndCascadeCoordinator.CascadeUnblockDependentsAsync(verifiedEpicToCascade, CancellationToken.None);
                }
                catch (Exception cascadeEx)
                {
                    _logger.LogWarning(cascadeEx, "Failed cascade-unblocking dependents after verified Epic #{EpicId} closed.", verifiedEpicToCascade.Id);
                }
            }
        }
    }

    public Task SubmitHumanAnswerAsync(int questionId, string answer, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.SubmitHumanAnswerAsync(questionId, answer, cancellationToken);

    public Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.SubmitAnswersAsync(taskId, answers, cancellationToken);

    public Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, string changedBy, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.SubmitAnswersAsync(taskId, answers, changedBy, cancellationToken);

    public Task RequestChangesAsync(int taskId, string revisionNotes, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.RequestChangesAsync(taskId, revisionNotes, cancellationToken);

    public Task RequestChangesAsync(int taskId, string revisionNotes, string changedBy, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.RequestChangesAsync(taskId, revisionNotes, changedBy, cancellationToken);

    public Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch = null,
        CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.PromoteSuggestedTaskAsync(taskId, targetStatus, priority, mergeMode, baseBranch, cancellationToken);

    public Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.PromoteSuggestedTaskAsync(taskId, targetStatus, priority, mergeMode, baseBranch, difficulty, cancellationToken);

    public Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        string changedBy,
        CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.PromoteSuggestedTaskAsync(taskId, targetStatus, priority, mergeMode, baseBranch, difficulty, changedBy, cancellationToken);

    public Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(
        IReadOnlyList<int> taskIds,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.PromoteSuggestedBatchAsync(taskIds, priority, mergeMode, baseBranch, difficulty, cancellationToken);

    public Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(
        IReadOnlyList<int> taskIds,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        string changedBy,
        CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.PromoteSuggestedBatchAsync(taskIds, priority, mergeMode, baseBranch, difficulty, changedBy, cancellationToken);

    public Task RejectTaskAsync(int taskId, string? reason = null, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.RejectTaskAsync(taskId, reason, cancellationToken);

    public Task RejectTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.RejectTaskAsync(taskId, reason, changedBy, cancellationToken);

    public Task CancelTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.CancelTaskAsync(taskId, reason, changedBy, cancellationToken);

    public Task<ReturnToSuggestedResult> ReturnToSuggestedAsync(
        int taskId,
        string? reason,
        bool confirmDiscardWork,
        string changedBy,
        CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.ReturnToSuggestedAsync(taskId, reason, confirmDiscardWork, changedBy, cancellationToken);

    public Task<bool> RestartCurrentStageAsync(int taskId, StageRestartOptions options, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.RestartCurrentStageAsync(taskId, options, cancellationToken);

    public Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, CancellationToken cancellationToken = default) =>
        _mergeAndCascadeCoordinator.CompleteTaskAndCascadeAsync(taskId, finalCommitMessage, cancellationToken);

    public Task<CompleteTaskResult> CompleteTaskAndCascadeAsync(int taskId, string finalCommitMessage, string changedBy, CancellationToken cancellationToken = default) =>
        _mergeAndCascadeCoordinator.CompleteTaskAndCascadeAsync(taskId, finalCommitMessage, changedBy, cancellationToken);

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, CancellationToken cancellationToken = default) =>
        CloseExternallyMergedTaskAsync(taskId, AuditActors.User, cancellationToken);

    public async Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, string changedBy, CancellationToken cancellationToken = default)
    {
        var result = await _mergeAndCascadeCoordinator.CloseExternallyMergedTaskAsync(taskId, changedBy, cancellationToken);
        if (result.Status == CompleteTaskStatus.Completed)
        {
            _lifecycleMutationCoordinator.CancelExecution(taskId);
        }
        return result;
    }

    public Task<CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment = null, CancellationToken cancellationToken = default) =>
        _mergeAndCascadeCoordinator.ApproveAndCloseEpicAsync(epicTaskId, reviewComment, cancellationToken);

    public Task<CompleteTaskResult> ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment, string changedBy, CancellationToken cancellationToken = default) =>
        _mergeAndCascadeCoordinator.ApproveAndCloseEpicAsync(epicTaskId, reviewComment, changedBy, cancellationToken);

    public Task<bool> RestartTaskPipelineAsync(
        int taskId,
        TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork,
        CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.RestartTaskPipelineAsync(taskId, gitMode, cancellationToken);

    public Task<bool> RestartTaskPipelineAsync(
        int taskId,
        TaskRestartGitMode gitMode,
        string changedBy,
        string? recoveryHint,
        CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.RestartTaskPipelineAsync(taskId, gitMode, changedBy, recoveryHint, cancellationToken);

    public Task<bool> TryScheduleOpenTaskIfReadyAsync(int taskId, CancellationToken cancellationToken = default) =>
        _lifecycleMutationCoordinator.TryScheduleOpenTaskIfReadyAsync(taskId, cancellationToken);

    [Hangfire.DisableConcurrentExecution("github-pr-merge-sync-workspace-{0}", 60)]
    public Task<IReadOnlyList<int>> SyncMergedPullRequestsAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        if (_operationsControlService.IsPaused)
        {
            _logger.LogInformation("GitHub PR merge sync deferred for workspace #{WorkspaceId}: operations are globally paused.", workspaceId);
            return Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        }

        return _mergeAndCascadeCoordinator.SyncMergedPullRequestsAsync(
            workspaceId,
            id => _lifecycleMutationCoordinator.CancelExecution(id),
            cancellationToken);
    }

    private async Task ExecuteGate1BaselineSyncAsync(
        Workspace workspace,
        ForgeTask task,
        IWorkflowStage stage,
        Conversation? deterministicConv,
        Action<bool> setDeterministicConvFinalized,
        CancellationToken cancellationToken)
    {
        var syncToolName = $"{stage.StageId}{DeterministicStageConstants.GitSyncToolSuffix}";
        var syncCmd = $"git merge {task.BaseBranch}";
        var syncSw = System.Diagnostics.Stopwatch.StartNew();

        if (deterministicConv != null)
        {
            try
            {
                await _streamer.BroadcastAsync(new AgentActivityEvent(
                    Guid.NewGuid().ToString("N"),
                    task.Id,
                    stage.StageId,
                    AgentActivityKind.ToolStarted,
                    $"{syncToolName}: Syncing from '{task.BaseBranch}'...",
                    DateTime.UtcNow,
                    new Dictionary<string, object?>
                    {
                        [AgentActivityMetadataKeys.ToolName] = syncToolName
                    }), cancellationToken);

                await _taskRepository.AddConversationTurnAsync(
                    deterministicConv.Id,
                    StageTurnRole.Tool,
                    content: $"Sync from base branch '{task.BaseBranch}'",
                    toolName: syncToolName,
                    toolArguments: syncCmd,
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed broadcasting or recording Gate 1 sync tool started turn for task #{TaskId}", task.Id);
            }
        }

        await _workspacePreparer.CreateWipCheckpointAsync(
            workspace,
            task.Id,
            StandardStageIds.TaskReview,
            "WIP checkpoint before Pre-Implementation Baseline sync",
            cancellationToken);

        var baselineSyncResult = await _workspacePreparer.SyncFromBaseBranchAsync(workspace, task.Id, task.BaseBranch, cancellationToken);
        syncSw.Stop();
        var syncDuration = (int)syncSw.ElapsedMilliseconds;

        if (deterministicConv != null)
        {
            try
            {
                var syncResultMsg = baselineSyncResult.HasConflict
                    ? $"Merge conflict with '{task.BaseBranch}' in {baselineSyncResult.ConflictedFiles.Count} files."
                    : $"Successfully synchronized from base branch '{task.BaseBranch}'.";

                await _taskRepository.AddConversationTurnAsync(
                    deterministicConv.Id,
                    StageTurnRole.ToolResult,
                    content: syncResultMsg,
                    toolName: syncToolName,
                    toolResult: syncResultMsg,
                    durationMs: syncDuration,
                    isError: baselineSyncResult.HasConflict,
                    cancellationToken: cancellationToken);

                await _streamer.BroadcastAsync(new AgentActivityEvent(
                    Guid.NewGuid().ToString("N"),
                    task.Id,
                    stage.StageId,
                    AgentActivityKind.ToolCompleted,
                    $"{syncToolName}: {syncResultMsg}",
                    DateTime.UtcNow,
                    new Dictionary<string, object?>
                    {
                        [AgentActivityMetadataKeys.ToolName] = syncToolName,
                        [AgentActivityMetadataKeys.DurationMs] = syncDuration
                    }), cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed broadcasting or recording Gate 1 sync tool completed turn for task #{TaskId}", task.Id);
            }
        }

        if (baselineSyncResult.HasConflict)
        {
            await _workspacePreparer.AbortMergeAsync(workspace, task.Id, cancellationToken);
            var conflictMsg = $"Merge conflict during Pre-Implementation Baseline synchronization with '{task.BaseBranch}' in {baselineSyncResult.ConflictedFiles.Count} files.";

            task.Status = TaskOverallStatus.Failed;
            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: AuditActors.TaskOrchestrator,
                reason: conflictMsg,
                cancellationToken: cancellationToken);
            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Failed, cancellationToken);
            _logger.LogError("Gate 1 failed for task #{TaskId}: {Message}", task.Id, conflictMsg);

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                Level = LogLevel.Error,
                Message = conflictMsg,
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            if (deterministicConv != null)
            {
                try
                {
                    var summary = $"Deterministic gate '{stage.DisplayName}' failed: {conflictMsg}";
                    await _taskRepository.AddConversationTurnAsync(
                        deterministicConv.Id,
                        StageTurnRole.Assistant,
                        content: summary,
                        cancellationToken: CancellationToken.None);

                    await _taskRepository.CompleteConversationAsync(
                        deterministicConv.Id,
                        StageExecutionStatus.Failed,
                        summary: summary,
                        cancellationToken: CancellationToken.None);
                    setDeterministicConvFinalized(true);
                }
                catch (Exception cex)
                {
                    _logger.LogWarning(cex, "Failed completing deterministic conversation on Gate 1 merge conflict for task #{TaskId}", task.Id);
                }
            }

            throw new MergeConflictException(task.Id, task.BaseBranch, baselineSyncResult.ConflictedFiles, conflictMsg);
        }

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Message = string.Format(ConflictResolutionConstants.AuditBaselineSyncSuccessFormat, task.BaseBranch),
            Timestamp = DateTime.UtcNow
        }, cancellationToken);
    }

    private static readonly string[] Stage1SuspensionArtifactKeys =
    [
        PipelineDataBagKeys.ApprovedPlan,
        PipelineDataBagKeys.TaskMarkdownPath,
        PipelineDataBagKeys.DiscoveredSymbols,
        PipelineDataBagKeys.OptimizationFlags,
        PipelineDataBagKeys.SerializedMemory,
        PipelineDataBagKeys.RecoveredSerializedMemory,
        PipelineDataBagKeys.LastHumanAnswer,
        PipelineDataBagKeys.LastHumanAnswerJson,
        PipelineDataBagKeys.PendingProposals,
        PipelineDataBagKeys.PendingSyntheticPriming,
        PipelineDataBagKeys.RetryCount,
        PipelineDataBagKeys.StageRetries,
        PipelineDataBagKeys.LoopBackId,
        PipelineDataBagKeys.CompilerErrors,
        PipelineDataBagKeys.ReviewerFeedback,
        PipelineDataBagKeys.ReviewDiff,
        PipelineDataBagKeys.ReviewDiffStat,
        PipelineDataBagKeys.ReviewFiles,
        PipelineDataBagKeys.TriageCreatedTaskIds,
        PipelineDataBagKeys.TriageModifiedTaskIds,
        PipelineDataBagKeys.TriageRemovedTaskIds
    ];

    private async Task SuspendTaskForUnclosedPrerequisitesAsync(
        ForgeTask task,
        Workspace workspace,
        PipelineContext pipelineContext,
        IWorkflowStage stage,
        IReadOnlyList<int> unclosedPrerequisites,
        bool hasAuthoritativeDiskSync,
        CancellationToken cancellationToken)
    {
        // Use a non-cancellable token so concurrent pause/shutdown signals cannot abort reset and resource cleanup mid-way.
        var suspendToken = CancellationToken.None;
        var suspensionReason = $"{AgentActivityConstants.SuspendedAuditReasonPrefix} [{string.Join(", ", unclosedPrerequisites)}]; workflow reset to Open; container, worktree, and stale branch cleaned up.";
        _logger.LogInformation("Suspending task #{TaskId} after stage '{StageId}': {Reason}", task.Id, stage.StageId, suspensionReason);

        task.Status = TaskOverallStatus.Open;
        task.CurrentStageId = string.Empty;
        task.HasExecutionRun = false;
        task.MaxExecutedStageOrder = 0;
        task.LastHangfireJobId = null;
        task.IsWaitingForHuman = false;
        task.InterruptedStageId = null;
        task.InterruptedAgentProfileId = null;
        task.IsDeferredByPause = false;
        task.UpdatedAt = DateTime.UtcNow;

        foreach (var artifactKey in Stage1SuspensionArtifactKeys)
        {
            pipelineContext.DataBag.Remove(artifactKey);
        }

        ClearStageExecutionArtifacts(pipelineContext.DataBag, StandardStageIds.TaskReview);
        if (!string.Equals(stage.StageId, StandardStageIds.TaskReview, StringComparison.OrdinalIgnoreCase))
        {
            ClearStageExecutionArtifacts(pipelineContext.DataBag, stage.StageId);
        }
        pipelineContext.SyncDataBagToTask();

        if (task.Questions != null)
        {
            foreach (var pendingQuestion in task.Questions.Where(q => q.Status == QuestionStatus.Pending))
            {
                pendingQuestion.Status = QuestionStatus.Skipped;
            }
        }

        if (task.Checkpoints != null)
        {
            foreach (var checkpoint in task.Checkpoints.Where(c =>
                string.Equals(c.StageId, StandardStageIds.TaskReview, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(c.SerializedMemory)))
            {
                checkpoint.SerializedMemory = string.Empty;
            }
        }

        await CloseActiveConversationsAsync(task.Id, StageExecutionStatus.Cancelled, suspensionReason, suspendToken);

        var authoritativeDepIds = await ResolveAuthoritativeDependencyIdsAsync(task, hasAuthoritativeDiskSync, suspendToken);
        task.Dependencies = authoritativeDepIds
            .Select(depId => new TaskDependency { TaskId = task.Id, DependsOnTaskId = depId })
            .ToList();

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: AuditActors.TaskOrchestrator,
            reason: suspensionReason,
            cancellationToken: suspendToken);

        await _mergeAndCascadeCoordinator.SetTaskDependenciesAsync(task.WorkspaceId, task.Id, authoritativeDepIds, suspendToken);
        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, suspendToken);
        await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, suspendToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, suspendToken);

        await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, suspendToken);

        if (!string.IsNullOrWhiteSpace(task.ExternalReferenceId))
        {
            await _workspacePreparer.MirrorTaskOpenedAsync(task, workspace, suspendToken);
        }

        // Strict container-first teardown order before removing worktree and stale local feature branch
        await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, "suspended", suspendToken);
        await _workspacePreparer.RemoveWorktreeSafeAsync(workspace, task.Id, "suspended", suspendToken);
        await _workspacePreparer.DeleteTaskBranchSafeAsync(workspace, task.Id, "suspended", suspendToken);

        // Anti-lost-wakeup guard under the per-task lock in case the last prerequisite closed or was removed during cleanup
        var remainingUnclosed = await _mergeAndCascadeCoordinator.GetUnclosedPrerequisiteIdsAsync(
            task.Id,
            candidatePrerequisiteIds: null,
            cancellationToken: suspendToken);

        if (remainingUnclosed.Count == 0)
        {
            var latestTask = await _taskRepository.GetByIdAsync(task.Id, suspendToken);
            if (latestTask != null &&
                latestTask.Status == TaskOverallStatus.Open &&
                !latestTask.IsWaitingForHuman &&
                !_mergeAndCascadeCoordinator.IsJobActive(latestTask.LastHangfireJobId))
            {
                if (_operationsControlService.IsPaused)
                {
                    await _taskRepository.UpdateSchedulingStateAsync(task.Id, jobId: null, isDeferredByPause: true, suspendToken);
                    task.LastHangfireJobId = null;
                    task.IsDeferredByPause = true;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(latestTask.LastHangfireJobId))
                    {
                        await _taskRepository.UpdateLastHangfireJobIdAsync(task.Id, null, suspendToken);
                    }

                    var reEnqueuedJobId = _mergeAndCascadeCoordinator.EnqueueStage(task.Id, stage.QueueTier, latestTask.Priority);
                    await _taskRepository.UpdateSchedulingStateAsync(task.Id, reEnqueuedJobId, isDeferredByPause: false, suspendToken);
                    task.LastHangfireJobId = reEnqueuedJobId;
                    task.IsDeferredByPause = false;
                    _logger.LogInformation(
                        "Prerequisites for suspended task #{TaskId} closed concurrently during cleanup; re-enqueued stage '{StageId}' (JobId: {JobId}).",
                        task.Id, stage.StageId, reEnqueuedJobId);
                }
            }
        }

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            StageId = stage.StageId,
            Level = LogLevel.Information,
            Source = AuditActors.TaskOrchestrator,
            Message = suspensionReason,
            Timestamp = DateTime.UtcNow
        }, suspendToken);

        try
        {
            await _streamer.BroadcastAsync(new AgentActivityEvent(
                Guid.NewGuid().ToString("N"),
                task.Id,
                stage.StageId,
                AgentActivityKind.Notice,
                suspensionReason,
                DateTime.UtcNow,
                new Dictionary<string, object?>
                {
                    [AgentActivityMetadataKeys.ActionType] = AgentActivityConstants.ActionTypeTaskSuspended,
                    [AgentActivityMetadataKeys.StageKind] = stage.Kind.ToString(),
                    [AgentActivityMetadataKeys.Reason] = suspensionReason
                }), suspendToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed broadcasting task suspension event for task #{TaskId}", task.Id);
        }
    }

    private static void ClearStageExecutionArtifacts(PipelineDataBag bag, string stageId)
    {
        bag.Remove(PipelineDataBagKeys.StageSummary(stageId));
        bag.Remove(PipelineDataBagKeys.StageCommand(stageId));
        bag.Remove(PipelineDataBagKeys.StageOutput(stageId));
        bag.Remove(PipelineDataBagKeys.StageCommands(stageId));
    }

    private async Task<List<int>> ResolveAuthoritativeDependencyIdsAsync(
        ForgeTask task,
        bool hasAuthoritativeDiskSync,
        CancellationToken cancellationToken)
    {
        if (hasAuthoritativeDiskSync)
        {
            return task.Dependencies?
                .Select(d => d.DependsOnTaskId)
                .Where(id => id > 0)
                .Distinct()
                .OrderBy(id => id)
                .ToList() ?? new List<int>();
        }

        var merged = new HashSet<int>();
        var repoDeps = await _taskRepository.GetDependenciesAsync(task.Id, cancellationToken);
        if (repoDeps != null)
        {
            foreach (var depId in repoDeps)
            {
                if (depId > 0) merged.Add(depId);
            }
        }

        var storeDeps = await _mergeAndCascadeCoordinator.GetPrerequisiteTaskIdsFromStoreAsync(task.Id, cancellationToken);
        if (storeDeps != null)
        {
            foreach (var depId in storeDeps)
            {
                if (depId > 0) merged.Add(depId);
            }
        }

        if (task.Dependencies != null)
        {
            foreach (var dep in task.Dependencies)
            {
                if (dep.DependsOnTaskId > 0) merged.Add(dep.DependsOnTaskId);
            }
        }

        return merged.OrderBy(id => id).ToList();
    }

    private async Task CloseActiveConversationsAsync(int taskId, StageExecutionStatus status, string summary, CancellationToken cancellationToken)
    {
        var convs = await _taskRepository.GetConversationsAsync(taskId, cancellationToken);
        var activeConvs = convs.Where(c =>
            c.Status == StageExecutionStatus.Running ||
            (status != StageExecutionStatus.Interrupted && (c.Status == StageExecutionStatus.WaitingForHuman || c.Status == StageExecutionStatus.Interrupted))).ToList();
        foreach (var activeConv in activeConvs)
        {
            await _taskRepository.CompleteConversationAsync(
                activeConv.Id,
                status,
                summary: summary,
                cancellationToken: cancellationToken);
        }
    }

    private async Task PrepareInProcessLoopBackAsync(
        ForgeTask task,
        Workspace workspace,
        PipelineContext pipelineContext,
        IWorkflowStage currentStage,
        IWorkflowStage targetStage,
        int retries,
        int effectiveMaxRetries,
        StageExecutionResult result,
        int durationMs,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning("Stage '{StageId}' failed, routing backward in-process to '{TargetStage}' (Retry {Retry}/{Max}): {Reason}",
            currentStage.StageId, targetStage.StageId, retries, effectiveMaxRetries, result.ErrorMessage);

        PopulateDiagnosticsIntoDataBag(pipelineContext, currentStage, retries, result);
        if (currentStage.Kind == WorkflowStageKind.Deterministic)
        {
            await SetSyntheticPrimingFromDeterministicStageAsync(
                workspace,
                task,
                currentStage,
                pipelineContext,
                result,
                durationMs,
                explicitTargetStageId: targetStage.StageId,
                cancellationToken);
        }

        if (pipelineContext.Pipeline == null ||
            !(IsReviewStage(targetStage) || IsPostReviewDeterministicStage(pipelineContext.Pipeline, targetStage)))
        {
            pipelineContext.DataBag.Remove(PipelineDataBagKeys.ReviewDiff);
            pipelineContext.DataBag.Remove(PipelineDataBagKeys.ReviewDiffStat);
        }

        task.CurrentStageId = targetStage.StageId;
        pipelineContext.SyncDataBagToTask();
        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: AuditActors.TaskOrchestrator,
            reason: $"Quality gate '{currentStage.StageId}' failed. Looping back in-process to '{targetStage.StageId}' (attempt {retries}/{effectiveMaxRetries}).",
            cancellationToken: cancellationToken);
        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, cancellationToken);
        await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Warning,
            Message = $"Quality gate '{currentStage.StageId}' failed: {result.ErrorMessage}. Looping back in-process to '{targetStage.StageId}' (attempt {retries}/{effectiveMaxRetries}).",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);
    }

    private async Task HandleCrossCohortLoopBackAsync(
        ForgeTask task,
        Workspace workspace,
        PipelineContext pipelineContext,
        IWorkflowStage currentStage,
        IWorkflowStage targetStage,
        int retries,
        int effectiveMaxRetries,
        StageExecutionResult result,
        int durationMs,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning("Stage '{StageId}' failed, routing backward cross-cohort to '{TargetStage}' (Retry {Retry}/{Max}): {Reason}",
            currentStage.StageId, targetStage.StageId, retries, effectiveMaxRetries, result.ErrorMessage);

        PopulateDiagnosticsIntoDataBag(pipelineContext, currentStage, retries, result);
        if (currentStage.Kind == WorkflowStageKind.Deterministic)
        {
            await SetSyntheticPrimingFromDeterministicStageAsync(
                workspace,
                task,
                currentStage,
                pipelineContext,
                result,
                durationMs,
                explicitTargetStageId: targetStage.StageId,
                cancellationToken);
        }

        if (pipelineContext.Pipeline == null ||
            !(IsReviewStage(targetStage) || IsPostReviewDeterministicStage(pipelineContext.Pipeline, targetStage)))
        {
            pipelineContext.DataBag.Remove(PipelineDataBagKeys.ReviewDiff);
            pipelineContext.DataBag.Remove(PipelineDataBagKeys.ReviewDiffStat);
        }

        task.CurrentStageId = targetStage.StageId;
        pipelineContext.SyncDataBagToTask();
        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: AuditActors.TaskOrchestrator,
            reason: $"Quality gate '{currentStage.StageId}' failed. Looping back to '{targetStage.StageId}' (attempt {retries}/{effectiveMaxRetries}).",
            cancellationToken: cancellationToken);
        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, cancellationToken);
        await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Warning,
            Message = $"Quality gate '{currentStage.StageId}' failed: {result.ErrorMessage}. Looping back cross-cohort to '{targetStage.StageId}' (attempt {retries}/{effectiveMaxRetries}).",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        task.LastHangfireJobId = _mergeAndCascadeCoordinator.EnqueueStage(task.Id, targetStage.QueueTier, task.Priority);
        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
    }

    private readonly record struct StageRemediationOutcome(bool ShouldResume, string FailureMessage);

    private async Task<StageRemediationOutcome> RemediateStageAsync(
        ForgeTask task,
        PipelineContext pipelineContext,
        IWorkflowStage stage,
        string remediationRetryKey,
        int remediationMaxRetries,
        string remediationPrompt,
        string interruptedSummary,
        string noticeAction,
        string failureMessage,
        string exhaustedBudgetName,
        CancellationToken cancellationToken)
    {
        var remediationAttempt = pipelineContext.IncrementRetry(remediationRetryKey);

        var stageConvs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
        var latestConv = stageConvs?
            .Where(c => string.Equals(c.StageId, stage.StageId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.AttemptIndex)
            .ThenByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .FirstOrDefault();

        if (remediationAttempt > remediationMaxRetries)
        {
            _logger.LogWarning(
                "Task #{TaskId} stage '{StageId}' exhausted {Budget} ({MaxRetries}).",
                task.Id,
                stage.StageId,
                exhaustedBudgetName,
                remediationMaxRetries);

            pipelineContext.DataBag.Remove(PipelineDataBagKeys.ApprovedPlan);
            pipelineContext.DataBag.Remove(PipelineDataBagKeys.StageSummary(stage.StageId));

            if (latestConv != null)
            {
                await _taskRepository.CompleteConversationAsync(
                    latestConv.Id,
                    StageExecutionStatus.Failed,
                    summary: failureMessage,
                    cancellationToken: cancellationToken);
            }

            return new StageRemediationOutcome(false, failureMessage);
        }

        if (latestConv != null)
        {
            await _taskRepository.AddConversationTurnAsync(
                latestConv.Id,
                StageTurnRole.User,
                content: remediationPrompt,
                cancellationToken: cancellationToken);

            await _taskRepository.CompleteConversationAsync(
                latestConv.Id,
                StageExecutionStatus.Interrupted,
                summary: $"{interruptedSummary} (attempt {remediationAttempt}/{remediationMaxRetries}).",
                cancellationToken: cancellationToken);

            var convWithTurns = await _taskRepository.GetConversationWithTurnsAsync(latestConv.Id, cancellationToken);
            if (convWithTurns?.Turns != null)
            {
                pipelineContext.DataBag.Set(
                    PipelineDataBagKeys.RecoveredSerializedMemory,
                    ConversationHistorySerializer.Serialize(convWithTurns.Turns));
            }
        }
        else
        {
            pipelineContext.DataBag.Set(
                PipelineDataBagKeys.RecoveredSerializedMemory,
                ConversationHistorySerializer.Serialize(new[]
                {
                    new ConversationTurn
                    {
                        TurnIndex = 1,
                        Role = StageTurnRole.User,
                        Content = remediationPrompt
                    }
                }));
        }

        pipelineContext.DataBag.Remove(PipelineDataBagKeys.ApprovedPlan);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.StageSummary(stage.StageId));

        task.InterruptedStageId = stage.StageId;

        pipelineContext.SyncDataBagToTask();
        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);

        try
        {
            await _streamer.BroadcastAsync(new AgentActivityEvent(
                Guid.NewGuid().ToString("N"),
                task.Id,
                stage.StageId,
                AgentActivityKind.Notice,
                $"Stage '{stage.StageId}' {noticeAction} (attempt {remediationAttempt}/{remediationMaxRetries}).",
                DateTime.UtcNow,
                new Dictionary<string, object?>
                {
                    [AgentActivityMetadataKeys.StageKind] = stage.Kind.ToString(),
                    [AgentActivityMetadataKeys.Attempt] = remediationAttempt,
                    [AgentActivityMetadataKeys.MaxRetries] = remediationMaxRetries
                }), cancellationToken);
        }
        catch (Exception sex)
        {
            _logger.LogDebug(sex, "Failed broadcasting stage notice event for task #{TaskId}", task.Id);
        }

        return new StageRemediationOutcome(true, string.Empty);
    }

    private async Task HandleStageFatalFailureAsync(
        ForgeTask task,
        Workspace workspace,
        PipelineContext pipelineContext,
        IWorkflowStage stage,
        StageExecutionResult result,
        CancellationToken cancellationToken,
        string? retryKey = null)
    {
        var effectiveMaxRetries = pipelineContext.DataBag.Get<int?>(PipelineDataBagKeys.MaxRetries) ?? (stage.MaxRetries > 0 ? stage.MaxRetries : WorkflowDefaults.DefaultMaxStageRetries);
        task.Status = TaskOverallStatus.Failed;
        pipelineContext.SyncDataBagToTask();

        var stageRetries = pipelineContext.StageRetries.GetValueOrDefault(retryKey ?? stage.StageId, 0);
        var attempt = Math.Max(1, stageRetries);
        var failureReason = stageRetries >= effectiveMaxRetries
            ? $"exceeded max retry limit ({effectiveMaxRetries})"
            : $"unrecoverable stage failure on attempt {attempt}";
        var reason = $"Pipeline failed at stage '{stage.StageId}'. {char.ToUpperInvariant(failureReason[0])}{failureReason[1..]}. Error: {result.ErrorMessage ?? "Unknown failure"}";

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: AuditActors.TaskOrchestrator,
            reason: reason,
            cancellationToken: cancellationToken);
        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Failed, cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
        if (pipelineContext.Pipeline?.ExecutionMode == WorkflowExecutionMode.VerifyOnBaseBranch)
        {
            await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
        }
        else
        {
            await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
        }
        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Error,
            Message = $"Stage '{stage.StageId}' {failureReason}: {result.ErrorMessage}",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);
    }

    /// <summary>Separator between the stage id and a failed test entry inside CompilerErrors.</summary>
    private const string TestFailureMarker = " test failure] ";

    private static void PopulateDiagnosticsIntoDataBag(
        PipelineContext pipelineContext,
        IWorkflowStage stage,
        int retries,
        StageExecutionResult result)
    {
        var errors = pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.CompilerErrors) ?? new List<string>();
        var failedTests = pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.FailedTests);
        if (failedTests is { Count: > 0 })
        {
            errors.AddRange(failedTests.Select(ft => $"[{stage.StageId}{TestFailureMarker}{ft}"));
        }
        var newWarnings = pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.WarningsNew);
        if (newWarnings is { Count: > 0 } && (string.Equals(stage.StageId, StageImplementationTypes.DeterministicRatchet, StringComparison.OrdinalIgnoreCase) || stage.StageId.Contains("ratchet", StringComparison.OrdinalIgnoreCase)))
        {
            errors.AddRange(newWarnings.Select(w => $"[warning ratchet] {w}"));
        }
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            errors.Add($"[{stage.StageId} attempt {retries}] {result.ErrorMessage}");
        }
        pipelineContext.DataBag.Set(PipelineDataBagKeys.CompilerErrors, errors);
    }

    private static bool IsSameCohort(StageQueueTier current, StageQueueTier next) =>
        current == next && current != StageQueueTier.TaskReview;

    private static bool HasCustomHandler(IWorkflowStage stage)
    {
        var prop = stage.GetType().GetProperty("Handler");
        return prop != null && prop.GetValue(stage) != null;
    }

    private static StageExecutionResult MapAgentRunResultToStageResult(
        AgentRunResult runResult,
        IWorkflowStage stage,
        AgentProfile? profile,
        DateTime startedAt)
    {
        var completedAt = DateTime.UtcNow;
        var durationMs = (int)(completedAt - startedAt).TotalMilliseconds;
        var metrics = runResult.Metrics ?? new AgentRunMetrics(durationMs);

        var record = new StageExecutionRecord
        {
            StageId = stage.StageId,
            StageKind = stage.Kind.ToString(),
            AgentProfileId = profile?.Id ?? string.Empty,
            HarnessId = profile?.HarnessId ?? string.Empty,
            ModelName = profile?.ModelName ?? string.Empty,
            TargetRouting = runResult.TargetRouting,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            DurationMs = durationMs,
            PromptTokens = (int)metrics.PromptTokens,
            CompletionTokens = (int)metrics.CompletionTokens,
            TotalTokens = (int)metrics.TotalTokens,
            CachedInputTokens = metrics.CachedInputTokens,
            Cost = metrics.Cost,
            ActualCloudCost = metrics.ActualCloudCost,
            ElectricityCost = metrics.ElectricityCost,
            CloudSavings = metrics.CloudSavings,
            Currency = metrics.Currency,
            Status = runResult.Status switch
            {
                AgentRunStatus.Completed => StageExecutionStatus.Completed,
                AgentRunStatus.WaitingForHuman => StageExecutionStatus.Completed,
                AgentRunStatus.Cancelled => StageExecutionStatus.Cancelled,
                _ => StageExecutionStatus.Failed
            }
        };

        if (runResult.Status == AgentRunStatus.Cancelled)
        {
            return StageExecutionResult.Cancelled(runResult.Error, record);
        }

        if (runResult.Status == AgentRunStatus.WaitingForHuman)
        {
            var questions = runResult.PendingQuestions
                ?? throw new InvalidOperationException("AgentRunResult WaitingForHuman must contain PendingQuestions.");
            return StageExecutionResult.WaitingForHuman(questions, record);
        }

        if (runResult.Status == AgentRunStatus.Completed)
        {
            if (!string.IsNullOrWhiteSpace(runResult.TargetRouting))
            {
                var loopTarget = (!string.IsNullOrWhiteSpace(stage.LoopBackStageId) && string.Equals(runResult.TargetRouting, StandardStageIds.Implementation, StringComparison.OrdinalIgnoreCase))
                    ? stage.LoopBackStageId
                    : (runResult.TargetRouting ?? stage.LoopBackStageId);

                return StageExecutionResult.Failure(
                    runResult.Summary ?? "Code reviewer requested changes.",
                    loopBackStageId: loopTarget,
                    record: record);
            }

            return StageExecutionResult.Success(record: record);
        }

        return StageExecutionResult.Failure(runResult.Error ?? "Stage failed.", record: record);
    }

    private static string? ResolveLoopBackStageId(
        IWorkflowPipeline? pipeline,
        IWorkflowStage stage,
        string? explicitTargetStageId)
    {
        if (!string.IsNullOrWhiteSpace(explicitTargetStageId))
        {
            return explicitTargetStageId;
        }

        if (!string.IsNullOrWhiteSpace(stage.LoopBackStageId))
        {
            return stage.LoopBackStageId;
        }

        if (pipeline is { ExecutionMode: WorkflowExecutionMode.BranchAndMerge })
        {
            return pipeline.ResolveConflictResolutionTargetStage().StageId;
        }

        return null;
    }

    private static bool IsReviewStage(IWorkflowStage stage) =>
        stage.Kind == WorkflowStageKind.Agentic && stage.RequiredMode == AgentMode.Review;

    private static bool IsPostReviewDeterministicStage(IWorkflowPipeline pipeline, IWorkflowStage stage)
    {
        if (stage.Kind != WorkflowStageKind.Deterministic)
        {
            return false;
        }

        var foundReview = false;
        foreach (var candidate in pipeline.Stages)
        {
            if (IsReviewStage(candidate))
            {
                foundReview = true;
            }
            else if (foundReview && string.Equals(candidate.StageId, stage.StageId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsConflictTargetStage(IWorkflowPipeline pipeline, IWorkflowStage stage)
    {
        if (stage.IsConflictResolutionTarget)
        {
            return true;
        }

        if (pipeline.Stages.Any(s => s.IsConflictResolutionTarget))
        {
            return false;
        }

        var fullAgentic = pipeline.Stages
            .Where(s => s.Kind == WorkflowStageKind.Agentic && s.RequiredMode == AgentMode.Full)
            .ToList();
        return fullAgentic.Count == 1 && string.Equals(fullAgentic[0].StageId, stage.StageId, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExecutedShellSubStage(StageCommandExecution exec) =>
        IsSingleExecutedShellCommand(exec.Command, exec.StageName);

    private static bool IsExecutedShellCommand(string? command, string? stageName)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        if (command.Contains(DeterministicStageConstants.CommandChainSeparator, StringComparison.Ordinal))
        {
            return command
                .Split(DeterministicStageConstants.CommandChainSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(part => IsSingleExecutedShellCommand(part, stageName));
        }

        return IsSingleExecutedShellCommand(command, stageName);
    }

    private static bool IsSingleExecutedShellCommand(string? command, string? stageName)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        if (string.Equals(stageName, DeterministicStageConstants.RatchetSubStage, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(stageName, StageImplementationTypes.DeterministicRatchet, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var trimmedCmd = command.Trim();
        if (trimmedCmd.EndsWith(DeterministicStageConstants.SkippedCommandSuffix, StringComparison.OrdinalIgnoreCase) ||
            trimmedCmd.EndsWith(DeterministicStageConstants.UnavailableCommandSuffix, StringComparison.OrdinalIgnoreCase) ||
            trimmedCmd.EndsWith(DeterministicStageConstants.FailedIgnoredCommandSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(trimmedCmd, DeterministicStageConstants.CoverageEvaluationCommand, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmedCmd, Stages.DeterministicWarningRatchetStage.DefaultDisplayName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private async Task SetSyntheticPrimingFromDeterministicStageAsync(
        Workspace workspace,
        ForgeTask task,
        IWorkflowStage stage,
        PipelineContext pipelineContext,
        StageExecutionResult result,
        int stageDurationMs,
        string? explicitTargetStageId,
        CancellationToken cancellationToken)
    {
        string targetAgentStageId;
        if (!string.IsNullOrWhiteSpace(explicitTargetStageId))
        {
            targetAgentStageId = explicitTargetStageId;
        }
        else if (result.IsSuccess)
        {
            if (pipelineContext.Pipeline != null)
            {
                var next = !string.IsNullOrWhiteSpace(result.TargetRoutingStageId)
                    ? pipelineContext.Pipeline.GetStage(result.TargetRoutingStageId)
                    : pipelineContext.Pipeline.GetNextStage(stage.StageId);
                while (next != null && next.Kind != WorkflowStageKind.Agentic)
                {
                    next = pipelineContext.Pipeline.GetNextStage(next.StageId);
                }

                if (next == null)
                {
                    pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
                    return;
                }

                targetAgentStageId = next.StageId;
            }
            else if (!string.IsNullOrWhiteSpace(result.TargetRoutingStageId))
            {
                targetAgentStageId = result.TargetRoutingStageId;
            }
            else
            {
                pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
                return;
            }
        }
        else
        {
            targetAgentStageId = ResolveLoopBackStageId(pipelineContext.Pipeline, stage, result.TargetRoutingStageId)
                ?? throw new WorkflowValidationException(
                    $"Deterministic stage '{stage.StageId}' failed with no loop-back target or conflict-resolution target stage.");
        }

        var commandExecutions = pipelineContext.DataBag.Get<List<StageCommandExecution>>(PipelineDataBagKeys.StageCommands(stage.StageId))
            ?? new List<StageCommandExecution>();

        var shellExecutions = commandExecutions.Where(IsExecutedShellSubStage).ToList();
        var outputExecutions = commandExecutions.Where(c => IsExecutedShellSubStage(c) || !c.IsSuccess).ToList();

        bool isPureEvaluationStage = stage is Stages.DeterministicWarningRatchetStage
            or Stages.DeterministicTestWithCoverageGate { EvaluateOnly: true };
        var stageCmd = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageCommand(stage.StageId));
        bool hasNonShellStageCommand = isPureEvaluationStage
            || (!string.IsNullOrWhiteSpace(stageCmd) && !IsExecutedShellCommand(stageCmd, stage.StageId));

        if (result.IsSuccess &&
            ((commandExecutions.Count > 0 && outputExecutions.Count == 0) ||
             (commandExecutions.Count == 0 && hasNonShellStageCommand)))
        {
            pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
            return;
        }

        bool hasExecutedShellCommand = shellExecutions.Count > 0
            || (commandExecutions.Count == 0 && !hasNonShellStageCommand);

        var command = shellExecutions.Count > 0
            ? string.Join(DeterministicStageConstants.CommandChainSeparator, shellExecutions.Select(c => c.Command.Trim()))
            : (hasExecutedShellCommand && !string.IsNullOrWhiteSpace(stageCmd)
                ? stageCmd.Trim()
                : pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.TestCommand)
                    ?? pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.BuildCommand)
                    ?? CodeStackPresets.ResolveConfig(workspace.RepositoryPath, pipelineContext.DataBag).TestCommand
                    ?? DeterministicStageConstants.DefaultTestCommand);

        var savedInterruptedProfileId = task.InterruptedAgentProfileId;
        AgentProfile? targetProfile;
        try
        {
            targetProfile = await _workspacePreparer.ResolveAgentProfileAsync(workspace, task, targetAgentStageId, cancellationToken);
        }
        finally
        {
            task.InterruptedAgentProfileId = savedInterruptedProfileId;
        }
        targetProfile ??= workspace.AgentProfiles?.FirstOrDefault(p => p.MatchesStage(targetAgentStageId, workspace.Id));

        var optFlags = pipelineContext.DataBag.Get<LocalOptimizationFlags>(PipelineDataBagKeys.OptimizationFlags)
            ?? targetProfile?.OptimizationFlags
            ?? pipelineContext.CurrentProfile?.OptimizationFlags;
        bool smartFilteringEnabled = optFlags?.SmartCliOutputFiltering ?? true;

        var workspaceRoot = pipelineContext.WorkingDirectory
            ?? workspace.Ext4MirrorPath
            ?? workspace.RepositoryPath
            ?? string.Empty;

        string rawOutput;
        bool isPreFiltered;
        List<(string Header, string Body)>? sectionParts = null;

        if (outputExecutions.Count == 1)
        {
            var single = outputExecutions[0];
            bool isSingleShell = IsExecutedShellSubStage(single);
            rawOutput = isSingleShell
                ? ApplySmartCliFilterForPriming(single.Command, single.Output, single.IsSuccess, smartFilteringEnabled, workspaceRoot)
                : single.Output;
            isPreFiltered = !isSingleShell || smartFilteringEnabled;
        }
        else if (outputExecutions.Count > 1)
        {
            sectionParts = new List<(string Header, string Body)>(outputExecutions.Count);
            foreach (var exec in outputExecutions)
            {
                var isShell = IsExecutedShellSubStage(exec);
                var subOut = isShell
                    ? ApplySmartCliFilterForPriming(exec.Command, exec.Output, exec.IsSuccess, smartFilteringEnabled, workspaceRoot)
                    : exec.Output;

                var header = isShell
                    ? $"{DeterministicStageConstants.PrimingSectionHeaderPrefix}{exec.StageName}] {exec.Command.Trim()}{DeterministicStageConstants.PrimingSectionHeaderSuffix}"
                    : $"{DeterministicStageConstants.PrimingSectionHeaderPrefix}{exec.StageName}]{DeterministicStageConstants.PrimingSectionHeaderSuffix}";
                var trimmedSubOut = string.IsNullOrWhiteSpace(subOut) ? string.Empty : subOut.TrimEnd();
                sectionParts.Add((header, trimmedSubOut));
            }

            rawOutput = string.Join("\n\n", sectionParts.Select(s => string.IsNullOrEmpty(s.Body) ? s.Header : $"{s.Header}\n{s.Body}"));
            isPreFiltered = true;
        }
        else
        {
            var stageOutput = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(stage.StageId));
            var fallbackOutput = stageOutput
                ?? (result.IsSuccess
                    ? "Verification completed successfully with exit code 0."
                    : result.ErrorMessage ?? "Deterministic step failed.");

            rawOutput = stageOutput != null && hasExecutedShellCommand
                ? ApplySmartCliFilterForPriming(command, fallbackOutput, result.IsSuccess, smartFilteringEnabled, workspaceRoot)
                : fallbackOutput;
            isPreFiltered = !hasExecutedShellCommand || (stageOutput != null && smartFilteringEnabled);
        }

        var (exitCodePrefix, bodyWithoutPrefix) = ExtractAndNormalizeExitPrefix(
            rawOutput,
            result.IsSuccess,
            allowExistingPrefix: sectionParts == null);

        int maxBodyBudget = Math.Max(0, WorkflowDefaults.MaxStageOutputChars - exitCodePrefix.Length);
        string fittedBody = sectionParts != null
            ? FitSectionsToBudget(sectionParts, maxBodyBudget)
            : FitSingleBodyToBudget(bodyWithoutPrefix, maxBodyBudget);

        if (!result.IsSuccess)
        {
            var diagSuffix = BuildFailureDiagnosticsSuffix(fittedBody, pipelineContext, result);
            if (!string.IsNullOrEmpty(diagSuffix))
            {
                if (exitCodePrefix.Length + fittedBody.Length + diagSuffix.Length > WorkflowDefaults.MaxStageOutputChars)
                {
                    int reducedBodyBudget = Math.Max(0, WorkflowDefaults.MaxStageOutputChars - exitCodePrefix.Length - diagSuffix.Length);
                    fittedBody = sectionParts != null
                        ? FitSectionsToBudget(sectionParts, reducedBodyBudget)
                        : FitSingleBodyToBudget(bodyWithoutPrefix, reducedBodyBudget);
                    diagSuffix = BuildFailureDiagnosticsSuffix(fittedBody, pipelineContext, result);
                    int remainingForDiag = Math.Max(0, WorkflowDefaults.MaxStageOutputChars - exitCodePrefix.Length - fittedBody.Length);
                    if (diagSuffix.Length > remainingForDiag)
                    {
                        diagSuffix = Filtering.CliOutputFilterHelpers.TruncateWithHeadAndFooter(string.Empty, diagSuffix, string.Empty, remainingForDiag);
                    }
                }

                fittedBody = string.IsNullOrEmpty(fittedBody)
                    ? diagSuffix.TrimStart('\r', '\n')
                    : $"{fittedBody.TrimEnd()}{diagSuffix}";
            }
        }

        var formattedOutput = $"{exitCodePrefix}{fittedBody}".TrimEnd();
        if (formattedOutput.Length > WorkflowDefaults.MaxStageOutputChars)
        {
            formattedOutput = Filtering.CliOutputFilterHelpers.TruncateWithHeadAndFooter(
                exitCodePrefix,
                fittedBody,
                string.Empty,
                WorkflowDefaults.MaxStageOutputChars);
        }

        var summedDuration = outputExecutions.Where(c => c.DurationMs > 0).Sum(c => c.DurationMs);
        long? duration = summedDuration > 0 ? summedDuration : (stageDurationMs > 0 ? stageDurationMs : null);

        pipelineContext.DataBag.Set(PipelineDataBagKeys.PendingSyntheticPriming, new SyntheticPrimingExecution(
            SourceStageId: stage.StageId,
            ToolName: CanonicalToolNames.Bash,
            Command: command,
            Output: formattedOutput,
            IsSuccess: result.IsSuccess,
            DurationMs: duration,
            IsPreFiltered: isPreFiltered,
            TargetStageId: targetAgentStageId));
    }

    private static (string ExitCodePrefix, string BodyWithoutPrefix) ExtractAndNormalizeExitPrefix(
        string rawBody,
        bool isSuccess,
        bool allowExistingPrefix)
    {
        var defaultPrefix = isSuccess ? "Exit Code: 0\n" : "Exit Code: 1\n";
        if (!allowExistingPrefix || string.IsNullOrEmpty(rawBody) || !rawBody.StartsWith("Exit Code:", StringComparison.OrdinalIgnoreCase))
        {
            return (defaultPrefix, rawBody ?? string.Empty);
        }

        int newlineIdx = rawBody.IndexOf('\n');
        string firstLine = newlineIdx >= 0 ? rawBody[..newlineIdx] : rawBody;
        string remainder = newlineIdx >= 0 ? rawBody[(newlineIdx + 1)..] : string.Empty;

        var codePart = firstLine["Exit Code:".Length..].Trim();
        bool isZeroCode = int.TryParse(
            codePart,
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out int parsedCode) && parsedCode == 0;

        string normalizedPrefix = isZeroCode == isSuccess
            ? $"{firstLine.TrimEnd('\r')}\n"
            : defaultPrefix;

        return (normalizedPrefix, remainder);
    }

    private static string FitSingleBodyToBudget(string body, int maxChars)
    {
        var trimmed = string.IsNullOrWhiteSpace(body) ? string.Empty : body.TrimEnd();
        if (trimmed.Length <= maxChars)
        {
            return trimmed;
        }

        return Filtering.CliOutputFilterHelpers.TruncateWithHeadAndFooter(string.Empty, trimmed, string.Empty, maxChars);
    }

    private static string FitSectionsToBudget(IReadOnlyList<(string Header, string Body)> sections, int maxChars)
    {
        if (sections.Count == 0 || maxChars <= 0)
        {
            return string.Empty;
        }

        const string SectionSeparator = "\n\n";
        int separatorCost = (sections.Count - 1) * SectionSeparator.Length;
        int sectionBudget = Math.Max(0, maxChars - separatorCost);

        var fullSections = new string[sections.Count];
        long totalLength = 0;
        for (int i = 0; i < sections.Count; i++)
        {
            fullSections[i] = string.IsNullOrEmpty(sections[i].Body)
                ? sections[i].Header
                : $"{sections[i].Header}\n{sections[i].Body}";
            totalLength += fullSections[i].Length;
        }

        if (totalLength <= sectionBudget)
        {
            return string.Join(SectionSeparator, fullSections);
        }

        var locked = new bool[sections.Count];
        var allocated = new int[sections.Count];
        int remainingBudget = sectionBudget;
        int remainingCount = sections.Count;

        while (remainingCount > 0)
        {
            int fairShare = remainingBudget / remainingCount;
            bool lockedAny = false;
            for (int i = 0; i < sections.Count; i++)
            {
                if (!locked[i] && fullSections[i].Length <= fairShare)
                {
                    locked[i] = true;
                    allocated[i] = fullSections[i].Length;
                    remainingBudget -= allocated[i];
                    remainingCount--;
                    lockedAny = true;
                }
            }

            if (!lockedAny)
            {
                int baseAllocation = remainingBudget / remainingCount;
                int extra = remainingBudget % remainingCount;
                for (int i = 0; i < sections.Count; i++)
                {
                    if (!locked[i])
                    {
                        allocated[i] = baseAllocation + (extra > 0 ? 1 : 0);
                        if (extra > 0) extra--;
                    }
                }
                break;
            }
        }

        var resultSections = new string[sections.Count];
        for (int i = 0; i < sections.Count; i++)
        {
            if (locked[i])
            {
                resultSections[i] = fullSections[i];
            }
            else
            {
                int target = allocated[i];
                var (header, body) = sections[i];
                if (string.IsNullOrEmpty(body) || target <= header.Length + 1)
                {
                    resultSections[i] = header.Length <= target ? header : header[..target];
                }
                else
                {
                    resultSections[i] = Filtering.CliOutputFilterHelpers.TruncateWithHeadAndFooter(
                        $"{header}\n",
                        body,
                        string.Empty,
                        target);
                }
            }
        }

        var joined = string.Join(SectionSeparator, resultSections);
        return joined.Length <= maxChars
            ? joined
            : Filtering.CliOutputFilterHelpers.TruncateWithHeadAndFooter(string.Empty, joined, string.Empty, maxChars);
    }

    private static string BuildFailureDiagnosticsSuffix(
        string bodySoFar,
        PipelineContext pipelineContext,
        StageExecutionResult result)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage) &&
            !bodySoFar.Contains(result.ErrorMessage, StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("\n\n[Quality Gate Failure Reason]:\n").Append(result.ErrorMessage.Trim());
        }

        var compilerErrors = pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.CompilerErrors);
        if (compilerErrors is { Count: > 0 } &&
            !bodySoFar.Contains("[Compiler Diagnostics]", StringComparison.OrdinalIgnoreCase))
        {
            var actualCompilerErrors = compilerErrors
                .Where(err => !err.Contains(TestFailureMarker, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (actualCompilerErrors.Count > 0)
            {
                sb.Append("\n\n[Compiler Diagnostics]:");
                foreach (var err in actualCompilerErrors)
                {
                    sb.Append('\n').Append(err);
                }
            }
        }

        var failedTests = pipelineContext.DataBag.Get<List<string>>(PipelineDataBagKeys.FailedTests);
        if (failedTests is { Count: > 0 } &&
            !bodySoFar.Contains("[Failed Tests]", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("\n\n[Failed Tests]:");
            foreach (var ft in failedTests)
            {
                sb.Append('\n').Append(ft);
            }
        }

        var suffix = sb.ToString();
        int maxDiagChars = WorkflowDefaults.MaxStageOutputChars / 3;
        if (suffix.Length > maxDiagChars)
        {
            suffix = Filtering.CliOutputFilterHelpers.TruncateWithHeadAndFooter(string.Empty, suffix, string.Empty, maxDiagChars);
        }

        return suffix;
    }

    private static string ApplySmartCliFilterForPriming(
        string command,
        string rawOutput,
        bool isSuccess,
        bool smartFilteringEnabled,
        string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(rawOutput) || string.IsNullOrWhiteSpace(command))
        {
            return rawOutput;
        }

        return Filtering.CliOutputFilterHelpers.FilterPrimingOutput(
            Filtering.CliOutputFilterRegistry.Default,
            command,
            rawOutput,
            isSuccess,
            workspaceRoot,
            smartFilteringEnabled: smartFilteringEnabled);
    }

    private Task<IReadOnlyList<int>> ResolveExistingWorkspaceAttachmentIdsAsync(
        int workspaceId,
        IReadOnlyList<int>? explicitIds,
        string? description,
        CancellationToken cancellationToken) =>
        AttachmentCitationParser.ResolveExistingWorkspaceIdsAsync(
            _attachmentRepository,
            workspaceId,
            explicitIds,
            description,
            _logger,
            cancellationToken);

    private async Task<IReadOnlyList<TaskAttachment>?> LoadStageTaskAttachmentsAsync(
        ForgeTask task,
        string stageId,
        CancellationToken cancellationToken)
    {
        if (string.Equals(stageId, StandardStageIds.Triage, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var byId = new Dictionary<int, TaskAttachment>();
        if (task.Id > 0)
        {
            var persisted = await _attachmentRepository.GetByTaskIdAsync(task.Id, cancellationToken)
                ?? Array.Empty<TaskAttachment>();
            foreach (var att in persisted)
            {
                if (att != null)
                {
                    byId[att.Id] = att;
                }
            }
        }

        if (task.AttachmentLinks is { Count: > 0 })
        {
            var missingNavIds = task.AttachmentLinks
                .Select(l => l.TaskAttachmentId)
                .Where(id => id > 0 && !byId.ContainsKey(id))
                .Distinct()
                .ToList();
            if (missingNavIds.Count > 0)
            {
                var resolved = await _attachmentRepository.GetByIdsAsync(missingNavIds, cancellationToken)
                    ?? Array.Empty<TaskAttachment>();
                foreach (var att in resolved)
                {
                    if (att != null && (task.WorkspaceId <= 0 || att.WorkspaceId == task.WorkspaceId))
                    {
                        byId[att.Id] = att;
                    }
                }
            }

            foreach (var link in task.AttachmentLinks)
            {
                if (link.TaskAttachment != null &&
                    !byId.ContainsKey(link.TaskAttachment.Id) &&
                    (task.WorkspaceId <= 0 || link.TaskAttachment.WorkspaceId == task.WorkspaceId))
                {
                    byId[link.TaskAttachment.Id] = link.TaskAttachment;
                }
            }
        }

        var citedIds = AttachmentCitationParser.ExtractAttachmentIds(task.Description)
            .Where(id => id > 0 && !byId.ContainsKey(id))
            .ToList();
        if (citedIds.Count > 0)
        {
            var cited = await _attachmentRepository.GetByIdsAsync(citedIds, cancellationToken)
                ?? Array.Empty<TaskAttachment>();
            foreach (var att in cited)
            {
                if (att != null && (task.WorkspaceId <= 0 || att.WorkspaceId == task.WorkspaceId))
                {
                    byId[att.Id] = att;
                }
            }
        }

        return byId.Count > 0
            ? byId.Values.OrderBy(a => a.Id).ToList()
            : null;
    }

    private async Task<StageExecutionResult> ExecuteGate2ReverificationStageAsync(
        ForgeTask task,
        PipelineContext pipelineContext,
        IWorkflowStage stage,
        CancellationToken cancellationToken)
    {
        Conversation? reverifyConv = null;
        try
        {
            var existingConvs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
            var maxAttempt = (existingConvs ?? Array.Empty<Conversation>())
                .Where(c => string.Equals(c.StageId, stage.StageId, StringComparison.OrdinalIgnoreCase))
                .Select(c => c.AttemptIndex)
                .DefaultIfEmpty(0)
                .Max();

            reverifyConv = await _taskRepository.StartConversationAsync(
                task.Id,
                stage.StageId,
                WorkflowStageKind.Deterministic,
                maxAttempt + 1,
                agentProfileId: null,
                harnessId: StandardHarnessIds.NativeCli,
                modelName: DeterministicStageConstants.CpuModelName,
                cancellationToken: cancellationToken);

            pipelineContext.CurrentConversation = reverifyConv;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed starting Gate 2 re-verification conversation for task #{TaskId}, stage '{StageId}'.", task.Id, stage.StageId);
            pipelineContext.CurrentConversation = null;
            reverifyConv = null;
        }

        if (reverifyConv != null)
        {
            try
            {
                await _taskRepository.AddConversationTurnAsync(
                    reverifyConv.Id,
                    StageTurnRole.User,
                    content: $"Re-verify deterministic gate '{stage.DisplayName}' ({stage.StageId}) after base branch sync",
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed adding Gate 2 re-verification User turn for task #{TaskId}, conversation #{ConvId}.", task.Id, reverifyConv.Id);
            }
        }

        var isStandaloneDeterministic = stage.Kind == WorkflowStageKind.Deterministic && stage is not Stages.CompositeDeterministicStage;
        var startedAt = DateTime.UtcNow;

        try
        {
            if (isStandaloneDeterministic)
            {
                if (reverifyConv != null)
                {
                    await _taskRepository.AddConversationTurnAsync(
                        reverifyConv.Id,
                        StageTurnRole.Tool,
                        content: $"Execute {stage.DisplayName}",
                        toolName: stage.StageId,
                        toolArguments: stage.DisplayName,
                        cancellationToken: cancellationToken);
                }

                pipelineContext.DataBag.Remove(PipelineDataBagKeys.StageOutput(stage.StageId));
                pipelineContext.DataBag.Remove(PipelineDataBagKeys.StageCommand(stage.StageId));
                pipelineContext.DataBag.Remove(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId));
            }

            var reverifyResult = await stage.ExecuteAsync(pipelineContext, cancellationToken);
            var durationMs = (int)(DateTime.UtcNow - startedAt).TotalMilliseconds;

            if (reverifyConv != null)
            {
                if (isStandaloneDeterministic)
                {
                    var standaloneOut = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(stage.StageId))
                        ?? (reverifyResult.IsSuccess ? "Completed successfully." : reverifyResult.ErrorMessage ?? "Deterministic step failed.");
                    var standaloneMetadataJson = pipelineContext.DataBag.Get<string>(PipelineDataBagKeys.StageToolResultMetadata(stage.StageId));

                    await _taskRepository.AddConversationTurnAsync(
                        reverifyConv.Id,
                        StageTurnRole.ToolResult,
                        content: standaloneOut,
                        toolName: stage.StageId,
                        toolResult: standaloneOut,
                        durationMs: durationMs,
                        isError: !reverifyResult.IsSuccess,
                        metadataJson: standaloneMetadataJson,
                        cancellationToken: cancellationToken);
                }

                var summary = reverifyResult.IsSuccess
                    ? $"Deterministic gate '{stage.DisplayName}' re-verification passed after base branch sync."
                    : $"Deterministic gate '{stage.DisplayName}' re-verification failed after base branch sync: {reverifyResult.ErrorMessage}";

                await _taskRepository.AddConversationTurnAsync(
                    reverifyConv.Id,
                    StageTurnRole.Assistant,
                    content: summary,
                    cancellationToken: cancellationToken);

                await _taskRepository.CompleteConversationAsync(
                    reverifyConv.Id,
                    reverifyResult.IsSuccess ? StageExecutionStatus.Completed : StageExecutionStatus.Failed,
                    summary: summary,
                    cancellationToken: cancellationToken);
            }

            return reverifyResult;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (reverifyConv != null)
            {
                if (isStandaloneDeterministic)
                {
                    var durationMs = (int)(DateTime.UtcNow - startedAt).TotalMilliseconds;
                    try
                    {
                        await _taskRepository.AddConversationTurnAsync(
                            reverifyConv.Id,
                            StageTurnRole.ToolResult,
                            content: ex.Message,
                            toolName: stage.StageId,
                            toolArguments: stage.DisplayName,
                            toolResult: ex.Message,
                            durationMs: durationMs,
                            isError: true,
                            cancellationToken: CancellationToken.None);
                    }
                    catch (Exception logEx)
                    {
                        _logger.LogWarning(logEx, "Failed recording error ToolResult turn for Gate 2 re-verification conversation #{ConvId}, task #{TaskId}.", reverifyConv.Id, task.Id);
                    }
                }

                try
                {
                    await _taskRepository.CompleteConversationAsync(
                        reverifyConv.Id,
                        StageExecutionStatus.Failed,
                        summary: $"Deterministic gate '{stage.DisplayName}' re-verification failed: {ex.Message}",
                        cancellationToken: CancellationToken.None);
                }
                catch (Exception completeEx)
                {
                    _logger.LogWarning(completeEx, "Failed closing Gate 2 re-verification conversation #{ConvId} for task #{TaskId}.", reverifyConv.Id, task.Id);
                }
            }

            throw;
        }
        finally
        {
            pipelineContext.CurrentConversation = null;
        }
    }

    private async Task PopulateEpicVerificationContextAsync(
        ForgeTask epic,
        Workspace workspace,
        PipelineDataBag dataBag,
        CancellationToken cancellationToken)
    {
        var ledger = await EpicVerificationContextBuilder.BuildChildLedgerAsync(
            epic,
            workspace,
            _taskRepository,
            _workspacePreparer.GetCommitDiffSafeAsync,
            _logger,
            cancellationToken);

        EpicVerificationContextBuilder.PopulateDataBag(dataBag, ledger);
    }

    private async Task<ForgeTask?> HandleVerifyOnBaseBranchTerminalCompletionAsync(
        ForgeTask task,
        Workspace workspace,
        IWorkflowPipeline pipeline,
        PipelineContext pipelineContext,
        IWorkflowStage stage,
        string? modelId,
        IReadOnlyList<int> createdProposalIds,
        CancellationToken cancellationToken)
    {
        var bag = pipelineContext.DataBag;
        var reportBody = bag.Get<string>(PipelineDataBagKeys.StageSummary(stage.StageId))
            ?? bag.Get<string>(PipelineDataBagKeys.EpicBaselineSummary)
            ?? "Epic business-goal verification completed.";

        var roundRecord = EpicVerificationContextBuilder.BuildRoundRecord(
            bag,
            stage.StageId,
            modelId,
            reportBody,
            createdProposalIds);

        var rounds = bag.Get<List<EpicVerificationRoundRecord>>(PipelineDataBagKeys.EpicVerificationRounds)
            ?? new List<EpicVerificationRoundRecord>();
        rounds.Add(roundRecord);
        bag.Set(PipelineDataBagKeys.EpicVerificationRounds, rounds);

        await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, "epic-verification-completed", cancellationToken);
        await _workspacePreparer.RemoveWorktreeSafeAsync(workspace, task.Id, "epic-verification-completed", CancellationToken.None);

        if (roundRecord.Verdict == EpicVerificationVerdict.GapsFound)
        {
            var initialStageId = pipeline.InitialStage?.StageId
                ?? throw new WorkflowValidationException($"Workflow does not define an initial stage for Epic #{task.Id}.");

            var proposedIdsSummary = string.Join(", ", roundRecord.ProposedTaskIds.Select(id => $"#{id}"));
            var nextRound = roundRecord.RoundIndex + 1;
            var gapsReason =
                $"Epic verification round #{roundRecord.RoundIndex} found gaps ({proposedIdsSummary}). Verdict: GapsFound. Re-gated in Open for round #{nextRound}.";

            bag.Set(PipelineDataBagKeys.EpicVerificationRound, nextRound);
            ClearTransientVerificationRoundKeys(bag, stage.StageId);
            pipelineContext.RetryCount = 0;
            pipelineContext.StageRetries.Clear();

            task.Status = TaskOverallStatus.Open;
            task.CurrentStageId = initialStageId;
            task.HasExecutionRun = false;
            task.MaxExecutedStageOrder = 0;
            task.LastHangfireJobId = null;
            task.IsWaitingForHuman = false;
            task.InterruptedStageId = null;
            task.InterruptedAgentProfileId = null;
            task.PipelineDataJson = bag.ToJson();

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: AuditActors.TaskOrchestrator,
                reason: gapsReason,
                cancellationToken: cancellationToken);
            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Open, cancellationToken);
            await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
            await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                StageId = stage.StageId,
                Level = LogLevel.Information,
                Source = AuditActors.TaskOrchestrator,
                Message = gapsReason,
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            return null;
        }

        var passedReason =
            $"Epic verification round #{roundRecord.RoundIndex} passed (0 follow-up proposals; build={(roundRecord.BuildSucceeded ? "succeeded" : "failed")}, tests={roundRecord.TestsPassed}/{roundRecord.TestsTotal}).";

        if (task.MergeMode == MergeMode.Automatic)
        {
            var stageRunConversations = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken)
                ?? Array.Empty<Conversation>();
            foreach (var conversation in stageRunConversations.Where(c =>
                c.ConversationType == ConversationType.StageRun
                && c.Status is StageExecutionStatus.Running or StageExecutionStatus.WaitingForHuman or StageExecutionStatus.Interrupted or StageExecutionStatus.Pending))
            {
                await _taskRepository.CompleteConversationAsync(
                    conversation.Id,
                    StageExecutionStatus.Completed,
                    summary: passedReason,
                    cancellationToken: cancellationToken);
            }

            task.LastHangfireJobId = null;
            TaskTerminalStateHelper.ApplyTerminalState(task, TaskOverallStatus.Closed, clearCurrentStageId: true);
            pipelineContext.SyncDataBagToTask();

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: AuditActors.TaskOrchestrator,
                reason: $"{passedReason} Auto-closed without Git merge (MergeMode.Automatic).",
                cancellationToken: cancellationToken);
            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Closed, cancellationToken);
            await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
            await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
            await _workspacePreparer.ArchiveTaskMarkdownSafeAsync(workspace, task, cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                StageId = stage.StageId,
                Level = LogLevel.Information,
                Source = AuditActors.TaskOrchestrator,
                Message = $"{passedReason} Auto-closed without Git merge.",
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            return task;
        }

        task.Status = TaskOverallStatus.Ready;
        task.LastHangfireJobId = null;
        pipelineContext.SyncDataBagToTask();

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: AuditActors.TaskOrchestrator,
            reason: $"{passedReason} Awaiting maintainer sign-off in Ready.",
            cancellationToken: cancellationToken);
        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Ready, cancellationToken);
        await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            StageId = stage.StageId,
            Level = LogLevel.Information,
            Source = AuditActors.TaskOrchestrator,
            Message = $"{passedReason} Awaiting maintainer approval to close Epic #{task.Id}.",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        return null;
    }

    private static void ClearTransientVerificationRoundKeys(PipelineDataBag bag, string terminalStageId)
    {
        bag.Remove(PipelineDataBagKeys.StageSummary(terminalStageId));
        bag.Remove(PipelineDataBagKeys.StageCommand(terminalStageId));
        bag.Remove(PipelineDataBagKeys.StageCommands(terminalStageId));
        bag.Remove(PipelineDataBagKeys.StageOutput(terminalStageId));
        bag.Remove(PipelineDataBagKeys.StageToolResultMetadata(terminalStageId));
        bag.Remove(PipelineDataBagKeys.StageSummary(StandardStageIds.EpicIntegratedBaseline));
        bag.Remove(PipelineDataBagKeys.StageSummary(StandardStageIds.EpicGoalAudit));
        bag.Remove(PipelineDataBagKeys.StageCommand(StandardStageIds.EpicIntegratedBaseline));
        bag.Remove(PipelineDataBagKeys.StageCommands(StandardStageIds.EpicIntegratedBaseline));
        bag.Remove(PipelineDataBagKeys.StageOutput(StandardStageIds.EpicIntegratedBaseline));
        bag.Remove(PipelineDataBagKeys.StageToolResultMetadata(StandardStageIds.EpicIntegratedBaseline));
        bag.Remove(PipelineDataBagKeys.StageCommand(StandardStageIds.EpicGoalAudit));
        bag.Remove(PipelineDataBagKeys.StageCommands(StandardStageIds.EpicGoalAudit));
        bag.Remove(PipelineDataBagKeys.StageOutput(StandardStageIds.EpicGoalAudit));
        bag.Remove(PipelineDataBagKeys.StageToolResultMetadata(StandardStageIds.EpicGoalAudit));
        bag.Remove(PipelineDataBagKeys.CompilerErrors);
        bag.Remove(PipelineDataBagKeys.FailedTests);
        bag.Remove(PipelineDataBagKeys.FailedTestsTruncated);
        bag.Remove(PipelineDataBagKeys.TestsCurrentTotal);
        bag.Remove(PipelineDataBagKeys.TestsCurrentPassed);
        bag.Remove(PipelineDataBagKeys.TestsCurrentFailed);
        bag.Remove(PipelineDataBagKeys.TestsCurrentDurationMs);
        bag.Remove(PipelineDataBagKeys.TestsTotal);
        bag.Remove(PipelineDataBagKeys.TestsPassed);
        bag.Remove(PipelineDataBagKeys.TestsFailed);
        bag.Remove(PipelineDataBagKeys.TestsDurationMs);
        bag.Remove(PipelineDataBagKeys.BuildFailureReason);
        bag.Remove(PipelineDataBagKeys.TestFailureReason);
        bag.Remove(PipelineDataBagKeys.RetryCount);
        bag.Remove(PipelineDataBagKeys.StageRetries);
        bag.Remove(PipelineDataBagKeys.LoopBackId);
        bag.Remove(PipelineDataBagKeys.LastHumanAnswer);
        bag.Remove(PipelineDataBagKeys.LastHumanAnswerJson);
        bag.Remove(PipelineDataBagKeys.ReviewerFeedback);
        bag.Remove(PipelineDataBagKeys.EpicBaselineSummary);
        bag.Remove(PipelineDataBagKeys.EpicBaselineBuildSucceeded);
        bag.Remove(PipelineDataBagKeys.EpicChildLedger);
        bag.Remove(PipelineDataBagKeys.EpicVerificationContext);
        bag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
        bag.Remove(PipelineDataBagKeys.SerializedMemory);
        bag.Remove(PipelineDataBagKeys.RecoveredSerializedMemory);
    }

    private async Task<IReadOnlyList<int>> PersistPendingProposalsAsync(
        IReadOnlyList<TaskProposal> pendingProposals,
        Workspace workspace,
        ForgeTask parentStageTask,
        IWorkflowStage stage,
        bool isVerifyOnBaseBranch,
        CancellationToken cancellationToken)
    {
        var createdIds = new List<int>(pendingProposals.Count);
        var prepared = new List<(
            int OriginalIndex,
            TaskProposal Proposal,
            TaskKind Kind,
            int? WorkflowId,
            IReadOnlyList<int> AttachmentIds)>(pendingProposals.Count);

        for (var i = 0; i < pendingProposals.Count; i++)
        {
            var p = pendingProposals[i];
            var kind = TaskHierarchyValidator.ParseKind(p.Kind) ?? TaskKind.Task;

            // Default follow-up tasks proposed during an Epic's VerifyOnBaseBranch run to the Epic as parent.
            if (isVerifyOnBaseBranch &&
                kind != TaskKind.Epic &&
                !p.ParentTaskId.HasValue &&
                string.IsNullOrWhiteSpace(p.ParentRef))
            {
                p = p with { ParentTaskId = parentStageTask.Id };
            }

            if (kind == TaskKind.Epic && (p.ParentTaskId.HasValue || !string.IsNullOrWhiteSpace(p.ParentRef)))
            {
                throw new TaskHierarchyValidationException(
                    $"Proposed Epic '{p.Title}' cannot declare a parent task. Only 1-level Epic hierarchies are supported.");
            }

            int? resolvedWorkflowId = null;
            var requestedWorkflow = !string.IsNullOrWhiteSpace(p.Workflow)
                ? p.Workflow
                : (isVerifyOnBaseBranch && kind != TaskKind.Epic ? StandardWorkflowDefinitions.Standard3AgentCode : null);

            if (!string.IsNullOrWhiteSpace(requestedWorkflow))
            {
                resolvedWorkflowId = await _lifecycleMutationCoordinator.ResolveWorkflowIdByCodeAsync(
                    requestedWorkflow,
                    workspace.Id,
                    cancellationToken);
            }

            // Validate workflow existence and TaskKind <-> WorkflowExecutionMode compatibility fail-fast.
            var probeTask = new ForgeTask
            {
                WorkspaceId = workspace.Id,
                Kind = kind,
                WorkflowId = resolvedWorkflowId
            };
            var probePipeline = await _mergeAndCascadeCoordinator.GetPipelineAsync(probeTask, cancellationToken);
            if (kind == TaskKind.Epic && probePipeline.ExecutionMode != WorkflowExecutionMode.VerifyOnBaseBranch)
            {
                throw new TaskHierarchyValidationException(
                    $"Proposed Epic '{p.Title}' requires a workflow with ExecutionMode '{WorkflowExecutionMode.VerifyOnBaseBranch}', but resolved workflow uses '{probePipeline.ExecutionMode}'.");
            }
            if (kind != TaskKind.Epic && probePipeline.ExecutionMode == WorkflowExecutionMode.VerifyOnBaseBranch)
            {
                throw new TaskHierarchyValidationException(
                    $"Proposed task '{p.Title}' (kind '{kind}') cannot use a '{WorkflowExecutionMode.VerifyOnBaseBranch}' workflow.");
            }
            resolvedWorkflowId = probeTask.WorkflowId;

            var resolvedAttachmentIds = await ResolveExistingWorkspaceAttachmentIdsAsync(
                workspace.Id,
                p.AttachmentIds,
                p.Description,
                cancellationToken);

            prepared.Add((i, p, kind, resolvedWorkflowId, resolvedAttachmentIds));
        }

        // Load existing workspace tasks for parent or dependency resolution when needed.
        var needsWorkspaceLookup = prepared.Any(x =>
            x.Proposal.ParentTaskId.HasValue ||
            !string.IsNullOrWhiteSpace(x.Proposal.ParentRef) ||
            x.Proposal.DependsOnTitles is { Count: > 0 } ||
            x.Proposal.DependsOnIds is { Count: > 0 });
        IReadOnlyList<ForgeTask> existingTasks = needsWorkspaceLookup
            ? await _taskRepository.GetByWorkspaceIdAsync(workspace.Id, cancellationToken) ?? Array.Empty<ForgeTask>()
            : Array.Empty<ForgeTask>();

        var createdById = new Dictionary<int, ForgeTask>();
        var createdByOriginalIndex = new Dictionary<int, ForgeTask>();
        var createdBySlug = new Dictionary<string, ForgeTask>(StringComparer.OrdinalIgnoreCase);
        var createdByTitle = new Dictionary<string, ForgeTask>(StringComparer.OrdinalIgnoreCase);
        var existingById = existingTasks.ToDictionary(t => t.Id);

        // Pre-validate EVERY parent reference against existing workspace tasks and pending batch entries
        // BEFORE inserting any task so invalid child references produce zero partial writes.
        foreach (var entry in prepared)
        {
            var p = entry.Proposal;
            if (!p.ParentTaskId.HasValue && string.IsNullOrWhiteSpace(p.ParentRef))
            {
                continue;
            }

            if (p.ParentTaskId.HasValue && !string.IsNullOrWhiteSpace(p.ParentRef))
            {
                if (TaskHierarchyValidator.TryParseNumericTaskId(p.ParentRef, out var refId) && refId == p.ParentTaskId.Value)
                {
                    // Consistent duplicate specification — validate below via ParentTaskId.
                }
                else
                {
                    throw new TaskHierarchyValidationException(
                        $"Proposed task '{p.Title}' specifies conflicting parentTaskId ({p.ParentTaskId.Value}) and parentRef ('{p.ParentRef.Trim()}').",
                        parentTaskId: p.ParentTaskId.Value);
                }
            }

            if (p.ParentTaskId.HasValue)
            {
                existingById.TryGetValue(p.ParentTaskId.Value, out var existingByIdParent);
                TaskHierarchyValidator.ValidateParentAssignment(
                    taskId: null,
                    workspace.Id,
                    entry.Kind,
                    p.ParentTaskId.Value,
                    existingByIdParent);
                continue;
            }

            var rawRef = p.ParentRef!.Trim();
            if (TaskHierarchyValidator.TryParseNumericTaskId(rawRef, out var numericId))
            {
                existingById.TryGetValue(numericId, out var existingByNumParent);
                TaskHierarchyValidator.ValidateParentAssignment(
                    taskId: null,
                    workspace.Id,
                    entry.Kind,
                    numericId,
                    existingByNumParent);
                continue;
            }

            var normalizedKey = Services.TaskMarkdownSyncService.NormalizeDependencyKey(rawRef);
            var matchedBatch = prepared.FirstOrDefault(x =>
                x.OriginalIndex != entry.OriginalIndex &&
                (string.Equals(x.Proposal.Title?.Trim(), rawRef, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrEmpty(normalizedKey) && string.Equals(Services.TaskMarkdownSyncService.GenerateSlug(x.Proposal.Title ?? string.Empty), normalizedKey, StringComparison.OrdinalIgnoreCase))));
            if (matchedBatch.Proposal != null)
            {
                if (matchedBatch.Kind != TaskKind.Epic)
                {
                    throw new TaskHierarchyValidationException(
                        $"Parent reference '{rawRef}' for proposed task '{p.Title}' targets proposed task '{matchedBatch.Proposal.Title}', which has kind '{matchedBatch.Kind}'. Only tasks with kind 'Epic' may be parents.");
                }
                continue;
            }

            var matchedExisting = existingTasks.FirstOrDefault(t =>
                string.Equals(t.Title?.Trim(), rawRef, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(normalizedKey) && string.Equals(Services.TaskMarkdownSyncService.GenerateSlug(t.Title ?? string.Empty), normalizedKey, StringComparison.OrdinalIgnoreCase)));
            if (matchedExisting == null)
            {
                throw new TaskHierarchyValidationException(
                    $"Parent reference '{rawRef}' for proposed task '{p.Title}' does not match any task in the proposal batch or workspace #{workspace.Id}.");
            }

            TaskHierarchyValidator.ValidateParentAssignment(
                taskId: null,
                workspace.Id,
                entry.Kind,
                matchedExisting.Id,
                matchedExisting);
        }

        ForgeTask? ResolveParentTask(TaskProposal p)
        {
            if (p.ParentTaskId.HasValue)
            {
                if (createdById.TryGetValue(p.ParentTaskId.Value, out var batchParent))
                {
                    return batchParent;
                }
                if (existingById.TryGetValue(p.ParentTaskId.Value, out var existingParent))
                {
                    return existingParent;
                }
                throw new TaskHierarchyValidationException(
                    $"Parent task #{p.ParentTaskId.Value} for proposed task '{p.Title}' does not exist in workspace #{workspace.Id}.",
                    parentTaskId: p.ParentTaskId.Value);
            }

            if (string.IsNullOrWhiteSpace(p.ParentRef))
            {
                return null;
            }

            var rawRef = p.ParentRef.Trim();
            if (TaskHierarchyValidator.TryParseNumericTaskId(rawRef, out var numericId))
            {
                if (createdById.TryGetValue(numericId, out var numBatchParent))
                {
                    return numBatchParent;
                }
                if (existingById.TryGetValue(numericId, out var numExistingParent))
                {
                    return numExistingParent;
                }
                throw new TaskHierarchyValidationException(
                    $"Parent reference '{rawRef}' for proposed task '{p.Title}' does not match any task in workspace #{workspace.Id}.",
                    parentTaskId: numericId);
            }

            var normalizedKey = Services.TaskMarkdownSyncService.NormalizeDependencyKey(rawRef);
            if (createdByTitle.TryGetValue(rawRef, out var batchByTitle))
            {
                return batchByTitle;
            }
            if (!string.IsNullOrEmpty(normalizedKey) && createdBySlug.TryGetValue(normalizedKey, out var batchBySlug))
            {
                return batchBySlug;
            }

            var existingMatch = existingTasks.FirstOrDefault(t =>
                string.Equals(t.Title?.Trim(), rawRef, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(normalizedKey) && string.Equals(Services.TaskMarkdownSyncService.GenerateSlug(t.Title ?? string.Empty), normalizedKey, StringComparison.OrdinalIgnoreCase)));

            if (existingMatch != null)
            {
                return existingMatch;
            }

            throw new TaskHierarchyValidationException(
                $"Parent reference '{rawRef}' for proposed task '{p.Title}' does not match any task in the proposal batch or workspace #{workspace.Id}.");
        }

        // Pre-validate full in-memory dependency graph (existing tasks, intra-batch titles/slugs,
        // resolved parent-Epic deadlock prevention, self-dependencies, and cycles) BEFORE inserting any task.
        ValidateProposalDependencyGraph(prepared, existingTasks, existingById, isVerifyOnBaseBranch, parentStageTask, workspace.Id);

        // 2-pass creation: Epics first so intra-batch children can resolve their parent database IDs.
        var ordered = prepared
            .OrderBy(x => x.Kind == TaskKind.Epic ? 0 : 1)
            .ThenBy(x => x.OriginalIndex)
            .ToList();

        foreach (var entry in ordered)
        {
            var p = entry.Proposal;
            var parentTask = ResolveParentTask(p);
            int? resolvedParentId = parentTask?.Id;

            TaskHierarchyValidator.ValidateParentAssignment(
                taskId: null,
                workspaceId: workspace.Id,
                kind: entry.Kind,
                parentTaskId: resolvedParentId,
                parentTask: parentTask);

            var suggestedTask = new ForgeTask
            {
                WorkspaceId = workspace.Id,
                Title = p.Title,
                Description = p.Description,
                Status = TaskOverallStatus.Suggested,
                Kind = entry.Kind,
                ParentTaskId = resolvedParentId,
                Origin = isVerifyOnBaseBranch ? TaskOrigin.Ideation : TaskOrigin.Manual,
                MergeMode = MergeMode.ManualReviewRequired,
                Difficulty = Services.TaskMarkdownSyncService.ParseDifficultyOrDefault(p.Difficulty),
                BaseBranch = workspace.DefaultBaseBranch ?? WorkflowDefaults.DefaultBaseBranch,
                Priority = p.Priority > 0 ? p.Priority : TaskPriority.Normal,
                WorkflowId = entry.WorkflowId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            await _taskRepository.CreateWithBaselineAsync(
                suggestedTask,
                dependsOn: null,
                createdBy: AuditActors.GetActorForStage(stage.StageId),
                reason: $"Proposed by stage '{stage.StageId}' during execution of task #{parentStageTask.Id}",
                cancellationToken: cancellationToken);
            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(suggestedTask.Id, suggestedTask.Status, cancellationToken);

            createdIds.Add(suggestedTask.Id);
            createdById[suggestedTask.Id] = suggestedTask;
            createdByOriginalIndex[entry.OriginalIndex] = suggestedTask;
            if (!string.IsNullOrWhiteSpace(suggestedTask.Title))
            {
                createdByTitle.TryAdd(suggestedTask.Title.Trim(), suggestedTask);
                createdBySlug.TryAdd(Services.TaskMarkdownSyncService.GenerateSlug(suggestedTask.Title), suggestedTask);
            }

            if (entry.AttachmentIds.Count > 0)
            {
                await AttachmentCitationParser.SetExistingTaskAttachmentLinksAsync(
                    _attachmentRepository,
                    workspace.Id,
                    suggestedTask.Id,
                    entry.AttachmentIds,
                    _logger,
                    cancellationToken);
            }

            _logger.LogInformation("Triage/Discovery created suggested {Kind} #{NewTaskId}: {Title}", suggestedTask.Kind, suggestedTask.Id, suggestedTask.Title);
        }

        // Pass 2: resolve dependencies AFTER all batch tasks have database IDs so forward intra-batch references work.
        foreach (var entry in ordered)
        {
            var p = entry.Proposal;
            if (p.DependsOnIds is not { Count: > 0 } && p.DependsOnTitles is not { Count: > 0 })
            {
                continue;
            }

            if (!createdByOriginalIndex.TryGetValue(entry.OriginalIndex, out var createdTask))
            {
                continue;
            }

            var resolvedDependsOn = ResolveProposalDependencies(p, existingTasks, createdById.Values);
            if (resolvedDependsOn is not { Count: > 0 })
            {
                continue;
            }

            if (resolvedDependsOn.Contains(createdTask.Id))
            {
                throw new CircularDependencyException(
                    $"Proposed task '{createdTask.Title}' (#{createdTask.Id}) cannot depend on itself.");
            }

            if (createdTask.ParentTaskId.HasValue && resolvedDependsOn.Contains(createdTask.ParentTaskId.Value))
            {
                throw new CircularDependencyException(
                    $"Proposed child task '{createdTask.Title}' (#{createdTask.Id}) cannot depend on its own parent Epic #{createdTask.ParentTaskId.Value}.");
            }

            if (isVerifyOnBaseBranch && createdTask.Kind != TaskKind.Epic && resolvedDependsOn.Contains(parentStageTask.Id))
            {
                throw new CircularDependencyException(
                    $"Proposed child task '{createdTask.Title}' (#{createdTask.Id}) cannot depend on its own parent Epic #{parentStageTask.Id}.");
            }

            await _taskRepository.UpdateAsync(createdTask, dependsOn: resolvedDependsOn, cancellationToken: cancellationToken);
            await _mergeAndCascadeCoordinator.SetTaskDependenciesAsync(workspace.Id, createdTask.Id, resolvedDependsOn, cancellationToken);
        }

        foreach (var createdTask in createdById.Values)
        {
            await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, createdTask, cancellationToken);
        }

        return createdIds;
    }

    private static void ValidateProposalDependencyGraph(
        IReadOnlyList<(int OriginalIndex, TaskProposal Proposal, TaskKind Kind, int? WorkflowId, IReadOnlyList<int> AttachmentIds)> prepared,
        IReadOnlyList<ForgeTask> existingTasks,
        IReadOnlyDictionary<int, ForgeTask> existingById,
        bool isVerifyOnBaseBranch,
        ForgeTask parentStageTask,
        int workspaceId)
    {
        // Map each proposed item to a synthetic negative node id (-1 - OriginalIndex) so we can run unified cycle detection.
        int BatchNodeId(int originalIndex) => -(originalIndex + 1);

        var batchByTitle = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var batchBySlug = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in prepared)
        {
            var title = entry.Proposal.Title?.Trim();
            if (!string.IsNullOrEmpty(title))
            {
                batchByTitle.TryAdd(title, BatchNodeId(entry.OriginalIndex));
                var slug = Services.TaskMarkdownSyncService.GenerateSlug(title);
                if (!string.IsNullOrEmpty(slug))
                {
                    batchBySlug.TryAdd(slug, BatchNodeId(entry.OriginalIndex));
                }
            }
        }

        int? ResolveParentNodeId(TaskProposal p)
        {
            if (p.ParentTaskId.HasValue)
            {
                return p.ParentTaskId.Value;
            }
            if (string.IsNullOrWhiteSpace(p.ParentRef))
            {
                return null;
            }

            var rawRef = p.ParentRef.Trim();
            if (TaskHierarchyValidator.TryParseNumericTaskId(rawRef, out var numParentId))
            {
                return numParentId;
            }
            if (batchByTitle.TryGetValue(rawRef, out var batchParent))
            {
                return batchParent;
            }
            var slug = Services.TaskMarkdownSyncService.NormalizeDependencyKey(rawRef);
            if (!string.IsNullOrEmpty(slug) && batchBySlug.TryGetValue(slug, out var batchParentBySlug))
            {
                return batchParentBySlug;
            }

            var existingParent = existingTasks.FirstOrDefault(t =>
                string.Equals(t.Title?.Trim(), rawRef, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(slug) && string.Equals(Services.TaskMarkdownSyncService.GenerateSlug(t.Title ?? string.Empty), slug, StringComparison.OrdinalIgnoreCase)));
            return existingParent?.Id;
        }

        var adjacency = new Dictionary<int, List<int>>();
        foreach (var existing in existingTasks)
        {
            if (existing.Dependencies is { Count: > 0 })
            {
                adjacency[existing.Id] = existing.Dependencies.Select(d => d.DependsOnTaskId).ToList();
            }
        }

        foreach (var entry in prepared)
        {
            var p = entry.Proposal;
            var nodeId = BatchNodeId(entry.OriginalIndex);
            var resolvedParentNodeId = ResolveParentNodeId(p);
            var deps = new List<int>();

            if (p.DependsOnIds is { Count: > 0 })
            {
                foreach (var depId in p.DependsOnIds)
                {
                    if (depId <= 0 || !existingById.TryGetValue(depId, out var depTask) || depTask.WorkspaceId != workspaceId)
                    {
                        throw new TaskNotFoundException(
                            depId,
                            $"Dependency task #{depId} for proposed task '{p.Title}' was not found in workspace #{workspaceId}.");
                    }
                    deps.Add(depId);
                }
            }

            if (p.DependsOnTitles is { Count: > 0 })
            {
                var candidates = existingTasks
                    .Where(t => t.Status is not (TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected or TaskOverallStatus.Triage))
                    .ToList();

                foreach (var rawDep in p.DependsOnTitles)
                {
                    if (string.IsNullOrWhiteSpace(rawDep))
                    {
                        continue;
                    }

                    var trimmed = rawDep.Trim();
                    if (TaskHierarchyValidator.TryParseNumericTaskId(trimmed, out var numericDepId))
                    {
                        if (!existingById.TryGetValue(numericDepId, out var depTask) || depTask.WorkspaceId != workspaceId)
                        {
                            throw new TaskNotFoundException(
                                numericDepId,
                                $"Dependency task #{numericDepId} for proposed task '{p.Title}' was not found in workspace #{workspaceId}.");
                        }
                        deps.Add(numericDepId);
                        continue;
                    }

                    if (batchByTitle.TryGetValue(trimmed, out var batchTarget))
                    {
                        deps.Add(batchTarget);
                        continue;
                    }

                    var slug = Services.TaskMarkdownSyncService.NormalizeDependencyKey(trimmed);
                    if (!string.IsNullOrEmpty(slug) && batchBySlug.TryGetValue(slug, out var batchSlugTarget))
                    {
                        deps.Add(batchSlugTarget);
                        continue;
                    }

                    var existingMatch = candidates.FirstOrDefault(t =>
                        string.Equals(t.Title?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(slug) && string.Equals(Services.TaskMarkdownSyncService.GenerateSlug(t.Title ?? string.Empty), slug, StringComparison.OrdinalIgnoreCase)));
                    if (existingMatch != null)
                    {
                        deps.Add(existingMatch.Id);
                    }
                }
            }

            foreach (var dep in deps)
            {
                if (dep == nodeId)
                {
                    throw new CircularDependencyException(
                        $"Proposed task '{p.Title}' cannot depend on itself.");
                }

                if (resolvedParentNodeId.HasValue && dep == resolvedParentNodeId.Value)
                {
                    throw new CircularDependencyException(
                        $"Proposed child task '{p.Title}' cannot depend on its own parent Epic.");
                }

                if (isVerifyOnBaseBranch && entry.Kind != TaskKind.Epic && dep == parentStageTask.Id)
                {
                    throw new CircularDependencyException(
                        $"Proposed child task '{p.Title}' cannot depend on its own parent Epic #{parentStageTask.Id}.");
                }
            }

            if (deps.Count > 0)
            {
                adjacency[nodeId] = deps.Distinct().ToList();
            }
        }

        // Standard 3-color DFS cycle detection across proposed nodes + existing workspace dependencies.
        var color = new Dictionary<int, int>(); // 0 = unvisited, 1 = visiting, 2 = visited

        void Dfs(int current)
        {
            color[current] = 1;
            if (adjacency.TryGetValue(current, out var neighbors))
            {
                foreach (var next in neighbors)
                {
                    var state = color.GetValueOrDefault(next, 0);
                    if (state == 1)
                    {
                        throw new CircularDependencyException(
                            "Proposed task batch introduces a circular dependency.");
                    }
                    if (state == 0)
                    {
                        Dfs(next);
                    }
                }
            }
            color[current] = 2;
        }

        foreach (var entry in prepared)
        {
            var nodeId = BatchNodeId(entry.OriginalIndex);
            if (color.GetValueOrDefault(nodeId, 0) == 0)
            {
                Dfs(nodeId);
            }
        }
    }

    private static IReadOnlyList<int>? ResolveProposalDependencies(
        TaskProposal proposal,
        IReadOnlyList<ForgeTask> existingTasks,
        IEnumerable<ForgeTask> createdBatchTasks)
    {
        var deps = new List<int>();
        if (proposal.DependsOnIds is { Count: > 0 })
        {
            deps.AddRange(proposal.DependsOnIds.Where(id => id > 0));
        }

        if (proposal.DependsOnTitles is { Count: > 0 })
        {
            var candidates = createdBatchTasks
                .Concat(existingTasks.Where(t => t.Status is not (TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected or TaskOverallStatus.Triage)))
                .ToList();

            foreach (var rawTitle in proposal.DependsOnTitles)
            {
                if (string.IsNullOrWhiteSpace(rawTitle))
                {
                    continue;
                }

                var trimmed = rawTitle.Trim();
                if (TaskHierarchyValidator.TryParseNumericTaskId(trimmed, out var parsedId) && parsedId > 0)
                {
                    deps.Add(parsedId);
                    continue;
                }

                var exact = candidates.FirstOrDefault(t => string.Equals(t.Title?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
                if (exact != null)
                {
                    deps.Add(exact.Id);
                    continue;
                }

                var normalizedKey = Services.TaskMarkdownSyncService.NormalizeDependencyKey(trimmed);
                var bySlug = !string.IsNullOrEmpty(normalizedKey)
                    ? candidates.FirstOrDefault(t => string.Equals(Services.TaskMarkdownSyncService.GenerateSlug(t.Title ?? string.Empty), normalizedKey, StringComparison.OrdinalIgnoreCase))
                    : null;
                if (bySlug != null)
                {
                    deps.Add(bySlug.Id);
                }
            }
        }

        return deps.Count > 0 ? deps.Distinct().OrderBy(id => id).ToList() : null;
    }
}
