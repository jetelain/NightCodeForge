using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Inference;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Inference;

public sealed class SqliteOpenAiSessionUsageStoreTests : IAsyncLifetime
{
    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-usage-store-{Guid.NewGuid():N}");
    private ServiceProvider _provider = null!;
    private IDbContextFactory<AppDbContext> _dbContextFactory = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "usage.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNightCodeForgeCoreAndInfrastructure($"Data Source={dbPath};");
        _provider = services.BuildServiceProvider();
        _dbContextFactory = _provider.GetRequiredService<IDbContextFactory<AppDbContext>>();

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        await db.EnsureDatabaseCreatedAndWalAsync();
    }

    public async Task DisposeAsync()
    {
        if (_provider != null)
        {
            await _provider.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RecordCallAsync_PersistsAcrossSimulatedCrash_AndUnflushedCheckpointSurvivesPast24h()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var sessionId = LlmSessionIds.ForStage(401, "implementation");

        // Pre-crash store instance
        var storeBeforeCrash = new SqliteOpenAiSessionUsageStore(
            _dbContextFactory,
            timeProvider,
            NullLogger<SqliteOpenAiSessionUsageStore>.Instance);

        await storeBeforeCrash.RecordCallAsync(sessionId, new OpenAiSessionCallUsage(
            InputTokens: 1_000,
            CachedInputTokens: 200,
            OutputTokens: 150,
            ElapsedMs: 320.0,
            CostUsd: 0.0040m));
        await storeBeforeCrash.RecordCallAsync(sessionId, new OpenAiSessionCallUsage(
            InputTokens: 500,
            CachedInputTokens: 100,
            OutputTokens: 50,
            ElapsedMs: 180.0,
            CostUsd: 0.0020m));

        // Simulate > 24h downtime before recovery
        timeProvider.Advance(TimeSpan.FromHours(48));

        // Fresh store instance (simulates process restart after crash)
        var storeAfterRestart = new SqliteOpenAiSessionUsageStore(
            _dbContextFactory,
            timeProvider,
            NullLogger<SqliteOpenAiSessionUsageStore>.Instance);

        var recovered = await storeAfterRestart.GetSessionUsageAsync(sessionId);
        Assert.NotNull(recovered);
        Assert.Equal(2, recovered!.Requests);
        Assert.Equal(1_500, recovered.InputTokens);
        Assert.Equal(300, recovered.CachedInputTokens);
        Assert.Equal(200, recovered.OutputTokens);
        Assert.Equal(500.0, recovered.ElapsedMs);
        Assert.Equal(0.0060, recovered.Cost!.Value, precision: 6);
        Assert.Equal(0.0060, recovered.ActualCloudCost!.Value, precision: 6);
        Assert.Equal("$", recovered.Currency);

        // Unflushed checkpoint has zero flushed baseline
        Assert.Null(await storeAfterRestart.GetFlushedSessionUsageAsync(sessionId));
    }

    [Fact]
    public async Task MarkFlushedAsync_AdvancesWatermarkMonotonically_AndExpiresOnlyAfterFullFlush()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var sessionId = LlmSessionIds.ForIdeation(7, 88);
        var store = new SqliteOpenAiSessionUsageStore(
            _dbContextFactory,
            timeProvider,
            NullLogger<SqliteOpenAiSessionUsageStore>.Instance);

        await store.RecordCallAsync(sessionId, new OpenAiSessionCallUsage(1_000, 300, 100, 200.0, 0.0050m));
        var firstUsage = await store.GetSessionUsageAsync(sessionId);
        Assert.NotNull(firstUsage);

        // Concurrent call arrives before MarkFlushedAsync for firstUsage
        await store.RecordCallAsync(sessionId, new OpenAiSessionCallUsage(400, 0, 40, 100.0, 0.0020m));
        await store.MarkFlushedAsync(sessionId, firstUsage!);

        var flushedBaseline = await store.GetFlushedSessionUsageAsync(sessionId);
        Assert.NotNull(flushedBaseline);
        Assert.Equal(1, flushedBaseline!.Requests);
        Assert.Equal(1_000, flushedBaseline.InputTokens);
        Assert.Equal(0.0050, flushedBaseline.Cost!.Value, precision: 6);

        // Still has unflushed spend ($0.0020), so advancing 30h MUST NOT expire it
        timeProvider.Advance(TimeSpan.FromHours(30));
        var storeReloaded = new SqliteOpenAiSessionUsageStore(
            _dbContextFactory,
            timeProvider,
            NullLogger<SqliteOpenAiSessionUsageStore>.Instance);
        var accumulatedAfter30h = await storeReloaded.GetSessionUsageAsync(sessionId);
        Assert.NotNull(accumulatedAfter30h);
        Assert.Equal(0.0070, accumulatedAfter30h!.Cost!.Value, precision: 6);

        // Now flush the full accumulated totals, refresh LastSeenAt, and verify >24h expires & prunes from SQLite
        await storeReloaded.RecordCallAsync(sessionId, new OpenAiSessionCallUsage(100, 0, 10, 50.0, 0.0010m));
        var finalUsage = await storeReloaded.GetSessionUsageAsync(sessionId);
        await storeReloaded.MarkFlushedAsync(sessionId, finalUsage!);

        timeProvider.Advance(TimeSpan.FromHours(25));
        Assert.Null(await storeReloaded.GetSessionUsageAsync(sessionId));
        Assert.Null(await storeReloaded.GetFlushedSessionUsageAsync(sessionId));

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        Assert.False(await db.OpenAiSessionUsageCheckpoints.AnyAsync(c => c.SessionId == sessionId));
    }

    [Fact]
    public async Task RecordCallAsync_SyntheticSessionId_PersistsUnderForeignKeysOn_AndHandlesConcurrency()
    {
        var store = new SqliteOpenAiSessionUsageStore(
            _dbContextFactory,
            TimeProvider.System,
            NullLogger<SqliteOpenAiSessionUsageStore>.Instance);

        const string syntheticSessionId = "task-transient-synthetic-stage-implementation";
        const int workerCount = 8;
        const int callsPerWorker = 15;

        var tasks = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(async () =>
            {
                for (int i = 0; i < callsPerWorker; i++)
                {
                    await store.RecordCallAsync(syntheticSessionId, new OpenAiSessionCallUsage(100, 20, 10, 5.0, 0.001m));
                }
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        var usage = await store.GetSessionUsageAsync(syntheticSessionId);
        Assert.NotNull(usage);
        Assert.Equal(workerCount * callsPerWorker, usage!.Requests);
        Assert.Equal(workerCount * callsPerWorker * 100, usage.InputTokens);
        Assert.Equal(workerCount * callsPerWorker * 20, usage.CachedInputTokens);
        Assert.Equal(workerCount * callsPerWorker * 10, usage.OutputTokens);
        Assert.Equal(workerCount * callsPerWorker * 0.001, usage.Cost!.Value, precision: 6);
    }

    [Fact]
    public void DiBoundaries_DbFreeHostsUseInMemoryStore_AndCoreAndInfrastructureUsesSqliteStore()
    {
        var dbFreeServices = new ServiceCollection();
        dbFreeServices.AddLogging();
        dbFreeServices.AddSingleton(Mock.Of<IApiKeySecretStore>());
        dbFreeServices.AddNightCodeForgeInference(LlmProviderType.OpenAiCompatible);
        using (var dbFreeProvider = dbFreeServices.BuildServiceProvider())
        {
            var store = dbFreeProvider.GetRequiredService<IOpenAiSessionUsageStore>();
            Assert.IsType<OpenAiSessionUsageStore>(store);
        }

        var fullServices = new ServiceCollection();
        fullServices.AddLogging();
        fullServices.AddNightCodeForgeCoreAndInfrastructure($"Data Source={Path.Combine(_tempDir, "di-check.db")};");
        fullServices.AddNightCodeForgeInference(LlmProviderType.OpenAiCompatible);
        using (var fullProvider = fullServices.BuildServiceProvider())
        {
            var store = fullProvider.GetRequiredService<IOpenAiSessionUsageStore>();
            Assert.IsType<SqliteOpenAiSessionUsageStore>(store);
        }
    }

    [Fact]
    public async Task TryPruneExpiredFlushedRows_WithOverBatchLimitOldUnflushedCheckpoints_StillPrunesExpiredFlushedRows()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        using var store = new SqliteOpenAiSessionUsageStore(
            _dbContextFactory,
            timeProvider,
            NullLogger<SqliteOpenAiSessionUsageStore>.Instance);

        const int oldUnflushedCount = 70; // > PruneBatchLimit (64)
        for (int i = 0; i < oldUnflushedCount; i++)
        {
            await store.RecordCallAsync($"old-unflushed-{i}", new OpenAiSessionCallUsage(100, 10, 20, 50.0, 0.001m));
        }

        // Advance 1 minute so the 3 flushed sessions have strictly newer LastSeenAtUtc than the 70 unflushed rows
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        var flushedIds = new[] { "expired-flushed-1", "expired-flushed-2", "expired-flushed-3" };
        foreach (var id in flushedIds)
        {
            await store.RecordCallAsync(id, new OpenAiSessionCallUsage(200, 0, 30, 80.0, 0.002m));
            var usage = await store.GetSessionUsageAsync(id);
            Assert.NotNull(usage);
            await store.MarkFlushedAsync(id, usage!);
        }

        // Advance past the 24h DefaultSessionTtl
        timeProvider.Advance(TimeSpan.FromHours(30));

        // Trigger periodic background pruning (PruneCheckIntervalCalls = 64)
        // Note: 70 + 3 = 73 calls already occurred (which triggered prune once at call 64 before TTL elapsed),
        // so execute 64 more calls on an active session to guarantee a prune pass runs after TTL elapsed.
        for (int i = 0; i < 64; i++)
        {
            await store.RecordCallAsync("active-trigger-session", new OpenAiSessionCallUsage(10, 0, 5, 5.0, 0.0001m));
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        foreach (var id in flushedIds)
        {
            Assert.False(await db.OpenAiSessionUsageCheckpoints.AnyAsync(c => c.SessionId == id));
        }

        var remainingUnflushed = await db.OpenAiSessionUsageCheckpoints
            .CountAsync(c => c.SessionId.StartsWith("old-unflushed-"));
        Assert.Equal(oldUnflushedCount, remainingUnflushed);
    }
}
