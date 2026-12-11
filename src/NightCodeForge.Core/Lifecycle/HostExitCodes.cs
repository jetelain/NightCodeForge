namespace NightCodeForge.Core.Lifecycle;

/// <summary>
/// Canonical process exit codes shared between <c>NightCodeForge.Web</c> and <c>NightCodeForge.Launcher</c>.
/// </summary>
public static class HostExitCodes
{
    public const int ExitCodeSuccess = 0;
    public const int ExitCodeConfigurationError = 2;
    public const int ExitCodeRestartRequested = 75;
}
