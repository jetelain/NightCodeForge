using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Services;

namespace NightCodeForge.Infrastructure.Tests.Services;

public sealed class SandboxCustomizationResolverAndPersistenceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly EfCoreWorkspaceRepository _workspaceRepository;
    private readonly EfCoreSandboxCustomizationRepository _customizationRepository;

    private sealed class TestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class InMemorySandboxSecretStore : ISandboxSecretStore
    {
        private readonly Dictionary<string, string> _global = new(StringComparer.Ordinal);
        private readonly Dictionary<(Guid, string), string> _workspace = new();

        public event EventHandler<SandboxSecretChangedEventArgs>? SecretChanged;

        public bool IsKeyringAvailable() => true;
        public string? GetGlobalSecret(string name) => _global.GetValueOrDefault(name);
        public bool HasGlobalSecret(string name) => _global.ContainsKey(name);
        public void SetGlobalSecret(string name, string secretValue)
        {
            _global[name] = secretValue;
            SecretChanged?.Invoke(this, new SandboxSecretChangedEventArgs(SandboxSecretScope.Global, null, name));
        }
        public void DeleteGlobalSecret(string name) => _global.Remove(name);
        public string? GetWorkspaceSecret(Guid workspaceUid, string name) => _workspace.GetValueOrDefault((workspaceUid, name));
        public bool HasWorkspaceSecret(Guid workspaceUid, string name) => _workspace.ContainsKey((workspaceUid, name));
        public void SetWorkspaceSecret(Guid workspaceUid, string name, string secretValue)
        {
            _workspace[(workspaceUid, name)] = secretValue;
            SecretChanged?.Invoke(this, new SandboxSecretChangedEventArgs(SandboxSecretScope.Workspace, workspaceUid, name));
        }
        public void DeleteWorkspaceSecret(Guid workspaceUid, string name) => _workspace.Remove((workspaceUid, name));
        public IReadOnlyCollection<string> GetKnownActiveSecrets() => _global.Values.Concat(_workspace.Values).ToArray();
    }

    public SandboxCustomizationResolverAndPersistenceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(SqlitePragmaConnectionInterceptor.Instance)
            .Options;

        _contextFactory = new TestDbContextFactory(_options);
        using var ctx = _contextFactory.CreateDbContext();
        ctx.Database.Migrate();

        _workspaceRepository = new EfCoreWorkspaceRepository(_contextFactory);
        _customizationRepository = new EfCoreSandboxCustomizationRepository(_contextFactory);
    }

    public void Dispose()
    {
        _connection.Dispose();
    }

    private async Task<Workspace> CreateWorkspaceAsync(string name, string repoPath, string? wslDistro = null)
    {
        return await _workspaceRepository.CreateAsync(new Workspace
        {
            Uid = Guid.NewGuid(),
            Name = name,
            RepositoryPath = repoPath,
            DefaultBaseBranch = "main",
            WslDistribution = wslDistro
        });
    }

    private SandboxCustomizationResolver CreateResolver(
        ISandboxSecretStore secretStore,
        IMachineBindingsStore bindingsStore,
        IWorkspacePathResolver? pathResolver = null)
    {
        if (pathResolver == null)
        {
            var mockPath = new Mock<IWorkspacePathResolver>();
            mockPath.Setup(p => p.GetAgentWorkingClonePath(It.IsAny<int>(), It.IsAny<string?>()))
                .Returns((int id, string? _) => $"/home/dev/.nightcodeforge/wks/{id}/clone");
            mockPath.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>()))
                .Returns((string path, string? distro) => $@"\\wsl.localhost\{distro ?? "Ubuntu"}{path.Replace('/', '\\')}");
            pathResolver = mockPath.Object;
        }

        return new SandboxCustomizationResolver(
            _customizationRepository,
            _workspaceRepository,
            secretStore,
            pathResolver,
            bindingsStore,
            NullLogger<SandboxCustomizationResolver>.Instance);
    }

    [Fact]
    public async Task PartialUniqueIndexes_AllowSameNameAcrossGlobalAndWorkspace_ButBlockCaseInsensitiveDuplicatesWithinScope()
    {
        var ws = await CreateWorkspaceAsync("App", "/repos/app");

        // Same name in Global and Workspace is allowed
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            Name = "SHARED_VAR",
            IsSecret = false,
            PlainValue = "global"
        });
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            WorkspaceId = ws.Id,
            Name = "SHARED_VAR",
            IsSecret = false,
            PlainValue = "local"
        });

        // Case-insensitive duplicate in Global blocked at repository & SQLite partial index levels
        await Assert.ThrowsAsync<SandboxCustomizationValidationException>(() =>
            _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
            {
                Name = "shared_var",
                IsSecret = false,
                PlainValue = "dup"
            }));

        await using var ctx = await _contextFactory.CreateDbContextAsync();
        ctx.SandboxEnvVarDefinitions.Add(new SandboxEnvVarDefinition
        {
            Name = "shared_var",
            IsSecret = false,
            PlainValue = "raw-dup"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());
    }

    [Fact]
    public async Task DeleteWorkspace_CascadesPrivateRowsWithoutPromotingToGlobal_AndCleansUpDependentWorkspaceCloneMounts()
    {
        var wsOwner = await CreateWorkspaceAsync("Owner", "/repos/owner");
        var wsTarget = await CreateWorkspaceAsync("Target", "/repos/target");

        // Workspace-scoped env var & ref mount owned by wsTarget
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            WorkspaceId = wsTarget.Id,
            Name = "WS_PRIVATE_FLAG",
            IsSecret = false,
            PlainValue = "1"
        });
        await _customizationRepository.AddReferenceMountAsync(new SandboxReferenceMount
        {
            WorkspaceId = wsTarget.Id,
            Alias = "target-host-lib",
            SourceKind = SandboxReferenceSourceKind.HostDirectory,
            HostDirectoryPath = "/opt/lib"
        });

        // Dependent WorkspaceClone ref mount owned by wsOwner pointing at wsTarget
        var depMount = await _customizationRepository.AddReferenceMountAsync(new SandboxReferenceMount
        {
            WorkspaceId = wsOwner.Id,
            Alias = "target-clone",
            SourceKind = SandboxReferenceSourceKind.WorkspaceClone,
            TargetWorkspaceUid = wsTarget.Uid
        });

        // Delete wsTarget
        await _workspaceRepository.DeleteAsync(wsTarget.Id);

        // Private rows MUST be deleted (NEVER promoted to Global!)
        Assert.Empty(await _customizationRepository.GetGlobalEnvVarsAsync());
        Assert.Empty(await _customizationRepository.GetGlobalReferenceMountsAsync());

        // Dependent WorkspaceClone ref mount MUST be cleaned up
        Assert.Null(await _customizationRepository.GetReferenceMountByUidAsync(depMount.Uid));
    }

    [Fact]
    public async Task Resolver_AppliesPrecedence_OptInOptOut_SecurityTierMatrix_MissingSecretDiagnostics_AndFingerprint()
    {
        var ws = await CreateWorkspaceAsync("Main", "/repos/main-host-repo", "Ubuntu");
        var sibling = await CreateWorkspaceAsync("PmadLocalApi", "/repos/pmad-host-repo", "Debian");

        var secretStore = new InMemorySandboxSecretStore();
        secretStore.SetGlobalSecret("ALL_SECRET", "global-all-secret-val");
        secretStore.SetGlobalSecret("OPTIN_SECRET_IDEATION", "optin-ideation-secret-val");
        secretStore.SetWorkspaceSecret(ws.Uid, "WS_SECRET_ONLY_STD", "ws-std-only-secret-val");
        // Deliberately do NOT set MISSING_SECRET in keyring

        var bindingsMock = new Mock<IMachineBindingsStore>();
        bindingsMock.Setup(b => b.GetSandboxReferencePath(It.IsAny<Guid>())).Returns((string?)null);

        // Global AllWorkspaces non-secret overridden by Workspace
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            Name = "LICENSE_TIER",
            IsSecret = false,
            PlainValue = "global-tier",
            ExposurePolicy = SandboxEnvExposurePolicy.AllWorkspaces
        });
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            WorkspaceId = ws.Id,
            Name = "LICENSE_TIER",
            IsSecret = false,
            PlainValue = "workspace-tier"
        });

        // Global AllWorkspaces non-secret explicitly opted out
        var optOutGlobal = await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            Name = "OPT_OUT_ME",
            IsSecret = false,
            PlainValue = "should-not-appear",
            ExposurePolicy = SandboxEnvExposurePolicy.AllWorkspaces
        });
        await _customizationRepository.UpsertWorkspaceEnvVarBindingAsync(ws.Id, optOutGlobal.Id, isEnabled: false);

        // Global OptIn secret (unbound -> excluded)
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            Name = "UNBOUND_SECRET",
            IsSecret = true,
            PlainValue = null,
            ExposurePolicy = SandboxEnvExposurePolicy.OptIn
        });

        // Global OptIn secret (explicitly bound + allowed in Ideation)
        var optInIdeationSecret = await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            Name = "OPTIN_SECRET_IDEATION",
            IsSecret = true,
            PlainValue = null,
            ExposurePolicy = SandboxEnvExposurePolicy.OptIn,
            AllowInReadOnlyIdeation = true
        });
        await _customizationRepository.UpsertWorkspaceEnvVarBindingAsync(ws.Id, optInIdeationSecret.Id, isEnabled: true);

        // Global AllWorkspaces secret disallowed in Ideation
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            Name = "ALL_SECRET",
            IsSecret = true,
            PlainValue = null,
            ExposurePolicy = SandboxEnvExposurePolicy.AllWorkspaces,
            AllowInReadOnlyIdeation = false
        });

        // Workspace secret disallowed in Ideation
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            WorkspaceId = ws.Id,
            Name = "WS_SECRET_ONLY_STD",
            IsSecret = true,
            PlainValue = null,
            AllowInReadOnlyIdeation = false
        });

        // Missing keyring secret
        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            WorkspaceId = ws.Id,
            Name = "MISSING_SECRET",
            IsSecret = true,
            PlainValue = null,
            AllowInReadOnlyIdeation = true
        });

        // Reference mounts: WorkspaceClone (must resolve to clone/, NOT RepositoryPath or task-*) + HostDirectory with override
        await _customizationRepository.AddReferenceMountAsync(new SandboxReferenceMount
        {
            WorkspaceId = ws.Id,
            Alias = "pmad-api",
            SourceKind = SandboxReferenceSourceKind.WorkspaceClone,
            TargetWorkspaceUid = sibling.Uid
        });
        var hostMount = await _customizationRepository.AddReferenceMountAsync(new SandboxReferenceMount
        {
            WorkspaceId = ws.Id,
            Alias = "ext-docs",
            SourceKind = SandboxReferenceSourceKind.HostDirectory,
            HostDirectoryPath = "/original/path/docs"
        });
        bindingsMock.Setup(b => b.GetSandboxReferencePath(hostMount.Uid)).Returns("/override/machine/docs");

        var resolver = CreateResolver(secretStore, bindingsMock.Object);

        // 1. Standard tier
        var stdScope = SandboxScopeDescriptor.ForWorkspace(ws, SandboxSecurityTier.Standard, taskId: 42);
        var std = await resolver.ResolveAsync(stdScope);
        Assert.False(std.IsDisabledForScope);
        Assert.Equal("workspace-tier", std.EnvironmentVariables.Single(e => e.Name == "LICENSE_TIER").Value);
        Assert.DoesNotContain(std.EnvironmentVariables, e => e.Name == "OPT_OUT_ME");
        Assert.DoesNotContain(std.EnvironmentVariables, e => e.Name == "UNBOUND_SECRET");
        Assert.Contains(std.EnvironmentVariables, e => e.Name == "ALL_SECRET" && e.Value == "global-all-secret-val");
        Assert.Contains(std.EnvironmentVariables, e => e.Name == "OPTIN_SECRET_IDEATION" && e.Value == "optin-ideation-secret-val");
        Assert.Contains(std.EnvironmentVariables, e => e.Name == "WS_SECRET_ONLY_STD" && e.Value == "ws-std-only-secret-val");
        Assert.DoesNotContain(std.EnvironmentVariables, e => e.Name == "MISSING_SECRET");
        Assert.Single(std.MissingSecrets, m => m.Name == "MISSING_SECRET" && m.Scope == SandboxSecretScope.Workspace);

        // Reference mounts verification
        Assert.Equal(2, std.ReferenceMounts.Count);
        var pmadMount = std.ReferenceMounts.Single(m => m.Alias == "pmad-api");
        Assert.Equal("/workspace/refs/pmad-api", pmadMount.VirtualMountPath);
        Assert.Equal($"/home/dev/.nightcodeforge/wks/{sibling.Id}/clone", pmadMount.WslTargetDirectoryPath);
        Assert.DoesNotContain("pmad-host-repo", pmadMount.HostDirectoryPath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("task-", pmadMount.WslTargetDirectoryPath, StringComparison.OrdinalIgnoreCase);

        var docsMount = std.ReferenceMounts.Single(m => m.Alias == "ext-docs");
        Assert.Equal("/override/machine/docs", docsMount.HostDirectoryPath);
        Assert.True(docsMount.UsedMachineBindingOverride);

        // Fingerprint determinism and change sensitivity
        Assert.Equal(64, std.EnvironmentFingerprintSha256.Length);
        var stdRepeat = await resolver.ResolveAsync(stdScope);
        Assert.Equal(std.EnvironmentFingerprintSha256, stdRepeat.EnvironmentFingerprintSha256);

        secretStore.SetGlobalSecret("ALL_SECRET", "rotated-secret-value");
        var stdRotated = await resolver.ResolveAsync(stdScope);
        Assert.NotEqual(std.EnvironmentFingerprintSha256, stdRotated.EnvironmentFingerprintSha256);

        // 2. RestrictedReadOnly (Ideation -ro): only AllowInReadOnlyIdeation == true secrets
        var roScope = SandboxScopeDescriptor.ForWorkspace(ws, SandboxSecurityTier.RestrictedReadOnly, taskId: null);
        var ro = await resolver.ResolveAsync(roScope);
        Assert.False(ro.IsDisabledForScope);
        Assert.Contains(ro.EnvironmentVariables, e => e.Name == "LICENSE_TIER");
        Assert.Contains(ro.EnvironmentVariables, e => e.Name == "OPTIN_SECRET_IDEATION");
        Assert.DoesNotContain(ro.EnvironmentVariables, e => e.Name == "ALL_SECRET");
        Assert.DoesNotContain(ro.EnvironmentVariables, e => e.Name == "WS_SECRET_ONLY_STD");
        Assert.Equal(2, ro.ReferenceMounts.Count);

        // 3. Stage 0 Triage (-triage-ro): hard empty disabled set
        var triageScope = SandboxScopeDescriptor.ForWorkspace(
            ws,
            SandboxSecurityTier.RestrictedReadOnly,
            taskId: null,
            mountTable: null,
            scopeCacheKey: SandboxScopeDescriptor.BuildTriageCacheKey(ws.Id));
        var triage = await resolver.ResolveAsync(triageScope);
        Assert.True(triage.IsDisabledForScope);
        Assert.Empty(triage.EnvironmentVariables);
        Assert.Empty(triage.ReferenceMounts);
        Assert.Empty(triage.MissingSecrets);
        Assert.Equal(string.Empty, triage.EnvironmentFingerprintSha256);

        // 4. SystemNightwatch: hard empty disabled set
        var nightwatchScope = SandboxScopeDescriptor.ForNightwatch(
            hostNcfLogsPath: "/logs",
            wslNcfLogsPath: "/logs",
            hostSkillsPath: "/skills",
            wslSkillsPath: "/skills");
        var nightwatch = await resolver.ResolveAsync(nightwatchScope);
        Assert.True(nightwatch.IsDisabledForScope);
        Assert.Empty(nightwatch.EnvironmentVariables);
        Assert.Empty(nightwatch.ReferenceMounts);
        Assert.Empty(nightwatch.MissingSecrets);
        Assert.Equal(string.Empty, nightwatch.EnvironmentFingerprintSha256);
    }

    [Fact]
    public async Task Resolver_FailsFastOnDanglingTargetWorkspaceUid()
    {
        var ws = await CreateWorkspaceAsync("Owner", "/repos/owner");
        var ghostUid = Guid.NewGuid();

        // Bypass repository target-existence check by inserting directly into DB
        await using (var ctx = await _contextFactory.CreateDbContextAsync())
        {
            ctx.SandboxReferenceMounts.Add(new SandboxReferenceMount
            {
                WorkspaceId = ws.Id,
                Alias = "ghost-ref",
                SourceKind = SandboxReferenceSourceKind.WorkspaceClone,
                TargetWorkspaceUid = ghostUid
            });
            await ctx.SaveChangesAsync();
        }

        var bindingsMock = new Mock<IMachineBindingsStore>();
        bindingsMock.Setup(b => b.GetSandboxReferencePath(It.IsAny<Guid>())).Returns((string?)null);
        var resolver = CreateResolver(new InMemorySandboxSecretStore(), bindingsMock.Object);

        await Assert.ThrowsAsync<SandboxCustomizationNotFoundException>(() =>
            resolver.ResolveAsync(SandboxScopeDescriptor.ForWorkspace(ws, SandboxSecurityTier.Standard)));
    }

    [Fact]
    public async Task AppDbContext_AndSqliteCheckConstraints_RejectSecretPlainValueAndInvalidSourceKind()
    {
        // SaveChanges fail-fast check
        await using (var ctx = await _contextFactory.CreateDbContextAsync())
        {
            ctx.SandboxEnvVarDefinitions.Add(new SandboxEnvVarDefinition
            {
                Name = "BAD_SECRET",
                IsSecret = true,
                PlainValue = "leaked"
            });
            await Assert.ThrowsAsync<SandboxCustomizationValidationException>(() => ctx.SaveChangesAsync());
        }

        // Raw SQL bypassing EF SaveChanges -> SQLite CHECK constraint catches both invariants
        await using var secretCmd = _connection.CreateCommand();
        secretCmd.CommandText = """
            INSERT INTO SandboxEnvVarDefinitions (Uid, Name, NormalizedName, PlainValue, IsSecret, ExposurePolicy, AllowInReadOnlyIdeation, CreatedAt, UpdatedAt)
            VALUES ('11111111-1111-1111-1111-111111111111', 'RAW_BAD', 'RAW_BAD', 'secret', 1, 0, 0, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
            """;
        await Assert.ThrowsAsync<SqliteException>(() => secretCmd.ExecuteNonQueryAsync());

        await using var refCmd = _connection.CreateCommand();
        refCmd.CommandText = """
            INSERT INTO SandboxReferenceMounts (Uid, Alias, NormalizedAlias, SourceKind, TargetWorkspaceUid, HostDirectoryPath, CreatedAt, UpdatedAt)
            VALUES ('22222222-2222-2222-2222-222222222222', 'bad-src', 'bad-src', 0, '33333333-3333-3333-3333-333333333333', '/forbidden', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
            """;
        await Assert.ThrowsAsync<SqliteException>(() => refCmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task UpdateGlobalReferenceMount_RejectsSelfReferenceAndAliasCollisionForBoundWorkspaces()
    {
        var wsA = await CreateWorkspaceAsync("WsA", "/repos/a");
        var wsB = await CreateWorkspaceAsync("WsB", "/repos/b");

        var globalMount = await _customizationRepository.AddReferenceMountAsync(new SandboxReferenceMount
        {
            Alias = "shared-ref",
            SourceKind = SandboxReferenceSourceKind.WorkspaceClone,
            TargetWorkspaceUid = wsB.Uid
        });
        await _customizationRepository.UpsertWorkspaceReferenceBindingAsync(wsA.Id, globalMount.Id, aliasOverride: null, descriptionOverride: null);

        await _customizationRepository.AddReferenceMountAsync(new SandboxReferenceMount
        {
            WorkspaceId = wsA.Id,
            Alias = "local-alias",
            SourceKind = SandboxReferenceSourceKind.HostDirectory,
            HostDirectoryPath = "/opt/local"
        });

        // 1. Retargeting global mount to wsA creates self-reference for bound wsA
        globalMount.TargetWorkspaceUid = wsA.Uid;
        await Assert.ThrowsAsync<SandboxCustomizationValidationException>(() =>
            _customizationRepository.UpdateReferenceMountAsync(globalMount));

        // 2. Renaming global mount to collide with wsA's local mount alias (when AliasOverride == null) fails
        globalMount.TargetWorkspaceUid = wsB.Uid;
        globalMount.Alias = "local-alias";
        await Assert.ThrowsAsync<SandboxCustomizationValidationException>(() =>
            _customizationRepository.UpdateReferenceMountAsync(globalMount));
    }

    [Fact]
    public async Task Resolver_StandardWorkspaceNamedTriage_StillReceivesCustomizations()
    {
        var ws = await CreateWorkspaceAsync("FooTriage", "/repos/foo-triage");
        ws.ContainerName = "ncf-foo-triage";
        await _workspaceRepository.UpdateAsync(ws);

        await _customizationRepository.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            WorkspaceId = ws.Id,
            Name = "SHOULD_INJECT",
            IsSecret = false,
            PlainValue = "yes"
        });

        var bindingsMock = new Mock<IMachineBindingsStore>();
        bindingsMock.Setup(b => b.GetSandboxReferencePath(It.IsAny<Guid>())).Returns((string?)null);
        var resolver = CreateResolver(new InMemorySandboxSecretStore(), bindingsMock.Object);

        var resolved = await resolver.ResolveAsync(SandboxScopeDescriptor.ForWorkspace(ws, SandboxSecurityTier.Standard));
        Assert.False(resolved.IsDisabledForScope);
        Assert.Contains(resolved.EnvironmentVariables, e => e.Name == "SHOULD_INJECT" && e.Value == "yes");
    }
}
