using System.Globalization;
using System.Text.Json;
using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.Server;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Infrastructure.Lifecycle;

namespace NightCodeForge.Cli.Commands;

/// <summary>
/// Implements <c>ncf server</c> lifecycle subcommands: <c>status</c>, <c>start</c>,
/// <c>stop</c>, <c>restart</c>, and <c>logs</c>.
/// </summary>
public sealed class ServerCommand
{
    private static readonly JsonSerializerOptions JsonOutputOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IProcessLivenessChecker _livenessChecker;
    private readonly IServerHealthClient _healthClient;
    private readonly IServerProcessController _processController;
    private readonly ServerLogTailer _logTailer;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, string?> _getEnv;
    private readonly string? _workingDirectory;
    private readonly Func<string?>? _registryInstallLocationLookup;

    public ServerCommand(
        IProcessLivenessChecker livenessChecker,
        IServerHealthClient healthClient,
        IServerProcessController processController,
        ServerLogTailer logTailer,
        TimeProvider timeProvider,
        Func<string, string?> getEnv,
        string? workingDirectory,
        Func<string?>? registryInstallLocationLookup)
    {
        _livenessChecker = livenessChecker ?? throw new ArgumentNullException(nameof(livenessChecker));
        _healthClient = healthClient ?? throw new ArgumentNullException(nameof(healthClient));
        _processController = processController ?? throw new ArgumentNullException(nameof(processController));
        _logTailer = logTailer ?? throw new ArgumentNullException(nameof(logTailer));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _getEnv = getEnv ?? throw new ArgumentNullException(nameof(getEnv));
        _workingDirectory = workingDirectory;
        _registryInstallLocationLookup = registryInstallLocationLookup;
    }

    public static ServerCommand CreateDefault() => new(
        new SystemProcessLivenessChecker(),
        new HttpServerHealthClient(HttpServerHealthClient.SharedHttpClient),
        new SystemServerProcessController(),
        new ServerLogTailer(),
        TimeProvider.System,
        Environment.GetEnvironmentVariable,
        workingDirectory: null,
        registryInstallLocationLookup: null);

    public async Task<int> ExecuteAsync(
        ServerOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        CliResolvedInstance instance;
        try
        {
            instance = CliInstanceResolver.Resolve(
                options.InstallDir,
                _getEnv,
                _workingDirectory,
                _registryInstallLocationLookup);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or ArgumentException or NotSupportedException or FormatException)
        {
            writeError($"[ncf] Error: {ex.Message}");
            return ServerConstants.ExitCodeUsageOrConfigError;
        }

        using (instance)
        {
            return options.Subcommand switch
            {
                ServerSubcommand.Status => await ExecuteStatusAsync(instance, options.Json, writeLine, cancellationToken).ConfigureAwait(false),
                ServerSubcommand.Start => await StartAndWaitAsync(
                    instance,
                    TimeSpan.FromSeconds(options.TimeoutSeconds ?? ServerConstants.DefaultStartTimeoutSeconds),
                    options.NoWait,
                    options.Foreground,
                    writeLine,
                    writeError,
                    cancellationToken).ConfigureAwait(false),
                ServerSubcommand.Stop => await ExecuteStopAsync(
                    instance,
                    TimeSpan.FromSeconds(options.TimeoutSeconds ?? ServerConstants.DefaultStopTimeoutSeconds),
                    options.Force,
                    writeLine,
                    writeError,
                    cancellationToken).ConfigureAwait(false),
                ServerSubcommand.Restart => await ExecuteRestartAsync(instance, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
                ServerSubcommand.Logs => await ExecuteLogsAsync(instance, options, writeLine, writeError, cancellationToken).ConfigureAwait(false),
                _ => ServerConstants.ExitCodeUsageOrConfigError
            };
        }
    }

    internal async Task<int> StartAndWaitAsync(
        CliResolvedInstance instance,
        TimeSpan timeout,
        bool noWait,
        bool foreground,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);

        var store = new InstanceLifecycleStateStore(instance.LifecycleStateFilePath, _livenessChecker);
        var isLive = store.IsLiveInstanceRunning(Environment.ProcessId, out var liveState);
        var baseUrl = CliInstanceResolver.ResolveWebBaseUrl(instance, liveState, _getEnv);
        var initialHealth = await _healthClient.ProbeHealthAsync(
            baseUrl,
            TimeSpan.FromSeconds(ServerConstants.HealthProbeTimeoutSeconds),
            cancellationToken).ConfigureAwait(false);

        if (initialHealth.IsHealthy)
        {
            if (foreground)
            {
                writeError($"[ncf] Cannot start in --foreground mode: NightCodeForge is already running and healthy at {baseUrl}.");
                return ServerConstants.ExitCodeFailure;
            }

            writeLine($"NightCodeForge is already running and healthy at {baseUrl}.");
            return ServerConstants.ExitCodeSuccess;
        }

        if (foreground)
        {
            var webProcesses = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.WebProcessNames);
            if (isLive || webProcesses.Count > 0)
            {
                var pidHint = liveState?.ProcessId ?? webProcesses.FirstOrDefault()?.ProcessId;
                writeError($"[ncf] Cannot start in --foreground mode: a live NightCodeForge instance{(pidHint.HasValue ? $" (PID {pidHint.Value})" : string.Empty)} is already running.");
                return ServerConstants.ExitCodeFailure;
            }
        }

        int? spawnedPid = null;
        string modeLabel = "web host";

        if (isLive)
        {
            // An existing live instance is already starting/running; wait for it instead of spawning a duplicate.
            if (noWait)
            {
                writeLine($"NightCodeForge is already starting (PID {liveState?.ProcessId.ToString(CultureInfo.InvariantCulture) ?? "unknown"}).");
                return ServerConstants.ExitCodeSuccess;
            }

            writeLine($"Waiting for existing NightCodeForge instance (PID {liveState?.ProcessId.ToString(CultureInfo.InvariantCulture) ?? "unknown"}) to become healthy...");
        }
        else
        {
            var executable = CliInstanceResolver.ResolveServerExecutable(instance.InstallRoot);
            if (executable is null)
            {
                writeError(
                    $"[ncf] Could not locate NightCodeForge server executable under '{instance.InstallRoot}'. " +
                    "Expected bin/ncf-web, bin/nightcodeforge-web, nightcodeforge-web, NightCodeForge.Web, or NightCodeForge.Web.dll.");
                return ServerConstants.ExitCodeFailure;
            }

            if (foreground)
            {
                writeLine($"Starting NightCodeForge in foreground: {executable.FileName} {string.Join(' ', executable.Arguments)}".TrimEnd());
                return await _processController.RunAttachedAsync(executable, instance.InstallRoot, cancellationToken).ConfigureAwait(false);
            }

            if (!_processController.TryStartDetached(executable, instance.InstallRoot, out spawnedPid, out var startWarning, out var startError))
            {
                writeError($"[ncf] {startError ?? "Failed to spawn NightCodeForge server process."}");
                return ServerConstants.ExitCodeFailure;
            }

            if (!string.IsNullOrWhiteSpace(startWarning))
            {
                writeError($"[ncf] Warning: {startWarning}");
            }

            modeLabel = executable.IsLauncher ? "launcher" : "web host";
            if (noWait)
            {
                writeLine($"Started NightCodeForge {modeLabel} (PID {spawnedPid?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}).");
                return ServerConstants.ExitCodeSuccess;
            }
        }

        var deadline = _timeProvider.GetUtcNow() + timeout;
        var pollInterval = TimeSpan.FromMilliseconds(ServerConstants.HealthPollIntervalMilliseconds);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            store.IsLiveInstanceRunning(Environment.ProcessId, out var currentLiveState);
            var activeUrl = CliInstanceResolver.ResolveWebBaseUrl(instance, currentLiveState, _getEnv);
            var health = await _healthClient.ProbeHealthAsync(
                activeUrl,
                TimeSpan.FromSeconds(ServerConstants.HealthProbeTimeoutSeconds),
                cancellationToken).ConfigureAwait(false);

            if (health.IsHealthy)
            {
                writeLine($"NightCodeForge is running and healthy at {activeUrl}.");
                return ServerConstants.ExitCodeSuccess;
            }

            if (spawnedPid.HasValue &&
                _processController.HasProcessExited(spawnedPid.Value) &&
                currentLiveState is null)
            {
                writeError(
                    $"[ncf] NightCodeForge {modeLabel} (PID {spawnedPid.Value}) exited before becoming healthy. " +
                    "Run 'ncf server logs' to inspect startup diagnostics.");
                return ServerConstants.ExitCodeFailure;
            }

            if (_timeProvider.GetUtcNow() >= deadline)
            {
                writeError(
                    $"[ncf] Timed out after {timeout.TotalSeconds:0.#}s waiting for NightCodeForge to become healthy at {activeUrl}. " +
                    "Run 'ncf server logs' to inspect startup progress.");
                return ServerConstants.ExitCodeFailure;
            }

            await Task.Delay(pollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int> ExecuteStatusAsync(
        CliResolvedInstance instance,
        bool asJson,
        Action<string> writeLine,
        CancellationToken cancellationToken)
    {
        var store = new InstanceLifecycleStateStore(instance.LifecycleStateFilePath, _livenessChecker);
        var assessment = store.InspectPreviousRun(Environment.ProcessId);
        var liveState = assessment.Kind == PreviousInstanceAssessmentKind.AnotherInstanceStillRunning
            ? assessment.PreviousState
            : null;
        var baseUrl = CliInstanceResolver.ResolveWebBaseUrl(instance, liveState, _getEnv);

        var health = await _healthClient.ProbeHealthAsync(
            baseUrl,
            TimeSpan.FromSeconds(ServerConstants.HealthProbeTimeoutSeconds),
            cancellationToken).ConfigureAwait(false);

        var launcherProcesses = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.LauncherProcessNames);
        var webProcesses = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.WebProcessNames);
        var launcherRunning = launcherProcesses.Count > 0;

        string status;
        int exitCode;
        if (health.IsHealthy)
        {
            status = ServerConstants.StatusRunningHealthy;
            exitCode = ServerConstants.ExitCodeSuccess;
        }
        else if (liveState is not null || launcherRunning || webProcesses.Count > 0 || health.IsReachable)
        {
            status = ServerConstants.StatusRunningUnhealthy;
            exitCode = ServerConstants.ExitCodeFailure;
        }
        else
        {
            status = ServerConstants.StatusStopped;
            exitCode = ServerConstants.ExitCodeFailure;
        }

        var pid = liveState?.ProcessId ?? webProcesses.FirstOrDefault()?.ProcessId;
        long? uptimeSeconds = liveState is not null
            ? Math.Max(0L, (long)(_timeProvider.GetUtcNow() - liveState.RecordedStartedAtUtc).TotalSeconds)
            : null;

        var previousRunKind = assessment.Kind is PreviousInstanceAssessmentKind.None or PreviousInstanceAssessmentKind.AnotherInstanceStillRunning
            ? null
            : assessment.Kind.ToString();

        var diagnostic = health.IsHealthy
            ? null
            : health.Diagnostic ?? assessment.DiagnosticError;

        var snapshot = new ServerStatusSnapshot(
            Status: status,
            Healthy: health.IsHealthy,
            InstallRoot: instance.InstallRoot,
            Url: baseUrl,
            Pid: pid,
            SessionId: liveState?.SessionId,
            Version: liveState?.Version ?? assessment.PreviousState?.Version,
            UptimeSeconds: uptimeSeconds,
            OwnershipState: health.Response?.OwnershipState,
            BootId: health.Response?.BootId,
            LauncherRunning: launcherRunning,
            PreviousRunKind: previousRunKind,
            Diagnostic: diagnostic);

        if (asJson)
        {
            writeLine(JsonSerializer.Serialize(snapshot, JsonOutputOptions));
            return exitCode;
        }

        writeLine($"Status:        {snapshot.Status}");
        writeLine($"URL:           {snapshot.Url}");
        writeLine($"Install Root:  {snapshot.InstallRoot}");
        if (snapshot.Pid.HasValue)
        {
            writeLine($"PID:           {snapshot.Pid.Value}");
        }
        if (snapshot.UptimeSeconds.HasValue)
        {
            writeLine($"Uptime:        {FormatDuration(TimeSpan.FromSeconds(snapshot.UptimeSeconds.Value))}");
        }
        if (!string.IsNullOrWhiteSpace(snapshot.Version))
        {
            writeLine($"Version:       {snapshot.Version}");
        }
        if (!string.IsNullOrWhiteSpace(snapshot.SessionId))
        {
            writeLine($"Session ID:    {snapshot.SessionId}");
        }
        if (!string.IsNullOrWhiteSpace(snapshot.OwnershipState))
        {
            writeLine($"Ownership:     {snapshot.OwnershipState}");
        }
        writeLine($"Launcher:      {(snapshot.LauncherRunning ? "Running" : "Stopped")}");
        if (!string.IsNullOrWhiteSpace(snapshot.PreviousRunKind))
        {
            writeLine($"Previous Run:  {snapshot.PreviousRunKind}");
        }
        if (!string.IsNullOrWhiteSpace(snapshot.Diagnostic))
        {
            writeLine($"Diagnostic:    {snapshot.Diagnostic}");
        }

        return exitCode;
    }

    private async Task<int> ExecuteStopAsync(
        CliResolvedInstance instance,
        TimeSpan timeout,
        bool force,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var store = new InstanceLifecycleStateStore(instance.LifecycleStateFilePath, _livenessChecker);
        var isLive = store.IsLiveInstanceRunning(Environment.ProcessId, out var liveState);
        var launcherProcesses = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.LauncherProcessNames);
        var webProcesses = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.WebProcessNames);
        var baseUrl = CliInstanceResolver.ResolveWebBaseUrl(instance, liveState, _getEnv);
        var health = await _healthClient.ProbeHealthAsync(
            baseUrl,
            TimeSpan.FromSeconds(ServerConstants.HealthProbeTimeoutSeconds),
            cancellationToken).ConfigureAwait(false);

        if (!isLive && launcherProcesses.Count == 0 && webProcesses.Count == 0 && !health.IsReachable)
        {
            writeLine("NightCodeForge server is already stopped.");
            return ServerConstants.ExitCodeSuccess;
        }

        if (!force && health.IsReachable && CliInstanceResolver.IsExplicitLoopbackUri(baseUrl))
        {
            writeLine($"Requesting graceful shutdown at {baseUrl}...");
            var accepted = await _healthClient.RequestShutdownAsync(
                baseUrl,
                TimeSpan.FromSeconds(ServerConstants.HealthProbeTimeoutSeconds),
                cancellationToken).ConfigureAwait(false);

            if (accepted)
            {
                var stoppedGracefully = await WaitForServerStoppedAsync(
                    instance,
                    store,
                    baseUrl,
                    timeout,
                    cancellationToken).ConfigureAwait(false);

                if (stoppedGracefully)
                {
                    writeLine("NightCodeForge server stopped cleanly.");
                    return ServerConstants.ExitCodeSuccess;
                }

                writeError($"[ncf] Graceful shutdown did not complete within {timeout.TotalSeconds:0.#}s; falling back to process termination.");
            }
        }
        else if (!force && health.IsReachable && !CliInstanceResolver.IsExplicitLoopbackUri(baseUrl))
        {
            writeError($"[ncf] Skipping HTTP shutdown request for non-loopback URL '{baseUrl}'; using OS process termination.");
        }

        // Fallback / --force: stop launcher watchdogs FIRST so they cannot respawn the Web host.
        var allStopped = true;
        foreach (var launcher in _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.LauncherProcessNames))
        {
            var stopped = await _processController.StopProcessAsync(launcher.ProcessId, timeout, force, cancellationToken).ConfigureAwait(false);
            if (!stopped)
            {
                writeError($"[ncf] Failed to stop launcher process '{launcher.ProcessName}' (PID {launcher.ProcessId}).");
                allStopped = false;
            }
        }

        // Prefer the exact recorded PID from instance-lifecycle.json first.
        var stoppedPids = new HashSet<int>();
        if (store.IsLiveInstanceRunning(Environment.ProcessId, out var currentLiveState) && currentLiveState is not null)
        {
            stoppedPids.Add(currentLiveState.ProcessId);
            var stopped = await _processController.StopProcessAsync(currentLiveState.ProcessId, timeout, force, cancellationToken).ConfigureAwait(false);
            if (!stopped)
            {
                writeError($"[ncf] Failed to stop Web host process (PID {currentLiveState.ProcessId}).");
                allStopped = false;
            }
        }

        // Stop any remaining NightCodeForge.Web processes matching this install root (or fallback when path inaccessible).
        foreach (var webProc in _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.WebProcessNames))
        {
            if (stoppedPids.Contains(webProc.ProcessId))
            {
                continue;
            }

            var stopped = await _processController.StopProcessAsync(webProc.ProcessId, timeout, force, cancellationToken).ConfigureAwait(false);
            if (!stopped)
            {
                writeError($"[ncf] Failed to stop Web host process '{webProc.ProcessName}' (PID {webProc.ProcessId}).");
                allStopped = false;
            }
        }

        if (!allStopped)
        {
            return ServerConstants.ExitCodeFailure;
        }

        var remainingLaunchers = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.LauncherProcessNames);
        var remainingWeb = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.WebProcessNames);
        if (remainingLaunchers.Count > 0 || remainingWeb.Count > 0)
        {
            writeError("[ncf] One or more NightCodeForge processes remain alive after stop attempt.");
            return ServerConstants.ExitCodeFailure;
        }

        writeLine("NightCodeForge server stopped.");
        return ServerConstants.ExitCodeSuccess;
    }

    private async Task<int> ExecuteRestartAsync(
        CliResolvedInstance instance,
        ServerOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        var stopTimeout = TimeSpan.FromSeconds(options.TimeoutSeconds ?? ServerConstants.DefaultStopTimeoutSeconds);
        var stopExit = await ExecuteStopAsync(instance, stopTimeout, options.Force, writeLine, writeError, cancellationToken).ConfigureAwait(false);
        if (stopExit != ServerConstants.ExitCodeSuccess)
        {
            return stopExit;
        }

        var startTimeout = TimeSpan.FromSeconds(options.TimeoutSeconds ?? ServerConstants.DefaultStartTimeoutSeconds);
        return await StartAndWaitAsync(
            instance,
            startTimeout,
            options.NoWait,
            foreground: false,
            writeLine,
            writeError,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecuteLogsAsync(
        CliResolvedInstance instance,
        ServerOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        if (options.Follow)
        {
            await _logTailer.FollowAsync(
                instance,
                options.Launcher,
                options.TailLines,
                writeLine,
                writeError,
                TimeSpan.FromMilliseconds(ServerConstants.LogFollowPollIntervalMilliseconds),
                cancellationToken).ConfigureAwait(false);
            return ServerConstants.ExitCodeSuccess;
        }

        var targetFile = _logTailer.ResolveTargetLogFile(instance, options.Launcher);
        if (string.IsNullOrWhiteSpace(targetFile) || !File.Exists(targetFile))
        {
            var kind = options.Launcher ? "launcher" : "server";
            var effectiveLogsDir = !string.IsNullOrWhiteSpace(targetFile)
                ? Path.GetDirectoryName(targetFile) ?? instance.LogsDirectory
                : instance.LogsDirectory;
            writeError($"[ncf] No {kind} log file found in '{effectiveLogsDir}'.");
            return ServerConstants.ExitCodeFailure;
        }

        try
        {
            foreach (var line in _logTailer.ReadTailLines(targetFile, options.TailLines))
            {
                writeLine(line);
            }

            return ServerConstants.ExitCodeSuccess;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            writeError($"[ncf] Failed to read log file '{targetFile}': {ex.Message}");
            return ServerConstants.ExitCodeFailure;
        }
    }

    private async Task<bool> WaitForServerStoppedAsync(
        CliResolvedInstance instance,
        InstanceLifecycleStateStore store,
        string baseUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = _timeProvider.GetUtcNow() + timeout;
        var pollInterval = TimeSpan.FromMilliseconds(ServerConstants.StopPollIntervalMilliseconds);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var stillLive = store.IsLiveInstanceRunning(Environment.ProcessId, out _);
            var launchers = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.LauncherProcessNames);
            var webProcs = _processController.FindMatchingProcesses(instance.InstallRoot, ServerConstants.WebProcessNames);
            var health = await _healthClient.ProbeHealthAsync(
                baseUrl,
                TimeSpan.FromSeconds(1),
                cancellationToken).ConfigureAwait(false);

            if (!stillLive && launchers.Count == 0 && webProcs.Count == 0 && !health.IsReachable)
            {
                return true;
            }

            if (_timeProvider.GetUtcNow() >= deadline)
            {
                return false;
            }

            await Task.Delay(pollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalDays >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalDays}d {elapsed.Hours}h {elapsed.Minutes}m {elapsed.Seconds}s");
        }

        if (elapsed.TotalHours >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m {elapsed.Seconds}s");
        }

        if (elapsed.TotalMinutes >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalSeconds}s");
    }
}
