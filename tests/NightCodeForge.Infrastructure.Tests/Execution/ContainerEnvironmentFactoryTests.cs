using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public class ContainerEnvironmentFactoryTests
{
    private readonly Mock<IProcessRunner> _processRunnerMock = new();
    private readonly IOptions<ExecutionEnvironmentProviderOptions> _providerOptions;
    private readonly IOptions<SecurityOptions> _securityOptions = Options.Create(new SecurityOptions());
    private readonly IContainerNetworkSafetyConfigurator _networkSafetyConfigurator;
    private readonly Mock<IWorkspacePathResolver> _pathResolverMock = new();
    private readonly Mock<IContainerRuntimeDetector> _runtimeDetectorMock = new();
    private readonly Mock<IContainerStackImageBuilder> _stackImageBuilderMock = new();
    private readonly Mock<IContainerAcpProvisioner> _acpProvisionerMock = new();
    private readonly Mock<IContainerAndroidSdkProvisioner> _androidSdkProvisionerMock = new();
    private readonly IContainerToolchainProvisioner _toolchainProvisioner;
    private readonly Mock<IHostUserIdentityResolver> _identityResolverMock = new();
    private readonly Mock<IOperationsTelemetryService> _telemetryMock = new();
    private readonly ILogger<NightCodeForgeContainerExecutor> _logger = NullLogger<NightCodeForgeContainerExecutor>.Instance;

    public ContainerEnvironmentFactoryTests()
    {
        _providerOptions = Options.Create(new ExecutionEnvironmentProviderOptions
        {
            DefaultWslDistribution = "Ubuntu-24.04",
            WslExecutable = "wsl.exe"
        });

        _pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>())).Returns<int>(id => $"~/.nightcodeforge/wks/{id}/memory");
        _pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>())).Returns<int, string?>((id, _) => $"~/.nightcodeforge/wks/{id}/memory");
        _pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        _pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);
        _pathResolverMock.Setup(p => p.GetWslUserName()).Returns("testuser");
        _pathResolverMock.Setup(p => p.GetWslUserName(It.IsAny<string?>())).Returns("testuser");
        _runtimeDetectorMock.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(
                ContainerRuntimeFlavor.DockerRootfulLinux,
                "docker",
                "amd64",
                IsRootless: false,
                IsSelinuxEnforcing: false));
        _stackImageBuilderMock.Setup(b => b.IsManagedStackImage(It.IsAny<string?>()))
            .Returns<string?>(img => ContainerMountAndDriftBuilder.IsManagedBaseImage(img));
        _stackImageBuilderMock.Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(new ContainerStackImageSpec(
                ContainerStackImageBuilder.BaseImageTag,
                [],
                new Dictionary<string, string>(),
                [],
                false,
                false,
                null,
                "amd64",
                null,
                true,
                [],
                new Dictionary<string, string>()));
        _stackImageBuilderMock.Setup(b => b.EnsureImageReadyAsync(It.IsAny<ContainerStackImageSpec>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _acpProvisionerMock.Setup(p => p.GetAcpToolsVolumeName(It.IsAny<string>()))
            .Returns<string>(arch => $"ncf-acp-tools-{arch}");
        _androidSdkProvisionerMock.Setup(p => p.GetAndroidSdkVolumeName(It.IsAny<string>()))
            .Returns<string>(arch => $"ncf-android-sdk-{arch}");
        _androidSdkProvisionerMock.Setup(p => p.EnsureAndroidSdkProvisionedAsync(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerAndroidSdkProvisionResult(true, "ncf-android-sdk-amd64", "amd64", new ContainerAndroidSdkStatus(true, true, true, true, ["android-36"], null), null));
        _toolchainProvisioner = new ContainerToolchainProvisioner(_acpProvisionerMock.Object, _androidSdkProvisionerMock.Object);
        _identityResolverMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>()))
            .Returns("1000:1000");
        _identityResolverMock.Setup(i => i.ResolveUserIdentity(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns("1000:1000");
        _networkSafetyConfigurator = NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(_securityOptions);
    }

    private ContainerEnvironmentFactory CreateSut(IOptions<SecurityOptions>? securityOptions = null, bool? isWindowsOverride = null) => new(
        _processRunnerMock.Object,
        _providerOptions,
        securityOptions != null
            ? NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(securityOptions)
            : _networkSafetyConfigurator,
        _pathResolverMock.Object,
        _runtimeDetectorMock.Object,
        _stackImageBuilderMock.Object,
        _toolchainProvisioner,
        _identityResolverMock.Object,
        _telemetryMock.Object,
        _logger)
    {
        IsWindowsOverride = isWindowsOverride
    };

    [Fact]
    public void Constructor_WhenAnyDependencyIsNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(null!, _providerOptions, _networkSafetyConfigurator, _pathResolverMock.Object, _runtimeDetectorMock.Object, _stackImageBuilderMock.Object, _toolchainProvisioner, _identityResolverMock.Object, _telemetryMock.Object, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, null!, _networkSafetyConfigurator, _pathResolverMock.Object, _runtimeDetectorMock.Object, _stackImageBuilderMock.Object, _toolchainProvisioner, _identityResolverMock.Object, _telemetryMock.Object, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, _providerOptions, null!, _pathResolverMock.Object, _runtimeDetectorMock.Object, _stackImageBuilderMock.Object, _toolchainProvisioner, _identityResolverMock.Object, _telemetryMock.Object, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, _providerOptions, _networkSafetyConfigurator, null!, _runtimeDetectorMock.Object, _stackImageBuilderMock.Object, _toolchainProvisioner, _identityResolverMock.Object, _telemetryMock.Object, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, _providerOptions, _networkSafetyConfigurator, _pathResolverMock.Object, null!, _stackImageBuilderMock.Object, _toolchainProvisioner, _identityResolverMock.Object, _telemetryMock.Object, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, _providerOptions, _networkSafetyConfigurator, _pathResolverMock.Object, _runtimeDetectorMock.Object, null!, _toolchainProvisioner, _identityResolverMock.Object, _telemetryMock.Object, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, _providerOptions, _networkSafetyConfigurator, _pathResolverMock.Object, _runtimeDetectorMock.Object, _stackImageBuilderMock.Object, null!, _identityResolverMock.Object, _telemetryMock.Object, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, _providerOptions, _networkSafetyConfigurator, _pathResolverMock.Object, _runtimeDetectorMock.Object, _stackImageBuilderMock.Object, _toolchainProvisioner, null!, _telemetryMock.Object, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, _providerOptions, _networkSafetyConfigurator, _pathResolverMock.Object, _runtimeDetectorMock.Object, _stackImageBuilderMock.Object, _toolchainProvisioner, _identityResolverMock.Object, null!, _logger));
        Assert.Throws<ArgumentNullException>(() => new ContainerEnvironmentFactory(_processRunnerMock.Object, _providerOptions, _networkSafetyConfigurator, _pathResolverMock.Object, _runtimeDetectorMock.Object, _stackImageBuilderMock.Object, _toolchainProvisioner, _identityResolverMock.Object, _telemetryMock.Object, null!));
    }

    [Fact]
    public void DefaultWslDistribution_ReturnsConfiguredOption()
    {
        var sut = CreateSut();
        Assert.Equal("Ubuntu-24.04", sut.DefaultWslDistribution);
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_WithTaskId_ConstructsExecutorWithTaskSpecificNameWorkingDirAndWritableTmpMount()
    {
        var sut = CreateSut();
        var workspace = new Workspace
        {
            Id = 1,
            Name = "Container Factory Test",
            RepositoryPath = "/host/wks/1/clone",
            ContainerName = "ncf-sandbox-wks-1",
            ContainerImage = "ncf-sandbox:custom",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var env = await sut.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, effectiveTaskId: 99);

        var executor = Assert.IsType<NightCodeForgeContainerExecutor>(env);
        Assert.Equal("ncf-sandbox-wks-1-task-99", executor.Options.ContainerNameOrId);
        Assert.Equal("ncf-sandbox:custom", executor.Options.ContainerImage);
        Assert.Equal("/host/wks/1", executor.Options.HostWorkspacePath);
        Assert.Equal("/host/wks/1/clone", executor.Options.CanonicalClonePath);
        Assert.Equal("/workspace", executor.Options.ContainerWorkspacePath);
        Assert.Equal("/workspace/task-99", executor.Options.DefaultWorkingDirectory);
        Assert.False(executor.Options.IsRestrictedReadOnly);
        Assert.Equal("1000:1000", executor.Options.UserUidGid);
        Assert.Contains(executor.Options.AdditionalVolumeMounts, m => m.ContainerPath == "/tmp" && !m.IsReadOnly);
        Assert.Contains(executor.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostSkillsContainerPath && m.IsReadOnly);
        var builtMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(executor.Options);
        var skillsMount = Assert.Single(builtMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostSkillsContainerPath);
        Assert.True(skillsMount.IsReadOnly);
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_RestrictedReadOnlyWithoutTaskId_UsesRoSuffixContainerNameAndLeavesTmpUnboundForWritableTmpfs()
    {
        var sut = CreateSut();
        var workspace = new Workspace
        {
            Id = 2,
            Name = "ReadOnly Test",
            RepositoryPath = "/host/wks/2/clone",
            ContainerImage = "ncf-agent-base:latest",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var env = await sut.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.RestrictedReadOnly, effectiveTaskId: null);

        var executor = Assert.IsType<NightCodeForgeContainerExecutor>(env);
        Assert.Equal("ncf-sandbox-2-ro", executor.Options.ContainerNameOrId);
        Assert.Equal(ContainerExecutorOptions.DefaultAgentBaseImage, executor.Options.ContainerImage);
        Assert.Equal("/workspace/clone", executor.Options.DefaultWorkingDirectory);
        Assert.True(executor.Options.IsRestrictedReadOnly);
        Assert.DoesNotContain(executor.Options.AdditionalVolumeMounts, m => m.ContainerPath == "/tmp");
        Assert.Contains(executor.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostSkillsContainerPath && m.IsReadOnly);
        var builtMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(executor.Options);
        var skillsMount = Assert.Single(builtMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostSkillsContainerPath);
        Assert.True(skillsMount.IsReadOnly);
        var runArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(executor.Options);
        Assert.Contains(runArgs, a => a.StartsWith("/tmp:rw,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_NonWsl_MountsNamedVolumeForAcpToolsWithoutRequiringHostAgy()
    {
        var sut = CreateSut(isWindowsOverride: false);
        var workspace = new Workspace
        {
            Id = 5,
            Name = "NonWsl ACP Volume WS",
            RepositoryPath = "/home/user/.ncf/wks/5/clone",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var env = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, effectiveTaskId: 1));
        Assert.Contains(env.Options.AdditionalVolumeMounts, m =>
            m.Kind == ContainerMountKind.NamedVolume &&
            m.HostPath == "ncf-acp-tools-amd64" &&
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerDirectory &&
            m.IsReadOnly);
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_WslWithoutHostAgy_FallsBackToNamedVolumeForAcpTools()
    {
        var sut = CreateSut(isWindowsOverride: true);
        _processRunnerMock.Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("test -f ~/.local/bin/agy"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, string.Empty));
        _processRunnerMock.Setup(p => p.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("test -d ~/.gemini"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var workspace = new Workspace
        {
            Id = 6,
            Name = "Wsl Fallback ACP Volume WS",
            RepositoryPath = "/home/user/.ncf/wks/6/clone",
            WslDistribution = "Ubuntu",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var env = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, effectiveTaskId: 1));
        Assert.Contains(env.Options.AdditionalVolumeMounts, m =>
            m.Kind == ContainerMountKind.NamedVolume &&
            m.HostPath == "ncf-acp-tools-amd64" &&
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerDirectory &&
            m.IsReadOnly);
        Assert.Contains(ContainerExecutorOptions.HostAgyContainerDirectory, env.Options.ExtraPathDirectories);
        Assert.Contains(env.Options.AdditionalVolumeMounts, m =>
            m.HostPath == "~/.gemini" &&
            m.ContainerPath == ContainerExecutorOptions.ContainerGeminiConfigPath &&
            !m.IsReadOnly);

        var runArgs = NightCodeForgeContainerExecutor.BuildDockerRunArgs(env.Options);
        Assert.Contains($"/home/testuser/.gemini:{ContainerExecutorOptions.ContainerGeminiConfigPath}", runArgs);
        for (var i = 0; i < runArgs.Count; i++)
        {
            if (runArgs[i] is "-v" or "--volume" && i + 1 < runArgs.Count)
            {
                var source = runArgs[++i].Split(':', 2)[0];
                Assert.False(source == "~" || source.StartsWith("~/", StringComparison.Ordinal),
                    $"Unexpected unexpanded tilde bind mount source '{source}' in docker run args.");
            }
        }
    }

    [Fact]
    public async Task RemoveTaskContainerAsync_And_RemoveBaseContainerAsync_InvokeDockerRmForceForContainerSandboxOnly()
    {
        var sut = CreateSut();
        var executedSpecs = new List<ProcessStartSpec>();
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => executedSpecs.Add(spec))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var bareHostWorkspace = new Workspace { Id = 1, ExecutionMode = ExecutionMode.BareHost };
        await sut.RemoveTaskContainerAsync(bareHostWorkspace, 10);
        await sut.RemoveBaseContainerAsync(bareHostWorkspace);
        Assert.Empty(executedSpecs);

        var containerWorkspace = new Workspace
        {
            Id = 3,
            ContainerName = "ncf-wks-3",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };
        await sut.RemoveTaskContainerAsync(containerWorkspace, 42);
        await sut.RemoveBaseContainerAsync(containerWorkspace);

        Assert.Equal(6, executedSpecs.Count);
        Assert.Contains(executedSpecs, s => string.Join(" ", s.ArgumentList ?? []).EndsWith("ncf-wks-3-task-42"));
        Assert.Contains(executedSpecs, s => string.Join(" ", s.ArgumentList ?? []).EndsWith("ncf-wks-3-task-42-ro"));
        Assert.Contains(executedSpecs, s => string.Join(" ", s.ArgumentList ?? []).EndsWith("ncf-wks-3"));
        Assert.Contains(executedSpecs, s => string.Join(" ", s.ArgumentList ?? []).EndsWith("ncf-wks-3-ro"));
        // Stage 0 Triage runs in its own isolated read-only container and is torn down with the base container.
        Assert.Contains(executedSpecs, s => string.Join(" ", s.ArgumentList ?? []).EndsWith("ncf-wks-3-triage-ro"));
        // Step 12.75 workspace verification runs in its own isolated container and is torn down with the base container.
        Assert.Contains(executedSpecs, s => string.Join(" ", s.ArgumentList ?? []).EndsWith("ncf-wks-3-verify"));
    }

    [Fact]
    public async Task ListTaskContainerIdsAsync_ParsesValidTaskIdsAndHandlesNonContainerOrFailedProcessGracefully()
    {
        var sut = CreateSut();
        var bareWorkspace = new Workspace { Id = 1, ExecutionMode = ExecutionMode.BareHost };
        Assert.Empty(await sut.ListTaskContainerIdsAsync(bareWorkspace));

        var dockerPsOutput = """
            /ncf-wks-4-task-12
            ncf-wks-4-task-25
            ncf-wks-4-task-notanumber
            ncf-wks-40-task-99
            """;

        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, dockerPsOutput, string.Empty));

        var workspace = new Workspace
        {
            Id = 4,
            ContainerName = "ncf-wks-4",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var ids = await sut.ListTaskContainerIdsAsync(workspace);
        Assert.Equal([12, 25], ids.OrderBy(x => x).ToList());

        // Non-zero exit code returns empty list
        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "Cannot connect to Docker daemon"));
        Assert.Empty(await sut.ListTaskContainerIdsAsync(workspace));
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_WslTaskContainer_MountsAgyAndGeminiOnlyWhenVerifiedPresent_AndCachesProbe()
    {
        var probeCallCount = 0;
        _processRunnerMock
            .Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s =>
                    s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("test -f ~/.local/bin/agy") || a.Contains("test -d ~/.gemini"))),
                It.IsAny<CancellationToken>()))
            .Returns<ProcessStartSpec, CancellationToken>((spec, _) =>
            {
                Interlocked.Increment(ref probeCallCount);
                return Task.FromResult(new ProcessExecutionResult(0, string.Empty, string.Empty));
            });

        var sut = CreateSut(isWindowsOverride: true);
        var workspace = new Workspace
        {
            Id = 77,
            Name = "ACP Mount WS",
            Ext4MirrorPath = "/home/testuser/.nightcodeforge/wks/77/clone",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var env1 = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, effectiveTaskId: 10));
        var env2 = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, effectiveTaskId: 11));

        // 2 probes total (agy + gemini), cached across second container creation
        Assert.Equal(2, probeCallCount);
        Assert.Contains(env1.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerBinaryPath && m.IsReadOnly);
        Assert.Contains(env1.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.ContainerGeminiConfigPath && !m.IsReadOnly);
        Assert.Contains(ContainerExecutorOptions.HostAgyContainerDirectory, env1.Options.ExtraPathDirectories);
        Assert.Contains(ContainerExecutorOptions.HostAgyContainerBinaryPath,
            ContainerMountAndDriftBuilder.BuildVolumeMounts(env1.Options).Select(m => m.ContainerPath));
        Assert.Equal(2, env2.Options.AdditionalVolumeMounts.Count(m =>
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerBinaryPath ||
            m.ContainerPath == ContainerExecutorOptions.ContainerGeminiConfigPath));
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_ExcludesAcpMounts_WhenRestrictedReadOnlySystemNightwatchAirGappedOrAbsent()
    {
        _processRunnerMock
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var sut = CreateSut(isWindowsOverride: true);
        var ws = new Workspace
        {
            Id = 78,
            Ext4MirrorPath = "/home/testuser/.nightcodeforge/wks/78/clone",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var roEnv = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.RestrictedReadOnly, effectiveTaskId: 1));
        Assert.DoesNotContain(roEnv.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerBinaryPath ||
            m.ContainerPath == ContainerExecutorOptions.ContainerGeminiConfigPath);

        var nwScope = SandboxScopeDescriptor.ForNightwatch("/logs", "/logs", "/skills", "/skills");
        var nwEnv = Assert.IsType<NightCodeForgeContainerExecutor>(await sut.CreateContainerEnvironmentAsync(nwScope));
        Assert.DoesNotContain(nwEnv.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerBinaryPath ||
            m.ContainerPath == ContainerExecutorOptions.ContainerGeminiConfigPath);

        var airGappedSut = CreateSut(Options.Create(new SecurityOptions { AirGappedMode = true }), isWindowsOverride: true);
        var airEnv = Assert.IsType<NightCodeForgeContainerExecutor>(
            await airGappedSut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: 2));
        Assert.DoesNotContain(airEnv.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerBinaryPath ||
            m.ContainerPath == ContainerExecutorOptions.ContainerGeminiConfigPath);

        // Null/non-zero probe results omit mounts gracefully
        var absentRunner = new Mock<IProcessRunner>();
        var absentSut = new ContainerEnvironmentFactory(
            absentRunner.Object,
            _providerOptions,
            _networkSafetyConfigurator,
            _pathResolverMock.Object,
            _runtimeDetectorMock.Object,
            _stackImageBuilderMock.Object,
            _toolchainProvisioner,
            _identityResolverMock.Object,
            _telemetryMock.Object,
            _logger)
        {
            IsWindowsOverride = true
        };
        var absentEnv = Assert.IsType<NightCodeForgeContainerExecutor>(
            await absentSut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: 3));
        Assert.DoesNotContain(absentEnv.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerBinaryPath ||
            m.ContainerPath == ContainerExecutorOptions.ContainerGeminiConfigPath);
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_BenchmarkScope_SkipsAcpMountsAndPropagatesNetworkIsolation()
    {
        var probeCallCount = 0;
        _processRunnerMock
            .Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s =>
                    s.ArgumentList != null &&
                    s.ArgumentList.Any(a => a.Contains("test -f ~/.local/bin/agy") || a.Contains("test -d ~/.gemini"))),
                It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((_, _) => Interlocked.Increment(ref probeCallCount))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var sut = CreateSut();
        var mountTable = SandboxMountTable.ForWorkspace("/host/bench-wks", isReadOnly: false);

        var blockedScope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            mountTable,
            containerName: "ncf-bench-test",
            repositoryPath: "/host/bench-wks",
            hostWorkspacePath: "/host/bench-wks",
            blockedHosts: ["api.github.com", "github.com"],
            mountAcpHostPaths: false);

        var blockedExecutor = Assert.IsType<NightCodeForgeContainerExecutor>(await sut.CreateContainerEnvironmentAsync(blockedScope));
        Assert.Equal(0, probeCallCount);
        Assert.DoesNotContain(blockedExecutor.Options.AdditionalVolumeMounts, m =>
            m.ContainerPath == ContainerExecutorOptions.HostAgyContainerBinaryPath ||
            m.ContainerPath == ContainerExecutorOptions.ContainerGeminiConfigPath);
        Assert.False(blockedExecutor.Options.DisableNetwork);
        Assert.Equal(["api.github.com", "github.com"], blockedExecutor.Options.BlockedHosts);

        var offlineScope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            mountTable,
            containerName: "ncf-bench-offline",
            repositoryPath: "/host/bench-wks",
            hostWorkspacePath: "/host/bench-wks",
            disableNetwork: true,
            mountAcpHostPaths: false);

        var offlineExecutor = Assert.IsType<NightCodeForgeContainerExecutor>(await sut.CreateContainerEnvironmentAsync(offlineScope));
        Assert.True(offlineExecutor.Options.DisableNetwork);
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_PreCreatesSkillsMountpointInsideExistingHostWorkspaceDirectory()
    {
        var tempWorkspaceDir = Path.Combine(Path.GetTempPath(), $"ncf-skills-mp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspaceDir);
        try
        {
            var skillsMountpoint = Path.Combine(tempWorkspaceDir, "skills");
            Assert.False(Directory.Exists(skillsMountpoint));

            var sut = CreateSut();
            var mountTable = SandboxMountTable.ForWorkspace(tempWorkspaceDir, isReadOnly: true);
            var scope = new SandboxScopeDescriptor(
                SandboxScopeKind.WorkspaceClone,
                ExecutionMode.ContainerSandbox,
                SandboxSecurityTier.RestrictedReadOnly,
                mountTable,
                workspaceId: 404,
                containerName: "ncf-test-ro-mountpoint",
                repositoryPath: tempWorkspaceDir,
                hostWorkspacePath: tempWorkspaceDir,
                mountAcpHostPaths: false);

            await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
                await sut.CreateContainerEnvironmentAsync(scope));

            Assert.True(Directory.Exists(skillsMountpoint));
            var builtMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(executor.Options);
            var skillsMount = Assert.Single(builtMounts, m =>
                m.ContainerPath == ContainerExecutorOptions.HostSkillsContainerPath);
            Assert.True(skillsMount.IsReadOnly);
        }
        finally
        {
            if (Directory.Exists(tempWorkspaceDir))
            {
                Directory.Delete(tempWorkspaceDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(ExecutionMode.BareHost)]
    [InlineData(ExecutionMode.WslDirect)]
    public void BuildWorkspaceScope_ForNonContainerModes_DoesNotCreateSkillsDirectoryInsideRepository(ExecutionMode executionMode)
    {
        var tempRepoDir = Path.Combine(Path.GetTempPath(), $"ncf-noncontainer-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRepoDir);
        try
        {
            var sut = CreateSut();
            var workspace = new Workspace
            {
                Id = 405,
                Name = $"NonContainer-{executionMode}",
                ExecutionMode = executionMode,
                RepositoryPath = tempRepoDir
            };

            _ = sut.BuildWorkspaceScope(workspace, SandboxSecurityTier.Standard, effectiveTaskId: null);

            Assert.False(Directory.Exists(Path.Combine(tempRepoDir, SandboxMountTable.GlobalSkillsDirectoryName)));
        }
        finally
        {
            if (Directory.Exists(tempRepoDir))
            {
                Directory.Delete(tempRepoDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_PreCreatesSkillsMemoryAndAttachmentsMountpoints_AndCustomAttachmentsDirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-ro-mountpoints-{Guid.NewGuid():N}");
        var hostWorkspaceDir = Path.Combine(tempRoot, "wks-host");
        var customAttachmentsParent = Path.Combine(tempRoot, "custom-store");
        var customAttachmentsDir = Path.Combine(customAttachmentsParent, "attachments");
        var hostMemoryBackingDir = Path.Combine(tempRoot, "backing-memory");
        Directory.CreateDirectory(hostWorkspaceDir);
        Directory.CreateDirectory(customAttachmentsParent);
        Directory.CreateDirectory(hostMemoryBackingDir);
        try
        {
            var sut = CreateSut();
            var additionalEntries = new[]
            {
                new VirtualMountEntry(
                    virtualSubPath: NightCodeForge.Core.Memory.AgentMemoryConstants.LocalMemoryDirectoryName,
                    virtualMountPath: NightCodeForge.Core.Memory.AgentMemoryConstants.VirtualLocalMemoryPath,
                    hostDirectoryPath: hostMemoryBackingDir,
                    wslTargetDirectoryPath: hostMemoryBackingDir,
                    isReadOnly: false,
                    allowWriteInReadOnlyScope: true)
            };
            var mountTable = SandboxMountTable.ForWorkspace(
                hostWorkspaceDir,
                isReadOnly: true,
                additionalEntries: additionalEntries,
                hostAttachmentsDirectory: customAttachmentsDir);
            var scope = new SandboxScopeDescriptor(
                SandboxScopeKind.WorkspaceClone,
                ExecutionMode.ContainerSandbox,
                SandboxSecurityTier.RestrictedReadOnly,
                mountTable,
                workspaceId: null,
                containerName: "ncf-test-all-mountpoints",
                repositoryPath: hostWorkspaceDir,
                hostWorkspacePath: hostWorkspaceDir,
                mountAcpHostPaths: false);

            await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
                await sut.CreateContainerEnvironmentAsync(scope));

            Assert.True(Directory.Exists(Path.Combine(hostWorkspaceDir, SandboxMountTable.GlobalSkillsDirectoryName)));
            Assert.True(Directory.Exists(Path.Combine(hostWorkspaceDir, NightCodeForge.Core.Memory.AgentMemoryConstants.LocalMemoryDirectoryName)));
            Assert.True(Directory.Exists(Path.Combine(hostWorkspaceDir, AttachmentConstants.AttachmentsDirectoryName)));
            Assert.True(Directory.Exists(customAttachmentsDir));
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
    public async Task CreateContainerEnvironmentAsync_WhenSkillsMountpointIsExistingRegularFile_DoesNotThrowOrOverwrite()
    {
        var tempWorkspaceDir = Path.Combine(Path.GetTempPath(), $"ncf-skills-file-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspaceDir);
        try
        {
            var skillsFile = Path.Combine(tempWorkspaceDir, SandboxMountTable.GlobalSkillsDirectoryName);
            await File.WriteAllTextAsync(skillsFile, "existing-file-content");

            var sut = CreateSut();
            var mountTable = SandboxMountTable.ForWorkspace(tempWorkspaceDir, isReadOnly: true);
            var scope = new SandboxScopeDescriptor(
                SandboxScopeKind.WorkspaceClone,
                ExecutionMode.ContainerSandbox,
                SandboxSecurityTier.RestrictedReadOnly,
                mountTable,
                workspaceId: 406,
                containerName: "ncf-test-skills-file",
                repositoryPath: tempWorkspaceDir,
                hostWorkspacePath: tempWorkspaceDir,
                mountAcpHostPaths: false);

            await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
                await sut.CreateContainerEnvironmentAsync(scope));

            Assert.True(File.Exists(skillsFile));
            Assert.False(Directory.Exists(skillsFile));
            Assert.Equal("existing-file-content", await File.ReadAllTextAsync(skillsFile));
        }
        finally
        {
            if (Directory.Exists(tempWorkspaceDir))
            {
                Directory.Delete(tempWorkspaceDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_SystemNightwatchScope_DoesNotCreateSkillsMountpointInWorkspacePath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf-nw-no-mp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var sut = CreateSut();
            var nwScope = SandboxScopeDescriptor.ForNightwatch("/logs", "/logs", "/skills", "/skills") with
            {
                HostWorkspacePath = tempDir
            };

            await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
                await sut.CreateContainerEnvironmentAsync(nwScope));

            Assert.False(Directory.Exists(Path.Combine(tempDir, SandboxMountTable.GlobalSkillsDirectoryName)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_ExplicitManagedStackTag_EnsuresAndConfiguresMatchingStackSpec()
    {
        var sut = CreateSut();
        var workspace = new Workspace
        {
            Id = 42,
            Name = "Explicit Rust Stack",
            RepositoryPath = "/host/wks/42/clone",
            ContainerImage = "ncf-agent-rust:v7",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, effectiveTaskId: null));

        Assert.Equal("ncf-agent-rust:v7", executor.Options.ContainerImage);
        Assert.NotNull(executor.Options.ResolvedStackImageSpec);
        Assert.Equal("ncf-agent-rust:v7", executor.Options.ResolvedStackImageSpec!.ImageTag);
        Assert.Contains(CodeStack.Rust, executor.Options.ResolvedStackImageSpec.Stacks);
        Assert.Contains("/usr/local/cargo/bin", executor.Options.ResolvedStackImageSpec.ExtraPathDirectories);
        _stackImageBuilderMock.Verify(b => b.EnsureImageReadyAsync(
            It.Is<ContainerStackImageSpec>(s => s.ImageTag == "ncf-agent-rust:v7" && s.Stacks.Contains(CodeStack.Rust)),
            It.IsAny<bool>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_AndroidSdkProvisioning_RunsForStandard_UsesNullBootstrapForCustomDockerfile_SkipsNightwatchAndReadOnly_AndFailsFast()
    {
        var androidSpec = new ContainerStackImageSpec(
            "ncf-stack-maui123456:v7",
            [CodeStack.DotNet],
            new Dictionary<string, string>(),
            ["maui-android"],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: true,
            Platform: null,
            TargetArchitecture: "amd64",
            CustomDockerfilePath: null,
            IsBaseImage: false,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>())
        {
            IncludeJdk = true,
            AndroidApiLevels = ["android-36"]
        };

        _stackImageBuilderMock.Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(androidSpec);

        var sut = CreateSut(isWindowsOverride: false);
        var ws = new Workspace
        {
            Id = 51,
            Name = "MauiRepo",
            RepositoryPath = "/host/wks/51/clone",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        // 1. Standard + managed JDK image -> passes effective image as bootstrapImageTag
        await sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: null);
        _androidSdkProvisionerMock.Verify(p => p.EnsureAndroidSdkProvisionedAsync(
            It.IsAny<ContainerRuntimeCapabilities>(),
            It.IsAny<bool>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            null,
            It.Is<IReadOnlyList<string>?>(l => l != null && l.Contains("android-36")),
            "ncf-stack-maui123456:v7",
            false,
            It.IsAny<CancellationToken>()), Times.Once);

        // 2. Custom Dockerfile -> passes null bootstrapImageTag so provisioner uses managed JDK image
        _androidSdkProvisionerMock.Invocations.Clear();
        _stackImageBuilderMock.Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(androidSpec with { CustomDockerfilePath = "/host/wks/51/clone/.nightcodeforge/Dockerfile" });
        await sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: null);
        _androidSdkProvisionerMock.Verify(p => p.EnsureAndroidSdkProvisionedAsync(
            It.IsAny<ContainerRuntimeCapabilities>(),
            It.IsAny<bool>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            null,
            It.IsAny<IReadOnlyList<string>?>(),
            null,
            false,
            It.IsAny<CancellationToken>()), Times.Once);

        // 3. RestrictedReadOnly and SystemNightwatch skip provisioning
        _androidSdkProvisionerMock.Invocations.Clear();
        await sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.RestrictedReadOnly, effectiveTaskId: null);
        var nwScope = SandboxScopeDescriptor.ForNightwatch("/logs", "/logs", "/skills", "/skills");
        await sut.CreateContainerEnvironmentAsync(nwScope);
        _androidSdkProvisionerMock.Verify(p => p.EnsureAndroidSdkProvisionedAsync(
            It.IsAny<ContainerRuntimeCapabilities>(),
            It.IsAny<bool>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<string?>(),
            It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);

        // 4. Provisioning failure throws InvalidOperationException (fail fast)
        _stackImageBuilderMock.Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(androidSpec);
        _androidSdkProvisionerMock.Setup(p => p.EnsureAndroidSdkProvisionedAsync(
                It.IsAny<ContainerRuntimeCapabilities>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerAndroidSdkProvisionResult(
                Succeeded: false,
                VolumeName: "ncf-android-sdk-amd64",
                Architecture: "amd64",
                Status: new ContainerAndroidSdkStatus(false, false, false, false, [], "missing cmdline-tools"),
                DiagnosticMessage: "SDK bootstrap failed boom"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: null));
        Assert.Contains("SDK bootstrap failed boom", ex.Message);
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_EgressDisabledByDefault_LaunchesZeroSidecars()
    {
        var egressManagerMock = new Mock<IEnvoyEgressProxyManager>();
        var networkSafety = NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder
            .CreateNetworkSafetyConfigurator(_securityOptions, new ContainerEgressOptions(), egressManagerMock.Object);

        var sut = new ContainerEnvironmentFactory(
            _processRunnerMock.Object,
            _providerOptions,
            networkSafety,
            _pathResolverMock.Object,
            _runtimeDetectorMock.Object,
            _stackImageBuilderMock.Object,
            _toolchainProvisioner,
            _identityResolverMock.Object,
            _telemetryMock.Object,
            _logger)
        {
            IsWindowsOverride = false
        };

        var ws = new Workspace
        {
            Id = 91,
            Name = "egress-default-off",
            RepositoryPath = "/tmp/repo-91",
            ContainerImage = "custom-image:1",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var env = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: 5));

        Assert.False(env.Options.EgressFilteringEnabled);
        Assert.Equal(EgressProfile.Unrestricted, env.Options.EgressProfile);
        Assert.Null(env.Options.EgressSidecarContainerName);
        egressManagerMock.Verify(m => m.EnsureSidecarRunningAsync(
            It.IsAny<ContainerExecutorOptions>(),
            It.IsAny<SandboxScopeDescriptor>(),
            It.IsAny<ContainerEgressOptions>(),
            It.IsAny<ContainerRuntimeCapabilities>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateContainerEnvironmentAsync_And_RemoveTaskContainerAsync_WireEgressSidecarLifecycle()
    {
        var egressOptions = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.PackageRegistriesOnly,
            RedirectionMode = EgressRedirectionMode.Transparent
        };
        var egressManagerMock = new Mock<IEnvoyEgressProxyManager>();
        egressManagerMock.Setup(m => m.EnsureSidecarRunningAsync(
                It.IsAny<ContainerExecutorOptions>(),
                It.IsAny<SandboxScopeDescriptor>(),
                It.IsAny<ContainerEgressOptions>(),
                It.IsAny<ContainerRuntimeCapabilities>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvoySidecarSession("ncf-envoy-task12", "/tmp/ncf-envoy-task12.yaml", EgressRedirectionMode.Transparent));

        var networkSafety = NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder
            .CreateNetworkSafetyConfigurator(_securityOptions, egressOptions, egressManagerMock.Object);

        var sut = new ContainerEnvironmentFactory(
            _processRunnerMock.Object,
            _providerOptions,
            networkSafety,
            _pathResolverMock.Object,
            _runtimeDetectorMock.Object,
            _stackImageBuilderMock.Object,
            _toolchainProvisioner,
            _identityResolverMock.Object,
            _telemetryMock.Object,
            _logger)
        {
            IsWindowsOverride = false
        };

        var ws = new Workspace
        {
            Id = 92,
            Name = "egress-on",
            ContainerName = "ncf-wks-92",
            RepositoryPath = "/tmp/repo-92",
            ContainerImage = "custom-image:1",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var standardEnv = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: 12));
        Assert.True(standardEnv.Options.EgressFilteringEnabled);
        Assert.Equal(EgressProfile.PackageRegistriesOnly, standardEnv.Options.EgressProfile);
        Assert.Equal(EgressRedirectionMode.Transparent, standardEnv.Options.EgressRedirectionMode);
        Assert.Equal("ncf-envoy-task12", standardEnv.Options.EgressSidecarContainerName);

        // RestrictedReadOnly must bypass sidecar startup completely
        var roEnv = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.RestrictedReadOnly, effectiveTaskId: 12));
        Assert.False(roEnv.Options.EgressFilteringEnabled);
        egressManagerMock.Verify(m => m.EnsureSidecarRunningAsync(
            It.IsAny<ContainerExecutorOptions>(),
            It.IsAny<SandboxScopeDescriptor>(),
            It.IsAny<ContainerEgressOptions>(),
            It.IsAny<ContainerRuntimeCapabilities>(),
            It.IsAny<CancellationToken>()), Times.Once);

        _processRunnerMock.Setup(p => p.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
        await sut.RemoveTaskContainerAsync(ws, 12);

        egressManagerMock.Verify(m => m.TeardownSidecarAsync(
            It.IsAny<ContainerExecutorOptions>(),
            "ncf-wks-92-task-12",
            12,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true, EgressProfile.PackageRegistriesOnly)]
    [InlineData(false, EgressProfile.StrictAirGapped)]
    public async Task CreateContainerEnvironmentAsync_AirGappedOrStrictAirGapped_SkipsSidecarAndEnforcesOffline(
        bool airGappedMode,
        EgressProfile profile)
    {
        var egressOptions = new ContainerEgressOptions { Enabled = true, Profile = profile };
        var egressManagerMock = new Mock<IEnvoyEgressProxyManager>();
        var networkSafety = NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder
            .CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions { AirGappedMode = airGappedMode }), egressOptions, egressManagerMock.Object);

        var sut = new ContainerEnvironmentFactory(
            _processRunnerMock.Object,
            _providerOptions,
            networkSafety,
            _pathResolverMock.Object,
            _runtimeDetectorMock.Object,
            _stackImageBuilderMock.Object,
            _toolchainProvisioner,
            _identityResolverMock.Object,
            _telemetryMock.Object,
            _logger)
        {
            IsWindowsOverride = false
        };

        var ws = new Workspace
        {
            Id = 93,
            Name = "egress-offline",
            ContainerName = "ncf-wks-93",
            RepositoryPath = "/tmp/repo-93",
            ContainerImage = "custom-image:1",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var env = Assert.IsType<NightCodeForgeContainerExecutor>(
            await sut.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: 1));

        egressManagerMock.Verify(m => m.EnsureSidecarRunningAsync(
            It.IsAny<ContainerExecutorOptions>(),
            It.IsAny<SandboxScopeDescriptor>(),
            It.IsAny<ContainerEgressOptions>(),
            It.IsAny<ContainerRuntimeCapabilities>(),
            It.IsAny<CancellationToken>()), Times.Never);

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(env.Options);
        var netIndex = args.IndexOf("--network");
        Assert.True(netIndex >= 0);
        Assert.Equal("none", args[netIndex + 1]);
    }
}
