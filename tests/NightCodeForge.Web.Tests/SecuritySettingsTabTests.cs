using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class SecuritySettingsTabTests : BunitContext
{
    private readonly InMemorySecuritySettingsService _securitySettings;
    private readonly ToastService _toastService;
    private readonly Mock<ILlmModelCatalogService> _catalogMock;

    public SecuritySettingsTabTests()
    {
        _securitySettings = new InMemorySecuritySettingsService();
        _toastService = TestServices.CreateToastService();

        _catalogMock = new Mock<ILlmModelCatalogService>();
        _catalogMock.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AvailableModelInfo("jetelain/Flint", "Flint")]);

        Services.AddSingleton<ISecuritySettingsService>(_securitySettings);
        Services.AddSingleton<ILlmModelCatalogService>(_catalogMock.Object);
        Services.AddSingleton(_toastService);
        TestServices.AddDefaultWebUiServices(Services);
    }

    [Fact]
    public void SecuritySettingsTab_GlobalAndWorkspaceSaveResetAndPresets_WorkEndToEnd()
    {
        // Global render
        var globalCut = Render<SecuritySettingsTab>(p => p.Add(x => x.WorkspaceId, (int?)null));

        Assert.Contains("Global System Defaults", globalCut.Find("#security-scope-badge").TextContent);

        // Live catalog indicator shows Flint preset is Available and Gemma-4 is Not in Catalog
        Assert.Contains("Available", globalCut.Find("#btn-preset-judge-flint").TextContent);
        Assert.Contains("Not in Catalog", globalCut.Find("#btn-preset-judge-gemma4").TextContent);

        // Select Flint preset, adjust SAST timeout & add ignored rule, then save
        globalCut.Find("#btn-preset-judge-flint").Click();
        globalCut.Find("#input-sast-timeout").Change("240");
        globalCut.Find("#input-sast-ignore-rules").Input("DS126858");
        globalCut.Find("#btn-add-sast-ignore-rules").Click();
        globalCut.Find("#btn-save-security-settings").Click();

        var globalSaved = _securitySettings.GetSettings(null);
        Assert.Equal("jetelain/Flint", globalSaved.Guardrail.ExplicitJudgeModelId);
        Assert.Equal(240, globalSaved.Sast.TimeoutSeconds);
        Assert.Contains("DS126858", globalSaved.Sast.IgnoreRules);

        // Workspace render initially inherits global and disables Reset
        var wsCut = Render<SecuritySettingsTab>(p => p
            .Add(x => x.WorkspaceId, 42)
            .Add(x => x.WorkspaceName, "SecureWorkspace"));

        Assert.Contains("Inherited from Global", wsCut.Find("#security-scope-badge").TextContent);
        Assert.True(wsCut.Find("#btn-reset-security-settings").HasAttribute("disabled"));

        // Modify guardrail timeout + add safe domain and save workspace override
        wsCut.Find("#input-guardrail-timeout").Change("450");
        wsCut.Find("#input-safe-domains").Input("internal.corp");
        wsCut.Find("#btn-add-safe-domains").Click();
        wsCut.Find("#btn-save-security-settings").Click();

        Assert.True(_securitySettings.HasWorkspaceOverride(42));
        Assert.Contains("Workspace Override", wsCut.Find("#security-scope-badge").TextContent);
        Assert.False(wsCut.Find("#btn-reset-security-settings").HasAttribute("disabled"));

        var wsSaved = _securitySettings.GetSettings(42);
        Assert.Equal(450, wsSaved.Guardrail.TimeoutSeconds);
        Assert.Contains("internal.corp", wsSaved.Guardrail.WellKnownSafeDomains);
        Assert.Equal(300, _securitySettings.GetSettings(null).Guardrail.TimeoutSeconds);

        // Reset workspace override back to global defaults
        wsCut.Find("#btn-reset-security-settings").Click();
        Assert.False(_securitySettings.HasWorkspaceOverride(42));
        Assert.Contains("Inherited from Global", wsCut.Find("#security-scope-badge").TextContent);
    }

    [Fact]
    public void SecuritySettingsTab_InvalidTimeout_DisplaysValidationError()
    {
        var cut = Render<SecuritySettingsTab>(p => p.Add(x => x.WorkspaceId, (int?)null));

        cut.Find("#input-sast-timeout").Change("0");
        cut.Find("#btn-save-security-settings").Click();

        var err = cut.Find("#security-settings-error");
        Assert.Contains("Timeout must be greater than 0", err.TextContent);
    }

    [Fact]
    public void SecuritySettingsTab_DeduplicatesDatalist_CachesCatalog_ClearsPendingInputsOnSwitch_SupportsEnterAndDuplicates_AndValidatesGuardrailThresholds()
    {
        var cut = Render<SecuritySettingsTab>(p => p
            .Add(x => x.WorkspaceId, 1)
            .Add(x => x.WorkspaceName, "WsOne"));

        // Catalog queried only once even across re-renders
        _catalogMock.Verify(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()), Times.Once);

        // Datalist has no duplicate jetelain/Flint option
        var options = cut.FindAll("#judge-model-catalog-options option")
            .Select(o => o.GetAttribute("value"))
            .ToList();
        Assert.Equal(1, options.Count(v => string.Equals(v, SecurityPresentationHelper.PresetFlintModelId, StringComparison.OrdinalIgnoreCase)));

        // Enter key adds rule; duplicate entry clears input and shows info toast
        var rulesInput = cut.Find("#input-sast-ignore-rules");
        rulesInput.Input("DS999001");
        rulesInput.KeyDown("Enter");
        Assert.Contains("DS999001", cut.Find("#list-editor-sast-ignore-rules").TextContent);
        Assert.Equal(string.Empty, cut.Find("#input-sast-ignore-rules").GetAttribute("value") ?? string.Empty);

        cut.Find("#input-sast-ignore-rules").Input("DS999001");
        cut.Find("#btn-add-sast-ignore-rules").Click();
        Assert.Equal(string.Empty, cut.Find("#input-sast-ignore-rules").GetAttribute("value") ?? string.Empty);
        Assert.Contains(_toastService.Toasts, t => t.Title == "Entry Already Present");

        // Typing pending text then switching WorkspaceId clears pending input and does not re-query catalog
        cut.Find("#input-safe-domains").Input("pending.example");
        cut.Render(p => p
            .Add(x => x.WorkspaceId, 2)
            .Add(x => x.WorkspaceName, "WsTwo"));

        Assert.Equal(string.Empty, cut.Find("#input-safe-domains").GetAttribute("value") ?? string.Empty);
        _catalogMock.Verify(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()), Times.Once);

        // Invalid guardrail threshold is validated consistently in InMemorySecuritySettingsService
        cut.Find("#input-max-changed-files").Change("0");
        cut.Find("#btn-save-security-settings").Click();
        Assert.Contains("MaxChangedFiles", cut.Find("#security-settings-error").TextContent);
    }
}
