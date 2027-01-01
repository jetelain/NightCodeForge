using NightCodeForge.Cli.Common;

namespace NightCodeForge.Cli.Server;

public enum ServerSubcommand
{
    Status = 0,
    Start = 1,
    Stop = 2,
    Restart = 3,
    Logs = 4
}

public static class ServerConstants
{
    public const int ExitCodeSuccess = 0;
    public const int ExitCodeFailure = 1;
    public const int ExitCodeUsageOrConfigError = 2;

    public const int DefaultStartTimeoutSeconds = 30;
    public const int DefaultStopTimeoutSeconds = 10;
    public const int DefaultTailLines = 50;
    public const int HealthProbeTimeoutSeconds = 2;
    public const int HealthPollIntervalMilliseconds = 250;
    public const int StopPollIntervalMilliseconds = 200;
    public const int LogFollowPollIntervalMilliseconds = 250;
    public const int ForceKillWaitSeconds = 5;

    public const string HealthEndpointPath = "/api/handoff/health";
    public const string ShutdownEndpointPath = "/api/handoff/shutdown";

    public const string StatusRunningHealthy = "Running (Healthy)";
    public const string StatusRunningUnhealthy = "Running (Starting/Unhealthy)";
    public const string StatusStopped = "Stopped";

    public static readonly IReadOnlySet<string> LauncherProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ncf-web",
        "nightcodeforge-web"
    };

    public static readonly IReadOnlySet<string> WebProcessNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "NightCodeForge.Web"
    };
}

public sealed class ServerOptions
{
    public ServerSubcommand Subcommand { get; set; }
    public string? InstallDir { get; set; }
    public bool Json { get; set; }
    public int? TimeoutSeconds { get; set; }
    public bool NoWait { get; set; }
    public bool Foreground { get; set; }
    public bool Force { get; set; }
    public int TailLines { get; set; } = ServerConstants.DefaultTailLines;
    public bool Follow { get; set; }
    public bool Launcher { get; set; }
}

public sealed record ServerHealthResponse(bool Ready, string? OwnershipState, string? BootId);

public sealed record ServerHealthProbeResult(
    bool IsReachable,
    bool IsHealthy,
    ServerHealthResponse? Response,
    string? Diagnostic);

public sealed record ServerStatusSnapshot(
    string Status,
    bool Healthy,
    string InstallRoot,
    string Url,
    int? Pid,
    string? SessionId,
    string? Version,
    long? UptimeSeconds,
    string? OwnershipState,
    string? BootId,
    bool LauncherRunning,
    string? PreviousRunKind,
    string? Diagnostic);

public sealed record ServerProcessInfo(
    int ProcessId,
    string ProcessName,
    string? ExecutablePath);

public interface IServerHealthClient
{
    Task<ServerHealthProbeResult> ProbeHealthAsync(
        string baseUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken);

    Task<bool> RequestShutdownAsync(
        string baseUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

public interface IServerProcessController
{
    IReadOnlyList<ServerProcessInfo> FindMatchingProcesses(
        string installRoot,
        IReadOnlySet<string> processNames);

    bool TryGetProcessById(int pid, out ServerProcessInfo? info);

    bool TryStartDetached(
        ResolvedExecutable executable,
        string workingDirectory,
        out int? processId,
        out string? warning,
        out string? error);

    Task<int> RunAttachedAsync(
        ResolvedExecutable executable,
        string workingDirectory,
        CancellationToken cancellationToken);

    Task<bool> StopProcessAsync(
        int pid,
        TimeSpan graceTimeout,
        bool force,
        CancellationToken cancellationToken);

    bool HasProcessExited(int pid);
}
