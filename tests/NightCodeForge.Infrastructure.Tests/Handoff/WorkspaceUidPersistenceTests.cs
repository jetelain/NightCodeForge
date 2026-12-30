using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Showcase;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public class WorkspaceUidPersistenceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _connectionString;

    public WorkspaceUidPersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_uid_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "nightcodeforge.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Pooling = false
        }.ConnectionString;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private DbContextOptions<AppDbContext> CreateOptions() =>
        new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connectionString)
            .Options;

    [Fact]
    public async Task MigratingPreUidDatabase_BackfillsUniqueDeterministicUids_AndEnforcesUniqueIndex()
    {
        // 1. Migrate up to DropAgentProfileMaxOutputTokens (immediately before AddWorkspaceUid)
        await using (var preCtx = new AppDbContext(CreateOptions()))
        {
            var migrator = preCtx.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            await migrator.MigrateAsync(AppDbContext.DropAgentProfileMaxOutputTokensMigrationId);
        }

        // Insert two pre-migration workspaces without Uid
        await using (var conn = new SqliteConnection(_connectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO Workspaces (Name, RepositoryPath, DefaultBaseBranch, ExecutionMode, UseWslForContainers, GlobalSkillsInjectionMode, GitHubSettings, CreatedAt)
VALUES
 ('Alpha', 'C:\repos\alpha', 'main', 1, 1, 0, '{}', '2026-10-01T00:00:00Z'),
 ('Beta',  'C:\repos\beta',  'main', 1, 1, 0, '{}', '2026-10-02T00:00:00Z');";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        // 2. Upgrade to latest via EnsureDatabaseCreatedAndWalAsync
        await using (var ctx = new AppDbContext(CreateOptions()))
        {
            await ctx.EnsureDatabaseCreatedAndWalAsync();

            var pending = await ctx.Database.GetPendingMigrationsAsync();
            Assert.Empty(pending);

            var workspaces = await ctx.Workspaces.OrderBy(w => w.Id).ToListAsync();
            Assert.Equal(2, workspaces.Count);
            Assert.All(workspaces, w => Assert.NotEqual(Guid.Empty, w.Uid));
            Assert.NotEqual(workspaces[0].Uid, workspaces[1].Uid);

            // Unique index IX_Workspaces_Uid rejects duplicate Uid
            ctx.Workspaces.Add(new Workspace
            {
                Uid = workspaces[0].Uid,
                Name = "Duplicate",
                RepositoryPath = @"C:\repos\dup",
                DefaultBaseBranch = "main"
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task EfCoreWorkspaceRepository_GeneratesUidOnCreate_AndPreservesUidImmutablyOnUpdate()
    {
        await using (var ctx = new AppDbContext(CreateOptions()))
        {
            await ctx.EnsureDatabaseCreatedAndWalAsync();
        }

        var repo = new EfCoreWorkspaceRepository(new AppDbContextFactory(CreateOptions()));
        var created = await repo.CreateAsync(new Workspace
        {
            Name = "Alpha",
            RepositoryPath = @"C:\repos\alpha",
            DefaultBaseBranch = "main"
        });

        Assert.NotEqual(Guid.Empty, created.Uid);
        var originalUid = created.Uid;

        // Attempt to overwrite Uid with Guid.Empty or a different Guid
        created.Uid = Guid.Empty;
        created.Name = "Alpha Renamed";
        await repo.UpdateAsync(created);
        Assert.Equal(originalUid, created.Uid);

        created.Uid = Guid.NewGuid();
        created.Name = "Alpha Renamed 2";
        await repo.UpdateAsync(created);
        Assert.Equal(originalUid, created.Uid);

        var loaded = await repo.GetByUidAsync(originalUid);
        Assert.NotNull(loaded);
        Assert.Equal("Alpha Renamed 2", loaded!.Name);
        Assert.Equal(originalUid, loaded.Uid);
    }

    [Fact]
    public async Task MachineBindingSyncingWorkspaceRepository_AutoSyncsBindings_WhileShowcaseRemainsIsolated()
    {
        await using (var ctx = new AppDbContext(CreateOptions()))
        {
            await ctx.EnsureDatabaseCreatedAndWalAsync();
        }

        var bindingsStore = new FileMachineBindingsStore(_tempDir);
        var contextFactory = new AppDbContextFactory(CreateOptions());
        var innerRepo = new EfCoreWorkspaceRepository(contextFactory);
        var sandboxCustomizationRepo = new EfCoreSandboxCustomizationRepository(contextFactory);
        var syncingRepo = new MachineBindingSyncingWorkspaceRepository(innerRepo, sandboxCustomizationRepo, bindingsStore, TimeProvider.System);

        var ws = await syncingRepo.CreateAsync(new Workspace
        {
            Name = "BoundRepo",
            RepositoryPath = Path.Combine(_tempDir, "repo-a"),
            DefaultBaseBranch = "main",
            WslDistribution = "Ubuntu-24.04"
        });

        var binding = bindingsStore.GetWorkspaceBinding(ws.Uid);
        Assert.NotNull(binding);
        Assert.Equal(Path.Combine(_tempDir, "repo-a"), binding!.RepositoryPath);
        Assert.Equal("Ubuntu-24.04", binding.WslDistribution);

        ws.RepositoryPath = Path.Combine(_tempDir, "repo-b");
        ws.WslDistribution = "Debian";
        await syncingRepo.UpdateAsync(ws);

        var updatedBinding = bindingsStore.GetWorkspaceBinding(ws.Uid);
        Assert.NotNull(updatedBinding);
        Assert.Equal(Path.Combine(_tempDir, "repo-b"), updatedBinding!.RepositoryPath);
        Assert.Equal("Debian", updatedBinding.WslDistribution);

        // Showcase store never reads or mutates live config/machine-bindings.json
        var showcaseStore = new ShowcaseMachineBindingsStore();
        showcaseStore.UpsertWorkspaceBinding(Guid.NewGuid(), new WorkspaceMachineBinding { RepositoryPath = @"C:\showcase" });
        showcaseStore.SetRoutingTargetOverride(MachineRoutingTargetOverride.ForceRemote);
        Assert.Equal(MachineRoutingTargetOverride.None, showcaseStore.CurrentOverride);
        Assert.Null(bindingsStore.GetWorkspaceBinding(Guid.Empty));
        Assert.Single(bindingsStore.Load().Workspaces);
    }
}
