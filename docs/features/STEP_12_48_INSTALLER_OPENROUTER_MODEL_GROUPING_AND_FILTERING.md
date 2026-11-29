# 🧭 Step 12.48: OpenRouter Model Grouping ("Free" & Company), Capability Filtering (Wizard & Agent Settings)

> **Phase 12 Implementation Step (Extend Features - Deep Integrations & Remote Experience)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `src/NightCodeForge.Installer`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Web.Tests`, `tests/NightCodeForge.Installer.Tests` | *Status:* Completed

---

## 1. Executive Objective

When configuring **OpenRouter** (`https://openrouter.ai/api/v1`), `GET /api/v1/models` returns 300+ models across dozens of providers, including image-generation, audio, embedding, and non-tool-calling models. Currently:
- In the **Installer Setup Wizard** ([`WizardStep4AiFleetViewModel`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep4AiFleetViewModel.cs)), all discovered models appear in a single flat `FilteredDiscoveredModels` list with only a plain text box filter.
- In the **Web Agent Configuration Page** ([`AgentProfilesTab.razor`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor)), both the Difficulty Matrix (`matrix-model-select`) and individual Agent Profile cards render flat `<select>` dropdowns over `_availableModels`.

This step improves model discovery and selection across **both** the **Installer Wizard** and the **Web Agent Configuration Page** by:
1. **Capability Filtering (Usable Agent Models Only):** Parse modality and parameter capabilities from `/models` payloads and filter out models that NightCodeForge cannot use for agentic coding workflows (requiring text input, text output, and tool/function-calling support when capability metadata is provided).
2. **Company Grouping (by Model ID Prefix) & Special `"Free"` Category:** Group discovered models by their company/provider prefix (e.g., `anthropic`, `openai`, `google`, `deepseek`, `meta-llama`, `qwen`, `mistralai`) and surface a special **`"Free"`** category for zero-cost models across both the Installer Wizard and the Web Agent Configuration page.

---

## 2. Shared Capability Parsing, Compatibility Filtering & Categorization

### 2.1 Extending `AvailableModelInfo` & `OpenAiDiscoveredModel`
Add capability and categorization properties to [`AvailableModelInfo`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Interfaces/ILlmModelCatalogService.cs#L5-L17) (with default parameter values) and [`OpenAiDiscoveredModel`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/Core/Models/InstallerModels.cs#L292-L326):
- `bool? SupportsTextInput = null` / `bool? SupportsTextOutput = null`: Nullable tri-state (`true` = `"text"` present in modality metadata, `false` = modality metadata present without `"text"`, `null` = not reported by endpoint). Derived from `architecture.input_modalities` / `architecture.output_modalities` (or top-level equivalents) or `architecture.modality` (e.g., `"text->text"`, `"text+image->text"`).
- `bool? SupportsTools = null`: Nullable tri-state (`true` = `supported_parameters` contains `"tools"` case-insensitively, `false` = `supported_parameters` present without `"tools"`, `null` = `supported_parameters` not reported).
- `bool HasCapabilityMetadata` (computed): `SupportsTextInput.HasValue || SupportsTextOutput.HasValue || SupportsTools.HasValue`.
- `bool IsAgentCompatible` (computed): `SupportsTextInput != false && SupportsTextOutput != false && SupportsTools != false`.
  - Using tri-state booleans ensures endpoints with partial metadata (e.g., LiteLLM or vLLM returning `architecture` without `supported_parameters`) do not have all models falsely rejected as tool-incompatible, while minimal `/v1/models` payloads (OpenAI, LM Studio) remain compatible.
- `string CompanyPrefix` (computed): Trimmed substring before the first `/` in `ModelId` (e.g., `anthropic/claude-sonnet-4` -> `anthropic`); `"Other"` when `ModelId` contains no `/` or the prefix is empty. Group matching should be case-insensitive.
- `bool IsFree` (computed): `true` only when `PromptCostPerMillion == 0m && CompletionCostPerMillion == 0m` (covers OpenRouter `:free` models returning `"0"` pricing; `null` pricing represents unknown cost and must not be treated as free).

### 2.2 Parsing, Catalog Preservation & Default Selection
- Update both [`OpenAiModelsResponseParser.Parse`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/Inference/OpenAiModelsResponseParser.cs#L15) and [`OpenAiProviderConfigurationService.TryParseModelsJson`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/Core/Services/OpenAiProviderConfigurationService.cs#L422-L538) to inspect `architecture.input_modalities`, `architecture.output_modalities`, `architecture.modality` (splitting on `->` to check input and output sides for `"text"`), and `supported_parameters` for `"tools"`, populating `SupportsTextInput`, `SupportsTextOutput`, and `SupportsTools`.
- In [`OpenAiCompatibleModelCatalogService.ApplyAllowedModelsFilter`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleModelCatalogService.cs#L337-L351), preserve `SupportsTextInput`, `SupportsTextOutput`, and `SupportsTools` from `matched` discovered models so capability metadata is not stripped when `AllowedModels` overrides are configured.
- In [`OpenAiDefaultModelSelector`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Inference/OpenAiDefaultModelSelector.cs#L10), prefer `IsAgentCompatible` models when selecting a default from discovered models (falling back to the full list only if none are compatible).

### 2.3 Shared Grouping & `"Free"` Category Helper
In `NightCodeForge.Core.Inference`, provide a shared `OpenAiModelGroupingHelper` (consumed by Web and Core):
- Filters to `IsAgentCompatible` when `onlyCompatible` is enabled.
- Builds ordered category groups:
  1. **`"Free"`** (special category): All compatible models where `IsFree == true`, included whenever at least one free compatible model exists. Note: free models also remain in their respective company prefix group so users browsing by company still see them.
  2. **Company prefix groups**: Distinct `CompanyPrefix` values sorted alphabetically (case-insensitive), with `"Other"` placed last.
- **Standalone Installer Constraint:** [`NightCodeForge.Installer.csproj`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/NightCodeForge.Installer.csproj) uses `PublishAot=true` and `AvaloniaUseCompiledBindingsByDefault=true` with no project reference to `NightCodeForge.Core`. Keep an aligned AOT- and compiled-binding-safe grouping/category helper and typed category option model (`x:DataType`) inside `NightCodeForge.Installer`.

---

## 3. Installer Wizard UI (`WizardStep4AiFleetView`)

### 3.1 ViewModel Filtering & Grouping (`WizardStep4AiFleetViewModel`)
Update [`WizardStep4AiFleetViewModel`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep4AiFleetViewModel.cs):
- **Compatible-only toggle (default `true`):** `ShowOnlyCompatibleModels` (visible when discovered models carry capability metadata).
- **Category / Company Selector (`AvailableModelCategories` / `SelectedModelCategory`):**
  - Ordered as: `"All Models"`, `"Free (N)"` (when free models exist), then company prefixes alphabetically (`anthropic (14)`, `deepseek (6)`, `google (15)`, `openai (18)`, ..., `Other (N)`).
  - Selecting `"Free"` or a company prefix narrows `FilteredDiscoveredModels` across Default, Architect/Reviewer, and Coder/Implementation `ComboBox` controls (combined with `OpenAiModelFilter` text search).
- **Lifecycle, Count Feedback & Non-Destructive Filtering:**
  - Update `DiscoveredModelCountDisplay` (e.g., `"Showing 18 of 118 compatible models (320 total)"`).
  - `ClearDiscoveredModels()` must reset `AvailableModelCategories`, `SelectedModelCategory`, and capability-metadata visibility flags alongside `_allDiscoveredModels` and `FilteredDiscoveredModels`.
  - Changing filters must not clear already-entered `OpenAiDefaultModelId`, `OpenAiArchitectModelId`, or `OpenAiCoderModelId` values.
  - In `TestAndDiscoverOpenAiModelsAsync()` (lines 736–771), rebuild categories and apply the compatibility/category filters **before** auto-selecting an initial `OpenAiDefaultModelId`, selecting from compatible/filtered models rather than raw `result.Models[0]`.
  - Preserve existing `OpenAiDiscoveredModel.DisplayLabel` formatting (`$0/$0/M`) unless any display tweak is reflected in `NightCodeForge.Installer.Tests`.

### 3.2 Avalonia View (`WizardStep4AiFleetView.axaml`)
In [`WizardStep4AiFleetView.axaml`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/Views/Wizard/WizardStep4AiFleetView.axaml#L270-L355):
- Place the **Category / Company** `ComboBox` (with explicit `x:DataType` for compiled bindings) alongside the **Filter** `TextBox` (`OpenAiModelFilter`), plus a compact `"Compatible models only (text + tools)"` `CheckBox`.

---

## 4. Web Agent Configuration Page (`AgentProfilesTab.razor`)

Update [`AgentProfilesTab.razor`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor) (keeping grouping/filtering logic in a dedicated helper class in `NightCodeForge.Web.Services` or Core per `AGENTS.md` presentation separation rules, and placing any new CSS classes in `AgentProfilesTab.razor.css` with zero inline `<style>` or static `style="..."` attributes):
- **Preserve Full Metadata Catalog:** Keep `_availableModels` as the full unfiltered catalog so `GetThinkingBadge`, `GetVisionBadge`, and context-window lookups continue to resolve for already-configured models even when filtered out of dropdowns.
- **Compatibility Filtering & Status Strip:** When `_providerType == LlmProviderType.OpenAiCompatible` and discovered models carry capability metadata, filter dropdown options to `IsAgentCompatible == true` by default, with a toolbar toggle (`"Compatible models only (text + tools)"`) to view all raw models if desired. Update the provider connection status strip (around line 77) to show compatible vs. total model counts when capability filtering is active.
- **Grouped `<select>` Dropdowns with `"Free"` & Company `<optgroup>` Sections:**
  - In both the **Difficulty Matrix** (`matrix-model-select`, lines 293–304) and **Agent Profile cards** (`profile-control-full`, lines 486–495), render grouped `<optgroup>` sections when multiple groups exist (i.e. OpenRouter / OpenAI-compatible multi-vendor catalogs):
    - `<optgroup label="Free (N)">` at the top for zero-cost compatible models.
    - `<optgroup label="{company} (N)">` for each company prefix in alphabetical order (`"Other"` last).
  - **Configured Fallback Invariant:** Check whether a profile/cell's saved `ModelName` exists in the **currently displayed** model list (not the unfiltered `_availableModels` list) when deciding whether to emit the `@ModelName (Configured)` fallback `<option>`, so a saved model hidden by compatibility or company filtering stays selected and never snaps to another model.
  - **Harness-Switch Fallback:** When switching from Antigravity ACP to Crucible (lines 751 and 1110), resolve `fallbackCrucibleModel` from the compatible/displayed models first rather than raw `_availableModels.FirstOrDefault()`.
  - Optionally provide a compact category/company filter dropdown in the Agent Profiles toolbar when `OpenAiCompatible` has > 1 group.

---

## 5. Cross-Step Coordination Note
Steps **12.47** and **12.48** both extend `AvailableModelInfo`, `OpenAiDiscoveredModel`, `OpenAiModelsResponseParser`, `OpenAiCompatibleModelCatalogService`, and `OpenAiProviderConfigurationService`. Keep default values on new record parameters and use named arguments at call sites so either step can land independently without breaking positional construction.

---

## 6. Verification & Test Plan

- [x] **Infrastructure & Core Tests (`NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Core.Tests`):**
  - `OpenAiModelsResponseParserTests`: verify `SupportsTextInput`, `SupportsTextOutput`, `SupportsTools`, `HasCapabilityMetadata`, `IsAgentCompatible`, `CompanyPrefix`, and `IsFree` across OpenRouter payloads (text+image->text with tools, image-gen, audio, no-tools, `:free` models), partial metadata (`architecture` without `supported_parameters` -> `IsAgentCompatible == true`), minimal `/v1/models` payloads, top-level modality/array fallbacks, empty array fallback, and `null` / negative pricing (`IsFree == false`).
  - `OpenAiCompatibleModelCatalogServiceTests`: verify `ApplyAllowedModelsFilter` preserves `SupportsTextInput`, `SupportsTextOutput`, and `SupportsTools` from matched discovered models.
  - `OpenAiDefaultModelSelectorTests`: verify compatible models are preferred over incompatible models during default selection.
  - `OpenAiModelGroupingHelperTests`: verify `"Free"` group placement (and presence in company groups), case-insensitive alphabetical company ordering with `"Other"` last, `"free"` company-prefix separation, key trimming, and compatibility filtering.
- [x] **Installer Tests (`NightCodeForge.Installer.Tests`):**
  - `OpenAiProviderConfigurationServiceTests`, `OpenAiDiscoveredModelGroupingHelperTests`, and `SetupWizardViewModelTests`: verify `"Free"` category, company prefix filtering (including `"free"` prefix separation), `ShowOnlyCompatibleModels`, `ClearDiscoveredModels()` reset behavior, empty discovery category state, compatible default model auto-selection, and non-destructive filter changes.
- [x] **Web Tests (`NightCodeForge.Web.Tests`):**
  - `AgentProfilesTabTests`: verify `<optgroup label="Free ...">` and company `<optgroup>` rendering for OpenRouter-style catalogs, compatibility filtering toggle, category normalization on catalog refresh, preservation of custom/already-configured `ModelName` values when hidden by active filters (and disabled placeholder when all models are filtered out), and compatible fallback selection on ACP->Crucible harness switch.

---

## 7. Definition of Done (DoD) Checklist

- [x] Extend `AvailableModelInfo` and `OpenAiDiscoveredModel` with tri-state capability flags (`SupportsTextInput`, `SupportsTextOutput`, `SupportsTools`) plus `HasCapabilityMetadata`, `IsAgentCompatible`, `CompanyPrefix`, and `IsFree`, and parse them in `OpenAiModelsResponseParser` and `OpenAiProviderConfigurationService` while preserving capability metadata in `OpenAiCompatibleModelCatalogService.ApplyAllowedModelsFilter` and preferring compatible models in `OpenAiDefaultModelSelector`.
- [x] Implement `OpenAiModelGroupingHelper` (Core) and AOT-/compiled-binding-safe `OpenAiDiscoveredModelGroupingHelper` (Installer) with `"Free"` category + case-insensitive alphabetical company groups (`"Other"` last) without `"free"` company-prefix collisions.
- [x] Update `WizardStep4AiFleetViewModel` and `WizardStep4AiFleetView.axaml` with the compatibility toggle, category selector, count display, compatible initial default selection, non-destructive filter changes, and clean `ClearDiscoveredModels()` reset.
- [x] Update `AgentProfilesTab.razor`, `AgentProfilesTab.razor.css`, and `AgentProfileModelCatalogHelper` with capability filtering, connection strip counts, `"Free"` and company `<optgroup>` sections, category filter with refresh normalization, `(Configured)` fallback preservation + empty-filter placeholder, and compatible-first ACP->Crucible fallback resolution.
- [x] All unit and component tests pass (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`).
