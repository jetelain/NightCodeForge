using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Result of a Git mirror push/sync operation to the host repository.
/// </summary>
/// <param name="Success">Whether the push succeeded (either primary branch or fallback branch).</param>
/// <param name="FallbackUsed">Whether the dirty host tree fallback branch (feature/task-{id}-ncf) was used.</param>
/// <param name="BranchPushed">The actual branch name pushed to host-origin.</param>
/// <param name="WarningMessage">Warning or guidance message if fallback occurred.</param>
/// <param name="IsNonFastForward">Whether the push was rejected due to a non-fast-forward race.</param>
public record GitSyncResult(
    bool Success,
    bool FallbackUsed,
    string BranchPushed,
    string? WarningMessage,
    bool IsNonFastForward = false);

/// <summary>
/// Result of applying optional cross-platform Git hygiene settings and files to a host repository.
/// </summary>
/// <param name="AutoCrlfConfigured">Whether <c>core.autocrlf=false</c> was configured locally.</param>
/// <param name="ModifiedFiles">Repository-relative file paths created or modified on disk.</param>
/// <param name="CommitCreated">Whether a single batch commit was created for the modified files.</param>
/// <param name="WarningMessage">Optional non-fatal warning message when auto-commit was skipped or failed.</param>
public record HostGitHygieneResult(
    bool AutoCrlfConfigured,
    IReadOnlyList<string> ModifiedFiles,
    bool CommitCreated,
    string? WarningMessage);

/// <summary>
/// Notification interface for Git alerts (e.g. dirty host tree push rejections).
/// </summary>
public interface IGitAlertNotifier
{
    Task NotifyAlertAsync(string title, string message, CancellationToken cancellationToken = default);
}

/// <summary>
/// Synchronizes isolated ext4 repository clones with the developer's host repository.
/// </summary>
public interface IGitMirrorSyncService
{
    /// <summary>
    /// Configures mandatory mirror push-back settings on the host repository (<c>receive.denyCurrentBranch=updateInstead</c>).
    /// Does not modify repository files or <c>core.autocrlf</c>.
    /// </summary>
    Task ConfigureHostRepositoryAsync(string hostRepoPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies explicit opt-in cross-platform Git hygiene (<c>core.autocrlf=false</c>, <c>.gitignore</c>,
    /// <c>.gitattributes</c>, and <c>.editorconfig</c>) to the host repository and creates a single index-safe batch commit
    /// when no unrelated staged user changes exist.
    /// </summary>
    Task<HostGitHygieneResult> ApplyHostGitHygieneAsync(
        string hostRepoPath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clones an isolated ext4 working tree, configures host-origin remote pointing to the host repository,
    /// and configures receive.denyCurrentBranch updateInstead on the host.
    /// </summary>
    Task<string> InitializeMirrorAsync(Workspace workspace, string mirrorDirectory, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches and pull the latest base branch commits from host-origin.
    /// </summary>
    Task PullFromHostAsync(string mirrorRepoPath, string baseBranch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches and pulls the latest base branch commits from host-origin within the target WSL distribution.
    /// </summary>
    Task PullFromHostAsync(
        string mirrorRepoPath,
        string baseBranch,
        string? wslDistribution,
        CancellationToken cancellationToken = default) =>
        PullFromHostAsync(mirrorRepoPath, baseBranch, cancellationToken);

    /// <summary>
    /// Pushes the task branch to host-origin. If the host working tree has uncommitted edits to tracked files,
    /// falls back to pushing to feature/task-{id}-ncf and raises an alert.
    /// </summary>
    Task<GitSyncResult> PushToHostAsync(string mirrorRepoPath, int taskId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pushes the task branch to host-origin within the target WSL distribution.
    /// </summary>
    Task<GitSyncResult> PushToHostAsync(
        string mirrorRepoPath,
        int taskId,
        string? wslDistribution,
        CancellationToken cancellationToken = default) =>
        PushToHostAsync(mirrorRepoPath, taskId, cancellationToken);

    /// <summary>
    /// Pushes the merged base branch (e.g. main) from the mirror repository back to host-origin following squash and merge.
    /// If the host working tree has uncommitted edits to tracked files, falls back to {baseBranch}-ncf and raises an alert.
    /// </summary>
    Task<GitSyncResult> PushBaseBranchToHostAsync(string mirrorRepoPath, string baseBranch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pushes the merged base branch from the mirror repository back to host-origin within the target WSL distribution.
    /// </summary>
    Task<GitSyncResult> PushBaseBranchToHostAsync(
        string mirrorRepoPath,
        string baseBranch,
        string? wslDistribution,
        CancellationToken cancellationToken = default) =>
        PushBaseBranchToHostAsync(mirrorRepoPath, baseBranch, cancellationToken);
}
