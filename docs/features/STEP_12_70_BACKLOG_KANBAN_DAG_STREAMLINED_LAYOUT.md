# 📋 Step 12.70: Backlog, Kanban & Visual DAG Streamlined Layout

> **Feature Implementation Step — Empty-State Discovery Hero, Full-Fit Collapsible Kanban Columns, Title-Only Low-Noise Cards & Full-Canvas Visual DAG**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.1B: Prerequisite Suspension & Blocker UI](../archive/phase-12/STEP_12_1B_ORCHESTRATOR_PREREQUISITE_SUSPENSION_AND_BLOCKER_UI.md) | [Step 12.30: Tasks QoL, Recent Highlights & All Tasks List](../archive/phase-12/STEP_12_30_TASKS_QOL_RECENT_HIGHLIGHTS_ALL_TASKS_LIST_AND_INSPECTOR_ORDERING.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.69: Ideation Chat Streamlined Layout & Compact Proposals](STEP_12_69_IDEATION_CHAT_STREAMLINED_LAYOUT_AND_COMPACT_PROPOSALS.md)  
> *Forward Compatibility:* Designed to keep view switching clean for future [Step 12.54D: Per-Epic Overview, Scoped Kanban & DAG UI](STEP_12_54D_PER_EPIC_OVERVIEW_KANBAN_AND_DAG_UI.md) and [Step 12.63D: Scheduled Tasks UI](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md).  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

In active workspaces, the Backlog & Visual DAG page ([`Backlog.razor`](../../src/NightCodeForge.Web/Components/Pages/Backlog.razor)) loses substantial vertical and horizontal space to redundant chrome, wide fixed columns, and noisy card content:

1. **Stacked Chrome & Duplicate Controls:** Above the Kanban board, the view stacks a hero `<h1>` + discovery tagline, an action button row duplicating `TopNavBar` (`+ New Task`) and the left sidebar (`Ideate / Propose Tasks`), a `.backlog-stats-bar` duplicating column counts and status filtering, and a search/priority/status toolbar (4 rows above Kanban; 6 rows above Visual DAG including `.dag-toolbar` and `.dag-legend`).
2. **Horizontal Clipping & Empty-Column Waste:** [`KanbanBoard.razor.css`](../../src/NightCodeForge.Web/Components/Backlog/KanbanBoard.razor.css) sets `grid-template-columns: repeat(5, minmax(290px, 1fr))`, forcing `1,514px+` inside the main content pane. This clips `Closed & Archived` off the right edge on common desktop widths while empty columns like `Ready for Review (0)` still consume 20% of the viewport.
3. **Noisy Kanban Cards:** [`KanbanCard.razor`](../../src/NightCodeForge.Web/Components/Backlog/KanbanCard.razor) displays description snippets (often raw markdown headings such as `### Summary ...`), a redundant `Details` button even though the entire card is clickable, a bright red `Reject` button on every open/suggested/in-flight card, and legacy inline `style="..."` attributes.
4. **Constrained Visual DAG Canvas:** [`DagVisualizer.razor`](../../src/NightCodeForge.Web/Components/Backlog/DagVisualizer.razor) consumes two full-width rows above the SVG viewport for its toolbar and legend and lacks a one-click `Fit` action.

This step applies the same **empty-state discovery hero** pattern introduced in [Step 12.69](STEP_12_69_IDEATION_CHAT_STREAMLINED_LAYOUT_AND_COMPACT_PROPOSALS.md): preserve discovery guidance when a workspace has no tasks yet, then reclaim full height and width once users start working.

---

## 2. Required Behaviors & Constraints

### 2.1 Empty-State Discovery Hero & Compact Backlog Toolbar
1. **Empty-State Discovery Hero Pattern (Shared with Step 12.69):**
   - Omit the persistent `<h1>` and discovery subtitle from `.backlog-header` whenever the workspace already has tasks (`RetainedTasks.Count > 0` or `ArchivedCutoffCount > 0`), while **preserving the `.backlog-header` container class** on the active toolbar (required by `MobileResponsiveLayoutE2ETests`).
   - Gate the zero-task discovery empty state on **`!_isLoading && RetainedTasks.Count == 0 && ArchivedCutoffCount == 0`** so active workspaces never flash the onboarding hero during `LoadDataAsync()`. When genuinely empty, display the Backlog & Visual DAG title, a concise explanation of how NCF works (interactive dependency graphs, priority queues, deterministic execution pipelines), and direct onboarding CTAs (**New Task**, **Ideate / Propose Tasks**, **Sync docs/tasks**).
2. **Eliminate Duplicate Desktop Shell Actions (Keep Phone Creation Reachable):**
   - Remove `+ New Task` and `Ideate / Propose Tasks` from the active desktop Backlog toolbar (`+ New Task` is already in `TopNavBar`; **Ideation Chat** is already in the left navigation sidebar). Both remain prominently available inside the zero-task discovery empty state.
   - **Phone Breakpoint (`<= 479.98px`) Requirement:** Because `layout.css` hides `#nav-btn-new-task` at `@media (max-width: 479.98px)` and `NavMenu.razor` has no New Task link, keep task creation reachable on phones—either by showing a compact icon-only `#nav-btn-new-task` / adding a **New Task** link in `NavMenu.razor`, or keeping a compact `+ New Task` button visible in the Backlog toolbar at `<= 479.98px`.
3. **Remove Redundant Stats Row:**
   - Remove the `.backlog-stats-bar` chip row (`Total`, `Suggested`, `Open`, `In-Flight`, `Ready`, `Closed`, `Rejected`): each Kanban column header already displays its live count, and the status `<select>` already provides status filtering.
   - Preserve a compact archive summary link (`#backlog-all-tasks-link`, e.g., `45 active · 107 archived (>7d) →`) inside the streamlined toolbar so users still discover historical tasks.
4. **Compact 1–2 Row Active Toolbar:**
   - Consolidate active controls into a slim header/filter strip: `[Kanban | Visual DAG]` switcher (structured cleanly to accommodate future `12.54D` Epics / `12.63D` Schedules modes), search input, priority filter controls, status filter `<select>`, and `Sync docs/tasks` (`#btn-sync-docs-tasks`) + `Refresh` (`#btn-refresh-backlog`).
   - Preserve the `OperationsControl.IsPaused` warning banner whenever global operations are paused.

### 2.2 Full-Fit 5-Column Board & Collapsible Empty / Terminal Columns
1. **Eliminate Desktop Horizontal Clipping & Define `<= 1024px` Tablet Tier:**
   - With the `260px` sidebar and `56px` horizontal canvas padding, a `1440px` viewport yields `1,124px` for `.kanban-columns-grid`. Replace `repeat(5, minmax(290px, 1fr))` in [`KanbanBoard.razor.css`](../../src/NightCodeForge.Web/Components/Backlog/KanbanBoard.razor.css) with a tighter floor (`<= 200px`, e.g., `minmax(195px, 1fr)` paired with tighter desktop outer padding and column gaps) so all 5 expanded columns fit cleanly at `1440px–1920px` with zero horizontal clipping.
   - Add an explicit `@media (max-width: 1024px)` tablet layout tier in `KanbanBoard.razor.css` (currently missing).
2. **Collapsible Empty & Terminal Columns:**
   - Allow **empty** columns (such as `Ready for Review (0)`) and/or **terminal** (`Closed & Archived`) columns to collapse into a slim clickable vertical rail (`~44px` wide with a rotated column label and live count badge) that expands back on click.
   - **`Closed & Archived` Default:** Keep `Closed & Archived` **opt-in collapsible by the user (never auto-collapsed by default when it contains tasks)** so finished tasks remain immediately discoverable (and `AutonomousFeatureLifecycleTests` sees the closed card).
   - Persist explicit user collapse preferences in client-side `localStorage` (gracefully falling back to defaults when storage is unavailable).
   - Automatically expand **any** auto-collapsed empty column—including `Closed & Archived`—as soon as a task enters it so active or newly closed work is never hidden.
3. **Viewport Fit & Mobile Parity:**
   - Flex column heights cleanly to fill the remaining viewport without double scrollbars.
   - Preserve the `< 768px` horizontal scroll-snap mobile Kanban layout validated by `MobileResponsiveLayoutE2ETests`.

### 2.3 Title-Only, Low-Noise Kanban Cards
1. **Title-Only Cards (Drop Description Snippets):**
   - Remove `.card-desc-snippet` / description previews from [`KanbanCard.razor`](../../src/NightCodeForge.Web/Components/Backlog/KanbanCard.razor) entirely—the task title alone is sufficient for board scanning, eliminates raw markdown artifacts (`### Summary ...`), and lets substantially more cards fit per column (full task descriptions remain one click away in Task Detail).
2. **Remove Redundant `Details` Button:**
   - Remove the standalone `Details` button from the card footer because clicking anywhere on the card already navigates to Task Detail.
3. **Quiet Secondary Card Actions:**
   - Keep primary workflow actions (`🚀 Triage` / `button.promote-btn` on Suggested cards) directly visible.
   - Demote destructive `Reject` (`button.reject-btn`) and dependency `Link` actions into subtle hover/focus icon controls or a compact card `⋯` menu (keeping them touch-accessible on `< 768px` viewports), eliminating the wall of bright red buttons across columns and avoiding duplication between prerequisite link chips and a separate `N Prereqs` button.
4. **Preserved Card Signals & CSS Cleanup:**
   - Preserve task `#ID`, inline priority popover (`P1`–`P5`), difficulty badge (when above `Standard`), merge mode badge, status/running/waiting/blocked/stage badges, cost pill, recent-terminal badge, and prerequisite chips.
   - Migrate legacy inline `style="..."` attributes in [`KanbanCard.razor`](../../src/NightCodeForge.Web/Components/Backlog/KanbanCard.razor) into [`KanbanCard.razor.css`](../../src/NightCodeForge.Web/Components/Backlog/KanbanCard.razor.css) (reserving `style=` strictly for truly runtime-computed values if any).

### 2.4 Full-Canvas Visual DAG Ergonomics
1. **Floating / Minimal Controls Over Full-Height Canvas:**
   - Collapse `.dag-toolbar` and `.dag-legend` in [`DagVisualizer.razor`](../../src/NightCodeForge.Web/Components/Backlog/DagVisualizer.razor) (currently consuming two full rows above the graph) into compact floating overlays or one minimal strip: a collapsible legend toggle/popover and a compact zoom control bar (`−`, `%`, `+`, **`Fit`** to scale the entire DAG into the visible viewport, and `Reset`).
   - Flex `.dag-visualizer-container` and `.dag-canvas-viewport` to fill the full remaining viewport height.
2. **CSS Cleanup:**
   - Migrate legacy inline `style="..."` attributes in [`DagVisualizer.razor`](../../src/NightCodeForge.Web/Components/Backlog/DagVisualizer.razor) into [`DagVisualizer.razor.css`](../../src/NightCodeForge.Web/Components/Backlog/DagVisualizer.razor.css) (retaining only runtime-computed SVG dimensions and transforms).

### 2.5 Architecture, CSS Guardrails & Clean-Break Test Hygiene (`AGENTS.md`)
1. **UI & Service Separation:**
   - Place column-collapse/auto-expand state rules, empty-state detection helpers, and DAG fit-scale calculations in `src/NightCodeForge.Web/Services/`—never inside Razor `@code` blocks.
   - Keep all new or updated service constructors free of optional parameters and at or below **10 constructor parameters**.
2. **CSS Architecture & Service Worker:**
   - Keep all new styles in colocated `*.razor.css` files (`Backlog.razor.css`, `KanbanBoard.razor.css`, `KanbanCard.razor.css`, `DagVisualizer.razor.css`) using tokens defined in [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css). Any new runtime custom property (e.g., pane/column sizing) must declare a local default in the same `.razor.css` file (or `theme.css`) because `CssArchitectureGuardrailTests` allowlists only `--ws-accent`. Note that tightening `.forge-main-content`'s `1.75rem` desktop canvas padding requires either scoped negative margins or an explicit compact-canvas modifier in `layout.css`.
   - Follow the 4-tier responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), zero inline `<style>` tags, zero static `style="..."` attributes, and no `transform: scale(...)` animations on clickable controls so `CssArchitectureGuardrailTests` passes.
   - If any static file under `src/NightCodeForge.Web/wwwroot/` is modified or added (e.g., viewport-measurement JS interop for DAG `Fit` or `localStorage` persistence), bump `CACHE_NAME` in [`service-worker.js`](../../src/NightCodeForge.Web/wwwroot/service-worker.js) and update `PRECACHE_URLS` for any added files.
3. **Clean-Break Test Alignment:**
   - Update existing unit, bUnit, and Playwright tests affected by removing `.backlog-stats-bar`, omitting `.card-desc-snippet`, moving hero discovery copy to the empty state, and relocating secondary card actions—specifically covering:
     - `BacklogPageTests` (active header/toolbar layout, zero-task discovery hero, `#btn-sync-docs-tasks`)
     - `BacklogPageRejectionAndFilterTests` (status dropdown filtering instead of `.backlog-stats-bar .stat-chip`, zero-task render showing discovery hero instead of 5 `button.priority-filter-btn`, card `Reject` via icon/menu)
     - `BacklogPrioritySortingAndFilteringTests` and `BacklogRecencyAndRetentionTests` (`#backlog-all-tasks-link` format and priority filtering)
     - `KanbanBoardAndCardTests` (title-only cards, removed `Details` button, collapsible empty/terminal columns, auto-expand on incoming task, hover/menu secondary actions)
     - `DagVisualizerTests` (collapsible legend overlay and `Fit` zoom control)
     - `CoreBacklogAndNavigationE2ETests` (update `1 Prereqs` assertion when `Link`/prereqs action moves to quiet controls), `AutonomousFeatureLifecycleTests` (preserve `button.promote-btn` and visible non-empty `Closed & Archived` column), and `MobileResponsiveLayoutE2ETests` (preserve `.backlog-header`, mobile horizontal scroll-snap, and phone `+ New Task` reachability)

---

## 3. Deliverables & Testing Checklist

- [ ] **Services & Helpers (`src/NightCodeForge.Web/Services/`):**
  - [ ] Add pure C# helper for Kanban column-collapse defaults, `localStorage` persistence, and auto-expand when empty columns gain tasks.
  - [ ] Add pure C# helper for Backlog zero-task discovery state detection and active/archived summary formatting.
  - [ ] Add pure C# helper for DAG `Fit` zoom-scale calculation from graph bounds and viewport dimensions.
- [ ] **Razor Components & Scoped Styles (`src/NightCodeForge.Web/Components/`):**
  - [ ] Streamline `Backlog.razor` / `Backlog.razor.css` with the zero-task discovery hero, removed duplicate buttons and `.backlog-stats-bar`, compact archive link, and slim 1–2 row active toolbar.
  - [ ] Update `KanbanBoard.razor` / `KanbanBoard.razor.css` so all 5 columns fit cleanly on desktop with collapsible empty/terminal rails and `< 768px` scroll-snap parity.
  - [ ] Update `KanbanCard.razor` / `KanbanCard.razor.css` to title-only cards (no `.card-desc-snippet`), remove redundant `Details` button, quiet secondary actions (`Reject`, `Link`) while keeping `Triage` prominent, and migrate inline `style=` attributes to scoped CSS.
  - [ ] Streamline `DagVisualizer.razor` / `DagVisualizer.razor.css` with full-height canvas, floating collapsible legend, zoom `Fit` button, and migrated inline `style=` attributes.
- [ ] **JS Interop & Service Worker (`src/NightCodeForge.Web/wwwroot/`):**
  - [ ] Add minimal viewport/storage JS interop if needed for DAG `Fit` and column-collapse persistence; bump `CACHE_NAME` in `service-worker.js` and update `PRECACHE_URLS` for any added physical files.
- [ ] **Automated Verification (`tests/NightCodeForge.Web.Tests/`):**
  - [ ] Add/update unit tests for column-collapse/auto-expand rules, empty-state detection, and DAG `Fit` scaling.
  - [ ] Update and expand bUnit tests for `Backlog.razor`, `KanbanBoard.razor`, `KanbanCard.razor`, and `DagVisualizer.razor`.
  - [ ] Pass `CssArchitectureGuardrailTests` and fast test suite (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`).
  - [ ] Pass full test suite including Playwright E2E tests (`CoreBacklogAndNavigationE2ETests`, `AutonomousFeatureLifecycleTests`, `MobileResponsiveLayoutE2ETests`) per [AGENTS.md](../../AGENTS.md).
