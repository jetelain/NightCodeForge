using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Handoff;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class Step1194ContainersHomeDotnetAndDiagnosticsTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ContainerEnvironmentFactory_AndSecurityRunners_EnforceWsl2UnconditionallyOnWindowsOnly(
        bool isWindows,
        bool expectedUseWsl)
    {
        var tempScanDir = Directory.CreateTempSubdirectory("ncf-1194-scan-");
        try
        {
            var scanSrcDir = Path.Combine(tempScanDir.FullName, "src");
            Directory.CreateDirectory(scanSrcDir);
            await File.WriteAllTextAsync(Path.Combine(scanSrcDir, "Program.cs"), "class Program {}");

            var runnerMock = new Mock<IProcessRunner>();
            runnerMock
                .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, string.Empty));

            var pathResolverMock = new Mock<IWorkspacePathResolver>();
            pathResolverMock.Setup(p => p.GetWslDistributionName()).Returns("Ubuntu-24.04");
            pathResolverMock.Setup(p => p.GetWslUserName(It.IsAny<string?>())).Returns("alice");
            pathResolverMock.Setup(p => p.GetAgentWorkspaceRootPath(It.IsAny<int>())).Returns("/home/alice/.nightcodeforge/wks/10");
            pathResolverMock.Setup(p => p.GetAgentWorkspaceRootPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/alice/.nightcodeforge/wks/10");
            pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(It.IsAny<int>())).Returns("/home/alice/.nightcodeforge/wks/10/clone");
            pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/alice/.nightcodeforge/wks/10/clone");
            pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>())).Returns("/home/alice/.nightcodeforge/wks/10/memory");
            pathResolverMock.Setup(p => p.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/alice/.nightcodeforge/wks/10/memory");
            pathResolverMock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>())).Returns("/home/alice/.nightcodeforge/wks/10/attachments");
            pathResolverMock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>(), It.IsAny<string?>())).Returns("/home/alice/.nightcodeforge/wks/10/attachments");
            pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns(tempScanDir.FullName);
            pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns(tempScanDir.FullName);

            var sdkMock = new Mock<IHostSdkDiscoveryService>();
            sdkMock.Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>(), It.IsAny<bool>()))
                .Returns(new HostSdkDiscoveryDetails(["/usr/share/dotnet"], new Dictionary<string, string>(), new Dictionary<string, string>()));
            sdkMock.Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>()))
                .Returns(new HostSdkDiscoveryDetails(["/usr/share/dotnet"], new Dictionary<string, string>(), new Dictionary<string, string>()));

            var identityMock = new Mock<IHostUserIdentityResolver>();
            identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns("1000:1000");

            var providerOptions = Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "Ubuntu-24.04" });
            var factory = new ContainerEnvironmentFactory(
                runnerMock.Object,
                providerOptions,
                Options.Create(new SecurityOptions()),
                pathResolverMock.Object,
                sdkMock.Object,
                identityMock.Object,
                Mock.Of<IOperationsTelemetryService>(),
                Mock.Of<ICompanionToolInstaller>(),
                NullLogger<NightCodeForgeContainerExecutor>.Instance)
            {
                IsWindowsOverride = isWindows
            };

            var ws = new Workspace
            {
                Id = 10,
                Name = "Wsl2Enforcement",
                ExecutionMode = ExecutionMode.ContainerSandbox,
                RepositoryPath = @"C:\repos\demo",
                Ext4MirrorPath = "/home/alice/.nightcodeforge/wks/10/clone"
            };

            var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
                await factory.CreateContainerEnvironmentAsync(ws, SandboxSecurityTier.Standard, effectiveTaskId: null));
            Assert.Equal(expectedUseWsl, executor.Options.UseWsl);
            sdkMock.Verify(s => s.DiscoverSdkDetails(isWindows ? "Ubuntu-24.04" : null), Times.Once);
            sdkMock.Verify(s => s.DiscoverSdkDetails(It.IsAny<string?>(), false), Times.Never);

            // DevSkimSastRunner & DiffGuardCliRunner on ContainerSandbox propagate useWsl = isWindows
            var gitCliMock = new Mock<IGitCliRunner>();
            gitCliMock
                .Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitCommandResult(0, "src/Program.cs\n", string.Empty, TimeSpan.Zero));
            gitCliMock
                .Setup(g => g.ExecuteRawAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitRawCommandResult(0, Encoding.UTF8.GetBytes("src/Program.cs\0"), string.Empty, TimeSpan.Zero));
            var gitMgrMock = new Mock<IGitWorkspaceManager>();
            gitMgrMock.Setup(g => g.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("main");

            var companionMock = new Mock<ICompanionToolInstaller>();
            companionMock.Setup(c => c.IsToolInstalledAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);

            var airGappedSecurity = new SecurityOptions { AirGappedMode = true };
            var scanWorkingDir = isWindows
                ? (OperatingSystem.IsWindows()
                    ? NightCodeForge.Infrastructure.Git.WslPathConverter.ToWslPath(tempScanDir.FullName)
                    : @"C:\repos\demo")
                : tempScanDir.FullName;
            var devSkim = new DevSkimSastRunner(
                runnerMock.Object,
                gitCliMock.Object,
                gitMgrMock.Object,
                pathResolverMock.Object,
                companionMock.Object,
                Options.Create(airGappedSecurity),
                isWindowsOverride: isWindows,
                NullLogger<DevSkimSastRunner>.Instance);

            var task = new ForgeTask { Id = 1, Title = "Test", BaseBranch = "main" };
            var devSkimEx = await Assert.ThrowsAsync<SecurityToolUnavailableException>(() =>
                devSkim.RunAsync(new DevSkimScanRequest(ws, task, scanWorkingDir, new SecuritySastOptions(), StandardStageIds.PostImplementationGates)));
            if (isWindows)
            {
                Assert.Contains("wsl -d Ubuntu-24.04", devSkimEx.Message);
            }
            else
            {
                Assert.DoesNotContain("wsl -d", devSkimEx.Message);
            }
            companionMock.Verify(c => c.IsToolInstalledAsync(SecurityConstants.DevSkimToolCommand, expectedUseWsl, isWindows ? "Ubuntu-24.04" : null, It.IsAny<CancellationToken>()), Times.Once);

            var optionsMonitorMock = new Mock<IOptionsMonitor<SecurityOptions>>();
            optionsMonitorMock.SetupGet(m => m.CurrentValue).Returns(airGappedSecurity);
            var diffGuard = new DiffGuardCliRunner(
                runnerMock.Object,
                gitCliMock.Object,
                gitMgrMock.Object,
                pathResolverMock.Object,
                companionMock.Object,
                Mock.Of<IDiffGuardConfigManager>(),
                Mock.Of<IDiffGuardEndpointResolver>(),
                optionsMonitorMock.Object,
                isWindowsOverride: isWindows,
                NullLogger<DiffGuardCliRunner>.Instance);

            var diffGuardEx = await Assert.ThrowsAsync<SecurityGuardrailExecutionException>(() =>
                diffGuard.ScanAsync(new DiffGuardScanRequest(ws, task, scanWorkingDir, new SecurityGuardrailOptions(), StandardStageIds.PostImplementationGates)));
            if (isWindows)
            {
                Assert.Contains("wsl -d Ubuntu-24.04", diffGuardEx.Message);
            }
            else
            {
                Assert.DoesNotContain("wsl -d", diffGuardEx.Message);
            }
            companionMock.Verify(c => c.IsToolInstalledAsync(SecurityConstants.DiffGuardToolCommand, expectedUseWsl, isWindows ? "Ubuntu-24.04" : null, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            tempScanDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TaskWorkspacePreparer_PreparesExt4MirrorUnconditionallyForContainerSandbox()
    {
        var mirrorMock = new Mock<IGitMirrorSyncService>();
        mirrorMock.Setup(m => m.InitializeMirrorAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("/home/alice/.nightcodeforge/wks/5/clone");
        mirrorMock.Setup(m => m.PullFromHostAsync("/home/alice/.nightcodeforge/wks/5/clone", "main", "Ubuntu-24.04", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(5, "Ubuntu-24.04")).Returns("/home/alice/.nightcodeforge/wks/5/clone");
        var gitMgrMock = new Mock<IGitWorkspaceManager>();
        gitMgrMock.Setup(g => g.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), 7, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync("main");

        var lockMock = new Mock<IWorkspaceLockProvider>();
        lockMock.Setup(l => l.AcquireLockAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IDisposable>());

        var preparer = new TaskWorkspacePreparer(
            Mock.Of<IWorkspaceRepository>(),
            lockMock.Object,
            gitMgrMock.Object,
            mirrorMock.Object,
            Mock.Of<ITaskMarkdownSyncService>(),
            pathResolverMock.Object,
            Mock.Of<IExecutionEnvironmentProvider>(),
            Mock.Of<IGitHubPullRequestDeliveryService>(),
            Mock.Of<IGitHubTaskMirrorService>(),
            NullLogger<TaskWorkspacePreparer>.Instance);

        var ws = new Workspace
        {
            Id = 5,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = @"C:\repos\demo",
            DefaultBaseBranch = "main",
            WslDistribution = "Ubuntu-24.04"
        };
        var task = new ForgeTask { Id = 7, Title = "Prep", BaseBranch = "main" };

        await preparer.PrepareTaskBranchAndMirrorAsync(ws, task, (_, _, _) => Task.CompletedTask);

        Assert.Equal("/home/alice/.nightcodeforge/wks/5/clone", ws.Ext4MirrorPath);
        mirrorMock.Verify(m => m.InitializeMirrorAsync(ws, "/home/alice/.nightcodeforge/wks/5/clone", It.IsAny<CancellationToken>()), Times.Once);
        mirrorMock.Verify(m => m.PullFromHostAsync("/home/alice/.nightcodeforge/wks/5/clone", "main", "Ubuntu-24.04", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void BuildVolumeMounts_WhenCanonicalClonePathAbsent_DoesNotSynthesizeWorkspaceCloneMount()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/alice/.nightcodeforge/wks/5",
            CanonicalClonePath = null,
            ProtectCloneWorkingTree = true,
            IsRestrictedReadOnly = false,
            MountPackageCaches = false,
            MountHostSdks = false
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);

        Assert.Single(mounts, m => m.ContainerPath == "/workspace" && !m.IsReadOnly);
        Assert.DoesNotContain(mounts, m => m.ContainerPath.StartsWith("/workspace/clone", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task HandoffBundle_PreservesBareHostExecutionMode_WithoutWslPreflightOrUseWslToggle()
    {
        var tempRoot = Directory.CreateTempSubdirectory("ncf-1194-handoff-");
        try
        {
            var bareRepo = Path.Combine(tempRoot.FullName, "bare-app");
            var sandboxRepo = Path.Combine(tempRoot.FullName, "sandbox-app");
            Directory.CreateDirectory(bareRepo);
            Directory.CreateDirectory(sandboxRepo);

            var bareUid = Guid.NewGuid();
            var sandboxUid = Guid.NewGuid();
            var manifest = new HandoffManifest
            {
                BundleId = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
                Workspaces =
                [
                    new HandoffWorkspaceManifest
                    {
                        Uid = bareUid,
                        Name = "WindowsBareHostProject",
                        ExecutionMode = ExecutionMode.BareHost,
                        DefaultBaseBranch = "main",
                        SourceRepoFolderName = "bare-app",
                        HasHostGitBundle = true
                    },
                    new HandoffWorkspaceManifest
                    {
                        Uid = sandboxUid,
                        Name = "WindowsContainerProject",
                        ExecutionMode = ExecutionMode.ContainerSandbox,
                        DefaultBaseBranch = "main",
                        SourceRepoFolderName = "sandbox-app",
                        HasHostGitBundle = true
                    }
                ]
            };

            var json = System.Text.Json.JsonSerializer.Serialize(manifest);
            Assert.Contains("\"BareHost\"", json);
            var roundTripped = System.Text.Json.JsonSerializer.Deserialize<HandoffManifest>(json)!;
            Assert.Equal(ExecutionMode.BareHost, roundTripped.Workspaces[0].ExecutionMode);
            Assert.Equal(ExecutionMode.ContainerSandbox, roundTripped.Workspaces[1].ExecutionMode);

            var storeMock = new Mock<IMachineBindingsStore>();
            storeMock.Setup(s => s.Load()).Returns(new MachineBindingsDocument());
            var wslMetaMock = new Mock<IWslMetadataService>();
            wslMetaMock.Setup(m => m.GetDefaultDistributionName()).Returns("Ubuntu-24.04");
            var gitCliMock = new Mock<IGitCliRunner>();
            gitCliMock.Setup(g => g.ExecuteAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitCommandResult(0, "true", string.Empty, TimeSpan.Zero));

            var resolver = new HandoffBindingResolver(
                storeMock.Object,
                Mock.Of<ILocalRepositoryDiscoveryService>(),
                wslMetaMock.Object,
                gitCliMock.Object,
                NullLogger<HandoffBindingResolver>.Instance);

            var plans = await resolver.ResolveBindingsAsync(
                roundTripped,
                explicitBindings: new Dictionary<Guid, WorkspaceMachineBinding>
                {
                    [bareUid] = new() { RepositoryPath = bareRepo, WslDistribution = "Ubuntu-24.04" },
                    [sandboxUid] = new() { RepositoryPath = sandboxRepo, WslDistribution = null }
                });

            var barePlan = Assert.Single(plans, p => p.WorkspaceUid == bareUid);
            Assert.NotNull(barePlan.ResolvedBinding);
            Assert.Null(barePlan.ResolvedBinding!.WslDistribution);

            var sandboxPlan = Assert.Single(plans, p => p.WorkspaceUid == sandboxUid);
            Assert.NotNull(sandboxPlan.ResolvedBinding);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal("Ubuntu-24.04", sandboxPlan.ResolvedBinding!.WslDistribution);
            }
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomContainerImage_UsesWritableTmpHomeAndTmpfs_MountsNuGetOutsideHomeWithSymlink_AndFlagsLegacyDrift(bool isRestrictedReadOnly)
    {
        var tempRoot = Directory.CreateTempSubdirectory("ncf-1194-custom-");
        try
        {
            var hostWorkspace = Path.Combine(tempRoot.FullName, "wks");
            var nugetConfigPath = Path.Combine(tempRoot.FullName, "NuGet.Config");
            Directory.CreateDirectory(hostWorkspace);
            await File.WriteAllTextAsync(nugetConfigPath, "<configuration><packageSources><clear /></packageSources></configuration>");

            var options = new ContainerExecutorOptions
            {
                ContainerNameOrId = isRestrictedReadOnly ? "ncf-custom-ro" : "ncf-custom-std",
                ContainerImage = "mcr.microsoft.com/dotnet/sdk:10.0",
                HostWorkspacePath = hostWorkspace,
                UserUidGid = "1000:1000",
                IsRestrictedReadOnly = isRestrictedReadOnly,
                MountPackageCaches = false,
                MountHostSdks = false,
                NugetConfigPath = isRestrictedReadOnly ? null : nugetConfigPath
            };

            Assert.Equal("/tmp/ncf-home-1000", ContainerMountAndDriftBuilder.ResolveContainerHomePath(options));

            var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
            Assert.Contains("HOME=/tmp/ncf-home-1000", args);

            var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
            Assert.DoesNotContain(mounts, m => m.ContainerPath == "/tmp");
            Assert.DoesNotContain(mounts, m => m.ContainerPath.StartsWith("/tmp/ncf-home-1000", StringComparison.OrdinalIgnoreCase));

            if (isRestrictedReadOnly)
            {
                Assert.Contains(args, a => a.StartsWith("/tmp:rw,", StringComparison.Ordinal));
                Assert.DoesNotContain(mounts, m => m.ContainerPath.EndsWith("NuGet.Config", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                var nugetMount = Assert.Single(mounts, m => m.ContainerPath == ContainerExecutorOptions.CustomImageNuGetConfigContainerPath);
                Assert.True(nugetMount.IsReadOnly);
            }

            // Verify shell preamble sets HOME=/tmp/ncf-home-1000 and symlinks NuGet.Config in Standard mode
            var stdinBuffer = new MemoryStream();
            var stdinWriter = new StreamWriter(stdinBuffer, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            var streamSession = new Mock<IProcessStreamSession>();
            streamSession.SetupGet(s => s.StandardInput).Returns(stdinWriter);
            streamSession.SetupGet(s => s.StandardOutput).Returns(new StreamReader(new MemoryStream()));
            var runnerMock = new Mock<IProcessRunner>();
            runnerMock.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(streamSession.Object);

            using var shell = new PersistentContainerShellSession(options, runnerMock.Object, Mock.Of<IOperationsTelemetryService>(), NullLogger.Instance);
            shell.Start();
            await shell.WriteEnvironmentPreambleAsync();
            await stdinWriter.FlushAsync();
            var preamble = Encoding.UTF8.GetString(stdinBuffer.ToArray());

            Assert.Contains("export HOME=\"/tmp/ncf-home-1000\"", preamble);
            if (!isRestrictedReadOnly)
            {
                Assert.Contains("mkdir -p \"$HOME/.nuget/NuGet\"", preamble);
                Assert.Contains($"ln -sf '{ContainerExecutorOptions.CustomImageNuGetConfigContainerPath}' \"$HOME/.nuget/NuGet/NuGet.Config\"", preamble);
            }

            // Drift detection flags legacy /tmp bind mount (RestrictedReadOnly) or legacy in-$HOME NuGet.Config mount (Standard)
            var baseMountsOut = string.Concat(mounts.Select(m => $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
            var legacyMountsOut = isRestrictedReadOnly
                ? baseMountsOut + "/tmp=/legacy/tmp=false;"
                : baseMountsOut.Replace(
                    ContainerExecutorOptions.CustomImageNuGetConfigContainerPath,
                    "/tmp/ncf-home-1000/.nuget/NuGet/NuGet.Config",
                    StringComparison.Ordinal);

            var driftRunner = CreateDriftRunner(
                options,
                legacyMountsOut,
                envOut: isRestrictedReadOnly ? "NPM_CONFIG_OFFLINE=true\nnpm_config_offline=true\n" : string.Empty);

            var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(driftRunner.Object, options);
            Assert.NotNull(drift);
            Assert.Contains(isRestrictedReadOnly ? "/tmp (expected absent)" : "/tmp/ncf-home-1000/.nuget/NuGet/NuGet.Config (expected absent)", drift);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ResolveDotnetRootPath_MatchesPathPrecedence_SupportsRootDotnet_AndDetectsStandardModeDrift()
    {
        // 1. HostSdkDiscoveryService.ProbeScript includes "$HOME/.dotnet" in PATH
        Assert.Contains("\"$HOME/.dotnet\"", HostSdkDiscoveryService.ProbeScript);
        var discoveredUserFirst = HostSdkDiscoveryService.ParseDiscoveryOutput(
            """
            ---ENV---
            DOTNET_ROOT=/home/alice/.dotnet
            ---CMD---
            dotnet=/home/alice/.dotnet/dotnet=/home/alice/.dotnet/dotnet
            ---DIR---
            /usr/share/dotnet
            /home/alice/.dotnet
            """);
        Assert.Equal("/home/alice/.dotnet", HostSdkDiscoveryService.ResolveMountableDotnetRoot(discoveredUserFirst));

        // 2. When ~/.dotnet appears before /usr/share/dotnet, BOTH PATH and DOTNET_ROOT select /ncf-home/.dotnet
        var userFirstOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-user-dotnet-first",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/alice/wks",
            MountPackageCaches = false,
            MountHostSdks = true,
            SdkMountPaths = ["/home/alice/.dotnet", "/usr/share/dotnet"]
        };
        var userFirstPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(userFirstOptions).Split(':');
        Assert.True(Array.IndexOf(userFirstPath, "/ncf-home/.dotnet") < Array.IndexOf(userFirstPath, "/usr/share/dotnet"));
        Assert.Equal("/ncf-home/.dotnet", ContainerMountAndDriftBuilder.ResolveDotnetRootPath(userFirstOptions));

        // 3. When /usr/share/dotnet appears before ~/.dotnet without DotnetRootPath, BOTH PATH and DOTNET_ROOT select /usr/share/dotnet
        var systemFirstOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-sys-dotnet-first",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/alice/wks",
            MountPackageCaches = false,
            MountHostSdks = true,
            SdkMountPaths = ["/usr/share/dotnet", "/home/alice/.dotnet"]
        };
        var systemFirstPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(systemFirstOptions).Split(':');
        Assert.True(Array.IndexOf(systemFirstPath, "/usr/share/dotnet") < Array.IndexOf(systemFirstPath, "/ncf-home/.dotnet"));
        Assert.Equal("/usr/share/dotnet", ContainerMountAndDriftBuilder.ResolveDotnetRootPath(systemFirstOptions));

        // 4. Explicit DotnetRootPath overrides order for both PATH and DOTNET_ROOT
        var explicitRootOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-explicit-dotnet",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/alice/wks",
            MountPackageCaches = false,
            MountHostSdks = true,
            DotnetRootPath = "/home/alice/.dotnet",
            SdkMountPaths = ["/usr/share/dotnet", "/home/alice/.dotnet"]
        };
        var explicitPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(explicitRootOptions).Split(':');
        Assert.True(Array.IndexOf(explicitPath, "/ncf-home/.dotnet") < Array.IndexOf(explicitPath, "/usr/share/dotnet"));
        Assert.Equal("/ncf-home/.dotnet", ContainerMountAndDriftBuilder.ResolveDotnetRootPath(explicitRootOptions));

        // 5. /root/.dotnet is recognized as a user dotnet root in both Standard and RestrictedReadOnly
        Assert.True(ContainerMountAndDriftBuilder.IsUserDotnetRoot("/root/.dotnet"));
        var rootDotnetStd = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/root/wks",
            MountPackageCaches = false,
            MountHostSdks = true,
            SdkMountPaths = ["/root/.dotnet"]
        };
        Assert.Equal("/ncf-home/.dotnet", ContainerMountAndDriftBuilder.ResolveDotnetRootPath(rootDotnetStd));
        Assert.Contains(ContainerMountAndDriftBuilder.BuildVolumeMounts(rootDotnetStd),
            m => m.HostPath == "/root/.dotnet" && m.ContainerPath == "/ncf-home/.dotnet" && !m.IsReadOnly);

        var rootDotnetRo = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/root/wks",
            IsRestrictedReadOnly = true,
            MountPackageCaches = false,
            MountHostSdks = true,
            MountHostDotnetTools = true,
            DotnetRootPath = "/root/.dotnet",
            SdkMountPaths = ["/root/.dotnet"]
        };
        Assert.Equal(ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath, ContainerMountAndDriftBuilder.ResolveDotnetRootPath(rootDotnetRo));
        var rootDotnetRoPath = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(rootDotnetRo).Split(':');
        Assert.Equal($"{ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath}/tools", rootDotnetRoPath[0]);
        Assert.Equal(ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath, rootDotnetRoPath[1]);
        Assert.Contains(ContainerMountAndDriftBuilder.BuildVolumeMounts(rootDotnetRo),
            m => m.HostPath == "/root/.dotnet" && m.ContainerPath == ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath && m.IsReadOnly);

        // 6. Standard-mode managed container flags stale DOTNET_ROOT in drift detection
        var stdMountsOut = string.Concat(ContainerMountAndDriftBuilder.BuildVolumeMounts(userFirstOptions)
            .Select(m => $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));
        var staleDotnetRootRunner = CreateDriftRunner(userFirstOptions, stdMountsOut, envOut: "DOTNET_ROOT=/usr/share/dotnet\n");
        var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(staleDotnetRootRunner.Object, userFirstOptions);
        Assert.NotNull(drift);
        Assert.Contains("DOTNET_ROOT='/ncf-home/.dotnet'", drift);
    }

    [Fact]
    public async Task ExitCodeMinus1Diagnostics_ClassifyLocaleIndependentLaunchFailuresAsDockerUnavailable()
    {
        var wslOptions = new ContainerExecutorOptions { UseWsl = true, WslDistribution = "Ubuntu-24.04", ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage };

        // 1. SystemProcessRunner emits locale-independent launch marker on missing executable (ExitCode = -1)
        var realRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var launchFailure = realRunner.Run(new ProcessStartSpec { FileName = "ncf-nonexistent-docker-binary-1194" });
        Assert.Equal(-1, launchFailure.ExitCode);
        Assert.Contains(SystemProcessRunner.ProcessLaunchFailureMarkerPrefix, launchFailure.StandardError, StringComparison.Ordinal);

        var asyncLaunchFailure = await realRunner.RunAsync(new ProcessStartSpec { FileName = "ncf-nonexistent-docker-binary-1194" });
        Assert.Equal(-1, asyncLaunchFailure.ExitCode);
        Assert.Contains(SystemProcessRunner.ProcessLaunchFailureMarkerPrefix, asyncLaunchFailure.StandardError, StringComparison.Ordinal);

        var streamChunks = new List<ProcessStreamChunk>();
        await foreach (var chunk in realRunner.RunStreamingAsync(new ProcessStartSpec { FileName = "ncf-nonexistent-docker-binary-1194" }))
        {
            streamChunks.Add(chunk);
        }
        Assert.Contains(streamChunks, c => c.Kind == ProcessStreamKind.StandardError && c.Text.Contains(SystemProcessRunner.ProcessLaunchFailureMarkerPrefix, StringComparison.Ordinal));
        Assert.Contains(streamChunks, c => c.Kind == ProcessStreamKind.Exit && c.ExitCode == -1);
        Assert.True(ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
            launchFailure.ExitCode,
            launchFailure.StandardOutput,
            launchFailure.StandardError,
            wslOptions,
            out var markerDiagnostic));
        Assert.Contains("Docker Engine inside WSL distribution 'Ubuntu-24.04'", markerDiagnostic);

        // 2. Non-English localized stderr with ExitCode = -1 still diagnoses as DockerUnavailable
        Assert.True(ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
            -1,
            string.Empty,
            "Das System kann die angegebene Datei nicht finden",
            wslOptions,
            out var localizedDiagnostic));
        Assert.Contains("Docker Engine inside WSL distribution 'Ubuntu-24.04'", localizedDiagnostic);
        Assert.DoesNotContain("WSL Integration", localizedDiagnostic, StringComparison.OrdinalIgnoreCase);

        // 3. InspectImage returns DockerUnavailable (never Missing) on ExitCode = -1
        var inspectRunner = new Mock<IProcessRunner>();
        inspectRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(launchFailure);
        var inspection = ContainerMountAndDriftBuilder.InspectImage(inspectRunner.Object, ContainerExecutorOptions.DefaultAgentBaseImage, wslOptions, TimeSpan.FromDays(14));
        Assert.Equal(ContainerImageInspectionStatus.DockerUnavailable, inspection.Status);

        // 4. BuildLocalAgentBaseImage throws DockerUnavailableException (not ContainerImageBuildException) on ExitCode = -1
        var buildRunner = new Mock<IProcessRunner>();
        buildRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(-1, string.Empty, "Le fichier spécifié est introuvable"));
        Assert.Throws<DockerUnavailableException>(() =>
            ContainerMountAndDriftBuilder.BuildLocalAgentBaseImage(buildRunner.Object, ContainerExecutorOptions.DefaultAgentBaseImage, wslOptions, NullLogger.Instance));
    }

    [Fact]
    public async Task DetectContainerDriftCoreAsync_DetectsImageIdMismatchAndInspectFailure()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-img-id-drift",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/alice/wks",
            MountPackageCaches = false,
            MountHostSdks = false
        };
        var mountsOut = string.Concat(ContainerMountAndDriftBuilder.BuildVolumeMounts(options)
            .Select(m => $"{m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));

        // 1. Tag matches but container image ID differs from rebuilt target tag ID -> Image mismatch drift
        var rebuiltRunner = CreateDriftRunner(
            options,
            mountsOut,
            envOut: "DOTNET_ROOT=/usr/share/dotnet\n",
            containerImageIdOut: "sha256:old-container-id",
            targetImageIdOut: "sha256:new-rebuilt-id");
        var idMismatch = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(rebuiltRunner.Object, options);
        Assert.NotNull(idMismatch);
        Assert.Contains("Image mismatch", idMismatch);

        // 2. Non-zero docker image inspect exit returns deterministic failure string
        var failedTargetInspect = CreateDriftRunner(options, mountsOut, envOut: "DOTNET_ROOT=/usr/share/dotnet\n", targetImageInspectExitCode: 1);
        var inspectFailure = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(failedTargetInspect.Object, options);
        Assert.NotNull(inspectFailure);
        Assert.Contains("Failed to inspect target image", inspectFailure);
    }

    [Fact]
    public async Task PersistentContainerShellSession_IsolatesPerCommandEnvAndConfiguresSafeDirectoryOncePerSession()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-shell-isolation",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            IsRestrictedReadOnly = true,
            MountPackageCaches = true,
            MountHostSdks = false
        };

        var stdinBuffer = new MemoryStream();
        var stdinWriter = new StreamWriter(stdinBuffer, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        var stdoutBytes = Encoding.UTF8.GetBytes("__NCF_SENTINEL_1__ 0\n__NCF_SENTINEL_2__ 0\n");
        var stdoutStream = new MemoryStream(stdoutBytes);
        var streamSession = new Mock<IProcessStreamSession>();
        streamSession.SetupGet(s => s.StandardInput).Returns(stdinWriter);
        streamSession.SetupGet(s => s.StandardOutput).Returns(new StreamReader(stdoutStream, Encoding.UTF8));

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(streamSession.Object);

        using var session = new PersistentContainerShellSession(options, runnerMock.Object, Mock.Of<IOperationsTelemetryService>(), NullLogger.Instance);
        session.Start();

        await session.WriteEnvironmentPreambleAsync();
        await session.ExecuteFramedCommandAsync(
            "/workspace",
            "echo run1",
            "__NCF_SENTINEL_1__",
            30,
            "cmd-1",
            new HeadTailBuffer(4096),
            Stopwatch.StartNew(),
            new Dictionary<string, string>
            {
                ["PATH"] = "/custom/bin",
                ["OPENAI_API_KEY"] = "secret-must-be-filtered",
                ["HTTPS_PROXY"] = "http://blocked-proxy:8080",
                ["CUSTOM_CMD_FLAG"] = "value-1"
            },
            CancellationToken.None);

        await session.WriteEnvironmentPreambleAsync();
        await session.ExecuteFramedCommandAsync(
            "/workspace",
            "echo run2",
            "__NCF_SENTINEL_2__",
            30,
            "cmd-2",
            new HeadTailBuffer(4096),
            Stopwatch.StartNew(),
            environmentVariables: null,
            CancellationToken.None);

        await stdinWriter.FlushAsync();
        var script = Encoding.UTF8.GetString(stdinBuffer.ToArray());

        // 1. Base session PATH export preserved on both preambles; per-command override is strictly inside subshell
        Assert.Contains($"export PATH=\"{ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(options)}\"", script);
        Assert.DoesNotContain("\nexport PATH='/custom/bin'\n", script);
        Assert.DoesNotContain("OPENAI_API_KEY", script);
        Assert.Contains("export CUSTOM_CMD_FLAG='value-1'; export HTTP_PROXY=\"\" HTTPS_PROXY=\"\" ALL_PROXY=\"\"; bash --noprofile --norc", script);

        // 2. safe.directory configured once per session startup using --replace-all
        var safeDirOccurrences = script.Split("git config --global --replace-all safe.directory '*'", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, safeDirOccurrences);
    }

    private static Mock<IProcessRunner> CreateDriftRunner(
        ContainerExecutorOptions options,
        string mountsOut,
        string envOut,
        string tmpfsOut = "",
        string containerImageIdOut = "sha256:testimageid",
        string targetImageIdOut = "sha256:testimageid",
        int targetImageInspectExitCode = 0)
    {
        var runner = new Mock<IProcessRunner>();
        void SetupToken(string token, ProcessExecutionResult result)
        {
            runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(result);
            runner.Setup(r => r.Run(It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token))))
                .Returns(result);
        }

        var effectiveUser = options.IsRestrictedReadOnly ? ContainerExecutorOptions.RestrictedReadOnlyUserUidGid : (options.UserUidGid ?? string.Empty);
        var isOffline = options.IsRestrictedReadOnly || options.DisableNetwork;

        SetupToken("{{range .Mounts}}{{.Destination}}={{.Source}}={{.RW}};{{end}}", new ProcessExecutionResult(0, mountsOut, string.Empty));
        SetupToken("{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}", new ProcessExecutionResult(0, tmpfsOut, string.Empty));
        SetupToken("{{.Config.Image}}", new ProcessExecutionResult(0, (options.ContainerImage ?? ContainerExecutorOptions.DefaultAgentBaseImage) + "\n", string.Empty));
        SetupToken("{{.Image}}", new ProcessExecutionResult(0, containerImageIdOut + "\n", string.Empty));
        SetupToken("{{.Id}}", new ProcessExecutionResult(targetImageInspectExitCode, targetImageInspectExitCode == 0 ? targetImageIdOut + "\n" : string.Empty, targetImageInspectExitCode == 0 ? string.Empty : "No such image"));
        SetupToken("{{.Config.User}}", new ProcessExecutionResult(0, effectiveUser + "\n", string.Empty));
        SetupToken("{{.HostConfig.ReadonlyRootfs}}", new ProcessExecutionResult(0, options.IsRestrictedReadOnly.ToString().ToLowerInvariant() + "\n", string.Empty));
        SetupToken("{{.HostConfig.NetworkMode}}", new ProcessExecutionResult(0, (isOffline ? "none" : "bridge") + "\n", string.Empty));
        SetupToken("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}", new ProcessExecutionResult(0, isOffline ? string.Empty : $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};", string.Empty));
        SetupToken("{{range .Config.Env}}{{.}}\n{{end}}", new ProcessExecutionResult(0, envOut, string.Empty));
        return runner;
    }
}
