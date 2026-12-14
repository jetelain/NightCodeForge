using System.Collections.Concurrent;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Inference;

/// <summary>
/// Bounded, sliding-TTL in-memory store accumulating per-session OpenAI-compatible token counts and USD costs.
/// Uses sliding expiration rather than clearing on affinity release so mid-stage compaction affinity resets
/// never erase earlier calls' accumulated usage before final stage accounting.
/// Unflushed crash checkpoints (<c>Accumulated &gt; Flushed</c>) never expire or get evicted under TTL/capacity limits.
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

    public static string? NormalizeSessionId(string? sessionId) =>
        string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim().ToLowerInvariant();

    public static bool HasUnflushedUsage(
        int accumulatedRequests,
        long accumulatedInputTokens,
        long accumulatedCachedInputTokens,
        long accumulatedOutputTokens,
        decimal? accumulatedTotalCostUsd,
        int flushedRequests,
        long flushedInputTokens,
        long flushedCachedInputTokens,
        long flushedOutputTokens,
        decimal? flushedTotalCostUsd)
    {
        if (accumulatedRequests > flushedRequests ||
            accumulatedInputTokens > flushedInputTokens ||
            accumulatedCachedInputTokens > flushedCachedInputTokens ||
            accumulatedOutputTokens > flushedOutputTokens)
        {
            return true;
        }

        if (accumulatedTotalCostUsd.HasValue)
        {
            if (!flushedTotalCostUsd.HasValue || accumulatedTotalCostUsd.Value > flushedTotalCostUsd.Value)
            {
                return true;
            }
        }

        return false;
    }

    public static void ApplyCallToAccumulated(
        OpenAiSessionCallUsage callUsage,
        ref int requests,
        ref long inputTokens,
        ref long cachedInputTokens,
        ref long outputTokens,
        ref double elapsedMs,
        ref decimal? totalCostUsd)
    {
        ArgumentNullException.ThrowIfNull(callUsage);

        var safeInput = Math.Max(0, callUsage.InputTokens);
        var safeCached = Math.Clamp(callUsage.CachedInputTokens, 0, safeInput);
        var safeOutput = Math.Max(0, callUsage.OutputTokens);

        requests++;
        inputTokens += safeInput;
        cachedInputTokens += safeCached;
        outputTokens += safeOutput;
        if (double.IsFinite(callUsage.ElapsedMs) && callUsage.ElapsedMs > 0)
        {
            elapsedMs += callUsage.ElapsedMs;
        }

        if (callUsage.CostUsd is >= 0m and <= MaxSafeCallCostUsd)
        {
            var current = totalCostUsd ?? 0m;
            totalCostUsd = current <= decimal.MaxValue - callUsage.CostUsd.Value
                ? current + callUsage.CostUsd.Value
                : decimal.MaxValue;
        }
    }

    public static (
        int Requests,
        long InputTokens,
        long CachedInputTokens,
        long OutputTokens,
        double ElapsedMs,
        decimal? TotalCostUsd) ComputeNextFlushedWatermark(
            RouterSessionUsage flushedUsage,
            int accumulatedRequests,
            long accumulatedInputTokens,
            long accumulatedCachedInputTokens,
            long accumulatedOutputTokens,
            double accumulatedElapsedMs,
            decimal? accumulatedTotalCostUsd,
            int currentFlushedRequests,
            long currentFlushedInputTokens,
            long currentFlushedCachedInputTokens,
            long currentFlushedOutputTokens,
            double currentFlushedElapsedMs,
            decimal? currentFlushedTotalCostUsd)
    {
        ArgumentNullException.ThrowIfNull(flushedUsage);

        var costMatchesAccumulated = !accumulatedTotalCostUsd.HasValue ||
            (flushedUsage.Cost.HasValue &&
             double.IsFinite(flushedUsage.Cost.Value) &&
             flushedUsage.Cost.Value >= (double)accumulatedTotalCostUsd.Value);

        if (flushedUsage.Requests >= accumulatedRequests &&
            flushedUsage.InputTokens >= Math.Min(int.MaxValue, accumulatedInputTokens) &&
            flushedUsage.CachedInputTokens >= Math.Min(int.MaxValue, accumulatedCachedInputTokens) &&
            flushedUsage.OutputTokens >= Math.Min(int.MaxValue, accumulatedOutputTokens) &&
            costMatchesAccumulated)
        {
            return (
                accumulatedRequests,
                accumulatedInputTokens,
                accumulatedCachedInputTokens,
                accumulatedOutputTokens,
                accumulatedElapsedMs,
                accumulatedTotalCostUsd);
        }

        var nextRequests = Math.Clamp(flushedUsage.Requests, currentFlushedRequests, accumulatedRequests);
        var nextInput = Math.Clamp(Math.Max(0L, flushedUsage.InputTokens), currentFlushedInputTokens, accumulatedInputTokens);
        var nextCached = Math.Clamp(Math.Max(0L, flushedUsage.CachedInputTokens), currentFlushedCachedInputTokens, accumulatedCachedInputTokens);
        var nextOutput = Math.Clamp(Math.Max(0L, flushedUsage.OutputTokens), currentFlushedOutputTokens, accumulatedOutputTokens);
        var nextElapsed = double.IsFinite(flushedUsage.ElapsedMs)
            ? Math.Clamp(flushedUsage.ElapsedMs, currentFlushedElapsedMs, accumulatedElapsedMs)
            : currentFlushedElapsedMs;

        decimal? nextCost = currentFlushedTotalCostUsd;
        if (accumulatedTotalCostUsd.HasValue)
        {
            if (flushedUsage.Cost.HasValue && double.IsFinite(flushedUsage.Cost.Value) && flushedUsage.Cost.Value >= 0)
            {
                var rawCost = flushedUsage.Cost.Value >= (double)decimal.MaxValue
                    ? decimal.MaxValue
                    : (decimal)flushedUsage.Cost.Value;
                var minCost = currentFlushedTotalCostUsd ?? 0m;
                nextCost = Math.Clamp(rawCost, minCost, accumulatedTotalCostUsd.Value);
            }
        }
        else
        {
            nextCost = null;
        }

        return (nextRequests, nextInput, nextCached, nextOutput, nextElapsed, nextCost);
    }

    public static RouterSessionUsage BuildRouterSessionUsage(
        string sessionId,
        int requests,
        long inputTokens,
        long cachedInputTokens,
        long outputTokens,
        double elapsedMs,
        DateTimeOffset lastSeenAt,
        decimal? totalCostUsd)
    {
        double? cost = totalCostUsd.HasValue ? (double)totalCostUsd.Value : null;
        return new RouterSessionUsage(
            SessionId: sessionId,
            Requests: requests,
            InputTokens: (int)Math.Min(int.MaxValue, inputTokens),
            CachedInputTokens: (int)Math.Min(int.MaxValue, cachedInputTokens),
            OutputTokens: (int)Math.Min(int.MaxValue, outputTokens),
            ElapsedMs: elapsedMs,
            LastSeenAt: lastSeenAt,
            CloudValue: null,
            ElectricityCost: null,
            Savings: null,
            ActualCloudCost: cost,
            Cost: cost,
            Currency: cost.HasValue ? TaskCostSummary.DefaultCurrency : null,
            PerTarget: null);
    }

    public Task RecordCallAsync(string? sessionId, OpenAiSessionCallUsage callUsage, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(callUsage);

        var normalized = NormalizeSessionId(sessionId);
        if (normalized == null)
        {
            return Task.CompletedTask;
        }

        DateTimeOffset now;

        while (true)
        {
            var bucket = _sessions.GetOrAdd(normalized, static _ => new SessionBucket());

            lock (bucket.Gate)
            {
                if (bucket.Removed)
                {
                    continue;
                }

                now = _timeProvider.GetUtcNow();
                if (bucket.Requests > 0 && !bucket.HasUnflushedUsage && now - bucket.LastSeenAt > DefaultSessionTtl)
                {
                    bucket.Reset();
                }

                var req = bucket.Requests;
                var inp = bucket.InputTokens;
                var cached = bucket.CachedInputTokens;
                var outp = bucket.OutputTokens;
                var elapsed = bucket.ElapsedMs;
                var cost = bucket.TotalCostUsd;

                ApplyCallToAccumulated(callUsage, ref req, ref inp, ref cached, ref outp, ref elapsed, ref cost);

                bucket.Requests = req;
                bucket.InputTokens = inp;
                bucket.CachedInputTokens = cached;
                bucket.OutputTokens = outp;
                bucket.ElapsedMs = elapsed;
                bucket.TotalCostUsd = cost;
                bucket.LastSeenAt = now;
                break;
            }
        }

        EvictExcessSessionsIfNeeded(now, normalized);
        return Task.CompletedTask;
    }

    public Task<RouterSessionUsage?> GetSessionUsageAsync(string? sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalized = NormalizeSessionId(sessionId);
        if (normalized == null || !_sessions.TryGetValue(normalized, out var bucket))
        {
            return Task.FromResult<RouterSessionUsage?>(null);
        }

        lock (bucket.Gate)
        {
            if (bucket.Removed || bucket.Requests == 0)
            {
                return Task.FromResult<RouterSessionUsage?>(null);
            }

            if (!bucket.HasUnflushedUsage && _timeProvider.GetUtcNow() - bucket.LastSeenAt > DefaultSessionTtl)
            {
                bucket.Removed = true;
                _sessions.TryRemove(new KeyValuePair<string, SessionBucket>(normalized, bucket));
                return Task.FromResult<RouterSessionUsage?>(null);
            }

            return Task.FromResult<RouterSessionUsage?>(BuildRouterSessionUsage(
                normalized,
                bucket.Requests,
                bucket.InputTokens,
                bucket.CachedInputTokens,
                bucket.OutputTokens,
                bucket.ElapsedMs,
                bucket.LastSeenAt,
                bucket.TotalCostUsd));
        }
    }

    public Task<RouterSessionUsage?> GetFlushedSessionUsageAsync(string? sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalized = NormalizeSessionId(sessionId);
        if (normalized == null || !_sessions.TryGetValue(normalized, out var bucket))
        {
            return Task.FromResult<RouterSessionUsage?>(null);
        }

        lock (bucket.Gate)
        {
            if (bucket.Removed || bucket.Requests == 0)
            {
                return Task.FromResult<RouterSessionUsage?>(null);
            }

            if (!bucket.HasUnflushedUsage && _timeProvider.GetUtcNow() - bucket.LastSeenAt > DefaultSessionTtl)
            {
                bucket.Removed = true;
                _sessions.TryRemove(new KeyValuePair<string, SessionBucket>(normalized, bucket));
                return Task.FromResult<RouterSessionUsage?>(null);
            }

            if (bucket.FlushedRequests == 0 &&
                bucket.FlushedInputTokens == 0 &&
                bucket.FlushedCachedInputTokens == 0 &&
                bucket.FlushedOutputTokens == 0 &&
                !bucket.FlushedTotalCostUsd.HasValue)
            {
                return Task.FromResult<RouterSessionUsage?>(null);
            }

            return Task.FromResult<RouterSessionUsage?>(BuildRouterSessionUsage(
                normalized,
                bucket.FlushedRequests,
                bucket.FlushedInputTokens,
                bucket.FlushedCachedInputTokens,
                bucket.FlushedOutputTokens,
                bucket.FlushedElapsedMs,
                bucket.LastSeenAt,
                bucket.FlushedTotalCostUsd));
        }
    }

    public Task MarkFlushedAsync(string? sessionId, RouterSessionUsage flushedUsage, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(flushedUsage);

        var normalized = NormalizeSessionId(sessionId);
        if (normalized == null || !_sessions.TryGetValue(normalized, out var bucket))
        {
            return Task.CompletedTask;
        }

        lock (bucket.Gate)
        {
            if (bucket.Removed || bucket.Requests == 0)
            {
                return Task.CompletedTask;
            }

            var next = ComputeNextFlushedWatermark(
                flushedUsage,
                bucket.Requests,
                bucket.InputTokens,
                bucket.CachedInputTokens,
                bucket.OutputTokens,
                bucket.ElapsedMs,
                bucket.TotalCostUsd,
                bucket.FlushedRequests,
                bucket.FlushedInputTokens,
                bucket.FlushedCachedInputTokens,
                bucket.FlushedOutputTokens,
                bucket.FlushedElapsedMs,
                bucket.FlushedTotalCostUsd);

            bucket.FlushedRequests = next.Requests;
            bucket.FlushedInputTokens = next.InputTokens;
            bucket.FlushedCachedInputTokens = next.CachedInputTokens;
            bucket.FlushedOutputTokens = next.OutputTokens;
            bucket.FlushedElapsedMs = next.ElapsedMs;
            bucket.FlushedTotalCostUsd = next.TotalCostUsd;
        }

        return Task.CompletedTask;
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
                if (!kvp.Value.Removed &&
                    kvp.Value.Requests > 0 &&
                    !kvp.Value.HasUnflushedUsage &&
                    now - kvp.Value.LastSeenAt > DefaultSessionTtl)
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
                if (!kvp.Value.Removed && kvp.Value.Requests > 0 && !kvp.Value.HasUnflushedUsage)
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
                if (candidate.Bucket.Removed ||
                    candidate.Bucket.HasUnflushedUsage ||
                    candidate.Bucket.LastSeenAt != candidate.LastSeenAt)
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
        public int FlushedRequests { get; set; }
        public long FlushedInputTokens { get; set; }
        public long FlushedCachedInputTokens { get; set; }
        public long FlushedOutputTokens { get; set; }
        public double FlushedElapsedMs { get; set; }
        public decimal? FlushedTotalCostUsd { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }

        public bool HasUnflushedUsage => OpenAiSessionUsageStore.HasUnflushedUsage(
            Requests,
            InputTokens,
            CachedInputTokens,
            OutputTokens,
            TotalCostUsd,
            FlushedRequests,
            FlushedInputTokens,
            FlushedCachedInputTokens,
            FlushedOutputTokens,
            FlushedTotalCostUsd);

        public void Reset()
        {
            Requests = 0;
            InputTokens = 0;
            CachedInputTokens = 0;
            OutputTokens = 0;
            ElapsedMs = 0;
            TotalCostUsd = null;
            FlushedRequests = 0;
            FlushedInputTokens = 0;
            FlushedCachedInputTokens = 0;
            FlushedOutputTokens = 0;
            FlushedElapsedMs = 0;
            FlushedTotalCostUsd = null;
            LastSeenAt = default;
        }
    }
}
