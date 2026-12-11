# 🎯 Step 12.54B: Minimal TaskKind, 1-Level Epic Hierarchy, Markdown Sync & Child Auto-Gating

> **Feature Implementation Step — Business-Objective Epics & Parent-Child Scheduling**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.54A: Workflow Engine Generalization, Path-Scope Safeguards & Docs/Skills Preset](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | [Step 12.54C: Automated Epic Business-Goal Verification Workflow & Linked Ideation Maturation](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md) | [Step 12.54D: Per-Epic Overview, Scoped Kanban Board & Scoped Visual DAG UI](STEP_12_54D_PER_EPIC_OVERVIEW_KANBAN_AND_DAG_UI.md)  
> *Related Steps:* [Step 12.1B: Orchestrator Prerequisite Suspension & Blocker UI](../archive/phase-12/STEP_12_1B_ORCHESTRATOR_PREREQUISITE_SUSPENSION_AND_BLOCKER_UI.md) | [Step 12.13A: Ideation Backlog Mutation Tools & Prompt Policy](../archive/phase-12/STEP_12_13A_IDEATION_BACKLOG_MUTATION_TOOLS_AND_PROMPT_POLICY.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md) | [docs/TASK_MARKDOWN_SPECIFICATION.md](../TASK_MARKDOWN_SPECIFICATION.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`  
> *Status:* Proposed (`v0.2`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

As a repository's backlog grows, cohesive multi-PR initiatives require a period of ideation and maturation before implementation begins, plus a way to group related PR-sized tasks under a shared **business objective**:

1. **Flat Backlog Overload:** Currently all [`ForgeTask`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs) items sit at a single flat level. Multi-task initiatives can only express sequential execution via `depends_on`, which conflates *"Task B needs Task A's code on `main`"* with *"Tasks A, B, and C belong to the same business milestone."*
2. **No Container for End-of-Initiative Verification:** Even when `depends_on` chains connect tasks, there is no parent entity representing the overarching business goal that waits for all children (including parallel branches) to close before running integrated goal verification (Step 12.54C).
3. **Avoid Duplicating Task Infrastructure:** Introducing a completely separate `Epic` table would duplicate [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs), `ForgeTaskHistory`, `Conversation` linkage, `TaskAttachmentLink`, and GitHub mirroring.

This step keeps **`ForgeTask` unified** with a minimal **`TaskKind`** enum (`Task`, `Epic`), adds a strict **1-level `ParentTaskId`** relationship, extends `docs/tasks/*.md` batch synchronization with `kind:` and flexible `parent:` resolution, and implements **automatic Epic gating & cascade unblocking** when child tasks complete.

---

## 2. Target Architecture

```mermaid
flowchart TB
    subgraph Hierarchy ["1-Level Ownership Hierarchy (parent)"]
        Epic["🎯 Epic (#100)\nKind = Epic | Status = Open (Gated)\nWorkflow = epic-verification"]
        C1["📄 Child #101\nKind = Task | Closed ✅"]
        C2["📄 Child #102\nKind = Task | Closed ✅"]
        C3["📄 Child #103\nKind = Task | In-Flight ⚡"]
        C4["📄 Child #104\nKind = Task | Rejected 🗑️"]

        Epic -->|parent| C1
        Epic -->|parent| C2
        Epic -->|parent| C3
        Epic -->|parent| C4
    end

    subgraph ExecutionDAG ["Independent Execution Order (depends_on)"]
        C1 -->|"depends_on: [101]"| C3
    end

    C3 -->|"Last active child closes\n(TaskMergeAndCascadeCoordinator)"| Gate{"All non-Rejected/non-Cancelled\nchildren Closed?"}
    Gate -->|No| Wait["Epic remains dormant in Open\n(Zero GPU usage)"]
    Gate -->|Yes| Unblock["Auto-enqueue Epic #100\nfor Automated Verification (12.54C)"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Minimal `TaskKind` & 1-Level Hierarchy (`ForgeTask` & Persistence)
1. **Domain Model Extensions (`ForgeTask`):**
   - Add `TaskKind` enum in [`NightCodeForge.Core.Domain`](../../src/NightCodeForge.Core/Domain/Enums.cs):
     - `Task = 0` *(default)*: standard deliverable task producing file/code changes on a feature branch.
     - `Epic = 1`: business-objective parent grouping child `Task` items.
   - Add `TaskKind Kind { get; set; } = TaskKind.Task;` and `int? ParentTaskId { get; set; }` (with `ForgeTask? ParentTask` and `ICollection<ForgeTask> ChildTasks` navigation properties) on [`ForgeTask`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs).
2. **EF Core Persistence & Schema:**
   - Configure the self-referencing `ParentTaskId -> Id` relationship in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs) with an index on `(WorkspaceId, ParentTaskId)` and `DeleteBehavior.Restrict` (never silently cascade-delete child tasks or orphan them without explicit validation).
   - Provide an EF Core migration adding `Kind` (default `0`) and `ParentTaskId` (nullable) without breaking existing `ForgeTask` rows.
3. **Strict Hierarchy & Mutation Invariants (Fail Fast):**
   - **Epic-Only Parents:** A `ParentTaskId` MUST reference an existing task in the **same `WorkspaceId`** whose `Kind == TaskKind.Epic`. Referencing a missing task, cross-workspace task, or `TaskKind.Task` MUST fail fast with a dedicated domain exception (never silently ignore or auto-promote the target to `Epic`).
   - **1-Level Depth Enforcement:** A `TaskKind.Epic` task MUST NOT have a `ParentTaskId` (nested sub-epics are forbidden in this phase). Attempting to set `ParentTaskId` on an `Epic` or switch a task with a `ParentTaskId` to `Kind = Epic` MUST fail fast.
   - **Self-Parenting Prevention:** `task.ParentTaskId == task.Id` MUST fail fast.
   - **Demotion Guard:** Changing `Kind` from `Epic` to `Task` while the task has any child tasks (`ChildTasks.Any()`) MUST fail fast.
4. **Default Workflow Mapping by `TaskKind`:**
   - When creating a task without an explicit `WorkflowId` / `workflow`:
     - `TaskKind.Task` resolves to the workspace default (or global default `standard-3-agent`).
     - `TaskKind.Epic` resolves to the canonical Epic workflow (`epic-verification`, Step 12.54C; or fail fast with `WorkflowNotFoundException` if missing).
   - Assigning a `BranchAndMerge` code-delivery workflow to an `Epic` (or a `VerifyOnBaseBranch` workflow to a regular `Task`) MUST fail validation rather than allowing mismatched execution semantics.

### 3.2 Separation of `parent` vs `depends_on` & Automatic Epic Gating
1. **Orthogonal Semantics:**
   - `ParentTaskId` (`parent`) expresses business grouping only and MUST NOT be stored as a `TaskDependency` row.
   - Child tasks MAY freely define `depends_on` edges among siblings within the same Epic, across Epics, or onto standalone tasks. Cycle detection in [`DependencyResolutionEngine`](../../src/NightCodeForge.Core/Dependencies/DependencyResolutionEngine.cs) continues governing `depends_on` edges, while the 1-level parent invariant guarantees parent-child ownership is strictly acyclic.
2. **Automatic Epic Gating Rule (`DependencyResolutionEngine`):**
   - Extend [`DependencyResolutionEngine.IsReadyForExecutionAsync`](../../src/NightCodeForge.Core/Dependencies/DependencyResolutionEngine.cs) (and `ITaskDependencyStore` queries backing it) so that when `Kind == TaskKind.Epic`, readiness requires **both** standard `depends_on` readiness **and** child completion gating:
     - The Epic has **at least one** active child task (not `Rejected` and not `Cancelled`), **AND**
     - **Every** active (non-`Rejected`, non-`Cancelled`) child task has `Status == TaskOverallStatus.Closed`.
   - Any active child in `Draft`, `Suggested`, `Open`, `Reviewed`, `Implemented`, `Ready`, or `Failed` MUST block the parent Epic from starting execution, preventing forgotten `Suggested` or failed child tasks from triggering premature Epic verification.
   - Expose clear blocker metadata (e.g., counts/IDs of blocking child tasks alongside prerequisite `depends_on` IDs) so the UI and logs explain *why* an `Open` Epic is waiting.
3. **Cascade Unblocking on Child Closure & Rejection (`TaskMergeAndCascadeCoordinator`):**
   - Extend [`TaskMergeAndCascadeCoordinator`](../../src/NightCodeForge.Core/Workflow/TaskMergeAndCascadeCoordinator.cs) (`CascadeUnblockDependentTasksAsync` and external PR closure paths) so whenever a child task transitions to `Closed`—via local merge, `MergeMode.Automatic`, or `SyncMergedPullRequestsAsync`:
     - Inspect `task.ParentTaskId`. If present and the parent Epic is in `TaskOverallStatus.Open` (not `WaitingForHuman`, not already in-flight, and no active Hangfire job), re-evaluate `IsReadyForExecutionAsync(epic.Id)`.
     - If all remaining gating conditions are now satisfied, automatically enqueue the Epic's initial workflow stage into Hangfire (`_jobQueue.EnqueueStage(...)`) and update scheduling state identically to `depends_on` cascade unblocking.
   - **Child Rejection / Cancellation Re-Evaluation:** When a maintainer rejects or cancels a child task (e.g., via `RejectTaskAsync` or `CancelTaskAsync`), if the parent Epic is `Open` and all *other* remaining active children are already `Closed` (with at least one closed child remaining), trigger the same Epic readiness check and enqueue if ready.
4. **Re-Gating When New Children Are Added:**
   - Attaching a new non-`Closed` child (or restoring/un-rejecting a child) to an `Open` Epic that has not started execution MUST keep the Epic gated until the new child closes. If a Hangfire job was somehow queued for that Epic while unstarted, the orchestrator's lock-time `EnsureReadyForExecutionAsync` check MUST cleanly defer/clear it until children close.

### 3.3 Bidirectional Markdown Sync & Batch Authoring (`docs/tasks/*.md`)
1. **Flat Storage + Frontmatter Extensions (`TaskFrontmatter`):**
   - Keep task markdown files in the existing flat `docs/tasks/YYYY-MM-DD-<slug>.md` layout (and `docs/tasks/archive/` on close) so file watching, collision naming, and baseline tracking remain uniform.
   - Extend [`TaskFrontmatter`](../../src/NightCodeForge.Core/Services/TaskFrontmatter.cs) with:
     - `kind`: `"task"` (default, omitted on export when `Task`) or `"epic"` (`[YamlMember(Alias = "kind")]`).
     - `parent`: nullable flexible reference (`[YamlMember(Alias = "parent")]`) accepting numeric ID, exact filename, filename without date prefix, slug, or full title—matching the exact reference grammar used by `depends_on` in [`docs/TASK_MARKDOWN_SPECIFICATION.md`](../TASK_MARKDOWN_SPECIFICATION.md).
2. **Topological Batch Resolution & Normalization (`TaskMarkdownSyncService`):**
   - When multiple new/updated markdown files are synchronized together in [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs):
     - Include `parent` edges in the batch ordering graph so newly authored `Epic` files are persisted in SQLite and assigned database IDs **before** any child tasks referencing them.
     - Validate all hierarchy invariants fail-fast (`TaskMarkdownSyncException`): unknown `parent` reference, `parent` pointing to a `Task` instead of an `Epic`, an `Epic` declaring a `parent`, or invalid `kind` string.
     - Normalize `parent` in-place on disk to the canonical numeric Epic ID (`parent: 100`) alongside `id` and `depends_on`.
3. **Documentation Update:** Update [`docs/TASK_MARKDOWN_SPECIFICATION.md`](../TASK_MARKDOWN_SPECIFICATION.md) with `kind`, `workflow`, and `parent` schema documentation and a multi-file Epic + child tasks batch authoring example.

### 3.4 Backlog Mutation Tools & Proposals (`propose_tasks` & `edit_task`)
1. **`TaskProposal` & `propose_tasks` Tool:**
   - Extend [`TaskProposal`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs) with `Kind` (`string?`, default `"task"`) and `ParentRef` / `ParentTaskId` (`string?` / `int?`) so agents can propose an Epic and its child tasks in one `propose_tasks` batch (referencing the Epic by ID, slug, or title within the same proposal batch).
   - Update [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs) `PendingProposals` persistence and [`BacklogManagementToolModule`](../../src/NightCodeForge.Agents/Tools/BacklogManagementToolModule.cs) to create Epics ahead of children, resolve intra-batch parent references, and apply hierarchy validation fail-fast.
2. **`edit_task` & `get_task` Tools:**
   - Expose `kind`, `parent`, and `workflow` in `get_task` output and allow mutating `parent` / `kind` / `workflow` in `edit_task` (respecting existing session/status mutability policy and all hierarchy invariants).

---

## 4. Deliverables & Testing Checklist

- [ ] **Domain & Persistence (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Add `TaskKind` enum (`Task`, `Epic`) and `ParentTaskId` / `ParentTask` / `ChildTasks` to [`ForgeTask`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs), plus EF Core configuration and migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
  - [ ] Enforce fail-fast domain validation for Epic-only parents, 1-level depth, same-workspace constraint, self-parent prevention, and demotion guard when children exist.
- [ ] **Auto-Gating & Cascade Unblocking (`NightCodeForge.Core`):**
  - [ ] Update [`DependencyResolutionEngine`](../../src/NightCodeForge.Core/Dependencies/DependencyResolutionEngine.cs) and `ITaskDependencyStore` so `Open` Epics require >= 1 active child and all active (non-`Rejected`/non-`Cancelled`) children in `Closed` status before becoming runnable.
  - [ ] Update [`TaskMergeAndCascadeCoordinator`](../../src/NightCodeForge.Core/Workflow/TaskMergeAndCascadeCoordinator.cs) (and rejection/cancellation lifecycle hooks) so closing or rejecting the final blocking child automatically enqueues the ready `Open` parent Epic.
- [ ] **Markdown Sync & Agent Backlog Tools (`NightCodeForge.Core`, `NightCodeForge.Agents`, `docs/`):**
  - [ ] Add `kind:` and flexible `parent:` batch resolution and numeric normalization to [`TaskFrontmatter`](../../src/NightCodeForge.Core/Services/TaskFrontmatter.cs) and [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs), and update [`docs/TASK_MARKDOWN_SPECIFICATION.md`](../TASK_MARKDOWN_SPECIFICATION.md).
  - [ ] Extend [`TaskProposal`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs), [`BacklogManagementToolModule`](../../src/NightCodeForge.Agents/Tools/BacklogManagementToolModule.cs), and `PendingProposals` persistence to support `kind` and `parent` across batch proposals and `edit_task`.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for hierarchy validation invariants (non-Epic parent rejected, nested Epic rejected, cross-workspace parent rejected, demoting Epic with children rejected).
  - [ ] Unit/integration tests for `DependencyResolutionEngine` Epic gating (0 children blocked, `Suggested`/`Open`/`Failed` child blocks Epic, `Rejected`/`Cancelled` child ignored once >= 1 `Closed` child exists) and `TaskMergeAndCascadeCoordinator` automatic Epic enqueue on final child close (local merge + external PR sync + last blocking child rejection).
  - [ ] Integration tests for `TaskMarkdownSyncService` batch authoring an Epic + interdependent children with slug-based `parent:` and `depends_on:` normalized to numeric IDs on disk.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
