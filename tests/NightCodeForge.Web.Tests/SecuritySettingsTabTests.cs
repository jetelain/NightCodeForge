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
            .ReturnsAsync([
                new AvailableModelInfo("qwen2.5-coder:32b", "Qwen 2.5 Coder"),
                new AvailableModelInfo("llama3.3:70b", "Llama 3.3")
            ]);

        Services.AddSingleton<ISecuritySettingsService>(_securitySettings);
        Services.AddSingleton<ILlmModelCatalogService>(_catalogMock.Object);
        Services.AddSingleton(_toastService);
        TestServices.AddDefaultWebUiServices(Services);
    }

    [Fact]
    public void SecuritySettingsTab_GlobalAndWorkspaceSaveResetAndCatalogSelection_WorkEndToEnd()
    {
        // Global render
        var globalCut = Render<SecuritySettingsTab>(p => p.Add(x => x.WorkspaceId, (int?)null));

        Assert.Contains("Global System Defaults", globalCut.Find("#security-scope-badge").TextContent);
        Assert.DoesNotContain("jetelain", globalCut.Markup, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(globalCut.FindAll("#security-llm-judge-warning"));
        Assert.Equal("Not Selected", globalCut.Find("#judge-model-availability-badge").TextContent.Trim());

        // Enable LLM judge without a model -> configuration warning appears; selecting a catalog model clears it
        globalCut.Find("#chk-guardrail-llm-judge").Change(true);
        var warning = globalCut.Find("#security-llm-judge-warning");
        Assert.Contains("no judge model is selected", warning.TextContent, StringComparison.OrdinalIgnoreCase);

        globalCut.Find("button[data-judge-model='llama3.3:70b']").Click();
        Assert.Empty(globalCut.FindAll("#security-llm-judge-warning"));
        Assert.Contains("Available", globalCut.Find("#judge-model-availability-badge").TextContent);

        globalCut.Find("#input-sast-timeout").Change("240");
        globalCut.Find("#input-sast-ignore-rules").Input("DS126858");
        globalCut.Find("#btn-add-sast-ignore-rules").Click();
        globalCut.Find("#btn-save-security-settings").Click();

        var globalSaved = _securitySettings.GetSettings(null);
        Assert.True(globalSaved.Guardrail.EnableLlmJudge);
        Assert.Equal("llama3.3:70b", globalSaved.Guardrail.ExplicitJudgeModelId);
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

        // Datalist has no duplicate option and zero jetelain/* presets
        var options = cut.FindAll("#judge-model-catalog-options option")
            .Select(o => o.GetAttribute("value"))
            .ToList();
        Assert.Equal(1, options.Count(v => string.Equals(v, "llama3.3:70b", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(options, v => v != null && v.Contains("jetelain", StringComparison.OrdinalIgnoreCase));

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

    [Fact]
    public async Task SecuritySettingsTab_FlushesPendingListInputOnSave_SupportsResetToGlobalAndChipRemoval_LiveJudgeBadge_AndExternalReloadBanner()
    {
        // Configure non-default Global safe domains so workspace Reset to Global can verify Global inheritance
        var globalDefaults = new NightCodeForge.Core.Security.SecuritySettings();
        globalDefaults.Guardrail.WellKnownSafeDomains.Add("global-custom.example");
        await _securitySettings.UpdateSettingsAsync(globalDefaults, workspaceId: null);

        var cut = Render<SecuritySettingsTab>(p => p
            .Add(x => x.WorkspaceId, 7)
            .Add(x => x.WorkspaceName, "WsSeven"));

        // 1. Live judge model availability updates on Input without requiring blur
        var judgeInput = cut.Find("#input-guardrail-judge-model");
        judgeInput.Input("qwen2.5-coder:32b");
        Assert.Contains("Available", cut.Find("#judge-model-availability-badge").TextContent);

        // 2. Typing into list input and clicking Save directly flushes pending input automatically
        cut.Find("#input-safe-domains").Input("pending-save.example");
        cut.Find("#btn-save-security-settings").Click();

        var saved = _securitySettings.GetSettings(7);
        Assert.Contains("pending-save.example", saved.Guardrail.WellKnownSafeDomains);
        Assert.Equal(string.Empty, cut.Find("#input-safe-domains").GetAttribute("value") ?? string.Empty);

        // 3. Chip remove button deletes an item from the list
        var removeButtons = cut.FindAll("#list-editor-safe-domains .btn-chip-remove");
        Assert.Contains(removeButtons, b => (b.GetAttribute("title") ?? string.Empty).Contains("pending-save.example"));
        removeButtons.First(b => (b.GetAttribute("title") ?? string.Empty).Contains("pending-save.example")).Click();
        Assert.DoesNotContain("pending-save.example", cut.Find("#list-editor-safe-domains").TextContent);

        // 4. Resetting single list in workspace mode restores Global defaults (preserving global-custom.example)
        cut.Find("#btn-reset-safe-domains").Click();
        Assert.Contains("global-custom.example", cut.Find("#list-editor-safe-domains").TextContent);

        // 5. External update while form is dirty shows reload banner without clobbering unsaved edits
        cut.Find("#input-sast-timeout").Change("240");
        var externalUpdate = new NightCodeForge.Core.Security.SecuritySettings();
        externalUpdate.Sast.TimeoutSeconds = 999;
        await _securitySettings.UpdateSettingsAsync(externalUpdate, workspaceId: 7);

        var banner = cut.Find("#security-external-update-banner");
        Assert.Contains("updated externally", banner.TextContent);
        Assert.Equal("240", cut.Find("#input-sast-timeout").GetAttribute("value"));

        cut.Find("#btn-reload-security-settings").Click();
        Assert.Empty(cut.FindAll("#security-external-update-banner"));
        Assert.Equal("999", cut.Find("#input-sast-timeout").GetAttribute("value"));
    }

    [Fact]
    public async Task SecuritySettingsTab_SparseWorkspaceAllowlist_ReceivesGlobalUpdates_WhileFullWorkspaceOverrideIgnoresThem()
    {
        // 1. Add a 1-click allowlist domain on Workspace 9 without saving a full workspace override
        await _securitySettings.AddWellKnownDomainAsync("ws-sparse.example", workspaceId: 9);

        var cut = Render<SecuritySettingsTab>(p => p
            .Add(x => x.WorkspaceId, 9)
            .Add(x => x.WorkspaceName, "WsNine"));

        Assert.Contains("Workspace Override", cut.Find("#security-scope-badge").TextContent);
        Assert.Contains("ws-sparse.example", cut.Find("#list-editor-safe-domains").TextContent);

        // 2. Global update while clean auto-reloads inherited scalars and preserves sparse allowlist
        var globalUpdate1 = new NightCodeForge.Core.Security.SecuritySettings();
        globalUpdate1.Sast.TimeoutSeconds = 777;
        await _securitySettings.UpdateSettingsAsync(globalUpdate1, workspaceId: null);

        Assert.Equal("777", cut.Find("#input-sast-timeout").GetAttribute("value"));
        Assert.Contains("ws-sparse.example", cut.Find("#list-editor-safe-domains").TextContent);
        Assert.Empty(cut.FindAll("#security-external-update-banner"));

        // 3. Global update while dirty shows reload banner without clobbering unsaved edits
        cut.Find("#input-sast-timeout").Change("333");
        var globalUpdate2 = new NightCodeForge.Core.Security.SecuritySettings();
        globalUpdate2.Sast.TimeoutSeconds = 888;
        await _securitySettings.UpdateSettingsAsync(globalUpdate2, workspaceId: null);

        Assert.NotEmpty(cut.FindAll("#security-external-update-banner"));
        Assert.Equal("333", cut.Find("#input-sast-timeout").GetAttribute("value"));

        // 4. Save Workspace 9 to promote it to a full workspace override, then global updates are ignored
        cut.Find("#btn-save-security-settings").Click();
        Assert.Equal("333", cut.Find("#input-sast-timeout").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#security-external-update-banner"));

        var globalUpdate3 = new NightCodeForge.Core.Security.SecuritySettings();
        globalUpdate3.Sast.TimeoutSeconds = 555;
        await _securitySettings.UpdateSettingsAsync(globalUpdate3, workspaceId: null);

        Assert.Equal("333", cut.Find("#input-sast-timeout").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#security-external-update-banner"));
    }

    [Fact]
    public async Task SecuritySettingsTab_EmptyCatalogWithExplicitJudgeModel_StillRendersClearButtonAndClearsSelection()
    {
        var initial = new NightCodeForge.Core.Security.SecuritySettings();
        initial.Guardrail.EnableLlmJudge = true;
        initial.Guardrail.ExplicitJudgeModelId = "custom/judge-model";
        await _securitySettings.UpdateSettingsAsync(initial, workspaceId: null);

        _catalogMock.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AvailableModelInfo>());

        var cut = Render<SecuritySettingsTab>(p => p.Add(x => x.WorkspaceId, (int?)null));

        Assert.Equal("custom/judge-model", cut.Find("#input-guardrail-judge-model").GetAttribute("value"));
        Assert.Equal("Catalog Unavailable", cut.Find("#judge-model-availability-badge").TextContent.Trim());

        var clearBtn = cut.Find("#btn-clear-judge-model");
        clearBtn.Click();

        Assert.Equal(string.Empty, cut.Find("#input-guardrail-judge-model").GetAttribute("value") ?? string.Empty);
        Assert.Empty(cut.FindAll("#btn-clear-judge-model"));
    }
}
