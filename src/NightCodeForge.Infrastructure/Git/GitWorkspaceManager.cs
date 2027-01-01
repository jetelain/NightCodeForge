using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Infrastructure.Git;

/// <summary>
/// Native Git CLI workspace manager handling branch isolation, WIP checkpoints, noise-filtered diffs, and squash merges.
/// </summary>
public class GitWorkspaceManager : IGitWorkspaceManager
{
    private const string TasksRelativePath = $"{TaskSyncConstants.DocsSegment}/{TaskSyncConstants.TasksSegment}";
    private const int CleanBatchSize = 50;

    private readonly IGitCliRunner _gitCliRunner;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly IGitMirrorSyncService _gitMirrorSyncService;
    private readonly IWorkspaceLockProvider _workspaceLockProvider;
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<GitWorkspaceManager> _logger;

    public GitWorkspaceManager(
        IGitCliRunner gitCliRunner,
        IWorkspacePathResolver pathResolver,
        IWslMetadataService wslMetadataService,
        IGitMirrorSyncService gitMirrorSyncService,
        IWorkspaceLockProvider workspaceLockProvider,
        IProcessRunner processRunner,
        ILogger<GitWorkspaceManager> logger)
    {
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _gitMirrorSyncService = gitMirrorSyncService ?? throw new ArgumentNullException(nameof(gitMirrorSyncService));
        _workspaceLockProvider = workspaceLockProvider ?? throw new ArgumentNullException(nameof(workspaceLockProvider));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal bool? IsWindowsOverride { get; set; }

    internal Func<string, bool>? DirectoryExistsOverride { get; set; }

    private bool IsWindows => IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private bool DirectoryExists(string path) => (DirectoryExistsOverride ?? Directory.Exists)(path);

    /// <inheritdoc />
    public async Task EnsureRepositoryValidAsync(string repoPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoPath);

        if (!Directory.Exists(repoPath))
        {
            throw new DirectoryNotFoundException($"Directory '{repoPath}' does not exist.");
        }

        try
        {
            var result = await _gitCliRunner.ExecuteAsync(repoPath, ["rev-parse", "--is-inside-work-tree"], cancellationToken: cancellationToken);
            if (!result.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Directory '{repoPath}' is not inside a Git working tree.");
            }
        }
        catch (GitCommandException ex)
        {
            throw new InvalidOperationException($"Directory '{repoPath}' is not a valid Git repository.", ex);
        }
    }

    /// <inheritdoc />
    public async Task CheckoutTaskBranchAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default)
    {
        await EnsureWorktreeAsync(workspace, taskId, baseBranch, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string> EnsureWorktreeAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default)
    {
        var canonicalPath = GetCanonicalWorkingPath(workspace);
        var worktreePath = GetWorktreePath(workspace, taskId);
        var branchName = $"feature/task-{taskId}";

        _logger.LogInformation("Ensuring worktree for ForgeTask #{TaskId} at '{WorktreePath}' (branch: '{BranchName}', base: '{BaseBranch}')",
            taskId, worktreePath, branchName, baseBranch);

        // Sanitize worktree metadata before querying Git worktrees
        await SanitizeCanonicalWorktreesAsync(canonicalPath, workspace, cancellationToken);

        // Check if worktree is already actively registered and present on disk
        try
        {
            var worktreeListResult = await ExecuteGitAsync(canonicalPath, ["worktree", "list", "--porcelain"], workspace.WslDistribution, cancellationToken: cancellationToken);
            var isWorktreeRegistered = IsWorktreeActivelyRegistered(worktreeListResult.StandardOutput, worktreePath);

            if (isWorktreeRegistered && WorktreeDirectoryExists(worktreePath, workspace))
            {
                _logger.LogInformation("Worktree for ForgeTask #{TaskId} is already registered at '{WorktreePath}'", taskId, worktreePath);
                await EnsureWorktreeExcludedAsync(canonicalPath, workspace.WslDistribution, cancellationToken);
                await HydrateWorktreeSubmodulesAsync(canonicalPath, worktreePath, workspace.WslDistribution, cancellationToken, onlyInitializeMissing: true);
                await EnsureWorktreeRelativePathsAsync(workspace, taskId, cancellationToken);
                return worktreePath;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to list worktrees in '{CanonicalPath}'; proceeding with add", canonicalPath);
        }

        // If directory exists on disk but is not actively registered in git, clean it up before worktree add
        if (WorktreeDirectoryExists(worktreePath, workspace))
        {
            _logger.LogWarning("Worktree directory '{WorktreePath}' exists on disk but is not actively registered in git; cleaning up", worktreePath);
            await DeleteDirectorySafeAsync(worktreePath, workspace.WslDistribution, cancellationToken);
        }

        // Unlock stale metadata for this task (e.g. if directory was deleted externally) before pruning
        GitWorktreeMetadataSanitizer.UnlockWorktreesForTask(canonicalPath, taskId, _pathResolver, _logger, workspace.WslDistribution);

        // Prune stale worktrees
        try
        {
            await ExecuteGitAsync(canonicalPath, ["worktree", "prune"], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Best-effort worktree prune in '{CanonicalPath}' failed", canonicalPath);
        }

        // Configure Git native worktree relative paths and prevent automatic worktree pruning
        try
        {
            await ExecuteGitAsync(canonicalPath, ["config", "worktree.useRelativePaths", "true"], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Setting worktree.useRelativePaths in '{CanonicalPath}' ignored", canonicalPath);
        }

        try
        {
            await ExecuteGitAsync(
                canonicalPath,
                ["config", GitWorktreeMetadataSanitizer.WorktreePruneExpireConfigKey, GitWorktreeMetadataSanitizer.WorktreePruneExpireNeverValue],
                workspace.WslDistribution,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Setting {ConfigKey} in '{CanonicalPath}' ignored", GitWorktreeMetadataSanitizer.WorktreePruneExpireConfigKey, canonicalPath);
        }

        await EnsureWorktreeExcludedAsync(canonicalPath, workspace.WslDistribution, cancellationToken);

        // Check if branch already exists
        var branchListResult = await ExecuteGitAsync(canonicalPath, ["branch", "--list", branchName], workspace.WslDistribution, cancellationToken: cancellationToken);
        var branchExists = branchListResult.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(b => b.TrimStart('*', '+', ' ', '\t').Equals(branchName, StringComparison.OrdinalIgnoreCase));

        // Create locked worktree so accidental `git worktree prune` cannot delete NCF-managed metadata
        if (branchExists)
        {
            await ExecuteGitAsync(
                canonicalPath,
                ["worktree", "add", "--lock", "--reason", GitWorktreeMetadataSanitizer.ManagedWorktreeLockReason, worktreePath, branchName],
                workspace.WslDistribution,
                cancellationToken: cancellationToken);
        }
        else
        {
            var effectiveBaseBranch = await ResolveEffectiveBaseBranchCoreAsync(canonicalPath, workspace, taskId, baseBranch, cancellationToken);
            await ExecuteGitAsync(
                canonicalPath,
                ["worktree", "add", "--lock", "--reason", GitWorktreeMetadataSanitizer.ManagedWorktreeLockReason, "-b", branchName, worktreePath, effectiveBaseBranch],
                workspace.WslDistribution,
                cancellationToken: cancellationToken);
        }

        // Ensure relativeworktrees extension is unset so Microsoft.Build.Tasks.Git in MSBuild does not fail
        try
        {
            await ExecuteGitAsync(canonicalPath, ["config", "--unset", "extensions.relativeworktrees"], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (GitCommandException ex)
        {
            // Expected when extensions.relativeworktrees was not configured
            _logger.LogDebug(ex, "Unsetting extensions.relativeworktrees in '{CanonicalPath}' ignored (not configured)", canonicalPath);
        }

        // Hydrate declared Git submodules recursively using canonical mirror object stores when available
        await HydrateWorktreeSubmodulesAsync(canonicalPath, worktreePath, workspace.WslDistribution, cancellationToken);

        // Verify and enforce bidirectional relative paths for the worktree and its submodules
        await EnsureWorktreeRelativePathsAsync(workspace, taskId, cancellationToken);

        _logger.LogInformation("Successfully created worktree for ForgeTask #{TaskId} at '{WorktreePath}'", taskId, worktreePath);
        return worktreePath;
    }

    /// <inheritdoc />
    public Task<string> CheckoutVerificationWorktreeAsync(Workspace workspace, int taskId, string baseBranch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var worktreeDirName = $"task-{taskId}";
        var worktreePath = GetWorktreePath(workspace, taskId);
        return CheckoutVerificationWorktreeCoreAsync(workspace, worktreeDirName, worktreePath, taskId, baseBranch, cancellationToken);
    }

    /// <inheritdoc />
    public Task<string> CheckoutWorkspaceVerificationWorktreeAsync(Workspace workspace, string baseBranch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var worktreeDirName = SandboxScopeDescriptor.VerifyWorktreeDirectoryName;
        var worktreePath = GetWorkspaceVerificationWorktreePath(workspace);
        return CheckoutVerificationWorktreeCoreAsync(workspace, worktreeDirName, worktreePath, taskId: null, baseBranch, cancellationToken);
    }

    private async Task<string> CheckoutVerificationWorktreeCoreAsync(
        Workspace workspace,
        string worktreeDirName,
        string worktreePath,
        int? taskId,
        string baseBranch,
        CancellationToken cancellationToken)
    {
        var canonicalPath = GetCanonicalWorkingPath(workspace);
        var scopeLabel = taskId.HasValue ? $"task #{taskId.Value}" : $"workspace #{workspace.Id} ({worktreeDirName})";

        _logger.LogInformation(
            "Creating clean detached verification worktree for {ScopeLabel} at '{WorktreePath}' (base: '{BaseBranch}')",
            scopeLabel, worktreePath, baseBranch);

        await SanitizeCanonicalWorktreesAsync(canonicalPath, workspace, cancellationToken);

        // Always start from a clean detached checkout at the latest base branch HEAD.
        try
        {
            var worktreeListResult = await ExecuteGitAsync(canonicalPath, ["worktree", "list", "--porcelain"], workspace.WslDistribution, cancellationToken: cancellationToken);
            if (IsWorktreeActivelyRegistered(worktreeListResult.StandardOutput, worktreePath))
            {
                await RemoveWorktreeCoreAsync(workspace, worktreeDirName, worktreePath, taskId, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to inspect/remove existing verification worktree for {ScopeLabel}; proceeding with clean recreation", scopeLabel);
        }

        if (WorktreeDirectoryExists(worktreePath, workspace))
        {
            await DeleteDirectorySafeAsync(worktreePath, workspace.WslDistribution, cancellationToken);
        }

        GitWorktreeMetadataSanitizer.UnlockWorktreesByDirectoryName(canonicalPath, worktreeDirName, _pathResolver, _logger, workspace.WslDistribution);

        try
        {
            await ExecuteGitAsync(canonicalPath, ["worktree", "prune"], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Best-effort worktree prune in '{CanonicalPath}' failed", canonicalPath);
        }

        try
        {
            await ExecuteGitAsync(canonicalPath, ["config", "worktree.useRelativePaths", "true"], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Setting worktree.useRelativePaths in '{CanonicalPath}' ignored", canonicalPath);
        }

        try
        {
            await ExecuteGitAsync(
                canonicalPath,
                ["config", GitWorktreeMetadataSanitizer.WorktreePruneExpireConfigKey, GitWorktreeMetadataSanitizer.WorktreePruneExpireNeverValue],
                workspace.WslDistribution,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Setting {ConfigKey} in '{CanonicalPath}' ignored", GitWorktreeMetadataSanitizer.WorktreePruneExpireConfigKey, canonicalPath);
        }

        await EnsureWorktreeExcludedAsync(canonicalPath, workspace.WslDistribution, cancellationToken);

        var effectiveBaseBranch = await ResolveEffectiveBaseBranchCoreAsync(canonicalPath, workspace, taskId ?? 0, baseBranch, cancellationToken);
        var remoteBaseRef = $"refs/remotes/origin/{effectiveBaseBranch}";
        var localBaseRef = $"refs/heads/{effectiveBaseBranch}";
        string targetRef = effectiveBaseBranch;

        var localExists = await CheckRefExistsAsync(canonicalPath, localBaseRef, workspace.WslDistribution, cancellationToken);
        var remoteExists = await CheckRefExistsAsync(canonicalPath, remoteBaseRef, workspace.WslDistribution, cancellationToken);
        if (localExists && remoteExists)
        {
            // Prefer origin/<baseBranch> if local is strictly behind remote.
            try
            {
                var localSha = (await ExecuteGitAsync(canonicalPath, ["rev-parse", localBaseRef], workspace.WslDistribution, cancellationToken: cancellationToken)).StandardOutput.Trim();
                var remoteSha = (await ExecuteGitAsync(canonicalPath, ["rev-parse", remoteBaseRef], workspace.WslDistribution, cancellationToken: cancellationToken)).StandardOutput.Trim();
                if (!string.Equals(localSha, remoteSha, StringComparison.OrdinalIgnoreCase))
                {
                    await ExecuteGitAsync(canonicalPath, ["merge-base", "--is-ancestor", localBaseRef, remoteBaseRef], workspace.WslDistribution, cancellationToken: cancellationToken);
                    targetRef = remoteBaseRef;
                }
                else
                {
                    targetRef = localBaseRef;
                }
            }
            catch (GitCommandException ex)
            {
                // Local is ahead or diverged from origin; pin to local base branch.
                _logger.LogDebug(ex, "Local branch '{LocalRef}' is not an ancestor of '{RemoteRef}'; pinning verification worktree to local.", localBaseRef, remoteBaseRef);
                targetRef = localBaseRef;
            }
        }
        else if (localExists)
        {
            targetRef = localBaseRef;
        }
        else if (remoteExists)
        {
            targetRef = remoteBaseRef;
        }

        // If origin/<baseBranch> exists and is strictly ahead or valid, prefer local only when synchronized;
        // mirror/GitHub sync in TaskWorkspacePreparer already fast-forwards local base branch.
        await ExecuteGitAsync(
            canonicalPath,
            ["worktree", "add", "--detach", "--lock", "--reason", GitWorktreeMetadataSanitizer.ManagedWorktreeLockReason, worktreePath, targetRef],
            workspace.WslDistribution,
            cancellationToken: cancellationToken);

        try
        {
            await ExecuteGitAsync(canonicalPath, ["config", "--unset", "extensions.relativeworktrees"], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Unsetting extensions.relativeworktrees in '{CanonicalPath}' ignored (not configured)", canonicalPath);
        }

        await HydrateWorktreeSubmodulesAsync(canonicalPath, worktreePath, workspace.WslDistribution, cancellationToken);
        await EnsureWorktreeRelativePathsForDirectoryAsync(workspace, worktreeDirName, worktreePath, cancellationToken);

        _logger.LogInformation("Successfully created detached verification worktree for {ScopeLabel} at '{WorktreePath}' pinned to '{TargetRef}'", scopeLabel, worktreePath, targetRef);
        return worktreePath;
    }

    /// <inheritdoc />
    public async Task<string> ResolveEffectiveBaseBranchAsync(
        Workspace workspace,
        int taskId,
        string baseBranch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var canonicalPath = GetCanonicalWorkingPath(workspace);
        return await ResolveEffectiveBaseBranchCoreAsync(canonicalPath, workspace, taskId, baseBranch, cancellationToken);
    }

    /// <inheritdoc />
    public Task EnsureWorktreeRelativePathsAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var worktreePath = GetWorktreePath(workspace, taskId);
        return EnsureWorktreeRelativePathsForDirectoryAsync(workspace, $"task-{taskId}", worktreePath, cancellationToken);
    }

    /// <summary>
    /// Normalizes bidirectional worktree <c>.git</c>/<c>gitdir</c> pointers and recursive submodule
    /// <c>.git</c>/<c>core.worktree</c> entries for any worktree directory name (not restricted to <c>task-{id}</c>).
    /// </summary>
    internal async Task EnsureWorktreeRelativePathsForDirectoryAsync(
        Workspace workspace,
        string worktreeDirName,
        string worktreePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreeDirName);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);

        string canonicalPath;
        try
        {
            canonicalPath = GetCanonicalWorkingPath(workspace);
        }
        catch (DirectoryNotFoundException ex)
        {
            _logger.LogWarning(ex, "Cannot normalize relative worktree paths: canonical path not found for Workspace #{WorkspaceId}", workspace.Id);
            return;
        }

        var normWorktree = worktreePath.Replace('\\', '/').TrimEnd('/');
        var normCanonical = canonicalPath.Replace('\\', '/').TrimEnd('/');
        var cloneDirName = Path.GetFileName(normCanonical);
        var wtParent = Path.GetDirectoryName(normWorktree)?.Replace('\\', '/');
        var canParent = Path.GetDirectoryName(normCanonical)?.Replace('\\', '/');

        string targetGitDir;
        string reverseGitDir;

        bool isSibling = !string.IsNullOrEmpty(wtParent) && string.Equals(wtParent, canParent, StringComparison.OrdinalIgnoreCase);

        if (isSibling)
        {
            // Sibling layout: ~/.nightcodeforge/wks/{id}/clone and ~/.nightcodeforge/wks/{id}/<worktreeDirName>
            targetGitDir = $"../{cloneDirName}/.git/worktrees/{worktreeDirName}";
            reverseGitDir = $"../../../../{worktreeDirName}/.git";
        }
        else
        {
            // Child layout fallback: <canonical>/<worktreeDirName>
            targetGitDir = $"../.git/worktrees/{worktreeDirName}";
            reverseGitDir = $"../../../{worktreeDirName}/.git";
        }

        // 1. Forward pointer in worktree: <worktree>/.git
        var hostWorktree = ResolveHostAccessiblePath(worktreePath, workspace.WslDistribution);
        var forwardGitFile = Path.Combine(hostWorktree, ".git");

        if (File.Exists(forwardGitFile))
        {
            try
            {
                var expectedForward = $"gitdir: {targetGitDir}\n";
                var currentForward = await File.ReadAllTextAsync(forwardGitFile, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(currentForward.Trim(), expectedForward.Trim(), StringComparison.Ordinal))
                {
                    try
                    {
                        File.SetAttributes(forwardGitFile, FileAttributes.Normal);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Failed to clear attributes on forward pointer '{ForwardGitFile}'", forwardGitFile);
                    }

                    await File.WriteAllTextAsync(forwardGitFile, expectedForward, cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation("Normalized forward worktree pointer for '{WorktreeDirName}' in '{ForwardGitFile}' to relative: '{TargetGitDir}'",
                        worktreeDirName, forwardGitFile, targetGitDir);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to normalize forward worktree pointer in '{ForwardGitFile}'", forwardGitFile);
            }
        }

        // 2. Reverse pointer in canonical clone: <canonical>/.git/worktrees/<worktreeDirName>/gitdir
        var hostCanonical = ResolveHostAccessiblePath(canonicalPath, workspace.WslDistribution);
        var gitVersion = await GetInstalledGitVersionAsync(canonicalPath, workspace.WslDistribution, cancellationToken).ConfigureAwait(false);
        var supportsRelativeWorktrees = gitVersion is not null && gitVersion >= GitRelativeWorktreeMinimumVersion;
        string expectedReverse;
        if (!supportsRelativeWorktrees)
        {
            expectedReverse = $"{normWorktree}/.git\n";
        }
        else
        {
            expectedReverse = $"{reverseGitDir}\n";
        }

        string? resolvedAdminDir = null;
        var reverseGitDirFile = Path.Combine(hostCanonical, ".git", "worktrees", worktreeDirName, "gitdir");
        if (File.Exists(reverseGitDirFile))
        {
            try
            {
                var currentReverse = await File.ReadAllTextAsync(reverseGitDirFile, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(currentReverse.Trim(), expectedReverse.Trim(), StringComparison.Ordinal))
                {
                    try
                    {
                        File.SetAttributes(reverseGitDirFile, FileAttributes.Normal);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Failed to clear attributes on reverse pointer '{ReverseGitDirFile}'", reverseGitDirFile);
                    }

                    await File.WriteAllTextAsync(reverseGitDirFile, expectedReverse, cancellationToken).ConfigureAwait(false);
                    _logger.LogInformation("Normalized reverse worktree pointer for '{WorktreeDirName}' in '{ReverseGitDirFile}' to: '{ExpectedReverse}'",
                        worktreeDirName, reverseGitDirFile, expectedReverse.Trim());
                }

                resolvedAdminDir = Path.GetDirectoryName(reverseGitDirFile)!;
                GitWorktreeMetadataSanitizer.EnsureWorktreeCommonDirAndLock(resolvedAdminDir, _logger);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to normalize reverse worktree pointer in '{ReverseGitDirFile}'", reverseGitDirFile);
            }
        }
        else
        {
            var worktreesParent = Path.Combine(hostCanonical, ".git", "worktrees");
            if (Directory.Exists(worktreesParent))
            {
                try
                {
                    foreach (var subDir in Directory.EnumerateDirectories(worktreesParent))
                    {
                        var candidate = Path.Combine(subDir, "gitdir");
                        if (File.Exists(candidate))
                        {
                            var content = (await File.ReadAllTextAsync(candidate, cancellationToken).ConfigureAwait(false)).Trim();
                            if (content.EndsWith($"/{worktreeDirName}/.git", StringComparison.OrdinalIgnoreCase) ||
                                content.EndsWith($"\\{worktreeDirName}\\.git", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(Path.GetFileName(subDir), worktreeDirName, StringComparison.OrdinalIgnoreCase))
                            {
                                try
                                {
                                    File.SetAttributes(candidate, FileAttributes.Normal);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogDebug(ex, "Failed to clear attributes on candidate reverse pointer '{Candidate}'", candidate);
                                }

                                await File.WriteAllTextAsync(candidate, expectedReverse, cancellationToken).ConfigureAwait(false);
                                _logger.LogInformation("Normalized discovered reverse worktree pointer in '{Candidate}' to relative: '{ReverseGitDir}'",
                                    candidate, reverseGitDir);
                                resolvedAdminDir = subDir;
                                GitWorktreeMetadataSanitizer.EnsureWorktreeCommonDirAndLock(subDir, _logger);
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to enumerate worktree administrative directories in '{WorktreesParent}'", worktreesParent);
                }
            }
        }

        // 3. Submodule metadata portability: normalize BOTH <worktree>/<submodule>/.git pointers AND
        // <canonical>/.git/worktrees/<worktreeDirName>/modules/**/config core.worktree entries recursively.
        if (resolvedAdminDir is not null)
        {
            try
            {
                var adminEntryName = Path.GetFileName(resolvedAdminDir);
                var execAdminDir = $"{normCanonical}/.git/worktrees/{adminEntryName}";
                GitWorktreeMetadataSanitizer.SanitizeWorktreeSubmodules(
                    hostWorktree,
                    resolvedAdminDir,
                    normWorktree,
                    execAdminDir,
                    _logger,
                    normalizeAbsoluteToRelative: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to normalize submodule relative metadata for worktree '{WorktreeDirName}'", worktreeDirName);
            }
        }
    }

    /// <summary>
    /// Shared submodule hydration helper for task and verification worktrees (including non-<c>task-{id}</c>
    /// verification worktrees from Step 12.75). Uses scoped per-command <c>-c protocol.file.allow=always</c>
    /// and <c>--reference</c> to the canonical mirror's initialized module stores when available.
    /// </summary>
    internal async Task HydrateWorktreeSubmodulesAsync(
        string canonicalPath,
        string worktreePath,
        string? wslDistribution,
        CancellationToken cancellationToken,
        bool onlyInitializeMissing = false)
    {
        var hostWorktree = ResolveHostAccessiblePath(worktreePath, wslDistribution);
        var gitModulesPath = Path.Combine(hostWorktree, GitSubmoduleConstants.GitModulesFileName);
        if (!File.Exists(gitModulesPath))
        {
            return;
        }

        var gitModulesContent = await File.ReadAllTextAsync(gitModulesPath, cancellationToken).ConfigureAwait(false);
        var declaredSubmodules = GitSubmoduleHelper.ParseDeclaredSubmodules(gitModulesContent);
        if (declaredSubmodules.Count == 0)
        {
            _logger.LogDebug("Skipping submodule hydration in '{WorktreePath}': {FileName} declares zero submodules.",
                worktreePath, GitSubmoduleConstants.GitModulesFileName);
            return;
        }

        HashSet<string>? uninitializedPaths = null;
        if (onlyInitializeMissing)
        {
            uninitializedPaths = await GetUninitializedSubmodulePathsAsync(worktreePath, wslDistribution, cancellationToken).ConfigureAwait(false);
        }

        var parentOriginUrl = await TryGetRemoteUrlAsync(worktreePath, GitSubmoduleConstants.OriginRemoteName, wslDistribution, cancellationToken).ConfigureAwait(false);

        var hostCanonical = ResolveHostAccessiblePath(canonicalPath, wslDistribution);
        var isTargetWsl = IsWindows && (worktreePath.StartsWith('/') || worktreePath.StartsWith('~') || WslPathConverter.IsWslUncPath(worktreePath));
        var canonicalModulesHostRoot = Path.Combine(hostCanonical, GitSubmoduleConstants.GitDirectoryName, GitSubmoduleConstants.ModulesDirectoryName);
        var canonicalModulesExecRoot = $"{ToExecPath(canonicalPath, isTargetWsl).TrimEnd('/')}/{GitSubmoduleConstants.GitDirectoryName}/{GitSubmoduleConstants.ModulesDirectoryName}";

        await HydrateSubmodulesRecursiveAsync(
            worktreePath,
            hostWorktree,
            canonicalModulesHostRoot,
            canonicalModulesExecRoot,
            parentOriginUrl,
            declaredSubmodules,
            wslDistribution,
            isTargetWsl,
            isRootDepth: true,
            onlyInitializeMissing,
            uninitializedPaths,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task HydrateSubmodulesRecursiveAsync(
        string executionRootPath,
        string hostRootPath,
        string referenceModulesHostRoot,
        string referenceModulesExecRoot,
        string? parentOriginUrl,
        IReadOnlyList<GitSubmoduleEntry> declaredSubmodules,
        string? wslDistribution,
        bool isTargetWsl,
        bool isRootDepth,
        bool onlyInitializeMissing,
        HashSet<string>? uninitializedPaths,
        CancellationToken cancellationToken)
    {
        // 1. Sync submodule configuration ONCE at root depth (never pass protocol.file.allow=always to sync).
        if (isRootDepth && !onlyInitializeMissing)
        {
            await ExecuteWorktreeSubmoduleCommandAsync(
                executionRootPath,
                [
                    GitSubmoduleConstants.ConfigFlag, GitSubmoduleConstants.NoFsMonitorConfigArg,
                    GitSubmoduleConstants.SubmoduleCommand,
                    GitSubmoduleConstants.SubmoduleSyncCommand,
                    GitSubmoduleConstants.RecursiveFlag
                ],
                wslDistribution,
                cancellationToken).ConfigureAwait(false);
        }

        // 2. Initialize/update each declared submodule, leveraging mirror reference stores keyed by entry.Name.
        foreach (var entry in declaredSubmodules)
        {
            var safeName = GitSubmoduleHelper.ValidateSafeRelativeSubmodulePath(entry.Name, "submodule name");
            var safePath = GitSubmoduleHelper.ValidateSafeRelativeSubmodulePath(entry.Path, "submodule path");

            var referenceHostPath = Path.Combine(referenceModulesHostRoot, safeName.Replace('/', Path.DirectorySeparatorChar));
            var referenceExecPath = $"{referenceModulesExecRoot.TrimEnd('/')}/{safeName}";
            var hasMirrorReference = GitSubmoduleHelper.IsInitializedGitDir(referenceHostPath);

            var subHostPath = Path.Combine(hostRootPath, safePath.Replace('/', Path.DirectorySeparatorChar));
            var isAlreadyInitialized = GitSubmoduleHelper.IsInitializedSubmoduleWorkingTree(subHostPath);
            var isEffectiveRemote = GitSubmoduleHelper.IsEffectiveRemoteNetworkUrl(entry.Url, parentOriginUrl);

            var needsUpdate = !onlyInitializeMissing ||
                              !isAlreadyInitialized ||
                              (uninitializedPaths is not null && uninitializedPaths.Contains(safePath));

            var overrideUrl = false;
            if (needsUpdate)
            {
                if (onlyInitializeMissing && isRootDepth)
                {
                    // Ensure URL config is synced lazily before initializing a missing submodule on resume.
                    await ExecuteWorktreeSubmoduleCommandAsync(
                        executionRootPath,
                        [
                            GitSubmoduleConstants.ConfigFlag, GitSubmoduleConstants.NoFsMonitorConfigArg,
                            GitSubmoduleConstants.SubmoduleCommand,
                            GitSubmoduleConstants.SubmoduleSyncCommand,
                            GitSubmoduleConstants.RecursiveFlag
                        ],
                        wslDistribution,
                        cancellationToken).ConfigureAwait(false);
                    isRootDepth = false;
                }

                var args = new List<string>
                {
                    GitSubmoduleConstants.ConfigFlag, GitSubmoduleConstants.NoFsMonitorConfigArg
                };

                overrideUrl = hasMirrorReference && isEffectiveRemote;
                var useReference = hasMirrorReference && !isAlreadyInitialized && !isEffectiveRemote;
                var isLocalFilesystem = !isEffectiveRemote && GitSubmoduleHelper.IsLocalFilesystemUrl(entry.Url);
                var usesLocalProtocol = overrideUrl || useReference || isLocalFilesystem;

                if (usesLocalProtocol)
                {
                    args.Add(GitSubmoduleConstants.ConfigFlag);
                    args.Add(GitSubmoduleConstants.ProtocolFileAllowAlwaysConfigArg);
                }

                if (overrideUrl)
                {
                    // Override only for this command so remote-backed worktrees stay offline-resilient.
                    args.Add(GitSubmoduleConstants.ConfigFlag);
                    args.Add($"submodule.{safeName}.url={referenceExecPath}");
                }

                args.Add(GitSubmoduleConstants.SubmoduleCommand);
                args.Add(GitSubmoduleConstants.SubmoduleUpdateCommand);
                args.Add(GitSubmoduleConstants.InitFlag);

                if (useReference)
                {
                    args.Add(GitSubmoduleConstants.ReferenceFlag);
                    args.Add(referenceExecPath);
                }

                args.Add("--");
                args.Add(safePath);

                await ExecuteWorktreeSubmoduleCommandAsync(
                    executionRootPath,
                    args,
                    wslDistribution,
                    cancellationToken).ConfigureAwait(false);
            }

            // 3. Recurse into any nested .gitmodules inside the hydrated submodule.
            var nestedGitModulesPath = Path.Combine(subHostPath, GitSubmoduleConstants.GitModulesFileName);
            if (!File.Exists(nestedGitModulesPath))
            {
                continue;
            }

            var nestedContent = await File.ReadAllTextAsync(nestedGitModulesPath, cancellationToken).ConfigureAwait(false);
            var nestedDeclared = GitSubmoduleHelper.ParseDeclaredSubmodules(nestedContent);
            if (nestedDeclared.Count == 0)
            {
                continue;
            }

            var nestedExecRoot = isTargetWsl
                ? $"{ToExecPath(executionRootPath, isTargetWsl).TrimEnd('/')}/{safePath}"
                : subHostPath;
            var nestedRefHostRoot = Path.Combine(referenceHostPath, GitSubmoduleConstants.ModulesDirectoryName);
            var nestedRefExecRoot = $"{referenceExecPath.TrimEnd('/')}/{GitSubmoduleConstants.ModulesDirectoryName}";
            var resolvedChildOrigin = GitSubmoduleHelper.ResolveChildParentOriginUrl(parentOriginUrl, entry.Url);
            string? childParentOriginUrl;
            if (overrideUrl)
            {
                // Skip remote.origin.url query because -c submodule.<name>.url=<localPath> writes the local path into origin.
                childParentOriginUrl = resolvedChildOrigin;
            }
            else
            {
                var actualOrigin = await TryGetRemoteUrlAsync(
                    nestedExecRoot,
                    GitSubmoduleConstants.OriginRemoteName,
                    wslDistribution,
                    cancellationToken).ConfigureAwait(false);
                childParentOriginUrl = string.IsNullOrWhiteSpace(actualOrigin) ||
                    (!GitSubmoduleHelper.IsRemoteNetworkUrl(actualOrigin) && GitSubmoduleHelper.IsRemoteNetworkUrl(resolvedChildOrigin))
                    ? resolvedChildOrigin
                    : actualOrigin;
            }

            HashSet<string>? nestedUninitializedPaths = null;
            if (onlyInitializeMissing)
            {
                nestedUninitializedPaths = await GetUninitializedSubmodulePathsAsync(nestedExecRoot, wslDistribution, cancellationToken).ConfigureAwait(false);
            }

            await HydrateSubmodulesRecursiveAsync(
                nestedExecRoot,
                subHostPath,
                nestedRefHostRoot,
                nestedRefExecRoot,
                childParentOriginUrl,
                nestedDeclared,
                wslDistribution,
                isTargetWsl,
                isRootDepth: false,
                onlyInitializeMissing,
                nestedUninitializedPaths,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<HashSet<string>> GetUninitializedSubmodulePathsAsync(
        string executionRootPath,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        try
        {
            var statusResult = await ExecuteGitAsync(
                executionRootPath,
                GitSubmoduleHelper.PrependNoFsMonitor(
                    GitSubmoduleConstants.SubmoduleCommand,
                    GitSubmoduleConstants.SubmoduleStatusCommand,
                    GitSubmoduleConstants.RecursiveFlag),
                wslDistribution,
                timeoutSeconds: GitCliRunner.NetworkOperationTimeoutSeconds,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var summary = GitSubmoduleHelper.ParseSubmoduleStatusOutput(statusResult.StandardOutput);
            return new HashSet<string>(summary.UninitializedPaths, StringComparer.OrdinalIgnoreCase);
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Submodule status probe failed in '{ExecutionRootPath}'; falling back to filesystem check.", executionRootPath);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task<string?> TryGetRemoteUrlAsync(
        string repoPath,
        string remoteName,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        try
        {
            var remoteResult = await ExecuteGitAsync(
                repoPath,
                GitSubmoduleHelper.PrependNoFsMonitor("remote", "get-url", remoteName),
                wslDistribution,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return remoteResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(remoteResult.StandardOutput)
                ? remoteResult.StandardOutput.Trim()
                : null;
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Could not resolve remote '{RemoteName}' URL in '{RepoPath}'.", remoteName, repoPath);
            return null;
        }
    }

    private async Task ExecuteWorktreeSubmoduleCommandAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteGitAsync(
                workingDirectory,
                args,
                wslDistribution,
                timeoutSeconds: GitCliRunner.NetworkOperationTimeoutSeconds,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                var redactedOut = GitCredentialRedactor.Redact(result.StandardOutput);
                var redactedErr = GitCredentialRedactor.Redact(result.StandardError);
                var redactedArgs = GitCredentialRedactor.RedactArguments(args);
                _logger.LogError(
                    "Worktree submodule hydration failed in '{WorkingDirectory}' (exit {ExitCode}): {Error}",
                    workingDirectory,
                    result.ExitCode,
                    redactedErr);
                throw new GitCommandException(workingDirectory, redactedArgs, result.ExitCode, redactedOut, redactedErr);
            }
        }
        catch (GitCommandException ex)
        {
            var redactedOut = GitCredentialRedactor.Redact(ex.StandardOutput);
            var redactedErr = GitCredentialRedactor.Redact(ex.StandardError);
            var redactedArgs = GitCredentialRedactor.RedactArguments(args);
            _logger.LogError(
                "Worktree submodule hydration failed in '{WorkingDirectory}' (exit {ExitCode}): {Error}",
                workingDirectory,
                ex.ExitCode,
                redactedErr);
            throw new GitCommandException(workingDirectory, redactedArgs, ex.ExitCode, redactedOut, redactedErr);
        }
    }

    private static string ToExecPath(string path, bool isTargetWsl)
    {
        if (isTargetWsl)
        {
            if (WslPathConverter.TryExtractWslUnc(path, out _, out var linuxPath))
            {
                return linuxPath.Replace('\\', '/');
            }

            return WslPathConverter.ToWslPath(path);
        }

        return path.Replace('\\', '/');
    }

    /// <inheritdoc />
    public Task RemoveWorktreeAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var worktreeDirName = $"task-{taskId}";
        var worktreePath = GetWorktreePath(workspace, taskId);
        return RemoveWorktreeCoreAsync(workspace, worktreeDirName, worktreePath, taskId, cancellationToken);
    }

    /// <inheritdoc />
    public Task RemoveWorkspaceVerificationWorktreeAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var worktreeDirName = SandboxScopeDescriptor.VerifyWorktreeDirectoryName;
        var worktreePath = GetWorkspaceVerificationWorktreePath(workspace);
        return RemoveWorktreeCoreAsync(workspace, worktreeDirName, worktreePath, taskId: null, cancellationToken);
    }

    private async Task RemoveWorktreeCoreAsync(
        Workspace workspace,
        string worktreeDirName,
        string worktreePath,
        int? taskId,
        CancellationToken cancellationToken)
    {
        var canonicalPath = GetCanonicalWorkingPath(workspace);
        var scopeLabel = taskId.HasValue ? $"ForgeTask #{taskId.Value}" : $"workspace #{workspace.Id} ({worktreeDirName})";

        _logger.LogInformation("Removing worktree for {ScopeLabel} at '{WorktreePath}'", scopeLabel, worktreePath);

        await SanitizeCanonicalWorktreesAsync(canonicalPath, workspace, cancellationToken);

        try
        {
            await ExecuteGitAsync(canonicalPath, ["worktree", "remove", "--force", "--force", worktreePath], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to remove worktree cleanly for {ScopeLabel}; deleting directory and unlocking before prune", scopeLabel);

            // Delete directory before pruning so `git worktree prune` removes the administrative directory
            try
            {
                if (WorktreeDirectoryExists(worktreePath, workspace))
                {
                    await DeleteDirectorySafeAsync(worktreePath, workspace.WslDistribution, cancellationToken);
                }
            }
            catch (Exception dex) when (dex is not OperationCanceledException)
            {
                _logger.LogWarning(dex, "Failed to delete worktree directory '{WorktreePath}' before prune", worktreePath);
            }

            try
            {
                GitWorktreeMetadataSanitizer.UnlockWorktreesByDirectoryName(canonicalPath, worktreeDirName, _pathResolver, _logger, workspace.WslDistribution);
            }
            catch (Exception lex) when (lex is not OperationCanceledException)
            {
                _logger.LogDebug(lex, "Failed to remove worktree lock file for {ScopeLabel} before prune", scopeLabel);
            }
        }

        try
        {
            await ExecuteGitAsync(canonicalPath, ["worktree", "prune"], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (Exception pex) when (pex is not OperationCanceledException)
        {
            _logger.LogWarning(pex, "Failed to prune worktrees for workspace #{WorkspaceId}", workspace.Id);
        }

        try
        {
            if (WorktreeDirectoryExists(worktreePath, workspace))
            {
                await DeleteDirectorySafeAsync(worktreePath, workspace.WslDistribution, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to delete worktree directory '{WorktreePath}'", worktreePath);
        }
    }

    /// <inheritdoc />
    public string GetWorktreePath(Workspace workspace, int taskId) =>
        GetNamedWorktreePath(workspace, $"task-{taskId}", taskId);

    /// <inheritdoc />
    public string GetWorkspaceVerificationWorktreePath(Workspace workspace) =>
        GetNamedWorktreePath(workspace, SandboxScopeDescriptor.VerifyWorktreeDirectoryName, taskId: null);

    private string GetNamedWorktreePath(Workspace workspace, string worktreeDirName, int? taskId)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreeDirName);

        if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            var mirrorTrimmed = workspace.Ext4MirrorPath.TrimEnd('/', '\\');
            var mirrorParent = Path.GetDirectoryName(mirrorTrimmed);
            var mirrorDirName = Path.GetFileName(mirrorTrimmed);
            if (!string.IsNullOrEmpty(mirrorParent) &&
                GitWorktreeMetadataSanitizer.IsSiblingCanonicalDirName(mirrorDirName))
            {
                var wt = Path.Combine(mirrorParent, worktreeDirName);
                return workspace.Ext4MirrorPath.Contains('/') && !workspace.Ext4MirrorPath.Contains('\\')
                    ? wt.Replace('\\', '/')
                    : wt;
            }

            if (taskId.HasValue)
            {
                return !string.IsNullOrWhiteSpace(workspace.WslDistribution)
                    ? _pathResolver.GetAgentWorktreePath(workspace.Id, taskId.Value, workspace.WslDistribution)
                    : _pathResolver.GetAgentWorktreePath(workspace.Id, taskId.Value);
            }

            var root = _pathResolver.GetAgentWorkspaceRootPath(workspace.Id, workspace.WslDistribution);
            return root.Contains('\\') ? Path.Combine(root, worktreeDirName) : $"{root}/{worktreeDirName}";
        }

        var canonical = GetCanonicalWorkingPath(workspace);
        var canonicalTrimmed = canonical.TrimEnd('/', '\\');

        var parent = Path.GetDirectoryName(canonicalTrimmed);
        var dirName = Path.GetFileName(canonicalTrimmed);
        if (!string.IsNullOrEmpty(parent) &&
            GitWorktreeMetadataSanitizer.IsSiblingCanonicalDirName(dirName))
        {
            var wt = Path.Combine(parent, worktreeDirName);
            return canonical.Contains('/') && !canonical.Contains('\\')
                ? wt.Replace('\\', '/')
                : wt;
        }

        if (canonical.StartsWith('/') || canonical.StartsWith('~'))
        {
            return $"{canonicalTrimmed}/{worktreeDirName}";
        }

        return Path.Combine(canonical, worktreeDirName).Replace('\\', '/');
    }

    /// <inheritdoc />
    public async Task<string?> GetWorkspaceVerificationWorktreeHeadShaAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        try
        {
            var verifyPath = GetWorkspaceVerificationWorktreePath(workspace);
            if (string.IsNullOrWhiteSpace(verifyPath))
            {
                return null;
            }

            var result = await ExecuteGitAsync(
                verifyPath,
                ["rev-parse", "--verify", "HEAD"],
                workspace.WslDistribution,
                timeoutSeconds: 10,
                cancellationToken: cancellationToken);

            var sha = result.StandardOutput.Trim();
            return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(sha) ? sha : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to resolve HEAD commit SHA in verification worktree for Workspace #{WorkspaceId}.", workspace.Id);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetBaseBranchHeadShaAsync(Workspace workspace, string baseBranch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        string canonicalPath;
        try
        {
            canonicalPath = GetCanonicalWorkingPath(workspace);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to resolve canonical repository path for Workspace #{WorkspaceId} when reading base branch HEAD.", workspace.Id);
            return null;
        }

        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return null;
        }

        var branch = string.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch.Trim();
        var candidates = new[] { $"refs/remotes/host-origin/{branch}", $"refs/heads/{branch}", branch };

        foreach (var candidate in candidates)
        {
            try
            {
                var result = await ExecuteGitAsync(
                    canonicalPath,
                    ["rev-parse", "--verify", $"{candidate}^{{commit}}"],
                    workspace.WslDistribution,
                    timeoutSeconds: 10,
                    cancellationToken: cancellationToken);

                var sha = result.StandardOutput.Trim();
                if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(sha))
                {
                    return sha;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Failed to resolve commit SHA for ref '{Ref}' in '{CanonicalPath}' (Workspace #{WorkspaceId}).", candidate, canonicalPath, workspace.Id);
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<string> CreateWipCheckpointAsync(
        Workspace workspace,
        int taskId,
        string stageName,
        string summary,
        CancellationToken cancellationToken = default)
    {
        var workingPath = GetWorkingPath(workspace, taskId);
        var safeSummary = SanitizeMessage(summary);
        var commitMessage = $"WIP: [ForgeTask #{taskId}][Stage: {stageName}] {safeSummary}";

        _logger.LogInformation("Creating WIP checkpoint for ForgeTask #{TaskId} [Stage: {StageName}] in '{WorkingPath}'",
            taskId, stageName, workingPath);

        // Stage all changes
        await ExecuteGitAsync(workingPath, ["add", "-A"], workspace.WslDistribution, cancellationToken: cancellationToken);

        // Check if there are changes to commit (ignore dirty working trees inside unmodified submodules)
        var status = await ExecuteGitAsync(workingPath, ["status", "--porcelain", GitSubmoduleConstants.IgnoreSubmodulesDirtyArg], workspace.WslDistribution, cancellationToken: cancellationToken);
        if (string.IsNullOrWhiteSpace(status.StandardOutput))
        {
            // Empty commit to guarantee checkpoint creation
            await ExecuteGitAsync(
                workingPath,
                GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "--allow-empty", "-m", commitMessage, "--no-verify"),
                workspace.WslDistribution,
                cancellationToken: cancellationToken);
        }
        else
        {
            await ExecuteGitAsync(
                workingPath,
                GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", commitMessage, "--no-verify"),
                workspace.WslDistribution,
                cancellationToken: cancellationToken);
        }

        // Return exact 40-char SHA commit hash
        var revParseResult = await ExecuteGitAsync(workingPath, ["rev-parse", "HEAD"], workspace.WslDistribution, cancellationToken: cancellationToken);
        var sha = revParseResult.StandardOutput.Trim();

        _logger.LogInformation("WIP checkpoint created for ForgeTask #{TaskId}: {Sha}", taskId, sha);
        return sha;
    }

    /// <inheritdoc />
    public async Task<string> GenerateDiffAsync(
        Workspace workspace,
        int taskId,
        string baseBranch,
        CancellationToken cancellationToken = default)
    {
        var workingPath = GetWorkingPath(workspace, taskId);
        var branchName = $"feature/task-{taskId}";
        var effectiveBaseBranch = await ResolveEffectiveBaseBranchCoreAsync(workingPath, workspace, taskId, baseBranch, cancellationToken);

        _logger.LogInformation("Generating noise-filtered diff for ForgeTask #{TaskId} against '{BaseBranch}' in '{WorkingPath}'",
            taskId, effectiveBaseBranch, workingPath);

        // -U2 context window reduction and noisy artifact exclusions
        string[] diffArgs = BuildDiffArgs($"{effectiveBaseBranch}...{branchName}", isStat: false);

        string rawDiff = string.Empty;
        bool diffSucceeded = false;
        try
        {
            var result = await ExecuteGitAsync(workingPath, diffArgs, workspace.WslDistribution, cancellationToken: cancellationToken);
            rawDiff = result.StandardOutput;
            diffSucceeded = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to generate branch diff for ForgeTask #{TaskId} in '{WorkingPath}'", taskId, workingPath);
        }

        string? canonicalPath = null;
        try
        {
            canonicalPath = GetCanonicalWorkingPath(workspace);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve canonical path for workspace #{WorkspaceId}", workspace.Id);
        }

        if (!diffSucceeded &&
            !string.IsNullOrWhiteSpace(canonicalPath) &&
            !string.Equals(canonicalPath, workingPath, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _logger.LogInformation("Attempting fallback branch diff for ForgeTask #{TaskId} against canonical repo '{CanonicalPath}'", taskId, canonicalPath);
                var canonicalResult = await ExecuteGitAsync(canonicalPath, diffArgs, workspace.WslDistribution, cancellationToken: cancellationToken);
                rawDiff = canonicalResult.StandardOutput;
                diffSucceeded = true;
            }
            catch (GitCommandException ex)
            {
                _logger.LogDebug(ex, "Fallback diff generation against canonical repository '{CanonicalPath}' failed", canonicalPath);
            }
        }

        if (!diffSucceeded &&
            !string.IsNullOrWhiteSpace(workspace.RepositoryPath) &&
            !string.Equals(workspace.RepositoryPath, workingPath, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(workspace.RepositoryPath, canonicalPath, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(workspace.RepositoryPath))
        {
            try
            {
                _logger.LogInformation("Attempting fallback branch diff for ForgeTask #{TaskId} against host repo '{RepositoryPath}'", taskId, workspace.RepositoryPath);
                var fallbackResult = await _gitCliRunner.ExecuteAsync(workspace.RepositoryPath, diffArgs, cancellationToken: cancellationToken);
                rawDiff = fallbackResult.StandardOutput;
                diffSucceeded = true;
            }
            catch (GitCommandException ex)
            {
                _logger.LogDebug(ex, "Fallback diff generation against host repository '{RepoPath}' failed", workspace.RepositoryPath);
            }
        }

        return rawDiff;
    }

    /// <inheritdoc />
    public async Task<string> GenerateLiveDiffAsync(
        Workspace workspace,
        int taskId,
        string baseBranch = "main",
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(workspace);

        var worktreePath = GetWorktreePath(workspace, taskId);
        if (!WorktreeDirectoryExists(worktreePath, workspace))
        {
            throw new WorktreeNotFoundException(taskId, worktreePath);
        }

        var effectiveBaseBranch = await ResolveEffectiveBaseBranchCoreAsync(worktreePath, workspace, taskId, baseBranch, cancellationToken);

        _logger.LogInformation("Generating live diff for ForgeTask #{TaskId} against '{BaseBranch}' in '{WorktreePath}'",
            taskId, effectiveBaseBranch, worktreePath);

        var diffTarget = await ResolveMergeBaseAsync(worktreePath, effectiveBaseBranch, workspace.WslDistribution, cancellationToken);
        string[] diffArgs = BuildDiffArgs(diffTarget, isStat: false);

        var result = await ExecuteWithIsolatedIndexAsync(worktreePath, taskId, diffArgs, workspace.WslDistribution, cancellationToken);
        return result.StandardOutput;
    }

    /// <inheritdoc />
    public async Task<string> GenerateDiffStatAsync(
        Workspace workspace,
        int taskId,
        string baseBranch,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(workspace);
        var workingPath = GetWorkingPath(workspace, taskId);
        var branchName = $"feature/task-{taskId}";

        _logger.LogInformation("Generating diff stat for ForgeTask #{TaskId} against '{BaseBranch}' in '{WorkingPath}'",
            taskId, baseBranch, workingPath);

        string[] statArgs = BuildDiffArgs($"{baseBranch}...{branchName}", isStat: true);

        var targetPath = workspace.ExecutionMode == ExecutionMode.ContainerSandbox || IsPosixPath(workingPath) || WorktreeDirectoryExists(workingPath, workspace) || Directory.Exists(workingPath)
            ? workingPath
            : (workspace.ExecutionMode != ExecutionMode.ContainerSandbox && Directory.Exists(workspace.RepositoryPath) ? workspace.RepositoryPath : workingPath);

        Exception? firstException = null;
        GitCommandException? lastGitException = null;
        string rawStat = string.Empty;
        bool statSucceeded = false;
        try
        {
            var result = await ExecuteGitAsync(targetPath, statArgs, workspace.WslDistribution, cancellationToken: cancellationToken);
            rawStat = result.StandardOutput;
            statSucceeded = true;
        }
        catch (Exception ex)
        {
            firstException = ex;
            if (ex is GitCommandException gce)
            {
                lastGitException = gce;
            }
            _logger.LogWarning(ex, "Failed to generate diff stat for ForgeTask #{TaskId} in '{TargetPath}'", taskId, targetPath);
        }

        string? canonicalPath = null;
        try
        {
            canonicalPath = GetCanonicalWorkingPath(workspace);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve canonical path for workspace #{WorkspaceId}", workspace.Id);
        }

        if (!statSucceeded &&
            !string.IsNullOrWhiteSpace(canonicalPath) &&
            !string.Equals(canonicalPath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _logger.LogInformation("Attempting fallback diff stat for ForgeTask #{TaskId} against canonical repo '{CanonicalPath}'", taskId, canonicalPath);
                var canonicalResult = await ExecuteGitAsync(canonicalPath, statArgs, workspace.WslDistribution, cancellationToken: cancellationToken);
                rawStat = canonicalResult.StandardOutput;
                statSucceeded = true;
                lastGitException = null;
                firstException = null;
            }
            catch (GitCommandException ex)
            {
                lastGitException = ex;
                _logger.LogDebug(ex, "Fallback diff stat generation against canonical repository '{CanonicalPath}' failed", canonicalPath);
            }
        }

        if (!statSucceeded &&
            !string.IsNullOrWhiteSpace(workspace.RepositoryPath) &&
            !string.Equals(workspace.RepositoryPath, targetPath, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(workspace.RepositoryPath, canonicalPath, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(workspace.RepositoryPath))
        {
            try
            {
                _logger.LogInformation("Attempting fallback diff stat for ForgeTask #{TaskId} against host repo '{RepositoryPath}'", taskId, workspace.RepositoryPath);
                var fallbackResult = await _gitCliRunner.ExecuteAsync(workspace.RepositoryPath, statArgs, cancellationToken: cancellationToken);
                rawStat = fallbackResult.StandardOutput;
                statSucceeded = true;
                lastGitException = null;
                firstException = null;
            }
            catch (GitCommandException ex)
            {
                lastGitException = ex;
                _logger.LogDebug(ex, "Fallback diff stat generation against host repository '{RepoPath}' failed", workspace.RepositoryPath);
            }
        }

        if (!statSucceeded)
        {
            if (lastGitException != null)
            {
                throw lastGitException;
            }
            if (firstException != null)
            {
                throw firstException;
            }
        }

        return FormatStatOutput(rawStat);
    }

    /// <inheritdoc />
    public async Task<string> GenerateLiveDiffStatAsync(
        Workspace workspace,
        int taskId,
        string baseBranch = "main",
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(workspace);

        var worktreePath = GetWorktreePath(workspace, taskId);
        if (!WorktreeDirectoryExists(worktreePath, workspace))
        {
            throw new WorktreeNotFoundException(taskId, worktreePath);
        }

        var effectiveBaseBranch = await ResolveEffectiveBaseBranchCoreAsync(worktreePath, workspace, taskId, baseBranch, cancellationToken);

        _logger.LogInformation("Generating live diff stat for ForgeTask #{TaskId} against '{BaseBranch}' in '{WorktreePath}'",
            taskId, effectiveBaseBranch, worktreePath);

        var statTarget = await ResolveMergeBaseAsync(worktreePath, effectiveBaseBranch, workspace.WslDistribution, cancellationToken);
        string[] statArgs = BuildDiffArgs(statTarget, isStat: true);

        var result = await ExecuteWithIsolatedIndexAsync(worktreePath, taskId, statArgs, workspace.WslDistribution, cancellationToken);
        return FormatStatOutput(result.StandardOutput);
    }

    /// <inheritdoc />
    public async Task<string> GetCommitDiffAsync(
        Workspace workspace,
        string commitSha,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commitSha);
        var canonicalPath = GetCanonicalWorkingPath(workspace);

        _logger.LogInformation("Retrieving commit diff for SHA '{CommitSha}' in canonical repo '{CanonicalPath}'",
            commitSha, canonicalPath);

        var diffArgs = new List<string> { "show", "--format=", "-U2", commitSha, "--", "." };
        diffArgs.AddRange(GitDiffConstants.ExclusionPathspecs);

        string rawDiff = string.Empty;
        try
        {
            var result = await ExecuteGitAsync(canonicalPath, diffArgs.ToArray(), workspace.WslDistribution, cancellationToken: cancellationToken);
            rawDiff = result.StandardOutput;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to retrieve commit diff for SHA '{CommitSha}' in canonical repo '{CanonicalPath}'", commitSha, canonicalPath);
        }

        if (string.IsNullOrWhiteSpace(rawDiff) &&
            workspace.ExecutionMode != ExecutionMode.ContainerSandbox &&
            !string.IsNullOrWhiteSpace(workspace.RepositoryPath) &&
            !string.Equals(workspace.RepositoryPath, canonicalPath, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(workspace.RepositoryPath))
        {
            try
            {
                _logger.LogInformation("Attempting fallback commit diff for SHA '{CommitSha}' in host repo '{RepositoryPath}'", commitSha, workspace.RepositoryPath);
                var fallbackResult = await _gitCliRunner.ExecuteAsync(workspace.RepositoryPath, diffArgs, cancellationToken: cancellationToken);
                rawDiff = fallbackResult.StandardOutput;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Fallback commit diff also failed in host repo '{RepositoryPath}'", workspace.RepositoryPath);
            }
        }

        return rawDiff;
    }

    /// <inheritdoc />
    public Task<string> SquashAndMergeAsync(
        Workspace workspace,
        int taskId,
        string baseBranch,
        string commitMessage,
        CancellationToken cancellationToken = default)
        => SquashAndMergeAsync(workspace, taskId, baseBranch, commitMessage, allowCreateBaseBranch: false, cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async Task<string> SquashAndMergeAsync(
        Workspace workspace,
        int taskId,
        string baseBranch,
        string commitMessage,
        bool allowCreateBaseBranch,
        CancellationToken cancellationToken = default)
    {
        var canonicalPath = GetCanonicalWorkingPath(workspace);
        var branchName = $"feature/task-{taskId}";
        var safeMessage = SanitizeMessage(commitMessage);

        await SanitizeCanonicalWorktreesAsync(canonicalPath, workspace, cancellationToken);

        _logger.LogInformation("Squashing and merging '{BranchName}' into '{BaseBranch}' in canonical repository '{CanonicalPath}'",
            branchName, baseBranch, canonicalPath);

        // 1. Checkout target base branch in canonical clone (ensuring clean state first)
        await ExecuteGitAsync(canonicalPath, ["reset", "--hard", "HEAD"], workspace.WslDistribution, cancellationToken: cancellationToken);
        try
        {
            await ExecuteGitAsync(canonicalPath, ["checkout", baseBranch], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (GitCommandException ex)
        {
            if (!allowCreateBaseBranch)
            {
                throw new BaseBranchNotFoundException(baseBranch, canonicalPath, ex);
            }

            await ExecuteGitAsync(canonicalPath, ["checkout", "-B", baseBranch], workspace.WslDistribution, cancellationToken: cancellationToken);
        }

        // Ensure feature branch exists locally (fetch from host-origin or origin if working in mirror)
        var branchCheck = await ExecuteGitAsync(canonicalPath, ["branch", "--list", branchName], workspace.WslDistribution, cancellationToken: cancellationToken);
        var hasBranch = branchCheck.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(b => b.TrimStart('*', '+', ' ', '\t').Equals(branchName, StringComparison.OrdinalIgnoreCase));

        if (!hasBranch)
        {
            var fetched = false;
            try
            {
                await ExecuteGitAsync(canonicalPath, ["fetch", "host-origin", $"{branchName}:{branchName}"], workspace.WslDistribution, cancellationToken: cancellationToken);
                fetched = true;
            }
            catch (GitCommandException ex)
            {
                _logger.LogDebug(ex, "Failed to fetch '{BranchName}' from host-origin in '{CanonicalPath}'. Trying origin...", branchName, canonicalPath);
            }

            if (!fetched)
            {
                try
                {
                    await ExecuteGitAsync(canonicalPath, ["fetch", "origin", $"{branchName}:{branchName}"], workspace.WslDistribution, cancellationToken: cancellationToken);
                    fetched = true;
                }
                catch (GitCommandException ex)
                {
                    _logger.LogDebug(ex, "Failed to fetch '{BranchName}' from origin in '{CanonicalPath}'.", branchName, canonicalPath);
                }
            }

            if (!fetched)
            {
                throw new FeatureBranchNotFoundException(branchName, canonicalPath);
            }
        }

        // Remove only untracked files under docs/tasks that are also carried by branchName,
        // so repos without docs/tasks/ in .gitignore do not abort squash-merge while preserving
        // unrelated untracked draft task markdown files and all other untracked files.
        await CleanCollidingTaskMarkdownFilesAsync(canonicalPath, branchName, workspace.WslDistribution, cancellationToken);

        // Capture pre-squash SHA on base branch for deterministic rollback capability
        var preRev = await ExecuteGitAsync(canonicalPath, ["rev-parse", "HEAD"], workspace.WslDistribution, cancellationToken: cancellationToken);
        var preSquashSha = preRev.StandardOutput.Trim();

        // 2. Perform squash merge
        try
        {
            await ExecuteGitAsync(canonicalPath, ["merge", "--squash", branchName], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
        catch (GitCommandException ex)
        {
            // Collect conflicted files before resetting canonical clone
            var diffResult = await ExecuteGitAsync(canonicalPath, ["diff", "--name-only", "--diff-filter=U"], workspace.WslDistribution, cancellationToken: cancellationToken);
            var conflictedFiles = diffResult.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            // Atomic rollback: restore canonical clone with git reset --hard HEAD (clean -fd is forbidden)
            await ExecuteGitAsync(canonicalPath, ["reset", "--hard", "HEAD"], workspace.WslDistribution, cancellationToken: cancellationToken);

            if (conflictedFiles.Count > 0)
            {
                _logger.LogWarning("Squash merge conflicted for ForgeTask #{TaskId} with '{BaseBranch}' in {Count} files: {Files}",
                    taskId, baseBranch, conflictedFiles.Count, string.Join(", ", conflictedFiles));
                throw new MergeConflictException(taskId, baseBranch, conflictedFiles, ex.StandardError + "\n" + ex.StandardOutput, innerException: ex);
            }

            throw;
        }

        // 3. Commit squashed changeset
        await ExecuteGitAsync(
            canonicalPath,
            GitCommitIdentityConstants.PrependIdentityConfigArguments("commit", "-m", safeMessage, "--no-verify"),
            workspace.WslDistribution,
            cancellationToken: cancellationToken);

        var revParse = await ExecuteGitAsync(canonicalPath, ["rev-parse", "HEAD"], workspace.WslDistribution, cancellationToken: cancellationToken);
        var squashSha = revParse.StandardOutput.Trim();

        _logger.LogInformation("Squash merge completed for ForgeTask #{TaskId} on '{BaseBranch}' with SHA {Sha}", taskId, baseBranch, squashSha);

        // Worktree Preservation Rule: worktree remains intact until closed transition succeeds
        return squashSha;
    }

    private async Task CleanCollidingTaskMarkdownFilesAsync(
        string canonicalPath,
        string branchName,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        var lsTreeResult = await ExecuteGitAsync(
            canonicalPath,
            ["-c", "core.quotepath=false", "ls-tree", "-r", "--name-only", branchName, "--", TasksRelativePath],
            wslDistribution,
            cancellationToken: cancellationToken);

        var branchTaskPaths = lsTreeResult.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (branchTaskPaths.Count == 0)
        {
            return;
        }

        foreach (var batch in branchTaskPaths.Chunk(CleanBatchSize))
        {
            var args = new List<string>(3 + batch.Length) { "clean", "-fd", "--" };
            args.AddRange(batch);
            await ExecuteGitAsync(canonicalPath, args, wslDistribution, cancellationToken: cancellationToken);
        }
    }

    public static readonly Version GitRelativeWorktreeMinimumVersion = new(2, 45, 0);
    private readonly ConcurrentDictionary<string, Version?> _gitVersionCache = new(StringComparer.OrdinalIgnoreCase);

    private Task<Version?> GetInstalledGitVersionAsync(string workingDirectory, CancellationToken cancellationToken) =>
        GetInstalledGitVersionAsync(workingDirectory, wslDistribution: null, cancellationToken);

    private async Task<Version?> GetInstalledGitVersionAsync(string workingDirectory, string? wslDistribution, CancellationToken cancellationToken)
    {
        var cacheKey = $"{wslDistribution ?? string.Empty}|{workingDirectory}";
        if (_gitVersionCache.TryGetValue(cacheKey, out var cachedVersion))
        {
            return cachedVersion;
        }

        try
        {
            var result = await ExecuteGitAsync(workingDirectory, ["--version"], wslDistribution, cancellationToken: cancellationToken).ConfigureAwait(false);
            var match = System.Text.RegularExpressions.Regex.Match(result.StandardOutput, @"(\d+)\.(\d+)(?:\.(\d+))?");
            if (match.Success)
            {
                var major = int.Parse(match.Groups[1].Value);
                var minor = int.Parse(match.Groups[2].Value);
                var build = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
                var version = new Version(major, minor, build);
                _gitVersionCache[cacheKey] = version;
                return version;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to determine Git version in '{WorkingDirectory}'", workingDirectory);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task ValidateGitVersionAsync(CancellationToken cancellationToken = default)
    {
        var canonicalOrGlobal = AppContext.BaseDirectory;
        var installedVersion = await GetInstalledGitVersionAsync(canonicalOrGlobal, cancellationToken)
            ?? throw new GitPrerequisiteException(
                "Git CLI is not installed or could not be executed to determine its version.");

        if (installedVersion < NightCodeForge.Core.Workflow.ConflictResolutionConstants.MinimumRequiredGitVersion)
        {
            throw new GitPrerequisiteException(
                $"Installed Git version {installedVersion} is older than required minimum {NightCodeForge.Core.Workflow.ConflictResolutionConstants.MinimumRequiredGitVersion}. Please upgrade Git.");
        }
    }

    /// <inheritdoc />
    public async Task<MergeSyncResult> SyncFromBaseBranchAsync(
        Workspace workspace,
        int taskId,
        string baseBranch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);

        var worktreePath = GetWorktreePath(workspace, taskId);
        if (!WorktreeDirectoryExists(worktreePath, workspace))
        {
            await EnsureWorktreeAsync(workspace, taskId, baseBranch, cancellationToken);
        }

        // 1. Check if merge is already in progress (resuming)
        var isMergeInProgress = await IsMergeInProgressAsync(worktreePath, workspace.WslDistribution, cancellationToken);
        if (isMergeInProgress)
        {
            _logger.LogInformation("Resuming existing in-progress merge in worktree '{WorktreePath}' for task #{TaskId}", worktreePath, taskId);
            var unmergedResult = await ExecuteGitAsync(worktreePath, ["diff", "--name-only", "--diff-filter=U"], workspace.WslDistribution, cancellationToken: cancellationToken);
            var unmergedFiles = unmergedResult.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            return new MergeSyncResult(
                Success: false,
                HasConflict: true,
                ConflictedFiles: unmergedFiles,
                MergeCommitSha: null);
        }

        // 2. Precondition: Worktree must be clean if merge is not in progress (ignore dirty submodule working trees)
        var statusCheck = await ExecuteGitAsync(worktreePath, ["status", "--porcelain", GitSubmoduleConstants.IgnoreSubmodulesDirtyArg], workspace.WslDistribution, cancellationToken: cancellationToken);
        if (!string.IsNullOrWhiteSpace(statusCheck.StandardOutput))
        {
            throw new GitCommandException(
                worktreePath,
                ["status", "--porcelain", GitSubmoduleConstants.IgnoreSubmodulesDirtyArg],
                1,
                statusCheck.StandardOutput,
                $"Worktree for task #{taskId} is dirty with uncommitted changes. Cannot synchronize from base branch.");
        }

        // 3. Pull latest base branch in canonical clone / ext4 mirror under workspace lock
        var effectiveBaseBranch = await ResolveEffectiveBaseBranchCoreAsync(worktreePath, workspace, taskId, baseBranch, cancellationToken);
        if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            using var wsLock = await _workspaceLockProvider.AcquireLockAsync(workspace.Id, cancellationToken);
            await (!string.IsNullOrWhiteSpace(workspace.WslDistribution)
                ? _gitMirrorSyncService.PullFromHostAsync(workspace.Ext4MirrorPath, effectiveBaseBranch, workspace.WslDistribution, cancellationToken)
                : _gitMirrorSyncService.PullFromHostAsync(workspace.Ext4MirrorPath, effectiveBaseBranch, cancellationToken));
        }

        // 4. Merge baseBranch into worktree with diff3 conflict style
        try
        {
            var mergeResult = await ExecuteGitAsync(
                worktreePath,
                GitCommitIdentityConstants.PrependIdentityConfigArguments("-c", "merge.conflictStyle=diff3", "merge", "--no-edit", effectiveBaseBranch),
                workspace.WslDistribution,
                cancellationToken: cancellationToken);

            var revParse = await ExecuteGitAsync(worktreePath, ["rev-parse", "HEAD"], workspace.WslDistribution, cancellationToken: cancellationToken);
            var currentSha = revParse.StandardOutput.Trim();

            _logger.LogInformation("Cleanly synchronized feature branch for task #{TaskId} with '{BaseBranch}' (SHA: {Sha})", taskId, effectiveBaseBranch, currentSha);

            return new MergeSyncResult(
                Success: true,
                HasConflict: false,
                ConflictedFiles: Array.Empty<string>(),
                MergeCommitSha: currentSha);
        }
        catch (GitCommandException)
        {
            // Enumerate conflicted files
            var diffResult = await ExecuteGitAsync(worktreePath, ["diff", "--name-only", "--diff-filter=U"], workspace.WslDistribution, cancellationToken: cancellationToken);
            var conflictedFiles = diffResult.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            if (conflictedFiles.Count > 0)
            {
                _logger.LogWarning("Merge conflict detected while synchronizing task #{TaskId} with '{BaseBranch}': {Files}",
                    taskId, baseBranch, string.Join(", ", conflictedFiles));

                return new MergeSyncResult(
                    Success: false,
                    HasConflict: true,
                    ConflictedFiles: conflictedFiles,
                    MergeCommitSha: null);
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async Task<MergeabilityCheckResult> CheckMergeableAsync(
        Workspace workspace,
        int taskId,
        string baseBranch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);

        var canonicalPath = GetCanonicalWorkingPath(workspace);
        var branchName = $"feature/task-{taskId}";

        var baseShaResult = await ExecuteGitAsync(canonicalPath, ["rev-parse", baseBranch], workspace.WslDistribution, cancellationToken: cancellationToken);
        var baseSha = baseShaResult.StandardOutput.Trim();

        var featureShaResult = await ExecuteGitAsync(canonicalPath, ["rev-parse", branchName], workspace.WslDistribution, cancellationToken: cancellationToken);
        var featureSha = featureShaResult.StandardOutput.Trim();

        GitCommandResult? mergeTreeResult = null;
        string mergeTreeOutput = string.Empty;
        bool hasConflict = false;

        try
        {
            mergeTreeResult = await ExecuteGitAsync(
                canonicalPath,
                ["merge-tree", "--write-tree", "--name-only", baseBranch, branchName],
                workspace.WslDistribution,
                cancellationToken: cancellationToken);
            mergeTreeOutput = mergeTreeResult.StandardOutput;
        }
        catch (GitCommandException ex) when (ex.ExitCode == 1)
        {
            hasConflict = true;
            mergeTreeOutput = ex.StandardOutput;
        }

        if (!hasConflict && mergeTreeResult?.ExitCode == 0)
        {
            return new MergeabilityCheckResult(
                IsMergeable: true,
                ConflictedFiles: Array.Empty<string>(),
                BaseBranchSha: baseSha,
                FeatureBranchSha: featureSha);
        }

        if (hasConflict || mergeTreeResult?.ExitCode == 1)
        {
            // Parse structured output: line 0 is tree hash; subsequent lines until empty line are conflicted files
            var lines = mergeTreeOutput
                .Split('\n')
                .Select(l => l.Trim())
                .ToList();

            var conflictedFiles = new List<string>();
            for (int i = 1; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    break;
                }
                conflictedFiles.Add(lines[i]);
            }

            return new MergeabilityCheckResult(
                IsMergeable: false,
                ConflictedFiles: conflictedFiles,
                BaseBranchSha: baseSha,
                FeatureBranchSha: featureSha);
        }

        throw new GitCommandException(
            canonicalPath,
            ["merge-tree", "--write-tree", "--name-only", baseBranch, branchName],
            mergeTreeResult!.ExitCode,
            mergeTreeResult.StandardOutput,
            mergeTreeResult.StandardError);
    }

    /// <inheritdoc />
    public async Task AbortMergeAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var worktreePath = GetWorktreePath(workspace, taskId);
        if (!WorktreeDirectoryExists(worktreePath, workspace)) return;

        if (await IsMergeInProgressAsync(worktreePath, workspace.WslDistribution, cancellationToken))
        {
            _logger.LogInformation("Aborting in-progress merge for task #{TaskId} in '{WorktreePath}'", taskId, worktreePath);
            await ExecuteGitAsync(worktreePath, ["merge", "--abort"], workspace.WslDistribution, cancellationToken: cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<string> GetBranchShaAsync(Workspace workspace, string branchName, CancellationToken cancellationToken = default)
    {
        var canonicalPath = GetCanonicalWorkingPath(workspace);
        var result = await ExecuteGitAsync(canonicalPath, ["rev-parse", branchName], workspace.WslDistribution, cancellationToken: cancellationToken);
        return result.StandardOutput.Trim();
    }

    /// <inheritdoc />
    public async Task ResetCanonicalBranchAsync(Workspace workspace, string baseBranch, string targetSha, CancellationToken cancellationToken = default)
    {
        var canonicalPath = GetCanonicalWorkingPath(workspace);
        await ExecuteGitAsync(canonicalPath, ["checkout", baseBranch], workspace.WslDistribution, cancellationToken: cancellationToken);
        await ExecuteGitAsync(canonicalPath, ["reset", "--hard", targetSha], workspace.WslDistribution, cancellationToken: cancellationToken);
    }

    private async Task<bool> IsMergeInProgressAsync(string worktreePath, string? wslDistribution, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteGitAsync(worktreePath, ["rev-parse", "-q", "--verify", "MERGE_HEAD"], wslDistribution, cancellationToken: cancellationToken);
            return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput);
        }
        catch (GitCommandException)
        {
            return false;
        }
    }


    /// <inheritdoc />
    public Task RevertOrCleanAsync(Workspace workspace, CancellationToken cancellationToken = default)
        => RevertOrCleanAsync(workspace, null, cancellationToken);

    /// <inheritdoc />
    public async Task RevertOrCleanAsync(Workspace workspace, int? taskId, CancellationToken cancellationToken = default)
    {
        var workingPath = GetWorkingPath(workspace, taskId);

        _logger.LogWarning("Reverting and cleaning repository working tree in '{WorkingPath}'", workingPath);

        await ExecuteGitAsync(workingPath, ["reset", "--hard", "HEAD"], workspace.WslDistribution, cancellationToken: cancellationToken);
        await ExecuteGitAsync(workingPath, ["clean", "-fd"], workspace.WslDistribution, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async Task ResetTaskBranchToBaseAsync(
        Workspace workspace,
        int taskId,
        string baseBranch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);

        var canonicalPath = GetCanonicalWorkingPath(workspace);
        var worktreePath = GetWorktreePath(workspace, taskId);
        var branchName = $"feature/task-{taskId}";
        var effectiveBaseBranch = await ResolveEffectiveBaseBranchCoreAsync(canonicalPath, workspace, taskId, baseBranch, cancellationToken);

        _logger.LogInformation("Hard-resetting branch '{BranchName}' to base branch '{BaseBranch}' for task #{TaskId}",
            branchName, effectiveBaseBranch, taskId);

        // 1. Upstream Base Branch Synchronization
        await SanitizeCanonicalWorktreesAsync(canonicalPath, workspace, cancellationToken);

        if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            await (!string.IsNullOrWhiteSpace(workspace.WslDistribution)
                ? _gitMirrorSyncService.PullFromHostAsync(workspace.Ext4MirrorPath, effectiveBaseBranch, workspace.WslDistribution, cancellationToken)
                : _gitMirrorSyncService.PullFromHostAsync(workspace.Ext4MirrorPath, effectiveBaseBranch, cancellationToken));
        }

        var remotesResult = await ExecuteGitAsync(canonicalPath, ["remote"], workspace.WslDistribution, cancellationToken: cancellationToken);
        var remotes = remotesResult.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var primaryRemote = remotes.FirstOrDefault(r => string.Equals(r, "host-origin", StringComparison.OrdinalIgnoreCase))
            ?? remotes.FirstOrDefault(r => string.Equals(r, "origin", StringComparison.OrdinalIgnoreCase));

        string targetResetRef = effectiveBaseBranch;
        if (primaryRemote != null)
        {
            // Upstream remote configured: fetch latest commits from remote base branch and reset to remote ref
            await ExecuteGitAsync(canonicalPath, ["fetch", primaryRemote, effectiveBaseBranch], workspace.WslDistribution, cancellationToken: cancellationToken);
            targetResetRef = $"{primaryRemote}/{effectiveBaseBranch}";
        }

        // 2. Worktree Clean and Reset
        bool isWorktreeRegistered = false;
        try
        {
            var worktreeListResult = await ExecuteGitAsync(canonicalPath, ["worktree", "list", "--porcelain"], workspace.WslDistribution, cancellationToken: cancellationToken);
            isWorktreeRegistered = IsWorktreeActivelyRegistered(worktreeListResult.StandardOutput, worktreePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to list worktrees in '{CanonicalPath}'", canonicalPath);
        }

        bool worktreeExistsOnDisk = WorktreeDirectoryExists(worktreePath, workspace);

        if (isWorktreeRegistered && worktreeExistsOnDisk)
        {
            // Case A: Worktree Exists & Is Registered
            // Spec ordering: Clean and purge untracked files FIRST, then hard reset to base branch ref
            await ExecuteGitAsync(worktreePath, ["reset", "--hard", "HEAD"], workspace.WslDistribution, cancellationToken: cancellationToken);
            await ExecuteGitAsync(worktreePath, ["clean", "-fdx"], workspace.WslDistribution, cancellationToken: cancellationToken);
            await ExecuteGitAsync(worktreePath, ["reset", "--hard", targetResetRef], workspace.WslDistribution, cancellationToken: cancellationToken);

            await HydrateWorktreeSubmodulesAsync(canonicalPath, worktreePath, workspace.WslDistribution, cancellationToken);
            await EnsureWorktreeRelativePathsAsync(workspace, taskId, cancellationToken);
        }
        else
        {
            // Case B: Worktree Does Not Exist or Is Corrupted
            if (worktreeExistsOnDisk)
            {
                await DeleteDirectorySafeAsync(worktreePath, workspace.WslDistribution, cancellationToken);
            }

            GitWorktreeMetadataSanitizer.UnlockWorktreesForTask(canonicalPath, taskId, _pathResolver, _logger, workspace.WslDistribution);

            try
            {
                await ExecuteGitAsync(canonicalPath, ["worktree", "prune"], workspace.WslDistribution, cancellationToken: cancellationToken);
            }
            catch (GitCommandException ex)
            {
                _logger.LogDebug(ex, "Worktree prune failed in '{CanonicalPath}'", canonicalPath);
            }

            await ExecuteGitAsync(canonicalPath, ["branch", "-f", branchName, targetResetRef], workspace.WslDistribution, cancellationToken: cancellationToken);
            await EnsureWorktreeAsync(workspace, taskId, effectiveBaseBranch, cancellationToken);
        }

        // 3. Remote Branch Reconciliation
        foreach (var targetRemote in new[] { "host-origin", "origin" })
        {
            if (remotes.Contains(targetRemote, StringComparer.OrdinalIgnoreCase))
            {
                var lsRemote = await ExecuteGitAsync(canonicalPath, ["ls-remote", "--heads", targetRemote, branchName], workspace.WslDistribution, cancellationToken: cancellationToken);
                if (!string.IsNullOrWhiteSpace(lsRemote.StandardOutput) && lsRemote.StandardOutput.Contains(branchName, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation("Reconciling remote branch '{BranchName}' on '{Remote}' after hard reset", branchName, targetRemote);
                    await ExecuteGitAsync(canonicalPath, ["push", "--force", targetRemote, branchName], workspace.WslDistribution, cancellationToken: cancellationToken);
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task DeleteTaskBranchAsync(
        Workspace workspace,
        int taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var canonicalPath = GetCanonicalWorkingPath(workspace);
        var branchName = $"feature/task-{taskId}";
        var baseBranch = string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch) ? "main" : workspace.DefaultBaseBranch;

        await SanitizeCanonicalWorktreesAsync(canonicalPath, workspace, cancellationToken);

        await DeleteBranchInRepoSafeAsync(canonicalPath, branchName, baseBranch, workspace.WslDistribution, cancellationToken);

        if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath) &&
            !string.Equals(workspace.RepositoryPath, canonicalPath, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(workspace.RepositoryPath))
        {
            await DeleteBranchInRepoSafeAsync(workspace.RepositoryPath, branchName, baseBranch, wslDistribution: null, cancellationToken);
        }
    }

    private async Task DeleteBranchInRepoSafeAsync(
        string repoPath,
        string branchName,
        string fallbackBranch,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        try
        {
            var headRef = await ExecuteGitAsync(repoPath, ["rev-parse", "--abbrev-ref", "HEAD"], wslDistribution, cancellationToken: cancellationToken);
            if (string.Equals(headRef.StandardOutput.Trim(), branchName, StringComparison.OrdinalIgnoreCase))
            {
                await ExecuteGitAsync(repoPath, ["checkout", fallbackBranch], wslDistribution, cancellationToken: cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not inspect or switch HEAD before deleting branch '{BranchName}' in '{RepoPath}'", branchName, repoPath);
        }

        try
        {
            var branchList = await ExecuteGitAsync(repoPath, ["branch", "--list", branchName], wslDistribution, cancellationToken: cancellationToken);
            if (!string.IsNullOrWhiteSpace(branchList.StandardOutput))
            {
                await ExecuteGitAsync(repoPath, ["branch", "-D", branchName], wslDistribution, cancellationToken: cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to delete local branch '{BranchName}' in '{RepoPath}'", branchName, repoPath);
        }
    }

    private string GetWorkingPath(Workspace workspace, int? taskId = null)
    {
        if (taskId.HasValue)
        {
            var wt = GetWorktreePath(workspace, taskId.Value);
            // If in container sandbox or POSIX path or the worktree directory actually exists, use it
            if (workspace.ExecutionMode == ExecutionMode.ContainerSandbox || IsPosixPath(wt) || WorktreeDirectoryExists(wt, workspace))
            {
                return wt;
            }
        }

        return GetCanonicalWorkingPath(workspace);
    }

    private string GetCanonicalWorkingPath(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        if (workspace.ExecutionMode == ExecutionMode.ContainerSandbox && !string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            return workspace.Ext4MirrorPath;
        }

        if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            if (Directory.Exists(workspace.Ext4MirrorPath))
            {
                return workspace.Ext4MirrorPath;
            }

            if (IsWindows)
            {
                var checkPath = WslPathConverter.IsWslUncPath(workspace.Ext4MirrorPath)
                    ? workspace.Ext4MirrorPath
                    : ToWslUncPathOrThrow(workspace.Ext4MirrorPath, workspace.WslDistribution);

                if (Directory.Exists(checkPath))
                {
                    return workspace.Ext4MirrorPath;
                }

                var uncRoot = Path.GetPathRoot(checkPath);
                if (string.IsNullOrWhiteSpace(uncRoot) || !Directory.Exists(uncRoot))
                {
                    var effectiveDistro = workspace.WslDistribution;
                    var linuxTarget = workspace.Ext4MirrorPath;
                    if (WslPathConverter.TryExtractWslUnc(workspace.Ext4MirrorPath, out var uncDistro, out var uncLinuxPath))
                    {
                        if (!string.IsNullOrWhiteSpace(uncDistro))
                        {
                            effectiveDistro = uncDistro;
                        }

                        linuxTarget = uncLinuxPath;
                    }

                    if (TryCheckWslDirectoryViaTestD(linuxTarget, effectiveDistro))
                    {
                        return workspace.Ext4MirrorPath;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(workspace.RepositoryPath) && Directory.Exists(workspace.RepositoryPath))
        {
            return workspace.RepositoryPath;
        }

        throw new DirectoryNotFoundException(
            $"Neither workspace RepositoryPath '{workspace.RepositoryPath}' nor Ext4MirrorPath '{workspace.Ext4MirrorPath}' exists.");
    }

    private static string SanitizeMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Automated commit";
        }

        return message
            .Replace("\r\n", " ")
            .Replace('\n', ' ')
            .Trim();
    }

    private static readonly string[] RequiredWorktreeExcludeEntries =
    [
        "task-*/",
        $"{SandboxScopeDescriptor.VerifyWorktreeDirectoryName}/",
        "wt/",
        "TestResults/",
        "*.trx",
        "coverage.cobertura.xml"
    ];

    private static readonly System.Text.UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private async Task EnsureWorktreeExcludedAsync(string canonicalPath, string? wslDistribution, CancellationToken cancellationToken)
    {
        try
        {
            // If canonicalPath is in WSL without UNC, resolve UNC path if possible
            string targetCanonical = canonicalPath;
            if (WslPathConverter.IsWindowsHostPosixPath(canonicalPath))
            {
                targetCanonical = ToWslUncPathOrThrow(canonicalPath, wslDistribution);
            }

            var result = await ExecuteGitAsync(canonicalPath, ["rev-parse", "--git-path", "info/exclude"], wslDistribution, cancellationToken: cancellationToken);
            var excludeRelOrAbs = result.StandardOutput.Trim();
            if (string.IsNullOrWhiteSpace(excludeRelOrAbs))
            {
                return;
            }

            var excludePath = WslPathConverter.IsWindowsHostPosixPath(excludeRelOrAbs)
                ? ResolveHostAccessiblePath(excludeRelOrAbs, wslDistribution)
                : (Path.IsPathRooted(excludeRelOrAbs)
                    ? excludeRelOrAbs
                    : Path.Combine(targetCanonical, excludeRelOrAbs.Replace('/', Path.DirectorySeparatorChar)));

            if (File.Exists(excludePath))
            {
                var content = await File.ReadAllTextAsync(excludePath, cancellationToken);
                var existingEntries = content
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.Ordinal);

                var missingEntries = RequiredWorktreeExcludeEntries
                    .Where(entry => entry == "task-*/"
                        ? !existingEntries.Contains("task-*/") && !existingEntries.Contains("task-*")
                        : !existingEntries.Contains(entry))
                    .ToList();

                if (missingEntries.Count > 0)
                {
                    var prefix = content.Length > 0 && !content.EndsWith('\n') ? "\n" : string.Empty;
                    var appendPayload = prefix + string.Join('\n', missingEntries) + "\n";
                    await File.AppendAllTextAsync(excludePath, appendPayload, Utf8NoBom, cancellationToken);
                }
            }
            else if (Directory.Exists(targetCanonical))
            {
                var dir = Path.GetDirectoryName(excludePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var initialPayload = string.Join('\n', RequiredWorktreeExcludeEntries) + "\n";
                await File.WriteAllTextAsync(excludePath, initialPayload, Utf8NoBom, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to update git info/exclude in '{CanonicalPath}'", canonicalPath);
        }
    }

    private async Task SanitizeCanonicalWorktreesAsync(string canonicalPath, Workspace workspace, CancellationToken cancellationToken)
    {
        var gitVersion = await GetInstalledGitVersionAsync(canonicalPath, workspace.WslDistribution, cancellationToken).ConfigureAwait(false);
        bool? supportsRelativeWorktrees = gitVersion is not null
            ? gitVersion >= GitRelativeWorktreeMinimumVersion
            : null;

        string? worktreesRootPath = null;
        if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            var mirrorDirName = Path.GetFileName(workspace.Ext4MirrorPath.TrimEnd('/', '\\'));
            if (!GitWorktreeMetadataSanitizer.IsSiblingCanonicalDirName(mirrorDirName))
            {
                worktreesRootPath = !string.IsNullOrWhiteSpace(workspace.WslDistribution)
                    ? _pathResolver.GetAgentWorkspaceRootPath(workspace.Id, workspace.WslDistribution)
                    : _pathResolver.GetAgentWorkspaceRootPath(workspace.Id);
            }
        }

        GitWorktreeMetadataSanitizer.Sanitize(
            canonicalPath,
            _pathResolver,
            _logger,
            supportsRelativeWorktrees,
            worktreesRootPath,
            workspace.WslDistribution);
    }

    private static bool IsWorktreeActivelyRegistered(string porcelainOutput, string worktreePath)
    {
        if (string.IsNullOrWhiteSpace(porcelainOutput))
        {
            return false;
        }

        var normTarget = worktreePath.Replace('\\', '/').TrimEnd('/');
        string? currentPath = null;
        bool currentIsPrunable = false;

        foreach (var rawLine in porcelainOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                if (currentPath != null &&
                    !currentIsPrunable &&
                    currentPath.Equals(normTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                currentPath = null;
                currentIsPrunable = false;
                continue;
            }

            if (line.StartsWith("worktree ", StringComparison.OrdinalIgnoreCase))
            {
                currentPath = line[9..].Trim().Replace('\\', '/').TrimEnd('/');
                currentIsPrunable = false;
            }
            else if (line.StartsWith("prunable", StringComparison.OrdinalIgnoreCase))
            {
                currentIsPrunable = true;
            }
        }

        return currentPath != null &&
               !currentIsPrunable &&
               currentPath.Equals(normTarget, StringComparison.OrdinalIgnoreCase);
    }

    private string ResolveHostAccessiblePath(string path, string? wslDistribution = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (WslPathConverter.IsWindowsHostPosixPath(path))
        {
            return ToWslUncPathOrThrow(path, wslDistribution);
        }
        return path;
    }

    private string ToWslUncPathOrThrow(string posixPath, string? wslDistribution = null)
    {
        var distro = !string.IsNullOrWhiteSpace(wslDistribution)
            ? wslDistribution.Trim()
            : _wslMetadataService.GetDefaultDistributionName();
        if (string.IsNullOrWhiteSpace(distro))
        {
            throw new WslDistributionUnavailableException(posixPath);
        }
        var user = !string.IsNullOrWhiteSpace(wslDistribution)
            ? _wslMetadataService.GetDefaultUserName(distro)
            : _wslMetadataService.GetDefaultUserName();
        return WslPathConverter.ToWslUncPath(posixPath, distro, user);
    }

    private const char PosixRootPathPrefix = '/';

    /// <summary>
    /// A rooted POSIX path is only foreign (WSL/container) when the host is Windows.
    /// On Linux/macOS every absolute path starts with '/', so it carries no information.
    /// </summary>
    public static bool IsForeignPosixPath(string? path, bool isWindowsHost) =>
        isWindowsHost && !string.IsNullOrEmpty(path) && path[0] == PosixRootPathPrefix;

    private static bool IsPosixPath(string path) =>
        IsForeignPosixPath(path, RuntimeInformation.IsOSPlatform(OSPlatform.Windows));

    private bool WorktreeDirectoryExists(string worktreePath, Workspace workspace)
    {
        if (string.IsNullOrWhiteSpace(worktreePath))
        {
            return false;
        }

        var isWindows = IsWindows;
        if (!isWindows && (worktreePath == "~" || worktreePath.StartsWith("~/", StringComparison.Ordinal) || worktreePath.StartsWith("~\\", StringComparison.Ordinal)))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                var rel = worktreePath.Length > 1 ? worktreePath[1..].TrimStart('/', '\\') : string.Empty;
                var expanded = string.IsNullOrEmpty(rel) ? userProfile : Path.Combine(userProfile, rel);
                return DirectoryExists(expanded);
            }
        }

        if (DirectoryExists(worktreePath))
        {
            return true;
        }

        if (isWindows && (worktreePath.StartsWith('/') || worktreePath.StartsWith('~')))
        {
            try
            {
                var hostPath = ResolveHostAccessiblePath(worktreePath, workspace.WslDistribution);
                if (!string.Equals(hostPath, worktreePath, StringComparison.OrdinalIgnoreCase))
                {
                    if (DirectoryExists(hostPath))
                    {
                        return true;
                    }

                    var uncRoot = Path.GetPathRoot(hostPath);
                    if (!string.IsNullOrWhiteSpace(uncRoot) && DirectoryExists(uncRoot))
                    {
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to resolve host-accessible path for worktree '{WorktreePath}'", worktreePath);
            }

            return TryCheckWslDirectoryViaTestD(worktreePath, workspace.WslDistribution);
        }

        return false;
    }

    private bool TryCheckWslDirectoryViaTestD(string worktreePath, string? wslDistribution)
    {
        try
        {
            var distro = !string.IsNullOrWhiteSpace(wslDistribution)
                ? wslDistribution.Trim()
                : _wslMetadataService.GetDefaultDistributionName();
            if (string.IsNullOrWhiteSpace(distro))
            {
                distro = _pathResolver.GetWslDistributionName();
            }

            if (string.IsNullOrWhiteSpace(distro))
            {
                return false;
            }

            var targetLinuxPath = worktreePath.Trim();
            if (WslPathConverter.TryExtractWslUnc(targetLinuxPath, out var uncDistro, out var uncLinux))
            {
                if (!string.IsNullOrWhiteSpace(uncDistro))
                {
                    distro = uncDistro;
                }

                targetLinuxPath = uncLinux;
            }
            else if (targetLinuxPath == "~" || targetLinuxPath.StartsWith("~/", StringComparison.Ordinal) || targetLinuxPath.StartsWith("~\\", StringComparison.Ordinal))
            {
                var user = !string.IsNullOrWhiteSpace(wslDistribution)
                    ? _wslMetadataService.GetDefaultUserName(distro)
                    : _wslMetadataService.GetDefaultUserName();
                if (string.IsNullOrWhiteSpace(user))
                {
                    user = _pathResolver.GetWslUserName(distro);
                }

                if (string.IsNullOrWhiteSpace(user))
                {
                    return false;
                }

                targetLinuxPath = Core.Execution.WslHomePathHelper.ExpandPosixTilde(targetLinuxPath, user);
            }

            var spec = new ProcessStartSpec
            {
                FileName = "wsl.exe",
                ArgumentList = ["-d", distro, "--", "test", "-d", targetLinuxPath],
                TimeoutSeconds = 5
            };

            var result = _processRunner.Run(spec);
            return result is { ExitCode: 0 };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "WSL test -d fallback check failed for '{WorktreePath}'", worktreePath);
            return false;
        }
    }

    private string ResolveTempIndexPath(string worktreePath, int taskId)
    {
        var isWsl = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
            (worktreePath.StartsWith('/') || worktreePath.StartsWith('~') || WslPathConverter.IsWslUncPath(worktreePath));

        if (isWsl || (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && worktreePath.StartsWith('/')))
        {
            return $"/tmp/ncf_diff_{taskId}_{Guid.NewGuid():N}.index";
        }

        return Path.Combine(Path.GetTempPath(), $"ncf_diff_{taskId}_{Guid.NewGuid():N}.index");
    }

    private async Task<string> ResolveMergeBaseAsync(string worktreePath, string baseBranch, string? wslDistribution, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteGitAsync(worktreePath, ["merge-base", baseBranch, "HEAD"], wslDistribution, cancellationToken: cancellationToken);
            var sha = result.StandardOutput.Trim();
            if (!string.IsNullOrWhiteSpace(sha))
            {
                return sha;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve merge-base against '{BaseBranch}' in '{WorktreePath}'; using base branch directly", baseBranch, worktreePath);
        }

        return baseBranch;
    }

    private async Task<string> ResolveEffectiveBaseBranchCoreAsync(
        string workingDir,
        Workspace workspace,
        int taskId,
        string baseBranch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workingDir) ||
            string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch) ||
            string.Equals(baseBranch, workspace.DefaultBaseBranch, StringComparison.OrdinalIgnoreCase))
        {
            return baseBranch;
        }

        var effectiveBaseBranch = baseBranch;
        var baseExists = await CheckRefExistsAsync(workingDir, effectiveBaseBranch, workspace.WslDistribution, cancellationToken);
        if (!baseExists)
        {
            var defaultExists = await CheckRefExistsAsync(workingDir, workspace.DefaultBaseBranch, workspace.WslDistribution, cancellationToken);
            if (defaultExists)
            {
                _logger.LogWarning(
                    "ForgeTask #{TaskId} specifies base branch '{BaseBranch}', which does not exist in '{WorkingDir}'. Falling back to workspace default base branch '{DefaultBaseBranch}'.",
                    taskId, baseBranch, workingDir, workspace.DefaultBaseBranch);
                effectiveBaseBranch = workspace.DefaultBaseBranch;
            }
        }

        return effectiveBaseBranch;
    }

    private async Task<bool> CheckRefExistsAsync(string workingDir, string refName, string? wslDistribution, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workingDir) || string.IsNullOrWhiteSpace(refName))
        {
            return false;
        }

        try
        {
            var result = await ExecuteGitAsync(workingDir, ["rev-parse", "-q", "--verify", refName], wslDistribution, cancellationToken: cancellationToken);
            return result != null && result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to verify ref '{RefName}' in '{WorkingDir}'", refName, workingDir);
            return false;
        }
    }

    private async Task<GitCommandResult> ExecuteWithIsolatedIndexAsync(
        string worktreePath,
        int taskId,
        string[] gitArgs,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        var tempIndex = ResolveTempIndexPath(worktreePath, taskId);
        try
        {
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = tempIndex };

            // 1. Initialize temp index from HEAD refs without touching .git/index
            await ExecuteGitAsync(
                worktreePath,
                ["read-tree", "HEAD"],
                wslDistribution,
                timeoutSeconds: null,
                environmentVariables: env,
                cancellationToken: cancellationToken);

            // 2. Register untracked files into the temporary index only.
            // Do not pass :(exclude) pathspecs to `git add`: Git rejects negative pathspecs
            // whose literal prefix (e.g. `TestResults`, `bin`, `obj`) matches an existing
            // .gitignore'd path with exit code 1. Plain `git add -N -- .` skips ignored
            // paths cleanly, and `git diff` applies GitDiffConstants.ExclusionPathspecs.
            await ExecuteGitAsync(
                worktreePath,
                ["add", "-N", "--", "."],
                wslDistribution,
                timeoutSeconds: null,
                environmentVariables: env,
                cancellationToken: cancellationToken);

            // 3. Diff comparing base target with working tree via the temporary index
            return await ExecuteGitAsync(
                worktreePath,
                gitArgs,
                wslDistribution,
                timeoutSeconds: null,
                environmentVariables: env,
                cancellationToken: cancellationToken);
        }
        catch (DirectoryNotFoundException dex)
        {
            throw new WorktreeNotFoundException(taskId, worktreePath, dex);
        }
        finally
        {
            await DeleteTempIndexSafeAsync(tempIndex, wslDistribution, CancellationToken.None);
        }
    }

    private async Task DeleteTempIndexSafeAsync(string tempIndex, string? wslDistribution, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tempIndex)) return;

        try
        {
            if (File.Exists(tempIndex))
            {
                File.Delete(tempIndex);
                return;
            }

            var hostPath = ResolveHostAccessiblePath(tempIndex, wslDistribution);
            if (!string.Equals(hostPath, tempIndex, StringComparison.OrdinalIgnoreCase) && File.Exists(hostPath))
            {
                File.Delete(hostPath);
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete temp index via file API at '{TempIndex}'", tempIndex);
        }

        if (WslPathConverter.IsWindowsHostPosixPath(tempIndex))
        {
            try
            {
                var distro = !string.IsNullOrWhiteSpace(wslDistribution)
                    ? wslDistribution.Trim()
                    : _wslMetadataService.GetDefaultDistributionName();
                if (string.IsNullOrWhiteSpace(distro))
                {
                    distro = _pathResolver.GetWslDistributionName();
                }

                if (string.IsNullOrWhiteSpace(distro))
                {
                    _logger.LogWarning("Cannot remove temp index '{TempIndex}' in WSL: No WSL distribution name resolved.", tempIndex);
                    return;
                }

                var spec = new ProcessStartSpec
                {
                    FileName = "wsl.exe",
                    ArgumentList = ["-d", distro, "--exec", "rm", "-f", tempIndex],
                    TimeoutSeconds = 5
                };

                var result = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
                if (result.ExitCode != 0)
                {
                    _logger.LogWarning("Failed to remove temp index in WSL at '{TempIndex}'. Exit code: {ExitCode}. Stderr: {StdErr}",
                        tempIndex, result.ExitCode, result.StandardError);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove temp index in WSL at '{TempIndex}'", tempIndex);
            }
        }
    }

    private async Task DeleteDirectorySafeAsync(string path, string? wslDistribution, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var isWslTarget = isWindows && (path.StartsWith('/') || path.StartsWith('~') || WslPathConverter.IsWslUncPath(path));

        if (isWslTarget)
        {
            try
            {
                string? distro;
                string targetLinuxPath;

                if (WslPathConverter.TryExtractWslUnc(path, out var uncDistro, out var uncLinuxPath))
                {
                    distro = !string.IsNullOrWhiteSpace(uncDistro) ? uncDistro.Trim() : null;
                    targetLinuxPath = uncLinuxPath;
                }
                else
                {
                    distro = null;
                    targetLinuxPath = path.Trim();
                }

                if (string.IsNullOrWhiteSpace(distro))
                {
                    distro = !string.IsNullOrWhiteSpace(wslDistribution)
                        ? wslDistribution.Trim()
                        : _wslMetadataService.GetDefaultDistributionName();
                    if (string.IsNullOrWhiteSpace(distro))
                    {
                        distro = _pathResolver.GetWslDistributionName();
                    }
                }

                if (string.IsNullOrWhiteSpace(distro))
                {
                    _logger.LogWarning("Cannot remove directory '{Path}' in WSL: No WSL distribution name resolved.", path);
                    return;
                }

                if (targetLinuxPath == "~" || targetLinuxPath.StartsWith("~/", StringComparison.Ordinal) || targetLinuxPath.StartsWith("~\\", StringComparison.Ordinal))
                {
                    var user = !string.IsNullOrWhiteSpace(wslDistribution)
                        ? _wslMetadataService.GetDefaultUserName(distro)
                        : _wslMetadataService.GetDefaultUserName();
                    if (string.IsNullOrWhiteSpace(user))
                    {
                        user = _pathResolver.GetWslUserName(distro);
                    }

                    if (string.IsNullOrWhiteSpace(user))
                    {
                        _logger.LogWarning("Cannot remove tilde directory '{Path}' in WSL: No WSL user name resolved.", path);
                        return;
                    }

                    targetLinuxPath = Core.Execution.WslHomePathHelper.ExpandPosixTilde(targetLinuxPath, user);
                }

                if (IsUnsafeWslDeletionTarget(targetLinuxPath))
                {
                    _logger.LogWarning("Refusing unsafe WSL rm -rf target '{TargetPath}'.", targetLinuxPath);
                    return;
                }

                var spec = new ProcessStartSpec
                {
                    FileName = "wsl.exe",
                    ArgumentList = ["-d", distro, "-u", "root", "--", "rm", "-rf", targetLinuxPath],
                    TimeoutSeconds = 30
                };

                var result = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
                if (result.ExitCode != 0)
                {
                    _logger.LogWarning("Failed to remove directory in WSL at '{Path}'. Exit code: {ExitCode}. Stderr: {StdErr}",
                        targetLinuxPath, result.ExitCode, result.StandardError);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to remove directory in WSL at '{Path}'", path);
            }

            return;
        }

        var hostPath = ResolveHostAccessiblePath(path, wslDistribution);
        await DirectoryCleanupHelper.DeleteDirectoryWithReadOnlyClearAndRetryAsync(hostPath, _logger, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static bool IsUnsafeWslDeletionTarget(string? targetLinuxPath)
    {
        if (string.IsNullOrWhiteSpace(targetLinuxPath))
        {
            return true;
        }

        var normalized = targetLinuxPath.Trim().Replace('\\', '/');
        var trimmed = normalized.TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed) || !trimmed.StartsWith('/'))
        {
            return true;
        }

        if (trimmed is "/" or "/home" ||
            string.Equals(trimmed, Core.Execution.WslHomePathHelper.RootHomeDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || segments.Any(s => s == ".."))
        {
            return true;
        }

        // Refuse direct user home directories (/home/<user>) so "~" cannot wipe an entire WSL home.
        if (segments.Length == 2 && string.Equals(segments[0], "home", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private Task<GitCommandResult> ExecuteGitAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        string? wslDistribution,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(wslDistribution))
        {
            return _gitCliRunner.ExecuteAsync(
                workingDirectory,
                argumentsList,
                timeoutSeconds,
                environmentVariables,
                wslDistribution.Trim(),
                cancellationToken);
        }

        return environmentVariables != null
            ? _gitCliRunner.ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, environmentVariables, cancellationToken)
            : _gitCliRunner.ExecuteAsync(workingDirectory, argumentsList, timeoutSeconds, cancellationToken);
    }

    private static string[] BuildDiffArgs(string revisionRange, bool isStat = false)
    {
        var args = new List<string> { "diff", GitSubmoduleConstants.IgnoreSubmodulesDirtyArg, revisionRange };
        if (isStat)
        {
            args.Add($"--stat={GitDiffConstants.DefaultStatWidth},{GitDiffConstants.DefaultStatNameWidth}");
        }
        else
        {
            args.Add("-U2");
        }

        args.Add("--");
        args.Add(".");
        args.AddRange(GitDiffConstants.ExclusionPathspecs);
        return args.ToArray();
    }

    private static string FormatStatOutput(string rawOutput, int maxFiles = GitDiffConstants.DefaultMaxStatFiles)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return GitDiffConstants.NoChanges;
        }

        var lines = rawOutput.Split('\n', StringSplitOptions.TrimEntries)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        if (lines.Count == 0)
        {
            return GitDiffConstants.NoChanges;
        }

        if (lines.Count == 1 && lines[0].Contains("0 files changed", StringComparison.OrdinalIgnoreCase))
        {
            return GitDiffConstants.NoChanges;
        }

        if (lines.Count <= 1)
        {
            return rawOutput.Trim();
        }

        var summaryLine = lines[^1];
        var fileLines = lines.Take(lines.Count - 1).ToList();

        if (fileLines.Count <= maxFiles)
        {
            return rawOutput.Trim();
        }

        var kept = fileLines.Take(maxFiles);
        int remaining = fileLines.Count - maxFiles;
        return string.Join("\n", kept.Append($" ... and {remaining} more files").Append(summaryLine)).Trim();
    }
}

