using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Default implementation of <see cref="IContainerEnvironmentFactory"/> encapsulating Docker/WSL container sandbox creation and teardown.
/// </summary>
public class ContainerEnvironmentFactory : IContainerEnvironmentFactory
{
    private const string TaskContainerInfix = "-task-";
    private const string DockerNoSuchContainerMessage = "No such container";
    private const string WslAgyBinaryPath = "~/.local/bin/agy";
    private const string WslGeminiConfigDir = "~/.gemini";
    private const string WslNuGetConfigPath = "~/.nuget/NuGet/NuGet.Config";
    private const string NuGetDirectoryName = "NuGet";
    private const string NuGetConfigFileName = "NuGet.Config";
    private const string NuGetOfflineConfigFileName = "NuGet.Offline.Config";
    private const string NuGetPackagesDirectoryName = "packages";
    private const string NightCodeForgeCachePrefix = "ncf-";
    private const int AcpHostProbeTimeoutSeconds = 5;
    private const int PackageCacheSetupTimeoutSeconds = 15;
    private const UnixFileMode SharedMemoryDirectoryUnixMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private readonly IProcessRunner _processRunner;
    private readonly ExecutionEnvironmentProviderOptions _options;
    private readonly IContainerNetworkSafetyConfigurator _networkSafetyConfigurator;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IContainerRuntimeDetector _runtimeDetector;
    private readonly IContainerStackImageBuilder _stackImageBuilder;
    private readonly IContainerToolchainProvisioner _toolchainProvisioner;
    private readonly IHostUserIdentityResolver _userIdentityResolver;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly ILogger<NightCodeForgeContainerExecutor> _containerLogger;
    private readonly ConcurrentDictionary<(bool UseWsl, string Distro), (bool HasAgyBinary, bool HasGeminiDir)> _verifiedAcpHostPaths = new();
    private readonly ConcurrentDictionary<(bool UseWsl, string Distro, string TargetPath), bool> _verifiedPackageCacheTargets = new();
    private readonly SemaphoreSlim _acpProbeLock = new(1, 1);
    private readonly SemaphoreSlim _packageCacheLock = new(1, 1);

    public ContainerEnvironmentFactory(
        IProcessRunner processRunner,
        IOptions<ExecutionEnvironmentProviderOptions> options,
        IContainerNetworkSafetyConfigurator networkSafetyConfigurator,
        IWorkspacePathResolver pathResolver,
        IContainerRuntimeDetector runtimeDetector,
        IContainerStackImageBuilder stackImageBuilder,
        IContainerToolchainProvisioner toolchainProvisioner,
        IHostUserIdentityResolver userIdentityResolver,
        IOperationsTelemetryService telemetryService,
        ILogger<NightCodeForgeContainerExecutor> containerLogger)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value ?? new ExecutionEnvironmentProviderOptions();
        _networkSafetyConfigurator = networkSafetyConfigurator ?? throw new ArgumentNullException(nameof(networkSafetyConfigurator));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _runtimeDetector = runtimeDetector ?? throw new ArgumentNullException(nameof(runtimeDetector));
        _stackImageBuilder = stackImageBuilder ?? throw new ArgumentNullException(nameof(stackImageBuilder));
        _toolchainProvisioner = toolchainProvisioner ?? throw new ArgumentNullException(nameof(toolchainProvisioner));
        _userIdentityResolver = userIdentityResolver ?? throw new ArgumentNullException(nameof(userIdentityResolver));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _containerLogger = containerLogger ?? throw new ArgumentNullException(nameof(containerLogger));
    }

    internal bool? IsWindowsOverride { get; set; }
    internal string? WindowsAppDataDirectoryOverride { get; set; }
    internal string? WindowsUserProfileDirectoryOverride { get; set; }
    internal string? SanitizedNuGetConfigDirectoryOverride { get; set; }

    public string? DefaultWslDistribution =>
        !string.IsNullOrWhiteSpace(_options.DefaultWslDistribution)
            ? _options.DefaultWslDistribution.Trim()
            : (!string.IsNullOrWhiteSpace(_pathResolver.GetWslDistributionName())
                ? _pathResolver.GetWslDistributionName().Trim()
                : null);

    public SandboxScopeDescriptor BuildWorkspaceScope(
        Workspace workspace,
        SandboxSecurityTier securityTier = SandboxSecurityTier.Standard,
        int? effectiveTaskId = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var normalizedTaskId = effectiveTaskId is > 0 ? effectiveTaskId : null;
        var isReadOnly = securityTier == SandboxSecurityTier.RestrictedReadOnly;
        var wslDistribution = string.IsNullOrWhiteSpace(workspace.WslDistribution)
            ? null
            : workspace.WslDistribution.Trim();
        var (rawPath, hostWorkspacePath, canonicalClonePath) = ResolveWorkspaceHostPaths(workspace);
        var hostSkillsDir = EnsureHostSkillsDirectory();

        string? rawTmpDir = null;
        if (!isReadOnly && !string.IsNullOrWhiteSpace(hostWorkspacePath))
        {
            rawTmpDir = EnsureHostTmpDirectory(hostWorkspacePath, wslDistribution);
        }

        var rawAttachmentsDir = EnsureHostAttachmentsDirectory(workspace.Id, hostWorkspacePath, wslDistribution);

        string? rawTaskWorktreePath = null;
        if (normalizedTaskId.HasValue && !string.IsNullOrWhiteSpace(hostWorkspacePath))
        {
            rawTaskWorktreePath = $"{hostWorkspacePath.TrimEnd('/', '\\')}/task-{normalizedTaskId.Value}";
        }

        var rawRoot = !string.IsNullOrWhiteSpace(hostWorkspacePath)
            ? hostWorkspacePath
            : (rawPath ?? string.Empty);

        var rawWorkingDir = normalizedTaskId.HasValue && !string.IsNullOrWhiteSpace(rawTaskWorktreePath)
            ? rawTaskWorktreePath
            : (!string.IsNullOrWhiteSpace(canonicalClonePath) ? canonicalClonePath : rawRoot);

        var additionalEntries = new List<VirtualMountEntry>();
        if (!string.IsNullOrWhiteSpace(hostSkillsDir))
        {
            additionalEntries.Add(new VirtualMountEntry(
                virtualSubPath: SandboxMountTable.GlobalSkillsDirectoryName,
                virtualMountPath: SandboxMountTable.GlobalSkillsVirtualPath,
                hostDirectoryPath: ResolveHostAccessiblePath(hostSkillsDir, wslDistribution),
                wslTargetDirectoryPath: Git.WslPathConverter.ToWslPath(hostSkillsDir),
                isReadOnly: true));
        }

        var rawMemoryDir = EnsureHostMemoryDirectory(workspace.Id, wslDistribution);
        if (!string.IsNullOrWhiteSpace(rawMemoryDir))
        {
            // Local workspace memory is writable even in RestrictedReadOnly (Ideation) scopes; Stage 0 Triage and
            // Nightwatch re-declare it (or omit it) as strictly read-only.
            additionalEntries.Add(new VirtualMountEntry(
                virtualSubPath: AgentMemoryConstants.LocalMemoryDirectoryName,
                virtualMountPath: AgentMemoryConstants.VirtualLocalMemoryPath,
                hostDirectoryPath: ResolveHostAccessiblePath(rawMemoryDir, wslDistribution),
                wslTargetDirectoryPath: Git.WslPathConverter.ToWslPath(rawMemoryDir),
                isReadOnly: false,
                allowWriteInReadOnlyScope: true));
        }

        var mountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: ResolveHostAccessiblePath(rawWorkingDir, wslDistribution),
            wslWorkingDirectory: Git.WslPathConverter.ToWslPath(rawWorkingDir),
            isReadOnly: isReadOnly,
            taskId: normalizedTaskId,
            hostCloneDirectory: !string.IsNullOrWhiteSpace(canonicalClonePath) ? ResolveHostAccessiblePath(canonicalClonePath, wslDistribution) : null,
            wslCloneDirectory: !string.IsNullOrWhiteSpace(canonicalClonePath) ? Git.WslPathConverter.ToWslPath(canonicalClonePath) : null,
            hostTmpDirectory: !string.IsNullOrWhiteSpace(rawTmpDir) ? ResolveHostAccessiblePath(rawTmpDir, wslDistribution) : null,
            wslTmpDirectory: !string.IsNullOrWhiteSpace(rawTmpDir) ? Git.WslPathConverter.ToWslPath(rawTmpDir) : null,
            additionalEntries: additionalEntries,
            hostAttachmentsDirectory: !string.IsNullOrWhiteSpace(rawAttachmentsDir) ? ResolveHostAccessiblePath(rawAttachmentsDir, wslDistribution) : null,
            wslAttachmentsDirectory: !string.IsNullOrWhiteSpace(rawAttachmentsDir) ? Git.WslPathConverter.ToWslPath(rawAttachmentsDir) : null);

        var defaultWorkDir = normalizedTaskId.HasValue
            ? $"{SandboxMountTable.WorkspaceVirtualRoot}/task-{normalizedTaskId.Value}"
            : (!string.IsNullOrWhiteSpace(canonicalClonePath)
                ? $"{SandboxMountTable.WorkspaceVirtualRoot}/clone"
                : SandboxMountTable.WorkspaceVirtualRoot);

        var scope = SandboxScopeDescriptor.ForWorkspace(
            workspace,
            securityTier,
            normalizedTaskId,
            mountTable,
            defaultWorkingDirectory: defaultWorkDir,
            hostWorkspacePath: hostWorkspacePath,
            canonicalClonePath: canonicalClonePath);

        return scope with { ContainerName = ResolveBaseContainerName(workspace) };
    }

    public async Task<IExecutionEnvironment> CreateContainerEnvironmentAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var useWsl = ShouldUseWslForScope(scope);
        var targetDistro = ResolveTargetWslDistribution(scope.WslDistribution, useWsl);
        var containerName = ContainerMountAndDriftBuilder.ResolveContainerName(scope);

        var effectiveDistro = useWsl ? targetDistro : null;

        // Docker would auto-create a missing bind source as root:root; pre-create the memory directory for any
        // scope that mounts it (including the read-only Stage 0 Triage scope).
        if (scope.MountTable.Entries.Any(e => string.Equals(
                e.VirtualMountPath, AgentMemoryConstants.VirtualLocalMemoryPath, StringComparison.OrdinalIgnoreCase)))
        {
            if (scope.WorkspaceId is > 0)
            {
                EnsureHostMemoryDirectory(scope.WorkspaceId.Value, effectiveDistro);
            }

            if (!string.IsNullOrWhiteSpace(scope.HostWorkspacePath))
            {
                EnsureHostWorkspaceMountpoint(scope.HostWorkspacePath, AgentMemoryConstants.LocalMemoryDirectoryName, effectiveDistro);
            }
        }

        if (scope.MountTable.HasAttachmentsMount)
        {
            if (scope.WorkspaceId is > 0)
            {
                EnsureHostAttachmentsDirectory(scope.WorkspaceId.Value, scope.HostWorkspacePath, effectiveDistro);
            }

            var resolvedAttachmentsPath = ResolveContainerAttachmentsPath(scope, useWsl, effectiveDistro);
            if (!EnsureHostDirectoryIfParentExists(resolvedAttachmentsPath, AttachmentConstants.AttachmentsDirectoryName, effectiveDistro))
            {
                var attachmentsEntry = scope.MountTable.Entries.FirstOrDefault(e =>
                    string.Equals(e.VirtualMountPath, AttachmentConstants.VirtualAttachmentsMountPath, StringComparison.OrdinalIgnoreCase));
                if (attachmentsEntry != null &&
                    !string.IsNullOrWhiteSpace(attachmentsEntry.HostDirectoryPath) &&
                    !string.Equals(attachmentsEntry.HostDirectoryPath, resolvedAttachmentsPath, StringComparison.OrdinalIgnoreCase))
                {
                    EnsureHostDirectoryIfParentExists(attachmentsEntry.HostDirectoryPath, AttachmentConstants.AttachmentsDirectoryName, effectiveDistro);
                }
            }

            if (!string.IsNullOrWhiteSpace(scope.HostWorkspacePath))
            {
                EnsureHostWorkspaceMountpoint(scope.HostWorkspacePath, AttachmentConstants.AttachmentsDirectoryName, effectiveDistro);
            }
        }
        var isRestrictedCustomizationScope =
            scope.ScopeKind == SandboxScopeKind.SystemNightwatch ||
            scope.IsTriageScope();

        if (isRestrictedCustomizationScope)
        {
            var sanitizedEntries = scope.MountTable.Entries
                .Where(e => !SandboxMountTable.IsVirtualReferenceMountPath(e.VirtualMountPath))
                .ToList();
            if (sanitizedEntries.Count != scope.MountTable.Entries.Count ||
                scope.CustomEnvironmentVariables.Count > 0 ||
                !string.IsNullOrEmpty(scope.CustomEnvironmentHash))
            {
                scope = scope with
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
        }
        else
        {
            await PrepareReferenceMountsAsync(scope, useWsl, targetDistro, effectiveDistro, cancellationToken)
                .ConfigureAwait(false);
        }

        var runtime = await _runtimeDetector.DetectAsync(useWsl, targetDistro, _options.WslExecutable, cancellationToken)
            .ConfigureAwait(false);

        var (isManagedImage, resolvedStackSpec, effectiveImage) = ResolveTargetImage(scope, runtime);

        var mountHostDotnetTools = scope.MountHostDotnetTools;

        var nugetFallbackPackagesPath = ResolveNuGetFallbackPackagesPath(scope, useWsl);
        var nugetConfigPath = await ResolveNuGetConfigPathAsync(
            scope,
            useWsl,
            targetDistro,
            nugetFallbackPackagesPath,
            cancellationToken);

        var additionalMounts = new List<ContainerVolumeMount>();
        var extraPathDirectories = new List<string>();
        if (scope.ExtraPathDirectories != null)
        {
            foreach (var dir in scope.ExtraPathDirectories)
            {
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    extraPathDirectories.Add(dir.Trim());
                }
            }
        }

        if (scope.ScopeKind != SandboxScopeKind.SystemNightwatch)
        {
            if (!string.IsNullOrWhiteSpace(scope.HostWorkspacePath))
            {
                EnsureHostWorkspaceMountpoint(scope.HostWorkspacePath, SandboxMountTable.GlobalSkillsDirectoryName, effectiveDistro);
            }

            var hostSkillsDir = EnsureHostSkillsDirectory();
            additionalMounts.Add(new(
                hostPath: hostSkillsDir,
                containerPath: ContainerExecutorOptions.HostSkillsContainerPath,
                isReadOnly: true));
        }

        if (scope.SecurityTier != SandboxSecurityTier.RestrictedReadOnly &&
            scope.MountTable.SandboxTmpMount != null)
        {
            var tmpMount = scope.MountTable.SandboxTmpMount;
            var tmpSource = useWsl && !string.IsNullOrWhiteSpace(tmpMount.WslTargetDirectoryPath)
                ? tmpMount.WslTargetDirectoryPath
                : tmpMount.HostDirectoryPath;
            if (!string.IsNullOrWhiteSpace(tmpSource))
            {
                additionalMounts.Add(new(
                    hostPath: tmpSource,
                    containerPath: "/tmp",
                    isReadOnly: tmpMount.IsReadOnly));
            }
        }

        if (scope.MountAcpHostPaths &&
            scope.SecurityTier != SandboxSecurityTier.RestrictedReadOnly &&
            scope.ScopeKind != SandboxScopeKind.SystemNightwatch &&
            !_networkSafetyConfigurator.SecurityOptions.AirGappedMode)
        {
            var (hasAgyBinary, hasGeminiDir) = await ProbeAcpHostPathsOnceAsync(useWsl, targetDistro, cancellationToken);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (useWsl && hasAgyBinary)
            {
                additionalMounts.Add(new(
                    hostPath: WslAgyBinaryPath,
                    containerPath: ContainerExecutorOptions.HostAgyContainerBinaryPath,
                    isReadOnly: true));
                extraPathDirectories.Add(ContainerExecutorOptions.HostAgyContainerDirectory);
            }
            else
            {
                var volumeArch = resolvedStackSpec?.EffectiveVolumeArchitecture
                    ?? ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture);
                var acpVolumeName = _toolchainProvisioner.Acp.GetAcpToolsVolumeName(volumeArch);
                additionalMounts.Add(new(
                    hostPath: acpVolumeName,
                    containerPath: ContainerExecutorOptions.HostAgyContainerDirectory,
                    isReadOnly: true,
                    kind: ContainerMountKind.NamedVolume));
                extraPathDirectories.Add(ContainerExecutorOptions.HostAgyContainerDirectory);
            }

            if (hasGeminiDir)
            {
                var geminiSource = useWsl
                    ? WslGeminiConfigDir
                    : Path.Combine(userProfile, ".gemini");
                additionalMounts.Add(new(
                    hostPath: geminiSource,
                    containerPath: ContainerExecutorOptions.ContainerGeminiConfigPath,
                    isReadOnly: false));
            }
        }

        var attachmentsPath = ResolveContainerAttachmentsPath(scope, useWsl, effectiveDistro);
        var isRestrictedReadOnly = scope.SecurityTier == SandboxSecurityTier.RestrictedReadOnly;
        string? mdfetchSafetyConfigPath = null;
        string? mdfetchSafetyConfigHash = null;
        if (!isRestrictedReadOnly && scope.ScopeKind != SandboxScopeKind.SystemNightwatch)
        {
            (mdfetchSafetyConfigPath, mdfetchSafetyConfigHash) = await _networkSafetyConfigurator
                .EnsureMdfetchSafetyConfigAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var resolvedUser = _userIdentityResolver.ResolveUserIdentity(
            runtime,
            isRestrictedReadOnly,
            useWsl,
            targetDistro,
            _options.WslExecutable);

        var options = new ContainerExecutorOptions
        {
            Scope = scope,
            MountTable = scope.MountTable,
            ContainerNameOrId = containerName,
            ContainerImage = effectiveImage,
            ShellExecutable = runtime.ContainerCliExecutable,
            RuntimeFlavor = runtime.RuntimeFlavor,
            IsSelinuxEnforcing = runtime.IsSelinuxEnforcing,
            ContainerArchitecture = runtime.ContainerArchitecture,
            ContainerPlatform = resolvedStackSpec?.Platform,
            UseNamedVolumePackageCaches = _options.UseNamedVolumePackageCaches ?? runtime.IsMacOs,
            BindMountOsIndependentCachesOnMacOs = _options.BindMountOsIndependentCachesOnMacOs,
            IncludeAndroidSdk = resolvedStackSpec?.IncludeAndroidSdk ?? false,
            ResolvedStackImageSpec = resolvedStackSpec,
            HostWorkspacePath = scope.HostWorkspacePath,
            CanonicalClonePath = scope.CanonicalClonePath,
            AttachmentsPath = attachmentsPath,
            ContainerWorkspacePath = scope.VirtualRootPath,
            DefaultWorkingDirectory = scope.DefaultWorkingDirectory,
            MountPackageCaches = true,
            NugetConfigPath = nugetConfigPath,
            NugetFallbackPackagesPath = nugetFallbackPackagesPath,
            MdfetchSafetyConfigPath = mdfetchSafetyConfigPath,
            MdfetchSafetyConfigHash = mdfetchSafetyConfigHash,
            MountHostDotnetTools = mountHostDotnetTools,
            AllowedDotnetTools = scope.AllowedDotnetTools,
            PackageCacheOverrides = scope.PackageCacheOverrides,
            ReadOnlyPackageCaches = scope.ReadOnlyPackageCaches,
            AdditionalVolumeMounts = additionalMounts,
            ExtraPathDirectories = extraPathDirectories,
            ExtraEnvironmentVariables = scope.ExtraEnvironmentVariables,
            CustomEnvironmentVariables = isRestrictedCustomizationScope
                ? Array.Empty<ResolvedSandboxEnvVar>()
                : scope.CustomEnvironmentVariables,
            CustomEnvironmentHash = isRestrictedCustomizationScope
                ? string.Empty
                : scope.CustomEnvironmentHash,
            AutoStartContainer = true,
            IsRestrictedReadOnly = isRestrictedReadOnly,
            UseWsl = useWsl,
            WslDistribution = targetDistro,
            WslExecutable = _options.WslExecutable,
            WslUserName = useWsl
                ? ((!string.IsNullOrWhiteSpace(targetDistro)
                    ? _pathResolver.GetWslUserName(targetDistro)
                    : null) ?? _pathResolver.GetWslUserName())
                : null,
            ExpandTildeInMounts = true,
            ProtectCloneWorkingTree = scope.ProtectCloneWorkingTree && scope.ScopeKind != SandboxScopeKind.SystemNightwatch,
            DisableNetwork = scope.DisableNetwork,
            AirGappedMode = _networkSafetyConfigurator.SecurityOptions.AirGappedMode,
            BlockedHosts = scope.BlockedHosts?.ToList() ?? new List<string>(),
            UserUidGid = resolvedUser
        };

        await EnsureHostPackageCacheDirectoriesOnceAsync(options, cancellationToken);

        EnvoySidecarSession? activeEgressSession = null;
        try
        {
            if (resolvedStackSpec != null && isManagedImage)
            {
                await _stackImageBuilder.EnsureImageReadyAsync(
                    resolvedStackSpec,
                    useWsl,
                    targetDistro,
                    _options.WslExecutable,
                    runtime.ContainerCliExecutable,
                    _networkSafetyConfigurator.SecurityOptions.AirGappedMode,
                    cancellationToken).ConfigureAwait(false);
            }

            if (options.IncludeAndroidSdk &&
                scope.ScopeKind != SandboxScopeKind.SystemNightwatch &&
                scope.SecurityTier != SandboxSecurityTier.RestrictedReadOnly)
            {
                var bootstrapImageTag = isManagedImage &&
                                        resolvedStackSpec != null &&
                                        string.IsNullOrWhiteSpace(resolvedStackSpec.CustomDockerfilePath) &&
                                        (resolvedStackSpec.IncludeJdk || resolvedStackSpec.Stacks.Contains(CodeStack.Jvm, StringComparer.OrdinalIgnoreCase))
                    ? effectiveImage
                    : null;

                var sdkResult = await _toolchainProvisioner.AndroidSdk.EnsureAndroidSdkProvisionedAsync(
                    runtime,
                    useWsl,
                    targetDistro,
                    _options.WslExecutable,
                    resolvedStackSpec?.Platform,
                    resolvedStackSpec?.AndroidApiLevels,
                    bootstrapImageTag: bootstrapImageTag,
                    _networkSafetyConfigurator.SecurityOptions.AirGappedMode,
                    cancellationToken).ConfigureAwait(false);

                if (!sdkResult.Succeeded)
                {
                    throw new InvalidOperationException(
                        sdkResult.DiagnosticMessage ??
                        $"Failed to provision Android SDK volume '{sdkResult.VolumeName}'.");
                }
            }

            var egressOptions = _networkSafetyConfigurator.EgressOptions;
            if (!isRestrictedReadOnly && !options.DisableNetwork && !options.AirGappedMode && egressOptions.IsFilteringActive)
            {
                if (egressOptions.Profile == EgressProfile.StrictAirGapped)
                {
                    // StrictAirGapped permits zero outbound domains; enforce --network none directly with no sidecar.
                    options.EgressFilteringEnabled = true;
                    options.EgressProfile = EgressProfile.StrictAirGapped;
                }
                else
                {
                    activeEgressSession = await _networkSafetyConfigurator.EnvoyEgressProxyManager
                        .EnsureSidecarRunningAsync(options, scope, egressOptions, runtime, cancellationToken)
                        .ConfigureAwait(false);

                    if (activeEgressSession != null)
                    {
                        options.EgressFilteringEnabled = true;
                        options.EgressProfile = egressOptions.Profile;
                        options.EgressRedirectionMode = activeEgressSession.EffectiveMode;
                        options.EgressSidecarContainerName = activeEgressSession.SidecarContainerName;
                        options.EgressProxyNetworkName = activeEgressSession.ExplicitProxyNetwork;
                        options.EgressProxyUrl = activeEgressSession.ExplicitProxyUrl;
                    }
                }
            }

            return new NightCodeForgeContainerExecutor(options, _processRunner, _containerLogger, _userIdentityResolver, _telemetryService);
        }
        catch
        {
            if (activeEgressSession != null)
            {
                try
                {
                    await _networkSafetyConfigurator.EnvoyEgressProxyManager
                        .TeardownSidecarAsync(options, containerName, scope.TaskId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    _containerLogger.LogWarning(
                        cleanupEx,
                        "Failed to tear down Envoy egress sidecar '{SidecarName}' after container creation failure.",
                        activeEgressSession.SidecarContainerName);
                }
            }

            throw;
        }
    }

    public Task<IExecutionEnvironment> CreateContainerEnvironmentAsync(
        Workspace workspace,
        SandboxSecurityTier securityTier,
        int? effectiveTaskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var scope = BuildWorkspaceScope(workspace, securityTier, effectiveTaskId);
        return CreateContainerEnvironmentAsync(scope, cancellationToken);
    }

    public async Task RemoveContainerAsync(SandboxScopeDescriptor scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.ExecutionMode != ExecutionMode.ContainerSandbox)
        {
            return;
        }

        var containerName = ContainerMountAndDriftBuilder.ResolveContainerName(scope);
        var useWsl = ShouldUseWslForScope(scope);
        var targetOptions = new ContainerExecutorOptions
        {
            UseWsl = useWsl,
            WslDistribution = ResolveTargetWslDistribution(scope.WslDistribution, useWsl),
            WslExecutable = _options.WslExecutable
        };

        await RemoveContainerByTargetOptionsAsync(targetOptions, containerName, cancellationToken);
        await TeardownEgressSidecarIfNeededAsync(targetOptions, containerName, scope.TaskId, scope.SecurityTier, cancellationToken);
    }

    public async Task RemoveTaskContainerAsync(Workspace workspace, int taskId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox || taskId <= 0)
        {
            return;
        }

        var containerName = TaskContainerName(ResolveBaseContainerName(workspace), taskId);
        var roContainerName = ContainerMountAndDriftBuilder.ApplySecurityTierSuffix(containerName, SandboxSecurityTier.RestrictedReadOnly);
        await RemoveContainerAsync(workspace, containerName, cancellationToken);
        await RemoveContainerAsync(workspace, roContainerName, cancellationToken);
        await TeardownEgressSidecarIfNeededAsync(BuildDockerTargetOptions(workspace), containerName, taskId, SandboxSecurityTier.Standard, cancellationToken);
    }

    public async Task RemoveBaseContainerAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox)
        {
            return;
        }

        var baseContainerName = ResolveBaseContainerName(workspace);
        var roBaseContainerName = ContainerMountAndDriftBuilder.ApplySecurityTierSuffix(baseContainerName, SandboxSecurityTier.RestrictedReadOnly);
        await RemoveContainerAsync(workspace, baseContainerName, cancellationToken);
        await RemoveContainerAsync(workspace, roBaseContainerName, cancellationToken);

        var triageContainerName = ContainerMountAndDriftBuilder.ApplySecurityTierSuffix(
            SandboxScopeDescriptor.BuildTriageContainerBaseName(baseContainerName),
            SandboxSecurityTier.RestrictedReadOnly);
        await RemoveContainerAsync(workspace, triageContainerName, cancellationToken);

        var verifyContainerName = SandboxScopeDescriptor.BuildVerifyContainerBaseName(baseContainerName);
        await RemoveContainerAsync(workspace, verifyContainerName, cancellationToken);

        await TeardownEgressSidecarIfNeededAsync(BuildDockerTargetOptions(workspace), baseContainerName, taskId: null, SandboxSecurityTier.Standard, cancellationToken);
    }

    public async Task<IReadOnlyList<int>> ListTaskContainerIdsAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox)
        {
            return [];
        }

        var prefix = ResolveBaseContainerName(workspace) + TaskContainerInfix;
        var spec = NightCodeForgeContainerExecutor.BuildDockerProcessSpec(
            BuildDockerTargetOptions(workspace),
            ["ps", "-a", "--filter", $"name={prefix}", "--format", "{{.Names}}"],
            timeoutSeconds: 10);

        ProcessExecutionResult result;
        try
        {
            result = await _processRunner.RunAsync(spec, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _containerLogger.LogWarning(ex, "Failed to list task containers with prefix '{Prefix}' for Workspace #{WorkspaceId}", prefix, workspace.Id);
            return [];
        }

        if (result.ExitCode != 0)
        {
            _containerLogger.LogWarning("Listing task containers with prefix '{Prefix}' failed (exit code {ExitCode}): {Error}",
                prefix, result.ExitCode, result.StandardError);
            return [];
        }

        var ids = new HashSet<int>();
        foreach (var rawName in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = rawName.TrimStart('/');
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var suffix = name[prefix.Length..];
            if (suffix.EndsWith(ContainerMountAndDriftBuilder.ReadOnlyContainerSuffix, StringComparison.OrdinalIgnoreCase))
            {
                suffix = suffix[..^ContainerMountAndDriftBuilder.ReadOnlyContainerSuffix.Length];
            }

            if (int.TryParse(suffix, out var taskId) && taskId > 0)
            {
                ids.Add(taskId);
            }
        }

        return ids.ToList();
    }

    public async Task<ContainerImageDriftInspection> InspectAndPrepareImageDriftAsync(
        SandboxScopeDescriptor scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var containerName = ContainerMountAndDriftBuilder.ResolveContainerName(scope);
        if (scope.ExecutionMode != ExecutionMode.ContainerSandbox)
        {
            return new ContainerImageDriftInspection(
                ContainerExists: false,
                NeedsRecreation: false,
                ContainerName: containerName,
                PreviousImageTag: null,
                TargetImageTag: null,
                Reason: null);
        }

        var useWsl = ShouldUseWslForScope(scope);
        var targetDistro = ResolveTargetWslDistribution(scope.WslDistribution, useWsl);
        var runtime = await _runtimeDetector.DetectAsync(useWsl, targetDistro, _options.WslExecutable, cancellationToken)
            .ConfigureAwait(false);

        var probeOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = containerName,
            ShellExecutable = runtime.ContainerCliExecutable,
            UseWsl = useWsl,
            WslDistribution = targetDistro,
            WslExecutable = _options.WslExecutable
        };

        var runningProbe = await _processRunner.RunAsync(
            ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                probeOptions,
                ["inspect", "-f", ContainerMountAndDriftBuilder.RunningInspectFormat, containerName],
                timeoutSeconds: AcpHostProbeTimeoutSeconds),
            cancellationToken).ConfigureAwait(false);

        if (runningProbe == null)
        {
            throw new DockerUnavailableException(
                $"Docker inspect returned no result for container '{containerName}'.");
        }

        if (runningProbe.ExitCode != 0)
        {
            if (ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
                    runningProbe.ExitCode,
                    runningProbe.StandardOutput,
                    runningProbe.StandardError,
                    probeOptions,
                    out var dockerDiagnostic))
            {
                throw new DockerUnavailableException(dockerDiagnostic);
            }

            if (ContainerMountAndDriftBuilder.IsMissingContainerInspectMessage(runningProbe.StandardError))
            {
                return new ContainerImageDriftInspection(
                    ContainerExists: false,
                    NeedsRecreation: false,
                    ContainerName: containerName,
                    PreviousImageTag: null,
                    TargetImageTag: null,
                    Reason: null);
            }

            throw new InvalidOperationException(
                $"Failed to inspect container '{containerName}' (exit code {runningProbe.ExitCode}): {runningProbe.StandardError}");
        }

        var (isManagedImage, resolvedStackSpec, effectiveImage) = ResolveTargetImage(scope, runtime);

        var inspectOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = containerName,
            ContainerImage = effectiveImage,
            ShellExecutable = runtime.ContainerCliExecutable,
            UseWsl = useWsl,
            WslDistribution = targetDistro,
            WslExecutable = _options.WslExecutable
        };

        var drift = await ContainerMountAndDriftBuilder
            .InspectContainerImageDriftAsync(_processRunner, inspectOptions, cancellationToken)
            .ConfigureAwait(false);

        if (!drift.HasDrift)
        {
            return new ContainerImageDriftInspection(
                ContainerExists: true,
                NeedsRecreation: false,
                ContainerName: containerName,
                PreviousImageTag: drift.ActualImageTag,
                TargetImageTag: drift.TargetImageTag,
                Reason: null);
        }

        if (resolvedStackSpec != null && isManagedImage)
        {
            await _stackImageBuilder.EnsureImageReadyAsync(
                resolvedStackSpec,
                useWsl,
                targetDistro,
                _options.WslExecutable,
                runtime.ContainerCliExecutable,
                _networkSafetyConfigurator.SecurityOptions.AirGappedMode,
                cancellationToken).ConfigureAwait(false);

            // If tag matched and only target image lookup failed before build, re-verify image IDs after build.
            if (drift.ActualImageTag != null &&
                drift.TargetImageId == null &&
                string.Equals(drift.ActualImageTag, drift.TargetImageTag, StringComparison.OrdinalIgnoreCase))
            {
                drift = await ContainerMountAndDriftBuilder
                    .InspectContainerImageDriftAsync(_processRunner, inspectOptions, cancellationToken)
                    .ConfigureAwait(false);
                if (!drift.HasDrift)
                {
                    return new ContainerImageDriftInspection(
                        ContainerExists: true,
                        NeedsRecreation: false,
                        ContainerName: containerName,
                        PreviousImageTag: drift.ActualImageTag,
                        TargetImageTag: drift.TargetImageTag,
                        Reason: null);
                }
            }
        }

        return new ContainerImageDriftInspection(
            ContainerExists: true,
            NeedsRecreation: true,
            ContainerName: containerName,
            PreviousImageTag: drift.ActualImageTag,
            TargetImageTag: drift.TargetImageTag,
            Reason: drift.Reason);
    }

    private (bool IsManagedImage, ContainerStackImageSpec? ResolvedStackSpec, string EffectiveImage) ResolveTargetImage(
        SandboxScopeDescriptor scope,
        ContainerRuntimeCapabilities runtime)
    {
        var isManagedImage = _stackImageBuilder.IsManagedStackImage(scope.ContainerImage);
        ContainerStackImageSpec? resolvedStackSpec = null;
        string effectiveImage;
        if (isManagedImage)
        {
            var isLegacyOrDefault = string.IsNullOrWhiteSpace(scope.ContainerImage) ||
                                    ContainerStackImageBuilder.IsLegacyManagedAlias(scope.ContainerImage);
            if (isLegacyOrDefault)
            {
                resolvedStackSpec = _stackImageBuilder.ResolveStackImage(scope, runtime);
                effectiveImage = resolvedStackSpec.ImageTag;
            }
            else
            {
                effectiveImage = scope.ContainerImage!.Trim();
                var candidateSpec = _stackImageBuilder.ResolveStackImage(scope, runtime);
                resolvedStackSpec = string.Equals(candidateSpec.ImageTag, effectiveImage, StringComparison.OrdinalIgnoreCase)
                    ? candidateSpec
                    : ContainerStackImageBuilder.TryBuildSpecForExplicitManagedImage(effectiveImage, runtime);
            }
        }
        else
        {
            effectiveImage = scope.ContainerImage!.Trim();
        }

        return (isManagedImage, resolvedStackSpec, effectiveImage);
    }

    private async Task<(bool HasAgyBinary, bool HasGeminiDir)> ProbeAcpHostPathsOnceAsync(
        bool useWsl,
        string? targetDistro,
        CancellationToken cancellationToken)
    {
        var key = (useWsl, (targetDistro ?? string.Empty).ToLowerInvariant());
        if (_verifiedAcpHostPaths.TryGetValue(key, out var cached))
        {
            return cached;
        }

        await _acpProbeLock.WaitAsync(cancellationToken);
        try
        {
            if (_verifiedAcpHostPaths.TryGetValue(key, out cached))
            {
                return cached;
            }

            bool hasAgyBinary;
            bool hasGeminiDir;

            if (useWsl)
            {
                hasAgyBinary = await ProbeWslPathExistsAsync(targetDistro, $"test -f {WslAgyBinaryPath}", cancellationToken);
                hasGeminiDir = await ProbeWslPathExistsAsync(targetDistro, $"test -d {WslGeminiConfigDir}", cancellationToken);
            }
            else
            {
                var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                hasAgyBinary = !string.IsNullOrWhiteSpace(homeDir) && File.Exists(Path.Combine(homeDir, ".local", "bin", "agy"));
                hasGeminiDir = !string.IsNullOrWhiteSpace(homeDir) && Directory.Exists(Path.Combine(homeDir, ".gemini"));
            }

            var result = (hasAgyBinary, hasGeminiDir);
            _verifiedAcpHostPaths[key] = result;
            return result;
        }
        finally
        {
            _acpProbeLock.Release();
        }
    }

    private async Task<bool> ProbeWslPathExistsAsync(
        string? targetDistro,
        string shellTestCommand,
        CancellationToken cancellationToken)
    {
        var (exists, _) = await ProbeWslFilePathAsync(targetDistro, shellTestCommand, cancellationToken);
        return exists;
    }

    private async Task<(bool Exists, string? ResolvedPath)> ProbeWslFilePathAsync(
        string? targetDistro,
        string shellProbeCommand,
        CancellationToken cancellationToken)
    {
        try
        {
            var args = new List<string>();
            if (!string.IsNullOrWhiteSpace(targetDistro))
            {
                args.AddRange(["-d", targetDistro]);
            }
            args.AddRange(["--", "sh", "-c", shellProbeCommand]);

            var result = await _processRunner.RunAsync(new ProcessStartSpec
            {
                FileName = _options.WslExecutable,
                ArgumentList = args,
                TimeoutSeconds = AcpHostProbeTimeoutSeconds
            }, cancellationToken);

            if (result is not { ExitCode: 0 })
            {
                return (false, null);
            }

            var trimmed = result.StandardOutput?.Trim();
            return (true, string.IsNullOrWhiteSpace(trimmed) ? null : trimmed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _containerLogger.LogDebug(ex, "Failed to probe WSL host path with command '{Command}'", shellProbeCommand);
            return (false, null);
        }
    }

    private async Task<string?> ResolveNuGetConfigPathAsync(
        SandboxScopeDescriptor scope,
        bool useWsl,
        string? targetDistro,
        string? nugetFallbackPackagesPath,
        CancellationToken cancellationToken)
    {
        if (scope.SecurityTier == SandboxSecurityTier.RestrictedReadOnly ||
            scope.ScopeKind == SandboxScopeKind.SystemNightwatch)
        {
            return null;
        }

        var egressOptions = _networkSafetyConfigurator.EgressOptions;
        if (scope.DisableNetwork ||
            _networkSafetyConfigurator.SecurityOptions.AirGappedMode ||
            (egressOptions.IsFilteringActive && egressOptions.Profile == EgressProfile.StrictAirGapped))
        {
            var sanitizedDir = ResolveSanitizedNuGetConfigDirectory();
            var offlineConfigPath = Path.Combine(sanitizedDir, NuGetOfflineConfigFileName);
            var includeFallback = !string.IsNullOrWhiteSpace(nugetFallbackPackagesPath);
            return NuGetConfigSanitizer.TryGenerateOfflineConfigFile(offlineConfigPath, includeFallback, _containerLogger)
                ? offlineConfigPath
                : null;
        }

        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var windowsConfigPath = isWindows ? ResolveWindowsNuGetConfigPath() : null;
        var hasWindowsConfig = !string.IsNullOrWhiteSpace(windowsConfigPath) && File.Exists(windowsConfigPath);
        string? wslFallbackConfigPath = null;

        if (useWsl)
        {
            var (hasWslNuGetConfig, resolvedWslPath) = await ProbeWslFilePathAsync(
                targetDistro,
                $"test -f {WslNuGetConfigPath} && printf '%s' \"$HOME/.nuget/{NuGetDirectoryName}/{NuGetConfigFileName}\"",
                cancellationToken);
            if (hasWslNuGetConfig)
            {
                var effectiveWslConfigPath = !string.IsNullOrWhiteSpace(resolvedWslPath) &&
                    resolvedWslPath.StartsWith('/') &&
                    !resolvedWslPath.Contains('\r') &&
                    !resolvedWslPath.Contains('\n')
                    ? resolvedWslPath
                    : WslNuGetConfigPath;
                wslFallbackConfigPath = effectiveWslConfigPath;

                bool shouldImportWindowsFeeds = false;
                if (hasWindowsConfig)
                {
                    var wslXml = await TryReadWslNuGetConfigXmlAsync(effectiveWslConfigPath, targetDistro, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(wslXml) && NuGetConfigSanitizer.IsDefaultNuGetOrgOnlyConfig(wslXml))
                    {
                        try
                        {
                            var winXml = await File.ReadAllTextAsync(windowsConfigPath!, cancellationToken);
                            shouldImportWindowsFeeds = NuGetConfigSanitizer.HasCustomHttpSourcesOrCredentials(winXml, _containerLogger);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _containerLogger.LogWarning(
                                ex,
                                "Failed to read Windows NuGet.Config at '{WindowsConfigPath}'; retaining WSL NuGet.Config '{WslConfigPath}'.",
                                windowsConfigPath,
                                effectiveWslConfigPath);
                        }
                    }
                }

                if (!shouldImportWindowsFeeds)
                {
                    return effectiveWslConfigPath;
                }
            }
        }

        if (isWindows)
        {
            if (hasWindowsConfig)
            {
                var sanitizedDir = ResolveSanitizedNuGetConfigDirectory();
                var sanitizedConfigPath = Path.Combine(sanitizedDir, NuGetConfigFileName);

                if (NuGetConfigSanitizer.TryGenerateSanitizedConfigFile(
                        windowsConfigPath!,
                        sanitizedConfigPath,
                        _containerLogger))
                {
                    return sanitizedConfigPath;
                }
            }

            return wslFallbackConfigPath;
        }

        if (!useWsl)
        {
            var homeDir = WindowsUserProfileDirectoryOverride ??
                          Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(homeDir))
            {
                var nativeConfigPath = Path.Combine(homeDir, ".nuget", NuGetDirectoryName, NuGetConfigFileName);
                if (File.Exists(nativeConfigPath))
                {
                    return nativeConfigPath;
                }
            }
        }

        return null;
    }

    private string? ResolveWindowsNuGetConfigPath()
    {
        var appDataDir = WindowsAppDataDirectoryOverride ??
                         Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return !string.IsNullOrWhiteSpace(appDataDir)
            ? Path.Combine(appDataDir, NuGetDirectoryName, NuGetConfigFileName)
            : null;
    }

    private string ResolveSanitizedNuGetConfigDirectory()
    {
        var userProfileDir = WindowsUserProfileDirectoryOverride ??
                             Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return SanitizedNuGetConfigDirectoryOverride ??
               (!string.IsNullOrWhiteSpace(userProfileDir)
                   ? Path.Combine(userProfileDir, ".nightcodeforge", "nuget")
                   : Path.Combine(Path.GetTempPath(), "nightcodeforge-nuget"));
    }

    private async Task<string?> TryReadWslNuGetConfigXmlAsync(
        string wslConfigPath,
        string? targetDistro,
        CancellationToken cancellationToken)
    {
        try
        {
            var hostPath = ResolveHostAccessiblePath(wslConfigPath, targetDistro);
            if (!string.IsNullOrWhiteSpace(hostPath) &&
                !string.Equals(hostPath, wslConfigPath, StringComparison.Ordinal) &&
                File.Exists(hostPath))
            {
                return await File.ReadAllTextAsync(hostPath, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _containerLogger.LogDebug(ex, "Direct host read of WSL NuGet.Config '{Path}' failed; falling back to WSL probe.", wslConfigPath);
        }

        var (ok, content) = await ProbeWslFilePathAsync(targetDistro, $"cat {WslNuGetConfigPath}", cancellationToken);
        return ok ? content : null;
    }

    private string? ResolveNuGetFallbackPackagesPath(SandboxScopeDescriptor scope, bool useWsl)
    {
        if (!useWsl ||
            scope.ScopeKind == SandboxScopeKind.SystemNightwatch ||
            !string.IsNullOrWhiteSpace(scope.PackageCacheOverrides?.NugetPackageCachePath))
        {
            return null;
        }

        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        if (!isWindows)
        {
            return null;
        }

        var userProfileDir = WindowsUserProfileDirectoryOverride ??
                             Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfileDir))
        {
            return null;
        }

        var windowsPackagesDir = Path.Combine(userProfileDir, ".nuget", NuGetPackagesDirectoryName);
        return Directory.Exists(windowsPackagesDir) ? windowsPackagesDir : null;
    }

    private (string? RawPath, string? HostWorkspacePath, string? CanonicalClonePath) ResolveWorkspaceHostPaths(Workspace workspace)
    {
        var wslDistribution = string.IsNullOrWhiteSpace(workspace.WslDistribution)
            ? null
            : workspace.WslDistribution.Trim();
        var rawPath = !string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath)
            ? workspace.Ext4MirrorPath
            : (!string.IsNullOrWhiteSpace(workspace.RepositoryPath)
                ? workspace.RepositoryPath
                : (!string.IsNullOrWhiteSpace(wslDistribution)
                    ? _pathResolver.GetAgentWorkspaceRootPath(workspace.Id, wslDistribution)
                    : _pathResolver.GetAgentWorkspaceRootPath(workspace.Id)));

        if (string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath) && workspace.Id > 0)
        {
            var resolvedClone = !string.IsNullOrWhiteSpace(wslDistribution)
                ? _pathResolver.ResolveCruciblePath(workspace.Id, string.Empty, null, wslDistribution)
                : _pathResolver.ResolveCruciblePath(workspace.Id, string.Empty);
            if (!string.IsNullOrWhiteSpace(resolvedClone) && Directory.Exists(resolvedClone))
            {
                rawPath = !string.IsNullOrWhiteSpace(wslDistribution)
                    ? _pathResolver.GetAgentWorkingClonePath(workspace.Id, wslDistribution)
                    : _pathResolver.GetAgentWorkingClonePath(workspace.Id);
            }
        }

        string? hostWorkspacePath = null;
        string? canonicalClonePath = null;

        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            var normRaw = rawPath.TrimEnd('/', '\\');
            var isUnixOrWsl = normRaw.StartsWith('/') || normRaw.StartsWith('~') || normRaw.StartsWith('\\');
            var dirName = Path.GetFileName(normRaw);
            string parentDir;
            string? cloneDir;

            if (dirName.Equals("clone", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("repo", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("mirror", StringComparison.OrdinalIgnoreCase))
            {
                cloneDir = normRaw.Replace('\\', '/');
                parentDir = (Path.GetDirectoryName(normRaw) ?? normRaw).Replace('\\', '/');
            }
            else if (Directory.Exists(Path.Combine(normRaw, "clone")))
            {
                parentDir = normRaw.Replace('\\', '/');
                cloneDir = $"{normRaw.Replace('\\', '/')}/clone";
            }
            else
            {
                parentDir = normRaw.Replace('\\', '/');
                cloneDir = null;
            }

            if (isUnixOrWsl)
            {
                if (normRaw.StartsWith('/') && !parentDir.StartsWith('/')) parentDir = "/" + parentDir;
                if (cloneDir != null && normRaw.StartsWith('/') && !cloneDir.StartsWith('/')) cloneDir = "/" + cloneDir;
            }

            hostWorkspacePath = parentDir;
            canonicalClonePath = cloneDir;
        }

        return (rawPath, hostWorkspacePath, canonicalClonePath);
    }

    private string ResolveHostAccessiblePath(string path, string? wslDistribution = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var resolved = !string.IsNullOrWhiteSpace(wslDistribution)
            ? _pathResolver.ToHostPath(path, wslDistribution)
            : _pathResolver.ToHostPath(path);
        return !string.IsNullOrWhiteSpace(resolved) ? resolved : path;
    }

    private string EnsureHostSkillsDirectory()
    {
        var hostSkillsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nightcodeforge", "skills");
        if (!Directory.Exists(hostSkillsDir))
        {
            try
            {
                Directory.CreateDirectory(hostSkillsDir);
            }
            catch (Exception ex)
            {
                _containerLogger.LogWarning(ex, "Failed to create host skills directory at {HostSkillsDir}", hostSkillsDir);
            }
        }

        return hostSkillsDir;
    }

    private void EnsureHostWorkspaceMountpoint(string? hostWorkspacePath, string subDirectoryName, string? wslDistribution = null)
    {
        if (string.IsNullOrWhiteSpace(hostWorkspacePath) || string.IsNullOrWhiteSpace(subDirectoryName))
        {
            return;
        }

        var trimmedWorkspacePath = hostWorkspacePath.TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmedWorkspacePath))
        {
            return;
        }

        var normalizedSubDir = subDirectoryName.Trim('/', '\\');
        if (string.IsNullOrWhiteSpace(normalizedSubDir))
        {
            return;
        }

        var hostMountpoint = $"{trimmedWorkspacePath.Replace('\\', '/')}/{normalizedSubDir}";
        var hostAccessibleWorkspaceDir = ResolveHostPath(hostWorkspacePath, wslDistribution);
        if (string.IsNullOrWhiteSpace(hostAccessibleWorkspaceDir) || !Directory.Exists(hostAccessibleWorkspaceDir))
        {
            return;
        }

        var hostAccessibleMountpoint = ResolveHostPath(hostMountpoint, wslDistribution);
        if (string.IsNullOrWhiteSpace(hostAccessibleMountpoint))
        {
            return;
        }

        try
        {
            if (Directory.Exists(hostAccessibleMountpoint) ||
                File.Exists(hostAccessibleMountpoint) ||
                AgentMemoryReparseGuard.IsReparsePoint(hostAccessibleMountpoint))
            {
                return;
            }

            Directory.CreateDirectory(hostAccessibleMountpoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _containerLogger.LogWarning(
                ex,
                "Failed to create host {MountpointName} mountpoint directory at {HostMountpoint}",
                normalizedSubDir,
                hostAccessibleMountpoint);
        }
    }

    private bool EnsureHostDirectoryIfParentExists(string? rawOrHostPath, string directoryRole, string? wslDistribution = null)
    {
        if (string.IsNullOrWhiteSpace(rawOrHostPath))
        {
            return false;
        }

        var hostAccessibleDir = ResolveHostPath(rawOrHostPath, wslDistribution);
        if (string.IsNullOrWhiteSpace(hostAccessibleDir))
        {
            hostAccessibleDir = rawOrHostPath;
        }

        try
        {
            var parentDir = Path.GetDirectoryName(hostAccessibleDir);
            if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
            {
                return false;
            }

            if (Directory.Exists(hostAccessibleDir) ||
                File.Exists(hostAccessibleDir) ||
                AgentMemoryReparseGuard.IsReparsePoint(hostAccessibleDir))
            {
                return true;
            }

            Directory.CreateDirectory(hostAccessibleDir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _containerLogger.LogWarning(
                ex,
                "Failed to create host {DirectoryRole} directory at {HostDirectory}",
                directoryRole,
                hostAccessibleDir);
            return false;
        }
    }

    private string EnsureHostTmpDirectory(string hostWorkspacePath, string? wslDistribution = null)
    {
        var hostTmpDir = $"{hostWorkspacePath.TrimEnd('/', '\\').Replace('\\', '/')}/tmp";
        var hostAccessibleWorkspaceDir = ResolveHostPath(hostWorkspacePath, wslDistribution);
        if (!string.IsNullOrWhiteSpace(hostAccessibleWorkspaceDir) && Directory.Exists(hostAccessibleWorkspaceDir))
        {
            var hostAccessibleTmpDir = ResolveHostPath(hostTmpDir, wslDistribution);
            if (!string.IsNullOrWhiteSpace(hostAccessibleTmpDir) && !Directory.Exists(hostAccessibleTmpDir))
            {
                try
                {
                    Directory.CreateDirectory(hostAccessibleTmpDir);
                }
                catch (Exception ex)
                {
                    _containerLogger.LogWarning(ex, "Failed to create host tmp directory at {HostTmpDir}", hostAccessibleTmpDir);
                }
            }
        }

        return hostTmpDir;
    }

    /// <summary>
    /// Always pre-creates <c>~/.nightcodeforge/wks/{workspaceId}/memory/</c> (never inside the repository path),
    /// so Docker never auto-creates a root-owned directory. Returns the raw (resolver) path, or null when the workspace is not persisted.
    /// </summary>
    private string? EnsureHostMemoryDirectory(int workspaceId, string? wslDistribution = null)
    {
        if (workspaceId <= 0)
        {
            return null;
        }

        var rawMemoryDir = ((!string.IsNullOrWhiteSpace(wslDistribution)
            ? _pathResolver.GetWorkspaceMemoryPath(workspaceId, wslDistribution)
            : null) ?? _pathResolver.GetWorkspaceMemoryPath(workspaceId) ?? string.Empty)
            .TrimEnd('/', '\\')
            .Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(rawMemoryDir))
        {
            return null;
        }
        var hostAccessibleMemoryDir = ResolveHostPath(rawMemoryDir, wslDistribution);
        if (string.IsNullOrWhiteSpace(hostAccessibleMemoryDir))
        {
            hostAccessibleMemoryDir = rawMemoryDir;
        }

        try
        {
            if (AgentMemoryReparseGuard.IsReparsePoint(hostAccessibleMemoryDir))
            {
                _containerLogger.LogWarning(
                    "Skipped creating or updating permissions on host memory directory '{HostMemoryDir}' because it is a symbolic link or reparse point.",
                    hostAccessibleMemoryDir);
                return rawMemoryDir;
            }

            Directory.CreateDirectory(hostAccessibleMemoryDir);
            if (!OperatingSystem.IsWindows())
            {
                // The -ro container runs as 1000:1000, which may differ from the host user: the directory
                // must stay writable for that UID/GID while the mount mode (:rw / :ro) remains the access control.
                File.SetUnixFileMode(hostAccessibleMemoryDir, SharedMemoryDirectoryUnixMode);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _containerLogger.LogWarning(ex, "Failed to create host memory directory at {HostMemoryDir}", hostAccessibleMemoryDir);
        }

        return rawMemoryDir;
    }

    private async Task PrepareReferenceMountsAsync(
        SandboxScopeDescriptor scope,
        bool useWsl,
        string? targetDistro,
        string? effectiveDistro,
        CancellationToken cancellationToken)
    {
        var refEntries = scope.MountTable.Entries
            .Where(e => SandboxMountTable.IsVirtualReferenceMountPath(e.VirtualMountPath))
            .ToList();

        var activeAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in refEntries)
        {
            var alias = ExtractReferenceMountAlias(entry.VirtualMountPath);
            if (!string.IsNullOrWhiteSpace(alias))
            {
                activeAliases.Add(alias);
            }
        }

        if (!string.IsNullOrWhiteSpace(scope.HostWorkspacePath))
        {
            var refsRootPath = $"{scope.HostWorkspacePath.TrimEnd('/', '\\').Replace('\\', '/')}/{SandboxMountTable.VirtualRefsDirectoryName}";
            var hostAccessibleRefsRoot = ResolveHostPath(refsRootPath, effectiveDistro);
            if (string.IsNullOrWhiteSpace(hostAccessibleRefsRoot))
            {
                hostAccessibleRefsRoot = refsRootPath;
            }

            if (activeAliases.Count > 0)
            {
                if (AgentMemoryReparseGuard.IsReparsePoint(hostAccessibleRefsRoot))
                {
                    throw new SandboxCustomizationValidationException(
                        $"Reference mount stub directory '{hostAccessibleRefsRoot}' cannot be a symbolic link or reparse point.");
                }

                foreach (var alias in activeAliases.OrderBy(a => a, StringComparer.OrdinalIgnoreCase))
                {
                    EnsureHostWorkspaceMountpoint(
                        scope.HostWorkspacePath,
                        $"{SandboxMountTable.VirtualRefsDirectoryName}/{alias}",
                        effectiveDistro);
                }
            }

            PruneStaleReferenceMountStubs(hostAccessibleRefsRoot, activeAliases);
        }

        foreach (var entry in refEntries)
        {
            var alias = ExtractReferenceMountAlias(entry.VirtualMountPath);
            var backingPath = useWsl && !string.IsNullOrWhiteSpace(entry.WslTargetDirectoryPath)
                ? entry.WslTargetDirectoryPath
                : entry.HostDirectoryPath;

            if (string.IsNullOrWhiteSpace(backingPath))
            {
                throw new SandboxCustomizationValidationException(
                    $"Reference mount '{alias}' has no backing directory path configured.");
            }

            var hostAccessibleBacking = ResolveHostPath(entry.HostDirectoryPath, effectiveDistro);
            var existsOnHost = !string.IsNullOrWhiteSpace(hostAccessibleBacking) && Directory.Exists(hostAccessibleBacking);
            var exists = existsOnHost;

            if (!exists && useWsl)
            {
                var wslTarget = !string.IsNullOrWhiteSpace(entry.WslTargetDirectoryPath)
                    ? entry.WslTargetDirectoryPath
                    : Git.WslPathConverter.ToWslPath(backingPath);
                exists = await ProbeWslPathExistsAsync(
                    targetDistro,
                    $"test -d {ShellQuoting.QuotePosix(wslTarget)}",
                    cancellationToken).ConfigureAwait(false);
            }

            if (!exists)
            {
                throw new SandboxCustomizationValidationException(
                    $"Reference mount '{alias}' backing directory does not exist: '{backingPath}'.");
            }
        }
    }

    private static string ExtractReferenceMountAlias(string virtualMountPath)
    {
        var normalized = VirtualMountEntry.NormalizeVirtualPath(virtualMountPath);
        var prefix = SandboxMountTable.VirtualRefsRoot + "/";
        return normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? normalized[prefix.Length..].Trim('/')
            : normalized;
    }

    private void PruneStaleReferenceMountStubs(string hostAccessibleRefsRoot, IReadOnlySet<string> activeAliases)
    {
        if (string.IsNullOrWhiteSpace(hostAccessibleRefsRoot) || !Directory.Exists(hostAccessibleRefsRoot))
        {
            return;
        }

        if (AgentMemoryReparseGuard.IsReparsePoint(hostAccessibleRefsRoot))
        {
            _containerLogger.LogWarning(
                "Skipped pruning reference mount stubs under '{RefsRoot}' because it is a symbolic link or reparse point.",
                hostAccessibleRefsRoot);
            return;
        }

        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(hostAccessibleRefsRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _containerLogger.LogWarning(ex, "Failed to enumerate reference mount stub directory '{RefsRoot}' for pruning.", hostAccessibleRefsRoot);
            return;
        }

        foreach (var subDir in subDirs)
        {
            var leafName = Path.GetFileName(subDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(leafName) || activeAliases.Contains(leafName))
            {
                continue;
            }

            if (AgentMemoryReparseGuard.IsReparsePoint(subDir))
            {
                _containerLogger.LogWarning(
                    "Skipped removing stale reference mount stub '{StubDir}' because it is a symbolic link or reparse point.",
                    subDir);
                continue;
            }

            try
            {
                Directory.Delete(subDir, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                _containerLogger.LogWarning(
                    ex,
                    "Failed to prune stale reference mount stub directory '{StubDir}'.",
                    subDir);
            }
        }
    }

    internal async Task EnsureHostPackageCacheDirectoriesOnceAsync(
        ContainerExecutorOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!options.MountPackageCaches)
        {
            return;
        }

        var distroKey = (options.WslDistribution ?? string.Empty).ToLowerInvariant();
        var overrides = options.PackageCacheOverrides;
        var (effectiveNugetPath, isNugetOverridden) = ContainerMountAndDriftBuilder.ResolvePackageCachePath(overrides?.NugetPackageCachePath, options.NugetPackageCachePath);
        var (effectiveNpmPath, isNpmOverridden) = ContainerMountAndDriftBuilder.ResolvePackageCachePath(overrides?.NpmCachePath, options.NpmCachePath);
        var (effectivePnpmPath, isPnpmOverridden) = ContainerMountAndDriftBuilder.ResolvePackageCachePath(overrides?.PnpmCachePath, options.PnpmCachePath);
        var (effectiveUvPath, isUvOverridden) = ContainerMountAndDriftBuilder.ResolvePackageCachePath(overrides?.UvCachePath, options.UvCachePath);
        var (effectiveMavenPath, isMavenOverridden) = ContainerMountAndDriftBuilder.ResolvePackageCachePath(overrides?.MavenCachePath, options.MavenCachePath);
        var (effectiveCargoPath, isCargoOverridden) = ContainerMountAndDriftBuilder.ResolvePackageCachePath(overrides?.CargoCachePath, options.CargoCachePath);

        var rawCacheCandidates = new (string? RawPath, bool IsCargoCache, bool IsOsIndependent, bool AlwaysVolume, bool IsOverridden)[]
        {
            (effectiveNugetPath, false, true, false, isNugetOverridden),
            (effectiveNpmPath, false, false, false, isNpmOverridden),
            (effectivePnpmPath, false, false, false, isPnpmOverridden),
            (effectiveUvPath, false, false, false, isUvOverridden),
            (effectiveMavenPath, false, true, false, isMavenOverridden),
            (options.PlaywrightCachePath, false, false, true, false),
            (effectiveCargoPath, true, false, false, isCargoOverridden)
        }
        .Where(c => !c.AlwaysVolume &&
                    !ContainerMountAndDriftBuilder.ShouldUseNamedVolumeForCache(options, c.IsOsIndependent, c.IsOverridden) &&
                    !string.IsNullOrWhiteSpace(c.RawPath))
        .Select(c => (RawPath: c.RawPath!.Trim(), c.IsCargoCache))
        .ToList();

        if (rawCacheCandidates.Count == 0)
        {
            return;
        }

        await _packageCacheLock.WaitAsync(cancellationToken);
        try
        {
            if (options.UseWsl)
            {
                var pendingWslTargets = new List<((bool UseWsl, string Distro, string TargetPath) CacheKey, string ShellExpr, bool IsNcfOwned)>();
                foreach (var (rawPath, isCargoCache) in rawCacheCandidates)
                {
                    var isNcfOwned = IsNightCodeForgeOwnedCacheDirectory(rawPath, isCargoCache);
                    string targetPathKey;
                    string shellExpr;

                    if (rawPath == "~" || rawPath.StartsWith("~/") || rawPath.StartsWith("~\\"))
                    {
                        var subPath = rawPath.Length > 1 ? rawPath[1..].TrimStart('/', '\\').Replace('\\', '/').TrimEnd('/') : string.Empty;
                        if (string.IsNullOrEmpty(subPath))
                        {
                            _containerLogger.LogWarning("Skipped pre-creating WSL package cache directory '{RawCachePath}' because it resolves to the home root.", rawPath);
                            continue;
                        }

                        if (!string.IsNullOrWhiteSpace(options.WslUserName))
                        {
                            var expanded = $"{WslHomePathHelper.GetLinuxHomeDirectory(options.WslUserName)}/{subPath}".TrimEnd('/');
                            targetPathKey = expanded;
                            shellExpr = ShellQuoting.QuotePosix(expanded);
                        }
                        else
                        {
                            targetPathKey = $"$HOME/{subPath}";
                            shellExpr = $"\"$HOME\"/{ShellQuoting.QuotePosix(subPath)}";
                        }
                    }
                    else
                    {
                        var resolved = ContainerMountAndDriftBuilder.ResolveHostPath(rawPath, options).TrimEnd('/');
                        if (string.IsNullOrWhiteSpace(resolved))
                        {
                            continue;
                        }

                        targetPathKey = resolved;
                        shellExpr = ShellQuoting.QuotePosix(resolved);
                    }

                    var targetKey = (true, distroKey, targetPathKey);
                    if (_verifiedPackageCacheTargets.ContainsKey(targetKey) ||
                        pendingWslTargets.Any(t => t.CacheKey == targetKey))
                    {
                        continue;
                    }

                    pendingWslTargets.Add((targetKey, shellExpr, isNcfOwned));
                }

                if (pendingWslTargets.Count == 0)
                {
                    return;
                }

                var scriptStatements = pendingWslTargets.Select(t =>
                    BuildWslPackageCacheSetupStatement(t.ShellExpr, t.IsNcfOwned));
                var wslArgs = new List<string>();
                if (!string.IsNullOrWhiteSpace(options.WslDistribution))
                {
                    wslArgs.AddRange(["-d", options.WslDistribution.Trim()]);
                }
                wslArgs.AddRange(["--exec", "sh", "-c", $"rc=0; {string.Join("; ", scriptStatements)}; exit $rc"]);

                try
                {
                    var result = await _processRunner.RunAsync(new ProcessStartSpec
                    {
                        FileName = options.WslExecutable,
                        ArgumentList = wslArgs,
                        TimeoutSeconds = PackageCacheSetupTimeoutSeconds
                    }, cancellationToken);

                    if (result == null)
                    {
                        _containerLogger.LogWarning("Failed to pre-create WSL package cache directories: process runner returned null.");
                    }
                    else if (result.ExitCode != 0)
                    {
                        _containerLogger.LogWarning(
                            "Failed to pre-create WSL package cache directories (exit code {ExitCode}): {Error}",
                            result.ExitCode, result.StandardError);
                    }
                    else
                    {
                        foreach (var target in pendingWslTargets)
                        {
                            _verifiedPackageCacheTargets[target.CacheKey] = true;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _containerLogger.LogWarning(ex, "Failed to pre-create WSL package cache directories");
                }
            }
            else
            {
                foreach (var (rawPath, isCargoCache) in rawCacheCandidates)
                {
                    if (rawPath == "~" ||
                        ((rawPath.StartsWith("~/") || rawPath.StartsWith("~\\")) &&
                         string.IsNullOrEmpty(rawPath[1..].TrimStart('/', '\\'))))
                    {
                        _containerLogger.LogWarning("Skipped pre-creating host package cache directory '{RawCachePath}' because it resolves to the home root.", rawPath);
                        continue;
                    }

                    var resolved = ContainerMountAndDriftBuilder.ResolveHostPath(rawPath, options).TrimEnd('/', '\\');
                    if (string.IsNullOrWhiteSpace(resolved) || resolved.StartsWith('~'))
                    {
                        continue;
                    }

                    var normalizedTargetKey = OperatingSystem.IsWindows()
                        ? resolved.ToLowerInvariant()
                        : resolved;
                    var targetKey = (false, string.Empty, normalizedTargetKey);
                    if (_verifiedPackageCacheTargets.ContainsKey(targetKey))
                    {
                        continue;
                    }

                    var isNcfOwned = IsNightCodeForgeOwnedCacheDirectory(rawPath, isCargoCache);
                    try
                    {
                        if (AgentMemoryReparseGuard.IsReparsePoint(resolved))
                        {
                            _containerLogger.LogWarning(
                                "Skipped creating or updating permissions on host cache directory '{HostCacheDir}' because it is a symbolic link or reparse point.",
                                resolved);
                            _verifiedPackageCacheTargets[targetKey] = true;
                            continue;
                        }

                        var existed = Directory.Exists(resolved);
                        Directory.CreateDirectory(resolved);
                        var cacheTargetVerified = true;
                        if (!OperatingSystem.IsWindows() && (!existed || isNcfOwned))
                        {
                            try
                            {
                                File.SetUnixFileMode(resolved, SharedMemoryDirectoryUnixMode);
                            }
                            catch (UnauthorizedAccessException modeEx) when (existed && isNcfOwned)
                            {
                                if (!TryRecreateEmptyUnwritableCacheDirectory(resolved))
                                {
                                    cacheTargetVerified = false;
                                    _containerLogger.LogWarning(
                                        modeEx,
                                        "Host package cache directory '{HostCacheDir}' is not writable/owned by current user and could not be recreated.",
                                        resolved);
                                }
                            }
                            catch (Exception modeEx) when (modeEx is IOException or UnauthorizedAccessException or NotSupportedException)
                            {
                                _containerLogger.LogWarning(modeEx, "Failed to update permissions on host package cache directory at {HostCacheDir}", resolved);
                            }
                        }

                        if (cacheTargetVerified)
                        {
                            _verifiedPackageCacheTargets[targetKey] = true;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                    {
                        _containerLogger.LogWarning(ex, "Failed to pre-create host package cache directory at {HostCacheDir}", resolved);
                    }
                }
            }
        }
        finally
        {
            _packageCacheLock.Release();
        }
    }

    internal static string BuildWslPackageCacheSetupStatement(string shellExpr, bool isNcfOwned) =>
        isNcfOwned
            ? $"d={shellExpr}; if [ ! -L \"$d\" ]; then if [ -d \"$d\" ] && [ ! -w \"$d\" ]; then rmdir \"$d\" 2>/dev/null || true; fi; if mkdir -p \"$d\"; then chmod 777 \"$d\" 2>/dev/null || true; [ -w \"$d\" ] || {{ echo \"Package cache directory is not writable: $d\" >&2; rc=1; }}; else rc=1; fi; fi"
            : $"d={shellExpr}; if [ ! -L \"$d\" ]; then if [ -d \"$d\" ] && [ ! -w \"$d\" ]; then if rmdir \"$d\" 2>/dev/null; then if mkdir -p \"$d\"; then chmod 777 \"$d\" 2>/dev/null || true; else rc=1; fi; fi; elif [ ! -e \"$d\" ]; then if mkdir -p \"$d\"; then chmod 777 \"$d\" 2>/dev/null || true; else rc=1; fi; fi; fi";

    private bool TryRecreateEmptyUnwritableCacheDirectory(string resolvedPath)
    {
        try
        {
            if (Directory.EnumerateFileSystemEntries(resolvedPath).Any())
            {
                return false;
            }

            Directory.Delete(resolvedPath, recursive: false);
            Directory.CreateDirectory(resolvedPath);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(resolvedPath, SharedMemoryDirectoryUnixMode);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _containerLogger.LogWarning(ex, "Failed to recreate empty unwritable host cache directory at {HostCacheDir}", resolvedPath);
            return false;
        }
    }

    private static bool IsNightCodeForgeOwnedCacheDirectory(string rawPath, bool isCargoCache)
    {
        var trimmed = rawPath.Trim().TrimEnd('/', '\\');
        if (isCargoCache &&
            string.Equals(trimmed, ContainerExecutorOptions.DefaultCargoCachePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var normalized = trimmed.Replace('\\', '/');
        var lastSlash = normalized.LastIndexOf('/');
        var leafName = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
        return leafName.StartsWith(NightCodeForgeCachePrefix, StringComparison.OrdinalIgnoreCase);
    }

    private string? ResolveContainerAttachmentsPath(SandboxScopeDescriptor scope, bool useWsl, string? effectiveDistro)
    {
        if (scope.ScopeKind == SandboxScopeKind.SystemNightwatch)
        {
            return null;
        }

        var entry = scope.MountTable.Entries.FirstOrDefault(e =>
            string.Equals(e.VirtualMountPath, AttachmentConstants.VirtualAttachmentsMountPath, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            return null;
        }

        var entryPath = useWsl && !string.IsNullOrWhiteSpace(entry.WslTargetDirectoryPath)
            ? entry.WslTargetDirectoryPath
            : entry.HostDirectoryPath;
        return !string.IsNullOrWhiteSpace(entryPath)
            ? entryPath
            : EnsureHostAttachmentsDirectory(scope.WorkspaceId ?? 0, scope.HostWorkspacePath, effectiveDistro);
    }

    private string? EnsureHostAttachmentsDirectory(int workspaceId, string? hostWorkspacePath, string? wslDistribution = null)
    {
        var resolvedFromResolver = workspaceId > 0
            ? (!string.IsNullOrWhiteSpace(wslDistribution)
                ? _pathResolver.GetAttachmentsPath(workspaceId, wslDistribution)
                : _pathResolver.GetAttachmentsPath(workspaceId))
            : null;
        string? rawAttachmentsDir;
        if (!string.IsNullOrWhiteSpace(resolvedFromResolver))
        {
            rawAttachmentsDir = resolvedFromResolver.TrimEnd('/', '\\').Replace('\\', '/');
        }
        else if (!string.IsNullOrWhiteSpace(hostWorkspacePath))
        {
            rawAttachmentsDir = $"{hostWorkspacePath.TrimEnd('/', '\\').Replace('\\', '/')}/{AttachmentConstants.AttachmentsDirectoryName}";
        }
        else
        {
            return null;
        }

        var hostAccessibleWorkspaceDir = !string.IsNullOrWhiteSpace(hostWorkspacePath)
            ? ResolveHostPath(hostWorkspacePath, wslDistribution)
            : null;
        var hostAccessibleAttachmentsDir = ResolveHostPath(rawAttachmentsDir, wslDistribution);
        if (string.IsNullOrWhiteSpace(hostAccessibleAttachmentsDir))
        {
            hostAccessibleAttachmentsDir = rawAttachmentsDir;
        }

        var attachmentsParentDir = Path.GetDirectoryName(hostAccessibleAttachmentsDir);
        var canCreateAttachmentsDir =
            (!string.IsNullOrWhiteSpace(hostAccessibleWorkspaceDir) && Directory.Exists(hostAccessibleWorkspaceDir)) ||
            (!string.IsNullOrWhiteSpace(attachmentsParentDir) && Directory.Exists(attachmentsParentDir));

        if (canCreateAttachmentsDir)
        {
            try
            {
                if (!Directory.Exists(hostAccessibleAttachmentsDir) &&
                    !File.Exists(hostAccessibleAttachmentsDir) &&
                    !AgentMemoryReparseGuard.IsReparsePoint(hostAccessibleAttachmentsDir))
                {
                    Directory.CreateDirectory(hostAccessibleAttachmentsDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                _containerLogger.LogWarning(ex, "Failed to create host attachments directory at {HostAttachmentsDir}", hostAccessibleAttachmentsDir);
            }
        }

        return rawAttachmentsDir;
    }

    private bool ShouldUseWslForContainers(Workspace workspace)
    {
        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        return isWindows && workspace.ExecutionMode != ExecutionMode.BareHost;
    }

    private bool ShouldUseWslForScope(SandboxScopeDescriptor scope)
    {
        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        return isWindows && scope.ExecutionMode != ExecutionMode.BareHost;
    }

    private static string ResolveBaseContainerName(Workspace workspace) =>
        !string.IsNullOrWhiteSpace(workspace.ContainerName)
            ? workspace.ContainerName
            : (!string.IsNullOrWhiteSpace(workspace.ContainerImage)
                ? (workspace.ContainerImage.Contains(':') || workspace.ContainerImage.Contains('/')
                    ? $"ncf-sandbox-{workspace.Id}"
                    : workspace.ContainerImage)
                : "ncf-sandbox");

    private static string ResolveContainerImage(Workspace workspace) =>
        ResolveContainerImageName(workspace.ContainerImage);

    private static string ResolveContainerImageName(string? containerImage)
    {
        if (ContainerStackImageBuilder.IsLegacyManagedAlias(containerImage))
        {
            return ContainerExecutorOptions.DefaultAgentBaseImage;
        }

        return containerImage!.Trim();
    }

    private static string TaskContainerName(string baseContainerName, int taskId) =>
        $"{baseContainerName}{TaskContainerInfix}{taskId}";

    private string? ResolveTargetWslDistribution(string? explicitDistribution, bool useWsl)
    {
        if (!useWsl)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(explicitDistribution))
        {
            return explicitDistribution.Trim();
        }

        if (!string.IsNullOrWhiteSpace(_options.DefaultWslDistribution))
        {
            return _options.DefaultWslDistribution.Trim();
        }

        var resolved = _pathResolver.GetWslDistributionName();
        return !string.IsNullOrWhiteSpace(resolved) ? resolved.Trim() : null;
    }

    private string ResolveHostPath(string path, string? wslDistribution) =>
        (!string.IsNullOrWhiteSpace(wslDistribution)
            ? _pathResolver.ToHostPath(path, wslDistribution)
            : null) ?? _pathResolver.ToHostPath(path);

    private ContainerExecutorOptions BuildDockerTargetOptions(Workspace workspace)
    {
        var useWsl = ShouldUseWslForContainers(workspace);
        return new()
        {
            UseWsl = useWsl,
            WslDistribution = ResolveTargetWslDistribution(workspace.WslDistribution, useWsl),
            WslExecutable = _options.WslExecutable
        };
    }

    private Task RemoveContainerAsync(Workspace workspace, string containerName, CancellationToken cancellationToken) =>
        RemoveContainerByTargetOptionsAsync(BuildDockerTargetOptions(workspace), containerName, cancellationToken);

    private async Task RemoveContainerByTargetOptionsAsync(
        ContainerExecutorOptions targetOptions,
        string containerName,
        CancellationToken cancellationToken)
    {
        var spec = NightCodeForgeContainerExecutor.BuildDockerProcessSpec(
            targetOptions,
            ["rm", "-f", containerName],
            timeoutSeconds: 10);

        try
        {
            var result = await _processRunner.RunAsync(spec, cancellationToken);
            var combinedError = (result.StandardError ?? string.Empty) + " " + (result.StandardOutput ?? string.Empty);
            if (result.ExitCode != 0 &&
                !combinedError.Contains(DockerNoSuchContainerMessage, StringComparison.OrdinalIgnoreCase))
            {
                _containerLogger.LogWarning("Failed to remove container {Container} (exit code {ExitCode}): {Error}",
                    containerName, result.ExitCode, result.StandardError);
            }
            else if (result.ExitCode == 0)
            {
                _containerLogger.LogInformation("Removed container {Container}", containerName);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _containerLogger.LogWarning(ex, "Failed to remove container {Container}", containerName);
        }
    }

    private async Task TeardownEgressSidecarIfNeededAsync(
        ContainerExecutorOptions targetOptions,
        string containerName,
        int? taskId,
        SandboxSecurityTier securityTier,
        CancellationToken cancellationToken)
    {
        if (securityTier == SandboxSecurityTier.RestrictedReadOnly)
        {
            return;
        }

        var egressManager = _networkSafetyConfigurator.EnvoyEgressProxyManager;
        if (!_networkSafetyConfigurator.EgressOptions.IsFilteringActive &&
            !egressManager.HasActiveSidecar(containerName, taskId) &&
            !egressManager.HasPersistedSidecarConfig(containerName, taskId))
        {
            return;
        }

        await egressManager.TeardownSidecarAsync(targetOptions, containerName, taskId, cancellationToken)
            .ConfigureAwait(false);
    }
}
