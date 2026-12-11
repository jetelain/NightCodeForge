using Moq;
using NightCodeForge.Installer.Cli;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;
using NightCodeForge.Installer.ViewModels;
using NightCodeForge.Installer.ViewModels.Wizard;

namespace NightCodeForge.Installer.Tests;

public sealed class HandoffInstallerTouchpointsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_installer_handoff_{Guid.NewGuid():N}");

    public HandoffInstallerTouchpointsTests()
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
    public async Task InstalledHandoffStateReader_ReadsStandbyActiveAbsentAndCorruptFailOpen()
    {
        var installDir = Path.Combine(_tempDir, "inst");
        var configDir = Path.Combine(installDir, InstallerConstants.ConfigDirectoryName);
        Directory.CreateDirectory(configDir);

        // Absent -> Active
        var absent = InstalledHandoffStateReader.Read(installDir);
        Assert.False(absent.IsStandby);
        Assert.Equal(InstallerConstants.HandoffStateActive, absent.State);

        // Standby camelCase JSON
        var statePath = Path.Combine(configDir, InstallerConstants.HandoffStateFileName);
        await File.WriteAllTextAsync(statePath, """
            {
              "state": "Standby",
              "handedOffAtUtc": "2026-12-10T14:30:00Z",
              "bundleId": "11111111-1111-1111-1111-111111111111",
              "targetPeerLabel": "julien-laptop",
              "sourceMachineName": "julien-desktop"
            }
            """);
        var standby = InstalledHandoffStateReader.Read(installDir);
        Assert.True(standby.IsStandby);
        Assert.Equal(InstallerConstants.HandoffStateStandby, standby.State);
        Assert.Equal("julien-laptop", standby.TargetPeerLabel);
        Assert.NotNull(standby.HandedOffAtUtc);

        // Active camelCase JSON
        await File.WriteAllTextAsync(statePath, """{"state":"Active"}""");
        var active = InstalledHandoffStateReader.Read(installDir);
        Assert.False(active.IsStandby);
        Assert.Equal(InstallerConstants.HandoffStateActive, active.State);

        // Corrupt JSON -> fails open to Active
        await File.WriteAllTextAsync(statePath, "{ invalid json");
        var corrupt = InstalledHandoffStateReader.Read(installDir);
        Assert.False(corrupt.IsStandby);
        Assert.Equal(InstallerConstants.HandoffStateActive, corrupt.State);
    }

    [Fact]
    public async Task WizardStep5ReadyViewModel_LaunchAndImportHandoff_OpensImportUrl()
    {
        var installDir = Path.Combine(_tempDir, "step5");
        Directory.CreateDirectory(installDir);

        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var cliOptions = new InstallerCliOptions(
            InstallerLaunchMode.Wizard,
            new UninstallOptions(false, false, false, false),
            false,
            null,
            null,
            InstallerConstants.DefaultWslDistro);
        var state = new SetupWizardState(
            new InstallerStartupPlan(
                RunHeadless: false,
                HeadlessAction: InstallerLaunchMode.DefaultAuto,
                InitialUiMode: InstallerUiMode.OobeWizard,
                IsUpgradeWizardMode: false,
                AutoFocusUpgrade: false,
                EffectiveSource: new InstallSourceOptions(InstallSourceMode.Online, null),
                EffectiveInstallDirectory: installDir,
                EffectiveWslDistroName: InstallerConstants.DefaultWslDistro,
                Discovery: discovery,
                CliOptions: cliOptions),
            HostPlatformType.Windows,
            CancellationToken.None);

        var osIntegration = new Mock<IOsIntegrationService>();
        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(false);
        hostControl.Setup(h => h.StartWebServerAsync(installDir, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.GetConfiguredWebUrl(installDir)).Returns("http://localhost:5270");
        hostControl.Setup(h => h.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.Ready, "http://localhost:5270", null));
        hostControl.Setup(h => h.OpenWebUiInBrowserAsync("http://localhost:5270/handoff?tab=import", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var vm = new WizardStep5ReadyViewModel(
            state,
            osIntegration.Object,
            hostControl.Object,
            Mock.Of<IInstallerUiHost>(),
            new ImmediateUiDispatcher(),
            () => { });

        await vm.LaunchNightCodeForgeWebAndImportHandoffCommand.ExecuteAsync(null);

        hostControl.Verify(h => h.StartWebServerAsync(installDir, It.IsAny<CancellationToken>()), Times.Once);
        hostControl.Verify(h => h.OpenWebUiInBrowserAsync("http://localhost:5270/handoff?tab=import", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("/handoff?tab=import", vm.StatusMessage);
    }

    [Fact]
    public async Task MaintenanceHubViewModel_HydratesStandbyBadge_AndOpenHandoffOpensHandoffUrl()
    {
        var installDir = Path.Combine(_tempDir, "hub");
        var configDir = Path.Combine(installDir, InstallerConstants.ConfigDirectoryName);
        Directory.CreateDirectory(configDir);
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.HandoffStateFileName),
            """{"state":"Standby","targetPeerLabel":"laptop-node","handedOffAtUtc":"2026-12-10T15:00:00Z"}""");

        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(installDir)).Returns("http://localhost:5270");
        hostControl.Setup(h => h.OpenWebUiInBrowserAsync("http://localhost:5270/handoff", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using var services = InstallerTestFactory.CreateContainer(hostAppControl: hostControl.Object);
        var cliOptions = new InstallerCliOptions(
            InstallerLaunchMode.Upgrade,
            new UninstallOptions(false, false, false, false),
            false,
            null,
            installDir,
            InstallerConstants.DefaultWslDistro);
        var plan = new InstallerStartupPlan(
            RunHeadless: false,
            HeadlessAction: InstallerLaunchMode.DefaultAuto,
            InitialUiMode: InstallerUiMode.MaintenanceHub,
            IsUpgradeWizardMode: false,
            AutoFocusUpgrade: false,
            EffectiveSource: new InstallSourceOptions(InstallSourceMode.Online, null),
            EffectiveInstallDirectory: installDir,
            EffectiveWslDistroName: InstallerConstants.DefaultWslDistro,
            Discovery: discovery,
            CliOptions: cliOptions);

        var vm = new MaintenanceHubViewModel(
            services,
            plan,
            Mock.Of<IInstallerUiHost>(),
            new ImmediateUiDispatcher(),
            () => { },
            () => { },
            CancellationToken.None);

        Assert.True(vm.IsInstanceInStandby);
        Assert.Contains("Standby", vm.HandoffStatusBadgeText);
        Assert.Contains("laptop-node", vm.HandoffStandbyDetailsText);

        await vm.OpenHandoffCommand.ExecuteAsync(null);
        hostControl.Verify(h => h.OpenWebUiInBrowserAsync("http://localhost:5270/handoff", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void InstallerPreservationConstants_PreserveConfigDirectoryIncludingHandoffStateAndBindings()
    {
        Assert.Contains(InstallerConstants.ConfigDirectoryName, InstallerConstants.NightCodeForgePreservedInstallItems);
        Assert.Contains(InstallerConstants.HandoffStagingDirectoryName, InstallerConstants.NightCodeForgePreservedInstallItems);
        Assert.Contains(InstallerConstants.ExportsDirectoryName, InstallerConstants.NightCodeForgePreservedInstallItems);
        Assert.Contains(InstallerConstants.ConfigDirectoryName, InstallerConstants.NightCodeForgeKeepDataItems);
        Assert.Contains(InstallerConstants.HandoffStagingDirectoryName, InstallerConstants.NightCodeForgeKeepDataItems);
        Assert.Contains(InstallerConstants.ExportsDirectoryName, InstallerConstants.NightCodeForgeKeepDataItems);
    }

    [Fact]
    public async Task InstalledHandoffStateReader_NormalizesNonStandbyStates_AndFailsOpenOnMalformedPaths()
    {
        Assert.Equal(InstallerConstants.HandoffStateActive, InstalledHandoffStateReader.Read(null).State);
        Assert.Equal(InstallerConstants.HandoffStateActive, InstalledHandoffStateReader.Read("   ").State);
        Assert.Equal(InstallerConstants.HandoffStateActive, InstalledHandoffStateReader.Read("C:\\bad\0path").State);

        var installDir = Path.Combine(_tempDir, "reader-edge");
        var configDir = Path.Combine(installDir, InstallerConstants.ConfigDirectoryName);
        Directory.CreateDirectory(configDir);
        var statePath = Path.Combine(configDir, InstallerConstants.HandoffStateFileName);

        await File.WriteAllTextAsync(statePath, "   ");
        Assert.Equal(InstallerConstants.HandoffStateActive, InstalledHandoffStateReader.Read(installDir).State);

        // Active / Transferring must NOT leak leftover peer/timestamp fields
        await File.WriteAllTextAsync(statePath, """{"state":"Transferring","targetPeerLabel":"old-peer","handedOffAtUtc":"2026-12-10T14:00:00Z"}""");
        var transferring = InstalledHandoffStateReader.Read(installDir);
        Assert.False(transferring.IsStandby);
        Assert.Equal(InstallerConstants.HandoffStateActive, transferring.State);
        Assert.Null(transferring.TargetPeerLabel);
        Assert.Null(transferring.HandedOffAtUtc);

        await File.WriteAllTextAsync(statePath, """{"state":"Active","targetPeerLabel":"old-peer","handedOffAtUtc":"2026-12-10T14:00:00Z"}""");
        var active = InstalledHandoffStateReader.Read(installDir);
        Assert.False(active.IsStandby);
        Assert.Null(active.TargetPeerLabel);
        Assert.Null(active.HandedOffAtUtc);
    }

    [Fact]
    public async Task MaintenanceHubViewModel_ApplyWizardConfiguration_AndTrailingSlashUrls_RefreshStandbyAndOpenCleanly()
    {
        var activeDir = Path.Combine(_tempDir, "active-hub");
        var standbyDir = Path.Combine(_tempDir, "standby-hub");
        Directory.CreateDirectory(Path.Combine(activeDir, InstallerConstants.ConfigDirectoryName));
        Directory.CreateDirectory(Path.Combine(standbyDir, InstallerConstants.ConfigDirectoryName));
        await File.WriteAllTextAsync(
            Path.Combine(standbyDir, InstallerConstants.ConfigDirectoryName, InstallerConstants.HandoffStateFileName),
            """{"state":"Standby"}""");

        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, activeDir, "1.0.0", false, true, true, true, Path.Combine(activeDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var hostControl = new Mock<IHostAppControlService>();
        hostControl.Setup(h => h.GetConfiguredWebUrl(It.IsAny<string>())).Returns("http://localhost:5270/ ");
        hostControl.Setup(h => h.WaitForWebServerReadyAsync("http://localhost:5270", It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebServerReadinessResult(WebServerReadinessStatus.Ready, "http://localhost:5270", null));
        hostControl.Setup(h => h.OpenWebUiInBrowserAsync("http://localhost:5270/handoff", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.OpenWebUiInBrowserAsync("http://localhost:5270/handoff?tab=import", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        hostControl.Setup(h => h.IsWebServerRunning()).Returns(true);

        using var services = InstallerTestFactory.CreateContainer(hostAppControl: hostControl.Object);
        var cliOptions = new InstallerCliOptions(InstallerLaunchMode.Upgrade, new UninstallOptions(false, false, false, false), false, null, activeDir, InstallerConstants.DefaultWslDistro);
        var plan = new InstallerStartupPlan(false, InstallerLaunchMode.DefaultAuto, InstallerUiMode.MaintenanceHub, false, false, new InstallSourceOptions(InstallSourceMode.Online, null), activeDir, InstallerConstants.DefaultWslDistro, discovery, cliOptions);

        var vm = new MaintenanceHubViewModel(services, plan, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher(), () => { }, () => { }, CancellationToken.None);
        Assert.False(vm.IsInstanceInStandby);

        vm.ApplyWizardConfiguration(new InstallSourceOptions(InstallSourceMode.Online, null), standbyDir);
        Assert.True(vm.IsInstanceInStandby);
        Assert.Equal(InstallerConstants.UiStatusHandoffStandby, vm.HandoffStatusBadgeText);
        Assert.Contains("another machine", vm.HandoffStandbyDetailsText);

        await vm.OpenHandoffCommand.ExecuteAsync(null);
        hostControl.Verify(h => h.OpenWebUiInBrowserAsync("http://localhost:5270/handoff", It.IsAny<CancellationToken>()), Times.Once);

        // WizardStep5ReadyViewModel with already-running server & trailing slash+whitespace URL
        var wizardState = new SetupWizardState(plan, HostPlatformType.Windows, CancellationToken.None);
        var step5 = new WizardStep5ReadyViewModel(wizardState, Mock.Of<IOsIntegrationService>(), hostControl.Object, Mock.Of<IInstallerUiHost>(), new ImmediateUiDispatcher(), () => { });
        await step5.LaunchNightCodeForgeWebAndImportHandoffCommand.ExecuteAsync(null);
        hostControl.Verify(h => h.StartWebServerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        hostControl.Verify(h => h.OpenWebUiInBrowserAsync("http://localhost:5270/handoff?tab=import", It.IsAny<CancellationToken>()), Times.Once);
    }
}
