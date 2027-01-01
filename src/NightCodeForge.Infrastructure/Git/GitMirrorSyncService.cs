using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Infrastructure.Git;

/// <summary>
/// Manages Ext4 workspace repository mirroring to eliminate Windows/WSL2 9p filesystem latency traps.
/// Manages local remote push/fetch synchronization, updateInstead configuration, and dirty tree fallback branches.
/// </summary>
public class GitMirrorSyncService : IGitMirrorSyncService
{
    private const string GitAttributesFileName = ".gitattributes";
    private const string EditorConfigFileName = ".editorconfig";
    private const string GitIgnoreFileName = ".gitignore";
    private const string HostHygieneCommitMessage = "chore: configure cross-platform Git hygiene for NightCodeForge";
    private const string WslExecutable = "wsl.exe";
    private const string WslRootUser = "root";
    private const string LocalHeadsRefPrefix = "refs/heads/";
    private const string ForEachRefFormatArg = "--format=%(refname:short)";
    private const int WslDirectoryProbeTimeoutSeconds = 5;
    private const int WslDirectoryDeleteTimeoutSeconds = 30;

    private readonly IGitCliRunner _gitCliRunner;
    private readonly IGitAlertNotifier _alertNotifier;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly GitMirrorOptions _options;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<GitMirrorSyncService> _logger;

    public GitMirrorSyncService(
        IGitCliRunner gitCliRunner,
        IGitAlertNotifier alertNotifier,
        IWorkspacePathResolver pathResolver,
        IWslMetadataService wslMetadataService,
        IOptions<GitMirrorOptions> options,
        IOptionsMonitor<SecurityOptions> securityOptions,
        IProcessRunner processRunner,
        ILogger<GitMirrorSyncService> logger)
    {
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _alertNotifier = alertNotifier ?? throw new ArgumentNullException(nameof(alertNotifier));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentException("Options value cannot be null.", nameof(options));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal bool? IsWindowsOverride { get; set; }

    /// <inheritdoc />
    public async Task ConfigureHostRepositoryAsync(string hostRepoPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostRepoPath);

        if (!Directory.Exists(hostRepoPath))
        {
            throw new DirectoryNotFoundException($"Host repository path '{hostRepoPath}' does not exist.");
        }

        _logger.LogInformation("Configuring receive.denyCurrentBranch updateInstead on host repository '{HostRepoPath}'", hostRepoPath);

        // Allows git push to update currently checked-out branch if working tree is clean
        await _gitCliRunner.ExecuteAsync(
            hostRepoPath,
            ["config", "receive.denyCurrentBranch", "updateInstead"],
            cancellationToken: cancellationToken);

        if (IsWindowsOverride ?? OperatingSystem.IsWindows())
        {
            await _gitCliRunner.ExecuteAsync(
                hostRepoPath,
                ["config", "core.filemode", "false"],
                cancellationToken: cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<HostGitHygieneResult> ApplyHostGitHygieneAsync(
        string hostRepoPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostRepoPath);

        if (!Directory.Exists(hostRepoPath))
        {
            throw new DirectoryNotFoundException($"Host repository path '{hostRepoPath}' does not exist.");
        }

        // Inspect staged index entries BEFORE modifying or staging anything
        IReadOnlyList<string> preExistingStagedFiles;
        try
        {
            var stagedResult = await _gitCliRunner.ExecuteAsync(
                hostRepoPath,
                GitSubmoduleHelper.PrependNoFsMonitor("diff", "--cached", "--name-only"),
                cancellationToken: cancellationToken);

            preExistingStagedFiles = stagedResult.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (GitCommandException ex)
        {
            _logger.LogWarning(ex, "Failed to inspect staged Git index entries in '{HostRepoPath}' before applying hygiene.", hostRepoPath);
            throw;
        }

        var warnings = new List<string>();

        var autoCrlfConfigured = false;
        try
        {
            await _gitCliRunner.ExecuteAsync(
                hostRepoPath,
                ["config", "--local", "core.autocrlf", "false"],
                cancellationToken: cancellationToken);
            autoCrlfConfigured = true;
            _logger.LogInformation("Configured git config --local core.autocrlf false on '{HostRepoPath}'", hostRepoPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var details = ex is GitCommandException gex && !string.IsNullOrWhiteSpace(gex.StandardError)
                ? gex.StandardError.Trim()
                : ex.Message;
            _logger.LogWarning(ex, "Failed to configure core.autocrlf false in '{HostRepoPath}'", hostRepoPath);
            warnings.Add($"Failed to configure local 'core.autocrlf false': {details}.");
        }

        var modifiedFiles = new List<string>();
        if (await EnsureGitIgnoreEntriesAsync(hostRepoPath, warnings, cancellationToken))
        {
            modifiedFiles.Add(GitIgnoreFileName);
        }

        if (await EnsureGitAttributesAsync(hostRepoPath, warnings, cancellationToken))
        {
            modifiedFiles.Add(GitAttributesFileName);
        }

        if (await EnsureEditorConfigAsync(hostRepoPath, warnings, cancellationToken))
        {
            modifiedFiles.Add(EditorConfigFileName);
        }

        if (modifiedFiles.Count == 0)
        {
            return new HostGitHygieneResult(
                AutoCrlfConfigured: autoCrlfConfigured,
                ModifiedFiles: modifiedFiles,
                CommitCreated: false,
                WarningMessage: FormatWarnings(warnings));
        }

        if (preExistingStagedFiles.Count > 0)
        {
            var skipMessage =
                $"Updated host Git hygiene files ({string.Join(", ", modifiedFiles)}) on disk, but skipped auto-commit because staged changes already exist in the Git index ({string.Join(", ", preExistingStagedFiles)}). Please review and commit them manually.";
            _logger.LogWarning("{WarningMessage}", skipMessage);
            warnings.Add(skipMessage);
            return new HostGitHygieneResult(
                AutoCrlfConfigured: autoCrlfConfigured,
                ModifiedFiles: modifiedFiles,
                CommitCreated: false,
                WarningMessage: FormatWarnings(warnings));
        }

        try
        {
            await _gitCliRunner.ExecuteAsync(
                hostRepoPath,
                ["add", "--", ..modifiedFiles],
                cancellationToken: cancellationToken);

            var commitArgs = GitCommitIdentityConstants.PrependIdentityConfigArguments(
                "commit",
                "-m",
                HostHygieneCommitMessage);

            await _gitCliRunner.ExecuteAsync(
                hostRepoPath,
                commitArgs,
                cancellationToken: cancellationToken);

            _logger.LogInformation("Created single host Git hygiene commit for [{Files}] in '{HostRepoPath}'",
                string.Join(", ", modifiedFiles), hostRepoPath);

            return new HostGitHygieneResult(
                AutoCrlfConfigured: autoCrlfConfigured,
                ModifiedFiles: modifiedFiles,
                CommitCreated: true,
                WarningMessage: FormatWarnings(warnings));
        }
        catch (GitCommandException commitEx)
        {
            var details = string.IsNullOrWhiteSpace(commitEx.StandardError)
                ? commitEx.Message
                : commitEx.StandardError.Trim();

            _logger.LogWarning(
                commitEx,
                "Failed to create host Git hygiene commit for [{Files}] in '{HostRepoPath}': {Error}",
                string.Join(", ", modifiedFiles), hostRepoPath, details);

            await TryUnstageFilesAsync(hostRepoPath, modifiedFiles, cancellationToken);
            warnings.Add($"Updated host Git hygiene files ({string.Join(", ", modifiedFiles)}), but creating the hygiene commit failed: {details}. Please review and commit them manually.");

            return new HostGitHygieneResult(
                AutoCrlfConfigured: autoCrlfConfigured,
                ModifiedFiles: modifiedFiles,
                CommitCreated: false,
                WarningMessage: FormatWarnings(warnings));
        }
    }

    private static string? FormatWarnings(List<string> warnings) =>
        warnings.Count > 0 ? string.Join(" ", warnings) : null;

    private async Task TryUnstageFilesAsync(
        string hostRepoPath,
        IReadOnlyList<string> files,
        CancellationToken cancellationToken)
    {
        if (files.Count == 0)
        {
            return;
        }

        try
        {
            await _gitCliRunner.ExecuteAsync(
                hostRepoPath,
                ["reset", "--", ..files],
                cancellationToken: cancellationToken);
        }
        catch (GitCommandException resetEx)
        {
            _logger.LogDebug(resetEx, "git reset failed while unstaging hygiene files in '{HostRepoPath}'; trying git rm --cached.", hostRepoPath);
            try
            {
                await _gitCliRunner.ExecuteAsync(
                    hostRepoPath,
                    ["rm", "--cached", "--ignore-unmatch", "--", ..files],
                    cancellationToken: cancellationToken);
            }
            catch (GitCommandException rmEx)
            {
                _logger.LogDebug(rmEx, "Could not unstage hygiene files after commit failure in '{HostRepoPath}'.", hostRepoPath);
            }
        }
    }

    private async Task<bool> EnsureGitAttributesAsync(string repoPath, List<string> warnings, CancellationToken cancellationToken)
    {
        try
        {
            var gitattributesPath = Path.Combine(repoPath, GitAttributesFileName);
            if (File.Exists(gitattributesPath))
            {
                var content = await File.ReadAllTextAsync(gitattributesPath, cancellationToken);
                if (!content.Contains("eol=lf", StringComparison.OrdinalIgnoreCase))
                {
                    var textToAppend = "\n# NightCodeForge line ending normalization for cross-platform Windows / WSL2 compatibility\n* text=auto eol=lf\n";
                    await File.AppendAllTextAsync(gitattributesPath, textToAppend, cancellationToken);
                    _logger.LogInformation("Appended LF normalization entries to '{GitAttributesPath}'", gitattributesPath);
                    return true;
                }

                return false;
            }

            var initialContent = "# NightCodeForge line ending normalization for cross-platform Windows / WSL2 compatibility\n* text=auto eol=lf\n";
            await File.WriteAllTextAsync(gitattributesPath, initialContent, cancellationToken);
            _logger.LogInformation("Created '{GitAttributesPath}' with LF normalization", gitattributesPath);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to ensure .gitattributes entries in '{RepoPath}'", repoPath);
            warnings.Add($"Failed to update {GitAttributesFileName}: {ex.Message}.");
            return false;
        }
    }

    private Task<bool> EnsureEditorConfigAsync(string repoPath, List<string> warnings, CancellationToken cancellationToken) =>
        EnsurePreparedFileAsync(repoPath, EditorConfigFileName, EditorConfigPreparer.Prepare, warnings, cancellationToken);

    private Task<bool> EnsureGitIgnoreEntriesAsync(string repoPath, List<string> warnings, CancellationToken cancellationToken) =>
        EnsurePreparedFileAsync(repoPath, GitIgnoreFileName, GitignorePreparer.Prepare, warnings, cancellationToken);

    private async Task<bool> EnsurePreparedFileAsync(
        string repoPath,
        string fileName,
        Func<string?, string> prepareContent,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            var filePath = Path.Combine(repoPath, fileName);
            var existingContent = File.Exists(filePath)
                ? await File.ReadAllTextAsync(filePath, cancellationToken)
                : null;

            var updatedContent = prepareContent(existingContent);
            if (string.Equals(existingContent?.Replace("\r\n", "\n"), updatedContent.Replace("\r\n", "\n"), StringComparison.Ordinal))
            {
                return false;
            }

            await File.WriteAllTextAsync(filePath, updatedContent, cancellationToken);
            _logger.LogInformation("Configured {FileName} in '{RepoPath}'", fileName, repoPath);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to ensure {FileName} entries in '{RepoPath}'", fileName, repoPath);
            warnings.Add($"Failed to update {fileName}: {ex.Message}.");
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<string> InitializeMirrorAsync(
        Workspace workspace,
        string mirrorDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace.RepositoryPath);

        var targetMirrorDir = !string.IsNullOrWhiteSpace(mirrorDirectory)
            ? mirrorDirectory
            : (!string.IsNullOrWhiteSpace(workspace.WslDistribution)
                ? _pathResolver.GetAgentWorkingClonePath(workspace.Id, workspace.WslDistribution)
                : _pathResolver.GetAgentWorkingClonePath(workspace.Id));

        ArgumentException.ThrowIfNullOrWhiteSpace(targetMirrorDir);

        if (!Directory.Exists(workspace.RepositoryPath))
        {
            throw new DirectoryNotFoundException($"Host repository path '{workspace.RepositoryPath}' does not exist.");
        }

        // 1. Configure receive.denyCurrentBranch updateInstead on host
        await ConfigureHostRepositoryAsync(workspace.RepositoryPath, cancellationToken);

        var wslDistro = string.IsNullOrWhiteSpace(workspace.WslDistribution) ? null : workspace.WslDistribution.Trim();
        var (isTargetWsl, resolvedWslDistro, resolvedWslUser) = ResolveWslTargetContext(targetMirrorDir, wslDistro);
        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var remoteUrl = isTargetWsl
            ? _pathResolver.GetHostRemoteUrl(workspace.RepositoryPath)
            : workspace.RepositoryPath;

        // 2. Clone repository into targetMirrorDir if not already initialized
        var isAlreadyInitialized = false;
        if (isTargetWsl && !WslPathConverter.IsWslUncPath(targetMirrorDir) && !string.IsNullOrWhiteSpace(resolvedWslUser))
        {
            targetMirrorDir = WslHomePathHelper.ExpandPosixTilde(targetMirrorDir, resolvedWslUser);
        }
        else if (!isWindows && (targetMirrorDir == "~" || targetMirrorDir.StartsWith("~/", StringComparison.Ordinal) || targetMirrorDir.StartsWith("~\\", StringComparison.Ordinal)))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                var rel = targetMirrorDir.Length > 1 ? targetMirrorDir[1..].TrimStart('/', '\\') : string.Empty;
                targetMirrorDir = string.IsNullOrEmpty(rel) ? userProfile : Path.Combine(userProfile, rel);
            }
        }

        var checkPath = isTargetWsl && !WslPathConverter.IsWslUncPath(targetMirrorDir)
            ? WslPathConverter.ToWslUncPath(targetMirrorDir, resolvedWslDistro!, resolvedWslUser!)
            : targetMirrorDir;

        var mirrorExists = await MirrorDirectoryExistsAsync(checkPath, isTargetWsl, targetMirrorDir, resolvedWslDistro, cancellationToken);
        if (mirrorExists)
        {
            try
            {
                var check = await ExecuteGitAsync(targetMirrorDir, ["rev-parse", "--is-inside-work-tree"], wslDistro, cancellationToken: cancellationToken);
                if (check.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    var remoteCheck = await ExecuteGitAsync(targetMirrorDir, ["remote", "get-url", "host-origin"], wslDistro, cancellationToken: cancellationToken);
                    var currentRemote = remoteCheck.StandardOutput.Trim().Replace('\\', '/');
                    var expectedRemote = remoteUrl.Replace('\\', '/');
                    if (string.Equals(currentRemote, expectedRemote, StringComparison.OrdinalIgnoreCase))
                    {
                        isAlreadyInitialized = true;
                    }
                }
            }
            catch (GitCommandException ex) when (IsUnrecoverableMirrorGitError(ex))
            {
                _logger.LogWarning(ex, "Existing mirror directory '{MirrorDir}' is unrecoverable or invalid; re-initializing mirror.", targetMirrorDir);
                isAlreadyInitialized = false;
            }
            catch (DirectoryNotFoundException ex)
            {
                _logger.LogDebug(ex, "Existing mirror directory '{MirrorDir}' disappeared during probe.", targetMirrorDir);
                isAlreadyInitialized = false;
                mirrorExists = false;
            }

            if (mirrorExists && !isAlreadyInitialized)
            {
                await DeleteMirrorDirectoryAsync(checkPath, isTargetWsl, targetMirrorDir, resolvedWslDistro, cancellationToken);
            }
        }

        if (!isAlreadyInitialized)
        {
            _logger.LogInformation("Cloning host repository '{HostRepo}' into ext4 mirror '{MirrorDir}'",
                workspace.RepositoryPath, targetMirrorDir);

            if (isWindows && (targetMirrorDir.StartsWith('/') || targetMirrorDir.StartsWith('~')))
            {
                var distro = resolvedWslDistro ?? _wslMetadataService.GetDefaultDistributionName();
                var user = resolvedWslUser ?? _wslMetadataService.GetDefaultUserName(distro);
                await EnsureWslMirrorParentDirectoriesAsync(targetMirrorDir, distro, user, cancellationToken);

                await ExecuteGitAsync(
                    "/tmp",
                    ["clone", remoteUrl, targetMirrorDir],
                    wslDistro,
                    timeoutSeconds: ResolveCloneTimeoutSeconds(),
                    cancellationToken: cancellationToken);
            }
            else
            {
                var parentDir = Path.GetDirectoryName(Path.GetFullPath(targetMirrorDir));
                if (!string.IsNullOrEmpty(parentDir))
                {
                    if (!Directory.Exists(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    var tmpDir = Path.Combine(parentDir, "tmp");
                    if (!Directory.Exists(tmpDir))
                    {
                        Directory.CreateDirectory(tmpDir);
                    }
                }

                var cloneDir = Directory.Exists(parentDir) ? parentDir : workspace.RepositoryPath;
                await ExecuteGitAsync(
                    cloneDir,
                    ["clone", remoteUrl, targetMirrorDir],
                    wslDistro,
                    timeoutSeconds: ResolveCloneTimeoutSeconds(),
                    cancellationToken: cancellationToken);
            }
        }

        // 3. Ensure local remote 'host-origin' exists
        var remoteResult = await ExecuteGitAsync(targetMirrorDir, ["remote"], wslDistro, cancellationToken: cancellationToken);
        var remotes = remoteResult.StandardOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (!remotes.Contains("host-origin", StringComparer.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Adding local remote 'host-origin' pointing to '{RemoteUrl}'", remoteUrl);
            await ExecuteGitAsync(
                targetMirrorDir,
                ["remote", "add", "host-origin", remoteUrl],
                wslDistro,
                cancellationToken: cancellationToken);
        }
        else
        {
            // Ensure host-origin url is up to date
            await ExecuteGitAsync(
                targetMirrorDir,
                ["remote", "set-url", "host-origin", remoteUrl],
                wslDistro,
                cancellationToken: cancellationToken);
        }

        // Configure default remote for checkouts to disambiguate branches when multiple remotes exist
        await ExecuteGitAsync(
            targetMirrorDir,
            ["config", "checkout.defaultRemote", "host-origin"],
            wslDistro,
            cancellationToken: cancellationToken);

        try
        {
            await ExecuteGitAsync(
                targetMirrorDir,
                ["config", GitWorktreeMetadataSanitizer.WorktreePruneExpireConfigKey, GitWorktreeMetadataSanitizer.WorktreePruneExpireNeverValue],
                wslDistro,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to configure {ConfigKey}={ConfigValue} in mirror '{MirrorDir}'",
                GitWorktreeMetadataSanitizer.WorktreePruneExpireConfigKey,
                GitWorktreeMetadataSanitizer.WorktreePruneExpireNeverValue,
                targetMirrorDir);
        }

        // 4. Initialize and synchronize declared Git submodules recursively (local-first, AirGappedMode-aware)
        await SynchronizeSubmodulesAsync(
            targetMirrorDir,
            workspace.RepositoryPath,
            wslDistro,
            isTargetWsl,
            resolvedWslDistro,
            resolvedWslUser,
            cancellationToken);

        workspace.Ext4MirrorPath = targetMirrorDir;
        return targetMirrorDir;
    }

    /// <inheritdoc />
    public Task PullFromHostAsync(
        string mirrorRepoPath,
        string baseBranch,
        CancellationToken cancellationToken = default) =>
        PullFromHostAsync(mirrorRepoPath, baseBranch, wslDistribution: null, cancellationToken);

    /// <inheritdoc />
    public async Task PullFromHostAsync(
        string mirrorRepoPath,
        string baseBranch,
        string? wslDistribution,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mirrorRepoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);

        _logger.LogInformation("Pulling latest base branch '{BaseBranch}' from host-origin into mirror '{MirrorRepoPath}'",
            baseBranch, mirrorRepoPath);

        GitWorktreeMetadataSanitizer.Sanitize(mirrorRepoPath, _pathResolver, _logger, wslDistribution: wslDistribution);

        // 1. Fetch latest commits from host-origin
        await ExecuteGitAsync(
            mirrorRepoPath,
            ["fetch", "host-origin", baseBranch],
            wslDistribution,
            timeoutSeconds: ResolveFetchTimeoutSeconds(),
            cancellationToken: cancellationToken);

        // 2. Fast-forward local base branch to host-origin so working tree stays 100% current for ideation and triage
        try
        {
            await ExecuteGitAsync(
                mirrorRepoPath,
                ["checkout", baseBranch],
                wslDistribution,
                cancellationToken: cancellationToken);

            var mergeResult = await ExecuteGitAsync(
                mirrorRepoPath,
                ["merge", "--ff-only", $"host-origin/{baseBranch}"],
                wslDistribution,
                cancellationToken: cancellationToken);

            if (mergeResult.ExitCode != 0)
            {
                await TryResetMirrorBaseBranchAsync(mirrorRepoPath, baseBranch, wslDistribution, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Fast-forward merge failed in mirror '{MirrorRepoPath}'. Checking branch state and ancestor relationship before hard reset to host-origin/{BaseBranch}",
                mirrorRepoPath, baseBranch);

            try
            {
                await TryResetMirrorBaseBranchAsync(mirrorRepoPath, baseBranch, wslDistribution, cancellationToken);
            }
            catch (Exception rex) when (rex is not OperationCanceledException)
            {
                _logger.LogWarning(rex, "Failed to hard-reset mirror '{MirrorRepoPath}' to host-origin/{BaseBranch}",
                    mirrorRepoPath, baseBranch);
            }
        }

        // 3. Synchronize declared Git submodules recursively OUTSIDE the swallowing catch above
        // so real submodule hydration failures and AirGappedMode violations fail loudly.
        var normalizedWslDistro = string.IsNullOrWhiteSpace(wslDistribution) ? null : wslDistribution.Trim();
        var (isTargetWsl, resolvedWslDistro, resolvedWslUser) = ResolveWslTargetContext(mirrorRepoPath, normalizedWslDistro);

        await SynchronizeSubmodulesAsync(
            mirrorRepoPath,
            hostRepoPath: null,
            normalizedWslDistro,
            isTargetWsl,
            resolvedWslDistro,
            resolvedWslUser,
            cancellationToken);
    }

    internal (bool IsTargetWsl, string? ResolvedWslDistro, string? ResolvedWslUser) ResolveWslTargetContext(
        string path,
        string? normalizedWslDistro)
    {
        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var isTargetWsl = isWindows && (path.StartsWith('/') || path.StartsWith('~') || WslPathConverter.IsWslUncPath(path));
        if (!isTargetWsl)
        {
            return (false, normalizedWslDistro, null);
        }

        var resolvedWslDistro = WslPathConverter.TryExtractWslUnc(path, out var uncDistro, out _) && !string.IsNullOrWhiteSpace(uncDistro)
            ? uncDistro
            : (normalizedWslDistro ?? _wslMetadataService.GetDefaultDistributionName());

        var resolvedWslUser = !string.IsNullOrWhiteSpace(resolvedWslDistro)
            ? _wslMetadataService.GetDefaultUserName(resolvedWslDistro)
            : _wslMetadataService.GetDefaultUserName();

        return (true, resolvedWslDistro, resolvedWslUser);
    }

    private async Task SynchronizeSubmodulesAsync(
        string mirrorRepoPath,
        string? hostRepoPath,
        string? wslDistribution,
        bool isTargetWsl,
        string? resolvedWslDistro,
        string? resolvedWslUser,
        CancellationToken cancellationToken)
    {
        var hostMirrorPath = isTargetWsl && !WslPathConverter.IsWslUncPath(mirrorRepoPath) &&
                             !string.IsNullOrWhiteSpace(resolvedWslDistro) && !string.IsNullOrWhiteSpace(resolvedWslUser)
            ? WslPathConverter.ToWslUncPath(mirrorRepoPath, resolvedWslDistro, resolvedWslUser)
            : mirrorRepoPath;

        var gitModulesHostPath = Path.Combine(hostMirrorPath, GitSubmoduleConstants.GitModulesFileName);
        if (!File.Exists(gitModulesHostPath))
        {
            return;
        }

        var gitModulesContent = await File.ReadAllTextAsync(gitModulesHostPath, cancellationToken).ConfigureAwait(false);
        var declaredSubmodules = GitSubmoduleHelper.ParseDeclaredSubmodules(gitModulesContent);
        if (declaredSubmodules.Count == 0)
        {
            _logger.LogDebug("Skipping submodule sync in '{MirrorRepoPath}': {FileName} declares zero submodules.",
                mirrorRepoPath, GitSubmoduleConstants.GitModulesFileName);
            return;
        }

        var resolvedHostRepoPath = hostRepoPath;
        if (string.IsNullOrWhiteSpace(resolvedHostRepoPath))
        {
            resolvedHostRepoPath = await TryResolveHostOriginPathAsync(mirrorRepoPath, wslDistribution, cancellationToken).ConfigureAwait(false);
        }

        var parentOriginUrl = await TryGetRemoteUrlAsync(
            mirrorRepoPath,
            GitSubmoduleConstants.OriginRemoteName,
            wslDistribution,
            cancellationToken).ConfigureAwait(false) ?? resolvedHostRepoPath;

        var hostModulesBasePath = !string.IsNullOrWhiteSpace(resolvedHostRepoPath)
            ? Path.Combine(resolvedHostRepoPath, GitSubmoduleConstants.GitDirectoryName, GitSubmoduleConstants.ModulesDirectoryName)
            : null;
        var mirrorModulesBasePath = Path.Combine(hostMirrorPath, GitSubmoduleConstants.GitDirectoryName, GitSubmoduleConstants.ModulesDirectoryName);

        await SynchronizeSubmodulesAtRootAsync(
            mirrorRepoPath,
            hostMirrorPath,
            resolvedHostRepoPath,
            hostModulesBasePath,
            mirrorModulesBasePath,
            parentOriginUrl,
            declaredSubmodules,
            wslDistribution,
            isTargetWsl,
            isRootDepth: true,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task SynchronizeSubmodulesAtRootAsync(
        string executionRootPath,
        string hostWorkingTreePath,
        string? hostSuperprojectRoot,
        string? hostModulesBasePath,
        string mirrorModulesBasePath,
        string? parentOriginUrl,
        IReadOnlyList<GitSubmoduleEntry> declaredSubmodules,
        string? wslDistribution,
        bool isTargetWsl,
        bool isRootDepth,
        CancellationToken cancellationToken)
    {
        var airGappedMode = _securityOptions.CurrentValue.AirGappedMode;

        // 1. Validate AirGappedMode policy BEFORE issuing any git submodule command that might touch the network.
        var seedOverrides = new Dictionary<string, (string HostSeedPath, string ExecSeedPath, bool OverrideUrl)>(StringComparer.Ordinal);
        foreach (var entry in declaredSubmodules)
        {
            var safeName = GitSubmoduleHelper.ValidateSafeRelativeSubmodulePath(entry.Name, "submodule name");
            var safePath = GitSubmoduleHelper.ValidateSafeRelativeSubmodulePath(entry.Path, "submodule path");

            var hostSeedPath = ResolveLocalSubmoduleSeedPath(hostModulesBasePath, hostSuperprojectRoot, safeName, safePath);
            var mirrorModuleHostPath = Path.Combine(mirrorModulesBasePath, safeName.Replace('/', Path.DirectorySeparatorChar));
            var mirrorModuleExists = GitSubmoduleHelper.IsInitializedGitDir(mirrorModuleHostPath);
            var isEffectiveRemote = GitSubmoduleHelper.IsEffectiveRemoteNetworkUrl(entry.Url, parentOriginUrl);

            if (airGappedMode && isEffectiveRemote)
            {
                if (hostSeedPath is not null)
                {
                    var execSeedPath = ToExecutionSeedPath(hostSeedPath, isTargetWsl);
                    seedOverrides[safeName] = (hostSeedPath, execSeedPath, OverrideUrl: true);
                }
                else if (mirrorModuleExists && await DoesMirrorModuleContainGitlinkCommitAsync(
                    executionRootPath,
                    ToExecutionSeedPath(mirrorModuleHostPath, isTargetWsl),
                    safePath,
                    wslDistribution,
                    cancellationToken).ConfigureAwait(false))
                {
                    var execMirrorPath = ToExecutionSeedPath(mirrorModuleHostPath, isTargetWsl);
                    seedOverrides[safeName] = (mirrorModuleHostPath, execMirrorPath, OverrideUrl: true);
                }
                else
                {
                    var redactedUrl = GitCredentialRedactor.Redact(entry.Url ?? parentOriginUrl ?? "<empty>");
                    throw new AirGappedOperationException(
                        $"Air-Gapped mode (Security:AirGappedMode) prohibits fetching submodule '{safePath}' from remote URL '{redactedUrl}' because no local seed clone is available.");
                }
            }
            else if (hostSeedPath is not null && !mirrorModuleExists)
            {
                var execSeedPath = ToExecutionSeedPath(hostSeedPath, isTargetWsl);
                seedOverrides[safeName] = (hostSeedPath, execSeedPath, OverrideUrl: false);
            }
        }

        // 2. Sync submodule URLs ONCE at root depth (never pass protocol.file.allow=always to sync).
        if (isRootDepth)
        {
            await ExecuteSubmoduleCommandOrThrowAsync(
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

        // 3. Update/initialize each declared submodule cleanly, passing scoped -c protocol.file.allow=always
        // strictly when using a local filesystem URL, local seed URL override, or --reference <localPath>.
        foreach (var entry in declaredSubmodules)
        {
            var safeName = GitSubmoduleHelper.ValidateSafeRelativeSubmodulePath(entry.Name, "submodule name");
            var safePath = GitSubmoduleHelper.ValidateSafeRelativeSubmodulePath(entry.Path, "submodule path");
            var isEffectiveRemote = GitSubmoduleHelper.IsEffectiveRemoteNetworkUrl(entry.Url, parentOriginUrl);

            var args = new List<string>
            {
                GitSubmoduleConstants.ConfigFlag, GitSubmoduleConstants.NoFsMonitorConfigArg
            };

            string? referenceExecPath = null;
            var overrideUrl = false;
            string? overrideExecUrl = null;
            if (seedOverrides.TryGetValue(safeName, out var seed))
            {
                if (seed.OverrideUrl)
                {
                    overrideUrl = true;
                    overrideExecUrl = seed.ExecSeedPath;
                }
                else
                {
                    referenceExecPath = seed.ExecSeedPath;
                }
            }

            var isLocalFilesystem = !isEffectiveRemote && GitSubmoduleHelper.IsLocalFilesystemUrl(entry.Url);
            var usesLocalProtocol = overrideUrl || !string.IsNullOrWhiteSpace(referenceExecPath) || isLocalFilesystem;
            if (usesLocalProtocol)
            {
                args.Add(GitSubmoduleConstants.ConfigFlag);
                args.Add(GitSubmoduleConstants.ProtocolFileAllowAlwaysConfigArg);
            }

            if (overrideUrl && !string.IsNullOrWhiteSpace(overrideExecUrl))
            {
                args.Add(GitSubmoduleConstants.ConfigFlag);
                args.Add($"submodule.{safeName}.url={overrideExecUrl}");
            }

            args.Add(GitSubmoduleConstants.SubmoduleCommand);
            args.Add(GitSubmoduleConstants.SubmoduleUpdateCommand);
            args.Add(GitSubmoduleConstants.InitFlag);

            if (!string.IsNullOrWhiteSpace(referenceExecPath))
            {
                args.Add(GitSubmoduleConstants.ReferenceFlag);
                args.Add(referenceExecPath);
            }

            args.Add("--");
            args.Add(safePath);

            await ExecuteSubmoduleCommandOrThrowAsync(
                executionRootPath,
                args,
                wslDistribution,
                cancellationToken).ConfigureAwait(false);

            // 4. Recurse into any nested .gitmodules inside the hydrated submodule.
            var subHostPath = Path.Combine(hostWorkingTreePath, safePath.Replace('/', Path.DirectorySeparatorChar));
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
                ? $"{ToExecutionSeedPath(executionRootPath, isTargetWsl).TrimEnd('/')}/{safePath}"
                : subHostPath;
            var nestedHostRoot = !string.IsNullOrWhiteSpace(hostSuperprojectRoot)
                ? Path.Combine(hostSuperprojectRoot, safePath.Replace('/', Path.DirectorySeparatorChar))
                : null;
            var nestedHostModulesBase = !string.IsNullOrWhiteSpace(hostModulesBasePath)
                ? Path.Combine(hostModulesBasePath, safeName.Replace('/', Path.DirectorySeparatorChar), GitSubmoduleConstants.ModulesDirectoryName)
                : null;
            var nestedMirrorModulesBase = Path.Combine(
                mirrorModulesBasePath,
                safeName.Replace('/', Path.DirectorySeparatorChar),
                GitSubmoduleConstants.ModulesDirectoryName);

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

            await SynchronizeSubmodulesAtRootAsync(
                nestedExecRoot,
                subHostPath,
                nestedHostRoot,
                nestedHostModulesBase,
                nestedMirrorModulesBase,
                childParentOriginUrl,
                nestedDeclared,
                wslDistribution,
                isTargetWsl,
                isRootDepth: false,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ExecuteSubmoduleCommandOrThrowAsync(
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
                    "Submodule synchronization failed in '{WorkingDirectory}' (exit {ExitCode}): {Error}",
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
                "Submodule synchronization failed in '{WorkingDirectory}' (exit {ExitCode}): {Error}",
                workingDirectory,
                ex.ExitCode,
                redactedErr);
            throw new GitCommandException(workingDirectory, redactedArgs, ex.ExitCode, redactedOut, redactedErr);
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

    private async Task<string?> TryResolveHostOriginPathAsync(
        string mirrorRepoPath,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        var rawRemote = await TryGetRemoteUrlAsync(
            mirrorRepoPath,
            GitSubmoduleConstants.HostOriginRemoteName,
            wslDistribution,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(rawRemote))
        {
            return null;
        }

        string candidate;
        if (rawRemote.StartsWith(GitSubmoduleConstants.FileUrlSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(rawRemote, UriKind.Absolute, out var uri) || !uri.IsFile)
            {
                return null;
            }

            candidate = uri.LocalPath;
        }
        else
        {
            var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            candidate = isWindows && WslPathConverter.IsWslMountPath(rawRemote)
                ? WslPathConverter.ToWindowsPath(rawRemote)
                : rawRemote;
        }

        return Directory.Exists(candidate) ? candidate : null;
    }

    private async Task<bool> DoesMirrorModuleContainGitlinkCommitAsync(
        string executionRootPath,
        string mirrorModuleExecPath,
        string submodulePath,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        try
        {
            var lsTree = await ExecuteGitAsync(
                executionRootPath,
                GitSubmoduleHelper.PrependNoFsMonitor("ls-tree", "HEAD", "--", submodulePath),
                wslDistribution,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (lsTree.ExitCode != 0 || string.IsNullOrWhiteSpace(lsTree.StandardOutput))
            {
                return false;
            }

            var tokens = lsTree.StandardOutput.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 3 || !string.Equals(tokens[1], "commit", StringComparison.Ordinal))
            {
                return false;
            }

            var expectedSha = tokens[2];
            var catFile = await ExecuteGitAsync(
                executionRootPath,
                GitSubmoduleHelper.PrependNoFsMonitor($"--git-dir={mirrorModuleExecPath}", "cat-file", "-e", expectedSha),
                wslDistribution,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return catFile.ExitCode == 0;
        }
        catch (Exception ex) when (ex is GitCommandException or DirectoryNotFoundException)
        {
            _logger.LogDebug(ex, "Submodule commit presence check failed for '{SubmodulePath}' in '{RootPath}'.", submodulePath, executionRootPath);
            return false;
        }
    }

    private static string? ResolveLocalSubmoduleSeedPath(
        string? hostModulesBasePath,
        string? hostSuperprojectRoot,
        string submoduleName,
        string submodulePath)
    {
        if (!string.IsNullOrWhiteSpace(hostModulesBasePath))
        {
            var moduleGitDir = Path.Combine(hostModulesBasePath, submoduleName.Replace('/', Path.DirectorySeparatorChar));
            if (GitSubmoduleHelper.IsInitializedGitDir(moduleGitDir))
            {
                return moduleGitDir;
            }
        }

        if (!string.IsNullOrWhiteSpace(hostSuperprojectRoot))
        {
            var workingTreeSubDir = Path.Combine(hostSuperprojectRoot, submodulePath.Replace('/', Path.DirectorySeparatorChar));
            if (GitSubmoduleHelper.IsInitializedSubmoduleWorkingTree(workingTreeSubDir))
            {
                return workingTreeSubDir;
            }
        }

        return null;
    }

    private static string ToExecutionSeedPath(string hostSeedPath, bool isTargetWsl) =>
        isTargetWsl ? WslPathConverter.ToWslPath(hostSeedPath).Replace('\\', '/') : hostSeedPath;

    private async Task TryResetMirrorBaseBranchAsync(
        string mirrorRepoPath,
        string baseBranch,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        if (!await IsHeadOnBranchAsync(mirrorRepoPath, baseBranch, wslDistribution, cancellationToken))
        {
            _logger.LogWarning(
                "Skipping hard reset in mirror '{MirrorRepoPath}' because HEAD is not on '{BaseBranch}'.",
                mirrorRepoPath, baseBranch);
            return;
        }

        if (!await IsHostOriginAncestorOfHeadAsync(mirrorRepoPath, baseBranch, wslDistribution, cancellationToken))
        {
            await ExecuteGitAsync(
                mirrorRepoPath,
                ["reset", "--hard", $"host-origin/{baseBranch}"],
                wslDistribution,
                cancellationToken: cancellationToken);
        }
        else
        {
            _logger.LogInformation(
                "Skipping hard reset in mirror '{MirrorRepoPath}' because HEAD is already ahead of host-origin/{BaseBranch}.",
                mirrorRepoPath, baseBranch);
        }
    }

    private async Task<bool> IsHeadOnBranchAsync(
        string mirrorRepoPath,
        string baseBranch,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteGitAsync(
                mirrorRepoPath,
                ["rev-parse", "--abbrev-ref", "HEAD"],
                wslDistribution,
                cancellationToken: cancellationToken);
            return result.ExitCode == 0 &&
                   string.Equals(result.StandardOutput.Trim(), baseBranch, StringComparison.Ordinal);
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Failed to verify current HEAD branch in mirror '{MirrorRepoPath}'", mirrorRepoPath);
            return false;
        }
    }

    private async Task<bool> MirrorDirectoryExistsAsync(
        string checkPath,
        bool isTargetWsl,
        string targetMirrorDir,
        string? resolvedWslDistro,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(checkPath))
        {
            return true;
        }

        if (!isTargetWsl || string.IsNullOrWhiteSpace(resolvedWslDistro))
        {
            return false;
        }

        var uncRoot = Path.GetPathRoot(checkPath);
        if (!string.IsNullOrWhiteSpace(uncRoot) && Directory.Exists(uncRoot))
        {
            return false;
        }

        var result = await _processRunner.RunAsync(
            new ProcessStartSpec
            {
                FileName = WslExecutable,
                ArgumentList = ["-d", resolvedWslDistro, "--", "test", "-d", targetMirrorDir],
                TimeoutSeconds = WslDirectoryProbeTimeoutSeconds
            },
            cancellationToken).ConfigureAwait(false);
        return result is { ExitCode: 0 };
    }

    private async Task EnsureWslMirrorParentDirectoriesAsync(
        string targetMirrorDir,
        string? distro,
        string? user,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(distro) && !string.IsNullOrWhiteSpace(user))
        {
            var uncMirror = WslPathConverter.ToWslUncPath(targetMirrorDir, distro, user);
            var uncRoot = Path.GetPathRoot(uncMirror);
            if (!string.IsNullOrWhiteSpace(uncRoot) && Directory.Exists(uncRoot))
            {
                var parentUnc = Path.GetDirectoryName(uncMirror);
                if (!string.IsNullOrEmpty(parentUnc))
                {
                    if (!Directory.Exists(parentUnc))
                    {
                        Directory.CreateDirectory(parentUnc);
                    }

                    var tmpUnc = Path.Combine(parentUnc, "tmp");
                    if (!Directory.Exists(tmpUnc))
                    {
                        Directory.CreateDirectory(tmpUnc);
                    }
                }

                return;
            }
        }

        if (string.IsNullOrWhiteSpace(distro))
        {
            throw new InvalidOperationException($"Cannot create parent directories for WSL mirror '{targetMirrorDir}': No WSL distribution resolved.");
        }

        var trimmedTarget = targetMirrorDir.TrimEnd('/');
        var lastSlash = trimmedTarget.LastIndexOf('/');
        var parentLinux = lastSlash > 0 ? trimmedTarget[..lastSlash] : "/";
        var tmpLinux = parentLinux == "/" ? "/tmp" : $"{parentLinux}/tmp";

        var mkdirResult = await _processRunner.RunAsync(
            new ProcessStartSpec
            {
                FileName = WslExecutable,
                ArgumentList = ["-d", distro, "--", "mkdir", "-p", parentLinux, tmpLinux],
                TimeoutSeconds = WslDirectoryProbeTimeoutSeconds
            },
            cancellationToken).ConfigureAwait(false);

        if (mkdirResult is { ExitCode: not 0 })
        {
            throw new InvalidOperationException(
                $"Failed to create WSL mirror parent directories '{parentLinux}' in distro '{distro}' (exit code {mkdirResult.ExitCode}): {mkdirResult.StandardError}".Trim());
        }
    }

    private async Task DeleteMirrorDirectoryAsync(
        string checkPath,
        bool isTargetWsl,
        string targetMirrorDir,
        string? resolvedWslDistro,
        CancellationToken cancellationToken)
    {
        if (!isTargetWsl)
        {
            await DirectoryCleanupHelper.DeleteDirectoryWithReadOnlyClearAndRetryAsync(checkPath, _logger, cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(resolvedWslDistro))
        {
            throw new InvalidOperationException($"Cannot remove WSL mirror directory '{targetMirrorDir}': No WSL distribution resolved.");
        }

        if (GitWorkspaceManager.IsUnsafeWslDeletionTarget(targetMirrorDir))
        {
            throw new InvalidOperationException($"Refusing unsafe WSL mirror deletion target '{targetMirrorDir}'.");
        }

        var result = await _processRunner.RunAsync(
            new ProcessStartSpec
            {
                FileName = WslExecutable,
                ArgumentList = ["-d", resolvedWslDistro, "-u", WslRootUser, "--", "rm", "-rf", targetMirrorDir],
                TimeoutSeconds = WslDirectoryDeleteTimeoutSeconds
            },
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Failed to delete stale WSL mirror directory '{targetMirrorDir}' in distro '{resolvedWslDistro}' (exit code {result.ExitCode}): {result.StandardError}".Trim());
        }
    }

    private static bool IsUnrecoverableMirrorGitError(GitCommandException ex)
    {
        var err = ex.StandardError ?? string.Empty;
        return err.Contains("not a git repository", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("No such remote", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("bad object", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("corrupt", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> IsHostOriginAncestorOfHeadAsync(
        string mirrorRepoPath,
        string baseBranch,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecuteGitAsync(
                mirrorRepoPath,
                ["merge-base", "--is-ancestor", $"host-origin/{baseBranch}", "HEAD"],
                wslDistribution,
                cancellationToken: cancellationToken);
            return result.ExitCode == 0;
        }
        catch (GitCommandException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task<GitSyncResult> PushToHostAsync(
        string mirrorRepoPath,
        int taskId,
        CancellationToken cancellationToken = default) =>
        PushToHostAsync(mirrorRepoPath, taskId, wslDistribution: null, cancellationToken);

    /// <inheritdoc />
    public async Task<GitSyncResult> PushToHostAsync(
        string mirrorRepoPath,
        int taskId,
        string? wslDistribution,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mirrorRepoPath);

        var branchName = $"feature/task-{taskId}";
        if (!await LocalBranchExistsAsync(mirrorRepoPath, branchName, wslDistribution, cancellationToken))
        {
            _logger.LogDebug(
                "Skipping push of '{BranchName}' from mirror '{MirrorRepoPath}' to host-origin because the local branch does not exist yet.",
                branchName,
                mirrorRepoPath);

            return new GitSyncResult(
                Success: true,
                FallbackUsed: false,
                BranchPushed: string.Empty,
                WarningMessage: null);
        }

        _logger.LogInformation("Pushing branch '{BranchName}' from mirror to host-origin", branchName);

        try
        {
            // Primary sync push attempt to host-origin
            await ExecuteGitAsync(
                mirrorRepoPath,
                ["push", "host-origin", branchName],
                wslDistribution,
                timeoutSeconds: ResolvePushTimeoutSeconds(),
                cancellationToken: cancellationToken);

            _logger.LogInformation("Successfully pushed '{BranchName}' to host-origin", branchName);
            return new GitSyncResult(
                Success: true,
                FallbackUsed: false,
                BranchPushed: branchName,
                WarningMessage: null);
        }
        catch (GitCommandException ex)
        {
            _logger.LogWarning(ex, "Push to host-origin for '{BranchName}' rejected. Initiating dirty host tree fallback.", branchName);

            var fallbackBranch = $"{branchName}-ncf";
            var warningMessage = $"⚠️ Host Working Tree Dirty: Changes pushed to '{fallbackBranch}'. Please commit or stash local edits in your host IDE to reconcile with the active agent branch.";

            try
            {
                // Fallback: push to dedicated -ncf ref on host
                await ExecuteGitAsync(
                    mirrorRepoPath,
                    ["push", "host-origin", $"{branchName}:refs/heads/{fallbackBranch}", "--force"],
                    wslDistribution,
                    timeoutSeconds: ResolvePushTimeoutSeconds(),
                    cancellationToken: cancellationToken);

                _logger.LogInformation("Fallback push succeeded: '{BranchName}' pushed to 'refs/heads/{FallbackBranch}' on host",
                    branchName, fallbackBranch);

                await _alertNotifier.NotifyAlertAsync("Host Working Tree Dirty", warningMessage, cancellationToken);

                return new GitSyncResult(
                    Success: true,
                    FallbackUsed: true,
                    BranchPushed: fallbackBranch,
                    WarningMessage: warningMessage);
            }
            catch (Exception fallbackEx)
            {
                _logger.LogError(fallbackEx, "Fallback push to '{FallbackBranch}' also failed.", fallbackBranch);
                throw new GitCommandException(
                    mirrorRepoPath,
                    ["push", "host-origin", $"{branchName}:refs/heads/{fallbackBranch}"],
                    ex.ExitCode,
                    ex.StandardOutput,
                    $"Primary push failed: {ex.StandardError}\nFallback push failed: {fallbackEx.Message}");
            }
        }
    }

    /// <inheritdoc />
    public Task<GitSyncResult> PushBaseBranchToHostAsync(
        string mirrorRepoPath,
        string baseBranch,
        CancellationToken cancellationToken = default) =>
        PushBaseBranchToHostAsync(mirrorRepoPath, baseBranch, wslDistribution: null, cancellationToken);

    /// <inheritdoc />
    public async Task<GitSyncResult> PushBaseBranchToHostAsync(
        string mirrorRepoPath,
        string baseBranch,
        string? wslDistribution,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mirrorRepoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);

        _logger.LogInformation("Pushing merged base branch '{BaseBranch}' from mirror to host-origin", baseBranch);

        try
        {
            await ExecuteGitAsync(
                mirrorRepoPath,
                ["push", "host-origin", baseBranch],
                wslDistribution,
                timeoutSeconds: ResolvePushTimeoutSeconds(),
                cancellationToken: cancellationToken);

            _logger.LogInformation("Successfully pushed merged '{BaseBranch}' to host-origin", baseBranch);
            return new GitSyncResult(
                Success: true,
                FallbackUsed: false,
                BranchPushed: baseBranch,
                WarningMessage: null);
        }
        catch (GitCommandException ex)
        {
            var isNonFastForward = ex.StandardError.Contains("[rejected]", StringComparison.OrdinalIgnoreCase)
                || ex.StandardError.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
                || ex.StandardError.Contains("fetch first", StringComparison.OrdinalIgnoreCase);

            if (isNonFastForward)
            {
                _logger.LogWarning("Push of base branch '{BaseBranch}' to host-origin was rejected as non-fast-forward: {Error}", baseBranch, ex.StandardError);
                return new GitSyncResult(
                    Success: false,
                    FallbackUsed: false,
                    BranchPushed: baseBranch,
                    WarningMessage: ex.StandardError,
                    IsNonFastForward: true);
            }

            _logger.LogWarning(ex, "Push of base branch '{BaseBranch}' to host-origin rejected. Initiating dirty host tree fallback.", baseBranch);

            var fallbackBranch = $"{baseBranch}-ncf";
            var warningMessage = $"⚠️ Host Working Tree Dirty on {baseBranch}: Merged changes pushed to '{fallbackBranch}'. Please commit or stash local edits in your host IDE to reconcile with the active branch.";

            try
            {
                await ExecuteGitAsync(
                    mirrorRepoPath,
                    ["push", "host-origin", $"{baseBranch}:refs/heads/{fallbackBranch}", "--force"],
                    wslDistribution,
                    timeoutSeconds: ResolvePushTimeoutSeconds(),
                    cancellationToken: cancellationToken);

                _logger.LogInformation("Fallback push succeeded: '{BaseBranch}' pushed to 'refs/heads/{FallbackBranch}' on host",
                    baseBranch, fallbackBranch);

                await _alertNotifier.NotifyAlertAsync("Host Working Tree Dirty on Merge", warningMessage, cancellationToken);

                return new GitSyncResult(
                    Success: true,
                    FallbackUsed: true,
                    BranchPushed: fallbackBranch,
                    WarningMessage: warningMessage);
            }
            catch (Exception fallbackEx)
            {
                _logger.LogError(fallbackEx, "Fallback push of '{BaseBranch}' to '{FallbackBranch}' also failed.", baseBranch, fallbackBranch);
                throw new GitCommandException(
                    mirrorRepoPath,
                    ["push", "host-origin", $"{baseBranch}:refs/heads/{fallbackBranch}"],
                    ex.ExitCode,
                    ex.StandardOutput,
                    $"Primary push failed: {ex.StandardError}\nFallback push failed: {fallbackEx.Message}");
            }
        }
    }

    private async Task<bool> LocalBranchExistsAsync(
        string mirrorRepoPath,
        string branchName,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        string[] args = ["for-each-ref", ForEachRefFormatArg, $"{LocalHeadsRefPrefix}{branchName}"];
        var result = await ExecuteGitAsync(
            mirrorRepoPath,
            args,
            wslDistribution,
            cancellationToken: cancellationToken);

        if (result.ExitCode != 0)
        {
            throw new GitCommandException(
                mirrorRepoPath,
                args,
                result.ExitCode,
                result.StandardOutput,
                result.StandardError);
        }

        return result.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(line => string.Equals(line, branchName, StringComparison.Ordinal));
    }

    private int ResolveCloneTimeoutSeconds() =>
        _options.CloneTimeoutSeconds > 0 ? _options.CloneTimeoutSeconds : GitMirrorOptions.DefaultCloneTimeoutSeconds;

    private int ResolveFetchTimeoutSeconds() =>
        _options.FetchTimeoutSeconds > 0 ? _options.FetchTimeoutSeconds : GitMirrorOptions.DefaultFetchTimeoutSeconds;

    private int ResolvePushTimeoutSeconds() =>
        _options.PushTimeoutSeconds > 0 ? _options.PushTimeoutSeconds : GitMirrorOptions.DefaultPushTimeoutSeconds;

    private Task<GitCommandResult> ExecuteGitAsync(
        string workingDirectory,
        IEnumerable<string> argumentsList,
        string? wslDistribution,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default) =>
        !string.IsNullOrWhiteSpace(wslDistribution)
            ? _gitCliRunner.ExecuteAsync(
                workingDirectory,
                argumentsList,
                timeoutSeconds,
                environmentVariables: null,
                wslDistribution.Trim(),
                cancellationToken)
            : _gitCliRunner.ExecuteAsync(
                workingDirectory,
                argumentsList,
                timeoutSeconds,
                cancellationToken);
}
