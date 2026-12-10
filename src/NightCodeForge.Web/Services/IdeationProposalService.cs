using Microsoft.Extensions.Logging;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Web.Services;

public sealed record PromoteProposalResult(
    ForgeTask CreatedTask,
    string? MarkdownSyncWarning,
    bool WasScheduled = false);

/// <summary>
/// Web coordination collaborator encapsulating tri-state proposal lifecycle actions
/// (<c>Approve &amp; Queue</c>, <c>Keep as Suggestion</c>, <c>Discard</c>), task querying,
/// dependency/attachment validation, GitHub mirroring, and targeted markdown disk sync outside Razor components.
/// </summary>
public interface IIdeationProposalService
{
    Task<IReadOnlyList<ForgeTask>> GetWorkspaceTasksAsync(int workspaceId, CancellationToken cancellationToken = default);

    Task<PromoteProposalResult> ApproveAndQueueProposalAsync(
        Workspace workspace,
        IdeationProposalViewModel proposal,
        CancellationToken cancellationToken = default);

    Task<PromoteProposalResult> KeepProposalAsSuggestionAsync(
        Workspace workspace,
        IdeationProposalViewModel proposal,
        CancellationToken cancellationToken = default);

    Task<PromoteProposalResult> PromoteOrCreateProposalAsync(
        Workspace workspace,
        IdeationProposalViewModel proposal,
        CancellationToken cancellationToken = default);

    Task PurgeDraftProposalAsync(
        Workspace? workspace,
        IdeationProposalViewModel proposal,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class IdeationProposalService : IIdeationProposalService
{
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkflowRepository _workflowRepository;
    private readonly ITaskAttachmentRepository _attachmentRepository;
    private readonly ITaskDependencyStore _dependencyStore;
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly IGitHubTaskMirrorService _gitHubTaskMirrorService;
    private readonly IBacklogMergeModeValidator _mergeModeValidator;
    private readonly ITaskOrchestrator _taskOrchestrator;
    private readonly IIdeationConversationCoordinator _coordinator;
    private readonly ILogger<IdeationProposalService> _logger;

    public IdeationProposalService(
        ITaskRepository taskRepository,
        IWorkflowRepository workflowRepository,
        ITaskAttachmentRepository attachmentRepository,
        ITaskDependencyStore dependencyStore,
        ITaskMarkdownSyncService markdownSyncService,
        IGitHubTaskMirrorService gitHubTaskMirrorService,
        IBacklogMergeModeValidator mergeModeValidator,
        ITaskOrchestrator taskOrchestrator,
        IIdeationConversationCoordinator coordinator,
        ILogger<IdeationProposalService> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workflowRepository = workflowRepository ?? throw new ArgumentNullException(nameof(workflowRepository));
        _attachmentRepository = attachmentRepository ?? throw new ArgumentNullException(nameof(attachmentRepository));
        _dependencyStore = dependencyStore ?? throw new ArgumentNullException(nameof(dependencyStore));
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _gitHubTaskMirrorService = gitHubTaskMirrorService ?? throw new ArgumentNullException(nameof(gitHubTaskMirrorService));
        _mergeModeValidator = mergeModeValidator ?? throw new ArgumentNullException(nameof(mergeModeValidator));
        _taskOrchestrator = taskOrchestrator ?? throw new ArgumentNullException(nameof(taskOrchestrator));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IReadOnlyList<ForgeTask>> GetWorkspaceTasksAsync(int workspaceId, CancellationToken cancellationToken = default) =>
        _taskRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken);

    public Task<PromoteProposalResult> ApproveAndQueueProposalAsync(
        Workspace workspace,
        IdeationProposalViewModel proposal,
        CancellationToken cancellationToken = default) =>
        PersistProposalAsync(workspace, proposal, TaskOverallStatus.Open, scheduleExecution: true, cancellationToken);

    public Task<PromoteProposalResult> KeepProposalAsSuggestionAsync(
        Workspace workspace,
        IdeationProposalViewModel proposal,
        CancellationToken cancellationToken = default) =>
        PersistProposalAsync(workspace, proposal, TaskOverallStatus.Suggested, scheduleExecution: false, cancellationToken);

    public Task<PromoteProposalResult> PromoteOrCreateProposalAsync(
        Workspace workspace,
        IdeationProposalViewModel proposal,
        CancellationToken cancellationToken = default) =>
        KeepProposalAsSuggestionAsync(workspace, proposal, cancellationToken);

    public async Task PurgeDraftProposalAsync(
        Workspace? workspace,
        IdeationProposalViewModel proposal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        if (workspace != null && proposal.CreatedTaskId.HasValue)
        {
            var existing = await _taskRepository.GetByIdAsync(proposal.CreatedTaskId.Value, cancellationToken)
                .ConfigureAwait(false);
            if (existing != null &&
                existing.WorkspaceId == workspace.Id &&
                existing.Status == TaskOverallStatus.Draft)
            {
                var blocking = await TaskDependentLookupHelper.GetBlockingDependentsAsync(
                    _dependencyStore,
                    _taskRepository,
                    workspace.Id,
                    existing.Id,
                    IdeationLifecycleConstants.IsActiveDependentBlockingDraftPruning,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (blocking.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Cannot discard Draft task #{existing.Id} because active task(s) depend on it: {string.Join(", ", blocking.Select(b => $"#{b.Id} ({b.Status})"))}.");
                }
            }
        }

        var dbDeleted = false;
        try
        {
            await IdeationPresentationHelper.PurgeDraftProposalAsync(
                workspace,
                proposal,
                _taskRepository,
                _markdownSyncService,
                _logger,
                cancellationToken,
                onDbDeleted: () => dbDeleted = true).ConfigureAwait(false);
        }
        finally
        {
            if (dbDeleted && workspace != null)
            {
                _coordinator.MarkWorkspaceContextDirty(workspace.Id);
            }
        }
    }

    private async Task<PromoteProposalResult> PersistProposalAsync(
        Workspace workspace,
        IdeationProposalViewModel proposal,
        TaskOverallStatus targetStatus,
        bool scheduleExecution,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(proposal);

        proposal.MergeMode = await _mergeModeValidator.ParseAndValidateAsync(
            workspace.Id,
            proposal.MergeMode.ToString(),
            nameof(proposal.MergeMode),
            cancellationToken).ConfigureAwait(false);

        var savedTask = await IdeationPresentationHelper.SaveProposalTaskAsync(
            workspace,
            proposal,
            targetStatus,
            _taskRepository,
            _workflowRepository,
            _attachmentRepository,
            cancellationToken).ConfigureAwait(false);

        string? syncWarning = null;
        var wasScheduled = false;
        try
        {
            await _dependencyStore.SetTaskDependenciesAsync(
                workspace.Id,
                savedTask.Id,
                proposal.SelectedDependencyIds,
                cancellationToken).ConfigureAwait(false);
            await _dependencyStore.UpdateTaskStatusAsync(
                savedTask.Id,
                savedTask.Status,
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath) && Directory.Exists(workspace.RepositoryPath))
            {
                try
                {
                    await _markdownSyncService.SyncTaskToDiskAsync(
                        savedTask,
                        workspace.RepositoryPath,
                        proposal.SelectedDependencyIds,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception syncEx) when (syncEx is not OperationCanceledException)
                {
                    _logger.LogWarning(syncEx, "Failed syncing proposal task #{TaskId} markdown to disk.", savedTask.Id);
                    syncWarning = $"Saved task #{savedTask.Id} in DB but failed writing markdown: {syncEx.Message}";
                }
            }

            if (targetStatus == TaskOverallStatus.Open)
            {
                await GitHubPullRequestUiHelper.MirrorTaskOpenedSafeAsync(
                    _gitHubTaskMirrorService,
                    savedTask,
                    workspace,
                    _logger,
                    cancellationToken).ConfigureAwait(false);
            }

            if (scheduleExecution)
            {
                wasScheduled = await _taskOrchestrator.TryScheduleOpenTaskIfReadyAsync(savedTask.Id, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _coordinator.MarkWorkspaceContextDirty(workspace.Id);
        }

        proposal.CreatedTaskId = savedTask.Id;
        proposal.PersistedStatus = savedTask.Status;

        return new PromoteProposalResult(savedTask, syncWarning, wasScheduled);
    }
}
