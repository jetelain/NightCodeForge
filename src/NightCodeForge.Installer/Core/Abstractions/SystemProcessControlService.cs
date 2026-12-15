namespace NightCodeForge.Installer.Core.Abstractions;

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NightCodeForge.Installer.Core.Constants;

/// <summary>
/// Live OS implementation of <see cref="IProcessControlService"/> using <see cref="Process"/>.
/// </summary>
public sealed partial class SystemProcessControlService : IProcessControlService
{
    private const int Win32ErrorAccessDenied = 5;
    private const int UnixSigTerm = 15;
    private const int MaxUnixSigTermGraceMs = 3000;

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int PosixKill(int pid, int sig);

    public int CurrentProcessId => Environment.ProcessId;

    public string? CurrentProcessPath => Environment.ProcessPath;

    public bool IsAnyProcessRunning(IEnumerable<string> processNames)
    {
        ArgumentNullException.ThrowIfNull(processNames);

        var currentPid = CurrentProcessId;
        foreach (var rawName in processNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            var processes = Process.GetProcessesByName(NormalizeProcessName(rawName));
            try
            {
                foreach (var process in processes)
                {
                    if (process.Id != currentPid && !SafeHasExited(process))
                    {
                        return true;
                    }
                }
            }
            finally
            {
                DisposeAll(processes);
            }
        }

        return false;
    }

    public async Task<bool> StopProcessesAsync(
        IEnumerable<string> processNames,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processNames);
        cancellationToken.ThrowIfCancellationRequested();

        var currentPid = CurrentProcessId;
        var seenPids = new HashSet<int>();
        var targets = new List<Process>();

        try
        {
            foreach (var rawName in processNames)
            {
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    continue;
                }

                var matches = Process.GetProcessesByName(NormalizeProcessName(rawName));
                foreach (var process in matches)
                {
                    var keepHandle = false;
                    try
                    {
                        var pid = process.Id;
                        if (pid != currentPid && seenPids.Add(pid))
                        {
                            targets.Add(process);
                            keepHandle = true;
                        }
                    }
                    finally
                    {
                        if (!keepHandle)
                        {
                            process.Dispose();
                        }
                    }
                }
            }

            if (targets.Count == 0)
            {
                return false;
            }

            var stoppedTargets = new List<Process>();
            var remainingToKill = new List<Process>();

            if (!OperatingSystem.IsWindows())
            {
                var sigTermed = new List<Process>();
                foreach (var target in targets)
                {
                    try
                    {
                        if (!target.HasExited)
                        {
                            if (IsValidPosixKillPid(target.Id) && PosixKill(target.Id, UnixSigTerm) == 0)
                            {
                                sigTermed.Add(target);
                                stoppedTargets.Add(target);
                            }
                            else
                            {
                                remainingToKill.Add(target);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
                    {
                        // Justification: Target process may exit concurrently or libc kill may be unavailable; fall back to Kill below.
                        _ = ex;
                        remainingToKill.Add(target);
                    }
                }

                if (sigTermed.Count > 0 && waitTimeout > TimeSpan.Zero)
                {
                    var graceSlice = TimeSpan.FromMilliseconds(Math.Min(waitTimeout.TotalMilliseconds, MaxUnixSigTermGraceMs));
                    using var sigTermCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    sigTermCts.CancelAfter(graceSlice);
                    await Task.WhenAll(sigTermed.Select(t => WaitForExitBestEffortAsync(t, sigTermCts.Token, cancellationToken)))
                        .ConfigureAwait(false);
                }

                foreach (var target in sigTermed)
                {
                    if (!SafeHasExited(target))
                    {
                        remainingToKill.Add(target);
                    }
                }
            }
            else
            {
                remainingToKill.AddRange(targets);
            }

            var killedTargets = new List<Process>();
            foreach (var target in remainingToKill)
            {
                try
                {
                    if (!target.HasExited)
                    {
                        target.Kill(entireProcessTree: true);
                        killedTargets.Add(target);
                        if (!stoppedTargets.Contains(target))
                        {
                            stoppedTargets.Add(target);
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Justification: Target process may exit concurrently or deny termination handle during teardown.
                    _ = ex;
                }
            }

            if (killedTargets.Count > 0 && waitTimeout > TimeSpan.Zero)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(waitTimeout);

                var waitTasks = killedTargets.Select(target => WaitForExitBestEffortAsync(target, timeoutCts.Token, cancellationToken));
                await Task.WhenAll(waitTasks).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return stoppedTargets.Count > 0;
        }
        finally
        {
            DisposeAll(targets);
        }
    }

    private static async Task WaitForExitBestEffortAsync(
        Process process,
        CancellationToken linkedToken,
        CancellationToken callerToken)
    {
        try
        {
            if (!process.HasExited)
            {
                await process.WaitForExitAsync(linkedToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            // Justification: Bounded process-exit wait must not crash upgrades when OS wait times out.
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Justification: Process may exit concurrently or deny wait handle during teardown.
            _ = ex;
        }
    }

    private static bool SafeHasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Win32Exception ex) when (OperatingSystem.IsWindows() && ex.NativeErrorCode == Win32ErrorAccessDenied)
        {
            // Process is still active (e.g., elevated/system process), not exited.
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Justification: Process access may fail if process terminated between enumeration and inspection.
            _ = ex;
            return true;
        }
    }

    internal static bool IsValidPosixKillPid(int pid) => pid > 0;

    internal static string NormalizeProcessName(string rawName)
    {
        var trimmed = rawName.Trim();
        return trimmed.EndsWith(InstallerConstants.ExeExtension, StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^InstallerConstants.ExeExtension.Length]
            : trimmed;
    }

    private static void DisposeAll(IEnumerable<Process> processes)
    {
        foreach (var process in processes)
        {
            process.Dispose();
        }
    }
}
