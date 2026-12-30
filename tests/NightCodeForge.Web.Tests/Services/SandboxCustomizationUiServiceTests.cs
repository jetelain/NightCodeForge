using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Services;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests.Services;

public sealed class SandboxCustomizationUiServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf_sc_ui_svc_{Guid.NewGuid():N}");

    public SandboxCustomizationUiServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GlobalSecretCrud_NeverExposesRawSecretValue_AndCleansKeyringOnRenameAndDelete()
    {
        const string secretValue = "super-secret-token-value-123";
        var (svc, _, _, secretStore, _, envProviderMock, _) = CreateHarness(keyringAvailable: true);

        var createResult = await svc.CreateGlobalEnvVarAsync(new CreateSandboxEnvVarRequest(
            Name: "MY_API_TOKEN",
            IsSecret: true,
            Value: secretValue,
            ExposurePolicy: SandboxEnvExposurePolicy.OptIn,
            AllowInReadOnlyIdeation: false,
            Description: "Internal token"));

        Assert.True(createResult.Succeeded);
        Assert.DoesNotContain(secretValue, createResult.Message ?? string.Empty);
        Assert.True(secretStore.HasGlobalSecret("MY_API_TOKEN"));
        envProviderMock.Verify(p => p.InvalidateAllEnvironmentsAsync(It.IsAny<CancellationToken>()), Times.Once);

        var snapshot = await svc.GetGlobalSnapshotAsync();
        var row = Assert.Single(snapshot.EnvVars);
        Assert.Equal("MY_API_TOKEN", row.Name);
        Assert.True(row.IsSecret);
        Assert.True(row.IsSecretSet);
        Assert.Null(row.PlainValue);

        // Rename secret moves keyring coordinate cleanly without exposing raw value
        var renameResult = await svc.UpdateGlobalEnvVarAsync(new UpdateSandboxEnvVarRequest(
            Id: row.Id,
            Name: "MY_RENAMED_TOKEN",
            PlainValue: null,
            ExposurePolicy: SandboxEnvExposurePolicy.OptIn,
            AllowInReadOnlyIdeation: true,
            Description: "Renamed token"));

        Assert.True(renameResult.Succeeded);
        Assert.DoesNotContain(secretValue, renameResult.Message ?? string.Empty);
        Assert.False(secretStore.HasGlobalSecret("MY_API_TOKEN"));
        Assert.True(secretStore.HasGlobalSecret("MY_RENAMED_TOKEN"));
        Assert.Equal(secretValue, secretStore.GetGlobalSecret("MY_RENAMED_TOKEN"));

        // Clear secret marks IsSecretSet false
        var clearResult = await svc.ClearGlobalSecretAsync(row.Id);
        Assert.True(clearResult.Succeeded);
        Assert.False(secretStore.HasGlobalSecret("MY_RENAMED_TOKEN"));

        var afterClear = await svc.GetGlobalSnapshotAsync();
        Assert.False(Assert.Single(afterClear.EnvVars).IsSecretSet);

        // Delete secret removes metadata and keyring entry cleanly
        secretStore.SetGlobalSecret("MY_RENAMED_TOKEN", secretValue);
        var deleteResult = await svc.DeleteGlobalEnvVarAsync(row.Id);
        Assert.True(deleteResult.Succeeded);
        Assert.False(secretStore.HasGlobalSecret("MY_RENAMED_TOKEN"));
        Assert.Empty((await svc.GetGlobalSnapshotAsync()).EnvVars);
    }

    [Fact]
    public async Task KeyringUnavailable_FailsFastWithActionableError_OnSecretMutations()
    {
        var (svc, repo, _, _, _, _, _) = CreateHarness(keyringAvailable: false);

        var createResult = await svc.CreateGlobalEnvVarAsync(new CreateSandboxEnvVarRequest(
            "TOKEN_X", IsSecret: true, Value: "abc", SandboxEnvExposurePolicy.OptIn, false, null));
        Assert.False(createResult.Succeeded);
        Assert.Contains("keyring", createResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // Seed existing secret metadata to verify delete/clear/rename refuse silently dropping keyring coordinates
        var seeded = await repo.AddEnvVarAsync(new SandboxEnvVarDefinition
        {
            Name = "IMPORTED_SECRET",
            NormalizedName = "IMPORTED_SECRET",
            IsSecret = true,
            PlainValue = null
        });

        Assert.False((await svc.ClearGlobalSecretAsync(seeded.Id)).Succeeded);
        Assert.False((await svc.DeleteGlobalEnvVarAsync(seeded.Id)).Succeeded);
        Assert.False((await svc.UpdateGlobalEnvVarAsync(new UpdateSandboxEnvVarRequest(
            seeded.Id, "IMPORTED_SECRET_NEW", null, SandboxEnvExposurePolicy.OptIn, false, null))).Succeeded);
    }

    [Fact]
    public async Task Validation_RejectsReservedEnvNames_InvalidAliases_AndSelfReferences()
    {
        var (svc, _, wsRepo, _, _, _, _) = CreateHarness(keyringAvailable: true);
        var ws = await wsRepo.CreateAsync(new Workspace
        {
            Uid = Guid.NewGuid(),
            Name = "SelfRepo",
            RepositoryPath = _tempDir,
            ExecutionMode = ExecutionMode.ContainerSandbox
        });

        var reserved = await svc.CreateWorkspaceEnvVarAsync(ws.Id, new CreateSandboxEnvVarRequest(
            "PATH", IsSecret: false, Value: "/tmp", SandboxEnvExposurePolicy.OptIn, true, null));
        Assert.False(reserved.Succeeded);
        Assert.Contains("reserved", reserved.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var badAlias = await svc.CreateWorkspaceReferenceMountAsync(ws.Id, new CreateSandboxRefMountRequest(
            "clone", SandboxReferenceSourceKind.HostDirectory, null, _tempDir, null));
        Assert.False(badAlias.Succeeded);
        Assert.Contains("reserved", badAlias.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var selfRef = await svc.CreateWorkspaceReferenceMountAsync(ws.Id, new CreateSandboxRefMountRequest(
            "self-ref", SandboxReferenceSourceKind.WorkspaceClone, ws.Uid, null, null));
        Assert.False(selfRef.Succeeded);
        Assert.Contains("own", selfRef.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HostDirectoryDelete_CleansOrphanedMachineBinding_AndOverrideInvalidatesCache()
    {
        var docsDir = Path.Combine(_tempDir, "shared-docs");
        Directory.CreateDirectory(docsDir);
        var (svc, _, _, _, bindings, envProviderMock, _) = CreateHarness(keyringAvailable: true);

        var addResult = await svc.CreateGlobalReferenceMountAsync(new CreateSandboxRefMountRequest(
            "shared-docs", SandboxReferenceSourceKind.HostDirectory, null, "/nonexistent/orig", "Shared docs"));
        Assert.True(addResult.Succeeded);

        var snap1 = await svc.GetGlobalSnapshotAsync();
        var mount = Assert.Single(snap1.ReferenceMounts);
        Assert.False(mount.TargetExists);

        var overrideResult = await svc.UpsertMachineBindingOverrideAsync(mount.Uid, docsDir, workspaceId: null);
        Assert.True(overrideResult.Succeeded);
        Assert.Equal(docsDir, bindings.GetSandboxReferencePath(mount.Uid));
        envProviderMock.Verify(p => p.InvalidateAllEnvironmentsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));

        var snap2 = await svc.GetGlobalSnapshotAsync();
        var updatedMount = Assert.Single(snap2.ReferenceMounts);
        Assert.True(updatedMount.TargetExists);
        Assert.Equal(docsDir, updatedMount.MachineBindingOverridePath);

        var delResult = await svc.DeleteGlobalReferenceMountAsync(mount.Id);
        Assert.True(delResult.Succeeded);
        Assert.Null(bindings.GetSandboxReferencePath(mount.Uid));
    }

    [Fact]
    public async Task WorkspaceSnapshot_EffectivePreviewFiltersSecretsForIdeation_AndNonSecretsAlwaysIncluded()
    {
        var (svc, _, wsRepo, _, _, _, _) = CreateHarness(keyringAvailable: true);
        var ws = await wsRepo.CreateAsync(new Workspace
        {
            Uid = Guid.NewGuid(),
            Name = "PreviewRepo",
            RepositoryPath = _tempDir,
            ExecutionMode = ExecutionMode.ContainerSandbox
        });

        Assert.True((await svc.CreateWorkspaceEnvVarAsync(ws.Id, new CreateSandboxEnvVarRequest(
            "NON_SECRET_URL", false, "https://example.local", SandboxEnvExposurePolicy.OptIn, false, null))).Succeeded);
        Assert.True((await svc.CreateWorkspaceEnvVarAsync(ws.Id, new CreateSandboxEnvVarRequest(
            "STD_ONLY_SECRET", true, "secret-std", SandboxEnvExposurePolicy.OptIn, false, null))).Succeeded);
        Assert.True((await svc.CreateWorkspaceEnvVarAsync(ws.Id, new CreateSandboxEnvVarRequest(
            "IDEATION_SECRET", true, "secret-idea", SandboxEnvExposurePolicy.OptIn, true, null))).Succeeded);

        var snapshot = await svc.GetWorkspaceSnapshotAsync(ws.Id);
        Assert.Equal(["IDEATION_SECRET", "NON_SECRET_URL", "STD_ONLY_SECRET"], snapshot.Preview.StandardEnvVars.Select(e => e.Name).ToArray());
        Assert.Equal(["IDEATION_SECRET", "NON_SECRET_URL"], snapshot.Preview.IdeationEnvVars.Select(e => e.Name).ToArray());
    }

    [Fact]
    public async Task RecreateWorkspaceSandboxAsync_CallsProviderForContainerSandbox_AndSkipsBareHost()
    {
        var (svc, _, wsRepo, _, _, envProviderMock, _) = CreateHarness(keyringAvailable: true);
        var containerWs = await wsRepo.CreateAsync(new Workspace { Uid = Guid.NewGuid(), Name = "ContainerWs", RepositoryPath = _tempDir, ExecutionMode = ExecutionMode.ContainerSandbox });
        var bareWs = await wsRepo.CreateAsync(new Workspace { Uid = Guid.NewGuid(), Name = "BareWs", RepositoryPath = _tempDir, ExecutionMode = ExecutionMode.BareHost });

        var bareResult = await svc.RecreateWorkspaceSandboxAsync(bareWs.Id);
        Assert.True(bareResult.Succeeded);
        envProviderMock.Verify(p => p.InvalidateWorkspaceEnvironmentsAsync(bareWs.Id, It.IsAny<CancellationToken>()), Times.Once);
        envProviderMock.Verify(p => p.RecreateEnvironmentContainerAsync(bareWs, It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);

        var containerResult = await svc.RecreateWorkspaceSandboxAsync(containerWs.Id);
        Assert.True(containerResult.Succeeded);
        envProviderMock.Verify(p => p.InvalidateWorkspaceEnvironmentsAsync(containerWs.Id, It.IsAny<CancellationToken>()), Times.Once);
        envProviderMock.Verify(p => p.RecreateEnvironmentContainerAsync(containerWs, SandboxSecurityTier.Standard, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void SuggestAlias_ProducesValidPosixSlug_AndAvoidsReservedNames()
    {
        var (svc, _, _, _, _, _, _) = CreateHarness(keyringAvailable: true);
        Assert.Equal("my-shared-api", svc.SuggestAlias("My Shared API!"));
        Assert.Equal("clone-ref", svc.SuggestAlias("clone"));
        Assert.Equal("ref-task-123", svc.SuggestAlias("task-123"));
    }

    [Fact]
    public async Task SecretCaseOnlyRename_DoesNotDeleteKeyringEntry_AndFailedDbUpdateDoesNotDeletePreexistingSecret()
    {
        const string secretValue = "case-sensitive-safe-value";
        var (svc, repo, wsRepo, secretStore, _, _, _) = CreateHarness(keyringAvailable: true);
        var ws = await wsRepo.CreateAsync(new Workspace { Uid = Guid.NewGuid(), Name = "RenameWs", RepositoryPath = _tempDir });

        Assert.True((await svc.CreateGlobalEnvVarAsync(new CreateSandboxEnvVarRequest(
            "MY_TOKEN", true, secretValue, SandboxEnvExposurePolicy.OptIn, false, null))).Succeeded);
        var globalRow = Assert.Single((await svc.GetGlobalSnapshotAsync()).EnvVars);

        // Case-only rename must NOT delete the old key (protects case-insensitive OS keyrings like Windows Credential Manager)
        Assert.True((await svc.UpdateGlobalEnvVarAsync(new UpdateSandboxEnvVarRequest(
            globalRow.Id, "my_token", null, SandboxEnvExposurePolicy.OptIn, false, null))).Succeeded);
        Assert.True(secretStore.HasGlobalSecret("MY_TOKEN"));
        Assert.True(secretStore.HasGlobalSecret("my_token"));

        // Workspace case-only rename also preserves old key
        Assert.True((await svc.CreateWorkspaceEnvVarAsync(ws.Id, new CreateSandboxEnvVarRequest(
            "WS_TOKEN", true, secretValue, SandboxEnvExposurePolicy.OptIn, false, null))).Succeeded);
        var wsRow = Assert.Single((await svc.GetWorkspaceSnapshotAsync(ws.Id)).LocalEnvVars);
        Assert.True((await svc.UpdateWorkspaceEnvVarAsync(ws.Id, new UpdateSandboxEnvVarRequest(
            wsRow.Id, "ws_token", null, SandboxEnvExposurePolicy.OptIn, false, null))).Succeeded);
        Assert.True(secretStore.HasWorkspaceSecret(ws.Uid, "WS_TOKEN"));
        Assert.True(secretStore.HasWorkspaceSecret(ws.Uid, "ws_token"));

        // Failed DB update when oldSecret was null/empty must NOT delete a pre-existing secret at the target key
        var throwingRepoMock = new Mock<ISandboxCustomizationRepository>();
        var orphanDef = new SandboxEnvVarDefinition { Id = 99, Name = "OLD_ORPHAN", NormalizedName = "OLD_ORPHAN", IsSecret = true, PlainValue = null };
        throwingRepoMock.Setup(r => r.GetEnvVarByIdAsync(99, It.IsAny<CancellationToken>())).ReturnsAsync(orphanDef);
        throwingRepoMock.Setup(r => r.GetGlobalEnvVarsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([orphanDef]);
        throwingRepoMock.Setup(r => r.UpdateEnvVarAsync(It.IsAny<SandboxEnvVarDefinition>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated DB write failure"));

        secretStore.SetGlobalSecret("TARGET_EXISTING", "preserve-me");
        var throwingSvc = new SandboxCustomizationUiService(
            throwingRepoMock.Object,
            wsRepo,
            secretStore,
            new FileMachineBindingsStore(_tempDir),
            new SandboxCustomizationResolver(repo, wsRepo, secretStore, Mock.Of<IWorkspacePathResolver>(), new FileMachineBindingsStore(_tempDir), NullLogger<SandboxCustomizationResolver>.Instance),
            Mock.Of<IExecutionEnvironmentProvider>(),
            Mock.Of<IWorkspacePathResolver>(),
            NullLogger<SandboxCustomizationUiService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            throwingSvc.UpdateGlobalEnvVarAsync(new UpdateSandboxEnvVarRequest(99, "TARGET_EXISTING", null, SandboxEnvExposurePolicy.OptIn, false, null)));
        Assert.Equal("preserve-me", secretStore.GetGlobalSecret("TARGET_EXISTING"));
    }

    [Fact]
    public async Task DeleteSecret_DeletesDbRowBeforeKeyring_AndReportsKeyringCleanupWarning()
    {
        var callOrder = new List<string>();
        var repoMock = new Mock<ISandboxCustomizationRepository>();
        var def = new SandboxEnvVarDefinition { Id = 7, Name = "DEL_SECRET", NormalizedName = "DEL_SECRET", IsSecret = true, PlainValue = null };
        repoMock.Setup(r => r.GetEnvVarByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(def);
        repoMock.Setup(r => r.DeleteEnvVarAsync(7, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("db-delete"))
            .Returns(Task.CompletedTask);

        var secretMock = new Mock<ISandboxSecretStore>();
        secretMock.Setup(s => s.IsKeyringAvailable()).Returns(true);
        secretMock.Setup(s => s.DeleteGlobalSecret("DEL_SECRET"))
            .Callback(() => callOrder.Add("keyring-delete"))
            .Throws(new SecretStoreException("keyring locked"));

        var svc = new SandboxCustomizationUiService(
            repoMock.Object,
            new InMemoryWorkspaceRepository(),
            secretMock.Object,
            new FileMachineBindingsStore(_tempDir),
            Mock.Of<ISandboxCustomizationResolver>(),
            Mock.Of<IExecutionEnvironmentProvider>(),
            Mock.Of<IWorkspacePathResolver>(),
            NullLogger<SandboxCustomizationUiService>.Instance);

        var result = await svc.DeleteGlobalEnvVarAsync(7);
        Assert.True(result.Succeeded);
        Assert.Equal(["db-delete", "keyring-delete"], callOrder);
        Assert.Contains("Warning", result.Message);
    }

    private (
        SandboxCustomizationUiService Service,
        InMemorySandboxCustomizationRepository Repo,
        InMemoryWorkspaceRepository WsRepo,
        FakeSandboxSecretStore SecretStore,
        FileMachineBindingsStore Bindings,
        Mock<IExecutionEnvironmentProvider> EnvProviderMock,
        Mock<IWorkspacePathResolver> PathResolverMock) CreateHarness(bool keyringAvailable)
    {
        var repo = new InMemorySandboxCustomizationRepository();
        var wsRepo = new InMemoryWorkspaceRepository();
        var secretStore = new FakeSandboxSecretStore(keyringAvailable);
        var bindings = new FileMachineBindingsStore(_tempDir);
        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(p => p.GetAgentWorkingClonePath(It.IsAny<int>(), It.IsAny<string?>()))
            .Returns((int id, string? _) => Path.Combine(_tempDir, $"ws-{id}", "clone"));
        pathResolverMock.Setup(p => p.ToHostPath(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string path, string? _) => path);

        var resolver = new SandboxCustomizationResolver(
            repo,
            wsRepo,
            secretStore,
            pathResolverMock.Object,
            bindings,
            NullLogger<SandboxCustomizationResolver>.Instance);

        var svc = new SandboxCustomizationUiService(
            repo,
            wsRepo,
            secretStore,
            bindings,
            resolver,
            envProviderMock.Object,
            pathResolverMock.Object,
            NullLogger<SandboxCustomizationUiService>.Instance);

        return (svc, repo, wsRepo, secretStore, bindings, envProviderMock, pathResolverMock);
    }

    private sealed class FakeSandboxSecretStore(bool available) : ISandboxSecretStore
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
        public bool IsKeyringAvailable() => available;
        public event EventHandler<SandboxSecretChangedEventArgs>? SecretChanged;

        public string? GetGlobalSecret(string name) => _store.TryGetValue($"g:{name}", out var v) ? v : null;
        public bool HasGlobalSecret(string name) => _store.ContainsKey($"g:{name}");
        public void SetGlobalSecret(string name, string secretValue)
        {
            if (!available) throw new SecretStoreException("Keyring unavailable");
            _store[$"g:{name}"] = secretValue;
            SecretChanged?.Invoke(this, new SandboxSecretChangedEventArgs(SandboxSecretScope.Global, null, name));
        }
        public void DeleteGlobalSecret(string name)
        {
            if (!available) throw new SecretStoreException("Keyring unavailable");
            _store.Remove($"g:{name}");
            SecretChanged?.Invoke(this, new SandboxSecretChangedEventArgs(SandboxSecretScope.Global, null, name));
        }

        public string? GetWorkspaceSecret(Guid workspaceUid, string name) => _store.TryGetValue($"w:{workspaceUid:N}:{name}", out var v) ? v : null;
        public bool HasWorkspaceSecret(Guid workspaceUid, string name) => _store.ContainsKey($"w:{workspaceUid:N}:{name}");
        public void SetWorkspaceSecret(Guid workspaceUid, string name, string secretValue)
        {
            if (!available) throw new SecretStoreException("Keyring unavailable");
            _store[$"w:{workspaceUid:N}:{name}"] = secretValue;
            SecretChanged?.Invoke(this, new SandboxSecretChangedEventArgs(SandboxSecretScope.Workspace, workspaceUid, name));
        }
        public void DeleteWorkspaceSecret(Guid workspaceUid, string name)
        {
            if (!available) throw new SecretStoreException("Keyring unavailable");
            _store.Remove($"w:{workspaceUid:N}:{name}");
            SecretChanged?.Invoke(this, new SandboxSecretChangedEventArgs(SandboxSecretScope.Workspace, workspaceUid, name));
        }

        public IReadOnlyCollection<string> GetKnownActiveSecrets() => _store.Values.ToArray();
    }

    private sealed class InMemorySandboxCustomizationRepository : ISandboxCustomizationRepository
    {
        private int _nextId = 1;
        private readonly List<SandboxEnvVarDefinition> _envVars = [];
        private readonly List<WorkspaceSandboxEnvVarBinding> _envBindings = [];
        private readonly List<SandboxReferenceMount> _refMounts = [];
        private readonly List<WorkspaceSandboxReferenceBinding> _refBindings = [];

        public Task<IReadOnlyList<SandboxEnvVarDefinition>> GetGlobalEnvVarsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SandboxEnvVarDefinition>>(_envVars.Where(e => e.WorkspaceId == null).ToList());
        public Task<IReadOnlyList<SandboxEnvVarDefinition>> GetWorkspaceEnvVarsAsync(int workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SandboxEnvVarDefinition>>(_envVars.Where(e => e.WorkspaceId == workspaceId).ToList());
        public Task<SandboxEnvVarDefinition?> GetEnvVarByUidAsync(Guid uid, CancellationToken cancellationToken = default) =>
            Task.FromResult(_envVars.FirstOrDefault(e => e.Uid == uid));
        public Task<SandboxEnvVarDefinition?> GetEnvVarByIdAsync(int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_envVars.FirstOrDefault(e => e.Id == id));
        public Task<SandboxEnvVarDefinition> AddEnvVarAsync(SandboxEnvVarDefinition definition, CancellationToken cancellationToken = default)
        {
            definition.Id = _nextId++;
            _envVars.Add(definition);
            return Task.FromResult(definition);
        }
        public Task<SandboxEnvVarDefinition> UpdateEnvVarAsync(SandboxEnvVarDefinition definition, CancellationToken cancellationToken = default) =>
            Task.FromResult(definition);
        public Task DeleteEnvVarAsync(int id, CancellationToken cancellationToken = default)
        {
            _envVars.RemoveAll(e => e.Id == id);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<WorkspaceSandboxEnvVarBinding>> GetWorkspaceEnvVarBindingsAsync(int workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkspaceSandboxEnvVarBinding>>(_envBindings.Where(b => b.WorkspaceId == workspaceId).ToList());
        public Task<WorkspaceSandboxEnvVarBinding> UpsertWorkspaceEnvVarBindingAsync(int workspaceId, int envVarDefinitionId, bool isEnabled, CancellationToken cancellationToken = default)
        {
            var existing = _envBindings.FirstOrDefault(b => b.WorkspaceId == workspaceId && b.EnvVarDefinitionId == envVarDefinitionId);
            if (existing is not null)
            {
                existing.IsEnabled = isEnabled;
                return Task.FromResult(existing);
            }
            var created = new WorkspaceSandboxEnvVarBinding { Id = _nextId++, WorkspaceId = workspaceId, EnvVarDefinitionId = envVarDefinitionId, IsEnabled = isEnabled };
            _envBindings.Add(created);
            return Task.FromResult(created);
        }
        public Task DeleteWorkspaceEnvVarBindingAsync(int workspaceId, int envVarDefinitionId, CancellationToken cancellationToken = default)
        {
            _envBindings.RemoveAll(b => b.WorkspaceId == workspaceId && b.EnvVarDefinitionId == envVarDefinitionId);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<SandboxReferenceMount>> GetGlobalReferenceMountsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SandboxReferenceMount>>(_refMounts.Where(m => m.WorkspaceId == null).ToList());
        public Task<IReadOnlyList<SandboxReferenceMount>> GetWorkspaceReferenceMountsAsync(int workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SandboxReferenceMount>>(_refMounts.Where(m => m.WorkspaceId == workspaceId).ToList());
        public Task<SandboxReferenceMount?> GetReferenceMountByUidAsync(Guid uid, CancellationToken cancellationToken = default) =>
            Task.FromResult(_refMounts.FirstOrDefault(m => m.Uid == uid));
        public Task<SandboxReferenceMount?> GetReferenceMountByIdAsync(int id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_refMounts.FirstOrDefault(m => m.Id == id));
        public Task<SandboxReferenceMount> AddReferenceMountAsync(SandboxReferenceMount mount, CancellationToken cancellationToken = default)
        {
            mount.Id = _nextId++;
            _refMounts.Add(mount);
            return Task.FromResult(mount);
        }
        public Task<SandboxReferenceMount> UpdateReferenceMountAsync(SandboxReferenceMount mount, CancellationToken cancellationToken = default) =>
            Task.FromResult(mount);
        public Task DeleteReferenceMountAsync(int id, CancellationToken cancellationToken = default)
        {
            _refMounts.RemoveAll(m => m.Id == id);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<WorkspaceSandboxReferenceBinding>> GetWorkspaceReferenceBindingsAsync(int workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkspaceSandboxReferenceBinding>>(_refBindings.Where(b => b.WorkspaceId == workspaceId).ToList());
        public Task<WorkspaceSandboxReferenceBinding> UpsertWorkspaceReferenceBindingAsync(int workspaceId, int referenceMountId, string? aliasOverride, string? descriptionOverride, CancellationToken cancellationToken = default)
        {
            var existing = _refBindings.FirstOrDefault(b => b.WorkspaceId == workspaceId && b.ReferenceMountId == referenceMountId);
            if (existing is not null)
            {
                existing.AliasOverride = aliasOverride;
                existing.DescriptionOverride = descriptionOverride;
                return Task.FromResult(existing);
            }
            var created = new WorkspaceSandboxReferenceBinding { Id = _nextId++, WorkspaceId = workspaceId, ReferenceMountId = referenceMountId, AliasOverride = aliasOverride, DescriptionOverride = descriptionOverride };
            _refBindings.Add(created);
            return Task.FromResult(created);
        }
        public Task DeleteWorkspaceReferenceBindingAsync(int workspaceId, int referenceMountId, CancellationToken cancellationToken = default)
        {
            _refBindings.RemoveAll(b => b.WorkspaceId == workspaceId && b.ReferenceMountId == referenceMountId);
            return Task.CompletedTask;
        }
        public Task<int> DeleteReferenceMountsTargetingWorkspaceAsync(Guid targetWorkspaceUid, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_refMounts.RemoveAll(m => m.TargetWorkspaceUid == targetWorkspaceUid));
        }
    }
}
