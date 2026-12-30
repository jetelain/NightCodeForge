namespace NightCodeForge.Core.Execution;

/// <summary>
/// Standard environment variable keys and defaults for deterministic, non-interactive .NET CLI execution.
/// </summary>
public static class DotNetCliEnvironmentConstants
{
    public const string TelemetryOptOutEnvVar = "DOTNET_CLI_TELEMETRY_OPTOUT";
    public const string NoLogoEnvVar = "DOTNET_NOLOGO";
    public const string MsBuildDisableNodeReuseEnvVar = "MSBUILDDISABLENODEREUSE";
    public const string RollForwardEnvVar = "DOTNET_ROLL_FORWARD";
    public const string CliUiLanguageEnvVar = "DOTNET_CLI_UI_LANGUAGE";
    public const string CliHomeEnvVar = "DOTNET_CLI_HOME";

    public const string EnabledFlagValue = "1";
    public const string RollForwardLatestMajor = "LatestMajor";
    public const string EnglishUiLanguage = "en";

    /// <summary>
    /// Creates an environment dictionary seeded with standard .NET CLI hygiene variables
    /// and overlaid with any caller-specified <paramref name="overrides"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> CreateHygieneEnvironment(
        IReadOnlyDictionary<string, string>? overrides = null,
        bool includeRollForward = false,
        StringComparer? comparer = null)
    {
        var env = new Dictionary<string, string>(comparer ?? StringComparer.Ordinal)
        {
            [TelemetryOptOutEnvVar] = EnabledFlagValue,
            [NoLogoEnvVar] = EnabledFlagValue,
            [MsBuildDisableNodeReuseEnvVar] = EnabledFlagValue,
            [CliUiLanguageEnvVar] = EnglishUiLanguage
        };

        if (includeRollForward)
        {
            env[RollForwardEnvVar] = RollForwardLatestMajor;
        }

        if (overrides != null)
        {
            foreach (var (key, value) in overrides)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    env[key] = value;
                }
            }
        }

        return env;
    }
}
