using System.Collections.Concurrent;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Inference;

/// <summary>
/// Bounded, sliding-TTL in-memory store accumulating per-session OpenAI-compatible token counts and USD costs.
/// Uses sliding expiration rather than clearing on affinity release so mid-stage compaction affinity resets
/// never erase earlier calls' accumulated usage before final stage accounting.
/// </summary>
public sealed class OpenAiSessionUsageStore : IOpenAiSessionUsageStore
{
    public static readonly TimeSpan DefaultSessionTtl = TimeSpan.FromHours(24);
    public const int MaxTrackedSessions = 1024;
    private const decimal MaxSafeCallCostUsd = OpenAiCallCostCalculator.MaxSafeCallCostUsd;

    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, SessionBucket> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public OpenAiSessionUsageStore(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public void RecordCall(string? sessionId, OpenAiSessionCallUsage callUsage)
    {
        ArgumentNullException.ThrowIfNull(callUsage);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var trimmed = sessionId.Trim();
        DateTimeOffset now;

        while (true)
        {
            var bucket = _sessions.GetOrAdd(trimmed, static _ => new SessionBucket());

            lock (bucket.Gate)
            {
                if (bucket.Removed)
                {
                    continue;
                }

                now = _timeProvider.GetUtcNow();
                if (bucket.Requests > 0 && now - bucket.LastSeenAt > DefaultSessionTtl)
                {
                    bucket.Reset();
                }

                var safeInput = Math.Max(0, callUsage.InputTokens);
                var safeCached = Math.Clamp(callUsage.CachedInputTokens, 0, safeInput);
                var safeOutput = Math.Max(0, callUsage.OutputTokens);

                bucket.Requests++;
                bucket.InputTokens += safeInput;
                bucket.CachedInputTokens += safeCached;
                bucket.OutputTokens += safeOutput;
                if (double.IsFinite(callUsage.ElapsedMs) && callUsage.ElapsedMs > 0)
                {
                    bucket.ElapsedMs += callUsage.ElapsedMs;
                }

                if (callUsage.CostUsd is >= 0m and <= MaxSafeCallCostUsd)
                {
                    var current = bucket.TotalCostUsd ?? 0m;
                    bucket.TotalCostUsd = current <= decimal.MaxValue - callUsage.CostUsd.Value
                        ? current + callUsage.CostUsd.Value
                        : decimal.MaxValue;
                }

                bucket.LastSeenAt = now;
                break;
            }
        }

        EvictExcessSessionsIfNeeded(now, trimmed);
    }

    public RouterSessionUsage? GetSessionUsage(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var trimmed = sessionId.Trim();
        if (!_sessions.TryGetValue(trimmed, out var bucket))
        {
            return null;
        }

        lock (bucket.Gate)
        {
            if (bucket.Removed || bucket.Requests == 0)
            {
                return null;
            }

            if (_timeProvider.GetUtcNow() - bucket.LastSeenAt > DefaultSessionTtl)
            {
                bucket.Removed = true;
                _sessions.TryRemove(new KeyValuePair<string, SessionBucket>(trimmed, bucket));
                return null;
            }

            double? cost = bucket.TotalCostUsd.HasValue ? (double)bucket.TotalCostUsd.Value : null;
            return new RouterSessionUsage(
                SessionId: trimmed,
                Requests: bucket.Requests,
                InputTokens: (int)Math.Min(int.MaxValue, bucket.InputTokens),
                CachedInputTokens: (int)Math.Min(int.MaxValue, bucket.CachedInputTokens),
                OutputTokens: (int)Math.Min(int.MaxValue, bucket.OutputTokens),
                ElapsedMs: bucket.ElapsedMs,
                LastSeenAt: bucket.LastSeenAt,
                CloudValue: null,
                ElectricityCost: null,
                Savings: null,
                ActualCloudCost: cost,
                Cost: cost,
                Currency: cost.HasValue ? TaskCostSummary.DefaultCurrency : null,
                PerTarget: null);
        }
    }

    private void EvictExcessSessionsIfNeeded(DateTimeOffset now, string protectedSessionKey)
    {
        if (_sessions.Count <= MaxTrackedSessions)
        {
            return;
        }

        foreach (var kvp in _sessions)
        {
            lock (kvp.Value.Gate)
            {
                if (!kvp.Value.Removed && kvp.Value.Requests > 0 && now - kvp.Value.LastSeenAt > DefaultSessionTtl)
                {
                    kvp.Value.Removed = true;
                    _sessions.TryRemove(kvp);
                }
            }
        }

        if (_sessions.Count <= MaxTrackedSessions)
        {
            return;
        }

        var candidates = new List<(string Key, SessionBucket Bucket, DateTimeOffset LastSeenAt)>();
        foreach (var kvp in _sessions)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(kvp.Key, protectedSessionKey))
            {
                continue;
            }

            lock (kvp.Value.Gate)
            {
                if (!kvp.Value.Removed && kvp.Value.Requests > 0)
                {
                    candidates.Add((kvp.Key, kvp.Value, kvp.Value.LastSeenAt));
                }
            }
        }

        candidates.Sort(static (a, b) => a.LastSeenAt.CompareTo(b.LastSeenAt));
        int toRemove = _sessions.Count - MaxTrackedSessions;
        for (int i = 0; i < candidates.Count && toRemove > 0; i++)
        {
            var candidate = candidates[i];
            lock (candidate.Bucket.Gate)
            {
                if (candidate.Bucket.Removed || candidate.Bucket.LastSeenAt != candidate.LastSeenAt)
                {
                    continue;
                }

                candidate.Bucket.Removed = true;
                if (_sessions.TryRemove(new KeyValuePair<string, SessionBucket>(candidate.Key, candidate.Bucket)))
                {
                    toRemove--;
                }
            }
        }
    }

    private sealed class SessionBucket
    {
        public object Gate { get; } = new();
        public bool Removed { get; set; }
        public int Requests { get; set; }
        public long InputTokens { get; set; }
        public long CachedInputTokens { get; set; }
        public long OutputTokens { get; set; }
        public double ElapsedMs { get; set; }
        public decimal? TotalCostUsd { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }

        public void Reset()
        {
            Requests = 0;
            InputTokens = 0;
            CachedInputTokens = 0;
            OutputTokens = 0;
            ElapsedMs = 0;
            TotalCostUsd = null;
            LastSeenAt = default;
        }
    }
}
