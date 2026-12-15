using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class Step1190ContainerAndExecutionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1190-infra-{Guid.NewGuid():N}");

    public Step1190ContainerAndExecutionTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void LfNormalization_ReaperWslAndUnixBareHostScriptsContainNoCarriageReturn()
    {
        var reaperScript = PersistentContainerShellSession.BuildInContainerReaperScript(["dotnet", "node"]);
        Assert.DoesNotContain('\r', reaperScript);
        Assert.Contains('\n', reaperScript);

        var wslSpec = WslExecutionEnvironment.BuildProcessStartSpec(
            "echo one\r\necho two\r\necho three\r",
            "/home/dev/work",
            "Ubuntu-24.04",
            60,
            environmentVariables: null,
            isWindows: true);
        Assert.Equal("wsl.exe", wslSpec.FileName);
        var wslArgs = wslSpec.ArgumentList!.ToList();
        var wslCommandArg = wslArgs[^1];
        Assert.DoesNotContain('\r', wslCommandArg);
        Assert.Contains("echo one\necho two\necho three", wslCommandArg);

        var bareUnixSpec = BareHostExecutionEnvironment.BuildProcessStartSpec(
            "echo alpha\r\necho beta\r",
            "/tmp/repo",
            60,
            environmentVariables: null,
            isWindows: false);
        Assert.Equal("/bin/bash", bareUnixSpec.FileName);
        var unixArgs = bareUnixSpec.ArgumentList!.ToList();
        var unixCommandArg = unixArgs[1];
        Assert.DoesNotContain('\r', unixCommandArg);
        Assert.Contains("echo alpha\necho beta", unixCommandArg);
    }

    [Theory]
    [InlineData("clone")]
    [InlineData("repo")]
    [InlineData("mirror")]
    public async Task ProtectCloneWorkingTree_CanonicalCloneInsideWorkspace_MountsRoAndRwGitWithSymmetricDrift(string subFolder)
    {
        var wslWorkspace = "/home/dev/.nightcodeforge/wks/77";
        var wslClone = $"{wslWorkspace}/{subFolder}";
        var backslashClone = wslClone.Replace('/', '\\');

        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-clone-protect",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = wslWorkspace,
            CanonicalClonePath = backslashClone,
            ContainerWorkspacePath = "/workspace",
            DefaultWorkingDirectory = "/workspace",
            MountPackageCaches = false,
            MountHostSdks = false,
            ProtectCloneWorkingTree = true,
            DisableNetwork = true,
            IsRestrictedReadOnly = false
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        Assert.Contains(mounts, m => m.HostPath == wslWorkspace && m.ContainerPath == "/workspace" && !m.IsReadOnly);
        Assert.Contains(mounts, m => m.HostPath == wslClone && m.ContainerPath == $"/workspace/{subFolder}" && m.IsReadOnly);
        Assert.Contains(mounts, m => m.HostPath == $"{wslClone}/.git" && m.ContainerPath == $"/workspace/{subFolder}/.git" && !m.IsReadOnly);

        var validMountsInspect = string.Concat(mounts.Select(m =>
            $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
        var cleanRunner = CreateOfflineInspectRunner(options.ContainerImage, validMountsInspect);
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(cleanRunner.Object, options));

        // Missing or wrong-RO submounts trigger symmetric drift detection
        var missingCloneRoInspect = $"{mounts[0].ContainerPath}={mounts[0].HostPath}=true;";
        var missingRoRunner = CreateOfflineInspectRunner(options.ContainerImage, missingCloneRoInspect);
        var missingRoDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(missingRoRunner.Object, options);
        Assert.NotNull(missingRoDrift);
        Assert.Contains($"/workspace/{subFolder}", missingRoDrift);

        var roGitInspect = $"/workspace={wslWorkspace}=true;/workspace/{subFolder}={wslClone}=false;/workspace/{subFolder}/.git={wslClone}/.git=false;";
        var roGitRunner = CreateOfflineInspectRunner(options.ContainerImage, roGitInspect);
        var roGitDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(roGitRunner.Object, options);
        Assert.NotNull(roGitDrift);
        Assert.Contains($"/workspace/{subFolder}/.git", roGitDrift);
    }

    [Fact]
    public void CustomDotnetImage_IsolatesHostDotnetSdksAndEnvOverrides_WhileKeepingCertsFontsAndRustup()
    {
        var customOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-dotnet8",
            ContainerImage = "mcr.microsoft.com/dotnet/sdk:8.0",
            HostWorkspacePath = "/home/dev/wks/1",
            UseWsl = true,
            WslUserName = "dev",
            ExpandTildeInMounts = true,
            MountPackageCaches = false,
            MountHostSdks = true,
            MountHostDotnetTools = true,
            SdkMountPaths =
            [
                "/usr/share/dotnet",
                "/usr/lib/dotnet",
                "/home/dev/.dotnet",
                "/home/dev/.dotnet/tools",
                "/etc/ssl/certs",
                "/usr/share/fonts",
                "~/.rustup",
                "~/.cargo/bin",
                "/usr/lib/x86_64-linux-gnu",
                "/usr/lib/aarch64-linux-gnu"
            ]
        };

        Assert.True(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/usr/share/dotnet"));
        Assert.True(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/home/dev/.dotnet"));
        Assert.True(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/ncf-home/.dotnet"));
        Assert.True(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/ncf-home/.dotnet/sdk"));
        Assert.True(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/root/.dotnet/sdk"));
        Assert.True(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/home/dev/.dotnet/sdk"));
        Assert.True(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/opt/dotnet"));
        Assert.False(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/workspace/dotnet"));
        Assert.False(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/workspace/sub/dotnet"));
        Assert.False(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/root/.dotnet/tools"));
        Assert.False(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/home/dev/.dotnet/tools"));
        Assert.False(ContainerMountAndDriftBuilder.IsHostDotnetSdkPath("/etc/ssl/certs"));

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(customOptions);
        Assert.DoesNotContain(mounts, m =>
            m.ContainerPath == "/usr/share/dotnet" ||
            m.ContainerPath == "/usr/lib/dotnet" ||
            m.ContainerPath == "/home/dev/.dotnet");
        Assert.DoesNotContain(mounts, m => m.ContainerPath.Contains("x86_64-linux-gnu", StringComparison.Ordinal));
        Assert.DoesNotContain(mounts, m => m.ContainerPath.Contains("aarch64-linux-gnu", StringComparison.Ordinal));
        Assert.Contains(mounts, m => m.ContainerPath == "/etc/ssl/certs");
        Assert.Contains(mounts, m => m.ContainerPath == "/usr/share/fonts");
        Assert.Contains(mounts, m => m.ContainerPath == "/home/dev/.rustup");
        Assert.Contains(mounts, m => m.ContainerPath == "/home/dev/.cargo/bin");

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(customOptions);
        Assert.DoesNotContain(args, a => a.StartsWith("DOTNET_ROOT=", StringComparison.Ordinal));

        var pathVar = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(customOptions).Split(':');
        Assert.DoesNotContain(pathVar, p => p == "/usr/share/dotnet" || p == "/usr/lib/dotnet" || p.EndsWith("/.dotnet", StringComparison.Ordinal));
        Assert.Contains("/home/dev/.cargo/bin", pathVar);
    }

    [Fact]
    public async Task ManagedBaseImage_ExcludesMultiarchSharedLibs_AndDetectsStaleMultiarchMountDrift()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-multiarch",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/dev/wks/2",
            MountPackageCaches = false,
            MountHostSdks = true,
            DisableNetwork = true,
            SdkMountPaths =
            [
                "/usr/share/dotnet",
                "/usr/lib/x86_64-linux-gnu",
                "/usr/lib/aarch64-linux-gnu",
                "/etc/ssl/certs"
            ]
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        Assert.DoesNotContain(mounts, m => m.ContainerPath == "/usr/lib/x86_64-linux-gnu");
        Assert.DoesNotContain(mounts, m => m.ContainerPath == "/usr/lib/aarch64-linux-gnu");
        Assert.Contains(mounts, m => m.ContainerPath == "/usr/share/dotnet");

        var staleMultiarchInspect = string.Concat(mounts.Select(m =>
            $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"))
            + "/usr/lib/aarch64-linux-gnu=/usr/lib/aarch64-linux-gnu=false;";
        var runner = CreateOfflineInspectRunner(options.ContainerImage, staleMultiarchInspect);
        var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(runner.Object, options);

        Assert.NotNull(drift);
        Assert.Contains("/usr/lib/aarch64-linux-gnu", drift);
        Assert.Contains("expected absent", drift, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ContainerExecutorOptions.DefaultAgentBaseImage, "1000:1000", "/ncf-home")]
    [InlineData("mcr.microsoft.com/dotnet/sdk:8.0", "1000:1000", "/tmp/ncf-home-1000")]
    [InlineData("mcr.microsoft.com/dotnet/sdk:8.0", null, "/tmp/ncf-home")]
    public async Task DeterministicContainerHomePath_AlignedAcrossDockerArgsNuGetConfigAndDriftDetection(
        string image,
        string? uidGid,
        string expectedHome)
    {
        var nugetConfigHost = Path.Combine(_tempDir, "NuGet.Config");
        await File.WriteAllTextAsync(nugetConfigHost, "<configuration />");

        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-home",
            ContainerImage = image,
            UserUidGid = uidGid,
            HostWorkspacePath = "/home/dev/wks/3",
            NugetConfigPath = nugetConfigHost,
            MountPackageCaches = false,
            MountHostSdks = false,
            DisableNetwork = true
        };

        Assert.Equal(expectedHome, ContainerMountAndDriftBuilder.ResolveContainerHomePath(options));
        var expectedNuGetContainer = $"{expectedHome}/{ContainerExecutorOptions.NuGetConfigRelativeContainerPath}";
        Assert.Equal(expectedNuGetContainer, ContainerMountAndDriftBuilder.ResolveNuGetConfigContainerPath(options));

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
        Assert.Contains($"HOME={expectedHome}", args);

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        Assert.Contains(mounts, m => m.ContainerPath == expectedNuGetContainer && m.IsReadOnly);

        var expectedTmpHome = ContainerMountAndDriftBuilder.ResolveDeterministicTmpHomePath(options);
        Assert.Equal(string.IsNullOrWhiteSpace(uidGid) ? "/tmp/ncf-home" : "/tmp/ncf-home-1000", expectedTmpHome);

        var inspectMounts = string.Concat(mounts.Select(m =>
            $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
        var runner = CreateOfflineInspectRunner(options.ContainerImage, inspectMounts, userOut: uidGid ?? string.Empty);
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(runner.Object, options));
    }

    [Fact]
    public async Task UseWslFalse_PrefersHostPaths_SkipsWslSdkProbeAndSkipsDotnetToolsExeMountOnWindows()
    {
        // 1. ContainerMountAndDriftBuilder prefers HostDirectoryPath in MountTable when UseWsl == false
        var mountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: "/host/wks",
            wslWorkingDirectory: "/wsl/wks",
            isReadOnly: false,
            additionalEntries:
            [
                new VirtualMountEntry(
                    virtualSubPath: "data",
                    virtualMountPath: "/workspace/data",
                    hostDirectoryPath: "/host/data",
                    wslTargetDirectoryPath: "/wsl/data",
                    isReadOnly: true)
            ]);

        var mountOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-nowsl",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false,
            HostWorkspacePath = "/host/wks",
            MountTable = mountTable,
            MountPackageCaches = false,
            MountHostSdks = false
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(mountOptions);
        var customMount = Assert.Single(mounts, m => m.ContainerPath == "/workspace/data");
        Assert.Equal("/host/data", customMount.HostPath);

        // 2. HostSdkDiscoveryService skips wsl.exe on Windows when useWsl == false
        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(0, "", ""));
        var wslMetaMock = new Mock<IWslMetadataService>();
        wslMetaMock.Setup(m => m.GetDefaultDistributionName()).Returns("Ubuntu");
        var sdkService = new HostSdkDiscoveryService(
            processRunnerMock.Object,
            wslMetaMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            isWindowsOverride: true,
            NullLogger<HostSdkDiscoveryService>.Instance);

        var noWslDetails = sdkService.DiscoverSdkDetails(distribution: null, useWsl: false);
        Assert.Empty(noWslDetails.MountPaths);
        processRunnerMock.Verify(r => r.Run(It.IsAny<ProcessStartSpec>()), Times.Never);

        // 3. ContainerEnvironmentFactory honors useWsl == false: no wsl.exe SDK probe, no .dotnet/tools mount, MountHostSdks = false on Windows
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);
        pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>())).Returns<int>(id => Path.Combine(_tempDir, $"mem-{id}"));
        pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>())).Returns<int, string?>((id, _) => Path.Combine(_tempDir, $"mem-{id}"));
        pathResolverMock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>())).Returns<int>(id => Path.Combine(_tempDir, $"att-{id}"));
        pathResolverMock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>(), It.IsAny<string?>())).Returns<int, string?>((id, _) => Path.Combine(_tempDir, $"att-{id}"));

        var emptySdkDetails = new HostSdkDiscoveryDetails(
            Array.Empty<string>(),
            new Dictionary<string, string>(),
            new Dictionary<string, string>());
        var sdkDiscoveryMock = new Mock<IHostSdkDiscoveryService>();
        sdkDiscoveryMock
            .Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns(emptySdkDetails);
        sdkDiscoveryMock
            .Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>()))
            .Returns(emptySdkDetails);

        var identityResolverMock = new Mock<IHostUserIdentityResolver>();
        identityResolverMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns((string?)null!);

        var factory = new ContainerEnvironmentFactory(
            processRunnerMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions
            {
                DefaultWslDistribution = "Ubuntu",
                UseWslForContainers = false,
                AutoDetectWsl = false
            }),
            Options.Create(new SecurityOptions()),
            pathResolverMock.Object,
            sdkDiscoveryMock.Object,
            identityResolverMock.Object,
            Mock.Of<IOperationsTelemetryService>(),
            Mock.Of<ICompanionToolInstaller>(),
            NullLogger<NightCodeForgeContainerExecutor>.Instance);

        var workspace = new Workspace
        {
            Id = 42,
            Name = "NoWslWorkspace",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            UseWslForContainers = false,
            WslDistribution = null,
            RepositoryPath = _tempDir
        };

        var env = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(workspace, SandboxSecurityTier.Standard, effectiveTaskId: null));

        if (OperatingSystem.IsWindows())
        {
            Assert.False(env.Options.MountHostSdks);
            Assert.False(env.Options.MountHostDotnetTools);
            Assert.Null(env.Options.WslUserName);
        }

        sdkDiscoveryMock.Verify(s => s.DiscoverSdkDetails(It.IsAny<string?>(), false), Times.Once);
        pathResolverMock.Verify(p => p.GetAttachmentsPath(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
        pathResolverMock.Verify(p => p.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task CustomDotnetImage_DetectsStaleNcfHomeDotnetDrift_AndDeduplicatesWindowsBackslashSubMounts()
    {
        var customOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-stale-ncf-dotnet",
            ContainerImage = "mcr.microsoft.com/dotnet/sdk:8.0",
            HostWorkspacePath = "/home/dev/wks/1",
            MountPackageCaches = false,
            MountHostSdks = false,
            DisableNetwork = true
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(customOptions);
        var staleNcfDotnetInspect = string.Concat(mounts.Select(m =>
            $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"))
            + "/ncf-home/.dotnet=/home/dev/.dotnet=false;";
        var runner = CreateOfflineInspectRunner(customOptions.ContainerImage, staleNcfDotnetInspect);
        var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(runner.Object, customOptions);
        Assert.NotNull(drift);
        Assert.Contains("/ncf-home/.dotnet", drift);

        // Windows Docker Desktop (UseWsl = false) backslash mount-table subpath inside HostWorkspacePath is deduplicated
        var winMountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: @"C:\repos\app",
            wslWorkingDirectory: "/mnt/c/repos/app",
            isReadOnly: false,
            additionalEntries:
            [
                new VirtualMountEntry(
                    virtualSubPath: "sub",
                    virtualMountPath: "/workspace/sub",
                    hostDirectoryPath: @"C:\repos\app\sub",
                    wslTargetDirectoryPath: "/mnt/c/repos/app/sub",
                    isReadOnly: false)
            ]);

        var winOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-win-dedup",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false,
            HostWorkspacePath = @"C:\repos\app",
            MountTable = winMountTable,
            MountPackageCaches = false,
            MountHostSdks = false
        };

        var winMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(winOptions);
        Assert.DoesNotContain(winMounts, m => m.ContainerPath == "/workspace/sub");
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_UseWslFalse_DoesNotResurrectScopeWslDistributionForHostDirs()
    {
        var processRunnerMock = new Mock<IProcessRunner>();
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);
        pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>())).Returns<int>(id => Path.Combine(_tempDir, $"mem-{id}"));
        pathResolverMock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>())).Returns<int>(id => Path.Combine(_tempDir, $"att-{id}"));

        var sdkDiscoveryMock = new Mock<IHostSdkDiscoveryService>();
        sdkDiscoveryMock
            .Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns(new HostSdkDiscoveryDetails(Array.Empty<string>(), new Dictionary<string, string>(), new Dictionary<string, string>()));
        sdkDiscoveryMock
            .Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>()))
            .Returns(new HostSdkDiscoveryDetails(Array.Empty<string>(), new Dictionary<string, string>(), new Dictionary<string, string>()));

        var identityResolverMock = new Mock<IHostUserIdentityResolver>();
        identityResolverMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns((string?)null!);

        var factory = new ContainerEnvironmentFactory(
            processRunnerMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions
            {
                DefaultWslDistribution = "Ubuntu",
                UseWslForContainers = false,
                AutoDetectWsl = false
            }),
            Options.Create(new SecurityOptions()),
            pathResolverMock.Object,
            sdkDiscoveryMock.Object,
            identityResolverMock.Object,
            Mock.Of<IOperationsTelemetryService>(),
            Mock.Of<ICompanionToolInstaller>(),
            NullLogger<NightCodeForgeContainerExecutor>.Instance)
        {
            IsWindowsOverride = true
        };

        // Scope has no WslDistribution, UseWslForContainers = false, attachments + memory entries
        var mountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: _tempDir,
            wslWorkingDirectory: "/mnt/c/temp",
            isReadOnly: false,
            additionalEntries:
            [
                new VirtualMountEntry(
                    virtualSubPath: "attachments",
                    virtualMountPath: AttachmentConstants.VirtualAttachmentsMountPath,
                    hostDirectoryPath: Path.Combine(_tempDir, "attachments"),
                    wslTargetDirectoryPath: "/mnt/c/temp/attachments",
                    isReadOnly: true),
                new VirtualMountEntry(
                    virtualSubPath: "memory",
                    virtualMountPath: NightCodeForge.Core.Memory.AgentMemoryConstants.VirtualLocalMemoryPath,
                    hostDirectoryPath: Path.Combine(_tempDir, "memory"),
                    wslTargetDirectoryPath: "/mnt/c/temp/memory",
                    isReadOnly: false)
            ]);

        var workspace = new Workspace
        {
            Id = 99,
            Name = "WinDesktopAttachMem",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            UseWslForContainers = false,
            WslDistribution = null,
            RepositoryPath = _tempDir
        };
        var scope = SandboxScopeDescriptor.ForWorkspace(
            workspace,
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: mountTable,
            hostWorkspacePath: _tempDir);

        var env = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(scope));

        Assert.False(env.Options.UseWsl);
        Assert.Null(env.Options.WslDistribution);
        pathResolverMock.Verify(p => p.GetAttachmentsPath(99, It.Is<string>(d => !string.IsNullOrEmpty(d))), Times.Never);
        pathResolverMock.Verify(p => p.GetWorkspaceMemoryPath(99, It.Is<string>(d => !string.IsNullOrEmpty(d))), Times.Never);
    }

    [Fact]
    public void TildeAndRootHomeResolution_MapsRootToSlashRootAndExpandsWslBackslashTildeWithoutUserProfileFallback()
    {
        var rootOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "~/wks/5",
            UseWsl = true,
            WslUserName = "root",
            ExpandTildeInMounts = true
        };

        Assert.Equal("/root/wks/5", ContainerMountAndDriftBuilder.ResolveHostPath(@"~\wks\5", rootOptions));
        Assert.Equal("/root/sub", ContainerMountAndDriftBuilder.ResolveHostPath(@"~/sub", rootOptions));
        Assert.Equal("/workspace", ContainerMountAndDriftBuilder.ResolveContainerWorkingDirectory("/root/wks/5", rootOptions));
        Assert.Equal("/workspace/task-42", ContainerMountAndDriftBuilder.ResolveContainerWorkingDirectory("/root/wks/5/task-42", rootOptions));

        var emptyUserWslOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/home/user/wks",
            UseWsl = true,
            WslUserName = null
        };
        var unexpanded = ContainerMountAndDriftBuilder.ResolveHostPath(@"~\cache", emptyUserWslOptions);
        Assert.StartsWith("~", unexpanded);
        Assert.Equal("~/cache", unexpanded);

        var rootWslMeta = new Mock<IWslMetadataService>();
        rootWslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("Alpine");
        rootWslMeta.Setup(w => w.GetDefaultUserName(It.IsAny<string?>())).Returns("root");

        var resolver = new WorkspacePathResolver(rootWslMeta.Object, Options.Create(new ExecutionEnvironmentProviderOptions()));
        var rootWorkspaceRoot = resolver.GetAgentWorkspaceRootPath(9, "Alpine");
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("/root/.nightcodeforge/wks/9", rootWorkspaceRoot);
        }

        var expandedRootPath = Infrastructure.Git.WslPathConverter.ToWslUncPath("~/.nightcodeforge/wks/9", "Alpine", "root");
        Assert.Equal(@"\\wsl.localhost\Alpine\root\.nightcodeforge\wks\9", expandedRootPath);
    }

    [Fact]
    public async Task OnlineContainer_AddsHostGatewayMapping_AndDetectsMissingMappingDriftOnlyWhenOnline()
    {
        var onlineOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-online-gateway",
            ContainerImage = "alpine",
            HostWorkspacePath = "/home/dev/wks/10",
            MountPackageCaches = false,
            MountHostSdks = false,
            DisableNetwork = false,
            IsRestrictedReadOnly = false,
            BlockedHosts = []
        };

        var onlineArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(onlineOptions);
        var addHostIdx = -1;
        for (var i = 0; i < onlineArgs.Count - 1; i++)
        {
            if (onlineArgs[i] == "--add-host" && onlineArgs[i + 1] == ContainerExecutorOptions.HostDockerInternalGatewayMapping)
            {
                addHostIdx = i;
                break;
            }
        }
        Assert.True(addHostIdx >= 0, "Expected --add-host host.docker.internal:host-gateway in online docker run args.");

        var onlineMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(onlineOptions);
        var onlineMountsOut = string.Concat(onlineMounts.Select(m =>
            $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));

        var missingGatewayRunner = CreateDriftRunner(
            onlineOptions.ContainerImage,
            onlineMountsOut,
            readonlyRootfsOut: "false",
            networkModeOut: "bridge",
            extraHostsOut: string.Empty,
            envOut: string.Empty);
        var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(missingGatewayRunner.Object, onlineOptions);
        Assert.NotNull(drift);
        Assert.Contains(ContainerExecutorOptions.HostDockerInternalHostName, drift);

        var offlineOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-step1190-offline-nogw",
            ContainerImage = "alpine",
            HostWorkspacePath = "/home/dev/wks/10",
            MountPackageCaches = false,
            MountHostSdks = false,
            DisableNetwork = true
        };
        var offlineArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(offlineOptions);
        Assert.DoesNotContain(ContainerExecutorOptions.HostDockerInternalGatewayMapping, offlineArgs);
    }

    [Fact]
    public async Task WslExecutionEnvironment_ForwardsWslEnv_AndOnlyRecoversOnRealTimeout()
    {
        var spec = WslExecutionEnvironment.BuildProcessStartSpec(
            "env",
            "/home/dev/wks/1",
            "Ubuntu",
            60,
            new Dictionary<string, string>
            {
                ["MY_VAR"] = "val1",
                ["OTHER_VAR"] = "val2"
            },
            isWindows: true,
            existingWslEnvOverride: "PRE_EXISTING/p");

        Assert.NotNull(spec.EnvironmentVariables);
        Assert.True(spec.EnvironmentVariables.TryGetValue(SecurityConstants.WslEnvEnvironmentVariable, out var wslEnv));
        Assert.Contains("PRE_EXISTING/p", wslEnv);
        Assert.Contains("MY_VAR/u", wslEnv);
        Assert.Contains("OTHER_VAR/u", wslEnv);

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Non-timeout exit code 124 MUST NOT trigger wsl --shutdown recovery
        var mockRunner = new Mock<IProcessRunner>();
        var shutdownInvoked = false;
        mockRunner
            .Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && !s.ArgumentList.Contains("--shutdown")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(124, "", "custom command returned 124"));
        mockRunner
            .Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("--shutdown")), It.IsAny<CancellationToken>()))
            .Callback(() => shutdownInvoked = true)
            .ReturnsAsync(new ProcessExecutionResult(0, "", ""));

        var wslEnvNonTimeout = new WslExecutionEnvironment(
            mockRunner.Object,
            "Ubuntu",
            "/home/dev/wks/1",
            NullLogger<WslExecutionEnvironment>.Instance);
        var nonTimeoutResult = await wslEnvNonTimeout.ExecuteAsync("exit 124");
        Assert.Equal(124, nonTimeoutResult.ExitCode);
        Assert.False(shutdownInvoked);

        // Real timeout exit code 124 with "Process timed out after" SHOULD trigger wsl --shutdown recovery
        mockRunner
            .Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && !s.ArgumentList.Contains("--shutdown")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(124, "", "Process timed out after 5s."));
        var realTimeoutResult = await wslEnvNonTimeout.ExecuteAsync("sleep 60");
        Assert.Equal(124, realTimeoutResult.ExitCode);
        Assert.True(shutdownInvoked);
    }

    [Fact]
    public void WindowsBareHostExecutionEnvironment_RunsNativelyViaCmdExeWithoutWsl()
    {
        var spec = BareHostExecutionEnvironment.BuildProcessStartSpec(
            "dotnet build && dotnet test",
            "/mnt/c/repos/my app",
            120,
            new Dictionary<string, string> { ["DOTNET_NOLOGO"] = "1" },
            isWindows: true);

        Assert.Equal("cmd.exe", spec.FileName);
        Assert.Null(spec.ArgumentList);
        Assert.Equal("/d /s /c \"dotnet build && dotnet test\"", spec.Arguments);
        Assert.Equal(@"C:\repos\my app", spec.WorkingDirectory);
        Assert.NotNull(spec.EnvironmentVariables);
        Assert.Equal("1", spec.EnvironmentVariables["DOTNET_NOLOGO"]);
    }

    [Fact]
    public void WslEnvHelper_NormalizesDifferentlyCasedWslEnvKeyWithoutDuplicates()
    {
        var input = new Dictionary<string, string>
        {
            ["wslenv"] = "EXISTING/p:MY_VAR/w",
            ["MY_VAR"] = "val1"
        };

        var forwarded = WslEnvHelper.BuildForwardedEnvironment(input);
        Assert.NotNull(forwarded);
        Assert.False(forwarded!.ContainsKey("wslenv"));
        Assert.True(forwarded.TryGetValue(SecurityConstants.WslEnvEnvironmentVariable, out var wslEnv));
        Assert.Equal("EXISTING/p:MY_VAR", wslEnv);
        Assert.Equal(1, forwarded.Keys.Count(k => string.Equals(k, SecurityConstants.WslEnvEnvironmentVariable, StringComparison.OrdinalIgnoreCase)));
    }

    private static Mock<IProcessRunner> CreateOfflineInspectRunner(
        string image,
        string mountsOut,
        string userOut = "",
        string envOut = "GIT_TERMINAL_PROMPT=0\nnpm_config_offline=true\nNPM_CONFIG_OFFLINE=true\n",
        string readonlyRootfsOut = "false") =>
        CreateDriftRunner(
            image,
            mountsOut,
            readonlyRootfsOut: readonlyRootfsOut,
            networkModeOut: "none",
            extraHostsOut: string.Empty,
            envOut: envOut,
            userOut: userOut);

    private static Mock<IProcessRunner> CreateDriftRunner(
        string image,
        string mountsOut,
        string readonlyRootfsOut,
        string networkModeOut,
        string extraHostsOut,
        string envOut,
        string userOut = "")
    {
        var runner = new Mock<IProcessRunner>();
        void SetupToken(string token, string output)
        {
            runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, output, string.Empty));
            runner.Setup(r => r.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token))))
                .Returns(new ProcessExecutionResult(0, output, string.Empty));
        }

        SetupToken("{{range .Mounts}}{{.Destination}}={{.Source}}={{.RW}};{{end}}", mountsOut);
        SetupToken("{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}", string.Empty);
        SetupToken("{{.Config.Image}}", image + "\n");
        SetupToken("{{.Config.User}}", userOut + "\n");
        SetupToken("{{.HostConfig.ReadonlyRootfs}}", readonlyRootfsOut + "\n");
        SetupToken("{{.HostConfig.NetworkMode}}", networkModeOut + "\n");
        SetupToken("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}", extraHostsOut);
        SetupToken("{{range .Config.Env}}{{.}}\n{{end}}", envOut);
        return runner;
    }
}
