using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class Step1168CacheIsolationAndToolAllowlistTests
{
    private const string MountInspectFormat = "{{range .Mounts}}{{.Type}}={{.Destination}}={{if eq .Type \"volume\"}}{{.Name}}{{else}}{{.Source}}{{end}}={{.RW}};{{end}}";
    private const string TmpfsInspectFormat = "{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}";
    private const string EnvInspectFormat = "{{range .Config.Env}}{{.}}\n{{end}}";

    [Fact]
    public async Task DotNetCliHome_IsEmittedInDockerArgs_Preamble_AndVerifiedInDrift()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1168-cli-home",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = false
        };

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
        Assert.Contains($"{DotNetCliEnvironmentConstants.CliHomeEnvVar}={ContainerExecutorOptions.ContainerDotNetCliHomePath}", args);

        var preamble = await CapturePreambleAsync(options);
        Assert.Contains($"export {DotNetCliEnvironmentConstants.CliHomeEnvVar}=\"{ContainerExecutorOptions.ContainerDotNetCliHomePath}\"", preamble);
        Assert.Contains($"mkdir -p \"{ContainerExecutorOptions.ContainerDotNetCliHomePath}/.dotnet\"", preamble);

        var mountsOut = FormatMounts(ContainerMountAndDriftBuilder.BuildVolumeMounts(options));

        // Missing DOTNET_CLI_HOME triggers drift
        var missingDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, tmpfsOut: string.Empty, envOut: string.Empty).Object,
            options);
        Assert.NotNull(missingDrift);
        Assert.Contains($"{DotNetCliEnvironmentConstants.CliHomeEnvVar}='{ContainerExecutorOptions.ContainerDotNetCliHomePath}'", missingDrift);

        // Wrong DOTNET_CLI_HOME triggers drift
        var wrongDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, tmpfsOut: string.Empty, envOut: $"{DotNetCliEnvironmentConstants.CliHomeEnvVar}=/ncf-home\n").Object,
            options);
        Assert.NotNull(wrongDrift);
        Assert.Contains($"{DotNetCliEnvironmentConstants.CliHomeEnvVar}='{ContainerExecutorOptions.ContainerDotNetCliHomePath}'", wrongDrift);

        // Matching DOTNET_CLI_HOME passes cleanly
        var clean = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, tmpfsOut: string.Empty, envOut: $"{DotNetCliEnvironmentConstants.CliHomeEnvVar}={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n").Object,
            options);
        Assert.Null(clean);
    }

    [Fact]
    public async Task AllowedDotnetTools_Null_Empty_AndAllowlist_ControlMasksPathAndPreamble()
    {
        // 1. null => unrestricted (unchanged)
        var unrestricted = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = true,
            AllowedDotnetTools = null,
            MountPackageCaches = false
        };
        var unrestrictedPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(unrestricted).Split(':');
        Assert.Contains(ContainerExecutorOptions.HostDotnetToolsContainerPath, unrestrictedPath);
        Assert.Contains($"{ContainerExecutorOptions.ContainerHomePath}/.dotnet/tools", unrestrictedPath);
        Assert.Contains("/root/.dotnet/tools", unrestrictedPath);
        Assert.DoesNotContain(ContainerExecutorOptions.AllowedDotnetToolsContainerPath, unrestrictedPath);
        Assert.DoesNotContain("--tmpfs", ContainerMountAndDriftBuilder.BuildDockerRunArgs(unrestricted));
        var unrestrictedPreamble = await CapturePreambleAsync(unrestricted);
        Assert.DoesNotContain(ContainerExecutorOptions.AllowedDotnetToolsContainerPath, unrestrictedPreamble);

        // 2. [] => full mask on /opt/ncf-dotnet-tools and all dotnet-tools dirs omitted from PATH
        var emptyAllowlist = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = true,
            AllowedDotnetTools = [],
            MountPackageCaches = false
        };
        var emptyPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(emptyAllowlist).Split(':');
        Assert.DoesNotContain(ContainerExecutorOptions.HostDotnetToolsContainerPath, emptyPath);
        Assert.DoesNotContain(ContainerExecutorOptions.AllowedDotnetToolsContainerPath, emptyPath);
        Assert.DoesNotContain($"{ContainerExecutorOptions.ContainerHomePath}/.dotnet/tools", emptyPath);
        Assert.DoesNotContain("/root/.dotnet/tools", emptyPath);
        var emptyArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(emptyAllowlist);
        Assert.Contains($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}:ro,noexec,nosuid,size=1m", emptyArgs);

        // 3. Partial allowlist (with case-insensitive deduplication) => mask excluded .store/<pkg-id>, symlink allowed tools
        var allowlisted = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = true,
            AllowedDotnetTools = ["csnav", "CSNAV", "codecondenser", "mdfetch"],
            MountPackageCaches = false
        };
        var allowlistedPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(allowlisted).Split(':');
        Assert.Contains(ContainerExecutorOptions.AllowedDotnetToolsContainerPath, allowlistedPath);
        Assert.DoesNotContain(ContainerExecutorOptions.HostDotnetToolsContainerPath, allowlistedPath);
        Assert.DoesNotContain($"{ContainerExecutorOptions.ContainerHomePath}/.dotnet/tools", allowlistedPath);
        Assert.DoesNotContain("/root/.dotnet/tools", allowlistedPath);

        var allowlistedArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(allowlisted);
        var tmpfsValues = GetFlagValues(allowlistedArgs, "--tmpfs");
        Assert.Equal(2, tmpfsValues.Count);
        Assert.Contains($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/nightcodeforge.cli:ro,noexec,nosuid,size=1m", tmpfsValues);
        Assert.Contains($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/microsoft.cst.devskim.cli:ro,noexec,nosuid,size=1m", tmpfsValues);

        var preamble = await CapturePreambleAsync(allowlisted);
        Assert.Contains($"rm -rf \"{ContainerExecutorOptions.AllowedDotnetToolsContainerPath}\" && mkdir -p \"{ContainerExecutorOptions.AllowedDotnetToolsContainerPath}\"", preamble);
        Assert.Contains($"[ -x \"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/csnav\" ] && ln -sf \"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/csnav\" \"{ContainerExecutorOptions.AllowedDotnetToolsContainerPath}/csnav\" || true", preamble);
        Assert.Contains($"[ -x \"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/codecondenser\" ] && ln -sf \"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/codecondenser\" \"{ContainerExecutorOptions.AllowedDotnetToolsContainerPath}/codecondenser\" || true", preamble);
        Assert.Contains($"[ -x \"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/mdfetch\" ] && ln -sf \"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/mdfetch\" \"{ContainerExecutorOptions.AllowedDotnetToolsContainerPath}/mdfetch\" || true", preamble);
        Assert.DoesNotContain($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/ncf\"", preamble);
        Assert.DoesNotContain($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/{SecurityConstants.DevSkimToolCommand}\"", preamble);
        Assert.Equal(1, CountOccurrences(preamble, $"ln -sf \"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/csnav\""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../evil")]
    [InlineData("csnav;rm")]
    [InlineData("-flag")]
    [InlineData("a/b")]
    public async Task AllowedDotnetTools_InvalidToolName_ThrowsArgumentException(string invalidTool)
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = true,
            AllowedDotnetTools = [invalidTool],
            MountPackageCaches = false
        };

        Assert.Throws<ArgumentException>(() => ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(options));
        Assert.Throws<ArgumentException>(() => ContainerMountAndDriftBuilder.BuildDockerRunArgs(options));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ContainerMountAndDriftBuilder.DetectContainerDriftAsync(CreateDriftRunner(string.Empty, string.Empty, string.Empty).Object, options));
        await Assert.ThrowsAsync<ArgumentException>(() => CapturePreambleAsync(options));
    }

    [Fact]
    public void AllowedDotnetTools_RestrictedReadOnly_MasksOnlyStoreDirsKnownToExistInStackSpec()
    {
        var baseSpec = new ContainerStackImageSpec(
            ImageTag: "ncf-agent-base:v7",
            Stacks: [],
            SdkVersions: new Dictionary<string, string>(),
            DotnetWorkloads: [],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: "linux/amd64",
            TargetArchitecture: "amd64",
            CustomDockerfilePath: null,
            IsBaseImage: true,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>());

        var baseOptions = new ContainerExecutorOptions
        {
            ContainerImage = baseSpec.ImageTag,
            ResolvedStackImageSpec = baseSpec,
            HostWorkspacePath = "/tmp/bench-wks",
            IsRestrictedReadOnly = true,
            MountHostDotnetTools = true,
            AllowedDotnetTools = ["csnav"],
            MountPackageCaches = false
        };
        Assert.DoesNotContain(
            GetFlagValues(ContainerMountAndDriftBuilder.BuildDockerRunArgs(baseOptions), "--tmpfs"),
            v => v.StartsWith(ContainerExecutorOptions.HostDotnetToolsContainerPath, StringComparison.Ordinal));

        var pythonSpec = baseSpec with
        {
            ImageTag = "ncf-stack-python:v7",
            IsBaseImage = false,
            Stacks = [CodeStack.Python]
        };
        var pythonOptions = new ContainerExecutorOptions
        {
            ContainerImage = pythonSpec.ImageTag,
            ResolvedStackImageSpec = pythonSpec,
            HostWorkspacePath = "/tmp/bench-wks",
            IsRestrictedReadOnly = true,
            MountHostDotnetTools = true,
            AllowedDotnetTools = ["csnav"],
            MountPackageCaches = false
        };
        var pythonToolTmpfs = GetFlagValues(ContainerMountAndDriftBuilder.BuildDockerRunArgs(pythonOptions), "--tmpfs")
            .Where(v => v.StartsWith(ContainerExecutorOptions.HostDotnetToolsContainerPath, StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, pythonToolTmpfs.Count);
        Assert.Contains(pythonToolTmpfs, v => v.StartsWith($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/pmad.markdownfetch:ro"));
        Assert.Contains(pythonToolTmpfs, v => v.StartsWith($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/microsoft.cst.devskim.cli:ro"));

        var dotnetSpec = baseSpec with
        {
            ImageTag = "ncf-agent-dotnet:v7",
            IsBaseImage = false,
            Stacks = [CodeStack.DotNet]
        };
        var dotnetOptions = new ContainerExecutorOptions
        {
            ContainerImage = dotnetSpec.ImageTag,
            ResolvedStackImageSpec = dotnetSpec,
            HostWorkspacePath = "/tmp/bench-wks",
            IsRestrictedReadOnly = true,
            MountHostDotnetTools = true,
            AllowedDotnetTools = ["csnav"],
            MountPackageCaches = false
        };
        var dotnetToolTmpfs = GetFlagValues(ContainerMountAndDriftBuilder.BuildDockerRunArgs(dotnetOptions), "--tmpfs")
            .Where(v => v.StartsWith(ContainerExecutorOptions.HostDotnetToolsContainerPath, StringComparison.Ordinal))
            .ToList();
        Assert.Equal(4, dotnetToolTmpfs.Count);
        Assert.Contains(dotnetToolTmpfs, v => v.StartsWith($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/nightcodeforge.cli:ro"));
        Assert.Contains(dotnetToolTmpfs, v => v.StartsWith($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/pmad.markdownfetch:ro"));
        Assert.Contains(dotnetToolTmpfs, v => v.StartsWith($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/pmad.codecondenser:ro"));
        Assert.Contains(dotnetToolTmpfs, v => v.StartsWith($"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/microsoft.cst.devskim.cli:ro"));
    }

    [Fact]
    public async Task DetectContainerDrift_ValidatesMissingAndStaleDotnetToolMasksSymmetrically()
    {
        var allowlisted = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1168-masks",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = true,
            AllowedDotnetTools = ["csnav", "codecondenser", "mdfetch", SecurityConstants.DevSkimToolCommand],
            MountPackageCaches = false
        };
        var mountsOut = FormatMounts(ContainerMountAndDriftBuilder.BuildVolumeMounts(allowlisted));
        var validEnv = $"{DotNetCliEnvironmentConstants.CliHomeEnvVar}={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n";
        var ncfMask = $"{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/nightcodeforge.cli=ro,noexec,nosuid,size=1m;";

        // Valid
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, ncfMask, validEnv).Object, allowlisted));

        // Missing required .store/nightcodeforge.cli mask
        var missingDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, string.Empty, validEnv).Object, allowlisted);
        Assert.NotNull(missingDrift);
        Assert.Contains(".store/nightcodeforge.cli (missing ro tmpfs mask)", missingDrift);

        // Stale root /opt/ncf-dotnet-tools mask
        var staleRootDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, $"{ncfMask}{ContainerExecutorOptions.HostDotnetToolsContainerPath}=ro,noexec,nosuid,size=1m;", validEnv).Object,
            allowlisted);
        Assert.NotNull(staleRootDrift);
        Assert.Contains($"{ContainerExecutorOptions.HostDotnetToolsContainerPath} (stale tmpfs mask)", staleRootDrift);

        // Stale .store/pmad.csharpnav mask when csnav is allowlisted
        var staleStoreDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, $"{ncfMask}{ContainerExecutorOptions.HostDotnetToolsContainerPath}/.store/pmad.csharpnav=ro,noexec,nosuid,size=1m;", validEnv).Object,
            allowlisted);
        Assert.NotNull(staleStoreDrift);
        Assert.Contains(".store/pmad.csharpnav (stale tmpfs mask)", staleStoreDrift);

        // Stale .store/nightcodeforge.cli mask when switched back to unrestricted
        var unrestricted = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1168-masks",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountHostDotnetTools = true,
            AllowedDotnetTools = null,
            MountPackageCaches = false
        };
        var staleUnrestrictedDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, ncfMask, validEnv).Object, unrestricted);
        Assert.NotNull(staleUnrestrictedDrift);
        Assert.Contains(".store/nightcodeforge.cli (stale tmpfs mask)", staleUnrestrictedDrift);
    }

    [Fact]
    public void PackageCacheOverrides_WinOverNamedVolumes_AndReadOnlyFlagsPropagate()
    {
        var overrides = new PackageCacheOverrides(
            NugetPackageCachePath: "/tmp/iso-cache/nuget",
            NpmCachePath: "/tmp/iso-cache/npm",
            PnpmCachePath: "/tmp/iso-cache/pnpm",
            UvCachePath: "/tmp/iso-cache/uv",
            MavenCachePath: "/tmp/iso-cache/m2",
            CargoCachePath: "/tmp/iso-cache/cargo");

        var onlineRoOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            RuntimeFlavor = ContainerRuntimeFlavor.MacOsOrbStack,
            UseNamedVolumePackageCaches = true,
            MountPackageCaches = true,
            DisableNetwork = false,
            IsRestrictedReadOnly = false,
            PackageCacheOverrides = overrides,
            ReadOnlyPackageCaches = true
        };

        var onlineRoMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(onlineRoOptions);
        Assert.Contains(onlineRoMounts, m => m.Kind == ContainerMountKind.Bind && m.HostPath == "/tmp/iso-cache/nuget" && m.ContainerPath == "/cache/nuget" && m.IsReadOnly);
        Assert.Contains(onlineRoMounts, m => m.Kind == ContainerMountKind.Bind && m.HostPath == "/tmp/iso-cache/npm" && m.ContainerPath == "/cache/npm" && m.IsReadOnly);
        Assert.Contains(onlineRoMounts, m => m.Kind == ContainerMountKind.Bind && m.HostPath == "/tmp/iso-cache/pnpm" && m.ContainerPath == "/cache/pnpm" && m.IsReadOnly);
        Assert.Contains(onlineRoMounts, m => m.Kind == ContainerMountKind.Bind && m.HostPath == "/tmp/iso-cache/uv" && m.ContainerPath == "/cache/uv" && m.IsReadOnly);
        Assert.Contains(onlineRoMounts, m => m.Kind == ContainerMountKind.Bind && m.HostPath == "/tmp/iso-cache/m2" && m.ContainerPath == "/cache/m2" && m.IsReadOnly);
        Assert.Contains(onlineRoMounts, m => m.Kind == ContainerMountKind.Bind && m.HostPath == "/tmp/iso-cache/cargo" && m.ContainerPath == "/cache/cargo" && m.IsReadOnly);
        Assert.Contains(onlineRoMounts, m => m.Kind == ContainerMountKind.NamedVolume && m.ContainerPath == "/cache/ms-playwright" && m.IsReadOnly);

        var offlineRoOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            UseNamedVolumePackageCaches = true,
            MountPackageCaches = true,
            DisableNetwork = true,
            IsRestrictedReadOnly = false,
            PackageCacheOverrides = overrides,
            ReadOnlyPackageCaches = true
        };
        var offlineRoMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(offlineRoOptions);
        Assert.DoesNotContain(offlineRoMounts, m => m.ContainerPath == "/cache/npm");
        Assert.Contains(offlineRoMounts, m => m.Kind == ContainerMountKind.Bind && m.HostPath == "/tmp/iso-cache/nuget" && m.ContainerPath == "/cache/nuget" && m.IsReadOnly);

        var rwOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/tmp/bench-wks",
            UseNamedVolumePackageCaches = true,
            MountPackageCaches = true,
            DisableNetwork = false,
            IsRestrictedReadOnly = false,
            PackageCacheOverrides = overrides,
            ReadOnlyPackageCaches = false
        };
        var rwMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(rwOptions);
        Assert.Contains(rwMounts, m => m.ContainerPath == "/cache/nuget" && !m.IsReadOnly);
        Assert.Contains(rwMounts, m => m.ContainerPath == "/cache/cargo" && !m.IsReadOnly);
        Assert.Contains(rwMounts, m => m.ContainerPath == "/cache/ms-playwright" && !m.IsReadOnly);
    }

    [Fact]
    public async Task CargoHomeOverride_EmittedWhenDefaultCargoCachePathIsNull()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1168-cargo",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = true,
            NugetPackageCachePath = null,
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            CargoCachePath = null,
            PackageCacheOverrides = new PackageCacheOverrides(CargoCachePath: "/tmp/iso-cargo")
        };

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
        Assert.Contains($"{ContainerExecutorOptions.CargoHomeEnvVarName}={ContainerExecutorOptions.ContainerCargoCachePath}", args);

        var preamble = await CapturePreambleAsync(options);
        Assert.Contains($"export {ContainerExecutorOptions.CargoHomeEnvVarName}=\"{ContainerExecutorOptions.ContainerCargoCachePath}\"", preamble);

        var mountsOut = FormatMounts(ContainerMountAndDriftBuilder.BuildVolumeMounts(options));
        var missingCargoDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, string.Empty, $"{DotNetCliEnvironmentConstants.CliHomeEnvVar}={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n").Object,
            options);
        Assert.NotNull(missingCargoDrift);
        Assert.Contains("CARGO_HOME='/cache/cargo'", missingCargoDrift);
    }

    [Fact]
    public async Task EvaluateMountDrift_DetectsCacheReadOnlyFlip_VolumeToBind_AndSourceSwap()
    {
        var isolatedNuget = "/tmp/iso-cache/nuget";
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1168-cache-drift",
            ContainerImage = "alpine",
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = true,
            NugetPackageCachePath = "/home/user/.nuget/packages",
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            CargoCachePath = null,
            PackageCacheOverrides = new PackageCacheOverrides(NugetPackageCachePath: isolatedNuget),
            ReadOnlyPackageCaches = true
        };

        var expectedMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        var validEnv = $"{DotNetCliEnvironmentConstants.CliHomeEnvVar}={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n" +
                       $"{ContainerExecutorOptions.NpmCacheEnvVarName}={ContainerExecutorOptions.ContainerNpmCachePath}\n";

        // 1. Clean match
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(FormatMounts(expectedMounts), string.Empty, validEnv, image: "alpine").Object, options));

        // 2. :rw vs :ro flip
        var rwMountsOut = string.Concat(expectedMounts.Select(m =>
            $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(m.ContainerPath == "/cache/nuget" ? "true" : (!m.IsReadOnly).ToString().ToLowerInvariant())};"));
        var rwDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(rwMountsOut, string.Empty, validEnv, image: "alpine").Object, options);
        Assert.NotNull(rwDrift);
        Assert.Contains("/cache/nuget (expected ro)", rwDrift);

        // 3. volume -> bind transition
        var volumeNugetOut = string.Concat(expectedMounts.Select(m =>
            m.ContainerPath == "/cache/nuget"
                ? "volume=/cache/nuget=ncf-cache-nuget-amd64=false;"
                : $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
        var volDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(volumeNugetOut, string.Empty, validEnv, image: "alpine").Object, options);
        Assert.NotNull(volDrift);
        Assert.Contains("/cache/nuget (expected bind", volDrift);

        // 4. bind source path swap (shared ~/.nuget/packages vs isolated override)
        var swappedNugetOut = string.Concat(expectedMounts.Select(m =>
            m.ContainerPath == "/cache/nuget"
                ? "bind=/cache/nuget=/home/user/.nuget/packages=false;"
                : $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
        var swapDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(swappedNugetOut, string.Empty, validEnv, image: "alpine").Object, options);
        Assert.NotNull(swapDrift);
        Assert.Contains($"/cache/nuget (source '/home/user/.nuget/packages' vs '{isolatedNuget}')", swapDrift);
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_ForwardsOptions_PreCreatesOverriddenDirs_AndSuppressesNuGetFallback()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-step1168-{Guid.NewGuid():N}");
        var fakeProfile = Path.Combine(tempRoot, "profile");
        var fakeSharedNuget = Path.Combine(fakeProfile, ".nuget", "packages");
        var isoNuget = Path.Combine(tempRoot, "iso-nuget");
        var isoCargo = Path.Combine(tempRoot, "iso-cargo");
        var workspaceDir = Path.Combine(tempRoot, "wks");
        Directory.CreateDirectory(fakeSharedNuget);
        Directory.CreateDirectory(workspaceDir);

        try
        {
            var processRunner = new Mock<IProcessRunner>();
            processRunner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
            processRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
                .Returns(new ProcessExecutionResult(0, "1000:1000\n", string.Empty));

            var pathResolver = new Mock<IWorkspacePathResolver>();
            pathResolver.Setup(p => p.GetWslDistributionName()).Returns("Ubuntu");
            pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
            pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string>())).Returns<string, string>((p, _) => p);

            var runtimeDetector = new Mock<IContainerRuntimeDetector>();
            runtimeDetector.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContainerRuntimeCapabilities(
                    ContainerRuntimeFlavor.DockerRootfulLinux,
                    "docker",
                    ContainerRuntimeDetector.ArchAmd64,
                    IsRootless: false,
                    IsSelinuxEnforcing: false));

            var stackImageBuilder = new Mock<IContainerStackImageBuilder>();
            stackImageBuilder.Setup(b => b.IsManagedStackImage(It.IsAny<string?>())).Returns(false);

            var identityResolver = new Mock<IHostUserIdentityResolver>();
            identityResolver.Setup(i => i.ResolveUserIdentity(
                It.IsAny<ContainerRuntimeCapabilities>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string>()))
                .Returns("1000:1000");

            var factory = new ContainerEnvironmentFactory(
                processRunner.Object,
                Options.Create(new ExecutionEnvironmentProviderOptions { UseNamedVolumePackageCaches = true }),
                NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions())),
                pathResolver.Object,
                runtimeDetector.Object,
                stackImageBuilder.Object,
                Mock.Of<IContainerToolchainProvisioner>(),
                identityResolver.Object,
                Mock.Of<IOperationsTelemetryService>(),
                NullLogger<NightCodeForgeContainerExecutor>.Instance)
            {
                IsWindowsOverride = true,
                WindowsUserProfileDirectoryOverride = fakeProfile,
                SanitizedNuGetConfigDirectoryOverride = Path.Combine(tempRoot, "sanitized")
            };

            var overrides = new PackageCacheOverrides(
                NugetPackageCachePath: isoNuget,
                CargoCachePath: isoCargo);
            var scope = new SandboxScopeDescriptor(
                scopeKind: SandboxScopeKind.WorkspaceClone,
                executionMode: ExecutionMode.ContainerSandbox,
                securityTier: SandboxSecurityTier.Standard,
                mountTable: SandboxMountTable.ForWorkspace(workspaceDir),
                containerImage: "alpine",
                hostWorkspacePath: workspaceDir,
                allowedDotnetTools: ["csnav", "mdfetch"],
                packageCacheOverrides: overrides,
                readOnlyPackageCaches: true);

            // 1. Overridden NuGet cache suppresses Windows/WSL /cache/nuget-fallback mount
            var env = (NightCodeForgeContainerExecutor)await factory.CreateContainerEnvironmentAsync(scope);
            Assert.Equal(["csnav", "mdfetch"], env.Options.AllowedDotnetTools);
            Assert.Equal(overrides, env.Options.PackageCacheOverrides);
            Assert.True(env.Options.ReadOnlyPackageCaches);
            Assert.Null(env.Options.NugetFallbackPackagesPath);

            // 2. Native host pre-creation creates overridden cache dirs even with ReadOnlyPackageCaches=true and UseNamedVolumePackageCaches=true
            await factory.EnsureHostPackageCacheDirectoriesOnceAsync(new ContainerExecutorOptions
            {
                UseWsl = false,
                UseNamedVolumePackageCaches = true,
                MountPackageCaches = true,
                ReadOnlyPackageCaches = true,
                NugetPackageCachePath = null,
                NpmCachePath = null,
                PnpmCachePath = null,
                UvCachePath = null,
                MavenCachePath = null,
                CargoCachePath = null,
                PackageCacheOverrides = overrides
            });
            Assert.True(Directory.Exists(isoNuget));
            Assert.True(Directory.Exists(isoCargo));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExtraPathDirectories_And_ExtraEnvironmentVariables_AreEmittedForwardedAndDriftChecked()
    {
        var extraPaths = new[] { "/workspace/task-1/.venv/bin", "/workspace/task-1/node_modules/.ncf-bench-pm/bin" };
        var extraEnv = new Dictionary<string, string>
        {
            ["PIP_NO_INDEX"] = "1",
            ["CARGO_NET_OFFLINE"] = "true",
            ["QUOTED_VAL"] = "hello 'world' $HOME"
        };

        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1168-extra-env",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = false,
            ExtraPathDirectories = extraPaths.ToList(),
            ExtraEnvironmentVariables = extraEnv
        };

        var pathParts = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(options).Split(':');
        Assert.Equal("/workspace/task-1/.venv/bin", pathParts[0]);
        Assert.Equal("/workspace/task-1/node_modules/.ncf-bench-pm/bin", pathParts[1]);

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
        Assert.Contains("PIP_NO_INDEX=1", args);
        Assert.Contains("CARGO_NET_OFFLINE=true", args);
        Assert.Contains("QUOTED_VAL=hello 'world' $HOME", args);

        var preamble = await CapturePreambleAsync(options);
        Assert.Contains("export PIP_NO_INDEX='1'", preamble);
        Assert.Contains("export CARGO_NET_OFFLINE='true'", preamble);
        Assert.Contains("export QUOTED_VAL='hello '\\''world'\\'' $HOME'", preamble);

        var mountsOut = FormatMounts(ContainerMountAndDriftBuilder.BuildVolumeMounts(options));
        var baseEnv = $"{DotNetCliEnvironmentConstants.CliHomeEnvVar}={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n";

        var missingDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, string.Empty, baseEnv + "PIP_NO_INDEX=1\nCARGO_NET_OFFLINE=true\n").Object,
            options);
        Assert.NotNull(missingDrift);
        Assert.Contains("QUOTED_VAL='hello 'world' $HOME'", missingDrift);

        var matchingEnv = baseEnv +
                          "PIP_NO_INDEX=1\n" +
                          "CARGO_NET_OFFLINE=true\n" +
                          "QUOTED_VAL=hello 'world' $HOME\n";
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateDriftRunner(mountsOut, string.Empty, matchingEnv).Object,
            options));

        // Verify ContainerEnvironmentFactory forwards ExtraPathDirectories and ExtraEnvironmentVariables
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-step1168-fwd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var processRunner = new Mock<IProcessRunner>();
            processRunner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
            processRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
                .Returns(new ProcessExecutionResult(0, "1000:1000\n", string.Empty));

            var pathResolver = new Mock<IWorkspacePathResolver>();
            pathResolver.Setup(p => p.GetWslDistributionName()).Returns("Ubuntu");
            pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
            pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string>())).Returns<string, string>((p, _) => p);

            var runtimeDetector = new Mock<IContainerRuntimeDetector>();
            runtimeDetector.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContainerRuntimeCapabilities(
                    ContainerRuntimeFlavor.DockerRootfulLinux,
                    "docker",
                    ContainerRuntimeDetector.ArchAmd64,
                    IsRootless: false,
                    IsSelinuxEnforcing: false));

            var stackImageBuilder = new Mock<IContainerStackImageBuilder>();
            stackImageBuilder.Setup(b => b.IsManagedStackImage(It.IsAny<string?>())).Returns(false);

            var identityResolver = new Mock<IHostUserIdentityResolver>();
            identityResolver.Setup(i => i.ResolveUserIdentity(
                It.IsAny<ContainerRuntimeCapabilities>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string>()))
                .Returns("1000:1000");

            var factory = new ContainerEnvironmentFactory(
                processRunner.Object,
                Options.Create(new ExecutionEnvironmentProviderOptions()),
                NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions())),
                pathResolver.Object,
                runtimeDetector.Object,
                stackImageBuilder.Object,
                Mock.Of<IContainerToolchainProvisioner>(),
                identityResolver.Object,
                Mock.Of<IOperationsTelemetryService>(),
                NullLogger<NightCodeForgeContainerExecutor>.Instance)
            {
                IsWindowsOverride = false,
                SanitizedNuGetConfigDirectoryOverride = Path.Combine(tempRoot, "sanitized")
            };

            var scope = new SandboxScopeDescriptor(
                scopeKind: SandboxScopeKind.WorkspaceClone,
                executionMode: ExecutionMode.ContainerSandbox,
                securityTier: SandboxSecurityTier.Standard,
                mountTable: SandboxMountTable.ForWorkspace(tempRoot),
                containerImage: "alpine",
                hostWorkspacePath: tempRoot,
                extraPathDirectories: ["/workspace/.venv/bin", "  "],
                extraEnvironmentVariables: extraEnv,
                mountAcpHostPaths: false);

            var env = (NightCodeForgeContainerExecutor)await factory.CreateContainerEnvironmentAsync(scope);
            Assert.Equal(["/workspace/.venv/bin"], env.Options.ExtraPathDirectories);
            Assert.Equal(extraEnv, env.Options.ExtraEnvironmentVariables);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("", "val")]
    [InlineData("1ABC", "val")]
    [InlineData("BAD-KEY", "val")]
    [InlineData("KEY\n", "val")]
    [InlineData("KEY", "line1\nline2")]
    [InlineData("KEY", "line1\rline2")]
    [InlineData("KEY", "nul\0byte")]
    public async Task ExtraEnvironmentVariables_InvalidKeyOrValue_ThrowsArgumentException(string key, string value)
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1168-bad-env",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/tmp/bench-wks",
            MountPackageCaches = false,
            ExtraEnvironmentVariables = new Dictionary<string, string> { [key] = value }
        };

        Assert.Throws<ArgumentException>(() => ContainerMountAndDriftBuilder.BuildDockerRunArgs(options));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ContainerMountAndDriftBuilder.DetectContainerDriftAsync(CreateDriftRunner(string.Empty, string.Empty, string.Empty).Object, options));
        await Assert.ThrowsAsync<ArgumentException>(() => CapturePreambleAsync(options));
    }

    private static async Task<string> CapturePreambleAsync(ContainerExecutorOptions options)
    {
        var ms = new MemoryStream();
        var writer = new StreamWriter(ms, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var sessionMock = new Mock<IProcessStreamSession>();
        sessionMock.SetupGet(s => s.StandardInput).Returns(writer);
        sessionMock.SetupGet(s => s.StandardOutput).Returns(new StreamReader(new MemoryStream()));
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(sessionMock.Object);

        using var shell = new PersistentContainerShellSession(options, runnerMock.Object, Mock.Of<IOperationsTelemetryService>(), NullLogger.Instance);
        shell.Start();
        await shell.WriteEnvironmentPreambleAsync();
        await writer.FlushAsync();

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string FormatMounts(IReadOnlyList<ContainerVolumeMount> mounts) =>
        string.Concat(mounts.Select(m =>
            $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));

    private static List<string> GetFlagValues(IReadOnlyList<string> args, string flag)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                values.Add(args[i + 1]);
            }
        }

        return values;
    }

    private static int CountOccurrences(string text, string value) =>
        text.Split(value, StringSplitOptions.None).Length - 1;

    private static Mock<IProcessRunner> CreateDriftRunner(
        string mountsOut,
        string tmpfsOut,
        string envOut,
        string image = ContainerExecutorOptions.DefaultAgentBaseImage)
    {
        var runner = new Mock<IProcessRunner>();
        void Setup(string token, string output)
        {
            runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, output, string.Empty));
            runner.Setup(r => r.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token))))
                .Returns(new ProcessExecutionResult(0, output, string.Empty));
        }

        Setup(MountInspectFormat, mountsOut);
        Setup(TmpfsInspectFormat, tmpfsOut);
        Setup("{{.Config.Image}}", image + "\n");
        Setup("{{.Image}}", "sha256:testimageid\n");
        Setup("{{.Id}}", "sha256:testimageid\n");
        Setup("{{.HostConfig.ReadonlyRootfs}}", "false\n");
        Setup("{{.HostConfig.NetworkMode}}", "bridge\n");
        Setup("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}", $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};");
        Setup(EnvInspectFormat, envOut);
        Setup("{{if .Config.Labels}}{{index .Config.Labels \"ncf.custom-env.sha256\"}}{{end}}", string.Empty);
        Setup("{{if .Config.Labels}}{{index .Config.Labels \"ncf.mdfetch-safety.sha256\"}}{{end}}", string.Empty);
        return runner;
    }
}
