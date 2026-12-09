namespace NightCodeForge.Core.Security;

/// <summary>
/// Canonical constants for security scanners, DataBag statuses, settings persistence keys, and stage configuration parameters.
/// </summary>
public static class SecurityConstants
{
    public const int MaxPersistedFindingsPerReport = 200;

    public const string DevSkimScannerName = "DevSkim SAST";
    public const string CustomSastScannerName = "Custom SAST";
    public const string DevSkimToolCommand = "devskim";
    public const string DevSkimPackageId = "Microsoft.CST.DevSkim.CLI";

    public const string DiffGuardScannerName = "DiffGuard";
    public const string DiffGuardToolCommand = "diffguard";
    public const string DiffGuardPackageId = "Pmad.DiffGuard";

    public const string SastGateName = "sast";
    public const string SecurityGuardrailGateName = "security-guardrail";
    public const string SecurityReportMetadataEnvelopeProperty = "SecurityReport";

    public const string DiffGuardApiKeyEnvironmentVariable = "DIFFGUARD_API_KEY";
    public const string WslEnvEnvironmentVariable = "WSLENV";
    public const string LlmJudgeUnavailableRuleId = "LLM-JUDGE-UNAVAILABLE";
    public const string DiffGuardExfiltrationDomainRuleId = "NET-URL-002";
    public const string DiffGuardRiskDetectedRuleId = "DIFFGUARD-RISK-DETECTED";
    public const string DiffGuardProviderOllama = "ollama";
    public const string DiffGuardProviderOpenAi = "openai";

    public const string SastGateStatusPassed = "passed";
    public const string SastGateStatusWarning = "warning";
    public const string SastGateStatusFailed = "failed";
    public const string SastGateStatusSkipped = "skipped";
    public const string SastGateStatusDisabled = "disabled";

    public const string GlobalSecuritySettingsKey = "SecuritySettings";
    public const string WorkspaceSecuritySettingsKeyPrefix = "SecuritySettings:Workspace:";
    public const string WorkspaceSecurityAllowlistsKeyPrefix = "SecuritySettings:WorkspaceAllowlists:";

    public static string WorkspaceSecuritySettingsKey(int workspaceId) => $"{WorkspaceSecuritySettingsKeyPrefix}{workspaceId}";
    public static string WorkspaceSecurityAllowlistsKey(int workspaceId) => $"{WorkspaceSecurityAllowlistsKeyPrefix}{workspaceId}";

    public static readonly IReadOnlyList<string> DefaultDevSkimIgnoreGlobs =
    [
        "**/.git/**",
        "**/bin/**",
        "**/obj/**",
        "**/node_modules/**",
        "**/TestResults/**",
        "**/target/**",
        "**/.nightcodeforge/**"
    ];

    public const string StageParamEnabled = "Enabled";
    public const string StageParamFailSeverity = "FailSeverity";
    public const string StageParamMinimumRiskSeverity = "MinimumRiskSeverity";
    public const string StageParamIgnoreRules = "IgnoreRules";
    public const string StageParamIgnoreGlobs = "IgnoreGlobs";
    public const string StageParamAllowMissingTool = "AllowMissingTool";
    public const string StageParamTimeoutSeconds = "TimeoutSeconds";
    public const string StageParamCustomCommand = "CustomCommand";
}
