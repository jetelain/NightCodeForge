namespace NightCodeForge.Installer.Tests;

using Moq;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Exceptions;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;
using NightCodeForge.Installer.ViewModels;
using NightCodeForge.Installer.ViewModels.Wizard;

public sealed class SetupWizardViewModelTests
{
    private static InstallationDiscoveryResult CreateFreshDiscovery() =>
        new(
            new InstalledComponentInfo(false, @"C:\NCF", null, false, false, false, false, null),
            new InstalledComponentInfo(false, @"C:\OR", null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

    [Fact]
    public async Task Wizard_Step1ToStep5Navigation_SourceSwitchingAndRebootHandling()
    {
        using var workspace = new TempTestWorkspace();
        var bundleDir = workspace.CreateSubdirectory("bundle");
        await File.WriteAllTextAsync(Path.Combine(bundleDir, "NightCodeForge-Web-win-x64.zip"), "zip");
        await File.WriteAllTextAsync(Path.Combine(bundleDir, "NightCodeForge.Cli.1.0.0.nupkg"), "nupkg");

        var discovery = CreateFreshDiscovery();
        var platform = TestArchiveHelper.CreateMockPlatform(HostPlatformType.Windows, "win-x64", workspace.RootPath);

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        var initialProbe = new EnvironmentProbeResult(
            HostPlatformType.Windows, "win-x64",
            WslInstalled: false, WslDistroInstalled: false, ResolvedWslDistroName: null,
            HostDotNet10Installed: false, HostGitInstalled: true, HostDockerAvailable: false,
            HostRipgrepInstalled: true, WslDotNet10Installed: false, WslDockerInstalled: false,
            WslRipgrepInstalled: false, DiagnosticNotes: []);
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(initialProbe);
        envProvisioner.Setup(e => e.ProvisionAsync(
                It.IsAny<ProvisioningOptions>(),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProvisioningReport(
                ProvisioningStatus.RebootRequired,
                [new ProvisioningStepResult("WSL2", ProvisioningStatus.RebootRequired, "Reboot required")],
                initialProbe));

        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var uiHost = new Mock<IInstallerUiHost>();
        uiHost.Setup(h => h.PickBundleFolderAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(bundleDir);

        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        using var container = InstallerTestFactory.CreateContainer(
            platform: platform.Object,
            environmentProvisioner: envProvisioner.Object,
            nuGetProvisioner: nuGetProvisioner.Object,
            installationDetector: detector.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, platform: platform.Object);
        var mainVm = new MainWindowViewModel(container, plan, uiHost.Object, new ImmediateUiDispatcher());
        var wizard = mainVm.Wizard;

        Assert.Equal(InstallerUiMode.OobeWizard, mainVm.CurrentMode);
        Assert.Equal(0, wizard.SelectedStep);
        Assert.False(wizard.CanGoBack);
        Assert.True(wizard.CanGoNext);
        Assert.False(wizard.CanFinish);

        await wizard.InitializeAsync();
        Assert.True(wizard.Step1.IsWindowsHost);

        // Browse selects air-gapped folder and scans assets
        await wizard.Step1.BrowseBundleFolderCommand.ExecuteAsync(null);
        Assert.True(wizard.Step1.IsAirGappedSource);
        Assert.Equal(bundleDir, wizard.Step1.BundleDirectory);
        Assert.Equal(2, wizard.Step1.DetectedBundleAssets.Count);

        // Navigate to Step 2 -> pre-populates all 6 Windows items & triggers provisioning -> surfaces 3010 reboot prompt
        await wizard.GoToAsync(1);
        Assert.Equal(1, wizard.SelectedStep);
        Assert.True(wizard.Step2.IsRebootRequired);
        Assert.Equal(6, wizard.Step2.Steps.Count);
        Assert.Contains(wizard.Step2.Steps, s => s.Key == ProvisioningStepNames.Wsl2 && s.Status == ProvisioningStatus.RebootRequired);
        Assert.Contains(wizard.Step2.Steps, s => s.Key == ProvisioningStepNames.HostDotNet && s.Status == ProvisioningStatus.NotStarted);

        wizard.Step2.CloseForRebootCommand.Execute(null);
        uiHost.Verify(h => h.RequestExit(InstallerConstants.ExitCodeRebootRequired), Times.Once);
    }

    [Fact]
    public async Task Wizard_Step3Deployment_Step4OllamaRouterHandoff_AndStep5LaunchActions()
    {
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, @"C:\LegacyNCF", "0.8.0", true, true, true, true, @"C:\LegacyNCF\NightCodeForge.Web.exe"),
            new InstalledComponentInfo(false, @"C:\OR", null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());

        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "1.0.0", "https://example.com/ncf.zip", null, 100, false);
        var routerAsset = new ComponentReleaseAsset("OllamaRouter", "1.0.0", "https://example.com/or.zip", null, 100, false);
        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(routerAsset);
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(ncfAsset, @"C:\LegacyNCF", DesktopShortcutPreference.PreserveExisting, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>(), InstallerConstants.DefaultWslDistro, false))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "1.0.0", @"C:\LegacyNCF", true, false, false, true));
        releaseManager.Setup(r => r.DeployOllamaRouterAsync(routerAsset, null, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseDeploymentResult("OllamaRouter", "1.0.0", @"C:\OR", false, false, false, false));

        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        nuGetProvisioner.Setup(n => n.ProvisionAllAsync(It.IsAny<InstallSourceOptions>(), InstallerConstants.DefaultWslDistro, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CompanionToolInstallOutcome("NightCodeForge.Cli", "Host", ProvisioningStatus.Completed, "1.0.0", "OK")]);

        var syncedSummary = new RouterRoleRecommendationsSummary(
            "OllamaRouter",
            InstallerConstants.DefaultOllamaRouterEndpoint,
            ArchitectModelId: "qwen3.8:27b",
            CoderModelId: "qwen3.8:27b",
            DefaultModelId: "qwen3.8:27b",
            ContextWindowTokens: 262144,
            GeneratedAt: DateTimeOffset.UtcNow,
            ConfigFilePath: @"C:\LegacyNCF\config\config.json",
            Roles:
            [
                new RouterRoleAssignmentSummary("software_architect", "qwen3.8:27b", 262144, "Arch",
                    [new RouterNodeCeilingSummary("Server", 262144, null, 42.8, 98304)])
            ]);

        var handoffService = new Mock<IOllamaRouterSetupHandoffService>();
        handoffService.SetupSequence(h => h.RunSetupWizardAndSyncAsync(
                @"C:\LegacyNCF",
                InstallerConstants.DefaultOllamaRouterEndpoint,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OllamaRouterWizardHandoffResult(false, 1, "User cancelled", null))
            .ReturnsAsync(new OllamaRouterWizardHandoffResult(true, 0, null, syncedSummary));

        var hostAppControl = new Mock<IHostAppControlService>();
        hostAppControl.Setup(c => c.IsWebServerRunning()).Returns(false);
        hostAppControl.Setup(c => c.StartWebServerAsync(@"C:\LegacyNCF", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostAppControl.Setup(c => c.GetConfiguredWebUrl(@"C:\LegacyNCF")).Returns("http://localhost:5270");
        hostAppControl.Setup(c => c.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.Ready, "http://localhost:5270", null));
        hostAppControl.Setup(c => c.OpenWebUiInBrowserAsync("http://localhost:5270", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostAppControl.Setup(c => c.LaunchNightCodeAssayAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var uiHost = new Mock<IInstallerUiHost>();
        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);
        var osIntegration = new Mock<IOsIntegrationService>();

        using var container = InstallerTestFactory.CreateContainer(
            environmentProvisioner: envProvisioner.Object,
            nuGetProvisioner: nuGetProvisioner.Object,
            installationDetector: detector.Object,
            osIntegration: osIntegration.Object,
            releaseManager: releaseManager.Object,
            setupHandoff: handoffService.Object,
            hostAppControl: hostAppControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, uiHost.Object, new ImmediateUiDispatcher());
        var wizard = mainVm.Wizard;

        Assert.True(wizard.Step1.IsUpgradeMode);
        Assert.Contains("legacy publish.ps1", wizard.Step1.UpgradeBannerText, StringComparison.OrdinalIgnoreCase);

        await wizard.InitializeAsync();
        await wizard.GoToAsync(1);
        Assert.True(wizard.Step2.IsCompleted); // All healthy -> verifies all prerequisites upfront
        Assert.Equal(6, wizard.Step2.Steps.Count);
        Assert.All(wizard.Step2.Steps, s =>
        {
            Assert.Equal(ProvisioningStatus.Verified, s.Status);
            Assert.True(s.IsChecked);
        });

        await wizard.GoToAsync(2);
        Assert.True(wizard.Step3.IsCompleted);
        Assert.Equal(7, wizard.Step3.Components.Count);
        Assert.All(wizard.Step3.Components, c =>
        {
            Assert.Equal(ProvisioningStatus.Completed, c.Status);
            Assert.True(c.IsChecked);
        });

        await wizard.GoToAsync(3);
        Assert.True(wizard.Step4.IsOllamaRouterMode);
        Assert.False(wizard.Step4.IsOpenAiCompatibleMode);
        // First wizard run returns exit code 1
        await wizard.Step4.LaunchOllamaRouterWizardCommand.ExecuteAsync(null);
        Assert.False(wizard.Step4.HasSyncedRecommendations);
        Assert.Contains("User cancelled", wizard.Step4.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("Re-run OllamaRouter Wizard", wizard.Step4.PrimaryButtonLabel);

        // Retry succeeds and populates role recommendations
        await wizard.Step4.LaunchOllamaRouterWizardCommand.ExecuteAsync(null);
        Assert.True(wizard.Step4.HasSyncedRecommendations);
        Assert.Equal("qwen3.8:27b", wizard.Step4.ArchitectModelDisplay);
        Assert.Single(wizard.Step4.RoleAssignments);

        await wizard.GoToAsync(4);
        Assert.True(wizard.CanFinish);
        Assert.Equal("v1.0.0", wizard.Step5.InstalledVersionDisplay);

        wizard.Step5.CreateStartMenuShortcut = false;
        wizard.Step5.CreateDesktopShortcut = true;
        await wizard.Step5.ApplyShortcutsCommand.ExecuteAsync(null);
        osIntegration.Verify(
            o => o.ApplyShortcutPreferencesAsync(@"C:\LegacyNCF", false, DesktopShortcutPreference.Create, It.IsAny<CancellationToken>()),
            Times.Once);

        await wizard.Step5.LaunchNightCodeForgeWebCommand.ExecuteAsync(null);
        hostAppControl.Verify(c => c.StartWebServerAsync(@"C:\LegacyNCF", It.IsAny<CancellationToken>()), Times.Once);
        hostAppControl.Verify(c => c.OpenWebUiInBrowserAsync("http://localhost:5270", It.IsAny<CancellationToken>()), Times.Once);

        await wizard.Step5.LaunchNightCodeAssayCommand.ExecuteAsync(null);
        hostAppControl.Verify(c => c.LaunchNightCodeAssayAsync(It.IsAny<CancellationToken>()), Times.Once);

        wizard.FinishCommand.Execute(null);
        uiHost.Verify(h => h.RequestExit(InstallerConstants.ExitCodeSuccess), Times.Once);
    }

    [Fact]
    public async Task Wizard_Step4SkipAndErrorSurfacing_WorkCleanly()
    {
        var discovery = CreateFreshDiscovery();
        var syncService = new Mock<IOllamaRouterRecommendationSyncService>();
        syncService.Setup(s => s.SyncRecommendationsToConfigAsync(
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OllamaRouterSyncException("Router unreachable"));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            recommendationSync: syncService.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());

        await mainVm.Wizard.GoToAsync(3);
        await mainVm.Wizard.Step4.SyncRecommendationsOnlyCommand.ExecuteAsync(null);
        Assert.Contains("Router unreachable", mainVm.Wizard.Step4.ErrorMessage, StringComparison.Ordinal);
        Assert.True(mainVm.Wizard.Step4.HasError);
        Assert.False(mainVm.Wizard.CanGoNext);

        mainVm.Wizard.Step4.SkipAiSetupCommand.Execute(null);
        Assert.True(mainVm.Wizard.Step4.IsSkipped);
        Assert.Equal(4, mainVm.Wizard.SelectedStep);
    }

    [Fact]
    public async Task Wizard_Step2AndStep3_CheckOffItemsInRealTimeAndRespectDisabledOptions()
    {
        var discovery = CreateFreshDiscovery();
        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        var probe = new EnvironmentProbeResult(
            HostPlatformType.Windows, "win-x64",
            WslInstalled: false, WslDistroInstalled: false, ResolvedWslDistroName: null,
            HostDotNet10Installed: false, HostGitInstalled: true, HostDockerAvailable: false,
            HostRipgrepInstalled: true, WslDotNet10Installed: false, WslDockerInstalled: false,
            WslRipgrepInstalled: false, DiagnosticNotes: []);
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(probe);

        var observedStep2MidRun = new List<(string Key, ProvisioningStatus Status)>();
        WizardStep2ProvisioningViewModel? step2Ref = null;
        envProvisioner.Setup(e => e.ProvisionAsync(
                It.IsAny<ProvisioningOptions>(),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProvisioningOptions _, IProgress<InstallerProgressEvent>? progress, CancellationToken _) =>
            {
                // All 6 items must already be populated before provisioning completes!
                Assert.NotNull(step2Ref);
                Assert.Equal(6, step2Ref!.Steps.Count);
                Assert.Equal(ProvisioningStatus.Skipped, step2Ref.Steps.Single(s => s.Key == ProvisioningStepNames.Wsl2).Status);
                Assert.Equal(ProvisioningStatus.NotStarted, step2Ref.Steps.Single(s => s.Key == ProvisioningStepNames.HostDotNet).Status);

                progress?.Report(new InstallerProgressEvent(
                    ProvisioningStepNames.HostDotNet,
                    "Installing .NET 10 SDK...",
                    InstallerLogLevel.Info,
                    40,
                    ProvisioningStepNames.HostDotNet,
                    ProvisioningStatus.InProgress));
                observedStep2MidRun.Add((ProvisioningStepNames.HostDotNet, step2Ref.Steps.Single(s => s.Key == ProvisioningStepNames.HostDotNet).Status));

                progress?.Report(new InstallerProgressEvent(
                    ProvisioningStepNames.HostDotNet,
                    "Installed .NET 10 SDK.",
                    InstallerLogLevel.Info,
                    100,
                    ProvisioningStepNames.HostDotNet,
                    ProvisioningStatus.Completed));
                observedStep2MidRun.Add((ProvisioningStepNames.HostDotNet, step2Ref.Steps.Single(s => s.Key == ProvisioningStepNames.HostDotNet).Status));

                return new ProvisioningReport(
                    ProvisioningStatus.Completed,
                    [
                        new ProvisioningStepResult(ProvisioningStepNames.Wsl2, ProvisioningStatus.Skipped, "Skipped"),
                        new ProvisioningStepResult(ProvisioningStepNames.Wsl2Distro, ProvisioningStatus.Skipped, "Skipped"),
                        new ProvisioningStepResult(ProvisioningStepNames.HostDotNet, ProvisioningStatus.Completed, "Installed .NET 10 SDK."),
                        new ProvisioningStepResult(ProvisioningStepNames.Git, ProvisioningStatus.Skipped, "Skipped"),
                        new ProvisioningStepResult(ProvisioningStepNames.SubsystemToolchain, ProvisioningStatus.Skipped, "Skipped"),
                        new ProvisioningStepResult(ProvisioningStepNames.DockerEngine, ProvisioningStatus.Skipped, "Skipped")
                    ],
                    probe);
            });

        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "1.0.0", "https://example.com/ncf.zip", null, 100, false);
        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);

        WizardStep3SoftwareViewModel? step3Ref = null;
        var observedStep3MidRun = new List<(string Key, ProvisioningStatus Status)>();
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(ncfAsset, It.IsAny<string?>(), It.IsAny<DesktopShortcutPreference>(), It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), false))
            .ReturnsAsync((ComponentReleaseAsset asset, string? dir, DesktopShortcutPreference _, IProgress<InstallerProgressEvent>? progress, CancellationToken _, string? _, bool _) =>
            {
                Assert.NotNull(step3Ref);
                Assert.Equal(7, step3Ref!.Components.Count);
                Assert.Equal(ProvisioningStatus.Skipped, step3Ref.Components.Single(c => c.Key == DeploymentComponentKeys.OllamaRouter).Status);
                observedStep3MidRun.Add((DeploymentComponentKeys.NightCodeForgeWeb, step3Ref.Components.Single(c => c.Key == DeploymentComponentKeys.NightCodeForgeWeb).Status));
                return new ReleaseDeploymentResult(asset.ComponentName, asset.Version, dir ?? @"C:\NCF", false, false, false, false);
            });

        var nuGet = new Mock<ICompanionNuGetProvisioner>();
        nuGet.Setup(n => n.ProbeToolsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        nuGet.Setup(n => n.ProvisionAllAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<string?>(), It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InstallSourceOptions _, string? _, IProgress<InstallerProgressEvent>? progress, CancellationToken _) =>
            {
                // NightCodeForge must already be checked off before companion tools run!
                observedStep3MidRun.Add((DeploymentComponentKeys.NightCodeForgeWeb, step3Ref!.Components.Single(c => c.Key == DeploymentComponentKeys.NightCodeForgeWeb).Status));

                var ncfKey = DeploymentComponentKeys.ForCompanionTool(CompanionToolCatalog.PackageNcf);
                progress?.Report(new InstallerProgressEvent("Tools", "Installing ncf...", InstallerLogLevel.Info, 20, ncfKey, ProvisioningStatus.InProgress));
                observedStep3MidRun.Add((ncfKey, step3Ref.Components.Single(c => c.Key == ncfKey).Status));

                progress?.Report(new InstallerProgressEvent("Tools", "Installed ncf.", InstallerLogLevel.Info, 40, ncfKey, ProvisioningStatus.Completed));
                observedStep3MidRun.Add((ncfKey, step3Ref.Components.Single(c => c.Key == ncfKey).Status));

                return [new CompanionToolInstallOutcome(CompanionToolCatalog.PackageNcf, "Host", ProvisioningStatus.Completed, "1.0.0", "OK")];
            });

        using var container = InstallerTestFactory.CreateContainer(
            environmentProvisioner: envProvisioner.Object,
            nuGetProvisioner: nuGet.Object,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            releaseManager: releaseManager.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var wizard = mainVm.Wizard;
        step2Ref = wizard.Step2;
        step3Ref = wizard.Step3;

        wizard.Step1.ProvisionWsl = false;
        wizard.Step1.ProvisionHostGit = false;
        wizard.Step1.ProvisionLinuxOrWslToolchain = false;
        wizard.Step1.IncludeDocker = false;
        wizard.Step1.InstallOllamaRouter = false;

        await wizard.GoToAsync(1);
        Assert.Equal([(ProvisioningStepNames.HostDotNet, ProvisioningStatus.InProgress), (ProvisioningStepNames.HostDotNet, ProvisioningStatus.Completed)], observedStep2MidRun);
        Assert.True(wizard.Step2.Steps.Single(s => s.Key == ProvisioningStepNames.HostDotNet).IsChecked);
        Assert.Equal(ProvisioningStatus.Skipped, wizard.Step2.Steps.Single(s => s.Key == ProvisioningStepNames.DockerEngine).Status);

        await wizard.GoToAsync(2);
        Assert.Contains((DeploymentComponentKeys.NightCodeForgeWeb, ProvisioningStatus.InProgress), observedStep3MidRun);
        Assert.Contains((DeploymentComponentKeys.NightCodeForgeWeb, ProvisioningStatus.Completed), observedStep3MidRun);
        Assert.Contains((DeploymentComponentKeys.ForCompanionTool(CompanionToolCatalog.PackageNcf), ProvisioningStatus.InProgress), observedStep3MidRun);
        Assert.Contains((DeploymentComponentKeys.ForCompanionTool(CompanionToolCatalog.PackageNcf), ProvisioningStatus.Completed), observedStep3MidRun);
        Assert.Equal(ProvisioningStatus.Skipped, wizard.Step3.Components.Single(c => c.Key == DeploymentComponentKeys.OllamaRouter).Status);
        Assert.True(wizard.Step3.Components.Single(c => c.Key == DeploymentComponentKeys.NightCodeForgeWeb).IsChecked);
    }

    [Fact]
    public async Task Wizard_Step4OpenAiCompatibleMode_DiscoversFiltersSavesToKeyringAndConfigAndPopulatesStep5()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf");
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, null),
            new InstalledComponentInfo(false, @"C:\OR", null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        const string modelsJson = """
            {
              "data": [
                { "id": "anthropic/claude-sonnet-4", "display_name": "Claude Sonnet 4", "context_length": 200000 },
                { "id": "deepseek/deepseek-chat", "display_name": "DeepSeek Chat", "context_length": 131072 },
                { "id": "openai/o3", "display_name": "OpenAI o3", "context_length": 200000 }
              ]
            }
            """;

        using var httpClient = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            Assert.Equal("https://openrouter.ai/api/v1/models", req.RequestUri?.ToString());
            Assert.Equal("Bearer sk-or-live", req.Headers.Authorization?.ToString());
            return Task.FromResult(TestArchiveHelper.JsonResponse(modelsJson));
        }));

        var secretStore = new Mock<IInstallerSecretStore>();
        var storedKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        secretStore.Setup(s => s.IsKeyringAvailable()).Returns(true);
        secretStore.Setup(s => s.HasOpenAiApiKey(It.IsAny<string?>()))
            .Returns((string? ep) => ep is not null && storedKeys.ContainsKey(ep.Trim().TrimEnd('/')));
        secretStore.Setup(s => s.GetOpenAiApiKey(It.IsAny<string?>()))
            .Returns((string? ep) => ep is not null && storedKeys.TryGetValue(ep.Trim().TrimEnd('/'), out var val) ? val : null);
        secretStore.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>()))
            .Returns((string? ep) => ep is not null && storedKeys.TryGetValue(ep.Trim().TrimEnd('/'), out var val) ? val : null);
        secretStore.Setup(s => s.SetOpenAiApiKey(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string ep, string key) => storedKeys[ep.Trim().TrimEnd('/')] = key.Trim());

        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        using var container = InstallerTestFactory.CreateContainer(
            httpClient: httpClient,
            secretStore: secretStore.Object,
            installationDetector: detector.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var wizard = mainVm.Wizard;

        // If user opted out of OllamaRouter in Step 1, Step 4 defaults straight to OpenAI Compatible mode.
        wizard.Step1.InstallOllamaRouter = false;
        await wizard.GoToAsync(3);
        Assert.True(wizard.Step4.IsOpenAiCompatibleMode);
        Assert.False(wizard.Step4.IsOllamaRouterMode);

        // Selecting OpenRouter updates endpoint URL
        wizard.Step4.SelectedOpenAiProvider = OpenAiProviderPresetCatalog.OpenRouter;
        Assert.Equal("https://openrouter.ai/api/v1", wizard.Step4.OpenAiEndpointUrl);

        wizard.Step4.OpenAiApiKeyInput = "sk-or-live";
        await wizard.Step4.TestAndDiscoverOpenAiModelsCommand.ExecuteAsync(null);
        Assert.True(wizard.Step4.IsOpenAiDiscoverySuccess);
        Assert.True(wizard.Step4.HasDiscoveredOpenAiModels);
        Assert.Equal(3, wizard.Step4.FilteredDiscoveredModels.Count);

        // Model filtering keeps matching entries and preserves selected default model
        wizard.Step4.OpenAiDefaultModelId = "anthropic/claude-sonnet-4";
        wizard.Step4.OpenAiModelFilter = "deepseek";
        Assert.Single(wizard.Step4.FilteredDiscoveredModels);
        Assert.Equal("anthropic/claude-sonnet-4", wizard.Step4.OpenAiDefaultModelId);

        wizard.Step4.OpenAiModelFilter = string.Empty;
        wizard.Step4.DifferentiateOpenAiRoles = true;
        wizard.Step4.OpenAiArchitectModelId = "openai/o3";
        wizard.Step4.OpenAiCoderModelId = "deepseek/deepseek-chat";
        Assert.True(wizard.Step4.HasUnsavedOpenAiChanges);

        // Clicking Next automatically persists unsaved OpenAI configuration before advancing to Step 5
        await wizard.GoToAsync(4);
        Assert.Equal(4, wizard.SelectedStep);
        Assert.False(wizard.Step4.HasUnsavedOpenAiChanges);
        Assert.True(wizard.Step4.HasSavedOpenAiConfiguration);
        Assert.Equal(string.Empty, wizard.Step4.OpenAiApiKeyInput);
        Assert.Equal("sk-or-live", storedKeys["https://openrouter.ai/api/v1"]);
        Assert.Contains("OpenRouter", wizard.Step5.AiModelsSummary, StringComparison.Ordinal);
        Assert.Contains("anthropic/claude-sonnet-4", wizard.Step5.AiModelsSummary, StringComparison.Ordinal);
        Assert.Contains("openai/o3", wizard.Step5.AiModelsSummary, StringComparison.Ordinal);
        Assert.Contains("deepseek/deepseek-chat", wizard.Step5.AiModelsSummary, StringComparison.Ordinal);

        // Fresh wizard instance detects existing OpenAI config from disk when entering Step 4
        var mainVm2 = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        await mainVm2.Wizard.GoToAsync(3);
        Assert.True(mainVm2.Wizard.Step4.IsOpenAiCompatibleMode);
        Assert.Equal(OpenAiProviderPresetCatalog.OpenRouter, mainVm2.Wizard.Step4.SelectedOpenAiProvider);
        Assert.Equal("anthropic/claude-sonnet-4", mainVm2.Wizard.Step4.OpenAiDefaultModelId);
        Assert.True(mainVm2.Wizard.Step4.DifferentiateOpenAiRoles);
        Assert.True(mainVm2.Wizard.Step4.HasStoredOpenAiApiKey);
        Assert.False(mainVm2.Wizard.Step4.HasUnsavedOpenAiChanges);
    }

    [Fact]
    public async Task Wizard_Step4OpenAiErrorRecovery_ClearsErrorOnInputEditAndReEnablesNext()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-err");
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, null),
            new InstalledComponentInfo(false, @"C:\OR", null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        using var container = InstallerTestFactory.CreateContainer(installationDetector: detector.Object);
        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var wizard = mainVm.Wizard;

        wizard.Step1.InstallOllamaRouter = false;
        await wizard.GoToAsync(3);
        wizard.Step4.OpenAiApiKeyInput = "sk-entered";

        // Auto-save on Next fails because OpenAiDefaultModelId is empty
        await wizard.GoToAsync(4);
        Assert.Equal(3, wizard.SelectedStep);
        Assert.True(wizard.Step4.HasError);
        Assert.False(wizard.CanGoNext);

        // Entering a model ID clears ErrorMessage and re-enables Next
        wizard.Step4.OpenAiDefaultModelId = "gpt-4o";
        Assert.Equal(string.Empty, wizard.Step4.ErrorMessage);
        Assert.False(wizard.Step4.HasError);
        Assert.True(wizard.CanGoNext);

        await wizard.GoToAsync(4);
        Assert.Equal(4, wizard.SelectedStep);
        Assert.Contains("gpt-4o", wizard.Step5.AiModelsSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wizard_Step4ExistingOpenAiConfig_PopulatesStep5UnchangedAndPreservesContextAndAllowedModelsOnKeyRotation()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-existing");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        var configPath = Path.Combine(configDir, InstallerConstants.UserConfigFileName);

        await File.WriteAllTextAsync(configPath, """
            {
              "LlmProvider": {
                "ProviderType": "OpenAiCompatible",
                "DefaultModelId": "custom-arch",
                "ContextWindowTokens": 200000,
                "OpenAiCompatible": {
                  "Endpoint": "https://api.openai.com:443/v1/",
                  "AllowedModels": [
                    {
                      "ModelId": "custom-arch",
                      "DisplayName": "Custom Arch",
                      "ContextWindowTokens": 200000,
                      "SupportsVision": true
                    }
                  ]
                }
              }
            }
            """);

        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, null),
            new InstalledComponentInfo(false, @"C:\OR", null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        using var container = InstallerTestFactory.CreateContainer(installationDetector: detector.Object);
        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);

        // Case 1: Enter Step 4 and click Next unchanged -> Step 5 shows loaded summary
        var mainVm1 = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        await mainVm1.Wizard.GoToAsync(3);
        Assert.Equal(OpenAiProviderPresetCatalog.OpenAi, mainVm1.Wizard.Step4.SelectedOpenAiProvider);
        Assert.True(mainVm1.Wizard.Step4.HasSavedOpenAiConfiguration);
        Assert.False(mainVm1.Wizard.Step4.HasUnsavedOpenAiChanges);

        await mainVm1.Wizard.GoToAsync(4);
        Assert.Equal(4, mainVm1.Wizard.SelectedStep);
        Assert.Contains("OpenAI", mainVm1.Wizard.Step5.AiModelsSummary, StringComparison.Ordinal);
        Assert.Contains("custom-arch", mainVm1.Wizard.Step5.AiModelsSummary, StringComparison.Ordinal);

        // Case 2: Enter Step 4, rotate only API key, advance -> preserves ContextWindowTokens and rich AllowedModels
        var mainVm2 = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        await mainVm2.Wizard.GoToAsync(3);
        mainVm2.Wizard.Step4.OpenAiApiKeyInput = "sk-rotated";
        await mainVm2.Wizard.GoToAsync(4);
        Assert.Equal(4, mainVm2.Wizard.SelectedStep);

        var updatedJson = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(configPath))!.AsObject();
        var llm = updatedJson["LlmProvider"]!.AsObject();
        Assert.Equal(200000, llm["ContextWindowTokens"]?.GetValue<int>());
        var allowed = llm["OpenAiCompatible"]!["AllowedModels"]!.AsArray();
        var model = Assert.Single(allowed)!.AsObject();
        Assert.Equal("custom-arch", model["ModelId"]?.GetValue<string>());
        Assert.True(model["SupportsVision"]?.GetValue<bool>());
    }

    [Fact]
    public async Task Wizard_Step4OpenAi_Http200ZeroModels_WritesManualAllowedModelsOnSave()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-empty-models");
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, null),
            new InstalledComponentInfo(false, @"C:\OR", null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestArchiveHelper.JsonResponse("""{"data":[]}"""))));
        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        using var container = InstallerTestFactory.CreateContainer(
            httpClient: httpClient,
            installationDetector: detector.Object);
        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());

        mainVm.Wizard.Step1.InstallOllamaRouter = false;
        await mainVm.Wizard.GoToAsync(3);
        await mainVm.Wizard.Step4.TestAndDiscoverOpenAiModelsCommand.ExecuteAsync(null);
        Assert.True(mainVm.Wizard.Step4.IsOpenAiDiscoverySuccess);
        Assert.False(mainVm.Wizard.Step4.HasDiscoveredOpenAiModels);

        mainVm.Wizard.Step4.OpenAiDefaultModelId = "manual-model";
        await mainVm.Wizard.GoToAsync(4);

        var configPath = Path.Combine(installDir, InstallerConstants.ConfigDirectoryName, InstallerConstants.UserConfigFileName);
        var root = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(configPath))!.AsObject();
        var allowed = root["LlmProvider"]!["OpenAiCompatible"]!["AllowedModels"]!.AsArray();
        var entry = Assert.Single(allowed)!.AsObject();
        Assert.Equal("manual-model", entry["ModelId"]?.GetValue<string>());
    }

    [Fact]
    public async Task Wizard_Step4OpenAi_PresetSwitchAndManualEndpointEdit_ClearSecretsModelsAndSyncPreset()
    {
        var discovery = CreateFreshDiscovery();
        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestArchiveHelper.JsonResponse("""{"data":[{"id":"gpt-4o"}]}"""))));

        using var container = InstallerTestFactory.CreateContainer(
            httpClient: httpClient,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery));
        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var step4 = mainVm.Wizard.Step4;

        mainVm.Wizard.Step1.InstallOllamaRouter = false;
        await mainVm.Wizard.GoToAsync(3);
        Assert.Equal(OpenAiProviderPresetCatalog.OpenAi, step4.SelectedOpenAiProvider);
        Assert.True(step4.ShowOpenAiOrganizationId);

        step4.OpenAiApiKeyInput = "sk-openai-only";
        step4.OpenAiOrganizationId = "org-openai";
        await step4.TestAndDiscoverOpenAiModelsCommand.ExecuteAsync(null);
        Assert.True(step4.HasDiscoveredOpenAiModels);

        step4.SelectedOpenAiProvider = OpenAiProviderPresetCatalog.DeepSeek;
        Assert.Equal(string.Empty, step4.OpenAiApiKeyInput);
        Assert.Equal(string.Empty, step4.OpenAiOrganizationId);
        Assert.False(step4.ShowOpenAiOrganizationId);
        Assert.False(step4.HasDiscoveredOpenAiModels);

        await step4.TestAndDiscoverOpenAiModelsCommand.ExecuteAsync(null);
        Assert.True(step4.HasDiscoveredOpenAiModels);

        step4.OpenAiEndpointUrl = "https://api.openai.com/v1";
        Assert.False(step4.HasDiscoveredOpenAiModels);
        Assert.Equal(OpenAiProviderPresetCatalog.OpenAi, step4.SelectedOpenAiProvider);
        Assert.True(step4.ShowOpenAiOrganizationId);
    }

    [Fact]
    public async Task Wizard_Step4OpenAi_CredentialStatusReReadsAvailabilityAndUsesEnvCheck()
    {
        var discovery = CreateFreshDiscovery();
        var available = true;
        var secretStore = new Mock<IInstallerSecretStore>(MockBehavior.Strict);
        secretStore.Setup(s => s.IsKeyringAvailable()).Returns(() => available);
        secretStore.Setup(s => s.HasOpenAiApiKey(It.IsAny<string?>())).Returns(() =>
        {
            available = false;
            return false;
        });
        secretStore.Setup(s => s.HasEnvironmentOpenAiApiKey()).Returns(false);

        using var container = InstallerTestFactory.CreateContainer(
            secretStore: secretStore.Object,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery));
        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());

        mainVm.Wizard.Step1.InstallOllamaRouter = false;
        await mainVm.Wizard.GoToAsync(3);

        Assert.Contains("unavailable", mainVm.Wizard.Step4.OpenAiCredentialStatusText, StringComparison.OrdinalIgnoreCase);
        secretStore.Verify(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task Wizard_Step2EarlyFailure_UpdatesRemainingNotStartedChecklistItems()
    {
        var discovery = CreateFreshDiscovery();
        var probe = new EnvironmentProbeResult(
            HostPlatformType.Windows, "win-x64",
            WslInstalled: false, WslDistroInstalled: false, ResolvedWslDistroName: null,
            HostDotNet10Installed: false, HostGitInstalled: true, HostDockerAvailable: false,
            HostRipgrepInstalled: true, WslDotNet10Installed: false, WslDockerInstalled: false,
            WslRipgrepInstalled: false, DiagnosticNotes: []);

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(probe);
        envProvisioner.Setup(e => e.ProvisionAsync(
                It.IsAny<ProvisioningOptions>(),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProvisioningReport(
                ProvisioningStatus.Failed,
                [new ProvisioningStepResult(ProvisioningStepNames.Wsl2, ProvisioningStatus.Failed, "WSL2 install failed")],
                probe));

        using var container = InstallerTestFactory.CreateContainer(
            environmentProvisioner: envProvisioner.Object,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery));
        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());

        await mainVm.Wizard.GoToAsync(1);
        Assert.Equal(ProvisioningStatus.Failed, mainVm.Wizard.Step2.OverallStatus);
        var wslItem = mainVm.Wizard.Step2.Steps.Single(s => s.Key == ProvisioningStepNames.Wsl2);
        Assert.Equal(ProvisioningStatus.Failed, wslItem.Status);

        var dotNetItem = mainVm.Wizard.Step2.Steps.Single(s => s.Key == ProvisioningStepNames.HostDotNet);
        Assert.Equal(ProvisioningStatus.NotStarted, dotNetItem.Status);
        Assert.Equal("Not run due to an earlier failure.", dotNetItem.Detail);
    }

    [Fact]
    public async Task Wizard_Step4OpenAi_GroupsFreeAndCompanies_FiltersCapabilities_AndSelectsCompatibleDefaultNonDestructively()
    {
        var discovery = CreateFreshDiscovery();
        const string modelsJson = """
            {
              "data": [
                {
                  "id": "aaa/image-gen:free",
                  "display_name": "AAA Image Gen Free",
                  "pricing": { "prompt": "0", "completion": "0" },
                  "architecture": { "modality": "text->image" },
                  "supported_parameters": ["seed"]
                },
                {
                  "id": "anthropic/claude-sonnet-4",
                  "display_name": "Claude Sonnet 4",
                  "context_length": 200000,
                  "pricing": { "prompt": "0.000003", "completion": "0.000015" },
                  "architecture": { "modality": "text+image->text" },
                  "supported_parameters": ["tools"]
                },
                {
                  "id": "deepseek/deepseek-r1:free",
                  "display_name": "DeepSeek R1 Free",
                  "context_length": 64000,
                  "pricing": { "prompt": "0", "completion": "0" },
                  "architecture": { "modality": "text->text" },
                  "supported_parameters": ["tools"]
                },
                {
                  "id": "google/gemini-2.5-flash:free",
                  "display_name": "Gemini Flash Free",
                  "context_length": 1000000,
                  "pricing": { "prompt": "0", "completion": "0" },
                  "architecture": { "modality": "text->text" },
                  "supported_parameters": ["tools"]
                },
                {
                  "id": "openai/no-tools-model",
                  "display_name": "No Tools Model",
                  "pricing": { "prompt": "0.000001", "completion": "0.000002" },
                  "architecture": { "modality": "text->text" },
                  "supported_parameters": ["temperature"]
                },
                {
                  "id": "standalone-compatible",
                  "display_name": "Standalone Compatible",
                  "pricing": { "prompt": "0.000001", "completion": "0.000002" },
                  "architecture": { "modality": "text->text" },
                  "supported_parameters": ["tools"]
                }
              ]
            }
            """;

        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestArchiveHelper.JsonResponse(modelsJson))));

        using var container = InstallerTestFactory.CreateContainer(
            httpClient: httpClient,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery));

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var step4 = mainVm.Wizard.Step4;

        mainVm.Wizard.Step1.InstallOllamaRouter = false;
        await mainVm.Wizard.GoToAsync(3);
        step4.SelectedOpenAiProvider = OpenAiProviderPresetCatalog.OpenRouter;
        await step4.TestAndDiscoverOpenAiModelsCommand.ExecuteAsync(null);

        Assert.True(step4.ShowCompatibleModelsToggle);
        Assert.True(step4.ShowOnlyCompatibleModels);
        Assert.True(step4.ShowModelCategorySelector);
        Assert.Equal("Showing 4 of 4 compatible models (6 total)", step4.DiscoveredModelCountDisplay);

        // Compatible default model auto-selection skips aaa/image-gen:free and selects first compatible model
        Assert.Equal("anthropic/claude-sonnet-4", step4.OpenAiDefaultModelId);
        Assert.Equal("anthropic/claude-sonnet-4", step4.SelectedDefaultDiscoveredModel?.ModelId);

        // Categories: All Models, Free (2), anthropic (1), deepseek (1), google (1), Other (1)
        Assert.Equal(
            ["All Models", "Free (2)", "anthropic (1)", "deepseek (1)", "google (1)", "Other (1)"],
            step4.AvailableModelCategories.Select(c => c.DisplayLabel).ToArray());

        // Set explicit Architect & Coder IDs, then filter by Free & text -> IDs remain intact
        step4.DifferentiateOpenAiRoles = true;
        step4.OpenAiArchitectModelId = "anthropic/claude-sonnet-4";
        step4.OpenAiCoderModelId = "standalone-compatible";

        step4.SelectedModelCategory = step4.AvailableModelCategories.Single(c => c.IsFree);
        Assert.Equal(
            ["deepseek/deepseek-r1:free", "google/gemini-2.5-flash:free"],
            step4.FilteredDiscoveredModels.Select(m => m.ModelId).ToArray());
        Assert.Equal("Showing 2 of 4 compatible models (6 total)", step4.DiscoveredModelCountDisplay);
        Assert.Equal("anthropic/claude-sonnet-4", step4.OpenAiDefaultModelId);
        Assert.Equal("anthropic/claude-sonnet-4", step4.OpenAiArchitectModelId);
        Assert.Equal("standalone-compatible", step4.OpenAiCoderModelId);

        // Combine Free category with text filter
        step4.OpenAiModelFilter = "gemini";
        Assert.Equal(["google/gemini-2.5-flash:free"], step4.FilteredDiscoveredModels.Select(m => m.ModelId).ToArray());

        // Filter by company prefix (deepseek still contains its free model)
        step4.OpenAiModelFilter = string.Empty;
        step4.SelectedModelCategory = step4.AvailableModelCategories.Single(c => c.Key == "deepseek");
        Assert.Equal(["deepseek/deepseek-r1:free"], step4.FilteredDiscoveredModels.Select(m => m.ModelId).ToArray());

        // Disable compatibility filter & set text filter -> incompatible models & categories appear
        step4.SelectedModelCategory = step4.AvailableModelCategories.First();
        step4.ShowOnlyCompatibleModels = false;
        step4.OpenAiModelFilter = "image";
        Assert.Single(step4.FilteredDiscoveredModels);
        step4.OpenAiModelFilter = string.Empty;
        Assert.Equal(6, step4.FilteredDiscoveredModels.Count);
        Assert.Equal("Showing 6 of 6 models", step4.DiscoveredModelCountDisplay);
        Assert.Contains(step4.AvailableModelCategories, c => c.Key == "aaa");
        Assert.Contains(step4.AvailableModelCategories, c => c.IsFree && c.Count == 3);

        // Re-apply a text filter before switching endpoint to verify ClearDiscoveredModels resets both filter and compatibility toggle
        step4.OpenAiModelFilter = "image";

        // Switching endpoint clears discovered models, categories, text filter, and resets compatibility toggle
        step4.SelectedOpenAiProvider = OpenAiProviderPresetCatalog.OpenAi;
        Assert.Empty(step4.AvailableModelCategories);
        Assert.Null(step4.SelectedModelCategory);
        Assert.Empty(step4.FilteredDiscoveredModels);
        Assert.True(step4.ShowOnlyCompatibleModels);
        Assert.Equal(string.Empty, step4.OpenAiModelFilter);
        Assert.False(step4.ShowCompatibleModelsToggle);
        Assert.False(step4.ShowModelCategorySelector);
        Assert.Equal(string.Empty, step4.DiscoveredModelCountDisplay);
    }

    [Fact]
    public async Task Wizard_Step4OpenAi_EmptyDiscoveryLeavesCategoriesEmpty()
    {
        var discovery = CreateFreshDiscovery();
        const string emptyModelsJson = """{ "data": [] }""";

        using var httpClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestArchiveHelper.JsonResponse(emptyModelsJson))));

        using var container = InstallerTestFactory.CreateContainer(
            httpClient: httpClient,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery));

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var step4 = mainVm.Wizard.Step4;

        mainVm.Wizard.Step1.InstallOllamaRouter = false;
        await mainVm.Wizard.GoToAsync(3);
        step4.SelectedOpenAiProvider = OpenAiProviderPresetCatalog.OpenRouter;
        await step4.TestAndDiscoverOpenAiModelsCommand.ExecuteAsync(null);

        Assert.Empty(step4.AvailableModelCategories);
        Assert.Null(step4.SelectedModelCategory);
        Assert.False(step4.HasDiscoveredOpenAiModels);
        Assert.False(step4.ShowModelCategorySelector);
        Assert.Equal(string.Empty, step4.DiscoveredModelCountDisplay);
    }

    [Fact]
    public async Task WizardStep5_DoesNotOpenBrowserWhenServerExitsEarlyOrTimesOut()
    {
        var discovery = CreateFreshDiscovery();
        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(c => c.IsWebServerRunning()).Returns(false);
        hostControl.Setup(c => c.StartWebServerAsync(@"C:\NCF", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(c => c.GetConfiguredWebUrl(@"C:\NCF")).Returns("http://localhost:5270");
        hostControl.SetupSequence(c => c.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.ProcessExitedEarly, "http://localhost:5270", "Exited with code 2."))
            .ReturnsAsync(new WebServerReadinessResult(
                WebServerReadinessStatus.ProcessExitedEarly,
                "http://localhost:5270",
                "NightCodeForge Web process exited before becoming ready. Inspect logs/ in your install directory for startup errors."))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.TimedOut, "http://localhost:5270", "Health check timed out."));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        mainVm.Wizard.Step1.InstallDirectory = @"C:\NCF";

        await mainVm.Wizard.Step5.LaunchNightCodeForgeWebCommand.ExecuteAsync(null);
        Assert.Contains("exited before becoming ready", mainVm.Wizard.Step5.StatusMessage, StringComparison.OrdinalIgnoreCase);
        hostControl.Verify(c => c.OpenWebUiInBrowserAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        await mainVm.Wizard.Step5.LaunchNightCodeForgeWebCommand.ExecuteAsync(null);
        Assert.Equal(
            "NightCodeForge Web process exited before becoming ready. Inspect logs/ in your install directory for startup errors.",
            mainVm.Wizard.Step5.StatusMessage);
        hostControl.Verify(c => c.OpenWebUiInBrowserAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        await mainVm.Wizard.Step5.LaunchNightCodeForgeWebCommand.ExecuteAsync(null);
        Assert.Contains("did not respond", mainVm.Wizard.Step5.StatusMessage, StringComparison.OrdinalIgnoreCase);
        hostControl.Verify(c => c.OpenWebUiInBrowserAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void WizardStep2_AreSelectedPrerequisitesSatisfied_ChecksHostGitOnWindows()
    {
        var healthyExceptGit = new EnvironmentProbeResult(
            HostPlatformType.Windows,
            "win-x64",
            WslInstalled: true,
            WslDistroInstalled: true,
            ResolvedWslDistroName: "Ubuntu",
            HostDotNet10Installed: true,
            HostGitInstalled: false,
            HostDockerAvailable: true,
            HostRipgrepInstalled: true,
            WslDotNet10Installed: true,
            WslDockerInstalled: true,
            WslRipgrepInstalled: true,
            DiagnosticNotes: []);

        var optionsWithGit = new ProvisioningOptions("Ubuntu", true, true, true, SkipDocker: false, ProvisionHostGit: true);
        var optionsSkipGit = new ProvisioningOptions("Ubuntu", true, true, true, SkipDocker: false, ProvisionHostGit: false);

        Assert.False(WizardStep2ProvisioningViewModel.AreSelectedPrerequisitesSatisfied(healthyExceptGit, optionsWithGit));
        Assert.True(WizardStep2ProvisioningViewModel.AreSelectedPrerequisitesSatisfied(healthyExceptGit, optionsSkipGit));
    }

    [Fact]
    public async Task WizardStep4_ReadsConfiguredOllamaRouterEndpointInsteadOfHardcodingLocalhost()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("wizard-remote-router");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        var remoteEndpoint = "http://remote-router.local:19434";
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            $$"""
            {
              "LlmProvider": {
                "ProviderType": "OllamaRouter",
                "Endpoint": "{{remoteEndpoint}}/"
              }
            }
            """);

        var discovery = CreateFreshDiscovery();
        var summary = new RouterRoleRecommendationsSummary(
            "OllamaRouter",
            remoteEndpoint,
            "qwen3.8:27b",
            "qwen3.8:27b",
            "qwen3.8:27b",
            131072,
            DateTimeOffset.UtcNow,
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            []);

        var handoffMock = new Mock<IOllamaRouterSetupHandoffService>();
        handoffMock.Setup(h => h.RunSetupWizardAndSyncAsync(installDir, remoteEndpoint, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OllamaRouterWizardHandoffResult(true, 0, null, summary));

        var syncMock = new Mock<IOllamaRouterRecommendationSyncService>();
        syncMock.Setup(s => s.SyncRecommendationsToConfigAsync(installDir, remoteEndpoint, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(summary);

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            setupHandoff: handoffMock.Object,
            recommendationSync: syncMock.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        mainVm.Wizard.Step1.InstallDirectory = installDir;

        await mainVm.Wizard.Step4.LaunchOllamaRouterWizardCommand.ExecuteAsync(null);
        await mainVm.Wizard.Step4.SyncRecommendationsOnlyCommand.ExecuteAsync(null);

        handoffMock.Verify(h => h.RunSetupWizardAndSyncAsync(installDir, remoteEndpoint, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Once);
        syncMock.Verify(s => s.SyncRecommendationsToConfigAsync(installDir, remoteEndpoint, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WizardStep4_EditableOllamaRouterEndpoint_HydratesAndPersistsDirtyValueAcrossSyncAndNext()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("wizard-edit-router");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        var initialEndpoint = "http://router-one.local:11434";
        var editedEndpoint = "http://router-two.tailnet.ts.net:19434";
        var nextEndpoint = "http://router-three.internal:11434";
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            $$"""
            {
              "LlmProvider": {
                "ProviderType": "OllamaRouter",
                "Endpoint": "{{initialEndpoint}}"
              }
            }
            """);

        var discovery = CreateFreshDiscovery();
        var syncMock = new Mock<IOllamaRouterRecommendationSyncService>();
        syncMock.Setup(s => s.SyncRecommendationsToConfigAsync(installDir, editedEndpoint, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterRoleRecommendationsSummary(
                "OllamaRouter",
                editedEndpoint,
                "qwen3.8:27b",
                "qwen3.8:27b",
                "qwen3.8:27b",
                32768,
                DateTimeOffset.UtcNow,
                Path.Combine(configDir, InstallerConstants.UserConfigFileName),
                []));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            recommendationSync: syncMock.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        mainVm.Wizard.Step1.InstallDirectory = installDir;

        await mainVm.Wizard.GoToAsync(3);
        Assert.Equal(initialEndpoint, mainVm.Wizard.Step4.OllamaRouterEndpointUrl);

        // Editing the endpoint and clicking Sync passes the trimmed endpoint override
        mainVm.Wizard.Step4.OllamaRouterEndpointUrl = $" {editedEndpoint}/ ";
        await mainVm.Wizard.Step4.SyncRecommendationsOnlyCommand.ExecuteAsync(null);
        syncMock.Verify(
            s => s.SyncRecommendationsToConfigAsync(installDir, editedEndpoint, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // Editing the endpoint again and advancing Next (GoToAsync(4)) persists it to config.json
        mainVm.Wizard.Step4.OllamaRouterEndpointUrl = $" {nextEndpoint}/ ";
        await mainVm.Wizard.GoToAsync(4);
        Assert.Equal(4, mainVm.Wizard.SelectedStep);
        Assert.Equal(nextEndpoint, InstalledAppConfigReader.ReadConfiguredOllamaRouterEndpoint(installDir));
    }

    [Fact]
    public async Task Wizard_UpgradeMode_PreservesDesktopShortcutWhenUnchecked_AndResolvesPersistedWslDistro()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("wizard-upgrade-1189");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """{"ExecutionEnvironment":{"DefaultWslDistribution":"Ubuntu-24.04"}}""");

        var installedDiscovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "0.9.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "1.0.0", "https://example.com/ncf.zip", null, 100, false);
        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(
                ncfAsset,
                installDir,
                DesktopShortcutPreference.PreserveExisting,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>(),
                "Ubuntu-24.04",
                false))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "1.0.0", installDir, true, false, false, true));

        var nuGet = new Mock<ICompanionNuGetProvisioner>();
        nuGet.Setup(n => n.ProbeToolsAsync("Ubuntu-24.04", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        nuGet.Setup(n => n.ProvisionAllAsync(It.IsAny<InstallSourceOptions>(), "Ubuntu-24.04", It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync("Ubuntu-24.04", It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe("Ubuntu-24.04"));

        using var container = InstallerTestFactory.CreateContainer(
            environmentProvisioner: envProvisioner.Object,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == installedDiscovery),
            releaseManager: releaseManager.Object,
            nuGetProvisioner: nuGet.Object);

        // Start in fresh mode, then enter upgrade mode dynamically -> must resolve Ubuntu-24.04 and preserve desktop shortcut
        var freshPlan = InstallerTestFactory.CreateStartupPlan(CreateFreshDiscovery());
        var mainVm = new MainWindowViewModel(container, freshPlan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        mainVm.Wizard.EnterUpgradeMode(installedDiscovery, new InstallSourceOptions(InstallSourceMode.Online, null), installDir);
        mainVm.Wizard.Step1.InstallOllamaRouter = false;

        Assert.Equal("Ubuntu-24.04", mainVm.Wizard.Step1.WslDistroName);
        Assert.False(mainVm.Wizard.Step3.CreateDesktopShortcut);

        await mainVm.Wizard.Step3.RunInstallationAsync();
        Assert.True(mainVm.Wizard.Step3.IsCompleted);

        releaseManager.Verify(r => r.DeployNightCodeForgeAsync(
            ncfAsset,
            installDir,
            DesktopShortcutPreference.PreserveExisting,
            It.IsAny<IProgress<InstallerProgressEvent>?>(),
            It.IsAny<CancellationToken>(),
            "Ubuntu-24.04",
            false), Times.Once);
    }

    [Fact]
    public async Task WizardStep4_ManualOpenAiSaveWithoutModelsProbe_PersistsManualModelsMode()
    {
        var discovery = CreateFreshDiscovery();
        var openAiMock = new Mock<IOpenAiProviderConfigurationService>();
        openAiMock.Setup(o => o.SaveConfigurationAsync(
                It.Is<OpenAiProviderSaveRequest>(req =>
                    req.AllowedModelsMode == OpenAiAllowedModelsPersistenceMode.WriteManualModels &&
                    req.DefaultModelId == "manual-gateway-model"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OpenAiProviderConfigurationSummary(
                "Custom Gateway",
                "http://localhost:8000/v1",
                "manual-gateway-model",
                null,
                null,
                InstallerConstants.DefaultOpenAiContextWindowTokens,
                false,
                @"C:\NCF\config\config.json"));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            openAiProvider: openAiMock.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        mainVm.Wizard.Step4.IsOpenAiCompatibleMode = true;
        mainVm.Wizard.Step4.OpenAiEndpointUrl = "http://localhost:8000/v1";
        mainVm.Wizard.Step4.OpenAiDefaultModelId = "manual-gateway-model";

        var saved = await mainVm.Wizard.Step4.SaveOpenAiConfigurationAsync();

        Assert.True(saved);
        openAiMock.Verify(o => o.SaveConfigurationAsync(
            It.Is<OpenAiProviderSaveRequest>(req =>
                req.AllowedModelsMode == OpenAiAllowedModelsPersistenceMode.WriteManualModels &&
                req.DefaultModelId == "manual-gateway-model" &&
                req.ContextWindowTokens == InstallerConstants.DefaultOpenAiContextWindowTokens),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WizardStep5_LaunchWebAfterSkippedStep3InUpgradeMode_PreservesDesktopShortcutUnlessExplicitlyUnchecked()
    {
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, @"C:\NCF", "1.0.0", false, true, true, true, @"C:\NCF\NightCodeForge.Web.exe"),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);
        var osIntegration = new Mock<IOsIntegrationService>();
        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(true);
        hostControl.Setup(h => h.GetConfiguredWebUrl(It.IsAny<string>())).Returns("http://localhost:5270");
        hostControl.Setup(h => h.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.Ready, "http://localhost:5270", null));
        hostControl.Setup(h => h.OpenWebUiInBrowserAsync("http://localhost:5270", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            osIntegration: osIntegration.Object,
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());

        // Step 3 was skipped, so AppliedStartMenuShortcut == false, CreateStartMenuShortcut == true,
        // CreateDesktopShortcut == false, AppliedDesktopShortcut == false.
        await mainVm.Wizard.Step5.LaunchNightCodeForgeWebCommand.ExecuteAsync(null);
        osIntegration.Verify(
            o => o.ApplyShortcutPreferencesAsync(@"C:\NCF", true, DesktopShortcutPreference.PreserveExisting, It.IsAny<CancellationToken>()),
            Times.Once);

        // If Desktop shortcut was previously applied and is then unchecked, Launch removes it.
        mainVm.Wizard.Step5.CreateDesktopShortcut = true;
        await mainVm.Wizard.Step5.ApplyShortcutsCommand.ExecuteAsync(null);
        mainVm.Wizard.Step5.CreateDesktopShortcut = false;
        await mainVm.Wizard.Step5.LaunchNightCodeForgeWebCommand.ExecuteAsync(null);
        osIntegration.Verify(
            o => o.ApplyShortcutPreferencesAsync(@"C:\NCF", true, DesktopShortcutPreference.Remove, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task WizardStep4_SwitchFromOpenAiToOllamaRouterEndpointAndAdvance_ClearsStaleOpenAiSummaryOnStep5()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("wizard-switch-provider");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """
            {
              "LlmProvider": {
                "ProviderType": "OpenAiCompatible",
                "DefaultModelId": "gpt-4.1",
                "OpenAiCompatible": {
                  "Endpoint": "https://api.openai.com/v1"
                }
              }
            }
            """);

        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery));

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--wizard", "--install-dir", installDir]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());

        await mainVm.Wizard.GoToAsync(3);
        Assert.True(mainVm.Wizard.Step4.IsOpenAiCompatibleMode);
        Assert.True(mainVm.Wizard.Step4.HasSavedOpenAiConfiguration);

        mainVm.Wizard.Step4.IsOllamaRouterMode = true;
        mainVm.Wizard.Step4.OllamaRouterEndpointUrl = "http://192.168.1.77:11434";

        await mainVm.Wizard.GoToAsync(4);

        Assert.Equal(4, mainVm.Wizard.SelectedStep);
        Assert.False(mainVm.Wizard.Step4.HasSavedOpenAiConfiguration);
        Assert.Equal("http://192.168.1.77:11434", InstalledAppConfigReader.ReadConfiguredOllamaRouterEndpoint(installDir));
        Assert.Contains("OllamaRouter", mainVm.Wizard.Step5.AiModelsSummary, StringComparison.Ordinal);
        Assert.Contains("http://192.168.1.77:11434", mainVm.Wizard.Step5.AiModelsSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("gpt-4.1", mainVm.Wizard.Step5.AiModelsSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WizardStep4_TestAndDiscoverOpenAiModels_AppliesResolvedBaseUrlWithoutClearingDiscoveredModels()
    {
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(false, @"C:\NCF", null, false, false, false, false, null),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var openAiMock = new Mock<IOpenAiProviderConfigurationService>();
        openAiMock
            .Setup(o => o.DiscoverModelsAsync("http://localhost:1234/models", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OpenAiModelDiscoveryResult(
                IsSuccess: true,
                IsDiscoveryImplemented: true,
                Models:
                [
                    new OpenAiDiscoveredModel("qwen2.5-coder", "Qwen 2.5 Coder", 65536, null, null),
                    new OpenAiDiscoveredModel("deepseek-r1", "DeepSeek R1", 65536, null, null)
                ],
                Message: "Connected (2 models discovered).",
                ErrorMessage: null,
                ResolvedBaseUrl: "http://localhost:1234/v1"));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            openAiProvider: openAiMock.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var step4 = mainVm.Wizard.Step4;
        step4.IsOpenAiCompatibleMode = true;
        step4.OpenAiEndpointUrl = "http://localhost:1234/models";

        await step4.TestAndDiscoverOpenAiModelsCommand.ExecuteAsync(null);

        Assert.True(step4.IsOpenAiDiscoverySuccess);
        Assert.Equal("http://localhost:1234/v1", step4.OpenAiEndpointUrl);
        Assert.True(step4.HasDiscoveredOpenAiModels);
        Assert.Equal(2, step4.FilteredDiscoveredModels.Count);
    }

    [Fact]
    public async Task WizardAndMaintenanceHub_IncludePrerelease_RoundTripsResetsStep3AndPropagatesToServices()
    {
        var discovery = CreateFreshDiscovery();
        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "0.2.0-beta1", "https://example.com/ncf.zip", null, 100, false);
        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(
                It.Is<InstallSourceOptions>(o => o.IncludePrerelease),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(
                ncfAsset,
                It.IsAny<string?>(),
                It.IsAny<DesktopShortcutPreference>(),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>(),
                It.IsAny<bool>()))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "0.2.0-beta1", @"C:\NCF", false, false, false, true));

        var nuGet = new Mock<ICompanionNuGetProvisioner>();
        nuGet.Setup(n => n.ProvisionAllAsync(
                It.Is<InstallSourceOptions>(o => o.IncludePrerelease),
                It.IsAny<string?>(),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());

        using var container = InstallerTestFactory.CreateContainer(
            environmentProvisioner: envProvisioner.Object,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            releaseManager: releaseManager.Object,
            nuGetProvisioner: nuGet.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--prerelease"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());

        Assert.True(mainVm.Wizard.Step1.IncludePrerelease);
        Assert.True(mainVm.Wizard.CurrentSourceOptions.IncludePrerelease);

        mainVm.Wizard.Step1.InstallOllamaRouter = false;
        await mainVm.Wizard.Step3.RunInstallationAsync();
        Assert.True(mainVm.Wizard.Step3.IsCompleted);

        releaseManager.Verify(r => r.ResolveLatestNightCodeForgeReleaseAsync(
            It.Is<InstallSourceOptions>(o => o.Mode == InstallSourceMode.Online && o.IncludePrerelease),
            It.IsAny<CancellationToken>()), Times.Once);
        nuGet.Verify(n => n.ProvisionAllAsync(
            It.Is<InstallSourceOptions>(o => o.Mode == InstallSourceMode.Online && o.IncludePrerelease),
            It.IsAny<string?>(),
            It.IsAny<IProgress<InstallerProgressEvent>?>(),
            It.IsAny<CancellationToken>()), Times.Once);

        // Wizard -> Maintenance Hub propagates IncludePrerelease = true
        mainVm.SwitchToMaintenanceHub();
        Assert.True(mainVm.MaintenanceHub.IncludePrerelease);
        Assert.True(mainVm.MaintenanceHub.CurrentSourceOptions.IncludePrerelease);

        // Maintenance Hub -> Wizard propagates IncludePrerelease = false
        mainVm.MaintenanceHub.IncludePrerelease = false;
        mainVm.SwitchToUpgradeWizard();
        Assert.False(mainVm.Wizard.Step1.IncludePrerelease);
        Assert.False(mainVm.Wizard.CurrentSourceOptions.IncludePrerelease);

        // Toggling Step1.IncludePrerelease resets completed downstream steps
        mainVm.Wizard.Step3.IsCompleted = true;
        mainVm.Wizard.Step1.IncludePrerelease = true;
        Assert.False(mainVm.Wizard.Step3.IsCompleted);
    }

    [Fact]
    public async Task Wizard_Step3_CoalescesConsecutiveDownloadProgressLines()
    {
        var discovery = CreateFreshDiscovery();
        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "1.0.0", "https://example.com/ncf.zip", null, 1000, false);

        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(
                ncfAsset,
                It.IsAny<string?>(),
                It.IsAny<DesktopShortcutPreference>(),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>(),
                It.IsAny<bool>()))
            .ReturnsAsync((ComponentReleaseAsset asset, string? dir, DesktopShortcutPreference _, IProgress<InstallerProgressEvent>? progress, CancellationToken _, string? _, bool _) =>
            {
                progress?.Report(new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web (100 KB)...", InstallerLogLevel.Info, 10));
                progress?.Report(new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web (200 KB)...", InstallerLogLevel.Info, 20));
                progress?.Report(new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web (300 KB)...", InstallerLogLevel.Info, 30));
                progress?.Report(new InstallerProgressEvent("Release Delivery", "Verifying SHA-256 checksum...", InstallerLogLevel.Info, 40));
                progress?.Report(new InstallerProgressEvent("Release Delivery", "Downloading OllamaRouter (50 KB)...", InstallerLogLevel.Info, 50));
                progress?.Report(new InstallerProgressEvent("Release Delivery", "Downloading OllamaRouter (150 KB)...", InstallerLogLevel.Info, 60));
                return new ReleaseDeploymentResult(asset.ComponentName, asset.Version, dir ?? @"C:\NCF", false, false, false, false);
            });

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());

        using var container = InstallerTestFactory.CreateContainer(
            environmentProvisioner: envProvisioner.Object,
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            releaseManager: releaseManager.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        mainVm.Wizard.Step1.InstallOllamaRouter = false;
        mainVm.Wizard.Step1.InstallCompanionTools = false;

        await mainVm.Wizard.Step3.RunInstallationAsync();

        Assert.Equal(3, mainVm.Wizard.Step3.LogLines.Count);
        Assert.Equal("[Release Delivery] Downloading NightCodeForge-Web (300 KB)...", mainVm.Wizard.Step3.LogLines[0]);
        Assert.Equal("[Release Delivery] Verifying SHA-256 checksum...", mainVm.Wizard.Step3.LogLines[1]);
        Assert.Equal("[Release Delivery] Downloading OllamaRouter (150 KB)...", mainVm.Wizard.Step3.LogLines[2]);
    }

    [Fact]
    public async Task Wizard_Step4_SyncError_SetsNeutralStatusSummaryWithoutDuplicatingErrorMessage()
    {
        var discovery = CreateFreshDiscovery();
        const string detailError = "HTTP 503 while contacting OllamaRouter /api/router/recommendations";
        var syncService = new Mock<IOllamaRouterRecommendationSyncService>();
        syncService.Setup(s => s.SyncRecommendationsToConfigAsync(
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OllamaRouterSyncException(detailError));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            recommendationSync: syncService.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());

        await mainVm.Wizard.GoToAsync(3);
        await mainVm.Wizard.Step4.SyncRecommendationsOnlyCommand.ExecuteAsync(null);

        Assert.Equal(detailError, mainVm.Wizard.Step4.ErrorMessage);
        Assert.Equal(
            "Sync did not complete. Review the error below, re-run the wizard, or click Skip (Configure Later).",
            mainVm.Wizard.Step4.StatusMessage);
        Assert.NotEqual(mainVm.Wizard.Step4.ErrorMessage, mainVm.Wizard.Step4.StatusMessage);
    }

    [Fact]
    public void ProgressLogHelper_AppendOrCoalesce_HandlesEdgeCases()
    {
        var lines = new System.Collections.ObjectModel.ObservableCollection<string>();

        // Empty list appends normally
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web (10 KB)...", InstallerLogLevel.Info, 5));
        Assert.Single(lines);

        // Matching step + numeric size replaces in place
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web (20 KB)...", InstallerLogLevel.Info, 10));
        Assert.Single(lines);
        Assert.Equal("[Release Delivery] Downloading NightCodeForge-Web (20 KB)...", lines[0]);

        // Different step appends instead of replacing
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Other Step", "Downloading NightCodeForge-Web (30 KB)...", InstallerLogLevel.Info, 15));
        Assert.Equal(2, lines.Count);

        // Non-ellipsis finalized line must not be overwritten
        lines.Add("[Release Delivery] Downloading NightCodeForge-Web (30 KB) done");
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web (40 KB)...", InstallerLogLevel.Info, 20));
        Assert.Equal(4, lines.Count);

        // (retrying)... must not coalesce with numeric download lines
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web (retrying)...", InstallerLogLevel.Warning, 21));
        Assert.Equal(5, lines.Count);
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web (50 KB)...", InstallerLogLevel.Info, 25));
        Assert.Equal(6, lines.Count);

        // No parentheses appends normally
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Release Delivery", "Downloading NightCodeForge-Web...", InstallerLogLevel.Info, 30));
        Assert.Equal(7, lines.Count);

        // Prefix collision (component name substring) must not overwrite
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Release Delivery", "Downloading Foo (10 KB)...", InstallerLogLevel.Info, 35));
        ProgressLogHelper.AppendOrCoalesce(lines, new InstallerProgressEvent("Release Delivery", "Downloading FooBar (10 KB)...", InstallerLogLevel.Info, 40));
        Assert.Equal(9, lines.Count);
    }
}
