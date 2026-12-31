using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Web.Services;

public interface ITaskReviewService
{
    Task<TaskReviewSnapshot?> GetSnapshotAsync(int taskId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TaskReviewSnapshot>> GetPendingReviewsAsync(int? workspaceId = null, CancellationToken cancellationToken = default);
    Task<TaskDiffResult> GetTaskDiffAsync(int taskId, CancellationToken cancellationToken = default);
    Task<bool> IsPullRequestDeliveryAvailableAsync(int workspaceId, CancellationToken cancellationToken = default);
    Task<GitHubPullRequest> CreateOrSyncPullRequestAsync(int taskId, CancellationToken cancellationToken = default);
    Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, CancellationToken cancellationToken = default);
    bool IsPendingReview(TaskReviewSnapshot snapshot);
    bool ShouldDisplayConflictResolvedBanner(TaskReviewSnapshot snapshot);
}

public class TaskReviewService : ITaskReviewService
{
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly IWorkspaceLockProvider _workspaceLockProvider;
    private readonly ITaskDiffReader _taskDiffReader;
    private readonly IGitHubPullRequestDeliveryService _gitHubPrDeliveryService;
    private readonly ITaskOrchestrator _taskOrchestrator;
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly ILogger<TaskReviewService> _logger;

    public TaskReviewService(
        ITaskRepository taskRepository,
        IWorkspaceRepository workspaceRepository,
        IWorkspaceLockProvider workspaceLockProvider,
        ITaskDiffReader taskDiffReader,
        IGitHubPullRequestDeliveryService gitHubPrDeliveryService,
        ITaskOrchestrator taskOrchestrator,
        ITaskMarkdownSyncService markdownSyncService,
        ILogger<TaskReviewService> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _workspaceLockProvider = workspaceLockProvider ?? throw new ArgumentNullException(nameof(workspaceLockProvider));
        _taskDiffReader = taskDiffReader ?? throw new ArgumentNullException(nameof(taskDiffReader));
        _gitHubPrDeliveryService = gitHubPrDeliveryService ?? throw new ArgumentNullException(nameof(gitHubPrDeliveryService));
        _taskOrchestrator = taskOrchestrator ?? throw new ArgumentNullException(nameof(taskOrchestrator));
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static bool IsPendingReview(TaskReviewSnapshot snapshot) =>
        snapshot.HasExecutionRun && snapshot.Status == TaskOverallStatus.Ready;

    public static bool ShouldDisplayConflictResolvedBanner(TaskReviewSnapshot snapshot) =>
        snapshot.HasResolvedConflict && snapshot.Status == TaskOverallStatus.Ready;

    bool ITaskReviewService.IsPendingReview(TaskReviewSnapshot snapshot) => IsPendingReview(snapshot);

    bool ITaskReviewService.ShouldDisplayConflictResolvedBanner(TaskReviewSnapshot snapshot) => ShouldDisplayConflictResolvedBanner(snapshot);

    public async Task<bool> IsPullRequestDeliveryAvailableAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        if (workspaceId <= 0)
        {
            return false;
        }

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken);
        return await _gitHubPrDeliveryService.IsPullRequestDeliveryAvailableAsync(workspace, cancellationToken);
    }

    public async Task<GitHubPullRequest> CreateOrSyncPullRequestAsync(int taskId, CancellationToken cancellationToken = default)
    {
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
            changedBy: AuditActors.User,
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
            Message = $"Synchronized GitHub Pull Request #{pr.Number} ({pr.HtmlUrl}) for task #{task.Id}.",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        return pr;
    }

    public Task<CompleteTaskResult> CloseExternallyMergedTaskAsync(int taskId, CancellationToken cancellationToken = default) =>
        _taskOrchestrator.CloseExternallyMergedTaskAsync(taskId, cancellationToken);

    public async Task<TaskReviewSnapshot?> GetSnapshotAsync(int taskId, CancellationToken cancellationToken = default)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null) return null;

        var baseBranch = string.IsNullOrWhiteSpace(task.BaseBranch) ? "main" : task.BaseBranch;
        var featureBranch = string.IsNullOrWhiteSpace(task.FeatureBranch) ? $"feature/task-{task.Id}" : task.FeatureBranch;

        var metrics = ExtractGateMetrics(task);
        var files = await LoadChangedFilesAsync(task, baseBranch, cancellationToken);
        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        var hasResolvedConflict = bag.Get<bool?>(PipelineDataBagKeys.HasResolvedConflict) ?? false;
        var securityReport = TaskSecurityReportExtractor.Extract(bag);

        return new TaskReviewSnapshot(
            TaskId: task.Id,
            Title: task.Title,
            FeatureBranch: featureBranch,
            BaseBranch: baseBranch,
            MergeMode: task.MergeMode,
            Status: task.Status,
            Files: files,
            GateMetrics: metrics,
            HasResolvedConflict: hasResolvedConflict,
            HasExecutionRun: task.HasExecutionRun,
            PullRequestNumber: task.PullRequestNumber,
            PullRequestUrl: task.PullRequestUrl,
            ExternalSource: task.ExternalSource,
            ExternalReferenceId: task.ExternalReferenceId,
            WorkspaceId: task.WorkspaceId,
            SecurityReport: securityReport);
    }

    public async Task<IReadOnlyList<TaskReviewSnapshot>> GetPendingReviewsAsync(int? workspaceId = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ForgeTask> candidateTasks;
        if (workspaceId.HasValue)
        {
            var wsTasks = await _taskRepository.GetByWorkspaceIdAsync(workspaceId.Value, cancellationToken);
            candidateTasks = wsTasks
                .Where(t => t.HasExecutionRun && t.Status == TaskOverallStatus.Ready)
                .OrderByDescending(t => t.UpdatedAt)
                .ToList();
        }
        else
        {
            var readyTasks = await _taskRepository.GetByStatusAsync(TaskOverallStatus.Ready, cancellationToken);
            candidateTasks = readyTasks
                .Where(t => t.HasExecutionRun)
                .OrderByDescending(t => t.UpdatedAt)
                .ToList();
        }

        var results = new List<TaskReviewSnapshot>();
        foreach (var task in candidateTasks)
        {
            try
            {
                var snapshot = await GetSnapshotAsync(task.Id, cancellationToken);
                if (snapshot != null)
                {
                    results.Add(snapshot);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load review snapshot for candidate task #{TaskId} in pending reviews", task.Id);
            }
        }

        return results;
    }

    public static QualityGateMetrics ExtractGateMetrics(ForgeTask task) =>
        QualityGateMetricsExtractor.Extract(task);

    public async Task<TaskDiffResult> GetTaskDiffAsync(int taskId, CancellationToken cancellationToken = default)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            throw new TaskNotFoundException(taskId);
        }
        var baseBranch = string.IsNullOrWhiteSpace(task.BaseBranch) ? "main" : task.BaseBranch;
        return await LoadTaskDiffAsync(task, baseBranch, cancellationToken);
    }

    private async Task<IReadOnlyList<FileDiffSummary>> LoadChangedFilesAsync(
        ForgeTask task,
        string baseBranch,
        CancellationToken cancellationToken)
    {
        try
        {
            var diffResult = await LoadTaskDiffAsync(task, baseBranch, cancellationToken);
            return diffResult.Files;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load changed files for review snapshot of task #{TaskId}", task.Id);
            return Array.Empty<FileDiffSummary>();
        }
    }

    private Task<TaskDiffResult> LoadTaskDiffAsync(
        ForgeTask task,
        string baseBranch,
        CancellationToken cancellationToken) =>
        _taskDiffReader.LoadTaskDiffAsync(task, baseBranch, strict: false, cancellationToken);

    public static IReadOnlyList<FileDiffSummary> ParseGitDiff(string diffText) =>
        UnifiedDiffParser.Parse(diffText);
}
