using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using Xunit;

namespace NightCodeForge.Core.Tests.Inference;

public sealed class OpenAiSessionUsageStoreTests
{
    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public async Task RecordCallAsync_AndGetSessionUsageAsync_AccumulatesCallsClampsCachedTokensAndPreservesUnpricedVsZeroCost()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var store = new OpenAiSessionUsageStore(timeProvider);

        Assert.Null(await store.GetSessionUsageAsync(null));
        Assert.Null(await store.GetSessionUsageAsync("   "));
        Assert.Null(await store.GetSessionUsageAsync("unknown-session"));
        Assert.Null(await store.GetFlushedSessionUsageAsync("sess-1"));

        // 1. Unpriced call records tokens & clamped cache read without fabricating Cost or Currency
        await store.RecordCallAsync("  sess-1  ", new OpenAiSessionCallUsage(
            InputTokens: 1_000,
            CachedInputTokens: 1_500, // clamped to 1_000
            OutputTokens: 200,
            ElapsedMs: 350.5,
            CostUsd: null));

        var afterUnpriced = await store.GetSessionUsageAsync("sess-1");
        Assert.NotNull(afterUnpriced);
        Assert.Equal("sess-1", afterUnpriced!.SessionId);
        Assert.Equal(1, afterUnpriced.Requests);
        Assert.Equal(1_000, afterUnpriced.InputTokens);
        Assert.Equal(1_000, afterUnpriced.CachedInputTokens);
        Assert.Equal(200, afterUnpriced.OutputTokens);
        Assert.Equal(350.5, afterUnpriced.ElapsedMs);
        Assert.Null(afterUnpriced.Cost);
        Assert.Null(afterUnpriced.ActualCloudCost);
        Assert.Null(afterUnpriced.Currency);
        Assert.Null(await store.GetFlushedSessionUsageAsync("sess-1"));

        // 2. Priced call transitions Cost & Currency to "$"
        await store.RecordCallAsync("sess-1", new OpenAiSessionCallUsage(
            InputTokens: 500,
            CachedInputTokens: 200,
            OutputTokens: 50,
            ElapsedMs: 149.5,
            CostUsd: 0.0050m));

        var baseline = await store.GetSessionUsageAsync("SESS-1");
        Assert.NotNull(baseline);
        Assert.Equal(2, baseline!.Requests);
        Assert.Equal(1_500, baseline.InputTokens);
        Assert.Equal(1_200, baseline.CachedInputTokens);
        Assert.Equal(250, baseline.OutputTokens);
        Assert.Equal(500.0, baseline.ElapsedMs);
        Assert.Equal(0.005, baseline.Cost);
        Assert.Equal(0.005, baseline.ActualCloudCost);
        Assert.Equal(TaskCostSummary.DefaultCurrency, baseline.Currency);

        await store.MarkFlushedAsync("sess-1", baseline);
        var flushedBaseline = await store.GetFlushedSessionUsageAsync("SESS-1");
        Assert.NotNull(flushedBaseline);
        Assert.Equal(0.005, flushedBaseline!.Cost);

        // 3. Explicit $0.00 turn after priced turn produces exact 0.0 delta via SessionUsageDelta.Compute
        await store.RecordCallAsync("sess-1", new OpenAiSessionCallUsage(
            InputTokens: 400,
            CachedInputTokens: 0,
            OutputTokens: 40,
            ElapsedMs: 100.0,
            CostUsd: 0m));

        var finalUsage = await store.GetSessionUsageAsync("sess-1");
        var delta = SessionUsageDelta.Compute(finalUsage, flushedBaseline);
        Assert.NotNull(delta);
        Assert.Equal(400, delta!.InputTokens);
        Assert.Equal(0, delta.CachedInputTokens);
        Assert.Equal(40, delta.OutputTokens);
        Assert.Equal(0.0, delta.Cost);
        Assert.Equal(0.0, delta.ActualCloudCost);
        Assert.Equal("$", delta.Currency);
    }

    [Fact]
    public async Task SlidingTtl_PreservesUnflushedSessionsPast24h_AndExpiresFlushedInactiveSessions()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var store = new OpenAiSessionUsageStore(timeProvider);

        await store.RecordCallAsync("ttl-sess", new OpenAiSessionCallUsage(500, 100, 50, 100, 0.002m));
        var recorded = await store.GetSessionUsageAsync("ttl-sess");
        Assert.NotNull(recorded);

        // Unflushed crash checkpoint must survive past 24h DefaultSessionTtl
        timeProvider.Advance(TimeSpan.FromHours(30));
        var stillAliveUnflushed = await store.GetSessionUsageAsync("ttl-sess");
        Assert.NotNull(stillAliveUnflushed);
        Assert.Equal(0.002, stillAliveUnflushed!.Cost);

        // Once flushed while still >24h since LastSeenAt, it becomes eligible to expire immediately
        await store.MarkFlushedAsync("ttl-sess", stillAliveUnflushed);
        Assert.Null(await store.GetSessionUsageAsync("ttl-sess"));

        // Re-record to refresh LastSeenAt, flush it, then test 20h alive / 25h expired
        await store.RecordCallAsync("ttl-sess", new OpenAiSessionCallUsage(100, 0, 10, 50, 0.001m));
        var updated = await store.GetSessionUsageAsync("ttl-sess");
        await store.MarkFlushedAsync("ttl-sess", updated!);
        Assert.NotNull(await store.GetFlushedSessionUsageAsync("ttl-sess"));

        timeProvider.Advance(TimeSpan.FromHours(20));
        Assert.NotNull(await store.GetSessionUsageAsync("ttl-sess"));

        timeProvider.Advance(TimeSpan.FromHours(5));
        Assert.Null(await store.GetSessionUsageAsync("ttl-sess"));
        Assert.Null(await store.GetFlushedSessionUsageAsync("ttl-sess"));

        // Re-recording on expired session starts fresh
        await store.RecordCallAsync("ttl-sess", new OpenAiSessionCallUsage(200, 25, 10, 50, 0.001m));
        var fresh = await store.GetSessionUsageAsync("ttl-sess");
        Assert.NotNull(fresh);
        Assert.Equal(1, fresh!.Requests);
        Assert.Equal(200, fresh.InputTokens);
        Assert.Equal(0.001, fresh.Cost);
    }

    [Fact]
    public async Task RecordCallAsync_EvictsOldestFlushedSessionsBeyondMaxTrackedSessions_WhilePreservingUnflushed()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var store = new OpenAiSessionUsageStore(timeProvider);

        await store.RecordCallAsync("unflushed-survivor", new OpenAiSessionCallUsage(100, 0, 20, 10, 0.005m));
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        int total = OpenAiSessionUsageStore.MaxTrackedSessions + 10;
        for (int i = 0; i < total; i++)
        {
            var key = $"session-{i}";
            await store.RecordCallAsync(key, new OpenAiSessionCallUsage(10, 0, 5, 10, 0.0001m));
            var usage = await store.GetSessionUsageAsync(key);
            await store.MarkFlushedAsync(key, usage!);
            timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        // Unflushed session survives eviction regardless of age
        Assert.NotNull(await store.GetSessionUsageAsync("unflushed-survivor"));

        // Oldest 11 flushed sessions were evicted, newest sessions remain intact
        for (int i = 0; i < 11; i++)
        {
            Assert.Null(await store.GetSessionUsageAsync($"session-{i}"));
        }

        for (int i = 11; i < total; i++)
        {
            Assert.NotNull(await store.GetSessionUsageAsync($"session-{i}"));
        }
    }

    [Fact]
    public async Task RecordCallAsync_ConcurrentWithGetAndEviction_NeverLosesRecordedCalls()
    {
        var store = new OpenAiSessionUsageStore(TimeProvider.System);
        const int rounds = 5;
        const int writerCount = 4;
        const int callsPerWriterPerRound = 50;
        const int churnWorkers = 4;
        const int coldSessionsPerWorkerPerRound = 80; // 320 cold/round (< MaxTrackedSessions) => 1600 total > MaxTrackedSessions

        for (int round = 0; round < rounds; round++)
        {
            int currentRound = round;
            var roundTasks = new List<Task>();

            for (int w = 0; w < writerCount; w++)
            {
                roundTasks.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < callsPerWriterPerRound; i++)
                    {
                        await store.RecordCallAsync("hot-session", new OpenAiSessionCallUsage(100, 25, 10, 5.0, 0.001m));
                    }
                }));
            }

            for (int c = 0; c < churnWorkers; c++)
            {
                int churnWorker = c;
                roundTasks.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < coldSessionsPerWorkerPerRound; i++)
                    {
                        var coldKey = $"cold-{currentRound}-{churnWorker}-{i}";
                        await store.RecordCallAsync(coldKey, new OpenAiSessionCallUsage(10, 0, 2, 1.0, 0.0001m));
                        var coldUsage = await store.GetSessionUsageAsync(coldKey);
                        if (coldUsage != null)
                        {
                            await store.MarkFlushedAsync(coldKey, coldUsage);
                        }
                        if (i % 10 == 0)
                        {
                            _ = await store.GetSessionUsageAsync("hot-session");
                        }
                    }
                }));
            }

            await Task.WhenAll(roundTasks);
        }

        const int totalHotCalls = rounds * writerCount * callsPerWriterPerRound;
        var hot = await store.GetSessionUsageAsync("hot-session");
        Assert.NotNull(hot);
        Assert.Equal(totalHotCalls, hot!.Requests);
        Assert.Equal(totalHotCalls * 100, hot.InputTokens);
        Assert.Equal(totalHotCalls * 25, hot.CachedInputTokens);
        Assert.Equal(totalHotCalls * 10, hot.OutputTokens);
        Assert.Equal(totalHotCalls * 0.001, hot.Cost!.Value, precision: 6);
    }

    [Fact]
    public async Task RecordCallAsync_OutOfRangeOrNegativeCostUsd_DoesNotOverflowOrCorruptTotals()
    {
        var store = new OpenAiSessionUsageStore(TimeProvider.System);

        await store.RecordCallAsync("safe-sess", new OpenAiSessionCallUsage(100, 0, 10, 10.0, 0.25m));
        await store.RecordCallAsync("safe-sess", new OpenAiSessionCallUsage(100, 0, 10, 10.0, decimal.MaxValue));
        await store.RecordCallAsync("safe-sess", new OpenAiSessionCallUsage(100, 0, 10, 10.0, -5.0m));
        await store.RecordCallAsync("safe-sess", new OpenAiSessionCallUsage(100, 0, 10, 10.0, 0.75m));

        var usage = await store.GetSessionUsageAsync("safe-sess");
        Assert.NotNull(usage);
        Assert.Equal(4, usage!.Requests);
        Assert.Equal(400, usage.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
        Assert.Equal(1.0, usage.Cost);
    }

    [Fact]
    public async Task MarkFlushedAsync_WithMatchingTokensButLowerOrNullCost_DoesNotPrematurelyFlushCost_AndExactRepeatingDecimalFlushesCleanly()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var store = new OpenAiSessionUsageStore(timeProvider);

        const string partialCostSession = "partial-cost-sess";
        await store.RecordCallAsync(partialCostSession, new OpenAiSessionCallUsage(
            InputTokens: 1_000,
            CachedInputTokens: 100,
            OutputTokens: 100,
            ElapsedMs: 250.0,
            CostUsd: 0.010m));

        // 1. Matching tokens & requests, but Cost == null -> must NOT flush Cost
        var usageWithNullCost = new RouterSessionUsage(
            SessionId: partialCostSession,
            Requests: 1,
            InputTokens: 1_000,
            CachedInputTokens: 100,
            OutputTokens: 100,
            ElapsedMs: 250.0,
            LastSeenAt: timeProvider.GetUtcNow(),
            CloudValue: null,
            ElectricityCost: null,
            Savings: null,
            ActualCloudCost: null,
            Cost: null,
            Currency: null,
            PerTarget: null);
        await store.MarkFlushedAsync(partialCostSession, usageWithNullCost);

        var flushedAfterNull = await store.GetFlushedSessionUsageAsync(partialCostSession);
        Assert.NotNull(flushedAfterNull);
        Assert.Null(flushedAfterNull!.Cost);

        timeProvider.Advance(TimeSpan.FromHours(30));
        Assert.NotNull(await store.GetSessionUsageAsync(partialCostSession));

        // 2. Matching tokens & requests, but Cost == 0.004 (< 0.010) -> must clamp to 0.004 and remain unflushed
        var usageWithPartialCost = usageWithNullCost with { Cost = 0.004, ActualCloudCost = 0.004, Currency = "$" };
        await store.MarkFlushedAsync(partialCostSession, usageWithPartialCost);

        var flushedAfterPartial = await store.GetFlushedSessionUsageAsync(partialCostSession);
        Assert.NotNull(flushedAfterPartial);
        Assert.Equal(0.004, flushedAfterPartial!.Cost!.Value, precision: 6);

        timeProvider.Advance(TimeSpan.FromHours(30));
        Assert.NotNull(await store.GetSessionUsageAsync(partialCostSession));

        // 3. Repeating decimal cost (1m / 3m): round-tripping through BuildRouterSessionUsage (double) flushes cleanly
        const string repeatingDecimalSession = "repeating-decimal-sess";
        await store.RecordCallAsync(repeatingDecimalSession, new OpenAiSessionCallUsage(
            InputTokens: 500,
            CachedInputTokens: 0,
            OutputTokens: 50,
            ElapsedMs: 100.0,
            CostUsd: 1m / 3m));
        var repeatingUsage = await store.GetSessionUsageAsync(repeatingDecimalSession);
        Assert.NotNull(repeatingUsage);
        await store.MarkFlushedAsync(repeatingDecimalSession, repeatingUsage!);

        timeProvider.Advance(TimeSpan.FromHours(25));
        Assert.Null(await store.GetSessionUsageAsync(repeatingDecimalSession));
    }
}
