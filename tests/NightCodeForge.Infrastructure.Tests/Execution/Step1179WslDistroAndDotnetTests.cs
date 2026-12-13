using System.IO;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Tests.Fixtures;

namespace NightCodeForge.Infrastructure.Tests.Execution;

[Collection("WslEnvironment")]
public sealed class Step1179WslDistroAndDotnetTests
{
    [Fact]
    public void AddNightCodeForgeExecutionInfrastructure_BindsExecutionEnvironmentDefaultWslDistribution()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{ExecutionEnvironmentProviderOptions.SectionName}:DefaultWslDistribution"] = "Ubuntu-24.04",
                [$"{ExecutionEnvironmentProviderOptions.SectionName}:UseWslForContainers"] = "true"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddNightCodeForgeExecutionInfrastructure();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ExecutionEnvironmentProviderOptions>>().Value;

        Assert.Equal("Ubuntu-24.04", options.DefaultWslDistribution);
        Assert.True(options.UseWslForContainers);
    }

    [Fact]
    public void WslMetadataService_EnforcesDistroPrecedence_FiltersDockerDesktop_ParsesFrenchHeader_AndCachesPerDistroUser()
    {
        var previousEnv = Environment.GetEnvironmentVariable("NCF_WSL_DISTRIBUTION");
        try
        {
            // 1. NCF_WSL_DISTRIBUTION > DefaultWslDistribution
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", "EnvDistro");
            var runnerMock = new Mock<IProcessRunner>(MockBehavior.Strict);
            var envWinsService = new WslMetadataService(
                runnerMock.Object,
                Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "ConfiguredDistro" }),
                isWindowsOverride: true,
                NullLogger<WslMetadataService>.Instance);
            Assert.Equal("EnvDistro", envWinsService.GetDefaultDistributionName());

            // 2. DefaultWslDistribution > wsl.exe discovery
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", null);
            var configWinsService = new WslMetadataService(
                runnerMock.Object,
                Options.Create(new ExecutionEnvironmentProviderOptions { DefaultWslDistribution = "ConfiguredDistro" }),
                isWindowsOverride: true,
                NullLogger<WslMetadataService>.Instance);
            Assert.Equal("ConfiguredDistro", configWinsService.GetDefaultDistributionName());

            // 3. French locale header + * docker-desktop + WSL_UTF8=1 + fallback to Ubuntu
            var wslSpecs = new List<ProcessStartSpec>();
            var wslRunner = new Mock<IProcessRunner>();
            wslRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
                .Callback<ProcessStartSpec>(spec => wslSpecs.Add(spec))
                .Returns<ProcessStartSpec>(spec =>
                {
                    var args = string.Join(' ', spec.ArgumentList ?? []);
                    if (args.Contains("--list --verbose", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(
                            0,
                            "  NOM                   ÉTAT           VERSION\r\n* docker-desktop        Running         2\r\n  docker-desktop-data   Stopped         2\r\n  Ubuntu-24.04          Running         2\r\n",
                            string.Empty);
                    }

                    if (args.Contains("-d Ubuntu-24.04", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, "alice\n", string.Empty);
                    }

                    if (args.Contains("-d Debian", StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, "bob\n", string.Empty);
                    }

                    return new ProcessExecutionResult(1, string.Empty, "unexpected command");
                });

            var discoveryService = new WslMetadataService(
                wslRunner.Object,
                Options.Create(new ExecutionEnvironmentProviderOptions()),
                isWindowsOverride: true,
                NullLogger<WslMetadataService>.Instance);

            Assert.Equal("Ubuntu-24.04", discoveryService.GetDefaultDistributionName());
            Assert.Contains(wslSpecs, s =>
                s.EnvironmentVariables != null &&
                s.EnvironmentVariables.TryGetValue("WSL_UTF8", out var utf8) &&
                utf8 == "1");

            // Per-distro GetDefaultUserName caching & -d <distro> propagation
            Assert.Equal("alice", discoveryService.GetDefaultUserName("Ubuntu-24.04"));
            Assert.Equal("bob", discoveryService.GetDefaultUserName("Debian"));
            Assert.Equal("alice", discoveryService.GetDefaultUserName("Ubuntu-24.04"));
            Assert.Equal("bob", discoveryService.GetDefaultUserName("Debian"));

            Assert.Single(wslSpecs, s => s.ArgumentList != null && s.ArgumentList.Contains("Ubuntu-24.04"));
            Assert.Single(wslSpecs, s => s.ArgumentList != null && s.ArgumentList.Contains("Debian"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("NCF_WSL_DISTRIBUTION", previousEnv);
        }
    }

    [Fact]
    public async Task GitCliRunner_MirrorSync_PathResolver_And_ContainerFactory_PropagateWorkspaceDistroAndSafeDirectory()
    {
        var wslMock = new Mock<IWslMetadataService>();
        wslMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-Default");
        wslMock.Setup(w => w.GetDefaultUserName("Debian-Dev")).Returns("devuser");
        wslMock.Setup(w => w.GetDefaultUserName("Ubuntu-Default")).Returns("ubuntuuser");

        var options = Options.Create(new ExecutionEnvironmentProviderOptions());
        var pathResolver = new WorkspacePathResolver(wslMock.Object, options);

        // WorkspacePathResolver honors explicit distribution for GetWslUserName + ToHostPath
        Assert.Equal("devuser", pathResolver.GetWslUserName("Debian-Dev"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(
                @"\\wsl.localhost\Debian-Dev\home\devuser\repo",
                pathResolver.ToHostPath("/home/devuser/repo", "Debian-Dev"));
        }

        // GitCliRunner targets -d Debian-Dev and prepends -c safe.directory=*
        var processRunner = new Mock<IProcessRunner>();
        ProcessStartSpec? capturedGitSpec = null;
        processRunner
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => capturedGitSpec = spec)
            .ReturnsAsync(new ProcessExecutionResult(0, "ok\n", string.Empty));

        var gitRunner = new GitCliRunner(processRunner.Object, pathResolver, wslMock.Object, NullLogger<GitCliRunner>.Instance)
        {
            SkipDirectoryValidation = true,
            IsWindowsOverride = true
        };

        await gitRunner.ExecuteAsync(
            "/home/devuser/repo",
            ["status", "--short"],
            timeoutSeconds: 30,
            environmentVariables: null,
            wslDistribution: "Debian-Dev");

        Assert.NotNull(capturedGitSpec);
        Assert.Equal("wsl.exe", capturedGitSpec!.FileName);
        var gitArgs = capturedGitSpec.ArgumentList!.ToList();
        Assert.Equal("-d", gitArgs[0]);
        Assert.Equal("Debian-Dev", gitArgs[1]);
        var gitIdx = gitArgs.IndexOf("git");
        Assert.True(gitIdx > 1);
        Assert.Equal(["git", "-c", "core.pager=cat", "-c", "safe.directory=*", "-C", "/home/devuser/repo", "status", "--short"], gitArgs.Skip(gitIdx).ToArray());

        // GitMirrorSyncService propagates workspace.WslDistribution
        var cliMock = new Mock<IGitCliRunner>();
        cliMock.Setup(c => c.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                "Debian-Dev",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCommandResult(0, string.Empty, string.Empty, TimeSpan.Zero));

        var alertMock = new Mock<IGitAlertNotifier>();
        var mirrorSync = new GitMirrorSyncService(
            cliMock.Object,
            alertMock.Object,
            pathResolver,
            wslMock.Object,
            Options.Create(new GitMirrorOptions()),
            NullLogger<GitMirrorSyncService>.Instance);

        var hostRepoDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ncf-1179-repo-{Guid.NewGuid():N}"));
        try
        {
            var workspace = new Workspace
            {
                Id = 42,
                Name = "CustomDistroWs",
                RepositoryPath = hostRepoDir.FullName,
                Ext4MirrorPath = "/home/devuser/.nightcodeforge/wks/42/clone",
                DefaultBaseBranch = "main",
                WslDistribution = "Debian-Dev",
                UseWslForContainers = true
            };

            await mirrorSync.PullFromHostAsync(workspace.Ext4MirrorPath, "main", "Debian-Dev");
            await mirrorSync.PushToHostAsync(workspace.Ext4MirrorPath, 7, "Debian-Dev");
            await mirrorSync.PushBaseBranchToHostAsync(workspace.Ext4MirrorPath, "main", "Debian-Dev");

            cliMock.Verify(c => c.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                "Debian-Dev",
                It.IsAny<CancellationToken>()), Times.AtLeast(3));

            // ContainerEnvironmentFactory DefaultWslDistribution falls back to pathResolver.GetWslDistributionName()
            var sdkMock = new Mock<IHostSdkDiscoveryService>();
            sdkMock.Setup(s => s.DiscoverSdkDetails(It.IsAny<string?>()))
                .Returns(new HostSdkDiscoveryDetails(["/usr/share/dotnet"], new Dictionary<string, string>(), new Dictionary<string, string>()));
            var identityMock = new Mock<IHostUserIdentityResolver>();
            identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .Returns("1000:1000");

            var factory = new ContainerEnvironmentFactory(
                processRunner.Object,
                Options.Create(new ExecutionEnvironmentProviderOptions { UseWslForContainers = true }),
                Options.Create(new SecurityOptions()),
                pathResolver,
                sdkMock.Object,
                identityMock.Object,
                new Mock<IOperationsTelemetryService>().Object,
                new Mock<ICompanionToolInstaller>().Object,
                NullLogger<NightCodeForgeContainerExecutor>.Instance);

            Assert.Equal("Ubuntu-Default", factory.DefaultWslDistribution);

            var scope = factory.BuildWorkspaceScope(workspace, SandboxSecurityTier.Standard);
            Assert.Equal("Debian-Dev", scope.WslDistribution);
        }
        finally
        {
            hostRepoDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompanionToolInstaller_And_Runners_UseDotnetBootstrapSnippet_And_DefaultDistroFallback()
    {
        var specs = new List<ProcessStartSpec>();
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => specs.Add(spec))
            .ReturnsAsync(new ProcessExecutionResult(0, "Package Id      Version      Commands\npmad.csharpnav 1.0.0 csnav\n", string.Empty));

        var wslMock = new Mock<IWslMetadataService>();
        wslMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-24.04");
        wslMock.Setup(w => w.GetDefaultUserName(It.IsAny<string?>())).Returns("alice");

        var installer = new CompanionToolInstaller(
            runnerMock.Object,
            Options.Create(new SecurityOptions()),
            wslMock.Object,
            NullLogger<CompanionToolInstaller>.Instance);

        var installed = await installer.IsToolInstalledAsync("csnav", useWsl: true);
        Assert.True(installed);
        Assert.Single(specs);
        var listArgs = string.Join(' ', specs[0].ArgumentList!);
        Assert.Contains("-d Ubuntu-24.04", listArgs);
        Assert.Contains("$HOME/.dotnet", listArgs);
        Assert.Contains("$HOME/.dotnet/tools", listArgs);
        Assert.Contains("DOTNET_ROOT", listArgs);
        Assert.Contains("exec dotnet", listArgs);

        await installer.EnsureToolInstalledAsync("diffguard", useWsl: true);
        var installSpec = specs.Last();
        var installArgs = string.Join(' ', installSpec.ArgumentList!);
        Assert.Contains("-d Ubuntu-24.04", installArgs);
        Assert.Contains("DOTNET_ROOT", installArgs);
        Assert.Contains("$HOME/.dotnet:$HOME/.dotnet/tools", installArgs);
        Assert.Contains("Pmad.DiffGuard", installArgs);

        var devSkimSpecs = new List<ProcessStartSpec>();
        var devSkimRunnerMock = new Mock<IProcessRunner>();
        devSkimRunnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => devSkimSpecs.Add(spec))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "simulated exit"));
        var devSkimCompanionMock = new Mock<ICompanionToolInstaller>();
        devSkimCompanionMock.Setup(c => c.IsToolInstalledAsync("devskim", It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var devSkimGitCliMock = new Mock<IGitCliRunner>();
        devSkimGitCliMock.Setup(c => c.ExecuteRawAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitRawCommandResult(0, Encoding.UTF8.GetBytes("Program.cs\0"), string.Empty, TimeSpan.Zero));
        var devSkimGitMgrMock = new Mock<IGitWorkspaceManager>();
        devSkimGitMgrMock
            .Setup(m => m.ResolveEffectiveBaseBranchAsync(It.IsAny<Workspace>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("main");
        var tempScanDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ncf-1179-devskim-{Guid.NewGuid():N}"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempScanDir.FullName, "Program.cs"), "class Program {}");
            var devSkimRunner = new DevSkimSastRunner(
                devSkimRunnerMock.Object,
                devSkimGitCliMock.Object,
                devSkimGitMgrMock.Object,
                new WorkspacePathResolver(wslMock.Object, Options.Create(new ExecutionEnvironmentProviderOptions { UseWslForContainers = true })),
                devSkimCompanionMock.Object,
                Options.Create(new SecurityOptions()),
                NullLogger<DevSkimSastRunner>.Instance);

            await Assert.ThrowsAsync<NightCodeForge.Core.Exceptions.SecurityScanExecutionException>(() =>
                devSkimRunner.RunAsync(new DevSkimScanRequest(
                    new Workspace
                    {
                        Id = 1,
                        RepositoryPath = tempScanDir.FullName,
                        ExecutionMode = ExecutionMode.WslDirect,
                        WslDistribution = "Debian-Dev",
                        DefaultBaseBranch = "main"
                    },
                    new ForgeTask { Id = 2, WorkspaceId = 1, BaseBranch = "main" },
                    tempScanDir.FullName,
                    new SecuritySastOptions(),
                    "sast")));

            var devSkimSpec = Assert.Single(devSkimSpecs);
            var devSkimCmd = string.Join(' ', devSkimSpec.ArgumentList!);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal("wsl.exe", devSkimSpec.FileName);
                Assert.Contains("-d Debian-Dev", devSkimCmd);
            }
            else
            {
                Assert.Equal("bash", devSkimSpec.FileName);
            }
            Assert.Contains("DOTNET_ROOT", devSkimCmd);
            Assert.Contains("$HOME/.dotnet:$HOME/.dotnet/tools", devSkimCmd);
        }
        finally
        {
            tempScanDir.Delete(recursive: true);
        }

        var devSkimWslSpec = DevSkimSastRunner.BuildProcessStartSpec(
            ["analyze", "-I", "~/repo", "-O", "/tmp/out.sarif", "-f", "sarif"],
            useWsl: true,
            wslDistro: "Debian-Dev",
            timeoutSeconds: 60);
        Assert.Equal("wsl.exe", devSkimWslSpec.FileName);
        var devSkimWslCmd = string.Join(' ', devSkimWslSpec.ArgumentList!);
        Assert.Contains("-d Debian-Dev", devSkimWslCmd);
        Assert.Contains("DOTNET_ROOT", devSkimWslCmd);
        Assert.Contains("$HOME/.dotnet:$HOME/.dotnet/tools", devSkimWslCmd);

        var diffGuardSpec = DiffGuardCliRunner.BuildProcessStartSpec(
            "~/repo",
            "/tmp/cfg.json",
            ["--base", "main"],
            useWsl: true,
            wslDistribution: "Debian-Dev",
            timeoutSeconds: 60,
            apiKey: null,
            onOutputLine: null);
        var diffGuardCmd = string.Join(' ', diffGuardSpec.ArgumentList!);
        Assert.Contains("-d Debian-Dev", diffGuardCmd);
        Assert.Contains("DOTNET_ROOT", diffGuardCmd);
        Assert.Contains("$HOME/.dotnet:$HOME/.dotnet/tools", diffGuardCmd);
    }

    [Fact]
    public async Task ExecutionEnvironmentProvider_WslDirect_InstallsCompanionToolsOnce_AndRespectsMountHostDotnetTools()
    {
        var companionMock = new Mock<ICompanionToolInstaller>();
        var wslMock = new Mock<IWslMetadataService>();
        wslMock.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu-24.04");
        var factoryMock = new Mock<IContainerEnvironmentFactory>();

        var provider = new TestExecutionEnvironmentProviderBuilder
        {
            CompanionToolInstaller = companionMock.Object,
            WslMetadataService = wslMock.Object
        };

        var runnerMock = new Mock<IProcessRunner>();
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        var gitMock = new Mock<IGitWorkspaceManager>();
        var sut = new ExecutionEnvironmentProvider(
            new BareHostExecutionEnvironment(runnerMock.Object, pathResolverMock.Object),
            runnerMock.Object,
            gitMock.Object,
            factoryMock.Object,
            wslMock.Object,
            companionMock.Object,
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var ws = new Workspace
        {
            Id = 10,
            Name = "WslDirectWorkspace",
            ExecutionMode = ExecutionMode.WslDirect,
            RepositoryPath = "/home/user/repo",
            WslDistribution = null
        };

        var env = await sut.GetEnvironmentAsync(ws);
        Assert.IsType<WslExecutionEnvironment>(env);
        companionMock.Verify(
            c => c.EnsureToolsInstalledAsync(CodeStack.DotNet, true, "Ubuntu-24.04", It.IsAny<CancellationToken>()),
            Times.Once);

        // SystemNightwatch / scope with MountHostDotnetTools = false skips companion installation
        var noToolsScope = new SandboxScopeDescriptor(
            scopeKind: SandboxScopeKind.SystemNightwatch,
            executionMode: ExecutionMode.WslDirect,
            securityTier: SandboxSecurityTier.RestrictedReadOnly,
            mountTable: SandboxMountTable.ForNightwatch(null, null, null, null),
            workspaceId: null,
            taskId: null,
            containerImage: ContainerExecutorOptions.DefaultAgentBaseImage,
            containerName: "nw",
            repositoryPath: "/home/user/repo",
            virtualRootPath: "/workspace",
            defaultWorkingDirectory: "~/.nightcodeforge/nw",
            scopeCacheKey: "nw-wsl-direct-no-tools",
            hostWorkspacePath: "~/.nightcodeforge/nw",
            mountHostDotnetTools: false,
            wslDistribution: "Debian-Dev");

        await sut.GetEnvironmentAsync(noToolsScope);
        companionMock.Verify(
            c => c.EnsureToolsInstalledAsync(It.IsAny<string>(), It.IsAny<bool>(), "Debian-Dev", It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void WslExecutionEnvironment_BuildProcessStartSpec_PosixQuotesUnsafePaths_AndUsesLoginShellWithBootstrap()
    {
        var unsafePath = "/tmp/repo with $VAR `cmd` \"q\" and 'sq'";
        var winSpec = WslExecutionEnvironment.BuildProcessStartSpec(
            "dotnet --info",
            unsafePath,
            "Ubuntu-24.04",
            timeoutSeconds: 60,
            environmentVariables: null,
            isWindows: true);

        Assert.Equal("wsl.exe", winSpec.FileName);
        var winArgs = winSpec.ArgumentList!.ToList();
        Assert.Equal("-d", winArgs[0]);
        Assert.Equal("Ubuntu-24.04", winArgs[1]);
        Assert.Contains("-lc", winArgs);
        var winScript = winArgs.Last();
        Assert.Contains(ShellQuoting.QuotePosix(unsafePath), winScript);
        Assert.Contains(WslDotnetShellBootstrap.BootstrapSnippet, winScript);
        Assert.DoesNotContain($"cd \"{unsafePath}\"", winScript);

        var homeSub = "work/$dir/'sub' dir";
        var homeSpec = WslExecutionEnvironment.BuildProcessStartSpec(
            "dotnet test",
            $"~/{homeSub}",
            "Ubuntu-24.04",
            timeoutSeconds: 60,
            environmentVariables: null,
            isWindows: true);
        var homeScript = homeSpec.ArgumentList!.Last();
        Assert.Contains($"mkdir -p \"$HOME\"/{ShellQuoting.QuotePosix(homeSub)}", homeScript);
        Assert.Contains($"cd \"$HOME\"/{ShellQuoting.QuotePosix(homeSub)}", homeScript);

        var linuxSpec = WslExecutionEnvironment.BuildProcessStartSpec(
            "dotnet --version",
            unsafePath,
            "Ubuntu-24.04",
            timeoutSeconds: 60,
            environmentVariables: null,
            isWindows: false);
        Assert.Equal("/bin/bash", linuxSpec.FileName);
        var linuxArgs = linuxSpec.ArgumentList!.ToList();
        Assert.Equal("-lc", linuxArgs[0]);
        Assert.Contains(ShellQuoting.QuotePosix(unsafePath), linuxArgs[1]);
        Assert.Contains(WslDotnetShellBootstrap.BootstrapSnippet, linuxArgs[1]);
    }

    [Fact]
    public async Task ContainerMountAndDriftBuilder_And_ShellSession_MountUserDotnetReadOnlyInRestrictedReadOnly_AndKeepHomeWritable()
    {
        var optionsNoTools = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test-ro",
            HostWorkspacePath = "/home/alice/repo",
            MountHostSdks = true,
            MountHostDotnetTools = false,
            IsRestrictedReadOnly = true,
            SdkMountPaths = ["/home/alice/.dotnet", "/home/alice/.dotnet/tools"]
        };

        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(optionsNoTools);
        Assert.Contains(mounts, m =>
            m.HostPath == "/home/alice/.dotnet" &&
            m.ContainerPath == ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath &&
            m.IsReadOnly);
        Assert.DoesNotContain(mounts, m => m.ContainerPath == $"{ContainerExecutorOptions.ContainerHomePath}/.dotnet");

        var argsNoTools = ContainerMountAndDriftBuilder.BuildDockerRunArgs(optionsNoTools);
        Assert.Contains($"DOTNET_ROOT={ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath}", argsNoTools);
        Assert.Contains("/opt/ncf-dotnet/tools:ro,noexec,nosuid,size=1m", argsNoTools);

        var pathNoTools = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(optionsNoTools);
        Assert.Contains("/opt/ncf-dotnet", pathNoTools);
        Assert.DoesNotContain("/opt/ncf-dotnet/tools", pathNoTools);

        var optionsWithTools = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test-ro-tools",
            HostWorkspacePath = "/home/alice/repo",
            MountHostSdks = true,
            MountHostDotnetTools = true,
            IsRestrictedReadOnly = true,
            SdkMountPaths = ["/home/alice/.dotnet", "/home/alice/.dotnet/tools"]
        };
        var pathWithTools = ContainerMountAndDriftBuilder.ComputePathEnvironmentVariable(optionsWithTools);
        Assert.Contains("/opt/ncf-dotnet/tools", pathWithTools);
        Assert.Contains("/opt/ncf-dotnet:", pathWithTools);

        // Drift detection catches stale RO containers with DOTNET_ROOT=/usr/share/dotnet
        var inspectRunner = new Mock<IProcessRunner>();
        var actualMountsOutput = string.Concat(mounts.Select(m => $"{m.ContainerPath}={m.HostPath}={( !m.IsReadOnly ).ToString().ToLowerInvariant()};"));
        inspectRunner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                if (args.Contains("HostConfig.Binds")) return new ProcessExecutionResult(0, string.Empty, string.Empty);
                if (args.Contains("Tmpfs")) return new ProcessExecutionResult(0, "/opt/ncf-dotnet/tools=ro,noexec,nosuid,size=1m;", string.Empty);
                if (args.Contains(".Config.Image")) return new ProcessExecutionResult(0, ContainerExecutorOptions.DefaultAgentBaseImage, string.Empty);
                if (args.Contains(".Config.User")) return new ProcessExecutionResult(0, "1000:1000", string.Empty);
                if (args.Contains("ReadonlyRootfs")) return new ProcessExecutionResult(0, "true", string.Empty);
                if (args.Contains("NetworkMode")) return new ProcessExecutionResult(0, "none", string.Empty);
                if (args.Contains(".Config.Env"))
                {
                    return new ProcessExecutionResult(0, "DOTNET_ROOT=/usr/share/dotnet\nNPM_CONFIG_OFFLINE=true\nnpm_config_offline=true\n", string.Empty);
                }
                if (args.Contains(".Mounts")) return new ProcessExecutionResult(0, actualMountsOutput, string.Empty);
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(inspectRunner.Object, optionsNoTools);
        Assert.NotNull(drift);
        Assert.Contains("DOTNET_ROOT", drift);

        // PersistentContainerShellSession preamble exports DOTNET_ROOT="/opt/ncf-dotnet" and preserves writable /ncf-home
        var stdinBuffer = new MemoryStream();
        var stdinWriter = new StreamWriter(stdinBuffer, Encoding.UTF8, leaveOpen: true);
        var streamSession = new Mock<IProcessStreamSession>();
        streamSession.SetupGet(s => s.StandardInput).Returns(stdinWriter);
        var sessionRunner = new Mock<IProcessRunner>();
        sessionRunner.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(streamSession.Object);

        using var session = new PersistentContainerShellSession(
            optionsWithTools,
            sessionRunner.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger.Instance);
        session.Start();
        await session.WriteEnvironmentPreambleAsync(environmentVariables: null);
        await stdinWriter.FlushAsync();

        stdinBuffer.Position = 0;
        using var reader = new StreamReader(stdinBuffer, Encoding.UTF8);
        var preamble = await reader.ReadToEndAsync();

        Assert.Contains($"export DOTNET_ROOT=\"{ContainerExecutorOptions.RestrictedReadOnlyUserDotnetContainerPath}\"", preamble);
        Assert.Contains("if [ ! -w /ncf-home ] && [ -w /tmp ]; then", preamble);
        Assert.DoesNotContain("[ ! -w /ncf-home/.dotnet ]", preamble);
    }

    [Fact]
    public void WslDotnetShellBootstrap_WrapsSnippetInBraceGroup_SoFailedCdShortCircuits()
    {
        Assert.StartsWith("{ ", WslDotnetShellBootstrap.BootstrapSnippet, StringComparison.Ordinal);
        Assert.EndsWith("; }", WslDotnetShellBootstrap.BootstrapSnippet, StringComparison.Ordinal);

        var envSpec = WslExecutionEnvironment.BuildProcessStartSpec(
            "dotnet --info",
            "/missing/dir",
            "Ubuntu-24.04",
            timeoutSeconds: 30,
            environmentVariables: null,
            isWindows: true);
        var envScript = envSpec.ArgumentList!.Last();
        Assert.Contains($"cd '/missing/dir' && {WslDotnetShellBootstrap.BootstrapSnippet} && dotnet --info", envScript, StringComparison.Ordinal);

        var diffGuardSpec = DiffGuardCliRunner.BuildProcessStartSpec(
            "~/repo",
            "/tmp/cfg.json",
            ["--base", "main"],
            useWsl: true,
            wslDistribution: "Ubuntu-24.04",
            timeoutSeconds: 30,
            apiKey: null,
            onOutputLine: null);
        var diffGuardCmd = string.Join(' ', diffGuardSpec.ArgumentList!);
        Assert.Contains($"cd \"$dir\" && {WslDotnetShellBootstrap.BootstrapSnippet} && exec diffguard", diffGuardCmd, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutionEnvironmentProvider_WslDirect_TrimsWslDistribution_AndDetectsStackFromRepositoryPath()
    {
        var tempNodeRepo = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ncf-1179-node-{Guid.NewGuid():N}"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempNodeRepo.FullName, "package.json"), "{\"name\":\"demo\"}");

            var companionMock = new Mock<ICompanionToolInstaller>();
            var wslMock = new Mock<IWslMetadataService>();
            var factoryMock = new Mock<IContainerEnvironmentFactory>();
            var runnerMock = new Mock<IProcessRunner>();
            var pathResolverMock = new Mock<IWorkspacePathResolver>();
            var gitMock = new Mock<IGitWorkspaceManager>();

            var sut = new ExecutionEnvironmentProvider(
                new BareHostExecutionEnvironment(runnerMock.Object, pathResolverMock.Object),
                runnerMock.Object,
                gitMock.Object,
                factoryMock.Object,
                wslMock.Object,
                companionMock.Object,
                NullLogger<ExecutionEnvironmentProvider>.Instance);

            var ws = new Workspace
            {
                Id = 11,
                Name = "TrimmedDistroNodeWs",
                ExecutionMode = ExecutionMode.WslDirect,
                Ext4MirrorPath = "/home/dev/.nightcodeforge/wks/11/nonexistent-clone",
                RepositoryPath = tempNodeRepo.FullName,
                WslDistribution = "  Debian-Dev  "
            };

            var env = await sut.GetEnvironmentAsync(ws);
            var wslEnv = Assert.IsType<WslExecutionEnvironment>(env);
            Assert.Equal("Debian-Dev", wslEnv.Distribution);
            companionMock.Verify(
                c => c.EnsureToolsInstalledAsync(CodeStack.Node, true, "Debian-Dev", It.IsAny<CancellationToken>()),
                Times.Once);
        }
        finally
        {
            tempNodeRepo.Delete(recursive: true);
        }
    }
}
