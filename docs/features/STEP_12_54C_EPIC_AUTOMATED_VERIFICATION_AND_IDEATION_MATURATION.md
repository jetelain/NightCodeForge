# 🧭 Step 12.54C: Automated Epic Business-Goal Verification Workflow & Linked Ideation Maturation

> **Feature Implementation Step — End-to-End Business Objective Auditing & Idea Maturation**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.54A: Workflow Engine Generalization, Path-Scope Safeguards & Docs/Skills Preset](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | [Step 12.54B: Minimal TaskKind, 1-Level Epic Hierarchy, Markdown Sync & Child Auto-Gating](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | [Step 12.54D: Per-Epic Overview, Scoped Kanban Board & Scoped Visual DAG UI](STEP_12_54D_PER_EPIC_OVERVIEW_KANBAN_AND_DAG_UI.md)  
> *Related Steps:* [Step 12.31: Interactive Ideation Agent Coordinator](../archive/phase-12/STEP_12_31_INTERACTIVE_IDEATION_AGENT_COORDINATOR_AND_WARM_EXECUTION_CONTEXT.md) | [Step 12.13A: Ideation Backlog Mutation Tools & Prompt Policy](../archive/phase-12/STEP_12_13A_IDEATION_BACKLOG_MUTATION_TOOLS_AND_PROMPT_POLICY.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md) | [docs/ARCHITECTURE.md](../ARCHITECTURE.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`  
> *Status:* Proposed (`v0.2`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Even when every individual PR-sized child task passes its isolated code review and unit tests, two real-world gaps remain for multi-task initiatives:

1. **Maturing Ideas Before Coding:** Early product or architectural ideas often span multiple Ideation chats before concrete PRs can be sliced. Without an Epic-bound Ideation context, notes and requirements scatter across unrelated workspace chats or premature `Suggested` tasks.
2. **Integrated Business-Goal Verification:** Merging three separate PRs does not guarantee that the combined system satisfies the original business objective, integrates cleanly without cross-PR regressions, or avoids missed wiring between components.

This step introduces **`WorkflowExecutionMode.VerifyOnBaseBranch`**, seeds the canonical **`epic-verification`** automated verification workflow (integrated deterministic verification + agentic business-goal audit capable of proposing `Suggested` follow-up tasks), and links **Ideation sessions** (`Conversation.TaskId`) directly to Epics for persistent idea maturation.

---

## 2. Target Architecture

```mermaid
flowchart TB
    Ideation["💡 Epic-Linked Ideation Chat\n(Conversation.TaskId = Epic #100)"] -->|Refines Objective & Slices Children| Children["Child Tasks (#101..#103)\nStatus = Suggested -> Open -> Closed"]
    Children -->|Final Active Child Closes| Unblock["Auto-Unblock Epic #100\n(Step 12.54B)"]
    Unblock --> V1["Stage 1: epic-integrated-baseline\n(Deterministic build + test on base_branch)"]
    V1 -->|Captures Build/Test Results & Diagnostics| V2["Stage 2: epic-goal-audit\n(Agentic Review on base_branch + Child Ledger + Diffs)"]
    V2 --> Decision{"Business Goal\nAchieved?"}
    Decision -->|"Yes (0 proposals)"| Complete["Persist Verification Report\nManualReviewRequired -> Ready (Approve & Close)\nAutomatic -> Closed"]
    Decision -->|"No (Gaps / Failures found)"| Propose["Invoke propose_tasks -> New Suggested Children\n(ParentTaskId = #100, Human-in-the-Loop)"]
    Propose --> Regate["Epic #100 resets to Open (Round N+1)\nRe-gated until maintainer promotes & closes new children"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 `WorkflowExecutionMode.VerifyOnBaseBranch` Lifecycle
1. **Execution Mode Enum (`WorkflowDefinition`):**
   - Add `WorkflowExecutionMode` enum in [`NightCodeForge.Core.Domain`](../../src/NightCodeForge.Core/Domain/Enums.cs):
     - `BranchAndMerge = 0` *(default)*: allocates a dedicated `feature/task-*` worktree/branch, enforces production diffs, and completes via Git squash-merge or external PR.
     - `VerifyOnBaseBranch = 1`: runs against an isolated clean checkout of `task.BaseBranch` at latest `HEAD`, produces no deliverable branch, and never merges a Git diff.
   - Add `WorkflowExecutionMode ExecutionMode { get; set; } = WorkflowExecutionMode.BranchAndMerge;` on [`WorkflowDefinition`](../../src/NightCodeForge.Core/Domain/WorkflowDefinition.cs) with an EF Core migration.
2. **Orchestrator & Workspace Preparation Behavior (`TaskOrchestrator` / `ITaskWorkspacePreparer`):**
   - When executing a `VerifyOnBaseBranch` workflow:
     - Prepare a clean read/verify worktree (or detached worktree) pinned to `origin/<baseBranch>` / local `<baseBranch>` `HEAD` without creating a `feature/*` branch, without pushing branches, and without claiming GitHub PR delivery state.
     - Skip non-empty diff enforcement across all stages of the workflow.
     - On terminal stage completion **when zero follow-up tasks were proposed**:
       - If `task.MergeMode == MergeMode.ManualReviewRequired`: set `task.Status = TaskOverallStatus.Ready` so the maintainer can inspect the Verification Round Report and explicitly sign off.
       - If `task.MergeMode == MergeMode.Automatic`: transition `task.Status = TaskOverallStatus.Closed` directly (recording audit history and archiving the Epic markdown) without invoking Git merge.
3. **Explicit Epic Sign-Off Operation (`ITaskOrchestrator` / `ITaskLifecycleMutationCoordinator`):**
   - Add a dedicated lifecycle operation (e.g., `ApproveAndCloseEpicAsync(int epicTaskId, string? reviewComment, ...)`) that validates `task.Kind == TaskKind.Epic`, `Workflow.ExecutionMode == WorkflowExecutionMode.VerifyOnBaseBranch`, and `task.Status == TaskOverallStatus.Ready`, transitions `Status = TaskOverallStatus.Closed`, records audit history, updates [`ITaskDependencyStore`](../../src/NightCodeForge.Core/Dependencies/ITaskDependencyStore.cs), and archives the Epic markdown—failing fast with dedicated domain exceptions on invalid kind or status.

### 3.2 Canonical `epic-verification` Workflow Preset
1. **Seed & Reconcile Preset:** Add a canonical factory method on [`StandardWorkflowDefinitions`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs) for code `"epic-verification"` (`ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch`, `IsDefault = false`, `WorkspaceId = null`) and reconcile it in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
2. **Stage 1 — `epic-integrated-baseline` (`DeterministicComposite`, `QueueTier.Implementation`):**
   - Executes `build,test` against the integrated `base_branch` worktree (respecting workspace build/test timeout overrides and deterministic output filtering).
   - Configured with `FailOnError = false` so integrated compilation or test failures do **not** burn retries blindly or stall the Epic in `Failed`; instead, full pass/fail counts and failure diagnostics flow into [`PipelineDataBag`](../../src/NightCodeForge.Core/Workflow/PipelineDataBag.cs) for Stage 2 analysis.
3. **Stage 2 — `epic-goal-audit` (`GenericAgenticStage`, `QueueTier.CodeReview`):**
   - Runs with read/inspection + sandbox verification test execution capabilities (can read files and run targeted tests/commands via `bash` in the isolated verification worktree, plus invoke `propose_tasks` and `ask`, without pushing commits).
   - **Epic Verification Context Injection:** A dedicated context builder in Core/Agents MUST populate the Scriban prompt template (`PipelineDataBag` / context model) with:
     - The Epic's full specification (Business Objective, Scope, and Goal Verification Criteria).
     - Complete **Child Task Ledger**: for every child task, its `#ID`, title, terminal status (`Closed`, `Rejected`, `Cancelled`), `MergeMode`, `SquashCommitSha` (if merged), and concise completion summary / changed-files stat.
     - **Stage 1 Integrated Baseline Results**: total/passed/failed test counts, build status, and any failure diagnostics.
     - **Prior Verification Rounds History**: summaries and verdicts from previous rounds (if `VerificationRound > 1`) so the agent verifies whether previously identified gaps were actually resolved.
   - **Audit Outcomes:**
     - **Goal Achieved:** Agent writes a clear Verification Report detailing how each business criterion is satisfied (citing verified files and test runs) and finishes without calling `propose_tasks`.
     - **Gaps or Failures Found:** Agent invokes `propose_tasks` to propose concrete, PR-sized follow-up tasks (with `depends_on`, `workflow`, `affectedFiles`, and `acceptanceCriteria`) addressing each unmet criterion or integration failure, and explains the findings in its completion summary.

### 3.3 Strict Human-in-the-Loop Gap Remediation & Verification Rounds
1. **Follow-Up Tasks Always Enter as `Suggested`:**
   - Extend [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs) `PendingProposals` handling so proposals emitted during an Epic's `VerifyOnBaseBranch` run:
     - Are stamped with `ParentTaskId = epic.Id`, `Kind = TaskKind.Task`, `Origin = TaskOrigin.Ideation` (or stage actor attribution in audit history), and `Status = TaskOverallStatus.Suggested` (**never** auto-promoted to `Open`).
     - Resolve intra-batch `DependsOnTitles` / `DependsOnIds` and requested `workflow` codes (defaulting to `standard-3-agent`, or `docs-and-skills` when appropriate).
     - Sync immediately to `docs/tasks/*.md` with `parent: <epic.Id>`.
2. **Structured Verification Round Report Persistence:**
   - Persist a structured **Verification Round Record** (round index starting at `1`, UTC timestamp, stage/model metadata, integrated build/test summary, verdict `Passed` | `GapsFound`, report body, and list of proposed follow-up task IDs) in `PipelineDataBag` (and `ForgeTaskHistory` audit entry) so both the UI and subsequent verification rounds can inspect it deterministically.
3. **Re-Gating Epic for Round N+1 (`GapsFound`):**
   - When `epic-goal-audit` emits one or more proposals via `propose_tasks`:
     - Keep/return `epic.Status = TaskOverallStatus.Open` (do **not** advance to `Ready` or `Closed`).
     - Reset `epic.CurrentStageId` to the initial stage of `epic-verification`, clear active-run completion markers (`HasExecutionRun = false`, `MaxExecutedStageOrder = 0`), increment `VerificationRound`, and clean up the verification worktree/container.
     - Because the newly created follow-up tasks are `Suggested` (Step 12.54B), the Epic remains dormant in `Open` until the maintainer reviews, promotes (or rejects) those follow-ups and all active children close again—automatically triggering Verification Round `N + 1`.
4. **No Infinite Autonomous Loops:** Because every remediation proposal enters `Suggested` and requires explicit maintainer promotion, runaway GPU loops are prevented by design.

### 3.4 Epic-Linked Ideation Maturation (`Conversation.TaskId`)
1. **Bind Ideation Sessions to Epics:**
   - Leverage the existing nullable `Conversation.TaskId` foreign key in [`Conversation`](../../src/NightCodeForge.Core/Domain/Conversation.cs) for `ConversationType.Ideation` sessions targeted at an Epic.
   - Enforce fail-fast validation when creating or opening an Epic-linked Ideation session: `TaskId` must belong to the active `WorkspaceId` and have `Kind == TaskKind.Epic`.
2. **Context-Aware Maturation Prompts (`IdeationSystemPromptBuilder` & `IdeationConversationCoordinator`):**
   - Extend [`IdeationSystemPromptBuilder`](../../src/NightCodeForge.Agents/Ideation/IdeationSystemPromptBuilder.cs) and [`IdeationConversationCoordinator`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs) so when an Ideation session is bound to an Epic:
     - The system/bootstrap context injects the Epic's current title, business objective, current child tasks (with statuses), and latest Verification Round Report (if any).
     - Prompt instructions guide the agent to help mature the Epic's business requirements first, update the Epic spec when refined (via `edit_task`), and decompose into PR-sized child tasks with `parent` pre-bound to the Epic ID when invoking `propose_tasks`.
3. **Default Parent Stamping in Epic-Linked Sessions:** In an Epic-linked Ideation session, any `propose_tasks` proposal emitted without an explicit `parent` MUST automatically default `ParentTaskId` to the linked Epic's ID (unless the proposal itself is `kind: "epic"`).

---

## 4. Deliverables & Testing Checklist

- [ ] **Verification Execution Mode & Lifecycle (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Add `WorkflowExecutionMode` (`BranchAndMerge`, `VerifyOnBaseBranch`) to [`WorkflowDefinition`](../../src/NightCodeForge.Core/Domain/WorkflowDefinition.cs) and EF Core migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
  - [ ] Update [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs) and [`ITaskWorkspacePreparer`](../../src/NightCodeForge.Core/Workflow/ITaskWorkspacePreparer.cs) to prepare clean base-branch verification checkouts without feature branches or empty-diff errors, and add `ApproveAndCloseEpicAsync` on [`ITaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/ITaskOrchestrator.cs) / [`ITaskLifecycleMutationCoordinator`](../../src/NightCodeForge.Core/Workflow/ITaskLifecycleMutationCoordinator.cs).
- [ ] **`epic-verification` Preset & Verification Round Loop (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`, `NightCodeForge.Agents`):**
  - [ ] Seed and reconcile `epic-verification` (`epic-integrated-baseline` + `epic-goal-audit`) in [`StandardWorkflowDefinitions`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs) and [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
  - [ ] Implement the Epic verification context builder (child ledger, `SquashCommitSha` diff stats, Stage 1 baseline diagnostics, prior verification rounds) and persist structured Verification Round Reports.
  - [ ] Extend `PendingProposals` handling so `epic-goal-audit` proposals become `Suggested` child tasks (`ParentTaskId = epic.Id`) and cleanly reset/re-gate the Epic in `Open` for the next verification round.
- [ ] **Epic-Linked Ideation Maturation (`NightCodeForge.Agents` & `NightCodeForge.Core`):**
  - [ ] Support Epic-bound `Conversation.TaskId` Ideation sessions in [`IdeationConversationCoordinator`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs) and [`IdeationSystemPromptBuilder`](../../src/NightCodeForge.Agents/Ideation/IdeationSystemPromptBuilder.cs), injecting Epic context and defaulting `propose_tasks` children to the linked Epic.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for `WorkflowExecutionMode.VerifyOnBaseBranch` branching/merge skipping, `ApproveAndCloseEpicAsync` validation, and Verification Round Report serialization.
  - [ ] Integration tests covering the full Epic verification loop: (a) all children close -> Epic auto-runs -> goal achieved (`ManualReviewRequired` pauses at `Ready` -> `ApproveAndCloseEpicAsync` -> `Closed`; `Automatic` closes directly), and (b) `epic-goal-audit` invokes `propose_tasks` -> new `Suggested` child created with `ParentTaskId = epic.Id` -> Epic resets to `Open` and stays blocked until follow-up child closes -> Round 2 passes.
  - [ ] Unit/integration tests for Epic-linked Ideation context injection and automatic `ParentTaskId` stamping.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
