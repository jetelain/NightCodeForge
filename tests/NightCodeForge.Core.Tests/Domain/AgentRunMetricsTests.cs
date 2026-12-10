using NightCodeForge.Core.Domain;
using Xunit;

namespace NightCodeForge.Core.Tests;

public class AgentRunMetricsTests
{
    [Fact]
    public void Defaults_LeaveCachedInputTokensNull_AndPrefillAndInferenceDurationsZero()
    {
        var metrics = new AgentRunMetrics();

        Assert.Equal(0, metrics.DurationMs);
        Assert.Equal(0, metrics.PromptTokens);
        Assert.Equal(0, metrics.CompletionTokens);
        Assert.Equal(0, metrics.TotalTokens);
        Assert.Null(metrics.CachedInputTokens);
        Assert.Null(metrics.Cost);
        Assert.Null(metrics.ActualCloudCost);
        Assert.Null(metrics.ElectricityCost);
        Assert.Null(metrics.CloudSavings);
        Assert.Null(metrics.Currency);
        Assert.Equal(0, metrics.InferenceDurationMs);
        Assert.Equal(0, metrics.PrefillDurationMs);
    }

    [Fact]
    public void PositionalAndNamedConstruction_PreservesCompatibilityAndPropagatesPrefillDuration()
    {
        var positional = new AgentRunMetrics(1200, 300, 150, 450, 200, 0.01, 0.004, 0.006, 0.05, "$", 950, 420);
        Assert.Equal(950, positional.InferenceDurationMs);
        Assert.Equal(420, positional.PrefillDurationMs);
        Assert.Equal(200, positional.CachedInputTokens);

        var named = new AgentRunMetrics(
            DurationMs: 500,
            PromptTokens: 100,
            CompletionTokens: 25,
            TotalTokens: 125,
            CachedInputTokens: 64,
            InferenceDurationMs: 400,
            PrefillDurationMs: 180);
        Assert.Equal(64, named.CachedInputTokens);
        Assert.Equal(400, named.InferenceDurationMs);
        Assert.Equal(180, named.PrefillDurationMs);
    }
}
