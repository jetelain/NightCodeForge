using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Inference;

/// <summary>
/// Validates that requested model identifiers are permitted under the OpenAI-compatible configuration
/// and the discovered endpoint allowlist cache.
/// </summary>
public static class OpenAiModelAllowlistValidator
{
    /// <summary>
    /// Determines whether <paramref name="modelId"/> is permitted under the active <paramref name="options"/>
    /// and <paramref name="allowlistCache"/> (plus optional <paramref name="additionalDiscoveredModels"/>).
    /// </summary>
    public static bool IsModelAllowed(
        LlmProviderOptions options,
        IOpenAiModelAllowlistCache allowlistCache,
        string? modelId,
        IReadOnlyList<AvailableModelInfo>? additionalDiscoveredModels = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(allowlistCache);

        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var trimmedModelId = modelId.Trim();

        // 1. If manual AllowedModels is configured with valid model IDs, the model MUST exist in AllowedModels
        var activeAllowedModels = options.OpenAiCompatible?.AllowedModels?
            .Where(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId))
            .ToList();

        if (activeAllowedModels is { Count: > 0 })
        {
            return activeAllowedModels.Any(m =>
                string.Equals(m.ModelId.Trim(), trimmedModelId, StringComparison.OrdinalIgnoreCase));
        }

        // 2. Otherwise model must be discovered in allowlist cache or provided discovery list
        if (allowlistCache.IsModelAllowed(trimmedModelId))
        {
            return true;
        }

        return additionalDiscoveredModels?.Any(m =>
            m != null && string.Equals(m.ModelId?.Trim(), trimmedModelId, StringComparison.OrdinalIgnoreCase)) == true;
    }

    /// <summary>
    /// Validates that <paramref name="modelId"/> is permitted under the active <paramref name="options"/>
    /// and <paramref name="allowlistCache"/>.
    /// Throws <see cref="ModelNotAllowedException"/> if the model is not allowed.
    /// </summary>
    public static void ValidateModelAllowed(
        LlmProviderOptions options,
        IOpenAiModelAllowlistCache allowlistCache,
        string modelId)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(allowlistCache);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        if (!IsModelAllowed(options, allowlistCache, modelId))
        {
            throw new ModelNotAllowedException(modelId, LlmProviderType.OpenAiCompatible);
        }
    }

    /// <summary>
    /// Selects the default OpenAI-compatible model ID when neither an explicit model nor <c>DefaultModelId</c> is set.
    /// Non-empty <see cref="OpenAiCompatibleOptions.AllowedModels"/> strictly constrains candidate selection ahead of
    /// <paramref name="allowlistCache"/>, consistent with <see cref="IsModelAllowed"/>.
    /// </summary>
    public static string? SelectAutoDefaultModelId(
        LlmProviderOptions options,
        IOpenAiModelAllowlistCache allowlistCache,
        IDefaultModelSelector defaultModelSelector)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(allowlistCache);
        ArgumentNullException.ThrowIfNull(defaultModelSelector);

        var activeAllowedModels = options.OpenAiCompatible?.AllowedModels?
            .Where(m => m != null && !string.IsNullOrWhiteSpace(m.ModelId))
            .ToList();

        if (activeAllowedModels is { Count: > 0 })
        {
            var candidates = activeAllowedModels
                .Select(m =>
                {
                    var trimmedId = m.ModelId.Trim();
                    allowlistCache.TryGetModel(trimmedId, out var cached);
                    return new AvailableModelInfo(
                        ModelId: trimmedId,
                        DisplayName: !string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName.Trim() : (cached?.DisplayName ?? trimmedId),
                        ContextWindowTokens: m.ContextWindowTokens > 0 ? m.ContextWindowTokens : cached?.ContextWindowTokens,
                        PromptCostPerMillion: m.PromptCostPerMillion ?? cached?.PromptCostPerMillion,
                        CompletionCostPerMillion: m.CompletionCostPerMillion ?? cached?.CompletionCostPerMillion,
                        CachedInputCostPerMillion: m.CachedInputCostPerMillion ?? cached?.CachedInputCostPerMillion);
                })
                .ToList();

            var selectedAllowed = defaultModelSelector.SelectDefaultModel(candidates);
            return selectedAllowed != null && !string.IsNullOrWhiteSpace(selectedAllowed.ModelId)
                ? selectedAllowed.ModelId
                : null;
        }

        var discovered = allowlistCache.GetDiscoveredModels();
        if (discovered.Count > 0)
        {
            var selectedDiscovered = defaultModelSelector.SelectDefaultModel(discovered);
            if (selectedDiscovered != null && !string.IsNullOrWhiteSpace(selectedDiscovered.ModelId))
            {
                return selectedDiscovered.ModelId;
            }
        }

        return null;
    }

    public static IReadOnlyList<OpenAiAllowedModel> SnapshotAllowedModels(IEnumerable<OpenAiAllowedModel?>? models)
    {
        if (models is null)
        {
            return Array.Empty<OpenAiAllowedModel>();
        }

        var result = new List<OpenAiAllowedModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var model in models)
        {
            if (model is null || string.IsNullOrWhiteSpace(model.ModelId))
            {
                continue;
            }

            var trimmedId = model.ModelId.Trim();
            if (!seen.Add(trimmedId))
            {
                continue;
            }

            result.Add(new OpenAiAllowedModel
            {
                ModelId = trimmedId,
                DisplayName = string.IsNullOrWhiteSpace(model.DisplayName) ? null : model.DisplayName.Trim(),
                ContextWindowTokens = model.ContextWindowTokens > 0
                    ? model.ContextWindowTokens
                    : LlmProviderOptions.DefaultContextWindowTokens,
                SupportsReasoning = model.SupportsReasoning,
                DefaultThinkingEffort = model.DefaultThinkingEffort,
                PromptCostPerMillion = model.PromptCostPerMillion,
                CompletionCostPerMillion = model.CompletionCostPerMillion,
                CachedInputCostPerMillion = model.CachedInputCostPerMillion,
                SupportsVision = model.SupportsVision
            });
        }

        return result;
    }

    public static bool AreAllowedModelsEqual(
        IReadOnlyList<OpenAiAllowedModel>? left,
        IReadOnlyList<OpenAiAllowedModel>? right)
    {
        var leftList = SnapshotAllowedModels(left);
        var rightList = SnapshotAllowedModels(right);

        if (leftList.Count != rightList.Count)
        {
            return false;
        }

        for (int i = 0; i < leftList.Count; i++)
        {
            var a = leftList[i];
            var b = rightList[i];
            if (!string.Equals(a.ModelId, b.ModelId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal) ||
                a.ContextWindowTokens != b.ContextWindowTokens ||
                a.SupportsReasoning != b.SupportsReasoning ||
                a.DefaultThinkingEffort != b.DefaultThinkingEffort ||
                a.PromptCostPerMillion != b.PromptCostPerMillion ||
                a.CompletionCostPerMillion != b.CompletionCostPerMillion ||
                a.CachedInputCostPerMillion != b.CachedInputCostPerMillion ||
                a.SupportsVision != b.SupportsVision)
            {
                return false;
            }
        }

        return true;
    }
}

