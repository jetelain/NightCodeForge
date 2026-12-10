using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Web.Services;

public sealed record QuickNoteCreateResult(ForgeTask Task, string? MarkdownSyncWarning);

public sealed record SuggestionDeleteResult(int DeletedTaskId, string? MarkdownCleanupWarning);

/// <summary>
/// Web coordination service managing Quick Notes capture into the Ideation Backlog
/// (<see cref="TaskOverallStatus.Suggested"/>) and safe deletion/promotion refresh for Suggestions.
/// </summary>
public interface IIdeationBacklogService
{
    Task<QuickNoteCreateResult> CreateQuickNoteAsync(
        Workspace workspace,
        string title,
        string? description,
        CancellationToken cancellationToken = default);

    Task<SuggestionDeleteResult> DeleteSuggestionAsync(
        Workspace workspace,
        int taskId,
        CancellationToken cancellationToken = default);

    void NotifySuggestionPromoted(int workspaceId);
}

/// <inheritdoc />
public sealed class IdeationBacklogService : IIdeationBacklogService
{
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkflowRepository _workflowRepository;
    private readonly ITaskDependencyStore _dependencyStore;
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly IIdeationConversationCoordinator _coordinator;
    private readonly WorkspaceStateService _workspaceState;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<IdeationBacklogService> _logger;

    public IdeationBacklogService(
        ITaskRepository taskRepository,
        IWorkflowRepository workflowRepository,
        ITaskDependencyStore dependencyStore,
        ITaskMarkdownSyncService markdownSyncService,
        IIdeationConversationCoordinator coordinator,
        WorkspaceStateService workspaceState,
        TimeProvider timeProvider,
        ILogger<IdeationBacklogService> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workflowRepository = workflowRepository ?? throw new ArgumentNullException(nameof(workflowRepository));
        _dependencyStore = dependencyStore ?? throw new ArgumentNullException(nameof(dependencyStore));
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _workspaceState = workspaceState ?? throw new ArgumentNullException(nameof(workspaceState));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<QuickNoteCreateResult> CreateQuickNoteAsync(
        Workspace workspace,
        string title,
        string? description,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var trimmedTitle = title?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedTitle))
        {
            throw new ArgumentException("Quick note title is required.", nameof(title));
        }

        int? workflowId = workspace.DefaultWorkflowId;
        if (!workflowId.HasValue || workflowId.Value <= 0)
        {
            var defaultWorkflow = await _workflowRepository.GetDefaultWorkflowWithStagesAsync(cancellationToken)
                .ConfigureAwait(false);
            if (defaultWorkflow == null)
            {
                throw new WorkflowNotFoundException(
                    "No default workflow is configured in the database. Seed or configure a default workflow before creating quick notes.");
            }

            workflowId = defaultWorkflow.Id;
        }

        var effectiveBaseBranch = string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch)
            ? WorkflowDefaults.DefaultBaseBranch
            : workspace.DefaultBaseBranch.Trim();
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

        var quickNoteTask = new ForgeTask
        {
            WorkspaceId = workspace.Id,
            WorkflowId = workflowId,
            Title = trimmedTitle,
            Description = description?.Trim() ?? string.Empty,
            Status = IdeationLifecycleConstants.QuickNoteDefaultStatus,
            Origin = IdeationLifecycleConstants.QuickNoteDefaultOrigin,
            Priority = IdeationLifecycleConstants.QuickNoteDefaultPriority,
            Difficulty = IdeationLifecycleConstants.QuickNoteDefaultDifficulty,
            MergeMode = IdeationLifecycleConstants.QuickNoteDefaultMergeMode,
            BaseBranch = effectiveBaseBranch,
            CreatedAt = utcNow,
            UpdatedAt = utcNow
        };

        var created = await _taskRepository.CreateWithBaselineAsync(
            quickNoteTask,
            dependsOn: null,
            createdBy: AuditActors.User,
            reason: IdeationLifecycleConstants.QuickNoteAuditReason,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string? syncWarning = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath) && Directory.Exists(workspace.RepositoryPath))
            {
                try
                {
                    await _markdownSyncService.SyncTaskToDiskAsync(
                        created,
                        workspace.RepositoryPath,
                        dependencies: Array.Empty<int>(),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Saved quick note #{TaskId} in DB, but failed syncing markdown to disk in '{RepositoryPath}'.",
                        created.Id,
                        workspace.RepositoryPath);
                    syncWarning = $"Saved note #{created.Id} in DB, but failed writing markdown: {ex.Message}";
                }
            }
        }
        finally
        {
            _coordinator.MarkWorkspaceContextDirty(workspace.Id);
            _workspaceState.NotifyWorkspaceTasksChanged(workspace.Id);
        }

        return new QuickNoteCreateResult(created, syncWarning);
    }

    public async Task<SuggestionDeleteResult> DeleteSuggestionAsync(
        Workspace workspace,
        int taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken).ConfigureAwait(false);
        if (task == null || task.WorkspaceId != workspace.Id)
        {
            throw new TaskNotFoundException(taskId, $"Suggested task #{taskId} was not found in workspace #{workspace.Id}.");
        }

        if (task.Status != TaskOverallStatus.Suggested || task.HasExecutionRun)
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                $"Only unstarted Suggested tasks can be deleted from the Ideation Backlog (Task #{task.Id} is {task.Status}, HasExecutionRun={task.HasExecutionRun}).");
        }

        var blocking = await TaskDependentLookupHelper.GetBlockingDependentsAsync(
            _dependencyStore,
            _taskRepository,
            workspace.Id,
            task.Id,
            IdeationLifecycleConstants.IsActiveDependentBlockingSuggestionDeletion,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (blocking.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cannot delete Suggested task #{task.Id} because active task(s) depend on it: {string.Join(", ", blocking.Select(b => $"#{b.Id} ({b.Status})"))}.");
        }

        await _taskRepository.DeleteAsync(task.Id, cancellationToken).ConfigureAwait(false);

        string? cleanupWarning = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath) && Directory.Exists(workspace.RepositoryPath))
            {
                try
                {
                    await _markdownSyncService.ArchiveOrCleanupTaskFileAsync(
                        task,
                        workspace.RepositoryPath,
                        archive: false,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Deleted Suggested task #{TaskId} from DB, but failed removing markdown file in '{RepositoryPath}'.",
                        task.Id,
                        workspace.RepositoryPath);
                    cleanupWarning = $"Deleted task #{task.Id}, but failed removing markdown file: {ex.Message}";
                }
            }
        }
        finally
        {
            _coordinator.MarkWorkspaceContextDirty(workspace.Id);
            _workspaceState.NotifyWorkspaceTasksChanged(workspace.Id);
        }

        return new SuggestionDeleteResult(task.Id, cleanupWarning);
    }

    public void NotifySuggestionPromoted(int workspaceId)
    {
        if (workspaceId <= 0)
        {
            return;
        }

        _coordinator.MarkWorkspaceContextDirty(workspaceId);
        _workspaceState.NotifyWorkspaceTasksChanged(workspaceId);
    }
}
