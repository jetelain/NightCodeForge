using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using Xunit;

namespace NightCodeForge.Core.Tests.Inference;

public class OpenAiModelGroupingHelperTests
{
    [Theory]
    [InlineData("anthropic/claude-sonnet-4", "anthropic")]
    [InlineData("  openai /gpt-4o", "openai")]
    [InlineData("gpt-4o", "Other")]
    [InlineData("/leading-slash", "Other")]
    [InlineData("", "Other")]
    [InlineData(null, "Other")]
    public void ExtractCompanyPrefix_ResolvesPrefixOrOther(string? modelId, string expectedPrefix)
    {
        Assert.Equal(expectedPrefix, OpenAiModelGroupingHelper.ExtractCompanyPrefix(modelId));
    }

    [Fact]
    public void BuildGroups_PlacesFreeFirst_KeepsFreeInCompanyGroups_SortsAlphabeticallyWithOtherLast()
    {
        var models = new List<AvailableModelInfo>
        {
            new("z-standalone", "Z Standalone", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 1.0m, CompletionCostPerMillion: 2.0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("openai/gpt-4o", "GPT-4o", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 2.5m, CompletionCostPerMillion: 10.0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("deepseek/deepseek-r1:free", "DeepSeek R1 Free", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0m, CompletionCostPerMillion: 0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("Anthropic/claude-sonnet-4", "Claude Sonnet 4", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 3.0m, CompletionCostPerMillion: 15.0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("google/gemini-2.5-pro:free", "Gemini Free", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0m, CompletionCostPerMillion: 0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("google/imagen-4", "Imagen 4", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0m, CompletionCostPerMillion: 0m, SupportsTextInput: true, SupportsTextOutput: false, SupportsTools: false),
            new("openai/audio-only", "Audio Model", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: null, CompletionCostPerMillion: null, SupportsTextInput: false, SupportsTextOutput: true, SupportsTools: true),
            new("deepseek/deepseek-no-tools", "No Tools", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0.1m, CompletionCostPerMillion: 0.2m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: false)
        };

        var groups = OpenAiModelGroupingHelper.BuildGroups(models, onlyCompatible: true);

        Assert.Equal(6, groups.Count);
        Assert.Equal(OpenAiModelGroupingHelper.FreeCategoryKey, groups[0].Key);
        Assert.True(groups[0].IsFreeCategory);
        Assert.Equal("Free (2)", groups[0].DisplayLabel);
        Assert.Equal(["deepseek/deepseek-r1:free", "google/gemini-2.5-pro:free"], groups[0].Models.Select(m => m.ModelId).ToArray());

        // Company groups sorted case-insensitively alphabetically with "Other" last, and free models remain in company groups
        Assert.Equal(["Anthropic", "deepseek", "google", "openai", "Other"], groups.Skip(1).Select(g => g.Label).ToArray());
        Assert.Equal(["deepseek/deepseek-r1:free"], groups[2].Models.Select(m => m.ModelId).ToArray());
        Assert.Equal(["google/gemini-2.5-pro:free"], groups[3].Models.Select(m => m.ModelId).ToArray());
        Assert.Equal(["openai/gpt-4o"], groups[4].Models.Select(m => m.ModelId).ToArray());
        Assert.Equal(["z-standalone"], groups[5].Models.Select(m => m.ModelId).ToArray());
    }

    [Fact]
    public void BuildGroups_WhenOnlyIncompatibleModelsAreFree_OmitsFreeGroupWhenCompatibleOnly()
    {
        var models = new List<AvailableModelInfo>
        {
            new("google/imagen:free", "Imagen Free", PromptCostPerMillion: 0m, CompletionCostPerMillion: 0m, SupportsTextInput: true, SupportsTextOutput: false, SupportsTools: false),
            new("anthropic/claude-sonnet-4", "Claude Sonnet 4", PromptCostPerMillion: 3.0m, CompletionCostPerMillion: 15.0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true)
        };

        var compatGroups = OpenAiModelGroupingHelper.BuildGroups(models, onlyCompatible: true);
        var compatGroup = Assert.Single(compatGroups);
        Assert.Equal("anthropic", compatGroup.Label);

        var allGroups = OpenAiModelGroupingHelper.BuildGroups(models, onlyCompatible: false);
        Assert.Equal(3, allGroups.Count);
        Assert.Equal(OpenAiModelGroupingHelper.FreeCategoryKey, allGroups[0].Key);
    }

    [Fact]
    public void FilterModels_FiltersByFreeAndCompanyCategoryCaseInsensitively()
    {
        var models = new List<AvailableModelInfo>
        {
            new("anthropic/claude-sonnet-4", "Claude", PromptCostPerMillion: 3.0m, CompletionCostPerMillion: 15.0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("deepseek/deepseek-r1:free", "R1 Free", PromptCostPerMillion: 0m, CompletionCostPerMillion: 0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("unpriced/model", "Unpriced", PromptCostPerMillion: null, CompletionCostPerMillion: null, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true)
        };

        var freeFiltered = OpenAiModelGroupingHelper.FilterModels(models, onlyCompatible: true, OpenAiModelGroupingHelper.FreeCategoryKey);
        Assert.Equal(["deepseek/deepseek-r1:free"], freeFiltered.Select(m => m.ModelId).ToArray());

        var companyFiltered = OpenAiModelGroupingHelper.FilterModels(models, onlyCompatible: true, "ANTHROPIC");
        Assert.Equal(["anthropic/claude-sonnet-4"], companyFiltered.Select(m => m.ModelId).ToArray());
    }

    [Fact]
    public void BuildGroupsAndFilterModels_DoNotCollideFreeCompanyPrefixWithFreeCategory_AndTrimKeys()
    {
        var models = new List<AvailableModelInfo>
        {
            new("free/paid-model", "Free Company Paid Model", PromptCostPerMillion: 1.0m, CompletionCostPerMillion: 2.0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("deepseek/r1:free", "DeepSeek R1 Free", PromptCostPerMillion: 0m, CompletionCostPerMillion: 0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true)
        };

        var groups = OpenAiModelGroupingHelper.BuildGroups(models, onlyCompatible: true);
        Assert.Equal(3, groups.Count);
        Assert.Equal(OpenAiModelGroupingHelper.FreeCategoryKey, groups[0].Key);
        Assert.True(groups[0].IsFreeCategory);
        Assert.Equal(["deepseek/r1:free"], groups[0].Models.Select(m => m.ModelId).ToArray());

        Assert.Equal("deepseek", groups[1].Key);
        Assert.False(groups[1].IsFreeCategory);

        Assert.Equal("free", groups[2].Key);
        Assert.False(groups[2].IsFreeCategory);
        Assert.Equal(["free/paid-model"], groups[2].Models.Select(m => m.ModelId).ToArray());

        // Selecting company "free" must return only free/paid-model, NOT zero-cost deepseek/r1:free
        var companyFreeFiltered = OpenAiModelGroupingHelper.FilterModels(models, onlyCompatible: true, "free");
        Assert.Equal(["free/paid-model"], companyFreeFiltered.Select(m => m.ModelId).ToArray());
        var companyFreeGroups = OpenAiModelGroupingHelper.BuildGroups(models, onlyCompatible: true, "free");
        var companyFreeGroup = Assert.Single(companyFreeGroups);
        Assert.False(companyFreeGroup.IsFreeCategory);
        Assert.Equal(["free/paid-model"], companyFreeGroup.Models.Select(m => m.ModelId).ToArray());

        // Selecting FreeCategoryKey (even with surrounding whitespace) returns only zero-cost models
        var freeFiltered = OpenAiModelGroupingHelper.FilterModels(models, onlyCompatible: true, $" {OpenAiModelGroupingHelper.FreeCategoryKey} ");
        Assert.Equal(["deepseek/r1:free"], freeFiltered.Select(m => m.ModelId).ToArray());

        // Selecting AllCategoryKey with surrounding whitespace returns all eligible models/groups
        var allFiltered = OpenAiModelGroupingHelper.FilterModels(models, onlyCompatible: true, $" {OpenAiModelGroupingHelper.AllCategoryKey} ");
        Assert.Equal(2, allFiltered.Count);
        var allGroups = OpenAiModelGroupingHelper.BuildGroups(models, onlyCompatible: true, $" {OpenAiModelGroupingHelper.AllCategoryKey} ");
        Assert.Equal(3, allGroups.Count);
    }
}
