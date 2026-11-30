using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Web.Services;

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

    public Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _logger.LogWarning("Suppressed SyncWorkspaceDocsTasksAsync for Workspace #{WorkspaceId} in showcase mode.", workspace.Id);
        return Task.FromResult(new TaskDiskSyncResult(
            TasksIngestedOrUpdatedFromDisk: 0,
            TasksWrittenToDisk: 0,
            RefreshedTasks: Array.Empty<ForgeTask>(),
            WrittenPaths: new Dictionary<int, string>()));
    }
}
