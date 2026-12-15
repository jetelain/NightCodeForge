namespace NightCodeForge.Installer;

using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Services;

/// <summary>
/// Cohesive group of low-level OS/process/HTTP abstractions used by installer services.
/// </summary>
public sealed record InstallerCoreAbstractions(
    HttpClient HttpClient,
    IPlatformEnvironment Platform,
    IProcessRunner ProcessRunner,
    IProcessControlService ProcessControl,
    IWindowsRegistryAccessor Registry,
    IInstallerSecretStore SecretStore);

/// <summary>
/// Cohesive group of host provisioning, release delivery, and OS integration services.
/// </summary>
public sealed record InstallerProvisioningServices(
    IEnvironmentProvisioner EnvironmentProvisioner,
    ICompanionNuGetProvisioner NuGetProvisioner,
    IInstallationDetector InstallationDetector,
    IOsIntegrationService OsIntegration,
    IReleaseManager ReleaseManager,
    IUninstallService UninstallService);

/// <summary>
/// Cohesive group of AI provider setup services (OllamaRouter handoff/sync and OpenAI-compatible configuration).
/// </summary>
public sealed record InstallerAiProviderServices(
    IOllamaRouterRecommendationSyncService RecommendationSync,
    IOllamaRouterSetupHandoffService SetupHandoff,
    IOpenAiProviderConfigurationService OpenAiProviderConfiguration);

/// <summary>
/// Cohesive group of Maintenance Hub upgrade, host process control, and Forge Doctor services.
/// </summary>
public sealed record InstallerMaintenanceServices(
    IAllComponentUpgradeService UpgradeService,
    IHostAppControlService HostAppControl,
    IForgeDoctorService ForgeDoctor);

/// <summary>
/// Composition root constructing the Native AOT installer core services without reflection-based DI containers.
/// </summary>
public sealed class InstallerServiceContainer : IDisposable
{
    public InstallerServiceContainer(
        InstallerCoreAbstractions abstractions,
        InstallerProvisioningServices provisioning,
        InstallerAiProviderServices aiProviders,
        InstallerMaintenanceServices maintenance)
    {
        ArgumentNullException.ThrowIfNull(abstractions);
        ArgumentNullException.ThrowIfNull(provisioning);
        ArgumentNullException.ThrowIfNull(aiProviders);
        ArgumentNullException.ThrowIfNull(maintenance);

        HttpClient = abstractions.HttpClient;
        Platform = abstractions.Platform;
        ProcessRunner = abstractions.ProcessRunner;
        ProcessControl = abstractions.ProcessControl;
        Registry = abstractions.Registry;
        SecretStore = abstractions.SecretStore;

        EnvironmentProvisioner = provisioning.EnvironmentProvisioner;
        NuGetProvisioner = provisioning.NuGetProvisioner;
        InstallationDetector = provisioning.InstallationDetector;
        OsIntegration = provisioning.OsIntegration;
        ReleaseManager = provisioning.ReleaseManager;
        UninstallService = provisioning.UninstallService;

        OllamaRouterRecommendationSync = aiProviders.RecommendationSync;
        OllamaRouterSetupHandoff = aiProviders.SetupHandoff;
        OpenAiProviderConfiguration = aiProviders.OpenAiProviderConfiguration;

        UpgradeService = maintenance.UpgradeService;
        HostAppControl = maintenance.HostAppControl;
        ForgeDoctor = maintenance.ForgeDoctor;
    }

    public HttpClient HttpClient { get; }
    public IPlatformEnvironment Platform { get; }
    public IProcessRunner ProcessRunner { get; }
    public IProcessControlService ProcessControl { get; }
    public IWindowsRegistryAccessor Registry { get; }
    public IInstallerSecretStore SecretStore { get; }
    public IEnvironmentProvisioner EnvironmentProvisioner { get; }
    public ICompanionNuGetProvisioner NuGetProvisioner { get; }
    public IInstallationDetector InstallationDetector { get; }
    public IOsIntegrationService OsIntegration { get; }
    public IReleaseManager ReleaseManager { get; }
    public IUninstallService UninstallService { get; }
    public IOllamaRouterRecommendationSyncService OllamaRouterRecommendationSync { get; }
    public IOllamaRouterSetupHandoffService OllamaRouterSetupHandoff { get; }
    public IOpenAiProviderConfigurationService OpenAiProviderConfiguration { get; }
    public IAllComponentUpgradeService UpgradeService { get; }
    public IHostAppControlService HostAppControl { get; }
    public IForgeDoctorService ForgeDoctor { get; }

    public static InstallerServiceContainer CreateDefault()
    {
        var httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(InstallerConstants.DefaultHttpTimeoutSeconds)
        };
        var platform = new SystemPlatformEnvironment();
        var processRunner = new SystemProcessRunner();
        var processControl = new SystemProcessControlService();
        var registry = new SystemWindowsRegistryAccessor();
        var secretStore = new KeySharpInstallerSecretStore(platform);
        var abstractions = new InstallerCoreAbstractions(
            httpClient,
            platform,
            processRunner,
            processControl,
            registry,
            secretStore);

        var environmentProvisioner = new EnvironmentProvisioner(platform, processRunner);
        var nuGetProvisioner = new CompanionNuGetProvisioner(platform, processRunner);
        var installationDetector = new InstallationDetector(platform, registry);
        var osIntegration = new OsIntegrationService(platform, registry, processRunner, TimeProvider.System);
        var releaseManager = new ReleaseManager(
            httpClient,
            platform,
            processRunner,
            processControl,
            installationDetector,
            osIntegration);
        var hostAppControl = new HostAppControlService(
            httpClient,
            platform,
            processRunner,
            processControl,
            installationDetector,
            TimeProvider.System);
        var uninstallService = new UninstallService(
            platform,
            processRunner,
            processControl,
            installationDetector,
            nuGetProvisioner,
            osIntegration,
            environmentProvisioner,
            hostAppControl);
        var provisioning = new InstallerProvisioningServices(
            environmentProvisioner,
            nuGetProvisioner,
            installationDetector,
            osIntegration,
            releaseManager,
            uninstallService);

        var recommendationSync = new OllamaRouterRecommendationSyncService(httpClient, installationDetector);
        var setupHandoff = new OllamaRouterSetupHandoffService(
            platform,
            processRunner,
            installationDetector,
            recommendationSync);
        var openAiProviderConfig = new OpenAiProviderConfigurationService(httpClient, installationDetector, secretStore);
        var aiProviders = new InstallerAiProviderServices(recommendationSync, setupHandoff, openAiProviderConfig);

        var upgradeService = new AllComponentUpgradeService(
            installationDetector,
            releaseManager,
            nuGetProvisioner,
            environmentProvisioner,
            platform);
        var forgeDoctor = new ForgeDoctorService(
            httpClient,
            platform,
            environmentProvisioner,
            nuGetProvisioner,
            installationDetector,
            processControl,
            secretStore);
        var maintenance = new InstallerMaintenanceServices(upgradeService, hostAppControl, forgeDoctor);

        return new InstallerServiceContainer(abstractions, provisioning, aiProviders, maintenance);
    }

    public void Dispose()
    {
        HttpClient.Dispose();
    }
}
