using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tests.Fixtures;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class Step1195UiHardeningTests : BunitContext
{
    [Fact]
    public void PresentationHelpers_DoNotAutoStampDiscoveredContextWindows_AcrossAllCrucibleProviders()
    {
        foreach (var provider in new[] { LlmProviderType.OllamaRouter, LlmProviderType.Ollama, LlmProviderType.OpenAiCompatible })
        {
            var profile = new AgentProfile
            {
                Id = StandardStageIds.Implementation,
                Name = "Implementation",
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = "qwen3-coder:30b",
                ContextWindowTokens = null
            };

            AgentProfileSettingsPresentationHelper.ApplyTierHarnessChange(
                profile,
                TaskDifficulty.Difficult,
                StandardHarnessIds.Crucible,
                "qwen3-coder:30b",
                provider,
                acpStatus: null);
            AgentProfileSettingsPresentationHelper.ApplyTierModelChange(
                profile,
                TaskDifficulty.Difficult,
                "deepseek-r1:32b",
                acpStatus: null);
            AgentProfileSettingsPresentationHelper.NormalizeDifficultyOverridesForSave(
                profile,
                provider,
                acpStatus: null);

            Assert.Null(profile.ContextWindowTokens);
            Assert.NotNull(profile.DifficultyOverrides);
            Assert.Null(profile.DifficultyOverrides![TaskDifficulty.Difficult].ContextWindowTokens);

            var existing = new AgentProfile
            {
                Id = StandardStageIds.Implementation,
                Name = "Implementation",
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = "old-model",
                ContextWindowTokens = null
            };
            AgentProfileAcpPresentationHelper.SynchronizeProfileForSave(existing, profile, provider, acpStatus: null);
            Assert.Null(existing.ContextWindowTokens);
        }
    }

    [Fact]
    public void PresentationHelpers_TrackOptionalContextWindowOverrides_AndDirtyComparison()
    {
        var profile = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            Name = "Implementation",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen3-coder:30b",
            ContextWindowTokens = null
        };
        var snapshot = AgentProfileSettingsPresentationHelper.CreateSnapshot([profile]);
        Assert.False(AgentProfileSettingsPresentationHelper.IsProfileDirty(profile, snapshot));

        // Setting baseline context window marks dirty; resetting back to null marks clean
        AgentProfileSettingsPresentationHelper.ApplyTierContextWindowChange(profile, TaskDifficulty.Standard, 65_536);
        Assert.Equal(65_536, profile.ContextWindowTokens);
        Assert.True(AgentProfileSettingsPresentationHelper.IsProfileDirty(profile, snapshot));

        AgentProfileSettingsPresentationHelper.ApplyTierContextWindowChange(profile, TaskDifficulty.Standard, null);
        Assert.Null(profile.ContextWindowTokens);
        Assert.False(AgentProfileSettingsPresentationHelper.IsProfileDirty(profile, snapshot));

        // Customizing Expert tier then setting tier override marks dirty; resetting to null keeps DifficultyOverridesEqual accurate
        AgentProfileSettingsPresentationHelper.CustomizeTier(profile, TaskDifficulty.Expert, acpStatus: null);
        var customizedSnapshot = AgentProfileSettingsPresentationHelper.CreateSnapshot([profile]);
        Assert.False(AgentProfileSettingsPresentationHelper.IsProfileDirty(profile, customizedSnapshot));

        AgentProfileSettingsPresentationHelper.ApplyTierContextWindowChange(profile, TaskDifficulty.Expert, 131_072);
        Assert.Equal(131_072, profile.DifficultyOverrides?[TaskDifficulty.Expert].ContextWindowTokens);
        Assert.True(AgentProfileSettingsPresentationHelper.IsProfileDirty(profile, customizedSnapshot));

        AgentProfileSettingsPresentationHelper.ApplyTierContextWindowChange(profile, TaskDifficulty.Expert, null);
        Assert.Null(profile.DifficultyOverrides?[TaskDifficulty.Expert].ContextWindowTokens);
        Assert.False(AgentProfileSettingsPresentationHelper.IsProfileDirty(profile, customizedSnapshot));

        // Parse helper treats blank, non-numeric, and <= 0 as Auto (null)
        Assert.Null(AgentProfileSettingsPresentationHelper.ParseOptionalContextWindowTokens(""));
        Assert.Null(AgentProfileSettingsPresentationHelper.ParseOptionalContextWindowTokens("0"));
        Assert.Null(AgentProfileSettingsPresentationHelper.ParseOptionalContextWindowTokens("-2048"));
        Assert.Equal(32_768, AgentProfileSettingsPresentationHelper.ParseOptionalContextWindowTokens("32768"));
    }

    [Fact]
    public async Task AgentProfilesTab_EditsAndResetsContextOverrideToAuto_AndUsesSingleCatalogFetchForOnlineStatus()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new AppDbContext(dbOptions))
        {
            await initDb.Database.EnsureCreatedAsync();
            var impl = AgentProfile.CreateStandardGlobalProfiles("qwen3-coder:30b")
                .Single(p => p.Id == StandardStageIds.Implementation);
            impl.ContextWindowTokens = 65_536;
            initDb.AgentProfiles.Add(impl);
            await initDb.SaveChangesAsync();
        }

        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.Ollama);
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("qwen3-coder:30b", "Qwen3 Coder 30B", 32_768, ProviderType: LlmProviderType.Ollama)]);

        Services.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(catalogMock.Object);
        Services.AddSingleton<ILlmContextWindowCache>(EmptyLlmContextWindowCache.Instance);
        Services.AddSingleton<IOptionsMonitor<LlmProviderOptions>>(new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            DefaultModelId = "qwen3-coder:30b"
        }));
        Services.AddSingleton(TestServices.CreateToastService());

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Online derived from catalog success without double-calling GatewayService.GetGatewayStatusAsync
        gatewayMock.Verify(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.DoesNotContain("Endpoint unreachable", cut.Markup);

        // Expand Implementation profile drawer and verify context override + reset to Auto
        cut.Find(".profile-drawer-toggle").Click();
        var resetBtn = cut.Find(".tier-context-reset-btn");
        Assert.Contains("Auto", resetBtn.TextContent);
        resetBtn.Click();

        cut.Find("#btn-save-profiles").Click();

        await using var verifyDb = new AppDbContext(dbOptions);
        var saved = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
        Assert.Null(saved.ContextWindowTokens);
    }

    [Fact]
    public async Task AgentProfilesTab_PreservesArchitecturalMetadataInCache_AndResetsTierOverrideContextToAuto()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new AppDbContext(dbOptions))
        {
            await initDb.Database.EnsureCreatedAsync();
            var impl = AgentProfile.CreateStandardGlobalProfiles("qwen3-coder:30b")
                .Single(p => p.Id == StandardStageIds.Implementation);
            impl.DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Difficult] = new()
                {
                    HarnessId = StandardHarnessIds.Crucible,
                    ModelName = "qwen3-coder:30b",
                    ThinkingEffort = ThinkingEffort.High,
                    ContextWindowTokens = 131_072
                }
            };
            initDb.AgentProfiles.Add(impl);
            await initDb.SaveChangesAsync();
        }

        using var memCache = new MemoryCache(new MemoryCacheOptions());
        var contextWindowCache = new LlmContextWindowCache(memCache);
        contextWindowCache.SetArchitecturalContextWindow("qwen3-coder:30b", 32_768, 262_144, 32_768);

        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.Ollama);
        gatewayMock.Setup(g => g.ResolveContextWindowAsync("qwen3-coder:30b", It.IsAny<CancellationToken>()))
            .ReturnsAsync(32_768);
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("qwen3-coder:30b", "Qwen3 Coder 30B", 32_768, ProviderType: LlmProviderType.Ollama)]);

        Services.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(catalogMock.Object);
        Services.AddSingleton<ILlmContextWindowCache>(contextWindowCache);
        Services.AddSingleton<IOptionsMonitor<LlmProviderOptions>>(new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            DefaultModelId = "qwen3-coder:30b",
            ContextWindowTokens = 32_768
        }));
        Services.AddSingleton(TestServices.CreateToastService());

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Architectural metadata in LlmContextWindowCache must not be wiped by RefreshOllamaModelsAsync
        Assert.True(contextWindowCache.TryGetContextWindowDetails("qwen3-coder:30b", out var cachedTokens, out var archTokens, out var appliedCeiling));
        Assert.Equal(32_768, cachedTokens);
        Assert.Equal(262_144, archTokens);
        Assert.Equal(32_768, appliedCeiling);

        // Reset Difficult tier override context window back to Auto (null) and save
        var difficultTier = cut.Find("[data-tier='Difficult']");
        difficultTier.QuerySelector(".tier-context-reset-btn")!.Click();
        cut.Find("#btn-save-profiles").Click();

        await using var verifyDb = new AppDbContext(dbOptions);
        var saved = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
        Assert.NotNull(saved.DifficultyOverrides);
        Assert.Null(saved.DifficultyOverrides![TaskDifficulty.Difficult].ContextWindowTokens);
    }

    [Fact]
    public void AllowedModelsTable_SupportsTriStateReasoningOverride_AutoTrueAndFalse()
    {
        List<OpenAiAllowedModel> models =
        [
            new() { ModelId = "anthropic/claude-sonnet-4", SupportsReasoning = null },
            new() { ModelId = "openai/o3-mini", SupportsReasoning = false }
        ];
        var cut = Render<AllowedModelsTable>(p => p
            .Add(x => x.Models, models)
            .Add(x => x.ModelsChanged, EventCallback.Factory.Create<List<OpenAiAllowedModel>>(this, (List<OpenAiAllowedModel> m) => models = m)));

        Assert.Contains("Auto", cut.Markup);
        Assert.Contains("Disabled", cut.Markup);

        // Add model with explicit False (Disabled)
        cut.Find("#btn-add-allowed-model").Click();
        cut.Find("#input-model-id").Change("custom/model-no-think");
        cut.Find("#select-supports-reasoning").Change("false");
        cut.Find("#btn-save-model").Click();

        var addedFalse = models.Single(m => m.ModelId == "custom/model-no-think");
        Assert.False(addedFalse.SupportsReasoning);

        // Add model with Auto (empty string -> null)
        cut.Find("#btn-add-allowed-model").Click();
        cut.Find("#input-model-id").Change("custom/model-auto");
        cut.Find("#select-supports-reasoning").Change(string.Empty);
        cut.Find("#btn-save-model").Click();

        var addedAuto = models.Single(m => m.ModelId == "custom/model-auto");
        Assert.Null(addedAuto.SupportsReasoning);
    }

    [Fact]
    public async Task OllamaRouterGatewayCard_SaveWithBareEndpointWithoutTestConnection_ProbesFirstPersistsCanonicalEndpointAndInvalidatesCaches()
    {
        var sequenceLog = new List<string>();
        var allowlistCache = new OpenAiModelAllowlistCache();
        allowlistCache.SetDiscoveredModels([new AvailableModelInfo("stale/model", "Stale", 32_768, ProviderType: LlmProviderType.OpenAiCompatible)]);

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        memoryCache.Set("ReadinessCacheKeyPlaceholder", "cached");

        var probeMock = new Mock<IOpenAiEndpointProbeService>();
        probeMock
            .Setup(p => p.ProbeEndpointAsync(It.IsAny<OpenAiEndpointProbeRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => sequenceLog.Add("probe"))
            .ReturnsAsync(new EndpointVerificationResult(
                IsSuccess: true,
                IsDiscoveryImplemented: true,
                DiscoveredCount: 1,
                VerifiedModels: [new AvailableModelInfo("fresh/model", "Fresh Model", 128_000, ProviderType: LlmProviderType.OpenAiCompatible)],
                ResolvedBaseUrl: "https://openrouter.ai/api/v1"));

        var configWriterMock = new Mock<ILlmConfigurationWriter>();
        LlmProviderOptions? savedOptions = null;
        configWriterMock
            .Setup(w => w.SaveProviderConfigurationAsync(It.IsAny<Action<LlmProviderOptions>>(), It.IsAny<CancellationToken>()))
            .Callback<Action<LlmProviderOptions>, CancellationToken>((action, _) =>
            {
                sequenceLog.Add("config");
                var copy = new LlmProviderOptions();
                action(copy);
                savedOptions = copy;
            })
            .Returns(Task.CompletedTask);

        var secretStore = new SpySecretStore(sequenceLog);
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);
        gatewayMock.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GatewayStatusReport(true, LlmProviderType.OpenAiCompatible, "https://openrouter.ai", "", []));
        gatewayMock.Setup(g => g.GetResidentModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var initialOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "stale/model" }]
            }
        };

        var reconciliationMock = new Mock<IAgentProfileProviderReconciliationService>();
        reconciliationMock
            .Setup(r => r.ReconcileAsync(It.IsAny<AgentProfileReconciliationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentProfileReconciliationResult(0, 0, []));

        Services.AddSingleton(gatewayMock.Object);
        Services.AddSingleton(catalogMock.Object);
        Services.AddSingleton(probeMock.Object);
        Services.AddSingleton<IOpenAiModelAllowlistCache>(allowlistCache);
        Services.AddSingleton(configWriterMock.Object);
        Services.AddSingleton<NightCodeForge.Core.Concurrency.ILlmWorkerConcurrencyManager>(new NightCodeForge.Web.Tests.Fixtures.FakeLlmWorkerConcurrencyManager());
        Services.AddSingleton<IOptionsMonitor<LlmProviderOptions>>(new StaticOptionsMonitor<LlmProviderOptions>(initialOptions));
        Services.AddSingleton(reconciliationMock.Object);
        Services.AddSingleton<IApiKeySecretStore>(secretStore);
        Services.AddSingleton<IApiKeySettingsUiService, ApiKeySettingsUiService>();
        Services.AddSingleton(Mock.Of<IHandoffHostRestartService>());
        Services.AddSingleton<IMemoryCache>(memoryCache);
        Services.AddSingleton(TestServices.CreateToastService());

        var cut = Render<OllamaRouterGatewayCard>();
        sequenceLog.Clear();

        // Enter a bare endpoint + API key and click Save directly WITHOUT Test Connection
        cut.Find("#openai-endpoint-input").Input("https://openrouter.ai");
        cut.Find("#openai-apikey-input").Input("sk-live-12345");
        cut.Find("#btn-save-settings").Click();

        await Task.Delay(50);

        Assert.NotNull(savedOptions);
        Assert.Equal("https://openrouter.ai/api/v1", savedOptions!.OpenAiCompatible!.Endpoint);
        Assert.Equal(["probe", "keyring", "config"], sequenceLog);
        Assert.Single(allowlistCache.GetDiscoveredModels(), m => m.ModelId == "fresh/model");
    }

    [Fact]
    public async Task GatewayReadinessUiService_UsesExtendedTimeoutForOpenAiCompatible()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), GatewayReadinessUiService.OpenAiStatusProbeTimeout);
        Assert.True(GatewayReadinessUiService.OpenAiStatusProbeTimeout > GatewayReadinessUiService.StatusProbeTimeout);

        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);
        gatewayMock
            .Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(2.7), ct);
                return new GatewayStatusReport(true, LlmProviderType.OpenAiCompatible, "https://openrouter.ai/api/v1", "", []);
            });

        var options = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        });
        var credUi = new Mock<IApiKeySettingsUiService>();
        credUi.Setup(c => c.GetOpenAiCredentialStatus(It.IsAny<string?>()))
            .Returns(new ApiKeyCredentialBadgeViewModel(
                ApiKeyCredentialSource.OsKeyring,
                "Stored",
                "badge-teal",
                "",
                "",
                HasKeyringEntry: true,
                HasEnvironmentFallback: false,
                IsKeyringAvailable: true,
                NormalizedEndpoint: "https://openrouter.ai/api/v1"));

        var service = new GatewayReadinessUiService(
            gatewayMock.Object,
            options,
            credUi.Object,
            new OpenAiModelAllowlistCache(),
            NullLogger<GatewayReadinessUiService>.Instance);

        var warning = await service.CheckReadinessAsync();
        Assert.Null(warning);
    }

    private sealed class SpySecretStore(List<string> sequenceLog) : IApiKeySecretStore
    {
        private readonly FakeApiKeySecretStore _inner = new();
        public event EventHandler<ApiKeySecretChangedEventArgs>? SecretChanged
        {
            add => _inner.SecretChanged += value;
            remove => _inner.SecretChanged -= value;
        }
        public bool IsKeyringAvailable() => _inner.IsKeyringAvailable();
        public string? GetOpenAiApiKey(string? endpoint) => _inner.GetOpenAiApiKey(endpoint);
        public string? ResolveEffectiveOpenAiApiKey(string? endpoint) => _inner.ResolveEffectiveOpenAiApiKey(endpoint);
        public bool HasOpenAiApiKey(string? endpoint) => _inner.HasOpenAiApiKey(endpoint);
        public void SetOpenAiApiKey(string endpoint, string apiKey)
        {
            sequenceLog.Add("keyring");
            _inner.SetOpenAiApiKey(endpoint, apiKey);
        }
        public void DeleteOpenAiApiKey(string endpoint) => _inner.DeleteOpenAiApiKey(endpoint);
        public string? GetOllamaWebSearchApiKey() => _inner.GetOllamaWebSearchApiKey();
        public string? ResolveEffectiveOllamaWebSearchApiKey() => _inner.ResolveEffectiveOllamaWebSearchApiKey();
        public bool HasOllamaWebSearchApiKey() => _inner.HasOllamaWebSearchApiKey();
        public void SetOllamaWebSearchApiKey(string apiKey) => _inner.SetOllamaWebSearchApiKey(apiKey);
        public void DeleteOllamaWebSearchApiKey() => _inner.DeleteOllamaWebSearchApiKey();
        public IReadOnlyCollection<string> GetKnownActiveSecrets() => _inner.GetKnownActiveSecrets();
    }
}
