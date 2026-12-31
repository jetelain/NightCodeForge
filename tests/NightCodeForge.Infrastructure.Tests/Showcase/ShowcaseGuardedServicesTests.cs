using Hangfire.MemoryStorage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Showcase;
using Pmad.LocalApi.Security;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Showcase;

public class ShowcaseGuardedServicesTests : IDisposable
{
    private readonly string _tempDir;

    public ShowcaseGuardedServicesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-showcase-infra-{Guid.NewGuid():N}");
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
    public async Task ShowcaseOperationsControlService_AlwaysReportsNotPausedAndZeroDeferredTasks()
    {
        var svc = new ShowcaseOperationsControlService(NullLogger<ShowcaseOperationsControlService>.Instance);

        Assert.False(svc.IsPaused);
        Assert.Equal(OperationsReclaimStatus.Idle, svc.ReclaimStatus);
        Assert.Equal(0, await svc.GetDeferredTaskCountAsync());
        Assert.False(await svc.PauseOperationsAsync());
        Assert.False(await svc.ResumeOperationsAsync());
    }

    [Fact]
    public void ShowcaseWorkspacePathResolver_ResolvesBundledAttachmentsDirectlyWithoutWsl()
    {
        var attDir = Path.Combine(_tempDir, "attachments", "wks", "7");
        Directory.CreateDirectory(attDir);
        var mdPath = Path.Combine(attDir, "spec.md");
        File.WriteAllText(mdPath, "# Bundled attachment");

        var provider = new ShowcaseOverlayProvider(true, _tempDir, null, null);
        var resolver = new ShowcaseWorkspacePathResolver(provider);

        Assert.Equal(string.Empty, resolver.GetWslDistributionName());
        Assert.Equal(string.Empty, resolver.GetWslUserName());
        Assert.Equal(attDir, AttachmentHostPathResolver.ResolveHostAttachmentsDirectory(7, resolver));

        var candidates = AttachmentHostPathResolver.EnumerateReadableAttachmentPaths(
            new TaskAttachment
            {
                Id = 1,
                WorkspaceId = 7,
                Title = "spec",
                RelativePath = "spec.md",
                ContentKind = TaskAttachmentContentKind.PlainText,
                IsSymlink = false
            },
            attDir,
            resolver);

        Assert.Single(candidates);
        Assert.Equal(Path.GetFullPath(mdPath), candidates[0]);
    }

    [Theory]
    [InlineData(LlmProviderType.OllamaRouter)]
    [InlineData(LlmProviderType.Ollama)]
    [InlineData(LlmProviderType.OpenAiCompatible)]
    public async Task ShowcaseLlmGatewayService_SynthesizesConnectedStatusWhenOverlayOmitted(LlmProviderType providerType)
    {
        var provider = new ShowcaseOverlayProvider(true, _tempDir, null, null);
        var options = Options.Create(new LlmProviderOptions { ProviderType = providerType, DefaultModelId = "qwen3-coder:32b" });
        var svc = new ShowcaseLlmGatewayService(provider, options, TimeProvider.System, NullLogger<ShowcaseLlmGatewayService>.Instance);

        var report = await svc.GetGatewayStatusAsync();

        Assert.True(report.IsConnected);
        Assert.Equal(providerType, report.ProviderType);
        Assert.NotEmpty(report.FleetTargets);
        Assert.Equal(providerType, await svc.DetectProviderAsync());
        Assert.False(await svc.ReclaimVramAsync());
        Assert.Empty(await svc.GetResidentModelsAsync());
    }

    [Fact]
    public async Task ShowcaseLlmGatewayService_ServesOverlayTargetsAndResidentModels()
    {
        var overlay = new ShowcaseOverlay
        {
            Gateway = new ShowcaseGatewayOverlay
            {
                ProviderType = LlmProviderType.OllamaRouter,
                IsConnected = true,
                BaseUrl = "http://router.showcase:11434",
                Version = "1.6.0",
                FleetTargets =
                [
                    new ShowcaseFleetTargetOverlay
                    {
                        Name = "node-a",
                        Liveness = FleetLiveness.Online,
                        LatencyMs = 5,
                        Hardware = new ShowcaseFleetTargetHardwareOverlay { HardwareHint = "RTX 4090", GpuVendor = "NVIDIA", MaxVramMB = 24576 },
                        Execution = new ShowcaseFleetTargetExecutionOverlay { InFlightRequests = 1, ActiveModel = "qwen3-coder:32b", ContextAllocation = "64k" }
                    }
                ],
                ResidentModels =
                [
                    new ShowcaseResidentModelOverlay
                    {
                        Name = "qwen3-coder:32b",
                        Size = 20_000_000_000,
                        SizeVram = 20_000_000_000,
                        ExpiresAtOffsetSeconds = 1800
                    }
                ]
            }
        };

        var provider = new ShowcaseOverlayProvider(true, _tempDir, null, overlay);
        var options = Options.Create(new LlmProviderOptions { ProviderType = LlmProviderType.Ollama });
        var svc = new ShowcaseLlmGatewayService(provider, options, TimeProvider.System, NullLogger<ShowcaseLlmGatewayService>.Instance);

        var status = await svc.GetGatewayStatusAsync();
        var models = await svc.GetResidentModelsAsync();

        Assert.Equal(LlmProviderType.OllamaRouter, svc.ProviderType);
        Assert.Equal("http://router.showcase:11434", status.BaseUrl);
        Assert.Single(status.FleetTargets);
        Assert.Equal(TargetBackendState.Busy, status.FleetTargets[0].State);
        Assert.Single(models);
        Assert.Equal("qwen3-coder:32b", models[0].Name);
        Assert.NotNull(models[0].ExpiresAt);
    }

    [Fact]
    public async Task ShowcaseIdeationCoordinator_ReadsPersistedHistoryReadOnlyAndBlocksMutations()
    {
        var taskRepo = new InMemoryTaskRepository();
        var existingConv = await taskRepo.StartIdeationConversationAsync(workspaceId: 5, title: "Existing Ideation");
        await taskRepo.AddConversationTurnAsync(existingConv.Id, StageTurnRole.User, "Explore auth");
        await taskRepo.AddConversationTurnAsync(existingConv.Id, StageTurnRole.Assistant, "Here is the auth map.");

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        using var sp = services.BuildServiceProvider();

        var coordinator = new ShowcaseIdeationConversationCoordinator(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ShowcaseIdeationConversationCoordinator>.Instance);

        var handle = await coordinator.GetOrCreateActiveConversationAsync(5);
        Assert.Equal(existingConv.Id, handle.Conversation.Id);
        Assert.Equal(2, handle.Conversation.Turns.Count);

        // Workspace without persisted ideation returns unsaved ephemeral handle without inserting into DB
        var emptyHandle = await coordinator.GetOrCreateActiveConversationAsync(99);
        Assert.Equal(0, emptyHandle.Conversation.Id);
        Assert.Empty(await taskRepo.GetIdeationConversationsAsync(99));

        // LoadConversationAsync(wsId, 0) returns the ephemeral handle; negative and non-ideation IDs return null
        var loadedEphemeral = await coordinator.LoadConversationAsync(99, 0);
        Assert.NotNull(loadedEphemeral);
        Assert.Equal(0, loadedEphemeral.Conversation.Id);
        Assert.Equal(99, loadedEphemeral.Conversation.WorkspaceId);
        Assert.Null(await coordinator.LoadConversationAsync(99, -1));

        var stageConv = await taskRepo.StartConversationAsync(
            taskId: 1,
            stageId: "implementation",
            stageKind: WorkflowStageKind.Agentic,
            attemptIndex: 1,
            workspaceId: 5,
            conversationType: ConversationType.StageRun);
        Assert.Null(await coordinator.LoadConversationAsync(5, stageConv.Id));

        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            coordinator.StartConversationAsync(5, "New Chat"));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            coordinator.SendMessageAsync(new IdeationSendRequest(5, existingConv.Id, "Hello")));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            coordinator.StartTurnAsync(new IdeationSendRequest(5, existingConv.Id, "Hello")));
    }

    [Fact]
    public async Task ShowcaseSettingsAndSecretGuards_ServeOfflineAndBlockMutations()
    {
        var overlay = new ShowcaseOverlay
        {
            Worker = new ShowcaseWorkerOverlay { Model = "worker-model:7b" },
            Gateway = new ShowcaseGatewayOverlay
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                FleetTargets =
                [
                    new ShowcaseFleetTargetOverlay
                    {
                        Name = "node-1",
                        Execution = new ShowcaseFleetTargetExecutionOverlay { ActiveModel = "target-model:32b" }
                    }
                ],
                ResidentModels =
                [
                    new ShowcaseResidentModelOverlay { Name = "resident-model:14b", Size = 10_000_000_000 }
                ]
            }
        };
        var provider = new ShowcaseOverlayProvider(true, _tempDir, null, overlay);
        var llmOptions = Options.Create(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "default-model:8b",
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                AllowedModels = [new OpenAiAllowedModel { ModelId = "allowed-model:70b", DisplayName = "Allowed 70B", ContextWindowTokens = 65536 }]
            }
        });

        var catalog = new ShowcaseLlmModelCatalogService(provider, llmOptions, NullLogger<ShowcaseLlmModelCatalogService>.Instance);
        var models = await catalog.GetAvailableModelsAsync();
        Assert.Equal(5, models.Count);
        var defaultModel = await catalog.GetDefaultModelAsync();
        Assert.NotNull(defaultModel);
        Assert.Equal("default-model:8b", defaultModel.ModelId);
        var verify = await catalog.VerifyEndpointAsync();
        Assert.True(verify.IsSuccess);
        Assert.Equal(5, verify.DiscoveredCount);
        await catalog.RefreshAsync();

        var probe = new ShowcaseOpenAiEndpointProbeService(catalog, NullLogger<ShowcaseOpenAiEndpointProbeService>.Instance);
        var probeResult = await probe.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://offline.invalid/v1",
            AllowedModels: [new OpenAiAllowedModel { ModelId = "probe-only-model" }]));
        Assert.True(probeResult.IsSuccess);
        Assert.True(probeResult.IsDiscoveryImplemented);
        Assert.Contains(probeResult.VerifiedModels!, m => m.ModelId == "probe-only-model");
        Assert.Contains(probeResult.VerifiedModels!, m => m.ModelId == "default-model:8b");

        var configWriter = new ShowcaseLlmConfigurationWriter(NullLogger<ShowcaseLlmConfigurationWriter>.Instance);
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            configWriter.SaveProviderConfigurationAsync(_ => { }));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            configWriter.SaveAllowedModelsAsync([]));

        var secretStore = new ShowcaseApiKeySecretStore(NullLogger<ShowcaseApiKeySecretStore>.Instance);
        Assert.False(secretStore.IsKeyringAvailable());
        Assert.Null(secretStore.GetOpenAiApiKey("https://api.openai.com/v1"));
        Assert.Null(secretStore.ResolveEffectiveOpenAiApiKey("https://api.openai.com/v1"));
        Assert.False(secretStore.HasOpenAiApiKey("https://api.openai.com/v1"));
        Assert.Null(secretStore.GetOllamaWebSearchApiKey());
        Assert.Null(secretStore.ResolveEffectiveOllamaWebSearchApiKey());
        Assert.False(secretStore.HasOllamaWebSearchApiKey());
        Assert.Throws<ShowcaseReadOnlyOperationException>(() => secretStore.SetOpenAiApiKey("https://api.openai.com/v1", "sk-test"));
        Assert.Throws<ShowcaseReadOnlyOperationException>(() => secretStore.DeleteOpenAiApiKey("https://api.openai.com/v1"));
        Assert.Throws<ShowcaseReadOnlyOperationException>(() => secretStore.SetOllamaWebSearchApiKey("ol-test"));
        Assert.Throws<ShowcaseReadOnlyOperationException>(() => secretStore.DeleteOllamaWebSearchApiKey());

        var ghTokenStore = new ShowcaseGitHubTokenStore(NullLogger<ShowcaseGitHubTokenStore>.Instance);
        Assert.False(await ghTokenStore.HasTokenAsync());
        Assert.Null(await ghTokenStore.GetTokenAsync());
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            ghTokenStore.SaveTokenAsync(new GitHubOAuthTokenPayload { AccessToken = "gho_test" }));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() => ghTokenStore.ClearTokenAsync());
    }

    [Fact]
    public async Task ShowcaseGuardedWriteAdapters_SuppressOrBlockMutationsWithoutSideEffects()
    {
        var jobStorage = new MemoryStorage();
        var jobQueue = new ShowcaseTaskJobQueue(jobStorage, NullLogger<ShowcaseTaskJobQueue>.Instance);
        Assert.Equal(string.Empty, jobQueue.EnqueueUrgent(12));
        Assert.Equal(string.Empty, jobQueue.EnqueueStage(12, StageQueueTier.Implementation, TaskPriority.Normal));
        Assert.False(jobQueue.Delete("1"));
        Assert.False(await jobQueue.HasUrgentJobsWaitingAsync());
        Assert.False(jobQueue.IsJobActive("1"));

        var provider = new ShowcaseOverlayProvider(true, _tempDir, null, new ShowcaseOverlay
        {
            DevQueue = new ShowcaseDevQueueOverlay
            {
                ActiveLocks =
                [
                    new ShowcaseActiveLockOverlay { WorkspaceId = 3, TaskId = 15, LockType = WorkspaceLockTypes.TaskExclusive, DurationHeldSeconds = 45 }
                ]
            }
        });
        var pathResolver = new ShowcaseWorkspacePathResolver(provider);
        var gitMgr = new ShowcaseGitWorkspaceManager(pathResolver, NullLogger<ShowcaseGitWorkspaceManager>.Instance);
        await gitMgr.ValidateGitVersionAsync();
        Assert.Equal(string.Empty, await gitMgr.GenerateLiveDiffAsync(new Workspace { Id = 3, Name = "W", RepositoryPath = "/missing" }, 15));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            gitMgr.SquashAndMergeAsync(new Workspace { Id = 3, Name = "W", RepositoryPath = "/missing" }, 15, "main", "msg"));

        var ghPr = new ShowcaseGitHubPullRequestDeliveryService(NullLogger<ShowcaseGitHubPullRequestDeliveryService>.Instance);
        Assert.False(await ghPr.IsPullRequestDeliveryAvailableAsync(new Workspace { Id = 3, Name = "W" }));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            ghPr.DeliverPullRequestAsync(new ForgeTask { Id = 15 }, new Workspace { Id = 3, Name = "W" }));

        var preload = new ShowcaseLlmModelPreloadService(NullLogger<ShowcaseLlmModelPreloadService>.Instance);
        var preloadResult = await preload.PreloadModelAsync("qwen3");
        Assert.False(preloadResult.Success);

        var attRepo = new InMemoryTaskAttachmentRepository();
        var attIntake = new ShowcaseAttachmentIntakeService(attRepo, NullLogger<ShowcaseAttachmentIntakeService>.Instance);
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            attIntake.IngestHostPathAsync(3, "/tmp/a.png"));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            attIntake.DeleteAttachmentAsync(1));

        var innerLocks = new WorkspaceLockProvider();
        var lockDecorator = new ShowcaseWorkspaceLockProvider(innerLocks, provider, TimeProvider.System, NullLogger<ShowcaseWorkspaceLockProvider>.Instance);
        Assert.Single(lockDecorator.GetActiveLocks());
        Assert.True(lockDecorator.IsTaskLocked(3, 15));
        Assert.False(lockDecorator.EmergencyRelease(3, 15));

        var apiKeyStore = new ShowcaseApiKeyStore(TimeProvider.System, NullLogger<ShowcaseApiKeyStore>.Instance);
        var key = apiKeyStore.GetDefaultKey();
        Assert.False(string.IsNullOrWhiteSpace(key));
        Assert.True(ApiKeyCrypto.IsValidApiKeyFormat(key));
        Assert.True(apiKeyStore.ValidateKey(key));
        Assert.True(apiKeyStore.ValidateKey($"  {key}  "));
        Assert.False(apiKeyStore.ValidateKey(null));
        Assert.False(apiKeyStore.ValidateKey("   "));
        Assert.False(apiKeyStore.ValidateKey("wrong-length"));
        var sameLengthWrongKey = (key[0] == 'a' ? 'b' : 'a') + key[1..];
        Assert.False(apiKeyStore.ValidateKey(sameLengthWrongKey));
        Assert.Equal(string.Empty, apiKeyStore.DefaultKeyFilePath);
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() => apiKeyStore.RotateDefaultKeyAsync());
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() => apiKeyStore.CreateUserKeyAsync("test", new ApiKeyCreateOptions()));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() => apiKeyStore.ReplaceUserKeyAsync("test"));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() => apiKeyStore.ReplaceUserKeyByValueAsync(key));
        Assert.Equal(0, await apiKeyStore.PruneExpiredUserKeysAsync());

        Assert.True(apiKeyStore.ValidateKey(key, ApiKeyScopes.Api));
        Assert.False(apiKeyStore.ValidateKey(key, ApiKeyScopes.WebUi));

        var validDetailed = apiKeyStore.ValidateKeyDetailed(key, ApiKeyScopes.Api);
        Assert.True(validDetailed.IsValid);
        Assert.Equal(ApiKeyValidationFailure.None, validDetailed.Failure);
        Assert.True(validDetailed.IsDefaultKey);
        Assert.NotNull(validDetailed.KeyInfo);

        var paddedDetailed = apiKeyStore.ValidateKeyDetailed($"  {key}  ", ApiKeyScopes.Api);
        Assert.True(paddedDetailed.IsValid);
        Assert.Equal(ApiKeyValidationFailure.None, paddedDetailed.Failure);

        var nullDetailed = apiKeyStore.ValidateKeyDetailed(null);
        Assert.False(nullDetailed.IsValid);
        Assert.Equal(ApiKeyValidationFailure.InvalidFormat, nullDetailed.Failure);

        var blankDetailed = apiKeyStore.ValidateKeyDetailed("   ");
        Assert.False(blankDetailed.IsValid);
        Assert.Equal(ApiKeyValidationFailure.InvalidFormat, blankDetailed.Failure);

        var malformedDetailed = apiKeyStore.ValidateKeyDetailed("wrong-length");
        Assert.False(malformedDetailed.IsValid);
        Assert.Equal(ApiKeyValidationFailure.InvalidFormat, malformedDetailed.Failure);

        var wrongDetailed = apiKeyStore.ValidateKeyDetailed(sameLengthWrongKey);
        Assert.False(wrongDetailed.IsValid);
        Assert.Equal(ApiKeyValidationFailure.NotFound, wrongDetailed.Failure);

        var emptyScope = apiKeyStore.ValidateKeyDetailed(key, string.Empty);
        Assert.False(emptyScope.IsValid);
        Assert.Equal(ApiKeyValidationFailure.ScopeMismatch, emptyScope.Failure);
        Assert.False(emptyScope.IsDefaultKey);

        var whitespaceScope = apiKeyStore.ValidateKeyDetailed(key, "   ");
        Assert.False(whitespaceScope.IsValid);
        Assert.Equal(ApiKeyValidationFailure.ScopeMismatch, whitespaceScope.Failure);
        Assert.False(whitespaceScope.IsDefaultKey);

        var scopeMismatch = apiKeyStore.ValidateKeyDetailed(key, ApiKeyScopes.WebUi);
        Assert.False(scopeMismatch.IsValid);
        Assert.Equal(ApiKeyValidationFailure.ScopeMismatch, scopeMismatch.Failure);
        Assert.True(scopeMismatch.IsDefaultKey);

        var orchestrator = new ShowcaseTaskOrchestrator(NullLogger<ShowcaseTaskOrchestrator>.Instance);
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() => orchestrator.ProcessTaskAsync(15));
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() => orchestrator.ReturnToSuggestedAsync(15, "reason", true, AuditActors.User));
        Assert.False(await orchestrator.TryScheduleOpenTaskIfReadyAsync(15));

        using var scopeSp = new ServiceCollection().BuildServiceProvider();
        var mdSync = new ShowcaseTaskMarkdownSyncService(
            scopeSp.GetRequiredService<IServiceScopeFactory>(),
            pathResolver,
            NullLogger<TaskMarkdownSyncService>.Instance,
            NullLogger<ShowcaseTaskMarkdownSyncService>.Instance);
        var targetFile = Path.Combine(_tempDir, "docs", "tasks", "task.md");
        mdSync.StartWatching(3, _tempDir);
        Assert.Equal(string.Empty, await mdSync.SyncTaskToDiskAsync(new ForgeTask { Id = 15, Title = "T" }, _tempDir));
        Assert.False(File.Exists(targetFile));
    }
}
