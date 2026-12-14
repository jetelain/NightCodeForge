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
/// Thread-safe, crash-resilient store accumulating per-session inference token and USD cost usage
/// for OpenAI-compatible endpoints so <see cref="ILlmGatewayService.GetSessionUsageAsync"/>
/// mirrors OllamaRouter's provider-agnostic session billing contract.
/// Maintains both cumulative totals and a flushed watermark to prevent zeroing or double-counting across crashes.
/// </summary>
public interface IOpenAiSessionUsageStore
{
    /// <summary>Records a completed call's token usage and optional USD cost against <paramref name="sessionId"/>.</summary>
    Task RecordCallAsync(string? sessionId, OpenAiSessionCallUsage callUsage, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the cumulative <see cref="RouterSessionUsage"/> recorded for <paramref name="sessionId"/>,
    /// or <see langword="null"/> when no active usage exists.
    /// </summary>
    Task<RouterSessionUsage?> GetSessionUsageAsync(string? sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the flushed watermark <see cref="RouterSessionUsage"/> already persisted to conversation history
    /// for <paramref name="sessionId"/>, or <see langword="null"/> when nothing has been flushed yet.
    /// </summary>
    Task<RouterSessionUsage?> GetFlushedSessionUsageAsync(string? sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Advances the flushed watermark for <paramref name="sessionId"/> up to <paramref name="flushedUsage"/>
    /// after conversation usage persistence succeeds.
    /// </summary>
    Task MarkFlushedAsync(string? sessionId, RouterSessionUsage flushedUsage, CancellationToken cancellationToken = default);
}
