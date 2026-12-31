using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Guarded <see cref="ITaskDiskSyncCoordinator"/> for showcase mode suppressing all disk reads/writes.
/// </summary>
public sealed class ShowcaseTaskDiskSyncCoordinator : ITaskDiskSyncCoordinator
{
    private readonly ILogger<ShowcaseTaskDiskSyncCoordinator> _logger;

    public ShowcaseTaskDiskSyncCoordinator(ILogger<ShowcaseTaskDiskSyncCoordinator> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(Workspace workspace, CancellationToken cancellationToken = default) =>
        SyncWorkspaceDocsTasksAsync(workspace, AuditActors.User, cancellationToken);

    public Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(Workspace workspace, string changedBy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _logger.LogWarning("Suppressed SyncWorkspaceDocsTasksAsync for Workspace #{WorkspaceId} in showcase mode (actor: {Actor}).", workspace.Id, changedBy);
        return Task.FromResult(new TaskDiskSyncResult(
            tasksIngestedOrUpdatedFromDisk: 0,
            tasksWrittenToDisk: 0,
            refreshedTasks: Array.Empty<ForgeTask>(),
            writtenPaths: new Dictionary<int, string>()));
    }
}
