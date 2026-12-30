# ⏸️ Step 12.71: Return Task to Suggested (Suspend & Rework Lifecycle)

> **Feature Implementation Step — Reversible Task Suspension to Neutral `Suggested` State for Spec Rework & Deferred Execution**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.1B: Prerequisite Suspension & Blocker UI](../archive/phase-12/STEP_12_1B_ORCHESTRATOR_PREREQUISITE_SUSPENSION_AND_BLOCKER_UI.md) | [Step 12.13B: Refine in Ideation Workflow & Mutation UI](../archive/phase-12/STEP_12_13B_REFINE_IN_IDEATION_WORKFLOW_AND_MUTATION_UI.md) | [Step 12.54B: Minimal TaskKind & 1-Level Epic Hierarchy](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | [Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) | [Step 12.68B: Task Lifecycle Mutations, Remediation CLI & `ncf-operator` Skill](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md) | [Step 12.70: Backlog, Kanban & Visual DAG Streamlined Layout](../archive/phase-12/STEP_12_70_BACKLOG_KANBAN_DAG_STREAMLINED_LAYOUT.md) | [Step 12.52A: Handoff Core, Machine Bindings & Bundle Engine](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Motivation

Today, once a task is promoted out of `Suggested` and hits a blocker that prevents immediate execution—such as an incomplete or wrong specification discovered during review, a missing external dependency, or upstream work that must land first—NightCodeForge offers only awkward choices:
- **Reject:** Terminal, closes the mirrored GitHub issue, and archives `docs/tasks/*.md` into `docs/tasks/archive/`.
- **Cancel:** Terminal and leaves the task ineligible for **Refine in Ideation** (`IdeationRefinementHelper.CanRefine`).
- **Restart Pipeline:** Immediately re-enqueues the task into Hangfire, causing it to run again against the same blocker.

This step adds a clean, reversible **Return to Suggested (Demote / Suspend)** lifecycle transition across Core orchestration, `/api/v1/*`, `ncf`, and the Web UI. Returning a task to the neutral `TaskOverallStatus.Suggested` state cleanly stops active/pending work, clears Inbox/Review badges, unlocks spec editing in `docs/tasks/*.md`, **Refine in Ideation**, and dependency adjustments, and keeps downstream dependent tasks safely DAG-blocked until the task is ready to be re-promoted (`Suggested → Open`).

---

## 2. Core Lifecycle Transition & Invariants (`NightCodeForge.Core`)

### 2.1 Eligible & Forbidden Source States
- **Permitted source statuses:** `Open` (both unstarted and started), `Reviewed`, `Implemented`, `Ready`, `Failed`, and `Cancelled`.
- **Forbidden source statuses (fail fast with domain exception / `409 Conflict`, never silent no-op):**
  - `Closed` or any task with `SquashCommitSha != null` (already merged).
  - `Triage` (internal Stage 0 session record).
  - `Draft` (unaccepted ideation proposal).
  - `Rejected` (terminal archived backlog item).
  - Already `Suggested`.

### 2.2 Lock-Safe Execution & Teardown Sequence
Implement in [`ITaskLifecycleMutationCoordinator`](../../src/NightCodeForge.Core/Workflow/ITaskLifecycleMutationCoordinator.cs) / [`ITaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/ITaskOrchestrator.cs), obeying the `AGENTS.md` `<= 10` constructor parameter ceiling (`TaskLifecycleMutationCoordinator` is currently at **9 of 10** parameters—implement using its existing collaborators without exceeding 10):

1. Validate initial snapshot status; signal active execution cancellation (`_cancellationManager.Cancel(taskId)`) if registered.
2. Acquire the per-task mutual-exclusion lock (`AcquireTaskLockAsync`) and reload the fresh task entity to re-verify eligibility under lock.
3. Delete any pending/active Hangfire job (`LastHangfireJobId`) and clear `LastHangfireJobId = null`.
   - **Orchestrator Lock-Wait Guard:** Add `TaskOverallStatus.Suggested` to all three non-runnable status checkpoints in `TaskOrchestrator.ProcessTaskAsync` (pre-lock, post-task-lock, and post-`BareHost`-sentinel-lock) so an already-dequeued worker waiting on a lock aborts cleanly if the task was demoted while waiting (even after `LastHangfireJobId` is cleared).
4. **Environment & Git Teardown (Conditional on `HasExecutionRun`):**
   - **If unstarted (`!HasExecutionRun`):** Skip worktree, container, and branch teardown (non-destructive state transition).
   - **If execution had started (`HasExecutionRun == true`):** Tear down the task sandbox container (`CleanupTaskContainerSafeAsync`), remove the task worktree (`RemoveWorktreeSafeAsync`), and delete the local `feature/task-{id}` branch (`DeleteTaskBranchSafeAsync`)—do **not** call `ResetTaskWorkspaceToBaseAsync` (which recreates the worktree and force-pushes `origin`). Later re-promotion will branch cleanly from the latest `BaseBranch`.
5. **Task State Reset:**
   - `Status = TaskOverallStatus.Suggested`
   - `CurrentStageId = string.Empty`
   - `FeatureBranch = string.Empty` (when the local task branch is deleted)
   - `HasExecutionRun = false`
   - `MaxExecutedStageOrder = 0`
   - `PipelineDataJson = "{}"`
   - `IsWaitingForHuman = false`
   - `InterruptedStageId = null`
   - `InterruptedAgentProfileId = null`
   - `IsDeferredByPause = false`
   - `SquashCommitSha = null`
   - **Open GitHub PR Handling (`PullRequestNumber != null`):** Clear `PullRequestNumber = null` and `PullRequestUrl = null` only when explicitly confirmed (`confirmDiscardWork: true` / modal warning that the remote GitHub PR is **not** automatically closed and must be closed or superseded manually), and fix `InMemoryTaskRepository.UpdateAsync` so setting these fields to `null` clears them instead of resurrecting stale values—ensuring `SyncMergedPullRequestsAsync` never polls a stale PR after re-promotion.
6. **Questions, Checkpoints & Stage Conversations:**
   - Mark all pending `Questions` (`QuestionStatus.Pending`) **and** any `QuestionStatus.Answered` questions whose `BatchId` starts with `GitHubClaimConflictConstants.ClaimConflictBatchPrefix` as `QuestionStatus.Skipped` (clearing Inbox waiting badges immediately and preventing stale claim-conflict answers from auto-cancelling the task upon later re-promotion).
   - Clear `StageCheckpoints.SerializedMemory`.
   - Mark any active/waiting/interrupted/pending `ConversationType.StageRun` conversations as `StageExecutionStatus.Superseded` (preserving past transcripts/history for audit and **never** touching Ideation conversations).
7. **Preserved Backlog Data (Never Archived):**
   - Preserve `Title`, `Description`, `Priority`, `MergeMode`, `BaseBranch`, `Difficulty`, `WorkflowId`, `Kind`, `ParentTaskId`, `TaskAttachments`, incoming and outgoing `TaskDependencies` (downstream dependent tasks remain safely DAG-blocked until this task is re-promoted and `Closed`), `ExecutionRecords` (`StageExecutionRecord`, preserving cost/token telemetry), `ForgeTaskHistory`, and `ExecutionLogs`.
   - **Epic Compatibility ([Step 12.54B](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md)):** Demoting a child task re-gates an unstarted `Open` parent Epic (keeping the Epic dormant until the child is re-promoted and closed); demoting a `TaskKind.Epic` preserves its `ChildTasks` links, `ParentTaskId` references on children, and prior verification round history.
   - Call `SyncMarkdownTaskSafeAsync` (not `SyncTaskMarkdownAndMirrorAsync`, avoiding spurious `git push host-origin` failures and dirty-tree alerts) with content-hash suppression to keep the task's markdown active in `docs/tasks/*.md` with `status: Suggested`. For previously `Cancelled` tasks that were already moved into `docs/tasks/archive/`, sync restores the file back into `docs/tasks/` and removes the archived duplicate.
8. **Audit, Telemetry & Ideation Context Sync:**
   - Persist `ForgeTaskHistory` and `ExecutionLog` with explicit `changedBy` (`AuditActors.User` or validated `AuditActors.Cli` / `X-Ncf-Actor` from [Step 12.68B](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md)) and optional `reason`.
   - Update orchestrator store status and waiting flag (`UpdateTaskStatusInStoreAsync`, `SetWaitingForHumanInStoreAsync`).
   - Run `TaskBadgeCounter.SynchronizeBadgeCountsAsync` so Inbox and Review badges drop immediately.
   - **Warm Ideation Context Invalidation (Zero New Constructor Parameters):** Because `TaskLifecycleMutationCoordinator` is at `9/10` constructor parameters (and [Step 12.68B](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md) uses the 10th for the shared remediation service), broadcast `AgentActivityKind.Notice` via the existing `_streamer` with `AgentActivityMetadataKeys.ActionType = AgentActivityConstants.ActionTypeTaskSuspended` and `AgentActivityMetadataKeys.WorkspaceId = task.WorkspaceId` so `IdeationConversationCoordinator` invalidates warm context cleanly for API/CLI callers too (plus direct `MarkWorkspaceContextDirty` in Web `TaskMutationService`). Update `ShowcaseTaskOrchestrator` to stay aligned with `ITaskOrchestrator`.
9. **GitHub Mirroring (`12.11D`):**
   - Add a `MirrorTaskDemotedAsync` (or `MirrorTaskSuspendedAsync`) method on `IGitHubTaskMirrorService` and `ITaskWorkspacePreparer` (adding zero new constructor parameters—both are already at `10/10`) that swaps active execution labels (`ncf:in-progress` / `ncf:ready-for-review`) back to `ncf:triaged` / `ncf:backlog` (guarded by active siblings), never closes the mirrored issue, and posts an on-hold comment when `PostMilestoneComments` is enabled.

---

## 3. Control-Plane API & `ncf` CLI (`Step 12.68A` / `Step 12.68B` Integration)

- **`POST /api/v1/tasks/{id}/demote`**
  - Protected declaratively with `.RequireAuthorization(ControlPlanePolicies.Tasks)` (`api` **OR** `api:tasks`, intentionally matching `reject`/`cancel`—started-work discards are gated by `confirmDiscardWork`), Standby `409 Conflict` guard, and strict `X-Ncf-Actor` allowlist attribution ([Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) / [Step 12.68B](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md)).
  - Accepts optional JSON body `{ "reason": "...", "confirmDiscardWork": false }`.
  - **Atomic Server-Side Confirmation Guard (No TOCTOU):** Under `AcquireTaskLockAsync`, if `(task.HasExecutionRun || task.PullRequestNumber != null) && !confirmDiscardWork`, fail fast with `409 Conflict` (`CONFIRMATION_REQUIRED`, returning `hasExecutionRun`, `hasOpenPullRequest`, and `dependentTaskIds`) instead of relying on a racy client-side `GET` before `POST`.
  - Returns `200 OK` with updated summary: `{ "id", "status": "Suggested", "hadExecutionRun", "discardedWork", "clearedPullRequestNumber", "skippedQuestionCount", "dependentTaskIds" }`.
  - Returns uniform JSON error envelope on unknown ID (`404 Not Found`) or forbidden source status (`409 Conflict`).
- **`ncf task demote <id> [--reason "..."] [--confirm] [--json]`** *(with **`suspend`** accepted as a CLI alias: `ncf task suspend <id> ...`)*
  - Forwards `--confirm` directly as `confirmDiscardWork: true` (no pre-flight `GET` race). If the server returns `409 CONFIRMATION_REQUIRED`, prints the clear warning and exits **`2`**.
- **Operator Skill (`Step 12.68B`):** Update the embedded `ncf-operator` skill to document `ncf task demote` / `suspend` as the clean way to shelve blocked or wrong-spec tasks back to `Suggested` before reworking `docs/tasks/*.md` + `ncf task sync`.

---

## 4. Web UI Surfaces (`NightCodeForge.Web`)

Aligned with [Step 12.70](../archive/phase-12/STEP_12_70_BACKLOG_KANBAN_DAG_STREAMLINED_LAYOUT.md) and `AGENTS.md` presentation/CSS rules:

1. **Shared Confirmation Modal (`ReturnToSuggestedModal`):**
   - Optional reason input (`placeholder` guiding the user to note why it was deferred).
   - Explicit warning banner when `HasExecutionRun == true` clarifying that in-flight execution state, pending questions, and unmerged worktree/branch changes will be cleared (while spec, attachments, dependencies, and history remain preserved).
   - Informational notice whenever outgoing dependents exist (e.g., *"N dependent task(s) (#id1, #id2) will remain blocked until this task is re-promoted and completed"*).
2. **Entry Points:**
   - **`TaskDetail.razor` & `TaskDetailDrawer.razor`:** **Return to Suggested** button for eligible tasks (note `TaskDetailDrawer.razor` is currently a standalone component exercised via bUnit); once demoted, **Refine in Ideation** (`IdeationRefinementHelper.CanRefine`) immediately unlocks.
   - **`TaskExecutionInspector.razor` (hosted by `TaskInspector.razor`), `Review.razor`, & `QuestionCard.razor` (hosted by `Inbox.razor`, with an `OnTaskDemoted` callback refreshing `Inbox._pendingQuestions`):** **Return to Suggested** action so a maintainer blocked on a `WaitingForHuman` question, `Failed` stage, or `Ready` review can shelve the task in one click.
   - **`KanbanCard.razor`:** Place **Return to Suggested** inside the quiet secondary `⋯` menu (consistent with [Step 12.70](../archive/phase-12/STEP_12_70_BACKLOG_KANBAN_DAG_STREAMLINED_LAYOUT.md)) for eligible cards.
3. **Architecture & CSS Hygiene (`AGENTS.md`):**
   - Place eligibility rules (`CanReturnToSuggested`), modal state/copy formatting, and orchestrator delegation inside `src/NightCodeForge.Web/Services/`—never inside Razor `@code` blocks.
   - Put all styles in colocated `*.razor.css` files using [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css) tokens, with zero inline `<style>` tags and zero static inline `style="..."` attributes so `CssArchitectureGuardrailTests` passes.

---

## 5. Deliverables & Testing Checklist (DoD)

- [ ] Core `ReturnToSuggested` transition implemented in `ITaskLifecycleMutationCoordinator` / `ITaskOrchestrator` (and `ShowcaseTaskOrchestrator`, keeping all constructors `<= 10` parameters; `ConstructorParameterCeilingTests` passes):
  - [ ] Handles `Open` (unstarted & started), `Reviewed`, `Implemented`, `Ready`, `Failed`, and `Cancelled` (un-archiving `docs/tasks/archive/*.md` back to `docs/tasks/`).
  - [ ] Adds `TaskOverallStatus.Suggested` to all three non-runnable status guards in `TaskOrchestrator.ProcessTaskAsync` (preventing lock-wait race execution).
  - [ ] Fails fast with explicit errors on `Closed` (`SquashCommitSha != null`), `Triage`, `Draft`, `Rejected`, and already-`Suggested`.
  - [ ] Uses `CleanupTaskContainerSafeAsync` → `RemoveWorktreeSafeAsync` → `DeleteTaskBranchSafeAsync` (not `ResetTaskWorkspaceToBaseAsync`) and `FeatureBranch = string.Empty` when `HasExecutionRun == true`; calls `SyncMarkdownTaskSafeAsync` (not `SyncTaskMarkdownAndMirrorAsync`).
  - [ ] Skips pending questions **and** answered `ClaimConflictBatchPrefix` questions, clears Inbox/Review badges, clears checkpoints, supersedes only `ConversationType.StageRun` conversations (never Ideation), preserves spec/attachments/dependencies/`ExecutionRecords`/history, clears `PullRequestNumber`/`PullRequestUrl` (fixing `InMemoryTaskRepository.UpdateAsync`) when confirmed, mirrors demotion via `MirrorTaskDemotedAsync` (swapping active labels, never closing the issue), and broadcasts `ActionTypeTaskSuspended` via `_streamer` to invalidate warm Ideation context.
- [ ] `POST /api/v1/tasks/{id}/demote` (`.RequireAuthorization(ControlPlanePolicies.Tasks)`, Standby `409`, server-side `confirmDiscardWork` `409 CONFIRMATION_REQUIRED`, `X-Ncf-Actor` attribution, `403` for `api:read`, `409` on forbidden status) and `ncf task demote` / `suspend` (`--confirm` → `confirmDiscardWork: true`, exit `2` when omitted on started/PR task) implemented and tested.
- [ ] `ncf-operator` skill updated to document `ncf task demote` / `suspend`.
- [ ] `ReturnToSuggestedModal` (incl. open-PR warning when `PullRequestNumber != null`) and entry points wired in `TaskDetail.razor`, `TaskDetailDrawer.razor`, `TaskExecutionInspector.razor`, `Review.razor`, `QuestionCard.razor` (with `OnTaskDemoted` in `Inbox.razor`), and `KanbanCard.razor` (`⋯` menu), with pure C# eligibility/service helpers.
- [ ] Unit, API, CLI, and bUnit tests added verifying every transition, dependent-task blocking, badge synchronization, modal warnings, post-demotion **Refine in Ideation** unlock, and `CssArchitectureGuardrailTests`.
- [ ] `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes across affected test suites.
