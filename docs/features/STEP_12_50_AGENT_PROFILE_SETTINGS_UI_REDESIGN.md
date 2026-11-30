# 🎨 Step 12.50: Agent Profile Settings UI Redesign & Per-Role Difficulty Escalation

> **Feature Implementation Step — Settings UX Rationalization & Self-Contained Difficulty Inheritance**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.5B: Task Difficulty & Role Escalation Matrix](../archive/phase-12/STEP_12_5B_TASK_DIFFICULTY_AND_ROLE_ESCALATION_MATRIX.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.48: OpenRouter Model Grouping & Capability Filtering](STEP_12_48_INSTALLER_OPENROUTER_MODEL_GROUPING_AND_FILTERING.md) | [Step 12.49A: Hot-Swap LLM Provider & Live Options Reload](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Web.Tests`  
> *Status:* Implemented (Pending E2E Verification) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

The Agent Profile settings tab ([`AgentProfilesTab.razor`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor)) currently presents both a top-level **Role-Based Task Difficulty Escalation Matrix** (`#difficulty-escalation-matrix`) and five individual profile cards beneath it. This layout introduces four structural UX and domain problems:

1. **Duplicated `Standard` Controls:** Both the top Escalation Matrix and the individual profile cards below render `Harness`, `Model`, `Thinking Effort`, `Custom Thinking Token Budget`, and `OllamaRouter Target` for the `Standard` tier, creating visual clutter and user confusion over which section owns the baseline configuration.
2. **Hidden Cross-Role Coupling & Silent Divergence:** [`AgentProfileDifficultyMatrixHelper`](../../src/NightCodeForge.Web/Services/AgentProfileDifficultyMatrixHelper.cs) groups `task-review` and `code-review-fix` into a single `Architecture & Review` matrix cell that reads from `task-review` while overwriting both profiles on edit, whereas the profile cards below edit them separately. In addition, [`AgentProfile.ResolveForDifficulty`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs#L152-L193) implicitly falls back from `implementation` to `task-review` when `implementation` has no explicit override, while `task-review` and `code-review-fix` fall back to their own `Standard` tier.
3. **Arbitrary Ordering & Mixed Role Types:** Profiles are ordered alphabetically by `Id` (`code-review-fix`, `ideation`, `implementation`, `task-review`, `triage`), intermixing task-execution pipeline stages (which support difficulty escalation and ACP harness switching) with pre-pipeline and interactive roles (`triage`, `ideation`) that are pinned to `Crucible`.
4. **High Vertical Noise & Buried Save Action:** Five fully expanded cards beneath a 3-tier matrix (~3,500px+) mix high-frequency model/difficulty choices with low-frequency tuning (`Max Turns`, `Temperature`, `Security Tier`, 5 optimization flags, `System Prompt`), while the save action sits only at the top of the page.

This step removes the top Escalation Matrix, embeds a **3-row stacked difficulty layout** (`Standard`, `🔥 Difficult`, `⚡ Expert`) directly inside each pipeline role card with explicit **Inherit vs Customize** semantics, unifies domain difficulty inheritance to be strictly self-contained per role (`Standard -> Difficult -> Expert`), and streamlines page chrome without requiring a database schema migration.

---

## 2. Current Baseline & Architectural Inventory

- **Domain & Difficulty Resolution:**
  - [`AgentProfile`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs) (`DifficultyOverrides`, `ResolveForDifficulty`, `RequiresArchitectFallbackForDifficulty`, `CreateStandardGlobalProfiles`)
  - [`DifficultyStageOverride`](../../src/NightCodeForge.Core/Domain/DifficultyStageOverride.cs)
  - [`IWorkspaceRepository`](../../src/NightCodeForge.Core/Repositories/IWorkspaceRepository.cs)
  - [`DeterministicBuildStage`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicBuildStage.cs)
  - [`TaskWorkspacePreparer`](../../src/NightCodeForge.Core/Workflow/TaskWorkspacePreparer.cs)
- **Persistence & Startup Seeding:**
  - [`EfCoreWorkspaceRepository`](../../src/NightCodeForge.Infrastructure/Data/Repositories/EfCoreWorkspaceRepository.cs)
  - [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs#L928-L938) (startup seeding currently backfills `DifficultyOverrides` onto existing global profiles whenever `DifficultyOverrides` is `null` or empty)
- **Web UI & Presentation Helpers:**
  - [`AgentProfilesTab.razor`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor) and [`AgentProfilesTab.razor.css`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor.css)
  - [`AgentProfileDifficultyMatrixHelper`](../../src/NightCodeForge.Web/Services/AgentProfileDifficultyMatrixHelper.cs)
  - [`AgentProfileAcpPresentationHelper`](../../src/NightCodeForge.Web/Services/AgentProfileAcpPresentationHelper.cs)
  - [`AgentProfileModelCatalogHelper`](../../src/NightCodeForge.Web/Services/AgentProfileModelCatalogHelper.cs)
  - [`TaskDifficultyPresentationHelper`](../../src/NightCodeForge.Web/Services/TaskDifficultyPresentationHelper.cs)
- **Impacted Test Suites:**
  - [`Step125BTaskDifficultyTests`](../../tests/NightCodeForge.Core.Tests/Step125BTaskDifficultyTests.cs)
  - [`Step125BDifficultyUiTests`](../../tests/NightCodeForge.Web.Tests/Step125BDifficultyUiTests.cs)
  - [`AgentProfilesTabTests`](../../tests/NightCodeForge.Web.Tests/AgentProfilesTabTests.cs)
  - [`SettingsComponentTests`](../../tests/NightCodeForge.Web.Tests/SettingsComponentTests.cs)
  - [`VisionUiComponentTests`](../../tests/NightCodeForge.Web.Tests/VisionUiComponentTests.cs)
  - [`HitlAndObservabilityE2ETests`](../../tests/NightCodeForge.Web.Tests/E2E/HitlAndObservabilityE2ETests.cs#L663-L667) (asserts `.settings-tabs button:has-text('Global Agent Profiles')` and `h3:has-text('Global Agent Reasoning Profiles')`)

---

## 3. Required Behaviors & Constraints

### 3.1 Strictly Self-Contained Per-Role Difficulty Resolution (Clean Break — Option A)
1. **Unified Self-Contained Inheritance Chain:** Every pipeline `AgentProfile` MUST resolve task difficulty strictly within itself:
   - `TaskDifficulty.Standard` resolves to the profile's base fields (`HarnessId`, `ModelName`, `ThinkingEffort`, `ThinkingTokenBudget`, `RoutingTarget`, `ContextWindowTokens`, `HarnessConfigurationJson`).
   - `TaskDifficulty.Difficult` resolves to `DifficultyOverrides[TaskDifficulty.Difficult]` when present with a non-empty `ModelName`; otherwise it inherits `Standard` (the profile's own base fields).
   - `TaskDifficulty.Expert` resolves to `DifficultyOverrides[TaskDifficulty.Expert]` when present with a non-empty `ModelName`; otherwise it inherits `DifficultyOverrides[TaskDifficulty.Difficult]` if configured, otherwise `Standard`.
2. **Retire Cross-Role Architect Fallback:** Remove the implicit `implementation` -> `task-review` escalation fallback from [`AgentProfile`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs) (retiring `RequiresArchitectFallbackForDifficulty` and the `fallbackArchitectProfile` parameter/lookup plumbing in `IWorkspaceRepository`, `EfCoreWorkspaceRepository`, `DeterministicBuildStage`, and `TaskWorkspacePreparer`).
3. **No Database Schema Migration:** Continue persisting difficulty overrides in the existing `AgentProfile.DifficultyOverrides` JSON column.
4. **Preserve Cleared Overrides Across Restarts:** When a user resets `Difficult` and/or `Expert` to inherit (including clearing *all* `DifficultyOverrides` on a global profile) and saves, subsequent application restarts and [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs) seed reconciliation MUST NOT silently backfill or overwrite those cleared overrides back to template defaults. Fresh database initialization still seeds initial global profiles with sensible defaults via `AgentProfile.CreateStandardGlobalProfiles`.

### 3.2 Removal of the Escalation Matrix & Lifecycle-Ordered Role Sections
1. **Remove Escalation Matrix Completely:** Remove the top `⚡ Role-Based Task Difficulty Escalation Matrix` (`#difficulty-escalation-matrix`), retire the 2-role matrix grouping (`Architecture & Review` / `Coder / Implementation`), and do **not** include any cross-role copy button (e.g., no "Copy tiers from Task Review" action). Each role card is configured independently.
2. **Two Lifecycle-Ordered Sections:** Replace alphabetical ordering by `Id` with two visually distinct sections ordered by pipeline lifecycle:
   - **Section 1 — Task Execution Pipeline Roles** (difficulty escalation and harness switching enabled):
     1. `Task Review` (`task-review`)
     2. `Implementation` (`implementation`)
     3. `Code Review & Fix` (`code-review-fix`)
     *(Any additional custom selectable profiles, if present, follow the standard three in deterministic order.)*
   - **Section 2 — Pre-Pipeline & Interactive Roles** (pinned to `Crucible`, single baseline configuration, no difficulty tiers):
     4. `Stage 0 Untrusted Intake Triage` (`triage`)
     5. `Ideation & Codebase Discovery` (`ideation`)
3. **Role Card Headers:** Display a lifecycle step indicator, role display title and stage `Id` badge, `Mode` badge, `Pinned: Crucible` badge (with explanatory tooltip for `triage` and `ideation` from `AgentProfileAcpPresentationHelper`), a `Modified` indicator when dirty, and the active difficulty override count on pipeline roles.

### 3.3 Inline 3-Row Stacked Difficulty Tiers Inside Each Pipeline Role Card
1. **Single Source of Truth:** Pipeline role cards MUST NOT duplicate `Harness`, `Model`, `Thinking Effort`, `Custom Thinking Token Budget`, or `OllamaRouter Target` outside the 3-row tier stack.
2. **3-Row Stacked Layout:** Each pipeline role card renders three stacked rows — `Standard`, `🔥 Difficult`, and `⚡ Expert`:
   - **`Standard` (Baseline Row):** Always expanded and directly bound to the profile's base properties (`Harness`, `Model` with dropdown/custom-text toggle and capability badges, `Thinking Effort` + numeric token budget when `CustomBudget`, and `OllamaRouter Target` when harness is `Crucible` and provider is `OllamaRouter`).
   - **`🔥 Difficult` & `⚡ Expert` (Explicit Inherit vs Customize):**
     - **Inherited State (no override stored for that tier):** Renders as a compact single-line summary row showing the exact inherited source (`Same as Standard` or `Same as Difficult`) and effective configuration (`Harness · Model · Thinking Effort [· Router Target]`), plus a `+ Customize Override` action.
     - **Customized State (override active):** Expands into full inline controls matching the `Standard` row (`Harness`, `Model` + custom toggle + capability badges, `Thinking Effort` + optional budget, `OllamaRouter Target` when applicable) plus a `↺ Inherit` action that removes that tier's override and collapses the row back to its inherited summary.
     - Clicking `+ Customize Override` pre-populates the new override from the tier's current effective inherited values so the user edits from a valid baseline rather than blank fields.
3. **Pre-Pipeline & Interactive Baseline Row:** `triage` and `ideation` render a single baseline row (`Inference Model` + custom toggle + capability badges, `Thinking Effort` + optional budget, and `OllamaRouter Target` when `OllamaRouter`), with no harness selector and no difficulty tier rows.
4. **Catalog, Capability & Normalization Invariants (Step 12.48 & ACP Rules):**
   - Preserve [`ModelCatalogOptions`](../../src/NightCodeForge.Web/Components/Common/ModelCatalogOptions.razor) (`"Free"` and company `<optgroup>` grouping, compatible-only filtering, category selection, and `(Configured)` fallback preservation when a saved model is hidden by active filters) across every Crucible tier row.
   - Preserve context window, thinking capability, and vision capability badges on Crucible tier rows (probing distinct Crucible models across both base profiles and difficulty overrides).
   - Switching a tier between `Crucible` and `Antigravity ACP` MUST normalize ACP settings (valid ACP model selection, model-supported ACP thought levels, clearing `ThinkingTokenBudget`/`ContextWindowTokens`, resetting `RoutingTarget` to `Auto`) and pick a compatible Crucible fallback model when switching back from ACP to Crucible.
   - Pre-pipeline and interactive profiles (`triage`, `ideation`) MUST remain pinned to `Crucible` with `DifficultyOverrides = null` on save.

### 3.4 Collapsible "Behavior, Optimizations & System Prompt" Drawer
1. **Collapsed by Default with Live Summary Chips:** Move low-frequency role settings into a collapsible per-card disclosure drawer whose header always displays live summary chips (`<N> turns`, `Temp: <value or model default>`, `<Security Tier>`, and `<Global Optimizations | Custom Optimizations | ACP Managed>`).
2. **Expanded Contents:**
   - **Execution Parameters:** `Max Turns Budget`, `Temperature`, and `Security Tier`. Whenever any effective tier on the role uses `Antigravity ACP`, `Security Tier` MUST be locked to `Standard` with a clear explanatory hint.
   - **Crucible Runtime Optimizations:** `Inheriting Global` vs `Override` toggle exposing the 5 boolean switches (`Guided Grammar Decoding`, `Deterministic Symbol Map`, `Smart CLI Output Filtering`, `JIT Model Preload`, `Synthetic Conversation Priming`). When a role mixes Crucible and ACP tiers, clearly indicate that optimizations apply to Crucible tiers; when *all* effective tiers run on ACP, display an informational note instead of local optimization switches.
   - **System Prompt & Persona Instructions:** Editable monospace textarea.
3. **Bulk Expand/Collapse Toggle:** Provide a page-level control (`Show all advanced drawers` / `Collapse all advanced drawers`) for quick inspection across all roles.

### 3.5 Compact Provider Health Bar, Quick Navigation & Dirty-State Save Ergonomics
1. **Compact Provider & ACP Health Strip:** Condense gateway status (with compatible/total model count) and Antigravity ACP status into compact status pills on a single top bar, with inline actions to toggle **Model Catalog Filters** (`Only compatible models`, category dropdown, `Auto-Detect Provider`), refresh catalogs, and open **ACP Diagnostics / Login Hints** (`Test ACP Connection`).
2. **Role Jump Strip:** Provide horizontally scrollable quick-jump links ordered `1. Task Review`, `2. Implementation`, `3. Code Review & Fix` | `4. Intake Triage`, `5. Ideation`.
3. **Workspace Scope Support:** Preserve Global vs Workspace scope switching, the workspace inheritance empty-state (`Create Dedicated Profiles`), and `Revert to Global Profiles`.
4. **Dirty-State Tracking & Sticky Save Bar:** Track unsaved edits relative to the last loaded/saved snapshot, badge modified role cards, and surface a sticky bottom unsaved-changes bar showing the modified role count with `Discard` and `Save Changes` actions (keeping the top `Save Profiles` button synchronized).

### 3.6 Presentation Separation, CSS Architecture & Selector Constraints
1. **Presentation Separation ([AGENTS.md](../../AGENTS.md)):** Keep [`AgentProfilesTab.razor`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor) focused on presentation, layout, and user interaction. Extract role ordering, tier view-state/inheritance resolution, harness switching, dirty-state comparison, and save normalization into dedicated helper/service classes in `NightCodeForge.Web.Services` (replacing or refactoring `AgentProfileDifficultyMatrixHelper`).
2. **CSS Layer 3 Hygiene ([AGENTS.md](../../AGENTS.md)):** Place all component styles in [`AgentProfilesTab.razor.css`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor.css) using tokens defined in [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css) (or local custom properties). Enforce zero inline `<style>` tags, zero static inline `style="..."` attributes (use CSS classes for difficulty tier badges rather than inline style strings), full 4-tier responsive support (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), and no `transform: scale(...)` animations on clickable controls.
3. **E2E Heading Compatibility:** Preserve the `<h3>` header containing `Global Agent Reasoning Profiles` (or coordinate selector updates in `HitlAndObservabilityE2ETests.cs`).
4. **No Silent Failures & Constructor Hygiene:** Follow all [AGENTS.md](../../AGENTS.md) rules (no bare `catch { }`, no optional service constructor parameters, at most 10 constructor parameters).

---

## 4. Deliverables & Testing Checklist

- [x] **Domain & Persistence (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`):**
  - [x] Unify `AgentProfile.ResolveForDifficulty` to strictly self-contained `Standard -> Difficult -> Expert` inheritance; remove `RequiresArchitectFallbackForDifficulty` and `fallbackArchitectProfile` plumbing from `IWorkspaceRepository`, `EfCoreWorkspaceRepository`, `DeterministicBuildStage`, and `TaskWorkspacePreparer`.
  - [x] Ensure `AppDbContext` startup seeding/reconciliation does not re-populate cleared/empty `DifficultyOverrides` on existing global profiles after restart.
- [x] **Web Settings UI & Helpers (`NightCodeForge.Web`):**
  - [x] Remove `#difficulty-escalation-matrix` and legacy 2-role matrix coupling from `AgentProfilesTab.razor` and `NightCodeForge.Web.Services`; introduce clean per-role ordering, tier editing/inheritance, dirty-state tracking, and save normalization helpers.
  - [x] Implement lifecycle-grouped role cards with the 3-row stacked difficulty layout (`Standard`, `Difficult`, `Expert` with Inherit/Customize states), single-row pinned cards (`triage`, `ideation`), collapsible `Behavior, Optimizations & System Prompt` drawers with live summary chips, compact provider/ACP health strip, role jump strip, and sticky unsaved-changes bar (without any cross-role copy button).
  - [x] Style in colocated `AgentProfilesTab.razor.css` respecting CSS Layer 3 and `CssArchitectureGuardrailTests`.
- [ ] **Automated Testing (`*.Tests`):**
  - [x] Update `Step125BTaskDifficultyTests.cs` (`NightCodeForge.Core.Tests`) to verify self-contained per-role `Standard -> Difficult -> Expert` inheritance (confirming `implementation` without overrides inherits its own `Standard`, not `task-review`).
  - [x] Add persistence/reconciliation test coverage in `NightCodeForge.Infrastructure.Tests` verifying that saving a global profile with all difficulty overrides cleared persists across startup seeding without being overwritten.
  - [x] Update `Step125BDifficultyUiTests.cs`, `AgentProfilesTabTests.cs`, `SettingsComponentTests.cs`, and `VisionUiComponentTests.cs` (`NightCodeForge.Web.Tests`) to verify: absence of `#difficulty-escalation-matrix`, lifecycle ordering and section grouping, 3-row tier Customize/Inherit flows, ACP/Crucible switching and capability badges per tier, OpenRouter grouping and `(Configured)` fallback preservation, collapsible drawer summary chips and security-tier locking, dirty-state sticky bar (`Discard` / `Save`), and `CssArchitectureGuardrailTests`.
  - [ ] Run fast tests during development (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) and run the full test suite including E2E (`HitlAndObservabilityE2ETests`) upon completion per [AGENTS.md](../../AGENTS.md).
