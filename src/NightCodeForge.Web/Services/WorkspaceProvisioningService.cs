using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Orchestrates workspace onboarding: filesystem probing, Git repository discovery/initialization,
/// database record persistence, isolated Ext4 clone mirroring, directory scaffolding,
/// and agent profile configuration.
/// </summary>
public class WorkspaceProvisioningService : IWorkspaceProvisioningService
{
    public const string WarningProgressPrefix = "⚠️ ";
    private const string InitialRepositoryCommitMessage = "chore: initialize Git repository for NightCodeForge";
    private const string GitIndexFileEnvVar = "GIT_INDEX_FILE";
    private static readonly string[] NoFsMonitorGitArgs = ["-c", "core.fsmonitor=false"];

    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly IGitMirrorSyncService _gitMirrorSyncService;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly IGitCliRunner _gitCliRunner;
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly ITaskDiskSyncCoordinator _diskSyncCoordinator;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WorkspaceProvisioningService> _logger;

    public WorkspaceProvisioningService(
        IWorkspaceRepository workspaceRepository,
        IGitMirrorSyncService gitMirrorSyncService,
        IWorkspacePathResolver pathResolver,
        IWslMetadataService wslMetadataService,
        IGitCliRunner gitCliRunner,
        ITaskMarkdownSyncService markdownSyncService,
        ITaskDiskSyncCoordinator diskSyncCoordinator,
        IConfiguration configuration,
        ILogger<WorkspaceProvisioningService> logger)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _gitMirrorSyncService = gitMirrorSyncService ?? throw new ArgumentNullException(nameof(gitMirrorSyncService));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _diskSyncCoordinator = diskSyncCoordinator ?? throw new ArgumentNullException(nameof(diskSyncCoordinator));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal bool? IsWindowsOverride { get; set; }

    /// <inheritdoc />
    public async Task<RepositoryProbeResult> ProbeRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return new RepositoryProbeResult(
                Exists: false,
                IsGitRepository: false,
                SuggestedName: null,
                AvailableBranches: Array.Empty<string>(),
                DetectedBaseBranch: "main",
                DetectedTechStack: "Unknown",
                HasAgentsMarkdown: false,
                WarningMessage: "Please specify a directory path.");
        }

        var trimmedPath = directoryPath.Trim();
        string canonicalPath;
        try
        {
            canonicalPath = WorkspacePathValidationHelper.CanonicalizeAndValidateHostPath(trimmedPath);
        }
        catch (ArgumentException ex)
        {
            return new RepositoryProbeResult(
                Exists: false,
                IsGitRepository: false,
                SuggestedName: null,
                AvailableBranches: Array.Empty<string>(),
                DetectedBaseBranch: "main",
                DetectedTechStack: "Unknown",
                HasAgentsMarkdown: false,
                WarningMessage: ex.Message,
                CanonicalPath: null,
                RemoteUrls: Array.Empty<string>());
        }

        if (!Directory.Exists(canonicalPath))
        {
            return new RepositoryProbeResult(
                Exists: false,
                IsGitRepository: false,
                SuggestedName: null,
                AvailableBranches: Array.Empty<string>(),
                DetectedBaseBranch: "main",
                DetectedTechStack: "Unknown",
                HasAgentsMarkdown: false,
                WarningMessage: $"Directory '{canonicalPath}' does not exist.",
                CanonicalPath: canonicalPath,
                RemoteUrls: Array.Empty<string>());
        }

        trimmedPath = canonicalPath;

        string suggestedName;
        try
        {
            var dirInfo = new DirectoryInfo(trimmedPath);
            suggestedName = dirInfo.Name;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _logger.LogWarning(ex, "Failed to resolve suggested workspace name from '{DirectoryPath}'.", trimmedPath);
            suggestedName = "workspace";
        }

        var isGit = await IsGitRepositoryAsync(trimmedPath, cancellationToken);

        var techStack = DetectTechStack(trimmedPath);
        var hasGuidelines = CheckHasAgentGuidelines(trimmedPath);

        if (!isGit)
        {
            return new RepositoryProbeResult(
                Exists: true,
                IsGitRepository: false,
                SuggestedName: suggestedName,
                AvailableBranches: Array.Empty<string>(),
                DetectedBaseBranch: "main",
                DetectedTechStack: techStack,
                HasAgentsMarkdown: hasGuidelines,
                WarningMessage: "Directory exists but is not a Git repository. You can initialize one below.",
                CanonicalPath: canonicalPath,
                RemoteUrls: Array.Empty<string>());
        }

        // Git repository detected: probe branches, sanitized remote URLs, submodules, and HEAD commit state
        var hasUnbornHead = await HasUnbornHeadAsync(trimmedPath, cancellationToken);
        var branches = await ProbeBranchesAsync(trimmedPath, cancellationToken);
        var (remoteUrls, originRemoteUrl) = await ProbeRemotesAsync(trimmedPath, cancellationToken);
        var submoduleProbe = await ProbeSubmodulesAsync(trimmedPath, cancellationToken);
        var detectedBaseBranch = ResolveDefaultBaseBranch(branches);
        string? probeWarning = hasUnbornHead
            ? "Git repository has no commits yet (unborn HEAD). Create an initial commit (e.g. 'git commit --allow-empty -m \"Initial commit\"') before onboarding into NightCodeForge."
            : null;

        // Probe cross-platform line-ending hygiene (.gitattributes, .editorconfig, core.autocrlf)
        var gitattributesPath = Path.Combine(trimmedPath, ".gitattributes");
        bool hasGitAttributes = File.Exists(gitattributesPath);
        bool hasLfGitAttributes = false;
        if (hasGitAttributes)
        {
            try
            {
                var content = await File.ReadAllTextAsync(gitattributesPath, cancellationToken);
                hasLfGitAttributes = content.Contains("eol=lf", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read .gitattributes at '{GitattributesPath}'", gitattributesPath);
            }
        }

        var editorConfigPath = Path.Combine(trimmedPath, ".editorconfig");
        bool hasEditorConfig = File.Exists(editorConfigPath);
        bool hasLfEditorConfig = false;
        if (hasEditorConfig)
        {
            try
            {
                var content = await File.ReadAllTextAsync(editorConfigPath, cancellationToken);
                hasLfEditorConfig = content.Contains("end_of_line = lf", StringComparison.OrdinalIgnoreCase) ||
                                    content.Contains("end_of_line=lf", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read .editorconfig at '{EditorConfigPath}'", editorConfigPath);
            }
        }

        string? coreAutoCrlf = null;
        try
        {
            var configResult = await ExecuteGitNoFsMonitorAsync(trimmedPath, ["config", "--get", "core.autocrlf"], cancellationToken: cancellationToken);
            if (configResult.ExitCode == 0)
            {
                coreAutoCrlf = configResult.StandardOutput.Trim();
            }
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Failed to query core.autocrlf in '{TrimmedPath}'", trimmedPath);
        }

        string? lineEndingRecommendation = null;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var missingItems = new List<string>();
            if (!hasLfGitAttributes) missingItems.Add(".gitattributes (* text=auto eol=lf)");
            if (!hasLfEditorConfig) missingItems.Add(".editorconfig (end_of_line = lf)");
            if (!string.Equals(coreAutoCrlf, "false", StringComparison.OrdinalIgnoreCase)) missingItems.Add("git config core.autocrlf false");

            if (missingItems.Count > 0)
            {
                lineEndingRecommendation = $"Cross-platform hygiene recommended: configure {string.Join(", ", missingItems)} to avoid CRLF/LF push conflicts between Windows and WSL2.";
            }
        }

        return new RepositoryProbeResult(
            Exists: true,
            IsGitRepository: true,
            SuggestedName: suggestedName,
            AvailableBranches: branches,
            DetectedBaseBranch: detectedBaseBranch,
            DetectedTechStack: techStack,
            HasAgentsMarkdown: hasGuidelines,
            WarningMessage: probeWarning,
            HasGitAttributes: hasGitAttributes,
            HasLfGitAttributes: hasLfGitAttributes,
            HasEditorConfig: hasEditorConfig,
            HasLfEditorConfig: hasLfEditorConfig,
            CoreAutoCrlf: coreAutoCrlf,
            LineEndingRecommendation: lineEndingRecommendation,
            HasUnbornHead: hasUnbornHead,
            CanonicalPath: canonicalPath,
            RemoteUrls: remoteUrls,
            HasSubmodules: submoduleProbe.HasSubmodules,
            SubmoduleCount: submoduleProbe.SubmoduleCount,
            UninitializedSubmoduleCount: submoduleProbe.UninitializedSubmoduleCount,
            DirtySubmoduleCount: submoduleProbe.DirtySubmoduleCount,
            SubmoduleWarning: submoduleProbe.SubmoduleWarning,
            OriginRemoteUrl: originRemoteUrl);
    }

    /// <inheritdoc />
    public async Task<bool> InitializeGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        var trimmedPath = WorkspacePathValidationHelper.CanonicalizeAndValidateHostPath(directoryPath);

        try
        {
            if (!Directory.Exists(trimmedPath))
            {
                Directory.CreateDirectory(trimmedPath);
            }

            var wasAlreadyGitRepo = await IsGitRepositoryAsync(trimmedPath, cancellationToken);
            if (!wasAlreadyGitRepo)
            {
                bool initialized;
                try
                {
                    var result = await ExecuteGitNoFsMonitorAsync(trimmedPath, ["init", "-b", "main"], cancellationToken: cancellationToken);
                    initialized = result.ExitCode == 0;
                }
                catch (GitCommandException ex)
                {
                    _logger.LogDebug(ex, "'git init -b main' failed in '{DirectoryPath}'; falling back to 'git init'.", trimmedPath);
                    var fallback = await ExecuteGitNoFsMonitorAsync(trimmedPath, ["init"], cancellationToken: cancellationToken);
                    initialized = fallback.ExitCode == 0;
                }

                if (!initialized)
                {
                    return false;
                }
            }
            else
            {
                if (!await HasUnbornHeadAsync(trimmedPath, cancellationToken))
                {
                    return true;
                }

                var stagedResult = await ExecuteGitNoFsMonitorAsync(
                    trimmedPath,
                    ["diff", "--cached", "--name-only"],
                    cancellationToken: cancellationToken);
                var hasStagedEntries = stagedResult.StandardOutput
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Length > 0;

                if (hasStagedEntries)
                {
                    return await CreateEmptyRootCommitPreservingIndexAsync(trimmedPath, cancellationToken);
                }
            }

            // Create an initial empty commit with NCF's per-command identity so HEAD is valid
            // without staging untracked host files or mutating host .git/config.
            var commitArgs = GitCommitIdentityConstants.PrependIdentityConfigArguments(
                "commit",
                "--allow-empty",
                "-m",
                InitialRepositoryCommitMessage,
                "--no-verify");
            var commitResult = await ExecuteGitNoFsMonitorAsync(trimmedPath, commitArgs, cancellationToken: cancellationToken);
            return commitResult.ExitCode == 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to initialize Git repository in '{DirectoryPath}'", trimmedPath);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<Workspace> ProvisionWorkspaceAsync(
        WorkspaceCreationModel model,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(model.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(model.RepositoryPath);

        var fullRepoPath = WorkspacePathValidationHelper.CanonicalizeAndValidateHostPath(model.RepositoryPath);
        if (!Directory.Exists(fullRepoPath))
        {
            throw new ArgumentException($"Repository directory '{fullRepoPath}' does not exist.", nameof(model));
        }

        var trimmedName = model.Name.Trim();
        var existingWorkspaces = await _workspaceRepository.GetAllAsync(cancellationToken);
        if (existingWorkspaces.Any(w => string.Equals(w.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw WorkspaceConflictException.DuplicateName(trimmedName);
        }

        if (existingWorkspaces.Any(w => WorkspacePathValidationHelper.ArePathsEqual(w.RepositoryPath, fullRepoPath)))
        {
            throw WorkspaceConflictException.DuplicateRepositoryPath(fullRepoPath);
        }

        if (await IsGitRepositoryAsync(fullRepoPath, cancellationToken) && await HasUnbornHeadAsync(fullRepoPath, cancellationToken))
        {
            throw new InvalidOperationException(
                $"Repository '{fullRepoPath}' has no commits yet (unborn HEAD). Create an initial commit (for example: 'git commit --allow-empty -m \"Initial commit\"') before onboarding into NightCodeForge.");
        }

        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var requiresWsl = model.ExecutionMode == ExecutionMode.WslDirect ||
                          (isWindows && model.ExecutionMode == ExecutionMode.ContainerSandbox);
        string? wslDistro = null;
        if (requiresWsl && isWindows)
        {
            var wslProbe = _wslMetadataService.ProbeEnvironment();
            if (!string.IsNullOrWhiteSpace(model.WslDistribution))
            {
                var requestedDistro = model.WslDistribution.Trim();
                if (!wslProbe.IsAvailable)
                {
                    throw new InvalidOperationException(
                        $"WSL2 is unavailable: {wslProbe.ErrorMessage ?? "No installed WSL2 Linux distributions were found."} Install a WSL2 distribution or switch to Bare Host execution mode.");
                }

                var matchedDistro = wslProbe.AvailableDistributions.FirstOrDefault(
                    d => string.Equals(d, requestedDistro, StringComparison.OrdinalIgnoreCase));
                if (matchedDistro is null)
                {
                    var installedSummary = wslProbe.AvailableDistributions.Count > 0
                        ? string.Join(", ", wslProbe.AvailableDistributions)
                        : "none";
                    throw new InvalidOperationException(
                        $"Requested WSL2 distribution '{requestedDistro}' is not installed. Installed distributions: {installedSummary}. Select an installed WSL2 distribution or switch to Bare Host execution mode.");
                }

                wslDistro = matchedDistro;
            }
            else
            {
                if (!wslProbe.IsAvailable || string.IsNullOrWhiteSpace(wslProbe.DefaultDistribution))
                {
                    throw new InvalidOperationException(
                        $"WSL2 is unavailable: {wslProbe.ErrorMessage ?? "No installed WSL2 Linux distributions were found."} Install a WSL2 distribution or switch to Bare Host execution mode.");
                }

                wslDistro = wslProbe.DefaultDistribution.Trim();
            }
        }
        else if (requiresWsl && !string.IsNullOrWhiteSpace(model.WslDistribution))
        {
            wslDistro = model.WslDistribution.Trim();
        }

        // 1. Optional Host Git Hygiene (explicit opt-in only) before mirror clone
        if (model.ConfigureCrossPlatformHygiene)
        {
            progress?.Report("Applying opt-in cross-platform Git hygiene to host repository...");
            var hygieneResult = await _gitMirrorSyncService.ApplyHostGitHygieneAsync(fullRepoPath, cancellationToken);
            if (!string.IsNullOrWhiteSpace(hygieneResult.WarningMessage))
            {
                _logger.LogWarning("Host Git hygiene warning for '{RepoPath}': {Warning}", fullRepoPath, hygieneResult.WarningMessage);
                progress?.Report($"{WarningProgressPrefix}{hygieneResult.WarningMessage}");
            }
        }

        var normalizedContainerImage = string.IsNullOrWhiteSpace(model.ContainerImage)
            ? null
            : model.ContainerImage.Trim();

        var hasExplicitContainerOptions = model.HasContainerCapabilityOverrides ||
                                          model.IncludePlaywrightDeps ||
                                          model.IncludeAndroidSdk ||
                                          !string.IsNullOrWhiteSpace(model.DotnetWorkloadsText) ||
                                          !string.IsNullOrWhiteSpace(model.ContainerPlatform);

        if (hasExplicitContainerOptions)
        {
            progress?.Report("Persisting container capability overrides to .nightcodeforge/config.json...");
            var existingContainer = WorkspaceContainerConfigStore.Read(fullRepoPath);
            var mergedContainer = WorkspaceContainerConfigStore.MergeCapabilityFields(
                existingContainer,
                model.IncludePlaywrightDeps,
                model.IncludeAndroidSdk,
                model.DotnetWorkloadsText,
                model.ContainerPlatform);
            WorkspaceContainerConfigStore.Save(fullRepoPath, mergedContainer);
        }

        progress?.Report("Creating workspace database record...");

        var workspace = new Workspace
        {
            Name = model.Name.Trim(),
            Emoji = WorkspacePresentationHelper.ResolveEmoji(model.Emoji),
            ColorCode = WorkspacePresentationHelper.ResolveColor(model.ColorCode, WorkspacePresentationHelper.DefaultColor),
            RepositoryPath = fullRepoPath,
            DefaultBaseBranch = string.IsNullOrWhiteSpace(model.DefaultBaseBranch) ? "main" : model.DefaultBaseBranch.Trim(),
            ExecutionMode = model.ExecutionMode,
            ContainerImage = normalizedContainerImage,
            WslDistribution = wslDistro,
            BuildTimeoutSeconds = model.BuildTimeoutSeconds,
            TestTimeoutSeconds = model.TestTimeoutSeconds,
            GitHubSettings = model.GitHubSettings?.Clone() ?? new GitHubIntegrationSettings(),
            CreatedAt = DateTime.UtcNow
        };

        workspace = await _workspaceRepository.CreateAsync(workspace, cancellationToken);

        // 2. Ext4 Mirror Setup (skipped for BareHost)
        if (workspace.ExecutionMode == ExecutionMode.BareHost)
        {
            progress?.Report("Skipping Ext4 mirror (Bare Host execution mode)...");
        }
        else
        {
            try
            {
                progress?.Report("Configuring host repository and initializing Ext4 mirror...");
                var targetMirrorDir = !string.IsNullOrWhiteSpace(workspace.WslDistribution)
                    ? _pathResolver.GetAgentWorkingClonePath(workspace.Id, workspace.WslDistribution)
                    : _pathResolver.GetAgentWorkingClonePath(workspace.Id);
                var ext4Path = await _gitMirrorSyncService.InitializeMirrorAsync(workspace, targetMirrorDir, cancellationToken);
                workspace.Ext4MirrorPath = ext4Path;
                await _workspaceRepository.UpdateAsync(workspace, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ext4 mirror initialization failed for workspace #{WorkspaceId}. Rolling back workspace database record.", workspace.Id);
                try
                {
                    await _workspaceRepository.DeleteAsync(workspace.Id, CancellationToken.None);
                }
                catch (Exception rollbackEx)
                {
                    _logger.LogError(rollbackEx, "Failed to roll back workspace #{WorkspaceId} after Ext4 mirror initialization failure.", workspace.Id);
                }

                if (ex is OperationCanceledException)
                {
                    throw;
                }

                throw new InvalidOperationException($"Ext4 mirror initialization failed: {ex.Message}", ex);
            }
        }

        // 3. Directory Scaffolding, Optional GitIgnore & Tasks Bidirectional Sync
        progress?.Report(model.ConfigureCrossPlatformHygiene
            ? "Scaffolding docs/tasks/ and ensuring .gitignore entries..."
            : "Scaffolding docs/tasks/...");
        try
        {
            var docsTasksPath = Path.Combine(workspace.RepositoryPath, "docs", "tasks");
            if (!Directory.Exists(docsTasksPath))
            {
                Directory.CreateDirectory(docsTasksPath);
            }

            var docsTranscriptsPath = Path.Combine(workspace.RepositoryPath, "docs", "transcripts");
            if (!Directory.Exists(docsTranscriptsPath))
            {
                Directory.CreateDirectory(docsTranscriptsPath);
            }

            if (model.ConfigureCrossPlatformHygiene)
            {
                await EnsureGitIgnoreEntriesAsync(workspace.RepositoryPath, cancellationToken);
            }

            // Ingest any pre-existing tasks from host docs/tasks/ and mirror to host & agent clone
            progress?.Report("Synchronizing tasks from docs/tasks/...");
            var syncResult = await _diskSyncCoordinator.SyncWorkspaceDocsTasksAsync(workspace, cancellationToken);
            if (syncResult.TasksIngestedOrUpdatedFromDisk > 0)
            {
                progress?.Report($"Imported {syncResult.TasksIngestedOrUpdatedFromDisk} task(s) from docs/tasks/.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to synchronize docs/tasks or update .gitignore in {RepositoryPath}", workspace.RepositoryPath);
        }

        // 4. Markdown Sync Watcher Registration
        progress?.Report("Registering task markdown sync watcher...");
        try
        {
            _markdownSyncService.StartWatching(workspace.Id, workspace.RepositoryPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start markdown sync watcher for workspace {WorkspaceId}", workspace.Id);
        }

        // 5. Agent Profiles Configuration
        progress?.Report("Configuring agent profiles...");
        try
        {
            var configuredModel = _configuration["LlmProvider:DefaultModelId"] ?? _configuration["LlmProvider:ModelId"];
            var defaultModel = !string.IsNullOrWhiteSpace(configuredModel) ? configuredModel.Trim() : string.Empty;

            if (model.UseDedicatedAgentProfiles)
            {
                var dedicatedModel = !string.IsNullOrWhiteSpace(model.DedicatedModelName)
                    ? model.DedicatedModelName.Trim()
                    : defaultModel;

                var standardProfiles = AgentProfile.CreateStandardGlobalProfiles(dedicatedModel);
                var dedicatedProfiles = standardProfiles.Select(p =>
                {
                    var cloned = AgentProfileAcpPresentationHelper.CloneToDedicatedProfile(p, workspace.Id, workspace.Name);
                    cloned.StageDirectives = new Dictionary<string, string> { [p.Id] = "Dedicated workspace override" };
                    return cloned;
                }).ToList();

                workspace.AgentProfiles = dedicatedProfiles;
                await _workspaceRepository.UpdateAsync(workspace, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent profiles configuration encountered an issue for workspace {WorkspaceId}. Continuing provisioning.", workspace.Id);
        }

        progress?.Report("Workspace provisioning complete!");
        return workspace;
    }

    private async Task<bool> CreateEmptyRootCommitPreservingIndexAsync(string repoPath, CancellationToken cancellationToken)
    {
        var tempIndexPath = Path.Combine(Path.GetTempPath(), $"ncf-empty-init-idx-{Guid.NewGuid():N}");
        var indexEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [GitIndexFileEnvVar] = tempIndexPath
        };

        try
        {
            var writeTreeResult = await ExecuteGitNoFsMonitorAsync(
                repoPath,
                ["write-tree"],
                timeoutSeconds: null,
                environmentVariables: indexEnv,
                cancellationToken: cancellationToken);
            var emptyTreeSha = writeTreeResult.StandardOutput.Trim();
            if (writeTreeResult.ExitCode != 0 || string.IsNullOrWhiteSpace(emptyTreeSha))
            {
                return false;
            }

            var commitTreeEnv = GitCommitIdentityConstants.CreateIdentityEnvironmentVariables(indexEnv);
            var commitTreeArgs = GitCommitIdentityConstants.PrependIdentityConfigArguments(
                "commit-tree",
                emptyTreeSha,
                "-m",
                InitialRepositoryCommitMessage);
            var commitTreeResult = await ExecuteGitNoFsMonitorAsync(
                repoPath,
                commitTreeArgs,
                timeoutSeconds: null,
                environmentVariables: commitTreeEnv,
                cancellationToken: cancellationToken);
            var commitSha = commitTreeResult.StandardOutput.Trim();
            if (commitTreeResult.ExitCode != 0 || string.IsNullOrWhiteSpace(commitSha))
            {
                return false;
            }

            var updateRefResult = await ExecuteGitNoFsMonitorAsync(
                repoPath,
                ["update-ref", "HEAD", commitSha],
                cancellationToken: cancellationToken);
            return updateRefResult.ExitCode == 0;
        }
        finally
        {
            if (File.Exists(tempIndexPath))
            {
                try
                {
                    File.Delete(tempIndexPath);
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "Best-effort cleanup failed for temporary index '{TempIndexPath}'.", tempIndexPath);
                }
            }
        }
    }

    private async Task<bool> IsGitRepositoryAsync(string directoryPath, CancellationToken cancellationToken)
    {
        if (CheckIfGitRepository(directoryPath))
        {
            return true;
        }

        if (!Directory.Exists(directoryPath))
        {
            return false;
        }

        try
        {
            var checkResult = await ExecuteGitNoFsMonitorAsync(
                directoryPath,
                ["rev-parse", "--is-inside-work-tree"],
                cancellationToken: cancellationToken);
            return checkResult.ExitCode == 0 &&
                   checkResult.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Directory '{DirectoryPath}' is not inside a Git work tree.", directoryPath);
            return false;
        }
    }

    private async Task<bool> HasUnbornHeadAsync(string directoryPath, CancellationToken cancellationToken)
    {
        try
        {
            var headResult = await ExecuteGitNoFsMonitorAsync(
                directoryPath,
                ["rev-parse", "--verify", "HEAD"],
                cancellationToken: cancellationToken);
            return headResult.ExitCode != 0;
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Repository at '{DirectoryPath}' has no valid HEAD commit yet (unborn HEAD).", directoryPath);
            return true;
        }
    }

    private bool CheckIfGitRepository(string directoryPath)
    {
        try
        {
            var gitDir = Path.Combine(directoryPath, ".git");
            return Directory.Exists(gitDir) || File.Exists(gitDir);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            _logger.LogDebug(ex, "Failed to inspect .git directory at '{DirectoryPath}'.", directoryPath);
            return false;
        }
    }

    private async Task<IReadOnlyList<string>> ProbeBranchesAsync(string directoryPath, CancellationToken cancellationToken)
    {
        var branches = new List<string>();
        try
        {
            var branchResult = await ExecuteGitNoFsMonitorAsync(
                directoryPath,
                ["branch", "--format=%(refname:short)"],
                cancellationToken: cancellationToken);

            if (branchResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(branchResult.StandardOutput))
            {
                var lines = branchResult.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var line in lines)
                {
                    var b = line.Trim('*', ' ');
                    if (!string.IsNullOrWhiteSpace(b) && !branches.Contains(b))
                    {
                        branches.Add(b);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to query Git branches in '{DirectoryPath}'", directoryPath);
        }

        return branches;
    }

    private const string OriginRemoteName = "origin";
    private const string FetchRemoteTypeToken = "(fetch)";

    private async Task<(IReadOnlyList<string> RemoteUrls, string? OriginRemoteUrl)> ProbeRemotesAsync(string directoryPath, CancellationToken cancellationToken)
    {
        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? originFetchUrl = null;
        string? originFallbackUrl = null;
        try
        {
            var remoteResult = await ExecuteGitNoFsMonitorAsync(
                directoryPath,
                ["remote", "-v"],
                cancellationToken: cancellationToken);

            if (remoteResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(remoteResult.StandardOutput))
            {
                var lines = remoteResult.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var line in lines)
                {
                    var parts = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                    {
                        continue;
                    }

                    var remoteName = parts[0];
                    var redactedUrl = GitCredentialRedactor.Redact(parts[1]);
                    if (string.IsNullOrWhiteSpace(redactedUrl))
                    {
                        continue;
                    }

                    if (seen.Add(redactedUrl))
                    {
                        urls.Add(redactedUrl);
                    }

                    if (string.Equals(remoteName, OriginRemoteName, StringComparison.Ordinal))
                    {
                        originFallbackUrl ??= redactedUrl;
                        if (parts.Length >= 3 && string.Equals(parts[2], FetchRemoteTypeToken, StringComparison.OrdinalIgnoreCase))
                        {
                            originFetchUrl ??= redactedUrl;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to probe Git remotes in '{DirectoryPath}'.", directoryPath);
        }

        return (urls, originFetchUrl ?? originFallbackUrl);
    }

    private sealed record SubmoduleProbeSummary(
        bool HasSubmodules,
        int SubmoduleCount,
        int UninitializedSubmoduleCount,
        int DirtySubmoduleCount,
        string? SubmoduleWarning);

    private async Task<SubmoduleProbeSummary> ProbeSubmodulesAsync(string directoryPath, CancellationToken cancellationToken)
    {
        var gitModulesPath = Path.Combine(directoryPath, GitSubmoduleConstants.GitModulesFileName);
        if (!File.Exists(gitModulesPath))
        {
            return new SubmoduleProbeSummary(false, 0, 0, 0, null);
        }

        IReadOnlyList<GitSubmoduleEntry> declared;
        try
        {
            var content = await File.ReadAllTextAsync(gitModulesPath, cancellationToken).ConfigureAwait(false);
            declared = GitSubmoduleHelper.ParseDeclaredSubmodules(content);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to read {FileName} in '{DirectoryPath}'.", GitSubmoduleConstants.GitModulesFileName, directoryPath);
            var warning = GitCredentialRedactor.Redact(
                $"Failed to read {GitSubmoduleConstants.GitModulesFileName}: {ex.Message}");
            return new SubmoduleProbeSummary(false, 0, 0, 0, warning);
        }

        // Empty, whitespace-only, or comment-only .gitmodules must return healthy with zero warnings.
        if (declared.Count == 0)
        {
            return new SubmoduleProbeSummary(false, 0, 0, 0, null);
        }

        try
        {
            var statusResult = await ExecuteGitNoFsMonitorAsync(
                directoryPath,
                [
                    GitSubmoduleConstants.SubmoduleCommand,
                    GitSubmoduleConstants.SubmoduleStatusCommand,
                    GitSubmoduleConstants.RecursiveFlag
                ],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (statusResult.ExitCode != 0)
            {
                var redactedErr = GitCredentialRedactor.Redact(
                    string.IsNullOrWhiteSpace(statusResult.StandardError) ? statusResult.StandardOutput : statusResult.StandardError).Trim();
                var warning = GitCredentialRedactor.Redact(
                    $"Failed to inspect Git submodules ({redactedErr}). Run '{GitSubmoduleConstants.SubmoduleUpdateRemediationCommand}'.");
                return new SubmoduleProbeSummary(true, declared.Count, 0, 0, warning);
            }

            var parsed = GitSubmoduleHelper.ParseSubmoduleStatusOutput(statusResult.StandardOutput);
            var totalCount = Math.Max(declared.Count, parsed.TotalCount);
            var uninitializedCount = parsed.UninitializedPaths.Count;
            var dirtyCount = parsed.ModifiedOrDirtyPaths.Count + parsed.ConflictPaths.Count;
            var warningMessage = GitSubmoduleHelper.BuildSubmoduleWarning(parsed);

            return new SubmoduleProbeSummary(true, totalCount, uninitializedCount, dirtyCount, warningMessage);
        }
        catch (GitCommandException ex)
        {
            var redactedErr = GitCredentialRedactor.Redact(
                string.IsNullOrWhiteSpace(ex.StandardError) ? ex.Message : ex.StandardError).Trim();
            _logger.LogWarning(ex, "Failed to query recursive submodule status in '{DirectoryPath}': {Error}", directoryPath, redactedErr);
            var warning = GitCredentialRedactor.Redact(
                $"Failed to inspect Git submodules ({redactedErr}). Run '{GitSubmoduleConstants.SubmoduleUpdateRemediationCommand}'.");
            return new SubmoduleProbeSummary(true, declared.Count, 0, 0, warning);
        }
    }

    private Task<GitCommandResult> ExecuteGitNoFsMonitorAsync(
        string workingDirectory,
        IEnumerable<string> arguments,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        CancellationToken cancellationToken = default)
    {
        var args = arguments is ICollection<string> col
            ? new List<string>(NoFsMonitorGitArgs.Length + col.Count)
            : new List<string>();
        args.AddRange(NoFsMonitorGitArgs);
        args.AddRange(arguments);
        return _gitCliRunner.ExecuteAsync(
            workingDirectory,
            args,
            timeoutSeconds: timeoutSeconds,
            environmentVariables: environmentVariables,
            cancellationToken: cancellationToken);
    }

    private static readonly string[] PreferredDefaultBranches = ["main", "master", "develop"];

    internal static string ResolveDefaultBaseBranch(IReadOnlyList<string> branches)
    {
        if (branches.Count == 0)
        {
            return "main";
        }

        foreach (var preferred in PreferredDefaultBranches)
        {
            var exact = branches.FirstOrDefault(b => string.Equals(b, preferred, StringComparison.Ordinal));
            if (exact is not null)
            {
                return exact;
            }

            var caseInsensitive = branches.FirstOrDefault(b => string.Equals(b, preferred, StringComparison.OrdinalIgnoreCase));
            if (caseInsensitive is not null)
            {
                return caseInsensitive;
            }
        }

        return branches[0];
    }

    private static string DetectTechStack(string directoryPath)
    {
        var detected = CodeStackPresets.Detect(directoryPath);
        return detected?.DisplayName ?? detected?.Name ?? "General / Polyglot";
    }

    private bool CheckHasAgentGuidelines(string directoryPath)
    {
        try
        {
            return File.Exists(Path.Combine(directoryPath, "AGENTS.md")) ||
                   File.Exists(Path.Combine(directoryPath, ".agents", "AGENTS.md")) ||
                   File.Exists(Path.Combine(directoryPath, "CLAUDE.md"));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            _logger.LogDebug(ex, "Failed to inspect agent guideline files in '{DirectoryPath}'.", directoryPath);
            return false;
        }
    }

    private async Task EnsureGitIgnoreEntriesAsync(string repoPath, CancellationToken cancellationToken)
    {
        try
        {
            var gitignorePath = Path.Combine(repoPath, ".gitignore");
            var existingContent = File.Exists(gitignorePath)
                ? await File.ReadAllTextAsync(gitignorePath, cancellationToken)
                : null;

            var updatedContent = NightCodeForge.Core.Services.GitignorePreparer.Prepare(existingContent);
            if (!string.Equals(existingContent?.Replace("\r\n", "\n"), updatedContent.Replace("\r\n", "\n"), StringComparison.Ordinal))
            {
                await File.WriteAllTextAsync(gitignorePath, updatedContent, cancellationToken);
                _logger.LogInformation("Configured .gitignore in '{GitIgnorePath}'", gitignorePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to ensure .gitignore entries in '{RepoPath}'", repoPath);
        }
    }
}
