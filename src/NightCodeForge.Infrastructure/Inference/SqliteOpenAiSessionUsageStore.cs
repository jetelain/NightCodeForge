using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Data;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// SQLite-backed durable <see cref="IOpenAiSessionUsageStore"/> persisting cumulative and flushed-watermark
/// token counts and USD costs across mid-stage host crashes.
/// Uses short-lived <see cref="IDbContextFactory{TContext}"/> contexts serialized per session via striped semaphores.
/// </summary>
public sealed class SqliteOpenAiSessionUsageStore : IOpenAiSessionUsageStore, IDisposable
{
    private const int LockStripeCount = 64;
    private const int PruneCheckIntervalCalls = 64;
    private const int PruneBatchLimit = 64;

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SqliteOpenAiSessionUsageStore> _logger;
    private readonly SemaphoreSlim[] _stripes;
    private readonly ConcurrentDictionary<string, CachedEntry> _cache = new(StringComparer.Ordinal);
    private long _callCounter;
    private int _pruneInFlight;
    private int _disposed;

    public SqliteOpenAiSessionUsageStore(
        IDbContextFactory<AppDbContext> dbContextFactory,
        TimeProvider timeProvider,
        ILogger<SqliteOpenAiSessionUsageStore> logger)
    {
        _dbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _stripes = new SemaphoreSlim[LockStripeCount];
        for (int i = 0; i < LockStripeCount; i++)
        {
            _stripes[i] = new SemaphoreSlim(1, 1);
        }
    }

    public async Task RecordCallAsync(
        string? sessionId,
        OpenAiSessionCallUsage callUsage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callUsage);

        var normalized = OpenAiSessionUsageStore.NormalizeSessionId(sessionId);
        if (normalized == null)
        {
            return;
        }

        var stripe = GetStripe(normalized);
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

            var row = await db.OpenAiSessionUsageCheckpoints
                .FindAsync([normalized], cancellationToken)
                .ConfigureAwait(false);

            if (row == null)
            {
                row = new OpenAiSessionUsageCheckpoint { SessionId = normalized };
                db.OpenAiSessionUsageCheckpoints.Add(row);
            }
            else if (row.AccumulatedRequests > 0 &&
                     !HasUnflushedUsage(row) &&
                     now.UtcDateTime - GetUtcLastSeen(row) > OpenAiSessionUsageStore.DefaultSessionTtl)
            {
                ResetCheckpoint(row);
            }

            var req = row.AccumulatedRequests;
            var inp = row.AccumulatedInputTokens;
            var cached = row.AccumulatedCachedInputTokens;
            var outp = row.AccumulatedOutputTokens;
            var elapsed = row.AccumulatedElapsedMs;
            var cost = row.AccumulatedTotalCostUsd;

            OpenAiSessionUsageStore.ApplyCallToAccumulated(
                callUsage,
                ref req,
                ref inp,
                ref cached,
                ref outp,
                ref elapsed,
                ref cost);

            row.AccumulatedRequests = req;
            row.AccumulatedInputTokens = inp;
            row.AccumulatedCachedInputTokens = cached;
            row.AccumulatedOutputTokens = outp;
            row.AccumulatedElapsedMs = elapsed;
            row.AccumulatedTotalCostUsd = cost;
            row.LastSeenAtUtc = now.UtcDateTime;

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _cache[normalized] = CachedEntry.FromEntity(row);
        }
        finally
        {
            stripe.Release();
        }

        EvictCacheIfNeeded(normalized);

        if (Interlocked.Increment(ref _callCounter) % PruneCheckIntervalCalls == 0)
        {
            await TryPruneExpiredFlushedRowsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<RouterSessionUsage?> GetSessionUsageAsync(
        string? sessionId,
        CancellationToken cancellationToken = default)
    {
        var normalized = OpenAiSessionUsageStore.NormalizeSessionId(sessionId);
        if (normalized == null)
        {
            return null;
        }

        var stripe = GetStripe(normalized);
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entry = await GetOrLoadActiveEntryAsync(normalized, cancellationToken).ConfigureAwait(false);
            if (entry == null || entry.Requests == 0)
            {
                return null;
            }

            return OpenAiSessionUsageStore.BuildRouterSessionUsage(
                normalized,
                entry.Requests,
                entry.InputTokens,
                entry.CachedInputTokens,
                entry.OutputTokens,
                entry.ElapsedMs,
                entry.LastSeenAt,
                entry.TotalCostUsd);
        }
        finally
        {
            stripe.Release();
        }
    }

    public async Task<RouterSessionUsage?> GetFlushedSessionUsageAsync(
        string? sessionId,
        CancellationToken cancellationToken = default)
    {
        var normalized = OpenAiSessionUsageStore.NormalizeSessionId(sessionId);
        if (normalized == null)
        {
            return null;
        }

        var stripe = GetStripe(normalized);
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entry = await GetOrLoadActiveEntryAsync(normalized, cancellationToken).ConfigureAwait(false);
            if (entry == null || entry.Requests == 0)
            {
                return null;
            }

            if (entry.FlushedRequests == 0 &&
                entry.FlushedInputTokens == 0 &&
                entry.FlushedCachedInputTokens == 0 &&
                entry.FlushedOutputTokens == 0 &&
                !entry.FlushedTotalCostUsd.HasValue)
            {
                return null;
            }

            return OpenAiSessionUsageStore.BuildRouterSessionUsage(
                normalized,
                entry.FlushedRequests,
                entry.FlushedInputTokens,
                entry.FlushedCachedInputTokens,
                entry.FlushedOutputTokens,
                entry.FlushedElapsedMs,
                entry.LastSeenAt,
                entry.FlushedTotalCostUsd);
        }
        finally
        {
            stripe.Release();
        }
    }

    public async Task MarkFlushedAsync(
        string? sessionId,
        RouterSessionUsage flushedUsage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flushedUsage);

        var normalized = OpenAiSessionUsageStore.NormalizeSessionId(sessionId);
        if (normalized == null)
        {
            return;
        }

        var stripe = GetStripe(normalized);
        await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.OpenAiSessionUsageCheckpoints
                .FindAsync([normalized], cancellationToken)
                .ConfigureAwait(false);

            if (row == null || row.AccumulatedRequests == 0)
            {
                return;
            }

            var next = OpenAiSessionUsageStore.ComputeNextFlushedWatermark(
                flushedUsage,
                row.AccumulatedRequests,
                row.AccumulatedInputTokens,
                row.AccumulatedCachedInputTokens,
                row.AccumulatedOutputTokens,
                row.AccumulatedElapsedMs,
                row.AccumulatedTotalCostUsd,
                row.FlushedRequests,
                row.FlushedInputTokens,
                row.FlushedCachedInputTokens,
                row.FlushedOutputTokens,
                row.FlushedElapsedMs,
                row.FlushedTotalCostUsd);

            row.FlushedRequests = next.Requests;
            row.FlushedInputTokens = next.InputTokens;
            row.FlushedCachedInputTokens = next.CachedInputTokens;
            row.FlushedOutputTokens = next.OutputTokens;
            row.FlushedElapsedMs = next.ElapsedMs;
            row.FlushedTotalCostUsd = next.TotalCostUsd;

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            _cache[normalized] = CachedEntry.FromEntity(row);
        }
        finally
        {
            stripe.Release();
        }
    }

    private async Task<CachedEntry?> GetOrLoadActiveEntryAsync(string normalized, CancellationToken cancellationToken)
    {
        if (!_cache.TryGetValue(normalized, out var entry))
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.OpenAiSessionUsageCheckpoints
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.SessionId == normalized, cancellationToken)
                .ConfigureAwait(false);

            if (row == null || row.AccumulatedRequests == 0)
            {
                return null;
            }

            entry = CachedEntry.FromEntity(row);
            _cache[normalized] = entry;
        }

        if (!entry.HasUnflushedUsage &&
            _timeProvider.GetUtcNow() - entry.LastSeenAt > OpenAiSessionUsageStore.DefaultSessionTtl)
        {
            await DeleteExpiredEntryAsync(normalized, cancellationToken).ConfigureAwait(false);
            return null;
        }

        return entry;
    }

    private async Task DeleteExpiredEntryAsync(string normalized, CancellationToken cancellationToken)
    {
        _cache.TryRemove(normalized, out _);

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.OpenAiSessionUsageCheckpoints
            .FindAsync([normalized], cancellationToken)
            .ConfigureAwait(false);

        if (row != null &&
            !HasUnflushedUsage(row) &&
            _timeProvider.GetUtcNow().UtcDateTime - GetUtcLastSeen(row) > OpenAiSessionUsageStore.DefaultSessionTtl)
        {
            db.OpenAiSessionUsageCheckpoints.Remove(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TryPruneExpiredFlushedRowsAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _pruneInFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var cutoffUtc = _timeProvider.GetUtcNow().UtcDateTime - OpenAiSessionUsageStore.DefaultSessionTtl;
            List<string> candidateIds;
            await using (var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                candidateIds = await db.OpenAiSessionUsageCheckpoints
                    .AsNoTracking()
                    .Where(c => c.LastSeenAtUtc < cutoffUtc
                        && c.AccumulatedRequests <= c.FlushedRequests
                        && c.AccumulatedInputTokens <= c.FlushedInputTokens
                        && c.AccumulatedCachedInputTokens <= c.FlushedCachedInputTokens
                        && c.AccumulatedOutputTokens <= c.FlushedOutputTokens
                        && (c.AccumulatedTotalCostUsd == null || c.FlushedTotalCostUsd != null))
                    .OrderBy(c => c.LastSeenAtUtc)
                    .Select(c => c.SessionId)
                    .Take(PruneBatchLimit)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var sessionId in candidateIds)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var stripe = GetStripe(sessionId);
                await stripe.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                    var row = await db.OpenAiSessionUsageCheckpoints
                        .FindAsync([sessionId], cancellationToken)
                        .ConfigureAwait(false);

                    if (row != null &&
                        !HasUnflushedUsage(row) &&
                        GetUtcLastSeen(row) < cutoffUtc)
                    {
                        db.OpenAiSessionUsageCheckpoints.Remove(row);
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                        _cache.TryRemove(sessionId, out _);
                    }
                }
                finally
                {
                    stripe.Release();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to prune expired OpenAI session usage checkpoints.");
        }
        finally
        {
            Interlocked.Exchange(ref _pruneInFlight, 0);
        }
    }

    private void EvictCacheIfNeeded(string protectedSessionKey)
    {
        if (_cache.Count <= OpenAiSessionUsageStore.MaxTrackedSessions)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        foreach (var kvp in _cache)
        {
            if (!kvp.Value.HasUnflushedUsage && now - kvp.Value.LastSeenAt > OpenAiSessionUsageStore.DefaultSessionTtl)
            {
                _cache.TryRemove(kvp);
            }
        }

        if (_cache.Count <= OpenAiSessionUsageStore.MaxTrackedSessions)
        {
            return;
        }

        var candidates = _cache
            .Where(kvp => !StringComparer.Ordinal.Equals(kvp.Key, protectedSessionKey))
            .OrderBy(kvp => kvp.Value.LastSeenAt)
            .ToList();

        int toRemove = _cache.Count - OpenAiSessionUsageStore.MaxTrackedSessions;
        for (int i = 0; i < candidates.Count && toRemove > 0; i++)
        {
            if (_cache.TryRemove(candidates[i]))
            {
                toRemove--;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var stripe in _stripes)
        {
            stripe.Dispose();
        }
    }

    private SemaphoreSlim GetStripe(string normalizedKey)
    {
        var hash = (uint)StringComparer.Ordinal.GetHashCode(normalizedKey);
        return _stripes[hash % LockStripeCount];
    }

    private static DateTime GetUtcLastSeen(OpenAiSessionUsageCheckpoint row) =>
        row.LastSeenAtUtc.Kind == DateTimeKind.Utc
            ? row.LastSeenAtUtc
            : DateTime.SpecifyKind(row.LastSeenAtUtc, DateTimeKind.Utc);

    private static bool HasUnflushedUsage(OpenAiSessionUsageCheckpoint row) =>
        OpenAiSessionUsageStore.HasUnflushedUsage(
            row.AccumulatedRequests,
            row.AccumulatedInputTokens,
            row.AccumulatedCachedInputTokens,
            row.AccumulatedOutputTokens,
            row.AccumulatedTotalCostUsd,
            row.FlushedRequests,
            row.FlushedInputTokens,
            row.FlushedCachedInputTokens,
            row.FlushedOutputTokens,
            row.FlushedTotalCostUsd);

    private static void ResetCheckpoint(OpenAiSessionUsageCheckpoint row)
    {
        row.AccumulatedRequests = 0;
        row.AccumulatedInputTokens = 0;
        row.AccumulatedCachedInputTokens = 0;
        row.AccumulatedOutputTokens = 0;
        row.AccumulatedElapsedMs = 0;
        row.AccumulatedTotalCostUsd = null;
        row.FlushedRequests = 0;
        row.FlushedInputTokens = 0;
        row.FlushedCachedInputTokens = 0;
        row.FlushedOutputTokens = 0;
        row.FlushedElapsedMs = 0;
        row.FlushedTotalCostUsd = null;
        row.LastSeenAtUtc = default;
    }

    private sealed record CachedEntry(
        int Requests,
        long InputTokens,
        long CachedInputTokens,
        long OutputTokens,
        double ElapsedMs,
        decimal? TotalCostUsd,
        int FlushedRequests,
        long FlushedInputTokens,
        long FlushedCachedInputTokens,
        long FlushedOutputTokens,
        double FlushedElapsedMs,
        decimal? FlushedTotalCostUsd,
        DateTimeOffset LastSeenAt)
    {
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

        public static CachedEntry FromEntity(OpenAiSessionUsageCheckpoint row) => new(
            Requests: row.AccumulatedRequests,
            InputTokens: row.AccumulatedInputTokens,
            CachedInputTokens: row.AccumulatedCachedInputTokens,
            OutputTokens: row.AccumulatedOutputTokens,
            ElapsedMs: row.AccumulatedElapsedMs,
            TotalCostUsd: row.AccumulatedTotalCostUsd,
            FlushedRequests: row.FlushedRequests,
            FlushedInputTokens: row.FlushedInputTokens,
            FlushedCachedInputTokens: row.FlushedCachedInputTokens,
            FlushedOutputTokens: row.FlushedOutputTokens,
            FlushedElapsedMs: row.FlushedElapsedMs,
            FlushedTotalCostUsd: row.FlushedTotalCostUsd,
            LastSeenAt: new DateTimeOffset(GetUtcLastSeen(row), TimeSpan.Zero));
    }
}
