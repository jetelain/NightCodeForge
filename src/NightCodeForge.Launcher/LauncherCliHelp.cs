namespace NightCodeForge.Launcher;

using System.Reflection;

/// <summary>
/// Handles launcher informational CLI flags (<c>--help</c>, <c>-h</c>, <c>/?</c>, <c>--version</c>)
/// before resolving target binaries or creating <c>launcher.log</c>.
/// </summary>
public static class LauncherCliHelp
{
    public const string FlagHelpLong = "--help";
    public const string FlagHelpShort = "-h";
    public const string FlagHelpQuestion = "/?";
    public const string FlagVersion = "--version";
    public const string DefaultVersionFallback = "1.0.0";

    public static bool TryHandleInfoFlag(IReadOnlyList<string> args, TextWriter output, out int exitCode)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);

        foreach (var arg in args)
        {
            if (IsHelpFlag(arg))
            {
                output.WriteLine(BuildHelpText());
                exitCode = ExitCodeClassifier.ExitCodeSuccess;
                return true;
            }
        }

        foreach (var arg in args)
        {
            if (IsVersionFlag(arg))
            {
                output.WriteLine($"ncf-web {GetVersion()}");
                exitCode = ExitCodeClassifier.ExitCodeSuccess;
                return true;
            }
        }

        exitCode = ExitCodeClassifier.ExitCodeSuccess;
        return false;
    }

    public static bool IsHelpFlag(string? arg) =>
        string.Equals(arg, FlagHelpLong, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, FlagHelpShort, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, FlagHelpQuestion, StringComparison.Ordinal);

    public static bool IsVersionFlag(string? arg) =>
        string.Equals(arg, FlagVersion, StringComparison.OrdinalIgnoreCase);

    public static string GetVersion()
    {
        var assembly = typeof(LauncherCliHelp).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');
            return plusIndex > 0 ? informational[..plusIndex] : informational;
        }

        return assembly.GetName().Version?.ToString() ?? DefaultVersionFallback;
    }

    public static string BuildHelpText() =>
        $"""
        NightCodeForge Web Launcher (ncf-web)
        Supervises NightCodeForge.Web with automatic crash restart and clean signal forwarding.

        Usage:
          ncf-web [launcher options] [web server options]

        Launcher options:
          --no-auto-restart           Disable automatic restart when NightCodeForge.Web crashes
          --help, -h, /?              Show this help message and exit
          --version                   Show launcher version and exit

        Forwarded NightCodeForge.Web options:
          --urls <url[;url...]>       HTTP(S) listen URLs (e.g. http://localhost:5270)
          --tailscale                 Enable Tailscale HTTPS integration
          --showcase                  Start in read-only showcase/demo mode
          --contentRoot <path>        Override NightCodeForge.Web content root directory

        Environment variables:
          NCF_WEB_EXE                 Explicit path to NightCodeForge.Web executable
          NCF_LAUNCHER_LOG            Explicit path to launcher.log file
          NCF_NO_AUTO_RESTART         Set to 1 or true to disable automatic crash restart
          NCF_RESTART_DELAY_SECONDS   Delay before restarting after a crash (default: {LauncherConfigurationResolver.DefaultRestartDelaySeconds})
          NCF_MAX_RAPID_CRASHES       Max consecutive rapid crashes before stopping (default: {LauncherConfigurationResolver.DefaultMaxRapidCrashes})
          NCF_HEALTHY_UPTIME_SECONDS  Uptime required to reset rapid-crash counter (default: {LauncherConfigurationResolver.DefaultHealthyUptimeSeconds})

        Configuration file (launcher.conf next to launcher or content root):
          target_exe=<path>           Path to NightCodeForge.Web executable (relative or absolute)
          logs_dir=<path>             Directory where launcher.log is written (default: logs)
        """;
}
