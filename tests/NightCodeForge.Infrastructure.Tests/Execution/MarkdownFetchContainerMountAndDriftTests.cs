using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Tests.Fixtures;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class MarkdownFetchContainerMountAndDriftTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public MarkdownFetchContainerMountAndDriftTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-mdfetch-infra-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, MarkdownFetchSafetyConstants.ConfigFileName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildVolumeMountsAndRunArgs_IncludeReadOnlyMdfetchSafetyMountEnvAndHashLabel()
    {
        const string hash = "abc123def456";
        var options = new ContainerExecutorOptions
        {
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            MdfetchSafetyConfigPath = _configPath,
            MdfetchSafetyConfigHash = hash
        };

        Assert.True(ContainerMountAndDriftBuilder.ShouldMountMdfetchSafetyConfig(options));

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        var mdfetchMount = Assert.Single(mounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath);
        Assert.Equal(_configPath, mdfetchMount.HostPath);
        Assert.True(mdfetchMount.IsReadOnly);

        var runArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
        Assert.Contains($"{ContainerExecutorOptions.MdfetchSafetyConfigEnvVarName}={ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath}", runArgs);
        Assert.Contains($"{ContainerExecutorOptions.MdfetchSafetyHashLabelKey}={hash}", runArgs);
    }

    [Fact]
    public async Task DetectContainerDriftAsync_ValidatesMountEnvAndHashLabelSymmetrically()
    {
        const string hash = "0123456789abcdef";
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test",
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            MdfetchSafetyConfigPath = _configPath,
            MdfetchSafetyConfigHash = hash
        };

        var validMount = $"bind={ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath}={_configPath}=false;";
        var validEnv = $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n{ContainerExecutorOptions.MdfetchSafetyConfigEnvVarName}={ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath}\n";

        // Matching state -> no drift
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(validMount, validEnv, hash).Object,
            options));

        // Missing mount
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(string.Empty, validEnv, hash).Object,
            options));

        // Read-write mount instead of read-only
        var rwMount = $"bind={ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath}={_configPath}=true;";
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(rwMount, validEnv, hash).Object,
            options));

        // Source mismatch
        var wrongSourceMount = $"bind={ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath}=/other/path.json=false;";
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(wrongSourceMount, validEnv, hash).Object,
            options));

        // Missing env var
        var envWithoutMdfetch = $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n";
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(validMount, envWithoutMdfetch, hash).Object,
            options));

        // Hash label mismatch
        var hashDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(validMount, validEnv, "different-hash").Object,
            options);
        Assert.NotNull(hashDrift);
        Assert.Contains(ContainerExecutorOptions.MdfetchSafetyHashLabelKey, hashDrift);

        // Unexpected mount & stale env when MdfetchSafetyConfigPath is unset
        var unsetOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test",
            ContainerImage = "custom-image:1",
            MountPackageCaches = false
        };
        Assert.False(ContainerMountAndDriftBuilder.ShouldMountMdfetchSafetyConfig(unsetOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(validMount, envWithoutMdfetch, string.Empty).Object,
            unsetOptions));
        Assert.NotNull(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(string.Empty, validEnv, string.Empty).Object,
            unsetOptions));

        // Stale hash label when MdfetchSafetyConfigPath is unset
        var staleLabelDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(string.Empty, envWithoutMdfetch, hash).Object,
            unsetOptions);
        Assert.NotNull(staleLabelDrift);
        Assert.Contains(ContainerExecutorOptions.MdfetchSafetyHashLabelKey, staleLabelDrift);
    }

    [Fact]
    public void ShouldMountMdfetchSafetyConfig_ExcludesRestrictedReadOnlyAndSystemNightwatch()
    {
        var readOnlyOptions = new ContainerExecutorOptions
        {
            MdfetchSafetyConfigPath = _configPath,
            IsRestrictedReadOnly = true
        };
        Assert.False(ContainerMountAndDriftBuilder.ShouldMountMdfetchSafetyConfig(readOnlyOptions));

        var nightwatchScope = new SandboxScopeDescriptor(
            SandboxScopeKind.SystemNightwatch,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            SandboxMountTable.ForNightwatch([]));
        var nightwatchOptions = new ContainerExecutorOptions
        {
            MdfetchSafetyConfigPath = _configPath,
            Scope = nightwatchScope
        };
        Assert.False(ContainerMountAndDriftBuilder.ShouldMountMdfetchSafetyConfig(nightwatchOptions));
    }

    [Fact]
    public async Task WslPathConversion_AppliesSymmetricallyForMountGenerationAndDriftCheck()
    {
        const string windowsConfigPath = @"C:\Users\dev\.nightcodeforge\mdfetch-safety.json";
        const string expectedWslPath = "/mnt/c/Users/dev/.nightcodeforge/mdfetch-safety.json";
        const string hash = "wslhash123456";

        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-wsl-test",
            ContainerImage = "custom-image:1",
            MountPackageCaches = false,
            UseWsl = true,
            WslDistribution = "Ubuntu-24.04",
            MdfetchSafetyConfigPath = windowsConfigPath,
            MdfetchSafetyConfigHash = hash
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        var mdfetchMount = Assert.Single(mounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath);
        Assert.Equal(expectedWslPath, mdfetchMount.HostPath);
        Assert.True(mdfetchMount.IsReadOnly);

        var validMount = $"bind={ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath}={expectedWslPath}=false;";
        var validEnv = $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n{ContainerExecutorOptions.MdfetchSafetyConfigEnvVarName}={ContainerExecutorOptions.ContainerMdfetchSafetyConfigPath}\n";

        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(
            CreateInspectRunner(validMount, validEnv, hash).Object,
            options));
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_MaterializesConfigAndWiresHashIntoStandardContainerOnly()
    {
        var safetyService = new MarkdownFetchSafetyService(_configPath, NullLogger<MarkdownFetchSafetyService>.Instance);
        var egressSettingsMock = new Mock<IContainerEgressSettingsService>();
        egressSettingsMock.Setup(s => s.GetConfig()).Returns(new ContainerEgressOptions());
        var configurator = new ContainerNetworkSafetyConfigurator(
            Options.Create(new SecurityOptions()),
            safetyService,
            egressSettingsMock.Object,
            Mock.Of<IEnvoyEgressProxyManager>());

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>())).Returns<int>(id => Path.Combine(_tempDir, $"mem-{id}"));
        pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>())).Returns<int, string?>((id, _) => Path.Combine(_tempDir, $"mem-{id}"));
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns("1000:1000");

        var factory = new ContainerEnvironmentFactory(
            new Mock<IProcessRunner>().Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            configurator,
            pathResolverMock.Object,
            TestExecutionEnvironmentProviderBuilder.CreateDefaultRuntimeDetector(),
            TestExecutionEnvironmentProviderBuilder.CreateDefaultStackImageBuilder(),
            TestExecutionEnvironmentProviderBuilder.CreateDefaultToolchainProvisioner(),
            identityMock.Object,
            Mock.Of<IOperationsTelemetryService>(),
            NullLogger<NightCodeForgeContainerExecutor>.Instance)
        {
            IsWindowsOverride = false
        };

        var workspace = new Workspace
        {
            Id = 7,
            Name = "mdfetch-wiring",
            RepositoryPath = Path.Combine(_tempDir, "repo"),
            ContainerImage = "custom-image:1",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var standardEnv = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, effectiveTaskId: 1));
        Assert.True(File.Exists(_configPath));
        Assert.Equal(_configPath, standardEnv.Options.MdfetchSafetyConfigPath);
        Assert.False(string.IsNullOrWhiteSpace(standardEnv.Options.MdfetchSafetyConfigHash));

        var roEnv = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.RestrictedReadOnly, effectiveTaskId: 1));
        Assert.Null(roEnv.Options.MdfetchSafetyConfigPath);
        Assert.Null(roEnv.Options.MdfetchSafetyConfigHash);
    }

    private static Mock<IProcessRunner> CreateInspectRunner(string mountsOutput, string envOutput, string mdfetchHashLabel)
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                if (args.Contains(".Mounts"))
                    return new ProcessExecutionResult(0, mountsOutput, string.Empty);
                if (args.Contains(".Config.Image"))
                    return new ProcessExecutionResult(0, "custom-image:1", string.Empty);
                if (args.Contains("{{.Image}}") || args.Contains("{{.Id}}"))
                    return new ProcessExecutionResult(0, "sha256:deadbeef", string.Empty);
                if (args.Contains(".HostConfig.ReadonlyRootfs"))
                    return new ProcessExecutionResult(0, "false", string.Empty);
                if (args.Contains(".HostConfig.NetworkMode"))
                    return new ProcessExecutionResult(0, "bridge", string.Empty);
                if (args.Contains(".HostConfig.ExtraHosts"))
                    return new ProcessExecutionResult(0, ContainerExecutorOptions.HostDockerInternalGatewayMapping + ";", string.Empty);
                if (args.Contains(".Config.Env"))
                    return new ProcessExecutionResult(0, envOutput, string.Empty);
                if (args.Contains(ContainerExecutorOptions.CustomEnvHashLabelKey))
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                if (args.Contains(ContainerExecutorOptions.MdfetchSafetyHashLabelKey))
                    return new ProcessExecutionResult(0, mdfetchHashLabel, string.Empty);

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });
        return runner;
    }

    [Fact]
    public async Task ContainerNetworkSafetyConfigurator_Dispose_DisposesEnsureLock()
    {
        var safetyService = new MarkdownFetchSafetyService(_configPath, NullLogger<MarkdownFetchSafetyService>.Instance);
        var egressSettingsMock = new Mock<IContainerEgressSettingsService>();
        egressSettingsMock.Setup(s => s.GetConfig()).Returns(new ContainerEgressOptions());
        var configurator = new ContainerNetworkSafetyConfigurator(
            Options.Create(new SecurityOptions()),
            safetyService,
            egressSettingsMock.Object,
            Mock.Of<IEnvoyEgressProxyManager>());

        configurator.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => configurator.EnsureMdfetchSafetyConfigAsync());
    }
}
