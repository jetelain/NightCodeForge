namespace NightCodeForge.Core.Domain;

/// <summary>
/// Crash-safe SQLite checkpoint persisting cumulative and flushed-watermark OpenAI-compatible
/// token and USD spend totals keyed by normalized session identifier.
/// Intentionally has no foreign keys to Tasks or Conversations so transient session IDs and pruning remain valid.
/// </summary>
public class OpenAiSessionUsageCheckpoint
{
    public const int MaxSessionIdLength = 256;

    public string SessionId { get; set; } = string.Empty;

    public int AccumulatedRequests { get; set; }
    public long AccumulatedInputTokens { get; set; }
    public long AccumulatedCachedInputTokens { get; set; }
    public long AccumulatedOutputTokens { get; set; }
    public double AccumulatedElapsedMs { get; set; }
    public decimal? AccumulatedTotalCostUsd { get; set; }

    public int FlushedRequests { get; set; }
    public long FlushedInputTokens { get; set; }
    public long FlushedCachedInputTokens { get; set; }
    public long FlushedOutputTokens { get; set; }
    public double FlushedElapsedMs { get; set; }
    public decimal? FlushedTotalCostUsd { get; set; }

    public DateTime LastSeenAtUtc { get; set; }
}
