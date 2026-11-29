using Bunit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class AgentProfilesTabTests : BunitContext, IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _dbOptions;
    private readonly Mock<ILlmModelCatalogService> _catalogService;
    private readonly Mock<ILlmGatewayService> _gatewayService;
    private readonly Mock<IAcpHarnessCatalogService> _acpCatalogService;
    private readonly LlmProviderOptions _llmOptions;
    private readonly ToastService _toastService;

    public AgentProfilesTabTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        using (var db = new AppDbContext(_dbOptions))
        {
            db.Database.EnsureCreated();
            db.EnsureDefaultGlobalAgentProfilesAsync("anthropic/claude-sonnet-4").GetAwaiter().GetResult();
        }

        _catalogService = new Mock<ILlmModelCatalogService>();
        _gatewayService = new Mock<ILlmGatewayService>();
        _gatewayService.SetupGet(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);
        _gatewayService.Setup(g => g.ResolveContextWindowAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(131072);
        _gatewayService.Setup(g => g.ResolveThinkingCapabilityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((ModelThinkingCapability?)null);
        _gatewayService.Setup(g => g.ResolveVisionCapabilityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        _acpCatalogService = new Mock<IAcpHarnessCatalogService>();
        _acpCatalogService.Setup(a => a.ProbeProviderAsync(KnownAcpCatalogIds.Antigravity, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AcpCatalogProviderStatus(
                KnownAcpCatalogIds.Antigravity,
                AcpHarnessCatalogService.AntigravityDisplayName,
                IsInstalled: true,
                IsAuthenticated: true,
                DetectedExecutablePath: "~/.local/bin/agy",
                ExecutionTargetDescription: "WSL2",
                ServerVersion: "1.5.3",
                AccountTierName: "Google AI Ultra",
                DiagnosticMessage: null,
                AvailableModels: AcpHarnessCatalogService.DefaultAntigravityModels));

        _llmOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "anthropic/claude-sonnet-4",
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        };

        _toastService = TestServices.CreateToastService();

        Services.AddDbContextFactory<AppDbContext>(opts => opts.UseSqlite(_connection));
        Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        Services.AddMemoryCache();
        Services.AddSingleton<ILlmContextWindowCache, LlmContextWindowCache>();
        Services.AddSingleton(_catalogService.Object);
        Services.AddSingleton(_gatewayService.Object);
        Services.AddSingleton(_acpCatalogService.Object);
        Services.AddSingleton(Options.Create(_llmOptions));
        Services.AddSingleton(_toastService);
    }

    public new void Dispose()
    {
        _connection.Dispose();
        base.Dispose();
    }

    private static List<AvailableModelInfo> CreateOpenRouterSampleCatalog() =>
    [
        new(
            "google/imagen-4:free",
            "Imagen 4 Free",
            ContextWindowTokens: 4096,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 0m,
            CompletionCostPerMillion: 0m,
            SupportsTextInput: true,
            SupportsTextOutput: false,
            SupportsTools: false),
        new(
            "openai/no-tools-chat",
            "No Tools Chat",
            ContextWindowTokens: 32768,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 0.1m,
            CompletionCostPerMillion: 0.2m,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: false),
        new(
            "deepseek/deepseek-r1:free",
            "DeepSeek R1 Free",
            ContextWindowTokens: 64000,
            ProviderType: LlmProviderType.OpenAiCompatible,
            SupportsReasoning: true,
            ThinkingCapability: new ModelThinkingCapability(true, ["low", "high"], false, "medium"),
            PromptCostPerMillion: 0m,
            CompletionCostPerMillion: 0m,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: true),
        new(
            "anthropic/claude-sonnet-4",
            "Claude Sonnet 4",
            ContextWindowTokens: 200000,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 3m,
            CompletionCostPerMillion: 15m,
            SupportsVision: true,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: true),
        new(
            "standalone-model",
            "Standalone Model",
            ContextWindowTokens: 131072,
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 1m,
            CompletionCostPerMillion: 2m,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: true)
    ];

    [Fact]
    public void AgentProfileModelCatalogHelper_FormatsStatusGroupsAndResolvesCompatibleFallback()
    {
        var catalog = CreateOpenRouterSampleCatalog();

        var state = AgentProfileModelCatalogHelper.BuildViewState(
            catalog,
            LlmProviderType.OpenAiCompatible,
            showOnlyCompatibleModels: true,
            selectedCategoryKey: null);

        Assert.True(state.IsCapabilityFilterActive);
        Assert.True(state.UseOptGroups);
        Assert.Equal(3, state.CompatibleCount);
        Assert.Equal(5, state.TotalCount);
        Assert.Equal("OpenAI-Compatible Gateway connected (3 compatible / 5 total models)",
            AgentProfileModelCatalogHelper.FormatConnectionStatus("OpenAI-Compatible Gateway", state));
        Assert.Equal(
            ["Free (1)", "anthropic (1)", "deepseek (1)", "Other (1)"],
            state.DisplayedGroups.Select(g => g.DisplayLabel).ToArray());

        // Fallback skips incompatible google/imagen-4:free and openai/no-tools-chat
        Assert.Equal(
            "deepseek/deepseek-r1:free",
            AgentProfileModelCatalogHelper.ResolveFallbackCrucibleModel(state, catalog, "fallback"));

        // Non-OpenAI provider keeps flat list
        var ollamaState = AgentProfileModelCatalogHelper.BuildViewState(
            catalog,
            LlmProviderType.OllamaRouter,
            showOnlyCompatibleModels: true,
            selectedCategoryKey: null);
        Assert.False(ollamaState.UseOptGroups);
        Assert.False(ollamaState.IsCapabilityFilterActive);
        Assert.Equal(5, ollamaState.DisplayedModels.Count);
    }

    [Fact]
    public void AgentProfilesTab_OpenRouterCatalog_RendersFreeAndCompanyOptGroupsAndCompatibilityToggle()
    {
        var catalog = CreateOpenRouterSampleCatalog();
        _catalogService.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(catalog);

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        Assert.Contains("OpenAI-Compatible Gateway connected (3 compatible / 5 total models)", cut.Markup);

        var matrixSelect = cut.Find(".matrix-model-select");
        var matrixOptGroupLabels = matrixSelect.QuerySelectorAll("optgroup").Select(g => g.GetAttribute("label") ?? string.Empty).ToArray();
        Assert.Equal(["Free (1)", "anthropic (1)", "deepseek (1)", "Other (1)"], matrixOptGroupLabels);
        Assert.DoesNotContain("google/imagen-4:free", matrixSelect.InnerHtml);
        Assert.DoesNotContain("openai/no-tools-chat", matrixSelect.InnerHtml);

        var profileCard = cut.Find("[data-profile-id='implementation']");
        var profileSelect = profileCard.QuerySelector("select.font-mono.profile-control-full");
        Assert.NotNull(profileSelect);
        var profileOptGroupLabels = profileSelect!.QuerySelectorAll("optgroup").Select(g => g.GetAttribute("label") ?? string.Empty).ToArray();
        Assert.Equal(["Free (1)", "anthropic (1)", "deepseek (1)", "Other (1)"], profileOptGroupLabels);

        // Toggle off "Compatible models only (text + tools)" -> incompatible models appear
        cut.Find("#chk-compatible-models-only").Change(false);

        Assert.Contains("OpenAI-Compatible Gateway connected (5 models available)", cut.Markup);
        var updatedMatrixSelect = cut.Find(".matrix-model-select");
        Assert.Contains("google/imagen-4:free", updatedMatrixSelect.InnerHtml);
        Assert.Contains("openai/no-tools-chat", updatedMatrixSelect.InnerHtml);
        var expandedGroupLabels = updatedMatrixSelect.QuerySelectorAll("optgroup").Select(g => g.GetAttribute("label") ?? string.Empty).ToArray();
        Assert.Equal(["Free (2)", "anthropic (1)", "deepseek (1)", "google (1)", "openai (1)", "Other (1)"], expandedGroupLabels);
    }

    [Fact]
    public void AgentProfilesTab_WhenSavedModelIsFilteredOut_PreservesConfiguredFallbackAndBadges()
    {
        using (var db = new AppDbContext(_dbOptions))
        {
            var impl = db.AgentProfiles.First(p => p.Id == StandardStageIds.Implementation);
            impl.ModelName = "deepseek/deepseek-r1:free";
            var triage = db.AgentProfiles.First(p => p.Id == StandardStageIds.Triage);
            triage.ModelName = "openai/no-tools-chat";
            db.SaveChanges();
        }

        var catalog = CreateOpenRouterSampleCatalog();
        _catalogService.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(catalog);

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Triage saved model is incompatible -> hidden from compatible list, so fallback option is emitted and selected
        var triageSelect = cut.Find("[data-profile-id='triage'] select.font-mono.profile-control-full");
        Assert.Contains("openai/no-tools-chat (Configured)", triageSelect.InnerHtml);
        Assert.Equal("openai/no-tools-chat", triageSelect.GetAttribute("value"));

        // Filter category to "anthropic" -> implementation's saved deepseek model is hidden from displayed list,
        // so it emits "(Configured)" fallback without losing selection or thinking capability badge
        cut.Find("#select-model-category").Change("anthropic");

        var implCard = cut.Find("[data-profile-id='implementation']");
        var implSelect = implCard.QuerySelector("select.font-mono.profile-control-full");
        Assert.NotNull(implSelect);
        Assert.Contains("deepseek/deepseek-r1:free (Configured)", implSelect!.InnerHtml);
        Assert.Equal("deepseek/deepseek-r1:free", implSelect.GetAttribute("value"));
        Assert.Contains("Reasoning: low, high", implCard.TextContent);

        // Difficulty Matrix Coder cell also preserves configured fallback
        var matrixCoderSelect = cut.Find(".matrix-role-cell[data-difficulty='Standard'][data-matrix-role='CoderImplementation'] .matrix-model-select");
        Assert.Contains("deepseek/deepseek-r1:free (Configured)", matrixCoderSelect.InnerHtml);
    }

    [Fact]
    public void AgentProfilesTab_AcpToCrucibleHarnessSwitch_SelectsCompatibleFallbackModel()
    {
        var catalog = CreateOpenRouterSampleCatalog();
        _catalogService.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(catalog);

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Profile card: Crucible -> ACP -> Crucible
        var implCard = cut.Find("[data-profile-id='implementation']");
        implCard.QuerySelector("select.harness-select")!.Change(StandardHarnessIds.Acp);
        cut.Find("[data-profile-id='implementation'] select.harness-select").Change(StandardHarnessIds.Crucible);

        var updatedImplSelect = cut.Find("[data-profile-id='implementation'] select.font-mono.profile-control-full");
        Assert.Equal("deepseek/deepseek-r1:free", updatedImplSelect.GetAttribute("value"));

        // Difficulty Matrix: Crucible -> ACP -> Crucible
        var archHarnessSelect = cut.Find(".matrix-role-cell[data-difficulty='Standard'][data-matrix-role='ArchitectureAndReview'] .matrix-harness-select");
        archHarnessSelect.Change(StandardHarnessIds.Acp);
        cut.Find(".matrix-role-cell[data-difficulty='Standard'][data-matrix-role='ArchitectureAndReview'] .matrix-harness-select")
            .Change(StandardHarnessIds.Crucible);

        var updatedMatrixSelect = cut.Find(".matrix-role-cell[data-difficulty='Standard'][data-matrix-role='ArchitectureAndReview'] .matrix-model-select");
        Assert.Equal("deepseek/deepseek-r1:free", updatedMatrixSelect.GetAttribute("value"));
    }

    [Fact]
    public void AgentProfileModelCatalogHelper_ResolveFallbackCrucibleModel_PrefersCompatibleInAllModelsOverIncompatibleDisplayed()
    {
        var catalog = CreateOpenRouterSampleCatalog();

        // Filter to "google" with compatibility filter disabled -> DisplayedModels only has incompatible google/imagen-4:free
        var state = AgentProfileModelCatalogHelper.BuildViewState(
            catalog,
            LlmProviderType.OpenAiCompatible,
            showOnlyCompatibleModels: false,
            selectedCategoryKey: "google");

        var displayed = Assert.Single(state.DisplayedModels);
        Assert.Equal("google/imagen-4:free", displayed.ModelId);
        Assert.False(displayed.IsAgentCompatible);

        var fallback = AgentProfileModelCatalogHelper.ResolveFallbackCrucibleModel(state, catalog, "fallback");
        Assert.Equal("deepseek/deepseek-r1:free", fallback);
    }

    [Fact]
    public void AgentProfilesTab_RefreshModelsRemovingSelectedCategory_NormalizesSelectionToAllModels()
    {
        var initialCatalog = CreateOpenRouterSampleCatalog();
        var reducedCatalog = initialCatalog
            .Where(m => !m.ModelId.StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        _catalogService.SetupSequence(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(initialCatalog)
            .ReturnsAsync(reducedCatalog)
            .ReturnsAsync(initialCatalog);

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        // Select "anthropic" category
        cut.Find("#select-model-category").Change("anthropic");
        Assert.Equal("anthropic", cut.Find("#select-model-category").GetAttribute("value"));

        // Refresh catalog -> anthropic is gone -> category resets to __all__
        cut.FindAll("button.agent-provider-btn").Single(b => b.TextContent.Contains("Refresh Models")).Click();
        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, cut.Find("#select-model-category").GetAttribute("value"));

        // Refresh again with anthropic restored -> category remains __all__ (does not snap back to anthropic)
        cut.FindAll("button.agent-provider-btn").Single(b => b.TextContent.Contains("Refresh Models")).Click();
        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, cut.Find("#select-model-category").GetAttribute("value"));
    }

    [Fact]
    public void AgentProfilesTab_WhenAllModelsIncompatible_ShowsZeroCompatibleAndDisabledPlaceholderAndPreservesConfigured()
    {
        var incompatibleCatalog = new List<AvailableModelInfo>
        {
            new("google/imagen-4:free", "Imagen 4 Free", ContextWindowTokens: 4096, ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0m, CompletionCostPerMillion: 0m, SupportsTextInput: true, SupportsTextOutput: false, SupportsTools: false),
            new("openai/no-tools-chat", "No Tools Chat", ContextWindowTokens: 32768, ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0.1m, CompletionCostPerMillion: 0.2m, SupportsTextInput: true, SupportsTextOutput: true, SupportsTools: false)
        };
        _catalogService.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(incompatibleCatalog);

        var cut = Render<AgentProfilesTab>(p => p.Add(x => x.Scope, AgentProfilesTab.ProfileScope.Global));

        Assert.Contains("OpenAI-Compatible Gateway connected (0 compatible / 2 total models)", cut.Markup);

        var profileSelect = cut.Find("[data-profile-id='implementation'] select.font-mono.profile-control-full");
        Assert.Contains("anthropic/claude-sonnet-4 (Configured)", profileSelect.InnerHtml);
        Assert.Contains("No matching models (adjust filter above)", profileSelect.InnerHtml);

        var matrixSelect = cut.Find(".matrix-model-select");
        Assert.Contains("No matching models (adjust filter above)", matrixSelect.InnerHtml);

        // Uncheck compatibility filter -> incompatible models become selectable
        cut.Find("#chk-compatible-models-only").Change(false);
        Assert.Contains("OpenAI-Compatible Gateway connected (2 models available)", cut.Markup);
        var updatedProfileSelect = cut.Find("[data-profile-id='implementation'] select.font-mono.profile-control-full");
        Assert.DoesNotContain("No matching models (adjust filter above)", updatedProfileSelect.InnerHtml);
        Assert.Contains("google/imagen-4:free", updatedProfileSelect.InnerHtml);
        Assert.Contains("openai/no-tools-chat", updatedProfileSelect.InnerHtml);
    }

    [Fact]
    public void ModelCatalogFilterState_And_ParsingHelpers_BehaveConsistently()
    {
        Assert.True(AgentProfileModelCatalogHelper.ParseCompatibleToggleValue(true, false));
        Assert.False(AgentProfileModelCatalogHelper.ParseCompatibleToggleValue("false", true));
        Assert.False(AgentProfileModelCatalogHelper.ParseCompatibleToggleValue(null, true));

        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, AgentProfileModelCatalogHelper.ParseSelectedCategoryValue(null));
        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, AgentProfileModelCatalogHelper.ParseSelectedCategoryValue("   "));
        Assert.Equal("anthropic", AgentProfileModelCatalogHelper.ParseSelectedCategoryValue("  anthropic  "));

        var openAiCatalog = CreateOpenRouterSampleCatalog();
        Assert.Equal(LlmProviderType.OpenAiCompatible, AgentProfileModelCatalogHelper.InferProviderType(openAiCatalog));
        Assert.Equal(LlmProviderType.Ollama, AgentProfileModelCatalogHelper.InferProviderType([new("qwen3:8b", "qwen3:8b")]));

        var state = new ModelCatalogFilterState();
        Assert.True(state.ShowOnlyCompatibleModels);
        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, state.SelectedCategoryKey);

        state.SetSelectedCategoryKey("anthropic");
        var anthropicView = state.BuildViewState(openAiCatalog);
        Assert.Equal("anthropic", anthropicView.SelectedCategoryKey);
        Assert.Single(anthropicView.DisplayedModels);

        // Switching to a catalog without anthropic normalizes category back to All
        state.NormalizeCategory(
            [
                new("deepseek/deepseek-r1:free", "DeepSeek R1", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 0m, CompletionCostPerMillion: 0m),
                new("meta/llama-3.3-70b", "Llama 3.3", ProviderType: LlmProviderType.OpenAiCompatible, PromptCostPerMillion: 1m, CompletionCostPerMillion: 2m)
            ],
            LlmProviderType.OpenAiCompatible);
        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, state.SelectedCategoryKey);

        state.SetSelectedCategoryKey(OpenAiModelGroupingHelper.FreeCategoryKey);
        state.SetShowOnlyCompatibleModels(false, openAiCatalog, LlmProviderType.OpenAiCompatible);
        Assert.False(state.ShowOnlyCompatibleModels);
        Assert.Equal(OpenAiModelGroupingHelper.FreeCategoryKey, state.SelectedCategoryKey);

        state.ResetCategory();
        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, state.SelectedCategoryKey);

        Assert.Equal("chk-compatible-models-only", AgentProfileModelCatalogHelper.BuildFilterElementId(null, AgentProfileModelCatalogHelper.CompatibleToggleBaseId));
        Assert.Equal("chk-compatible-models-only", AgentProfileModelCatalogHelper.BuildFilterElementId("   ", AgentProfileModelCatalogHelper.CompatibleToggleBaseId));
        Assert.Equal("wizard-chk-compatible-models-only", AgentProfileModelCatalogHelper.BuildFilterElementId(" wizard ", AgentProfileModelCatalogHelper.CompatibleToggleBaseId));
        Assert.Equal("wizard-select-model-category", AgentProfileModelCatalogHelper.BuildFilterElementId("wizard", AgentProfileModelCatalogHelper.CategorySelectBaseId));

        state.SetSelectedCategoryKey("anthropic");
        state.SetShowOnlyCompatibleModels(true, openAiCatalog);
        Assert.True(state.ShowOnlyCompatibleModels);
        Assert.Equal("anthropic", state.SelectedCategoryKey);

        state.NormalizeCategory([new("qwen3:8b", "qwen3:8b")]);
        Assert.Equal(OpenAiModelGroupingHelper.AllCategoryKey, state.SelectedCategoryKey);
    }
}
