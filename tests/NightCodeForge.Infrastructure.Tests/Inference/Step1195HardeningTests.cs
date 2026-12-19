using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Infrastructure.Inference;
using Pmad.AI.Reasoning;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Inference;

public sealed class Step1195HardeningTests
{
    private sealed class MutableEndpointOptionsMonitor : Microsoft.Extensions.Options.IOptionsMonitor<LlmEndpointOptions>
    {
        public LlmEndpointOptions CurrentValue { get; set; }
        public MutableEndpointOptionsMonitor(LlmEndpointOptions initial) => CurrentValue = initial;
        public LlmEndpointOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<LlmEndpointOptions, string?> listener) => null;
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
            _handler = (req, _) => Task.FromResult(handler(req));

        public DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) =>
            _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }

    [Fact]
    public void OllamaShowParser_DistinguishesExplicitNumCtxFromArchitecturalContextLength()
    {
        using var bothDoc = JsonDocument.Parse("""
            {
              "parameters": "temperature 0.2\nnum_ctx 16384\nstop <|end|>",
              "model_info": { "qwen3.context_length": 131072 }
            }
            """);
        var both = OllamaShowParser.ParseContextWindowDetails(bothDoc.RootElement);
        Assert.Equal(16_384, both.ExplicitNumCtx);
        Assert.Equal(131_072, both.ArchitecturalContextLength);
        Assert.Equal(16_384, OllamaShowParser.ParseContextWindow(bothDoc.RootElement));

        using var archOnlyDoc = JsonDocument.Parse("""
            {
              "parameters": "temperature 0.2",
              "model_info": { "llama.context_length": 262144 }
            }
            """);
        var archOnly = OllamaShowParser.ParseContextWindowDetails(archOnlyDoc.RootElement);
        Assert.Null(archOnly.ExplicitNumCtx);
        Assert.Equal(262_144, archOnly.ArchitecturalContextLength);
        Assert.Equal(262_144, OllamaShowParser.ParseContextWindow(archOnlyDoc.RootElement));
    }

    [Fact]
    public void OllamaShowParser_ParsesAllowsBooleanFalseAccurately()
    {
        using var gptOssDoc = JsonDocument.Parse("""
            {
              "thinking": { "values": ["low", "medium", "high"], "default": "medium" }
            }
            """);
        var gptOss = OllamaShowParser.ParseThinkingCapability(gptOssDoc.RootElement);
        Assert.True(gptOss.SupportsThinking);
        Assert.False(gptOss.AllowsBooleanFalse);
        Assert.Equal(["low", "medium", "high"], gptOss.StringLevels);

        using var falseAllowedDoc = JsonDocument.Parse("""
            {
              "thinking": { "values": [false, "low", "high"], "default": "low" }
            }
            """);
        var falseAllowed = OllamaShowParser.ParseThinkingCapability(falseAllowedDoc.RootElement);
        Assert.True(falseAllowed.SupportsThinking);
        Assert.True(falseAllowed.AllowsBooleanFalse);

        using var boolFalseStringDoc = JsonDocument.Parse("""
            {
              "thinking": { "values": ["false", "true"] }
            }
            """);
        var boolToggle = OllamaShowParser.ParseThinkingCapability(boolFalseStringDoc.RootElement);
        Assert.True(boolToggle.SupportsThinking);
        Assert.True(boolToggle.SupportsBooleanOnly);
        Assert.True(boolToggle.AllowsBooleanFalse);
    }

    [Fact]
    public async Task StandaloneOllamaGatewayService_CapsArchitecturalContextAndHonorsLiveCeiling_WhileRouterRemainsUncapped()
    {
        var handler = new DelegateHandler(req =>
        {
            var body = req.RequestUri!.AbsolutePath.EndsWith("/api/show", StringComparison.OrdinalIgnoreCase)
                ? """
                  {
                    "model_info": { "qwen3.context_length": 262144 }
                  }
                  """
                : "{}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        var standaloneOptions = new MutableEndpointOptionsMonitor(new LlmEndpointOptions
        {
            Endpoint = "http://localhost:11434",
            ContextWindowTokens = 32_768
        });
        var standaloneCache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var standalone = new OllamaGatewayService(
            new HttpClient(handler),
            standaloneOptions,
            standaloneCache,
            NullLogger<OllamaGatewayService>.Instance);

        // First probe discovers 262,144 architectural length, capped to 32,768 ceiling
        Assert.Equal(32_768, await standalone.ResolveContextWindowAsync("qwen3-coder:30b"));

        // Live ceiling increase reflects immediately without wiping cache
        standaloneOptions.CurrentValue = new LlmEndpointOptions
        {
            Endpoint = "http://localhost:11434",
            ContextWindowTokens = 65_536
        };
        Assert.Equal(65_536, await standalone.ResolveContextWindowAsync("qwen3-coder:30b"));

        // Raising ceiling above architectural length never exceeds *.context_length
        standaloneOptions.CurrentValue = new LlmEndpointOptions
        {
            Endpoint = "http://localhost:11434",
            ContextWindowTokens = 524_288
        };
        Assert.Equal(262_144, await standalone.ResolveContextWindowAsync("qwen3-coder:30b"));

        // Router gateway remains uncapped even if ContextWindowTokens is lower
        var routerOptions = new StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions
        {
            Endpoint = "http://localhost:11434",
            ContextWindowTokens = 32_768
        });
        var routerCache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var router = new OllamaRouterGatewayService(
            new HttpClient(handler),
            routerOptions,
            routerCache,
            NullLogger<OllamaRouterGatewayService>.Instance);
        Assert.Equal(262_144, await router.ResolveContextWindowAsync("qwen3-coder:30b"));
    }

    [Fact]
    public async Task StandaloneOllamaGatewayAndCatalog_PreserveExplicitModelfileNumCtxAboveCeiling_AndCapArchitecturalInCatalog()
    {
        var handler = new DelegateHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "models": [
                            { "name": "arch-only:latest", "size": 1000 },
                            { "name": "modelfile-pinned:latest", "size": 1000 }
                          ]
                        }
                        """, Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/api/show", StringComparison.OrdinalIgnoreCase))
            {
                var reqText = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var json = reqText.Contains("modelfile-pinned", StringComparison.OrdinalIgnoreCase)
                    ? """{"parameters":"num_ctx 65536","model_info":{"qwen3.context_length":131072}}"""
                    : """{"parameters":"temperature 0.2","model_info":{"qwen3.context_length":262144}}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });

        var options = new StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions
        {
            Endpoint = "http://localhost:11434",
            ContextWindowTokens = 32_768
        });
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var catalog = new OllamaModelCatalogService(
            new HttpClient(handler),
            options,
            new OllamaDefaultModelSelector(),
            cache,
            NullLogger<OllamaModelCatalogService>.Instance);

        var models = await catalog.GetAvailableModelsAsync();
        Assert.Equal(32_768, models.Single(m => m.ModelId == "arch-only:latest").ContextWindowTokens);
        Assert.Equal(65_536, models.Single(m => m.ModelId == "modelfile-pinned:latest").ContextWindowTokens);

        var gateway = new OllamaGatewayService(
            new HttpClient(handler),
            options,
            new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions())),
            NullLogger<OllamaGatewayService>.Instance);
        Assert.Equal(65_536, await gateway.ResolveContextWindowAsync("modelfile-pinned:latest"));
    }

    [Fact]
    public async Task OllamaModelPreloadService_EmitsOptionsNumCtxOnlyWhenContextIntentIsPositive()
    {
        var capturedBodies = new List<string>();
        var handler = new DelegateHandler(req =>
        {
            capturedBodies.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var opsMock = new Mock<IOperationsControlService>();
        opsMock.SetupGet(o => o.IsPaused).Returns(false);
        var service = new OllamaModelPreloadService(
            new HttpClient(handler),
            opsMock.Object,
            Mock.Of<IAgentActivityStreamer>(),
            Mock.Of<IOperationsTelemetryService>(),
            new StaticOptionsMonitor<LlmEndpointOptions>(new LlmEndpointOptions { Endpoint = "http://localhost:11434" }),
            NullLogger<OllamaModelPreloadService>.Instance);

        await service.PreloadModelAsync("qwen3:32b", new ModelPreloadOptions(ContextIntentTokens: 32_768));
        await service.PreloadModelAsync("qwen3:32b", new ModelPreloadOptions(ContextIntentTokens: null));

        Assert.Equal(2, capturedBodies.Count);

        using var docWithCtx = JsonDocument.Parse(capturedBodies[0]);
        Assert.True(docWithCtx.RootElement.TryGetProperty("options", out var optionsEl));
        Assert.Equal(32_768, optionsEl.GetProperty("num_ctx").GetInt32());

        using var docWithoutCtx = JsonDocument.Parse(capturedBodies[1]);
        Assert.False(docWithoutCtx.RootElement.TryGetProperty("options", out _));
    }

    [Fact]
    public async Task LlmPreloadContextIntentResolver_AlignsStandaloneWithTurn1EffectiveNumCtx_AndKeepsRouterFallback()
    {
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ResolveContextWindowAsync("qwen3:32b", It.IsAny<CancellationToken>())).ReturnsAsync(32_768);

        var standaloneOptions = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            ContextWindowTokens = 32_768,
            DefaultModelId = "qwen3:32b"
        });
        var standaloneResolver = new LlmPreloadContextIntentResolver(
            gatewayMock.Object,
            standaloneOptions,
            NullLogger<LlmPreloadContextIntentResolver>.Instance);

        Assert.Equal(32_768, await standaloneResolver.ResolveContextIntentTokensAsync("qwen3:32b", null, 49_152));
        Assert.Equal(65_536, await standaloneResolver.ResolveContextIntentTokensAsync("qwen3:32b", 65_536, 49_152));

        var routerOptions = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OllamaRouter,
            DefaultModelId = "qwen3:32b"
        });
        var routerResolver = new LlmPreloadContextIntentResolver(
            gatewayMock.Object,
            routerOptions,
            NullLogger<LlmPreloadContextIntentResolver>.Instance);

        Assert.Equal(49_152, await routerResolver.ResolveContextIntentTokensAsync("qwen3:32b", null, 49_152));
    }

    [Fact]
    public async Task OpenAiCompatibleModelCatalogService_CachesResolvedBaseUrl_AndReturnsEmptyWhenProbeFails()
    {
        bool failProbe = false;
        var handler = new DelegateHandler(req =>
        {
            if (failProbe)
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            if (!req.RequestUri!.AbsolutePath.EndsWith("/api/v1/models", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"openai/gpt-4o","context_length":128000}]}""", Encoding.UTF8, "application/json")
            };
        });

        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "openai/gpt-4o", ContextWindowTokens = 64_000 }]
            }
        };
        var allowlistCache = new OpenAiModelAllowlistCache();
        var secretStore = new Mock<IApiKeySecretStore>();
        secretStore.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>())).Returns("sk-test");

        var catalog = new OpenAiCompatibleModelCatalogService(
            new HttpClient(handler),
            new StaticOptionsMonitor<LlmProviderOptions>(options),
            allowlistCache,
            new OpenAiDefaultModelSelector(),
            secretStore.Object,
            new StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
            NullLogger<OpenAiCompatibleModelCatalogService>.Instance);

        var okModels = await catalog.GetAvailableModelsAsync();
        Assert.Single(okModels);
        Assert.Equal("https://openrouter.ai/api/v1", allowlistCache.GetResolvedBaseUrl("https://openrouter.ai"));

        failProbe = true;
        var offlineModels = await catalog.GetAvailableModelsAsync();
        Assert.Empty(offlineModels);
    }

    [Fact]
    public async Task OpenAiCompatibleGatewayService_CachesReadinessViaMemoryCache_InvalidatesOnCall_AndPrefersAllowedModelsInResolveContextWindow()
    {
        int probeCount = 0;
        var handler = new DelegateHandler(_ =>
        {
            Interlocked.Increment(ref probeCount);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "data": [
                        { "id": "cheaper/unallowed", "context_length": 200000, "pricing": { "prompt": "0.0000001", "completion": "0.0000001" } },
                        { "id": "allowed/model-a", "context_length": 65536, "pricing": { "prompt": "0.000001", "completion": "0.000001" } }
                      ]
                    }
                    """, Encoding.UTF8, "application/json")
            };
        });

        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "allowed/model-a", ContextWindowTokens = 48_000 }]
            }
        };
        var allowlistCache = new OpenAiModelAllowlistCache();
        allowlistCache.SetDiscoveredModels([
            new AvailableModelInfo("cheaper/unallowed", "Cheap", 200_000, ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0.1m, CompletionCostPerMillion: 0.1m)
        ]);
        var secretStore = new Mock<IApiKeySecretStore>();
        secretStore.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>())).Returns("sk-test");
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());

        var gateway = new OpenAiCompatibleGatewayService(
            new HttpClient(handler),
            new StaticOptionsMonitor<LlmProviderOptions>(options),
            allowlistCache,
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            secretStore.Object,
            new StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
            memoryCache,
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var status1 = await gateway.GetGatewayStatusAsync();
        var status2 = await gateway.GetGatewayStatusAsync();
        Assert.True(status1.IsConnected);
        Assert.True(status2.IsConnected);
        Assert.Equal(1, probeCount);

        OpenAiCompatibleGatewayService.InvalidateReadinessCache(memoryCache);
        var status3 = await gateway.GetGatewayStatusAsync();
        Assert.True(status3.IsConnected);
        Assert.Equal(2, probeCount);

        // Auto context window resolution respects non-empty AllowedModels (48_000) ahead of cheaper _allowlistCache entry (200_000)
        var resolvedCtx = await gateway.ResolveContextWindowAsync(string.Empty);
        Assert.Equal(48_000, resolvedCtx);
    }

    [Fact]
    public async Task OpenAiEndpointProbeService_RespectsTriStateSupportsReasoningWhenFilteringAllowedModels()
    {
        var handler = new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {
                  "data": [
                    { "id": "m/auto-reasoning", "supported_parameters": ["reasoning"] },
                    { "id": "m/forced-on", "supported_parameters": [] },
                    { "id": "m/explicit-off", "supported_parameters": ["reasoning"] }
                  ]
                }
                """, Encoding.UTF8, "application/json")
        });
        var allowed = new List<OpenAiAllowedModel>
        {
            new() { ModelId = "m/auto-reasoning", SupportsReasoning = null },
            new() { ModelId = "m/forced-on", SupportsReasoning = true },
            new() { ModelId = "m/explicit-off", SupportsReasoning = false }
        };

        var probeService = new OpenAiEndpointProbeService(
            new HttpClient(handler),
            Mock.Of<IApiKeySecretStore>(),
            new StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await probeService.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1",
            ApiKeyOverride: "sk-test",
            AllowedModels: allowed));

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.VerifiedModels);
        Assert.True(result.VerifiedModels!.Single(m => m.ModelId == "m/auto-reasoning").SupportsReasoning);
        Assert.True(result.VerifiedModels!.Single(m => m.ModelId == "m/forced-on").SupportsReasoning);
        Assert.False(result.VerifiedModels!.Single(m => m.ModelId == "m/explicit-off").SupportsReasoning);
    }

    [Fact]
    public async Task StandaloneOllamaCatalogWarmup_PreservesArchitecturalMetadataForLiveGatewayCeilingUpdates()
    {
        int showCount = 0;
        var handler = new DelegateHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/tags", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"models":[{"name":"arch-only:latest","size":1000}]}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/api/show", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref showCount);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"model_info":{"qwen3.context_length":262144}}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });

        var options = new MutableEndpointOptionsMonitor(new LlmEndpointOptions
        {
            Endpoint = "http://localhost:11434",
            ContextWindowTokens = 32_768
        });
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var catalog = new OllamaModelCatalogService(
            new HttpClient(handler),
            options,
            new OllamaDefaultModelSelector(),
            cache,
            NullLogger<OllamaModelCatalogService>.Instance);

        var models = await catalog.GetAvailableModelsAsync();
        Assert.Equal(32_768, Assert.Single(models).ContextWindowTokens);
        Assert.Equal(1, showCount);

        var gateway = new OllamaGatewayService(
            new HttpClient(handler),
            options,
            cache,
            NullLogger<OllamaGatewayService>.Instance);

        // Live option increase re-evaluates architectural cap from cache without re-probing /api/show
        options.CurrentValue = new LlmEndpointOptions { Endpoint = "http://localhost:11434", ContextWindowTokens = 65_536 };
        Assert.Equal(65_536, await gateway.ResolveContextWindowAsync("arch-only:latest"));
        Assert.Equal(1, showCount);
    }

    [Fact]
    public async Task OpenAiCompatibleGatewayService_ConcurrentGetGatewayStatusAndInvalidateReadinessCache_NeverThrowsObjectDisposed()
    {
        var handler = new DelegateHandler(async (_, ct) =>
        {
            await Task.Delay(5, ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"openai/gpt-4o","context_length":128000}]}""", Encoding.UTF8, "application/json")
            };
        });

        var options = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        });
        var secretStore = new Mock<IApiKeySecretStore>();
        secretStore.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>())).Returns("sk-test");
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());

        var gateway = new OpenAiCompatibleGatewayService(
            new HttpClient(handler),
            options,
            new OpenAiModelAllowlistCache(),
            new OpenAiDefaultModelSelector(),
            new OpenAiSessionUsageStore(TimeProvider.System),
            secretStore.Object,
            new StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
            memoryCache,
            NullLogger<OpenAiCompatibleGatewayService>.Instance);

        var probeTasks = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 5; i++)
            {
                var status = await gateway.GetGatewayStatusAsync();
                Assert.True(status.IsConnected);
            }
        }));

        var invalidateTask = Task.Run(async () =>
        {
            for (int i = 0; i < 30; i++)
            {
                OpenAiCompatibleGatewayService.InvalidateReadinessCache(memoryCache);
                await Task.Yield();
            }
        });

        await Task.WhenAll(probeTasks.Append(invalidateTask));
    }
}
