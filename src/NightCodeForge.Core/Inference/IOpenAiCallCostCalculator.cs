namespace NightCodeForge.Core.Inference;

/// <summary>
/// Computes deterministic USD inference call costs for OpenAI-compatible endpoints
/// using configured manual pricing overrides, discovered model catalog pricing,
/// or authoritative provider-reported call costs.
/// </summary>
public interface IOpenAiCallCostCalculator
{
    /// <summary>
    /// Computes the USD cost for a single call or aggregated session tokens.
    /// Returns <see langword="null"/> when neither pricing metadata nor a provider-reported cost is available.
    /// </summary>
    decimal? ComputeCostUsd(
        string? modelId,
        long promptTokens,
        long cachedInputTokens,
        long completionTokens,
        decimal? providerReportedCostUsd = null);
}
