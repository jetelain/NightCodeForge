using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NightCodeForge.Cli.Common;

namespace NightCodeForge.Cli.Server;

/// <summary>
/// OS-backed implementation of <see cref="IServerProcessController"/> supporting detached
/// non-redirected spawns, attached console runs, install-root process discovery, and graceful/forced stop.
/// </summary>
public sealed class SystemServerProcessController : IServerProcessController
{
    private const string UnixKillUtility = "kill";
    private const string UnixSigTermArg = "-TERM";
    private const int LinuxProcessCommMaxLength = 15;

    internal static bool ProcessMatchesTargetName(
        string processName,
        string? executablePath,
        IReadOnlySet<string> targetNames,
        bool isWindows)
    {
        if (!string.IsNullOrWhiteSpace(processName))
        {
            if (targetNames.Contains(processName))
            {
                return true;
            }

            if (!isWindows && processName.Length == LinuxProcessCommMaxLength)
            {
                foreach (var target in targetNames)
                {
                    if (target.Length > LinuxProcessCommMaxLength &&
                        target.StartsWith(processName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var exeFileName = Path.GetFileName(executablePath);
            if (!string.IsNullOrWhiteSpace(exeFileName) && targetNames.Contains(exeFileName))
            {
                return true;
            }

            var exeStem = Path.GetFileNameWithoutExtension(executablePath);
            if (!string.IsNullOrWhiteSpace(exeStem) && targetNames.Contains(exeStem))
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<ServerProcessInfo> FindMatchingProcesses(
        string installRoot,
        IReadOnlySet<string> processNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        ArgumentNullException.ThrowIfNull(processNames);

        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var normalizedRoot = NormalizeDirectoryPrefix(installRoot);
        var comparison = isWindows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var results = new List<ServerProcessInfo>();
        var seenPids = new HashSet<int>();
        var currentPid = Environment.ProcessId;

        IEnumerable<Process> candidateProcesses;
        if (isWindows)
        {
            var list = new List<Process>();
            foreach (var targetName in processNames)
            {
                try
                {
                    list.AddRange(Process.GetProcessesByName(targetName));
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Justification: Restricted environments may disallow enumerating processes by name.
                    _ = ex;
                }
            }

            candidateProcesses = list;
        }
        else
        {
            // On Linux, /proc/<pid>/stat comm truncates names > 15 chars (e.g. nightcodeforge-web, NightCodeForge.Web).
            try
            {
                candidateProcesses = Process.GetProcesses();
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Justification: Restricted environments may disallow enumerating OS processes.
                _ = ex;
                return results;
            }
        }

        foreach (var process in candidateProcesses)
        {
            using (process)
            {
                int pid;
                string processName;
                try
                {
                    pid = process.Id;
                    if (pid == currentPid || !seenPids.Add(pid) || process.HasExited)
                    {
                        continue;
                    }

                    processName = process.ProcessName;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Justification: Process exited or became inaccessible during enumeration.
                    _ = ex;
                    continue;
                }

                string? exePath = null;
                var pathAccessible = false;
                try
                {
                    exePath = process.MainModule?.FileName;
                    pathAccessible = !string.IsNullOrWhiteSpace(exePath);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Justification: Process executable path may be inaccessible across privilege boundaries; include as fallback per spec.
                    _ = ex;
                }

                if (!ProcessMatchesTargetName(processName, exePath, processNames, isWindows))
                {
                    continue;
                }

                if (!pathAccessible || IsPathUnderRoot(exePath!, normalizedRoot, comparison))
                {
                    results.Add(new ServerProcessInfo(pid, processName, exePath));
                }
            }
        }

        return results;
    }

    public bool TryGetProcessById(int pid, out ServerProcessInfo? info)
    {
        info = null;
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            string? exePath = null;
            try
            {
                exePath = process.MainModule?.FileName;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Justification: MainModule may be inaccessible on some OS/privilege combinations.
                _ = ex;
            }

            info = new ServerProcessInfo(pid, process.ProcessName, exePath);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Justification: Process does not exist, already exited, or is inaccessible.
            _ = ex;
            return false;
        }
    }

    public bool TryStartDetached(
        ResolvedExecutable executable,
        string workingDirectory,
        out int? processId,
        out string? warning,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        if (OperatingSystem.IsWindows())
        {
            return WindowsDetachedProcessLauncher.TryStartDetached(
                executable,
                workingDirectory,
                out processId,
                out warning,
                out error);
        }

        processId = null;
        warning = null;
        error = null;

        try
        {
            // Security & deadlock prevention: detached spawns must NOT redirect stdio streams.
            var psi = new ProcessStartInfo
            {
                FileName = executable.FileName,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };

            foreach (var arg in executable.Arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                error = $"Failed to start process '{executable.FileName}'.";
                return false;
            }

            processId = process.Id;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        {
            error = $"Failed to start '{executable.FileName}': {ex.Message}";
            return false;
        }
    }

    public async Task<int> RunAttachedAsync(
        ResolvedExecutable executable,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var psi = new ProcessStartInfo
        {
            FileName = executable.FileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false
        };

        foreach (var arg in executable.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{executable.FileName}'.");

        await using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    else
                    {
                        TrySendUnixSigTerm(process.Id);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Justification: Child process may have already exited while forwarding cancellation.
                _ = ex;
            }
        });

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(ServerConstants.ForceKillWaitSeconds));
                try
                {
                    await process.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryForceKill(process);
                    await WaitForExitBoundedAsync(
                        process,
                        TimeSpan.FromSeconds(ServerConstants.ForceKillWaitSeconds),
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        return process.HasExited ? process.ExitCode : ServerConstants.ExitCodeFailure;
    }

    public async Task<bool> StopProcessAsync(
        int pid,
        TimeSpan graceTimeout,
        bool force,
        CancellationToken cancellationToken)
    {
        if (pid <= 0 || HasProcessExited(pid))
        {
            return true;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return true;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                process.Kill(entireProcessTree: true);
                return await WaitForExitBoundedAsync(process, graceTimeout, cancellationToken).ConfigureAwait(false);
            }

            if (!force && TrySendUnixSigTerm(pid))
            {
                if (await WaitForExitBoundedAsync(process, graceTimeout, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
            }

            TryForceKill(process);
            return await WaitForExitBoundedAsync(
                process,
                TimeSpan.FromSeconds(ServerConstants.ForceKillWaitSeconds),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // Justification: Target PID already exited before stop ran.
            return true;
        }
        catch (InvalidOperationException)
        {
            // Justification: Target process exited concurrently during stop.
            return HasProcessExited(pid);
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
        {
            // Justification: Could not kill target process (e.g., insufficient permissions); caller reports remaining PID.
            _ = ex;
            return HasProcessExited(pid);
        }
    }

    public bool HasProcessExited(int pid)
    {
        if (pid <= 0)
        {
            return true;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            // Justification: PID is no longer present in the OS process table.
            return true;
        }
        catch (InvalidOperationException)
        {
            // Justification: Process exited while querying HasExited.
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
        {
            // Justification: Unable to inspect process status; conservatively report not exited.
            _ = ex;
            return false;
        }
    }

    private static async Task<bool> WaitForExitBoundedAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (process.HasExited)
        {
            return true;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Justification: Caller checks exit result after bounded wait or cancellation.
            return process.HasExited;
        }
    }

    private static bool TrySendUnixSigTerm(int pid)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = UnixKillUtility,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(UnixSigTermArg);
            psi.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));

            using var killProcess = Process.Start(psi);
            if (killProcess is null)
            {
                return false;
            }

            killProcess.WaitForExit(TimeSpan.FromSeconds(2));
            return killProcess.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Justification: 'kill' utility unavailable; caller falls back to Process.Kill(entireProcessTree: true).
            _ = ex;
            return false;
        }
    }

    private static void TryForceKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Justification: Process may have exited concurrently during force-kill fallback.
            _ = ex;
        }
    }

    private static string NormalizeDirectoryPrefix(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return full + Path.DirectorySeparatorChar;
    }

    private static bool IsPathUnderRoot(string exePath, string normalizedRootPrefix, StringComparison comparison)
    {
        try
        {
            var fullExe = Path.GetFullPath(exePath);
            return fullExe.StartsWith(normalizedRootPrefix, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Justification: Malformed executable path cannot match the installation root.
            _ = ex;
            return false;
        }
    }
}
