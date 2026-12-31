using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Win32;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Lifecycle;

namespace NightCodeForge.Cli.Common;

/// <summary>
/// Resolved NightCodeForge installation metadata loaded from disk and configuration.
/// </summary>
public sealed record CliResolvedInstance(
    string InstallRoot,
    string DefaultConnectionString,
    string HangfireConnectionString,
    string ConfigDirectory,
    string LogsDirectory,
    string LifecycleStateFilePath,
    IConfiguration Configuration) : IDisposable
{
    public void Dispose()
    {
        if (Configuration is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}

/// <summary>
/// Resolved executable path and arguments for spawning the NightCodeForge server or installer.
/// </summary>
public sealed record ResolvedExecutable(
    string FileName,
    IReadOnlyList<string> Arguments,
    bool IsLauncher);

/// <summary>
/// Shared resolver for locating a NightCodeForge installation root, loading configuration,
/// resolving SQLite/log paths, normalizing listening URLs, checking loopback addresses,
/// and locating server/installer executables.
/// </summary>
public static class CliInstanceResolver
{
    public const string NightCodeForgeHomeEnvVar = "NIGHTCODEFORGE_HOME";
    public const string AspNetCoreUrlsEnvVar = "ASPNETCORE_URLS";
    public const string DefaultWebBaseUrl = "http://localhost:5270";
    public const string WindowsUninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NightCodeForge";
    public const string InstallLocationValueName = "InstallLocation";
    public const string UrlsConfigKey = "Urls";
    public const string LogsDirectoryConfigKey = "Logging:LogsDirectory";
    public const string DefaultLogsDirectoryName = "logs";
    public const string LogFileSearchPattern = "nightcodeforge-*.log";
    public const string LauncherBinDirName = "bin";
    public const string LauncherShortExeWindows = "ncf-web.exe";
    public const string LauncherShortExeUnix = "ncf-web";
    public const string LauncherLongExeWindows = "nightcodeforge-web.exe";
    public const string LauncherLongExeUnix = "nightcodeforge-web";
    public const string LauncherConfigFileName = "launcher.conf";
    public const string LauncherLogFileName = "launcher.log";
    public const string LogsDirConfigPrefix = "logs_dir=";
    public const string WebDllFileName = "NightCodeForge.Web.dll";
    public const string WebExeWindows = "NightCodeForge.Web.exe";
    public const string WebExeUnix = "NightCodeForge.Web";
    public const string InstallerDirName = "installer";
    public const string InstallerExeWindows = "NightCodeForge.Installer.exe";
    public const string InstallerExeUnix = "nightcodeforge-installer";
    public const string DotNetExecutable = "dotnet";

    private const string AppsettingsFileName = "appsettings.json";
    private const string AppsettingsProductionFileName = "appsettings.Production.json";
    private const string DefaultConnectionStringName = "DefaultConnection";
    private const string HangfireConnectionStringName = "HangfireConnection";
    private const string DefaultDbConnection = NcfConstants.DefaultDbConnectionString;
    private const string DefaultHangfireConnection = NcfConstants.DefaultHangfireConnectionString;
    private const string InMemorySqliteDataSource = ":memory:";
    private const string DefaultTimeoutWithSpace = "Default Timeout=";
    private const string DefaultTimeoutNoSpace = "DefaultTimeout=";
    private const string SchemeSeparator = "://";
    private const string LocalhostHost = "localhost";
    private const string LoopbackIpv4 = "127.0.0.1";
    private const string LoopbackIpv6 = "::1";
    private const string WildcardPlus = "+";
    private const string WildcardStar = "*";
    private const string WildcardIpv4Any = "0.0.0.0";
    private const string WildcardIpv6Any = "[::]";
    private const string WildcardIpv6ExpandedAny = "[0:0:0:0:0:0:0:0]";
    private const string LocalAppDataEnvVar = "LOCALAPPDATA";
    private const string HomeEnvVar = "HOME";
    private const string WindowsAppFolderName = "NightCodeForge";
    private const string WindowsProgramsFolderName = "Programs";
    private const string UnixHomeFolderName = ".nightcodeforge";
    private const string MacApplicationsFolderName = "Applications";
    private const string LinuxLocalDirName = ".local";
    private const string LinuxShareDirName = "share";
    private const string LinuxAppFolderName = "nightcodeforge";

    public static CliResolvedInstance Resolve(
        string? explicitInstallDir,
        Func<string, string?>? getEnvironmentVariable = null,
        string? currentDirectory = null,
        Func<string?>? registryInstallLocationLookup = null)
    {
        var envLookup = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var cwd = currentDirectory ?? Directory.GetCurrentDirectory();
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var isMacOs = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        var installRoot = ResolveInstallRoot(
            explicitInstallDir,
            envLookup,
            cwd,
            isWindows,
            isMacOs,
            registryInstallLocationLookup);

        return LoadInstanceFromRoot(installRoot);
    }

    internal static CliResolvedInstance LoadInstanceFromRoot(string installRoot)
    {
        var configBuilder = new ConfigurationBuilder()
            .SetBasePath(installRoot)
            .AddJsonFile(AppsettingsFileName, optional: true, reloadOnChange: false)
            .AddJsonFile(AppsettingsProductionFileName, optional: true, reloadOnChange: false);

        HostConfigurationSources.AddUserConfiguration(
            configBuilder,
            installRoot,
            environment: Environments.Production,
            logger: null,
            reloadOnChange: false);

        var configuration = configBuilder.Build();

        var rawDefaultConn = configuration.GetConnectionString(DefaultConnectionStringName);
        if (string.IsNullOrWhiteSpace(rawDefaultConn))
        {
            rawDefaultConn = DefaultDbConnection;
        }

        var rawHangfireConn = configuration.GetConnectionString(HangfireConnectionStringName);
        if (string.IsNullOrWhiteSpace(rawHangfireConn))
        {
            rawHangfireConn = DefaultHangfireConnection;
        }

        var defaultConn = NormalizeSqliteConnectionString(rawDefaultConn, installRoot);
        var hangfireConn = NormalizeSqliteConnectionString(rawHangfireConn, installRoot);

        var rawLogsDir = configuration[LogsDirectoryConfigKey];
        if (string.IsNullOrWhiteSpace(rawLogsDir))
        {
            rawLogsDir = DefaultLogsDirectoryName;
        }

        var logsDir = Path.IsPathRooted(rawLogsDir)
            ? Path.GetFullPath(rawLogsDir)
            : Path.GetFullPath(Path.Combine(installRoot, rawLogsDir));

        var configDir = Path.Combine(installRoot, HandoffConstants.ConfigDirectoryName);
        var lifecyclePath = Path.Combine(logsDir, InstanceLifecycleStateStore.StateFileName);

        return new CliResolvedInstance(
            InstallRoot: installRoot,
            DefaultConnectionString: defaultConn,
            HangfireConnectionString: hangfireConn,
            ConfigDirectory: configDir,
            LogsDirectory: logsDir,
            LifecycleStateFilePath: lifecyclePath,
            Configuration: configuration);
    }

    public static bool IsLiveWebInstanceRunning(
        CliResolvedInstance instance,
        out InstanceLifecycleState? liveState) =>
        IsLiveWebInstanceRunning(instance, new SystemProcessLivenessChecker(), out liveState);

    public static bool IsLiveWebInstanceRunning(
        CliResolvedInstance instance,
        IProcessLivenessChecker livenessChecker,
        out InstanceLifecycleState? liveState)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(livenessChecker);

        var store = new InstanceLifecycleStateStore(instance.LifecycleStateFilePath, livenessChecker);
        return store.IsLiveInstanceRunning(Environment.ProcessId, out liveState);
    }

    public static string ResolveInstallRoot(
        string? explicitInstallDir,
        Func<string, string?> getEnvironmentVariable,
        string currentDirectory)
    {
        return ResolveInstallRoot(
            explicitInstallDir,
            getEnvironmentVariable,
            currentDirectory,
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX),
            registryInstallLocationLookup: null);
    }

    internal static string ResolveInstallRoot(
        string? explicitInstallDir,
        Func<string, string?> getEnvironmentVariable,
        string currentDirectory,
        bool isWindows,
        bool isMacOs,
        Func<string?>? registryInstallLocationLookup)
    {
        if (!string.IsNullOrWhiteSpace(explicitInstallDir))
        {
            var fullExplicit = Path.GetFullPath(explicitInstallDir.Trim());
            if (!Directory.Exists(fullExplicit))
            {
                throw new DirectoryNotFoundException(
                    $"Specified --install-dir '{fullExplicit}' does not exist.");
            }

            return fullExplicit;
        }

        var envHome = getEnvironmentVariable(NightCodeForgeHomeEnvVar);
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            var fullEnv = Path.GetFullPath(envHome.Trim());
            if (!Directory.Exists(fullEnv))
            {
                throw new DirectoryNotFoundException(
                    $"Environment variable {NightCodeForgeHomeEnvVar} points to non-existent directory '{fullEnv}'.");
            }

            return fullEnv;
        }

        if (!string.IsNullOrWhiteSpace(currentDirectory))
        {
            var fullCwd = Path.GetFullPath(currentDirectory);
            if (HasInstallationMarker(fullCwd))
            {
                return fullCwd;
            }
        }

        if (isWindows)
        {
            var registryLocation = registryInstallLocationLookup is not null
                ? registryInstallLocationLookup()
                : TryReadWindowsUninstallInstallLocation();

            if (!string.IsNullOrWhiteSpace(registryLocation))
            {
                var cleanedRegistryPath = registryLocation.Trim().Trim('"').Trim();
                if (!string.IsNullOrWhiteSpace(cleanedRegistryPath))
                {
                    try
                    {
                        var fullRegPath = Path.GetFullPath(cleanedRegistryPath);
                        if (HasInstallationMarker(fullRegPath))
                        {
                            return fullRegPath;
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        // Justification: Malformed Uninstall registry InstallLocation must fall back to standard OS install candidates.
                        _ = ex;
                    }
                }
            }
        }

        foreach (var candidate in GetStandardInstallCandidates(getEnvironmentVariable, isWindows, isMacOs))
        {
            if (HasInstallationMarker(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new InvalidOperationException(
            $"Could not locate a NightCodeForge installation root. Pass '--install-dir <path>', set {NightCodeForgeHomeEnvVar}, " +
            $"or run from a directory containing '{WebDllFileName}' or '{HostConfigurationSources.UserConfigRelativePath}'.");
    }

    public static IReadOnlyList<string> GetStandardInstallCandidates(Func<string, string?> getEnvironmentVariable) =>
        GetStandardInstallCandidates(
            getEnvironmentVariable,
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX));

    internal static IReadOnlyList<string> GetStandardInstallCandidates(
        Func<string, string?> getEnvironmentVariable,
        bool isWindows,
        bool isMacOs)
    {
        var candidates = new List<string>();
        if (isWindows)
        {
            var localAppData = getEnvironmentVariable(LocalAppDataEnvVar);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, WindowsAppFolderName));
                candidates.Add(Path.Combine(localAppData, WindowsProgramsFolderName, WindowsAppFolderName));
            }
        }
        else
        {
            var home = getEnvironmentVariable(HomeEnvVar);
            if (string.IsNullOrWhiteSpace(home))
            {
                home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            if (!string.IsNullOrWhiteSpace(home))
            {
                candidates.Add(Path.Combine(home, UnixHomeFolderName));
                if (isMacOs)
                {
                    candidates.Add(Path.Combine(home, MacApplicationsFolderName, WindowsAppFolderName));
                }
                else
                {
                    candidates.Add(Path.Combine(home, LinuxLocalDirName, LinuxShareDirName, LinuxAppFolderName));
                }
            }
        }

        return candidates;
    }

    public static bool HasInstallationMarker(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return false;
        }

        var binDir = Path.Combine(directory, LauncherBinDirName);

        return File.Exists(Path.Combine(directory, WebDllFileName)) ||
               File.Exists(Path.Combine(directory, WebExeWindows)) ||
               File.Exists(Path.Combine(directory, WebExeUnix)) ||
               File.Exists(Path.Combine(binDir, LauncherShortExeUnix)) ||
               File.Exists(Path.Combine(binDir, LauncherShortExeWindows)) ||
               File.Exists(Path.Combine(binDir, LauncherLongExeUnix)) ||
               File.Exists(Path.Combine(binDir, LauncherLongExeWindows)) ||
               File.Exists(HostConfigurationSources.GetFullPath(directory));
    }

    public static string ResolveWebBaseUrl(
        CliResolvedInstance instance,
        InstanceLifecycleState? liveState,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        if (liveState?.ListeningUrls is { Count: > 0 } listeningUrls)
        {
            foreach (var raw in listeningUrls)
            {
                if (TryNormalizeHttpUrl(raw, out var normalized))
                {
                    return normalized!;
                }
            }
        }

        var envUrls = getEnvironmentVariable(AspNetCoreUrlsEnvVar);
        if (TryPickFirstValidUrl(envUrls, out var envNormalized))
        {
            return envNormalized!;
        }

        var configUrls = instance.Configuration[UrlsConfigKey];
        if (TryPickFirstValidUrl(configUrls, out var configNormalized))
        {
            return configNormalized!;
        }

        return DefaultWebBaseUrl;
    }

    public static bool TryNormalizeHttpUrl(string? rawUrl, out string? normalizedUrl)
    {
        normalizedUrl = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        var candidate = ReplaceWildcardHost(rawUrl.Trim().TrimEnd('/'));
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!IsHttpOrHttpsScheme(uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        normalizedUrl = candidate;
        return true;
    }

    public static bool IsExplicitLoopbackUri(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!IsHttpOrHttpsScheme(uri))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.Host.Trim('[', ']');
        return string.Equals(host, LocalhostHost, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(host, LoopbackIpv4, StringComparison.Ordinal) ||
               string.Equals(host, LoopbackIpv6, StringComparison.Ordinal);
    }

    public static ResolvedExecutable? ResolveServerExecutable(string installRoot) =>
        ResolveServerExecutable(installRoot, RuntimeInformation.IsOSPlatform(OSPlatform.Windows), File.Exists);

    internal static ResolvedExecutable? ResolveServerExecutable(
        string installRoot,
        bool isWindows,
        Func<string, bool> fileExists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        ArgumentNullException.ThrowIfNull(fileExists);

        var binDir = Path.Combine(installRoot, LauncherBinDirName);
        var shortLauncher = Path.Combine(binDir, isWindows ? LauncherShortExeWindows : LauncherShortExeUnix);
        if (fileExists(shortLauncher))
        {
            return new ResolvedExecutable(shortLauncher, [], IsLauncher: true);
        }

        var longLauncherBin = Path.Combine(binDir, isWindows ? LauncherLongExeWindows : LauncherLongExeUnix);
        if (fileExists(longLauncherBin))
        {
            return new ResolvedExecutable(longLauncherBin, [], IsLauncher: true);
        }

        var longLauncherRoot = Path.Combine(installRoot, isWindows ? LauncherLongExeWindows : LauncherLongExeUnix);
        if (fileExists(longLauncherRoot))
        {
            return new ResolvedExecutable(longLauncherRoot, [], IsLauncher: true);
        }

        var webExe = Path.Combine(installRoot, isWindows ? WebExeWindows : WebExeUnix);
        if (fileExists(webExe))
        {
            return new ResolvedExecutable(webExe, [], IsLauncher: false);
        }

        var webDll = Path.Combine(installRoot, WebDllFileName);
        if (fileExists(webDll))
        {
            return new ResolvedExecutable(DotNetExecutable, [webDll], IsLauncher: false);
        }

        return null;
    }

    public static string? ResolveInstallerExecutable(string installRoot) =>
        ResolveInstallerExecutable(installRoot, RuntimeInformation.IsOSPlatform(OSPlatform.Windows), File.Exists);

    internal static string? ResolveInstallerExecutable(
        string installRoot,
        bool isWindows,
        Func<string, bool> fileExists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        ArgumentNullException.ThrowIfNull(fileExists);

        var exeName = isWindows ? InstallerExeWindows : InstallerExeUnix;
        var nestedPath = Path.Combine(installRoot, InstallerDirName, exeName);
        if (fileExists(nestedPath))
        {
            return nestedPath;
        }

        var rootPath = Path.Combine(installRoot, exeName);
        if (fileExists(rootPath))
        {
            return rootPath;
        }

        return null;
    }

    public static string ResolveLauncherLogPath(CliResolvedInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return ResolveLauncherLogPath(instance.InstallRoot, instance.LogsDirectory, File.Exists, File.ReadAllLines);
    }

    internal static string ResolveLauncherLogPath(
        string installRoot,
        string defaultLogsDirectory,
        Func<string, bool> fileExists,
        Func<string, string[]> readAllLines)
    {
        string[] confCandidates =
        [
            Path.Combine(installRoot, LauncherConfigFileName),
            Path.Combine(installRoot, LauncherBinDirName, LauncherConfigFileName)
        ];

        foreach (var confPath in confCandidates)
        {
            var resolved = TryResolveLogsDirFromConf(confPath, installRoot, fileExists, readAllLines);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        return Path.Combine(defaultLogsDirectory, LauncherLogFileName);
    }

    public static string NormalizeSqliteConnectionString(string connectionString, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return connectionString ?? string.Empty;
        }

        var builder = new SqliteConnectionStringBuilder(connectionString);
        var dataSource = builder.DataSource?.Trim();
        if (!string.IsNullOrWhiteSpace(dataSource) &&
            !string.Equals(dataSource, InMemorySqliteDataSource, StringComparison.OrdinalIgnoreCase) &&
            !Path.IsPathRooted(dataSource))
        {
            builder.DataSource = Path.GetFullPath(Path.Combine(baseDirectory, dataSource));
        }

        if (!HasExplicitDefaultTimeout(connectionString))
        {
            builder.DefaultTimeout = AppDbContext.SqliteBusyTimeoutSeconds;
        }

        return builder.ConnectionString;
    }

    private static bool TryPickFirstValidUrl(string? rawUrls, out string? normalizedUrl)
    {
        normalizedUrl = null;
        if (string.IsNullOrWhiteSpace(rawUrls))
        {
            return false;
        }

        foreach (var segment in rawUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryNormalizeHttpUrl(segment, out normalizedUrl))
            {
                return true;
            }
        }

        return false;
    }

    private static string ReplaceWildcardHost(string address)
    {
        var schemeIndex = address.IndexOf(SchemeSeparator, StringComparison.Ordinal);
        if (schemeIndex < 0)
        {
            return address;
        }

        var authorityStart = schemeIndex + SchemeSeparator.Length;
        if (authorityStart >= address.Length)
        {
            return address;
        }

        int hostEnd;
        if (address[authorityStart] == '[')
        {
            var closingBracket = address.IndexOf(']', authorityStart + 1);
            if (closingBracket < 0)
            {
                return address;
            }

            hostEnd = closingBracket + 1;
        }
        else
        {
            var colonOrSlash = address.IndexOfAny([':', '/'], authorityStart);
            hostEnd = colonOrSlash < 0 ? address.Length : colonOrSlash;
        }

        var host = address[authorityStart..hostEnd];
        if (string.Equals(host, WildcardPlus, StringComparison.Ordinal) ||
            string.Equals(host, WildcardStar, StringComparison.Ordinal) ||
            string.Equals(host, WildcardIpv4Any, StringComparison.Ordinal) ||
            string.Equals(host, WildcardIpv6Any, StringComparison.Ordinal) ||
            string.Equals(host, WildcardIpv6ExpandedAny, StringComparison.Ordinal))
        {
            return $"{address[..authorityStart]}{LocalhostHost}{address[hostEnd..]}";
        }

        return address;
    }

    private static bool IsHttpOrHttpsScheme(Uri uri) =>
        string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static string? TryResolveLogsDirFromConf(
        string confPath,
        string installRoot,
        Func<string, bool> fileExists,
        Func<string, string[]> readAllLines)
    {
        if (!fileExists(confPath))
        {
            return null;
        }

        try
        {
            foreach (var rawLine in readAllLines(confPath))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                {
                    continue;
                }

                if (!line.StartsWith(LogsDirConfigPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = line[LogsDirConfigPrefix.Length..].Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                var fullDir = Path.IsPathRooted(value)
                    ? Path.GetFullPath(value)
                    : Path.GetFullPath(Path.Combine(installRoot, value));
                return Path.Combine(fullDir, LauncherLogFileName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Justification: Malformed or unreadable optional launcher.conf must fail open to default logs/launcher.log.
            _ = ex;
        }

        return null;
    }

    private static string? TryReadWindowsUninstallInstallLocation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return ReadWindowsUninstallInstallLocationCore();
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadWindowsUninstallInstallLocationCore()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsUninstallRegistrySubKey, writable: false);
            return key?.GetValue(InstallLocationValueName) as string;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Justification: Registry access may be restricted in sandboxed environments; fall back to standard install candidates.
            _ = ex;
            return null;
        }
    }

    private static bool HasExplicitDefaultTimeout(string connectionString) =>
        connectionString.Contains(DefaultTimeoutWithSpace, StringComparison.OrdinalIgnoreCase) ||
        connectionString.Contains(DefaultTimeoutNoSpace, StringComparison.OrdinalIgnoreCase);
}
