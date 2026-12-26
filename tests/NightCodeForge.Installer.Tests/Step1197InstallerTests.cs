namespace NightCodeForge.Installer.Tests;

using System.Net;
using Moq;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;
using NightCodeForge.Installer.ViewModels;
using NightCodeForge.Installer.ViewModels.Wizard;

public sealed class Step1197InstallerTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task CompanionNuGetProvisioner_BootstrapsHomeDotNetAndPreservesSpacedNuGetConfigArg()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var bundleDir = _workspace.CreateSubdirectory("bundle with spaces");
        await File.WriteAllTextAsync(Path.Combine(bundleDir, "NightCodeForge.Cli.1.0.0.nupkg"), "nupkg");

        var runner = new Mock<IProcessRunner>();
        var capturedWslRequests = new List<ProcessRunRequest>();

        var hostInstalled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wslInstalled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                if (req.FileName == InstallerConstants.WslExecutable)
                {
                    capturedWslRequests.Add(req);
                    if (req.Arguments.Count >= 4 && req.Arguments[3] == "wslpath")
                    {
                        return new ProcessExecutionResult(0, $"/mnt/c/temp/ncf config with spaces/{Guid.NewGuid():N}.config\n", string.Empty);
                    }
                }

                if (string.Join(' ', req.Arguments).Contains("tool list -g", StringComparison.Ordinal))
                {
                    var set = req.FileName == InstallerConstants.WslExecutable ? wslInstalled : hostInstalled;
                    var lines = string.Join('\n', set.Select(id => $"{id.ToLowerInvariant()} 1.0.0 tool"));
                    return new ProcessExecutionResult(0, $"Package Id   Version   Commands\n---\n{lines}\n", string.Empty);
                }

                var gIdx = req.Arguments.ToList().IndexOf("-g");
                if (gIdx >= 0 && gIdx + 1 < req.Arguments.Count)
                {
                    var set = req.FileName == InstallerConstants.WslExecutable ? wslInstalled : hostInstalled;
                    set.Add(req.Arguments[gIdx + 1]);
                }

                return new ProcessExecutionResult(0, "Package Id   Version   Commands\n---\n", string.Empty);
            });

        var sut = new CompanionNuGetProvisioner(platform.Object, runner.Object);
        var outcomes = await sut.ProvisionAllAsync(new InstallSourceOptions(InstallSourceMode.AirGappedBundle, bundleDir), "Ubuntu");

        Assert.Equal(9, outcomes.Count);
        var installRequest = Assert.Single(capturedWslRequests, r =>
            r.Arguments.Contains("install") && r.Arguments.Contains(CompanionToolCatalog.PackageNcf));

        Assert.Equal("-d", installRequest.Arguments[0]);
        Assert.Equal("Ubuntu", installRequest.Arguments[1]);
        Assert.Equal("--exec", installRequest.Arguments[2]);
        Assert.Equal(InstallerConstants.BashExecutable, installRequest.Arguments[3]);
        Assert.Equal("-lc", installRequest.Arguments[4]);
        Assert.Contains("/etc/profile.d/dotnet.sh", installRequest.Arguments[5], StringComparison.Ordinal);
        Assert.Contains("$HOME/.dotnet:$HOME/.dotnet/tools", installRequest.Arguments[5], StringComparison.Ordinal);
        Assert.Contains("exec dotnet \"$@\"", installRequest.Arguments[5], StringComparison.Ordinal);
        Assert.Equal(InstallerConstants.DotNetExecutable, installRequest.Arguments[6]);

        var configFlagIndex = installRequest.Arguments.ToList().IndexOf("--configfile");
        Assert.True(configFlagIndex >= 0);
        Assert.Contains("ncf config with spaces", installRequest.Arguments[configFlagIndex + 1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bash: dotnet: not found")]
    [InlineData("bash: line 1: dotnet: command not found")]
    public async Task CompanionNuGetProvisioner_UninstallAllAsync_RecognizesShellDotNetNotFoundDiagnostics(string stderr)
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
                req.FileName == InstallerConstants.WslExecutable
                    ? new ProcessExecutionResult(127, string.Empty, stderr)
                    : new ProcessExecutionResult(0, "ok", string.Empty));

        var sut = new CompanionNuGetProvisioner(platform.Object, runner.Object);
        var outcomes = await sut.UninstallAllAsync("Ubuntu");

        var wslOutcomes = outcomes.Where(o => o.TargetEnvironment == "WSL2:Ubuntu").ToList();
        Assert.Equal(4, wslOutcomes.Count);
        Assert.All(wslOutcomes, o => Assert.Equal(ProvisioningStatus.Skipped, o.Status));
    }

    [Fact]
    public async Task SetupWizard_DistroChangeClearsLatestProbe_AndInFlightScanDoesNotOverwriteNewDistroProbe()
    {
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(false, @"C:\NCF", null, false, false, false, false, null),
            new InstalledComponentInfo(false, @"C:\OR", null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var ubuntuProbeTcs = new TaskCompletionSource<EnvironmentProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync("Ubuntu", It.IsAny<CancellationToken>()))
            .Returns(ubuntuProbeTcs.Task);
        envProvisioner.Setup(e => e.ProvisionAsync(
                It.Is<ProvisioningOptions>(o => o.WslDistroName == "Debian"),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProvisioningReport(
                ProvisioningStatus.Completed,
                [new ProvisioningStepResult(ProvisioningStepNames.Wsl2, ProvisioningStatus.Completed, "ok")],
                InstallerTestFactory.CreateHealthyWindowsProbe("Debian")));

        var nuGet = new Mock<ICompanionNuGetProvisioner>();
        nuGet.Setup(n => n.ProbeToolsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        using var container = InstallerTestFactory.CreateContainer(
            environmentProvisioner: envProvisioner.Object,
            nuGetProvisioner: nuGet.Object,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery));

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var state = new SetupWizardState(plan, HostPlatformType.Windows, CancellationToken.None);
        var dispatcher = new ImmediateUiDispatcher();
        var uiHost = Mock.Of<IInstallerUiHost>();
        var step1 = new WizardStep1WelcomeViewModel(state, container.EnvironmentProvisioner, container.InstallationDetector, container.NuGetProvisioner, container.HostAppControl, uiHost, dispatcher);
        var step2 = new WizardStep2ProvisioningViewModel(state, container.EnvironmentProvisioner, uiHost, dispatcher);
        var step3 = new WizardStep3SoftwareViewModel(state, container.ReleaseManager, container.NuGetProvisioner, container.EnvironmentProvisioner, container.Platform, dispatcher);
        var step4 = new WizardStep4AiFleetViewModel(state, container.OllamaRouterSetupHandoff, container.OllamaRouterRecommendationSync, container.OpenAiProviderConfiguration, container.SecretStore, dispatcher);
        var step5 = new WizardStep5ReadyViewModel(state, container.OsIntegration, container.HostAppControl, uiHost, dispatcher, () => { });
        var wizard = new SetupWizardViewModel(state, step1, step2, step3, step4, step5, dispatcher);

        // Start Ubuntu probe while in-flight, then switch distro to Debian.
        var inFlightRescan = step1.RescanEnvironmentAsync();
        Assert.True(step1.IsProbing);

        step1.WslDistroName = "Debian";
        Assert.Null(state.LatestProbe);
        Assert.False(step1.IsProbing);

        // Completing the stale Ubuntu probe must NOT populate LatestProbe with Ubuntu.
        ubuntuProbeTcs.SetResult(InstallerTestFactory.CreateHealthyWindowsProbe("Ubuntu"));
        await inFlightRescan;

        Assert.Null(state.LatestProbe);
        Assert.Equal("Debian", state.WslDistroName);

        // Advancing to Step 2 must provision Debian (not short-circuit on stale Ubuntu probe).
        await wizard.GoToAsync(1);
        envProvisioner.Verify(e => e.ProvisionAsync(
            It.Is<ProvisioningOptions>(o => o.WslDistroName == "Debian"),
            It.IsAny<IProgress<InstallerProgressEvent>?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("Debian", state.LatestProbe?.ResolvedWslDistroName);

        // Changing WslDistroName back on Step 1 clears LatestProbe again.
        await wizard.GoToAsync(0);
        step1.WslDistroName = "Ubuntu-24.04";
        Assert.Null(state.LatestProbe);
    }

    [Fact]
    public async Task SetupWizard_ReRunWhileWebRunningAndBackToSwitchProvider_RestartsWebServerAcrossLaunchFinishAndHub()
    {
        var installDir = _workspace.CreateSubdirectory("ncf-rerun");
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "1.1.0", "https://example.com/ncf.zip", null, 100, false);
        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(
                ncfAsset,
                installDir,
                DesktopShortcutPreference.PreserveExisting,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>(),
                InstallerConstants.DefaultWslDistro,
                false))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "1.1.0", installDir, true, WasPreviouslyRunning: true, RestartedAfterSwap: false, SelfCopiedInstaller: true));

        var webRunning = false;
        var lifecycleEvents = new List<string>();
        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(() => webRunning);
        hostControl.Setup(h => h.GetConfiguredWebUrl(installDir)).Returns("http://localhost:5270");
        hostControl.Setup(h => h.StopWebServerAsync(installDir, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                lifecycleEvents.Add("stop");
                webRunning = false;
            })
            .ReturnsAsync(true);
        hostControl.Setup(h => h.StartWebServerAsync(installDir, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                lifecycleEvents.Add("start");
                webRunning = true;
            })
            .ReturnsAsync(true);
        hostControl.Setup(h => h.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.Ready, "http://localhost:5270", null));
        hostControl.Setup(h => h.OpenWebUiInBrowserAsync("http://localhost:5270", It.IsAny<CancellationToken>()))
            .Callback(() => lifecycleEvents.Add("open-browser"))
            .ReturnsAsync(true);

        var openAiService = new Mock<IOpenAiProviderConfigurationService>();
        openAiService.Setup(o => o.SaveConfigurationAsync(It.IsAny<OpenAiProviderSaveRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OpenAiProviderConfigurationSummary(
                "OpenAI",
                "https://api.openai.com/v1",
                "gpt-4.1",
                null,
                null,
                131072,
                false,
                Path.Combine(installDir, "config", "config.json")));

        var uiHost = new Mock<IInstallerUiHost>();
        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            releaseManager: releaseManager.Object,
            hostAppControl: hostControl.Object,
            openAiProvider: openAiService.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard", "--install-dir", installDir]);
        var mainVm = new MainWindowViewModel(container, plan, uiHost.Object, new ImmediateUiDispatcher());
        mainVm.Wizard.Step1.InstallOllamaRouter = false;
        mainVm.Wizard.Step1.InstallCompanionTools = false;

        // 1. Step 3 deploys with restartIfPreviouslyRunning: false (server was running -> now stopped).
        await mainVm.Wizard.Step3.RunInstallationAsync();
        Assert.False(webRunning);

        // 2. Step 4 saves OpenAI config, then navigates to Step 5 and launches Web UI -> starts server before opening browser.
        await mainVm.Wizard.GoToAsync(3);
        mainVm.Wizard.Step4.IsOpenAiCompatibleMode = true;
        mainVm.Wizard.Step4.OpenAiDefaultModelId = "gpt-4.1";
        await mainVm.Wizard.GoToAsync(4);
        await mainVm.Wizard.Step5.LaunchNightCodeForgeWebCommand.ExecuteAsync(null);
        Assert.Equal(["start", "open-browser"], lifecycleEvents);
        Assert.True(webRunning);

        // 3. Navigate Back to Step 4, switch back to OllamaRouter mode without editing URL, advance to Step 5 and Launch -> stops and restarts server!
        lifecycleEvents.Clear();
        await mainVm.Wizard.GoToAsync(3);
        mainVm.Wizard.Step4.IsOllamaRouterMode = true;
        await mainVm.Wizard.GoToAsync(4);
        await mainVm.Wizard.Step5.LaunchNightCodeForgeWebCommand.ExecuteAsync(null);
        Assert.Equal(["stop", "start", "open-browser"], lifecycleEvents);
        Assert.Equal(InstallerConstants.OllamaRouterProviderTypeName, InstalledAppConfigReader.ReadLlmProviderConfig(installDir).ProviderType);

        // 4. Finish after switching provider again without clicking Launch -> restarts server before exiting.
        lifecycleEvents.Clear();
        await mainVm.Wizard.GoToAsync(3);
        mainVm.Wizard.Step4.IsOpenAiCompatibleMode = true;
        await mainVm.Wizard.GoToAsync(4);
        await mainVm.Wizard.Step5.FinishCommand.ExecuteAsync(null);
        Assert.Equal(["stop", "start"], lifecycleEvents);
        uiHost.Verify(u => u.RequestExit(InstallerConstants.ExitCodeSuccess), Times.Once);

        // 5. Re-running Step 3 and switching to Maintenance Hub without Launch -> starts stopped server before switching.
        webRunning = false;
        lifecycleEvents.Clear();
        await mainVm.Wizard.Step3.RunInstallationAsync();
        await mainVm.Wizard.GoToAsync(4);
        await mainVm.Wizard.Step5.OpenMaintenanceHubCommand.ExecuteAsync(null);
        Assert.Equal(["start"], lifecycleEvents);
        Assert.Equal(InstallerUiMode.MaintenanceHub, mainVm.CurrentMode);

        // 6. Step 3 stops running server, user returns to Step 1 to change distro (resetting downstream steps) and re-runs Step 3 when server is already stopped -> Finish still restarts server.
        await mainVm.Wizard.GoToAsync(0);
        lifecycleEvents.Clear();
        await mainVm.Wizard.Step3.RunInstallationAsync();
        webRunning = false;

        mainVm.Wizard.Step1.WslDistroName = "Debian";
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(
                ncfAsset,
                installDir,
                DesktopShortcutPreference.PreserveExisting,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>(),
                "Debian",
                false))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "1.1.0", installDir, true, WasPreviouslyRunning: false, RestartedAfterSwap: false, SelfCopiedInstaller: true));

        await mainVm.Wizard.Step3.RunInstallationAsync();
        await mainVm.Wizard.GoToAsync(4);
        await mainVm.Wizard.Step5.FinishCommand.ExecuteAsync(null);
        Assert.Equal(["start"], lifecycleEvents);
    }

    [Fact]
    public async Task EnvironmentProvisioner_ConflictingDockerDesktopShim_FailsFastWithoutPollingOrInstallingDockerIo()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        var verifyCalls = 0;

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable)
                {
                    return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                }

                if (req.FileName == InstallerConstants.GitExecutable)
                {
                    return new ProcessExecutionResult(0, "git version 2.47.0", string.Empty);
                }

                if (req.FileName == InstallerConstants.WslExecutable)
                {
                    if (joined == "--status") return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                    if (joined == "-l -q") return new ProcessExecutionResult(0, "Ubuntu\r\n", string.Empty);
                    if (joined.Contains("DOTNET=", StringComparison.Ordinal)) return new ProcessExecutionResult(0, "DOTNET=1\nDOCKER=0\nRG=1\n", string.Empty);
                    if (joined.Contains("wslpath", StringComparison.Ordinal)) return new ProcessExecutionResult(0, "/mnt/c/temp/provision.sh\n", string.Empty);
                    if (joined.Contains("bash /mnt/c/temp/provision.sh", StringComparison.Ordinal)) return new ProcessExecutionResult(0, InstallerConstants.WslRestartRequiredMarker, string.Empty);
                    if (joined == "--terminate Ubuntu") return new ProcessExecutionResult(0, string.Empty, string.Empty);
                    if (joined.Contains("DOCKER_READY=1", StringComparison.Ordinal))
                    {
                        verifyCalls++;
                        return new ProcessExecutionResult(1, "DOCKER_READY=0\nDOCKER_MODE=docker-desktop\nSYSTEMD=active\n", "docker-desktop shim stopped");
                    }
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var sut = new EnvironmentProvisioner(
            platform.Object,
            runner.Object,
            TimeProvider.System,
            dockerReadyTimeout: TimeSpan.FromSeconds(30),
            dockerPollInterval: TimeSpan.FromSeconds(5));

        var report = await sut.ProvisionAsync(new ProvisioningOptions("Ubuntu", true, true, true, SkipDocker: false));

        Assert.Equal(ProvisioningStatus.Failed, report.OverallStatus);
        Assert.Equal(1, verifyCalls); // Failed fast on first poll without waiting 30s!
        var dockerStep = report.Steps.Single(s => s.StepName == ProvisioningStepNames.DockerEngine);
        Assert.Equal(ProvisioningStatus.Failed, dockerStep.Status);
        Assert.Contains("native Docker Engine", dockerStep.Message, StringComparison.OrdinalIgnoreCase);

        var script = EnvironmentProvisioner.BuildLinuxToolchainScript(isWsl: true, skipDocker: false);
        Assert.Contains("/mnt/wsl/docker-desktop*", script, StringComparison.Ordinal);
        Assert.Contains("Conflicting Docker Desktop WSL2 shim detected", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnvironmentProvisioner_And_ForgeDoctorService_EnforceGitMinimum238AndSurfaceVersion()
    {
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, InstallerConstants.RuntimeWinX64, _workspace.RootPath);
        var runner = new Mock<IProcessRunner>();
        var gitVersionOutput = "git version 2.34.1";

        runner.Setup(r => r.RunAsync(It.IsAny<ProcessRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessRunRequest req, CancellationToken _) =>
            {
                var joined = string.Join(' ', req.Arguments);
                if (req.FileName == InstallerConstants.DotNetExecutable) return new ProcessExecutionResult(0, "10.0.100", string.Empty);
                if (req.FileName == InstallerConstants.GitExecutable) return new ProcessExecutionResult(0, gitVersionOutput, string.Empty);
                if (req.FileName == InstallerConstants.WslExecutable)
                {
                    if (joined == "--status") return new ProcessExecutionResult(0, "Default Version: 2", string.Empty);
                    if (joined == "-l -q") return new ProcessExecutionResult(0, "Ubuntu\r\n", string.Empty);
                    if (joined.Contains("DOTNET=", StringComparison.Ordinal)) return new ProcessExecutionResult(0, "DOTNET=1\nDOCKER=1\nRG=1\n", string.Empty);
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var provisioner = new EnvironmentProvisioner(platform.Object, runner.Object);

        // 1. Git 2.34.1 (< 2.38.0) -> HostGitInstalled = false, HostGitVersion = "2.34.1", and ProvisionAsync fails with version diagnostic.
        var oldProbe = await provisioner.ProbeAsync("Ubuntu");
        Assert.False(oldProbe.HostGitInstalled);
        Assert.Equal("2.34.1", oldProbe.HostGitVersion);
        Assert.Contains(oldProbe.DiagnosticNotes, n => n.Contains("2.34.1", StringComparison.Ordinal) && n.Contains("2.38.0", StringComparison.Ordinal));

        var failedProvision = await provisioner.ProvisionAsync(new ProvisioningOptions("Ubuntu", false, true, false, SkipDocker: true, ProvisionHostGit: true));
        var gitStep = failedProvision.Steps.Single(s => s.StepName == ProvisioningStepNames.Git);
        Assert.Equal(ProvisioningStatus.Failed, gitStep.Status);
        Assert.Contains("2.34.1", gitStep.Message, StringComparison.Ordinal);
        Assert.Contains("2.38.0", gitStep.Message, StringComparison.Ordinal);

        // 2. ForgeDoctorService surfaces old Git version failure and Windows-only native WSL2 Docker remediation.
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var envMock = new Mock<IEnvironmentProvisioner>();
        envMock.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentProbeResult(
                HostPlatformType.Windows,
                "win-x64",
                WslInstalled: true,
                WslDistroInstalled: true,
                ResolvedWslDistroName: "Ubuntu",
                HostDotNet10Installed: true,
                HostGitInstalled: false,
                HostDockerAvailable: false,
                HostRipgrepInstalled: false,
                WslDotNet10Installed: true,
                WslDockerInstalled: false,
                WslRipgrepInstalled: true,
                DiagnosticNotes: [],
                HostGitVersion: "2.34.1"));

        var nuGetMock = new Mock<ICompanionNuGetProvisioner>();
        nuGetMock.Setup(n => n.ProbeToolsAsync("Ubuntu", It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var doctor = new ForgeDoctorService(
            httpClient,
            platform.Object,
            envMock.Object,
            nuGetMock.Object,
            Mock.Of<IInstallationDetector>(),
            Mock.Of<IProcessControlService>(),
            Mock.Of<IInstallerSecretStore>());

        var report = await doctor.RunDiagnosticsAsync(_workspace.CreateSubdirectory("doctor-ncf"), "Ubuntu", null);
        var hostCheck = report.Checks.Single(c => c.Name == InstallerConstants.DoctorCheckHostToolchain);
        Assert.Equal(DoctorCheckStatus.Fail, hostCheck.Status);
        Assert.Contains("2.34.1", hostCheck.Summary, StringComparison.Ordinal);
        Assert.Contains("2.38.0", hostCheck.Detail, StringComparison.Ordinal);

        var dockerCheck = report.Checks.Single(c => c.Name == InstallerConstants.DoctorCheckDocker);
        Assert.Equal(DoctorCheckStatus.Fail, dockerCheck.Status);
        Assert.Contains("native Docker Engine", dockerCheck.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("disable Docker Desktop WSL2 integration", dockerCheck.Detail, StringComparison.OrdinalIgnoreCase);
    }
}
