using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Web.Tests;

public class MockTaskDiskSyncCoordinator : ITaskDiskSyncCoordinator
{
    public int SyncCount { get; private set; }
    public Workspace? LastSyncedWorkspace { get; private set; }
    public string? LastChangedBy { get; private set; }
    public TaskDiskSyncResult ResultToReturn { get; set; } = new(0, 0, Array.Empty<ForgeTask>(), new Dictionary<int, string>());
    public Exception? ExceptionToThrow { get; set; }

    public Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(Workspace workspace, CancellationToken cancellationToken = default) =>
        SyncWorkspaceDocsTasksAsync(workspace, AuditActors.User, cancellationToken);

    public Task<TaskDiskSyncResult> SyncWorkspaceDocsTasksAsync(Workspace workspace, string changedBy, CancellationToken cancellationToken = default)
    {
        SyncCount++;
        LastSyncedWorkspace = workspace;
        LastChangedBy = changedBy;
        if (ExceptionToThrow != null)
        {
            throw ExceptionToThrow;
        }
        return Task.FromResult(ResultToReturn);
    }
}
