using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Core service encapsulating GitHub Pull Request creation/synchronization for <c>Ready</c> tasks,
/// with explicit audit actor attribution so Web UI and control-plane endpoints share the same path.
/// </summary>
public interface ITaskPullRequestService
{
    Task<bool> IsPullRequestDeliveryAvailableAsync(int workspaceId, CancellationToken cancellationToken = default);
    Task<GitHubPullRequest> CreateOrSyncPullRequestAsync(int taskId, CancellationToken cancellationToken = default);
    Task<GitHubPullRequest> CreateOrSyncPullRequestAsync(int taskId, string changedBy, CancellationToken cancellationToken = default);
}

public sealed class TaskPullRequestService : ITaskPullRequestService
{
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly IWorkspaceLockProvider _workspaceLockProvider;
    private readonly IGitHubPullRequestDeliveryService _gitHubPrDeliveryService;
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly ILogger<TaskPullRequestService> _logger;

    public TaskPullRequestService(
        ITaskRepository taskRepository,
        IWorkspaceRepository workspaceRepository,
        IWorkspaceLockProvider workspaceLockProvider,
        IGitHubPullRequestDeliveryService gitHubPrDeliveryService,
        ITaskMarkdownSyncService markdownSyncService,
        ILogger<TaskPullRequestService> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _workspaceLockProvider = workspaceLockProvider ?? throw new ArgumentNullException(nameof(workspaceLockProvider));
        _gitHubPrDeliveryService = gitHubPrDeliveryService ?? throw new ArgumentNullException(nameof(gitHubPrDeliveryService));
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<bool> IsPullRequestDeliveryAvailableAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        if (workspaceId <= 0)
        {
            return false;
        }

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken);
        return await _gitHubPrDeliveryService.IsPullRequestDeliveryAvailableAsync(workspace, cancellationToken);
    }

    public Task<GitHubPullRequest> CreateOrSyncPullRequestAsync(int taskId, CancellationToken cancellationToken = default) =>
        CreateOrSyncPullRequestAsync(taskId, AuditActors.User, cancellationToken);

    public async Task<GitHubPullRequest> CreateOrSyncPullRequestAsync(
        int taskId,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = string.IsNullOrWhiteSpace(changedBy) ? AuditActors.User : changedBy.Trim();

        var initialTask = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        if (initialTask.Status != TaskOverallStatus.Ready)
        {
            throw new TaskCannotBeModifiedException(
                initialTask.Id,
                $"Cannot deliver or synchronize a Pull Request while ForgeTask #{initialTask.Id} is in status {initialTask.Status}; task must be Ready.");
        }

        using var lockReleaser = await _workspaceLockProvider.AcquireLockAsync(initialTask.WorkspaceId, cancellationToken);

        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        if (task.Status != TaskOverallStatus.Ready)
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                $"Cannot deliver or synchronize a Pull Request while ForgeTask #{task.Id} is in status {task.Status}; task must be Ready.");
        }

        var workspace = await _workspaceRepository.GetByIdAsync(task.WorkspaceId, cancellationToken)
            ?? throw new InvalidOperationException($"Workspace #{task.WorkspaceId} not found for task #{taskId}.");

        var pr = await _gitHubPrDeliveryService.DeliverPullRequestAsync(task, workspace, cancellationToken);

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: effectiveActor,
            reason: $"Synchronized GitHub Pull Request #{pr.Number} ({pr.HtmlUrl}) for task #{task.Id}.",
            cancellationToken: cancellationToken);

        if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath) && Directory.Exists(workspace.RepositoryPath))
        {
            try
            {
                var dependencies = await _taskRepository.GetDependenciesAsync(task.Id, cancellationToken);
                await _markdownSyncService.SyncTaskToDiskAsync(task, workspace.RepositoryPath, dependencies, cancellationToken: cancellationToken);
            }
            catch (Exception mex) when (mex is not OperationCanceledException)
            {
                _logger.LogWarning(mex, "Failed syncing markdown frontmatter after PR delivery for task #{TaskId}", task.Id);
            }
        }

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Source = effectiveActor,
            Message = $"Synchronized GitHub Pull Request #{pr.Number} ({pr.HtmlUrl}) for task #{task.Id}.",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        return pr;
    }
}
