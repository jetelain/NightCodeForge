namespace NightCodeForge.Web.Lifecycle;

using NightCodeForge.Infrastructure.Configuration;

/// <summary>
/// Immutable metadata describing the running host instance for lifecycle logging.
/// </summary>
public sealed record HostLifecycleInfo(
    int ProcessId,
    string SessionId,
    string Version,
    string EnvironmentName,
    string ContentRootPath,
    string LogsDirectory,
    UserConfigLoadStatus UserConfigStatus,
    DateTimeOffset ProcessStartedAtUtc,
    string OsDescription,
    string FrameworkDescription);
