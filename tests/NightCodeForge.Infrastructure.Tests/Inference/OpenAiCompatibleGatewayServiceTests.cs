using System.Net;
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

    private static IOptionsMonitor<LlmProviderOptions> WrapProvider(LlmProviderOptions options) =>
        new StaticOptionsMonitor<LlmProviderOptions>(options);

    private static Microsoft.Extensions.Caching.Memory.IMemoryCache CreateMemoryCache() =>
        new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

    private static IOptionsMonitor<SecurityOptions> CreateSecurityOptions(bool airGappedMode = false) =>
        new StaticOptionsMonitor<SecurityOptions>(new SecurityOptions { AirGappedMode = airGappedMode });

    private static HttpClient CreateModelsClient(string modelsJson = """{"data":[{"id":"openai/gpt-4o","context_length":128000}]}""", HttpStatusCode status = HttpStatusCode.OK) =>
        StubHttpHandler.Client(new StubHttpHandler(_ => status == HttpStatusCode.OK
            ? StubHttpHandler.Json(modelsJson)
            : StubHttpHandler.Status(status)));

    [Fact]
    public async Task ProviderTypeAndDetectProvider_ReturnOpenAiCompatible_WhenReachable()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://api.openai.com/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        Assert.Equal(LlmProviderType.OpenAiCompatible, gateway.ProviderType);
        var detected = await gateway.DetectProviderAsync();
        Assert.Equal(LlmProviderType.OpenAiCompatible, detected);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_ReturnsOnlineReportWithEndpointAuthority_WhenConfiguredWithKeyAndModels()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore("sk-or-v1"),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.True(status.IsConnected);
        Assert.Equal(LlmProviderType.OpenAiCompatible, status.ProviderType);
        Assert.Single(status.FleetTargets);
        Assert.Equal("openrouter.ai", status.FleetTargets[0].Name);
        Assert.Equal(FleetLiveness.Online, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenRemoteApiKeyMissing_ReturnsOfflineWithoutProbing()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai/api/v1",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "openai/gpt-4o" }]
            }
        });
        var handler = new StubHttpHandler(_ => StubHttpHandler.Json("""{"data":[{"id":"openai/gpt-4o"}]}"""));
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(
            StubHttpHandler.Client(handler),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(null),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.False(status.IsConnected);
        Assert.Equal(FleetLiveness.Offline, status.FleetTargets[0].Liveness);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenEndpointReturnsEmptyModelsAndNoManualModels_ReturnsOffline()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://api.openai.com/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient("""{"data":[]}"""),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore("sk-test"),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.False(status.IsConnected);
        Assert.Equal(FleetLiveness.Offline, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenLoopbackWithoutApiKeyAndManualModelsConfigured_ReturnsOnlineWhenReachable()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "http://localhost:1234/v1",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "local-coder" }]
            }
        });
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(status: HttpStatusCode.NotFound),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(null),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.True(status.IsConnected);
        Assert.Equal(FleetLiveness.Online, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenOpenAiEndpointIsBlank_ReturnsOfflineWithoutFallingBackToOllamaLoopback()
    {
        var options = WrapProvider(new LlmProviderOptions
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
        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(null),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.False(status.IsConnected);
        Assert.Equal(string.Empty, status.BaseUrl);
        Assert.Equal(FleetLiveness.Offline, status.FleetTargets[0].Liveness);
    }

    [Fact]
    public async Task GetResidentModelsAndReclaimVram_ReturnEmptyAndTrue()
    {
        var options = WrapProvider(new LlmProviderOptions());
        var cache = new OpenAiModelAllowlistCache();
        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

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

        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            WrapProvider(options),
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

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

        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            WrapProvider(options),
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var ctx = await gateway.ResolveContextWindowAsync(null!);
        Assert.Equal(64000, ctx);
    }

    [Fact]
    public async Task SessionUsageAndAffinityRelease_OnOpenAiCompatible_ReturnStoreUsageAndFalseForAffinity()
    {
        var options = WrapProvider(new LlmProviderOptions());
        var cache = new OpenAiModelAllowlistCache();
        var sessionStore = new OpenAiSessionUsageStore(TimeProvider.System);
        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            sessionStore,
            CreateSecretStore(),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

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

    [Fact]
    public async Task GetGatewayStatusAsync_LanUnauthenticatedEndpoint_ReturnsConnectedWhenReachable_AndOfflineWhenDown()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "http://192.168.1.50:1234/v1",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "manual-local-model" }]
            }
        });

        var reachableGateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            options,
            new OpenAiModelAllowlistCache(),
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(resolvedKey: null),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var connectedStatus = await reachableGateway.GetGatewayStatusAsync();
        Assert.True(connectedStatus.IsConnected);
        Assert.Equal("http://192.168.1.50:1234/v1", connectedStatus.BaseUrl);

        var downGateway = new OpenAiCompatibleGatewayService(
            StubHttpHandler.Client(new StubHttpHandler(_ => throw new HttpRequestException("Connection refused"))),
            options,
            new OpenAiModelAllowlistCache(),
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(resolvedKey: null),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var offlineStatus = await downGateway.GetGatewayStatusAsync();
        Assert.False(offlineStatus.IsConnected);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_PublicCloudWithoutKey_ReturnsOfflineEvenWhenModelsEndpointReturns200()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai/api/v1"
            }
        });

        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            options,
            new OpenAiModelAllowlistCache(),
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(resolvedKey: null),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();
        Assert.False(status.IsConnected);
    }

    [Fact]
    public async Task GetGatewayStatusAndDetectProvider_WhenAirGappedModeBlocks_ReturnsOfflineAndNullCleanly()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai/api/v1"
            }
        });

        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient(),
            options,
            new OpenAiModelAllowlistCache(),
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore("sk-cloud"),
            CreateSecurityOptions(airGappedMode: true),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();
        var detected = await gateway.DetectProviderAsync();

        Assert.False(status.IsConnected);
        Assert.Null(detected);
    }

    [Fact]
    public async Task GetGatewayStatusAsync_ReadsLiveEndpointUpdatesFromIOptionsMonitor()
    {
        var requestedUrls = new List<string>();
        var client = StubHttpHandler.Client(new StubHttpHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.AbsoluteUri);
            return StubHttpHandler.Json("""{"data":[{"id":"m1"}]}""");
        }));

        var monitor = new TestMutableOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://localhost:1234/v1" }
        });

        var gateway = new OpenAiCompatibleGatewayService(
            client,
            monitor,
            new OpenAiModelAllowlistCache(),
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(null),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        await gateway.GetGatewayStatusAsync();
        monitor.CurrentValue = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://192.168.1.60:8000/v1" }
        };
        await gateway.GetGatewayStatusAsync();

        Assert.Contains(requestedUrls, u => u.StartsWith("http://localhost:1234/v1/", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(requestedUrls, u => u.StartsWith("http://192.168.1.60:8000/v1/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetGatewayStatusAsync_WhenEndpointReturnsEmptyModelsAndCacheHadStaleModels_ClearsCacheAndReturnsOffline()
    {
        var options = WrapProvider(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://localhost:1234/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("stale-model", "Stale Model")]);

        var gateway = new OpenAiCompatibleGatewayService(
            CreateModelsClient("""{"data":[]}"""),
            options,
            cache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            CreateSecretStore(null),
            CreateSecurityOptions(),
            CreateMemoryCache(),
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status = await gateway.GetGatewayStatusAsync();

        Assert.False(status.IsConnected);
        Assert.Equal(FleetLiveness.Offline, status.FleetTargets[0].Liveness);
        Assert.Empty(cache.GetDiscoveredModels());
    }

    private sealed class TestMutableOptionsMonitor<T>(T initialValue) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; set; } = initialValue;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}

