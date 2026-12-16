namespace NightCodeForge.Core.Domain;

/// <summary>
/// Shared constants for NightCodeForge CLI and workspace configuration bootstrapping.
/// </summary>
public static class NcfConstants
{
    public const string NcfVersion = "1.0.0";
    public const int DefaultCliCommandTimeoutSeconds = 180;
    public const string DefaultDbConnectionString = "Data Source=nightcodeforge.db;";
    public const string DefaultHangfireConnectionString = "Data Source=nightcodeforge_hangfire.db;";
    public const string WebCsprojFileName = "NightCodeForge.Web.csproj";
}
