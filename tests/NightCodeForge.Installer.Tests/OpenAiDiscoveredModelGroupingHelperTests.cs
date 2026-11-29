namespace NightCodeForge.Installer.Tests;

using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Services;

public sealed class OpenAiDiscoveredModelGroupingHelperTests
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
        Assert.Equal(expectedPrefix, OpenAiDiscoveredModelGroupingHelper.ExtractCompanyPrefix(modelId));
    }

    [Fact]
    public void HasAnyCapabilityMetadata_DetectsPresenceCorrectly()
    {
        Assert.False(OpenAiDiscoveredModelGroupingHelper.HasAnyCapabilityMetadata(null));
        Assert.False(OpenAiDiscoveredModelGroupingHelper.HasAnyCapabilityMetadata([]));
        Assert.False(OpenAiDiscoveredModelGroupingHelper.HasAnyCapabilityMetadata([
            new OpenAiDiscoveredModel("gpt-4o", "GPT-4o", 128000, null, null)
        ]));
        Assert.True(OpenAiDiscoveredModelGroupingHelper.HasAnyCapabilityMetadata([
            new OpenAiDiscoveredModel("gpt-4o", "GPT-4o", 128000, null, null, SupportsTools: true)
        ]));
    }

    [Fact]
    public void BuildCategoryOptions_EmptyInputReturnsEmpty_AllIncompatibleReturnsAllZero()
    {
        Assert.Empty(OpenAiDiscoveredModelGroupingHelper.BuildCategoryOptions([], onlyCompatible: true));

        var onlyIncompatible = new List<OpenAiDiscoveredModel>
        {
            new("google/imagen-4:free", "Imagen 4", 4096, 0m, 0m, SupportsTextInput: true, SupportsTextOutput: false, SupportsTools: false)
        };

        var options = OpenAiDiscoveredModelGroupingHelper.BuildCategoryOptions(onlyIncompatible, onlyCompatible: true);
        var single = Assert.Single(options);
        Assert.True(single.IsAll);
        Assert.Equal(0, single.Count);
        Assert.Equal(OpenAiDiscoveredModelGroupingHelper.AllCategoryLabel, single.DisplayLabel);
    }

    [Fact]
    public void BuildCategoryOptions_AndFilterModels_DistinguishesFreeCategoryFromFreeCompanyPrefix()
    {
        var models = new List<OpenAiDiscoveredModel>
        {
            new("z-standalone", "Z Standalone", 32000, 1m, 2m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("free/paid-model", "Free Company Paid", 32000, 1m, 2m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("Anthropic/claude-sonnet-4", "Claude Sonnet 4", 200000, 3m, 15m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("anthropic/claude-haiku", "Claude Haiku", 200000, 0.25m, 1.25m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("deepseek/deepseek-r1:free", "DeepSeek R1 Free", 64000, 0m, 0m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true),
            new("google/imagen-4:free", "Imagen 4 Free", 4096, 0m, 0m, SupportsTextInput: true, SupportsTextOutput: false, SupportsTools: false)
        };

        var options = OpenAiDiscoveredModelGroupingHelper.BuildCategoryOptions(models, onlyCompatible: true);
        Assert.Equal(
            ["All Models", "Free (1)", "Anthropic (2)", "deepseek (1)", "free (1)", "Other (1)"],
            options.Select(o => o.DisplayLabel).ToArray());

        var freeCategory = options.Single(o => o.IsFree);
        var freeCompanyCategory = options.Single(o => !o.IsFree && o.Key == "free");

        var freeFiltered = OpenAiDiscoveredModelGroupingHelper.FilterModels(models, onlyCompatible: true, freeCategory, searchText: null);
        Assert.Equal(["deepseek/deepseek-r1:free"], freeFiltered.Select(m => m.ModelId).ToArray());

        var freeCompanyFiltered = OpenAiDiscoveredModelGroupingHelper.FilterModels(models, onlyCompatible: true, freeCompanyCategory, searchText: null);
        Assert.Equal(["free/paid-model"], freeCompanyFiltered.Select(m => m.ModelId).ToArray());
    }

    [Fact]
    public void SelectPreferredInitialModel_PrefersCompatibleInAllModelsOverIncompatibleFilteredModel()
    {
        var incompatibleFiltered = new OpenAiDiscoveredModel("google/imagen-4:free", "Imagen 4", 4096, 0m, 0m, SupportsTextInput: true, SupportsTextOutput: false, SupportsTools: false);
        var compatibleOther = new OpenAiDiscoveredModel("anthropic/claude-sonnet-4", "Claude", 200000, 3m, 15m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: true);

        var selected = OpenAiDiscoveredModelGroupingHelper.SelectPreferredInitialModel(
            filteredModels: [incompatibleFiltered],
            allModels: [incompatibleFiltered, compatibleOther]);

        Assert.Equal("anthropic/claude-sonnet-4", selected?.ModelId);

        // When no compatible models exist anywhere, returns null if filteredModels is empty, or first filtered if present
        Assert.Null(OpenAiDiscoveredModelGroupingHelper.SelectPreferredInitialModel([], [incompatibleFiltered]));
        Assert.Equal("google/imagen-4:free", OpenAiDiscoveredModelGroupingHelper.SelectPreferredInitialModel([incompatibleFiltered], [incompatibleFiltered])?.ModelId);
    }
}
