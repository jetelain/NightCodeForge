# 💡 Step 12.59: Ideation Model Catalog Override Picker & Session Management

> **Feature Implementation Step — Catalog-Backed Model Override, Session Rename/Delete & Unsent Composer Draft Persistence**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.31: Interactive Ideation Agent Coordinator & Warm Execution Context](../archive/phase-12/STEP_12_31_INTERACTIVE_IDEATION_AGENT_COORDINATOR_AND_WARM_EXECUTION_CONTEXT.md) | [Step 12.48: OpenRouter Model Grouping & Filtering](../archive/phase-12/STEP_12_48_INSTALLER_OPENROUTER_MODEL_GROUPING_AND_FILTERING.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.1.0` Pre-Release Polish — Priority 3) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

In [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor), three small UX gaps create avoidable friction during daily architecture and backlog discovery sessions:
1. The per-session **Model Override** field (`#ideation-model-override-input`) is a raw free-text `<input>`, requiring users to memorize exact model identifiers even though [`ModelCatalogOptions.razor`](../../src/NightCodeForge.Web/Components/Common/ModelCatalogOptions.razor) and [`ModelCatalogFilterBar.razor`](../../src/NightCodeForge.Web/Components/Common/ModelCatalogFilterBar.razor) already exist.
2. Ideation sessions can be switched from the header dropdown, but cannot be **renamed** or **deleted** from the UI—leaving stale `Session #12` entries behind forever.
3. Unsent composer text is not preserved per workspace/session, so accidentally switching sessions or navigating away drops a half-written prompt.

This step adds a catalog-backed model override picker, safe rename/delete session management, and per-session draft persistence without altering the underlying ideation agent harness or `v0.2`/`v0.3` roadmap surfaces.

---

## 2. Required Behaviors & Constraints

### 2.1 Catalog-Backed Model Override Picker
1. **Reuse Existing Catalog Components:**
   - Replace the free-text `#ideation-model-override-input` inside the [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor) Config panel with a catalog-backed `<select>` reusing [`ModelCatalogOptions.razor`](../../src/NightCodeForge.Web/Components/Common/ModelCatalogOptions.razor) and [`ModelCatalogFilterBar.razor`](../../src/NightCodeForge.Web/Components/Common/ModelCatalogFilterBar.razor) (both stateless, consuming `AgentProfileModelCatalogHelper.BuildViewState(...)` when OpenRouter grouping/filtering applies).
   - Keep `id="ideation-model-override-input"` on the active model override control (whether `<select>` or manual fallback `<input>`) and preserve routing-target `<select>` ordering so existing bUnit integration tests (`IdeationCoordinatorWebIntegrationTests`) remain compatible.
   - Include an explicit **`Workspace profile default`** option that clears the override; normalize `""` / whitespace to `null` before passing `ConfiguredModelId` to `ModelCatalogOptions` (avoiding a blank `(Configured)` option) and before calling `ApplyConfigChangeAsync`.
2. **Offline / Custom Model Fallback:**
   - When model catalog discovery fails or returns no models—or when the user explicitly toggles custom entry—provide a manual text input fallback so users on custom endpoints can still specify an arbitrary model ID.
   - If a session already persists a custom model ID not present in the current catalog list, display it clearly as a selectable custom option rather than silently dropping it.
3. **Live Vision Capability Refresh & DI Impact:**
   - Changing or clearing the session model override must immediately refresh `Session.ActiveVisionStatus` (already invoked by `IdeationSessionState.ApplyConfigChangeAsync` once `""` is normalized to `null`) so the vision capability badge and text-only image warnings stay accurate before the next message is sent.
   - Note that adding `ILlmModelCatalogService` to `IdeationSessionState` (currently **6/10** constructor parameters) requires updating DI registrations in existing Ideation bUnit test suites.

### 2.2 Session Management (Rename & Delete)
1. **Inline Header Actions:**
   - Add compact **Rename** and **Delete** controls adjacent to the session `<select>` in [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor).
   - Both controls must be **disabled while `Session.IsGenerating`** is true to prevent mutating an active streaming session.
2. **Persistence & Fail-Fast Invariants (`AGENTS.md`):**
   - Persist renames and deletions through the existing conversation persistence boundary ([`IIdeationConversationCoordinator`](../../src/NightCodeForge.Core/Interfaces/IIdeationConversationCoordinator.cs) / repository layer). Update all three `IIdeationConversationCoordinator` implementations (`IdeationConversationCoordinator` in `NightCodeForge.Agents` — already at **10/10** constructor parameters, resolving `ITaskRepository` via its existing `_scopeFactory` — `ShowcaseIdeationConversationCoordinator` throwing `ShowcaseReadOnlyOperationException`, and `MockIdeationConversationCoordinator`) and both `ITaskRepository` implementations (`EfCoreTaskRepository` and `InMemoryTaskRepository`).
   - Validate non-empty trimmed titles (enforcing `<= 256` characters to match the EF schema on `Conversation.Title`) on rename; reject invalid names cleanly via inline feedback or toast. (Note: renaming a task-refinement session changes the title prefix used by `IdeationRefinementService` to locate it.)
   - Check `IsConversationGenerating(conversationId)` before deleting and evict any warm coordinator session via `ReleaseConversationSessionAsync` so no stale entries remain in `_sessions` / `_pendingSubscribers`. (`ConversationTurn` rows already cascade-delete on `Conversation` deletion with no other FK dependencies.)
   - Require explicit confirmation (inline confirmation or modal) before deleting a session that contains messages.
   - Upon deletion, remove the entry from `Session.WorkspaceSessions`, clear any associated draft text, and select the next available session—or initialize a fresh empty session state if none remain.
   - Introduce **`ConversationNotFoundException`** in `NightCodeForge.Core.Exceptions` and throw it if the target session no longer exists in the database, surfacing an error toast (**no silent fallback or synthetic session recreation**).
3. **Enriched Session Selector Labels:**
   - Format session dropdown labels cleanly in a pure C# presentation helper with concise title, timestamp, and turn count (e.g., `Auth refactor · Dec 19, 14:20 (6 turns)`).
   - Because `EfCoreTaskRepository.GetIdeationConversationsAsync` does not currently load `Turns` (and full `.Include(c => c.Turns)` would pull heavy transcript/tool payloads for every session), fetch turn counts via a lightweight projected query (e.g., summary DTO or turn-count dictionary).

### 2.3 Per-Session Unsent Composer Draft Persistence
1. **Preserve Unsent Prompts:**
   - Save unsent composer input keyed by `(WorkspaceId, ConversationId)` — including unsaved new sessions where `ActiveConversationId == null` — in client-side `sessionStorage` via JS interop or a scoped state service with graceful fallback when storage is unavailable whenever the user types or switches sessions/pages.
   - Coordinate draft persistence with programmatic composer mutations (`SeedPrompt`, `ApplyPresetPrompt`, `CiteAttachmentInChat`, and attachment deletion).
   - Restore the draft when returning to the session and **clear it automatically upon successful message send** (never clearing it on a failed send).
2. **Service Separation & CSS Guardrails (`AGENTS.md`):**
   - Keep all catalog filtering, session label formatting, validation, and draft key/state management inside [`IdeationSessionState.cs`](../../src/NightCodeForge.Web/Services/IdeationSessionState.cs) or dedicated Web service helpers—never inside Razor `@code` blocks.
   - Keep all new styling in `Ideation.razor.css` using tokens from [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css), 4-tier responsive breakpoints, zero static inline styles, zero hardcoded color literals outside `theme.css`, and no `transform: scale(...)` animations on clickable controls so [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs) passes.
   - Keep any new/updated service constructors free of optional parameters and at or below 10 constructor parameters.

---

## 3. Deliverables & Testing Checklist

- [ ] **Core / Persistence / Web Services:**
  - [ ] Add rename and delete session operations on the ideation conversation persistence boundary with fail-fast missing-session errors and clean repository cleanup.
  - [ ] Add pure C# helpers for model override option resolution (default + catalog + preserved custom ID), enriched session labels, and draft persistence keying inside `src/NightCodeForge.Web/Services/`.
- [ ] **Razor Components & Scoped Styles (`NightCodeForge.Web`):**
  - [ ] Upgrade [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor) Config panel to use [`ModelCatalogOptions.razor`](../../src/NightCodeForge.Web/Components/Common/ModelCatalogOptions.razor) / [`ModelCatalogFilterBar.razor`](../../src/NightCodeForge.Web/Components/Common/ModelCatalogFilterBar.razor) with manual custom-model fallback and live vision badge refresh.
  - [ ] Add inline **Rename** and **Delete** session controls (with confirmation dialog and `IsGenerating` disabled guard) and enriched dropdown labels.
  - [ ] Wire per-session unsent composer draft save/restore/clear-on-send.
- [ ] **Automated Testing (`NightCodeForge.Web.Tests` & Core/Infrastructure as touched):**
  - [ ] Unit tests for rename/delete persistence (including missing-session hard error), model override fallback logic, enriched session labels, and draft save/restore/clear lifecycle.
  - [ ] bUnit tests for catalog picker selection + fallback input, Rename/Delete confirmation & `IsGenerating` guard, and draft preservation across session switches.
  - [ ] Run [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs), `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and full test suite including E2E acceptance tests per [AGENTS.md](../../AGENTS.md).
