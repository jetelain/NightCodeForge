using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Encapsulates the summary result of synchronizing database tasks with <c>docs/tasks/*.md</c> files.
/// </summary>
public sealed record TaskDiskSyncResult(
    int TasksIngestedOrUpdatedFromDisk,
    int TasksWrittenToDisk,
    IReadOnlyList<ForgeTask> RefreshedTasks,
    IReadOnlyDictionary<int, string> WrittenPaths,
    IReadOnlyList<TaskMarkdownSyncItem> Created,
    IReadOnlyList<TaskMarkdownSyncItem> Updated,
    int UnchangedCount)
{
    public TaskDiskSyncResult(
        int tasksIngestedOrUpdatedFromDisk,
        int tasksWrittenToDisk,
        IReadOnlyList<ForgeTask> refreshedTasks,
        IReadOnlyDictionary<int, string> writtenPaths)
        : this(
            tasksIngestedOrUpdatedFromDisk,
            tasksWrittenToDisk,
            refreshedTasks,
            writtenPaths,
            Array.Empty<TaskMarkdownSyncItem>(),
            Array.Empty<TaskMarkdownSyncItem>(),
            0)
    {
    }
}

/// <summary>
/// Service contract for orchestrating immediate bidirectional synchronization between SQLite database
/// tasks and disk markdown files in <c>docs/tasks/*</c>.
/// </summary>
public interface ITaskDiskSyncCoordinator
{
    Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(Workspace workspace, CancellationToken cancellationToken = default);
    Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(Workspace workspace, string changedBy, CancellationToken cancellationToken = default);
}

/// <summary>
/// Orchestrates immediate bidirectional synchronization between database tasks and repository markdown files in <c>docs/tasks/*.md</c>,
/// keeping both host repository and agent <c>clone/docs/tasks</c> in sync.
/// First reads pending edits and new files from disk, then writes back the canonical state.
/// </summary>
public class TaskDiskSyncCoordinator : ITaskDiskSyncCoordinator
{
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly ITaskRepository _taskRepository;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly ILogger<TaskDiskSyncCoordinator> _logger;

    public TaskDiskSyncCoordinator(
        ITaskMarkdownSyncService markdownSyncService,
        IWorkspacePathResolver pathResolver,
        ITaskRepository taskRepository,
        IOperationsTelemetryService telemetryService,
        ILogger<TaskDiskSyncCoordinator> logger)
    {
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(Workspace workspace, CancellationToken cancellationToken = default) =>
        SyncWorkspaceDocsTasksAsync(workspace, AuditActors.User, cancellationToken);

    public async Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(
        Workspace workspace,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var effectiveActor = string.IsNullOrWhiteSpace(changedBy) ? AuditActors.User : changedBy.Trim();

        if (string.IsNullOrWhiteSpace(workspace.RepositoryPath) || !Directory.Exists(workspace.RepositoryPath))
        {
            throw new DirectoryNotFoundException($"Workspace repository path does not exist: '{workspace.RepositoryPath}'.");
        }

        _logger.LogInformation(
            "Initiating immediate docs/tasks sync for workspace #{WorkspaceId} ({WorkspaceName}) at '{RepoPath}' (actor: {Actor})",
            workspace.Id, workspace.Name, workspace.RepositoryPath, effectiveActor);

        var wslDistro = string.IsNullOrWhiteSpace(workspace.WslDistribution)
            ? null
            : workspace.WslDistribution.Trim();

        // 1. Resolve host clone path if available (read-only mirror target for agent exploration)
        string? hostCloneDir = null;
        if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            var p = wslDistro != null
                ? _pathResolver.ToHostPath(workspace.Ext4MirrorPath, wslDistro)
                : _pathResolver.ToHostPath(workspace.Ext4MirrorPath);
            if (Directory.Exists(p)) hostCloneDir = p;
        }
        if (hostCloneDir == null && workspace.Id > 0)
        {
            try
            {
                var canonicalClone = wslDistro != null
                    ? _pathResolver.GetAgentWorkingClonePath(workspace.Id, wslDistro)
                    : _pathResolver.GetAgentWorkingClonePath(workspace.Id);
                if (!string.IsNullOrWhiteSpace(canonicalClone))
                {
                    var p = wslDistro != null
                        ? _pathResolver.ToHostPath(canonicalClone, wslDistro)
                        : _pathResolver.ToHostPath(canonicalClone);
                    if (Directory.Exists(p)) hostCloneDir = p;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve working clone directory for workspace #{WorkspaceId}", workspace.Id);
            }
        }

        // 2. Ingest any new task files or edited markdown specs from host docs/tasks/
        var report = await _markdownSyncService.SyncAllTasksFromDiskWithReportAsync(
            workspace,
            workspace.RepositoryPath,
            workspace.RepositoryPath,
            baselineSnapshot: null,
            changeActor: effectiveActor,
            changeReason: TaskSyncConstants.DiskModificationsSync,
            cancellationToken: cancellationToken);

        // 3. Mirror all active and closed tasks from database back to docs/tasks/ (both repo and clone)
        var toDiskResult = await _markdownSyncService.SyncAllTasksToDiskAsync(
            workspace,
            workspace.RepositoryPath,
            workspace.RepositoryPath,
            cloneDirectory: hostCloneDir,
            cancellationToken: cancellationToken);

        var writtenPaths = toDiskResult?.WrittenPaths ?? new Dictionary<int, string>();
        var writtenCount = writtenPaths.Count;

        _logger.LogInformation(
            "Completed docs/tasks sync for workspace #{WorkspaceId}: {CreatedCount} created, {UpdatedCount} updated, {UnchangedCount} unchanged, {WrittenCount} mirrored to disk (clone: {ClonePath}).",
            workspace.Id, report.Created.Count, report.Updated.Count, report.UnchangedCount, writtenCount, hostCloneDir ?? "none");

        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

        return new TaskDiskSyncResult(
            TasksIngestedOrUpdatedFromDisk: report.RefreshedTasks.Count,
            TasksWrittenToDisk: writtenCount,
            RefreshedTasks: report.RefreshedTasks,
            WrittenPaths: writtenPaths,
            Created: report.Created,
            Updated: report.Updated,
            UnchangedCount: report.UnchangedCount);
    }

    /// <summary>
    /// Starts file watchers and concurrently synchronizes docs/tasks across all valid workspaces on application startup,
    /// isolating each workspace in its own <see cref="IServiceScope"/> and logging per-workspace failures without aborting startup.
    /// </summary>
    public static async Task SynchronizeWorkspacesOnStartupAsync(
        IEnumerable<Workspace> workspaces,
        IServiceProvider serviceProvider,
        ITaskMarkdownSyncService markdownSyncService,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspaces);
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(markdownSyncService);

        await Task.WhenAll(workspaces.Select(async ws =>
        {
            if (ws == null || string.IsNullOrWhiteSpace(ws.RepositoryPath) || !Directory.Exists(ws.RepositoryPath))
            {
                return;
            }

            markdownSyncService.StartWatching(ws.Id, ws.RepositoryPath);
            try
            {
                using var wsScope = serviceProvider.CreateScope();
                var wsDiskSyncCoordinator = wsScope.ServiceProvider.GetRequiredService<ITaskDiskSyncCoordinator>();
                await wsDiskSyncCoordinator.SyncWorkspaceDocsTasksAsync(ws, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Failed to synchronize docs/tasks for workspace #{WorkspaceId} ({WorkspaceName}) during startup.", ws.Id, ws.Name);
            }
        }));
    }
}
