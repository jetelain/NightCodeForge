using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Inference;

/// <summary>
/// Usage and cost metrics captured for a single completed OpenAI-compatible LLM inference call.
/// </summary>
public sealed record OpenAiSessionCallUsage(
    int InputTokens,
    int CachedInputTokens,
    int OutputTokens,
    double ElapsedMs,
    decimal? CostUsd);

/// <summary>
/// Thread-safe in-memory store accumulating per-session inference token and USD cost usage
/// for OpenAI-compatible endpoints so <see cref="ILlmGatewayService.GetSessionUsageAsync"/>
/// mirrors OllamaRouter's provider-agnostic session billing contract.
/// </summary>
public interface IOpenAiSessionUsageStore
{
    /// <summary>Records a completed call's token usage and optional USD cost against <paramref name="sessionId"/>.</summary>
    void RecordCall(string? sessionId, OpenAiSessionCallUsage callUsage);

    /// <summary>
    /// Returns the cumulative <see cref="RouterSessionUsage"/> recorded for <paramref name="sessionId"/>,
    /// or <see langword="null"/> when no active usage exists.
    /// </summary>
    RouterSessionUsage? GetSessionUsage(string? sessionId);
}
