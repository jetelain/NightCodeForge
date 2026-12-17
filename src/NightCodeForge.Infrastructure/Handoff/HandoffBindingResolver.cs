using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Resolves portable workspace identities (<see cref="Guid"/> <c>Uid</c>) to local paths and WSL2 settings,
/// matching existing repositories strictly via <c>HostRootCommits</c> rather than folder names.
/// </summary>
public sealed class HandoffBindingResolver : IHandoffBindingResolver
{
    private readonly IMachineBindingsStore _bindingsStore;
    private readonly ILocalRepositoryDiscoveryService _discoveryService;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly IGitCliRunner _gitCliRunner;
    private readonly ILogger<HandoffBindingResolver> _logger;

    public HandoffBindingResolver(
        IMachineBindingsStore bindingsStore,
        ILocalRepositoryDiscoveryService discoveryService,
        IWslMetadataService wslMetadataService,
        IGitCliRunner gitCliRunner,
        ILogger<HandoffBindingResolver> logger)
    {
        _bindingsStore = bindingsStore ?? throw new ArgumentNullException(nameof(bindingsStore));
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _gitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<HandoffWorkspaceBindingPlan>> ResolveBindingsAsync(
        HandoffManifest manifest,
        string? defaultRepositoryRootOverride = null,
        bool autoBindUsingDiscovery = false,
        IReadOnlyDictionary<Guid, WorkspaceMachineBinding>? explicitBindings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var document = _bindingsStore.Load();
        var effectiveDefaultRoot = !string.IsNullOrWhiteSpace(defaultRepositoryRootOverride)
            ? defaultRepositoryRootOverride.Trim()
            : document.DefaultRepositoryRoot;

        var defaultWslDistro = ResolveDefaultWslDistribution();

        IReadOnlyList<(string FullPath, IReadOnlySet<string> RootCommits)>? discoveredWithRoots = null;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var assignedRepoPaths = new HashSet<string>(pathComparer);
        var plans = new List<HandoffWorkspaceBindingPlan>(manifest.Workspaces.Count);

        foreach (var ws in manifest.Workspaces)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (explicitBindings != null && explicitBindings.TryGetValue(ws.Uid, out var explicitBinding))
            {
                var normalizedExplicit = NormalizeBinding(ws, explicitBinding, defaultWslDistro);
                if (!string.IsNullOrWhiteSpace(normalizedExplicit.RepositoryPath))
                {
                    assignedRepoPaths.Add(normalizedExplicit.RepositoryPath);
                }

                var validationError = await TryValidateAsync(ws, normalizedExplicit, cancellationToken).ConfigureAwait(false);
                plans.Add(new HandoffWorkspaceBindingPlan(
                    ws.Uid,
                    ws.Name,
                    HandoffWorkspaceBindingResolutionKind.ManualOverride,
                    normalizedExplicit,
                    validationError));
                continue;
            }

            if (document.Workspaces.TryGetValue(ws.Uid, out var existingBinding) &&
                !string.IsNullOrWhiteSpace(existingBinding.RepositoryPath))
            {
                var normalizedExisting = NormalizeBinding(ws, existingBinding, defaultWslDistro);
                if (!string.IsNullOrWhiteSpace(normalizedExisting.RepositoryPath))
                {
                    assignedRepoPaths.Add(normalizedExisting.RepositoryPath);
                }

                var validationError = await TryValidateAsync(ws, normalizedExisting, cancellationToken).ConfigureAwait(false);
                plans.Add(new HandoffWorkspaceBindingPlan(
                    ws.Uid,
                    ws.Name,
                    HandoffWorkspaceBindingResolutionKind.ExistingBinding,
                    normalizedExisting,
                    validationError));
                continue;
            }

            if (autoBindUsingDiscovery && ws.HostRootCommits.Count > 0)
            {
                discoveredWithRoots ??= await LoadDiscoveredRepositoriesWithRootCommitsAsync(cancellationToken).ConfigureAwait(false);
                var matchedRepo = FindMatchingRepositoryByRootCommit(discoveredWithRoots, ws.HostRootCommits);
                if (matchedRepo != null)
                {
                    var fullMatchedRepo = Path.GetFullPath(matchedRepo);
                    assignedRepoPaths.Add(fullMatchedRepo);
                    var matchedBinding = new WorkspaceMachineBinding
                    {
                        RepositoryPath = fullMatchedRepo,
                        WslDistribution = ws.ExecutionMode != ExecutionMode.BareHost ? defaultWslDistro : null
                    };
                    plans.Add(new HandoffWorkspaceBindingPlan(
                        ws.Uid,
                        ws.Name,
                        HandoffWorkspaceBindingResolutionKind.AutoMatchedLocalRepository,
                        matchedBinding));
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(effectiveDefaultRoot))
            {
                var folderName = SanitizeFolderName(ws.SourceRepoFolderName, ws.Name, ws.Uid);
                var targetRepoPath = Path.GetFullPath(Path.Combine(effectiveDefaultRoot, folderName));
                if (!assignedRepoPaths.Add(targetRepoPath))
                {
                    var disambiguatedFolder = $"{folderName}-{ws.Uid.ToString("N")[..8]}";
                    targetRepoPath = Path.GetFullPath(Path.Combine(effectiveDefaultRoot, disambiguatedFolder));
                    assignedRepoPaths.Add(targetRepoPath);
                }

                var cloneBinding = new WorkspaceMachineBinding
                {
                    RepositoryPath = targetRepoPath,
                    WslDistribution = ws.ExecutionMode != ExecutionMode.BareHost ? defaultWslDistro : null
                };
                var validationError = await TryValidateAsync(ws, cloneBinding, cancellationToken).ConfigureAwait(false);
                plans.Add(new HandoffWorkspaceBindingPlan(
                    ws.Uid,
                    ws.Name,
                    HandoffWorkspaceBindingResolutionKind.CreateAndCloneFromBundle,
                    cloneBinding,
                    validationError));
                continue;
            }

            plans.Add(new HandoffWorkspaceBindingPlan(
                ws.Uid,
                ws.Name,
                HandoffWorkspaceBindingResolutionKind.Unresolved,
                ResolvedBinding: null,
                ErrorMessage: $"No local machine binding found for workspace '{ws.Name}' ({ws.Uid})."));
        }

        return plans;
    }

    public async Task ValidateBindingAsync(
        HandoffWorkspaceManifest workspaceManifest,
        WorkspaceMachineBinding binding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspaceManifest);
        ArgumentNullException.ThrowIfNull(binding);

        if (string.IsNullOrWhiteSpace(binding.RepositoryPath) || !Path.IsPathRooted(binding.RepositoryPath))
        {
            throw new HandoffBindingException(
                $"Workspace '{workspaceManifest.Name}' ({workspaceManifest.Uid}) requires an absolute local RepositoryPath.",
                [workspaceManifest.Uid]);
        }

        var fullPath = Path.GetFullPath(binding.RepositoryPath);
        var dotGitPath = Path.Combine(fullPath, ".git");
        if (Directory.Exists(fullPath) && (Directory.Exists(dotGitPath) || File.Exists(dotGitPath)))
        {
            var targetRoots = await GetRootCommitsSafeAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (targetRoots.Count > 0 && workspaceManifest.HostRootCommits.Count > 0)
            {
                var bundleRoots = workspaceManifest.HostRootCommits.ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!targetRoots.Any(r => bundleRoots.Contains(r)))
                {
                    throw new HandoffRepositoryMismatchException(
                        workspaceManifest.Uid,
                        fullPath,
                        $"Target Git repository '{fullPath}' has unrelated commit history (zero shared root commits with bundle workspace '{workspaceManifest.Name}').");
                }
            }
        }
    }

    private async Task<string?> TryValidateAsync(
        HandoffWorkspaceManifest workspaceManifest,
        WorkspaceMachineBinding binding,
        CancellationToken cancellationToken)
    {
        try
        {
            await ValidateBindingAsync(workspaceManifest, binding, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (HandoffException ex)
        {
            return ex.Message;
        }
    }

    private async Task<IReadOnlyList<(string FullPath, IReadOnlySet<string> RootCommits)>> LoadDiscoveredRepositoriesWithRootCommitsAsync(
        CancellationToken cancellationToken)
    {
        var discovered = await _discoveryService.GetDiscoveredRepositoriesAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
        var list = new ConcurrentBag<(string FullPath, IReadOnlySet<string> RootCommits)>();

        await Parallel.ForEachAsync(
            discovered,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken
            },
            async (repo, ct) =>
            {
                if (string.IsNullOrWhiteSpace(repo.FullPath) || !Directory.Exists(repo.FullPath))
                {
                    return;
                }

                var roots = await GetRootCommitsSafeAsync(repo.FullPath, ct).ConfigureAwait(false);
                if (roots.Count > 0)
                {
                    list.Add((repo.FullPath, roots));
                }
            }).ConfigureAwait(false);

        return list.OrderBy(item => item.FullPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<IReadOnlySet<string>> GetRootCommitsSafeAsync(string repoPath, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _gitCliRunner.ExecuteAsync(
                repoPath,
                ["rev-list", "--max-parents=0", "HEAD"],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return result.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (GitCommandException ex)
        {
            _logger.LogDebug(ex, "Could not inspect root commits for repository '{RepoPath}' (possibly empty/unborn).", repoPath);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string? FindMatchingRepositoryByRootCommit(
        IReadOnlyList<(string FullPath, IReadOnlySet<string> RootCommits)> candidates,
        IReadOnlyList<string> expectedRootCommits)
    {
        if (expectedRootCommits.Count == 0)
        {
            return null;
        }

        foreach (var (fullPath, rootCommits) in candidates)
        {
            if (expectedRootCommits.Any(expected => rootCommits.Contains(expected)))
            {
                return fullPath;
            }
        }

        return null;
    }

    private string? ResolveDefaultWslDistribution()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return null;
        }

        var distro = _wslMetadataService.GetDefaultDistributionName();
        return string.IsNullOrWhiteSpace(distro) ? null : distro.Trim();
    }

    private static WorkspaceMachineBinding NormalizeBinding(
        HandoffWorkspaceManifest wsManifest,
        WorkspaceMachineBinding binding,
        string? defaultWslDistro)
    {
        var distro = wsManifest.ExecutionMode == ExecutionMode.BareHost
            ? null
            : (string.IsNullOrWhiteSpace(binding.WslDistribution)
                ? defaultWslDistro
                : binding.WslDistribution.Trim());

        return binding with
        {
            RepositoryPath = string.IsNullOrWhiteSpace(binding.RepositoryPath)
                ? string.Empty
                : Path.GetFullPath(binding.RepositoryPath.Trim()),
            WslDistribution = distro
        };
    }

    private static string SanitizeFolderName(string? folderName, string workspaceName, Guid workspaceUid)
    {
        var candidate = !string.IsNullOrWhiteSpace(folderName) ? folderName.Trim() : workspaceName.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return $"workspace-{workspaceUid:N}";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(candidate.Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '-' : c).ToArray()).Trim('.', ' ');
        return string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or ".."
            ? $"workspace-{workspaceUid:N}"
            : cleaned;
    }
}
