using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Inference;
using Xunit;

namespace NightCodeForge.Agents.Tests.Inference;

public class OpenAiCapabilityResolverTests
{
    private static OpenAiCapabilityResolver CreateResolver(LlmProviderOptions options) =>
        new(new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(options), new OpenAiModelAllowlistCache(), EmptyLlmContextWindowCache.Instance);

    [Fact]
    public void Constructor_WhenOptionsNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new OpenAiCapabilityResolver(null!, new OpenAiModelAllowlistCache(), EmptyLlmContextWindowCache.Instance));
    }

    [Fact]
    public void ResolveReasoningEffort_WhenXhigh_NormalizesToHigh()
    {
        var options = new LlmProviderOptions();
        var resolver = CreateResolver(options);

        var effort = resolver.ResolveReasoningEffort("o3-mini", "xhigh");

        Assert.Equal("high", effort);
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    public void ResolveReasoningEffort_PreservesStandardOpenAiEfforts(string requested, string expected)
    {
        var options = new LlmProviderOptions();
        var resolver = CreateResolver(options);

        var effort = resolver.ResolveReasoningEffort("o1", requested);

        Assert.Equal(expected, effort);
    }

    [Fact]
    public void ResolveReasoningEffort_WhenEmpty_DefaultsToHighOrConfigured()
    {
        var optionsWithLow = new LlmProviderOptions { ReasoningEffort = "low" };
        var resolverLow = CreateResolver(optionsWithLow);
        Assert.Equal("low", resolverLow.ResolveReasoningEffort("gpt-4o", null));

        var optionsDefault = new LlmProviderOptions { ReasoningEffort = null };
        var resolverDefault = CreateResolver(optionsDefault);
        Assert.Equal("high", resolverDefault.ResolveReasoningEffort("gpt-4o", null));
    }

    [Fact]
    public void ResolveReasoningEffort_WhenProfileMapsToXhigh_NormalizesToHigh()
    {
        var options = new LlmProviderOptions();
        options.ModelProfiles["custom-reasoner"] = new ModelCapabilityProfile
        {
            EffortMap = new Dictionary<string, string>
            {
                ["maximum"] = "xhigh"
            }
        };
        var resolver = CreateResolver(options);

        var effort = resolver.ResolveReasoningEffort("custom-reasoner", "maximum");

        Assert.Equal("high", effort);
    }

    [Fact]
    public void BuildReasoningProperties_ReturnsEmptyWithoutLegacyReasoningEffortOrThinkFlag()
    {
        var options = new LlmProviderOptions { ReasoningEffort = "medium" };
        var resolver = CreateResolver(options);

        var props = resolver.BuildReasoningProperties("o1-preview");

        Assert.Empty(props);
        Assert.False(props.ContainsKey("reasoning_effort"));
        Assert.False(props.ContainsKey("think"), "OpenAI-compatible endpoints must not emit Ollama 'think' flag.");
    }

    [Fact]
    public void CreateChatOptions_WithReasoningProfile_PopulatesReasoningAndSuppressesTemperature()
    {
        var options = new LlmProviderOptions { DefaultModelId = "gpt-4o" };
        var resolver = CreateResolver(options);

        var profile = new AgentProfile
        {
            ModelName = "o3-mini",
            Temperature = 0.7,
            ThinkingEffort = ThinkingEffort.High
        };

        var chatOptions = resolver.CreateChatOptions(profile);

        Assert.Equal("o3-mini", chatOptions.ModelId);
        Assert.Null(chatOptions.Temperature);
        Assert.Equal(ReasoningEffort.High, chatOptions.Reasoning?.Effort);
        Assert.Null(chatOptions.AdditionalProperties);
    }

    [Fact]
    public void CreateChatOptions_WhenThinkingEffortNone_SuppressesReasoningOptions()
    {
        var options = new LlmProviderOptions { DefaultModelId = "gpt-4o" };
        var resolver = CreateResolver(options);

        var profile = new AgentProfile
        {
            ModelName = "gpt-4o",
            Temperature = 0.5,
            ThinkingEffort = ThinkingEffort.None
        };

        var chatOptions = resolver.CreateChatOptions(profile);

        Assert.Equal("gpt-4o", chatOptions.ModelId);
        Assert.Equal(0.5f, chatOptions.Temperature);
        Assert.Null(chatOptions.Reasoning);
        Assert.Null(chatOptions.AdditionalProperties);
    }

    [Theory]
    [InlineData(ThinkingEffort.Low, ReasoningEffort.Low)]
    [InlineData(ThinkingEffort.Medium, ReasoningEffort.Medium)]
    [InlineData(ThinkingEffort.High, ReasoningEffort.High)]
    [InlineData(ThinkingEffort.CustomBudget, ReasoningEffort.High)]
    public void CreateChatOptions_WithVariousThinkingEfforts_MapsToChatOptionsReasoningCorrectly(ThinkingEffort effort, ReasoningEffort expectedEffort)
    {
        var options = new LlmProviderOptions();
        var resolver = CreateResolver(options);

        var profile = new AgentProfile
        {
            ModelName = "o3-mini",
            ThinkingEffort = effort
        };

        var chatOptions = resolver.CreateChatOptions(profile);

        Assert.Equal(expectedEffort, chatOptions.Reasoning?.Effort);
        Assert.Null(chatOptions.AdditionalProperties);
    }

    [Fact]
    public void CreateChatOptions_WhenProfileNull_FallsBackToDefaultModelAndGatesReasoningOnCapability()
    {
        var nonReasoningOptions = new LlmProviderOptions
        {
            DefaultModelId = "gpt-4o-mini",
            ReasoningEffort = "low"
        };
        var nonReasoningResolver = CreateResolver(nonReasoningOptions);

        var nonReasoningChatOptions = nonReasoningResolver.CreateChatOptions(null);

        Assert.Equal("gpt-4o-mini", nonReasoningChatOptions.ModelId);
        Assert.Null(nonReasoningChatOptions.Temperature);
        Assert.Null(nonReasoningChatOptions.Reasoning);
        Assert.Null(nonReasoningChatOptions.AdditionalProperties);

        var reasoningOptions = new LlmProviderOptions
        {
            DefaultModelId = "o4-mini",
            ReasoningEffort = "low"
        };
        var reasoningResolver = CreateResolver(reasoningOptions);

        var reasoningChatOptions = reasoningResolver.CreateChatOptions(null);

        Assert.Equal("o4-mini", reasoningChatOptions.ModelId);
        Assert.Null(reasoningChatOptions.Temperature);
        Assert.Equal(ReasoningEffort.Low, reasoningChatOptions.Reasoning?.Effort);
        Assert.Null(reasoningChatOptions.AdditionalProperties);
    }

    [Fact]
    public void ResolveReasoningEffort_WhenMinimal_NormalizesToLow()
    {
        var options = new LlmProviderOptions();
        var resolver = CreateResolver(options);

        var effort = resolver.ResolveReasoningEffort("o3-mini", "minimal");

        Assert.Equal("low", effort);
    }

    [Fact]
    public void CreateChatOptions_NeverSetsMaxOutputTokens_RegardlessOfConfigOrProfile()
    {
        var options = new LlmProviderOptions
        {
            OpenAiCompatible = new()
            {
                AllowedModels =
                [
                    new OpenAiAllowedModel { ModelId = "allowed-model" }
                ]
            },
            ModelProfiles = new Dictionary<string, ModelCapabilityProfile>(StringComparer.OrdinalIgnoreCase)
            {
                ["profile-model"] = new() { DefaultEffort = "medium" }
            }
        };

        var resolver = CreateResolver(options);

        Assert.Null(resolver.CreateChatOptions(new AgentProfile { ModelName = "unknown-model" }).MaxOutputTokens);
        Assert.Null(resolver.CreateChatOptions(new AgentProfile { ModelName = "allowed-model" }).MaxOutputTokens);
        Assert.Null(resolver.CreateChatOptions(new AgentProfile { ModelName = "profile-model" }).MaxOutputTokens);
        Assert.Null(resolver.CreateChatOptions(null, "allowed-model").MaxOutputTokens);
    }

    [Theory]
    [InlineData("gpt-4o")]
    [InlineData("gpt-4.1")]
    [InlineData("deepseek-chat")]
    [InlineData("scenario4")]
    public void CreateChatOptions_NonReasoningModels_DoNotEmitReasoningAndPreserveTemperature(string modelId)
    {
        var options = new LlmProviderOptions { DefaultModelId = modelId };
        var resolver = CreateResolver(options);

        var chatOptions = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = modelId,
            Temperature = 0.4,
            ThinkingEffort = ThinkingEffort.High
        });

        Assert.Equal(0.4f, chatOptions.Temperature);
        Assert.Null(chatOptions.Reasoning);
        Assert.Null(chatOptions.AdditionalProperties);
    }

    [Fact]
    public void CreateChatOptions_WhenCachedModelSupportsReasoning_PopulatesReasoningAndPreservesTemperatureForNonRestrictedModels()
    {
        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("custom/reasoning-alpha", "Alpha", SupportsReasoning: true),
            new AvailableModelInfo("custom/standard-beta", "Beta", SupportsReasoning: false),
            new AvailableModelInfo("openai/o3-mini", "o3-mini", SupportsReasoning: true)
        ]);

        var options = new LlmProviderOptions { ReasoningEffort = "xhigh" };
        var resolver = new OpenAiCapabilityResolver(new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(options), cache, EmptyLlmContextWindowCache.Instance);

        var reasoningOpts = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = "custom/reasoning-alpha",
            Temperature = 0.7,
            ThinkingEffort = ThinkingEffort.High
        });
        Assert.Equal(0.7f, reasoningOpts.Temperature);
        Assert.Equal(ReasoningEffort.High, reasoningOpts.Reasoning?.Effort);

        var restrictedOpts = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = "openai/o3-mini",
            Temperature = 0.7,
            ThinkingEffort = ThinkingEffort.High
        });
        Assert.Null(restrictedOpts.Temperature);
        Assert.Equal(ReasoningEffort.High, restrictedOpts.Reasoning?.Effort);

        var nonReasoningOpts = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = "custom/standard-beta",
            Temperature = 0.7,
            ThinkingEffort = ThinkingEffort.High
        });
        Assert.Equal(0.7f, nonReasoningOpts.Temperature);
        Assert.Null(nonReasoningOpts.Reasoning);
    }

    [Fact]
    public void CreateChatOptions_WhenProfileExplicitlyAllowsTemperature_PreservesTemperatureEvenOnReasoningModel()
    {
        var options = new LlmProviderOptions();
        options.ModelProfiles["deepseek-r1"] = new ModelCapabilityProfile
        {
            SupportsReasoning = true,
            SupportsTemperature = true
        };
        var resolver = CreateResolver(options);

        var chatOptions = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = "deepseek/deepseek-r1",
            Temperature = 0.6,
            ThinkingEffort = ThinkingEffort.Medium
        });

        Assert.Equal(0.6f, chatOptions.Temperature);
        Assert.Equal(ReasoningEffort.Medium, chatOptions.Reasoning?.Effort);
    }

    [Theory]
    [InlineData("deepseek/deepseek-r1", true, false)]
    [InlineData("qwen/qwen3-235b-a22b-thinking-2507", true, false)]
    [InlineData("google/gemini-2.5-pro", true, false)]
    [InlineData("anthropic/claude-sonnet-4", true, true)]
    [InlineData("gpt-4o", false, false)]
    [InlineData("gpt-5-chat-latest", false, false)]
    [InlineData("o1-mini", false, true)]
    [InlineData("o1-preview", false, true)]
    [InlineData("o3-mini", true, true)]
    [InlineData("o4-mini", true, true)]
    [InlineData("gpt-5", true, true)]
    public void ShouldSuppressTemperature_RestrictsOnlyOpenAiStrictReasoningFamilies(
        string modelId,
        bool expectedSupportsReasoning,
        bool expectedSuppressTemperature)
    {
        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("google/gemini-2.5-pro", "Gemini 2.5 Pro", SupportsReasoning: true),
            new AvailableModelInfo("anthropic/claude-sonnet-4", "Claude Sonnet 4", SupportsReasoning: true)
        ]);

        var options = new LlmProviderOptions { DefaultModelId = modelId };
        var resolver = new OpenAiCapabilityResolver(
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(options),
            cache,
            EmptyLlmContextWindowCache.Instance);

        var chatOptions = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = modelId,
            Temperature = 0.5,
            ThinkingEffort = ThinkingEffort.High
        });

        Assert.Equal(expectedSupportsReasoning, resolver.SupportsReasoning(modelId));
        Assert.Equal(expectedSuppressTemperature, resolver.ShouldSuppressTemperature(modelId, ThinkingEffort.High));
        if (expectedSuppressTemperature)
        {
            Assert.Null(chatOptions.Temperature);
        }
        else
        {
            Assert.Equal(0.5f, chatOptions.Temperature);
        }

        if (expectedSupportsReasoning)
        {
            Assert.Equal(ReasoningEffort.High, chatOptions.Reasoning?.Effort);
        }
        else
        {
            Assert.Null(chatOptions.Reasoning);
        }
    }
}

