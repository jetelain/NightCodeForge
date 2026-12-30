using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class Step1160BaseImageCargoCacheAndCustomImageTests : IDisposable
{
    private readonly string _tempDir;

    public Step1160BaseImageCargoCacheAndCustomImageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1160-{Guid.NewGuid():N}");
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
    public void BaseImageConstantsAndDockerfile_UseV7WithTzdataLegacyAndCargoCache()
    {
        Assert.Equal("ncf-agent-base:v7", ContainerExecutorOptions.DefaultAgentBaseImage);
        Assert.Equal("nightcodeforge-agent:v7", ContainerExecutorOptions.AlternateAgentBaseImage);

        var dockerfile = ContainerExecutorOptions.DefaultAgentBaseDockerfile;
        Assert.Contains("ENV DEBIAN_FRONTEND=noninteractive", dockerfile);
        Assert.Contains("tzdata", dockerfile);
        Assert.Contains("tzdata-legacy", dockerfile);
        Assert.Contains("rm -rf /var/lib/apt/lists/*", dockerfile);
        Assert.Contains("/cache/cargo", dockerfile);
        Assert.Contains("ENV CARGO_HOME=/cache/cargo", dockerfile);
        Assert.Contains("ENV DOTNET_ROLL_FORWARD=LatestMajor", dockerfile);
    }

    [Fact]
    public void BuildVolumeMounts_MountsCargoCacheRespectingReadOnlyScope_AndPlaywrightAsNamedVolume()
    {
        var standardOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/home/wsluser/.nightcodeforge/wks/1",
            MountPackageCaches = true,
            IsRestrictedReadOnly = false
        };

        var standardMounts = NightCodeForgeContainerExecutor.BuildVolumeMounts(standardOptions);
        var cargoCacheMount = Assert.Single(standardMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerCargoCachePath);
        Assert.Equal(ContainerExecutorOptions.DefaultCargoCachePath, cargoCacheMount.HostPath);
        Assert.False(cargoCacheMount.IsReadOnly);

        var playwrightMount = Assert.Single(standardMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerPlaywrightCachePath);
        Assert.Equal(ContainerMountKind.NamedVolume, playwrightMount.Kind);
        Assert.False(playwrightMount.IsReadOnly);

        var roOptions = new ContainerExecutorOptions
        {
            HostWorkspacePath = "/home/wsluser/.nightcodeforge/wks/1",
            MountPackageCaches = true,
            IsRestrictedReadOnly = true
        };
        var roMounts = NightCodeForgeContainerExecutor.BuildVolumeMounts(roOptions);
        var roCargoCacheMount = Assert.Single(roMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerCargoCachePath);
        Assert.True(roCargoCacheMount.IsReadOnly);
        var roPlaywrightMount = Assert.Single(roMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerPlaywrightCachePath);
        Assert.Equal(ContainerMountKind.NamedVolume, roPlaywrightMount.Kind);
        Assert.True(roPlaywrightMount.IsReadOnly);
    }

    [Fact]
    public async Task DetectContainerDrift_DetectsMissingCargoCacheMountModeAndCargoHomeEnv()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-cargo-drift",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/wks/1",
            MountPackageCaches = true
        };

        var expectedMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        var matchingMounts = string.Concat(expectedMounts.Select(m =>
            $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));

        static Mock<IProcessRunner> BuildDriftRunner(string mountsOut, string imageOut, string envOut)
        {
            var runner = new Mock<IProcessRunner>();
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{range .Mounts}}{{.Type}}={{.Destination}}={{if eq .Type \"volume\"}}{{.Name}}{{else}}{{.Source}}{{end}}={{.RW}};{{end}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, mountsOut, string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{.Config.Image}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, imageOut + "\n", string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{.Image}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, "sha256:testimageid\n", string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{.Id}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, "sha256:testimageid\n", string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{.HostConfig.ReadonlyRootfs}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, "false\n", string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{if .Config.Labels}}{{index .Config.Labels \"ncf.custom-env.sha256\"}}{{end}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{if .Config.Labels}}{{index .Config.Labels \"ncf.mdfetch-safety.sha256\"}}{{end}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{.HostConfig.NetworkMode}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, "bridge\n", string.Empty));
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};", string.Empty));
            var effectiveEnvOut = envOut.Contains("DOTNET_CLI_HOME=", StringComparison.Ordinal)
                ? envOut
                : $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n{envOut}";
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("{{range .Config.Env}}{{.}}\n{{end}}")),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, effectiveEnvOut, string.Empty));
            return runner;
        }

        // 1. Clean match
        var cleanEnv = $"CARGO_HOME=/cache/cargo\n{ContainerExecutorOptions.NpmCacheEnvVarName}={ContainerExecutorOptions.ContainerNpmCachePath}\n";
        var cleanRunner = BuildDriftRunner(matchingMounts, ContainerExecutorOptions.DefaultAgentBaseImage, cleanEnv);
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(cleanRunner.Object, options));

        // 2. Legacy v6 container image triggers drift
        var legacyRunner = BuildDriftRunner(matchingMounts, "ncf-agent-base:v6", cleanEnv);
        var legacyDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(legacyRunner.Object, options);
        Assert.NotNull(legacyDrift);
        Assert.Contains("Image mismatch", legacyDrift);

        // 3. Missing CARGO_HOME=/cache/cargo triggers drift
        var missingCargoEnvRunner = BuildDriftRunner(matchingMounts, ContainerExecutorOptions.DefaultAgentBaseImage, "PATH=/usr/bin\n");
        var envDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(missingCargoEnvRunner.Object, options);
        Assert.NotNull(envDrift);
        Assert.Contains("CARGO_HOME='/cache/cargo'", envDrift);

        // 4. Mode mismatch (:ro instead of :rw) on /cache/cargo triggers drift
        var roCargoMounts = string.Concat(expectedMounts.Select(m =>
            $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(m.ContainerPath == "/cache/cargo" ? "false" : (!m.IsReadOnly).ToString().ToLowerInvariant())};"));
        var roCargoRunner = BuildDriftRunner(roCargoMounts, ContainerExecutorOptions.DefaultAgentBaseImage, cleanEnv);
        var mountDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(roCargoRunner.Object, options);
        Assert.NotNull(mountDrift);
        Assert.Contains("/cache/cargo (expected rw)", mountDrift);
    }

    private static async Task<string> CapturePreambleAsync(ContainerExecutorOptions options)
    {
        var memoryStream = new MemoryStream();
        var writer = new StreamWriter(memoryStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var stdout = new StreamReader(new MemoryStream());
        var sessionMock = new Mock<IProcessStreamSession>();
        sessionMock.SetupGet(s => s.StandardInput).Returns(writer);
        sessionMock.SetupGet(s => s.StandardOutput).Returns(stdout);

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>())).Returns(sessionMock.Object);

        var shell = new PersistentContainerShellSession(
            options,
            runnerMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger.Instance);
        shell.Start();

        await shell.WriteEnvironmentPreambleAsync();
        await writer.FlushAsync();
        return Encoding.UTF8.GetString(memoryStream.ToArray());
    }

    private static ContainerEnvironmentFactory CreateContainerFactory(IProcessRunner processRunner, bool useWsl)
    {
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>())).Returns<int>(id => $"~/.nightcodeforge/wks/{id}/memory");
        pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>())).Returns<int, string?>((id, _) => $"~/.nightcodeforge/wks/{id}/memory");
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);
        pathResolverMock.Setup(p => p.GetWslUserName()).Returns("wsluser");
        pathResolverMock.Setup(p => p.GetWslUserName(It.IsAny<string?>())).Returns("wsluser");

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns("1000:1000");

        return new ContainerEnvironmentFactory(
            processRunner,
            Options.Create(new ExecutionEnvironmentProviderOptions
            {
                DefaultWslDistribution = useWsl ? "Ubuntu-24.04" : null,
                WslExecutable = "wsl.exe"
            }),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions())),
            pathResolverMock.Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultRuntimeDetector(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultStackImageBuilder(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultToolchainProvisioner(),
            identityMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance)
        {
            IsWindowsOverride = useWsl
        };
    }

    [Fact]
    public async Task WriteEnvironmentPreambleAsync_ExportsCargoHomeAndLocale_AndSubshellScopesOverrides()
    {
        var managedOptions = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            MountPackageCaches = true
        };

        var defaultPreamble = await CapturePreambleAsync(managedOptions);
        Assert.Contains("export CARGO_HOME=\"/cache/cargo\"", defaultPreamble);
        Assert.Contains("export LANG=en_US.UTF-8", defaultPreamble);
        Assert.Contains("export LC_ALL=en_US.UTF-8", defaultPreamble);

        var framed = PersistentContainerShellSession.BuildFramedCommand(
            "/workspace",
            "env",
            new Dictionary<string, string> { ["CARGO_HOME"] = "/custom/cargo-home" },
            isRestrictedReadOnly: false,
            NullLogger.Instance);
        Assert.Contains("export CARGO_HOME='/custom/cargo-home'", framed);

        var customImageOptions = new ContainerExecutorOptions
        {
            ContainerImage = "python:3.9",
            MountPackageCaches = true
        };
        var customPreamble = await CapturePreambleAsync(customImageOptions);
        Assert.DoesNotContain("\nexport LANG=en_US.UTF-8\n", customPreamble);
        Assert.Contains("locale -a 2>/dev/null", customPreamble);
        Assert.Contains("C.UTF-8", customPreamble);
    }

    [Fact]
    public async Task WriteEnvironmentPreambleAsync_CustomImage_ProbesBothLocalesInBaseAndScopesPartialOverridesInSubshell()
    {
        var customImageOptions = new ContainerExecutorOptions
        {
            ContainerImage = "python:3.9",
            MountPackageCaches = true
        };

        var basePreamble = await CapturePreambleAsync(customImageOptions);
        Assert.Contains("export LANG=\"$_ncf_locale\" LC_ALL=\"$_ncf_locale\"", basePreamble);

        var langOnlyFramed = PersistentContainerShellSession.BuildFramedCommand(
            "/workspace",
            "locale",
            new Dictionary<string, string> { ["LANG"] = "fr_FR.UTF-8" },
            isRestrictedReadOnly: false,
            NullLogger.Instance);
        Assert.Contains("export LANG='fr_FR.UTF-8'", langOnlyFramed);
        Assert.DoesNotContain("LC_ALL", langOnlyFramed);

        var lcAllOnlyFramed = PersistentContainerShellSession.BuildFramedCommand(
            "/workspace",
            "locale",
            new Dictionary<string, string> { ["LC_ALL"] = "fr_FR.UTF-8" },
            isRestrictedReadOnly: false,
            NullLogger.Instance);
        Assert.Contains("export LC_ALL='fr_FR.UTF-8'", lcAllOnlyFramed);
        Assert.DoesNotContain("export LANG=", lcAllOnlyFramed);
    }

    [Fact]
    public async Task CargoCachePathNull_OmitsCargoHomeFromDockerArgsAndShellPreamble()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-no-cargo-cache",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            MountPackageCaches = true,
            CargoCachePath = null
        };

        var dockerArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
        Assert.DoesNotContain("CARGO_HOME=/cache/cargo", dockerArgs);
        Assert.Contains("NUGET_PACKAGES=/cache/nuget", dockerArgs);

        var preamble = await CapturePreambleAsync(options);
        Assert.DoesNotContain("export CARGO_HOME=\"/cache/cargo\"", preamble);
        Assert.Contains("export NUGET_PACKAGES=\"/cache/nuget\"", preamble);
    }

    [Fact]
    public void BuildDockerRunArgs_DifferentiatesManagedAndNonManagedCustomImagesForLocaleAndHome()
    {
        var customArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-py39",
            ContainerImage = "python:3.9",
            MountPackageCaches = true
        });

        Assert.Contains($"HOME={ContainerExecutorOptions.CustomImageHomePrefix}", customArgs);
        Assert.Contains("LANG=C.UTF-8", customArgs);
        Assert.Contains("LC_ALL=C.UTF-8", customArgs);
        Assert.Contains("CARGO_HOME=/cache/cargo", customArgs);

        var managedArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-v6",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            MountPackageCaches = true
        });

        Assert.Contains($"HOME={ContainerExecutorOptions.ContainerHomePath}", managedArgs);
        Assert.Contains("LANG=en_US.UTF-8", managedArgs);
        Assert.Contains("LC_ALL=en_US.UTF-8", managedArgs);
        Assert.Contains("CARGO_HOME=/cache/cargo", managedArgs);
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_PreCreatesHostPackageCacheDirectories_InWslAndNonWslModes()
    {
        // 1. WSL mode pre-creates cache directories via wsl.exe sh -c mkdir -p && chmod 777
        var processRunnerMock = new Mock<IProcessRunner>();
        ProcessStartSpec? capturedWslSpec = null;
        processRunnerMock
            .Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s =>
                    s.FileName == "wsl.exe" &&
                    s.ArgumentList != null &&
                    s.ArgumentList.Any(a => a.Contains("ncf-cargo", StringComparison.Ordinal))),
                It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => capturedWslSpec = spec)
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var wslFactory = CreateContainerFactory(processRunnerMock.Object, useWsl: true);

        var scope = new SandboxScopeDescriptor(
            scopeKind: SandboxScopeKind.WorkspaceClone,
            executionMode: ExecutionMode.ContainerSandbox,
            securityTier: SandboxSecurityTier.Standard,
            mountTable: SandboxMountTable.ForWorkspace("/home/wsluser/repo", isReadOnly: false),
            workspaceId: null,
            taskId: null,
            containerImage: "python:3.9",
            containerName: "ncf-test-cache-precreate",
            repositoryPath: "/home/wsluser/repo",
            virtualRootPath: "/workspace",
            defaultWorkingDirectory: "/workspace",
            scopeCacheKey: "test-wsl-cache",
            hostWorkspacePath: "/home/wsluser/repo",
            mountHostDotnetTools: false,
            wslDistribution: "Ubuntu-24.04",
            mountAcpHostPaths: false);

        await wslFactory.CreateContainerEnvironmentAsync(scope);

        Assert.NotNull(capturedWslSpec);
        Assert.Contains("--exec", capturedWslSpec!.ArgumentList!);
        Assert.DoesNotContain("--", capturedWslSpec.ArgumentList!);
        var cmdArg = capturedWslSpec.ArgumentList!.Last();
        Assert.Contains("mkdir -p", cmdArg);
        Assert.Contains("/home/wsluser/.cache/ncf-cargo", cmdArg);
        Assert.Contains("chmod 777", cmdArg);

        // 2. Non-WSL mode pre-creates configured cache directories on disk without invoking wsl.exe
        var nonWslRunnerMock = new Mock<IProcessRunner>(MockBehavior.Strict);
        var nonWslFactory = CreateContainerFactory(nonWslRunnerMock.Object, useWsl: false);

        var cargoDir = Path.Combine(_tempDir, "cargo-cache");
        var nugetDir = Path.Combine(_tempDir, "nuget-cache");
        var nonWslOptions = new ContainerExecutorOptions
        {
            UseWsl = false,
            MountPackageCaches = true,
            NugetPackageCachePath = nugetDir,
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = cargoDir
        };

        await nonWslFactory.EnsureHostPackageCacheDirectoriesOnceAsync(nonWslOptions);

        Assert.True(Directory.Exists(cargoDir));
        Assert.True(Directory.Exists(nugetDir));
        nonWslRunnerMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnsureHostPackageCacheDirectoriesOnceAsync_WslWithoutUserName_QuotesSubPathAndSkipsHomeRoot()
    {
        var processRunnerMock = new Mock<IProcessRunner>();
        ProcessStartSpec? capturedWslSpec = null;
        processRunnerMock
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => capturedWslSpec = spec)
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var factory = CreateContainerFactory(processRunnerMock.Object, useWsl: true);
        var options = new ContainerExecutorOptions
        {
            UseWsl = true,
            WslExecutable = "wsl.exe",
            WslDistribution = "Ubuntu-24.04",
            WslUserName = null,
            MountPackageCaches = true,
            NugetPackageCachePath = "~",
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = "~/.cache/ncf-$USER-cargo"
        };

        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(options);

        Assert.NotNull(capturedWslSpec);
        Assert.Contains("--exec", capturedWslSpec!.ArgumentList!);
        Assert.DoesNotContain("--", capturedWslSpec.ArgumentList!);
        var cmdArg = capturedWslSpec.ArgumentList!.Last();
        Assert.Contains("\"$HOME\"/'.cache/ncf-$USER-cargo'", cmdArg);
        Assert.DoesNotContain("\"$HOME\" ", cmdArg);
        Assert.DoesNotContain("\"$HOME\"\"", cmdArg);
        Assert.DoesNotContain("\"$HOME/.cache", cmdArg);
    }

    [Fact]
    public async Task EnsureHostPackageCacheDirectoriesOnceAsync_RetriesAfterTransientFailureAndCachesAfterSuccess()
    {
        var callCount = 0;
        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount == 1
                    ? new ProcessExecutionResult(1, string.Empty, "transient wsl error")
                    : new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var factory = CreateContainerFactory(processRunnerMock.Object, useWsl: true);
        var options = new ContainerExecutorOptions
        {
            UseWsl = true,
            WslExecutable = "wsl.exe",
            WslDistribution = "Ubuntu-24.04",
            WslUserName = "wsluser",
            MountPackageCaches = true
        };

        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(options);
        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(options);
        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(options);

        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task EnsureHostPackageCacheDirectoriesOnceAsync_GuardsSymlinksScopesWideningAndCachesPerTarget()
    {
        var capturedCommands = new List<string>();
        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => capturedCommands.Add(spec.ArgumentList!.Last()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var factory = CreateContainerFactory(processRunnerMock.Object, useWsl: true);

        var initialOptions = new ContainerExecutorOptions
        {
            UseWsl = true,
            WslExecutable = "wsl.exe",
            WslDistribution = "Ubuntu-24.04",
            WslUserName = "wsluser",
            MountPackageCaches = true,
            NugetPackageCachePath = "~/.nuget/packages/",
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = ContainerExecutorOptions.DefaultCargoCachePath
        };

        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(initialOptions);
        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(initialOptions);
        Assert.Single(capturedCommands);

        var firstCmd = capturedCommands[0];
        // Trailing slash stripped + per-directory symlink check + isolated chmod failure + aggregate rc
        Assert.Contains("[ ! -L \"$d\" ]", firstCmd);
        Assert.DoesNotContain("/home/wsluser/.nuget/packages/", firstCmd);
        Assert.Contains("2>/dev/null || true", firstCmd);
        Assert.StartsWith("rc=0; ", firstCmd);
        Assert.EndsWith("; exit $rc", firstCmd);
        // Shared NuGet cache must only be chmod-widened on fresh creation or empty unwritable stub recovery,
        // while NCF-owned cargo cache self-heals empty unwritable stubs and fails if still unwritable.
        Assert.Contains(
            ContainerEnvironmentFactory.BuildWslPackageCacheSetupStatement("'/home/wsluser/.nuget/packages'", isNcfOwned: false),
            firstCmd);
        Assert.Contains(
            ContainerEnvironmentFactory.BuildWslPackageCacheSetupStatement("'/home/wsluser/.cache/ncf-cargo'", isNcfOwned: true),
            firstCmd);
        Assert.Contains("if [ -d \"$d\" ] && [ ! -w \"$d\" ]; then rmdir \"$d\"", firstCmd);
        Assert.Contains("Package cache directory is not writable: $d", firstCmd);

        // Introducing a custom per-option cache path under the same WSL distro must still execute setup ONLY for the new target.
        // Any ncf-* cache directory (even on non-Cargo cache options) is treated as NCF-owned, while ~/.cargo is treated as shared.
        var customCargoOptions = new ContainerExecutorOptions
        {
            UseWsl = true,
            WslExecutable = "wsl.exe",
            WslDistribution = "Ubuntu-24.04",
            WslUserName = "wsluser",
            MountPackageCaches = true,
            NugetPackageCachePath = "~/.nuget/packages",
            NpmCachePath = "~/.cache/ncf-npm",
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = "~/.cargo"
        };

        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(customCargoOptions);
        Assert.Equal(2, capturedCommands.Count);
        Assert.Contains(
            ContainerEnvironmentFactory.BuildWslPackageCacheSetupStatement("'/home/wsluser/.cache/ncf-npm'", isNcfOwned: true),
            capturedCommands[1]);
        Assert.Contains(
            ContainerEnvironmentFactory.BuildWslPackageCacheSetupStatement("'/home/wsluser/.cargo'", isNcfOwned: false),
            capturedCommands[1]);
        Assert.DoesNotContain(".nuget/packages", capturedCommands[1]);
    }

    [Fact]
    public async Task EnsureHostPackageCacheDirectoriesOnceAsync_WslFailureOnUnwritableDir_RetriesInsteadOfCaching()
    {
        var callCount = 0;
        var processRunnerMock = new Mock<IProcessRunner>();
        processRunnerMock
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount == 1
                    ? new ProcessExecutionResult(1, string.Empty, "Package cache directory is not writable: /home/wsluser/.cache/ncf-cargo")
                    : new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var factory = CreateContainerFactory(processRunnerMock.Object, useWsl: true);
        var options = new ContainerExecutorOptions
        {
            UseWsl = true,
            WslExecutable = "wsl.exe",
            WslDistribution = "Ubuntu-24.04",
            WslUserName = "wsluser",
            MountPackageCaches = true,
            NugetPackageCachePath = null,
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = ContainerExecutorOptions.DefaultCargoCachePath
        };

        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(options);
        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(options);
        await factory.EnsureHostPackageCacheDirectoriesOnceAsync(options);

        Assert.Equal(2, callCount);

        var ownedStatement = ContainerEnvironmentFactory.BuildWslPackageCacheSetupStatement("'/home/wsluser/.cache/ncf-cargo'", isNcfOwned: true);
        Assert.Contains("[ -w \"$d\" ]", ownedStatement);
        Assert.Contains("rmdir \"$d\" 2>/dev/null || true", ownedStatement);

        var sharedStatement = ContainerEnvironmentFactory.BuildWslPackageCacheSetupStatement("'/home/wsluser/.cargo'", isNcfOwned: false);
        Assert.Contains("if rmdir \"$d\" 2>/dev/null; then", sharedStatement);
        Assert.Contains("elif [ ! -e \"$d\" ]; then", sharedStatement);
    }

    [Fact]
    public async Task EnsureHostPackageCacheDirectoriesOnceAsync_NonWslCreatesAndCachesPerTarget_AndRetriesWslCreationFailure()
    {
        var nonWslRunner = new Mock<IProcessRunner>();
        var nonWslFactory = CreateContainerFactory(nonWslRunner.Object, useWsl: false);

        var tempCacheRoot = Path.Combine(_tempDir, "pkg-caches");
        var nugetDir = Path.Combine(tempCacheRoot, "nuget");
        var cargoDir = Path.Combine(tempCacheRoot, "ncf-cargo");

        var nonWslOptions = new ContainerExecutorOptions
        {
            UseWsl = false,
            MountPackageCaches = true,
            NugetPackageCachePath = nugetDir,
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = cargoDir
        };

        await nonWslFactory.EnsureHostPackageCacheDirectoriesOnceAsync(nonWslOptions);
        Assert.True(Directory.Exists(nugetDir));
        Assert.True(Directory.Exists(cargoDir));

        // Second option with a new cache target creates the new directory while keeping prior targets cached.
        var customNpmDir = Path.Combine(tempCacheRoot, "ncf-npm");
        await nonWslFactory.EnsureHostPackageCacheDirectoriesOnceAsync(new ContainerExecutorOptions
        {
            UseWsl = false,
            MountPackageCaches = true,
            NugetPackageCachePath = nugetDir,
            NpmCachePath = customNpmDir,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = cargoDir
        });
        Assert.True(Directory.Exists(customNpmDir));

        // WSL creation failure (non-zero exit code) must NOT poison per-target cache, so subsequent calls retry.
        var wslAttempts = 0;
        var wslRunner = new Mock<IProcessRunner>();
        wslRunner
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                wslAttempts++;
                return wslAttempts == 1
                    ? new ProcessExecutionResult(1, string.Empty, "mkdir: cannot create directory: Permission denied")
                    : new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var wslFactory = CreateContainerFactory(wslRunner.Object, useWsl: true);
        var wslOptions = new ContainerExecutorOptions
        {
            UseWsl = true,
            WslExecutable = "wsl.exe",
            WslDistribution = "Ubuntu-24.04",
            WslUserName = "wsluser",
            MountPackageCaches = true,
            NugetPackageCachePath = "~/.nuget/packages",
            NpmCachePath = null,
            PnpmCachePath = null,
            UvCachePath = null,
            MavenCachePath = null,
            PlaywrightCachePath = null,
            CargoCachePath = ContainerExecutorOptions.DefaultCargoCachePath
        };

        await wslFactory.EnsureHostPackageCacheDirectoriesOnceAsync(wslOptions);
        await wslFactory.EnsureHostPackageCacheDirectoriesOnceAsync(wslOptions);
        await wslFactory.EnsureHostPackageCacheDirectoriesOnceAsync(wslOptions);
        Assert.Equal(2, wslAttempts);
    }
}
