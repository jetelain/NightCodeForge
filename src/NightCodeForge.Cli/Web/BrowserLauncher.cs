using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NightCodeForge.Cli.Web;

public sealed record BrowserLaunchCommand(
    string FileName,
    IReadOnlyList<string> Arguments,
    bool UseShellExecute);

public interface IBrowserLauncher
{
    bool TryOpen(string url, out string? error);
}

/// <summary>
/// Cross-platform, WSL2-safe browser launcher. Validates HTTP/HTTPS URIs strictly
/// and never invokes <c>cmd.exe /c start</c> under WSL2.
/// </summary>
public sealed class SystemBrowserLauncher : IBrowserLauncher
{
    public const string WslDistroNameEnvVar = "WSL_DISTRO_NAME";
    public const string WslInteropEnvVar = "WSL_INTEROP";
    public const string DisplayEnvVar = "DISPLAY";
    public const string WaylandDisplayEnvVar = "WAYLAND_DISPLAY";
    public const string PathEnvVar = "PATH";
    public const string ProcVersionPath = "/proc/version";
    public const string MicrosoftKernelMarker = "microsoft";
    public const string MacOpenCommand = "open";
    public const string LinuxXdgOpenCommand = "xdg-open";
    public const string WslViewCommand = "wslview";
    public const string WindowsExplorerCommand = "explorer.exe";

    public bool TryOpen(string url, out string? error)
    {
        error = null;
        BrowserLaunchCommand command;
        try
        {
            var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var isMacOs = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            var isWsl2 = !isWindows && !isMacOs && IsWsl2Environment(
                Environment.GetEnvironmentVariable,
                TryReadProcVersion);

            command = ResolveLaunchCommand(
                url,
                isWindows,
                isMacOs,
                isWsl2,
                name => CommandExistsOnPath(name, Environment.GetEnvironmentVariable, File.Exists, isWindows),
                Environment.GetEnvironmentVariable);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = command.FileName,
                UseShellExecute = command.UseShellExecute
            };

            if (!command.UseShellExecute)
            {
                psi.CreateNoWindow = true;
                foreach (var arg in command.Arguments)
                {
                    psi.ArgumentList.Add(arg);
                }
            }

            using var process = Process.Start(psi);
            return process is not null || command.UseShellExecute;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            error = $"Failed to open browser via '{command.FileName}': {ex.Message}";
            return false;
        }
    }

    public static bool IsWsl2Environment(
        Func<string, string?> getEnvironmentVariable,
        Func<string?> readProcVersion)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(readProcVersion);

        if (!string.IsNullOrWhiteSpace(getEnvironmentVariable(WslDistroNameEnvVar)) ||
            !string.IsNullOrWhiteSpace(getEnvironmentVariable(WslInteropEnvVar)))
        {
            return true;
        }

        var procVersion = readProcVersion();
        return !string.IsNullOrWhiteSpace(procVersion) &&
               procVersion.Contains(MicrosoftKernelMarker, StringComparison.OrdinalIgnoreCase);
    }

    public static BrowserLaunchCommand ResolveLaunchCommand(
        string url,
        bool isWindows,
        bool isMacOs,
        bool isWsl2,
        Func<string, bool> commandExists,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(commandExists);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        ValidateHttpOrHttpsUrl(url);

        if (isWindows)
        {
            return new BrowserLaunchCommand(url, [], UseShellExecute: true);
        }

        if (isMacOs)
        {
            return new BrowserLaunchCommand(MacOpenCommand, [url], UseShellExecute: false);
        }

        if (isWsl2)
        {
            if (commandExists(WslViewCommand))
            {
                return new BrowserLaunchCommand(WslViewCommand, [url], UseShellExecute: false);
            }

            var hasGuiDisplay =
                !string.IsNullOrWhiteSpace(getEnvironmentVariable(DisplayEnvVar)) ||
                !string.IsNullOrWhiteSpace(getEnvironmentVariable(WaylandDisplayEnvVar));
            if (hasGuiDisplay && commandExists(LinuxXdgOpenCommand))
            {
                return new BrowserLaunchCommand(LinuxXdgOpenCommand, [url], UseShellExecute: false);
            }

            // Security invariant: pass URL as a single direct argument to explorer.exe; NEVER use cmd.exe /c start.
            return new BrowserLaunchCommand(WindowsExplorerCommand, [url], UseShellExecute: false);
        }

        return new BrowserLaunchCommand(LinuxXdgOpenCommand, [url], UseShellExecute: false);
    }

    public static void ValidateHttpOrHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException($"Refusing to launch non-HTTP(S) URL '{url}'.", nameof(url));
        }
    }

    internal static bool CommandExistsOnPath(
        string commandName,
        Func<string, string?> getEnvironmentVariable,
        Func<string, bool> fileExists,
        bool isWindows)
    {
        var pathEnv = getEnvironmentVariable(PathEnvVar);
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        var separator = isWindows ? ';' : ':';
        foreach (var dir in pathEnv.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (fileExists(Path.Combine(dir, commandName)))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Justification: Skip malformed PATH segments cleanly.
                _ = ex;
            }
        }

        return false;
    }

    private static string? TryReadProcVersion()
    {
        try
        {
            return File.Exists(ProcVersionPath) ? File.ReadAllText(ProcVersionPath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Justification: /proc/version may be absent or restricted on non-Linux/sandboxed environments.
            _ = ex;
            return null;
        }
    }
}
