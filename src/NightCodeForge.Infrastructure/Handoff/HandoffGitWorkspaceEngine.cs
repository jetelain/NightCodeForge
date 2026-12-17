using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Transport-agnostic engine for packaging and restoring per-workspace Git state
/// (host repository + NCF ext4 <c>clone</c>), dirty-tree patches, untracked artifacts,
/// gitignored <c>docs/</c>, attachments (with symlink materialization), and Tier 2 memory.
/// </summary>
public sealed class HandoffGitWorkspaceEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IGitCliRunner _gitCliRunner;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly ILogger<HandoffGitWorkspaceEngine> _logger;

    internal bool? IsWindowsOverride { get; set; }

    internal Func<string, string, (string HostStagingPath, string GitCliArgPath)>? WslStagingPathFactoryOverride { get; set; }

    internal Func<string, string, bool>? ShouldStageInWslOverride { get; set; }

    public HandoffGitWorkspaceEngine(
        IGitCliRunner gitCliRunner,
        IWorkspacePathResolver pathResolver,
        IWslMetadataService wslMetadataService,
        ILogger<HandoffGitWorkspaceEngine> logger)
    {
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<HandoffWorkspaceManifest> ExportWorkspacePayloadAsync(
        Workspace workspace,
        IReadOnlyList<TaskAttachment> attachments,
        HandoffDirtyTreePolicy dirtyPolicy,
        string workspaceStagingDir,
        HandoffDeltaFilter? deltaFilter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceStagingDir);

        Directory.CreateDirectory(workspaceStagingDir);

        if (string.IsNullOrWhiteSpace(workspace.RepositoryPath) || !Directory.Exists(workspace.RepositoryPath))
        {
            throw new DirectoryNotFoundException(
                $"Host repository path '{workspace.RepositoryPath}' for workspace '{workspace.Name}' ({workspace.Uid}) does not exist.");
        }

        // 1. Host repository state
        var hostRepoPath = workspace.RepositoryPath;
        var rootCommits = await ReadRootCommitsAsync(hostRepoPath, cancellationToken).ConfigureAwait(false);
        var hostBranches = await ReadRefsAsync(hostRepoPath, "refs/heads", shortName: true, cancellationToken).ConfigureAwait(false);
        var (headRef, headCommit) = await ReadHeadStateAsync(hostRepoPath, cancellationToken).ConfigureAwait(false);
        var remotes = await ReadSanitizedRemotesAsync(hostRepoPath, cancellationToken).ConfigureAwait(false);

        await File.WriteAllTextAsync(
            Path.Combine(workspaceStagingDir, HandoffConstants.RemotesFileName),
            JsonSerializer.Serialize(remotes, JsonOptions),
            cancellationToken).ConfigureAwait(false);

        IReadOnlySet<string>? knownHostCommits = null;
        deltaFilter?.KnownHostCommitsByWorkspace?.TryGetValue(workspace.Uid, out knownHostCommits);

        var hostBundlePath = Path.Combine(workspaceStagingDir, HandoffConstants.HostBundleFileName);
        var hasHostBundle = await TryCreateGitBundleAsync(
            hostRepoPath,
            hostBundlePath,
            knownHostCommits,
            cancellationToken).ConfigureAwait(false);

        // 2. Dirty tree policy & untracked files
        var (dirtyIncluded, hasDirtyPatch, untrackedCount) = await PackageDirtyTreeAsync(
            hostRepoPath,
            dirtyPolicy,
            workspaceStagingDir,
            cancellationToken).ConfigureAwait(false);

        // 3. Gitignored workspace artifacts: docs/tasks/, docs/transcripts/, untracked .nightcodeforge/
        var docsCount = await PackageWorkspaceDocsAndDotNcfAsync(hostRepoPath, workspaceStagingDir, cancellationToken).ConfigureAwait(false);

        // 4. NCF ext4 clone Git state
        var hasCloneBundle = false;
        IReadOnlyList<HandoffGitRef> cloneRefs = [];
        var cloneTargetPath = ResolveSourceClonePath(workspace);
        var hostClonePath = TryToHostPath(cloneTargetPath, workspace.WslDistribution);

        if (!string.IsNullOrWhiteSpace(hostClonePath) &&
            Directory.Exists(hostClonePath) &&
            await IsGitWorkTreeAsync(hostClonePath, cancellationToken).ConfigureAwait(false))
        {
            cloneRefs = await ReadRefsAsync(hostClonePath, ["refs/heads", "refs/tags"], shortName: false, cancellationToken).ConfigureAwait(false);

            IReadOnlySet<string>? knownCloneCommits = null;
            deltaFilter?.KnownCloneCommitsByWorkspace?.TryGetValue(workspace.Uid, out knownCloneCommits);

            var cloneBundlePath = Path.Combine(workspaceStagingDir, HandoffConstants.CloneBundleFileName);
            hasCloneBundle = await TryCreateGitBundleAsync(
                hostClonePath,
                cloneBundlePath,
                knownCloneCommits,
                cancellationToken,
                workspace.WslDistribution).ConfigureAwait(false);
        }

        // 5. Workspace attachments (dereferencing symlinks cleanly)
        IReadOnlySet<string>? knownAttachmentShas = null;
        deltaFilter?.KnownAttachmentSha256ByWorkspace?.TryGetValue(workspace.Uid, out knownAttachmentShas);
        var attachmentDigests = await PackageAttachmentsAsync(
            workspace,
            attachments,
            workspaceStagingDir,
            knownAttachmentShas,
            cancellationToken).ConfigureAwait(false);

        // 6. Tier 2 local memory (~/.nightcodeforge/wks/{id}/memory/*.md)
        var memoryCount = await PackageLocalMemoryAsync(workspace, workspaceStagingDir, cancellationToken).ConfigureAwait(false);

        var sourceFolderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(hostRepoPath));
        return new HandoffWorkspaceManifest
        {
            Uid = workspace.Uid,
            Name = workspace.Name,
            SourceRepoFolderName = sourceFolderName,
            DefaultBaseBranch = workspace.DefaultBaseBranch,
            ExecutionMode = workspace.ExecutionMode,
            HasHostGitBundle = hasHostBundle,
            HostRootCommits = rootCommits,
            HostHeadRef = headRef,
            HostHeadCommit = headCommit,
            HostBranches = hostBranches,
            DirtyTreeIncluded = dirtyIncluded,
            HasDirtyPatch = hasDirtyPatch,
            UntrackedFileCount = untrackedCount,
            DocsArtifactCount = docsCount,
            HasCloneGitBundle = hasCloneBundle,
            CloneRefs = cloneRefs,
            AttachmentDigests = attachmentDigests,
            MemoryFileCount = memoryCount
        };
    }

    public async Task RestoreWorkspacePayloadAsync(
        HandoffWorkspaceManifest wsManifest,
        WorkspaceMachineBinding binding,
        int workspaceId,
        string extractedWorkspaceDir,
        bool allowDirtyTargetOverwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wsManifest);
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(extractedWorkspaceDir);

        var targetRepoPath = Path.GetFullPath(binding.RepositoryPath);
        await RestoreHostRepositoryAsync(
            wsManifest,
            targetRepoPath,
            extractedWorkspaceDir,
            allowDirtyTargetOverwrite,
            cancellationToken).ConfigureAwait(false);

        await RestoreCloneRepositoryAsync(
            wsManifest,
            binding,
            workspaceId,
            targetRepoPath,
            extractedWorkspaceDir,
            cancellationToken).ConfigureAwait(false);

        await RestoreAttachmentsAndMemoryAsync(
            wsManifest,
            binding,
            workspaceId,
            extractedWorkspaceDir,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RestoreHostRepositoryAsync(
        HandoffWorkspaceManifest wsManifest,
        string targetRepoPath,
        string extractedWorkspaceDir,
        bool allowDirtyTargetOverwrite,
        CancellationToken cancellationToken)
    {
        var dotGitPath = Path.Combine(targetRepoPath, ".git");
        var repoExists = Directory.Exists(targetRepoPath) && (Directory.Exists(dotGitPath) || File.Exists(dotGitPath));

        if (!repoExists)
        {
            Directory.CreateDirectory(targetRepoPath);
            await _gitCliRunner.ExecuteAsync(targetRepoPath, ["init"], cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var isDirty = await HasWorkingTreeChangesAsync(targetRepoPath, cancellationToken).ConfigureAwait(false);
            if (isDirty)
            {
                if (!allowDirtyTargetOverwrite)
                {
                    throw new HandoffDirtyTargetRepositoryException(
                        targetRepoPath,
                        $"Target repository '{targetRepoPath}' has uncommitted changes. Clean or stash changes before importing (or explicitly allow dirty target overwrite).");
                }

                await _gitCliRunner.ExecuteAsync(targetRepoPath, ["reset", "--hard"], cancellationToken: cancellationToken).ConfigureAwait(false);
                await _gitCliRunner.ExecuteAsync(targetRepoPath, ["clean", "-fd"], cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            await CreateSafetyBackupRefsAsync(targetRepoPath, cancellationToken).ConfigureAwait(false);
        }

        // Configure host .git/config before checkout/apply so line-ending settings apply consistently and without Commit-creating helpers.
        await _gitCliRunner.ExecuteAsync(targetRepoPath, ["config", "receive.denyCurrentBranch", "updateInstead"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        await _gitCliRunner.ExecuteAsync(targetRepoPath, ["config", "--local", "core.autocrlf", "false"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var hostBundlePath = Path.Combine(extractedWorkspaceDir, HandoffConstants.HostBundleFileName);
        if (wsManifest.HasHostGitBundle && File.Exists(hostBundlePath))
        {
            if (repoExists && await HasHeadCommitAsync(targetRepoPath, cancellationToken).ConfigureAwait(false))
            {
                await _gitCliRunner.ExecuteAsync(targetRepoPath, ["checkout", "--detach", "HEAD"], cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            await ExecuteWithStagedInputFileAsync(
                targetRepoPath,
                hostBundlePath,
                async bundleArg =>
                {
                    await _gitCliRunner.ExecuteAsync(
                        targetRepoPath,
                        ["fetch", "--update-head-ok", bundleArg, "+refs/heads/*:refs/heads/*", "+refs/tags/*:refs/tags/*"],
                        timeoutSeconds: HandoffConstants.GitBundleOperationTimeoutSeconds,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(wsManifest.HostHeadRef) &&
                        !string.IsNullOrWhiteSpace(wsManifest.HostHeadCommit) &&
                        !await CommitExistsAsync(targetRepoPath, wsManifest.HostHeadCommit, cancellationToken).ConfigureAwait(false))
                    {
                        await _gitCliRunner.ExecuteAsync(
                            targetRepoPath,
                            ["fetch", bundleArg, "HEAD"],
                            timeoutSeconds: HandoffConstants.GitBundleOperationTimeoutSeconds,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }

        if (wsManifest.HasHostGitBundle || (repoExists && await HasHeadCommitAsync(targetRepoPath, cancellationToken).ConfigureAwait(false)))
        {
            await CheckoutRestoredHeadAsync(targetRepoPath, wsManifest.HostHeadRef, wsManifest.HostHeadCommit, wsManifest.DefaultBaseBranch, cancellationToken)
                .ConfigureAwait(false);
        }

        var remotesPath = Path.Combine(extractedWorkspaceDir, HandoffConstants.RemotesFileName);
        if (File.Exists(remotesPath))
        {
            var json = await File.ReadAllTextAsync(remotesPath, cancellationToken).ConfigureAwait(false);
            var remotes = JsonSerializer.Deserialize<List<HandoffRemoteDefinition>>(json, JsonOptions) ?? [];
            await ReconcileSanitizedRemotesAsync(targetRepoPath, remotes, cancellationToken).ConfigureAwait(false);
        }

        await RestoreDirtyTreeAsync(targetRepoPath, extractedWorkspaceDir, cancellationToken).ConfigureAwait(false);
        await RestoreDocsAndDotNcfAsync(targetRepoPath, extractedWorkspaceDir, cancellationToken).ConfigureAwait(false);
    }

    private async Task RestoreCloneRepositoryAsync(
        HandoffWorkspaceManifest wsManifest,
        WorkspaceMachineBinding binding,
        int workspaceId,
        string targetRepoPath,
        string extractedWorkspaceDir,
        CancellationToken cancellationToken)
    {
        var wslDistro = string.IsNullOrWhiteSpace(binding.WslDistribution) ? null : binding.WslDistribution.Trim();
        var agentWorkspaceRoot = wslDistro != null
            ? _pathResolver.GetAgentWorkspaceRootPath(workspaceId, wslDistro)
            : _pathResolver.GetAgentWorkspaceRootPath(workspaceId);
        var hostWorkspaceRoot = TryToHostPath(agentWorkspaceRoot, wslDistro);
        if (!wsManifest.HasCloneGitBundle &&
            wsManifest.ExecutionMode == ExecutionMode.BareHost &&
            (string.IsNullOrWhiteSpace(hostWorkspaceRoot) || !Directory.Exists(hostWorkspaceRoot)))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(hostWorkspaceRoot))
        {
            throw new HandoffBindingException($"Could not resolve host workspace root for '{agentWorkspaceRoot}'.");
        }

        Directory.CreateDirectory(hostWorkspaceRoot);

        // Remove stale task-* worktree directories on target before restoring clone
        foreach (var dir in Directory.EnumerateDirectories(hostWorkspaceRoot, "task-*"))
        {
            DeleteDirectoryForce(dir);
        }

        var cloneTargetPath = $"{agentWorkspaceRoot.TrimEnd('/')}/clone";
        var hostClonePath = TryToHostPath(cloneTargetPath, wslDistro);
        if (string.IsNullOrWhiteSpace(hostClonePath))
        {
            throw new HandoffBindingException($"Could not resolve host clone path for '{cloneTargetPath}'.");
        }

        var cloneBundlePath = Path.Combine(extractedWorkspaceDir, HandoffConstants.CloneBundleFileName);
        if (wsManifest.HasCloneGitBundle && File.Exists(cloneBundlePath))
        {
            var cloneExists = Directory.Exists(hostClonePath) &&
                              await IsGitWorkTreeAsync(hostClonePath, cancellationToken).ConfigureAwait(false) &&
                              await HasAnyRefsOrHeadAsync(hostClonePath, cancellationToken).ConfigureAwait(false);

            if (!cloneExists)
            {
                if (Directory.Exists(hostClonePath))
                {
                    DeleteDirectoryForce(hostClonePath);
                }

                Directory.CreateDirectory(hostClonePath);
                await _gitCliRunner.ExecuteAsync(hostClonePath, ["init"], cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                GitWorktreeMetadataSanitizer.Sanitize(hostClonePath, _pathResolver, _logger, wslDistribution: wslDistro);
                try
                {
                    await _gitCliRunner.ExecuteAsync(hostClonePath, ["worktree", "prune"], cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (GitCommandException ex)
                {
                    _logger.LogDebug(ex, "Best-effort worktree prune in '{ClonePath}' failed.", hostClonePath);
                }

                await CreateSafetyBackupRefsAsync(hostClonePath, cancellationToken).ConfigureAwait(false);
                if (await HasHeadCommitAsync(hostClonePath, cancellationToken).ConfigureAwait(false))
                {
                    await _gitCliRunner.ExecuteAsync(hostClonePath, ["checkout", "--detach", "HEAD"], cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }

            await ExecuteWithStagedInputFileAsync(
                hostClonePath,
                cloneBundlePath,
                bundleArg => _gitCliRunner.ExecuteAsync(
                    hostClonePath,
                    ["fetch", "--update-head-ok", bundleArg, "+refs/heads/*:refs/heads/*", "+refs/tags/*:refs/tags/*"],
                    timeoutSeconds: HandoffConstants.GitBundleOperationTimeoutSeconds,
                    cancellationToken: cancellationToken),
                cancellationToken,
                wslDistro).ConfigureAwait(false);

            await _gitCliRunner.ExecuteAsync(hostClonePath, ["config", "--local", "core.autocrlf", "false"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            await CheckoutRestoredHeadAsync(
                hostClonePath,
                wsManifest.HostHeadRef,
                null,
                wsManifest.DefaultBaseBranch,
                cancellationToken).ConfigureAwait(false);

            await ConfigureCloneRemotesAndSettingsAsync(hostClonePath, cloneTargetPath, targetRepoPath, cancellationToken).ConfigureAwait(false);
        }
        else if (Directory.Exists(hostClonePath) && await IsGitWorkTreeAsync(hostClonePath, cancellationToken).ConfigureAwait(false))
        {
            GitWorktreeMetadataSanitizer.Sanitize(hostClonePath, _pathResolver, _logger, wslDistribution: wslDistro);
            await _gitCliRunner.ExecuteAsync(hostClonePath, ["worktree", "prune"], cancellationToken: cancellationToken).ConfigureAwait(false);
            await ConfigureCloneRemotesAndSettingsAsync(hostClonePath, cloneTargetPath, targetRepoPath, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ConfigureCloneRemotesAndSettingsAsync(
        string hostClonePath,
        string logicalClonePath,
        string targetRepoPath,
        CancellationToken cancellationToken)
    {
        var hostRemoteUrl = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && WslPathConverter.IsWslPath(logicalClonePath)
            ? _pathResolver.GetHostRemoteUrl(targetRepoPath)
            : targetRepoPath;

        var remoteListResult = await _gitCliRunner.ExecuteAsync(hostClonePath, ["remote"], cancellationToken: cancellationToken).ConfigureAwait(false);
        var existingRemotes = remoteListResult.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var remoteName in new[] { HandoffConstants.HostOriginRemoteName, HandoffConstants.OriginRemoteName })
        {
            if (existingRemotes.Contains(remoteName))
            {
                await _gitCliRunner.ExecuteAsync(hostClonePath, ["remote", "set-url", remoteName, hostRemoteUrl], cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await _gitCliRunner.ExecuteAsync(hostClonePath, ["remote", "add", remoteName, hostRemoteUrl], cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await _gitCliRunner.ExecuteAsync(
            hostClonePath,
            ["config", "checkout.defaultRemote", HandoffConstants.HostOriginRemoteName],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await _gitCliRunner.ExecuteAsync(
            hostClonePath,
            ["config", GitWorktreeMetadataSanitizer.WorktreePruneExpireConfigKey, GitWorktreeMetadataSanitizer.WorktreePruneExpireNeverValue],
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task RestoreAttachmentsAndMemoryAsync(
        HandoffWorkspaceManifest wsManifest,
        WorkspaceMachineBinding binding,
        int workspaceId,
        string extractedWorkspaceDir,
        CancellationToken cancellationToken)
    {
        var wslDistro = string.IsNullOrWhiteSpace(binding.WslDistribution) ? null : binding.WslDistribution.Trim();
        var agentRoot = wslDistro != null
            ? _pathResolver.GetAgentWorkspaceRootPath(workspaceId, wslDistro)
            : _pathResolver.GetAgentWorkspaceRootPath(workspaceId);
        var hostRoot = TryToHostPath(agentRoot, wslDistro);
        if (string.IsNullOrWhiteSpace(hostRoot))
        {
            return;
        }

        var targetAttachmentsDir = Path.Combine(hostRoot, HandoffConstants.AttachmentsDirectoryName);
        var extractedAttachmentsDir = Path.Combine(extractedWorkspaceDir, HandoffConstants.AttachmentsDirectoryName);
        if (wsManifest.AttachmentDigests.Count == 0)
        {
            if (Directory.Exists(targetAttachmentsDir))
            {
                DeleteDirectoryForce(targetAttachmentsDir);
            }
        }
        else
        {
            Directory.CreateDirectory(targetAttachmentsDir);
            if (Directory.Exists(extractedAttachmentsDir))
            {
                await CopyDirectoryValidatedAsync(
                        extractedAttachmentsDir,
                        targetAttachmentsDir,
                        enforceZeroSecrets: false,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            await PruneStaleAttachmentsAsync(targetAttachmentsDir, wsManifest, cancellationToken).ConfigureAwait(false);
        }

        var targetMemoryDir = Path.Combine(hostRoot, HandoffConstants.MemoryDirectoryName);
        var extractedMemoryDir = Path.Combine(extractedWorkspaceDir, HandoffConstants.MemoryDirectoryName);
        if (wsManifest.MemoryFileCount == 0)
        {
            if (Directory.Exists(targetMemoryDir))
            {
                DeleteDirectoryForce(targetMemoryDir);
            }
        }
        else if (Directory.Exists(extractedMemoryDir))
        {
            if (Directory.Exists(targetMemoryDir))
            {
                DeleteDirectoryForce(targetMemoryDir);
            }

            await CopyDirectoryValidatedAsync(
                    extractedMemoryDir,
                    targetMemoryDir,
                    enforceZeroSecrets: true,
                    cancellationToken,
                    archiveCheckPrefix: HandoffConstants.MemoryDirectoryName)
                .ConfigureAwait(false);
        }
    }

    private static async Task PruneStaleAttachmentsAsync(
        string targetAttachmentsDir,
        HandoffWorkspaceManifest wsManifest,
        CancellationToken cancellationToken)
    {
        var expectedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            AttachmentConstants.ManifestFileName
        };

        foreach (var digest in wsManifest.AttachmentDigests)
        {
            if (!string.IsNullOrWhiteSpace(digest.RelativePath))
            {
                var normalized = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(digest.RelativePath.Replace('\\', '/'));
                expectedRelativePaths.Add(normalized);
            }
        }

        var manifestPath = Path.Combine(targetAttachmentsDir, AttachmentConstants.ManifestFileName);
        if (File.Exists(manifestPath))
        {
            var manifestJson = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            var attachmentManifest = JsonSerializer.Deserialize<AttachmentManifest>(manifestJson, JsonOptions);
            if (attachmentManifest?.Attachments != null)
            {
                foreach (var entry in attachmentManifest.Attachments)
                {
                    if (!string.IsNullOrWhiteSpace(entry.MarkdownPath))
                    {
                        var normalizedMd = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(entry.MarkdownPath.Replace('\\', '/'));
                        expectedRelativePaths.Add(normalizedMd);
                    }
                }
            }
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetAttachmentsDir));
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            if (!expectedRelativePaths.Contains(rel))
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(fullRoot, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir, recursive: false);
            }
        }
    }

    private async Task<(bool DirtyIncluded, bool HasDirtyPatch, int UntrackedCount)> PackageDirtyTreeAsync(
        string hostRepoPath,
        HandoffDirtyTreePolicy policy,
        string workspaceStagingDir,
        CancellationToken cancellationToken)
    {
        var statusResult = await _gitCliRunner.ExecuteAsync(
            hostRepoPath,
            ["status", "--porcelain"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var isDirty = !string.IsNullOrWhiteSpace(statusResult.StandardOutput);
        if (!isDirty)
        {
            return (false, false, 0);
        }

        if (policy == HandoffDirtyTreePolicy.AbortOnDirty)
        {
            throw new HandoffDirtyTargetRepositoryException(
                hostRepoPath,
                $"Host repository '{hostRepoPath}' has uncommitted changes and policy is set to AbortOnDirty.");
        }

        if (policy == HandoffDirtyTreePolicy.CommittedOnly)
        {
            return (false, false, 0);
        }

        var dirtyDir = Path.Combine(workspaceStagingDir, HandoffConstants.DirtyDirectoryName);
        Directory.CreateDirectory(dirtyDir);

        var hasPatch = false;
        var stagedRaw = await _gitCliRunner.ExecuteRawAsync(hostRepoPath, ["diff", "--cached", "--binary"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (stagedRaw.StandardOutputBytes.Length > 0)
        {
            await File.WriteAllBytesAsync(Path.Combine(dirtyDir, HandoffConstants.StagedPatchFileName), stagedRaw.StandardOutputBytes, cancellationToken)
                .ConfigureAwait(false);
            hasPatch = true;
        }

        var unstagedRaw = await _gitCliRunner.ExecuteRawAsync(hostRepoPath, ["diff", "--binary"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (unstagedRaw.StandardOutputBytes.Length > 0)
        {
            await File.WriteAllBytesAsync(Path.Combine(dirtyDir, HandoffConstants.UnstagedPatchFileName), unstagedRaw.StandardOutputBytes, cancellationToken)
                .ConfigureAwait(false);
            hasPatch = true;
        }

        var untrackedRaw = await _gitCliRunner.ExecuteRawAsync(
            hostRepoPath,
            ["ls-files", "--others", "--exclude-standard", "-z"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var untrackedPaths = System.Text.Encoding.UTF8.GetString(untrackedRaw.StandardOutputBytes)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var untrackedDestRoot = Path.Combine(dirtyDir, HandoffConstants.UntrackedDirectoryName);
        var copiedUntracked = 0;

        foreach (var relPath in untrackedPaths)
        {
            var normalizedRel = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(relPath.Replace('\\', '/'));
            var untrackedArchivePath = $"{HandoffConstants.WorkspacesDirectoryEntry}/ws/{HandoffConstants.DirtyDirectoryName}/{HandoffConstants.UntrackedDirectoryName}/{normalizedRel}";
            if (HandoffSecurityGuards.IsForbiddenSecretPath(untrackedArchivePath))
            {
                continue;
            }

            var sourcePath = Path.Combine(hostRepoPath, normalizedRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(sourcePath))
            {
                continue;
            }

            HandoffSecurityGuards.EnsureNoReparsePoints(hostRepoPath, sourcePath);
            var destPath = HandoffSecurityGuards.ResolveSafeExtractionPath(untrackedDestRoot, normalizedRel);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.Copy(sourcePath, destPath, overwrite: true);
            copiedUntracked++;
        }

        return (hasPatch || copiedUntracked > 0, hasPatch, copiedUntracked);
    }

    private async Task RestoreDirtyTreeAsync(
        string targetRepoPath,
        string extractedWorkspaceDir,
        CancellationToken cancellationToken)
    {
        var dirtyDir = Path.Combine(extractedWorkspaceDir, HandoffConstants.DirtyDirectoryName);
        if (!Directory.Exists(dirtyDir))
        {
            return;
        }

        var stagedPatchPath = Path.Combine(dirtyDir, HandoffConstants.StagedPatchFileName);
        if (File.Exists(stagedPatchPath) && new FileInfo(stagedPatchPath).Length > 0)
        {
            await ExecuteWithStagedInputFileAsync(
                targetRepoPath,
                stagedPatchPath,
                arg => _gitCliRunner.ExecuteAsync(targetRepoPath, ["apply", "--index", "--binary", arg], cancellationToken: cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        var unstagedPatchPath = Path.Combine(dirtyDir, HandoffConstants.UnstagedPatchFileName);
        if (File.Exists(unstagedPatchPath) && new FileInfo(unstagedPatchPath).Length > 0)
        {
            await ExecuteWithStagedInputFileAsync(
                targetRepoPath,
                unstagedPatchPath,
                arg => _gitCliRunner.ExecuteAsync(targetRepoPath, ["apply", "--binary", arg], cancellationToken: cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        var untrackedDir = Path.Combine(dirtyDir, HandoffConstants.UntrackedDirectoryName);
        if (Directory.Exists(untrackedDir))
        {
            await CopyDirectoryValidatedAsync(
                    untrackedDir,
                    targetRepoPath,
                    enforceZeroSecrets: true,
                    cancellationToken,
                    archiveCheckPrefix: $"{HandoffConstants.WorkspacesDirectoryEntry}/ws/{HandoffConstants.DirtyDirectoryName}/{HandoffConstants.UntrackedDirectoryName}")
                .ConfigureAwait(false);
        }
    }

    private static async Task<int> PackageWorkspaceDocsAndDotNcfAsync(
        string hostRepoPath,
        string workspaceStagingDir,
        CancellationToken cancellationToken)
    {
        var copiedCount = 0;

        var tasksSource = Path.Combine(hostRepoPath, HandoffConstants.DocsDirectoryName, HandoffConstants.TasksDirectoryName);
        if (Directory.Exists(tasksSource))
        {
            var tasksDest = Path.Combine(workspaceStagingDir, HandoffConstants.DocsDirectoryName, HandoffConstants.TasksDirectoryName);
            copiedCount += await CopyDirectoryValidatedAsync(
                    tasksSource,
                    tasksDest,
                    enforceZeroSecrets: true,
                    cancellationToken,
                    enforceReparseRoot: hostRepoPath,
                    archiveCheckPrefix: $"{HandoffConstants.DocsDirectoryName}/{HandoffConstants.TasksDirectoryName}")
                .ConfigureAwait(false);
        }

        var transcriptsSource = Path.Combine(hostRepoPath, HandoffConstants.DocsDirectoryName, HandoffConstants.TranscriptsDirectoryName);
        if (Directory.Exists(transcriptsSource))
        {
            var transcriptsDest = Path.Combine(workspaceStagingDir, HandoffConstants.DocsDirectoryName, HandoffConstants.TranscriptsDirectoryName);
            copiedCount += await CopyDirectoryValidatedAsync(
                    transcriptsSource,
                    transcriptsDest,
                    enforceZeroSecrets: true,
                    cancellationToken,
                    enforceReparseRoot: hostRepoPath,
                    archiveCheckPrefix: $"{HandoffConstants.DocsDirectoryName}/{HandoffConstants.TranscriptsDirectoryName}")
                .ConfigureAwait(false);
        }

        var dotNcfSource = Path.Combine(hostRepoPath, HandoffConstants.DotNightCodeForgeDiskName);
        if (Directory.Exists(dotNcfSource))
        {
            var dotNcfDest = Path.Combine(workspaceStagingDir, HandoffConstants.DotNightCodeForgeEntryName);
            copiedCount += await CopyDirectoryValidatedAsync(
                    dotNcfSource,
                    dotNcfDest,
                    enforceZeroSecrets: true,
                    cancellationToken,
                    enforceReparseRoot: hostRepoPath,
                    skipForbiddenSecrets: true,
                    archiveCheckPrefix: HandoffConstants.DotNightCodeForgeEntryName)
                .ConfigureAwait(false);
        }

        return copiedCount;
    }

    private static async Task RestoreDocsAndDotNcfAsync(
        string targetRepoPath,
        string extractedWorkspaceDir,
        CancellationToken cancellationToken)
    {
        var tasksSource = Path.Combine(extractedWorkspaceDir, HandoffConstants.DocsDirectoryName, HandoffConstants.TasksDirectoryName);
        if (Directory.Exists(tasksSource))
        {
            var tasksDest = Path.Combine(targetRepoPath, HandoffConstants.DocsDirectoryName, HandoffConstants.TasksDirectoryName);
            await CopyDirectoryValidatedAsync(
                    tasksSource,
                    tasksDest,
                    enforceZeroSecrets: true,
                    cancellationToken,
                    archiveCheckPrefix: $"{HandoffConstants.DocsDirectoryName}/{HandoffConstants.TasksDirectoryName}")
                .ConfigureAwait(false);
        }

        var transcriptsSource = Path.Combine(extractedWorkspaceDir, HandoffConstants.DocsDirectoryName, HandoffConstants.TranscriptsDirectoryName);
        if (Directory.Exists(transcriptsSource))
        {
            var transcriptsDest = Path.Combine(targetRepoPath, HandoffConstants.DocsDirectoryName, HandoffConstants.TranscriptsDirectoryName);
            await CopyDirectoryValidatedAsync(
                    transcriptsSource,
                    transcriptsDest,
                    enforceZeroSecrets: true,
                    cancellationToken,
                    archiveCheckPrefix: $"{HandoffConstants.DocsDirectoryName}/{HandoffConstants.TranscriptsDirectoryName}")
                .ConfigureAwait(false);
        }

        var dotNcfSource = Path.Combine(extractedWorkspaceDir, HandoffConstants.DotNightCodeForgeEntryName);
        if (Directory.Exists(dotNcfSource))
        {
            var dotNcfDest = Path.Combine(targetRepoPath, HandoffConstants.DotNightCodeForgeDiskName);
            await CopyDirectoryValidatedAsync(
                    dotNcfSource,
                    dotNcfDest,
                    enforceZeroSecrets: true,
                    cancellationToken,
                    archiveCheckPrefix: HandoffConstants.DotNightCodeForgeEntryName)
                .ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<HandoffAttachmentDigest>> PackageAttachmentsAsync(
        Workspace workspace,
        IReadOnlyList<TaskAttachment> attachments,
        string workspaceStagingDir,
        IReadOnlySet<string>? knownAttachmentShas,
        CancellationToken cancellationToken)
    {
        var wslDistro = string.IsNullOrWhiteSpace(workspace.WslDistribution) ? null : workspace.WslDistribution.Trim();
        var attachmentsAgentPath = wslDistro != null
            ? _pathResolver.GetAttachmentsPath(workspace.Id, wslDistro)
            : _pathResolver.GetAttachmentsPath(workspace.Id);
        var hostAttachmentsDir = TryToHostPath(attachmentsAgentPath, wslDistro);

        if (attachments.Count == 0 && (string.IsNullOrWhiteSpace(hostAttachmentsDir) || !Directory.Exists(hostAttachmentsDir)))
        {
            return [];
        }

        var stagingAttachmentsDir = Path.Combine(workspaceStagingDir, HandoffConstants.AttachmentsDirectoryName);
        Directory.CreateDirectory(stagingAttachmentsDir);

        var digests = new List<HandoffAttachmentDigest>(attachments.Count);
        var materializedEntries = new List<AttachmentManifestEntry>(attachments.Count);

        foreach (var attachment in attachments.OrderBy(a => a.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(hostAttachmentsDir))
            {
                throw new HandoffAttachmentException($"Cannot resolve attachments directory for workspace #{workspace.Id}.");
            }

            var relPath = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(attachment.RelativePath.Replace('\\', '/'));
            var sourceFilePath = Path.Combine(hostAttachmentsDir, relPath.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(sourceFilePath))
            {
                throw new HandoffAttachmentException(
                    $"Attachment #{attachment.Id} ('{attachment.Title}') file '{sourceFilePath}' is missing or is a dangling symlink.");
            }

            // Materialize symlinks as regular files and verify SHA-256 against TaskAttachment.Sha256
            byte[] primaryBytes;
            try
            {
                primaryBytes = await File.ReadAllBytesAsync(sourceFilePath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new HandoffAttachmentException(
                    $"Failed reading attachment #{attachment.Id} ('{attachment.Title}') at '{sourceFilePath}': {ex.Message}",
                    ex);
            }

            var actualSha = HandoffSecurityGuards.ComputeSha256Hex(primaryBytes);
            if (!string.Equals(actualSha, attachment.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new HandoffAttachmentException(
                    $"Attachment #{attachment.Id} ('{attachment.Title}') SHA-256 mismatch: expected '{attachment.Sha256}', computed '{actualSha}'.");
            }

            digests.Add(new HandoffAttachmentDigest(actualSha, relPath, primaryBytes.LongLength));
            materializedEntries.Add(AttachmentManifestEntry.FromDomain(attachment) with
            {
                IsSymlink = false,
                TargetPath = null,
                SizeBytes = primaryBytes.LongLength
            });

            if (knownAttachmentShas == null || !knownAttachmentShas.Contains(actualSha))
            {
                var destFilePath = HandoffSecurityGuards.ResolveSafeExtractionPath(stagingAttachmentsDir, relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(destFilePath)!);
                await File.WriteAllBytesAsync(destFilePath, primaryBytes, cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(attachment.MarkdownPath))
            {
                var mdRel = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(attachment.MarkdownPath.Replace('\\', '/'));
                var mdSourcePath = Path.Combine(hostAttachmentsDir, mdRel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(mdSourcePath))
                {
                    var mdBytes = await File.ReadAllBytesAsync(mdSourcePath, cancellationToken).ConfigureAwait(false);
                    var mdDestPath = HandoffSecurityGuards.ResolveSafeExtractionPath(stagingAttachmentsDir, mdRel);
                    Directory.CreateDirectory(Path.GetDirectoryName(mdDestPath)!);
                    await File.WriteAllBytesAsync(mdDestPath, mdBytes, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var manifest = new AttachmentManifest
        {
            WorkspaceId = workspace.Id,
            UpdatedAt = DateTime.UtcNow,
            Attachments = materializedEntries
        };
        await File.WriteAllTextAsync(
            Path.Combine(stagingAttachmentsDir, AttachmentConstants.ManifestFileName),
            JsonSerializer.Serialize(manifest, JsonOptions),
            cancellationToken).ConfigureAwait(false);

        return digests;
    }

    private async Task<int> PackageLocalMemoryAsync(
        Workspace workspace,
        string workspaceStagingDir,
        CancellationToken cancellationToken)
    {
        var wslDistro = string.IsNullOrWhiteSpace(workspace.WslDistribution) ? null : workspace.WslDistribution.Trim();
        var memoryPath = wslDistro != null
            ? _pathResolver.GetWorkspaceMemoryPath(workspace.Id, wslDistro)
            : _pathResolver.GetWorkspaceMemoryPath(workspace.Id);
        var hostMemoryDir = TryToHostPath(memoryPath, wslDistro);
        if (string.IsNullOrWhiteSpace(hostMemoryDir) || !Directory.Exists(hostMemoryDir))
        {
            return 0;
        }

        HandoffSecurityGuards.EnsureNoReparsePoints(hostMemoryDir, hostMemoryDir);

        var stagingMemoryDir = Path.Combine(workspaceStagingDir, HandoffConstants.MemoryDirectoryName);
        var count = 0;

        foreach (var file in Directory.EnumerateFiles(hostMemoryDir, "*.md", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            HandoffSecurityGuards.EnsureNoReparsePoints(hostMemoryDir, file);
            var fileName = Path.GetFileName(file);
            Directory.CreateDirectory(stagingMemoryDir);
            File.Copy(file, Path.Combine(stagingMemoryDir, fileName), overwrite: true);
            count++;
        }

        return count;
    }

    internal async Task<bool> TryCreateGitBundleAsync(
        string repoPath,
        string bundleOutputPath,
        IReadOnlySet<string>? knownCommits,
        CancellationToken cancellationToken,
        string? wslDistribution = null)
    {
        var hasHead = await HasHeadCommitAsync(repoPath, cancellationToken).ConfigureAwait(false);
        if (!hasHead && !await HasAnyRefsOrHeadAsync(repoPath, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var trailingBundleArgs = new List<string> { "--all" };
        if (hasHead)
        {
            trailingBundleArgs.Add("HEAD");
        }

        if (knownCommits is { Count: > 0 })
        {
            var verifiedKnown = new List<string>();
            foreach (var commitSha in knownCommits)
            {
                if (string.IsNullOrWhiteSpace(commitSha))
                {
                    continue;
                }

                if (await CommitExistsAsync(repoPath, commitSha, cancellationToken).ConfigureAwait(false))
                {
                    verifiedKnown.Add(commitSha);
                }
            }

            if (verifiedKnown.Count > 0)
            {
                var revListArgs = new List<string> { "rev-list", "--all" };
                if (hasHead)
                {
                    revListArgs.Add("HEAD");
                }

                revListArgs.Add("--not");
                revListArgs.AddRange(verifiedKnown);
                var diffCommits = await _gitCliRunner.ExecuteAsync(repoPath, revListArgs, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(diffCommits.StandardOutput))
                {
                    return false;
                }

                foreach (var known in verifiedKnown)
                {
                    trailingBundleArgs.Add($"^{known}");
                }
            }
        }

        await ExecuteWithStagedOutputFileAsync(
            repoPath,
            bundleOutputPath,
            bundleArg =>
            {
                var bundleArgs = new List<string>(2 + trailingBundleArgs.Count + 1)
                {
                    "bundle",
                    "create",
                    bundleArg
                };
                bundleArgs.AddRange(trailingBundleArgs);
                return _gitCliRunner.ExecuteAsync(
                    repoPath,
                    bundleArgs,
                    timeoutSeconds: HandoffConstants.GitBundleOperationTimeoutSeconds,
                    cancellationToken: cancellationToken);
            },
            cancellationToken,
            wslDistribution).ConfigureAwait(false);

        return File.Exists(bundleOutputPath);
    }

    private async Task<bool> CommitExistsAsync(string repoPath, string commitSha, CancellationToken cancellationToken)
    {
        try
        {
            await _gitCliRunner.ExecuteAsync(repoPath, ["cat-file", "-e", $"{commitSha}^{{commit}}"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (GitCommandException)
        {
            return false;
        }
    }

    private async Task<bool> HasAnyRefsOrHeadAsync(string repoPath, CancellationToken cancellationToken)
    {
        var refs = await _gitCliRunner.ExecuteAsync(repoPath, ["for-each-ref", "--count=1", "refs/heads", "refs/tags"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(refs.StandardOutput))
        {
            return true;
        }

        return await HasHeadCommitAsync(repoPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HasHeadCommitAsync(string repoPath, CancellationToken cancellationToken)
    {
        try
        {
            await _gitCliRunner.ExecuteAsync(repoPath, ["rev-parse", "-q", "--verify", "HEAD"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (GitCommandException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<string>> ReadRootCommitsAsync(string repoPath, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _gitCliRunner.ExecuteAsync(repoPath, ["rev-list", "--max-parents=0", "HEAD"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return result.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }
        catch (GitCommandException)
        {
            return [];
        }
    }

    private async Task<(string? HeadRef, string? HeadCommit)> ReadHeadStateAsync(string repoPath, CancellationToken cancellationToken)
    {
        string? headRef = null;
        string? headCommit = null;

        try
        {
            var sym = await _gitCliRunner.ExecuteAsync(repoPath, ["symbolic-ref", "-q", "HEAD"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var trimmed = sym.StandardOutput.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                headRef = trimmed;
            }
        }
        catch (GitCommandException)
        {
            headRef = null;
        }

        try
        {
            var rev = await _gitCliRunner.ExecuteAsync(repoPath, ["rev-parse", "-q", "--verify", "HEAD"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var trimmed = rev.StandardOutput.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                headCommit = trimmed;
            }
        }
        catch (GitCommandException)
        {
            headCommit = null;
        }

        return (headRef, headCommit);
    }

    private Task<IReadOnlyList<HandoffGitRef>> ReadRefsAsync(
        string repoPath,
        string prefix,
        bool shortName,
        CancellationToken cancellationToken) =>
        ReadRefsAsync(repoPath, [prefix], shortName, cancellationToken);

    private async Task<IReadOnlyList<HandoffGitRef>> ReadRefsAsync(
        string repoPath,
        IReadOnlyList<string> prefixes,
        bool shortName,
        CancellationToken cancellationToken)
    {
        var format = shortName ? "%(refname:short) %(objectname)" : "%(refname) %(objectname)";
        var args = new List<string> { "for-each-ref", $"--format={format}" };
        args.AddRange(prefixes);

        var result = await _gitCliRunner.ExecuteAsync(
            repoPath,
            args,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var refs = new List<HandoffGitRef>();
        foreach (var line in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                refs.Add(new HandoffGitRef(parts[0], parts[1]));
            }
        }

        return refs;
    }

    private async Task<IReadOnlyList<HandoffRemoteDefinition>> ReadSanitizedRemotesAsync(string repoPath, CancellationToken cancellationToken)
    {
        var remoteResult = await _gitCliRunner.ExecuteAsync(repoPath, ["remote"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var remotes = new List<HandoffRemoteDefinition>();

        foreach (var remoteName in remoteResult.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var urlResult = await _gitCliRunner.ExecuteAsync(repoPath, ["remote", "get-url", remoteName], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var rawUrl = urlResult.StandardOutput.Trim();
            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                continue;
            }

            var sanitizedUrl = HandoffSecurityGuards.SanitizeRemoteUrl(rawUrl, remoteName);
            remotes.Add(new HandoffRemoteDefinition(remoteName, sanitizedUrl));
        }

        return remotes;
    }

    private async Task ReconcileSanitizedRemotesAsync(
        string targetRepoPath,
        IReadOnlyList<HandoffRemoteDefinition> remotes,
        CancellationToken cancellationToken)
    {
        if (remotes.Count == 0)
        {
            return;
        }

        var existingResult = await _gitCliRunner.ExecuteAsync(targetRepoPath, ["remote"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var existingRemotes = existingResult.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var remote in remotes)
        {
            var sanitized = HandoffSecurityGuards.SanitizeRemoteUrl(remote.Url, remote.Name);
            if (existingRemotes.Contains(remote.Name))
            {
                await _gitCliRunner.ExecuteAsync(targetRepoPath, ["remote", "set-url", remote.Name, sanitized], cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await _gitCliRunner.ExecuteAsync(targetRepoPath, ["remote", "add", remote.Name, sanitized], cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task CheckoutRestoredHeadAsync(
        string repoPath,
        string? hostHeadRef,
        string? hostHeadCommit,
        string? defaultBaseBranch,
        CancellationToken cancellationToken)
    {
        const string headsPrefix = "refs/heads/";
        if (!string.IsNullOrWhiteSpace(hostHeadRef) &&
            hostHeadRef.StartsWith(headsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var branchName = hostHeadRef[headsPrefix.Length..];
            if (await RefExistsAsync(repoPath, hostHeadRef, cancellationToken).ConfigureAwait(false))
            {
                await _gitCliRunner.ExecuteAsync(repoPath, ["checkout", "-f", branchName], cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(hostHeadCommit))
        {
            await _gitCliRunner.ExecuteAsync(repoPath, ["checkout", "--detach", "-f", hostHeadCommit], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(defaultBaseBranch) &&
            await RefExistsAsync(repoPath, headsPrefix + defaultBaseBranch, cancellationToken).ConfigureAwait(false))
        {
            await _gitCliRunner.ExecuteAsync(repoPath, ["checkout", "-f", defaultBaseBranch], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var branches = await ReadRefsAsync(repoPath, "refs/heads", shortName: true, cancellationToken).ConfigureAwait(false);
        if (branches.Count > 0)
        {
            await _gitCliRunner.ExecuteAsync(repoPath, ["checkout", "-f", branches[0].Name], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<bool> RefExistsAsync(string repoPath, string fullRefName, CancellationToken cancellationToken)
    {
        try
        {
            await _gitCliRunner.ExecuteAsync(repoPath, ["show-ref", "--verify", "--quiet", fullRefName], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (GitCommandException)
        {
            return false;
        }
    }

    private async Task CreateSafetyBackupRefsAsync(string repoPath, CancellationToken cancellationToken)
    {
        var branches = await ReadRefsAsync(repoPath, "refs/heads", shortName: true, cancellationToken).ConfigureAwait(false);
        if (branches.Count == 0)
        {
            return;
        }

        var stamp = DateTime.UtcNow.ToString(HandoffConstants.PreHandoffBackupTimestampFormat);
        foreach (var branch in branches)
        {
            var backupRef = $"{HandoffConstants.PreHandoffRefPrefix}/{stamp}/{branch.Name}";
            await _gitCliRunner.ExecuteAsync(repoPath, ["update-ref", backupRef, branch.Sha], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<bool> HasWorkingTreeChangesAsync(string repoPath, CancellationToken cancellationToken)
    {
        var result = await _gitCliRunner.ExecuteAsync(repoPath, ["status", "--porcelain"], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(result.StandardOutput);
    }

    private async Task<bool> IsGitWorkTreeAsync(string repoPath, CancellationToken cancellationToken)
    {
        try
        {
            var check = await _gitCliRunner.ExecuteAsync(repoPath, ["rev-parse", "--is-inside-work-tree"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return check.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        catch (GitCommandException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private string ResolveSourceClonePath(Workspace workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
        {
            return workspace.Ext4MirrorPath;
        }

        var wslDistro = string.IsNullOrWhiteSpace(workspace.WslDistribution) ? null : workspace.WslDistribution.Trim();
        return wslDistro != null
            ? _pathResolver.GetAgentWorkingClonePath(workspace.Id, wslDistro)
            : _pathResolver.GetAgentWorkingClonePath(workspace.Id);
    }

    private string? TryToHostPath(string? path, string? wslDistribution)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return _pathResolver.ToHostPath(path, wslDistribution);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not resolve host path for '{Path}'.", path);
            return null;
        }
    }

    private string ResolveGitCliArgumentPath(string targetWorkingDir, string hostFilePath)
    {
        if ((IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) &&
            WslPathConverter.IsWslPath(targetWorkingDir))
        {
            return WslPathConverter.ToWslPath(hostFilePath);
        }

        return hostFilePath;
    }

    internal bool ShouldStageInWsl(string repoPath, string hostFilePath) =>
        ShouldStageInWslOverride is not null
            ? ShouldStageInWslOverride(repoPath, hostFilePath)
            : (IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) &&
              WslPathConverter.IsWslPath(repoPath) &&
              !WslPathConverter.IsWslPath(hostFilePath);

    internal (string HostStagingPath, string GitCliArgPath) ResolveWslStagingPaths(string repoPath, string hostFilePath, string? wslDistribution = null)
    {
        if (WslStagingPathFactoryOverride is not null)
        {
            return WslStagingPathFactoryOverride(repoPath, hostFilePath);
        }

        string? distro = null;
        if (WslPathConverter.TryExtractWslUnc(repoPath, out var extractedDistro, out _) &&
            !string.IsNullOrWhiteSpace(extractedDistro))
        {
            distro = extractedDistro;
        }
        else if (!string.IsNullOrWhiteSpace(wslDistribution))
        {
            distro = wslDistribution.Trim();
        }
        else
        {
            distro = _wslMetadataService.GetDefaultDistributionName();
        }

        var uncRoot = repoPath.Replace('/', '\\').StartsWith(@"\\wsl$\", StringComparison.OrdinalIgnoreCase)
            ? @"\\wsl$\"
            : @"\\wsl.localhost\";

        var fileName = $"{HandoffConstants.WslStagingFilePrefix}{Guid.NewGuid():N}{Path.GetExtension(hostFilePath)}";
        return (
            HostStagingPath: $@"{uncRoot}{distro}\tmp\{fileName}",
            GitCliArgPath: $"{HandoffConstants.WslTempDirectory}/{fileName}");
    }

    internal async Task ExecuteWithStagedInputFileAsync(
        string repoPath,
        string hostInputFilePath,
        Func<string, Task> action,
        CancellationToken cancellationToken,
        string? wslDistribution = null)
    {
        if (!ShouldStageInWsl(repoPath, hostInputFilePath))
        {
            await action(ResolveGitCliArgumentPath(repoPath, hostInputFilePath)).ConfigureAwait(false);
            return;
        }

        var (hostStagingPath, gitArgPath) = ResolveWslStagingPaths(repoPath, hostInputFilePath, wslDistribution);
        if (WslStagingPathFactoryOverride is not null)
        {
            var stagingDir = Path.GetDirectoryName(hostStagingPath);
            if (!string.IsNullOrWhiteSpace(stagingDir))
            {
                Directory.CreateDirectory(stagingDir);
            }
        }

        try
        {
            await CopyFileAsync(hostInputFilePath, hostStagingPath, cancellationToken).ConfigureAwait(false);
            await action(gitArgPath).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteStagingFile(hostStagingPath);
        }
    }

    internal async Task ExecuteWithStagedOutputFileAsync(
        string repoPath,
        string hostOutputFilePath,
        Func<string, Task> action,
        CancellationToken cancellationToken,
        string? wslDistribution = null)
    {
        if (!ShouldStageInWsl(repoPath, hostOutputFilePath))
        {
            await action(ResolveGitCliArgumentPath(repoPath, hostOutputFilePath)).ConfigureAwait(false);
            return;
        }

        var (hostStagingPath, gitArgPath) = ResolveWslStagingPaths(repoPath, hostOutputFilePath, wslDistribution);
        if (WslStagingPathFactoryOverride is not null)
        {
            var stagingDir = Path.GetDirectoryName(hostStagingPath);
            if (!string.IsNullOrWhiteSpace(stagingDir))
            {
                Directory.CreateDirectory(stagingDir);
            }
        }

        try
        {
            await action(gitArgPath).ConfigureAwait(false);
            if (File.Exists(hostStagingPath))
            {
                var outDir = Path.GetDirectoryName(hostOutputFilePath);
                if (!string.IsNullOrWhiteSpace(outDir))
                {
                    Directory.CreateDirectory(outDir);
                }

                await CopyFileAsync(hostStagingPath, hostOutputFilePath, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            TryDeleteStagingFile(hostStagingPath);
        }
    }

    private static async Task CopyFileAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        await using var sourceStream = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            HandoffConstants.FileCopyBufferSizeBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            HandoffConstants.FileCopyBufferSizeBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await sourceStream.CopyToAsync(destStream, HandoffConstants.FileCopyBufferSizeBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private void TryDeleteStagingFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Best-effort cleanup failed for staged WSL handoff file '{Path}'.", path);
        }
    }

    private static async Task<int> CopyDirectoryValidatedAsync(
        string sourceDir,
        string destinationDir,
        bool enforceZeroSecrets,
        CancellationToken cancellationToken,
        string? enforceReparseRoot = null,
        bool skipForbiddenSecrets = false,
        string? archiveCheckPrefix = null)
    {
        var reparseRoot = enforceReparseRoot ?? sourceDir;
        HandoffSecurityGuards.EnsureNoReparsePoints(reparseRoot, sourceDir);

        var copiedCount = 0;
        var fullSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDir));

        foreach (var dir in Directory.EnumerateDirectories(fullSource, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            HandoffSecurityGuards.EnsureNoReparsePoints(reparseRoot, dir);
        }

        foreach (var file in Directory.EnumerateFiles(fullSource, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            HandoffSecurityGuards.EnsureNoReparsePoints(reparseRoot, file);

            var rel = Path.GetRelativePath(fullSource, file).Replace('\\', '/');
            var normalizedRel = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(rel);
            var secretCheckPath = string.IsNullOrWhiteSpace(archiveCheckPrefix)
                ? normalizedRel
                : $"{archiveCheckPrefix.TrimEnd('/')}/{normalizedRel}";
            if (HandoffSecurityGuards.IsForbiddenSecretPath(secretCheckPath))
            {
                if (skipForbiddenSecrets)
                {
                    continue;
                }

                if (enforceZeroSecrets)
                {
                    throw new HandoffSecurityException($"Forbidden secret file '{normalizedRel}' detected in workspace artifact payload.");
                }
            }

            var destPath = HandoffSecurityGuards.ResolveSafeExtractionPath(destinationDir, normalizedRel);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.Copy(file, destPath, overwrite: true);
            copiedCount++;
        }

        await Task.CompletedTask;
        return copiedCount;
    }

    private static void DeleteDirectoryForce(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }
}
