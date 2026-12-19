using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Inference;
using Pmad.AI.Reasoning;
using Xunit;

namespace NightCodeForge.Agents.Tests.Inference;

public class OllamaCapabilityResolverTests
{
    private static OllamaCapabilityResolver CreateResolver(LlmProviderOptions? options = null, ILlmContextWindowCache? cache = null) =>
        new(new StaticOptionsMonitor<LlmProviderOptions>(options ?? new LlmProviderOptions()), cache ?? EmptyLlmContextWindowCache.Instance);

    [Fact]
    public void Constructor_WhenOptionsNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new OllamaCapabilityResolver(null!, EmptyLlmContextWindowCache.Instance));
    }

    [Fact]
    public void Constructor_WhenCacheNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new OllamaCapabilityResolver(new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions()), null!));
    }

    [Theory]
    [InlineData("Qwen3.8-27b")]
    [InlineData("qwen3.8-27b")]
    [InlineData("Qwen3.8-27B:latest")]
    [InlineData("qwen-3.8-27b")]
    public void ResolveReasoningEffort_ForQwen38_MapsHighToXhigh(string modelId)
    {
        var resolver = CreateResolver(new LlmProviderOptions());

        // When "high" is requested, Qwen 3.8 profile EffortMap explicitly maps it to "xhigh"
        var resolved = resolver.ResolveReasoningEffort(modelId, "high");

        Assert.Equal("xhigh", resolved);
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("xhigh", "xhigh")]
    public void ResolveReasoningEffort_ForQwen38_PreservesSupportedEfforts(string requested, string expected)
    {
        var resolver = CreateResolver(new LlmProviderOptions());

        var resolved = resolver.ResolveReasoningEffort("Qwen3.8-27b", requested);

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void ResolveReasoningEffort_ForQwen38_WhenEffortNullOrEmpty_DefaultsToXhigh()
    {
        var options = new LlmProviderOptions { ReasoningEffort = null };
        var resolver = CreateResolver(options);

        var resolved = resolver.ResolveReasoningEffort("Qwen3.8-27b", null);

        // Qwen 3.8 default effort in profile is "xhigh"
        Assert.Equal("xhigh", resolved);
    }

    [Fact]
    public void ResolveReasoningEffort_ForQwen38_WhenUnsupportedEffortRequested_FindsClosestRank()
    {
        var resolver = CreateResolver(new LlmProviderOptions());

        // "minimal" is rank 0. Supported in Qwen3.8 are low (1), medium (2), xhigh (4). Closest is "low".
        var resolved = resolver.ResolveReasoningEffort("Qwen3.8-27b", "minimal");

        Assert.Equal("low", resolved);
    }

    [Fact]
    public void ResolveReasoningEffort_WhenModelHasNoProfile_UsesRequestedOrOptionsEffort()
    {
        var options = new LlmProviderOptions { ReasoningEffort = "low" };
        var resolver = CreateResolver(options);

        var resolvedExplicit = resolver.ResolveReasoningEffort("llama3.3:70b", "medium");
        Assert.Equal("medium", resolvedExplicit);

        var resolvedDefault = resolver.ResolveReasoningEffort("llama3.3:70b", null);
        Assert.Equal("low", resolvedDefault);
    }

    [Fact]
    public void BuildReasoningProperties_ForQwen38_IncludesThinkTrueAndMappedReasoningEffort()
    {
        var resolver = CreateResolver(new LlmProviderOptions());

        var props = resolver.BuildReasoningProperties("Qwen3.8-27b", "high");

        Assert.True(props.ContainsKey("think"));
        Assert.Equal("xhigh", props["think"]);
    }

    [Fact]
    public void CreateChatOptions_WithAgentProfileAndQwen38_SetsExpectedChatOptions()
    {
        var options = new LlmProviderOptions { DefaultModelId = "Qwen3.8-27b" };
        var resolver = CreateResolver(options);

        var profile = new AgentProfile
        {
            ModelName = "Qwen3.8-27b",
            Temperature = 0.6,
            ThinkingEffort = ThinkingEffort.High
        };

        var chatOptions = resolver.CreateChatOptions(profile);

        Assert.Equal("Qwen3.8-27b", chatOptions.ModelId);
        Assert.Equal(0.6f, chatOptions.Temperature);
        Assert.NotNull(chatOptions.AdditionalProperties);
        Assert.Equal("xhigh", chatOptions.AdditionalProperties["think"]);
    }

    [Fact]
    public void CreateChatOptions_WhenThinkingEffortNone_DisablesThinkAndSuppressesReasoningEffort()
    {
        var options = new LlmProviderOptions { DefaultModelId = "Qwen3.8-27b" };
        var resolver = CreateResolver(options);

        var profile = new AgentProfile
        {
            ModelName = "Qwen3.8-27b",
            Temperature = 0.2,
            ThinkingEffort = ThinkingEffort.None
        };

        var chatOptions = resolver.CreateChatOptions(profile);

        Assert.Equal("Qwen3.8-27b", chatOptions.ModelId);
        Assert.Equal(0.2f, chatOptions.Temperature);
        Assert.NotNull(chatOptions.AdditionalProperties);
        Assert.Equal(false, chatOptions.AdditionalProperties["think"]);
    }

    [Theory]
    [InlineData(ThinkingEffort.Low, "low")]
    [InlineData(ThinkingEffort.Medium, "medium")]
    [InlineData(ThinkingEffort.ExtraHigh, "xhigh")] // ExtraHigh -> "xhigh"
    public void CreateChatOptions_WithVariousThinkingEfforts_MapsCorrectly(ThinkingEffort effort, string expectedReasoningEffort)
    {
        var resolver = CreateResolver(new LlmProviderOptions());

        var profile = new AgentProfile
        {
            ModelName = "Qwen3.8-27b",
            ThinkingEffort = effort
        };

        var chatOptions = resolver.CreateChatOptions(profile);

        Assert.Equal(expectedReasoningEffort, chatOptions.AdditionalProperties?["think"]);
    }

    [Fact]
    public void CreateChatOptions_WhenProfileNull_FallsBackToDefaultModelAndConfiguredEffort()
    {
        var options = new LlmProviderOptions
        {
            DefaultModelId = "Qwen3.8-27b",
            ReasoningEffort = "low"
        };
        var resolver = CreateResolver(options);

        var chatOptions = resolver.CreateChatOptions(null);

        Assert.Equal("Qwen3.8-27b", chatOptions.ModelId);
        Assert.Null(chatOptions.Temperature);
        Assert.Equal("low", chatOptions.AdditionalProperties?["think"]);
    }

    [Fact]
    public void CreateChatOptions_WithDynamicallyDiscoveredModel_MapsHighToMediumAndExtraHighToXhigh()
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var dynamicModel = "custom-reasoner:latest";
        cache.SetThinkingCapability(dynamicModel, new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium"));

        var resolver = CreateResolver(new LlmProviderOptions(), cache);

        var highOptions = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = dynamicModel,
            ThinkingEffort = ThinkingEffort.High
        });
        Assert.NotNull(highOptions.AdditionalProperties);
        Assert.Equal("medium", highOptions.AdditionalProperties["think"]);

        var extraHighOptions = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = dynamicModel,
            ThinkingEffort = ThinkingEffort.ExtraHigh
        });
        Assert.NotNull(extraHighOptions.AdditionalProperties);
        Assert.Equal("xhigh", extraHighOptions.AdditionalProperties["think"]);
    }

    [Fact]
    public void CreateChatOptions_WithCachedBooleanOnlyModel_SetsThinkTrueBoolean()
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var booleanModel = "deepseek-boolean:latest";
        cache.SetThinkingCapability(booleanModel, new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: [],
            SupportsBooleanOnly: true,
            DefaultLevel: null));

        var resolver = CreateResolver(new LlmProviderOptions(), cache);

        var profileMedium = new AgentProfile
        {
            ModelName = booleanModel,
            ThinkingEffort = ThinkingEffort.Medium
        };
        var optionsMedium = resolver.CreateChatOptions(profileMedium);
        Assert.NotNull(optionsMedium.AdditionalProperties);
        Assert.Equal(true, optionsMedium.AdditionalProperties["think"]);

        var profileHigh = new AgentProfile
        {
            ModelName = booleanModel,
            ThinkingEffort = ThinkingEffort.High
        };
        var optionsHigh = resolver.CreateChatOptions(profileHigh);
        Assert.NotNull(optionsHigh.AdditionalProperties);
        Assert.Equal(true, optionsHigh.AdditionalProperties["think"]);
    }

    [Fact]
    public void CreateChatOptions_WithCachedNonThinkingModel_OmitsThinkProperty()
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var nonThinkingModel = "mistral-standard:latest";
        cache.SetThinkingCapability(nonThinkingModel, ModelThinkingCapability.None);

        var resolver = CreateResolver(new LlmProviderOptions(), cache);

        var profile = new AgentProfile
        {
            ModelName = nonThinkingModel,
            ThinkingEffort = ThinkingEffort.High
        };

        var chatOptions = resolver.CreateChatOptions(profile);

        if (chatOptions.AdditionalProperties != null)
        {
            Assert.False(chatOptions.AdditionalProperties.ContainsKey("think"));
        }
    }

    [Fact]
    public void CreateChatOptions_WhenProfileNullAndModelCached_RespectsConfiguredReasoningEffort()
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var dynamicModel = "custom-reasoner:latest";
        cache.SetThinkingCapability(dynamicModel, new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium"));

        var options = new LlmProviderOptions
        {
            DefaultModelId = dynamicModel,
            ReasoningEffort = "xhigh"
        };
        var resolver = CreateResolver(options, cache);

        var chatOptions = resolver.CreateChatOptions(null);

        Assert.Equal(dynamicModel, chatOptions.ModelId);
        Assert.NotNull(chatOptions.AdditionalProperties);
        Assert.Equal("xhigh", chatOptions.AdditionalProperties["think"]);

        var highResolver = CreateResolver(new LlmProviderOptions { DefaultModelId = dynamicModel, ReasoningEffort = "high" }, cache);
        Assert.Equal("medium", highResolver.CreateChatOptions(null).AdditionalProperties?["think"]);
    }

    [Fact]
    public void ResolveReasoningEffort_WhenRequestedEffortWhitespaceAndModelCached_UsesOptionsReasoningEffort()
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var dynamicModel = "custom-reasoner:latest";
        cache.SetThinkingCapability(dynamicModel, new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium"));

        var options = new LlmProviderOptions { ReasoningEffort = "low" };
        var resolver = CreateResolver(options, cache);

        var resolved = resolver.ResolveReasoningEffort(dynamicModel, "   ");

        Assert.Equal("low", resolved);
    }

    [Fact]
    public void LegacyBooleanOnlyQwen38_UsesStaticProfileToMapHighToXhigh()
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var legacyQwen38 = "Qwen3.8-27B:latest";
        // Simulate older Ollama server returning only capabilities: ["thinking"] -> SupportsBooleanOnly = true, StringLevels = []
        cache.SetThinkingCapability(legacyQwen38, new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: [],
            SupportsBooleanOnly: true,
            DefaultLevel: null));

        var resolver = CreateResolver(new LlmProviderOptions(), cache);
        var profile = new AgentProfile
        {
            ModelName = legacyQwen38,
            ThinkingEffort = ThinkingEffort.High
        };

        var chatOptions = resolver.CreateChatOptions(profile);

        Assert.NotNull(chatOptions.AdditionalProperties);
        Assert.Equal("xhigh", chatOptions.AdditionalProperties["think"]);
    }

    [Fact]
    public void BuildReasoningProperties_WhenRequestedEffortIsFalseOrNone_SetsThinkFalseBoolean()
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        var dynamicModel = "custom-reasoner:latest";
        cache.SetThinkingCapability(dynamicModel, new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium"));

        var resolver = CreateResolver(new LlmProviderOptions(), cache);

        var propsFalse = resolver.BuildReasoningProperties(dynamicModel, "false");
        Assert.Equal(false, propsFalse["think"]);

        var propsNone = resolver.BuildReasoningProperties(dynamicModel, "none");
        Assert.Equal(false, propsNone["think"]);
    }

    [Fact]
    public void CreateChatOptions_NeverSetsMaxOutputTokens_RegardlessOfConfigOrProfile()
    {
        var options = new LlmProviderOptions
        {
            ModelProfiles = new Dictionary<string, ModelCapabilityProfile>(StringComparer.OrdinalIgnoreCase)
            {
                ["profile-model"] = new() { DefaultEffort = "medium" }
            }
        };

        var resolver = CreateResolver(options);

        Assert.Null(resolver.CreateChatOptions(new AgentProfile { ModelName = "unknown-model" }).MaxOutputTokens);
        Assert.Null(resolver.CreateChatOptions(new AgentProfile { ModelName = "profile-model" }).MaxOutputTokens);
        Assert.Null(resolver.CreateChatOptions(null, "profile-model").MaxOutputTokens);
    }

    [Theory]
    [InlineData("deepseek-r1:32b", false)]
    [InlineData("qwq:32b", false)]
    [InlineData("qwen3:32b-thinking", false)]
    [InlineData("o3-mini", true)]
    [InlineData("o4-mini", true)]
    [InlineData("gpt-5", true)]
    [InlineData("qwen3-coder:30b", false)]
    public void ShouldSuppressTemperature_PreservesTemperatureForOllamaReasoningModels_AndSuppressesOpenAiStrictModels(
        string modelId,
        bool expectedSuppressed)
    {
        var resolver = CreateResolver(new LlmProviderOptions { DefaultModelId = modelId });

        Assert.Equal(expectedSuppressed, resolver.ShouldSuppressTemperature(modelId));

        var chatOptions = resolver.CreateChatOptions(new AgentProfile
        {
            ModelName = modelId,
            Temperature = 0.6
        });

        if (expectedSuppressed)
        {
            Assert.Null(chatOptions.Temperature);
        }
        else
        {
            Assert.Equal(0.6f, chatOptions.Temperature);
        }
    }

    [Fact]
    public void ColdCache_UnknownModel_OmitsThinkPropertyAndReportsSupportsThinkingFalse()
    {
        var options = new LlmProviderOptions { DefaultModelId = "llama3.3:70b" };
        var resolver = CreateResolver(options);

        Assert.False(resolver.SupportsThinking("llama3.3:70b"));
        Assert.True(resolver.SupportsThinking("Qwen3.8-27b"));
        Assert.Empty(resolver.BuildReasoningProperties("llama3.3:70b", "high"));

        var highOpts = resolver.CreateChatOptions(new AgentProfile { ModelName = "llama3.3:70b", ThinkingEffort = ThinkingEffort.High });
        Assert.False(highOpts.AdditionalProperties?.ContainsKey("think") == true);

        var noneOpts = resolver.CreateChatOptions(new AgentProfile { ModelName = "llama3.3:70b", ThinkingEffort = ThinkingEffort.None });
        Assert.False(noneOpts.AdditionalProperties?.ContainsKey("think") == true);

        var nullProfileOpts = resolver.CreateChatOptions(null);
        Assert.False(nullProfileOpts.AdditionalProperties?.ContainsKey("think") == true);
    }

    [Fact]
    public void StaticProfileWithBooleanSupportsReasoningOnly_EmitsBooleanThinkTrueInsteadOfStringEffort()
    {
        var options = new LlmProviderOptions
        {
            ReasoningEffort = "xhigh",
            ModelProfiles = new Dictionary<string, ModelCapabilityProfile>(StringComparer.OrdinalIgnoreCase)
            {
                ["deepseek-r1"] = new() { SupportsReasoning = true }
            }
        };
        var resolver = CreateResolver(options);

        var props = resolver.BuildReasoningProperties("deepseek-r1:32b", "high");
        Assert.Equal(true, props["think"]);

        var highOpts = resolver.CreateChatOptions(new AgentProfile { ModelName = "deepseek-r1:32b", ThinkingEffort = ThinkingEffort.High });
        Assert.Equal(true, highOpts.AdditionalProperties?["think"]);

        var noneOpts = resolver.CreateChatOptions(new AgentProfile { ModelName = "deepseek-r1:32b", ThinkingEffort = ThinkingEffort.None });
        Assert.Equal(false, noneOpts.AdditionalProperties?["think"]);
    }

    [Fact]
    public void ExplicitStaticSupportsReasoningFalse_OverridesCachedDynamicThinkingCapability()
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        cache.SetThinkingCapability("custom-model:latest", new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "high"],
            SupportsBooleanOnly: false,
            DefaultLevel: "low"));

        var options = new LlmProviderOptions
        {
            ModelProfiles = new Dictionary<string, ModelCapabilityProfile>(StringComparer.OrdinalIgnoreCase)
            {
                ["custom-model"] = new() { SupportsReasoning = false }
            }
        };
        var resolver = CreateResolver(options, cache);

        Assert.False(resolver.SupportsThinking("custom-model:latest"));
        Assert.False(resolver.SupportsReasoning("custom-model:latest"));
        Assert.Empty(resolver.BuildReasoningProperties("custom-model:latest", "high"));

        var chatOptions = resolver.CreateChatOptions(new AgentProfile { ModelName = "custom-model:latest", ThinkingEffort = ThinkingEffort.High });
        Assert.False(chatOptions.AdditionalProperties?.ContainsKey("think") == true);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("false")]
    public void BuildReasoningProperties_WhenOptionsReasoningEffortIsNoneOrFalse_SetsThinkFalse(string configuredEffort)
    {
        var cache = new LlmContextWindowCache(new MemoryCache(new MemoryCacheOptions()));
        cache.SetThinkingCapability("bool-thinker", new ModelThinkingCapability(true, [], SupportsBooleanOnly: true, DefaultLevel: null));
        cache.SetThinkingCapability("level-thinker", new ModelThinkingCapability(true, ["low", "high"], SupportsBooleanOnly: false, DefaultLevel: "low"));

        var options = new LlmProviderOptions { ReasoningEffort = configuredEffort };
        var resolver = CreateResolver(options, cache);

        Assert.Equal(false, resolver.BuildReasoningProperties("bool-thinker", null)["think"]);
        Assert.Equal(false, resolver.BuildReasoningProperties("level-thinker", null)["think"]);
    }

    [Fact]
    public void ResolveReasoningEffort_WhenModelIdNull_UsesDefaultModelIdProfile()
    {
        var options = new LlmProviderOptions { DefaultModelId = "Qwen3.8-27b" };
        var resolver = CreateResolver(options);

        Assert.Equal("xhigh", resolver.ResolveReasoningEffort(null, "high"));
    }
}
