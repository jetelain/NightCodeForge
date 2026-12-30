using System.ComponentModel;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class Step1183DockerDiagnosticsAndNuGetConfigTests : IDisposable
{
    private readonly string _tempDir;

    public Step1183DockerDiagnosticsAndNuGetConfigTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1183-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static ContainerEnvironmentFactory CreateFactory(
        IProcessRunner processRunner,
        bool useWsl = true,
        bool airGappedMode = false)
    {
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>()))
            .Returns<int>(id => $"~/.nightcodeforge/wks/{id}/memory");
        pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>()))
            .Returns<int, string?>((id, _) => $"~/.nightcodeforge/wks/{id}/memory");
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);
        pathResolverMock.Setup(p => p.GetWslUserName()).Returns("wsluser");
        pathResolverMock.Setup(p => p.GetWslUserName(It.IsAny<string?>())).Returns("wsluser");

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>()))
            .Returns("1000:1000");

        return new ContainerEnvironmentFactory(
            processRunner,
            Options.Create(new ExecutionEnvironmentProviderOptions
            {
                DefaultWslDistribution = useWsl ? "Ubuntu-24.04" : null,
                WslExecutable = "wsl.exe"
            }),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions { AirGappedMode = airGappedMode })),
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

    private static NightCodeForgeContainerExecutor CreateExecutor(ContainerExecutorOptions options, IProcessRunner runner) =>
        new(
            options,
            runner,
            NullLogger<NightCodeForgeContainerExecutor>.Instance,
            new Mock<IHostUserIdentityResolver>().Object,
            new Mock<IOperationsTelemetryService>().Object);

    private static SandboxScopeDescriptor CreateWorkspaceScope(
        string hostPath,
        SandboxSecurityTier tier = SandboxSecurityTier.Standard,
        bool useWsl = true) =>
        new(
            scopeKind: SandboxScopeKind.WorkspaceClone,
            executionMode: ExecutionMode.ContainerSandbox,
            securityTier: tier,
            mountTable: SandboxMountTable.ForWorkspace(hostPath, isReadOnly: tier == SandboxSecurityTier.RestrictedReadOnly),
            workspaceId: 83,
            taskId: null,
            containerImage: ContainerExecutorOptions.DefaultAgentBaseImage,
            containerName: "ncf-step1183-test",
            repositoryPath: hostPath,
            virtualRootPath: "/workspace",
            defaultWorkingDirectory: "/workspace",
            scopeCacheKey: $"step1183-{tier}-{Guid.NewGuid():N}",
            hostWorkspacePath: hostPath,
            mountHostDotnetTools: false,
            wslDistribution: useWsl ? "Ubuntu-24.04" : null,
            mountAcpHostPaths: false);

    private static string BuildMountsInspectOutput(ContainerExecutorOptions options) =>
        string.Concat(ContainerMountAndDriftBuilder.BuildVolumeMounts(options)
            .Select(m => $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));

    private static Mock<IProcessRunner> CreateDriftRunner(
        string mountsOut,
        string envOut,
        string image = ContainerExecutorOptions.DefaultAgentBaseImage,
        bool readonlyRootfs = false,
        string networkMode = "bridge")
    {
        var runner = new Mock<IProcessRunner>();

        void SetupInspect(string token, ProcessExecutionResult result)
        {
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token)),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(result);
            runner.Setup(r => r.Run(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token))))
                .Returns(result);
        }

        SetupInspect("{{range .Mounts}}{{.Type}}={{.Destination}}={{if eq .Type \"volume\"}}{{.Name}}{{else}}{{.Source}}{{end}}={{.RW}};{{end}}",
            new ProcessExecutionResult(0, mountsOut, string.Empty));
        SetupInspect("{{range $k, $v := .HostConfig.Tmpfs}}{{$k}}={{$v}};{{end}}",
            new ProcessExecutionResult(0, string.Empty, string.Empty));
        SetupInspect("{{.Config.Image}}",
            new ProcessExecutionResult(0, image + "\n", string.Empty));
        SetupInspect("{{.Image}}",
            new ProcessExecutionResult(0, "sha256:testimageid\n", string.Empty));
        SetupInspect("{{.Id}}",
            new ProcessExecutionResult(0, "sha256:testimageid\n", string.Empty));
        SetupInspect("{{.HostConfig.ReadonlyRootfs}}",
            new ProcessExecutionResult(0, readonlyRootfs.ToString().ToLowerInvariant() + "\n", string.Empty));
        SetupInspect("{{.HostConfig.NetworkMode}}",
            new ProcessExecutionResult(0, networkMode + "\n", string.Empty));
        SetupInspect("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}",
            new ProcessExecutionResult(0, $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};", string.Empty));
        var effectiveEnvOut = envOut.Contains("DOTNET_CLI_HOME=", StringComparison.Ordinal)
            ? envOut
            : $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n{envOut}";
        SetupInspect("{{range .Config.Env}}{{.}}\n{{end}}",
            new ProcessExecutionResult(0, effectiveEnvOut, string.Empty));
        SetupInspect("{{if .Config.Labels}}{{index .Config.Labels \"ncf.custom-env.sha256\"}}{{end}}",
            new ProcessExecutionResult(0, string.Empty, string.Empty));
        SetupInspect("{{if .Config.Labels}}{{index .Config.Labels \"ncf.mdfetch-safety.sha256\"}}{{end}}",
            new ProcessExecutionResult(0, string.Empty, string.Empty));

        return runner;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    // ==================== H7: AirGappedMode Propagation, Image Freshness & Docker Diagnostics ====================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContainerEnvironmentFactory_PropagatesAirGappedModeToExecutorOptions(bool airGappedMode)
    {
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, string.Empty));

        var factory = CreateFactory(runnerMock.Object, useWsl: true, airGappedMode: airGappedMode);
        factory.IsWindowsOverride = false;

        var scope = CreateWorkspaceScope("/home/wsluser/wks/83", useWsl: true);
        await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(scope));

        Assert.Equal(airGappedMode, executor.Options.AirGappedMode);
    }

    [Fact]
    public void InspectImage_DistinguishesFreshExpiredMissingAndDockerUnavailable()
    {
        var options = new ContainerExecutorOptions
        {
            UseWsl = true,
            WslDistribution = "Ubuntu-24.04"
        };

        var freshRunner = new Mock<IProcessRunner>();
        freshRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(0, DateTime.UtcNow.AddDays(-2).ToString("O"), string.Empty));
        Assert.Equal(
            ContainerImageInspectionStatus.Fresh,
            NightCodeForgeContainerExecutor.InspectImage(freshRunner.Object, ContainerExecutorOptions.DefaultAgentBaseImage, options, TimeSpan.FromDays(30)).Status);

        var expiredRunner = new Mock<IProcessRunner>();
        expiredRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(0, DateTime.UtcNow.AddDays(-45).ToString("O"), string.Empty));
        var expiredResult = NightCodeForgeContainerExecutor.InspectImage(
            expiredRunner.Object, ContainerExecutorOptions.DefaultAgentBaseImage, options, TimeSpan.FromDays(30));
        Assert.Equal(ContainerImageInspectionStatus.Expired, expiredResult.Status);
        Assert.NotNull(expiredResult.CreatedUtc);

        var missingRunner = new Mock<IProcessRunner>();
        missingRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(1, string.Empty, "Error: No such image: ncf-agent-base:v6"));
        Assert.Equal(
            ContainerImageInspectionStatus.Missing,
            NightCodeForgeContainerExecutor.InspectImage(missingRunner.Object, ContainerExecutorOptions.DefaultAgentBaseImage, options, TimeSpan.FromDays(30)).Status);

        var daemonDownRunner = new Mock<IProcessRunner>();
        daemonDownRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(1, string.Empty, "Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?"));
        Assert.Equal(
            ContainerImageInspectionStatus.DockerUnavailable,
            NightCodeForgeContainerExecutor.InspectImage(daemonDownRunner.Object, ContainerExecutorOptions.DefaultAgentBaseImage, options, TimeSpan.FromDays(30)).Status);

        var win32Runner = new Mock<IProcessRunner>();
        win32Runner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Throws(new Win32Exception(2, "The system cannot find the file specified"));
        var win32Result = NightCodeForgeContainerExecutor.InspectImage(
            win32Runner.Object, ContainerExecutorOptions.DefaultAgentBaseImage, options, TimeSpan.FromDays(30));
        Assert.Equal(ContainerImageInspectionStatus.DockerUnavailable, win32Result.Status);
        Assert.Contains("Ubuntu-24.04", win32Result.DiagnosticOutput);
    }

    [Fact]
    public void EnsureImageReady_AirGappedMode_SkipsRebuildForExpiredImage_TagsExpiredAlternate_AndFailsFastWhenAbsent()
    {
        var oldTime = DateTime.UtcNow.AddDays(-45).ToString("O");

        // 1. Expired primary image + AirGappedMode = true -> skips docker build
        var expiredPrimaryCalls = new List<string>();
        var expiredPrimaryRunner = new Mock<IProcessRunner>();
        expiredPrimaryRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Callback<ProcessStartSpec>(s => expiredPrimaryCalls.Add(string.Join(' ', s.ArgumentList ?? [])))
            .Returns(new ProcessExecutionResult(0, oldTime, string.Empty));

        var airGappedOptions = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            AirGappedMode = true
        };
        ContainerMountAndDriftBuilder.EnsureImageReady(expiredPrimaryRunner.Object, airGappedOptions, NullLogger.Instance);
        Assert.DoesNotContain(expiredPrimaryCalls, c => c.Contains("build"));

        // 2. Primary missing + expired altImage + AirGappedMode = true -> tags altImage without docker build
        var altCalls = new List<string>();
        var altRunner = new Mock<IProcessRunner>();
        altRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Callback<ProcessStartSpec>(s => altCalls.Add(string.Join(' ', s.ArgumentList ?? [])))
            .Returns<ProcessStartSpec>(s =>
            {
                var args = string.Join(' ', s.ArgumentList ?? []);
                if (args.Contains("image inspect") && args.Contains(ContainerExecutorOptions.DefaultAgentBaseImage))
                {
                    return new ProcessExecutionResult(1, string.Empty, "Error: No such image");
                }
                if (args.Contains("image inspect") && args.Contains(ContainerExecutorOptions.AlternateAgentBaseImage))
                {
                    return new ProcessExecutionResult(0, oldTime, string.Empty);
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        ContainerMountAndDriftBuilder.EnsureImageReady(altRunner.Object, airGappedOptions, NullLogger.Instance);
        Assert.Contains(altCalls, c => c.Contains($"tag {ContainerExecutorOptions.AlternateAgentBaseImage} {ContainerExecutorOptions.DefaultAgentBaseImage}"));
        Assert.DoesNotContain(altCalls, c => c.Contains("build"));

        // 3. Both primary and alt missing + AirGappedMode = true -> fails fast without running docker build
        var missingCalls = new List<string>();
        var missingRunner = new Mock<IProcessRunner>();
        missingRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Callback<ProcessStartSpec>(s => missingCalls.Add(string.Join(' ', s.ArgumentList ?? [])))
            .Returns(new ProcessExecutionResult(1, string.Empty, "Error: No such image"));

        var airEx = Assert.Throws<InvalidOperationException>(() =>
            ContainerMountAndDriftBuilder.EnsureImageReady(missingRunner.Object, airGappedOptions, NullLogger.Instance));
        Assert.Contains("AirGappedMode", airEx.Message);
        Assert.DoesNotContain(missingCalls, c => c.Contains("build"));
    }

    [Fact]
    public void EnsureImageReady_OutsideAirGappedMode_PreservesExpiredLocalImageWhenOfflineRebuildFails()
    {
        var oldTime = DateTime.UtcNow.AddDays(-60).ToString("O");
        var logger = new CapturingLogger<NightCodeForgeContainerExecutor>();
        var buildAttempted = false;

        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(s =>
            {
                var args = string.Join(' ', s.ArgumentList ?? []);
                if (args.Contains("image inspect") && args.Contains(ContainerExecutorOptions.DefaultAgentBaseImage))
                {
                    return new ProcessExecutionResult(0, oldTime, string.Empty);
                }
                if (args.Contains("build"))
                {
                    buildAttempted = true;
                    return new ProcessExecutionResult(100, string.Empty, "E: Failed to fetch http://archive.ubuntu.com Temporary failure resolving 'archive.ubuntu.com'");
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            AirGappedMode = false
        };

        ContainerMountAndDriftBuilder.EnsureImageReady(runner.Object, options, logger);

        Assert.True(buildAttempted);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("preserving existing local image", StringComparison.OrdinalIgnoreCase) &&
            e.Message.Contains("archive.ubuntu.com", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EnsureContainerRunning_WhenNoLocalImageExistsAndBuildFails_PropagatesBuildStderrWithoutCallingDockerRun()
    {
        var executed = new List<string>();
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Callback<ProcessStartSpec>(s => executed.Add(string.Join(' ', s.ArgumentList ?? [])))
            .Returns<ProcessStartSpec>(s =>
            {
                var args = string.Join(' ', s.ArgumentList ?? []);
                if (args.Contains("image inspect"))
                {
                    return new ProcessExecutionResult(1, string.Empty, "Error: No such image");
                }
                if (args.Contains("build"))
                {
                    return new ProcessExecutionResult(100, string.Empty, "apt-get failed: Temporary failure resolving 'archive.ubuntu.com'");
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var options = new ContainerExecutorOptions
        {
            AutoStartContainer = true,
            ContainerNameOrId = "ncf-build-fail",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage
        };

        var ex = Assert.Throws<ContainerImageBuildException>(() => CreateExecutor(options, runner.Object).EnsureContainerRunning());
        Assert.Equal(100, ex.ExitCode);
        Assert.Equal(ContainerExecutorOptions.DefaultAgentBaseImage, ex.ImageName);
        Assert.Contains("Temporary failure resolving 'archive.ubuntu.com'", ex.Message);
        Assert.DoesNotContain(executed, c => c.Contains(" run ") || c.StartsWith("run ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(
        1,
        "The command 'docker' could not be found in this WSL 2 distro.\nWe recommend to activate the WSL integration in Docker Desktop settings.",
        "",
        "Docker CLI is unavailable in WSL distro",
        "Ubuntu-24.04")]
    [InlineData(
        1,
        "",
        "execvpe(docker) failed: No such file or directory",
        "Docker CLI is unavailable in WSL distro",
        "Ubuntu-24.04")]
    [InlineData(
        127,
        "",
        "bash: docker: command not found",
        "Docker CLI is unavailable in WSL distro",
        "Ubuntu-24.04")]
    [InlineData(
        1,
        "",
        "Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?",
        "unreachable or stopped",
        "service docker start")]
    [InlineData(
        1,
        "",
        "permission denied while trying to connect to the Docker daemon socket at unix:///var/run/docker.sock: Get \"http://%2Fvar%2Frun%2Fdocker.sock/v1.45/images/ncf-agent-base:v6/json\": dial unix /var/run/docker.sock: connect: permission denied",
        "Permission denied accessing the Docker socket",
        "usermod -aG docker")]
    public void EnsureContainerRunning_DiagnosesWslIntegrationStoppedDaemonAndSocketPermissionsWithoutCallingDockerRun(
        int exitCode,
        string stdout,
        string stderr,
        string expectedDiagnosticPart1,
        string expectedDiagnosticPart2)
    {
        var executed = new List<string>();
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Callback<ProcessStartSpec>(s => executed.Add(string.Join(' ', s.ArgumentList ?? [])))
            .Returns(new ProcessExecutionResult(exitCode, stdout, stderr));

        // 1. Managed base image (fails during EnsureImageReady -> InspectImage)
        var managedOptions = new ContainerExecutorOptions
        {
            AutoStartContainer = true,
            UseWsl = true,
            WslDistribution = "Ubuntu-24.04",
            ContainerNameOrId = "ncf-wsl-diag-managed",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage
        };

        var managedEx = Assert.Throws<DockerUnavailableException>(() =>
            CreateExecutor(managedOptions, runner.Object).EnsureContainerRunning());
        Assert.Contains(expectedDiagnosticPart1, managedEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedDiagnosticPart2, managedEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(executed, c => c.Contains(" run ") || c.StartsWith("run ", StringComparison.Ordinal));

        // 2. Non-managed image (fails during container inspect before docker run)
        executed.Clear();
        var customOptions = new ContainerExecutorOptions
        {
            AutoStartContainer = true,
            UseWsl = true,
            WslDistribution = "Ubuntu-24.04",
            ContainerNameOrId = "ncf-wsl-diag-custom",
            ContainerImage = "alpine:latest"
        };

        var customEx = Assert.Throws<DockerUnavailableException>(() =>
            CreateExecutor(customOptions, runner.Object).EnsureContainerRunning());
        Assert.Contains(expectedDiagnosticPart1, customEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedDiagnosticPart2, customEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(executed, c => c.Contains(" run ") || c.StartsWith("run ", StringComparison.Ordinal));
    }

    [Fact]
    public void NotImplementedExceptionMockRunner_RemainsNonThrowingInEnsureContainerRunningAndEnsureImageReady()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>())).Throws(new NotImplementedException());

        var options = new ContainerExecutorOptions
        {
            AutoStartContainer = true,
            ContainerNameOrId = "ncf-not-implemented",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage
        };

        var executor = CreateExecutor(options, runner.Object);
        executor.EnsureImageReady();
        executor.EnsureContainerRunning();
        Assert.False(NightCodeForgeContainerExecutor.IsImageFresh(runner.Object, options.ContainerImage!, options, TimeSpan.FromDays(30)));
    }

    // ==================== H8: NuGet.Config Sanitization, Conditional Cache & Drift ====================

    [Fact]
    public void DefaultAgentBaseDockerfile_PreCreatesNuGetDirsWithNonRootOwnershipAndFallbackDir()
    {
        var dockerfile = ContainerExecutorOptions.DefaultAgentBaseDockerfile;
        var mkdirLine = dockerfile
            .Split('\n')
            .Single(l => l.TrimStart().StartsWith("RUN mkdir -p ", StringComparison.Ordinal));

        Assert.Contains("/ncf-home/.nuget/NuGet", mkdirLine);
        Assert.Contains("/cache/nuget-fallback", mkdirLine);
        Assert.Contains("chown -R 1000:1000 /ncf-home/.nuget", dockerfile);
        Assert.Contains("chmod -R 777 /cache /ncf-home", dockerfile);
    }

    [Fact]
    public void NuGetConfigSanitizer_RetainsHttpsSourcesMappingsAndClearTextCreds_StripsWindowsPathsAndWarnsOnDpapi()
    {
        const string rawWindowsConfig = """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
                <add key="CorpFeed" value="https://pkgs.corp.example/v3/index.json" />
                <add key="CorpWithDpapi" value="https://dpapi.corp.example/v3/index.json" />
                <add key="LocalDrive" value="C:\dev\local-packages" />
                <add key="UncShare" value="\\fileserver\nuget\packages" />
                <add key="FileUri" value="file:///D:/packages" />
              </packageSources>
              <disabledPackageSources>
                <add key="LegacyDisabled" value="true" />
              </disabledPackageSources>
              <packageSourceMapping>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
                <packageSource key="CorpFeed">
                  <package pattern="Corp.*" />
                </packageSource>
                <packageSource key="LocalDrive">
                  <package pattern="Local.*" />
                </packageSource>
              </packageSourceMapping>
              <fallbackPackageFolders>
                <add key="Microsoft Visual Studio Offline Packages" value="C:\Program Files (x86)\Microsoft SDKs\NuGetPackages\" />
                <add key="LinuxShared" value="/usr/share/nuget/fallback" />
              </fallbackPackageFolders>
              <config>
                <add key="globalPackagesFolder" value="D:\NuGetCache\packages" />
                <add key="maxHttpRequestsPerSource" value="16" />
              </config>
              <packageSourceCredentials>
                <CorpFeed>
                  <add key="Username" value="ci-reader" />
                  <add key="ClearTextPassword" value="pat-token-123" />
                </CorpFeed>
                <CorpWithDpapi>
                  <add key="Username" value="corp-user" />
                  <add key="Password" value="AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA..." />
                </CorpWithDpapi>
                <LocalDrive>
                  <add key="Username" value="unused" />
                  <add key="ClearTextPassword" value="unused" />
                </LocalDrive>
              </packageSourceCredentials>
            </configuration>
            """;

        var logger = new CapturingLogger<ContainerEnvironmentFactory>();
        var result = NuGetConfigSanitizer.SanitizeXml(rawWindowsConfig, logger);

        Assert.Contains("https://api.nuget.org/v3/index.json", result.SanitizedXml);
        Assert.Contains("https://pkgs.corp.example/v3/index.json", result.SanitizedXml);
        Assert.Contains("LegacyDisabled", result.SanitizedXml);
        Assert.Contains("<package pattern=\"Corp.*\" />", result.SanitizedXml);
        Assert.Contains("ClearTextPassword", result.SanitizedXml);
        Assert.Contains("pat-token-123", result.SanitizedXml);
        Assert.Contains("/usr/share/nuget/fallback", result.SanitizedXml);
        Assert.Contains("maxHttpRequestsPerSource", result.SanitizedXml);

        Assert.DoesNotContain(@"C:\dev\local-packages", result.SanitizedXml);
        Assert.DoesNotContain(@"\\fileserver\nuget\packages", result.SanitizedXml);
        Assert.DoesNotContain("file:///D:/packages", result.SanitizedXml);
        Assert.DoesNotContain(@"Microsoft SDKs\NuGetPackages", result.SanitizedXml);
        Assert.DoesNotContain(@"D:\NuGetCache\packages", result.SanitizedXml);
        Assert.DoesNotContain("AQAAANCMnd8BFdERjHoAwE", result.SanitizedXml);
        Assert.DoesNotContain("LocalDrive", result.SanitizedXml);

        Assert.Equal(["LocalDrive", "UncShare", "FileUri"], result.StrippedPackageSources);
        Assert.Single(result.StrippedFallbackFolders);
        Assert.Equal(["CorpWithDpapi"], result.StrippedDpapiCredentialSources);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("CorpWithDpapi") &&
            e.Message.Contains("DPAPI", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_ResolvesWslNuGetConfigFirst_FallsBackToSanitizedWindowsConfig_AndGuardsFallbackCache()
    {
        var winAppData = Path.Combine(_tempDir, "AppData", "Roaming");
        var winNuGetDir = Path.Combine(winAppData, "NuGet");
        var winUserProfile = Path.Combine(_tempDir, "UserProfile");
        var sanitizedDir = Path.Combine(_tempDir, "SanitizedOut");
        Directory.CreateDirectory(winNuGetDir);
        Directory.CreateDirectory(winUserProfile);

        var winConfigPath = Path.Combine(winNuGetDir, "NuGet.Config");
        await File.WriteAllTextAsync(winConfigPath, """
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                <add key="WinOnly" value="C:\win-local" />
              </packageSources>
            </configuration>
            """);

        // 1. Native WSL ~/.nuget/NuGet/NuGet.Config exists -> prefers ~/.nuget/NuGet/NuGet.Config; Windows fallback packages absent -> null
        var wslPresentRunner = new Mock<IProcessRunner>();
        wslPresentRunner.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("test -f ~/.nuget/NuGet/NuGet.Config"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));
        wslPresentRunner.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("--exec")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var factory1 = CreateFactory(wslPresentRunner.Object, useWsl: true);
        factory1.IsWindowsOverride = true;
        factory1.WindowsAppDataDirectoryOverride = winAppData;
        factory1.WindowsUserProfileDirectoryOverride = winUserProfile;
        factory1.SanitizedNuGetConfigDirectoryOverride = sanitizedDir;

        var scope1 = CreateWorkspaceScope("/home/wsluser/wks/83", useWsl: true);
        await using var exec1 = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory1.CreateContainerEnvironmentAsync(scope1));

        Assert.Equal("~/.nuget/NuGet/NuGet.Config", exec1.Options.NugetConfigPath);
        Assert.Null(exec1.Options.NugetFallbackPackagesPath);

        // 2. Native WSL config absent + Windows %USERPROFILE%\.nuget\packages exists -> sanitized copy + fallback mount
        var winNuGetPackages = Path.Combine(winUserProfile, ".nuget", "packages");
        Directory.CreateDirectory(winNuGetPackages);

        var wslCacheScripts = new List<string>();
        var wslAbsentRunner = new Mock<IProcessRunner>();
        wslAbsentRunner.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("test -f ~/.nuget/NuGet/NuGet.Config"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, string.Empty));
        wslAbsentRunner.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("--exec")),
                It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => wslCacheScripts.Add(spec.ArgumentList!.Last()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var factory2 = CreateFactory(wslAbsentRunner.Object, useWsl: true);
        factory2.IsWindowsOverride = true;
        factory2.WindowsAppDataDirectoryOverride = winAppData;
        factory2.WindowsUserProfileDirectoryOverride = winUserProfile;
        factory2.SanitizedNuGetConfigDirectoryOverride = sanitizedDir;

        await using var exec2 = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory2.CreateContainerEnvironmentAsync(scope1));

        var expectedSanitizedPath = Path.Combine(sanitizedDir, "NuGet.Config");
        Assert.Equal(expectedSanitizedPath, exec2.Options.NugetConfigPath);
        Assert.True(File.Exists(expectedSanitizedPath));
        var sanitizedText = await File.ReadAllTextAsync(expectedSanitizedPath);
        Assert.Contains("https://api.nuget.org/v3/index.json", sanitizedText);
        Assert.DoesNotContain(@"C:\win-local", sanitizedText);
        Assert.Equal(winNuGetPackages, exec2.Options.NugetFallbackPackagesPath);

        // EnsureHostPackageCacheDirectoriesOnceAsync must NEVER run mkdir/chmod on the :ro Windows host cache path
        Assert.All(wslCacheScripts, script => Assert.DoesNotContain("UserProfile", script));

        // 3. RestrictedReadOnly & SystemNightwatch omit NuGet.Config
        var roScope = CreateWorkspaceScope("/home/wsluser/wks/83", SandboxSecurityTier.RestrictedReadOnly, useWsl: true);
        await using var roExec = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory2.CreateContainerEnvironmentAsync(roScope));
        Assert.Null(roExec.Options.NugetConfigPath);

        var nwScope = SandboxScopeDescriptor.ForNightwatch("/logs", "/logs", "/skills", "/skills") with
        {
            WslDistribution = "Ubuntu-24.04"
        };
        await using var nwExec = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory2.CreateContainerEnvironmentAsync(nwScope));
        Assert.Null(nwExec.Options.NugetConfigPath);
        Assert.Null(nwExec.Options.NugetFallbackPackagesPath);
    }

    [Fact]
    public async Task BuildVolumeMounts_DockerRunArgs_AndShellPreamble_TargetContainerHomeExcludeRoAndGuardFallbackEnv()
    {
        var customOptions = new ContainerExecutorOptions
        {
            ContainerImage = "mcr.microsoft.com/dotnet/sdk:10.0",
            HostWorkspacePath = "/home/wsluser/wks/1",
            UseWsl = true,
            WslUserName = "wsluser",
            ExpandTildeInMounts = true,
            MountPackageCaches = true,
            NugetConfigPath = "~/.nuget/NuGet/NuGet.Config",
            NugetFallbackPackagesPath = @"C:\Users\dev\.nuget\packages"
        };

        var customMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(customOptions);
        var customConfigMount = Assert.Single(customMounts, m => m.ContainerPath == ContainerExecutorOptions.CustomImageNuGetConfigContainerPath);
        Assert.Equal("/home/wsluser/.nuget/NuGet/NuGet.Config", customConfigMount.HostPath);
        Assert.True(customConfigMount.IsReadOnly);

        var fallbackMount = Assert.Single(customMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath);
        Assert.Equal("/mnt/c/Users/dev/.nuget/packages", fallbackMount.HostPath);
        Assert.True(fallbackMount.IsReadOnly);

        var customArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(customOptions);
        Assert.Contains($"{ContainerExecutorOptions.NuGetFallbackPackagesEnvVarName}={ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath}", customArgs);

        var managedOptions = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/wsluser/wks/1",
            UseWsl = true,
            WslUserName = "wsluser",
            ExpandTildeInMounts = true,
            MountPackageCaches = true,
            NugetConfigPath = "~/.nuget/NuGet/NuGet.Config",
            NugetFallbackPackagesPath = null
        };
        var managedMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(managedOptions);
        Assert.Contains(managedMounts, m => m.ContainerPath == "/ncf-home/.nuget/NuGet/NuGet.Config" && m.IsReadOnly);
        Assert.DoesNotContain(managedMounts, m => m.ContainerPath == ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath);
        var managedArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(managedOptions);
        Assert.DoesNotContain(managedArgs, a => a.StartsWith($"{ContainerExecutorOptions.NuGetFallbackPackagesEnvVarName}=", StringComparison.Ordinal));

        // RestrictedReadOnly excludes NuGet.Config even if NugetConfigPath is set
        var roOptions = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/wsluser/wks/1",
            IsRestrictedReadOnly = true,
            NugetConfigPath = "/tmp/sanitized/NuGet.Config"
        };
        var roMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(roOptions);
        Assert.DoesNotContain(roMounts, m => m.ContainerPath.EndsWith("NuGet.Config", StringComparison.OrdinalIgnoreCase));

        // Shell preamble exports NUGET_FALLBACK_PACKAGES only when NugetFallbackPackagesPath is present
        var preambleWithFallback = await CapturePreambleAsync(customOptions);
        Assert.Contains("export NUGET_FALLBACK_PACKAGES=\"/cache/nuget-fallback\"", preambleWithFallback);

        var preambleWithoutFallback = await CapturePreambleAsync(managedOptions);
        Assert.DoesNotContain("NUGET_FALLBACK_PACKAGES", preambleWithoutFallback);
    }

    [Fact]
    public async Task DetectContainerDrift_EnforcesSymmetricChecksForNuGetConfigAndFallbackPackages()
    {
        var baseOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-nuget-drift",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/wsluser/wks/1",
            MountPackageCaches = true,
            UseWsl = true,
            WslUserName = "wsluser",
            ExpandTildeInMounts = true,
            NugetConfigPath = "/home/wsluser/.nuget/NuGet/NuGet.Config",
            NugetFallbackPackagesPath = "/mnt/c/Users/dev/.nuget/packages"
        };

        var expectedMountsOut = BuildMountsInspectOutput(baseOptions);
        var validEnv =
            $"DOTNET_ROOT=/usr/share/dotnet\n" +
            $"CARGO_HOME=/cache/cargo\n" +
            $"{ContainerExecutorOptions.NpmCacheEnvVarName}={ContainerExecutorOptions.ContainerNpmCachePath}\n" +
            $"{ContainerExecutorOptions.NuGetFallbackPackagesEnvVarName}={ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath}\n";

        // 1. Clean match
        var cleanRunner = CreateDriftRunner(expectedMountsOut, validEnv);
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(cleanRunner.Object, baseOptions));
        Assert.Null(ContainerMountAndDriftBuilder.DetectContainerDrift(cleanRunner.Object, baseOptions));

        // 2. NuGet.Config source changed (e.g. switched from sanitized Windows file to native WSL file)
        var changedConfigSourceMounts = expectedMountsOut.Replace(
            "/home/wsluser/.nuget/NuGet/NuGet.Config",
            "/mnt/c/Users/dev/.nightcodeforge/nuget/NuGet.Config",
            StringComparison.Ordinal);
        var configSourceDriftRunner = CreateDriftRunner(changedConfigSourceMounts, validEnv);
        var configSourceDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(configSourceDriftRunner.Object, baseOptions);
        Assert.NotNull(configSourceDrift);
        Assert.Contains("/ncf-home/.nuget/NuGet/NuGet.Config", configSourceDrift);

        // 3. NuGet.Config became stale when NugetConfigPath is null (or RestrictedReadOnly)
        var noConfigOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-nuget-drift",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/wsluser/wks/1",
            MountPackageCaches = true,
            UseWsl = true,
            WslUserName = "wsluser",
            ExpandTildeInMounts = true,
            NugetConfigPath = null,
            NugetFallbackPackagesPath = "/mnt/c/Users/dev/.nuget/packages"
        };
        var staleConfigRunner = CreateDriftRunner(expectedMountsOut, validEnv);
        var staleConfigDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(staleConfigRunner.Object, noConfigOptions);
        Assert.NotNull(staleConfigDrift);
        Assert.Contains("/ncf-home/.nuget/NuGet/NuGet.Config (expected absent)", staleConfigDrift);

        // 4. Fallback package cache source mismatch
        var changedFallbackSourceMounts = expectedMountsOut.Replace(
            "/mnt/c/Users/dev/.nuget/packages",
            "/mnt/c/Users/other/.nuget/packages",
            StringComparison.Ordinal);
        var fallbackSourceRunner = CreateDriftRunner(changedFallbackSourceMounts, validEnv);
        var fallbackSourceDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(fallbackSourceRunner.Object, baseOptions);
        Assert.NotNull(fallbackSourceDrift);
        Assert.Contains(ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath, fallbackSourceDrift);

        // 5. Missing NUGET_FALLBACK_PACKAGES env var
        var missingFallbackEnvRunner = CreateDriftRunner(
            expectedMountsOut,
            $"DOTNET_ROOT=/usr/share/dotnet\nCARGO_HOME=/cache/cargo\n{ContainerExecutorOptions.NpmCacheEnvVarName}={ContainerExecutorOptions.ContainerNpmCachePath}\n");
        var missingFallbackEnvDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(missingFallbackEnvRunner.Object, baseOptions);
        Assert.NotNull(missingFallbackEnvDrift);
        Assert.Contains("NUGET_FALLBACK_PACKAGES='/cache/nuget-fallback'", missingFallbackEnvDrift);

        // 6. Stale fallback mount and env var when NugetFallbackPackagesPath becomes null
        var noFallbackOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-nuget-drift",
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            HostWorkspacePath = "/home/wsluser/wks/1",
            MountPackageCaches = true,
            UseWsl = true,
            WslUserName = "wsluser",
            ExpandTildeInMounts = true,
            NugetConfigPath = "/home/wsluser/.nuget/NuGet/NuGet.Config",
            NugetFallbackPackagesPath = null
        };
        var staleFallbackMountRunner = CreateDriftRunner(expectedMountsOut, validEnv);
        var staleFallbackMountDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(staleFallbackMountRunner.Object, noFallbackOptions);
        Assert.NotNull(staleFallbackMountDrift);
        Assert.Contains("/cache/nuget-fallback (expected absent)", staleFallbackMountDrift);

        var cleanNoFallbackMounts = BuildMountsInspectOutput(noFallbackOptions);
        var staleFallbackEnvRunner = CreateDriftRunner(cleanNoFallbackMounts, validEnv);
        var staleFallbackEnvDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(staleFallbackEnvRunner.Object, noFallbackOptions);
        Assert.NotNull(staleFallbackEnvDrift);
        Assert.Contains("stale NUGET_FALLBACK_PACKAGES='/cache/nuget-fallback'", staleFallbackEnvDrift);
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

        using var shell = new PersistentContainerShellSession(
            options,
            runnerMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger.Instance);
        shell.Start();

        await shell.WriteEnvironmentPreambleAsync();
        await writer.FlushAsync();
        return Encoding.UTF8.GetString(memoryStream.ToArray());
    }

    // ==================== Review Findings Coverage ====================

    [Fact]
    public void TryDiagnoseDockerAvailabilityFailure_ZeroExitCode_NativeLinuxSocket_BuildRefused_AndDaemonExit127()
    {
        var wslOptions = new ContainerExecutorOptions { UseWsl = true, WslDistribution = "Ubuntu-24.04" };
        var linuxOptions = new ContainerExecutorOptions { UseWsl = false };

        // 1. ExitCode == 0 never triggers a diagnostic even when output mentions error phrases.
        Assert.False(ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
            0,
            "Cannot connect to the Docker daemon",
            "permission denied on docker.sock",
            wslOptions,
            out var zeroExitDiagnostic));
        Assert.Empty(zeroExitDiagnostic);

        // 2. Native Linux (UseWsl = false) permission denied on docker.sock omits WSL / wsl --terminate guidance.
        Assert.True(ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
            1,
            string.Empty,
            "permission denied while trying to connect to the Docker daemon socket at unix:///var/run/docker.sock",
            linuxOptions,
            out var linuxPermDiagnostic));
        Assert.Contains("newgrp docker", linuxPermDiagnostic);
        Assert.DoesNotContain("wsl", linuxPermDiagnostic, StringComparison.OrdinalIgnoreCase);

        // 3. Generic TCP connection refused during docker build (proxy/registry) is NOT misclassified as daemon unavailable.
        Assert.False(ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
            1,
            string.Empty,
            "ERROR: failed to solve: dial tcp 127.0.0.1:8080: connect: connection refused",
            wslOptions,
            out _));

        // 4. Exit code 127 returned from daemon / BuildKit is NOT misclassified as missing docker CLI.
        Assert.False(ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
            127,
            string.Empty,
            "docker: Error response from daemon: failed to create task for container: OCI runtime create failed",
            wslOptions,
            out _));
        Assert.False(ContainerMountAndDriftBuilder.TryDiagnoseDockerAvailabilityFailure(
            127,
            string.Empty,
            "ERROR: failed to solve: process \"/bin/sh -c missing-tool\" did not complete successfully: exit code: 127",
            wslOptions,
            out _));
    }

    [Fact]
    public void EnsureImageReady_WhenExpiredImageRefreshFailsWithProxyConnectionRefused_PreservesExistingImageAndLogsWarning()
    {
        var oldTime = DateTime.UtcNow.AddDays(-60).ToString("O");
        var logger = new CapturingLogger<NightCodeForgeContainerExecutor>();

        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(s =>
            {
                var args = string.Join(' ', s.ArgumentList ?? []);
                if (args.Contains("image inspect") && args.Contains(ContainerExecutorOptions.DefaultAgentBaseImage))
                {
                    return new ProcessExecutionResult(0, oldTime, string.Empty);
                }

                if (args.Contains("build"))
                {
                    return new ProcessExecutionResult(
                        1,
                        string.Empty,
                        "ERROR: failed to solve: dial tcp 127.0.0.1:8080: connect: connection refused");
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            AirGappedMode = false
        };

        ContainerMountAndDriftBuilder.EnsureImageReady(runner.Object, options, logger);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("preserving existing local image", StringComparison.OrdinalIgnoreCase) &&
            e.Message.Contains("127.0.0.1:8080", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void InspectImage_ToleratesSmallFutureClockSkewAsFresh_AndMarksFarFutureAsExpired()
    {
        var options = new ContainerExecutorOptions();

        var smallFutureRunner = new Mock<IProcessRunner>();
        smallFutureRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(0, DateTime.UtcNow.AddSeconds(30).ToString("O"), string.Empty));
        Assert.Equal(
            ContainerImageInspectionStatus.Fresh,
            NightCodeForgeContainerExecutor.InspectImage(
                smallFutureRunner.Object,
                ContainerExecutorOptions.DefaultAgentBaseImage,
                options,
                TimeSpan.FromDays(30)).Status);

        var farFutureRunner = new Mock<IProcessRunner>();
        farFutureRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(0, DateTime.UtcNow.AddHours(1).ToString("O"), string.Empty));
        Assert.Equal(
            ContainerImageInspectionStatus.Expired,
            NightCodeForgeContainerExecutor.InspectImage(
                farFutureRunner.Object,
                ContainerExecutorOptions.DefaultAgentBaseImage,
                options,
                TimeSpan.FromDays(30)).Status);
    }

    [Fact]
    public void EnsureImageReady_WhenTaggingAlternateFails_ThrowsOnDockerUnavailableAndLogsWarningOnOtherFailure()
    {
        var freshTime = DateTime.UtcNow.AddDays(-1).ToString("O");

        var unavailableRunner = new Mock<IProcessRunner>();
        unavailableRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(s =>
            {
                var args = string.Join(' ', s.ArgumentList ?? []);
                if (args.Contains("image inspect") && args.Contains(ContainerExecutorOptions.DefaultAgentBaseImage))
                {
                    return new ProcessExecutionResult(1, string.Empty, "Error: No such image");
                }
                if (args.Contains("image inspect") && args.Contains(ContainerExecutorOptions.AlternateAgentBaseImage))
                {
                    return new ProcessExecutionResult(0, freshTime, string.Empty);
                }
                if (s.ArgumentList?.Contains("tag") == true)
                {
                    return new ProcessExecutionResult(1, string.Empty, "Cannot connect to the Docker daemon at unix:///var/run/docker.sock");
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var options = new ContainerExecutorOptions { ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage };
        Assert.Throws<DockerUnavailableException>(() =>
            ContainerMountAndDriftBuilder.EnsureImageReady(unavailableRunner.Object, options, NullLogger.Instance));

        var logger = new CapturingLogger<NightCodeForgeContainerExecutor>();
        var nonAvailabilityFailRunner = new Mock<IProcessRunner>();
        nonAvailabilityFailRunner.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(s =>
            {
                var args = string.Join(' ', s.ArgumentList ?? []);
                if (args.Contains("image inspect") && args.Contains(ContainerExecutorOptions.DefaultAgentBaseImage))
                {
                    return new ProcessExecutionResult(1, string.Empty, "Error: No such image");
                }
                if (args.Contains("image inspect") && args.Contains(ContainerExecutorOptions.AlternateAgentBaseImage))
                {
                    return new ProcessExecutionResult(0, freshTime, string.Empty);
                }
                if (s.ArgumentList?.Contains("tag") == true)
                {
                    return new ProcessExecutionResult(1, string.Empty, "Error response from daemon: tag denied");
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        ContainerMountAndDriftBuilder.EnsureImageReady(nonAvailabilityFailRunner.Object, options, logger);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("Failed to tag existing image", StringComparison.OrdinalIgnoreCase) &&
            e.Message.Contains("tag denied", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ShouldMountNuGetFallbackPackages_ExcludesSystemNightwatchScope()
    {
        var nwScope = SandboxScopeDescriptor.ForNightwatch("/logs", "/logs", "/skills", "/skills");
        var options = new ContainerExecutorOptions
        {
            Scope = nwScope,
            MountPackageCaches = true,
            NugetFallbackPackagesPath = @"C:\Users\dev\.nuget\packages"
        };

        Assert.False(ContainerMountAndDriftBuilder.ShouldMountNuGetFallbackPackages(options));
        Assert.DoesNotContain(
            ContainerMountAndDriftBuilder.BuildVolumeMounts(options),
            m => m.ContainerPath == ContainerExecutorOptions.ContainerNuGetFallbackPackagesPath);
        Assert.DoesNotContain(
            ContainerMountAndDriftBuilder.BuildDockerRunArgs(options),
            a => a.StartsWith($"{ContainerExecutorOptions.NuGetFallbackPackagesEnvVarName}=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NuGetConfigSanitizer_NormalizesEncoding_StripsFileDriveUri_HandlesClearElements_AndIsThreadSafe()
    {
        // 1. UTF-16 declaration is normalized to UTF-8 and writes UTF-8 bytes parseable via XDocument.Load
        const string utf16DeclaredXml = """
            <?xml version="1.0" encoding="utf-16"?>
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <config>
                <add key="repositoryPath" value="file:///D:/packages" />
              </config>
            </configuration>
            """;

        Assert.True(NuGetConfigSanitizer.IsWindowsRootedPath("file:///D:/packages"));
        var sanitized = NuGetConfigSanitizer.SanitizeXml(utf16DeclaredXml);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n", sanitized.SanitizedXml, StringComparison.Ordinal);
        Assert.DoesNotContain("utf-16", sanitized.SanitizedXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("file:///D:/packages", sanitized.SanitizedXml, StringComparison.OrdinalIgnoreCase);

        var sourcePath = Path.Combine(_tempDir, "win-NuGet.Config");
        var destPath = Path.Combine(_tempDir, "out", "NuGet.Config");
        await File.WriteAllTextAsync(sourcePath, utf16DeclaredXml, Encoding.UTF8);

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() =>
                NuGetConfigSanitizer.TryGenerateSanitizedConfigFile(sourcePath, destPath, NullLogger.Instance))));
        Assert.All(results, Assert.True);

        await using (var fs = File.OpenRead(destPath))
        {
            var reloaded = XDocument.Load(fs);
            Assert.Equal("utf-8", reloaded.Declaration?.Encoding);
        }

        // 2. Deliberate <packageSources><clear /></packageSources> without stripped entries is preserved
        const string deliberateClearXml = """
            <configuration>
              <packageSources>
                <clear />
              </packageSources>
            </configuration>
            """;
        var deliberateResult = NuGetConfigSanitizer.SanitizeXml(deliberateClearXml);
        Assert.Contains("<clear />", deliberateResult.SanitizedXml);

        // 3. Orphaned <clear /> alongside only stripped entries is removed in packageSources, fallbackPackageFolders, and packageSourceMapping
        const string strippedWithClearXml = """
            <configuration>
              <packageSources>
                <clear />
                <add key="WinOnly" value="C:\local-feed" />
              </packageSources>
              <fallbackPackageFolders>
                <clear />
                <add key="WinFallback" value="C:\Program Files\dotnet\sdk\NuGetFallbackFolder" />
              </fallbackPackageFolders>
              <packageSourceMapping>
                <clear />
                <packageSource key="WinOnly">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """;
        var strippedClearResult = NuGetConfigSanitizer.SanitizeXml(strippedWithClearXml);
        Assert.DoesNotContain("<clear", strippedClearResult.SanitizedXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fallbackPackageFolders", strippedClearResult.SanitizedXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("packageSourceMapping", strippedClearResult.SanitizedXml, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("root", "/root/.nuget/NuGet/NuGet.Config")]
    [InlineData(null, "/home/customuser/.nuget/NuGet/NuGet.Config")]
    public async Task ContainerEnvironmentFactory_ResolveNuGetConfigPath_UsesExactWslResolvedHomePathWhenReturnedByProbe(
        string? wslUserName,
        string expectedResolvedPath)
    {
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>()))
            .Returns<int>(id => $"~/.nightcodeforge/wks/{id}/memory");
        pathResolverMock.Setup(m => m.GetWorkspaceMemoryPath(It.IsAny<int>(), It.IsAny<string?>()))
            .Returns<int, string?>((id, _) => $"~/.nightcodeforge/wks/{id}/memory");
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);
        pathResolverMock.Setup(p => p.GetWslUserName()).Returns(wslUserName!);
        pathResolverMock.Setup(p => p.GetWslUserName(It.IsAny<string?>())).Returns(wslUserName!);

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>()))
            .Returns("0:0");

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Any(a => a.Contains("test -f ~/.nuget/NuGet/NuGet.Config"))),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, expectedResolvedPath + "\n", string.Empty));
        runnerMock.Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("--exec")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, string.Empty, string.Empty));

        var factory = new ContainerEnvironmentFactory(
            runnerMock.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions
            {
                DefaultWslDistribution = "Ubuntu-24.04",
                WslExecutable = "wsl.exe"
            }),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNetworkSafetyConfigurator(Options.Create(new SecurityOptions())),
            pathResolverMock.Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultRuntimeDetector(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultStackImageBuilder(),
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateDefaultToolchainProvisioner(),
            identityMock.Object,
            new Mock<IOperationsTelemetryService>().Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance);
        factory.IsWindowsOverride = true;

        var scope = CreateWorkspaceScope("/root/wks/83", useWsl: true);
        await using var executor = Assert.IsType<NightCodeForgeContainerExecutor>(
            await factory.CreateContainerEnvironmentAsync(scope));

        Assert.Equal(expectedResolvedPath, executor.Options.NugetConfigPath);
        var mounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(executor.Options);
        var configMount = Assert.Single(mounts, m => m.ContainerPath == "/ncf-home/.nuget/NuGet/NuGet.Config");
        Assert.Equal(expectedResolvedPath, configMount.HostPath);
    }

    [Fact]
    public async Task DefaultAgentBaseDockerfile_RetriesAptGetUpdate_AndEnsureImageReadySerializesConcurrentBuilds()
    {
        var dockerfile = ContainerExecutorOptions.DefaultAgentBaseDockerfile;
        Assert.Contains(
            $"ARG {ContainerExecutorOptions.BaseImageBuildArgName}={ContainerExecutorOptions.DefaultBaseOsImage}",
            dockerfile);
        Assert.Contains(
            $"FROM ${{{ContainerExecutorOptions.BaseImageBuildArgName}}}",
            dockerfile);
        Assert.Equal(
            [
                ContainerExecutorOptions.DefaultBaseOsImage,
                ContainerExecutorOptions.FallbackEcrBaseOsImage,
                ContainerExecutorOptions.FallbackDockerHubBaseOsImage
            ],
            ContainerExecutorOptions.BaseOsImageCandidates);

        var loopStart = dockerfile.IndexOf("for attempt in 1 2 3; do", StringComparison.Ordinal);
        var updateIndex = dockerfile.IndexOf("update", loopStart >= 0 ? loopStart : 0, StringComparison.Ordinal);
        var installIndex = dockerfile.IndexOf("apt-get install", loopStart >= 0 ? loopStart : 0, StringComparison.Ordinal);
        var breakIndex = dockerfile.IndexOf("&& break;", loopStart >= 0 ? loopStart : 0, StringComparison.Ordinal);
        var doneIndex = dockerfile.IndexOf("done", loopStart >= 0 ? loopStart : 0, StringComparison.Ordinal);

        Assert.True(loopStart >= 0);
        Assert.True(updateIndex > loopStart);
        Assert.True(installIndex > updateIndex);
        Assert.True(breakIndex > installIndex);
        Assert.True(doneIndex > breakIndex);

        var updateSegment = dockerfile[loopStart..installIndex];
        Assert.Contains("Acquire::ForceIPv4=true", updateSegment);
        Assert.Contains("Acquire::http::Timeout=30", updateSegment);
        Assert.Contains("Acquire::https::Timeout=30", updateSegment);
        Assert.Contains("Acquire::Retries=3", updateSegment);
        Assert.Contains("Acquire::http::No-Cache=true", updateSegment);
        Assert.Contains("Acquire::http::Pipeline-Depth=0", updateSegment);

        var installSegment = dockerfile[installIndex..breakIndex];
        Assert.Contains("Acquire::ForceIPv4=true", installSegment);
        Assert.Contains("Acquire::http::Timeout=30", installSegment);
        Assert.Contains("Acquire::https::Timeout=30", installSegment);
        Assert.Contains("Acquire::Retries=3", installSegment);
        Assert.DoesNotContain("Acquire::http::No-Cache=true", installSegment);
        Assert.DoesNotContain("Acquire::http::Pipeline-Depth=0", installSegment);

        var retryCleanupSegment = dockerfile[breakIndex..doneIndex];
        Assert.Contains("rm -rf /var/lib/apt/lists/* /var/cache/apt/archives/partial/*;", retryCleanupSegment);
        Assert.Contains("[ \"$attempt\" -eq 3 ] && exit 1;", retryCleanupSegment);
        Assert.DoesNotContain("apt-get clean", retryCleanupSegment);

        var postLoopSegment = dockerfile[doneIndex..];
        Assert.Contains("apt-get clean", postLoopSegment);
        Assert.Contains("rm -rf /var/lib/apt/lists/*", postLoopSegment);

        var imageReady = 0;
        var inBuild = 0;
        var buildCount = 0;
        var concurrentCallsDuringBuild = 0;
        var inspectCountAfterBuild = 0;
        using var buildEntered = new ManualResetEventSlim(false);
        using var releaseBuild = new ManualResetEventSlim(false);
        using var secondCallerStarted = new ManualResetEventSlim(false);
        var freshTime = DateTime.UtcNow.ToString("O");

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(spec =>
            {
                var args = spec.ArgumentList ?? Array.Empty<string>();
                if (args.Contains("image") && args.Contains("inspect"))
                {
                    if (Volatile.Read(ref inBuild) == 1)
                    {
                        Interlocked.Increment(ref concurrentCallsDuringBuild);
                    }

                    if (Volatile.Read(ref imageReady) == 1)
                    {
                        Interlocked.Increment(ref inspectCountAfterBuild);
                        return new ProcessExecutionResult(0, freshTime, string.Empty);
                    }

                    return new ProcessExecutionResult(1, string.Empty, "Error response from daemon: No such image");
                }

                if (args.Contains("build"))
                {
                    if (Interlocked.CompareExchange(ref inBuild, 1, 0) != 0)
                    {
                        Interlocked.Increment(ref concurrentCallsDuringBuild);
                    }

                    Interlocked.Increment(ref buildCount);
                    buildEntered.Set();
                    releaseBuild.Wait(TimeSpan.FromSeconds(5));
                    Volatile.Write(ref imageReady, 1);
                    Volatile.Write(ref inBuild, 0);
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false
        };

        Task task1;
        Task task2;
        try
        {
            task1 = RunLongRunning(() =>
                ContainerMountAndDriftBuilder.EnsureImageReady(runnerMock.Object, options, NullLogger.Instance));

            Assert.True(buildEntered.Wait(TimeSpan.FromSeconds(15)));

            task2 = RunLongRunning(() =>
            {
                secondCallerStarted.Set();
                ContainerMountAndDriftBuilder.EnsureImageReady(runnerMock.Object, options, NullLogger.Instance);
            });

            Assert.True(secondCallerStarted.Wait(TimeSpan.FromSeconds(15)));
            var completed = await Task.WhenAny(task2, Task.Delay(100));
            Assert.NotSame(task2, completed);
            Assert.False(task2.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref concurrentCallsDuringBuild));
            Assert.Equal(1, Volatile.Read(ref buildCount));
        }
        finally
        {
            releaseBuild.Set();
        }

        await Task.WhenAll(task1, task2);

        Assert.Equal(1, buildCount);
        Assert.Equal(0, concurrentCallsDuringBuild);
        Assert.True(inspectCountAfterBuild >= 1);
    }

    [Fact]
    public async Task EnsureImageReady_SerializesConcurrentBuildsAcrossAlternateManagedTags_AndTagsFreshImage()
    {
        var primaryReady = 0;
        var alternateTagged = 0;
        var inBuild = 0;
        var buildCount = 0;
        var tagCount = 0;
        var concurrentCallsDuringBuild = 0;
        string[]? capturedTagArgs = null;
        using var buildEntered = new ManualResetEventSlim(false);
        using var releaseBuild = new ManualResetEventSlim(false);
        using var secondCallerStarted = new ManualResetEventSlim(false);
        var freshTime = DateTime.UtcNow.ToString("O");

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(spec =>
            {
                var args = (spec.ArgumentList ?? Array.Empty<string>()).ToArray();
                if (args.Contains("image") && args.Contains("inspect"))
                {
                    if (Volatile.Read(ref inBuild) == 1)
                    {
                        Interlocked.Increment(ref concurrentCallsDuringBuild);
                    }

                    var inspectedImage = args[^1];
                    if (string.Equals(inspectedImage, ContainerExecutorOptions.DefaultAgentBaseImage, StringComparison.Ordinal) &&
                        Volatile.Read(ref primaryReady) == 1)
                    {
                        return new ProcessExecutionResult(0, freshTime, string.Empty);
                    }

                    if (string.Equals(inspectedImage, ContainerExecutorOptions.AlternateAgentBaseImage, StringComparison.Ordinal) &&
                        Volatile.Read(ref alternateTagged) == 1)
                    {
                        return new ProcessExecutionResult(0, freshTime, string.Empty);
                    }

                    return new ProcessExecutionResult(1, string.Empty, "Error response from daemon: No such image");
                }

                if (args.Contains("build"))
                {
                    if (Interlocked.CompareExchange(ref inBuild, 1, 0) != 0)
                    {
                        Interlocked.Increment(ref concurrentCallsDuringBuild);
                    }

                    Interlocked.Increment(ref buildCount);
                    buildEntered.Set();
                    releaseBuild.Wait(TimeSpan.FromSeconds(5));
                    Volatile.Write(ref primaryReady, 1);
                    Volatile.Write(ref inBuild, 0);
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }

                if (args.Contains("tag"))
                {
                    if (Volatile.Read(ref inBuild) == 1)
                    {
                        Interlocked.Increment(ref concurrentCallsDuringBuild);
                    }

                    Interlocked.Increment(ref tagCount);
                    capturedTagArgs = args.ToArray();
                    Volatile.Write(ref alternateTagged, 1);
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var primaryOptions = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false
        };
        var alternateOptions = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.AlternateAgentBaseImage,
            UseWsl = false
        };

        Task task1;
        Task task2;
        try
        {
            task1 = RunLongRunning(() =>
                ContainerMountAndDriftBuilder.EnsureImageReady(runnerMock.Object, primaryOptions, NullLogger.Instance));

            Assert.True(buildEntered.Wait(TimeSpan.FromSeconds(15)));

            task2 = RunLongRunning(() =>
            {
                secondCallerStarted.Set();
                ContainerMountAndDriftBuilder.EnsureImageReady(runnerMock.Object, alternateOptions, NullLogger.Instance);
            });

            Assert.True(secondCallerStarted.Wait(TimeSpan.FromSeconds(15)));
            var completed = await Task.WhenAny(task2, Task.Delay(100));
            Assert.NotSame(task2, completed);
            Assert.False(task2.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref concurrentCallsDuringBuild));
            Assert.Equal(1, Volatile.Read(ref buildCount));
        }
        finally
        {
            releaseBuild.Set();
        }

        await Task.WhenAll(task1, task2);

        Assert.Equal(1, buildCount);
        Assert.Equal(1, tagCount);
        Assert.Equal(0, concurrentCallsDuringBuild);
        Assert.NotNull(capturedTagArgs);
        Assert.Equal(
            ["tag", ContainerExecutorOptions.DefaultAgentBaseImage, ContainerExecutorOptions.AlternateAgentBaseImage],
            capturedTagArgs);
    }

    [Fact]
    public async Task EnsureImageReady_HostLockKeyIgnoresWslDistribution_AndDistinctWslDistrosRunConcurrently()
    {
        var hostOptionsNullDistro = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false,
            WslDistribution = null
        };
        var hostOptionsWithDistro = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false,
            WslDistribution = "Ubuntu-24.04"
        };
        Assert.Equal(
            ContainerMountAndDriftBuilder.BuildImageEnsureLockKey(hostOptionsNullDistro),
            ContainerMountAndDriftBuilder.BuildImageEnsureLockKey(hostOptionsWithDistro));

        var wslDistroA = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = true,
            WslDistribution = "ncf-concurrency-test-distro-a"
        };
        var wslDistroB = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = true,
            WslDistribution = "ncf-concurrency-test-distro-b"
        };
        Assert.NotEqual(
            ContainerMountAndDriftBuilder.BuildImageEnsureLockKey(wslDistroA),
            ContainerMountAndDriftBuilder.BuildImageEnsureLockKey(wslDistroB));

        // 1. Host mode ignores WslDistribution and serializes both callers on the same lock.
        var hostImageReady = 0;
        var hostInBuild = 0;
        var hostBuildCount = 0;
        var hostConcurrentCalls = 0;
        using var hostBuildEntered = new ManualResetEventSlim(false);
        using var hostReleaseBuild = new ManualResetEventSlim(false);
        using var hostSecondCallerStarted = new ManualResetEventSlim(false);
        var freshTime = DateTime.UtcNow.ToString("O");

        var hostRunnerMock = new Mock<IProcessRunner>();
        hostRunnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(spec =>
            {
                var args = spec.ArgumentList ?? Array.Empty<string>();
                if (args.Contains("image") && args.Contains("inspect"))
                {
                    if (Volatile.Read(ref hostInBuild) == 1)
                    {
                        Interlocked.Increment(ref hostConcurrentCalls);
                    }

                    return Volatile.Read(ref hostImageReady) == 1
                        ? new ProcessExecutionResult(0, freshTime, string.Empty)
                        : new ProcessExecutionResult(1, string.Empty, "Error response from daemon: No such image");
                }

                if (args.Contains("build"))
                {
                    if (Interlocked.CompareExchange(ref hostInBuild, 1, 0) != 0)
                    {
                        Interlocked.Increment(ref hostConcurrentCalls);
                    }

                    Interlocked.Increment(ref hostBuildCount);
                    hostBuildEntered.Set();
                    hostReleaseBuild.Wait(TimeSpan.FromSeconds(5));
                    Volatile.Write(ref hostImageReady, 1);
                    Volatile.Write(ref hostInBuild, 0);
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        Task hostTask1;
        Task hostTask2;
        try
        {
            hostTask1 = RunLongRunning(() =>
                ContainerMountAndDriftBuilder.EnsureImageReady(hostRunnerMock.Object, hostOptionsNullDistro, NullLogger.Instance));

            Assert.True(hostBuildEntered.Wait(TimeSpan.FromSeconds(15)));

            hostTask2 = RunLongRunning(() =>
            {
                hostSecondCallerStarted.Set();
                ContainerMountAndDriftBuilder.EnsureImageReady(hostRunnerMock.Object, hostOptionsWithDistro, NullLogger.Instance);
            });

            Assert.True(hostSecondCallerStarted.Wait(TimeSpan.FromSeconds(15)));
            var hostCompleted = await Task.WhenAny(hostTask2, Task.Delay(100));
            Assert.NotSame(hostTask2, hostCompleted);
            Assert.False(hostTask2.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref hostConcurrentCalls));
        }
        finally
        {
            hostReleaseBuild.Set();
        }

        await Task.WhenAll(hostTask1, hostTask2);
        Assert.Equal(1, hostBuildCount);
        Assert.Equal(0, hostConcurrentCalls);

        // 2. Distinct WSL distributions run concurrently without blocking each other.
        var wslBuildCount = 0;
        var bothBuildsOverlapped = false;
        using var bothEnteredBuild = new CountdownEvent(2);
        using var releaseWslBuilds = new ManualResetEventSlim(false);

        var wslRunnerMock = new Mock<IProcessRunner>();
        wslRunnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(spec =>
            {
                var args = spec.ArgumentList ?? Array.Empty<string>();
                if (args.Contains("image") && args.Contains("inspect"))
                {
                    return new ProcessExecutionResult(1, string.Empty, "Error response from daemon: No such image");
                }

                if (args.Contains("build"))
                {
                    Interlocked.Increment(ref wslBuildCount);
                    bothEnteredBuild.Signal();
                    if (bothEnteredBuild.Wait(TimeSpan.FromSeconds(15)))
                    {
                        Volatile.Write(ref bothBuildsOverlapped, true);
                    }

                    releaseWslBuilds.Wait(TimeSpan.FromSeconds(15));
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        Task wslTask1;
        Task wslTask2;
        try
        {
            wslTask1 = RunLongRunning(() =>
                ContainerMountAndDriftBuilder.EnsureImageReady(wslRunnerMock.Object, wslDistroA, NullLogger.Instance));
            wslTask2 = RunLongRunning(() =>
                ContainerMountAndDriftBuilder.EnsureImageReady(wslRunnerMock.Object, wslDistroB, NullLogger.Instance));

            Assert.True(bothEnteredBuild.Wait(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            releaseWslBuilds.Set();
        }

        await Task.WhenAll(wslTask1, wslTask2);
        Assert.Equal(2, wslBuildCount);
        Assert.True(bothBuildsOverlapped);
    }

    [Fact]
    public void EnsureImageReady_TrimsWhitespacePaddedManagedImageName_BeforeInspectAndTag()
    {
        var capturedCommands = new List<IReadOnlyList<string>>();
        var freshTime = DateTime.UtcNow.ToString("O");

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(spec =>
            {
                var args = (spec.ArgumentList ?? Array.Empty<string>()).ToArray();
                capturedCommands.Add(args);

                if (args.Contains("image") && args.Contains("inspect"))
                {
                    var inspectedImage = args[^1];
                    if (string.Equals(inspectedImage, ContainerExecutorOptions.DefaultAgentBaseImage, StringComparison.Ordinal))
                    {
                        return new ProcessExecutionResult(0, freshTime, string.Empty);
                    }

                    return new ProcessExecutionResult(1, string.Empty, "Error response from daemon: No such image");
                }

                if (args.Contains("tag"))
                {
                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var options = new ContainerExecutorOptions
        {
            ContainerImage = $"  {ContainerExecutorOptions.AlternateAgentBaseImage}  ",
            UseWsl = false
        };

        ContainerMountAndDriftBuilder.EnsureImageReady(runnerMock.Object, options, NullLogger.Instance);

        Assert.Equal(3, capturedCommands.Count);
        Assert.All(capturedCommands, cmd => Assert.All(cmd, arg => Assert.Equal(arg.Trim(), arg)));

        Assert.Equal(
            ["image", "inspect", "-f", "{{.Created}}", ContainerExecutorOptions.AlternateAgentBaseImage],
            capturedCommands[0]);
        Assert.Equal(
            ["image", "inspect", "-f", "{{.Created}}", ContainerExecutorOptions.DefaultAgentBaseImage],
            capturedCommands[1]);
        Assert.Equal(
            ["tag", ContainerExecutorOptions.DefaultAgentBaseImage, ContainerExecutorOptions.AlternateAgentBaseImage],
            capturedCommands[2]);
    }

    [Fact]
    public async Task EnsureImageReady_IsolatesNonHostMockRunnerLocksFromSystemProcessRunner_AndSharesLocksAcrossSystemRunners()
    {
        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false
        };

        var systemRunner1 = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var systemRunner2 = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        var wrappedSystemRunner = new TelemetryProcessRunner(
            systemRunner2,
            telemetryMock.Object,
            NightCodeForge.Core.Security.SecretRedactor.CreatePatternOnly(),
            NullLogger<TelemetryProcessRunner>.Instance);

        var systemLock1 = ContainerMountAndDriftBuilder.GetImageEnsureLock(systemRunner1, options);
        var systemLock2 = ContainerMountAndDriftBuilder.GetImageEnsureLock(systemRunner2, options);
        var wrappedSystemLock = ContainerMountAndDriftBuilder.GetImageEnsureLock(wrappedSystemRunner, options);
        Assert.Same(systemLock1, systemLock2);
        Assert.Same(systemLock1, wrappedSystemLock);

        var mockRunner1 = new Mock<IProcessRunner>();
        var mockRunner2 = new Mock<IProcessRunner>();
        var wrappedMockRunner1 = new TelemetryProcessRunner(
            mockRunner1.Object,
            telemetryMock.Object,
            NightCodeForge.Core.Security.SecretRedactor.CreatePatternOnly(),
            NullLogger<TelemetryProcessRunner>.Instance);

        var mockLock1 = ContainerMountAndDriftBuilder.GetImageEnsureLock(mockRunner1.Object, options);
        var mockLock2 = ContainerMountAndDriftBuilder.GetImageEnsureLock(mockRunner2.Object, options);
        var wrappedMockLock1 = ContainerMountAndDriftBuilder.GetImageEnsureLock(wrappedMockRunner1, options);

        Assert.NotSame(systemLock1, mockLock1);
        Assert.NotSame(mockLock1, mockLock2);
        Assert.Same(mockLock1, wrappedMockLock1);

        var buildCount = 0;
        var bothBuildsOverlapped = false;
        using var bothEnteredBuild = new CountdownEvent(2);
        using var releaseBuilds = new ManualResetEventSlim(false);

        void ConfigureBuildMock(Mock<IProcessRunner> mock)
        {
            mock.Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
                .Returns<ProcessStartSpec>(spec =>
                {
                    var args = spec.ArgumentList ?? Array.Empty<string>();
                    if (args.Contains("image") && args.Contains("inspect"))
                    {
                        return new ProcessExecutionResult(1, string.Empty, "Error response from daemon: No such image");
                    }

                    if (args.Contains("build"))
                    {
                        Interlocked.Increment(ref buildCount);
                        bothEnteredBuild.Signal();
                        if (bothEnteredBuild.Wait(TimeSpan.FromSeconds(15)))
                        {
                            Volatile.Write(ref bothBuildsOverlapped, true);
                        }

                        releaseBuilds.Wait(TimeSpan.FromSeconds(15));
                        return new ProcessExecutionResult(0, string.Empty, string.Empty);
                    }

                    return new ProcessExecutionResult(0, string.Empty, string.Empty);
                });
        }

        ConfigureBuildMock(mockRunner1);
        ConfigureBuildMock(mockRunner2);

        Task task1;
        Task task2;
        try
        {
            task1 = RunLongRunning(() =>
                ContainerMountAndDriftBuilder.EnsureImageReady(mockRunner1.Object, options, NullLogger.Instance));
            task2 = RunLongRunning(() =>
                ContainerMountAndDriftBuilder.EnsureImageReady(mockRunner2.Object, options, NullLogger.Instance));

            Assert.True(bothEnteredBuild.Wait(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            releaseBuilds.Set();
        }

        await Task.WhenAll(task1, task2);
        Assert.Equal(2, buildCount);
        Assert.True(bothBuildsOverlapped);
    }

    [Fact]
    public void BuildLocalAgentBaseImage_WhenTimedOutWithPartialOutput_IncludesBothStderrAndStdoutInException()
    {
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns(new ProcessExecutionResult(
                124,
                "Step 2/5 : RUN apt-get install...",
                "Process timed out after 600s.\n#5 downloading foo.deb"));

        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false
        };

        var ex = Assert.Throws<ContainerImageBuildException>(() =>
            ContainerMountAndDriftBuilder.BuildLocalAgentBaseImage(
                runnerMock.Object,
                ContainerExecutorOptions.DefaultAgentBaseImage,
                options,
                NullLogger.Instance));

        Assert.Equal(124, ex.ExitCode);
        Assert.Contains("Process timed out after 600s.", ex.DiagnosticOutput);
        Assert.Contains("#5 downloading foo.deb", ex.DiagnosticOutput);
        Assert.Contains("Step 2/5 : RUN apt-get install...", ex.DiagnosticOutput);
        Assert.Contains("Process timed out after 600s.", ex.Message);
        Assert.Contains("Step 2/5 : RUN apt-get install...", ex.Message);
    }

    [Fact]
    public void BuildLocalAgentBaseImage_WhenRegistryPullFails_FallsBackAcrossBaseOsImageCandidates()
    {
        var capturedBuildArgs = new List<string[]>();
        var logger = new CapturingLogger<NightCodeForgeContainerExecutor>();

        var runnerMock = new Mock<IProcessRunner>();
        runnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(spec =>
            {
                var args = (spec.ArgumentList ?? Array.Empty<string>()).ToArray();
                capturedBuildArgs.Add(args);

                return capturedBuildArgs.Count switch
                {
                    1 => new ProcessExecutionResult(
                        1,
                        string.Empty,
                        "#3 [internal] load metadata for mcr.microsoft.com/mirror/docker/library/ubuntu:24.04\n#3 ERROR: failed to resolve source metadata"),
                    2 => new ProcessExecutionResult(
                        1,
                        string.Empty,
                        "#3 ERROR: failed to authorize: failed to fetch oauth token: unexpected status from POST request to https://auth.docker.io/token: 429 Too Many Requests: too many failed login attempts for username or IP address"),
                    _ => new ProcessExecutionResult(0, string.Empty, string.Empty)
                };
            });

        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false
        };

        ContainerMountAndDriftBuilder.BuildLocalAgentBaseImage(
            runnerMock.Object,
            ContainerExecutorOptions.DefaultAgentBaseImage,
            options,
            logger);

        Assert.Equal(3, capturedBuildArgs.Count);
        Assert.DoesNotContain("--build-arg", capturedBuildArgs[0]);
        Assert.Contains("--build-arg", capturedBuildArgs[1]);
        Assert.Contains($"{ContainerExecutorOptions.BaseImageBuildArgName}={ContainerExecutorOptions.FallbackEcrBaseOsImage}", capturedBuildArgs[1]);
        Assert.Contains("--build-arg", capturedBuildArgs[2]);
        Assert.Contains($"{ContainerExecutorOptions.BaseImageBuildArgName}={ContainerExecutorOptions.FallbackDockerHubBaseOsImage}", capturedBuildArgs[2]);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains(ContainerExecutorOptions.DefaultBaseOsImage, StringComparison.Ordinal) &&
            e.Message.Contains(ContainerExecutorOptions.FallbackEcrBaseOsImage, StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains(ContainerExecutorOptions.FallbackEcrBaseOsImage, StringComparison.Ordinal) &&
            e.Message.Contains(ContainerExecutorOptions.FallbackDockerHubBaseOsImage, StringComparison.Ordinal));
    }

    [Fact]
    public void BuildLocalAgentBaseImage_WhenNonRegistryBuildErrorOccurs_DoesNotRetryFallbackBaseImages()
    {
        var buildCalls = 0;
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock
            .Setup(r => r.Run(It.IsAny<ProcessStartSpec>()))
            .Returns<ProcessStartSpec>(_ =>
            {
                buildCalls++;
                return new ProcessExecutionResult(
                    100,
                    string.Empty,
                    "apt-get failed: Temporary failure resolving 'archive.ubuntu.com'");
            });

        var options = new ContainerExecutorOptions
        {
            ContainerImage = ContainerExecutorOptions.DefaultAgentBaseImage,
            UseWsl = false
        };

        var ex = Assert.Throws<ContainerImageBuildException>(() =>
            ContainerMountAndDriftBuilder.BuildLocalAgentBaseImage(
                runnerMock.Object,
                ContainerExecutorOptions.DefaultAgentBaseImage,
                options,
                NullLogger.Instance));

        Assert.Equal(100, ex.ExitCode);
        Assert.Equal(1, buildCalls);
    }

    private static Task RunLongRunning(Action action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
