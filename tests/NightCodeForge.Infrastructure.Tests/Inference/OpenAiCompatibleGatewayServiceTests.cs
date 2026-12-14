using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Inference;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Inference;

public class OpenAiCompatibleGatewayServiceTests
{
    private static IApiKeySecretStore CreateSecretStore(string? resolvedKey = "sk-test-key")
    {
        var mock = new Mock<IApiKeySecretStore>();
        mock.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>())).Returns(resolvedKey);
        return mock.Object;
    }

    [Fact]
    public async Task ProviderTypeAndDetectProvider_ReturnOpenAiCompatible()
    {
        var options = Options.Create(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://api.openai.com/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), options, cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore(), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        Assert.Equal(LlmProviderType.OpenAiCompatible, gateway.ProviderType);
        var detected = await gateway.DetectProviderAsync();
        Assert.Equal(LlmProviderType.OpenAiCompatible, detected);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_ReturnsOnlineReportWithEndpointAuthority_WhenConfiguredWithKeyAndModels()
    {
        var options = Options.Create(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("openai/gpt-4o", "GPT-4o")]);
        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), options, cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore("sk-or-v1"), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.True(status.IsConnected);
        Assert.Equal(LlmProviderType.OpenAiCompatible, status.ProviderType);
        Assert.Single(status.FleetTargets);
        Assert.Equal("openrouter.ai", status.FleetTargets[0].Name);
        Assert.Equal(FleetLiveness.Online, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenRemoteApiKeyMissing_ReturnsOffline()
    {
        var options = Options.Create(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai/api/v1",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "openai/gpt-4o" }]
            }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), options, cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore(null), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.False(status.IsConnected);
        Assert.Equal(FleetLiveness.Offline, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenNoDiscoveredAndNoManualModels_ReturnsOffline()
    {
        var options = Options.Create(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://api.openai.com/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), options, cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore("sk-test"), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.False(status.IsConnected);
        Assert.Equal(FleetLiveness.Offline, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenLoopbackWithoutApiKeyAndManualModelsConfigured_ReturnsOnline()
    {
        var options = Options.Create(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "http://localhost:1234/v1",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "local-coder" }]
            }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), options, cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore(null), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.True(status.IsConnected);
        Assert.Equal(FleetLiveness.Online, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenOpenAiEndpointIsBlank_ReturnsOfflineWithoutFallingBackToOllamaLoopback()
    {
        var options = Options.Create(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            Endpoint = "http://localhost:11434",
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "gpt-4o" }]
            }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), options, cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore(null), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.False(status.IsConnected);
        Assert.Equal(string.Empty, status.BaseUrl);
        Assert.Equal(FleetLiveness.Offline, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetResidentModelsAndReclaimVram_ReturnEmptyAndTrue()
    {
        var options = Options.Create(new LlmProviderOptions());
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), options, cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore(), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var resident = await gateway.GetResidentModelsAsync();
        Assert.Empty(resident);

        var reclaimed = await gateway.ReclaimVramAsync();
        Assert.True(reclaimed);

        var reclaimedNamed = await gateway.ReclaimVramAsync("target-1");
        Assert.True(reclaimedNamed);
    }

    [Fact]
    public async Task ResolveContextWindowAsync_FollowsPrioritySequence()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                DefaultDiscoveredContextTokens = 120000,
                AllowedModels =
                [
                    new OpenAiAllowedModel { ModelId = "manual-model", ContextWindowTokens = 65536 }
                ]
            }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("cached-with-tokens", "Cached With Tokens", ContextWindowTokens: 200000),
            new AvailableModelInfo("cached-without-tokens", "Cached Without Tokens", ContextWindowTokens: null)
        ]);

        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), Options.Create(options), cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore(), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        // Priority 1: Manual AllowedModel override
        var ctx1 = await gateway.ResolveContextWindowAsync("manual-model");
        Assert.Equal(65536, ctx1);

        // Priority 2: Discovered metadata from cache
        var ctx2 = await gateway.ResolveContextWindowAsync("cached-with-tokens");
        Assert.Equal(200000, ctx2);

        // Priority 3: Fallback to DefaultDiscoveredContextTokens
        var ctx3 = await gateway.ResolveContextWindowAsync("cached-without-tokens");
        Assert.Equal(120000, ctx3);

        // Fallback for unlisted model
        var ctx4 = await gateway.ResolveContextWindowAsync("completely-unknown");
        Assert.Equal(120000, ctx4);
    }

    [Fact]
    public async Task ResolveContextWindowAsync_WhenModelNullAndDefaultModelIdNull_ResolvesFromDiscoveredModelsViaSelector()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = null,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                DefaultDiscoveredContextTokens = 128000
            }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("expensive-model", "Expensive", ContextWindowTokens: 32000, PromptCostPerMillion: 10.0m),
            new AvailableModelInfo("cheap-model", "Cheap", ContextWindowTokens: 64000, PromptCostPerMillion: 0.10m)
        ]);

        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), Options.Create(options), cache, new OpenAiDefaultModelSelector(), new OpenAiSessionUsageStore(TimeProvider.System), CreateSecretStore(), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var ctx = await gateway.ResolveContextWindowAsync(null!);
        Assert.Equal(64000, ctx);
    }

    [Fact]
    public async Task SessionUsageAndAffinityRelease_OnOpenAiCompatible_ReturnStoreUsageAndFalseForAffinity()
    {
        var options = Options.Create(new LlmProviderOptions());
        var cache = new OpenAiModelAllowlistCache();
        var sessionStore = new OpenAiSessionUsageStore(TimeProvider.System);
        var gateway = new OpenAiCompatibleGatewayService(new HttpClient(), options, cache, new OpenAiDefaultModelSelector(), sessionStore, CreateSecretStore(), NullLogger<OpenAiCompatibleGatewayService>.Instance);

        Assert.Null(await gateway.GetSessionUsageAsync("ncf-task1-stage-1"));

        await sessionStore.RecordCallAsync("ncf-task1-stage-1", new OpenAiSessionCallUsage(
            InputTokens: 1_200,
            CachedInputTokens: 300,
            OutputTokens: 150,
            ElapsedMs: 420.0,
            CostUsd: 0.0045m));

        var usage = await gateway.GetSessionUsageAsync("ncf-task1-stage-1");
        Assert.NotNull(usage);
        Assert.Equal(1_200, usage!.InputTokens);
        Assert.Equal(300, usage.CachedInputTokens);
        Assert.Equal(150, usage.OutputTokens);
        Assert.Equal(0.0045, usage.Cost);
        Assert.Equal(0.0045, usage.ActualCloudCost);
        Assert.Equal("$", usage.Currency);

        Assert.False(await gateway.ReleaseSessionAffinityAsync("ncf-task1-stage-1"));
        // Mid-stage affinity release must NOT clear accumulated session usage
        Assert.NotNull(await gateway.GetSessionUsageAsync("ncf-task1-stage-1"));
        Assert.Null(await gateway.GetRecommendationsAsync());
    }

    [Fact]
    public async Task AddNightCodeForgeInference_OpenAiCompatible_SharesSingletonSessionUsageStoreWithGateway()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IApiKeySecretStore>());
        services.Configure<LlmProviderOptions>(o => o.ProviderType = LlmProviderType.OpenAiCompatible);
        services.AddNightCodeForgeInference(LlmProviderType.OpenAiCompatible);

        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IOpenAiSessionUsageStore>();
        var gateway = provider.GetRequiredService<ILlmGatewayService>();

        await store.RecordCallAsync("di-sess-1", new OpenAiSessionCallUsage(500, 100, 50, 200, 0.002m));
        var usage = await gateway.GetSessionUsageAsync("di-sess-1");

        Assert.NotNull(usage);
        Assert.Equal(0.002, usage!.Cost);
        Assert.Equal(100, usage.CachedInputTokens);
    }
}

