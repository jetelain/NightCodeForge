using Hangfire;
using Hangfire.Storage.SQLite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Handoff;
using SQLite;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests;

[Collection("Hangfire")]
public sealed class SqlitePragmaAndHangfireTests
{
    [Fact]
    public async Task SqlitePragmaConnectionInterceptor_AppliesPragmasOnSyncAndAsyncConnections_AcrossUseSqliteSites()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf-pragma-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "app.db");
            var connStr = $"Data Source={dbPath};";

            // 1. ServiceCollectionExtensions.AddNightCodeForgeCoreAndInfrastructure
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddNightCodeForgeCoreAndInfrastructure(connStr);
            await using (var provider = services.BuildServiceProvider())
            {
                var factory = provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
                await using (var initDb = await factory.CreateDbContextAsync())
                {
                    await initDb.EnsureDatabaseCreatedAndWalAsync();
                }

                // Sync connection open
                using (var syncDb = factory.CreateDbContext())
                {
                    syncDb.Database.OpenConnection();
                    AssertConnectionPragmas((SqliteConnection)syncDb.Database.GetDbConnection());
                }

                // Async connection open
                await using (var asyncDb = await factory.CreateDbContextAsync())
                {
                    await asyncDb.Database.OpenConnectionAsync();
                    AssertConnectionPragmas((SqliteConnection)asyncDb.Database.GetDbConnection());
                }
            }

            // 2. AppDbContextFactory design-time configuration registers singleton interceptor & 30s timeout
            var designFactory = new AppDbContextFactory();
            using (var designDb = designFactory.CreateDbContext([]))
            {
                var coreExtension = designDb.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();
                Assert.NotNull(coreExtension);
                Assert.Contains(SqlitePragmaConnectionInterceptor.Instance, coreExtension!.Interceptors ?? []);
                Assert.Equal(AppDbContext.SqliteBusyTimeoutSeconds, designDb.Database.GetCommandTimeout());
            }

            // 3. HandoffDatabaseApplier.FinalizeImportedDatabaseAsync uses the singleton interceptor
            var applier = new HandoffDatabaseApplier(
                Mock.Of<IWorkspacePathResolver>(),
                StaticActiveInstanceOwnershipStore.Instance,
                NullLogger<HandoffDatabaseApplier>.Instance);
            await applier.FinalizeImportedDatabaseAsync(
                connStr,
                new Dictionary<Guid, WorkspaceMachineBinding>(),
                keepPaused: false);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SqlitePragmaConnectionInterceptor_SingletonAcrossManyOptions_AvoidsManyServiceProvidersCreatedWarning()
    {
        var exception = await Record.ExceptionAsync(async () =>
        {
            for (int i = 0; i < 30; i++)
            {
                var options = new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite("Data Source=:memory:;")
                    .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance)
                    .ConfigureWarnings(w => w.Throw(CoreEventId.ManyServiceProvidersCreatedWarning))
                    .Options;

                await using var db = new AppDbContext(options);
                await db.Database.OpenConnectionAsync();
                AssertConnectionPragmas((SqliteConnection)db.Database.GetDbConnection());
            }
        });

        Assert.Null(exception);
    }

    [Fact]
    public void HangfireConfigurationExtensions_Configures30sBusyTimeout_FullMutex_Ticks_AndSupportsMemoryAndFile()
    {
        Assert.Equal(TimeSpan.FromSeconds(AppDbContext.SqliteBusyTimeoutSeconds), HangfireConfigurationExtensions.DefaultHangfireBusyTimeout);
        Assert.True(HangfireConfigurationExtensions.DefaultHangfireOpenFlags.HasFlag(SQLiteOpenFlags.ReadWrite));
        Assert.True(HangfireConfigurationExtensions.DefaultHangfireOpenFlags.HasFlag(SQLiteOpenFlags.Create));
        Assert.True(HangfireConfigurationExtensions.DefaultHangfireOpenFlags.HasFlag(SQLiteOpenFlags.FullMutex));

        // 1. :memory: support via CreateSqliteConnectionFactory & SQLiteStorage
        var memoryFactory = HangfireConfigurationExtensions.CreateSqliteConnectionFactory("Data Source=:memory:;");
        using (var storage = new SQLiteStorage(memoryFactory, HangfireConfigurationExtensions.CreateDefaultStorageOptions()))
        using (var hfCtx = storage.CreateAndOpenConnection())
        {
            Assert.Equal(TimeSpan.FromSeconds(30), hfCtx.Database.BusyTimeout);
            Assert.Equal(30_000L, hfCtx.Database.ExecuteScalar<long>("PRAGMA busy_timeout;"));
            Assert.True(hfCtx.Database.StoreDateTimeAsTicks);
        }

        // 2. File DB with Default Timeout=30 in connection string
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf-hf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var hfDbPath = Path.Combine(tempDir, "hangfire.db");
            var fileFactory = HangfireConfigurationExtensions.CreateSqliteConnectionFactory($"Data Source={hfDbPath};Default Timeout=30;");
            using (var storage = new SQLiteStorage(fileFactory, HangfireConfigurationExtensions.CreateDefaultStorageOptions()))
            using (var hfCtx = storage.CreateAndOpenConnection())
            {
                Assert.Equal(TimeSpan.FromSeconds(30), hfCtx.Database.BusyTimeout);
                Assert.Equal(30_000L, hfCtx.Database.ExecuteScalar<long>("PRAGMA busy_timeout;"));
                Assert.True(hfCtx.Database.StoreDateTimeAsTicks);
                Assert.True(File.Exists(hfDbPath));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        // 3. AddNightCodeForgeHangfire registers Hangfire & queue services without errors
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNightCodeForgeHangfire("Data Source=:memory:;");
        Assert.Contains(services, d => d.ServiceType == typeof(JobStorage));
        Assert.Contains(services, d => d.ServiceType == typeof(ITaskJobQueue) && d.ImplementationType == typeof(HangfireTaskJobQueue));
        Assert.Contains(services, d => d.ServiceType == typeof(IIdeationDraftPruningService) && d.ImplementationType == typeof(IdeationDraftPruningService));
        Assert.Contains(services, d => d.ServiceType == typeof(IHangfireInferenceActivityProbe) && d.ImplementationType == typeof(HangfireInferenceActivityProbe));
    }

    [Theory]
    [InlineData("Data Source=;")]
    [InlineData("Data Source=   ;Default Timeout=30;")]
    public void CreateSqliteConnectionFactory_WithEmptyDataSource_ThrowsArgumentException(string connectionString)
    {
        Assert.Throws<ArgumentException>(() => HangfireConfigurationExtensions.CreateSqliteConnectionFactory(connectionString));
    }

    private static void AssertConnectionPragmas(SqliteConnection connection)
    {
        using var syncCmd = connection.CreateCommand();
        syncCmd.CommandText = "PRAGMA synchronous;";
        Assert.Equal(1L, Convert.ToInt64(syncCmd.ExecuteScalar())); // NORMAL = 1

        using var busyCmd = connection.CreateCommand();
        busyCmd.CommandText = "PRAGMA busy_timeout;";
        Assert.Equal(30_000L, Convert.ToInt64(busyCmd.ExecuteScalar()));

        using var fkCmd = connection.CreateCommand();
        fkCmd.CommandText = "PRAGMA foreign_keys;";
        Assert.Equal(1L, Convert.ToInt64(fkCmd.ExecuteScalar())); // ON = 1
    }
}
