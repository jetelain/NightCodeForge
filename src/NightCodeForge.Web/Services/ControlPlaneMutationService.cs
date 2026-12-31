using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Application service backing all mutating <c>/api/v1/*</c> control-plane endpoints (Step 12.68B).
/// Delegates every mutation through shared Core orchestration and remediation services with explicit actor attribution.
/// </summary>
public interface IControlPlaneMutationService
{
    Task<ControlPlaneSyncTasksResponse> SyncTasksAsync(int workspaceId, string actor, CancellationToken cancellationToken);
    Task<ControlPlanePromoteResponse> PromoteTaskAsync(int taskId, ControlPlanePromoteTaskRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlanePromoteResponse> PromoteBatchAsync(ControlPlanePromoteBatchRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneTaskMutationResponse> RejectTaskAsync(int taskId, ControlPlaneReasonRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneTaskMutationResponse> CancelTaskAsync(int taskId, ControlPlaneReasonRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneDemoteTaskResponse> DemoteTaskAsync(int taskId, ControlPlaneDemoteTaskRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneTaskMutationResponse> AnswerTaskAsync(int taskId, ControlPlaneAnswerTaskRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneTaskMutationResponse> RequestChangesAsync(int taskId, ControlPlaneRequestChangesRequest request, string actor, CancellationToken cancellationToken);
    Task<(int StatusCode, ControlPlaneApproveTaskResponse Response)> ApproveTaskAsync(int taskId, ControlPlaneApproveTaskRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneTaskMutationResponse> RetryStageAsync(int taskId, ControlPlaneRetryStageRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneTaskMutationResponse> RestartTaskAsync(int taskId, TaskRestartGitMode gitMode, ControlPlaneRestartTaskRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlanePurgeGitLocksResponse> PurgeGitLocksAsync(ControlPlanePurgeGitLocksRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneRecreateContainerResponse> RecreateContainerAsync(ControlPlaneRecreateContainerRequest request, CancellationToken cancellationToken);
    Task<ControlPlaneResetRouterAffinityResponse> ResetRouterAffinityAsync(ControlPlaneResetRouterAffinityRequest request, CancellationToken cancellationToken);
    Task<ControlPlaneOperationsResponse> PauseOperationsAsync(ControlPlaneOperationsRequest request, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneOperationsResponse> ResumeOperationsAsync(string actor, CancellationToken cancellationToken);
}

public sealed class ControlPlaneMutationService : IControlPlaneMutationService
{
    private const int MinPriority = 1;
    private const int MaxPriority = 5;

    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskRepository _taskRepository;
    private readonly ITaskDiskSyncCoordinator _taskDiskSyncCoordinator;
    private readonly ITaskOrchestrator _taskOrchestrator;
    private readonly ITaskPullRequestService _taskPullRequestService;
    private readonly IEnvironmentRemediationService _environmentRemediationService;
    private readonly IOperationsControlService _operationsControlService;
    private readonly IWorkflowPipelineProvider _pipelineProvider;
    private readonly ISecretRedactor _secretRedactor;

    public ControlPlaneMutationService(
        IWorkspaceRepository workspaceRepository,
        ITaskRepository taskRepository,
        ITaskDiskSyncCoordinator taskDiskSyncCoordinator,
        ITaskOrchestrator taskOrchestrator,
        ITaskPullRequestService taskPullRequestService,
        IEnvironmentRemediationService environmentRemediationService,
        IOperationsControlService operationsControlService,
        IWorkflowPipelineProvider pipelineProvider,
        ISecretRedactor secretRedactor)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _taskDiskSyncCoordinator = taskDiskSyncCoordinator ?? throw new ArgumentNullException(nameof(taskDiskSyncCoordinator));
        _taskOrchestrator = taskOrchestrator ?? throw new ArgumentNullException(nameof(taskOrchestrator));
        _taskPullRequestService = taskPullRequestService ?? throw new ArgumentNullException(nameof(taskPullRequestService));
        _environmentRemediationService = environmentRemediationService ?? throw new ArgumentNullException(nameof(environmentRemediationService));
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
        _pipelineProvider = pipelineProvider ?? throw new ArgumentNullException(nameof(pipelineProvider));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
    }

    public async Task<ControlPlaneSyncTasksResponse> SyncTasksAsync(int workspaceId, string actor, CancellationToken cancellationToken)
    {
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var result = await _taskDiskSyncCoordinator.SyncWorkspaceDocsTasksAsync(workspace, actor, cancellationToken);

        var created = result.Created
            .Select(item => new ControlPlaneSyncTaskItemDto(
                item.Task.Id,
                RedactNonNull(item.Task.Title),
                item.Task.Status.ToString(),
                RedactNonNull(item.MarkdownPath)))
            .ToList();

        var updated = result.Updated
            .Select(item => new ControlPlaneSyncTaskItemDto(
                item.Task.Id,
                RedactNonNull(item.Task.Title),
                item.Task.Status.ToString(),
                RedactNonNull(item.MarkdownPath)))
            .ToList();

        return new ControlPlaneSyncTasksResponse(
            WorkspaceId: workspace.Id,
            Created: created,
            Updated: updated,
            UnchangedCount: result.UnchangedCount,
            WrittenCount: result.TasksWrittenToDisk);
    }

    public async Task<ControlPlanePromoteResponse> PromoteTaskAsync(
        int taskId,
        ControlPlanePromoteTaskRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        if (task.Status != TaskOverallStatus.Suggested)
        {
            throw new InvalidOperationException(
                $"Task #{taskId} cannot be promoted from status '{task.Status}'. Expected 'Suggested'.");
        }

        var priority = ResolvePriority(request.Priority, task.Priority);
        var mergeMode = ResolveMergeMode(request.MergeMode, task.MergeMode);
        var difficulty = ResolveDifficulty(request.Difficulty);

        await _taskOrchestrator.PromoteSuggestedTaskAsync(
            taskId,
            TaskOverallStatus.Open,
            priority,
            mergeMode,
            request.BaseBranch,
            difficulty,
            actor,
            cancellationToken);

        return new ControlPlanePromoteResponse(
            DryRun: false,
            PromotedTaskIds: [taskId],
            Items:
            [
                new ControlPlanePromoteBatchItemDto(taskId, RedactNonNull(task.Title), "promoted")
            ]);
    }

    public async Task<ControlPlanePromoteResponse> PromoteBatchAsync(
        ControlPlanePromoteBatchRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var priority = ResolvePriority(request.Priority, TaskPriority.Normal);
        var mergeMode = ResolveMergeMode(request.MergeMode, MergeMode.ManualReviewRequired);
        var difficulty = ResolveDifficulty(request.Difficulty);

        List<ForgeTask> candidates;
        if (request.AllSuggested)
        {
            if (!request.WorkspaceId.HasValue || request.WorkspaceId.Value <= 0)
            {
                throw new ArgumentException("'workspaceId' is required when 'allSuggested' is true.");
            }

            _ = await _workspaceRepository.GetByIdAsync(request.WorkspaceId.Value, cancellationToken)
                ?? throw new WorkspaceNotFoundException(request.WorkspaceId.Value);

            var wsTasks = await _taskRepository.GetByWorkspaceIdAsync(request.WorkspaceId.Value, cancellationToken);
            candidates = wsTasks
                .Where(t => t.Status == TaskOverallStatus.Suggested)
                .OrderBy(t => t.Kind == TaskKind.Epic ? 1 : 0)
                .ThenBy(t => t.Id)
                .ToList();
        }
        else
        {
            var ids = request.TaskIds?.Where(id => id > 0).Distinct().ToList() ?? [];
            if (ids.Count == 0)
            {
                throw new ArgumentException("Provide 'taskIds' or set 'allSuggested' to true.");
            }

            candidates = new List<ForgeTask>(ids.Count);
            foreach (var id in ids)
            {
                var task = await _taskRepository.GetByIdAsync(id, cancellationToken)
                    ?? throw new TaskNotFoundException(id);
                candidates.Add(task);
            }
        }

        if (request.DryRun)
        {
            var items = new List<ControlPlanePromoteBatchItemDto>(candidates.Count);
            var wouldPromoteIds = new List<int>();
            foreach (var task in candidates)
            {
                if (task.Status == TaskOverallStatus.Suggested)
                {
                    wouldPromoteIds.Add(task.Id);
                    items.Add(new ControlPlanePromoteBatchItemDto(task.Id, RedactNonNull(task.Title), "would_promote"));
                }
                else
                {
                    items.Add(new ControlPlanePromoteBatchItemDto(
                        task.Id,
                        RedactNonNull(task.Title),
                        "skipped",
                        $"Current status is '{task.Status}'; only Suggested tasks can be promoted."));
                }
            }

            return new ControlPlanePromoteResponse(DryRun: true, PromotedTaskIds: wouldPromoteIds, Items: items);
        }

        var invalidTask = candidates.FirstOrDefault(t => t.Status != TaskOverallStatus.Suggested);
        if (invalidTask != null)
        {
            throw new InvalidOperationException(
                $"Task #{invalidTask.Id} cannot be promoted from status '{invalidTask.Status}'. Expected 'Suggested'.");
        }

        if (candidates.Count == 0)
        {
            return new ControlPlanePromoteResponse(DryRun: false, PromotedTaskIds: Array.Empty<int>(), Items: Array.Empty<ControlPlanePromoteBatchItemDto>());
        }

        var promotedIds = await _taskOrchestrator.PromoteSuggestedBatchAsync(
            candidates.Select(c => c.Id).ToList(),
            priority,
            mergeMode,
            request.BaseBranch,
            difficulty,
            actor,
            cancellationToken);

        var titleMap = candidates.ToDictionary(c => c.Id, c => RedactNonNull(c.Title));
        var promotedItems = promotedIds
            .Select(id => new ControlPlanePromoteBatchItemDto(id, titleMap.GetValueOrDefault(id, string.Empty), "promoted"))
            .ToList();

        return new ControlPlanePromoteResponse(DryRun: false, PromotedTaskIds: promotedIds, Items: promotedItems);
    }

    public async Task<ControlPlaneTaskMutationResponse> RejectTaskAsync(
        int taskId,
        ControlPlaneReasonRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _taskOrchestrator.RejectTaskAsync(taskId, request.Reason, actor, cancellationToken);
        return new ControlPlaneTaskMutationResponse(
            taskId,
            "reject",
            TaskOverallStatus.Rejected.ToString(),
            actor,
            $"Task #{taskId} rejected.");
    }

    public async Task<ControlPlaneTaskMutationResponse> CancelTaskAsync(
        int taskId,
        ControlPlaneReasonRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _taskOrchestrator.CancelTaskAsync(taskId, request.Reason, actor, cancellationToken);
        return new ControlPlaneTaskMutationResponse(
            taskId,
            "cancel",
            TaskOverallStatus.Cancelled.ToString(),
            actor,
            $"Task #{taskId} cancelled.");
    }

    public async Task<ControlPlaneDemoteTaskResponse> DemoteTaskAsync(
        int taskId,
        ControlPlaneDemoteTaskRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await _taskOrchestrator.ReturnToSuggestedAsync(
            taskId,
            request.Reason,
            request.ConfirmDiscardWork,
            actor,
            cancellationToken);

        return new ControlPlaneDemoteTaskResponse(
            Id: result.TaskId,
            Status: result.Status.ToString(),
            HadExecutionRun: result.HadExecutionRun,
            DiscardedWork: result.DiscardedWork,
            ClearedPullRequestNumber: result.ClearedPullRequestNumber,
            SkippedQuestionCount: result.SkippedQuestionCount,
            DependentTaskIds: result.DependentTaskIds);
    }

    public async Task<ControlPlaneTaskMutationResponse> AnswerTaskAsync(
        int taskId,
        ControlPlaneAnswerTaskRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Answers == null || request.Answers.Count == 0)
        {
            throw new ArgumentException("At least one answer entry is required.");
        }

        var answerDict = new Dictionary<int, string>();
        foreach (var entry in request.Answers)
        {
            if (entry.QuestionId <= 0)
            {
                throw new ArgumentException($"Invalid questionId '{entry.QuestionId}'. Expected a positive integer.");
            }

            if (string.IsNullOrWhiteSpace(entry.Answer))
            {
                throw new ArgumentException($"Answer for question #{entry.QuestionId} cannot be blank.");
            }

            if (!answerDict.TryAdd(entry.QuestionId, entry.Answer.Trim()))
            {
                throw new ArgumentException($"Duplicate answer provided for question #{entry.QuestionId}.");
            }
        }

        await _taskOrchestrator.SubmitAnswersAsync(taskId, answerDict, actor, cancellationToken);
        var updated = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        return new ControlPlaneTaskMutationResponse(
            taskId,
            "answer",
            updated?.Status.ToString() ?? TaskOverallStatus.Open.ToString(),
            actor,
            $"Submitted {answerDict.Count} answer(s) for task #{taskId}.");
    }

    public async Task<ControlPlaneTaskMutationResponse> RequestChangesAsync(
        int taskId,
        ControlPlaneRequestChangesRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Notes))
        {
            throw new ArgumentException("Revision 'notes' cannot be empty.");
        }

        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        if (task.Status != TaskOverallStatus.Ready)
        {
            throw new InvalidOperationException(
                $"Cannot request changes for task #{taskId} in status '{task.Status}'. Task must be 'Ready'.");
        }

        await _taskOrchestrator.RequestChangesAsync(taskId, request.Notes.Trim(), actor, cancellationToken);
        return new ControlPlaneTaskMutationResponse(
            taskId,
            "request-changes",
            TaskOverallStatus.Open.ToString(),
            actor,
            $"Requested changes for task #{taskId}.");
    }

    public async Task<(int StatusCode, ControlPlaneApproveTaskResponse Response)> ApproveTaskAsync(
        int taskId,
        ControlPlaneApproveTaskRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        if (task.Status != TaskOverallStatus.Ready)
        {
            throw new InvalidOperationException(
                $"Task #{taskId} cannot be approved from status '{task.Status}'. Task must be 'Ready'.");
        }

        var isEpicOrVerify = task.Kind == TaskKind.Epic || task.Workflow?.ExecutionMode == WorkflowExecutionMode.VerifyOnBaseBranch;
        if (!isEpicOrVerify && task.WorkflowId.HasValue)
        {
            var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
            isEpicOrVerify = pipeline.ExecutionMode == WorkflowExecutionMode.VerifyOnBaseBranch;
        }

        if (isEpicOrVerify)
        {
            var epicResult = await _taskOrchestrator.ApproveAndCloseEpicAsync(
                taskId,
                request.CommitMessage,
                actor,
                cancellationToken);

            return (StatusCodes.Status200OK, new ControlPlaneApproveTaskResponse(
                TaskId: taskId,
                Outcome: epicResult.Status.ToString(),
                TaskStatus: TaskOverallStatus.Closed.ToString(),
                Message: $"Epic #{taskId} approved and closed."));
        }

        if (task.MergeMode == MergeMode.ExternalPullRequest)
        {
            if (task.PullRequestNumber.HasValue)
            {
                try
                {
                    var closeResult = await _taskOrchestrator.CloseExternallyMergedTaskAsync(taskId, actor, cancellationToken);
                    if (closeResult.Status == CompleteTaskStatus.Completed)
                    {
                        return (StatusCodes.Status200OK, new ControlPlaneApproveTaskResponse(
                            TaskId: taskId,
                            Outcome: CompleteTaskStatus.Completed.ToString(),
                            TaskStatus: TaskOverallStatus.Closed.ToString(),
                            PullRequestNumber: task.PullRequestNumber,
                            PullRequestUrl: task.PullRequestUrl,
                            Message: $"Pull Request #{task.PullRequestNumber} was merged externally; task #{taskId} closed."));
                    }
                }
                catch (PullRequestNotMergedException)
                {
                    // PR is not yet merged on GitHub; fall through to create/synchronize PR.
                }
            }

            var pr = await _taskPullRequestService.CreateOrSyncPullRequestAsync(taskId, actor, cancellationToken);
            return (StatusCodes.Status200OK, new ControlPlaneApproveTaskResponse(
                TaskId: taskId,
                Outcome: "PullRequestSynchronized",
                TaskStatus: TaskOverallStatus.Ready.ToString(),
                PullRequestNumber: pr.Number,
                PullRequestUrl: pr.HtmlUrl,
                Message: $"Synchronized GitHub Pull Request #{pr.Number}."));
        }

        var commitMessage = string.IsNullOrWhiteSpace(request.CommitMessage)
            ? $"feat: {task.Title} (#{task.Id})"
            : request.CommitMessage.Trim();

        var mergeResult = await _taskOrchestrator.CompleteTaskAndCascadeAsync(taskId, commitMessage, actor, cancellationToken);

        if (mergeResult.Status == CompleteTaskStatus.ConflictResolutionDispatched)
        {
            return (StatusCodes.Status202Accepted, new ControlPlaneApproveTaskResponse(
                TaskId: taskId,
                Outcome: mergeResult.Status.ToString(),
                TaskStatus: TaskOverallStatus.Open.ToString(),
                ConflictFiles: mergeResult.ConflictedFiles,
                Message: RedactNonNull(mergeResult.Message ?? $"Merge conflicts detected for task #{taskId}; conflict resolution dispatched.")));
        }

        if (mergeResult.Status != CompleteTaskStatus.Completed)
        {
            throw new ControlPlaneMergeConflictException(
                taskId,
                RedactNonNull(mergeResult.Message ?? $"Merge failed for task #{taskId} with status {mergeResult.Status}."));
        }

        var refreshed = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        return (StatusCodes.Status200OK, new ControlPlaneApproveTaskResponse(
            TaskId: taskId,
            Outcome: mergeResult.Status.ToString(),
            TaskStatus: refreshed?.Status.ToString() ?? TaskOverallStatus.Closed.ToString(),
            CommitSha: refreshed?.SquashCommitSha,
            Message: $"Task #{taskId} approved and merged."));
    }

    public async Task<ControlPlaneTaskMutationResponse> RetryStageAsync(
        int taskId,
        ControlPlaneRetryStageRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _taskOrchestrator.RestartCurrentStageAsync(
            taskId,
            new StageRestartOptions(
                ChangedBy: actor,
                Reason: request.Reason,
                RecoveryHint: request.Hint,
                PurgeGitLocks: request.PurgeGitLocks,
                RecreateContainer: request.RecreateContainer,
                ReleaseSessionAffinity: request.ReleaseSessionAffinity,
                ResetRetryCounters: request.ResetRetryCounters),
            cancellationToken);

        return new ControlPlaneTaskMutationResponse(
            taskId,
            "retry-stage",
            TaskOverallStatus.Open.ToString(),
            actor,
            $"Scheduled stage retry for task #{taskId}.");
    }

    public async Task<ControlPlaneTaskMutationResponse> RestartTaskAsync(
        int taskId,
        TaskRestartGitMode gitMode,
        ControlPlaneRestartTaskRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _taskOrchestrator.RestartTaskPipelineAsync(taskId, gitMode, actor, request.Hint, cancellationToken);
        return new ControlPlaneTaskMutationResponse(
            taskId,
            gitMode == TaskRestartGitMode.HardResetToBaseBranch ? "hard-reset" : "restart",
            TaskOverallStatus.Open.ToString(),
            actor,
            $"Restarted task #{taskId} pipeline in mode '{gitMode}'.");
    }

    public async Task<ControlPlanePurgeGitLocksResponse> PurgeGitLocksAsync(
        ControlPlanePurgeGitLocksRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await _environmentRemediationService.PurgeGitLocksAsync(
            request.WorkspaceId,
            request.TaskId,
            actor,
            cancellationToken);

        return new ControlPlanePurgeGitLocksResponse(
            result.WorkspaceId,
            result.TaskId,
            result.RemovedLockPaths.Select(RedactNonNull).ToList(),
            result.InspectedPaths.Select(RedactNonNull).ToList());
    }

    public async Task<ControlPlaneRecreateContainerResponse> RecreateContainerAsync(
        ControlPlaneRecreateContainerRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var snapshot = await _environmentRemediationService.RecreateContainerAsync(
            request.WorkspaceId,
            request.TaskId,
            request.ReadOnly,
            cancellationToken);

        return new ControlPlaneRecreateContainerResponse(
            snapshot.ScopeKind.ToString(),
            snapshot.WorkspaceId,
            snapshot.TaskId,
            _secretRedactor.Redact(snapshot.ContainerName),
            _secretRedactor.Redact(snapshot.ContainerImage),
            snapshot.IsContainerRunning,
            _secretRedactor.Redact(snapshot.DriftDescription));
    }

    public async Task<ControlPlaneResetRouterAffinityResponse> ResetRouterAffinityAsync(
        ControlPlaneResetRouterAffinityRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        string sessionId;
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            sessionId = request.SessionId.Trim();
        }
        else if (request.TaskId.HasValue && request.TaskId.Value > 0 && !string.IsNullOrWhiteSpace(request.StageId))
        {
            sessionId = LlmSessionIds.ForStage(request.TaskId.Value, request.StageId.Trim());
        }
        else
        {
            throw new ArgumentException("Provide either 'sessionId' or both 'taskId' and 'stageId'.");
        }

        var released = await _environmentRemediationService.ReleaseRouterSessionAffinityAsync(sessionId, cancellationToken);
        return new ControlPlaneResetRouterAffinityResponse(sessionId, released);
    }

    public async Task<ControlPlaneOperationsResponse> PauseOperationsAsync(
        ControlPlaneOperationsRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = string.IsNullOrWhiteSpace(request.Reason)
            ? $"Paused via control-plane API by {actor}"
            : request.Reason.Trim();

        var changed = await _operationsControlService.PauseOperationsAsync(reason, cancellationToken);
        return new ControlPlaneOperationsResponse(
            IsPaused: _operationsControlService.IsPaused,
            Changed: changed,
            ReclaimStatus: _operationsControlService.ReclaimStatus.ToString(),
            Actor: actor,
            Message: changed ? "Operations paused." : "Operations were already paused.");
    }

    public async Task<ControlPlaneOperationsResponse> ResumeOperationsAsync(string actor, CancellationToken cancellationToken)
    {
        var changed = await _operationsControlService.ResumeOperationsAsync(cancellationToken);
        return new ControlPlaneOperationsResponse(
            IsPaused: _operationsControlService.IsPaused,
            Changed: changed,
            ReclaimStatus: _operationsControlService.ReclaimStatus.ToString(),
            Actor: actor,
            Message: changed ? "Operations resumed." : "Operations were already running.");
    }

    private static int ResolvePriority(int? requested, int fallback)
    {
        var value = requested ?? fallback;
        if (value < MinPriority || value > MaxPriority)
        {
            throw new ArgumentException($"Invalid priority '{value}'. Expected an integer between {MinPriority} and {MaxPriority}.");
        }

        return value;
    }

    private static MergeMode ResolveMergeMode(string? raw, MergeMode fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "manual" or "manualreviewrequired" => MergeMode.ManualReviewRequired,
            "auto" or "automatic" => MergeMode.Automatic,
            "pr" or "externalpullrequest" => MergeMode.ExternalPullRequest,
            _ => throw new ArgumentException($"Invalid mergeMode '{raw}'. Expected: manual, auto, or pr.")
        };
    }

    private static TaskDifficulty? ResolveDifficulty(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Enum.TryParse<TaskDifficulty>(raw.Trim(), ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw new ArgumentException($"Invalid difficulty '{raw}'.");
        }

        return parsed;
    }

    private string RedactNonNull(string value) =>
        string.IsNullOrEmpty(value) ? string.Empty : (_secretRedactor.Redact(value) ?? string.Empty);
}

/// <summary>
/// Thrown when a local task merge fails due to merge conflicts or gate errors (distinct from illegal state transitions).
/// </summary>
public sealed class ControlPlaneMergeConflictException : InvalidOperationException
{
    public int TaskId { get; }

    public ControlPlaneMergeConflictException(int taskId, string message) : base(message)
    {
        TaskId = taskId;
    }
}
