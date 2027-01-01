using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Execution;

public class ExecutionEnvironmentProviderOptions
{
    public const string SectionName = "ExecutionEnvironment";

    /// <summary>
    /// Optional default WSL2 distribution name to target when using WSL2.
    /// </summary>
    public string? DefaultWslDistribution { get; set; }

    /// <summary>
    /// Path or name of the WSL2 executable on Windows (defaults to "wsl.exe").
    /// </summary>
    public string WslExecutable { get; set; } = "wsl.exe";

    /// <summary>
    /// Optional explicit container CLI executable (e.g. "docker" or "podman"). When null, auto-detected.
    /// </summary>
    public string? ContainerCliExecutable { get; set; }

    /// <summary>
    /// When true, forces Docker named volumes for package caches on Linux/WSL2 as well as macOS.
    /// When null, defaults to named volumes on macOS and bind mounts on Linux/WSL2.
    /// </summary>
    public bool? UseNamedVolumePackageCaches { get; set; }

    /// <summary>
    /// When true on macOS, bind-mounts OS-independent caches (NuGet, Maven) instead of using named volumes.
    /// </summary>
    public bool BindMountOsIndependentCachesOnMacOs { get; set; }

    /// <summary>
    /// Optional directory containing offline <c>.nupkg</c> companion tool and workload packages for air-gapped image builds.
    /// </summary>
    public string? OfflineToolPackagesDirectory { get; set; }
}

/// <summary>
/// Singleton provider that asynchronously resolves and caches execution environments
/// (<see cref="BareHostExecutionEnvironment"/>, <see cref="WslExecutionEnvironment"/>, or <see cref="NightCodeForgeContainerExecutor"/>)
/// keyed by <see cref="SandboxScopeDescriptor.ScopeCacheKey"/>.
/// </summary>
public class ExecutionEnvironmentProvider : IExecutionEnvironmentProvider
{
    private sealed record CachedEnvironmentEntry(
        string CacheKey,
        int? WorkspaceId,
        SandboxSecurityTier SecurityTier,
        int? TaskId,
        IExecutionEnvironment Environment,
        SandboxScopeDescriptor? Scope);

    private sealed class RefCountedKeyLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private sealed class KeyLockLease : IDisposable
    {
        private readonly ExecutionEnvironmentProvider _owner;
        private readonly string _cacheKey;
        private readonly RefCountedKeyLock _entry;
        private int _disposed;

        public KeyLockLease(ExecutionEnvironmentProvider owner, string cacheKey, RefCountedKeyLock entry)
        {
            _owner = owner;
            _cacheKey = cacheKey;
            _entry = entry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.ReleaseKeyLock(_cacheKey, _entry, releaseSemaphore: true);
        }
    }

    private readonly BareHostExecutionEnvironment _bareHost;
    private readonly IProcessRunner _processRunner;
    private readonly IGitWorkspaceManager _gitWorkspaceManager;
    private readonly IContainerEnvironmentFactory _containerEnvironmentFactory;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly ICompanionToolInstaller _companionToolInstaller;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ILogger<ExecutionEnvironmentProvider> _logger;
    private readonly ConcurrentDictionary<string, CachedEnvironmentEntry> _cachedEnvironments = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Stack, bool UseWsl, string Distro), bool> _verifiedWslCompanionToolStacks = new();
    private readonly SemaphoreSlim _wslCompanionToolLock = new(1, 1);
    private readonly object _keyLocksSync = new();
    private readonly Dictionary<string, RefCountedKeyLock> _keyLocks = new(StringComparer.Ordinal);

    [ActivatorUtilitiesConstructor]
    public ExecutionEnvironmentProvider(
        BareHostExecutionEnvironment bareHost,
        IProcessRunner processRunner,
        IGitWorkspaceManager gitWorkspaceManager,
        IContainerEnvironmentFactory containerEnvironmentFactory,
        IWslMetadataService wslMetadataService,
        ICompanionToolInstaller companionToolInstaller,
        IServiceScopeFactory serviceScopeFactory,
        ILogger<ExecutionEnvironmentProvider> logger)
    {
        _bareHost = bareHost ?? throw new ArgumentNullException(nameof(bareHost));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _gitWorkspaceManager = gitWorkspaceManager ?? throw new ArgumentNullException(nameof(gitWorkspaceManager));
        _containerEnvironmentFactory = containerEnvironmentFactory ?? throw new ArgumentNullException(nameof(containerEnvironmentFactory));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _companionToolInstaller = companionToolInstaller ?? throw new ArgumentNullException(nameof(companionToolInstaller));
        _serviceScopeFactory = serviceScopeFactory ?? throw new ArgumentNullException(nameof(serviceScopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<IExecutionEnvironment> GetEnvironmentAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var effectiveTaskId = scope.TaskId is > 0 ? scope.TaskId : null;
        var cacheKey = !string.IsNullOrWhiteSpace(scope.ScopeCacheKey)
            ? scope.ScopeCacheKey
            : SandboxScopeDescriptor.BuildCacheKey(scope.ScopeKind, scope.WorkspaceId, effectiveTaskId, scope.SecurityTier);

        if (_cachedEnvironments.TryGetValue(cacheKey, out var cached))
        {
            return cached.Environment;
        }

        using var _ = await AcquireKeyLockAsync(cacheKey, cancellationToken).ConfigureAwait(false);
        if (_cachedEnvironments.TryGetValue(cacheKey, out cached))
        {
            return cached.Environment;
        }

        return await CreateAndCacheScopeEnvironmentUnderLockAsync(scope, cacheKey, effectiveTaskId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IExecutionEnvironment> GetEnvironmentAsync(
        Workspace workspace,
        SandboxSecurityTier securityTier = SandboxSecurityTier.Standard,
        int? taskId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var effectiveTaskId = taskId is > 0 ? taskId : null;
        var scopeKind = effectiveTaskId.HasValue ? SandboxScopeKind.TaskWorktree : SandboxScopeKind.WorkspaceClone;
        var cacheKey = SandboxScopeDescriptor.BuildCacheKey(scopeKind, workspace.Id, effectiveTaskId, securityTier);

        if (_cachedEnvironments.TryGetValue(cacheKey, out var cached))
        {
            return cached.Environment;
        }

        using var _ = await AcquireKeyLockAsync(cacheKey, cancellationToken).ConfigureAwait(false);
        if (_cachedEnvironments.TryGetValue(cacheKey, out cached))
        {
            return cached.Environment;
        }

        return await CreateAndCacheWorkspaceEnvironmentUnderLockAsync(
            workspace,
            securityTier,
            cacheKey,
            effectiveTaskId,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IExecutionEnvironment> RecreateEnvironmentContainerAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var effectiveTaskId = scope.TaskId is > 0 ? scope.TaskId : null;
        var cacheKey = !string.IsNullOrWhiteSpace(scope.ScopeCacheKey)
            ? scope.ScopeCacheKey
            : SandboxScopeDescriptor.BuildCacheKey(scope.ScopeKind, scope.WorkspaceId, effectiveTaskId, scope.SecurityTier);

        using var _ = await AcquireKeyLockAsync(cacheKey, cancellationToken).ConfigureAwait(false);

        if (_cachedEnvironments.TryRemove(cacheKey, out var removed))
        {
            DisposeIfNotSingletonBareHost(removed.Environment);
        }

        if (scope.ExecutionMode == ExecutionMode.ContainerSandbox)
        {
            await _containerEnvironmentFactory.RemoveContainerAsync(scope, cancellationToken);
        }

        return await CreateAndCacheScopeEnvironmentUnderLockAsync(scope, cacheKey, effectiveTaskId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IExecutionEnvironment> RecreateEnvironmentContainerAsync(
        Workspace workspace,
        SandboxSecurityTier securityTier = SandboxSecurityTier.Standard,
        int? taskId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var effectiveTaskId = taskId is > 0 ? taskId : null;
        var scopeKind = effectiveTaskId.HasValue ? SandboxScopeKind.TaskWorktree : SandboxScopeKind.WorkspaceClone;
        var cacheKey = SandboxScopeDescriptor.BuildCacheKey(scopeKind, workspace.Id, effectiveTaskId, securityTier);

        using var _ = await AcquireKeyLockAsync(cacheKey, cancellationToken).ConfigureAwait(false);

        if (_cachedEnvironments.TryRemove(cacheKey, out var removed))
        {
            DisposeIfNotSingletonBareHost(removed.Environment);
        }

        if (workspace.ExecutionMode == ExecutionMode.ContainerSandbox)
        {
            var scope = removed?.Scope ?? _containerEnvironmentFactory.BuildWorkspaceScope(workspace, securityTier, effectiveTaskId);
            await _containerEnvironmentFactory.RemoveContainerAsync(scope, cancellationToken);
        }

        return await CreateAndCacheWorkspaceEnvironmentUnderLockAsync(
            workspace,
            securityTier,
            cacheKey,
            effectiveTaskId,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task CleanupTaskContainerAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox || taskId <= 0)
        {
            return;
        }

        var lockKeys = GetTaskLockKeys(workspace.Id, taskId).ToList();
        var lockKeySet = lockKeys.ToHashSet(StringComparer.Ordinal);
        using var _ = await AcquireMultiKeyLocksAsync(lockKeys, cancellationToken).ConfigureAwait(false);
        DiscardMatchingCachedEnvironmentsUnderLock(e =>
            e.WorkspaceId == workspace.Id &&
            e.TaskId == taskId &&
            lockKeySet.Contains(e.CacheKey));
        await _containerEnvironmentFactory.RemoveTaskContainerAsync(workspace, taskId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task CleanupWorkspaceContainersAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox)
        {
            return;
        }

        var cachedTaskIds = _cachedEnvironments.Values
            .Where(e => e.WorkspaceId == workspace.Id && e.TaskId is > 0)
            .Select(e => e.TaskId!.Value);
        var listedTaskIds = await ListTaskContainerIdsAsync(workspace, cancellationToken).ConfigureAwait(false);
        var allTaskIds = cachedTaskIds.Concat(listedTaskIds).Distinct().ToList();

        foreach (var taskId in allTaskIds)
        {
            await CleanupTaskContainerAsync(workspace, taskId, cancellationToken).ConfigureAwait(false);
        }

        var lockKeys = GetWorkspaceBaseLockKeys(workspace.Id).ToList();
        var lockKeySet = lockKeys.ToHashSet(StringComparer.Ordinal);
        using var _ = await AcquireMultiKeyLocksAsync(lockKeys, cancellationToken).ConfigureAwait(false);
        DiscardMatchingCachedEnvironmentsUnderLock(e =>
            e.WorkspaceId == workspace.Id &&
            e.TaskId == null &&
            lockKeySet.Contains(e.CacheKey));
        await _containerEnvironmentFactory.RemoveBaseContainerAsync(workspace, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<int>> ListTaskContainerIdsAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox)
        {
            return Task.FromResult<IReadOnlyList<int>>([]);
        }

        return _containerEnvironmentFactory.ListTaskContainerIdsAsync(workspace, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> EvictIdleWorkspaceContainersAsync(Workspace workspace, TimeSpan idleTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox)
        {
            return 0;
        }

        if (!HasOnlyIdleWorkspaceContainerCandidates(workspace.Id, idleTimeout))
        {
            return 0;
        }

        var lockKeys = GetWorkspaceBaseLockKeys(workspace.Id).ToList();
        var lockKeySet = lockKeys.ToHashSet(StringComparer.Ordinal);
        using var _ = await AcquireMultiKeyLocksAsync(lockKeys, cancellationToken).ConfigureAwait(false);

        var now = DateTime.UtcNow;
        var workspaceEntries = _cachedEnvironments.Values
            .Where(e => e.WorkspaceId == workspace.Id && e.TaskId == null && lockKeySet.Contains(e.CacheKey))
            .ToList();

        if (workspaceEntries.Count == 0)
        {
            return 0;
        }

        var executors = new List<(string Key, NightCodeForgeContainerExecutor Executor)>();
        foreach (var entry in workspaceEntries)
        {
            if (entry.Environment is NightCodeForgeContainerExecutor containerExecutor)
            {
                if (containerExecutor.IsExecuting || (now - containerExecutor.LastExecutionTimestampUtc) < idleTimeout)
                {
                    return 0;
                }

                executors.Add((entry.CacheKey, containerExecutor));
            }
        }

        if (executors.Count == 0)
        {
            return 0;
        }

        var anyRemoved = false;
        var minIdleDuration = executors.Min(e => now - e.Executor.LastExecutionTimestampUtc);
        foreach (var (key, _) in executors)
        {
            if (_cachedEnvironments.TryRemove(key, out var removedEntry))
            {
                anyRemoved = true;
                if (removedEntry.Environment is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }

        if (!anyRemoved)
        {
            return 0;
        }

        await _containerEnvironmentFactory.RemoveBaseContainerAsync(workspace, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Evicted idle workspace container for Workspace #{WorkspaceId} (idle duration: {IdleDuration}).",
            workspace.Id, minIdleDuration);
        return 1;
    }

    /// <inheritdoc />
    public async Task CleanupScopeEnvironmentAsync(SandboxScopeDescriptor scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.ExecutionMode == ExecutionMode.BareHost)
        {
            return;
        }

        var effectiveTaskId = scope.TaskId is > 0 ? scope.TaskId : null;
        var cacheKey = !string.IsNullOrWhiteSpace(scope.ScopeCacheKey)
            ? scope.ScopeCacheKey
            : SandboxScopeDescriptor.BuildCacheKey(scope.ScopeKind, scope.WorkspaceId, effectiveTaskId, scope.SecurityTier);

        using var _ = await AcquireKeyLockAsync(cacheKey, cancellationToken).ConfigureAwait(false);

        if (_cachedEnvironments.TryRemove(cacheKey, out var entry))
        {
            DisposeIfNotSingletonBareHost(entry.Environment);
        }

        if (scope.ExecutionMode == ExecutionMode.ContainerSandbox)
        {
            await _containerEnvironmentFactory.RemoveContainerAsync(scope, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task InvalidateWorkspaceEnvironmentsAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        if (workspaceId <= 0)
        {
            return;
        }

        var lockKeys = GetAllWorkspaceLockKeys(workspaceId).ToList();
        if (lockKeys.Count == 0)
        {
            return;
        }

        var lockKeySet = lockKeys.ToHashSet(StringComparer.Ordinal);
        using var _ = await AcquireMultiKeyLocksAsync(lockKeys, cancellationToken).ConfigureAwait(false);
        DiscardMatchingCachedEnvironmentsUnderLock(e => lockKeySet.Contains(e.CacheKey));
        _logger.LogInformation("Invalidated cached execution environments for Workspace #{WorkspaceId}.", workspaceId);
    }

    /// <inheritdoc />
    public async Task InvalidateAllEnvironmentsAsync(CancellationToken cancellationToken = default)
    {
        var allKeys = _cachedEnvironments.Keys.ToList();
        if (allKeys.Count == 0)
        {
            return;
        }

        using var _ = await AcquireMultiKeyLocksAsync(allKeys, cancellationToken).ConfigureAwait(false);
        var keySet = allKeys.ToHashSet(StringComparer.Ordinal);
        DiscardMatchingCachedEnvironmentsUnderLock(e => keySet.Contains(e.CacheKey));
        _logger.LogInformation("Invalidated all cached execution environments ({Count} entries).", keySet.Count);
    }

    /// <inheritdoc />
    public async Task<ContainerImageDriftRecoveryResult> ReconcileTaskContainerImageAsync(
        Workspace workspace,
        int taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox || taskId <= 0)
        {
            return new ContainerImageDriftRecoveryResult(
                workspace.Id,
                taskId,
                ContainerName: string.Empty,
                Outcome: ContainerImageDriftOutcome.NotApplicable,
                PreviousImageTag: null,
                TargetImageTag: null,
                Reason: null);
        }

        ContainerImageDriftRecoveryResult? bestResult = null;
        foreach (var tier in new[] { SandboxSecurityTier.Standard, SandboxSecurityTier.RestrictedReadOnly })
        {
            var tierResult = await ReconcileTaskContainerImageForTierAsync(workspace, taskId, tier, cancellationToken)
                .ConfigureAwait(false);

            if (bestResult == null || GetOutcomePriority(tierResult.Outcome) > GetOutcomePriority(bestResult.Outcome))
            {
                bestResult = tierResult;
            }
        }

        return bestResult!;
    }

    private static int GetOutcomePriority(ContainerImageDriftOutcome outcome) => outcome switch
    {
        ContainerImageDriftOutcome.Recreated => 4,
        ContainerImageDriftOutcome.SkippedExecuting => 3,
        ContainerImageDriftOutcome.UpToDate => 2,
        ContainerImageDriftOutcome.NoContainer => 1,
        _ => 0
    };

    private async Task<ContainerImageDriftRecoveryResult> ReconcileTaskContainerImageForTierAsync(
        Workspace workspace,
        int taskId,
        SandboxSecurityTier securityTier,
        CancellationToken cancellationToken)
    {
        var cacheKey = SandboxScopeDescriptor.BuildCacheKey(SandboxScopeKind.TaskWorktree, workspace.Id, taskId, securityTier);
        using var _ = await AcquireKeyLockAsync(cacheKey, cancellationToken).ConfigureAwait(false);

        if (_cachedEnvironments.TryGetValue(cacheKey, out var cached) &&
            cached.Environment is NightCodeForgeContainerExecutor existingExecutor &&
            existingExecutor.IsExecuting)
        {
            var activeContainerName = !string.IsNullOrWhiteSpace(existingExecutor.Options.ContainerNameOrId)
                ? existingExecutor.Options.ContainerNameOrId
                : ContainerMountAndDriftBuilder.ResolveContainerName(
                    cached.Scope ?? _containerEnvironmentFactory.BuildWorkspaceScope(workspace, securityTier, taskId));
            _logger.LogInformation(
                "Skipping eager image drift recovery for actively executing container {Container} (Workspace #{WorkspaceId}, Task #{TaskId}, Tier: {SecurityTier}).",
                activeContainerName,
                workspace.Id,
                taskId,
                securityTier);
            return new ContainerImageDriftRecoveryResult(
                workspace.Id,
                taskId,
                activeContainerName,
                ContainerImageDriftOutcome.SkippedExecuting,
                PreviousImageTag: existingExecutor.Options.ContainerImage,
                TargetImageTag: null,
                Reason: "Container is actively executing.");
        }

        var baseScope = _containerEnvironmentFactory.BuildWorkspaceScope(workspace, securityTier, taskId);
        var inspection = await _containerEnvironmentFactory
            .InspectAndPrepareImageDriftAsync(baseScope, cancellationToken)
            .ConfigureAwait(false);

        if (!inspection.ContainerExists)
        {
            return new ContainerImageDriftRecoveryResult(
                workspace.Id,
                taskId,
                inspection.ContainerName,
                ContainerImageDriftOutcome.NoContainer,
                PreviousImageTag: null,
                TargetImageTag: null,
                Reason: null);
        }

        if (!inspection.NeedsRecreation)
        {
            _logger.LogDebug(
                "Container {Container} image is up to date for Workspace #{WorkspaceId} Task #{TaskId} ({TargetImageTag}).",
                inspection.ContainerName,
                workspace.Id,
                taskId,
                inspection.TargetImageTag ?? "<unknown>");
            return new ContainerImageDriftRecoveryResult(
                workspace.Id,
                taskId,
                inspection.ContainerName,
                ContainerImageDriftOutcome.UpToDate,
                PreviousImageTag: inspection.PreviousImageTag,
                TargetImageTag: inspection.TargetImageTag,
                Reason: null);
        }

        _logger.LogWarning(
            "Image drift detected for container {Container} (Workspace #{WorkspaceId}, Task #{TaskId}, Tier: {SecurityTier}): {PreviousImageTag} -> {TargetImageTag}. Recreating container ({Reason}).",
            inspection.ContainerName,
            workspace.Id,
            taskId,
            securityTier,
            inspection.PreviousImageTag ?? "<unknown>",
            inspection.TargetImageTag ?? "<unknown>",
            inspection.Reason ?? "image drift");

        var enrichedScope = await EnrichScopeWithCustomizationsAsync(baseScope, cancellationToken).ConfigureAwait(false);
        await EnsureWorktreeNormalizedIfNeededAsync(workspace, workspace.ExecutionMode, taskId, cancellationToken)
            .ConfigureAwait(false);

        if (_cachedEnvironments.TryRemove(cacheKey, out var removed))
        {
            DisposeIfNotSingletonBareHost(removed.Environment);
        }

        await _containerEnvironmentFactory.RemoveContainerAsync(enrichedScope, cancellationToken).ConfigureAwait(false);

        var created = await _containerEnvironmentFactory
            .CreateContainerEnvironmentAsync(enrichedScope, cancellationToken)
            .ConfigureAwait(false);

        if (created is NightCodeForgeContainerExecutor newContainerExecutor)
        {
            try
            {
                newContainerExecutor.EnsureContainerRunning();
            }
            catch
            {
                DisposeIfNotSingletonBareHost(created);
                throw;
            }
        }

        var attachedScope = (created as NightCodeForgeContainerExecutor)?.Options.Scope ?? enrichedScope;
        _cachedEnvironments[cacheKey] = new CachedEnvironmentEntry(
            cacheKey,
            workspace.Id,
            securityTier,
            taskId,
            created,
            attachedScope);

        _logger.LogInformation(
            "Recreated container {Container} for Workspace #{WorkspaceId} Task #{TaskId} (Tier: {SecurityTier}, Previous: {PreviousImageTag}, Target: {TargetImageTag}, Outcome: {Outcome}).",
            inspection.ContainerName,
            workspace.Id,
            taskId,
            securityTier,
            inspection.PreviousImageTag ?? "<unknown>",
            inspection.TargetImageTag ?? "<unknown>",
            ContainerImageDriftOutcome.Recreated);

        return new ContainerImageDriftRecoveryResult(
            workspace.Id,
            taskId,
            inspection.ContainerName,
            ContainerImageDriftOutcome.Recreated,
            PreviousImageTag: inspection.PreviousImageTag,
            TargetImageTag: inspection.TargetImageTag,
            Reason: inspection.Reason);
    }

    private WslExecutionEnvironment CreateWslEnvironmentForWorkspace(
        Workspace workspace,
        int? effectiveTaskId,
        string? resolvedDistribution,
        SandboxScopeDescriptor enrichedScope)
    {
        string defaultWorkingDir;
        if (effectiveTaskId.HasValue)
        {
            defaultWorkingDir = _gitWorkspaceManager.GetWorktreePath(workspace, effectiveTaskId.Value);
        }
        else
        {
            defaultWorkingDir = !string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath)
                ? workspace.Ext4MirrorPath
                : workspace.RepositoryPath;
        }

        var baseEnv = BuildCustomEnvironmentDictionary(enrichedScope);
        return new WslExecutionEnvironment(
            _processRunner,
            distribution: resolvedDistribution,
            defaultWorkingDirectory: defaultWorkingDir,
            logger: _logger,
            baseEnvironmentVariables: baseEnv,
            scope: enrichedScope);
    }

    private WslExecutionEnvironment CreateWslEnvironmentForScope(
        SandboxScopeDescriptor scope,
        string? resolvedDistribution)
    {
        string defaultWorkingDir;
        if (scope.MountTable.TryMatchLongestPrefix(scope.DefaultWorkingDirectory, out var defaultMount, out var rem) &&
            defaultMount != null &&
            !string.IsNullOrWhiteSpace(defaultMount.WslTargetDirectoryPath))
        {
            var baseWsl = defaultMount.WslTargetDirectoryPath.Replace('\\', '/').TrimEnd('/');
            defaultWorkingDir = string.IsNullOrEmpty(rem) ? baseWsl : $"{baseWsl}/{rem}";
        }
        else if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch)
        {
            defaultWorkingDir = scope.MountTable.NonContainerFallbackWorkingDirectory
                ?? SandboxMountTable.NightwatchFallbackWorkingDirectory;
        }
        else
        {
            defaultWorkingDir = !string.IsNullOrWhiteSpace(scope.Ext4MirrorPath)
                ? scope.Ext4MirrorPath
                : (!string.IsNullOrWhiteSpace(scope.RepositoryPath)
                    ? scope.RepositoryPath
                    : scope.DefaultWorkingDirectory);
        }

        var baseEnv = BuildCustomEnvironmentDictionary(scope);
        return new WslExecutionEnvironment(
            _processRunner,
            distribution: resolvedDistribution,
            defaultWorkingDirectory: defaultWorkingDir,
            logger: _logger,
            baseEnvironmentVariables: baseEnv,
            scope: scope);
    }

    private IExecutionEnvironment CreateBareHostEnvironmentForScope(SandboxScopeDescriptor enrichedScope)
    {
        var baseEnv = BuildCustomEnvironmentDictionary(enrichedScope);
        var hasRefMounts = enrichedScope.MountTable.Entries.Any(e =>
            SandboxMountTable.IsVirtualReferenceMountPath(e.VirtualMountPath));
        return baseEnv is { Count: > 0 } || hasRefMounts
            ? _bareHost.CreateScopedEnvironment(baseEnv, enrichedScope)
            : _bareHost;
    }

    private static IReadOnlyDictionary<string, string>? BuildCustomEnvironmentDictionary(SandboxScopeDescriptor scope)
    {
        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch ||
            scope.IsTriageScope() ||
            scope.CustomEnvironmentVariables.Count == 0)
        {
            return null;
        }

        var dict = new Dictionary<string, string>(scope.CustomEnvironmentVariables.Count, StringComparer.Ordinal);
        foreach (var entry in scope.CustomEnvironmentVariables)
        {
            dict[entry.Name] = entry.Value;
        }

        return dict;
    }

    private static SandboxScopeDescriptor StripCustomizations(SandboxScopeDescriptor scope)
    {
        var sanitizedEntries = scope.MountTable.Entries
            .Where(e => !SandboxMountTable.IsVirtualReferenceMountPath(e.VirtualMountPath))
            .ToList();

        if (sanitizedEntries.Count == scope.MountTable.Entries.Count &&
            scope.CustomEnvironmentVariables.Count == 0 &&
            string.IsNullOrEmpty(scope.CustomEnvironmentHash))
        {
            return scope;
        }

        return scope with
        {
            MountTable = new SandboxMountTable(
                scope.MountTable.VirtualRootPath,
                sanitizedEntries,
                scope.MountTable.SandboxTmpMount,
                scope.MountTable.NonContainerFallbackWorkingDirectory),
            CustomEnvironmentVariables = Array.Empty<ResolvedSandboxEnvVar>(),
            CustomEnvironmentHash = string.Empty
        };
    }

    private async Task<SandboxScopeDescriptor> EnrichScopeWithCustomizationsAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken)
    {
        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch || scope.IsTriageScope())
        {
            return StripCustomizations(scope);
        }

        using var diScope = _serviceScopeFactory.CreateScope();
        var resolver = diScope.ServiceProvider.GetRequiredService<ISandboxCustomizationResolver>();
        var resolved = await resolver.ResolveAsync(scope, cancellationToken).ConfigureAwait(false);

        if (resolved.IsDisabledForScope)
        {
            return StripCustomizations(scope);
        }

        if (resolved.MissingSecrets.Count > 0)
        {
            var workspaceLabel = !string.IsNullOrWhiteSpace(scope.Workspace?.Name)
                ? $"'{scope.Workspace.Name}' (#{scope.WorkspaceId ?? scope.Workspace.Id})"
                : $"#{scope.WorkspaceId ?? 0}";
            var missingKeys = string.Join(", ", resolved.MissingSecrets.Select(s => s.Name));
            throw new SandboxCustomizationValidationException(
                $"Workspace {workspaceLabel} cannot start its sandbox because required secret environment variable(s) are missing from the OS keyring: {missingKeys}. Set or delete them in Sandbox Customization settings before retrying.");
        }

        var entries = scope.MountTable.Entries
            .Where(e => !SandboxMountTable.IsVirtualReferenceMountPath(e.VirtualMountPath))
            .ToList();

        foreach (var refMount in resolved.ReferenceMounts)
        {
            entries.Add(new VirtualMountEntry(
                virtualSubPath: $"{SandboxMountTable.VirtualRefsDirectoryName}/{refMount.Alias}",
                virtualMountPath: refMount.VirtualMountPath,
                hostDirectoryPath: refMount.HostDirectoryPath,
                wslTargetDirectoryPath: refMount.WslTargetDirectoryPath,
                isReadOnly: true,
                allowWriteInReadOnlyScope: false));
        }

        var enrichedMountTable = new SandboxMountTable(
            scope.MountTable.VirtualRootPath,
            entries,
            scope.MountTable.SandboxTmpMount,
            scope.MountTable.NonContainerFallbackWorkingDirectory);

        return scope with
        {
            MountTable = enrichedMountTable,
            CustomEnvironmentVariables = resolved.EnvironmentVariables,
            CustomEnvironmentHash = resolved.EnvironmentFingerprintSha256
        };
    }

    private string? ResolveWslDistribution(string? explicitDistribution)
    {
        if (!string.IsNullOrWhiteSpace(explicitDistribution))
        {
            return explicitDistribution.Trim();
        }

        if (!string.IsNullOrWhiteSpace(_containerEnvironmentFactory.DefaultWslDistribution))
        {
            return _containerEnvironmentFactory.DefaultWslDistribution.Trim();
        }

        var resolved = _wslMetadataService.GetDefaultDistributionName();
        return !string.IsNullOrWhiteSpace(resolved) ? resolved.Trim() : null;
    }

    private static string DetectStackForWsl(string? hostWorkspacePath, string? ext4MirrorPath, string? repositoryPath)
    {
        foreach (var candidate in new[] { hostWorkspacePath, ext4MirrorPath, repositoryPath })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var detected = CodeStackPresets.Detect(candidate);
            if (detected != null)
            {
                return detected.Name;
            }
        }

        return CodeStack.DotNet;
    }

    private Task EnsureWslCompanionToolsOnceAsync(
        string detectedStack,
        bool useWsl,
        string? targetDistro,
        CancellationToken cancellationToken) =>
        CompanionToolEnsureHelper.EnsureToolsOnceAsync(
            _companionToolInstaller,
            _verifiedWslCompanionToolStacks,
            _wslCompanionToolLock,
            _logger,
            detectedStack,
            useWsl,
            targetDistro,
            "WSL stack",
            cancellationToken);

    private async Task<IExecutionEnvironment> CreateAndCacheScopeEnvironmentUnderLockAsync(
        SandboxScopeDescriptor scope,
        string cacheKey,
        int? effectiveTaskId,
        CancellationToken cancellationToken)
    {
        var enrichedScope = await EnrichScopeWithCustomizationsAsync(scope, cancellationToken).ConfigureAwait(false);
        await EnsureWorktreeNormalizedIfNeededAsync(enrichedScope.Workspace, enrichedScope.ExecutionMode, effectiveTaskId, cancellationToken);

        IExecutionEnvironment created;
        if (enrichedScope.ExecutionMode == ExecutionMode.WslDirect)
        {
            var targetDistro = ResolveWslDistribution(enrichedScope.WslDistribution);
            if (enrichedScope.MountHostDotnetTools)
            {
                var detectedStack = DetectStackForWsl(enrichedScope.HostWorkspacePath, enrichedScope.Ext4MirrorPath, enrichedScope.RepositoryPath);
                await EnsureWslCompanionToolsOnceAsync(detectedStack, useWsl: true, targetDistro, cancellationToken);
            }

            created = CreateWslEnvironmentForScope(enrichedScope, targetDistro);
        }
        else if (enrichedScope.ExecutionMode == ExecutionMode.ContainerSandbox)
        {
            created = await _containerEnvironmentFactory.CreateContainerEnvironmentAsync(enrichedScope, cancellationToken);
        }
        else
        {
            created = CreateBareHostEnvironmentForScope(enrichedScope);
        }

        if (enrichedScope.ExecutionMode is ExecutionMode.WslDirect or ExecutionMode.ContainerSandbox ||
            !ReferenceEquals(created, _bareHost))
        {
            _cachedEnvironments[cacheKey] = new CachedEnvironmentEntry(
                cacheKey,
                enrichedScope.WorkspaceId,
                enrichedScope.SecurityTier,
                effectiveTaskId,
                created,
                enrichedScope);
        }

        return created;
    }

    private async Task<IExecutionEnvironment> CreateAndCacheWorkspaceEnvironmentUnderLockAsync(
        Workspace workspace,
        SandboxSecurityTier securityTier,
        string cacheKey,
        int? effectiveTaskId,
        CancellationToken cancellationToken)
    {
        var baseScope = workspace.ExecutionMode == ExecutionMode.ContainerSandbox
            ? _containerEnvironmentFactory.BuildWorkspaceScope(workspace, securityTier, effectiveTaskId)
            : SandboxScopeDescriptor.ForWorkspace(workspace, securityTier, effectiveTaskId, mountTable: null);
        var enrichedScope = await EnrichScopeWithCustomizationsAsync(baseScope, cancellationToken).ConfigureAwait(false);

        await EnsureWorktreeNormalizedIfNeededAsync(workspace, workspace.ExecutionMode, effectiveTaskId, cancellationToken);

        IExecutionEnvironment created;
        if (workspace.ExecutionMode == ExecutionMode.WslDirect)
        {
            var targetDistro = ResolveWslDistribution(workspace.WslDistribution);
            var detectedStack = DetectStackForWsl(null, workspace.Ext4MirrorPath, workspace.RepositoryPath);
            await EnsureWslCompanionToolsOnceAsync(detectedStack, useWsl: true, targetDistro, cancellationToken);
            created = CreateWslEnvironmentForWorkspace(workspace, effectiveTaskId, targetDistro, enrichedScope);
        }
        else if (workspace.ExecutionMode == ExecutionMode.ContainerSandbox)
        {
            created = await _containerEnvironmentFactory.CreateContainerEnvironmentAsync(enrichedScope, cancellationToken);
        }
        else
        {
            created = CreateBareHostEnvironmentForScope(enrichedScope);
        }

        if (workspace.ExecutionMode is ExecutionMode.WslDirect or ExecutionMode.ContainerSandbox ||
            !ReferenceEquals(created, _bareHost))
        {
            var attachedScope = (created as NightCodeForgeContainerExecutor)?.Options.Scope ?? enrichedScope;
            _cachedEnvironments[cacheKey] = new CachedEnvironmentEntry(
                cacheKey,
                workspace.Id,
                securityTier,
                effectiveTaskId,
                created,
                attachedScope);
        }

        return created;
    }

    private async Task EnsureWorktreeNormalizedIfNeededAsync(
        Workspace? workspace,
        ExecutionMode executionMode,
        int? effectiveTaskId,
        CancellationToken cancellationToken)
    {
        if (workspace == null || !effectiveTaskId.HasValue || executionMode == ExecutionMode.BareHost)
        {
            return;
        }

        try
        {
            await _gitWorkspaceManager.EnsureWorktreeRelativePathsAsync(workspace, effectiveTaskId.Value, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to normalize relative worktree paths for Workspace #{WorkspaceId} Task #{TaskId}",
                workspace.Id, effectiveTaskId.Value);
        }
    }

    private bool HasOnlyIdleWorkspaceContainerCandidates(int workspaceId, TimeSpan idleTimeout)
    {
        var now = DateTime.UtcNow;
        var hasAnyContainerExecutor = false;

        foreach (var entry in _cachedEnvironments.Values)
        {
            if (entry.WorkspaceId != workspaceId || entry.TaskId != null)
            {
                continue;
            }

            if (entry.Environment is NightCodeForgeContainerExecutor containerExecutor)
            {
                if (containerExecutor.IsExecuting || (now - containerExecutor.LastExecutionTimestampUtc) < idleTimeout)
                {
                    return false;
                }

                hasAnyContainerExecutor = true;
            }
        }

        return hasAnyContainerExecutor;
    }

    private IEnumerable<string> GetTaskLockKeys(int workspaceId, int taskId)
    {
        foreach (var tier in Enum.GetValues<SandboxSecurityTier>())
        {
            yield return SandboxScopeDescriptor.BuildCacheKey(SandboxScopeKind.TaskWorktree, workspaceId, taskId, tier);
        }

        foreach (var entry in _cachedEnvironments.Values)
        {
            if (entry.WorkspaceId == workspaceId && entry.TaskId == taskId)
            {
                yield return entry.CacheKey;
            }
        }
    }

    private IEnumerable<string> GetWorkspaceBaseLockKeys(int workspaceId)
    {
        foreach (var tier in Enum.GetValues<SandboxSecurityTier>())
        {
            yield return SandboxScopeDescriptor.BuildCacheKey(SandboxScopeKind.WorkspaceClone, workspaceId, null, tier);
            yield return SandboxScopeDescriptor.BuildTriageCacheKey(workspaceId, tier);
        }

        foreach (var entry in _cachedEnvironments.Values)
        {
            if (entry.WorkspaceId == workspaceId && entry.TaskId == null)
            {
                yield return entry.CacheKey;
            }
        }
    }

    private IEnumerable<string> GetAllWorkspaceLockKeys(int workspaceId)
    {
        foreach (var key in GetWorkspaceBaseLockKeys(workspaceId))
        {
            yield return key;
        }

        foreach (var entry in _cachedEnvironments.Values)
        {
            if (entry.WorkspaceId == workspaceId)
            {
                yield return entry.CacheKey;
            }
        }
    }

    private void DiscardMatchingCachedEnvironmentsUnderLock(Func<CachedEnvironmentEntry, bool> predicate)
    {
        var matchingKeys = _cachedEnvironments.Values
            .Where(predicate)
            .Select(e => e.CacheKey)
            .ToList();

        foreach (var key in matchingKeys)
        {
            if (_cachedEnvironments.TryRemove(key, out var entry))
            {
                DisposeIfNotSingletonBareHost(entry.Environment);
            }
        }
    }

    private void DisposeIfNotSingletonBareHost(IExecutionEnvironment environment)
    {
        if (!ReferenceEquals(environment, _bareHost) && environment is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private async Task<IDisposable> AcquireMultiKeyLocksAsync(IEnumerable<string> cacheKeys, CancellationToken cancellationToken)
    {
        var orderedKeys = cacheKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var acquired = new List<IDisposable>(orderedKeys.Count);
        try
        {
            foreach (var key in orderedKeys)
            {
                acquired.Add(await AcquireKeyLockAsync(key, cancellationToken).ConfigureAwait(false));
            }
        }
        catch
        {
            for (var i = acquired.Count - 1; i >= 0; i--)
            {
                acquired[i].Dispose();
            }
            throw;
        }

        return new MultiKeyLockLease(acquired);
    }

    private sealed class MultiKeyLockLease(List<IDisposable> leases) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            for (var i = leases.Count - 1; i >= 0; i--)
            {
                leases[i].Dispose();
            }
        }
    }

    private async Task<IDisposable> AcquireKeyLockAsync(string cacheKey, CancellationToken cancellationToken)
    {
        RefCountedKeyLock entry;
        lock (_keyLocksSync)
        {
            if (!_keyLocks.TryGetValue(cacheKey, out entry!))
            {
                entry = new RefCountedKeyLock();
                _keyLocks[cacheKey] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseKeyLock(cacheKey, entry, releaseSemaphore: false);
            throw;
        }

        return new KeyLockLease(this, cacheKey, entry);
    }

    private void ReleaseKeyLock(string cacheKey, RefCountedKeyLock entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        bool disposeSemaphore = false;
        lock (_keyLocksSync)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 && _keyLocks.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, entry))
            {
                _keyLocks.Remove(cacheKey);
                disposeSemaphore = true;
            }
        }

        if (disposeSemaphore)
        {
            entry.Semaphore.Dispose();
        }
    }
}
