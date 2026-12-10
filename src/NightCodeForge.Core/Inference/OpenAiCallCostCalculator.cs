using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Inference;

/// <summary>
/// Deterministic USD call cost calculator for <see cref="Domain.LlmProviderType.OpenAiCompatible"/> endpoints.
/// Resolves pricing from live <see cref="OpenAiCompatibleOptions.AllowedModels"/> overrides first,
/// falling back per field to <see cref="IOpenAiModelAllowlistCache"/> discovered metadata.
/// </summary>
public sealed class OpenAiCallCostCalculator : IOpenAiCallCostCalculator
{
    private const decimal TokensPerMillion = 1_000_000m;
    private const decimal MaxSafeCostPerMillion = 1_000_000_000m;
    public const decimal MaxSafeCallCostUsd = 1_000_000_000m;

    private readonly IOptionsMonitor<LlmProviderOptions> _optionsMonitor;
    private readonly IOpenAiModelAllowlistCache _allowlistCache;

    public OpenAiCallCostCalculator(
        IOptionsMonitor<LlmProviderOptions> optionsMonitor,
        IOpenAiModelAllowlistCache allowlistCache)
    {
        _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
        _allowlistCache = allowlistCache ?? throw new ArgumentNullException(nameof(allowlistCache));
    }

    public decimal? ComputeCostUsd(
        string? modelId,
        long promptTokens,
        long cachedInputTokens,
        long completionTokens,
        decimal? providerReportedCostUsd = null)
    {
        if (providerReportedCostUsd is >= 0m and <= MaxSafeCallCostUsd)
        {
            return providerReportedCostUsd.Value;
        }

        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmedModelId = modelId.Trim();
        var manual = _optionsMonitor.CurrentValue.OpenAiCompatible?.AllowedModels?
            .FirstOrDefault(m => m != null && string.Equals(m.ModelId?.Trim(), trimmedModelId, StringComparison.OrdinalIgnoreCase));

        _allowlistCache.TryGetModel(trimmedModelId, out var discovered);

        var promptRate = SanitizeRate(manual?.PromptCostPerMillion) ?? SanitizeRate(discovered?.PromptCostPerMillion);
        var completionRate = SanitizeRate(manual?.CompletionCostPerMillion) ?? SanitizeRate(discovered?.CompletionCostPerMillion);
        var cachedRate = SanitizeRate(manual?.CachedInputCostPerMillion) ?? SanitizeRate(discovered?.CachedInputCostPerMillion);

        if (!promptRate.HasValue && !completionRate.HasValue)
        {
            return null;
        }

        var safePromptTokens = Math.Max(0L, promptTokens);
        var effectiveCachedTokens = Math.Clamp(cachedInputTokens, 0L, safePromptTokens);
        var uncachedInputTokens = safePromptTokens - effectiveCachedTokens;
        var safeCompletionTokens = Math.Max(0L, completionTokens);

        // If input_cache_read is not published by the endpoint, bill cached tokens at the standard prompt rate.
        var effectiveCacheReadRate = cachedRate ?? promptRate ?? 0m;

        return ((uncachedInputTokens / TokensPerMillion) * (promptRate ?? 0m))
                + ((effectiveCachedTokens / TokensPerMillion) * effectiveCacheReadRate)
                + ((safeCompletionTokens / TokensPerMillion) * (completionRate ?? 0m));
    }

    private static decimal? SanitizeRate(decimal? rate) => rate is >= 0m and <= MaxSafeCostPerMillion ? rate : null;
}
