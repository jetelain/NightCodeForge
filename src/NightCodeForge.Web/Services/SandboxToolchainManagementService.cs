using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Inspects and manages container runtime capabilities, managed <c>v7</c> base/stack images,
/// architecture-qualified named toolchain &amp; cache volumes, and container-native companion tools.
/// Never auto-builds images during passive snapshot loading.
/// </summary>
public sealed class SandboxToolchainManagementService : ISandboxToolchainManagementService
{
    public const int ImageStaleThresholdDays = 30;
    private const int CliTimeoutSeconds = 30;
    private const int PruneTimeoutSeconds = 120;
    private const int ProbeTimeoutSeconds = 20;
    private const string ImageListFormat = "{{.Repository}}:{{.Tag}}|{{.ID}}|{{.CreatedAt}}|{{.Size}}";
    private const string ComposedStackPrefix = "ncf-stack-";
    private const string AgyCommand = "agy";
    private const string AgyPackageId = "Google Antigravity ACP";

    private static readonly (string Command, string PackageId)[] ContainerCompanionTools =
    [
        ("csnav", "Pmad.CSharpNav"),
        ("mdfetch", "Pmad.MarkdownFetch"),
        ("codecondenser", "Pmad.CodeCondenser"),
        ("ncf", "NightCodeForge.Cli")
    ];

    private static readonly string[] ManagedCatalogStacks =
    [
        CodeStack.DotNet,
        CodeStack.Node,
        CodeStack.Python,
        CodeStack.Rust,
        CodeStack.Go,
        CodeStack.Jvm
    ];

    private readonly IContainerRuntimeDetector _runtimeDetector;
    private readonly IHostUserIdentityResolver _userIdentityResolver;
    private readonly IContainerStackImageBuilder _stackImageBuilder;
    private readonly IContainerToolchainProvisioner _toolchainProvisioner;
    private readonly IProcessRunner _processRunner;
    private readonly IWslMetadataService _wslMetadataService;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly ExecutionEnvironmentProviderOptions _executionOptions;
    private readonly ILogger<SandboxToolchainManagementService> _logger;

    public SandboxToolchainManagementService(
        IContainerRuntimeDetector runtimeDetector,
        IHostUserIdentityResolver userIdentityResolver,
        IContainerStackImageBuilder stackImageBuilder,
        IContainerToolchainProvisioner toolchainProvisioner,
        IProcessRunner processRunner,
        IWslMetadataService wslMetadataService,
        IOptionsMonitor<SecurityOptions> securityOptions,
        IOptions<ExecutionEnvironmentProviderOptions> executionOptions,
        ILogger<SandboxToolchainManagementService> logger)
    {
        _runtimeDetector = runtimeDetector ?? throw new ArgumentNullException(nameof(runtimeDetector));
        _userIdentityResolver = userIdentityResolver ?? throw new ArgumentNullException(nameof(userIdentityResolver));
        _stackImageBuilder = stackImageBuilder ?? throw new ArgumentNullException(nameof(stackImageBuilder));
        _toolchainProvisioner = toolchainProvisioner ?? throw new ArgumentNullException(nameof(toolchainProvisioner));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _executionOptions = (executionOptions ?? throw new ArgumentNullException(nameof(executionOptions))).Value
            ?? new ExecutionEnvironmentProviderOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal bool? IsWindowsOverride { get; set; }

    public async Task<SandboxToolchainSnapshot> LoadSnapshotAsync(
        bool clearCache,
        CancellationToken cancellationToken = default)
    {
        if (clearCache)
        {
            _runtimeDetector.ClearCache();
        }

        var (useWsl, wslDistribution, wslExecutable) = ResolveTargetEnvironment();
        var airGapped = _securityOptions.CurrentValue.AirGappedMode;
        var hostOs = RuntimeInformation.OSDescription;
        var hostArch = RuntimeInformation.OSArchitecture.ToString();

        var runtime = await _runtimeDetector.DetectAsync(useWsl, wslDistribution, wslExecutable, cancellationToken);
        var targetOpts = BuildTargetOptions(runtime, useWsl, wslDistribution, wslExecutable);

        var userStrategy = FormatUserMappingStrategy(runtime, useWsl, wslDistribution, wslExecutable);
        var errors = new List<string>();

        var images = await LoadImagesAsync(targetOpts, runtime, errors, cancellationToken);
        var agyVersion = await _toolchainProvisioner.Acp.ProbeAgyVersionAsync(runtime, useWsl, wslDistribution, wslExecutable, cancellationToken);
        var androidStatus = await _toolchainProvisioner.AndroidSdk.ProbeAndroidSdkAsync(runtime, useWsl, wslDistribution, wslExecutable, platform: null, cancellationToken);
        var volumes = await LoadVolumesAsync(targetOpts, runtime, agyVersion, androidStatus, errors, cancellationToken);
        var tools = await ProbeContainerCompanionToolsAsync(targetOpts, runtime, images, agyVersion, airGapped, cancellationToken);

        return new SandboxToolchainSnapshot(
            HostOsDescription: hostOs,
            HostArchitecture: hostArch,
            Runtime: runtime,
            ActiveUserMappingStrategy: userStrategy,
            AirGappedMode: airGapped,
            UseWsl: useWsl,
            WslDistribution: wslDistribution,
            Images: images,
            Volumes: volumes,
            CompanionTools: tools,
            AgyVersion: agyVersion,
            DiagnosticError: errors.Count > 0 ? string.Join(" | ", errors) : null);
    }

    public async Task<ToolchainActionResult> BuildOrRebuildImageAsync(
        string imageTag,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageTag);
        var trimmed = imageTag.Trim();

        var (useWsl, wslDistribution, wslExecutable) = ResolveTargetEnvironment();
        var runtime = await _runtimeDetector.DetectAsync(useWsl, wslDistribution, wslExecutable, cancellationToken);

        var spec = ContainerStackImageBuilder.TryBuildSpecForExplicitManagedImage(trimmed, runtime);
        if (spec is null)
        {
            return new ToolchainActionResult(
                Succeeded: false,
                Message: $"Image '{trimmed}' is not a buildable managed catalog image. Rebuild workspace-composed images by recreating the workspace container.");
        }

        try
        {
            await _stackImageBuilder.EnsureImageReadyAsync(
                spec,
                useWsl,
                wslDistribution,
                wslExecutable,
                runtime.ContainerCliExecutable,
                _securityOptions.CurrentValue.AirGappedMode,
                cancellationToken);
            return new ToolchainActionResult(true, $"Image '{spec.ImageTag}' is built and ready.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build managed container image '{ImageTag}'.", trimmed);
            return new ToolchainActionResult(false, $"Failed to build '{trimmed}': {ex.Message}");
        }
    }

    public async Task<ToolchainActionResult> PruneUnusedImagesAsync(CancellationToken cancellationToken = default)
    {
        var (useWsl, wslDistribution, wslExecutable) = ResolveTargetEnvironment();
        var runtime = await _runtimeDetector.DetectAsync(useWsl, wslDistribution, wslExecutable, cancellationToken);
        var targetOpts = BuildTargetOptions(runtime, useWsl, wslDistribution, wslExecutable);

        try
        {
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOpts,
                ["image", "prune", "-f"],
                timeoutSeconds: PruneTimeoutSeconds);
            var result = await _processRunner.RunAsync(spec, cancellationToken);
            if (result.ExitCode != 0)
            {
                var err = FirstNonEmpty(result.StandardError, result.StandardOutput, $"exit code {result.ExitCode}");
                return new ToolchainActionResult(false, $"Failed to prune unused images: {err}");
            }

            var summary = string.IsNullOrWhiteSpace(result.StandardOutput)
                ? "Pruned unused dangling images."
                : result.StandardOutput.Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Last();
            return new ToolchainActionResult(true, summary);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to prune unused container images.");
            return new ToolchainActionResult(false, $"Failed to prune unused images: {ex.Message}");
        }
    }

    public async Task<ToolchainActionResult> ClearVolumeAsync(
        string volumeName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeName);
        var trimmed = volumeName.Trim();
        if (!IsManagedVolumeName(trimmed))
        {
            return new ToolchainActionResult(false, $"Refusing to remove non-managed volume '{trimmed}'.");
        }

        var (useWsl, wslDistribution, wslExecutable) = ResolveTargetEnvironment();
        var runtime = await _runtimeDetector.DetectAsync(useWsl, wslDistribution, wslExecutable, cancellationToken);
        var targetOpts = BuildTargetOptions(runtime, useWsl, wslDistribution, wslExecutable);

        try
        {
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOpts,
                ["volume", "rm", trimmed],
                timeoutSeconds: CliTimeoutSeconds);
            var result = await _processRunner.RunAsync(spec, cancellationToken);
            if (result.ExitCode != 0)
            {
                var err = FirstNonEmpty(result.StandardError, result.StandardOutput, $"exit code {result.ExitCode}");
                return new ToolchainActionResult(false, $"Failed to clear volume '{trimmed}': {err}");
            }

            return new ToolchainActionResult(true, $"Volume '{trimmed}' cleared.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to clear managed volume '{VolumeName}'.", trimmed);
            return new ToolchainActionResult(false, $"Failed to clear volume '{trimmed}': {ex.Message}");
        }
    }

    public async Task<ToolchainActionResult> ProvisionAgyAsync(CancellationToken cancellationToken = default)
    {
        var airGapped = _securityOptions.CurrentValue.AirGappedMode;
        if (airGapped)
        {
            return new ToolchainActionResult(
                false,
                "AirGappedMode is enabled. Provisioning or updating Antigravity ACP (agy) requires network access or pre-populating the ncf-acp-tools-{arch} volume offline.");
        }

        var (useWsl, wslDistribution, wslExecutable) = ResolveTargetEnvironment();
        var runtime = await _runtimeDetector.DetectAsync(useWsl, wslDistribution, wslExecutable, cancellationToken);

        try
        {
            var result = await _toolchainProvisioner.Acp.EnsureAgyProvisionedAsync(
                runtime,
                useWsl,
                wslDistribution,
                wslExecutable,
                airGappedMode: false,
                cancellationToken);

            return result.Succeeded
                ? new ToolchainActionResult(true, $"Provisioned agy ({result.Version ?? "ready"}) in {result.VolumeName}.")
                : new ToolchainActionResult(false, result.DiagnosticMessage ?? $"Failed to provision agy in {result.VolumeName}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to provision Antigravity ACP (agy).");
            return new ToolchainActionResult(false, $"Failed to provision agy: {ex.Message}");
        }
    }

    public async Task<ToolchainActionResult> ProvisionAndroidSdkAsync(CancellationToken cancellationToken = default)
    {
        var airGapped = _securityOptions.CurrentValue.AirGappedMode;
        if (airGapped)
        {
            return new ToolchainActionResult(
                false,
                "AirGappedMode is enabled. Provisioning the Android SDK requires network access or pre-populating the ncf-android-sdk-{arch} volume offline.");
        }

        var (useWsl, wslDistribution, wslExecutable) = ResolveTargetEnvironment();
        var runtime = await _runtimeDetector.DetectAsync(useWsl, wslDistribution, wslExecutable, cancellationToken);

        try
        {
            var result = await _toolchainProvisioner.AndroidSdk.EnsureAndroidSdkProvisionedAsync(
                runtime,
                useWsl,
                wslDistribution,
                wslExecutable,
                platform: null,
                apiLevels: null,
                bootstrapImageTag: null,
                airGappedMode: false,
                cancellationToken);

            if (!result.Succeeded)
            {
                return new ToolchainActionResult(
                    false,
                    result.DiagnosticMessage ?? $"Failed to provision Android SDK in {result.VolumeName}.");
            }

            var platforms = result.Status.InstalledPlatforms.Count > 0
                ? string.Join(", ", result.Status.InstalledPlatforms)
                : "ready";
            return new ToolchainActionResult(true, $"Provisioned Android SDK ({platforms}) in {result.VolumeName}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to provision Android SDK volume.");
            return new ToolchainActionResult(false, $"Failed to provision Android SDK: {ex.Message}");
        }
    }

    public Task<ToolchainActionResult> ReprovisionVolumeAsync(
        string volumeName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeName);
        var trimmed = volumeName.Trim();

        if (trimmed.StartsWith(ContainerExecutorOptions.AcpToolsVolumePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return ProvisionAgyAsync(cancellationToken);
        }

        if (trimmed.StartsWith(ContainerExecutorOptions.AndroidSdkVolumePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return ProvisionAndroidSdkAsync(cancellationToken);
        }

        return Task.FromResult(new ToolchainActionResult(
            false,
            $"Volume '{trimmed}' does not support automated re-provisioning."));
    }

    private (bool UseWsl, string? WslDistribution, string WslExecutable) ResolveTargetEnvironment()
    {
        var useWsl = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var wslExecutable = string.IsNullOrWhiteSpace(_executionOptions.WslExecutable)
            ? ContainerRuntimeDetector.DefaultWslExecutable
            : _executionOptions.WslExecutable.Trim();
        if (!useWsl)
        {
            return (false, null, wslExecutable);
        }

        var distro = !string.IsNullOrWhiteSpace(_executionOptions.DefaultWslDistribution)
            ? _executionOptions.DefaultWslDistribution.Trim()
            : _wslMetadataService.GetDefaultDistributionName();
        return (true, distro, wslExecutable);
    }

    private string FormatUserMappingStrategy(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string wslExecutable)
    {
        try
        {
            var resolved = _userIdentityResolver.ResolveUserIdentity(
                runtime,
                isRestrictedReadOnly: false,
                useWsl,
                wslDistribution,
                wslExecutable);

            if (string.IsNullOrWhiteSpace(resolved))
            {
                return runtime.IsRootless
                    ? "Omit --user (rootless daemon maps container root to host user)"
                    : "Runtime default";
            }

            return runtime.RuntimeFlavor switch
            {
                ContainerRuntimeFlavor.PodmanRootless => $"--user {resolved} (Podman rootless)",
                ContainerRuntimeFlavor.MacOsDockerDesktop or
                ContainerRuntimeFlavor.MacOsOrbStack or
                ContainerRuntimeFlavor.MacOsColima => $"--user {resolved} (macOS VM uid)",
                _ => $"--user {resolved} (host/WSL uid:gid match)"
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve host user identity strategy for runtime {Flavor}.", runtime.RuntimeFlavor);
            return $"Unavailable ({ex.Message})";
        }
    }

    private async Task<IReadOnlyList<ManagedImageInfo>> LoadImagesAsync(
        ContainerExecutorOptions targetOpts,
        ContainerRuntimeCapabilities runtime,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        var discovered = new Dictionary<string, (string ImageId, DateTimeOffset? CreatedAtUtc, string SizeDisplay)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOpts,
                ["image", "ls", "--format", ImageListFormat],
                timeoutSeconds: CliTimeoutSeconds);
            var result = await _processRunner.RunAsync(spec, cancellationToken);
            if (result.ExitCode != 0)
            {
                var err = FirstNonEmpty(result.StandardError, result.StandardOutput, $"exit code {result.ExitCode}");
                errors.Add($"Image listing failed: {err}");
            }
            else
            {
                ParseImageListOutput(result.StandardOutput, discovered);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list managed container images.");
            errors.Add($"Image listing error: {ex.Message}");
        }

        var items = new List<ManagedImageInfo>();
        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Base image
        items.Add(BuildCatalogImageInfo(ContainerStackImageBuilder.BaseImageTag, "Base", discovered, canBuild: true));
        seenTags.Add(ContainerStackImageBuilder.BaseImageTag);

        // Standard v7 stack images
        foreach (var stack in ManagedCatalogStacks)
        {
            var tag = $"ncf-agent-{stack}:{ContainerStackImageBuilder.StackImageVersionTag}";
            var workloads = string.Equals(stack, CodeStack.DotNet, StringComparison.OrdinalIgnoreCase) &&
                            discovered.ContainsKey(tag)
                ? await TryInspectDotnetWorkloadsAsync(targetOpts, runtime, tag, cancellationToken)
                : [];
            items.Add(BuildCatalogImageInfo(tag, $"Stack ({stack})", discovered, canBuild: true, workloads));
            seenTags.Add(tag);
        }

        // Any workspace-composed ncf-stack-* or alternate managed images present locally
        foreach (var kvp in discovered.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (seenTags.Contains(kvp.Key))
            {
                continue;
            }

            if (!kvp.Key.StartsWith(ComposedStackPrefix, StringComparison.OrdinalIgnoreCase) &&
                !_stackImageBuilder.IsManagedStackImage(kvp.Key))
            {
                continue;
            }

            var status = ComputeImageStatus(kvp.Value.CreatedAtUtc);
            var workloads = kvp.Key.Contains(CodeStack.DotNet, StringComparison.OrdinalIgnoreCase) ||
                            kvp.Key.StartsWith(ComposedStackPrefix, StringComparison.OrdinalIgnoreCase)
                ? await TryInspectDotnetWorkloadsAsync(targetOpts, runtime, kvp.Key, cancellationToken)
                : [];

            items.Add(new ManagedImageInfo(
                ImageTag: kvp.Key,
                Category: kvp.Key.StartsWith(ComposedStackPrefix, StringComparison.OrdinalIgnoreCase)
                    ? "Workspace Composed"
                    : "Managed",
                Status: status,
                DotnetWorkloads: workloads,
                CreatedAtUtc: kvp.Value.CreatedAtUtc,
                SizeDisplay: kvp.Value.SizeDisplay,
                ImageId: kvp.Value.ImageId,
                CanBuild: ContainerStackImageBuilder.TryBuildSpecForExplicitManagedImage(kvp.Key, runtime) != null,
                CanRemove: true));
        }

        return items;
    }

    private static ManagedImageInfo BuildCatalogImageInfo(
        string imageTag,
        string category,
        Dictionary<string, (string ImageId, DateTimeOffset? CreatedAtUtc, string SizeDisplay)> discovered,
        bool canBuild,
        IReadOnlyList<string>? dotnetWorkloads = null)
    {
        if (!discovered.TryGetValue(imageTag, out var info))
        {
            return new ManagedImageInfo(
                ImageTag: imageTag,
                Category: category,
                Status: ManagedImageStatus.NotBuilt,
                DotnetWorkloads: [],
                CreatedAtUtc: null,
                SizeDisplay: null,
                ImageId: null,
                CanBuild: canBuild,
                CanRemove: false);
        }

        return new ManagedImageInfo(
            ImageTag: imageTag,
            Category: category,
            Status: ComputeImageStatus(info.CreatedAtUtc),
            DotnetWorkloads: dotnetWorkloads ?? [],
            CreatedAtUtc: info.CreatedAtUtc,
            SizeDisplay: info.SizeDisplay,
            ImageId: info.ImageId,
            CanBuild: canBuild,
            CanRemove: true);
    }

    private static ManagedImageStatus ComputeImageStatus(DateTimeOffset? createdAtUtc)
    {
        if (createdAtUtc.HasValue && (DateTimeOffset.UtcNow - createdAtUtc.Value).TotalDays > ImageStaleThresholdDays)
        {
            return ManagedImageStatus.Stale;
        }

        return ManagedImageStatus.Ready;
    }

    private async Task<IReadOnlyList<string>> TryInspectDotnetWorkloadsAsync(
        ContainerExecutorOptions targetOpts,
        ContainerRuntimeCapabilities runtime,
        string imageTag,
        CancellationToken cancellationToken)
    {
        try
        {
            var args = new List<string> { "image", "inspect", "-f", "{{index .Config.Labels \"ncf.dotnet.workloads\"}}", imageTag };
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(targetOpts, args, timeoutSeconds: ProbeTimeoutSeconds);
            var result = await _processRunner.RunAsync(spec, cancellationToken);
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                return [];
            }

            var raw = result.StandardOutput.Trim();
            if (raw is "<no value>" or "null")
            {
                return [];
            }

            return raw.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(w => w, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to inspect .NET workload label on image '{ImageTag}'.", imageTag);
            return [];
        }
    }

    private async Task<IReadOnlyList<NamedVolumeInfo>> LoadVolumesAsync(
        ContainerExecutorOptions targetOpts,
        ContainerRuntimeCapabilities runtime,
        string? agyVersion,
        ContainerAndroidSdkStatus? androidStatus,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        var arch = ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture);
        HashSet<string>? existingVolumes = null;

        try
        {
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOpts,
                ["volume", "ls", "--format", "{{.Name}}"],
                timeoutSeconds: CliTimeoutSeconds);
            var result = await _processRunner.RunAsync(spec, cancellationToken);
            if (result.ExitCode != 0)
            {
                var err = FirstNonEmpty(result.StandardError, result.StandardOutput, $"exit code {result.ExitCode}");
                errors.Add($"Volume listing failed: {err}");
            }
            else
            {
                existingVolumes = result.StandardOutput
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list named container volumes.");
            errors.Add($"Volume listing error: {ex.Message}");
        }

        VolumeStatus GetStatus(string name) =>
            existingVolumes is null
                ? VolumeStatus.Unknown
                : (existingVolumes.Contains(name) ? VolumeStatus.Present : VolumeStatus.Missing);

        var acpVolumeName = _toolchainProvisioner.Acp.GetAcpToolsVolumeName(arch);
        var androidVolumeName = _toolchainProvisioner.AndroidSdk.GetAndroidSdkVolumeName(arch);
        var androidDetail = FormatAndroidSdkDetail(androidStatus);
        var volumes = new List<NamedVolumeInfo>
        {
            new(
                $"{ContainerExecutorOptions.PlaywrightVolumePrefix}{arch}",
                ContainerExecutorOptions.ContainerPlaywrightCachePath,
                "Toolchain",
                GetStatus($"{ContainerExecutorOptions.PlaywrightVolumePrefix}{arch}"),
                CanReprovision: false,
                Detail: "Browser binaries cache"),
            new(
                androidVolumeName,
                ContainerExecutorOptions.ContainerAndroidSdkPath,
                "Toolchain",
                GetStatus(androidVolumeName),
                CanReprovision: true,
                Detail: androidDetail),
            new(
                acpVolumeName,
                ContainerExecutorOptions.HostAgyContainerDirectory,
                "Toolchain",
                GetStatus(acpVolumeName),
                CanReprovision: true,
                Detail: string.IsNullOrWhiteSpace(agyVersion) ? "agy not provisioned" : $"agy {agyVersion}")
        };

        var showCacheVolumes = runtime.IsMacOs || _executionOptions.UseNamedVolumePackageCaches == true;
        var cacheSpecs = new (string Prefix, string ContainerPath, string Detail)[]
        {
            (ContainerExecutorOptions.NuGetCacheVolumePrefix, ContainerExecutorOptions.ContainerNuGetCachePath, "NuGet package cache"),
            (ContainerExecutorOptions.NpmCacheVolumePrefix, ContainerExecutorOptions.ContainerNpmCachePath, "npm cache"),
            (ContainerExecutorOptions.PnpmCacheVolumePrefix, ContainerExecutorOptions.ContainerPnpmStorePath, "pnpm store"),
            (ContainerExecutorOptions.UvCacheVolumePrefix, "/cache/uv", "uv Python cache"),
            (ContainerExecutorOptions.MavenCacheVolumePrefix, "/cache/m2", "Maven repository cache"),
            (ContainerExecutorOptions.CargoCacheVolumePrefix, ContainerExecutorOptions.ContainerCargoCachePath, "Cargo registry & git cache")
        };

        foreach (var (prefix, containerPath, detail) in cacheSpecs)
        {
            var volumeName = $"{prefix}{arch}";
            var status = GetStatus(volumeName);
            if (showCacheVolumes || status == VolumeStatus.Present)
            {
                volumes.Add(new NamedVolumeInfo(
                    volumeName,
                    containerPath,
                    "Package Cache",
                    status,
                    CanReprovision: false,
                    Detail: detail));
            }
        }

        return volumes;
    }

    private async Task<IReadOnlyList<ContainerCompanionToolStatus>> ProbeContainerCompanionToolsAsync(
        ContainerExecutorOptions targetOpts,
        ContainerRuntimeCapabilities runtime,
        IReadOnlyList<ManagedImageInfo> images,
        string? agyVersion,
        bool airGappedMode,
        CancellationToken cancellationToken)
    {
        var probeImage = images.FirstOrDefault(i =>
                string.Equals(i.ImageTag, ContainerStackImageBuilder.DotnetImageTag, StringComparison.OrdinalIgnoreCase) &&
                i.Status != ManagedImageStatus.NotBuilt)?.ImageTag
            ?? images.FirstOrDefault(i =>
                string.Equals(i.ImageTag, ContainerStackImageBuilder.BaseImageTag, StringComparison.OrdinalIgnoreCase) &&
                i.Status != ManagedImageStatus.NotBuilt)?.ImageTag
            ?? images.FirstOrDefault(i => i.Status != ManagedImageStatus.NotBuilt)?.ImageTag;

        var results = new List<ContainerCompanionToolStatus>();

        if (string.IsNullOrWhiteSpace(probeImage))
        {
            foreach (var (cmd, pkg) in ContainerCompanionTools)
            {
                results.Add(new ContainerCompanionToolStatus(
                    Command: cmd,
                    PackageId: pkg,
                    StatusLabel: "Image Not Built",
                    IsAvailable: false,
                    IsImageMissing: true,
                    Detail: $"Build {ContainerStackImageBuilder.BaseImageTag} or {ContainerStackImageBuilder.DotnetImageTag} to probe container tools."));
            }
        }
        else
        {
            var probeResults = await RunInContainerToolProbeAsync(targetOpts, runtime, probeImage, cancellationToken);
            foreach (var (cmd, pkg) in ContainerCompanionTools)
            {
                var foundPath = probeResults.GetValueOrDefault(cmd);
                var available = !string.IsNullOrWhiteSpace(foundPath);
                results.Add(new ContainerCompanionToolStatus(
                    Command: cmd,
                    PackageId: pkg,
                    StatusLabel: available ? "Installed" : "Tool Missing",
                    IsAvailable: available,
                    IsImageMissing: false,
                    Detail: available ? $"{foundPath} (in {probeImage})" : $"Not found on PATH inside {probeImage}"));
            }
        }

        var hasAgy = !string.IsNullOrWhiteSpace(agyVersion);
        var agyStatusLabel = hasAgy
            ? "Provisioned"
            : (string.IsNullOrWhiteSpace(probeImage) && !airGappedMode
                ? "Image Not Built"
                : (airGappedMode ? "Air-Gapped" : "Not Provisioned"));
        var agyDetail = hasAgy
            ? $"{ContainerExecutorOptions.HostAgyContainerBinaryPath} ({agyVersion})"
            : (airGappedMode
                ? "AirGappedMode is enabled; pre-populate the ncf-acp-tools volume offline."
                : $"Not provisioned in {_toolchainProvisioner.Acp.GetAcpToolsVolumeName(runtime.ContainerArchitecture)}.");

        results.Add(new ContainerCompanionToolStatus(
            Command: AgyCommand,
            PackageId: AgyPackageId,
            StatusLabel: agyStatusLabel,
            IsAvailable: hasAgy,
            IsImageMissing: !hasAgy && string.IsNullOrWhiteSpace(probeImage),
            Detail: agyDetail));

        return results;
    }

    private async Task<Dictionary<string, string>> RunInContainerToolProbeAsync(
        ContainerExecutorOptions targetOpts,
        ContainerRuntimeCapabilities runtime,
        string probeImage,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var args = new List<string> { "run", "--rm" };
        if (runtime.IsSelinuxEnforcing)
        {
            args.AddRange(["--security-opt", "label=disable"]);
        }

        var cmds = string.Join(' ', ContainerCompanionTools.Select(t => t.Command));
        args.Add(probeImage);
        args.AddRange(["sh", "-c", $"for c in {cmds}; do echo \"TOOL|$c|$(command -v \"$c\" 2>/dev/null || true)\"; done"]);

        try
        {
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(targetOpts, args, timeoutSeconds: ProbeTimeoutSeconds);
            var result = await _processRunner.RunAsync(spec, cancellationToken);
            if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                _logger.LogDebug("Container companion tool probe failed for {Image} (exit {ExitCode}): {Error}", probeImage, result.ExitCode, result.StandardError);
                return map;
            }

            foreach (var rawLine in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = rawLine.Split('|');
                if (parts.Length >= 3 && parts[0] == "TOOL")
                {
                    map[parts[1]] = parts[2].Trim();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Exception while probing companion tools inside '{Image}'.", probeImage);
        }

        return map;
    }

    internal static void ParseImageListOutput(
        string output,
        Dictionary<string, (string ImageId, DateTimeOffset? CreatedAtUtc, string SizeDisplay)> target)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return;
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split('|');
            if (parts.Length < 4)
            {
                continue;
            }

            var tag = parts[0].Trim();
            if (string.IsNullOrWhiteSpace(tag) || tag.Contains("<none>", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var imageId = parts[1].Trim();
            var createdRaw = parts[2].Trim();
            var size = parts[3].Trim();

            DateTimeOffset? createdAt = null;
            if (DateTimeOffset.TryParse(createdRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDto))
            {
                createdAt = parsedDto.ToUniversalTime();
            }
            else if (createdRaw.Length >= 19 &&
                     DateTimeOffset.TryParseExact(
                         createdRaw[..19],
                         "yyyy-MM-dd HH:mm:ss",
                         CultureInfo.InvariantCulture,
                         DateTimeStyles.AssumeUniversal,
                         out var parsedPrefix))
            {
                createdAt = parsedPrefix.ToUniversalTime();
            }

            target[tag] = (imageId, createdAt, size);
        }
    }

    private static readonly string[] ManagedVolumePrefixes =
    [
        ContainerExecutorOptions.PlaywrightVolumePrefix,
        ContainerExecutorOptions.AndroidSdkVolumePrefix,
        ContainerExecutorOptions.AcpToolsVolumePrefix,
        ContainerExecutorOptions.NuGetCacheVolumePrefix,
        ContainerExecutorOptions.NpmCacheVolumePrefix,
        ContainerExecutorOptions.PnpmCacheVolumePrefix,
        ContainerExecutorOptions.UvCacheVolumePrefix,
        ContainerExecutorOptions.MavenCacheVolumePrefix,
        ContainerExecutorOptions.CargoCacheVolumePrefix
    ];

    private static readonly System.Text.RegularExpressions.Regex VolumeSuffixRegex =
        new(@"\A[a-zA-Z0-9][a-zA-Z0-9._-]*\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsManagedVolumeName(string volumeName)
    {
        foreach (var prefix in ManagedVolumePrefixes)
        {
            if (volumeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var suffix = volumeName[prefix.Length..];
                return VolumeSuffixRegex.IsMatch(suffix);
            }
        }

        return false;
    }

    private static string FormatAndroidSdkDetail(ContainerAndroidSdkStatus? status)
    {
        if (status is null)
        {
            return "Android SDK & platform tools";
        }

        if (status.IsReady)
        {
            var plats = status.InstalledPlatforms.Count > 0
                ? string.Join(", ", status.InstalledPlatforms)
                : "none";
            return $"cmdline-tools ✓ · platform-tools ✓ · platforms: {plats} · licenses ✓";
        }

        var parts = new List<string>
        {
            $"cmdline-tools {(status.HasCmdlineTools ? "✓" : "✗")}",
            $"platform-tools {(status.HasPlatformTools ? "✓" : "✗")}",
            status.InstalledPlatforms.Count > 0
                ? $"platforms: {string.Join(", ", status.InstalledPlatforms)}"
                : "platforms: none",
            $"licenses {(status.HasAcceptedLicenses ? "✓" : "✗")}"
        };
        return string.Join(" · ", parts);
    }

    private static ContainerExecutorOptions BuildTargetOptions(
        ContainerRuntimeCapabilities runtime,
        bool useWsl,
        string? wslDistribution,
        string wslExecutable) =>
        new()
        {
            ShellExecutable = string.IsNullOrWhiteSpace(runtime.ContainerCliExecutable)
                ? ContainerRuntimeDetector.DefaultDockerCli
                : runtime.ContainerCliExecutable,
            UseWsl = useWsl,
            WslDistribution = wslDistribution,
            WslExecutable = wslExecutable
        };

    private static string FirstNonEmpty(string? a, string? b, string fallback) =>
        !string.IsNullOrWhiteSpace(a) ? a.Trim() : (!string.IsNullOrWhiteSpace(b) ? b.Trim() : fallback);
}
