namespace NightCodeForge.Installer.Core.Services;

using System.Text.Json;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Exceptions;
using NightCodeForge.Installer.Core.Models;

/// <summary>
/// Resolves update availability (Online or Air-Gapped Local Bundle) and executes atomic 1-click upgrades
/// across NightCodeForge Web, OllamaRouter, and all 5 companion NuGet global tools.
/// </summary>
public sealed class AllComponentUpgradeService : IAllComponentUpgradeService
{
    private const string StepUpgrade = "1-Click Upgrade";
    private const double ProgressOllamaRouterStart = 5.0;
    private const double ProgressOllamaRouterEnd = 35.0;
    private const double ProgressToolsStart = 35.0;
    private const double ProgressToolsEnd = 60.0;
    private const double ProgressNightCodeForgeStart = 60.0;
    private const double ProgressNightCodeForgeEnd = 100.0;

    private readonly IInstallationDetector _installationDetector;
    private readonly IReleaseManager _releaseManager;
    private readonly ICompanionNuGetProvisioner _nuGetProvisioner;
    private readonly IEnvironmentProvisioner _environmentProvisioner;
    private readonly IPlatformEnvironment _platform;

    public AllComponentUpgradeService(
        IInstallationDetector installationDetector,
        IReleaseManager releaseManager,
        ICompanionNuGetProvisioner nuGetProvisioner,
        IEnvironmentProvisioner environmentProvisioner,
        IPlatformEnvironment platform)
    {
        _installationDetector = installationDetector ?? throw new ArgumentNullException(nameof(installationDetector));
        _releaseManager = releaseManager ?? throw new ArgumentNullException(nameof(releaseManager));
        _nuGetProvisioner = nuGetProvisioner ?? throw new ArgumentNullException(nameof(nuGetProvisioner));
        _environmentProvisioner = environmentProvisioner ?? throw new ArgumentNullException(nameof(environmentProvisioner));
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
    }

    public async Task<UpgradeAvailabilityResult> CheckAvailableUpdatesAsync(
        InstallSourceOptions source,
        string? explicitInstallDirectory,
        bool includeOllamaRouter = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var discovery = _installationDetector.Detect(source.BundleDirectory, explicitInstallDirectory);
        var warnings = new List<string>();
        var shouldCheckOllamaRouter = discovery.OllamaRouter.IsInstalled || includeOllamaRouter;

        ComponentReleaseAsset? ncfRelease = null;
        try
        {
            ncfRelease = await _releaseManager.ResolveLatestNightCodeForgeReleaseAsync(source, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            warnings.Add($"NightCodeForge: Timed out checking updates ({ex.Message})");
        }
        catch (Exception ex) when (ex is ReleaseDownloadException or BundleValidationException or HttpRequestException or JsonException)
        {
            warnings.Add($"NightCodeForge: {ex.Message}");
        }

        ComponentReleaseAsset? routerRelease = null;
        if (shouldCheckOllamaRouter)
        {
            try
            {
                routerRelease = await _releaseManager.ResolveLatestOllamaRouterReleaseAsync(source, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                warnings.Add($"OllamaRouter: Timed out checking updates ({ex.Message})");
            }
            catch (Exception ex) when (ex is ReleaseDownloadException or BundleValidationException or HttpRequestException or JsonException)
            {
                warnings.Add($"OllamaRouter: {ex.Message}");
            }
        }

        var installedNcfVersion = ResolveInstalledVersion(discovery.NightCodeForge, explicitInstallDirectory);
        var isNcfUpdateAvailable = ncfRelease is not null &&
                                   (!discovery.NightCodeForge.IsInstalled ||
                                    IsVersionNewer(ncfRelease.Version, installedNcfVersion));

        var isRouterUpdateAvailable = shouldCheckOllamaRouter &&
                                      routerRelease is not null &&
                                      (!discovery.OllamaRouter.IsInstalled ||
                                       IsVersionNewer(routerRelease.Version, discovery.OllamaRouter.Version));

        var canUpgradeFromBundle = source.Mode == InstallSourceMode.AirGappedBundle && ncfRelease is not null;

        return new UpgradeAvailabilityResult(
            Discovery: discovery,
            Source: source,
            NightCodeForgeRelease: ncfRelease,
            OllamaRouterRelease: routerRelease,
            IsNightCodeForgeUpdateAvailable: isNcfUpdateAvailable,
            IsOllamaRouterUpdateAvailable: isRouterUpdateAvailable,
            CanUpgradeFromBundle: canUpgradeFromBundle,
            ResolutionWarning: warnings.Count > 0 ? string.Join(" ", warnings) : null);
    }

    public async Task<AllComponentUpgradeResult> UpgradeAllAsync(
        InstallSourceOptions source,
        string? targetInstallDirectory,
        string? wslDistroName,
        DesktopShortcutPreference desktopShortcutPreference,
        IProgress<InstallerProgressEvent>? progress = null,
        bool includeOllamaRouter = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        ReleaseDeploymentResult? ncfDeployment = null;
        ReleaseDeploymentResult? routerDeployment = null;
        IReadOnlyList<CompanionToolInstallOutcome> toolOutcomes = [];

        try
        {
            var discovery = _installationDetector.Detect(source.BundleDirectory, targetInstallDirectory);
            var effectiveInstallDir = string.IsNullOrWhiteSpace(targetInstallDirectory)
                ? discovery.NightCodeForge.InstallDirectory
                : targetInstallDirectory.Trim();
            var effectiveDistro = InstalledAppConfigReader.ResolveEffectiveWslDistribution(wslDistroName, effectiveInstallDir);
            var shouldUpgradeOllamaRouter = (discovery?.OllamaRouter.IsInstalled ?? false) || includeOllamaRouter;

            Report(progress, "Resolving release packages...", InstallerLogLevel.Info, ProgressOllamaRouterStart);
            var ncfAsset = await _releaseManager.ResolveLatestNightCodeForgeReleaseAsync(source, cancellationToken)
                .ConfigureAwait(false);

            ComponentReleaseAsset? routerAsset = null;
            if (shouldUpgradeOllamaRouter)
            {
                try
                {
                    routerAsset = await _releaseManager.ResolveLatestOllamaRouterReleaseAsync(source, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (BundleValidationException ex) when (source.Mode == InstallSourceMode.AirGappedBundle)
                {
                    Report(
                        progress,
                        $"OllamaRouter package not found in local bundle ({ex.Message}); skipping OllamaRouter upgrade.",
                        InstallerLogLevel.Warning,
                        null);
                }
            }
            else
            {
                Report(
                    progress,
                    "OllamaRouter is not installed and not opted in; skipping OllamaRouter deployment.",
                    InstallerLogLevel.Info,
                    null);
            }

            if (routerAsset is not null)
            {
                Report(progress, "Upgrading OllamaRouter...", InstallerLogLevel.Info, ProgressOllamaRouterStart);
                routerDeployment = await _releaseManager.DeployOllamaRouterAsync(
                    routerAsset,
                    targetInstallDirectory: null,
                    CreateRangeProgress(progress, ProgressOllamaRouterStart, ProgressOllamaRouterEnd),
                    cancellationToken).ConfigureAwait(false);
            }

            string? resolvedWslDistro = null;
            if (_platform.Platform == HostPlatformType.Windows)
            {
                var probe = await _environmentProvisioner.ProbeAsync(effectiveDistro, cancellationToken).ConfigureAwait(false);
                if (probe.WslInstalled && probe.WslDistroInstalled)
                {
                    resolvedWslDistro = probe.ResolvedWslDistroName ?? effectiveDistro;
                }
            }

            Report(progress, "Updating companion NuGet global tools...", InstallerLogLevel.Info, ProgressToolsStart);
            toolOutcomes = await _nuGetProvisioner.ProvisionAllAsync(
                source,
                resolvedWslDistro,
                CreateRangeProgress(progress, ProgressToolsStart, ProgressToolsEnd),
                cancellationToken).ConfigureAwait(false);

            Report(progress, "Upgrading NightCodeForge Web...", InstallerLogLevel.Info, ProgressNightCodeForgeStart);
            ncfDeployment = await _releaseManager.DeployNightCodeForgeAsync(
                ncfAsset,
                targetInstallDirectory,
                desktopShortcutPreference,
                CreateRangeProgress(progress, ProgressNightCodeForgeStart, ProgressNightCodeForgeEnd),
                cancellationToken,
                resolvedWslDistro,
                restartIfPreviouslyRunning: true).ConfigureAwait(false);

            Report(progress, "All components upgraded successfully.", InstallerLogLevel.Info, 100);
            return new AllComponentUpgradeResult(
                Succeeded: true,
                NightCodeForgeDeployment: ncfDeployment,
                OllamaRouterDeployment: routerDeployment,
                CompanionToolOutcomes: toolOutcomes,
                ErrorMessage: null);
        }
        catch (Exception ex) when (
            ex is InstallerException or IOException or UnauthorizedAccessException or HttpRequestException or JsonException ||
            (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            Report(progress, $"Upgrade failed: {ex.Message}", InstallerLogLevel.Error, null);
            return new AllComponentUpgradeResult(
                Succeeded: false,
                NightCodeForgeDeployment: ncfDeployment,
                OllamaRouterDeployment: routerDeployment,
                CompanionToolOutcomes: toolOutcomes,
                ErrorMessage: ex.Message);
        }
    }

    internal static bool IsVersionNewer(string? availableVersion, string? installedVersion) =>
        SemanticVersionComparer.IsNewer(availableVersion, installedVersion);

    private static string? ResolveInstalledVersion(InstalledComponentInfo detected, string? explicitInstallDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitInstallDirectory))
        {
            try
            {
                var versionPath = Path.Combine(explicitInstallDirectory.Trim(), InstallerConstants.VersionFileName);
                if (File.Exists(versionPath))
                {
                    var raw = File.ReadAllText(versionPath).Trim();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        return raw;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Justification: Unreadable or malformed explicit version path falls back to detector result.
                _ = ex;
            }
        }

        return detected.Version;
    }

    private static IProgress<InstallerProgressEvent>? CreateRangeProgress(
        IProgress<InstallerProgressEvent>? outer,
        double startPercent,
        double endPercent) =>
        outer is null ? null : new RangeProgressAdapter(outer, startPercent, endPercent);

    private static void Report(
        IProgress<InstallerProgressEvent>? progress,
        string message,
        InstallerLogLevel level,
        double? percent) =>
        progress?.Report(new InstallerProgressEvent(StepUpgrade, message, level, percent));

    private sealed class RangeProgressAdapter(
        IProgress<InstallerProgressEvent> inner,
        double startPercent,
        double endPercent) : IProgress<InstallerProgressEvent>
    {
        private const double FullPercent = 100.0;

        public void Report(InstallerProgressEvent value)
        {
            var mapped = value.ProgressPercent.HasValue
                ? startPercent + (Math.Clamp(value.ProgressPercent.Value, 0.0, FullPercent) / FullPercent * (endPercent - startPercent))
                : (double?)null;

            inner.Report(value with { ProgressPercent = mapped });
        }
    }
}
