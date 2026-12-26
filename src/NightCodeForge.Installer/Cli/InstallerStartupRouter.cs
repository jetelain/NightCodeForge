namespace NightCodeForge.Installer.Cli;

using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;

/// <summary>
/// Resolved startup plan describing whether <c>NightCodeForge.Installer</c> runs headlessly or opens a specific Avalonia UI mode.
/// </summary>
public sealed record InstallerStartupPlan(
    bool RunHeadless,
    InstallerLaunchMode HeadlessAction,
    InstallerUiMode InitialUiMode,
    bool IsUpgradeWizardMode,
    bool AutoFocusUpgrade,
    InstallSourceOptions EffectiveSource,
    string EffectiveInstallDirectory,
    string EffectiveWslDistroName,
    InstallationDiscoveryResult Discovery,
    InstallerCliOptions CliOptions);

/// <summary>
/// Maps parsed CLI flags and detected host installations onto a deterministic <see cref="InstallerStartupPlan"/>.
/// </summary>
public static class InstallerStartupRouter
{
    public static InstallerStartupPlan Resolve(
        InstallerCliOptions cliOptions,
        InstallationDiscoveryResult discovery,
        IPlatformEnvironment platform)
    {
        ArgumentNullException.ThrowIfNull(cliOptions);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(platform);

        var runHeadless = cliOptions.Mode == InstallerLaunchMode.Help ||
                          (cliOptions.Mode is InstallerLaunchMode.Uninstall or InstallerLaunchMode.Upgrade &&
                           cliOptions.UninstallOptions.Quiet);

        var headlessAction = runHeadless ? cliOptions.Mode : InstallerLaunchMode.DefaultAuto;

        var effectiveSource = ResolveSourceOptions(cliOptions, discovery, platform);
        var effectiveInstallDir = string.IsNullOrWhiteSpace(cliOptions.InstallDirectory)
            ? discovery.NightCodeForge.InstallDirectory
            : NormalizeDirectoryPath(cliOptions.InstallDirectory);

        var isInstalledAtTarget = discovery.NightCodeForge.IsInstalled;
        if (!string.IsNullOrWhiteSpace(cliOptions.InstallDirectory))
        {
            var comparison = platform.Platform == HostPlatformType.Windows
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!string.Equals(effectiveInstallDir, discovery.NightCodeForge.InstallDirectory, comparison))
            {
                isInstalledAtTarget = InstallationDetector.FindNightCodeForgeBinary(effectiveInstallDir) is not null;
            }
        }

        var initialUiMode = cliOptions.Mode switch
        {
            InstallerLaunchMode.Uninstall => InstallerUiMode.InteractiveUninstaller,
            InstallerLaunchMode.Upgrade => InstallerUiMode.MaintenanceHub,
            InstallerLaunchMode.Wizard => InstallerUiMode.OobeWizard,
            _ => isInstalledAtTarget
                ? InstallerUiMode.MaintenanceHub
                : InstallerUiMode.OobeWizard
        };

        var isUpgradeWizardMode = cliOptions.Mode == InstallerLaunchMode.Wizard && isInstalledAtTarget;
        var autoFocusUpgrade = cliOptions.Mode == InstallerLaunchMode.Upgrade;

        var effectiveDistro = InstalledAppConfigReader.ResolveEffectiveWslDistribution(
            cliOptions.WslDistroName,
            effectiveInstallDir);

        return new InstallerStartupPlan(
            RunHeadless: runHeadless,
            HeadlessAction: headlessAction,
            InitialUiMode: initialUiMode,
            IsUpgradeWizardMode: isUpgradeWizardMode,
            AutoFocusUpgrade: autoFocusUpgrade,
            EffectiveSource: effectiveSource,
            EffectiveInstallDirectory: effectiveInstallDir,
            EffectiveWslDistroName: effectiveDistro,
            Discovery: discovery,
            CliOptions: cliOptions);
    }

    private static InstallSourceOptions ResolveSourceOptions(
        InstallerCliOptions cliOptions,
        InstallationDiscoveryResult discovery,
        IPlatformEnvironment platform)
    {
        var includePrerelease = cliOptions.IncludePrerelease ||
                                SemanticVersionComparer.IsPrerelease(discovery.NightCodeForge.Version);

        if (cliOptions.AirGappedRequested || discovery.RecommendedSourceMode == InstallSourceMode.AirGappedBundle)
        {
            var rawBundleDir = cliOptions.BundleDirectory
                               ?? discovery.DetectedBundleDirectory
                               ?? Path.Combine(platform.InstallerBaseDirectory, InstallerConstants.BundleDirectoryName);

            return new InstallSourceOptions(InstallSourceMode.AirGappedBundle, NormalizeDirectoryPath(rawBundleDir), includePrerelease);
        }

        var detectedBundleDir = string.IsNullOrWhiteSpace(discovery.DetectedBundleDirectory)
            ? null
            : NormalizeDirectoryPath(discovery.DetectedBundleDirectory);
        return new InstallSourceOptions(InstallSourceMode.Online, detectedBundleDir, includePrerelease);
    }

    private static string NormalizeDirectoryPath(string rawPath) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath.Trim()));
}
