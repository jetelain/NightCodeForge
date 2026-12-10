using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using Xunit;

namespace NightCodeForge.Core.Tests.Inference;

public sealed class OpenAiCallCostCalculatorTests
{
    private sealed class MutableOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public MutableOptionsMonitor(T currentValue) => CurrentValue = currentValue;

        public T CurrentValue { get; set; }
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class StubAllowlistCache : IOpenAiModelAllowlistCache
    {
        private readonly Dictionary<string, AvailableModelInfo> _models = new(StringComparer.OrdinalIgnoreCase);

        public StubAllowlistCache(params AvailableModelInfo[] models)
        {
            foreach (var model in models)
            {
                _models[model.ModelId] = model;
            }
        }

        public bool IsModelAllowed(string modelId) => _models.ContainsKey(modelId);
        public bool TryGetModel(string modelId, out AvailableModelInfo? modelInfo) => _models.TryGetValue(modelId, out modelInfo);
        public void SetDiscoveredModels(IEnumerable<AvailableModelInfo> discoveredModels)
        {
            _models.Clear();
            foreach (var model in discoveredModels)
            {
                _models[model.ModelId] = model;
            }
        }
        public IReadOnlyList<AvailableModelInfo> GetDiscoveredModels() => _models.Values.ToList();
    }

    [Fact]
    public void ComputeCostUsd_ComputesUncachedCachedAndCompletionCostAccurately()
    {
        var cache = new StubAllowlistCache(
            new AvailableModelInfo(
                ModelId: "anthropic/claude-sonnet-4",
                DisplayName: "Claude Sonnet 4",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 3.00m,
                CompletionCostPerMillion: 15.00m,
                CachedInputCostPerMillion: 0.30m));
        var monitor = new MutableOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions());
        var calculator = new OpenAiCallCostCalculator(monitor, cache);

        // 1,000,000 total prompt tokens with 400,000 cached => 600,000 uncached ($1.80) + 400,000 cached ($0.12)
        // + 200,000 completion ($3.00) = $4.92
        var cost = calculator.ComputeCostUsd(
            "anthropic/claude-sonnet-4",
            promptTokens: 1_000_000,
            cachedInputTokens: 400_000,
            completionTokens: 200_000);

        Assert.Equal(4.92m, cost);
    }

    [Fact]
    public void ComputeCostUsd_WhenCachedInputCostNull_FallsBackToPromptRate()
    {
        var cache = new StubAllowlistCache(
            new AvailableModelInfo(
                ModelId: "openai/gpt-4o",
                DisplayName: "GPT-4o",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 2.50m,
                CompletionCostPerMillion: 10.00m,
                CachedInputCostPerMillion: null));
        var calculator = new OpenAiCallCostCalculator(new MutableOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions()), cache);

        // All 1,000,000 prompt tokens billed at prompt rate $2.50 + 500,000 completion at $5.00 = $7.50
        var cost = calculator.ComputeCostUsd("openai/gpt-4o", 1_000_000, 600_000, 500_000);

        Assert.Equal(7.50m, cost);
    }

    [Fact]
    public void ComputeCostUsd_ClampsCachedTokensExceedingPromptTokens()
    {
        var cache = new StubAllowlistCache(
            new AvailableModelInfo(
                ModelId: "deepseek/deepseek-chat",
                DisplayName: "DeepSeek Chat",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 1.00m,
                CompletionCostPerMillion: 2.00m,
                CachedInputCostPerMillion: 0.10m));
        var calculator = new OpenAiCallCostCalculator(new MutableOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions()), cache);

        // cachedInputTokens (500,000) > promptTokens (200,000) => clamped to 200,000 cached, 0 uncached => $0.02
        var cost = calculator.ComputeCostUsd("deepseek/deepseek-chat", 200_000, 500_000, 0);

        Assert.Equal(0.02m, cost);
    }

    [Fact]
    public void ComputeCostUsd_UsesLiveOptionsMonitorOverrides_AndInheritsDiscoveredRatesWhenNull()
    {
        var cache = new StubAllowlistCache(
            new AvailableModelInfo(
                ModelId: "qwen/qwen3-coder",
                DisplayName: "Qwen3 Coder",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 1.00m,
                CompletionCostPerMillion: 4.00m,
                CachedInputCostPerMillion: 0.25m));

        var initialOptions = new LlmProviderOptions
        {
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                AllowedModels =
                [
                    new OpenAiAllowedModel
                    {
                        ModelId = "qwen/qwen3-coder",
                        ContextWindowTokens = 65536,
                        PromptCostPerMillion = null,
                        CompletionCostPerMillion = null,
                        CachedInputCostPerMillion = null
                    }
                ]
            }
        };
        var monitor = new MutableOptionsMonitor<LlmProviderOptions>(initialOptions);
        var calculator = new OpenAiCallCostCalculator(monitor, cache);

        // Manual context-only entry inherits discovered pricing: 500k uncached ($0.50) + 500k cached ($0.125) + 0 comp = $0.625
        Assert.Equal(0.625m, calculator.ComputeCostUsd("qwen/qwen3-coder", 1_000_000, 500_000, 0));

        // Update AllowedModels pricing live via IOptionsMonitor without recreating calculator
        monitor.CurrentValue = new LlmProviderOptions
        {
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                AllowedModels =
                [
                    new OpenAiAllowedModel
                    {
                        ModelId = "QWEN/QWEN3-CODER",
                        PromptCostPerMillion = 2.00m,
                        CompletionCostPerMillion = 8.00m,
                        CachedInputCostPerMillion = 0.50m
                    }
                ]
            }
        };

        // 500k uncached ($1.00) + 500k cached ($0.25) + 250k completion ($2.00) = $3.25
        Assert.Equal(3.25m, calculator.ComputeCostUsd("qwen/qwen3-coder", 1_000_000, 500_000, 250_000));
    }

    [Fact]
    public void ComputeCostUsd_PrefersProviderReportedCost_AndReturnsNullWhenUnpriced()
    {
        var cache = new StubAllowlistCache(
            new AvailableModelInfo(
                ModelId: "priced/model",
                DisplayName: "Priced",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 10.00m,
                CompletionCostPerMillion: 20.00m,
                CachedInputCostPerMillion: 1.00m));
        var calculator = new OpenAiCallCostCalculator(new MutableOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions()), cache);

        // Provider-reported cost overrides catalog formula (even for an unpriced model or zero cost)
        Assert.Equal(0.0123m, calculator.ComputeCostUsd("priced/model", 1_000_000, 0, 500_000, providerReportedCostUsd: 0.0123m));
        Assert.Equal(0m, calculator.ComputeCostUsd("unpriced/model", 1000, 0, 100, providerReportedCostUsd: 0m));

        // Unpriced model without provider-reported cost returns null (no synthetic zero cost)
        Assert.Null(calculator.ComputeCostUsd("unpriced/model", 1000, 200, 500));
        Assert.Null(calculator.ComputeCostUsd(null, 1000, 200, 500));
    }

    [Fact]
    public void ComputeCostUsd_ExtremeRatesAndLargeTokenCounts_DoNotThrowOverflowException()
    {
        var cache = new StubAllowlistCache(
            new AvailableModelInfo(
                ModelId: "overflow/rate",
                DisplayName: "Overflow",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 1e25m,
                CompletionCostPerMillion: decimal.MaxValue,
                CachedInputCostPerMillion: 1e25m),
            new AvailableModelInfo(
                ModelId: "valid/high-volume",
                DisplayName: "High Volume",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 100m,
                CompletionCostPerMillion: 200m,
                CachedInputCostPerMillion: 25m));
        var calculator = new OpenAiCallCostCalculator(new MutableOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions()), cache);

        // Extreme out-of-range rates are sanitized away instead of throwing OverflowException
        Assert.Null(calculator.ComputeCostUsd("overflow/rate", 1_000_000_000, 0, 500_000_000));

        // Large realistic token counts compute accurately without intermediate multiplication overflow
        // 40M uncached ($4,000) + 60M cached ($1,500) + 50M completion ($10,000) = $15,500
        Assert.Equal(15_500m, calculator.ComputeCostUsd("valid/high-volume", 100_000_000, 60_000_000, 50_000_000));
    }

    [Fact]
    public void ComputeCostUsd_OutOfRangeProviderReportedCost_FallsBackToCatalogPricingOrNull()
    {
        var cache = new StubAllowlistCache(
            new AvailableModelInfo(
                ModelId: "anthropic/claude-sonnet-4",
                DisplayName: "Claude Sonnet 4",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 3.00m,
                CompletionCostPerMillion: 15.00m,
                CachedInputCostPerMillion: 0.30m));
        var calculator = new OpenAiCallCostCalculator(new MutableOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions()), cache);

        Assert.Equal(
            4.92m,
            calculator.ComputeCostUsd(
                "anthropic/claude-sonnet-4",
                promptTokens: 1_000_000,
                cachedInputTokens: 400_000,
                completionTokens: 200_000,
                providerReportedCostUsd: decimal.MaxValue));

        Assert.Equal(
            4.92m,
            calculator.ComputeCostUsd(
                "anthropic/claude-sonnet-4",
                promptTokens: 1_000_000,
                cachedInputTokens: 400_000,
                completionTokens: 200_000,
                providerReportedCostUsd: OpenAiCallCostCalculator.MaxSafeCallCostUsd + 1m));

        Assert.Null(
            calculator.ComputeCostUsd(
                "unpriced/model",
                promptTokens: 1_000,
                cachedInputTokens: 0,
                completionTokens: 100,
                providerReportedCostUsd: decimal.MaxValue));
    }
}
