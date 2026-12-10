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
    public void RecordCall_AndGetSessionUsage_AccumulatesCallsClampsCachedTokensAndPreservesUnpricedVsZeroCost()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var store = new OpenAiSessionUsageStore(timeProvider);

        Assert.Null(store.GetSessionUsage(null));
        Assert.Null(store.GetSessionUsage("   "));
        Assert.Null(store.GetSessionUsage("unknown-session"));

        // 1. Unpriced call records tokens & clamped cache read without fabricating Cost or Currency
        store.RecordCall("  sess-1  ", new OpenAiSessionCallUsage(
            InputTokens: 1_000,
            CachedInputTokens: 1_500, // clamped to 1_000
            OutputTokens: 200,
            ElapsedMs: 350.5,
            CostUsd: null));

        var afterUnpriced = store.GetSessionUsage("sess-1");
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

        // 2. Priced call transitions Cost & Currency to "$"
        store.RecordCall("sess-1", new OpenAiSessionCallUsage(
            InputTokens: 500,
            CachedInputTokens: 200,
            OutputTokens: 50,
            ElapsedMs: 149.5,
            CostUsd: 0.0050m));

        var baseline = store.GetSessionUsage("SESS-1");
        Assert.NotNull(baseline);
        Assert.Equal(2, baseline!.Requests);
        Assert.Equal(1_500, baseline.InputTokens);
        Assert.Equal(1_200, baseline.CachedInputTokens);
        Assert.Equal(250, baseline.OutputTokens);
        Assert.Equal(500.0, baseline.ElapsedMs);
        Assert.Equal(0.005, baseline.Cost);
        Assert.Equal(0.005, baseline.ActualCloudCost);
        Assert.Equal(TaskCostSummary.DefaultCurrency, baseline.Currency);

        // 3. Explicit $0.00 turn after priced turn produces exact 0.0 delta via SessionUsageDelta.Compute
        store.RecordCall("sess-1", new OpenAiSessionCallUsage(
            InputTokens: 400,
            CachedInputTokens: 0,
            OutputTokens: 40,
            ElapsedMs: 100.0,
            CostUsd: 0m));

        var finalUsage = store.GetSessionUsage("sess-1");
        var delta = SessionUsageDelta.Compute(finalUsage, baseline);
        Assert.NotNull(delta);
        Assert.Equal(400, delta!.InputTokens);
        Assert.Equal(0, delta.CachedInputTokens);
        Assert.Equal(40, delta.OutputTokens);
        Assert.Equal(0.0, delta.Cost);
        Assert.Equal(0.0, delta.ActualCloudCost);
        Assert.Equal("$", delta.Currency);
    }

    [Fact]
    public void SlidingTtl_ExpiresInactiveSessionsAndResetsOnReuse()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var store = new OpenAiSessionUsageStore(timeProvider);

        store.RecordCall("ttl-sess", new OpenAiSessionCallUsage(500, 100, 50, 100, 0.002m));
        Assert.NotNull(store.GetSessionUsage("ttl-sess"));

        // Sliding window: 20h < 24h TTL still alive
        timeProvider.Advance(TimeSpan.FromHours(20));
        Assert.NotNull(store.GetSessionUsage("ttl-sess"));

        // Past 24h since last RecordCall -> expired and pruned
        timeProvider.Advance(TimeSpan.FromHours(5));
        Assert.Null(store.GetSessionUsage("ttl-sess"));

        // Re-recording on expired session starts fresh
        store.RecordCall("ttl-sess", new OpenAiSessionCallUsage(200, 25, 10, 50, 0.001m));
        var fresh = store.GetSessionUsage("ttl-sess");
        Assert.NotNull(fresh);
        Assert.Equal(1, fresh!.Requests);
        Assert.Equal(200, fresh.InputTokens);
        Assert.Equal(0.001, fresh.Cost);
    }

    [Fact]
    public void RecordCall_EvictsOldestSessionsBeyondMaxTrackedSessions()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var store = new OpenAiSessionUsageStore(timeProvider);

        int total = OpenAiSessionUsageStore.MaxTrackedSessions + 10;
        for (int i = 0; i < total; i++)
        {
            store.RecordCall($"session-{i}", new OpenAiSessionCallUsage(10, 0, 5, 10, 0.0001m));
            timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        // Oldest 10 sessions were evicted, newest sessions remain intact
        for (int i = 0; i < 10; i++)
        {
            Assert.Null(store.GetSessionUsage($"session-{i}"));
        }

        for (int i = 10; i < total; i++)
        {
            Assert.NotNull(store.GetSessionUsage($"session-{i}"));
        }
    }

    [Fact]
    public async Task RecordCall_ConcurrentWithGetAndEviction_NeverLosesRecordedCalls()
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
                roundTasks.Add(Task.Run(() =>
                {
                    for (int i = 0; i < callsPerWriterPerRound; i++)
                    {
                        store.RecordCall("hot-session", new OpenAiSessionCallUsage(100, 25, 10, 5.0, 0.001m));
                    }
                }));
            }

            for (int c = 0; c < churnWorkers; c++)
            {
                int churnWorker = c;
                roundTasks.Add(Task.Run(() =>
                {
                    for (int i = 0; i < coldSessionsPerWorkerPerRound; i++)
                    {
                        store.RecordCall($"cold-{currentRound}-{churnWorker}-{i}", new OpenAiSessionCallUsage(10, 0, 2, 1.0, 0.0001m));
                        if (i % 10 == 0)
                        {
                            _ = store.GetSessionUsage("hot-session");
                        }
                    }
                }));
            }

            await Task.WhenAll(roundTasks);
        }

        const int totalHotCalls = rounds * writerCount * callsPerWriterPerRound;
        var hot = store.GetSessionUsage("hot-session");
        Assert.NotNull(hot);
        Assert.Equal(totalHotCalls, hot!.Requests);
        Assert.Equal(totalHotCalls * 100, hot.InputTokens);
        Assert.Equal(totalHotCalls * 25, hot.CachedInputTokens);
        Assert.Equal(totalHotCalls * 10, hot.OutputTokens);
        Assert.Equal(totalHotCalls * 0.001, hot.Cost!.Value, precision: 6);
    }

    [Fact]
    public void RecordCall_OutOfRangeOrNegativeCostUsd_DoesNotOverflowOrCorruptTotals()
    {
        var store = new OpenAiSessionUsageStore(TimeProvider.System);

        store.RecordCall("safe-sess", new OpenAiSessionCallUsage(100, 0, 10, 10.0, 0.25m));
        store.RecordCall("safe-sess", new OpenAiSessionCallUsage(100, 0, 10, 10.0, decimal.MaxValue));
        store.RecordCall("safe-sess", new OpenAiSessionCallUsage(100, 0, 10, 10.0, -5.0m));
        store.RecordCall("safe-sess", new OpenAiSessionCallUsage(100, 0, 10, 10.0, 0.75m));

        var usage = store.GetSessionUsage("safe-sess");
        Assert.NotNull(usage);
        Assert.Equal(4, usage!.Requests);
        Assert.Equal(400, usage.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
        Assert.Equal(1.0, usage.Cost);
    }
}
