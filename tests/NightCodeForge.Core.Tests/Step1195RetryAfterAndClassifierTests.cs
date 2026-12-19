using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Security;
using Pmad.AI.Reasoning;
using Xunit;

namespace NightCodeForge.Core.Tests;

public sealed class Step1195RetryAfterAndClassifierTests
{
    private sealed class VirtualTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.FromMinutes(1).Ticks;
        private DateTimeOffset _utcNow = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero)
            {
                _ticks += dueTime.Ticks;
                _utcNow = _utcNow.Add(dueTime);
            }

            return new ImmediateTimer(callback, state);
        }

        private sealed class ImmediateTimer : ITimer
        {
            public ImmediateTimer(TimerCallback callback, object? state) =>
                ThreadPool.UnsafeQueueUserWorkItem(_ => callback(state), null);

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class SequenceHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();
        public void Enqueue(HttpResponseMessage response) => _responses.Enqueue(response);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_responses.Dequeue());
        }
    }

    [Fact]
    public async Task TransientHttpErrorRetryHandler_HonorsRetryAfterAboveMaxDelay_AndClampsToMaxRetryAfterDelayAndRemainingDuration()
    {
        var timeProvider = new VirtualTimeProvider();
        var inner = new SequenceHandler();

        // 1) Retry-After: 45s (> MaxDelay 15s, <= MaxRetryAfterDelay 60s) -> honored at 45s
        var resp1 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        resp1.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
        inner.Enqueue(resp1);

        // 2) Retry-After: 86400s -> clamped to MaxRetryAfterDelay (60s), while remaining MaxRetryDuration is 110s - 45s = 65s
        var resp2 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        resp2.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(86_400));
        inner.Enqueue(resp2);

        // 3) Retry-After: 300s -> clamped to remaining MaxRetryDuration (110s - 45s - 60s = 5s)
        var resp3 = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        resp3.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(300));
        inner.Enqueue(resp3);

        inner.Enqueue(new HttpResponseMessage(HttpStatusCode.OK));

        var capturedDelays = new List<TimeSpan>();
        var options = new RetryPolicyOptions
        {
            MaxRetries = 5,
            BaseDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(15),
            MaxRetryAfterDelay = TimeSpan.FromSeconds(60),
            MaxRetryDuration = TimeSpan.FromSeconds(110),
            OnRetry = ctx => capturedDelays.Add(ctx.Delay)
        };

        using var handler = new TransientHttpErrorRetryHandler(inner, NullLogger.Instance, timeProvider, options);
        using var client = new HttpClient(handler);

        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/v1/chat"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, capturedDelays.Count);
        Assert.Equal(TimeSpan.FromSeconds(45), capturedDelays[0]);
        Assert.Equal(TimeSpan.FromSeconds(60), capturedDelays[1]);
        Assert.Equal(TimeSpan.FromSeconds(5), capturedDelays[2]);
    }

    [Theory]
    [InlineData("gpt-5-chat-latest", false, false)]
    [InlineData("openai/gpt-5-chat-latest", false, false)]
    [InlineData("gpt-5-chat", false, false)]
    [InlineData("o1-mini", false, true)]
    [InlineData("openai/o1-mini", false, true)]
    [InlineData("o1-preview", false, true)]
    [InlineData("openai/o1-preview", false, true)]
    [InlineData("o1", true, true)]
    [InlineData("o3-mini", true, true)]
    [InlineData("o4-mini", true, true)]
    [InlineData("gpt-5", true, true)]
    [InlineData("gpt-5-mini", true, true)]
    [InlineData("deepseek-r1", true, false)]
    public void ReasoningModelClassifier_AppliesStep1195ExclusionsAccurately(
        string modelId,
        bool expectedReasoning,
        bool expectedTempRestricted)
    {
        Assert.Equal(expectedReasoning, ReasoningModelClassifier.IsReasoningModelName(modelId));
        Assert.Equal(expectedTempRestricted, ReasoningModelClassifier.IsTemperatureRestrictedModelName(modelId));
    }

    [Theory]
    [InlineData("anthropic/claude-sonnet-4", true)]
    [InlineData("claude-3-7-sonnet", true)]
    [InlineData("gpt-4o", false)]
    public void ReasoningModelClassifier_DetectsAnthropicClaudeModels(string modelId, bool expected)
    {
        Assert.Equal(expected, ReasoningModelClassifier.IsAnthropicClaudeModelName(modelId));
    }

    [Theory]
    [InlineData("https://openrouter.ai", true)]
    [InlineData("http://localhost:1234", true)]
    [InlineData("http://127.0.0.1:8080/", true)]
    [InlineData("https://openrouter.ai/api/v1", false)]
    [InlineData("http://localhost:1234/v1", false)]
    [InlineData("https://example.com/custom/v1", false)]
    [InlineData("https://example.com/custom", true)]
    [InlineData("", false)]
    public void ApiKeyEndpointNormalizer_IsBareEndpoint_DistinguishesRootVsVersionedPaths(string endpoint, bool expectedBare)
    {
        Assert.Equal(expectedBare, ApiKeyEndpointNormalizer.IsBareEndpoint(endpoint));
    }

    [Fact]
    public void OpenAiModelAllowlistValidator_SelectAutoDefaultModelId_StrictlyPrefersAllowedModelsAheadOfDiscoveredCache()
    {
        var allowedModels = new List<OpenAiAllowedModel>
        {
            new() { ModelId = "allowed/model-expensive", PromptCostPerMillion = 10.0m, CompletionCostPerMillion = 20.0m },
            new() { ModelId = "allowed/model-cheaper", PromptCostPerMillion = 1.0m, CompletionCostPerMillion = 2.0m }
        };
        var discoveredCache = new StubAllowlistCache(
        [
            new AvailableModelInfo("unallowed/ultra-cheap", "Ultra Cheap", 128_000, ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0.01m, CompletionCostPerMillion: 0.02m)
        ]);
        var selector = new OpenAiDefaultModelSelector();

        var withAllowed = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { AllowedModels = allowedModels }
        };
        var selected = OpenAiModelAllowlistValidator.SelectAutoDefaultModelId(withAllowed, discoveredCache, selector);
        Assert.Equal("allowed/model-cheaper", selected);

        var withoutAllowed = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { AllowedModels = [] }
        };
        var fallbackSelected = OpenAiModelAllowlistValidator.SelectAutoDefaultModelId(withoutAllowed, discoveredCache, selector);
        Assert.Equal("unallowed/ultra-cheap", fallbackSelected);
    }

    private sealed class StubAllowlistCache(IReadOnlyList<AvailableModelInfo> models) : IOpenAiModelAllowlistCache
    {
        public bool IsModelAllowed(string modelId) => TryGetModel(modelId, out _);
        public IReadOnlyList<AvailableModelInfo> GetDiscoveredModels() => models;
        public void SetDiscoveredModels(IEnumerable<AvailableModelInfo> m) { }
        public bool TryGetModel(string modelId, out AvailableModelInfo? model)
        {
            model = models.FirstOrDefault(m => string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
            return model != null;
        }
        public void Clear() { }
    }
}
