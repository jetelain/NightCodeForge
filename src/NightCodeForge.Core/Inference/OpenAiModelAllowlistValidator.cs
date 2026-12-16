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
}

