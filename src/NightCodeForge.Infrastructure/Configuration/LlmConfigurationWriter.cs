using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Configuration;

/// <summary>
/// Persists mutated LLM provider options and allowed models into the persistent user
/// config/config.json file using System.Text.Json.Nodes.JsonObject to preserve other settings.
/// </summary>
public class LlmConfigurationWriter : ILlmConfigurationWriter
{
    private static readonly JsonSerializerOptions CaseInsensitiveReadOptions = new(UserConfigJsonFile.JsonOptions)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHostEnvironment _hostEnvironment;
    private readonly IOptionsMonitor<LlmProviderOptions> _options;
    private readonly ILogger<LlmConfigurationWriter> _logger;

    public LlmConfigurationWriter(
        IHostEnvironment hostEnvironment,
        IOptionsMonitor<LlmProviderOptions> options,
        ILogger<LlmConfigurationWriter> logger)
    {
        _hostEnvironment = hostEnvironment ?? throw new ArgumentNullException(nameof(hostEnvironment));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task SaveProviderConfigurationAsync(Action<LlmProviderOptions> updateAction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updateAction);

        var configFilePath = await UserConfigJsonFile.UpdateAsync(
            _hostEnvironment.ContentRootPath,
            _logger,
            root =>
            {
                var updatedOptions = GetBaseOptionsForUpdate(root);
                updateAction(updatedOptions);

                if (updatedOptions.OpenAiCompatible?.AllowedModels != null)
                {
                    updatedOptions.OpenAiCompatible.AllowedModels = SanitizeAllowedModels(updatedOptions.OpenAiCompatible.AllowedModels);
                }

                // Remove any alternate-casing or duplicate LlmProvider sections before writing canonical section
                RemoveAllMatchingKeys(root, LlmProviderOptions.SectionName);

                var llmNode = JsonSerializer.SerializeToNode(updatedOptions, UserConfigJsonFile.JsonOptions) as JsonObject;
                if (llmNode != null)
                {
                    var openAiNode = UserConfigJsonFile.FindAndNormalizeSection(llmNode, nameof(LlmProviderOptions.OpenAiCompatible));
                    StripLegacyApiKeyProperties(openAiNode);
                    WriteExplicitNullClearableFields(llmNode, openAiNode, updatedOptions);
                    root[LlmProviderOptions.SectionName] = llmNode;
                }
            },
            cancellationToken);

        _logger.LogInformation("Updated LLM provider configuration saved to {Path}", configFilePath);
    }

    public async Task SaveAllowedModelsAsync(IEnumerable<OpenAiAllowedModel> allowedModels, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(allowedModels);

        var configFilePath = await UserConfigJsonFile.UpdateAsync(
            _hostEnvironment.ContentRootPath,
            _logger,
            root =>
            {
                StripLegacyApiKeysAcrossDuplicateSections(root);

                var llmNode = UserConfigJsonFile.FindAndNormalizeSection(root, LlmProviderOptions.SectionName);
                if (llmNode == null)
                {
                    llmNode = new JsonObject();
                    root[LlmProviderOptions.SectionName] = llmNode;
                }

                var openAiNode = UserConfigJsonFile.FindAndNormalizeSection(llmNode, nameof(LlmProviderOptions.OpenAiCompatible));
                if (openAiNode == null)
                {
                    openAiNode = new JsonObject();
                    llmNode[nameof(LlmProviderOptions.OpenAiCompatible)] = openAiNode;
                }

                StripLegacyApiKeyProperties(openAiNode);

                var sanitizedModels = SanitizeAllowedModels(allowedModels);
                openAiNode[nameof(OpenAiCompatibleOptions.AllowedModels)] = JsonSerializer.SerializeToNode(sanitizedModels, UserConfigJsonFile.JsonOptions);
            },
            cancellationToken);

        _logger.LogInformation("Allowed models configuration saved to {Path}", configFilePath);
    }

    private static void StripLegacyApiKeysAcrossDuplicateSections(JsonObject root)
    {
        foreach (var (_, llmValue) in root.Where(kvp => string.Equals(kvp.Key, LlmProviderOptions.SectionName, StringComparison.OrdinalIgnoreCase)))
        {
            if (llmValue is not JsonObject llmObj)
            {
                continue;
            }

            foreach (var (_, openAiValue) in llmObj.Where(kvp => string.Equals(kvp.Key, nameof(LlmProviderOptions.OpenAiCompatible), StringComparison.OrdinalIgnoreCase)))
            {
                StripLegacyApiKeyProperties(openAiValue as JsonObject);
            }
        }
    }

    private static void RemoveAllMatchingKeys(JsonObject parent, string targetKey)
    {
        var keysToRemove = parent
            .Select(kvp => kvp.Key)
            .Where(key => string.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var key in keysToRemove)
        {
            parent.Remove(key);
        }
    }

    private static void StripLegacyApiKeyProperties(JsonObject? openAiNode)
    {
        if (openAiNode == null)
        {
            return;
        }

        var keysToRemove = openAiNode
            .Select(kvp => kvp.Key)
            .Where(key => string.Equals(key, ApiKeySecretConstants.LegacyApiKeyJsonPropertyName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var key in keysToRemove)
        {
            openAiNode.Remove(key);
        }
    }

    private LlmProviderOptions GetBaseOptionsForUpdate(JsonObject root)
    {
        var baseOptions = CloneCurrentOptions();
        var existingLlmNode = UserConfigJsonFile.FindAndNormalizeSection(root, LlmProviderOptions.SectionName);
        if (existingLlmNode != null)
        {
            try
            {
                var baseNode = JsonSerializer.SerializeToNode(baseOptions, UserConfigJsonFile.JsonOptions) as JsonObject ?? new JsonObject();
                MergeJsonNodes(baseNode, existingLlmNode);
                NormalizeLegacyThinkingEffortJson(baseNode);

                // Preserve legacy ModelId if DefaultModelId was not explicitly set in config.json
                if (TryGetPropertyValueIgnoreCase(existingLlmNode, "ModelId", out var legacyModelId) &&
                    !TryGetPropertyValueIgnoreCase(existingLlmNode, nameof(LlmProviderOptions.DefaultModelId), out _) &&
                    legacyModelId != null)
                {
                    baseNode[nameof(LlmProviderOptions.DefaultModelId)] = legacyModelId.DeepClone();
                }

                return baseNode.Deserialize<LlmProviderOptions>(CaseInsensitiveReadOptions) ?? baseOptions;
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to deserialize existing LlmProvider section from configuration file; falling back to memory baseline.");
            }
        }

        return baseOptions;
    }

    private static List<OpenAiAllowedModel> SanitizeAllowedModels(IEnumerable<OpenAiAllowedModel?>? allowedModels)
    {
        if (allowedModels == null)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<OpenAiAllowedModel>();

        foreach (var m in allowedModels)
        {
            if (m == null || string.IsNullOrWhiteSpace(m.ModelId))
            {
                continue;
            }

            var trimmedId = m.ModelId.Trim();
            if (!seen.Add(trimmedId))
            {
                continue;
            }

            m.ModelId = trimmedId;
            if (!string.IsNullOrWhiteSpace(m.DisplayName))
            {
                m.DisplayName = m.DisplayName.Trim();
            }

            if (m.ContextWindowTokens <= 0)
            {
                m.ContextWindowTokens = LlmProviderOptions.DefaultContextWindowTokens;
            }

            result.Add(m);
        }

        return result;
    }

    private static void WriteExplicitNullClearableFields(
        JsonObject llmNode,
        JsonObject? openAiNode,
        LlmProviderOptions updatedOptions)
    {
        if (updatedOptions.DefaultModelId is null)
        {
            llmNode[nameof(LlmProviderOptions.DefaultModelId)] = null;
        }

        if (updatedOptions.CoderModelId is null)
        {
            llmNode[nameof(LlmProviderOptions.CoderModelId)] = null;
        }

        if (updatedOptions.ArchitectModelId is null)
        {
            llmNode[nameof(LlmProviderOptions.ArchitectModelId)] = null;
        }

        if (openAiNode != null && updatedOptions.OpenAiCompatible?.OrganizationId is null)
        {
            openAiNode[nameof(OpenAiCompatibleOptions.OrganizationId)] = null;
        }
    }

    private static bool TryGetPropertyValueIgnoreCase(JsonObject obj, string targetKey, out JsonNode? value)
    {
        foreach (var (key, node) in obj)
        {
            if (string.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                value = node;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string? FindMatchingKeyIgnoreCase(JsonObject obj, string targetKey)
    {
        foreach (var key in obj.Select(kvp => kvp.Key))
        {
            if (string.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        return null;
    }

    private static void MergeJsonNodes(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            var existingKey = FindMatchingKeyIgnoreCase(target, key);
            if (value is JsonObject sourceSubObj &&
                existingKey != null &&
                target[existingKey] is JsonObject targetSubObj)
            {
                MergeJsonNodes(targetSubObj, sourceSubObj);
            }
            else
            {
                var targetKey = existingKey ?? key;
                target[targetKey] = value?.DeepClone();
            }
        }
    }

    private const string LegacyCustomBudgetValue = "CustomBudget";
    private const string ExtraHighEffortValue = "ExtraHigh";
    private const string ThinkingEffortPropertySuffix = "ThinkingEffort";

    private static void NormalizeLegacyThinkingEffortJson(JsonObject llmNode)
    {
        foreach (var key in llmNode.Select(kvp => kvp.Key).ToList())
        {
            if (key.EndsWith(ThinkingEffortPropertySuffix, StringComparison.OrdinalIgnoreCase) &&
                llmNode[key] is JsonValue val &&
                val.TryGetValue<string>(out var raw) &&
                string.Equals(raw?.Trim(), LegacyCustomBudgetValue, StringComparison.OrdinalIgnoreCase))
            {
                llmNode[key] = ExtraHighEffortValue;
            }
        }

        var openAiNode = UserConfigJsonFile.FindAndNormalizeSection(llmNode, nameof(LlmProviderOptions.OpenAiCompatible));
        if (openAiNode != null &&
            TryGetPropertyValueIgnoreCase(openAiNode, nameof(OpenAiCompatibleOptions.AllowedModels), out var modelsNode) &&
            modelsNode is JsonArray modelsArray)
        {
            foreach (var item in modelsArray)
            {
                if (item is JsonObject modelObj &&
                    TryGetPropertyValueIgnoreCase(modelObj, nameof(OpenAiAllowedModel.DefaultThinkingEffort), out var effortNode) &&
                    effortNode is JsonValue effortVal &&
                    effortVal.TryGetValue<string>(out var rawEffort) &&
                    string.Equals(rawEffort?.Trim(), LegacyCustomBudgetValue, StringComparison.OrdinalIgnoreCase))
                {
                    var matchingKey = FindMatchingKeyIgnoreCase(modelObj, nameof(OpenAiAllowedModel.DefaultThinkingEffort))
                        ?? nameof(OpenAiAllowedModel.DefaultThinkingEffort);
                    modelObj[matchingKey] = ExtraHighEffortValue;
                }
            }
        }
    }

    private LlmProviderOptions CloneCurrentOptions()
    {
        var current = _options.CurrentValue;
        var json = JsonSerializer.Serialize(current, UserConfigJsonFile.JsonOptions);
        return JsonSerializer.Deserialize<LlmProviderOptions>(json, UserConfigJsonFile.JsonOptions) ?? new LlmProviderOptions();
    }
}
