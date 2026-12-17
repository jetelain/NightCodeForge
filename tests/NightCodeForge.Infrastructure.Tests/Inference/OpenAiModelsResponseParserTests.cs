using NightCodeForge.Core.Domain;
using NightCodeForge.Infrastructure.Inference;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Inference;

public class OpenAiModelsResponseParserTests
{
    [Fact]
    public void Parse_OpenRouterFormat_ExtractsIdContextPricingAndFlags()
    {
        var json = """
        {
          "data": [
            {
              "id": "anthropic/claude-3.5-sonnet",
              "name": "Claude 3.5 Sonnet",
              "context_length": 200000,
              "pricing": {
                "prompt": "0.000003",
                "completion": "0.000015"
              },
              "architecture": {
                "modality": "text->text",
                "instruct_type": "thinking"
              }
            },
            {
              "id": "mistralai/mixtral-8x7b-instruct",
              "name": "Mixtral 8x7B",
              "context_length": 32768,
              "pricing": {
                "prompt": 0.00000024,
                "completion": 0.00000024
              },
              "architecture": {
                "modality": "text->text",
                "instruct_type": null
              }
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);

        Assert.Equal(2, models.Count);

        var m1 = models[0];
        Assert.Equal("anthropic/claude-3.5-sonnet", m1.ModelId);
        Assert.Equal("Claude 3.5 Sonnet", m1.DisplayName);
        Assert.Equal(200000, m1.ContextWindowTokens);
        Assert.Equal(3.0m, m1.PromptCostPerMillion);
        Assert.Equal(15.0m, m1.CompletionCostPerMillion);
        Assert.True(m1.SupportsReasoning);
        Assert.False(m1.IsMoE);
        Assert.Equal(LlmProviderType.OpenAiCompatible, m1.ProviderType);

        var m2 = models[1];
        Assert.Equal("mistralai/mixtral-8x7b-instruct", m2.ModelId);
        Assert.Equal("Mixtral 8x7B", m2.DisplayName);
        Assert.Equal(32768, m2.ContextWindowTokens);
        Assert.Equal(0.24m, m2.PromptCostPerMillion);
        Assert.Equal(0.24m, m2.CompletionCostPerMillion);
        Assert.True(m2.IsMoE);
    }

    [Fact]
    public void Parse_StandardOpenAiFormat_ExtractsModelsWithDefaultContext()
    {
        var json = """
        {
          "object": "list",
          "data": [
            {
              "id": "gpt-4o",
              "object": "model",
              "created": 1715368132,
              "owned_by": "system"
            },
            {
              "id": "o3-mini",
              "object": "model",
              "created": 1735368132,
              "owned_by": "system"
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json, defaultContextTokens: 131072);

        Assert.Equal(2, models.Count);
        Assert.Equal("gpt-4o", models[0].ModelId);
        Assert.Equal("gpt-4o", models[0].DisplayName);
        Assert.Equal(131072, models[0].ContextWindowTokens);
        Assert.False(models[0].SupportsReasoning);

        Assert.Equal("o3-mini", models[1].ModelId);
        Assert.True(models[1].SupportsReasoning);
    }

    [Fact]
    public void Parse_RawArrayFormat_ExtractsModels()
    {
        var json = """
        [
          { "id": "local-model-1", "max_model_len": 65536 },
          { "name": "local-model-2", "context_window": 32768 }
        ]
        """;

        var models = OpenAiModelsResponseParser.Parse(json);

        Assert.Equal(2, models.Count);
        Assert.Equal("local-model-1", models[0].ModelId);
        Assert.Equal(65536, models[0].ContextWindowTokens);

        Assert.Equal("local-model-2", models[1].ModelId);
        Assert.Equal(32768, models[1].ContextWindowTokens);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("{ invalid json }")]
    [InlineData("{}")]
    [InlineData("{\"other\": 123}")]
    public void Parse_InvalidOrEmptyJson_ReturnsEmptyListWithoutThrowing(string? invalidJson)
    {
        var models = OpenAiModelsResponseParser.Parse(invalidJson!);
        Assert.Empty(models);
    }

    [Fact]
    public void Parse_SkipsItemsWithoutIdOrName()
    {
        var json = """
        {
          "data": [
            { "id": "" },
            { "id": "   " },
            { "other_prop": "val" },
            { "id": "valid-model" }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Single(models);
        Assert.Equal("valid-model", models[0].ModelId);
    }

    [Theory]
    [InlineData("deepseek-ai/deepseek-r1", true)]
    [InlineData("deepseek-r1-distill-qwen-32b", true)]
    [InlineData("deepseek-reasoner", true)]
    [InlineData("deepseek/deepseek-reasoner", true)]
    [InlineData("openai/o1-mini", false)]
    [InlineData("o1-preview", false)]
    [InlineData("o3-mini", true)]
    [InlineData("o4-mini", true)]
    [InlineData("openai/o4-mini", true)]
    [InlineData("gpt-5", true)]
    [InlineData("gpt-5-mini", true)]
    [InlineData("openai/gpt-5", true)]
    [InlineData("qwq-32b-preview", true)]
    [InlineData("custom-model-with-thinking-mode", true)]
    [InlineData("starcoder1", false)]
    [InlineData("solar10b", false)]
    [InlineData("mirror1", false)]
    [InlineData("auto1", false)]
    [InlineData("demo1", false)]
    [InlineData("scenario3", false)]
    [InlineData("scenario4", false)]
    [InlineData("amber1", false)]
    [InlineData("gpt-4o", false)]
    [InlineData("gpt-4.1", false)]
    [InlineData("gpt-50", false)]
    [InlineData("deepseek-chat", false)]
    public void Parse_ReasoningHeuristic_CorrectlyDistinguishesTokenBoundaries(string modelId, bool expectedSupportsReasoning)
    {
        var json = $$"""
        {
          "data": [
            { "id": "{{modelId}}" }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Single(models);
        Assert.Equal(expectedSupportsReasoning, models[0].SupportsReasoning);
    }

    [Theory]
    [InlineData("mistralai/mixtral-8x7b-instruct", true)]
    [InlineData("qwen/qwen1.5-moe-a2.7b", true)]
    [InlineData("databricks/dbrx-instruct", true)]
    [InlineData("gizmoe-v1", false)]
    [InlineData("llama-3-8b", false)]
    public void Parse_MoeHeuristic_CorrectlyDistinguishesTokenBoundaries(string modelId, bool expectedIsMoe)
    {
        var json = $$"""
        {
          "data": [
            { "id": "{{modelId}}" }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Single(models);
        Assert.Equal(expectedIsMoe, models[0].IsMoE);
    }

    [Fact]
    public void Parse_DisplayName_TakesPrecedenceOverName()
    {
        var json = """
        {
          "data": [
            {
              "id": "deepseek/deepseek-chat",
              "name": "deepseek/deepseek-chat",
              "display_name": "DeepSeek V3"
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Single(models);
        Assert.Equal("deepseek/deepseek-chat", models[0].ModelId);
        Assert.Equal("DeepSeek V3", models[0].DisplayName);
    }

    [Fact]
    public void Parse_FloatingPointAndScientificNotation_ParsesContextAndPricing()
    {
        var json = """
        {
          "data": [
            {
              "id": "floating-model",
              "context_length": 65536.0,
              "pricing": {
                "prompt": 1.5e-6,
                "completion": "3.0e-6"
              }
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Single(models);
        Assert.Equal(65536, models[0].ContextWindowTokens);
        Assert.Equal(1.5m, models[0].PromptCostPerMillion);
        Assert.Equal(3.0m, models[0].CompletionCostPerMillion);
    }

    [Fact]
    public void Parse_SupportedParametersAndExplicitFlag_DetectsReasoning()
    {
        var json = """
        {
          "data": [
            {
              "id": "model-with-supported-params",
              "supported_parameters": ["temperature", "reasoning_effort", "max_tokens"]
            },
            {
              "id": "model-with-explicit-flag",
              "supports_reasoning": true
            },
            {
              "id": "google/gemini-2.5-pro",
              "supported_parameters": ["tools", "reasoning"]
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Equal(3, models.Count);
        Assert.True(models[0].SupportsReasoning);
        Assert.True(models[1].SupportsReasoning);
        Assert.True(models[2].SupportsReasoning);
    }

    [Theory]
    [InlineData("num_experts", 8, true)]
    [InlineData("expert_count", 16, true)]
    [InlineData("num_experts", 1, false)]
    public void Parse_ArchitectureExpertsCount_DetectsMoE(string propName, int count, bool expectedMoE)
    {
        var json = $$"""
        {
          "data": [
            {
              "id": "custom-test-model",
              "architecture": {
                "{{propName}}": {{count}}
              }
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Single(models);
        Assert.Equal(expectedMoE, models[0].IsMoE);
    }

    [Fact]
    public void Parse_OpenRouterCapabilitiesAndFreeStatus_DistinguishesCompatibleIncompatiblePartialAndMinimal()
    {
        var json = """
        {
          "data": [
            {
              "id": "anthropic/claude-sonnet-4",
              "pricing": { "prompt": "0.000003", "completion": "0.000015" },
              "architecture": { "modality": "text+image->text", "input_modalities": ["text", "image"], "output_modalities": ["text"] },
              "supported_parameters": ["temperature", "TOOLS", "max_tokens"]
            },
            {
              "id": "deepseek/deepseek-r1:free",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "modality": "text->text" },
              "supported_parameters": ["tools", "reasoning_effort"]
            },
            {
              "id": "google/imagen-4",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "modality": "text->image", "input_modalities": ["text"], "output_modalities": ["image"] },
              "supported_parameters": ["seed"]
            },
            {
              "id": "openai/whisper-large",
              "architecture": { "modality": "audio->text", "input_modalities": ["audio"], "output_modalities": ["text"] },
              "supported_parameters": []
            },
            {
              "id": "meta-llama/llama-no-tools",
              "pricing": { "prompt": "0" },
              "architecture": { "modality": "text->text" },
              "supported_parameters": ["temperature", "top_p"]
            },
            {
              "id": "vllm/partial-metadata",
              "architecture": { "modality": "text->text" }
            },
            {
              "id": "gpt-4o"
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Equal(7, models.Count);

        var claude = models[0];
        Assert.True(claude.SupportsTextInput);
        Assert.True(claude.SupportsTextOutput);
        Assert.True(claude.SupportsTools);
        Assert.True(claude.HasCapabilityMetadata);
        Assert.True(claude.IsAgentCompatible);
        Assert.Equal("anthropic", claude.CompanyPrefix);
        Assert.False(claude.IsFree);

        var freeR1 = models[1];
        Assert.True(freeR1.SupportsTextInput);
        Assert.True(freeR1.SupportsTextOutput);
        Assert.True(freeR1.SupportsTools);
        Assert.True(freeR1.IsAgentCompatible);
        Assert.True(freeR1.IsFree);
        Assert.Equal("deepseek", freeR1.CompanyPrefix);

        var imagen = models[2];
        Assert.True(imagen.SupportsTextInput);
        Assert.False(imagen.SupportsTextOutput);
        Assert.False(imagen.SupportsTools);
        Assert.False(imagen.IsAgentCompatible);
        Assert.True(imagen.IsFree);

        var whisper = models[3];
        Assert.False(whisper.SupportsTextInput);
        Assert.True(whisper.SupportsTextOutput);
        Assert.False(whisper.SupportsTools);
        Assert.False(whisper.IsAgentCompatible);
        Assert.False(whisper.IsFree);

        var noTools = models[4];
        Assert.True(noTools.SupportsTextInput);
        Assert.True(noTools.SupportsTextOutput);
        Assert.False(noTools.SupportsTools);
        Assert.False(noTools.IsAgentCompatible);
        Assert.False(noTools.IsFree); // null completion pricing must not be treated as free

        var partial = models[5];
        Assert.True(partial.SupportsTextInput);
        Assert.True(partial.SupportsTextOutput);
        Assert.Null(partial.SupportsTools);
        Assert.True(partial.HasCapabilityMetadata);
        Assert.True(partial.IsAgentCompatible);

        var minimal = models[6];
        Assert.Null(minimal.SupportsTextInput);
        Assert.Null(minimal.SupportsTextOutput);
        Assert.Null(minimal.SupportsTools);
        Assert.False(minimal.HasCapabilityMetadata);
        Assert.True(minimal.IsAgentCompatible);
        Assert.Equal("Other", minimal.CompanyPrefix);
        Assert.False(minimal.IsFree);
    }

    [Fact]
    public void Parse_TopLevelModalityArraysEmptyArrayFallbackAndNegativePricing_HandledAccurately()
    {
        var json = """
        {
          "data": [
            {
              "id": "vendor/top-level-modality",
              "modality": "text->image",
              "supported_parameters": ["tools"]
            },
            {
              "id": "vendor/top-level-arrays",
              "input_modalities": ["audio"],
              "output_modalities": ["text"],
              "supported_parameters": ["tools"]
            },
            {
              "id": "vendor/empty-array-fallback",
              "architecture": { "modality": "text->text", "input_modalities": [], "output_modalities": [] },
              "supported_parameters": ["tools"]
            },
            {
              "id": "vendor/negative-sentinel-pricing",
              "pricing": { "prompt": "-1", "completion": "-1" },
              "architecture": { "modality": "text->text" },
              "supported_parameters": ["tools"]
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json);
        Assert.Equal(4, models.Count);

        var topModality = models[0];
        Assert.True(topModality.SupportsTextInput);
        Assert.False(topModality.SupportsTextOutput);
        Assert.True(topModality.SupportsTools);
        Assert.False(topModality.IsAgentCompatible);

        var topArrays = models[1];
        Assert.False(topArrays.SupportsTextInput);
        Assert.True(topArrays.SupportsTextOutput);
        Assert.True(topArrays.SupportsTools);
        Assert.False(topArrays.IsAgentCompatible);

        var emptyFallback = models[2];
        Assert.True(emptyFallback.SupportsTextInput);
        Assert.True(emptyFallback.SupportsTextOutput);
        Assert.True(emptyFallback.IsAgentCompatible);

        var negPricing = models[3];
        Assert.Null(negPricing.PromptCostPerMillion);
        Assert.Null(negPricing.CompletionCostPerMillion);
        Assert.False(negPricing.IsFree);
    }

    [Fact]
    public void Parse_InputCacheReadPricing_HandlesStringNumericScientificZeroNegativeAndOutOfRangeValues()
    {
        const string json = """
        {
          "data": [
            {
              "id": "vendor/string-cache",
              "pricing": { "prompt": "0.000003", "completion": "0.000015", "input_cache_read": "0.0000003" }
            },
            {
              "id": "vendor/numeric-and-scientific-cache",
              "pricing": { "prompt": 0.000002, "completion": 0.000006, "input_cache_read": 2.5e-7 }
            },
            {
              "id": "vendor/zero-cache",
              "pricing": { "prompt": "0", "completion": "0", "input_cache_read": "0" }
            },
            {
              "id": "vendor/paid-cache",
              "pricing": { "prompt": "0", "completion": "0", "input_cache_read": "0.0000001" }
            },
            {
              "id": "vendor/negative-cache",
              "pricing": { "prompt": "0.000001", "completion": "0.000002", "input_cache_read": "-1" }
            },
            {
              "id": "vendor/overflow-cache",
              "pricing": { "prompt": 1e308, "completion": "1e308", "input_cache_read": 1e308 }
            }
          ]
        }
        """;

        var models = OpenAiModelsResponseParser.Parse(json).ToDictionary(m => m.ModelId);

        var strCache = models["vendor/string-cache"];
        Assert.Equal(3.0m, strCache.PromptCostPerMillion);
        Assert.Equal(15.0m, strCache.CompletionCostPerMillion);
        Assert.Equal(0.3m, strCache.CachedInputCostPerMillion);

        var sciCache = models["vendor/numeric-and-scientific-cache"];
        Assert.Equal(2.0m, sciCache.PromptCostPerMillion);
        Assert.Equal(6.0m, sciCache.CompletionCostPerMillion);
        Assert.Equal(0.25m, sciCache.CachedInputCostPerMillion);

        var zeroCache = models["vendor/zero-cache"];
        Assert.Equal(0m, zeroCache.CachedInputCostPerMillion);
        Assert.True(zeroCache.IsFree);

        var paidCache = models["vendor/paid-cache"];
        Assert.Equal(0.1m, paidCache.CachedInputCostPerMillion);
        Assert.False(paidCache.IsFree);

        var negCache = models["vendor/negative-cache"];
        Assert.Equal(1.0m, negCache.PromptCostPerMillion);
        Assert.Null(negCache.CachedInputCostPerMillion);

        var overflow = models["vendor/overflow-cache"];
        Assert.Null(overflow.PromptCostPerMillion);
        Assert.Null(overflow.CompletionCostPerMillion);
        Assert.Null(overflow.CachedInputCostPerMillion);
    }
}

