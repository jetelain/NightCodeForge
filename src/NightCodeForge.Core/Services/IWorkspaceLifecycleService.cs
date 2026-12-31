using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Describes why a workspace cannot currently be removed.
/// </summary>
public sealed record WorkspaceDeletionBlockReason(
    string Reason,
    IReadOnlyList<int> BlockingTaskIds,
    IReadOnlyList<int> BlockingConversationIds,
    bool HasActiveHangfireJobs);

/// <summary>
/// Guard collaborator evaluated before removing a workspace.
/// </summary>
public interface IWorkspaceDeletionGuard
{
    Task<WorkspaceDeletionBlockReason?> CheckDeletionBlockedAsync(
        Workspace workspace,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Partial metadata update request for an existing workspace. Null fields remain unchanged.
/// </summary>
public sealed record WorkspaceUpdateRequest(
    string? Name = null,
    string? Emoji = null,
    string? ColorCode = null,
    string? RepositoryPath = null,
    string? DefaultBaseBranch = null,
    ExecutionMode? ExecutionMode = null,
    string? ContainerImage = null,
    string? WslDistribution = null,
    int? BuildTimeoutSeconds = null,
    int? TestTimeoutSeconds = null);

/// <summary>
/// Manages safe workspace updates (uniqueness checks, path canonicalization, watcher restarts)
/// and safe removal (deletion guards, watcher shutdown, DB removal without deleting host directories).
/// </summary>
public interface IWorkspaceLifecycleService
{
    Task<Workspace> UpdateWorkspaceAsync(
        int workspaceId,
        WorkspaceUpdateRequest request,
        CancellationToken cancellationToken = default);

    Task RemoveWorkspaceAsync(
        int workspaceId,
        CancellationToken cancellationToken = default);
}
