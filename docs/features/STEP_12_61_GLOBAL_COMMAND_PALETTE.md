# ⌘ Step 12.61: Global Command Palette (`Ctrl+K` / `Cmd+K`)

> **Feature Implementation Step — Keyboard-First Workspace, Page, Task & Action Launcher**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.8A: Mobile Responsive Layout & Touch Ergonomics](../archive/phase-12/STEP_12_8A_MOBILE_RESPONSIVE_LAYOUT_AND_TOUCH_ERGONOMICS.md) | [Step 12.26: Workspace Emoji, Color Code & Settings](../archive/phase-12/STEP_12_26_WORKSPACE_EMOJI_COLOR_CODE_AND_SETTINGS.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.1.0` Pre-Release Polish — Priority 5) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

As NightCodeForge has grown to cover 17+ workspace-scoped and global views alongside multi-workspace switching, task inspection, review room gating, and global operations controls, mouse-driven navigation through the sidebar and dropdowns takes extra clicks—especially for developers switching between tasks (`#42`) and pages frequently.

This step adds a purely additive, keyboard-first **Global Command Palette (`Ctrl+K` / `Cmd+K`)** hosted in [`MainLayout.razor`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor) with a discoverable trigger pill in [`TopNavBar.razor`](../../src/NightCodeForge.Web/Components/Layout/TopNavBar.razor), completely decoupled from `v0.2` and `v0.3` architectural changes.

---

## 2. Required Behaviors & Constraints

### 2.1 Trigger, Modal Shell & Global Keyboard Binding
1. **Trigger Pill in `TopNavBar.razor`:**
   - Add a subtle compact search/shortcut button (e.g., `🔍 Jump...  Ctrl+K`) in [`TopNavBar.razor`](../../src/NightCodeForge.Web/Components/Layout/TopNavBar.razor) that opens the palette on click (adapting cleanly on mobile viewports per the 4-tier responsive breakpoints).
2. **Global Shortcut & Keyboard Navigation:**
   - Register a global keyboard listener in [`wwwroot/js/app.js`](../../src/NightCodeForge.Web/wwwroot/js/app.js) invoking the palette hosted in [`MainLayout.razor`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor):
     - `Ctrl+K` / `Cmd+K`: toggle palette open/closed (preventing browser default search shortcut).
     - `ArrowUp` / `ArrowDown`: move active highlight across visible grouped results.
     - `Enter`: execute the highlighted command.
     - `Escape`: close the palette without side effects.
   - Bump `CACHE_NAME` in [`wwwroot/service-worker.js`](../../src/NightCodeForge.Web/wwwroot/service-worker.js) because `wwwroot/js/app.js` changes.
3. **Accessibility & Focus Management:**
   - Use `role="dialog"`, `aria-modal="true"`, `role="listbox"` / `role="option"`, and `aria-activedescendant` linking the search input to the active item.
   - Auto-focus the search input on open, trap `Tab` focus inside the modal while open, and restore focus to the previously focused element on close.

### 2.2 Pure C# Query, Ranking & Command Registry
Extract all command construction, filtering, ranking, and routing resolution into a dedicated pure C# service/helper (`ICommandPaletteService` / `CommandPaletteQueryHelper`) in `src/NightCodeForge.Web/Services/`—keeping `CommandPaletteModal.razor` strictly presentational. Keep constructors free of optional parameters and at or below 10 parameters (`AGENTS.md`).

Support four grouped categories:

| Category | Items Included | Behavior / Routing |
| :--- | :--- | :--- |
| **Navigation** | All 17 sidebar pages (workspace-scoped & global): `/`, `/ideation`, `/triage`, `/backlog`, `/tasks`, `/inspector`, `/review`, `/inbox`, `/files`, `/memory`, `/monitoring`, `/transcripts`, `/git-sync`, `/dev-queue`, `/handoff`, `/settings`, `/diagnostics/shell` | Navigates using [`WorkspaceStateService`](../../src/NightCodeForge.Web/Services/WorkspaceStateService.cs) (`GetPath(...)`) so the active workspace prefix is preserved (`/handoff` stays non-workspace-prefixed automatically). |
| **Switch Workspace** | All known workspaces displaying resolved emoji + accent dot (`--ws-accent` runtime style) | Activates selected workspace and navigates smoothly using `WorkspaceUrlHelper.GetTargetUrlForWorkspaceSwitch(...)` (matching `TopNavBar.razor`) so task-bound routes switch cleanly. |
| **Tasks** | Active workspace tasks (excluding `TaskOverallStatus.Triage` and `Draft` records) searchable by `#id` (exact/prefix numeric match ranked highest) or title substring | Displays status badge and smart-routes via `WorkspaceStateService.GetPath(...)` (preserving `/w/{workspaceId}/...`): to `review/{id}` when `TaskOverallStatus.Ready`, to `inspector/{id}` when actively running (`WorkerStateService.ActiveTaskIds.Contains(task.Id)`, or active intermediate pipeline states `Reviewed`/`Implemented` with a current stage — note `TaskOverallStatus` has no `InProgress`/`Executing` enum value), or to `tasks/{id}` otherwise. |
| **Global Actions** | `Pause Operations` / `Resume Operations`, `Quick Note`, `New Task`, `Setup New Workspace` | Executes existing app actions cleanly via `IOperationsControlService` and `WorkspaceStateService`. In Handoff `Standby` mode (`IInstanceOwnershipStore.IsStandby`, injected as `OwnershipStore` in `TopNavBar.razor`), **disable/annotate `Resume Operations`** clearly rather than allowing an invalid resume attempt. Because the `Quick Note` modal is currently private inside `TopNavBar.razor`, expose a shared trigger (e.g., `WorkspaceStateService.RequestOpenQuickNote()`, mirroring `RequestOpenWizard()`) rather than duplicating the modal. |

### 2.3 Ranking & Query Ergonomics
- Empty query displays high-signal defaults (recent/common navigation pages, global actions, and active/pending-review tasks) without flooding the list.
- Typing `#42` or `42` prioritizes exact Task `#42` matches above substring hits.
- Case-insensitive matching across label, subtitle, category, and keywords/aliases (e.g., `"diff"` matches `Review Room`, `"gpu"` matches `Monitoring` and `Pause Operations`).
- Cap rendered items per category (or total) so typing remains instantaneous on large task backlogs.

### 2.4 CSS Architecture & Guardrails (`AGENTS.md`)
- Place all palette styling in a colocated `src/NightCodeForge.Web/Components/Layout/CommandPaletteModal.razor.css` file (and trigger-pill styles in existing `TopNavBar.razor.css`) using tokens from [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css).
- Zero `<style>` tags in `.razor` files, zero static inline `style="..."` attributes (reserve inline `style=` strictly for runtime per-workspace `--ws-accent` dots), zero hardcoded color literals outside `theme.css`, 4-tier responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), and no `transform: scale(...)` animations on clickable controls so [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs) passes.

---

## 3. Deliverables & Testing Checklist

- [ ] **Pure C# Services (`NightCodeForge.Web`):**
  - [ ] Implement command palette query/ranking helper and item registry service in `src/NightCodeForge.Web/Services/` covering Navigation, Switch Workspace, Tasks (smart routing for `Ready`/running/other), and Global Actions (including `Standby` guard on `Resume Operations`).
- [ ] **JS Interop & Service Worker (`NightCodeForge.Web`):**
  - [ ] Register `Ctrl+K` / `Cmd+K` global toggle, focus restoration, and disposal in [`wwwroot/js/app.js`](../../src/NightCodeForge.Web/wwwroot/js/app.js), and bump `CACHE_NAME` in [`wwwroot/service-worker.js`](../../src/NightCodeForge.Web/wwwroot/service-worker.js).
- [ ] **Razor Components & Scoped Styles (`NightCodeForge.Web`):**
  - [ ] Create `CommandPaletteModal.razor` + `CommandPaletteModal.razor.css` in `src/NightCodeForge.Web/Components/Layout/` with full ARIA listbox/dialog semantics.
  - [ ] Host `<CommandPaletteModal />` in [`MainLayout.razor`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor) and add the compact trigger pill to [`TopNavBar.razor`](../../src/NightCodeForge.Web/Components/Layout/TopNavBar.razor).
- [ ] **Automated Testing (`NightCodeForge.Web.Tests`):**
  - [ ] Unit tests for query ranking (`#id` priority, keyword aliases, case-insensitive matching), task filtering (excluding `Triage`/`Draft`), task smart routing (`Ready` → workspace-prefixed `review/{id}`, running via `WorkerStateService.ActiveTaskIds` / active stage → `inspector/{id}`, default → `tasks/{id}`), and `IInstanceOwnershipStore.IsStandby` disabling of `Resume Operations`.
  - [ ] bUnit tests for opening/closing palette, keyboard navigation (`ArrowDown`/`ArrowUp`/`Enter`/`Escape`), workspace switching, task navigation, shared `Quick Note` trigger, and ARIA attributes; update DI registrations in existing `MainLayout` bUnit tests (`NavMenuShellTests`, `WorkspaceUrlRoutingTests`, `Step1184ResiliencyAndHygieneTests`) for any newly injected services.
  - [ ] Run [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs), `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and full test suite including E2E acceptance tests per [AGENTS.md](../../AGENTS.md).
