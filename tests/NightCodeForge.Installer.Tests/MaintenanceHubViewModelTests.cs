namespace NightCodeForge.Installer.Tests;

using System.Globalization;
using Moq;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;
using NightCodeForge.Installer.ViewModels;

public sealed class MaintenanceHubViewModelTests
{
    private static InstallationDiscoveryResult CreateInstalledDiscovery(bool isLegacy = true) =>
        new(
            new InstalledComponentInfo(true, @"C:\NCF", "0.9.0", isLegacy, true, true, true, @"C:\NCF\NightCodeForge.Web.exe"),
            new InstalledComponentInfo(true, @"C:\OR", "0.9.0", false, true, true, true, @"C:\OR\ollamarouter-server.exe"),
            InstallSourceMode.Online,
            null,
            []);

    [Fact]
    public async Task MaintenanceHub_RefreshUpgradeDoctorAndModeTransitions_WorkEndToEnd()
    {
        var discovery = CreateInstalledDiscovery(isLegacy: true);
        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe());

        var toolStatuses = CompanionToolCatalog.All
            .Select(s => new CompanionToolStatus(s, true, "0.9.0", s.InstallInWsl, s.InstallInWsl ? "0.9.0" : null))
            .ToList();
        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProbeToolsAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(toolStatuses);
        nuGetProvisioner.Setup(n => n.ProvisionAllAsync(
                It.IsAny<InstallSourceOptions>(),
                InstallerConstants.DefaultWslDistro,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CompanionToolInstallOutcome(CompanionToolCatalog.PackageNcf, "Host", ProvisioningStatus.Completed, "1.0.0", "OK")]);

        var availability = new UpgradeAvailabilityResult(
            discovery,
            new InstallSourceOptions(InstallSourceMode.Online, null),
            new ComponentReleaseAsset("NightCodeForge-Web", "1.0.0", "https://example.com/ncf.zip", null, 100, false),
            new ComponentReleaseAsset("OllamaRouter", "1.0.0", "https://example.com/or.zip", null, 100, false),
            IsNightCodeForgeUpdateAvailable: true,
            IsOllamaRouterUpdateAvailable: true,
            CanUpgradeFromBundle: false,
            ResolutionWarning: null);

        var upgradeService = new Mock<IAllComponentUpgradeService>();
        upgradeService.Setup(u => u.CheckAvailableUpdatesAsync(It.IsAny<InstallSourceOptions>(), @"C:\NCF", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(availability);
        upgradeService.Setup(u => u.UpgradeAllAsync(
                It.IsAny<InstallSourceOptions>(),
                @"C:\NCF",
                InstallerConstants.DefaultWslDistro,
                DesktopShortcutPreference.PreserveExisting,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AllComponentUpgradeResult(
                true,
                new ReleaseDeploymentResult("NightCodeForge-Web", "1.0.0", @"C:\NCF", true, true, true, true),
                new ReleaseDeploymentResult("OllamaRouter", "1.0.0", @"C:\OR", true, false, false, false),
                [],
                null));

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(@"C:\NCF")).Returns("http://localhost:5270");
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(false);
        hostControl.Setup(h => h.StartWebServerAsync(@"C:\NCF", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.Ready, "http://localhost:5270", null));
        hostControl.Setup(h => h.StopWebServerAsync(@"C:\NCF", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.OpenWebUiInBrowserAsync("http://localhost:5270", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.OpenCliTerminalAsync(@"C:\NCF", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.OpenOllamaRouterAppAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.LaunchNightCodeAssayAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var doctor = new Mock<IForgeDoctorService>();
        doctor.Setup(d => d.RunDiagnosticsAsync(@"C:\NCF", InstallerConstants.DefaultWslDistro, InstallerConstants.DefaultOllamaRouterEndpoint, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeDoctorReport(
                DateTimeOffset.UtcNow,
                [new ForgeDoctorCheckItem(InstallerConstants.DoctorCheckWsl2, DoctorCheckStatus.Pass, "OK", null)],
                PassedCount: 1,
                WarningCount: 0,
                FailedCount: 0));

        var handoff = new Mock<IOllamaRouterSetupHandoffService>();
        handoff.Setup(h => h.RunSetupWizardAndSyncAsync(
                @"C:\NCF",
                InstallerConstants.DefaultOllamaRouterEndpoint,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OllamaRouterWizardHandoffResult(
                true,
                0,
                null,
                new RouterRoleRecommendationsSummary("OllamaRouter", InstallerConstants.DefaultOllamaRouterEndpoint, "qwen3.8:27b", "qwen3.8:27b", "qwen3.8:27b", 262144, null, @"C:\NCF\config\config.json", [])));

        using var container = InstallerTestFactory.CreateContainer(
            environmentProvisioner: envProvisioner.Object,
            nuGetProvisioner: nuGetProvisioner.Object,
            installationDetector: detector.Object,
            setupHandoff: handoff.Object,
            upgradeService: upgradeService.Object,
            hostAppControl: hostControl.Object,
            forgeDoctor: doctor.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["upgrade"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        Assert.Equal(InstallerUiMode.MaintenanceHub, mainVm.CurrentMode);
        Assert.True(hub.AutoFocusUpgradeBanner);
        Assert.True(hub.IsLegacyPublishInstall);

        await mainVm.InitializeAsync();
        Assert.Equal("v0.9.0", hub.InstalledVersion);
        Assert.Equal("v1.0.0", hub.AvailableVersion);
        Assert.Equal(MaintenanceHubViewModel.OnlineUpgradeLabel, hub.UpgradeButtonLabel);
        Assert.True(hub.CanExecuteUpgrade);
        Assert.Equal(5, hub.CompanionTools.Count);

        // Quick actions
        await hub.StartServerCommand.ExecuteAsync(null);
        Assert.True(hub.IsWebServerRunning);
        await hub.OpenWebUiCommand.ExecuteAsync(null);
        await hub.OpenCliTerminalCommand.ExecuteAsync(null);
        await hub.StopServerCommand.ExecuteAsync(null);
        Assert.False(hub.IsWebServerRunning);

        // 1-Click All-Component Upgrade
        await hub.UpgradeAllCommand.ExecuteAsync(null);
        upgradeService.Verify(u => u.UpgradeAllAsync(
            It.Is<InstallSourceOptions>(s => s.Mode == InstallSourceMode.Online),
            @"C:\NCF",
            InstallerConstants.DefaultWslDistro,
            DesktopShortcutPreference.PreserveExisting,
            It.IsAny<IProgress<InstallerProgressEvent>?>(),
            false,
            It.IsAny<CancellationToken>()), Times.Once);

        // Companion tools & OllamaRouter actions
        await hub.UpdateAllToolsCommand.ExecuteAsync(null);
        await hub.LaunchNightCodeAssayCommand.ExecuteAsync(null);
        await hub.OpenOllamaRouterAppCommand.ExecuteAsync(null);
        await hub.RunOllamaRouterWizardCommand.ExecuteAsync(null);
        Assert.Contains("qwen3.8:27b", hub.LastSyncedModelsSummary, StringComparison.Ordinal);

        // Forge Doctor
        await hub.RunForgeDoctorCommand.ExecuteAsync(null);
        Assert.True(hub.HasDoctorReport);
        Assert.Single(hub.DoctorChecks);
        Assert.Contains("1 passed", hub.DoctorSummaryText, StringComparison.Ordinal);

        // Mode transitions: Hub -> Uninstaller -> Hub -> Upgrade Wizard
        hub.OpenUninstallerCommand.Execute(null);
        Assert.Equal(InstallerUiMode.InteractiveUninstaller, mainVm.CurrentMode);
        mainVm.Uninstaller.CancelCommand.Execute(null);
        Assert.Equal(InstallerUiMode.MaintenanceHub, mainVm.CurrentMode);

        hub.RerunSetupWizardCommand.Execute(null);
        Assert.Equal(InstallerUiMode.OobeWizard, mainVm.CurrentMode);
        Assert.True(mainVm.Wizard.Step1.IsUpgradeMode);
    }

    [Fact]
    public async Task MaintenanceHub_AirGappedLocalBundleSwitch_EnablesBundleUpgradeButton()
    {
        using var workspace = new TempTestWorkspace();
        var bundleDir = workspace.CreateSubdirectory("local-bundle");
        await File.WriteAllTextAsync(Path.Combine(bundleDir, "NightCodeForge-Web-win-x64.zip"), "zip");

        var discovery = CreateInstalledDiscovery(isLegacy: false);
        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(@"C:\NCF")).Returns("http://localhost:5270");
        hostControl.Setup(h => h.ScanBundleDirectoryAssets(bundleDir))
            .Returns(["NightCodeForge-Web-win-x64.zip"]);

        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(
                It.Is<InstallSourceOptions>(s => s.Mode == InstallSourceMode.AirGappedBundle && s.BundleDirectory == bundleDir),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComponentReleaseAsset("NightCodeForge-Web", "0.9.0", Path.Combine(bundleDir, "NightCodeForge-Web-win-x64.zip"), null, 100, true));

        var uiHost = new Mock<IInstallerUiHost>();
        uiHost.Setup(u => u.PickBundleFolderAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(bundleDir);

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            releaseManager: releaseManager.Object,
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, uiHost.Object, new ImmediateUiDispatcher());

        await mainVm.MaintenanceHub.BrowseBundleFolderCommand.ExecuteAsync(null);
        Assert.True(mainVm.MaintenanceHub.IsAirGappedSource);
        Assert.Equal(MaintenanceHubViewModel.LocalBundleUpgradeLabel, mainVm.MaintenanceHub.UpgradeButtonLabel);
        Assert.True(mainVm.MaintenanceHub.CanUpgradeFromBundle);
        Assert.True(mainVm.MaintenanceHub.CanExecuteUpgrade);
    }

    [Fact]
    public async Task MaintenanceHub_ExplicitInstallDirPreserved_SourceSwitchClearsStaleUpdates_AndFailedStopKeepsRunningState()
    {
        var explicitDir = OperatingSystem.IsWindows() ? @"C:\CustomNCF" : "/opt/custom-ncf";
        var discovery = CreateInstalledDiscovery(isLegacy: false);
        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComponentReleaseAsset("NightCodeForge-Web", "2.0.0", "https://example.com/ncf.zip", null, 100, false));
        releaseManager.Setup(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComponentReleaseAsset("OllamaRouter", "2.0.0", "https://example.com/or.zip", null, 100, false));

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(It.IsAny<string>())).Returns("http://localhost:5270");
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(true);
        hostControl.Setup(h => h.StopWebServerAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: detector.Object,
            releaseManager: releaseManager.Object,
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["upgrade", "--install-dir", explicitDir]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        await mainVm.InitializeAsync();
        Assert.Equal(explicitDir, hub.InstallDirectory);
        detector.Verify(d => d.Detect(null, explicitDir), Times.AtLeastOnce);
        Assert.True(hub.IsNightCodeForgeUpdateAvailable);
        Assert.True(hub.IsOllamaRouterUpdateAvailable);
        Assert.Equal("v2.0.0", hub.AvailableVersion);
        Assert.True(hub.UpgradeAllCommand.CanExecute(null));

        // Switching Online -> Air-Gapped with empty bundle clears stale updates
        hub.IsAirGappedSource = true;
        Assert.False(hub.IsNightCodeForgeUpdateAvailable);
        Assert.False(hub.IsOllamaRouterUpdateAvailable);
        Assert.False(hub.CanUpgradeFromBundle);
        Assert.Equal("Click Refresh Status to check", hub.AvailableVersion);
        Assert.False(hub.UpgradeAllCommand.CanExecute(null));

        // Failed stop keeps IsWebServerRunning true
        await hub.StopServerCommand.ExecuteAsync(null);
        Assert.True(hub.IsWebServerRunning);
        Assert.Contains("could not be stopped", hub.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MaintenanceHub_StartServerAsync_PollsReadinessAndReportsEarlyExitWithoutMarkingRunning()
    {
        var discovery = CreateInstalledDiscovery(isLegacy: false);
        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(@"C:\NCF")).Returns("http://localhost:5270");
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(false);
        hostControl.Setup(h => h.StartWebServerAsync(@"C:\NCF", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.SetupSequence(h => h.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.ProcessExitedEarly, "http://localhost:5270", "Port 5270 already in use."))
            .ReturnsAsync(new WebServerReadinessResult(
                WebServerReadinessStatus.ProcessExitedEarly,
                "http://localhost:5270",
                "NightCodeForge Web process exited before becoming ready. Inspect logs/ in your install directory for startup errors."));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        await hub.StartServerCommand.ExecuteAsync(null);

        Assert.False(hub.IsWebServerRunning);
        Assert.Equal(InstallerConstants.UiStatusWebStopped, hub.ServerStatusText);
        Assert.Contains("exited before becoming ready", hub.StatusMessage, StringComparison.OrdinalIgnoreCase);

        await hub.StartServerCommand.ExecuteAsync(null);

        Assert.Equal(
            "NightCodeForge Web process exited before becoming ready. Inspect logs/ in your install directory for startup errors.",
            hub.StatusMessage);
        hostControl.Verify(h => h.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task MaintenanceHub_ReadsConfiguredEndpointsForDoctorWizardSync_AndExposesOptionalOllamaRouterToggle()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("hub-cloud-remote");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        var remoteRouter = "http://router-host.internal:22434";
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            $$"""
            {
              "LlmProvider": {
                "ProviderType": "OllamaRouter",
                "Endpoint": "{{remoteRouter}}/"
              }
            }
            """);

        var discoveryWithoutRouter = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var upgradeService = new Mock<IAllComponentUpgradeService>();
        upgradeService.Setup(u => u.CheckAvailableUpdatesAsync(It.IsAny<InstallSourceOptions>(), installDir, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InstallSourceOptions src, string? _, bool includeRouter, CancellationToken _) => new UpgradeAvailabilityResult(
                discoveryWithoutRouter,
                src,
                new ComponentReleaseAsset("NightCodeForge-Web", "1.0.0", "https://example.com/ncf.zip", null, 100, false),
                includeRouter ? new ComponentReleaseAsset("OllamaRouter", "2.0.0", "https://example.com/or.zip", null, 100, false) : null,
                IsNightCodeForgeUpdateAvailable: false,
                IsOllamaRouterUpdateAvailable: includeRouter,
                CanUpgradeFromBundle: false,
                ResolutionWarning: null));
        upgradeService.Setup(u => u.UpgradeAllAsync(
                It.IsAny<InstallSourceOptions>(),
                installDir,
                InstallerConstants.DefaultWslDistro,
                DesktopShortcutPreference.PreserveExisting,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AllComponentUpgradeResult(
                true,
                new ReleaseDeploymentResult("NightCodeForge-Web", "1.0.0", installDir, true, false, false, false),
                new ReleaseDeploymentResult("OllamaRouter", "2.0.0", @"C:\OR", false, false, false, false),
                [],
                null));

        var doctor = new Mock<IForgeDoctorService>();
        doctor.Setup(d => d.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, remoteRouter, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeDoctorReport(
                DateTimeOffset.UtcNow,
                [new ForgeDoctorCheckItem(InstallerConstants.DoctorCheckOllamaRouter, DoctorCheckStatus.Skipped, "Not applicable", null)],
                PassedCount: 5,
                WarningCount: 0,
                FailedCount: 0,
                SkippedCount: 1));

        var handoff = new Mock<IOllamaRouterSetupHandoffService>();
        handoff.Setup(h => h.RunSetupWizardAndSyncAsync(installDir, remoteRouter, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OllamaRouterWizardHandoffResult(
                true,
                0,
                null,
                new RouterRoleRecommendationsSummary("OllamaRouter", remoteRouter, "arch", "coder", "def", 131072, null, Path.Combine(configDir, "config.json"), [])));

        var sync = new Mock<IOllamaRouterRecommendationSyncService>();
        sync.Setup(s => s.SyncRecommendationsToConfigAsync(installDir, remoteRouter, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterRoleRecommendationsSummary("OllamaRouter", remoteRouter, "arch", "coder", "def", 131072, null, Path.Combine(configDir, "config.json"), []));

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(installDir)).Returns("http://localhost:5270");

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discoveryWithoutRouter),
            setupHandoff: handoff.Object,
            recommendationSync: sync.Object,
            upgradeService: upgradeService.Object,
            hostAppControl: hostControl.Object,
            forgeDoctor: doctor.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discoveryWithoutRouter, ["--install-dir", installDir]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        await mainVm.InitializeAsync();

        // OllamaRouter not installed -> toggle visible, unchecked by default, upgrade disabled since NCF is up to date
        Assert.True(hub.ShowInstallOllamaRouterOption);
        Assert.False(hub.IncludeOllamaRouterInUpgrade);
        Assert.False(hub.CanExecuteUpgrade);

        // Opt-in enables upgrade and updates summary text
        hub.IncludeOllamaRouterInUpgrade = true;
        Assert.True(hub.CanExecuteUpgrade);
        Assert.Contains("OllamaRouter", hub.UpgradeSummaryText, StringComparison.OrdinalIgnoreCase);

        await hub.UpgradeAllCommand.ExecuteAsync(null);
        upgradeService.Verify(u => u.UpgradeAllAsync(
            It.IsAny<InstallSourceOptions>(),
            installDir,
            InstallerConstants.DefaultWslDistro,
            DesktopShortcutPreference.PreserveExisting,
            It.IsAny<IProgress<InstallerProgressEvent>?>(),
            true,
            It.IsAny<CancellationToken>()), Times.Once);

        // Wizard, Sync, and Doctor use configured remote endpoint (never hardcoded localhost:11434)
        await hub.RunOllamaRouterWizardCommand.ExecuteAsync(null);
        await hub.SyncRecommendationsCommand.ExecuteAsync(null);
        await hub.RunForgeDoctorCommand.ExecuteAsync(null);

        handoff.Verify(h => h.RunSetupWizardAndSyncAsync(installDir, remoteRouter, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Once);
        sync.Verify(s => s.SyncRecommendationsToConfigAsync(installDir, remoteRouter, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Once);
        doctor.Verify(d => d.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, remoteRouter, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("1 skipped", hub.DoctorSummaryText, StringComparison.Ordinal);

        // Switching config to OpenAiCompatible -> Doctor passes null endpoint override AND disables OllamaRouter actions
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """
            {
              "LlmProvider": {
                "ProviderType": "OpenAiCompatible",
                "Endpoint": "http://stale:11434",
                "OpenAiCompatible": { "Endpoint": "https://api.openai.com/v1" }
              }
            }
            """);
        doctor.Setup(d => d.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeDoctorReport(DateTimeOffset.UtcNow, [], 5, 0, 0, 1));
        await hub.RunForgeDoctorCommand.ExecuteAsync(null);
        doctor.Verify(d => d.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, null, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(hub.IsOllamaRouterProviderConfigured);
        Assert.False(hub.CanRunOllamaRouterActions);
        Assert.False(hub.RunOllamaRouterWizardCommand.CanExecute(null));
        Assert.False(hub.SyncRecommendationsCommand.CanExecute(null));

        await hub.RunOllamaRouterWizardCommand.ExecuteAsync(null);
        await hub.SyncRecommendationsCommand.ExecuteAsync(null);
        handoff.Verify(h => h.RunSetupWizardAndSyncAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Once);
        sync.Verify(s => s.SyncRecommendationsToConfigAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MaintenanceHub_TogglingIncludeOllamaRouterAfterRefresh_AvoidsMisleadingMissingOrUnknownSummaries()
    {
        var installDir = OperatingSystem.IsWindows() ? @"C:\NCF" : "/opt/ncf";
        var bundleDir = OperatingSystem.IsWindows() ? @"D:\bundle" : "/opt/bundle";
        var webExe = Path.Combine(installDir, "NightCodeForge.Web.exe");
        var bundleZip = Path.Combine(bundleDir, "ncf.zip");

        var discoveryWithoutRouter = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, webExe),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.AirGappedBundle,
            bundleDir,
            ["NightCodeForge-Web-win-x64.zip"]);

        var upgradeService = new Mock<IAllComponentUpgradeService>();
        upgradeService.Setup(u => u.CheckAvailableUpdatesAsync(It.IsAny<InstallSourceOptions>(), installDir, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InstallSourceOptions src, string? _, bool includeRouter, CancellationToken _) => new UpgradeAvailabilityResult(
                discoveryWithoutRouter,
                src,
                new ComponentReleaseAsset("NightCodeForge-Web", "2.0.0", bundleZip, null, 100, true),
                OllamaRouterRelease: null,
                IsNightCodeForgeUpdateAvailable: src.Mode == InstallSourceMode.Online,
                IsOllamaRouterUpdateAvailable: false,
                CanUpgradeFromBundle: src.Mode == InstallSourceMode.AirGappedBundle,
                ResolutionWarning: null));

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(installDir)).Returns("http://localhost:5270");
        hostControl.Setup(h => h.ScanBundleDirectoryAssets(bundleDir)).Returns(["NightCodeForge-Web-win-x64.zip"]);

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discoveryWithoutRouter),
            upgradeService: upgradeService.Object,
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discoveryWithoutRouter, ["--install-dir", installDir]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;
        Assert.Equal(InstallerUiMode.MaintenanceHub, mainVm.CurrentMode);

        // Air-Gapped Bundle mode: initial refresh skips OllamaRouter (OllamaRouterRelease is null)
        await mainVm.InitializeAsync();
        Assert.Contains("OllamaRouter skipped", hub.UpgradeSummaryText, StringComparison.Ordinal);

        // Toggling opt-in AFTER a skipped refresh must NOT say "vmissing"
        hub.IncludeOllamaRouterInUpgrade = true;
        Assert.DoesNotContain("vmissing", hub.UpgradeSummaryText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("opted in", hub.UpgradeSummaryText, StringComparison.OrdinalIgnoreCase);

        // Refreshing while opted in and OllamaRouterRelease still null DOES report "vmissing"
        await hub.RefreshAllCommand.ExecuteAsync(null);
        Assert.Contains("vmissing", hub.UpgradeSummaryText, StringComparison.OrdinalIgnoreCase);

        // Online mode with NCF update available and OllamaRouterRelease == null: toggling opt-in must NOT say "Unknown"
        hub.IncludeOllamaRouterInUpgrade = false;
        hub.IsOnlineSource = true;
        await hub.RefreshAllCommand.ExecuteAsync(null);
        hub.IncludeOllamaRouterInUpgrade = true;
        Assert.DoesNotContain("Unknown", hub.UpgradeSummaryText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("opted in", hub.UpgradeSummaryText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MaintenanceHub_UpgradeAllAsync_WhenOllamaRouterNotInstalledAndNotOptedIn_OmitsOllamaRouterFromStatusMessage()
    {
        var installDir = OperatingSystem.IsWindows() ? @"C:\NCF" : "/opt/ncf";
        var webExe = Path.Combine(installDir, "NightCodeForge.Web.exe");

        var discoveryWithoutRouter = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, webExe),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var availability = new UpgradeAvailabilityResult(
            discoveryWithoutRouter,
            new InstallSourceOptions(InstallSourceMode.Online, null),
            new ComponentReleaseAsset("NightCodeForge-Web", "2.0.0", "https://example.com/ncf.zip", null, 100, false),
            null,
            IsNightCodeForgeUpdateAvailable: true,
            IsOllamaRouterUpdateAvailable: false,
            CanUpgradeFromBundle: false,
            ResolutionWarning: null);

        var observedStatuses = new List<string>();
        var upgradeService = new Mock<IAllComponentUpgradeService>();
        upgradeService.Setup(u => u.CheckAvailableUpdatesAsync(It.IsAny<InstallSourceOptions>(), installDir, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(availability);
        upgradeService.Setup(u => u.UpgradeAllAsync(
                It.IsAny<InstallSourceOptions>(),
                installDir,
                InstallerConstants.DefaultWslDistro,
                DesktopShortcutPreference.PreserveExisting,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AllComponentUpgradeResult(
                false,
                null,
                null,
                [],
                "Stopped early"));

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(installDir)).Returns("http://localhost:5270");

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discoveryWithoutRouter),
            upgradeService: upgradeService.Object,
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discoveryWithoutRouter, ["--install-dir", installDir]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;
        Assert.Equal(InstallerUiMode.MaintenanceHub, mainVm.CurrentMode);
        hub.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MaintenanceHubViewModel.StatusMessage))
            {
                observedStatuses.Add(hub.StatusMessage);
            }
        };

        await mainVm.InitializeAsync();
        await hub.UpgradeAllCommand.ExecuteAsync(null);

        Assert.Contains(observedStatuses, s => s.Contains("Upgrading NightCodeForge and companion NuGet tools", StringComparison.Ordinal));
        Assert.DoesNotContain(observedStatuses, s => s.Contains("Upgrading NightCodeForge, OllamaRouter", StringComparison.Ordinal));
        upgradeService.Verify(u => u.UpgradeAllAsync(
            It.IsAny<InstallSourceOptions>(),
            installDir,
            InstallerConstants.DefaultWslDistro,
            DesktopShortcutPreference.PreserveExisting,
            It.IsAny<IProgress<InstallerProgressEvent>?>(),
            false,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MaintenanceHub_DynamicWslDistroDynamicPortAndStandaloneOllamaGuard_WorkAsSpecified()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-hub-1189");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        var userConfigPath = Path.Combine(configDir, InstallerConstants.UserConfigFileName);

        await File.WriteAllTextAsync(
            userConfigPath,
            """
            {
              "Urls": "http://localhost:5280",
              "ExecutionEnvironment": { "DefaultWslDistribution": "Ubuntu-24.04" },
              "LlmProvider": { "ProviderType": "Ollama", "Endpoint": "http://localhost:11434" }
            }
            """);

        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(installDir)).Returns("http://localhost:5280");
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(true);
        hostControl.Setup(h => h.StartWebServerAsync(installDir, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.WaitForWebServerReadyAsync("http://localhost:5280", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.Ready, "http://localhost:5280", null));

        var handoff = new Mock<IOllamaRouterSetupHandoffService>();
        var sync = new Mock<IOllamaRouterRecommendationSyncService>();
        var upgrade = new Mock<IAllComponentUpgradeService>();
        upgrade.Setup(u => u.CheckAvailableUpdatesAsync(It.IsAny<InstallSourceOptions>(), installDir, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpgradeAvailabilityResult(
                discovery,
                new InstallSourceOptions(InstallSourceMode.Online, null),
                new ComponentReleaseAsset("NightCodeForge-Web", "1.1.0", "https://example.com/ncf.zip", null, 100, false),
                null,
                true,
                false,
                false,
                null));
        upgrade.Setup(u => u.UpgradeAllAsync(
                It.IsAny<InstallSourceOptions>(),
                installDir,
                "Ubuntu-24.04",
                DesktopShortcutPreference.PreserveExisting,
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AllComponentUpgradeResult(
                true,
                new ReleaseDeploymentResult("NightCodeForge-Web", "1.1.0", installDir, true, false, false, false),
                null,
                [],
                null));

        var doctor = new Mock<IForgeDoctorService>();
        doctor.Setup(d => d.RunDiagnosticsAsync(installDir, "Ubuntu-24.04", InstallerConstants.DefaultOllamaRouterEndpoint, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeDoctorReport(DateTimeOffset.UtcNow, [], 7, 0, 0));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            setupHandoff: handoff.Object,
            recommendationSync: sync.Object,
            upgradeService: upgrade.Object,
            hostAppControl: hostControl.Object,
            forgeDoctor: doctor.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--install-dir", installDir]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        await mainVm.InitializeAsync();
        Assert.Equal(InstallerConstants.FormatUiStatusWebRunning(5280), hub.ServerStatusText);
        Assert.False(hub.IsOllamaRouterProviderConfigured);
        Assert.False(hub.CanRunOllamaRouterActions);

        await hub.RunOllamaRouterWizardCommand.ExecuteAsync(null);
        await hub.SyncRecommendationsCommand.ExecuteAsync(null);
        handoff.Verify(h => h.RunSetupWizardAndSyncAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Never);
        sync.Verify(s => s.SyncRecommendationsToConfigAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Never);

        await hub.UpgradeAllCommand.ExecuteAsync(null);
        upgrade.Verify(u => u.UpgradeAllAsync(
            It.IsAny<InstallSourceOptions>(),
            installDir,
            "Ubuntu-24.04",
            DesktopShortcutPreference.PreserveExisting,
            It.IsAny<IProgress<InstallerProgressEvent>?>(),
            false,
            It.IsAny<CancellationToken>()), Times.Once);

        await hub.RunForgeDoctorCommand.ExecuteAsync(null);
        doctor.Verify(d => d.RunDiagnosticsAsync(installDir, "Ubuntu-24.04", InstallerConstants.DefaultOllamaRouterEndpoint, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MaintenanceHub_SwitchingBackToOllamaRouter_ClearsStaleNonRouterSummaryWithoutOverwritingSyncedSummary()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("hub-provider-switchback");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        var configPath = Path.Combine(configDir, InstallerConstants.UserConfigFileName);
        await File.WriteAllTextAsync(configPath, """{"LlmProvider":{"ProviderType":"OpenAiCompatible"}}""");

        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var sync = new Mock<IOllamaRouterRecommendationSyncService>();
        sync.Setup(s => s.SyncRecommendationsToConfigAsync(installDir, InstallerConstants.DefaultOllamaRouterEndpoint, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RouterRoleRecommendationsSummary(
                "OllamaRouter",
                InstallerConstants.DefaultOllamaRouterEndpoint,
                "qwen3:32b",
                "qwen2.5-coder:32b",
                "qwen3:32b",
                32768,
                null,
                configPath,
                []));
        var doctor = new Mock<IForgeDoctorService>();
        doctor.Setup(d => d.RunDiagnosticsAsync(installDir, InstallerConstants.DefaultWslDistro, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeDoctorReport(DateTimeOffset.UtcNow, [], 7, 0, 0));

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            recommendationSync: sync.Object,
            forgeDoctor: doctor.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--install-dir", installDir]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        Assert.False(hub.CanRunOllamaRouterActions);
        Assert.Contains("disabled to prevent overwriting", hub.LastSyncedModelsSummary, StringComparison.Ordinal);

        await File.WriteAllTextAsync(configPath, """{"LlmProvider":{"ProviderType":"OllamaRouter"}}""");
        await hub.RunForgeDoctorCommand.ExecuteAsync(null);

        Assert.True(hub.IsOllamaRouterProviderConfigured);
        Assert.True(hub.CanRunOllamaRouterActions);
        Assert.DoesNotContain("disabled to prevent overwriting", hub.LastSyncedModelsSummary, StringComparison.Ordinal);
        Assert.Contains("Sync Role Recommendations", hub.LastSyncedModelsSummary, StringComparison.Ordinal);

        // Once real synced model assignments are shown, a subsequent refresh in OllamaRouter mode preserves them.
        await hub.SyncRecommendationsCommand.ExecuteAsync(null);
        Assert.Contains("qwen3:32b", hub.LastSyncedModelsSummary, StringComparison.Ordinal);
        await hub.RunForgeDoctorCommand.ExecuteAsync(null);
        Assert.Contains("qwen3:32b", hub.LastSyncedModelsSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaintenanceHub_StopServerAsync_SetsIsBusyAndGuardsAgainstConcurrentStop()
    {
        var discovery = CreateInstalledDiscovery(isLegacy: false);
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isRunning = true;

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(@"C:\NCF")).Returns("http://localhost:5270");
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(() => isRunning);
        hostControl.Setup(h => h.StopWebServerAsync(@"C:\NCF", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                stopStarted.TrySetResult();
                await releaseStop.Task;
                isRunning = false;
                return true;
            });

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        var firstStopTask = hub.StopServerAsync();
        await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(hub.IsBusy);
        Assert.Contains("Stopping NightCodeForge Web", hub.StatusMessage, StringComparison.Ordinal);

        // Concurrent second call must be ignored while IsBusy == true
        await hub.StopServerAsync();
        hostControl.Verify(h => h.StopWebServerAsync(@"C:\NCF", It.IsAny<CancellationToken>()), Times.Once);

        releaseStop.SetResult();
        await firstStopTask;

        Assert.False(hub.IsBusy);
        Assert.False(hub.IsWebServerRunning);
        Assert.Equal("Stopped NightCodeForge Web server.", hub.StatusMessage);
    }

    [Fact]
    public void MaintenanceHub_ToggleIncludePrerelease_UpdatesSourceOptionsAndResetsStaleAvailability()
    {
        var discovery = CreateInstalledDiscovery(isLegacy: false);
        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery));

        var plan = InstallerTestFactory.CreateStartupPlan(discovery, ["--prerelease"]);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        Assert.True(hub.IncludePrerelease);
        Assert.True(hub.CurrentSourceOptions.IncludePrerelease);

        hub.IsNightCodeForgeUpdateAvailable = true;
        hub.IsOllamaRouterUpdateAvailable = true;

        hub.IncludePrerelease = false;

        Assert.False(hub.CurrentSourceOptions.IncludePrerelease);
        Assert.False(hub.IsNightCodeForgeUpdateAvailable);
        Assert.False(hub.IsOllamaRouterUpdateAvailable);
        Assert.Contains("Source changed", hub.UpgradeSummaryText, StringComparison.Ordinal);

        hub.ApplyWizardConfiguration(
            new InstallSourceOptions(InstallSourceMode.Online, null, IncludePrerelease: true),
            installDirectory: null);
        Assert.True(hub.IncludePrerelease);
        Assert.True(hub.CurrentSourceOptions.IncludePrerelease);
    }

    [Fact]
    public async Task MaintenanceHub_RefreshWithResolutionWarning_DoesNotDuplicateWarningInStatusMessage()
    {
        const string warningText = "No stable release published yet for 'jetelain/NightCodeForge'; enable 'Include pre-release versions' to check beta/RC builds.";
        var discovery = CreateInstalledDiscovery(isLegacy: false);
        var availability = new UpgradeAvailabilityResult(
            discovery,
            new InstallSourceOptions(InstallSourceMode.Online, null),
            NightCodeForgeRelease: null,
            OllamaRouterRelease: null,
            IsNightCodeForgeUpdateAvailable: false,
            IsOllamaRouterUpdateAvailable: false,
            CanUpgradeFromBundle: false,
            ResolutionWarning: warningText);

        var upgradeService = new Mock<IAllComponentUpgradeService>();
        upgradeService.Setup(u => u.CheckAvailableUpdatesAsync(
                It.IsAny<InstallSourceOptions>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(availability);

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            upgradeService: upgradeService.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        await hub.RefreshAllCommand.ExecuteAsync(null);

        Assert.Equal(warningText, hub.UpgradeSummaryText);
        Assert.Equal("Installation status refreshed (update check returned warnings).", hub.StatusMessage);
    }

    [Fact]
    public async Task MaintenanceHub_StartAndStopServerCommands_ReflectRunningAndBusyStates()
    {
        var discovery = CreateInstalledDiscovery(isLegacy: false);
        var running = false;
        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(@"C:\NCF")).Returns("http://localhost:5270");
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(() => running);
        hostControl.Setup(h => h.StartWebServerAsync(@"C:\NCF", It.IsAny<CancellationToken>()))
            .Callback(() => running = true)
            .ReturnsAsync(true);
        hostControl.Setup(h => h.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.Ready, "http://localhost:5270", null));
        hostControl.Setup(h => h.StopWebServerAsync(@"C:\NCF", It.IsAny<CancellationToken>()))
            .Callback(() => running = false)
            .ReturnsAsync(true);

        using var container = InstallerTestFactory.CreateContainer(
            installationDetector: Mock.Of<IInstallationDetector>(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>()) == discovery),
            hostAppControl: hostControl.Object);

        var plan = InstallerTestFactory.CreateStartupPlan(discovery);
        var mainVm = new MainWindowViewModel(container, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher());
        var hub = mainVm.MaintenanceHub;

        Assert.True(hub.CanStartServer);
        Assert.False(hub.CanStopServer);
        Assert.True(hub.StartServerCommand.CanExecute(null));
        Assert.False(hub.StopServerCommand.CanExecute(null));

        await hub.StartServerCommand.ExecuteAsync(null);
        Assert.False(hub.CanStartServer);
        Assert.True(hub.CanStopServer);
        Assert.False(hub.StartServerCommand.CanExecute(null));
        Assert.True(hub.StopServerCommand.CanExecute(null));

        hub.IsBusy = true;
        Assert.False(hub.CanStartServer);
        Assert.False(hub.CanStopServer);
        hub.IsBusy = false;

        await hub.StopServerCommand.ExecuteAsync(null);
        Assert.True(hub.CanStartServer);
        Assert.False(hub.CanStopServer);
    }

    [Fact]
    public void RouterAndSyncedModelDisplays_UseInvariantCultureUnderFrenchLocale()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

            var node = new RouterNodeCeilingSummary("Server", 262144, 131072, 26.24, 98304);
            var role = new RouterRoleAssignmentSummary("architect", "qwen3:32b", 262144, "Arch", [node]);
            var summary = new RouterRoleRecommendationsSummary(
                "OllamaRouter",
                "http://localhost:11434",
                "qwen3:32b",
                "qwen3-coder:30b",
                "qwen3:14b",
                262144,
                null,
                @"C:\NCF\config\config.json",
                [role]);

            Assert.Equal("262,144", node.ContextCeilingDisplay);
            Assert.Equal("26.2", node.TokensPerSecondDisplay);
            Assert.Equal("Recommended Context: 262,144 tokens", role.RecommendedContextDisplay);
            Assert.Equal(
                "Architect: qwen3:32b | Coder: qwen3-coder:30b | Default: qwen3:14b (262,144 ctx)",
                MaintenanceHubViewModel.FormatSyncedModels(summary));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }
}
