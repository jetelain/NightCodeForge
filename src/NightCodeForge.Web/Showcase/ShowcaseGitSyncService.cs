using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Offline/read-only <see cref="IGitSyncService"/> for showcase mode.
/// Returns non-blocking empty mirror/worktree snapshots without calling Git or WSL2,
/// and blocks worktree pruning or host reconciliation mutations.
/// </summary>
public sealed class ShowcaseGitSyncService : IGitSyncService
{
    private readonly ILogger<ShowcaseGitSyncService> _logger;

    public ShowcaseGitSyncService(ILogger<ShowcaseGitSyncService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<MirrorStatusSnapshot> GetMirrorStatusAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return Task.FromResult(new MirrorStatusSnapshot(
            WorkspaceId: workspace.Id,
            MirrorPath: workspace.Ext4MirrorPath ?? string.Empty,
            HostOriginPath: workspace.RepositoryPath ?? string.Empty,
            BaseBranch: string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch) ? "main" : workspace.DefaultBaseBranch,
            CommitsAhead: 0,
            CommitsBehind: 0,
            LastFetchedAt: null,
            IsHostDirty: false,
            HostRepoPath: workspace.RepositoryPath ?? string.Empty));
    }

    public Task<List<WorktreeSnapshot>> GetWorktreesAsync(Workspace workspace, CancellationToken cancellationToken = default) =>
        Task.FromResult(new List<WorktreeSnapshot>());

    public Task PruneWorktreesAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked PruneWorktreesAsync for Workspace #{WorkspaceId} in showcase mode.", workspace?.Id);
        throw new ShowcaseReadOnlyOperationException("Pruning worktrees is disabled in showcase mode.");
    }

    public Task<GitSyncResult> ReconcileHostBranchAsync(Workspace workspace, int taskId, string branchName, string strategy, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked ReconcileHostBranchAsync for Task #{TaskId} in showcase mode.", taskId);
        throw new ShowcaseReadOnlyOperationException("Host branch reconciliation is disabled in showcase mode.");
    }

    public void RecordFetch(int workspaceId)
    {
        _logger.LogDebug("Suppressed RecordFetch for Workspace #{WorkspaceId} in showcase mode.", workspaceId);
    }
}
