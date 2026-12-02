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
/// Unified security configuration container persisted globally and optionally per workspace.
/// Extended with DiffGuard guardrail options in Step 12.7B.
/// </summary>
public class SecuritySettings
{
    public SecuritySastOptions Sast { get; set; } = new();

    public SecuritySettings Clone() => new()
    {
        Sast = Sast != null ? Sast.Clone() : new SecuritySastOptions()
    };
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
        string? constructorCommandOverride = null)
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
