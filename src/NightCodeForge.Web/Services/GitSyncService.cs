using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Default implementation of <see cref="IGitSyncService"/> that queries Ext4 mirror repository status,
/// active worktrees, and performs host dirty tree reconciliations.
/// </summary>
public class GitSyncService : IGitSyncService
{
    private readonly IGitCliRunner _gitCliRunner;
    private readonly IGitWorkspaceManager _gitWorkspaceManager;
    private readonly IGitMirrorSyncService _mirrorSyncService;
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly IExecutionEnvironmentProvider _environmentProvider;
    private readonly IWorkspaceLockProvider _workspaceLockProvider;
    private readonly ILogger<GitSyncService> _logger;

    private static readonly ConcurrentDictionary<int, DateTime> LastFetchedTimes = new();
    private static readonly Regex TaskIdRegex = new(@"task-(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public GitSyncService(
        IGitCliRunner gitCliRunner,
        IGitWorkspaceManager gitWorkspaceManager,
        IGitMirrorSyncService mirrorSyncService,
        ITaskRepository taskRepository,
        IWorkspacePathResolver pathResolver,
        IWslMetadataService wslMetadataService,
        IExecutionEnvironmentProvider environmentProvider,
        IWorkspaceLockProvider workspaceLockProvider,
        ILogger<GitSyncService> logger)
    {
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _gitWorkspaceManager = gitWorkspaceManager ?? throw new ArgumentNullException(nameof(gitWorkspaceManager));
        _mirrorSyncService = mirrorSyncService ?? throw new ArgumentNullException(nameof(mirrorSyncService));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _environmentProvider = environmentProvider ?? throw new ArgumentNullException(nameof(environmentProvider));
        _workspaceLockProvider = workspaceLockProvider ?? throw new ArgumentNullException(nameof(workspaceLockProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal Func<string, bool> DirectoryExistsCheck { get; set; } = Directory.Exists;

    private bool IsDirectoryAccessible(string? path, string? wslDistribution = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (DirectoryExistsCheck(path))
        {
            return true;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            (path.StartsWith('/') || path.StartsWith('~') || WslPathConverter.IsWslUncPath(path)))
        {
            var distro = !string.IsNullOrWhiteSpace(wslDistribution)
                ? wslDistribution.Trim()
                : _wslMetadataService.GetDefaultDistributionName();
            var user = !string.IsNullOrWhiteSpace(wslDistribution)
                ? _wslMetadataService.GetDefaultUserName(distro)
                : _wslMetadataService.GetDefaultUserName();
            var uncPath = WslPathConverter.ToWslUncPath(path, distro, user);
            return DirectoryExistsCheck(uncPath);
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<MirrorStatusSnapshot> GetMirrorStatusAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var mirrorPath = workspace.Ext4MirrorPath ?? string.Empty;
        var hostOriginPath = workspace.RepositoryPath ?? string.Empty;
        var baseBranch = string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch) ? "main" : workspace.DefaultBaseBranch;
        var commitsAhead = 0;
        var commitsBehind = 0;
        var isHostDirty = false;

        // 1. Inspect host repository status (is dirty?)
        if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath) && Directory.Exists(workspace.RepositoryPath))
        {
            try
            {
                var statusResult = await _gitCliRunner.ExecuteAsync(
                    workspace.RepositoryPath,
                    ["status", "--porcelain"],
                    cancellationToken: cancellationToken);

                isHostDirty = !string.IsNullOrWhiteSpace(statusResult.StandardOutput);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to check host dirty status in '{Path}'", workspace.RepositoryPath);
            }
        }

        // 2. Inspect mirror repository
        var inspectPath = !string.IsNullOrWhiteSpace(mirrorPath) && IsDirectoryAccessible(mirrorPath, workspace.WslDistribution)
            ? mirrorPath
            : workspace.RepositoryPath;
        var inspectDistro = !string.IsNullOrWhiteSpace(workspace.WslDistribution) &&
                            (string.Equals(inspectPath, mirrorPath, StringComparison.OrdinalIgnoreCase) || IsWslPathCandidate(inspectPath))
            ? workspace.WslDistribution
            : null;

        if (!string.IsNullOrWhiteSpace(inspectPath) && IsDirectoryAccessible(inspectPath, inspectDistro))
        {
            // First check what remotes exist safely using `git remote`
            var targetRemote = string.Empty;
            try
            {
                var remotesResult = await ExecuteGitAsync(
                    inspectPath,
                    ["remote"],
                    inspectDistro,
                    cancellationToken);

                var remotes = remotesResult.StandardOutput
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                if (remotes.Contains("host-origin", StringComparer.OrdinalIgnoreCase))
                {
                    targetRemote = "host-origin";
                }
                else if (remotes.Contains("origin", StringComparer.OrdinalIgnoreCase))
                {
                    targetRemote = "origin";
                }
            }
            catch (GitCommandException ex)
            {
                _logger.LogDebug(ex, "Failed to query git remotes in '{InspectPath}'", inspectPath);
            }

            if (!string.IsNullOrEmpty(targetRemote))
            {
                // Try resolving target remote URL
                try
                {
                    var remoteResult = await ExecuteGitAsync(
                        inspectPath,
                        ["remote", "get-url", targetRemote],
                        inspectDistro,
                        cancellationToken);

                    var resolvedRemote = remoteResult.StandardOutput.Trim();
                    if (!string.IsNullOrWhiteSpace(resolvedRemote))
                    {
                        hostOriginPath = resolvedRemote;
                    }
                }
                catch (GitCommandException ex)
                {
                    _logger.LogDebug(ex, "Failed to resolve remote url for '{TargetRemote}' in '{InspectPath}'", targetRemote, inspectPath);
                }

                // Check if the remote tracking branch actually exists before rev-list
                var remoteBranchRef = $"{targetRemote}/{baseBranch}";
                var branchExists = false;
                try
                {
                    var branchCheck = await ExecuteGitAsync(
                        inspectPath,
                        ["branch", "-r", "--list", remoteBranchRef],
                        inspectDistro,
                        cancellationToken);

                    branchExists = branchCheck.StandardOutput
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Any(b => b.Trim().Equals(remoteBranchRef, StringComparison.OrdinalIgnoreCase));
                }
                catch (GitCommandException ex)
                {
                    _logger.LogDebug(ex, "Failed to check if remote branch '{RemoteBranchRef}' exists in '{InspectPath}'", remoteBranchRef, inspectPath);
                }

                if (branchExists)
                {
                    // Check divergence: commits ahead of remote tracking branch
                    try
                    {
                        var aheadResult = await ExecuteGitAsync(
                            inspectPath,
                            ["rev-list", "--count", $"{remoteBranchRef}..HEAD"],
                            inspectDistro,
                            cancellationToken);

                        if (int.TryParse(aheadResult.StandardOutput.Trim(), out var ahead))
                        {
                            commitsAhead = ahead;
                        }
                    }
                    catch (GitCommandException ex)
                    {
                        _logger.LogDebug(ex, "Failed to query commits ahead of '{RemoteBranchRef}' in '{InspectPath}'", remoteBranchRef, inspectPath);
                    }

                    // Check divergence: commits behind remote tracking branch
                    try
                    {
                        var behindResult = await ExecuteGitAsync(
                            inspectPath,
                            ["rev-list", "--count", $"HEAD..{remoteBranchRef}"],
                            inspectDistro,
                            cancellationToken);

                        if (int.TryParse(behindResult.StandardOutput.Trim(), out var behind))
                        {
                            commitsBehind = behind;
                        }
                    }
                    catch (GitCommandException ex)
                    {
                        _logger.LogDebug(ex, "Failed to query commits behind '{RemoteBranchRef}' in '{InspectPath}'", remoteBranchRef, inspectPath);
                    }
                }
            }
        }

        LastFetchedTimes.TryGetValue(workspace.Id, out var lastFetchedAt);

        return new MirrorStatusSnapshot(
            WorkspaceId: workspace.Id,
            MirrorPath: mirrorPath,
            HostOriginPath: hostOriginPath,
            BaseBranch: baseBranch,
            CommitsAhead: commitsAhead,
            CommitsBehind: commitsBehind,
            LastFetchedAt: lastFetchedAt == default ? null : lastFetchedAt,
            IsHostDirty: isHostDirty,
            HostRepoPath: workspace.RepositoryPath ?? string.Empty);
    }

    /// <inheritdoc />
    public async Task<List<WorktreeSnapshot>> GetWorktreesAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var targetPath = ResolveWorktreeInspectPath(workspace);
        if (string.IsNullOrWhiteSpace(targetPath) || !IsDirectoryAccessible(targetPath, workspace.WslDistribution))
        {
            return new List<WorktreeSnapshot>();
        }

        return await GetWorktreesCoreAsync(workspace, targetPath, sanitizeMetadata: true, cancellationToken);
    }

    private string? ResolveWorktreeInspectPath(Workspace workspace) =>
        !string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath) && IsDirectoryAccessible(workspace.Ext4MirrorPath, workspace.WslDistribution)
            ? workspace.Ext4MirrorPath
            : workspace.RepositoryPath;

    private async Task<List<WorktreeSnapshot>> GetWorktreesCoreAsync(
        Workspace workspace,
        string targetPath,
        bool sanitizeMetadata,
        CancellationToken cancellationToken)
    {
        var snapshots = new List<WorktreeSnapshot>();

        try
        {
            if (sanitizeMetadata)
            {
                if (_workspaceLockProvider.TryAcquireLock(workspace.Id, out var wsLock))
                {
                    using (wsLock)
                    {
                        GitWorktreeMetadataSanitizer.Sanitize(targetPath, _pathResolver, _logger, wslDistribution: workspace.WslDistribution);
                    }
                }
                else
                {
                    _logger.LogDebug("Skipping worktree metadata sanitization during read for workspace #{WorkspaceId} because workspace lock is active.", workspace.Id);
                }
            }

            var result = await ExecuteGitAsync(
                targetPath,
                ["worktree", "list", "--porcelain"],
                workspace.WslDistribution,
                cancellationToken);

            var lines = result.StandardOutput.Split('\n');
            string currentWorktreePath = string.Empty;
            string currentBranch = string.Empty;

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.StartsWith("worktree ", StringComparison.OrdinalIgnoreCase))
                {
                    currentWorktreePath = line[9..].Trim();
                }
                else if (line.StartsWith("branch ", StringComparison.OrdinalIgnoreCase))
                {
                    currentBranch = line[7..].Trim().Replace("refs/heads/", "");
                }
                else if (string.IsNullOrEmpty(line) && !string.IsNullOrEmpty(currentWorktreePath))
                {
                    // End of entry
                    AddParsedWorktree(snapshots, currentWorktreePath, currentBranch, workspace);
                    currentWorktreePath = string.Empty;
                    currentBranch = string.Empty;
                }
            }

            if (!string.IsNullOrEmpty(currentWorktreePath))
            {
                AddParsedWorktree(snapshots, currentWorktreePath, currentBranch, workspace);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list git worktrees in '{TargetPath}'", targetPath);
        }

        // Fetch task states from repository to mark active/idle accurately
        try
        {
            var tasks = await _taskRepository.GetByWorkspaceIdAsync(workspace.Id, cancellationToken);
            var taskDict = tasks.ToDictionary(t => t.Id);

                for (var i = 0; i < snapshots.Count; i++)
                {
                    var wt = snapshots[i];
                    if (taskDict.TryGetValue(wt.TaskId, out var task))
                    {
                        var isActive = task.Status != TaskOverallStatus.Triage &&
                                       task.Status != TaskOverallStatus.Closed &&
                                       task.Status != TaskOverallStatus.Failed &&
                                       task.Status != TaskOverallStatus.Cancelled &&
                                       task.Status != TaskOverallStatus.Rejected;

                        snapshots[i] = wt with { IsActive = isActive };
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not correlate worktrees with task repository status");
            }

        return snapshots;
    }

    private void AddParsedWorktree(List<WorktreeSnapshot> snapshots, string path, string branch, Workspace workspace)
    {
        var match = TaskIdRegex.Match(branch);
        if (!match.Success)
        {
            match = TaskIdRegex.Match(path);
        }

        var taskId = match.Success && int.TryParse(match.Groups[1].Value, out var id) ? id : 0;
        if (taskId > 0)
        {
            snapshots.Add(new WorktreeSnapshot(
                Path: path,
                TaskId: taskId,
                BranchName: string.IsNullOrWhiteSpace(branch) ? $"feature/task-{taskId}" : branch,
                IsActive: true,
                CreatedAt: DateTime.UtcNow));
        }
    }

    /// <inheritdoc />
    public async Task PruneWorktreesAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var targetPath = ResolveWorktreeInspectPath(workspace);
        if (string.IsNullOrWhiteSpace(targetPath) || !IsDirectoryAccessible(targetPath, workspace.WslDistribution))
        {
            return;
        }

        _logger.LogInformation("Pruning stale Git worktrees for workspace #{WorkspaceId}", workspace.Id);

        using var wsLock = await _workspaceLockProvider.AcquireLockAsync(workspace.Id, cancellationToken);

        GitWorktreeMetadataSanitizer.Sanitize(targetPath, _pathResolver, _logger, wslDistribution: workspace.WslDistribution);

        try
        {
            await ExecuteGitAsync(targetPath, ["worktree", "prune"], workspace.WslDistribution, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed executing git worktree prune on '{TargetPath}'", targetPath);
        }

        // Reap sandbox containers of closed / rejected / deleted tasks
        try
        {
            await TaskContainerReaper.ReapAsync(_environmentProvider, _taskRepository, workspace, _logger, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to reap orphaned task containers for workspace #{WorkspaceId}", workspace.Id);
        }

        // Clean up inactive/done task worktrees
        try
        {
            var worktrees = await GetWorktreesCoreAsync(workspace, targetPath, sanitizeMetadata: false, cancellationToken);
            var tasks = await _taskRepository.GetByWorkspaceIdAsync(workspace.Id, cancellationToken);
            var taskDict = tasks.ToDictionary(t => t.Id);

            foreach (var wt in worktrees)
            {
                if (taskDict.TryGetValue(wt.TaskId, out var task))
                {
                    if (task.Status == TaskOverallStatus.Triage ||
                        task.Status == TaskOverallStatus.Closed ||
                        task.Status == TaskOverallStatus.Failed ||
                        task.Status == TaskOverallStatus.Cancelled ||
                        task.Status == TaskOverallStatus.Rejected)
                    {
                        _logger.LogInformation("Removing inactive worktree for completed task #{TaskId}", wt.TaskId);
                        await _gitWorkspaceManager.RemoveWorktreeAsync(workspace, wt.TaskId, cancellationToken);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to prune inactive task worktrees");
        }
    }

    /// <inheritdoc />
    public async Task<GitSyncResult> ReconcileHostBranchAsync(
        Workspace workspace,
        int taskId,
        string branchName,
        string strategy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);

        var hostRepo = workspace.RepositoryPath;
        if (string.IsNullOrWhiteSpace(hostRepo) || !Directory.Exists(hostRepo))
        {
            throw new DirectoryNotFoundException($"Host repository path '{hostRepo}' does not exist.");
        }

        var rescueBranch = $"{branchName}-ncf";
        _logger.LogInformation("Reconciling host repository branch '{BranchName}' with strategy '{Strategy}'",
            branchName, strategy);

        try
        {
            switch (strategy.ToLowerInvariant())
            {
                case "stash-and-merge":
                case "fast-forward":
                    // 1. Stash host uncommitted changes
                    await _gitCliRunner.ExecuteAsync(
                        hostRepo,
                        GitCommitIdentityConstants.PrependIdentityConfigArguments("stash", "push", "-m", $"NightCodeForge auto-stash before reconcile #{taskId}"),
                        cancellationToken: cancellationToken);

                    // 2. Checkout the branch
                    await _gitCliRunner.ExecuteAsync(
                        hostRepo,
                        ["checkout", branchName],
                        cancellationToken: cancellationToken);

                    // 3. Merge or fast-forward the rescue branch
                    await _gitCliRunner.ExecuteAsync(
                        hostRepo,
                        GitCommitIdentityConstants.PrependIdentityConfigArguments("merge", rescueBranch),
                        cancellationToken: cancellationToken);

                    return new GitSyncResult(
                        Success: true,
                        FallbackUsed: false,
                        BranchPushed: branchName,
                        WarningMessage: null);

                case "force-sync":
                    // Force checkout and reset
                    await _gitCliRunner.ExecuteAsync(
                        hostRepo,
                        ["checkout", branchName],
                        cancellationToken: cancellationToken);

                    await _gitCliRunner.ExecuteAsync(
                        hostRepo,
                        ["reset", "--hard", rescueBranch],
                        cancellationToken: cancellationToken);

                    return new GitSyncResult(
                        Success: true,
                        FallbackUsed: false,
                        BranchPushed: branchName,
                        WarningMessage: null);

                case "dismiss":
                default:
                    return new GitSyncResult(
                        Success: true,
                        FallbackUsed: false,
                        BranchPushed: branchName,
                        WarningMessage: null);
            }
        }
        catch (GitCommandException gex)
        {
            _logger.LogError(gex, "Reconcile command failed for branch '{BranchName}'", branchName);
            return new GitSyncResult(
                Success: false,
                FallbackUsed: true,
                BranchPushed: rescueBranch,
                WarningMessage: gex.StandardError);
        }
    }

    /// <inheritdoc />
    public void RecordFetch(int workspaceId)
    {
        LastFetchedTimes[workspaceId] = DateTime.UtcNow;
    }

    private static bool IsWslPathCandidate(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (path.StartsWith('/') || path.StartsWith('~') || WslPathConverter.IsWslUncPath(path));

    private Task<GitCommandResult> ExecuteGitAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        string? wslDistribution,
        CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(wslDistribution)
            ? _gitCliRunner.ExecuteAsync(
                workingDirectory,
                argumentsList,
                timeoutSeconds: null,
                environmentVariables: null,
                wslDistribution.Trim(),
                cancellationToken)
            : _gitCliRunner.ExecuteAsync(
                workingDirectory,
                argumentsList,
                cancellationToken: cancellationToken);
}
