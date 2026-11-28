# 🎨 Step 12.44: CSS Architecture Rationalization, Blazor Scoped Styles & Design Token Consolidation

> **Feature Implementation Step (Modular Global Stylesheets, Blazor CSS Isolation, Dead Asset Removal & Token/Primitive Harmonization)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Target Components:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests) | *Status:* Planned | *Target Framework:* .NET 10 (C# 13)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Baseline Audit

Over the course of Phases 5–12, NightCodeForge's Web UI styling grew organically by appending per-step sections onto global stylesheets without CSS isolation or design-system consolidation. A baseline audit of [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web) identified the following structural issues:

| Area | Verified Baseline | Architectural Issue |
| :--- | :--- | :--- |
| **Monolithic Global CSS** | [`wwwroot/css/app.css`](../../src/NightCodeForge.Web/wwwroot/css/app.css): **9,243 lines (206.5 KB)** | Accumulates 26+ feature sections chronologically in one flat global file (including the 425-line Step `12.46A` `/files` viewer section at lines 8818–9242) with **1,027 unique class tokens** across `theme.css` + `app.css`. |
| **Mixed-Responsibility Theme Sheet** | [`wwwroot/css/theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css): **676 lines (15.8 KB)** | Mixes `:root` design tokens (lines 1–70) with unrelated form, settings, modal, transcript, diagnostics, turn-bubble, thinking-accordion, and Markdown rules. |
| **Unused Vendor Assets** | `wwwroot/lib/bootstrap/`: **44 files (~8.3 MB)** | Never linked by [`App.razor`](../../src/NightCodeForge.Web/Components/App.razor), yet bloats the repository, static asset manifests, and published output. |
| **Unlinked Blazor CSS Isolation** | [`App.razor`](../../src/NightCodeForge.Web/Components/App.razor) omits `NightCodeForge.Web.styles.css` | Leaves unused Blazor template files [`ReconnectModal.razor`](../../src/NightCodeForge.Web/Components/Layout/ReconnectModal.razor), [`ReconnectModal.razor.css`](../../src/NightCodeForge.Web/Components/Layout/ReconnectModal.razor.css) (157 lines, light-theme leftover), and [`ReconnectModal.razor.js`](../../src/NightCodeForge.Web/Components/Layout/ReconnectModal.razor.js) orphaned (never rendered; [`MainLayout.razor`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor) renders its own inline `#components-reconnect-modal` dark banner directly) alongside empty placeholder [`MainLayout.razor.css`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor.css) / [`NavMenu.razor.css`](../../src/NightCodeForge.Web/Components/Layout/NavMenu.razor.css), while forcing every component style into global `app.css`. |
| **Inline `<style>` Blocks** | **4 Razor files (271 lines)** | Markup embeds raw `<style>` tags in [`Home.razor`](../../src/NightCodeForge.Web/Components/Pages/Home.razor) (138L), [`TranscriptAnalysisViewer.razor`](../../src/NightCodeForge.Web/Components/Transcripts/TranscriptAnalysisViewer.razor) (73L), [`FleetAnalysisDashboard.razor`](../../src/NightCodeForge.Web/Components/Transcripts/FleetAnalysisDashboard.razor) (53L), and [`Transcripts.razor`](../../src/NightCodeForge.Web/Components/Pages/Transcripts.razor) (7L). |
| **Duplicated Selectors & Primitives** | **43 duplicate top-level selectors** | Overlapping definitions across `theme.css` and `app.css`, covering both component/primitive rules (e.g., `.forge-modal-backdrop`, `.form-control-dark`, `.badge-status`, `.badge-tag`, `.file-item`, `.card-surface`, `.pipeline-stepper-container`, `.step-connector`, `.log-line`, `.btn-xs`, `.btn-outline-indigo`, `.agent-question-*`, `.think-content`) and duplicated spacing/flex utilities (`.d-flex`, `.flex-column`, `.flex-wrap`, `.align-items-*`, `.justify-content-between`, `.gap-*`, `.mb-*`, `.mt-*`, `.p-*`). |
| **Fragmented Systems** | **3 Markdown systems, 2 button/input families, 20 `@keyframes`** | `.markdown-body`, `.forge-markdown`, and `.diagnostic-markdown` overlap; `.btn-*` and `.forge-btn-*` / `.form-control-dark` and `.forge-input` drift; `@keyframes amberPulse` is defined twice alongside redundant pulse/spin animations. |
| **Token Bypass, Undefined Vars & Overrides** | **290 hex values** (62 unique), **416 `rgb()`/`rgba()`** (166 unique), **10 undefined CSS vars**, **71 `!important`** | Raw color literals bypass `:root` tokens; 10 undefined `var(--...)` names (`--bg-surface-elevated`, `--accent-red`, `--accent-rose`, `--accent-emerald`, `--accent-green`, `--forge-border-danger`, `--border-hover`, `--forge-text-muted`, `--accent-warning`, `--border-strong`) and broken `MainLayout.razor` `ErrorBoundary` classes (`forge-button forge-button-secondary`, `bi bi-exclamation-triangle-fill`) fail to style consistently; excessive `!important` flags compensate for cascade collisions. |
| **Inconsistent Breakpoints & Dead Rules** | **14 `@media` blocks**, **~43 potentially unused classes** | Breakpoints mix `1100px`, `1024px`, `900px` (×2, including Step `12.46A`), `767.98px`, `479.98px`, `min-width: 768px`, and `hover: none`; obsolete selectors remain after UI refactors. |
| **Inline `style="..."` Sprawl** | **2,609 `style=` attributes across 71 `.razor` files** (~2,533 static, ~76 dynamic `@`-interpolated) | Repetitive static layout, spacing, border, typography, and color declarations are duplicated inline across Razor templates (up to 146 per file; plus Step `12.46A`'s dynamic tree-indentation style in `Files.razor` and Step `12.46B`'s 9 static inline styles in `TaskByFile.razor`). |

---

## 2. Target CSS Architecture (Pure .NET 10, Air-Gapped, Zero External Bundlers)

The Web UI must use a **3-layer CSS architecture** built natively on ASP.NET Core / Blazor static assets (`app.MapStaticAssets()`) with **zero Node.js, npm, Sass, or external CDN dependencies**, preserving full air-gapped compatibility.

```mermaid
flowchart TB
    L1["Layer 1: Typography & Design Tokens\n• wwwroot/css/fonts.css (@font-face local woff2)\n• wwwroot/css/theme.css (:root tokens + canonical @keyframes only)"]
    L2["Layer 2: Modular Global Design System\n• wwwroot/css/base.css (reset, scrollbars, typography, focus, unified Markdown)\n• wwwroot/css/layout.css (shell grid, NavMenu, TopNavBar, mobile drawer, PWA, reconnect, toasts)\n• wwwroot/css/components.css (buttons, forms, cards, badges, alerts, modals, tables, tabs, utilities)"]
    L3["Layer 3: Colocated Blazor Scoped CSS\n• Components/**/*.razor.css → NightCodeForge.Web.styles.css\n• Feature & page-specific layouts, grids, and visual widgets"]

    L1 --> L2 --> L3
```

### Layer Breakdown & Ownership

1. **Layer 1 — Typography & Design Tokens:**
   - [`wwwroot/css/fonts.css`](../../src/NightCodeForge.Web/wwwroot/css/fonts.css): Local `@font-face` declarations for `Inter` and `JetBrains Mono` with `font-display: swap`.
   - [`wwwroot/css/theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css): **Strictly** `:root` CSS custom properties and canonical shared `@keyframes` animations. Contains **zero** element, ID, or component class selectors. Covers:
     - Obsidian surfaces, borders, text hierarchy, semantic accents & status colors, and standardized alpha tint tokens (replacing ad-hoc `rgba(...)` literals).
     - Typography stacks (`--font-sans`, `--font-mono` with native system fallbacks), spacing scale, radii, shadows, z-index layers, and transition timings.
     - Explicit syntax-highlighting and chart/SVG palette tokens where distinct from UI accents.

2. **Layer 2 — Modular Global Design System:**
   - `wwwroot/css/base.css`: Global box-sizing reset, custom Obsidian scrollbars, base typography, accessible `:focus-visible` outlines, a **single unified Markdown rendering system**, and shared syntax-highlighting token rules (`.tok-keyword`, `.tok-type`, `.tok-string`, `.tok-comment`, `.tok-number`, `.tok-punct` emitted via `MarkupString` by `SimpleSyntaxHighlighter` across `Files.razor` and `DiffViewer.razor`) backed by syntax tokens in `theme.css`.
   - `wwwroot/css/layout.css`: Application shell (`.forge-layout`, sidebar collapse, `NavMenu`, `TopNavBar`), standardized responsive shell breakpoints, mobile drawer & touch ergonomics, PWA safe-area insets, non-blocking Obsidian dark reconnect banner, and toast host positioning.
   - `wwwroot/css/components.css`: Shared design-system primitives reused across multiple feature folders — harmonized buttons, dark form inputs/selects/checkbox tiles (`.forge-field-label`, `.forge-checkbox-tile`), cards/subcards (`.forge-card`, `.card-surface`, `.card-glass`, `.forge-subcard`), `.page-header`, `.status-dot`, status/tag badges, alerts/banners, modals & overlay/bottom-sheet drawers (`.forge-modal*`, `.modal-header`/`.modal-body`/`.modal-footer`, `.task-drawer*` shared by `Backlog/TaskDetailDrawer.razor`, `Ideation/AttachmentPreviewDrawer.razor`, and `MobileResponsiveLayoutE2ETests.cs`), cross-page conversational/code primitives (`.chat-bubble`, `.chat-content-wrap`, `.think-content`, and shared raw `<pre>` preview blocks such as `.memory-raw-pre` used across `Memory.razor` and `Files.razor`), tables and `.responsive-card-table`, shared tab strips, `.spinner-pulse`, and a lean utility class set. Single-component widgets (such as `WorkspaceEmptyStateHero`, `PipelineStepper`, and `ThinkingAccordion`) belong in Layer 3 colocated `*.razor.css` files so `components.css` stays well within the 1,000-line budget.
   - **Clean Break:** Retire the monolithic `wwwroot/css/app.css` once all global primitives and feature rules are migrated to the layered global stylesheets and colocated scoped styles. Do not maintain compatibility duplicate aliases for superseded class names.

3. **Layer 3 — Colocated Blazor Scoped Stylesheets (`*.razor.css`):**
   - Enable Blazor CSS isolation in [`App.razor`](../../src/NightCodeForge.Web/Components/App.razor) by linking `NightCodeForge.Web.styles.css` after the global layers.
   - Move every page-specific and feature-specific style rule out of global CSS and inline `<style>` tags into colocated `*.razor.css` files alongside their owning components across feature areas:
     - Home dashboard (`Pages/Home.razor.css`)
     - Ideation chat, proposal cards, dependency accordion & attachments (`Pages/Ideation.razor.css`, `Ideation/*.razor.css`)
     - Workspace empty-state hero, creation wizard & settings tabs (`Workspaces/WorkspaceEmptyStateHero.razor.css`, `Workspaces/**/*.razor.css`)
     - Backlog Kanban board, cards, DAG visualizer & detail drawer (`Pages/Backlog.razor.css`, `Backlog/*.razor.css`)
     - Monitoring, active operations hero, pipeline stepper, worker cards, inspector, terminal console & shell modals (`Pages/Monitoring.razor.css`, `Pages/TaskInspector.razor.css`, `Monitoring/*.razor.css`)
     - Question inbox & agent turn cards (`Pages/Inbox.razor.css`, `Inbox/*.razor.css`, `Monitoring/AgentQuestionTurnCard.razor.css`)
     - Review Room, gate metrics, diff workspace & file tree (`Pages/Review.razor.css`, `Review/*.razor.css`)
     - Untrusted intake & triage portal (`Pages/Triage.razor.css`, `Triage/*.razor.css`)
     - Git Ext4 mirror & host sync (`Pages/GitSync.razor.css`, `GitSync/*.razor.css`)
     - Git Branch Repository File Viewer (`Pages/Files.razor.css`, migrating the 425-line Step `12.46A` section and consolidating its `@media (max-width: 900px)` block onto the 4-tier responsive scale)
     - Dev-Queue operations console (`Pages/DevQueue.razor.css`, `DevQueue/*.razor.css`)
     - Diagnostic Bash console (`Pages/EnvironmentDiagnosticShell.razor.css`)
     - Agent Memory Explorer (`Pages/Memory.razor.css`)
     - Transcripts & Fleet Analysis (`Pages/Transcripts.razor.css`, `Transcripts/*.razor.css`)
     - Tasks, TaskDetail, CreateTask & Task-File Resolver (`Pages/Tasks.razor.css`, `Pages/TaskDetail.razor.css`, `Pages/CreateTask.razor.css`, and `Pages/TaskByFile.razor.css` or shared card/state primitives in `components.css` for Step `12.46B`'s static inline styles)
     - Settings shell & settings tabs (`Pages/Settings.razor.css`, `Settings/*.razor.css`)
   - **Blazor CSS Isolation Boundary Constraints:**
     - HTML emitted via `MarkupString` (Markdown rendering, `.tok-*` syntax-highlighted code spans, inline SVGs) never receives Blazor's `b-xxxxxxxxxx` scope attribute; keep all styling targeting `MarkupString` content in Layer 2 global CSS (`base.css` / `components.css`).
     - Cross-component shell state selectors (such as `.forge-layout.sidebar-collapsed` in `MainLayout` styling child elements inside `NavMenu` and `TopNavBar`) must remain in `layout.css` (or use explicit `::deep` if ever placed in `MainLayout.razor.css`) so sidebar collapse and mobile drawer coordination across layout components never regress.
     - Parent-to-child component selectors such as `.memory-page-container:has(> .workspace-empty-hero)` and `.files-page-container:has(> .workspace-empty-hero)` cross into `<WorkspaceEmptyStateHero />`; handle them explicitly (via `::deep`, a conditional wrapper class on the parent container, or global layout rules) while keeping the `.workspace-empty-hero` class name intact for tests and parent hooks.
     - Duplicated class names used with distinct feature-specific styles across unrelated pages (such as `.file-item` in `Pages/Transcripts.razor` vs `Review/DiffWorkspace.razor`) cleanly isolate into their respective colocated `*.razor.css` files without global cascade collisions.
     - Co-locate feature-specific responsive overrides from the Step `12.8A` block in `app.css` into their owning `*.razor.css` files alongside desktop rules, keeping only shell and shared-primitive breakpoints in `layout.css` / `components.css`.
     - Where any other parent/child component boundary spans scoped styles, use `::deep` deliberately and minimally, or promote truly cross-cutting primitives to `components.css`.

---

## 3. Detailed Requirements & Constraints

### 3.1 Vendor Bloat & Orphaned Template Cleanup

1. **Vendor Bloat (`wwwroot/lib/bootstrap/`):** Delete `src/NightCodeForge.Web/wwwroot/lib/bootstrap/` completely (~8.3 MB, 44 files) along with the resulting empty `src/NightCodeForge.Web/wwwroot/lib/` directory. Verify zero references remain in markup, stylesheets, scripts, or service worker precache lists.
2. **Orphaned Reconnect Template Trio:** Delete the unused Blazor template files [`ReconnectModal.razor`](../../src/NightCodeForge.Web/Components/Layout/ReconnectModal.razor), [`ReconnectModal.razor.css`](../../src/NightCodeForge.Web/Components/Layout/ReconnectModal.razor.css), and [`ReconnectModal.razor.js`](../../src/NightCodeForge.Web/Components/Layout/ReconnectModal.razor.js) (never rendered; [`MainLayout.razor`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor) renders the Obsidian dark theme non-blocking `#components-reconnect-modal` banner directly, styled in `layout.css`).
3. **Placeholder Layout Stylesheets:** Remove the placeholder-only [`MainLayout.razor.css`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor.css) and [`NavMenu.razor.css`](../../src/NightCodeForge.Web/Components/Layout/NavMenu.razor.css) files (keeping cross-component shell layout rules in `layout.css`), or populate them strictly with single-component rules that preserve `.forge-layout.sidebar-collapsed` coordination across child layout components.

### 3.2 Inline `<style>` Block Elimination

1. Migrate all `<style>...</style>` blocks out of [`Home.razor`](../../src/NightCodeForge.Web/Components/Pages/Home.razor), [`TranscriptAnalysisViewer.razor`](../../src/NightCodeForge.Web/Components/Transcripts/TranscriptAnalysisViewer.razor), [`FleetAnalysisDashboard.razor`](../../src/NightCodeForge.Web/Components/Transcripts/FleetAnalysisDashboard.razor), and [`Transcripts.razor`](../../src/NightCodeForge.Web/Components/Pages/Transcripts.razor) into colocated `*.razor.css` files.
2. Zero `<style>` tags are permitted in any `.razor` file under `src/NightCodeForge.Web/Components`.

### 3.3 Primitives, Design Tokens, Breakpoints & Dead-Code Cleanup

1. **Unified Primitives (Clean Break):**
   - Consolidate `.markdown-body`, `.forge-markdown`, and `.diagnostic-markdown` into a single canonical Markdown system in `base.css` (with an inline variant where needed), aligning [`Files.razor`](../../src/NightCodeForge.Web/Components/Pages/Files.razor) (`<MarkdownRenderer Class="forge-markdown" />`) and [`Memory.razor`](../../src/NightCodeForge.Web/Components/Pages/Memory.razor) (`markdown-body forge-markdown`) onto that canonical class.
   - Promote cross-page shared primitives such as `.memory-raw-pre` (used by both [`Memory.razor`](../../src/NightCodeForge.Web/Components/Pages/Memory.razor) and `#files-symlink-target` in [`Files.razor`](../../src/NightCodeForge.Web/Components/Pages/Files.razor)) to `components.css` (or style `#files-symlink-target` independently in `Files.razor.css`) so scoping `Memory.razor.css` does not strip symlink preview styling.
   - Harmonize duplicate button families (`.btn-*` / `.forge-btn-*`), form controls (`.form-control-dark` / `.forge-input` / `.forge-select`), modals (`.forge-modal*`), cards, and badges (`.badge-status`, `.badge-tag`) in `components.css` and update all Razor callers to use the canonical classes.
2. **Zero Duplicate Selectors & Keyframes:**
   - Merge or eliminate all duplicate top-level selectors across global CSS files.
   - Deduplicate `@keyframes` (e.g., `amberPulse`, overlapping pulse/spin animations) into `theme.css`.
3. **Token Adoption, Undefined-Variable Resolution & `!important` Reduction:**
   - Replace hardcoded hex and `rgb()`/`rgba()` literals with `:root` custom properties from `theme.css` across both global stylesheets and `*.razor.css` files.
   - Resolve all **10 undefined `var(--...)` references** (`--bg-surface-elevated`, `--accent-red`, `--accent-rose`, `--accent-emerald`, `--accent-green`, `--forge-border-danger`, `--border-hover`, `--forge-text-muted`, `--accent-warning`, `--border-strong`) across CSS and Razor markup to canonical tokens defined in `theme.css`, and fix [`MainLayout.razor`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor)'s `ErrorBoundary` fallback markup (replacing undefined `forge-button forge-button-secondary` with canonical `.forge-btn .forge-btn-secondary` classes and removing the uninstalled `bi bi-exclamation-triangle-fill` Bootstrap Icon class).
   - Eliminate unnecessary `!important` overrides caused by load-order conflicts; reserve `!important` strictly for deliberate single-purpose utility classes where cascade override is intentional.
4. **Standardized Responsive Breakpoints:**
   - Consolidate ad-hoc breakpoints (`1100px`, `1024px`, `900px` including Step `12.46A`'s `/files` layout breakpoint, `767.98px`, `479.98px`) onto a consistent 4-tier responsive scale:
     - Desktop: `> 1024px`
     - Tablet / Compact Desktop: `<= 1024px`
     - Mobile: `< 768px` (or `<= 767.98px`)
     - Small Phone: `< 480px` (or `<= 479.98px`)
   - Preserve all mobile touch-target, drawer, and responsive table behaviors from Step `12.8A`.
5. **Dead Rule Pruning:**
   - Audit unused CSS classes before deletion, explicitly checking C# string interpolation and conditional class builders (e.g., `badge-priority-*`, `badge-status.*`, `log-*`, `log-level-*`, `tok-*`, Blazor `components-reconnect-*`) so dynamically assigned classes are preserved.

### 3.4 Pragmatic Inline `style="..."` Attribute Reduction

1. Replace static, repetitive inline `style="..."` attributes across Razor components (especially high-density pages/tabs such as `TaskDetail.razor`, `AgentProfilesTab.razor`, `FleetAnalysisDashboard.razor`, `OllamaRouterGatewayCard.razor`, `CreateTask.razor`, `WorkspaceSettingsTab.razor`, `TranscriptAnalysisViewer.razor`, `Home.razor`, `GitHubSettingsTab.razor`, `TailscaleSettingsCard.razor`, `TaskExecutionInspector.razor`, `ActiveOperationsHero.razor`, `TaskByFile.razor`) with semantic classes in `*.razor.css` or shared primitives/utilities in `components.css`.
2. Target at least a **70% reduction** in inline `style="..."` attributes compared to the **2,609** baseline (leaving **$\le 782$** total `style=` attributes across `Components/**/*.razor`; 2,533 of the 2,609 baseline attributes are static).
3. Retain inline `style="..."` **only** for genuinely dynamic runtime-computed values (e.g., workspace accent CSS custom properties `--ws-accent`, dynamic percentage progress/meter widths, dynamic SVG positioning, dynamic tree-depth indentation in `Files.razor` via `FormatTreeRowIndentStyle`, or explicit per-item dynamic colors).

### 3.5 Air-Gapped Hardening, PWA Service Worker & Existing Test Alignment

1. **Air-Gapped Guarantees:** Preserve all constraints verified by [`AirGappedSubresourcesTests.cs`](../../tests/NightCodeForge.Web.Tests/AirGappedSubresourcesTests.cs) — zero external HTTP/HTTPS subresources, local `@font-face` + `font-display: swap` in `fonts.css`, and `--font-sans`/`--font-mono` native system fallbacks in `theme.css`.
2. **PWA Service Worker ([`wwwroot/service-worker.js`](../../src/NightCodeForge.Web/wwwroot/service-worker.js)):**
   - Keep `PRECACHE_URLS` strictly to physical `wwwroot/` assets (`/` plus the 12 static assets: `/css/fonts.css`, `/css/theme.css`, `/css/base.css`, `/css/layout.css`, `/css/components.css`, `/favicon.svg`, `/favicon.png`, `/icon-192.png`, `/icon-512.png`, `/manifest.webmanifest`, `/js/app.js`, `/js/notifications.js`), removing `/css/app.css`. Do **not** add MSBuild-generated `NightCodeForge.Web.styles.css` to `PRECACHE_URLS` because it does not physically exist in `wwwroot/` and is served via `MapStaticAssets()`.
   - Bump `CACHE_NAME` (e.g., `'ncf-cache-v2'`) so installed PWAs evict the obsolete `app.css` cache on activation.
   - Update the static precache URL count assertion in [`PwaManifestAndServiceWorkerTests.cs`](../../tests/NightCodeForge.Web.Tests/PwaManifestAndServiceWorkerTests.cs) from `10` to `12` to match the updated `PRECACHE_URLS` list.
3. **Update Location-Coupled Tests:**
   - Update [`DevQueueComponentTests.cs`](../../tests/NightCodeForge.Web.Tests/DevQueueComponentTests.cs) (`DevQueueStyles_AreDefinedInAppCss`, which currently asserts legacy `.btn-outline-warning` / `.btn-outline-danger` and table/utility selectors against `app.css`) and DevQueue Razor components in lockstep so they use canonical classes and verify selectors across `components.css` and `Pages/DevQueue.razor.css`.
   - Update [`EnvironmentDiagnosticShellPageTests.cs`](../../tests/NightCodeForge.Web.Tests/EnvironmentDiagnosticShellPageTests.cs) (`DiagnosticShellStyles_AreDefinedInAppCss_AndDoNotUseUnlinkedScopedCss`) to verify selectors against `components.css` and colocated `Pages/EnvironmentDiagnosticShell.razor.css` rather than asserting everything lives in `app.css` or forbidding `*.razor.css`.
4. **Test & Client-Side JS Selector Contracts:**
   - [`MobileResponsiveLayoutE2ETests.cs`](../../tests/NightCodeForge.Web.Tests/E2E/MobileResponsiveLayoutE2ETests.cs) (`TaskDrawer_RendersAsBottomSheet_OnMobile`) injects raw DOM elements (`.task-drawer-overlay`, `.task-drawer`, `.task-drawer-body`) via JavaScript without Blazor scope attributes; keep shared drawer/bottom-sheet layout primitives in Layer 2 global `components.css` (or update the E2E test alongside the refactor).
   - [`wwwroot/js/app.js`](../../src/NightCodeForge.Web/wwwroot/js/app.js) queries `.forge-main-content`, `.think-content`, `.turn-live-thinking`, `.chat-bubble.streaming`, and `.streaming-message`, and bUnit/Playwright suites assert canonical selectors including `.forge-layout`, `.forge-nav-link`, `.forge-btn-*`, `.forge-input`, `.forge-modal*`, `.task-spec-markdown-body`, `.workspace-empty-hero`, and `.tok-*`. Preserve canonical `forge-*` primitive names and update any affected tests or JS queries in lockstep when retiring legacy aliases.

### 3.6 Automated CSS Hygiene & Budget Guardrail Tests

Add automated test coverage in [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests) to prevent CSS regressions from re-emerging:

1. **Cascade Link Order (`App.razor`):** Verify [`App.razor`](../../src/NightCodeForge.Web/Components/App.razor) loads stylesheets in strict layer order (`css/fonts.css` → `css/theme.css` → `css/base.css` → `css/layout.css` → `css/components.css` → `NightCodeForge.Web.styles.css`, accepting either direct `NightCodeForge.Web.styles.css` or `@Assets["NightCodeForge.Web.styles.css"]`) and does not reference `app.css` or `bootstrap`.
2. **No Inline `<style>` Tags:** Assert zero `<style` blocks exist in any `.razor` file under `src/NightCodeForge.Web/Components`.
3. **No Vendor Bootstrap Bloat:** Assert `wwwroot/lib/bootstrap` does not exist.
4. **Global Stylesheet Size Ceiling:** Assert no single CSS file under `wwwroot/css/` exceeds **1,000 lines**.
5. **Zero Duplicate Top-Level Selectors:** Assert no exact root-level rule selector appears more than once across global `wwwroot/css/*.css` files (while permitting responsive/feature overrides nested inside `@media` or `@supports` blocks, and keeping component-local rules isolated in `*.razor.css`).
6. **Pure Token Theme Sheet:** Assert `wwwroot/css/theme.css` contains only `:root` variable definitions and `@keyframes` blocks (zero component/page class selectors).
7. **Zero Undefined CSS Custom Properties:** Assert every `var(--...)` referenced across `wwwroot/css/*.css` and `Components/**/*.razor.css` resolves to a custom property defined in `wwwroot/css/theme.css` (with an explicit allowlist only for runtime-injected variables such as `--ws-accent`).
8. **Inline `style="..."` Attribute Budget:** Assert total `style=` attributes across `src/NightCodeForge.Web/Components/**/*.razor` remain at or below **782** ($\ge 70\%$ reduction from the 2,609 baseline).

---

## 4. Definition of Done (DoD) Checklist

- [ ] Remove unused `src/NightCodeForge.Web/wwwroot/lib/bootstrap/` (44 files / ~8.3 MB) and the empty `wwwroot/lib/` directory, all three unused `ReconnectModal.*` template files (`ReconnectModal.razor`, `ReconnectModal.razor.css`, `ReconnectModal.razor.js`), and empty layout `.razor.css` placeholders.
- [ ] Refactor `wwwroot/css/theme.css` to strictly `:root` design tokens and canonical `@keyframes`, and split monolithic `wwwroot/css/app.css` into layered global sheets (`base.css`, `layout.css`, `components.css`) under 1,000 lines each.
- [ ] Link `NightCodeForge.Web.styles.css` and the layered global stylesheets in `App.razor` in strict cascade order.
- [ ] Migrate all feature/page-specific CSS rules and all 4 inline `<style>` blocks into colocated `*.razor.css` files.
- [ ] Consolidate duplicate Markdown, button, form-control, modal, badge, breakpoint, and `@keyframes` definitions; replace hardcoded hex/`rgba()` values with `:root` tokens; resolve all 10 undefined `var(--...)` references and fix `MainLayout.razor`'s `ErrorBoundary` fallback classes; prune verified dead rules.
- [ ] Reduce static inline `style="..."` attributes across Razor components by $\ge 70\%$ ($\le 782$ remaining from the 2,609 baseline), keeping inline styles only for runtime-computed values.
- [ ] Update `wwwroot/service-worker.js` (`PRECACHE_URLS` to 12 physical static assets and bumped `CACHE_NAME`), `PwaManifestAndServiceWorkerTests.cs`, `DevQueueComponentTests.cs`, `EnvironmentDiagnosticShellPageTests.cs`, and any selector-coupled bUnit/E2E tests (including `MobileResponsiveLayoutE2ETests.cs`).
- [ ] Add automated CSS hygiene and budget guardrail tests (including undefined CSS variable and inline `style=` budget assertions) in `tests/NightCodeForge.Web.Tests`.
- [ ] Verify visual parity across desktop, tablet, and mobile viewports on core routes (`/`, `/ideation`, `/backlog`, `/monitoring`, `/inspector/{id}`, `/inbox`, `/review/{id}`, `/triage`, `/git-sync`, `/files`, `/dev-queue`, `/memory`, `/diagnostics/shell`, `/transcripts`, `/tasks/by-file`, `/settings`, and the dark-theme reconnect banner).
- [ ] Verify full non-E2E suite passes via `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and full Playwright E2E suite passes via `dotnet test`.
