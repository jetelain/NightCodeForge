using System.Net;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Streaming;
using Pmad.AI.OpenAI;
using Xunit;

namespace NightCodeForge.Agents.Tests;

public class LlmChatClientFactoryRoutingTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static readonly LlmProviderOptions Options = new() { Endpoint = "http://localhost:11434", ModelId = "m:1" };

    private static T Create<T>(Func<IOptions<LlmProviderOptions>, ILoggerFactoryShim, T> _) => throw new NotSupportedException();

    private interface ILoggerFactoryShim { }

    private static OllamaChatClientDependencies CreateOllamaDependencies() => new(
        new OllamaDefaultModelSelector(),
        new Mock<IOllamaModelCatalogWarmupCoordinator>().Object);

    private static OllamaRouterChatClientFactory RouterFactory() => new(
        new StaticOptionsMonitor<LlmProviderOptions>(Options), NullLoggerFactory.Instance,
        new Mock<IOperationsTelemetryService>().Object, new Mock<IOperationsControlService>().Object,
        TimeProvider.System, Microsoft.Extensions.Options.Options.Create(new LlmRetryPolicyOptions()),
        new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()), NoOpMachineRoutingOverrideProvider.Instance,
        new StaticOptionsMonitor<SecurityOptions>(new SecurityOptions()),
        CreateOllamaDependencies());

    private static StandaloneOllamaChatClientFactory StandaloneFactory() => new(
        new StaticOptionsMonitor<LlmProviderOptions>(Options), NullLoggerFactory.Instance,
        new Mock<IOperationsTelemetryService>().Object, new Mock<IOperationsControlService>().Object,
        TimeProvider.System, Microsoft.Extensions.Options.Options.Create(new LlmRetryPolicyOptions()),
        new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()), NoOpMachineRoutingOverrideProvider.Instance,
        CreateOllamaDependencies());

    private static HttpRequestMessage Capture(Action<HttpClient> configure, OllamaRoutingTarget target, string? sessionId, bool router)
    {
        using var client = new HttpClient();
        if (router)
        {
            OllamaRoutingHeaders.Apply(client, target, sessionId);
        }
        configure(client);
        var message = new HttpRequestMessage();
        foreach (var header in client.DefaultRequestHeaders)
        {
            message.Headers.Add(header.Key, header.Value);
        }
        return message;
    }

    [Fact]
    public void RoutingHeaders_Apply_SetsTargetAndSession()
    {
        var request = Capture(_ => { }, OllamaRoutingTarget.Local, "ncf-task1-stage", router: true);

        Assert.Equal("Local", request.Headers.GetValues(OllamaRoutingHeaders.Target).Single());
        Assert.Equal("ncf-task1-stage", request.Headers.GetValues(OllamaRoutingHeaders.SessionId).Single());
        Assert.Equal(OllamaRoutingHeaders.DefaultAgentIdValue, request.Headers.GetValues(OllamaRoutingHeaders.AgentId).Single());
    }

    [Fact]
    public void RoutingHeaders_Apply_AutoWithoutSession_SetsNoHeader()
    {
        var request = Capture(_ => { }, OllamaRoutingTarget.Auto, null, router: true);

        Assert.False(request.Headers.Contains(OllamaRoutingHeaders.Target));
        Assert.False(request.Headers.Contains(OllamaRoutingHeaders.SessionId));
        Assert.False(request.Headers.Contains(OllamaRoutingHeaders.AgentId));
    }

    [Fact]
    public async Task OllamaChatClientFactory_WithRouterConfigure_SendsSessionHeaderOnTheWire()
    {
        var handler = new CaptureHandler();
        var raw = OllamaChatClientFactory.CreateOllama(
            Options, "m:1", NullLogger.Instance, TimeProvider.System, new RetryPolicyOptions(), OllamaRoutingTarget.Remote, handler,
            http => OllamaRoutingHeaders.Apply(http, OllamaRoutingTarget.Remote, "sess-42"));

        try { await raw.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]); } catch (Exception) { /* empty body is irrelevant: only the request is inspected */ }

        Assert.NotNull(handler.Request);
        Assert.Equal("sess-42", handler.Request!.Headers.GetValues(OllamaRoutingHeaders.SessionId).Single());
        Assert.Equal("Remote", handler.Request.Headers.GetValues(OllamaRoutingHeaders.Target).Single());
    }

    [Fact]
    public async Task StandaloneFactory_SendsNoRouterHeaders()
    {
        var handler = new CaptureHandler();
        var raw = OllamaChatClientFactory.CreateOllama(
            Options, "m:1", NullLogger.Instance, TimeProvider.System, new RetryPolicyOptions(), OllamaRoutingTarget.Remote, handler,
            _ => { });

        try { await raw.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]); } catch (Exception) { /* empty body is irrelevant: only the request is inspected */ }

        Assert.NotNull(handler.Request);
        Assert.False(handler.Request!.Headers.Contains(OllamaRoutingHeaders.SessionId));
        Assert.False(handler.Request.Headers.Contains(OllamaRoutingHeaders.Target));
    }

    [Fact]
    public void Factories_CacheSessionLessClients_ButNotSessionBoundOnes()
    {
        using var factory = RouterFactory();

        Assert.Same(factory.CreateClient("m:1"), factory.CreateClient("m:1"));
        Assert.NotSame(
            factory.CreateClient("m:1", OllamaRoutingTarget.Auto, "s1"),
            factory.CreateClient("m:1", OllamaRoutingTarget.Auto, "s1"));
        Assert.NotSame(factory.CreateClient("m:1"), factory.CreateClient("m:1", OllamaRoutingTarget.Auto, "s1"));
    }

    [Fact]
    public void StandaloneFactory_CreatesClientsWithSession_WithoutFailing()
    {
        using var factory = StandaloneFactory();
        Assert.NotNull(factory.CreateClient("m:1", OllamaRoutingTarget.Cloud, "s1"));
    }

    [Fact]
    public void OllamaFactories_DoNotWrapWithOpenAiReasoningNormalization()
    {
        using var routerFactory = RouterFactory();
        using var standaloneFactory = StandaloneFactory();

        Assert.Null(routerFactory.CreateClient("m:1").GetService<OpenAiReasoningNormalizationChatClient>());
        Assert.Null(routerFactory.CreateClient("m:1", OllamaRoutingTarget.Auto, "s1").GetService<OpenAiReasoningNormalizationChatClient>());
        Assert.Null(standaloneFactory.CreateClient("m:1").GetService<OpenAiReasoningNormalizationChatClient>());
        Assert.Null(standaloneFactory.CreateClient("m:1", OllamaRoutingTarget.Auto, "s1").GetService<OpenAiReasoningNormalizationChatClient>());
    }

    [Fact]
    public void LlmSessionIds_ForStage_IsStablePerTaskAndStage()
    {
        Assert.Equal(LlmSessionIds.ForStage(7, "implement"), LlmSessionIds.ForStage(7, "implement"));
        Assert.NotEqual(LlmSessionIds.ForStage(7, "implement"), LlmSessionIds.ForStage(8, "implement"));
        Assert.NotEqual(LlmSessionIds.ForStage(7, "implement"), LlmSessionIds.ForStage(7, "review"));
        Assert.Throws<ArgumentException>(() => LlmSessionIds.ForStage(7, " "));
    }

    [Fact]
    public void OllamaRouterFactory_WhenAirGappedModeEnabled_BlocksCloudRoutingTargetAndInvalidatesCacheOnChange()
    {
        var securityMonitor = new MutableSecurityOptionsMonitor(new SecurityOptions { AirGappedMode = false });
        using var factory = new OllamaRouterChatClientFactory(
            new StaticOptionsMonitor<LlmProviderOptions>(Options), NullLoggerFactory.Instance,
            new Mock<IOperationsTelemetryService>().Object, new Mock<IOperationsControlService>().Object,
            TimeProvider.System, Microsoft.Extensions.Options.Options.Create(new LlmRetryPolicyOptions()),
            new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()), NoOpMachineRoutingOverrideProvider.Instance,
            securityMonitor,
            CreateOllamaDependencies());

        // Warm cloud client while air-gap is off
        var cloudBefore = factory.CreateClient("m:1", OllamaRoutingTarget.Cloud);
        Assert.NotNull(cloudBefore);

        // Enable air-gapped mode dynamically -> Cloud must throw and cached Cloud client must not be returned
        securityMonitor.TriggerChange(new SecurityOptions { AirGappedMode = true });

        Assert.Throws<AirGappedOperationException>(() => factory.CreateClient("m:1", OllamaRoutingTarget.Cloud));
        Assert.Throws<AirGappedOperationException>(() => factory.CreateClient("m:1", OllamaRoutingTarget.Cloud, "ncf-task1-impl"));
        Assert.NotNull(factory.CreateClient("m:1", OllamaRoutingTarget.Auto));
        Assert.NotNull(factory.CreateClient("m:1", OllamaRoutingTarget.Local));
        Assert.NotNull(factory.CreateClient("m:1", OllamaRoutingTarget.Remote));
    }

    [Fact]
    public void LlmChatClientFactoryBase_CreateClient_InvokesValidateBeforeCreateClientOnlyOnce()
    {
        using var factory = new CountingValidationFactory();
        var client = factory.CreateClient("m:1", OllamaRoutingTarget.Auto);

        Assert.NotNull(client);
        Assert.Equal(1, factory.SingleArgValidationCalls);
        Assert.Equal(1, factory.TwoArgValidationCalls);
    }

    private sealed class CountingValidationFactory() : LlmChatClientFactoryBase(
        new StaticOptionsMonitor<LlmProviderOptions>(Options),
        NullLoggerFactory.Instance,
        new Mock<IOperationsTelemetryService>().Object,
        new Mock<IOperationsControlService>().Object,
        TimeProvider.System,
        Microsoft.Extensions.Options.Options.Create(new LlmRetryPolicyOptions()),
        new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()),
        NoOpMachineRoutingOverrideProvider.Instance)
    {
        public int SingleArgValidationCalls { get; private set; }
        public int TwoArgValidationCalls { get; private set; }

        protected override void ValidateBeforeCreateClient(LlmProviderOptions options)
        {
            SingleArgValidationCalls++;
        }

        protected override void ValidateBeforeCreateClient(LlmProviderOptions options, OllamaRoutingTarget effectiveRoutingTarget)
        {
            TwoArgValidationCalls++;
            base.ValidateBeforeCreateClient(options, effectiveRoutingTarget);
        }

        protected override IChatClient CreateRawChatClient(
            LlmProviderOptions options,
            string effectiveModel,
            OllamaRoutingTarget routingTarget,
            string? sessionId,
            SocketsHttpHandler socketsHandler) =>
            new Mock<IChatClient>().Object;
    }

    private sealed class MutableSecurityOptionsMonitor(SecurityOptions initialValue) : IOptionsMonitor<SecurityOptions>
    {
        private Action<SecurityOptions, string?>? _listener;
        public SecurityOptions CurrentValue { get; set; } = initialValue;
        public SecurityOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SecurityOptions, string?> listener)
        {
            _listener += listener;
            return new Subscription(() => _listener -= listener);
        }
        public void TriggerChange(SecurityOptions next)
        {
            CurrentValue = next;
            _listener?.Invoke(next, Microsoft.Extensions.Options.Options.DefaultName);
        }
        private sealed class Subscription(Action onDispose) : IDisposable { public void Dispose() => onDispose(); }
    }
}
