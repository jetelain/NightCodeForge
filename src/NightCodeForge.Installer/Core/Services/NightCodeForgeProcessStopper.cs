namespace NightCodeForge.Installer.Core.Services;

using System.Net;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;

/// <summary>
/// Shared stop orchestration that requests graceful loopback HTTP shutdown before falling back
/// to watchdog and process-tree termination.
/// </summary>
internal static class NightCodeForgeProcessStopper
{
    public static bool IsWebOrLauncherRunning(IProcessControlService processControl)
    {
        ArgumentNullException.ThrowIfNull(processControl);
        return processControl.IsAnyProcessRunning(InstallerConstants.NightCodeForgeWebProcesses) ||
               processControl.IsAnyProcessRunning(InstallerConstants.NightCodeForgeLauncherProcesses);
    }

    public static async Task<bool> StopWebAndLauncherAsync(
        HttpClient httpClient,
        IProcessControlService processControl,
        string? configuredBaseUrl,
        TimeProvider timeProvider,
        TimeSpan gracefulWaitTimeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(processControl);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var wasRunning = IsWebOrLauncherRunning(processControl);
        if (wasRunning &&
            !string.IsNullOrWhiteSpace(configuredBaseUrl) &&
            InstalledAppConfigReader.IsExplicitLoopbackHttpUrl(configuredBaseUrl))
        {
            var accepted = await TryRequestGracefulShutdownAsync(httpClient, configuredBaseUrl, timeProvider, cancellationToken)
                .ConfigureAwait(false);
            if (accepted && await WaitForProcessExitAsync(processControl, timeProvider, gracefulWaitTimeout, pollInterval, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        // Stop watchdogs first so they do not immediately respawn NightCodeForge.Web.
        var stoppedLaunchers = await processControl.StopProcessesAsync(
            InstallerConstants.NightCodeForgeLauncherProcesses,
            TimeSpan.FromSeconds(InstallerConstants.ProcessStopTimeoutSeconds),
            cancellationToken).ConfigureAwait(false);

        if (stoppedLaunchers)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(InstallerConstants.LauncherStopDelayMs), timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }

        var stoppedWeb = await processControl.StopProcessesAsync(
            InstallerConstants.NightCodeForgeWebProcesses,
            TimeSpan.FromSeconds(InstallerConstants.ProcessStopTimeoutSeconds),
            cancellationToken).ConfigureAwait(false);

        if (stoppedWeb)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(InstallerConstants.WebStopDelayMs), timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }

        return !IsWebOrLauncherRunning(processControl) && (wasRunning || stoppedLaunchers || stoppedWeb);
    }

    private static async Task<bool> TryRequestGracefulShutdownAsync(
        HttpClient httpClient,
        string configuredBaseUrl,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var shutdownUrl = $"{configuredBaseUrl.Trim().TrimEnd('/')}{InstallerConstants.WebShutdownApiPath}";
        using var timeoutCts = new CancellationTokenSource(
            TimeSpan.FromSeconds(InstallerConstants.WebServerGracefulShutdownRequestTimeoutSeconds),
            timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, shutdownUrl);
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.Accepted;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Justification: Unresponsive or timed-out shutdown probe falls back cleanly to process termination.
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Justification: Server may already be stopping or unreachable; caller falls back to process termination.
            _ = ex;
            return false;
        }
    }

    private static async Task<bool> WaitForProcessExitAsync(
        IProcessControlService processControl,
        TimeProvider timeProvider,
        TimeSpan waitTimeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        if (!IsWebOrLauncherRunning(processControl))
        {
            return true;
        }

        if (waitTimeout <= TimeSpan.Zero)
        {
            return false;
        }

        var startTimestamp = timeProvider.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsWebOrLauncherRunning(processControl))
            {
                return true;
            }

            var elapsed = timeProvider.GetElapsedTime(startTimestamp);
            if (elapsed >= waitTimeout)
            {
                return false;
            }

            var remaining = waitTimeout - elapsed;
            var delay = remaining < pollInterval ? remaining : pollInterval;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
