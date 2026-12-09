using System.Globalization;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Configuration options for deterministic DevSkim SAST scanning and custom SAST overrides.
/// </summary>
public class SecuritySastOptions
{
    public bool Enabled { get; set; } = true;
    public SecurityFindingSeverity FailSeverity { get; set; } = SecurityFindingSeverity.High;
    public List<string> IgnoreRules { get; set; } = new();
    public List<string> IgnoreGlobs { get; set; } = new();
    public bool AllowMissingTool { get; set; }
    public int TimeoutSeconds { get; set; } = WorkflowDefaults.DefaultSastTimeoutSeconds;
    public string? CustomCommand { get; set; }

    public SecuritySastOptions Clone() => new()
    {
        Enabled = Enabled,
        FailSeverity = FailSeverity,
        IgnoreRules = IgnoreRules != null ? new List<string>(IgnoreRules) : new List<string>(),
        IgnoreGlobs = IgnoreGlobs != null ? new List<string>(IgnoreGlobs) : new List<string>(),
        AllowMissingTool = AllowMissingTool,
        TimeoutSeconds = TimeoutSeconds,
        CustomCommand = CustomCommand
    };
}

/// <summary>
/// Configuration options, thresholds, allowlists, and LLM judge settings for DiffGuard post-review security screening.
/// </summary>
public class SecurityGuardrailOptions
{
    public bool Enabled { get; set; } = true;
    public SecurityFindingSeverity MinimumRiskSeverity { get; set; } = SecurityFindingSeverity.Medium;
    public int TimeoutSeconds { get; set; } = WorkflowDefaults.DefaultSecurityGuardrailTimeoutSeconds;

    // Blast Radius Thresholds
    public double MaxCodebaseImpactPercent { get; set; } = 10.0;
    public double MaxFileImpactPercent { get; set; } = 15.0;
    public int MaxChangedFiles { get; set; } = 50;
    public int MaxChangedLines { get; set; } = 3_000;

    // Payload, Entropy & Obfuscation Thresholds
    public double ShannonEntropyThreshold { get; set; } = 4.95;
    public int EntropyMinStringLength { get; set; } = 20;
    public int MinSuspiciousBase64Length { get; set; } = 64;
    public int MinSuspiciousHexLength { get; set; } = 64;
    public int MaxLineLength { get; set; } = 500;

    // Allowlists & Exclusions
    public List<string> WellKnownSafeDomains { get; set; } =
    [
        "localhost",
        "example.com", "*.example.com",
        "example.org", "*.example.org",
        "example.net", "*.example.net",
        "*.local", "*.test", "*.invalid",
        "pmad.net", "*.pmad.net",
        "nuget.org", "*.nuget.org",
        "microsoft.com", "*.microsoft.com",
        "github.com", "*.github.com",
        "githubusercontent.com", "*.githubusercontent.com",
        "w3.org", "*.w3.org",
        "npmjs.org", "*.npmjs.org",
        "npmjs.com", "*.npmjs.com",
        "pypi.org", "*.pypi.org",
        "python.org", "*.python.org",
        "crates.io", "*.crates.io",
        "golang.org", "*.golang.org",
        "pkg.go.dev",
        "openapis.org", "*.openapis.org",
        "json-schema.org", "*.json-schema.org"
    ];

    public List<string> AllowedIpAddresses { get; set; } = [];

    public List<string> WellKnownSafePackages { get; set; } =
    [
        "Microsoft.*", "System.*", "Pmad.*"
    ];

    public List<string> WellKnownSafeTestPackages { get; set; } =
    [
        "Microsoft.*", "System.*",
        "xunit", "xunit.*",
        "NUnit", "NUnit.*",
        "AwesomeAssertions", "AwesomeAssertions.*",
        "FluentAssertions", "FluentAssertions.*",
        "Moq", "Moq.*",
        "NSubstitute", "NSubstitute.*",
        "MSTest.*",
        "coverlet.*",
        "Verify.*",
        "Bogus"
    ];

    public List<string> AllowedImageExtensions { get; set; } = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico"];
    public List<string> MaxLineLengthExcludedExtensions { get; set; } = [".md", ".markdown", ".txt", ".svg"];
    public List<string> ExcludedFileGlobs { get; set; } = [];
    public List<string> TestFileGlobs { get; set; } = ["test/**", "tests/**"];
    public bool EnableTestTolerance { get; set; } = true;
    public bool FlagPrivateNetworkIps { get; set; } = false;
    public bool AllowUnverifiedImageExtensionsWhenStreamUnavailable { get; set; } = false;

    // LLM Judge Settings
    public bool EnableLlmJudge { get; set; } = true;
    public List<string> PreferredJudgeModels { get; set; } = ["jetelain/Flint", "jetelain/Gemma-4-26B-A4B"];
    public string? ExplicitJudgeModelId { get; set; }
    public int MaxJudgeChunkBytes { get; set; } = 120_000;
    public bool FilterDeletedLines { get; set; } = false;
    public int MaxConsecutiveDeletedLines { get; set; } = 3;
    public bool FailClosedOnError { get; set; } = true;

    public SecurityGuardrailOptions Clone() => new()
    {
        Enabled = Enabled,
        MinimumRiskSeverity = MinimumRiskSeverity,
        TimeoutSeconds = TimeoutSeconds,
        MaxCodebaseImpactPercent = MaxCodebaseImpactPercent,
        MaxFileImpactPercent = MaxFileImpactPercent,
        MaxChangedFiles = MaxChangedFiles,
        MaxChangedLines = MaxChangedLines,
        ShannonEntropyThreshold = ShannonEntropyThreshold,
        EntropyMinStringLength = EntropyMinStringLength,
        MinSuspiciousBase64Length = MinSuspiciousBase64Length,
        MinSuspiciousHexLength = MinSuspiciousHexLength,
        MaxLineLength = MaxLineLength,
        WellKnownSafeDomains = CloneList(WellKnownSafeDomains),
        AllowedIpAddresses = CloneList(AllowedIpAddresses),
        WellKnownSafePackages = CloneList(WellKnownSafePackages),
        WellKnownSafeTestPackages = CloneList(WellKnownSafeTestPackages),
        AllowedImageExtensions = CloneList(AllowedImageExtensions),
        MaxLineLengthExcludedExtensions = CloneList(MaxLineLengthExcludedExtensions),
        ExcludedFileGlobs = CloneList(ExcludedFileGlobs),
        TestFileGlobs = CloneList(TestFileGlobs),
        EnableTestTolerance = EnableTestTolerance,
        FlagPrivateNetworkIps = FlagPrivateNetworkIps,
        AllowUnverifiedImageExtensionsWhenStreamUnavailable = AllowUnverifiedImageExtensionsWhenStreamUnavailable,
        EnableLlmJudge = EnableLlmJudge,
        PreferredJudgeModels = CloneList(PreferredJudgeModels),
        ExplicitJudgeModelId = string.IsNullOrWhiteSpace(ExplicitJudgeModelId) ? null : ExplicitJudgeModelId.Trim(),
        MaxJudgeChunkBytes = MaxJudgeChunkBytes,
        FilterDeletedLines = FilterDeletedLines,
        MaxConsecutiveDeletedLines = MaxConsecutiveDeletedLines,
        FailClosedOnError = FailClosedOnError
    };

    private static List<string> CloneList(List<string>? source) =>
        source != null ? new List<string>(source) : new List<string>();
}

/// <summary>
/// Unified security configuration container persisted globally and optionally per workspace.
/// </summary>
public class SecuritySettings
{
    public SecuritySastOptions Sast { get; set; } = new();
    public SecurityGuardrailOptions Guardrail { get; set; } = new();

    public SecuritySettings Clone() => new()
    {
        Sast = Sast != null ? Sast.Clone() : new SecuritySastOptions(),
        Guardrail = Guardrail != null ? Guardrail.Clone() : new SecurityGuardrailOptions()
    };
}

/// <summary>
/// Sparse workspace-level 1-click allowlist additions that preserve inheritance from global settings
/// and repository <c>.nightcodeforge/config.json</c> scalar policies.
/// </summary>
public class SecurityAllowlistAdditions
{
    public List<string> SastIgnoreRules { get; set; } = new();
    public List<string> WellKnownSafeDomains { get; set; } = new();
    public List<string> WellKnownSafePackages { get; set; } = new();

    public bool IsEmpty =>
        (SastIgnoreRules == null || SastIgnoreRules.Count == 0) &&
        (WellKnownSafeDomains == null || WellKnownSafeDomains.Count == 0) &&
        (WellKnownSafePackages == null || WellKnownSafePackages.Count == 0);

    public SecurityAllowlistAdditions Clone() => new()
    {
        SastIgnoreRules = SastIgnoreRules != null ? new List<string>(SastIgnoreRules) : new List<string>(),
        WellKnownSafeDomains = WellKnownSafeDomains != null ? new List<string>(WellKnownSafeDomains) : new List<string>(),
        WellKnownSafePackages = WellKnownSafePackages != null ? new List<string>(WellKnownSafePackages) : new List<string>()
    };
}

/// <summary>
/// Shared validation for <see cref="SecuritySettings"/> and <see cref="SecurityGuardrailOptions"/>.
/// </summary>
public static class SecuritySettingsValidator
{
    public static void ValidateOrThrow(SecuritySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Sast == null)
        {
            throw new SecurityConfigurationException(
                $"Security settings section '{nameof(SecuritySettings.Sast)}' cannot be null.");
        }

        if (settings.Guardrail == null)
        {
            throw new SecurityConfigurationException(
                $"Security settings section '{nameof(SecuritySettings.Guardrail)}' cannot be null.");
        }

        if (settings.Sast.TimeoutSeconds <= 0)
        {
            throw new SecurityConfigurationException(
                $"Invalid SAST timeout '{settings.Sast.TimeoutSeconds}' for '{nameof(SecuritySastOptions.TimeoutSeconds)}'. Timeout must be greater than 0 seconds.");
        }

        if (!Enum.IsDefined(typeof(SecurityFindingSeverity), settings.Sast.FailSeverity))
        {
            throw new SecurityConfigurationException(
                $"Invalid SAST severity '{settings.Sast.FailSeverity}' for '{nameof(SecuritySastOptions.FailSeverity)}'.");
        }

        var g = settings.Guardrail;
        if (g.TimeoutSeconds <= 0)
        {
            throw new SecurityConfigurationException(
                $"Invalid guardrail timeout '{g.TimeoutSeconds}' for '{nameof(SecurityGuardrailOptions.TimeoutSeconds)}'. Timeout must be greater than 0 seconds.");
        }

        ValidateMinimumRiskSeverityOrThrow(g.MinimumRiskSeverity, nameof(SecurityGuardrailOptions.MinimumRiskSeverity));

        if (!double.IsFinite(g.MaxCodebaseImpactPercent) || g.MaxCodebaseImpactPercent <= 0 || g.MaxCodebaseImpactPercent > 100)
        {
            throw new SecurityConfigurationException(
                $"Invalid '{nameof(SecurityGuardrailOptions.MaxCodebaseImpactPercent)}' value '{g.MaxCodebaseImpactPercent}'. Value must be in (0, 100].");
        }

        if (!double.IsFinite(g.MaxFileImpactPercent) || g.MaxFileImpactPercent <= 0 || g.MaxFileImpactPercent > 100)
        {
            throw new SecurityConfigurationException(
                $"Invalid '{nameof(SecurityGuardrailOptions.MaxFileImpactPercent)}' value '{g.MaxFileImpactPercent}'. Value must be in (0, 100].");
        }

        if (g.MaxChangedFiles <= 0 || g.MaxChangedLines <= 0)
        {
            throw new SecurityConfigurationException(
                "Blast radius limits (MaxChangedFiles and MaxChangedLines) must be greater than 0.");
        }

        if (!double.IsFinite(g.ShannonEntropyThreshold) || g.ShannonEntropyThreshold <= 0 ||
            g.EntropyMinStringLength <= 0 || g.MinSuspiciousBase64Length <= 0 ||
            g.MinSuspiciousHexLength <= 0 || g.MaxLineLength <= 0)
        {
            throw new SecurityConfigurationException(
                "Payload and entropy thresholds must be positive.");
        }

        if (g.MaxJudgeChunkBytes <= 0 || g.MaxConsecutiveDeletedLines < 0)
        {
            throw new SecurityConfigurationException(
                "LLM judge chunk limit must be positive and MaxConsecutiveDeletedLines must be non-negative.");
        }
    }

    public static void ValidateMinimumRiskSeverityOrThrow(SecurityFindingSeverity severity, string settingName)
    {
        if (!Enum.IsDefined(typeof(SecurityFindingSeverity), severity) || severity == SecurityFindingSeverity.Info)
        {
            throw new SecurityConfigurationException(
                $"Invalid guardrail severity '{severity}' for '{settingName}'. DiffGuard supports Low, Medium, High, or Critical.");
        }
    }
}

/// <summary>
/// Resolves effective <see cref="SecurityGuardrailOptions"/> by applying optional stage-level overrides.
/// </summary>
public static class SecurityGuardrailOptionsResolver
{
    public static SecurityGuardrailOptions Resolve(
        SecurityGuardrailOptions? baseOptions,
        DeterministicStageConfig? stageConfig)
    {
        var effective = baseOptions != null ? baseOptions.Clone() : new SecurityGuardrailOptions();
        if (stageConfig?.ExtraParameters is { Count: > 0 } extraParameters)
        {
            if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamEnabled, out var enabledRaw))
            {
                if (!bool.TryParse(enabledRaw, out var enabledVal))
                {
                    throw new SecurityConfigurationException(
                        $"Invalid boolean '{enabledRaw}' for stage parameter '{SecurityConstants.StageParamEnabled}'.");
                }
                effective.Enabled = enabledVal;
            }

            if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamMinimumRiskSeverity, out var minSevRaw))
            {
                effective.MinimumRiskSeverity = SecuritySeverityParser.ParseOrThrow(
                    minSevRaw,
                    $"ExtraParameters.{SecurityConstants.StageParamMinimumRiskSeverity}");
                SecuritySettingsValidator.ValidateMinimumRiskSeverityOrThrow(
                    effective.MinimumRiskSeverity,
                    $"ExtraParameters.{SecurityConstants.StageParamMinimumRiskSeverity}");
            }
            else if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamFailSeverity, out var failSevRaw))
            {
                effective.MinimumRiskSeverity = SecuritySeverityParser.ParseOrThrow(
                    failSevRaw,
                    $"ExtraParameters.{SecurityConstants.StageParamFailSeverity}");
                SecuritySettingsValidator.ValidateMinimumRiskSeverityOrThrow(
                    effective.MinimumRiskSeverity,
                    $"ExtraParameters.{SecurityConstants.StageParamFailSeverity}");
            }

            if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamTimeoutSeconds, out var timeoutRaw))
            {
                if (!int.TryParse(timeoutRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeoutVal))
                {
                    throw new SecurityConfigurationException(
                        $"Invalid integer '{timeoutRaw}' for stage parameter '{SecurityConstants.StageParamTimeoutSeconds}'.");
                }
                if (timeoutVal <= 0)
                {
                    throw new SecurityConfigurationException(
                        $"Invalid guardrail timeout '{timeoutVal}' for 'ExtraParameters.{SecurityConstants.StageParamTimeoutSeconds}'. Timeout must be greater than 0 seconds.");
                }
                effective.TimeoutSeconds = timeoutVal;
            }
        }

        SecuritySettingsValidator.ValidateMinimumRiskSeverityOrThrow(
            effective.MinimumRiskSeverity,
            nameof(SecurityGuardrailOptions.MinimumRiskSeverity));

        if (effective.TimeoutSeconds <= 0)
        {
            throw new SecurityConfigurationException(
                $"Invalid guardrail timeout '{effective.TimeoutSeconds}' for '{nameof(SecurityGuardrailOptions.TimeoutSeconds)}'. Timeout must be greater than 0 seconds.");
        }

        return effective;
    }

    private static bool TryGetExtraParam(IDictionary<string, string> extraParameters, string key, out string value)
    {
        foreach (var kvp in extraParameters)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                value = kvp.Value.Trim();
                return true;
            }
        }

        value = string.Empty;
        return false;
    }
}

/// <summary>
/// Resolves effective <see cref="SecuritySastOptions"/> enforcing strict configuration precedence:
/// DataBag / stage ConfigurationJson > per-workspace UI override > .nightcodeforge/config.json > global UI settings > code defaults.
/// </summary>
public static class SecuritySastOptionsResolver
{
    private const string LegacySastCommandDataBagKey = nameof(WorkspaceProjectConfig.SastCommand);

    public static SecuritySastOptions Resolve(
        SecuritySastOptions? globalOptions,
        SecuritySastOptions? workspaceOverride,
        WorkspaceProjectConfig? repoConfig,
        DeterministicStageConfig? stageConfig,
        PipelineDataBag? dataBag,
        string? constructorCommandOverride = null,
        IReadOnlyCollection<string>? workspaceAdditionalIgnoreRules = null)
    {
        var effective = globalOptions != null ? globalOptions.Clone() : new SecuritySastOptions();
        effective.CustomCommand = string.IsNullOrWhiteSpace(effective.CustomCommand) ? null : effective.CustomCommand.Trim();
        NormalizeList(effective.IgnoreRules);
        NormalizeList(effective.IgnoreGlobs);

        // Layer 3: Repository .nightcodeforge/config.json
        if (repoConfig != null)
        {
            if (repoConfig.SastEnabled.HasValue)
            {
                effective.Enabled = repoConfig.SastEnabled.Value;
            }

            if (!string.IsNullOrWhiteSpace(repoConfig.SastFailSeverity))
            {
                effective.FailSeverity = SecuritySeverityParser.ParseOrThrow(
                    repoConfig.SastFailSeverity,
                    "sastFailSeverity (.nightcodeforge/config.json)");
            }

            MergeDistinct(effective.IgnoreRules, repoConfig.SastIgnoreRules);
            MergeDistinct(effective.IgnoreGlobs, repoConfig.SastIgnoreGlobs);

            if (repoConfig.SastAllowMissingTool.HasValue)
            {
                effective.AllowMissingTool = repoConfig.SastAllowMissingTool.Value;
            }

            if (repoConfig.SastTimeoutSeconds.HasValue)
            {
                ValidateTimeoutOrThrow(repoConfig.SastTimeoutSeconds.Value, "sastTimeoutSeconds (.nightcodeforge/config.json)");
                effective.TimeoutSeconds = repoConfig.SastTimeoutSeconds.Value;
            }

            if (!string.IsNullOrWhiteSpace(repoConfig.SastCommand))
            {
                effective.CustomCommand = repoConfig.SastCommand.Trim();
            }
        }

        // Layer 4: Per-workspace UI override (higher precedence than .nightcodeforge/config.json)
        if (workspaceOverride != null)
        {
            effective.Enabled = workspaceOverride.Enabled;
            effective.FailSeverity = workspaceOverride.FailSeverity;
            effective.AllowMissingTool = workspaceOverride.AllowMissingTool;
            ValidateTimeoutOrThrow(workspaceOverride.TimeoutSeconds, "Sast.TimeoutSeconds (workspace override)");
            effective.TimeoutSeconds = workspaceOverride.TimeoutSeconds;

            // Workspace override replaces global UI lists while preserving union with repo-level rules/globs
            var mergedRules = new List<string>();
            MergeDistinct(mergedRules, repoConfig?.SastIgnoreRules);
            MergeDistinct(mergedRules, workspaceOverride.IgnoreRules);
            effective.IgnoreRules = mergedRules;

            var mergedGlobs = new List<string>();
            MergeDistinct(mergedGlobs, repoConfig?.SastIgnoreGlobs);
            MergeDistinct(mergedGlobs, workspaceOverride.IgnoreGlobs);
            effective.IgnoreGlobs = mergedGlobs;

            effective.CustomCommand = !string.IsNullOrWhiteSpace(workspaceOverride.CustomCommand)
                ? workspaceOverride.CustomCommand.Trim()
                : (!string.IsNullOrWhiteSpace(repoConfig?.SastCommand) ? repoConfig.SastCommand.Trim() : null);
        }
        else if (workspaceAdditionalIgnoreRules is { Count: > 0 })
        {
            MergeDistinct(effective.IgnoreRules, workspaceAdditionalIgnoreRules);
        }

        // Layer 5: StageDefinition.ConfigurationJson (Command + ExtraParameters)
        if (stageConfig != null)
        {
            if (!string.IsNullOrWhiteSpace(stageConfig.Command))
            {
                effective.CustomCommand = stageConfig.Command.Trim();
            }

            ApplyStageExtraParameters(effective, stageConfig.ExtraParameters);
        }

        // Layer 6: PipelineDataBag dynamic override
        if (dataBag != null &&
            (dataBag.TryGet<string>(PipelineDataBagKeys.SastCommand, out var bagCommand) ||
             dataBag.TryGet<string>(LegacySastCommandDataBagKey, out bagCommand)) &&
            !string.IsNullOrWhiteSpace(bagCommand))
        {
            effective.CustomCommand = bagCommand.Trim();
        }

        // Layer 7: Explicit constructor command override (highest)
        if (!string.IsNullOrWhiteSpace(constructorCommandOverride))
        {
            effective.CustomCommand = constructorCommandOverride.Trim();
        }

        ValidateTimeoutOrThrow(effective.TimeoutSeconds, nameof(SecuritySastOptions.TimeoutSeconds));
        return effective;
    }

    private static void ApplyStageExtraParameters(
        SecuritySastOptions effective,
        IDictionary<string, string>? extraParameters)
    {
        if (extraParameters == null || extraParameters.Count == 0)
        {
            return;
        }

        if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamEnabled, out var enabledRaw))
        {
            if (!bool.TryParse(enabledRaw, out var enabledVal))
            {
                throw new SecurityConfigurationException($"Invalid boolean '{enabledRaw}' for stage parameter '{SecurityConstants.StageParamEnabled}'.");
            }
            effective.Enabled = enabledVal;
        }

        if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamFailSeverity, out var sevRaw))
        {
            effective.FailSeverity = SecuritySeverityParser.ParseOrThrow(sevRaw, $"ExtraParameters.{SecurityConstants.StageParamFailSeverity}");
        }

        if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamIgnoreRules, out var rulesRaw))
        {
            MergeDistinct(effective.IgnoreRules, SplitCsv(rulesRaw));
        }

        if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamIgnoreGlobs, out var globsRaw))
        {
            MergeDistinct(effective.IgnoreGlobs, SplitCsv(globsRaw));
        }

        if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamAllowMissingTool, out var allowMissingRaw))
        {
            if (!bool.TryParse(allowMissingRaw, out var allowMissingVal))
            {
                throw new SecurityConfigurationException($"Invalid boolean '{allowMissingRaw}' for stage parameter '{SecurityConstants.StageParamAllowMissingTool}'.");
            }
            effective.AllowMissingTool = allowMissingVal;
        }

        if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamTimeoutSeconds, out var timeoutRaw))
        {
            if (!int.TryParse(timeoutRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeoutVal))
            {
                throw new SecurityConfigurationException($"Invalid integer '{timeoutRaw}' for stage parameter '{SecurityConstants.StageParamTimeoutSeconds}'.");
            }
            ValidateTimeoutOrThrow(timeoutVal, $"ExtraParameters.{SecurityConstants.StageParamTimeoutSeconds}");
            effective.TimeoutSeconds = timeoutVal;
        }

        if (TryGetExtraParam(extraParameters, SecurityConstants.StageParamCustomCommand, out var customCmdRaw) &&
            !string.IsNullOrWhiteSpace(customCmdRaw))
        {
            effective.CustomCommand = customCmdRaw.Trim();
        }
    }

    private static bool TryGetExtraParam(IDictionary<string, string> extraParameters, string key, out string value)
    {
        foreach (var kvp in extraParameters)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                value = kvp.Value.Trim();
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static IEnumerable<string> SplitCsv(string csv) =>
        csv.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void NormalizeList(List<string> target)
    {
        var deduped = new List<string>();
        MergeDistinct(deduped, target);
        target.Clear();
        target.AddRange(deduped);
    }

    private static void MergeDistinct(List<string> target, IEnumerable<string>? additions)
    {
        if (additions == null)
        {
            return;
        }

        var existing = new HashSet<string>(target, StringComparer.OrdinalIgnoreCase);
        foreach (var raw in additions)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (existing.Add(trimmed))
            {
                target.Add(trimmed);
            }
        }
    }

    private static void ValidateTimeoutOrThrow(int timeoutSeconds, string settingName)
    {
        if (timeoutSeconds <= 0)
        {
            throw new SecurityConfigurationException(
                $"Invalid SAST timeout '{timeoutSeconds}' for '{settingName}'. Timeout must be greater than 0 seconds.");
        }
    }
}
