using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Exceptions;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Snapshot;

/// <summary>
/// Unconditionally scrubs plaintext secrets, credentials, pause/deferral flags, and applies
/// optional declarative anonymization / path normalization across both SQLite tables,
/// materialized plaintext attachments, and <c>showcase-overlay.json</c>.
/// </summary>
public static partial class ShowcaseScrubber
{
    public const string RedactedMarker = "[REDACTED]";
    public const string OperationsPausedSettingKey = "Operations.IsPaused";
    private const string NormalizedUserPlaceholder = "developer";
    private const string NormalizedWslRoot = "/workspace";
    private static readonly TimeSpan UserRegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> PlaintextAttachmentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".json", ".log", ".yml", ".yaml", ".xml", ".csv"
    };

    private static readonly string[] SecretSettingSubstrings =
    [
        "ApiKey",
        "api_key",
        "Secret",
        "Password",
        "PrivateKey",
        "Credential"
    ];

    private static readonly string[] SecretTokenSubstrings =
    [
        "AccessToken",
        "access_token",
        "RefreshToken",
        "refresh_token",
        "AuthToken",
        "auth_token",
        "ApiToken",
        "api_token",
        "IdToken",
        "id_token",
        "SessionToken",
        "session_token",
        "GitHubToken",
        "github_token",
        "BearerToken",
        "bearer_token",
        "OAuthToken",
        "oauth_token",
        "PatToken",
        "pat_token",
        "ClientToken",
        "client_token",
        "CsrfToken",
        "csrf_token"
    ];

    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9_]{12,}\b|\bgithub_pat_[A-Za-z0-9_]{16,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\bsk-(?:proj-|ant-|live-|test-)?[A-Za-z0-9_\-]{16,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyPrefixRegex();

    [GeneratedRegex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)]
    private static partial Regex AwsKeyRegex();

    [GeneratedRegex(@"(Bearer\s+)[A-Za-z0-9\-\._~\+\/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"(?<key>(?:OPENAI_API_KEY|OLLAMA_API_KEY|GITHUB_TOKEN|GH_TOKEN|API_KEY|SECRET_KEY|ACCESS_TOKEN|AUTH_TOKEN)\s*[=:]\s*)(?:(?<quote>[""'])(?<qval>[^""'\r\n]+)\k<quote>|(?<val>[^\s""'`,;]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnvAssignmentSecretRegex();

    [GeneratedRegex(@"(?<prefix>""(?:apiKey|api_key|token|accessToken|access_token|refreshToken|refresh_token|secret|password|clientSecret)""\s*:\s*"")(?<val>[^""]+)(?<suffix>"")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretPropertyRegex();

    [GeneratedRegex(@"(?<prefix>[A-Za-z]:(?:\\\\|\\|/)Users(?:\\\\|\\|/))[^\\/\s""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserProfilePathRegex();

    [GeneratedRegex(@"(?<prefix>(?:^|[^A-Za-z0-9_])[/\\](?:home|Users)[/\\])[^/\\\s""']+", RegexOptions.CultureInvariant)]
    private static partial Regex PosixUserHomePathRegex();

    [GeneratedRegex(@"\\\\wsl(?:\.localhost|\$)\\[^\\/\s""']+(?:\\home\\[^\\/\s""']+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WslUncPrefixRegex();

    public static async Task ScrubDatabaseAsync(
        AppDbContext db,
        ShowcaseRecipe recipe,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(recipe);

        var compiledReplacements = CompileReplacements(recipe.Anonymization.StringReplacements);
        var normalizePaths = recipe.Anonymization.NormalizeHostPaths;

        // 1. SystemSettings: remove legacy plaintext API keys/secrets & reset Operations.IsPaused
        var settings = await db.SystemSettings.ToListAsync(cancellationToken).ConfigureAwait(false);
        var settingsToRemove = new List<SystemSetting>();
        foreach (var setting in settings)
        {
            if (string.Equals(setting.Key, OperationsPausedSettingKey, StringComparison.OrdinalIgnoreCase))
            {
                setting.Value = bool.FalseString.ToLowerInvariant();
                continue;
            }

            if (IsSecretSetting(setting.Key, setting.Value))
            {
                settingsToRemove.Add(setting);
                continue;
            }

            setting.Value = ScrubAndTransformJsonOrText(setting.Value, compiledReplacements, normalizePaths);
        }
        if (settingsToRemove.Count > 0)
        {
            db.SystemSettings.RemoveRange(settingsToRemove);
        }

        // 2. Workspaces: apply explicit rewrite rules + secret/path scrubbing
        var workspaces = await db.Workspaces.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var ws in workspaces)
        {
            ApplyWorkspaceRewrite(ws, recipe.Anonymization.WorkspaceRewrites);
            ws.Name = ScrubAndTransformText(ws.Name, compiledReplacements, normalizePaths);
            ws.RepositoryPath = ScrubAndTransformText(ws.RepositoryPath, compiledReplacements, normalizePaths);
            ws.DefaultBaseBranch = ScrubAndTransformText(ws.DefaultBaseBranch, compiledReplacements, normalizePaths);
            ws.ContainerImage = ScrubOptional(ws.ContainerImage, compiledReplacements, normalizePaths);
            ws.ContainerName = ScrubOptional(ws.ContainerName, compiledReplacements, normalizePaths);
            ws.DisabledGlobalSkillsJson = ScrubOptionalJson(ws.DisabledGlobalSkillsJson, compiledReplacements, normalizePaths);
            if (ws.Ext4MirrorPath != null)
            {
                ws.Ext4MirrorPath = normalizePaths
                    ? null
                    : ScrubAndTransformText(ws.Ext4MirrorPath, compiledReplacements, normalizePaths);
            }
            if (normalizePaths)
            {
                ws.WslDistribution = null;
            }

            ws.GitHubSettings.RepositoryOwner = ScrubOptional(ws.GitHubSettings.RepositoryOwner, compiledReplacements, normalizePaths);
            ws.GitHubSettings.RepositoryName = ScrubOptional(ws.GitHubSettings.RepositoryName, compiledReplacements, normalizePaths);
            ws.GitHubSettings.ClientId = ScrubAndTransformText(ws.GitHubSettings.ClientId, compiledReplacements, normalizePaths);
            ws.GitHubSettings.IssueFilterLabel = ScrubOptional(ws.GitHubSettings.IssueFilterLabel, compiledReplacements, normalizePaths);
        }

        // 3. AgentProfiles, WorkflowDefinitions, StageDefinitions
        var profiles = await db.AgentProfiles.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var profile in profiles)
        {
            profile.Name = ScrubAndTransformText(profile.Name, compiledReplacements, normalizePaths);
            profile.ModelName = ScrubAndTransformText(profile.ModelName, compiledReplacements, normalizePaths);
            profile.SystemPrompt = ScrubOptional(profile.SystemPrompt, compiledReplacements, normalizePaths);
            profile.HarnessConfigurationJson = ScrubOptionalJson(profile.HarnessConfigurationJson, compiledReplacements, normalizePaths);

            if (profile.StageDirectives is { Count: > 0 })
            {
                var scrubbedDirectives = new Dictionary<string, string>(profile.StageDirectives.Count, profile.StageDirectives.Comparer);
                foreach (var (k, v) in profile.StageDirectives)
                {
                    var scrubbedKey = ScrubAndTransformText(k, compiledReplacements, normalizePaths);
                    var scrubbedVal = ScrubAndTransformText(v, compiledReplacements, normalizePaths);
                    scrubbedDirectives[scrubbedKey] = scrubbedVal;
                }
                profile.StageDirectives = scrubbedDirectives;
            }

            if (profile.DifficultyOverrides is { Count: > 0 })
            {
                var scrubbedOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>(profile.DifficultyOverrides.Count);
                foreach (var (tier, ov) in profile.DifficultyOverrides)
                {
                    if (ov == null)
                    {
                        continue;
                    }

                    scrubbedOverrides[tier] = new DifficultyStageOverride
                    {
                        HarnessId = ov.HarnessId,
                        ModelName = ScrubAndTransformText(ov.ModelName, compiledReplacements, normalizePaths),
                        ThinkingEffort = ov.ThinkingEffort,
                        ThinkingTokenBudget = ov.ThinkingTokenBudget,
                        HarnessConfigurationJson = ScrubOptionalJson(ov.HarnessConfigurationJson, compiledReplacements, normalizePaths),
                        ContextWindowTokens = ov.ContextWindowTokens,
                        RoutingTarget = ov.RoutingTarget
                    };
                }
                profile.DifficultyOverrides = scrubbedOverrides;
            }
        }

        var workflows = await db.WorkflowDefinitions.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var wf in workflows)
        {
            wf.Name = ScrubAndTransformText(wf.Name, compiledReplacements, normalizePaths);
            wf.Code = ScrubAndTransformText(wf.Code, compiledReplacements, normalizePaths);
            wf.Description = ScrubAndTransformText(wf.Description, compiledReplacements, normalizePaths);
        }

        var stageDefinitions = await db.StageDefinitions.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var sd in stageDefinitions)
        {
            sd.DisplayName = ScrubAndTransformText(sd.DisplayName, compiledReplacements, normalizePaths);
            sd.ConfigurationJson = ScrubAndTransformJsonOrText(sd.ConfigurationJson, compiledReplacements, normalizePaths);
        }

        // 4. ForgeTasks: reset IsDeferredByPause and scrub text + JSON fields
        var tasks = await db.Tasks.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var task in tasks)
        {
            task.IsDeferredByPause = false;
            task.Title = ScrubAndTransformText(task.Title, compiledReplacements, normalizePaths);
            task.Description = ScrubAndTransformText(task.Description, compiledReplacements, normalizePaths);
            task.BaseBranch = ScrubAndTransformText(task.BaseBranch, compiledReplacements, normalizePaths);
            task.FeatureBranch = ScrubAndTransformText(task.FeatureBranch, compiledReplacements, normalizePaths);
            task.ExternalReferenceId = ScrubOptional(task.ExternalReferenceId, compiledReplacements, normalizePaths);
            task.PullRequestUrl = ScrubOptional(task.PullRequestUrl, compiledReplacements, normalizePaths);
            task.PipelineDataJson = ScrubOptionalJson(task.PipelineDataJson, compiledReplacements, normalizePaths);
        }

        // 5. ForgeTaskHistory
        var histories = await db.TaskHistories.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var h in histories)
        {
            h.Title = ScrubAndTransformText(h.Title, compiledReplacements, normalizePaths);
            h.Description = ScrubAndTransformText(h.Description, compiledReplacements, normalizePaths);
            h.BaseBranch = ScrubAndTransformText(h.BaseBranch, compiledReplacements, normalizePaths);
            h.FeatureBranch = ScrubOptional(h.FeatureBranch, compiledReplacements, normalizePaths);
            h.ExternalReferenceId = ScrubOptional(h.ExternalReferenceId, compiledReplacements, normalizePaths);
            h.PullRequestUrl = ScrubOptional(h.PullRequestUrl, compiledReplacements, normalizePaths);
            h.ChangedBy = ScrubAndTransformText(h.ChangedBy, compiledReplacements, normalizePaths);
            h.ChangeReason = ScrubOptional(h.ChangeReason, compiledReplacements, normalizePaths);
        }

        // 6. StageExecutionRecords & StageCheckpoints
        var stages = await db.StageExecutionRecords.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var s in stages)
        {
            s.OutputDataJson = ScrubOptionalJson(s.OutputDataJson, compiledReplacements, normalizePaths);
            s.TargetRouting = ScrubOptional(s.TargetRouting, compiledReplacements, normalizePaths);
        }

        var checkpoints = await db.StageCheckpoints.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var cp in checkpoints)
        {
            cp.SerializedMemory = ScrubAndTransformJsonOrText(cp.SerializedMemory, compiledReplacements, normalizePaths);
        }

        // 7. Conversations & ConversationTurns
        var conversations = await db.Conversations.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var c in conversations)
        {
            c.Title = ScrubOptional(c.Title, compiledReplacements, normalizePaths);
            c.Summary = ScrubOptional(c.Summary, compiledReplacements, normalizePaths);
            c.TranscriptFileName = ScrubOptional(c.TranscriptFileName, compiledReplacements, normalizePaths);
        }

        var turns = await db.ConversationTurns.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var turn in turns)
        {
            turn.Content = ScrubOptional(turn.Content, compiledReplacements, normalizePaths);
            turn.ThinkingTrace = ScrubOptional(turn.ThinkingTrace, compiledReplacements, normalizePaths);
            turn.ToolArguments = ScrubOptionalJson(turn.ToolArguments, compiledReplacements, normalizePaths);
            turn.ToolResult = ScrubOptionalJson(turn.ToolResult, compiledReplacements, normalizePaths);
            turn.MetadataJson = ScrubOptionalJson(turn.MetadataJson, compiledReplacements, normalizePaths);
        }

        // 8. Questions & ExecutionLogs
        var questions = await db.Questions.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var q in questions)
        {
            q.Prompt = ScrubAndTransformText(q.Prompt, compiledReplacements, normalizePaths);
            q.Rationale = ScrubAndTransformText(q.Rationale, compiledReplacements, normalizePaths);
            q.OptionsJson = ScrubOptionalJson(q.OptionsJson, compiledReplacements, normalizePaths);
            q.Answer = ScrubOptional(q.Answer, compiledReplacements, normalizePaths);
        }

        var logs = await db.ExecutionLogs.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var l in logs)
        {
            l.Source = ScrubAndTransformText(l.Source, compiledReplacements, normalizePaths);
            l.Message = ScrubAndTransformText(l.Message, compiledReplacements, normalizePaths);
            l.PayloadJson = ScrubOptionalJson(l.PayloadJson, compiledReplacements, normalizePaths);
        }

        // 9. TaskAttachments
        var attachments = await db.TaskAttachments.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var a in attachments)
        {
            a.Title = ScrubAndTransformText(a.Title, compiledReplacements, normalizePaths);
            a.SourceRef = ScrubAndTransformText(a.SourceRef, compiledReplacements, normalizePaths);
        }
    }

    /// <summary>
    /// Scrubs secrets, host paths, and recipe anonymization strings from plaintext bundled attachment files.
    /// Returns <c>true</c> when the file content changed on disk.
    /// </summary>
    public static async Task<bool> ScrubPlaintextFileAsync(
        string filePath,
        ShowcaseRecipe recipe,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(recipe);

        var ext = Path.GetExtension(filePath);
        if (!PlaintextAttachmentExtensions.Contains(ext) || !File.Exists(filePath))
        {
            return false;
        }

        var replacements = CompileReplacements(recipe.Anonymization.StringReplacements);
        var normalizePaths = recipe.Anonymization.NormalizeHostPaths;
        var original = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        var scrubbed = string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase)
            ? ScrubAndTransformJsonOrText(original, replacements, normalizePaths)
            : ScrubAndTransformText(original, replacements, normalizePaths);

        if (string.Equals(original, scrubbed, StringComparison.Ordinal))
        {
            return false;
        }

        await File.WriteAllTextAsync(filePath, scrubbed, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public static ShowcaseOverlay ScrubOverlay(ShowcaseOverlay overlay, ShowcaseRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(recipe);

        var replacements = CompileReplacements(recipe.Anonymization.StringReplacements);
        var normalizePaths = recipe.Anonymization.NormalizeHostPaths;

        var json = JsonSerializer.Serialize(overlay, ShowcaseOverlayLoader.SerializerOptions);
        var scrubbedJson = ScrubAndTransformJsonOrText(json, replacements, normalizePaths);
        return JsonSerializer.Deserialize<ShowcaseOverlay>(scrubbedJson, ShowcaseOverlayLoader.SerializerOptions)
            ?? throw new ShowcaseCliException("Failed to deserialize scrubbed showcase overlay JSON.");
    }

    public static string ScrubSecretsOnly(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var result = PemPrivateKeyRegex().Replace(input, RedactedMarker);
        result = GitCredentialRedactor.Redact(result);
        result = GitHubTokenRegex().Replace(result, RedactedMarker);
        result = ApiKeyPrefixRegex().Replace(result, RedactedMarker);
        result = AwsKeyRegex().Replace(result, RedactedMarker);
        result = BearerTokenRegex().Replace(result, "$1" + RedactedMarker);
        result = EnvAssignmentSecretRegex().Replace(result, m =>
            m.Groups["quote"].Success
                ? $"{m.Groups["key"].Value}{m.Groups["quote"].Value}{RedactedMarker}{m.Groups["quote"].Value}"
                : $"{m.Groups["key"].Value}{RedactedMarker}");
        result = JsonSecretPropertyRegex().Replace(result, "${prefix}" + RedactedMarker + "${suffix}");
        return result;
    }

    private static bool IsSecretSetting(string key, string value)
    {
        if (string.Equals(key, ApiKeySecretConstants.LegacyOpenAiApiKeyConfigPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, ApiKeySecretConstants.LegacyWebSearchOllamaApiKeyConfigPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, ApiKeySecretConstants.OpenAiApiKeyEnvironmentVariable, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, ApiKeySecretConstants.OllamaApiKeyEnvironmentVariable, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IsSecretPropertyName(key))
        {
            return true;
        }

        return LegacyPlaintextSecretDetector.ContainsLegacyApiKeyProperty(value);
    }

    private static bool IsSecretPropertyName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (SecretSettingSubstrings.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (string.Equals(name, "token", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return SecretTokenSubstrings.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    private static void ApplyWorkspaceRewrite(Workspace ws, IReadOnlyList<WorkspaceRewriteRule> rules)
    {
        foreach (var rule in rules)
        {
            var idMatch = rule.WorkspaceId.HasValue && rule.WorkspaceId.Value == ws.Id;
            var nameMatch = !string.IsNullOrWhiteSpace(rule.MatchName) &&
                            string.Equals(rule.MatchName.Trim(), ws.Name, StringComparison.OrdinalIgnoreCase);

            if (!idMatch && !nameMatch)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(rule.Name)) ws.Name = rule.Name;
            if (!string.IsNullOrWhiteSpace(rule.Emoji)) ws.Emoji = rule.Emoji;
            if (!string.IsNullOrWhiteSpace(rule.ColorCode)) ws.ColorCode = rule.ColorCode;
            if (!string.IsNullOrWhiteSpace(rule.RepositoryPath)) ws.RepositoryPath = rule.RepositoryPath;
            if (!string.IsNullOrWhiteSpace(rule.GitHubOwner)) ws.GitHubSettings.RepositoryOwner = rule.GitHubOwner;
            if (!string.IsNullOrWhiteSpace(rule.GitHubRepo)) ws.GitHubSettings.RepositoryName = rule.GitHubRepo;
            if (!string.IsNullOrWhiteSpace(rule.GitHubClientId)) ws.GitHubSettings.ClientId = rule.GitHubClientId;
        }
    }

    private static string? ScrubOptional(string? value, IReadOnlyList<CompiledReplacement> replacements, bool normalizePaths) =>
        value == null ? null : ScrubAndTransformText(value, replacements, normalizePaths);

    private static string? ScrubOptionalJson(string? value, IReadOnlyList<CompiledReplacement> replacements, bool normalizePaths) =>
        value == null ? null : ScrubAndTransformJsonOrText(value, replacements, normalizePaths);

    private static string ScrubAndTransformJsonOrText(
        string value,
        IReadOnlyList<CompiledReplacement> replacements,
        bool normalizePaths)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var trimmed = value.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                var node = JsonNode.Parse(value);
                if (node != null)
                {
                    var transformed = TransformJsonNode(node, replacements, normalizePaths);
                    return transformed?.ToJsonString() ?? value;
                }
            }
            catch (JsonException)
            {
                // Fallback to text scrubbing when column contains non-JSON or truncated JSON text.
            }
        }

        return ScrubAndTransformText(value, replacements, normalizePaths);
    }

    private static JsonNode? TransformJsonNode(
        JsonNode? node,
        IReadOnlyList<CompiledReplacement> replacements,
        bool normalizePaths)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var propName in obj.Select(kv => kv.Key).ToList())
                {
                    var child = obj[propName];
                    JsonNode? updatedChild;

                    if (child is JsonValue jv && jv.TryGetValue<string>(out var strVal) && strVal != null)
                    {
                        var isSecretProp = IsSecretPropertyName(propName);
                        var newStr = isSecretProp && !string.IsNullOrWhiteSpace(strVal)
                            ? RedactedMarker
                            : ScrubAndTransformText(strVal, replacements, normalizePaths);
                        updatedChild = JsonValue.Create(newStr);
                        obj[propName] = updatedChild;
                    }
                    else
                    {
                        updatedChild = TransformJsonNode(child, replacements, normalizePaths);
                    }

                    var scrubbedKey = ScrubAndTransformText(propName, replacements, normalizePaths);
                    if (!string.Equals(scrubbedKey, propName, StringComparison.Ordinal))
                    {
                        obj.Remove(propName);
                        obj[scrubbedKey] = updatedChild;
                    }
                }
                return obj;

            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++)
                {
                    var item = arr[i];
                    if (item is JsonValue jv && jv.TryGetValue<string>(out var strVal) && strVal != null)
                    {
                        arr[i] = ScrubAndTransformText(strVal, replacements, normalizePaths);
                    }
                    else
                    {
                        TransformJsonNode(item, replacements, normalizePaths);
                    }
                }
                return arr;

            default:
                return node;
        }
    }

    private static string ScrubAndTransformText(
        string input,
        IReadOnlyList<CompiledReplacement> replacements,
        bool normalizePaths)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var output = ScrubSecretsOnly(input);

        if (normalizePaths)
        {
            output = WslUncPrefixRegex().Replace(output, NormalizedWslRoot);
            output = WindowsUserProfilePathRegex().Replace(output, $"${{prefix}}{NormalizedUserPlaceholder}");
            output = PosixUserHomePathRegex().Replace(output, $"${{prefix}}{NormalizedUserPlaceholder}");
        }

        foreach (var rule in replacements)
        {
            output = rule.Apply(output);
        }

        return output;
    }

    private static IReadOnlyList<CompiledReplacement> CompileReplacements(IReadOnlyList<StringReplacementRule> rules)
    {
        var list = new List<CompiledReplacement>();
        foreach (var rule in rules)
        {
            if (string.IsNullOrEmpty(rule.Pattern))
            {
                continue;
            }

            if (rule.IsRegex)
            {
                var options = RegexOptions.CultureInvariant | (rule.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
                Regex regex;
                try
                {
                    regex = new Regex(rule.Pattern, options, UserRegexTimeout);
                }
                catch (ArgumentException ex)
                {
                    throw new ShowcaseCliException($"Invalid regex pattern '{rule.Pattern}' in anonymization stringReplacements: {ex.Message}", ex);
                }
                list.Add(new CompiledReplacement(s => regex.Replace(s, rule.Replacement ?? string.Empty)));
            }
            else
            {
                var comparison = rule.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                list.Add(new CompiledReplacement(s => s.Replace(rule.Pattern, rule.Replacement ?? string.Empty, comparison)));
            }
        }
        return list;
    }

    private sealed record CompiledReplacement(Func<string, string> Apply);
}
