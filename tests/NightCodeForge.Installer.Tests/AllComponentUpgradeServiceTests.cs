namespace NightCodeForge.Installer.Tests;

using Moq;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Exceptions;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;

public sealed class AllComponentUpgradeServiceTests
{
    [Theory]
    [InlineData("0.2.0", "0.1.0", true)]
    [InlineData("v1.0.0", "1.0.0-preview.5", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData("0.1.0", "0.2.0", false)]
    [InlineData("0.1.0-preview.12", "0.1.0-preview.9", true)]
    [InlineData("9999999999.0.0", "2.0.0", true)]
    [InlineData("1.0.0-preview.9999999999", "1.0.0-preview.9", true)]
    public void IsVersionNewer_ComparesSemVerCorrectly(string available, string installed, bool expected)
    {
        Assert.Equal(expected, AllComponentUpgradeService.IsVersionNewer(available, installed));
    }

    [Fact]
    public async Task CheckAvailableUpdatesAsync_AirGappedSameVersion_EnablesBundleReinstallAndReportsWarningOnMissingRouter()
    {
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, @"C:\NCF", "1.0.0", true, true, true, true, @"C:\NCF\NightCodeForge.Web.exe"),
            new InstalledComponentInfo(true, @"C:\OR", "1.0.0", false, true, true, true, @"C:\OR\ollamarouter-server.exe"),
            InstallSourceMode.AirGappedBundle,
            @"D:\bundle",
            ["NightCodeForge-Web-win-x64.zip"]);

        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(@"D:\bundle", It.IsAny<string?>())).Returns(discovery);

        var releaseManager = new Mock<IReleaseManager>();
        releaseManager
            .Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComponentReleaseAsset("NightCodeForge-Web", "1.0.0", @"D:\bundle\NightCodeForge-Web-win-x64.zip", null, 100, true));
        releaseManager
            .Setup(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BundleValidationException("OllamaRouter archive missing."));

        var sut = new AllComponentUpgradeService(
            detector.Object,
            releaseManager.Object,
            Mock.Of<ICompanionNuGetProvisioner>(),
            Mock.Of<IEnvironmentProvisioner>(),
            Mock.Of<IPlatformEnvironment>(p => p.Platform == HostPlatformType.Windows));

        var availability = await sut.CheckAvailableUpdatesAsync(
            new InstallSourceOptions(InstallSourceMode.AirGappedBundle, @"D:\bundle"),
            @"C:\NCF",
            cancellationToken: CancellationToken.None);

        Assert.False(availability.IsNightCodeForgeUpdateAvailable);
        Assert.True(availability.CanUpgradeFromBundle);
        Assert.NotNull(availability.ResolutionWarning);
        Assert.Contains("OllamaRouter archive missing", availability.ResolutionWarning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpgradeAllAsync_DeploysWebOllamaRouterAndCompanionToolsWithResolvedWsl()
    {
        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, @"C:\NCF", "0.1.0", true, true, true, true, @"C:\NCF\NightCodeForge.Web.exe"),
            new InstalledComponentInfo(true, @"C:\OR", "0.1.0", false, true, true, true, @"C:\OR\ollamarouter-server.exe"),
            InstallSourceMode.Online,
            null,
            []);

        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "0.2.0", "https://example.com/ncf.zip", null, 100, false);
        var routerAsset = new ComponentReleaseAsset("OllamaRouter", "0.2.0", "https://example.com/or.zip", null, 100, false);

        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(routerAsset);
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(ncfAsset, @"C:\NCF", DesktopShortcutPreference.PreserveExisting, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>(), "Ubuntu-24.04", true))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "0.2.0", @"C:\NCF", true, true, true, true));
        releaseManager.Setup(r => r.DeployOllamaRouterAsync(routerAsset, null, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseDeploymentResult("OllamaRouter", "0.2.0", @"C:\OR", true, false, false, false));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync(InstallerConstants.DefaultWslDistro, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe("Ubuntu-24.04"));

        var nuGetProvisioner = new Mock<ICompanionNuGetProvisioner>();
        nuGetProvisioner.Setup(n => n.ProvisionAllAsync(
                It.IsAny<InstallSourceOptions>(),
                "Ubuntu-24.04",
                It.IsAny<IProgress<InstallerProgressEvent>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CompanionToolInstallOutcome(CompanionToolCatalog.PackageNcf, "Host", ProvisioningStatus.Completed, "0.2.0", "OK")]);

        var sut = new AllComponentUpgradeService(
            detector.Object,
            releaseManager.Object,
            nuGetProvisioner.Object,
            envProvisioner.Object,
            Mock.Of<IPlatformEnvironment>(p => p.Platform == HostPlatformType.Windows));

        var result = await sut.UpgradeAllAsync(
            new InstallSourceOptions(InstallSourceMode.Online, null),
            @"C:\NCF",
            InstallerConstants.DefaultWslDistro,
            DesktopShortcutPreference.PreserveExisting,
            progress: null,
            cancellationToken: CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("0.2.0", result.NightCodeForgeDeployment?.Version);
        Assert.Equal("0.2.0", result.OllamaRouterDeployment?.Version);
        Assert.Single(result.CompanionToolOutcomes);
        nuGetProvisioner.VerifyAll();
    }

    [Fact]
    public async Task UpgradeAllAsync_WhenDeploymentThrows_ReturnsFailureResultAndReportsError()
    {
        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ReleaseDownloadException("GitHub rate limit exceeded"));

        var sut = new AllComponentUpgradeService(
            Mock.Of<IInstallationDetector>(),
            releaseManager.Object,
            Mock.Of<ICompanionNuGetProvisioner>(),
            Mock.Of<IEnvironmentProvisioner>(),
            Mock.Of<IPlatformEnvironment>(p => p.Platform == HostPlatformType.Windows));

        var reportedErrors = new List<InstallerProgressEvent>();
        var progress = new TestSyncProgress<InstallerProgressEvent>(e =>
        {
            if (e.Level == InstallerLogLevel.Error)
            {
                reportedErrors.Add(e);
            }
        });

        var result = await sut.UpgradeAllAsync(
            new InstallSourceOptions(InstallSourceMode.Online, null),
            @"C:\NCF",
            InstallerConstants.DefaultWslDistro,
            DesktopShortcutPreference.PreserveExisting,
            progress,
            cancellationToken: CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("GitHub rate limit", result.ErrorMessage, StringComparison.Ordinal);
        Assert.NotEmpty(reportedErrors);
    }

    [Fact]
    public async Task UpgradeAllAsync_DeploysRouterThenToolsThenWeb_AndSkipsMissingRouterInAirGappedBundle()
    {
        var steps = new List<string>();
        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "2.0.0", @"D:\bundle\ncf.zip", null, 100, true);
        var routerAsset = new ComponentReleaseAsset("OllamaRouter", "2.0.0", @"D:\bundle\or.zip", null, 100, true);

        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("resolve-ncf"))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("resolve-router"))
            .ReturnsAsync(routerAsset);
        releaseManager.Setup(r => r.DeployOllamaRouterAsync(routerAsset, null, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("deploy-router"))
            .ReturnsAsync(new ReleaseDeploymentResult("OllamaRouter", "2.0.0", @"C:\OR", true, false, false, false));
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(ncfAsset, @"C:\NCF", DesktopShortcutPreference.PreserveExisting, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), true))
            .Callback(() => steps.Add("deploy-ncf"))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "2.0.0", @"C:\NCF", true, true, true, true));

        var nuGet = new Mock<ICompanionNuGetProvisioner>();
        nuGet.Setup(n => n.ProvisionAllAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<string?>(), It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("provision-tools"))
            .ReturnsAsync([]);

        var discoveryInstalledRouter = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, @"C:\NCF", "1.0.0", false, true, true, true, @"C:\NCF\NightCodeForge.Web.exe"),
            new InstalledComponentInfo(true, @"C:\OR", "1.0.0", false, true, true, true, @"C:\OR\ollamarouter-server.exe"),
            InstallSourceMode.AirGappedBundle,
            @"D:\bundle",
            ["NightCodeForge-Web-win-x64.zip"]);
        var detectorInstalledRouter = new Mock<IInstallationDetector>();
        detectorInstalledRouter.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discoveryInstalledRouter);

        var sut = new AllComponentUpgradeService(
            detectorInstalledRouter.Object,
            releaseManager.Object,
            nuGet.Object,
            Mock.Of<IEnvironmentProvisioner>(e => e.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()) == Task.FromResult(InstallerTestFactory.CreateHealthyWindowsProbe())),
            Mock.Of<IPlatformEnvironment>(p => p.Platform == HostPlatformType.Windows));

        var result = await sut.UpgradeAllAsync(
            new InstallSourceOptions(InstallSourceMode.AirGappedBundle, @"D:\bundle"),
            @"C:\NCF",
            InstallerConstants.DefaultWslDistro,
            DesktopShortcutPreference.PreserveExisting,
            null,
            includeOllamaRouter: false,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(["resolve-ncf", "resolve-router", "deploy-router", "provision-tools", "deploy-ncf"], steps);

        // Air-gapped missing OllamaRouter archive skips router gracefully without failing web/tools upgrade.
        var missingRouterRelease = new Mock<IReleaseManager>();
        missingRouterRelease.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        missingRouterRelease.Setup(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BundleValidationException("No OllamaRouter archive"));
        missingRouterRelease.Setup(r => r.DeployNightCodeForgeAsync(ncfAsset, @"C:\NCF", DesktopShortcutPreference.PreserveExisting, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), true))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "2.0.0", @"C:\NCF", true, false, false, false));

        var sut2 = new AllComponentUpgradeService(
            detectorInstalledRouter.Object,
            missingRouterRelease.Object,
            nuGet.Object,
            Mock.Of<IEnvironmentProvisioner>(e => e.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()) == Task.FromResult(InstallerTestFactory.CreateHealthyWindowsProbe())),
            Mock.Of<IPlatformEnvironment>(p => p.Platform == HostPlatformType.Windows));

        var partialResult = await sut2.UpgradeAllAsync(
            new InstallSourceOptions(InstallSourceMode.AirGappedBundle, @"D:\bundle"),
            @"C:\NCF",
            InstallerConstants.DefaultWslDistro,
            DesktopShortcutPreference.PreserveExisting);
        Assert.True(partialResult.Succeeded);
        Assert.Null(partialResult.OllamaRouterDeployment);
        Assert.NotNull(partialResult.NightCodeForgeDeployment);
    }

    [Fact]
    public async Task CheckAvailableUpdatesAsync_AndUpgradeAllAsync_SkipOllamaRouterWhenNotInstalledUnlessOptedIn()
    {
        var notInstalledDiscovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, @"C:\NCF", "1.0.0", false, true, true, true, @"C:\NCF\NightCodeForge.Web.exe"),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);

        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(notInstalledDiscovery);

        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "1.0.0", "https://example.com/ncf.zip", null, 100, false);
        var routerAsset = new ComponentReleaseAsset("OllamaRouter", "2.0.0", "https://example.com/or.zip", null, 100, false);

        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(routerAsset);
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(ncfAsset, @"C:\NCF", DesktopShortcutPreference.PreserveExisting, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), true))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "1.0.0", @"C:\NCF", true, false, false, false));
        releaseManager.Setup(r => r.DeployOllamaRouterAsync(routerAsset, null, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseDeploymentResult("OllamaRouter", "2.0.0", @"C:\OR", false, false, false, false));

        var sut = new AllComponentUpgradeService(
            detector.Object,
            releaseManager.Object,
            Mock.Of<ICompanionNuGetProvisioner>(),
            Mock.Of<IEnvironmentProvisioner>(e => e.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()) == Task.FromResult(InstallerTestFactory.CreateHealthyWindowsProbe())),
            Mock.Of<IPlatformEnvironment>(p => p.Platform == HostPlatformType.Windows));

        var source = new InstallSourceOptions(InstallSourceMode.Online, null);

        // Default (includeOllamaRouter: false): must NOT resolve or deploy OllamaRouter
        var availabilitySkipped = await sut.CheckAvailableUpdatesAsync(source, @"C:\NCF", includeOllamaRouter: false, CancellationToken.None);
        Assert.False(availabilitySkipped.IsOllamaRouterUpdateAvailable);
        Assert.Null(availabilitySkipped.OllamaRouterRelease);
        Assert.Null(availabilitySkipped.ResolutionWarning);
        releaseManager.Verify(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()), Times.Never);

        var upgradeSkipped = await sut.UpgradeAllAsync(source, @"C:\NCF", InstallerConstants.DefaultWslDistro, DesktopShortcutPreference.PreserveExisting, progress: null, includeOllamaRouter: false, CancellationToken.None);
        Assert.True(upgradeSkipped.Succeeded);
        Assert.Null(upgradeSkipped.OllamaRouterDeployment);
        releaseManager.Verify(r => r.DeployOllamaRouterAsync(It.IsAny<ComponentReleaseAsset>(), It.IsAny<string?>(), It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Never);

        // Opt-in (includeOllamaRouter: true): resolves and deploys OllamaRouter
        var availabilityIncluded = await sut.CheckAvailableUpdatesAsync(source, @"C:\NCF", includeOllamaRouter: true, CancellationToken.None);
        Assert.True(availabilityIncluded.IsOllamaRouterUpdateAvailable);
        Assert.Equal("2.0.0", availabilityIncluded.OllamaRouterRelease?.Version);

        var upgradeIncluded = await sut.UpgradeAllAsync(source, @"C:\NCF", InstallerConstants.DefaultWslDistro, DesktopShortcutPreference.PreserveExisting, progress: null, includeOllamaRouter: true, CancellationToken.None);
        Assert.True(upgradeIncluded.Succeeded);
        Assert.Equal("2.0.0", upgradeIncluded.OllamaRouterDeployment?.Version);
        releaseManager.Verify(r => r.DeployOllamaRouterAsync(routerAsset, null, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CheckAvailableUpdatesAsync_AndUpgradeAllAsync_AirGappedBundleWithoutRouter_SkipsRouterResolutionAndEmitsNoWarning()
    {
        var notInstalledDiscovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, @"C:\NCF", "1.0.0", false, true, true, true, @"C:\NCF\NightCodeForge.Web.exe"),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.AirGappedBundle,
            @"D:\bundle",
            ["NightCodeForge-Web-win-x64.zip"]);

        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(notInstalledDiscovery);

        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "2.0.0", @"D:\bundle\NightCodeForge-Web-win-x64.zip", null, 100, true);
        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BundleValidationException("OllamaRouter missing from bundle"));
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(ncfAsset, @"C:\NCF", DesktopShortcutPreference.PreserveExisting, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), true))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "2.0.0", @"C:\NCF", true, false, false, false));

        var sut = new AllComponentUpgradeService(
            detector.Object,
            releaseManager.Object,
            Mock.Of<ICompanionNuGetProvisioner>(),
            Mock.Of<IEnvironmentProvisioner>(e => e.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()) == Task.FromResult(InstallerTestFactory.CreateHealthyWindowsProbe())),
            Mock.Of<IPlatformEnvironment>(p => p.Platform == HostPlatformType.Windows));

        var bundleSource = new InstallSourceOptions(InstallSourceMode.AirGappedBundle, @"D:\bundle");

        var availability = await sut.CheckAvailableUpdatesAsync(bundleSource, @"C:\NCF", includeOllamaRouter: false, CancellationToken.None);
        Assert.True(availability.CanUpgradeFromBundle);
        Assert.False(availability.IsOllamaRouterUpdateAvailable);
        Assert.Null(availability.OllamaRouterRelease);
        Assert.Null(availability.ResolutionWarning);

        var upgradeResult = await sut.UpgradeAllAsync(bundleSource, @"C:\NCF", InstallerConstants.DefaultWslDistro, DesktopShortcutPreference.PreserveExisting, progress: null, includeOllamaRouter: false, CancellationToken.None);
        Assert.True(upgradeResult.Succeeded);
        Assert.Null(upgradeResult.OllamaRouterDeployment);
        releaseManager.Verify(r => r.ResolveLatestOllamaRouterReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpgradeAllAsync_WhenWslDistroOmitted_UsesConfiguredDefaultWslDistributionFromConfigJson()
    {
        using var workspace = new TempTestWorkspace();
        var installDir = workspace.CreateSubdirectory("ncf-custom-wsl");
        var configDir = Directory.CreateDirectory(Path.Combine(installDir, InstallerConstants.ConfigDirectoryName)).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(configDir, InstallerConstants.UserConfigFileName),
            """{"ExecutionEnvironment":{"DefaultWslDistribution":"Debian"}}""");

        var discovery = new InstallationDiscoveryResult(
            new InstalledComponentInfo(true, installDir, "1.0.0", false, true, true, true, Path.Combine(installDir, "NightCodeForge.Web.exe")),
            new InstalledComponentInfo(false, string.Empty, null, false, false, false, false, null),
            InstallSourceMode.Online,
            null,
            []);
        var detector = new Mock<IInstallationDetector>();
        detector.Setup(d => d.Detect(It.IsAny<string?>(), It.IsAny<string?>())).Returns(discovery);

        var ncfAsset = new ComponentReleaseAsset("NightCodeForge-Web", "2.0.0", "https://example.com/ncf.zip", null, 100, false);
        var releaseManager = new Mock<IReleaseManager>();
        releaseManager.Setup(r => r.ResolveLatestNightCodeForgeReleaseAsync(It.IsAny<InstallSourceOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ncfAsset);
        releaseManager.Setup(r => r.DeployNightCodeForgeAsync(ncfAsset, installDir, DesktopShortcutPreference.PreserveExisting, It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>(), "Debian", true))
            .ReturnsAsync(new ReleaseDeploymentResult("NightCodeForge-Web", "2.0.0", installDir, true, false, false, false));

        var envProvisioner = new Mock<IEnvironmentProvisioner>();
        envProvisioner.Setup(e => e.ProbeAsync("Debian", It.IsAny<CancellationToken>()))
            .ReturnsAsync(InstallerTestFactory.CreateHealthyWindowsProbe("Debian"));

        var nuGet = new Mock<ICompanionNuGetProvisioner>();
        nuGet.Setup(n => n.ProvisionAllAsync(It.IsAny<InstallSourceOptions>(), "Debian", It.IsAny<IProgress<InstallerProgressEvent>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var sut = new AllComponentUpgradeService(
            detector.Object,
            releaseManager.Object,
            nuGet.Object,
            envProvisioner.Object,
            Mock.Of<IPlatformEnvironment>(p => p.Platform == HostPlatformType.Windows));

        var result = await sut.UpgradeAllAsync(
            new InstallSourceOptions(InstallSourceMode.Online, null),
            installDir,
            wslDistroName: null,
            DesktopShortcutPreference.PreserveExisting);

        Assert.True(result.Succeeded);
        envProvisioner.Verify(e => e.ProbeAsync("Debian", It.IsAny<CancellationToken>()), Times.Once);
        releaseManager.Verify(r => r.DeployNightCodeForgeAsync(
            ncfAsset,
            installDir,
            DesktopShortcutPreference.PreserveExisting,
            It.IsAny<IProgress<InstallerProgressEvent>?>(),
            It.IsAny<CancellationToken>(),
            "Debian",
            true), Times.Once);
    }

    private sealed class TestSyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
