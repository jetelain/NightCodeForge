using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Service interface for maintainer-initiated task mutations in the Web presentation layer,
/// encapsulating temporal history snapshot capture, attribution, and disk synchronization.
/// </summary>
public interface ITaskMutationService
{
    Task UpdateTitleAsync(ForgeTask task, string newTitle, IEnumerable<int>? prerequisiteIds = null, CancellationToken cancellationToken = default);
    Task UpdateDescriptionAsync(ForgeTask task, string newDescription, IEnumerable<int>? prerequisiteIds = null, CancellationToken cancellationToken = default);
    Task UpdatePriorityAsync(ForgeTask task, int newPriority, IEnumerable<int>? prerequisiteIds = null, CancellationToken cancellationToken = default);
    Task UpdateDifficultyAsync(ForgeTask task, TaskDifficulty newDifficulty, IEnumerable<int>? prerequisiteIds = null, CancellationToken cancellationToken = default);
    Task UpdateDifficultyAsync(int taskId, TaskDifficulty newDifficulty, CancellationToken cancellationToken = default);
    Task UpdateMergeModeAsync(ForgeTask task, MergeMode newMergeMode, IEnumerable<int>? prerequisiteIds = null, CancellationToken cancellationToken = default);
    Task UpdateMergeModeAsync(int taskId, MergeMode newMergeMode, CancellationToken cancellationToken = default);
    Task UpdateWorkflowAsync(ForgeTask task, int workflowId, IEnumerable<int>? prerequisiteIds = null, CancellationToken cancellationToken = default);
    Task UpdateBaseBranchAsync(ForgeTask task, string newBaseBranch, IEnumerable<int>? prerequisiteIds = null, CancellationToken cancellationToken = default);
    Task UpdateBaseBranchAsync(int taskId, string newBaseBranch, CancellationToken cancellationToken = default);
    Task UpdateDependenciesAsync(ForgeTask task, IEnumerable<int> prerequisiteIds, CancellationToken cancellationToken = default);
    Task RejectTaskAsync(ForgeTask task, string? reason = null, CancellationToken cancellationToken = default);
    Task<ReturnToSuggestedResult> ReturnToSuggestedAsync(
        ForgeTask task,
        string? reason,
        bool confirmDiscardWork,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<int>> PromoteEpicWithChildrenAsync(
        int epicTaskId,
        int priority,
        MergeMode mergeMode,
        string baseBranch,
        TaskDifficulty? difficulty,
        IReadOnlyList<int> childTaskIdsToPromote,
        CancellationToken cancellationToken = default);
    Task<CompleteTaskResult> ApproveAndCloseEpicAsync(
        int epicTaskId,
        string? reviewComment = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Encapsulates task property mutations, audit history attribution to <see cref="AuditActors.User"/>,
/// and disk markdown synchronization to ensure clean separation of UI presentation from business logic.
/// </summary>
public class TaskMutationService : ITaskMutationService
{
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly IWorkflowRepository _workflowRepository;
    private readonly ITaskDependencyStore _dependencyStore;
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly ITaskOrchestrator _taskOrchestrator;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly IIdeationConversationCoordinator _ideationCoordinator;
    private readonly ILogger<TaskMutationService> _logger;

    public TaskMutationService(
        ITaskRepository taskRepository,
        IWorkspaceRepository workspaceRepository,
        IWorkflowRepository workflowRepository,
        ITaskDependencyStore dependencyStore,
        ITaskMarkdownSyncService markdownSyncService,
        ITaskOrchestrator taskOrchestrator,
        IOperationsTelemetryService telemetryService,
        IIdeationConversationCoordinator ideationCoordinator,
        ILogger<TaskMutationService> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _workflowRepository = workflowRepository ?? throw new ArgumentNullException(nameof(workflowRepository));
        _dependencyStore = dependencyStore ?? throw new ArgumentNullException(nameof(dependencyStore));
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _taskOrchestrator = taskOrchestrator ?? throw new ArgumentNullException(nameof(taskOrchestrator));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _ideationCoordinator = ideationCoordinator ?? throw new ArgumentNullException(nameof(ideationCoordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<int>> PromoteEpicWithChildrenAsync(
        int epicTaskId,
        int priority,
        MergeMode mergeMode,
        string baseBranch,
        TaskDifficulty? difficulty,
        IReadOnlyList<int> childTaskIdsToPromote,
        CancellationToken cancellationToken = default)
    {
        if (epicTaskId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(epicTaskId), "Epic task ID must be positive.");
        }

        var trimmedBaseBranch = baseBranch?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedBaseBranch))
        {
            throw new ArgumentException("Base branch cannot be empty.", nameof(baseBranch));
        }

        // 1. Validate Epic before mutating any state.
        var epic = await _taskRepository.GetByIdAsync(epicTaskId, cancellationToken)
            ?? throw new TaskNotFoundException(epicTaskId, $"Epic #{epicTaskId} was not found.");

        if (epic.Kind != TaskKind.Epic)
        {
            throw new TaskHierarchyValidationException(
                $"Task #{epicTaskId} has kind '{epic.Kind}' and cannot be promoted as an Epic.",
                epicTaskId);
        }

        if (epic.Status != TaskOverallStatus.Suggested)
        {
            throw new TaskCannotBeModifiedException(
                epicTaskId,
                $"Epic #{epicTaskId} must be in Suggested status to promote (current status: {epic.Status}).");
        }

        // 2. Validate every requested child task BEFORE mutating any task (all-or-nothing validation).
        var distinctChildIds = (childTaskIdsToPromote ?? Array.Empty<int>())
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        if (distinctChildIds.Count > 0)
        {
            var children = await _taskRepository.GetByIdsAsync(distinctChildIds, cancellationToken)
                ?? Array.Empty<ForgeTask>();
            var childMap = children.ToDictionary(c => c.Id);

            foreach (var childId in distinctChildIds)
            {
                if (!childMap.TryGetValue(childId, out var child))
                {
                    throw new TaskNotFoundException(childId, $"Child task #{childId} was not found.");
                }

                if (child.WorkspaceId != epic.WorkspaceId)
                {
                    throw new TaskHierarchyValidationException(
                        $"Child task #{childId} belongs to workspace #{child.WorkspaceId}, not Epic #{epicTaskId}'s workspace #{epic.WorkspaceId}.",
                        childId,
                        epicTaskId);
                }

                if (child.ParentTaskId != epicTaskId)
                {
                    throw new TaskHierarchyValidationException(
                        $"Task #{childId} does not belong to Epic #{epicTaskId}.",
                        childId,
                        epicTaskId);
                }

                if (child.Status != TaskOverallStatus.Suggested)
                {
                    throw new TaskCannotBeModifiedException(
                        childId,
                        $"Child task #{childId} must be in Suggested status to promote with Epic #{epicTaskId} (current status: {child.Status}).");
                }
            }
        }

        // 3. Promote children BEFORE the Epic atomically via orchestrator (all DB transitions commit with rollback before any Hangfire enqueue).
        var batchIds = new List<int>(distinctChildIds.Count + 1);
        batchIds.AddRange(distinctChildIds);
        batchIds.Add(epicTaskId);

        var promotedIds = await _taskOrchestrator.PromoteSuggestedBatchAsync(
            batchIds,
            priority,
            mergeMode,
            trimmedBaseBranch,
            difficulty,
            cancellationToken);

        _ideationCoordinator.MarkWorkspaceContextDirty(epic.WorkspaceId);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
        _logger.LogInformation(
            "Atomically promoted {ChildCount} child task(s) and Epic #{EpicTaskId} to Open.",
            distinctChildIds.Count,
            epicTaskId);

        return promotedIds;
    }

    public async Task<CompleteTaskResult> ApproveAndCloseEpicAsync(
        int epicTaskId,
        string? reviewComment = null,
        CancellationToken cancellationToken = default)
    {
        var epic = await _taskRepository.GetByIdAsync(epicTaskId, cancellationToken)
            ?? throw new TaskNotFoundException(epicTaskId, $"Epic #{epicTaskId} was not found.");

        var result = await _taskOrchestrator.ApproveAndCloseEpicAsync(
            epicTaskId,
            reviewComment,
            cancellationToken);

        _ideationCoordinator.MarkWorkspaceContextDirty(epic.WorkspaceId);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
        return result;
    }

    public async Task RejectTaskAsync(
        ForgeTask task,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);
        await _taskOrchestrator.RejectTaskAsync(task.Id, reason, cancellationToken);
        task.Status = TaskOverallStatus.Rejected;
        task.IsWaitingForHuman = false;
        task.UpdatedAt = DateTime.UtcNow;
        _ideationCoordinator.MarkWorkspaceContextDirty(task.WorkspaceId);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
    }

    public async Task<ReturnToSuggestedResult> ReturnToSuggestedAsync(
        ForgeTask task,
        string? reason,
        bool confirmDiscardWork,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);

        var result = await _taskOrchestrator.ReturnToSuggestedAsync(
            task.Id,
            reason,
            confirmDiscardWork,
            AuditActors.User,
            cancellationToken);

        task.Status = TaskOverallStatus.Suggested;
        task.CurrentStageId = string.Empty;
        task.HasExecutionRun = false;
        task.MaxExecutedStageOrder = 0;
        task.PipelineDataJson = "{}";
        task.IsWaitingForHuman = false;
        task.InterruptedStageId = null;
        task.InterruptedAgentProfileId = null;
        task.IsDeferredByPause = false;
        task.LastHangfireJobId = null;
        task.SquashCommitSha = null;
        task.PullRequestNumber = null;
        task.PullRequestUrl = null;
        if (result.HadExecutionRun)
        {
            task.FeatureBranch = string.Empty;
        }
        task.UpdatedAt = DateTime.UtcNow;

        _ideationCoordinator.MarkWorkspaceContextDirty(task.WorkspaceId);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
        return result;
    }

    public async Task UpdateTitleAsync(
        ForgeTask task,
        string newTitle,
        IEnumerable<int>? prerequisiteIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);
        var trimmed = newTitle?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Task title cannot be empty.", nameof(newTitle));
        }

        if (string.Equals(task.Title, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        var oldTitle = task.Title;
        task.Title = trimmed;
        task.UpdatedAt = DateTime.UtcNow;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            prerequisiteIds,
            AuditActors.User,
            $"Renamed task from \"{oldTitle}\" to \"{trimmed}\"",
            cancellationToken);

        await SyncMarkdownToDiskAsync(task, prerequisiteIds, cancellationToken);
    }

    public async Task UpdateDescriptionAsync(
        ForgeTask task,
        string newDescription,
        IEnumerable<int>? prerequisiteIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);
        var trimmed = newDescription?.Trim() ?? string.Empty;
        if (string.Equals(task.Description, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        task.Description = trimmed;
        task.UpdatedAt = DateTime.UtcNow;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            prerequisiteIds,
            AuditActors.User,
            "Updated task description and specification",
            cancellationToken);

        await SyncMarkdownToDiskAsync(task, prerequisiteIds, cancellationToken);
    }

    public async Task UpdatePriorityAsync(
        ForgeTask task,
        int newPriority,
        IEnumerable<int>? prerequisiteIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);
        if (newPriority < TaskPriority.Critical || newPriority > TaskPriority.Trivial)
        {
            throw new ArgumentOutOfRangeException(nameof(newPriority), $"Priority must be between {TaskPriority.Critical} and {TaskPriority.Trivial}.");
        }

        if (task.Priority == newPriority)
        {
            return;
        }

        var oldPriority = task.Priority;
        task.Priority = newPriority;
        task.UpdatedAt = DateTime.UtcNow;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            prerequisiteIds,
            AuditActors.User,
            $"Updated Priority from P{oldPriority} to P{newPriority}",
            cancellationToken);

        await SyncMarkdownToDiskAsync(task, prerequisiteIds, cancellationToken);
    }

    public async Task UpdateDifficultyAsync(
        ForgeTask task,
        TaskDifficulty newDifficulty,
        IEnumerable<int>? prerequisiteIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);
        if (!Enum.IsDefined(newDifficulty))
        {
            throw new ArgumentOutOfRangeException(nameof(newDifficulty), $"Invalid task difficulty: {newDifficulty}");
        }

        if (task.Difficulty == newDifficulty)
        {
            return;
        }

        var oldDifficulty = task.Difficulty;
        task.Difficulty = newDifficulty;
        task.UpdatedAt = DateTime.UtcNow;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            prerequisiteIds,
            AuditActors.User,
            $"Updated Difficulty from {oldDifficulty} to {newDifficulty}",
            cancellationToken);

        await SyncMarkdownToDiskAsync(task, prerequisiteIds, cancellationToken);
    }

    public async Task UpdateDifficultyAsync(
        int taskId,
        TaskDifficulty newDifficulty,
        CancellationToken cancellationToken = default)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");
        await UpdateDifficultyAsync(task, newDifficulty, null, cancellationToken);
    }

    public async Task UpdateMergeModeAsync(
        ForgeTask task,
        MergeMode newMergeMode,
        IEnumerable<int>? prerequisiteIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);
        if (!Enum.IsDefined(newMergeMode))
        {
            throw new ArgumentOutOfRangeException(nameof(newMergeMode), $"Invalid merge mode: {newMergeMode}");
        }

        if (task.MergeMode == newMergeMode)
        {
            return;
        }

        var oldMode = task.MergeMode;
        task.MergeMode = newMergeMode;
        task.UpdatedAt = DateTime.UtcNow;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            prerequisiteIds,
            AuditActors.User,
            $"Updated MergeMode from {oldMode} to {newMergeMode}",
            cancellationToken);

        await SyncMarkdownToDiskAsync(task, prerequisiteIds, cancellationToken);
    }

    public async Task UpdateMergeModeAsync(
        int taskId,
        MergeMode newMergeMode,
        CancellationToken cancellationToken = default)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");
        }
        await UpdateMergeModeAsync(task, newMergeMode, null, cancellationToken);
    }

    public async Task UpdateWorkflowAsync(
        ForgeTask task,
        int workflowId,
        IEnumerable<int>? prerequisiteIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);

        if (!TaskWorkflowPresentationHelper.CanEditWorkflow(task))
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                $"workflow can only be changed while a task has not started execution and status is Draft, Suggested, or Open (current status: {task.Status}, hasExecutionRun: {task.HasExecutionRun}).");
        }

        var workflow = await _workflowRepository.GetByIdWithStagesAsync(workflowId, cancellationToken)
            ?? throw new WorkflowNotFoundException(workflowId);

        if (workflow.WorkspaceId.HasValue && workflow.WorkspaceId.Value != task.WorkspaceId)
        {
            throw new WorkflowValidationException(
                $"Workflow '{workflow.Code}' (#{workflow.Id}) belongs to workspace #{workflow.WorkspaceId.Value} and cannot be assigned to task #{task.Id} in workspace #{task.WorkspaceId}.");
        }

        TaskHierarchyValidator.ValidateWorkflowCompatibility(task.Kind, workflow, task.Id);

        if (task.WorkflowId == workflow.Id)
        {
            return;
        }

        var previousWorkflowId = task.WorkflowId;
        task.WorkflowId = workflow.Id;
        task.Workflow = workflow;
        task.UpdatedAt = DateTime.UtcNow;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            prerequisiteIds,
            AuditActors.User,
            $"Updated Workflow from {previousWorkflowId?.ToString() ?? "default"} to {workflow.Code} (#{workflow.Id})",
            cancellationToken);

        await SyncMarkdownToDiskAsync(task, prerequisiteIds, cancellationToken);
    }

    public async Task UpdateBaseBranchAsync(
        ForgeTask task,
        string newBaseBranch,
        IEnumerable<int>? prerequisiteIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        EnsureMutableNonTriageTask(task);
        var trimmed = newBaseBranch?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Base branch cannot be empty.", nameof(newBaseBranch));
        }

        if (string.Equals(task.BaseBranch, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        var oldBranch = task.BaseBranch;
        task.BaseBranch = trimmed;
        task.UpdatedAt = DateTime.UtcNow;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            prerequisiteIds,
            AuditActors.User,
            $"Updated BaseBranch from \"{oldBranch}\" to \"{trimmed}\"",
            cancellationToken);

        await SyncMarkdownToDiskAsync(task, prerequisiteIds, cancellationToken);
    }

    public async Task UpdateBaseBranchAsync(
        int taskId,
        string newBaseBranch,
        CancellationToken cancellationToken = default)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");
        }
        await UpdateBaseBranchAsync(task, newBaseBranch, null, cancellationToken);
    }

    public async Task UpdateDependenciesAsync(
        ForgeTask task,
        IEnumerable<int> prerequisiteIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(prerequisiteIds);
        EnsureMutableNonTriageTask(task);

        var newDeps = prerequisiteIds.Distinct().OrderBy(x => x).ToList();
        if (newDeps.Contains(task.Id))
        {
            throw new ArgumentException($"Task #{task.Id} cannot depend on itself.", nameof(prerequisiteIds));
        }

        if (newDeps.Count > 0)
        {
            var resolvedPrereqs = await _taskRepository.GetByIdsAsync(newDeps, cancellationToken) ?? Array.Empty<ForgeTask>();
            var triageDeps = resolvedPrereqs
                .Where(t => t.Status == TaskOverallStatus.Triage)
                .Select(t => t.Id)
                .OrderBy(id => id)
                .ToList();
            if (triageDeps.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Task #{task.Id} cannot depend on triage session record(s): {string.Join(", ", triageDeps.Select(id => $"#{id}"))}.");
            }
        }

        var persistedDeps = await _taskRepository.GetDependenciesAsync(task.Id, cancellationToken);
        var currentDeps = (persistedDeps ?? Array.Empty<int>()).Distinct().OrderBy(x => x).ToList();
        if (currentDeps.SequenceEqual(newDeps))
        {
            return;
        }

        task.UpdatedAt = DateTime.UtcNow;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            newDeps,
            AuditActors.User,
            $"Updated dependencies ({newDeps.Count} prerequisite(s))",
            cancellationToken);

        task.Dependencies ??= new List<TaskDependency>();
        task.Dependencies.Clear();
        foreach (var depId in newDeps)
        {
            task.Dependencies.Add(new TaskDependency { TaskId = task.Id, DependsOnTaskId = depId });
        }

        await SyncMarkdownToDiskAsync(task, newDeps, cancellationToken);
        await _dependencyStore.SetTaskDependenciesAsync(task.WorkspaceId, task.Id, newDeps, cancellationToken);

        var scheduled = await _taskOrchestrator.TryScheduleOpenTaskIfReadyAsync(task.Id, cancellationToken);
        if (scheduled)
        {
            var refreshed = await _taskRepository.GetByIdAsync(task.Id, cancellationToken);
            if (refreshed != null)
            {
                task.LastHangfireJobId = refreshed.LastHangfireJobId;
                task.IsDeferredByPause = refreshed.IsDeferredByPause;
            }
        }
    }

    private static void EnsureMutableNonTriageTask(ForgeTask task)
    {
        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                "triage execution session records are read-only audit records and cannot be modified.");
        }
    }

    private async Task SyncMarkdownToDiskAsync(
        ForgeTask task,
        IEnumerable<int>? prerequisiteIds,
        CancellationToken cancellationToken)
    {
        try
        {
            var workspace = await _workspaceRepository.GetByIdAsync(task.WorkspaceId, cancellationToken);
            if (workspace != null && !string.IsNullOrWhiteSpace(workspace.RepositoryPath) && Directory.Exists(workspace.RepositoryPath))
            {
                IReadOnlyList<int> deps;
                if (prerequisiteIds != null)
                {
                    deps = prerequisiteIds.ToList();
                }
                else if (task.Dependencies != null && task.Dependencies.Count > 0)
                {
                    deps = task.Dependencies.Select(d => d.DependsOnTaskId).ToList();
                }
                else
                {
                    deps = await _taskRepository.GetDependenciesAsync(task.Id, cancellationToken);
                }

                await _markdownSyncService.SyncTaskToDiskAsync(task, workspace.RepositoryPath, deps, cancellationToken: cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sync task #{TaskId} markdown to repository disk", task.Id);
        }

        _ideationCoordinator.MarkWorkspaceContextDirty(task.WorkspaceId);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
    }
}
