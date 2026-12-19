# 🔍 Step 12.60: Review Room Diff Ergonomics, Viewed Tracking & Sticky Actions

> **Feature Implementation Step — Per-File Viewed Progress, File/Hunk Navigation, Full-File Deep Links & Sticky Review Bar**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.3: Conversational UI Unification & Review Ergonomics](../archive/phase-12/STEP_12_3_CONVERSATIONAL_UI_UNIFICATION_AND_REVIEW_ERGONOMICS.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.46A: Git Branch File Viewer](../archive/phase-12/STEP_12_46A_GIT_BRANCH_FILE_VIEWER.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.1.0` Pre-Release Polish — Priority 4) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

When reviewing multi-file or large diffs in [`Review.razor`](../../src/NightCodeForge.Web/Components/Pages/Review.razor), [`DiffWorkspace.razor`](../../src/NightCodeForge.Web/Components/Review/DiffWorkspace.razor), and [`DiffViewer.razor`](../../src/NightCodeForge.Web/Components/Review/DiffViewer.razor), maintainers currently lack:
1. A way to mark individual files as **Viewed** (with automatic invalidation if a new agent run changes a file's diff) and step cleanly between changed files (`Prev` / `Next` + keyboard shortcuts).
2. Hunk-level stepping inside long files and a direct link to open the full file in `/files`.
3. Persistent access to the primary review actions (`Approve & Merge`, `Request Changes (N)`, drafted comment count) while scrolled deep into a diff.

This step adds these GitHub-style review ergonomics strictly within the existing Review components, with zero overlap against `v0.2`/`v0.3` roadmap work.

---

## 2. Required Behaviors & Constraints

### 2.1 Per-File "Viewed" Tracking & File Stepping (`DiffWorkspace.razor`)
1. **Fingerprint-Keyed Viewed State Service:**
   - Track viewed files in a dedicated presentation/state service in `src/NightCodeForge.Web/Services/` keyed by `(TaskId, filePath, diffFingerprint)` (e.g., deterministic hash of the file's diff content/stats).
   - When an agent re-runs and modifies a file's diff, its fingerprint changes and the stale viewed flag is **automatically invalidated** so maintainers never skip unreviewed changes.
   - Persist viewed state across in-app navigation (e.g., scoped state service and/or optional `localStorage` persistence with graceful fallback).
2. **Viewed Toggle & Tree Indicator:**
   - Render a **Viewed** checkbox/toggle in the diff controls bar for the active file and show a subtle viewed indicator (checkmark / muted label) in the file tree built from [`ReviewFileTreeBuilder.cs`](../../src/NightCodeForge.Web/Services/ReviewFileTreeBuilder.cs).
   - Display a `X / N viewed` progress badge/pill at the top of the changed-files pane.
3. **File Stepping & Keyboard Shortcuts:**
   - Add **`Prev File` / `Next File`** buttons navigating the flattened visible file order cleanly (wrapping disabled at boundaries or clearly bounded).
   - Support **`Alt+ArrowUp`** (Previous File) and **`Alt+ArrowDown`** (Next File) keyboard shortcuts, strictly **ignored** whenever focus is inside `input`, `textarea`, `select`, or `[contenteditable]` elements.
4. **Optional Parameters for Shared Callers:**
   - Because `<DiffWorkspace>` and `<DiffViewer>` are also rendered by `TaskExecutionInspector.razor` and `TaskDetail.razor` (plus existing bUnit tests), all new parameters (`WorkspaceId`, `TaskId`, `FeatureBranch`, `BaseBranch`, and viewed-tracking flags/callbacks) must be **optional/nullable** and degrade gracefully when omitted.

### 2.2 Diff Viewer Enhancements (`DiffViewer.razor`)
1. **Full-File `/files` Deep Link & Copy Path:**
   - Turn the static `<code>@File.Path</code>` header label in [`DiffViewer.razor`](../../src/NightCodeForge.Web/Components/Review/DiffViewer.razor) into a clickable **"Open full file"** link built via [`FileViewerPresentationHelper.BuildFileViewerUrl`](../../src/NightCodeForge.Web/Services/FileViewerPresentationHelper.cs), passing **`taskId`** (for fallback `SquashCommitSha` / `TaskBaseBranch` resolution when a feature branch is deleted) and targeting the task's **feature branch** (or **base branch** for deleted files, `File.ChangeType == FileChangeType.Deleted`). When branch/workspace parameters are omitted, fall back to the static `<code>@File.Path</code>` label.
   - Add a compact **Copy Path** button reusing the existing `NightCodeForge.copyTextToClipboard(text)` helper in [`wwwroot/js/app.js`](../../src/NightCodeForge.Web/wwwroot/js/app.js) with transient `✓` confirmation feedback.
2. **Hunk Stepping (`Prev Hunk` / `Next Hunk`):**
   - Compute changed hunk anchors in a pure C# helper in `src/NightCodeForge.Web/Services/` for both **Side-by-Side** and **Unified** diff views. In Side-by-Side diffs, account for DiffPlex `ChangeType.Imaginary` padding rows (treat a row as changed when either the Old or New line is not `ChangeType.Unchanged`, and group contiguous changed rows into hunks).
   - Render **`Prev Hunk` / `Next Hunk`** buttons with an indicator (e.g., `Hunk 2 / 5`) that scrolls the diff viewport smoothly using the existing `NightCodeForge.scrollCodeLineIntoView` / `scrollToElement` helpers in `wwwroot/js/app.js`; hide or disable controls when the file has 0 or 1 changed hunks.

### 2.3 Sticky Review Action Bar (`Review.razor`)
1. **Persistent Primary Actions:**
   - Keep primary review actions (**`Approve & Merge`**, **`Request Changes (N)`**, drafted inline comment count badge, and PR delivery controls when applicable) accessible in a sticky header or footer bar while scrolling deep into long diffs inside `.forge-main-content`.
   - Account for `.file-tree { position: sticky; top: 1rem; }` in `DiffWorkspace.razor.css` so the sticky action bar never overlaps the file tree (e.g., prefer a sticky bottom bar with bottom container padding or coordinate sticky top offsets).
   - Avoid obscuring diff content on short mobile viewports: adapt layout cleanly across all 4 responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`).
2. **CSS Hygiene & Guardrails (`AGENTS.md`):**
   - Keep component-specific styles in colocated `*.razor.css` files using tokens from [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css).
   - Zero `<style>` tags in `.razor` files, zero static inline styles in touched code (replace any moved legacy inline style such as `#header-comment-badge` in `Review.razor` with a CSS class), zero hardcoded color literals outside `theme.css`, and no `transform: scale(...)` animations on clickable controls so [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs) passes.
   - Update `CACHE_NAME` in [`wwwroot/service-worker.js`](../../src/NightCodeForge.Web/wwwroot/service-worker.js) when adding the guarded `Alt+ArrowUp` / `Alt+ArrowDown` keyboard listener (and any optional `localStorage` helper) in [`wwwroot/js/app.js`](../../src/NightCodeForge.Web/wwwroot/js/app.js).

---

## 3. Deliverables & Testing Checklist

- [ ] **Pure C# Services (`NightCodeForge.Web`):**
  - [ ] Implement viewed-file state service keyed by `(TaskId, filePath, diffFingerprint)` with automatic invalidation on changed diff fingerprints.
  - [ ] Add pure C# helpers for flattened file-stepping navigation and changed hunk anchor indexing across both Side-by-Side and Unified diff models.
- [ ] **Razor Components & Scoped Styles (`NightCodeForge.Web`):**
  - [ ] Update [`DiffWorkspace.razor`](../../src/NightCodeForge.Web/Components/Review/DiffWorkspace.razor) with `X / N viewed` progress pill, tree viewed indicators, `Prev File` / `Next File` controls, and guarded `Alt+ArrowUp` / `Alt+ArrowDown` shortcuts.
  - [ ] Update [`DiffViewer.razor`](../../src/NightCodeForge.Web/Components/Review/DiffViewer.razor) with clickable `/files` link (feature branch vs base branch for deleted files), Copy Path button, and `Prev Hunk` / `Next Hunk` controls.
  - [ ] Add sticky review action bar in [`Review.razor`](../../src/NightCodeForge.Web/Components/Pages/Review.razor) respecting all 4 responsive breakpoints.
- [ ] **Automated Testing (`NightCodeForge.Web.Tests`):**
  - [ ] Unit tests for diff-fingerprint viewed tracking/invalidation, file-stepping bounds, and Side-by-Side / Unified hunk anchor computation.
  - [ ] bUnit tests for viewed checkbox + progress pill, `Prev`/`Next` file navigation, `DiffViewer` `/files` deep link (modified vs deleted file) and hunk controls, and `Review` sticky action bar rendering.
  - [ ] Run [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs), `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and full test suite including E2E acceptance tests per [AGENTS.md](../../AGENTS.md).
