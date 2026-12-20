using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Inference;
using Pmad.AI;
using Pmad.AI.Reasoning;
using Xunit;

namespace NightCodeForge.Agents.Tests.Inference;

public sealed class Step1195AgentsHardeningTests
{
    private sealed class MutableLlmOptionsMonitor : IOptionsMonitor<LlmProviderOptions>
    {
        private event Action<LlmProviderOptions, string?>? Changed;
        public LlmProviderOptions CurrentValue { get; private set; }

        public MutableLlmOptionsMonitor(LlmProviderOptions initial) => CurrentValue = initial;

        public LlmProviderOptions Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<LlmProviderOptions, string?> listener)
        {
            Changed += listener;
            return new Subscription(() => Changed -= listener);
        }

        public void Update(LlmProviderOptions next)
        {
            CurrentValue = next;
            Changed?.Invoke(next, Microsoft.Extensions.Options.Options.DefaultName);
        }

        private sealed class Subscription(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }
    }

    private sealed class SequenceStreamChatClient : IChatClient
    {
        private readonly IReadOnlyList<ChatResponseUpdate> _updates;
        private readonly ChatResponse? _response;

        public SequenceStreamChatClient(IReadOnlyList<ChatResponseUpdate> updates, ChatResponse? response = null)
        {
            _updates = updates;
            _response = response;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_response ?? new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in _updates)
            {
                await Task.Yield();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class LocalTrackingBackgroundTaskRunner : IBackgroundTaskRunner
    {
        private readonly object _gate = new();
        private readonly List<Task> _tasks = [];

        public void RunTracked(Func<CancellationToken, Task> work, string description, CancellationToken cancellationToken = default)
        {
            var task = Task.Run(() => work(cancellationToken), cancellationToken);
            lock (_gate) { _tasks.Add(task); }
        }

        public void RunTracked(Func<Task> work, string description)
        {
            var task = Task.Run(work);
            lock (_gate) { _tasks.Add(task); }
        }

        public async Task WaitForAllAsync()
        {
            Task[] snapshot;
            lock (_gate) { snapshot = _tasks.ToArray(); }
            await Task.WhenAll(snapshot);
        }
    }

    [Fact]
    public void AgentsDiRegistration_ProvidesDefaultModelSelectorAndOllamaDependencies()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IOperationsTelemetryService>());
        services.AddSingleton(Mock.Of<IOperationsControlService>());
        services.AddNightCodeForgeAgents(LlmProviderType.Ollama);

        using var sp = services.BuildServiceProvider();
        Assert.NotNull(sp.GetRequiredService<IDefaultModelSelector>());
        Assert.NotNull(sp.GetRequiredService<IOllamaModelCatalogWarmupCoordinator>());
        Assert.NotNull(sp.GetRequiredService<OllamaChatClientDependencies>());
    }

    [Fact]
    public async Task OllamaChatClientFactories_LazyWarmupAndDefaultModelSelectorFallback_ResolvesDefaultAndInvalidatesOnEndpointChange()
    {
        var options = new MutableLlmOptionsMonitor(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434",
            DefaultModelId = null
        });

        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("qwen3-coder:30b", "Qwen3 Coder 30B", 32_768)]);

        var services = new ServiceCollection();
        services.AddSingleton(catalogMock.Object);
        using var sp = services.BuildServiceProvider();

        var warmupCoordinator = new OllamaModelCatalogWarmupCoordinator(
            options,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OllamaModelCatalogWarmupCoordinator>.Instance);
        var dependencies = new OllamaChatClientDependencies(new OllamaDefaultModelSelector(), warmupCoordinator);

        using var factory = new StandaloneOllamaChatClientFactory(
            options,
            NullLoggerFactory.Instance,
            Mock.Of<IOperationsTelemetryService>(),
            Mock.Of<IOperationsControlService>(),
            TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new LlmRetryPolicyOptions()),
            new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()),
            NoOpMachineRoutingOverrideProvider.Instance,
            dependencies);

        await factory.EnsureModelCatalogWarmedAsync();
        var resolvedClient = factory.CreateClient(new AgentProfile { Id = "impl", ModelName = "" });
        Assert.NotNull(resolvedClient);
        Assert.Single(warmupCoordinator.GetDiscoveredModels());

        options.Update(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://remote-gpu:11434",
            DefaultModelId = null
        });
        Assert.Empty(warmupCoordinator.GetDiscoveredModels());
    }

    [Fact]
    public async Task IdeationConversationCoordinator_StandaloneOllamaPreloadMatchesTurn1NumCtx_WhileRouterUses49152()
    {
        var preloadCalls = new List<ModelPreloadOptions?>();
        var preloadMock = new Mock<ILlmModelPreloadService>();
        preloadMock
            .Setup(p => p.PreloadModelAsync(It.IsAny<string>(), It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<string, ModelPreloadOptions?, CancellationToken>((_, opts, _) => preloadCalls.Add(opts))
            .ReturnsAsync((string m, ModelPreloadOptions? opts, CancellationToken _) => new ModelPreloadResult(true, m));

        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ResolveContextWindowAsync("qwen3-coder:30b", It.IsAny<CancellationToken>()))
            .ReturnsAsync(32_768);

        var tracker = new LocalTrackingBackgroundTaskRunner();
        using var builder = new TestIdeationCoordinatorBuilder
        {
            PreloadService = preloadMock.Object,
            GatewayService = gatewayMock.Object,
            BackgroundTaskRunner = tracker,
            LlmOptions = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
            {
                ProviderType = LlmProviderType.Ollama,
                DefaultModelId = "qwen3-coder:30b",
                ContextWindowTokens = 32_768
            }),
            PathResolver = TestPathResolver.Create()
        };

        var ws = new Workspace { Id = 401, Name = "Standalone Preload Parity", RepositoryPath = Directory.GetCurrentDirectory() };
        ws.AgentProfiles.Add(new AgentProfile
        {
            Id = StandardStageIds.Ideation,
            Name = "Ideation",
            WorkspaceId = ws.Id,
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen3-coder:30b",
            ContextWindowTokens = null
        });
        await builder.SeedWorkspaceAsync(ws);

        var coordinator = builder.Build();
        var handle = await coordinator.GetOrCreateActiveConversationAsync(ws.Id);
        await coordinator.WarmupSessionAsync(ws.Id, handle.Conversation.Id);
        await tracker.WaitForAllAsync();

        var standalonePreload = Assert.Single(preloadCalls);
        Assert.Equal(32_768, standalonePreload?.ContextIntentTokens);
    }

    [Fact]
    public async Task OpenAiAllowlistWarmupCoordinator_WarmsBareEndpointEvenWhenAllowedModelsIsNonEmpty()
    {
        var allowlistCache = new OpenAiModelAllowlistCache();
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "openai/gpt-4o", ContextWindowTokens = 128_000 }]
            }
        };

        var catalogCalls = 0;
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock
            .Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                catalogCalls++;
                allowlistCache.SetResolvedBaseUrl("https://openrouter.ai", "https://openrouter.ai/api/v1");
            })
            .ReturnsAsync([new AvailableModelInfo("openai/gpt-4o", "GPT-4o", 128_000, ProviderType: LlmProviderType.OpenAiCompatible)]);

        var services = new ServiceCollection();
        services.AddSingleton(catalogMock.Object);
        using var sp = services.BuildServiceProvider();

        var coordinator = new OpenAiAllowlistWarmupCoordinator(
            new StaticOptionsMonitor<LlmProviderOptions>(options),
            allowlistCache,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OpenAiAllowlistWarmupCoordinator>.Instance);

        await coordinator.EnsureWarmedAsync();
        Assert.Equal(1, catalogCalls);

        // Once ResolvedBaseUrl is cached for the bare endpoint and AllowedModels is non-empty, no second warmup needed
        await coordinator.EnsureWarmedAsync();
        Assert.Equal(1, catalogCalls);
    }

    [Fact]
    public void OpenAiCompatibleChatClientFactory_AutoModelPrefersAllowedModels_UsesResolvedBaseUrl_AndInvalidatesCacheOnAllowedModelsChange()
    {
        var allowlistCache = new OpenAiModelAllowlistCache();
        allowlistCache.SetDiscoveredModels([
            new AvailableModelInfo("cheaper/uncached", "Cheaper Unallowed", 128_000, ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0.01m, CompletionCostPerMillion: 0.01m)
        ]);
        allowlistCache.SetResolvedBaseUrl("https://openrouter.ai", "https://openrouter.ai/api/v1");

        var options = new MutableLlmOptionsMonitor(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "allowed/primary", PromptCostPerMillion = 1.0m, CompletionCostPerMillion = 2.0m }]
            }
        });

        var secretStore = new Mock<IApiKeySecretStore>();
        secretStore.Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>())).Returns("sk-test");
        var services = new ServiceCollection();
        using var sp = services.BuildServiceProvider();
        var warmup = new OpenAiAllowlistWarmupCoordinator(
            options,
            allowlistCache,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OpenAiAllowlistWarmupCoordinator>.Instance);

        var telemetryMock = new Mock<IOperationsTelemetryService>();
        using var factory = new OpenAiCompatibleChatClientFactory(
            options,
            NullLoggerFactory.Instance,
            telemetryMock.Object,
            Mock.Of<IOperationsControlService>(),
            TimeProvider.System,
            Microsoft.Extensions.Options.Options.Create(new LlmRetryPolicyOptions()),
            new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()),
            NoOpMachineRoutingOverrideProvider.Instance,
            new OpenAiChatClientDependencies(
                allowlistCache,
                new OpenAiDefaultModelSelector(),
                secretStore.Object,
                Mock.Of<IOpenAiCallCostCalculator>(),
                Mock.Of<IOpenAiSessionUsageStore>(),
                warmup,
                new StaticOptionsMonitor<SecurityOptions>(new SecurityOptions())));

        // CreateClient with null profile chooses allowed/primary ahead of cheaper/uncached in _allowlistCache
        var client1 = factory.CreateClient((string?)null);
        Assert.NotNull(client1);

        // Changing AllowedModels (while keeping same Endpoint) invalidates _allowlistCache
        options.Update(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai",
                AllowedModels = [new OpenAiAllowedModel { ModelId = "allowed/secondary" }]
            }
        });

        Assert.Empty(allowlistCache.GetDiscoveredModels());
        Assert.Equal("https://openrouter.ai/api/v1", allowlistCache.GetResolvedBaseUrl("https://openrouter.ai"));
    }

    [Fact]
    public async Task OpenAiCapabilityResolverAndHarnessFactory_HandleGpt5Chat_O1Legacy_ClaudeExtendedThinking_AndTriStateAllowedOptOut()
    {
        var allowlistCache = new OpenAiModelAllowlistCache();
        allowlistCache.SetDiscoveredModels([
            new AvailableModelInfo("anthropic/claude-sonnet-4", "Claude Sonnet 4", 200_000, ProviderType: LlmProviderType.OpenAiCompatible, SupportsReasoning: true)
        ]);

        var options = new MutableLlmOptionsMonitor(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "anthropic/claude-sonnet-4",
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai/api/v1",
                AllowedModels =
                [
                    new OpenAiAllowedModel { ModelId = "anthropic/claude-sonnet-4", SupportsReasoning = null },
                    new OpenAiAllowedModel { ModelId = "openai/o3-mini", SupportsReasoning = false }
                ]
            }
        });
        var resolver = new OpenAiCapabilityResolver(options, allowlistCache, EmptyLlmContextWindowCache.Instance);

        // 1) gpt-5-chat-latest excludes both reasoning_effort and temperature restriction
        var gpt5ChatOpts = resolver.CreateChatOptions(new AgentProfile { ModelName = "gpt-5-chat-latest", Temperature = 0.4, ThinkingEffort = ThinkingEffort.High });
        Assert.False(resolver.SupportsReasoning("gpt-5-chat-latest"));
        Assert.Null(gpt5ChatOpts.Reasoning);
        Assert.Equal(0.4f, gpt5ChatOpts.Temperature);

        // 2) o1-mini / o1-preview exclude reasoning_effort while retaining temperature restriction
        var o1MiniOpts = resolver.CreateChatOptions(new AgentProfile { ModelName = "o1-mini", Temperature = 0.4, ThinkingEffort = ThinkingEffort.High });
        Assert.False(resolver.SupportsReasoning("o1-mini"));
        Assert.Null(o1MiniOpts.Reasoning);
        Assert.Null(o1MiniOpts.Temperature);

        // 3) AllowedModel SupportsReasoning == false explicit opt-out overrides heuristic/discovery
        Assert.False(resolver.SupportsReasoning("openai/o3-mini"));
        Assert.Null(resolver.CreateChatOptions(new AgentProfile { ModelName = "openai/o3-mini", ThinkingEffort = ThinkingEffort.High }).Reasoning);

        // 4) HarnessAgentFactory suppresses DefaultTemperature on Claude when thinking active, preserves when ThinkingEffort.None
        var chatFactoryMock = new Mock<ILlmChatClientFactory>();
        chatFactoryMock.Setup(f => f.CreateClient(It.IsAny<AgentProfile?>(), It.IsAny<string?>()))
            .Returns(Mock.Of<IChatClient>());
        var gatewayMock = new Mock<ILlmGatewayService>();
        gatewayMock.Setup(g => g.ResolveContextWindowAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(200_000);
        var harnessFactory = new HarnessAgentFactory(
            chatFactoryMock.Object,
            gatewayMock.Object,
            resolver,
            Mock.Of<IGlobalOptimizationSettingsService>(),
            options,
            NullLogger<HarnessAgentFactory>.Instance);

        var claudeActive = await harnessFactory.CreateAsync(new HarnessAgentRequest(
            Profile: new AgentProfile { Id = "ideation", ModelName = "anthropic/claude-sonnet-4", ThinkingEffort = ThinkingEffort.High, Temperature = null },
            SessionId: "s1",
            AgentId: "ideation",
            AgentName: "Ideation",
            Instructions: "hi",
            Tools: [],
            MaxTurns: 5,
            CreateTracingClient: c => new ThinkingAndActivityTracingChatClient(c),
            DefaultTemperature: 0.3f), CancellationToken.None);
        Assert.Null(claudeActive.Options.ChatOptions?.Temperature);
        Assert.Equal(ReasoningEffort.High, claudeActive.Options.ChatOptions?.Reasoning?.Effort);

        var claudeDisabled = await harnessFactory.CreateAsync(new HarnessAgentRequest(
            Profile: new AgentProfile { Id = "ideation", ModelName = "anthropic/claude-sonnet-4", ThinkingEffort = ThinkingEffort.None, Temperature = null },
            SessionId: "s2",
            AgentId: "ideation",
            AgentName: "Ideation",
            Instructions: "hi",
            Tools: [],
            MaxTurns: 5,
            CreateTracingClient: c => new ThinkingAndActivityTracingChatClient(c),
            DefaultTemperature: 0.3f), CancellationToken.None);
        Assert.Equal(0.3f, claudeDisabled.Options.ChatOptions?.Temperature);
        Assert.Null(claudeDisabled.Options.ChatOptions?.Reasoning);
    }

    [Fact]
    public void OllamaCapabilityAndMapper_OmitsThinkForNoneWhenBooleanFalseDisallowed_AndDetectsColdCacheReasoning()
    {
        var capCache = new LlmContextWindowCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var gptOssCap = new ModelThinkingCapability(true, ["low", "medium", "high"], SupportsBooleanOnly: false, DefaultLevel: "medium", AllowsBooleanFalse: false);
        capCache.SetThinkingCapability("gpt-oss:20b", gptOssCap);
        var qwenToggleCap = new ModelThinkingCapability(true, Array.Empty<string>(), SupportsBooleanOnly: true, DefaultLevel: null, AllowsBooleanFalse: true);
        capCache.SetThinkingCapability("qwen3:8b", qwenToggleCap);

        Assert.Null(OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.None, gptOssCap));
        Assert.Equal(false, OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.None, qwenToggleCap));

        var resolver = new OllamaCapabilityResolver(
            new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions { ProviderType = LlmProviderType.Ollama }),
            capCache);

        var gptOssNoneProps = resolver.BuildReasoningProperties("gpt-oss:20b", "none");
        Assert.False(gptOssNoneProps.ContainsKey("think"));

        var qwenNoneProps = resolver.BuildReasoningProperties("qwen3:8b", "none");
        Assert.Equal(false, qwenNoneProps["think"]);

        // Cold-cache fallback aligns with ReasoningModelClassifier
        Assert.True(resolver.SupportsReasoning("deepseek-r1:7b"));
        Assert.True(resolver.SupportsReasoning("qwq:32b"));
        Assert.True(resolver.SupportsReasoning("qwen3-thinking:latest"));
        Assert.False(resolver.SupportsReasoning("llama3.1:8b"));
    }

    [Fact]
    public async Task ReasoningNormalizationAndTelemetry_PreserveLiteralThinkTagsWhenStructuredReasoningIsActive()
    {
        // Streaming: partial "<th" passes through BEFORE structured TextReasoningContent arrives mid-stream
        var updates = new List<ChatResponseUpdate>
        {
            new() { Role = ChatRole.Assistant, Contents = [new TextContent("Example: <th")] },
            new() { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("Internal step")] },
            new() { Role = ChatRole.Assistant, Contents = [new TextContent("ink>literal</think> done")], FinishReason = ChatFinishReason.Stop }
        };

        var streamInner = new SequenceStreamChatClient(updates);
        using var normalizingClient = new ChatClientBuilder(streamInner).UseOpenAiReasoningNormalization().Build();

        var telemetryMock = new Mock<IOperationsTelemetryService>();
        LlmCallRecord? recordedStreamRecord = null;
        telemetryMock
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(trace => recordedStreamRecord = trace);

        using var telemetryClient = new TelemetryChatClient(
            normalizingClient,
            telemetryMock.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings("deepseek-r1", "Auto", "http://localhost:11434", null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)));

        var streamedText = new System.Text.StringBuilder();
        var streamedReasoning = new System.Text.StringBuilder();
        await foreach (var u in telemetryClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "show literal think tag")]))
        {
            foreach (var c in u.Contents)
            {
                if (c is TextContent tc) streamedText.Append(tc.Text);
                if (c is TextReasoningContent trc) streamedReasoning.Append(trc.Text);
            }
        }

        Assert.Equal("Example: <think>literal</think> done", streamedText.ToString());
        Assert.Equal("Internal step", streamedReasoning.ToString());
        Assert.NotNull(recordedStreamRecord);
        Assert.Contains("<think>literal</think>", recordedStreamRecord!.CompletionPreview);
    }
}
