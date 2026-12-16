using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Compaction;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Infrastructure.Inference;
using OllamaSharp;
using OllamaSharp.Models;
using Xunit;

namespace NightCodeForge.Agents.Tests.Inference;

public class HarnessAgentFactoryStep1193Tests
{
    private static HarnessAgentRequest CreateRequest(AgentProfile profile) =>
        new(
            profile,
            "session-1193",
            "agent-1193",
            "Agent 1193",
            "instructions",
            new List<AITool>(),
            MaxTurns: 10,
            CreateTracingClient: c => new ThinkingAndActivityTracingChatClient(c));

    [Fact]
    public async Task CreateAsync_WhenGatewayDiscoveryReturnsZero_FallsBackToLlmProviderOptionsInsteadOf4096()
    {
        var gateway = new Mock<ILlmGatewayService>();
        gateway.Setup(g => g.ResolveContextWindowAsync("llama3.3:70b", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        var llmOptions = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            ContextWindowTokens = 65536
        });

        var factory = new HarnessAgentFactory(
            new TestCrucibleHarnessBuilder.TestSingleChatClientFactory(new Mock<IChatClient>().Object),
            gateway.Object,
            new OllamaCapabilityResolver(llmOptions, EmptyLlmContextWindowCache.Instance),
            new Mock<IGlobalOptimizationSettingsService>().Object,
            llmOptions,
            NullLogger<HarnessAgentFactory>.Instance);

        var setup = await factory.CreateAsync(
            CreateRequest(new AgentProfile { Id = "impl", ModelName = "llama3.3:70b" }),
            CancellationToken.None);

        var piStrategy = Assert.IsType<PiStyleCrucibleCompactionStrategy>(setup.Options.CompactionStrategy);
        Assert.Equal(65536, piStrategy.Options.ContextWindowTokens);
        Assert.Equal("LlmProviderOptions (appsettings.json)", piStrategy.Options.ResolutionSource);
        Assert.Equal(65536, piStrategy.Options.NumCtx);
        Assert.Equal(LlmProviderType.Ollama, piStrategy.Options.ProviderType);
        Assert.NotNull(setup.Options.ChatOptions?.AdditionalProperties);
        Assert.Equal(65536, setup.Options.ChatOptions.AdditionalProperties[OllamaOption.NumCtx.Name]);
    }

    [Fact]
    public async Task CreateAsync_ResolvesContextWindowBeforeCreateChatOptions_AndInjectsNumCtxForStandaloneOllama()
    {
        var callSequence = new List<string>();
        var gateway = new Mock<ILlmGatewayService>();
        gateway.Setup(g => g.ResolveContextWindowAsync("qwen3:32b", It.IsAny<CancellationToken>()))
            .Callback(() => callSequence.Add("ResolveContextWindowAsync"))
            .ReturnsAsync(131072);

        var capabilityResolver = new Mock<ILlmCapabilityResolver>();
        capabilityResolver.Setup(r => r.CreateChatOptions(It.IsAny<AgentProfile?>(), It.IsAny<string?>()))
            .Callback(() => callSequence.Add("CreateChatOptions"))
            .Returns(new ChatOptions { ModelId = "qwen3:32b" });
        capabilityResolver.Setup(r => r.SupportsReasoning("qwen3:32b")).Returns(true);
        capabilityResolver.Setup(r => r.SupportsThinking("qwen3:32b")).Returns(true);

        var llmOptions = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            ContextWindowTokens = 32768
        });

        var factory = new HarnessAgentFactory(
            new TestCrucibleHarnessBuilder.TestSingleChatClientFactory(new Mock<IChatClient>().Object),
            gateway.Object,
            capabilityResolver.Object,
            new Mock<IGlobalOptimizationSettingsService>().Object,
            llmOptions,
            NullLogger<HarnessAgentFactory>.Instance);

        var setup = await factory.CreateAsync(
            CreateRequest(new AgentProfile { Id = "impl", ModelName = "qwen3:32b" }),
            CancellationToken.None);

        Assert.Equal(["ResolveContextWindowAsync", "CreateChatOptions"], callSequence);
        Assert.Equal(131072, setup.Options.ChatOptions?.AdditionalProperties?[OllamaOption.NumCtx.Name]);

        var piStrategy = Assert.IsType<PiStyleCrucibleCompactionStrategy>(setup.Options.CompactionStrategy);
        Assert.Equal(131072, piStrategy.Options.NumCtx);
        Assert.True(piStrategy.Options.SupportsReasoning);
        Assert.True(piStrategy.Options.SupportsThinking);
    }

    [Theory]
    [InlineData(LlmProviderType.OpenAiCompatible, 65536, false)]
    [InlineData(LlmProviderType.OllamaRouter, null, false)]
    [InlineData(LlmProviderType.OllamaRouter, 65536, true)]
    public async Task CreateAsync_InjectsNumCtxOnlyForStandaloneOllamaOrExplicitOllamaRouterProfile(
        LlmProviderType providerType,
        int? profileContextTokens,
        bool expectNumCtx)
    {
        var gateway = new Mock<ILlmGatewayService>();
        gateway.Setup(g => g.ResolveContextWindowAsync("model-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(131072);

        var llmOptions = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = providerType,
            ContextWindowTokens = 32768
        });

        ILlmCapabilityResolver resolver = providerType == LlmProviderType.OpenAiCompatible
            ? new OpenAiCapabilityResolver(llmOptions, new OpenAiModelAllowlistCache(), EmptyLlmContextWindowCache.Instance)
            : new OllamaCapabilityResolver(llmOptions, EmptyLlmContextWindowCache.Instance);

        var factory = new HarnessAgentFactory(
            new TestCrucibleHarnessBuilder.TestSingleChatClientFactory(new Mock<IChatClient>().Object),
            gateway.Object,
            resolver,
            new Mock<IGlobalOptimizationSettingsService>().Object,
            llmOptions,
            NullLogger<HarnessAgentFactory>.Instance);

        var setup = await factory.CreateAsync(
            CreateRequest(new AgentProfile
            {
                Id = "impl",
                ModelName = "model-x",
                ContextWindowTokens = profileContextTokens
            }),
            CancellationToken.None);

        var hasNumCtx = setup.Options.ChatOptions?.AdditionalProperties?.ContainsKey(OllamaOption.NumCtx.Name) == true;
        Assert.Equal(expectNumCtx, hasNumCtx);

        var piStrategy = Assert.IsType<PiStyleCrucibleCompactionStrategy>(setup.Options.CompactionStrategy);
        if (expectNumCtx)
        {
            Assert.Equal(profileContextTokens, piStrategy.Options.NumCtx);
        }
        else
        {
            Assert.Null(piStrategy.Options.NumCtx);
        }
    }

    [Fact]
    public async Task OllamaSharp_SerializesInjectedNumCtxOptionOntoApiChatPayload()
    {
        string? capturedBody = null;
        var handler = new CaptureHandler(async req =>
        {
            capturedBody = req.Content != null ? await req.Content.ReadAsStringAsync() : null;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"model":"qwen3:32b","message":{"role":"assistant","content":"ok"},"done":true}""", Encoding.UTF8)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return response;
        });

        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434",
            DefaultModelId = "qwen3:32b",
            ContextWindowTokens = 65536
        };

        using var chatClient = OllamaChatClientFactory.CreateOllama(
            options,
            "qwen3:32b",
            NullLogger.Instance,
            TimeProvider.System,
            new RetryPolicyOptions(),
            OllamaRoutingTarget.Auto,
            handler,
            _ => { });

        var chatOptions = new ChatOptions { ModelId = "qwen3:32b" };
        chatOptions.AddOllamaOption(OllamaOption.NumCtx, 65536);

        await chatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], chatOptions);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.True(doc.RootElement.TryGetProperty("options", out var optsProp));
        Assert.True(optsProp.TryGetProperty("num_ctx", out var numCtxProp));
        Assert.Equal(65536, numCtxProp.GetInt32());
    }

    [Fact]
    public async Task OllamaSharp_SerializesThinkAndNumCtxTogetherOntoApiChatPayload()
    {
        string? capturedBody = null;
        var handler = new CaptureHandler(async req =>
        {
            capturedBody = req.Content != null ? await req.Content.ReadAsStringAsync() : null;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"model":"Qwen3.8-27b","message":{"role":"assistant","content":"ok"},"done":true}""", Encoding.UTF8)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return response;
        });

        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://localhost:11434",
            DefaultModelId = "Qwen3.8-27b",
            ContextWindowTokens = 65536
        };

        using var chatClient = OllamaChatClientFactory.CreateOllama(
            options,
            "Qwen3.8-27b",
            NullLogger.Instance,
            TimeProvider.System,
            new RetryPolicyOptions(),
            OllamaRoutingTarget.Auto,
            handler,
            _ => { });

        var chatOptions = new ChatOptions
        {
            ModelId = "Qwen3.8-27b",
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["think"] = "xhigh"
            }
        };
        chatOptions.AddOllamaOption(OllamaOption.NumCtx, 65536);

        await chatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], chatOptions);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.True(doc.RootElement.TryGetProperty("think", out var thinkProp));
        Assert.Equal("xhigh", thinkProp.GetString());
        Assert.True(doc.RootElement.TryGetProperty("options", out var optsProp));
        Assert.True(optsProp.TryGetProperty("num_ctx", out var numCtxProp));
        Assert.Equal(65536, numCtxProp.GetInt32());
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            onSend(request);
    }
}
