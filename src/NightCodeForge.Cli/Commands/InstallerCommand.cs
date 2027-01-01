using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.Server;

namespace NightCodeForge.Cli.Commands;

public sealed class InstallerOptions
{
    public string? InstallDir { get; set; }
    public List<string> ForwardedArgs { get; } = [];
}

public sealed class UpgradeOptions
{
    public string? InstallDir { get; set; }
    public bool IncludeOllamaRouter { get; set; }
    public bool Prerelease { get; set; }
    public bool AirGapped { get; set; }
    public string? BundlePath { get; set; }
    public bool Quiet { get; set; }
}

/// <summary>
/// Implements <c>ncf installer</c> and <c>ncf upgrade</c> shortcuts without adding a
/// project reference from <c>NightCodeForge.Cli</c> to <c>NightCodeForge.Installer</c>.
/// </summary>
public sealed class InstallerCommand
{
    public const string FlagInstallDir = "--install-dir";
    public const string VerbUpgrade = "upgrade";
    public const string FlagUpgrade = "--upgrade";
    public const string VerbUninstall = "uninstall";
    public const string FlagUninstall = "--uninstall";
    public const string FlagIncludeOllamaRouter = "--include-ollamarouter";
    public const string FlagPrerelease = "--prerelease";
    public const string FlagAirGapped = "--air-gapped";
    public const string FlagBundle = "--bundle";
    public const string FlagQuiet = "--quiet";
    public const string FlagHelp = "--help";
    public const string FlagHelpShort = "-h";
    public const string FlagHelpWindows = "/?";

    private static readonly HashSet<string> CliModeTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        VerbUpgrade,
        FlagUpgrade,
        VerbUninstall,
        FlagUninstall,
        FlagHelp,
        FlagHelpShort,
        FlagHelpWindows
    };

    private readonly IServerProcessController _processController;
    private readonly Func<string, string?> _getEnv;
    private readonly string? _workingDirectory;
    private readonly Func<string?>? _registryInstallLocationLookup;

    public InstallerCommand(
        IServerProcessController processController,
        Func<string, string?> getEnv,
        string? workingDirectory,
        Func<string?>? registryInstallLocationLookup)
    {
        _processController = processController ?? throw new ArgumentNullException(nameof(processController));
        _getEnv = getEnv ?? throw new ArgumentNullException(nameof(getEnv));
        _workingDirectory = workingDirectory;
        _registryInstallLocationLookup = registryInstallLocationLookup;
    }

    public static InstallerCommand CreateDefault() => new(
        new SystemServerProcessController(),
        Environment.GetEnvironmentVariable,
        workingDirectory: null,
        registryInstallLocationLookup: null);

    public static bool IsCliModeInvocation(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Any(arg => !string.IsNullOrWhiteSpace(arg) && CliModeTokens.Contains(arg.Trim()));
    }

    public static bool ContainsInstallDirArg(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Any(arg =>
            !string.IsNullOrWhiteSpace(arg) &&
            (arg.Trim().Equals(FlagInstallDir, StringComparison.OrdinalIgnoreCase) ||
             arg.Trim().StartsWith(FlagInstallDir + "=", StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<int> ExecuteInstallerAsync(
        InstallerOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        string installRoot;
        try
        {
            installRoot = CliInstanceResolver.ResolveInstallRoot(
                options.InstallDir,
                _getEnv,
                _workingDirectory ?? Directory.GetCurrentDirectory(),
                OperatingSystem.IsWindows(),
                OperatingSystem.IsMacOS(),
                _registryInstallLocationLookup);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or ArgumentException or NotSupportedException or FormatException)
        {
            writeError($"[ncf] Error: {ex.Message}");
            return ServerConstants.ExitCodeUsageOrConfigError;
        }

        var installerExe = CliInstanceResolver.ResolveInstallerExecutable(installRoot);
        if (string.IsNullOrWhiteSpace(installerExe))
        {
            writeError(
                $"[ncf] Could not locate NightCodeForge Installer executable under '{installRoot}'. " +
                $"Expected '{CliInstanceResolver.InstallerDirName}/{CliInstanceResolver.InstallerExeWindows}' or '{CliInstanceResolver.InstallerExeWindows}' (or '{CliInstanceResolver.InstallerExeUnix}' on Unix).");
            return ServerConstants.ExitCodeFailure;
        }

        var forwarded = new List<string>(options.ForwardedArgs.Count + 2);
        if (!ContainsInstallDirArg(options.ForwardedArgs))
        {
            forwarded.Add(FlagInstallDir);
            forwarded.Add(installRoot);
        }

        forwarded.AddRange(options.ForwardedArgs);

        var executable = new ResolvedExecutable(installerExe, forwarded, IsLauncher: false);
        if (IsCliModeInvocation(options.ForwardedArgs))
        {
            return await _processController.RunAttachedAsync(executable, installRoot, cancellationToken).ConfigureAwait(false);
        }

        if (!_processController.TryStartDetached(executable, installRoot, out var pid, out var warning, out var error))
        {
            writeError($"[ncf] {error ?? "Failed to launch NightCodeForge Installer."}");
            return ServerConstants.ExitCodeFailure;
        }

        if (!string.IsNullOrWhiteSpace(warning))
        {
            writeError($"[ncf] Warning: {warning}");
        }

        writeLine($"Launched NightCodeForge Installer (PID {pid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}).");
        return ServerConstants.ExitCodeSuccess;
    }

    public async Task<int> ExecuteUpgradeAsync(
        UpgradeOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        string installRoot;
        try
        {
            installRoot = CliInstanceResolver.ResolveInstallRoot(
                options.InstallDir,
                _getEnv,
                _workingDirectory ?? Directory.GetCurrentDirectory(),
                OperatingSystem.IsWindows(),
                OperatingSystem.IsMacOS(),
                _registryInstallLocationLookup);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or ArgumentException or NotSupportedException or FormatException)
        {
            writeError($"[ncf] Error: {ex.Message}");
            return ServerConstants.ExitCodeUsageOrConfigError;
        }

        var installerExe = CliInstanceResolver.ResolveInstallerExecutable(installRoot);
        if (string.IsNullOrWhiteSpace(installerExe))
        {
            writeError(
                $"[ncf] Could not locate NightCodeForge Installer executable under '{installRoot}'. " +
                $"Expected '{CliInstanceResolver.InstallerDirName}/{CliInstanceResolver.InstallerExeWindows}' or '{CliInstanceResolver.InstallerExeWindows}' (or '{CliInstanceResolver.InstallerExeUnix}' on Unix).");
            return ServerConstants.ExitCodeFailure;
        }

        var args = BuildUpgradeArguments(installRoot, options);
        var executable = new ResolvedExecutable(installerExe, args, IsLauncher: false);
        return await _processController.RunAttachedAsync(executable, installRoot, cancellationToken).ConfigureAwait(false);
    }

    public static IReadOnlyList<string> BuildUpgradeArguments(string installRoot, UpgradeOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        ArgumentNullException.ThrowIfNull(options);

        var args = new List<string>
        {
            VerbUpgrade,
            FlagInstallDir,
            installRoot
        };

        if (options.IncludeOllamaRouter)
        {
            args.Add(FlagIncludeOllamaRouter);
        }

        if (options.Prerelease)
        {
            args.Add(FlagPrerelease);
        }

        if (options.AirGapped)
        {
            args.Add(FlagAirGapped);
        }

        if (!string.IsNullOrWhiteSpace(options.BundlePath))
        {
            args.Add(FlagBundle);
            args.Add(options.BundlePath.Trim());
        }

        if (options.Quiet)
        {
            args.Add(FlagQuiet);
        }

        return args;
    }
}
