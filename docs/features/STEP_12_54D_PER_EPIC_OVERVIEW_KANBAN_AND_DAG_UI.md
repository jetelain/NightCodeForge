# 📊 Step 12.54D: Per-Epic Overview, Scoped Kanban Board & Scoped Visual DAG UI

> **Feature Implementation Step — Epic Portfolio Visibility, Scoped Kanban & Scoped Visual DAG**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.54A: Workflow Engine Generalization, Path-Scope Safeguards & Docs/Skills Preset](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | [Step 12.54B: Minimal TaskKind, 1-Level Epic Hierarchy, Markdown Sync & Child Auto-Gating](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | [Step 12.54C: Automated Epic Business-Goal Verification Workflow & Linked Ideation Maturation](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md)  
> *Related Steps:* [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.1B: Orchestrator Prerequisite Suspension & Blocker UI](../archive/phase-12/STEP_12_1B_ORCHESTRATOR_PREREQUISITE_SUSPENSION_AND_BLOCKER_UI.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Web`, `tests/NightCodeForge.Web.Tests`, `tests/NightCodeForge.Acceptance.Tests`  
> *Status:* Proposed (`v0.2`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Once Epics group maturing ideas and multi-task delivery chains (Steps 12.54B and 12.54C), a workspace-wide flat Kanban board or full-workspace DAG quickly becomes noisy:

1. **No Business-Objective Portfolio View:** Maintainers cannot see at a glance which Epics are still maturing in Ideation, which are actively delivering child PRs (`3/5 Closed`), and which are waiting in `Ready` for final Epic verification sign-off.
2. **Cluttered Workspace DAG & Kanban:** Viewing all tasks from multiple unrelated Epics in one graph obscures intra-epic dependencies, cross-epic blockers, and the end-of-epic verification gate.
3. **Friction Authoring & Promoting Grouped Tasks:** Creating child tasks, promoting an Epic together with its `Suggested` children, or jumping directly into an Epic-linked Ideation session requires first-class scoped controls.

This step delivers the **`🎯 Epics`** overview mode, an **Epic Scope Selector & dedicated `/epics/{EpicId:int}` routes**, **per-Epic scoped Kanban boards**, **per-Epic scoped Visual DAGs** (with external prerequisite ghost nodes and a terminal Epic Verification Gate node), and full authoring/detail UI integration.

---

## 2. Target UX & Architecture

```mermaid
flowchart TB
    subgraph Nav ["Backlog Header & Routing (/backlog, /epics/{id})"]
        ViewSwitch["View Switcher:\n[🎯 Epics | 📊 Kanban | 🕸️ Visual DAG]"]
        ScopeBar["Epic Scope Selector:\nAll Work | Standalone | 🎯 Epic #100"]
    end

    ViewSwitch --> EpicsView["🎯 Epics Overview\nCards with Lifecycle Badge, Segmented Progress,\nIdeate / Kanban / DAG / Promote Actions"]
    ScopeBar -->|Scoped to Epic #100| EpicHeader["Pinned Epic Context Header\nObjective + Progress + Verification Round + Sign-Off"]
    EpicHeader --> ScopedKanban["📊 Scoped Kanban\nColumns filtered to Epic #100 children"]
    EpicHeader --> ScopedDag["🕸️ Scoped Visual DAG\nExternal Prereq Ghost Nodes -> Child Tasks -> 🎯 Epic Verification Sink"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Epics Overview & Epic Scope Navigation (`Backlog.razor` & `/epics/{EpicId:int}`)
1. **3-Mode View Switcher:** Extend [`Backlog.razor`](../../src/NightCodeForge.Web/Components/Pages/Backlog.razor) from 2 view modes (`Kanban`, `Dag`) to 3 modes (`Epics`, `Kanban`, `Dag`):
   - `🎯 Epics`: portfolio view listing all Epics in the active workspace (filtering out archived/closed Epics older than the existing retention cutoff, with the same "View All Tasks" link behavior).
   - `📊 Kanban Board` and `🕸️ Visual DAG`: support an **Epic Scope Selector** (`All Work` | `Standalone Tasks` | `🎯 <Epic Title>`).
2. **Bookmarkable Scoped Routes:** Support workspace-aware routes `/epics/{EpicId:int}` and `/w/{WorkspaceId:int}/epics/{EpicId:int}` (alongside `/backlog` query/route state) resolving into the scoped Backlog experience defaulting to the selected Epic's Kanban or DAG view.
3. **Epic Overview Card Content:** Each Epic card MUST display:
   - Epic `#ID`, title, priority badge, and business-objective excerpt.
   - Derived lifecycle badge (computed by a dedicated C# presentation/rollup helper): `Maturing` (when `Suggested` or has only `Draft`/`Suggested` children), `In Delivery` (`x/y Closed`), `Verifying` (Epic verification running), `Gaps Found (Round N)` (when follow-up proposals exist), `Ready for Sign-Off` (`Ready`), or `Closed`.
   - Segmented child progress bar showing counts for `Closed`, `Ready`, `In-Flight`, `Open`, and `Suggested` children (omitting `Rejected`/`Cancelled` from the active denominator while optionally noting them in tooltip/subtitle).
   - Quick actions: **Kanban**, **DAG**, **💡 Ideate** (navigates to [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor) bound to `Conversation.TaskId = epic.Id`), **Promote** (when `Suggested`), and **Inspect / Approve** (when `Ready`).

### 3.2 Scoped Kanban per Epic (`KanbanBoard.razor` & `KanbanCard.razor`)
1. **Pinned Epic Context Header:** When Kanban is scoped to an Epic, render a compact pinned header strip above [`KanbanBoard.razor`](../../src/NightCodeForge.Web/Components/Backlog/KanbanBoard.razor) showing:
   - Business objective summary, segmented child progress bar, and current Epic verification status / round badge.
   - Expandable latest **Verification Round Report** summary (when at least one verification round has run).
   - Contextual actions: **➕ New Child Task** (opens creation pre-bound to `ParentTaskId = epic.Id`), **💡 Ideate for Epic**, **Promote Epic** (if `Suggested`), and **✅ Approve & Close Epic** (if `Status == Ready`).
2. **Workspace-Wide Kanban Hygiene (`All Work`):**
   - Display a clickable **Epic pill badge** on child [`KanbanCard.razor`](../../src/NightCodeForge.Web/Components/Backlog/KanbanCard.razor) items (clicking it scopes the board to that Epic).
   - Display the task's **Workflow badge** when non-default (e.g., `docs-and-skills`).
   - Provide an optional **Group by Epic** swimlane toggle in `All Work` mode.
   - Keep `TaskKind.Epic` items out of mergeable code columns (`Implemented` / PR merge columns) so Epics are never confused with mergeable branch tasks; surface active Epics via the `🎯 Epics` view or a compact Epics summary strip.

### 3.3 Scoped Visual DAG per Epic (`DagVisualizer.razor` & `DagLayoutEngine.cs`)
1. **Pure Layout Engine Extension ([`DagLayoutEngine`](../../src/NightCodeForge.Web/Services/DagLayoutEngine.cs)):**
   - Add an Epic-scoped layout computation mode returning structured nodes and edges without embedding layout math in Razor code-behind:
     - **Child Task Nodes:** All active/visible child tasks of the selected Epic connected by their intra-epic `depends_on` edges.
     - **External Prerequisite Ghost Nodes:** Whenever a child task depends on a prerequisite task whose `ParentTaskId != epic.Id`, render a compact, distinct **external ghost node** (dashed border, `#ID`, status indicator, title) positioned to the left of the dependent child, with an edge showing cross-epic blocking state. Clicking a ghost node navigates to that external task (or switches scope to its Epic).
     - **Terminal Epic Verification Gate Sink Node:** Render a dedicated rightmost sink node representing the Epic's own verification gate (`epic-verification`), with dashed convergence edges from every leaf child task (child with no intra-epic dependents) and live state styling (`Blocked on N children`, `Verifying — Round N`, `Gaps Found`, `Ready for Sign-Off`, `Closed`). Clicking the sink node opens the Epic's detail/verification drawer.
2. **Preserve SVG Accessibility & Zoom/Pan Ergonomics:** Keep existing SVG pan/zoom, status colors, and culture-invariant coordinate formatting in [`DagVisualizer.razor`](../../src/NightCodeForge.Web/Components/Backlog/DagVisualizer.razor).

### 3.4 Authoring, Bulk Promotion & Detail Views
1. **Task & Epic Creation ([`CreateTask.razor`](../../src/NightCodeForge.Web/Components/Pages/CreateTask.razor) & [`TaskCreationModal.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskCreationModal.razor)):**
   - Add **Kind** selector (`Task` vs `Epic`).
   - When `Kind == Task`: show **Parent Epic** selector (list of workspace Epics in non-terminal or active statuses, pre-selected if launched from an Epic view) and **Workflow** selector (`standard-3-agent`, `docs-and-skills`, etc.).
   - When `Kind == Epic`: hide/disable `Parent Epic` (1-level hierarchy invariant), default **Workflow** to `epic-verification`, and adapt description helper/placeholder guidance toward business objectives & verification criteria.
2. **Bulk Promotion in [`MaintainerPromotionModal.razor`](../../src/NightCodeForge.Web/Components/Backlog/MaintainerPromotionModal.razor):**
   - When promoting an Epic from `Suggested` to `Open`, detect any `Suggested` child tasks belonging to that Epic and display an opt-in checkbox: *"Also promote N Suggested child task(s) with this priority and merge mode"*.
   - Execute the promotion atomically through a dedicated service in `NightCodeForge.Web/Services` / `Core` (validating every task before mutating state), not inside `.razor` `@code`.
3. **Task & Epic Detail Views ([`TaskDetailDrawer.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskDetailDrawer.razor) & [`TaskDetail.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskDetail.razor)):**
   - **On Child Tasks:** Show clickable **Parent Epic** link + **Workflow** badge (editable before execution starts).
   - **On Epics:** Show child tasks summary list with live statuses and quick navigation, chronological **Verification Round Reports**, linked **Ideation Sessions** with **💡 Continue in Ideation**, and the **✅ Approve & Close Epic** action when `Status == Ready` (replacing Git diff/squash-merge controls that do not apply to `VerifyOnBaseBranch` Epics).

### 3.5 UI Presentation & CSS Hygiene (`AGENTS.md` Compliance)
1. **Presentation Separation:** Keep all Epic rollup computation, lifecycle badge derivation, Kanban grouping/filtering, DAG projection, and bulk-promotion orchestration in dedicated C# services/helpers under `src/NightCodeForge.Web/Services/` (extending helpers like [`BacklogStatusClassifier`](../../src/NightCodeForge.Web/Services/BacklogStatusClassifier.cs), [`TaskCreationUiService`](../../src/NightCodeForge.Web/Services/TaskCreationUiService.cs), and [`TaskMutationService`](../../src/NightCodeForge.Web/Services/TaskMutationService.cs)), leaving `.razor` `@code` blocks strictly for UI state binding and event dispatch.
2. **Pure-CSS 3-Layer & Scoped Styles:**
   - Place all new page- and component-specific styles in colocated `*.razor.css` files (`Backlog.razor.css`, `KanbanBoard.razor.css`, `DagVisualizer.razor.css`, etc.).
   - Enforce **zero inline `<style>` tags** and **zero static `style="..."` attributes** (reserve `style=` strictly for runtime-computed values like progress segment percentages or workspace accent tokens).
   - Reference only custom properties defined in [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css) or declared locally in the same stylesheet.
   - Support all 4 responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), and avoid `transform: scale(...)` animations on clickable controls so Playwright actionability stability checks remain reliable.

---

## 4. Deliverables & Testing Checklist

- [ ] **Web UI Services & Layout Engine (`NightCodeForge.Web/Services`):**
  - [ ] Implement Epic rollup & lifecycle classification helper (progress counts, `Maturing`/`In Delivery`/`Verifying`/`Gaps Found`/`Ready for Sign-Off`/`Closed` status derivation, Kanban Epic grouping).
  - [ ] Extend [`DagLayoutEngine`](../../src/NightCodeForge.Web/Services/DagLayoutEngine.cs) with Epic-scoped layout generation including external prerequisite ghost nodes and the terminal Epic Verification Gate sink node.
  - [ ] Extend [`TaskCreationUiService`](../../src/NightCodeForge.Web/Services/TaskCreationUiService.cs) and [`TaskMutationService`](../../src/NightCodeForge.Web/Services/TaskMutationService.cs) for `Kind`, `ParentTaskId`, `WorkflowId`, bulk Epic+children promotion, and `ApproveAndCloseEpicAsync`.
- [ ] **Blazor Components & Scoped CSS (`NightCodeForge.Web/Components`):**
  - [ ] Update [`Backlog.razor`](../../src/NightCodeForge.Web/Components/Pages/Backlog.razor) with the `🎯 Epics` view, Epic Scope Selector, and `/epics/{EpicId:int}` routing.
  - [ ] Update [`KanbanBoard.razor`](../../src/NightCodeForge.Web/Components/Backlog/KanbanBoard.razor) and [`KanbanCard.razor`](../../src/NightCodeForge.Web/Components/Backlog/KanbanCard.razor) with the pinned Epic Context Header, clickable Epic/Workflow badges, and optional Group-by-Epic swimlanes.
  - [ ] Update [`DagVisualizer.razor`](../../src/NightCodeForge.Web/Components/Backlog/DagVisualizer.razor) to render external prerequisite ghost nodes and the Epic Verification Gate sink node.
  - [ ] Update [`CreateTask.razor`](../../src/NightCodeForge.Web/Components/Pages/CreateTask.razor), [`TaskCreationModal.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskCreationModal.razor), [`MaintainerPromotionModal.razor`](../../src/NightCodeForge.Web/Components/Backlog/MaintainerPromotionModal.razor), [`TaskDetailDrawer.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskDetailDrawer.razor), [`TaskDetail.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskDetail.razor), and [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor) for Epic linking and sign-off.
- [ ] **Automated Testing (`NightCodeForge.Web.Tests` & `NightCodeForge.Acceptance.Tests`):**
  - [ ] Unit tests for the Epic rollup/grouping helper and `DagLayoutEngine` Epic-scoped layout (ghost nodes, leaf-to-sink edges, missing/cross-epic edge handling).
  - [ ] bUnit component tests for `Backlog` (`🎯 Epics` view, Epic Scope Selector), `KanbanBoard` (pinned Epic header, swimlane toggle), `DagVisualizer` (ghost & sink node rendering), `MaintainerPromotionModal` (bulk promote Suggested children), and `TaskDetailDrawer` (`Approve & Close Epic` + Verification Round Reports).
  - [ ] Verify [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs) passes with zero violations across all new/modified `.razor` and `.razor.css` files.
  - [ ] Add Playwright E2E acceptance test coverage in `NightCodeForge.Acceptance.Tests` for creating an Epic + child tasks, scoping Kanban/DAG to the Epic, and completing Epic sign-off; run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
