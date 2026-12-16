using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Lifecycle;

namespace NightCodeForge.Cli.Handoff;

/// <summary>
/// Resolves a NightCodeForge installation root (<c>--install-dir</c>, <c>NIGHTCODEFORGE_HOME</c>,
/// current working directory markers, or OS default install directories), loads <c>appsettings*.json</c>
/// + <c>config/config.json</c>, normalizes SQLite and log paths, and checks live Web instance liveness.
/// </summary>
public static class HandoffCliInstanceResolver
{
    public const string NightCodeForgeHomeEnvVar = "NIGHTCODEFORGE_HOME";
    private const string AppsettingsFileName = "appsettings.json";
    private const string AppsettingsProductionFileName = "appsettings.Production.json";
    private const string DefaultConnectionStringName = "DefaultConnection";
    private const string HangfireConnectionStringName = "HangfireConnection";
    private const string WebDllFileName = "NightCodeForge.Web.dll";
    private const string WebExeWindows = "NightCodeForge.Web.exe";
    private const string WebExeUnix = "NightCodeForge.Web";
    private const string LogsDirectoryConfigKey = "Logging:LogsDirectory";
    private const string DefaultLogsDirectoryName = "logs";
    private const string DefaultDbConnection = NcfConstants.DefaultDbConnectionString;
    private const string DefaultHangfireConnection = NcfConstants.DefaultHangfireConnectionString;
    private const string InMemorySqliteDataSource = ":memory:";

    public static HandoffResolvedInstance Resolve(
        string? explicitInstallDir,
        Func<string, string?>? getEnvironmentVariable = null,
        string? currentDirectory = null)
    {
        var envLookup = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var cwd = currentDirectory ?? Directory.GetCurrentDirectory();

        var installRoot = ResolveInstallRoot(explicitInstallDir, envLookup, cwd);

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

        return new HandoffResolvedInstance(
            InstallRoot: installRoot,
            DefaultConnectionString: defaultConn,
            HangfireConnectionString: hangfireConn,
            ConfigDirectory: configDir,
            LogsDirectory: logsDir,
            LifecycleStateFilePath: lifecyclePath,
            Configuration: configuration);
    }

    public static bool IsLiveWebInstanceRunning(
        HandoffResolvedInstance instance,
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

        foreach (var candidate in GetStandardInstallCandidates(getEnvironmentVariable))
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

    public static IReadOnlyList<string> GetStandardInstallCandidates(Func<string, string?> getEnvironmentVariable)
    {
        var candidates = new List<string>();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var localAppData = getEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "NightCodeForge"));
                candidates.Add(Path.Combine(localAppData, "Programs", "NightCodeForge"));
            }
        }
        else
        {
            var home = getEnvironmentVariable("HOME");
            if (string.IsNullOrWhiteSpace(home))
            {
                home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            if (!string.IsNullOrWhiteSpace(home))
            {
                candidates.Add(Path.Combine(home, ".nightcodeforge"));
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    candidates.Add(Path.Combine(home, "Applications", "NightCodeForge"));
                }
                else
                {
                    candidates.Add(Path.Combine(home, ".local", "share", "nightcodeforge"));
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

        return File.Exists(Path.Combine(directory, WebDllFileName)) ||
               File.Exists(Path.Combine(directory, WebExeWindows)) ||
               File.Exists(Path.Combine(directory, WebExeUnix)) ||
               File.Exists(HostConfigurationSources.GetFullPath(directory));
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

    private static bool HasExplicitDefaultTimeout(string connectionString) =>
        connectionString.Contains("Default Timeout=", StringComparison.OrdinalIgnoreCase) ||
        connectionString.Contains("DefaultTimeout=", StringComparison.OrdinalIgnoreCase);
}
