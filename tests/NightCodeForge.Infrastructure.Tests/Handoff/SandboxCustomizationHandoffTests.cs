using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Handoff;

namespace NightCodeForge.Infrastructure.Tests.Handoff;

public sealed class SandboxCustomizationHandoffTests : IDisposable
{
    private readonly string _tempDir;

    private sealed class TestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class StubSandboxSecretStore : ISandboxSecretStore
    {
        public HashSet<string> GlobalKeys { get; } = new(StringComparer.Ordinal);
        public HashSet<(Guid, string)> WorkspaceKeys { get; } = new();

#pragma warning disable CS0067
        public event EventHandler<SandboxSecretChangedEventArgs>? SecretChanged;
#pragma warning restore CS0067

        public bool IsKeyringAvailable() => true;
        public string? GetGlobalSecret(string name) => GlobalKeys.Contains(name) ? "present" : null;
        public bool HasGlobalSecret(string name) => GlobalKeys.Contains(name);
        public void SetGlobalSecret(string name, string secretValue) => GlobalKeys.Add(name);
        public void DeleteGlobalSecret(string name) => GlobalKeys.Remove(name);
        public string? GetWorkspaceSecret(Guid workspaceUid, string name) => WorkspaceKeys.Contains((workspaceUid, name)) ? "present" : null;
        public bool HasWorkspaceSecret(Guid workspaceUid, string name) => WorkspaceKeys.Contains((workspaceUid, name));
        public void SetWorkspaceSecret(Guid workspaceUid, string name, string secretValue) => WorkspaceKeys.Add((workspaceUid, name));
        public void DeleteWorkspaceSecret(Guid workspaceUid, string name) => WorkspaceKeys.Remove((workspaceUid, name));
        public IReadOnlyCollection<string> GetKnownActiveSecrets() => Array.Empty<string>();
    }

    public SandboxCustomizationHandoffTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"NCF_SandboxHandoffTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void FileMachineBindingsStore_RoundTripsNormalizesAndClonesSandboxReferencePaths()
    {
        var store = new FileMachineBindingsStore(_tempDir);
        var refUid1 = Guid.NewGuid();
        var refUid2 = Guid.NewGuid();

        store.UpsertSandboxReferencePath(refUid1, "  /opt/shared/lib  ");
        Assert.Equal("/opt/shared/lib", store.GetSandboxReferencePath(refUid1));

        // Save document containing empty Guid and whitespace value -> normalized out
        var loaded = store.Load();
        loaded.SandboxReferencePaths[Guid.Empty] = "/ignored";
        loaded.SandboxReferencePaths[refUid2] = "   ";
        store.Save(loaded);

        var reloaded = new FileMachineBindingsStore(_tempDir).Load();
        Assert.Single(reloaded.SandboxReferencePaths);
        Assert.Equal("/opt/shared/lib", reloaded.SandboxReferencePaths[refUid1]);

        // Mutating returned clone must not corrupt cached document
        reloaded.SandboxReferencePaths[refUid1] = "/mutated";
        Assert.Equal("/opt/shared/lib", store.GetSandboxReferencePath(refUid1));

        store.RemoveSandboxReferencePath(refUid1);
        Assert.Null(store.GetSandboxReferencePath(refUid1));
    }

    [Fact]
    public async Task ReadinessService_ReportsMissingSecretsAndUnboundHostRefs_AgainstLiveDbAndSnapshot_WithZeroSecretsInSqlite()
    {
        var dbPath = Path.Combine(_tempDir, "live.db");
        var snapshotPath = Path.Combine(_tempDir, "snapshot.db");
        var existingDir = Path.Combine(_tempDir, "existing-ref");
        Directory.CreateDirectory(existingDir);

        var connectionString = $"Data Source={dbPath};";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance)
            .Options;

        var factory = new TestDbContextFactory(options);
        var ws = new Workspace
        {
            Uid = Guid.NewGuid(),
            Name = "HandoffWs",
            RepositoryPath = "/repos/handoff",
            DefaultBaseBranch = "main"
        };

        var globalSecretUid = Guid.NewGuid();
        var wsSecretUid = Guid.NewGuid();
        var boundHostRefUid = Guid.NewGuid();
        var missingHostRefUid = Guid.NewGuid();

        await using (var ctx = factory.CreateDbContext())
        {
            await ctx.Database.MigrateAsync();
            ctx.Workspaces.Add(ws);
            await ctx.SaveChangesAsync();

            ctx.SandboxEnvVarDefinitions.AddRange(
                new SandboxEnvVarDefinition
                {
                    Uid = globalSecretUid,
                    Name = "GLOBAL_KEY",
                    IsSecret = true,
                    PlainValue = null
                },
                new SandboxEnvVarDefinition
                {
                    Uid = wsSecretUid,
                    WorkspaceId = ws.Id,
                    Name = "WS_KEY",
                    IsSecret = true,
                    PlainValue = null
                },
                new SandboxEnvVarDefinition
                {
                    Name = "PLAIN_FLAG",
                    IsSecret = false,
                    PlainValue = "enabled"
                });

            ctx.SandboxReferenceMounts.AddRange(
                new SandboxReferenceMount
                {
                    Uid = boundHostRefUid,
                    Alias = "bound-ref",
                    SourceKind = SandboxReferenceSourceKind.HostDirectory,
                    HostDirectoryPath = "/old-machine/missing-path"
                },
                new SandboxReferenceMount
                {
                    Uid = missingHostRefUid,
                    WorkspaceId = ws.Id,
                    Alias = "missing-ref",
                    SourceKind = SandboxReferenceSourceKind.HostDirectory,
                    HostDirectoryPath = "/old-machine/does-not-exist"
                });

            await ctx.SaveChangesAsync();
        }

        // Snapshot DB using VACUUM INTO and verify zero plaintext secrets exist in SQLite rows
        var snapshotService = new SqliteSnapshotService(NullLogger<SqliteSnapshotService>.Instance);
        await snapshotService.CreateSnapshotAsync(connectionString, snapshotPath);

        await using (var snapConn = new SqliteConnection($"Data Source={snapshotPath};Mode=ReadOnly"))
        {
            await snapConn.OpenAsync();
            await using var cmd = snapConn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM SandboxEnvVarDefinitions WHERE IsSecret = 1 AND PlainValue IS NOT NULL;";
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        var bindingsStore = new FileMachineBindingsStore(_tempDir);
        bindingsStore.UpsertSandboxReferencePath(boundHostRefUid, existingDir);

        var secretStore = new StubSandboxSecretStore();
        secretStore.GlobalKeys.Add("GLOBAL_KEY"); // Present -> should NOT be reported missing

        var service = new SandboxCustomizationHandoffReadinessService(
            factory,
            secretStore,
            bindingsStore,
            NullLogger<SandboxCustomizationHandoffReadinessService>.Instance);

        var liveReport = await service.EvaluateCurrentDatabaseAsync();
        Assert.False(liveReport.IsReady);
        var missingSecret = Assert.Single(liveReport.MissingSecrets);
        Assert.Equal("WS_KEY", missingSecret.Name);
        Assert.Equal(wsSecretUid, missingSecret.DefinitionUid);
        Assert.Equal(SandboxSecretScope.Workspace, missingSecret.Scope);

        var unboundMount = Assert.Single(liveReport.UnboundHostReferenceMounts);
        Assert.Equal("missing-ref", unboundMount.Alias);
        Assert.Equal(missingHostRefUid, unboundMount.MountUid);

        var snapshotReport = await service.EvaluateSnapshotAsync(snapshotPath);
        Assert.False(snapshotReport.IsReady);
        Assert.Single(snapshotReport.MissingSecrets, m => m.Name == "WS_KEY");
        Assert.Single(snapshotReport.UnboundHostReferenceMounts, m => m.Alias == "missing-ref");

        // Supply missing secret and bind missing host ref -> ready
        secretStore.WorkspaceKeys.Add((ws.Uid, "WS_KEY"));
        bindingsStore.UpsertSandboxReferencePath(missingHostRefUid, existingDir);

        var readyReport = await service.EvaluateSnapshotAsync(snapshotPath);
        Assert.True(readyReport.IsReady);
        Assert.Empty(readyReport.MissingSecrets);
        Assert.Empty(readyReport.UnboundHostReferenceMounts);
    }

    [Fact]
    public async Task MachineBindingSyncingWorkspaceRepository_DeleteAsync_PrunesOrphanedHostDirectoryReferencePaths()
    {
        var dbPath = Path.Combine(_tempDir, "prune.db");
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};")
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance)
            .Options;

        var factory = new TestDbContextFactory(options);
        await using (var ctx = factory.CreateDbContext())
        {
            await ctx.Database.MigrateAsync();
        }

        var bindingsStore = new FileMachineBindingsStore(_tempDir);
        var innerRepo = new EfCoreWorkspaceRepository(factory);
        var sandboxRepo = new EfCoreSandboxCustomizationRepository(factory);
        var syncingRepo = new MachineBindingSyncingWorkspaceRepository(innerRepo, sandboxRepo, bindingsStore, TimeProvider.System);

        var ws = await syncingRepo.CreateAsync(new Workspace
        {
            Uid = Guid.NewGuid(),
            Name = "PruneWs",
            RepositoryPath = "/repos/prune",
            DefaultBaseBranch = "main"
        });

        var globalHostRef = await sandboxRepo.AddReferenceMountAsync(new SandboxReferenceMount
        {
            Alias = "global-keep",
            SourceKind = SandboxReferenceSourceKind.HostDirectory,
            HostDirectoryPath = "/opt/keep"
        });
        var wsHostRef = await sandboxRepo.AddReferenceMountAsync(new SandboxReferenceMount
        {
            WorkspaceId = ws.Id,
            Alias = "ws-prune",
            SourceKind = SandboxReferenceSourceKind.HostDirectory,
            HostDirectoryPath = "/opt/prune"
        });

        bindingsStore.UpsertSandboxReferencePath(globalHostRef.Uid, "/local/keep");
        bindingsStore.UpsertSandboxReferencePath(wsHostRef.Uid, "/local/prune");

        await syncingRepo.DeleteAsync(ws.Id);

        Assert.Null(bindingsStore.GetWorkspaceBinding(ws.Uid));
        Assert.Null(bindingsStore.GetSandboxReferencePath(wsHostRef.Uid));
        Assert.Equal("/local/keep", bindingsStore.GetSandboxReferencePath(globalHostRef.Uid));
    }
}
