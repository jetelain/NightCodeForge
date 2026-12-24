# ⏰ Step 12.63A: Scheduled TaskKind, Cron Trigger Engine, Markdown Sync & Generic Check-and-Update Workflow

> **Feature Implementation Step — Recurring Scheduled Automation & Zero-Change Short-Circuiting**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.63B: Deterministic Dependency Scanner, Maturity/Vulnerability Policy Engine & Ecosystem Adapters](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md) | [Step 12.63C: Conditional Pipeline Routing, Deterministic Upgrade Workflow & Mandatory Silent-Breaking-Change Review](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md) | [Step 12.63D: Scheduled Tasks UI, Dependency Upgrade Policy Settings & Upgrade Review Diagnostics](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md)  
> *Related Steps:* [Step 12.54A: Workflow Engine Generalization, Path-Scope Safeguards & Docs/Skills Preset](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | [Step 12.54B: Minimal TaskKind, 1-Level Epic Hierarchy, Markdown Sync & Child Auto-Gating](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | [Step 12.9: Custom Repository Scripts for Deterministic Steps](STEP_12_9_CUSTOM_SCRIPTS_FOR_DETERMINISTIC_STEPS.md) *(deferred `v0.4+` — protocol aligned, not a prerequisite)* | [Step 12.20B: `mdfetch` Documentation Whitelist & SSRF Governance](STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md) | [Step 12.21A: Envoy Egress Proxy Sidecar & Transparent `iptables` Container Redirection](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md) | [docs/TASK_MARKDOWN_SPECIFICATION.md](../TASK_MARKDOWN_SPECIFICATION.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Many repository maintenance operations are **recurring**, not one-off feature requests: upgrading dependencies on a weekly cadence, running a custom repository health script nightly, or running **External Contract, Schema & Data-Snapshot Monitors** (checking external pricing pages, upstream OpenAPI/GraphQL/JSON Schema specs, LLM model catalogs, bundled reference datasets such as IANA/ISO/currency tables, or expiring test certificates and date fixtures). Modeling these as manual tasks creates three gaps:

1. **No First-Class Recurring Entity:** [`ForgeTask`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs) (and Step 12.54B's `TaskKind.Task` / `TaskKind.Epic`) represent bounded work that closes once. Repeating work needs a persistent schedule definition that stays active across runs and tracks each execution as an auditable child task without duplicating [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs), `ForgeTaskHistory`, or GitHub mirroring.
2. **Noisy Empty Runs & Wasted GPU:** On most scheduled ticks (no eligible dependency upgrades, unchanged external website pricing, clean health script), spawning a full code-delivery PR or burning build/review GPU cycles is wasteful. A schedule engine must distinguish **no-op evaluations** from actionable updates.
3. **Uncontrolled Recurring Failures & Overlap:** Without overlap protection, air-gapped awareness, pause checks, and a consecutive-failure circuit breaker, a broken cron task can pile up duplicate runs or repeatedly consume resources overnight.

This step extends `TaskKind` with **`Scheduled`**, introduces a Hangfire-backed recurring scheduler with pluggable **`IScheduledTaskTrigger`** handlers, adds graceful zero-change completion (`report_no_changes`) for the canonical **`scheduled-check-and-update`** workflow, and integrates scheduling cleanly with `docs/tasks/*.md` sync and backlog tools.

---

## 2. Target Architecture

```mermaid
flowchart TB
    Def["Scheduled Task Template\n(Kind = Scheduled | Status = Open & IsEnabled\ndocs/tasks/*.md + SQLite)"] --> Sync["Hangfire Recurring Job Manager\n(ncf-scheduled-task-{taskId})"]
    Sync --> Guard{"Execution Guardrails\n(Not Showcase/Standby/Paused/Disabled/\nAir-Gapped/Overlap/Circuit Breaker)"}
    Guard -->|Blocked| SkipLog["Record ScheduledTaskRunLog\n(Skipped* outcome, 0 tasks, 0 GPU)"]
    Guard -->|Allowed| Trigger["Pluggable IScheduledTaskTrigger"]

    Trigger --> Dep["DependencyUpgradeTrigger\n(Step 12.63B — Deterministic Scan)"]
    Trigger --> Script["DeterministicScriptTrigger\n(Self-Contained v0.3 Probe Script)"]
    Trigger --> Agentic["AgenticCheckAndUpdateTrigger\n(Pricing, OpenAPI/Schemas, Reference Data)"]

    Dep -->|No eligible updates| NoChange["Record RunLog: NoChanges\n(Reset Circuit Breaker, 0 tasks)"]
    Script -->|has_changes = false| NoChange
    Trigger -->|Findings deduplicated / unfixable| Findings["Record RunLog: FindingsRecorded\n(Reset Circuit Breaker, 0 new tasks)"]
    Dep -->|Eligible packages| Spawn["Spawn DB-Tracked Child ForgeTask\n(Kind = Task, ParentTaskId = Scheduled.Id,\nOrigin = Scheduled, Inherits WorkflowId & MergeMode)"]
    Script -->|has_changes = true| Spawn
    Agentic -->|Create check run| Spawn
    Trigger -->|Trigger error| FailCB["Record RunLog: Failed\nIncrement ConsecutiveFailureCount"]

    Spawn --> Pipe["Child Workflow Pipeline\n(dependency-upgrade or\nscheduled-check-and-update)"]
    Pipe -->|report_no_changes on clean tree| ShortCircuit["Short-circuit & Close as NoChanges\n(Update Parent RunLog + Reset Circuit Breaker)"]
    Pipe -->|Code/Snapshot updated| Deliver["Build -> Test -> Review -> Ready/Closed\n(On Closed: Reset Circuit Breaker)"]
    Pipe -->|Fatal child failure| FailCB
    FailCB -->|Threshold reached| AutoPause["Set IsEnabled = false\nRemove Hangfire Job (CircuitBreakerPaused)"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 `TaskKind.Scheduled`, `TaskOrigin.Scheduled`, 1-Level Hierarchy & Persistence
1. **Enum Extensions:**
   - Extend `TaskKind` (introduced in [Step 12.54B](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md)) with `Scheduled = 2` (alongside `Task = 0` and `Epic = 1`).
   - Extend [`TaskOrigin`](../../src/NightCodeForge.Core/Domain/TaskOrigin.cs) with `Scheduled = 5` so all spawned child runs carry clear origin attribution in queries, telemetry, and UI badges.
2. **Lifecycle & `Status` vs `IsEnabled` Semantics:**
   - `TaskKind.Scheduled` tasks use `ForgeTask.Status` strictly for **approval/lifecycle**, separate from the runtime `IsEnabled` toggle:
     - **`Draft` / `Suggested`:** awaiting maintainer approval. MUST NOT be registered in Hangfire or fired by cron even when `IsEnabled = true` (preventing newly synced markdown files or agent proposals from auto-firing before promotion).
     - **`Open`:** approved schedule. Registered in Hangfire **if and only if** `Status == TaskOverallStatus.Open && IsEnabled == true`. Promoting a `Scheduled` task to `Open` registers/updates its Hangfire recurring job and MUST NOT enqueue the `Scheduled` parent itself into `TaskOrchestrator` / `WorkflowPipelineEngine`.
     - **`Cancelled` / `Rejected`:** retired schedule. Hangfire recurring job is removed and the template markdown file is archived to `docs/tasks/archive/` per [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs) archival rules.
   - `TaskKind.Scheduled` tasks MUST NOT transition to `Reviewed`, `Implemented`, `Ready`, or `Closed`.
   - `ForgeTask.IsRunnable()` MUST return `false` when `Kind == TaskKind.Scheduled`, and both `DependencyResolutionEngine` and `RuntimeOrphanTaskReconciliationService` MUST exclude `TaskKind.Scheduled` so `Open` schedules are never swept into `TaskOrchestrator`.
3. **Updated 1-Level Hierarchy & Template Invariants (Fail Fast):**
   - A `TaskKind.Task` MAY set `ParentTaskId` to either a `TaskKind.Epic` **or** a `TaskKind.Scheduled` task within the **same `WorkspaceId`**. Referencing a missing task, cross-workspace task, or `TaskKind.Task` MUST fail fast with a dedicated domain exception.
   - A `TaskKind.Scheduled` task MUST NOT have a `ParentTaskId` (no nested schedules or schedules under Epics).
   - A `TaskKind.Scheduled` task MUST NOT declare `depends_on` edges (fail fast), MUST NOT auto-gate on child closure like `Epic`, and MUST NOT execute a workflow pipeline itself.
   - **Single Source of Truth for Child Delivery Settings:** Reuse `ForgeTask.WorkflowId` (`workflow:` from [Step 12.54A](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md)) and `ForgeTask.MergeMode` (`merge_mode:`) on the `TaskKind.Scheduled` parent as the **template inherited by spawned child runs** (no duplicate `SpawnedMergeMode` or workflow override inside `TriggerConfigJson`). `WorkflowId` MUST reference a `BranchAndMerge` workflow (defaulting when omitted to `dependency-upgrade` for `DependencyUpgrade`, `scheduled-check-and-update` for `AgenticCheckAndUpdate`, and the workspace default workflow for `DeterministicScript`). Resolving default `dependency-upgrade` MUST fail fast with `WorkflowNotFoundException` until [Step 12.63C](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md) seeds it (no synthetic workflow creation per [AGENTS.md](../../AGENTS.md)).
   - Demoting a `TaskKind.Scheduled` task to `Task` or `Epic` while any child tasks reference it (`ChildTasks.Any()`) MUST fail fast.
4. **Schedule Configuration & Runtime State Persistence:**
   - Persist schedule configuration bound 1:1 to each `TaskKind.Scheduled` [`ForgeTask`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs) (dedicated configuration entity/table keyed by `TaskId` via EF Core migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs), keeping `ForgeTask` uncluttered):
     - `CronExpression`: standard 5-field cron expression validated fail-fast (invalid syntax rejected immediately).
     - `TimeZoneId`: **IANA timezone identifier** (portable across Windows, Linux, and macOS on .NET 10), defaulting to `"UTC"` (invalid timezone rejected fail-fast).
     - `IsEnabled`: boolean runtime toggle (default `true`; active only while `Status == TaskOverallStatus.Open`).
     - `TriggerKind`: enum `ScheduledTriggerKind` (`DependencyUpgrade`, `AgenticCheckAndUpdate`, `DeterministicScript`; extensible by later steps such as `SbomRefresh` in [Step 12.64C](STEP_12_64C_TRANSITIVE_VULNERABILITIES_LICENSE_POLICY_AND_SBOM.md) and `TestSuiteWatchdog` in [Step 12.65](STEP_12_65_NIGHTLY_E2E_SUITE_AND_FLAKY_TEST_WATCHDOG.md)).
     - `TriggerConfigJson`: serialized trigger-specific JSON payload (e.g., script path/args, per-schedule dependency policy overrides, `RequiresExternalNetwork` flag for check/script triggers). MUST NOT duplicate `WorkflowId` or `MergeMode`.
     - `SpawnedTaskStatus`: target status for newly spawned child tasks, defaulting to `TaskOverallStatus.Open` (autonomous) with `TaskOverallStatus.Suggested` as an explicit opt-in.
     - `OverlapPolicy`: enum supporting `SkipIfActiveRun` *(default for `DependencyUpgrade`, `AgenticCheckAndUpdate`, and `DeterministicScript`)*, `CancelAndReplace`, and `SkipIfTriggerRunning` (used by monitoring triggers whose spawned child tasks are independent deduplicated backlog items, such as `TestSuiteWatchdog` in [Step 12.65](STEP_12_65_NIGHTLY_E2E_SUITE_AND_FLAKY_TEST_WATCHDOG.md)).
     - `MaxConsecutiveFailures`: positive integer circuit-breaker threshold defaulting to `3`.
     - Runtime tracking fields: `LastEvaluatedAtUtc`, `LastSpawnedAtUtc`, `NextRunAtUtc`, `LastOutcome` (`NeverRun`, `NoChanges`, `FindingsRecorded`, `Spawned`, `SkippedPaused`, `SkippedDisabled`, `SkippedAirGapped`, `SkippedOverlap`, `Failed`, `CircuitBreakerPaused`), and `ConsecutiveFailureCount`.
5. **Execution Audit Log (`ScheduledTaskRunLog`):**
   - Persist a lightweight `ScheduledTaskRunLog` table recording every persisted evaluation (`Id`, `ScheduledTaskId`, `WorkspaceId`, `StartedAtUtc`, `CompletedAtUtc`, `TriggerSource` [`Cron`, `Manual`], `Outcome`, `Summary`, `SpawnedTaskIdsJson`, `ChildResolutionSummary`, `DiagnosticsJson`, `ErrorMessage`) so `NoChanges`, `FindingsRecorded`, skipped ticks, and child completion outcomes remain auditable without polluting `ForgeTask` tables with empty tasks.

### 3.2 Hangfire Recurring Scheduler, Safety Guardrails & Pluggable `IScheduledTaskTrigger`
1. **Hangfire Registration & Lifecycle Sync:**
   - Register and synchronize one Hangfire recurring job per active `TaskKind.Scheduled` task (`Status == TaskOverallStatus.Open && IsEnabled`) using deterministic ID `ncf-scheduled-task-{taskId}` via `IRecurringJobManager`.
   - Perform startup reconciliation inside [`Program.cs`](../../src/NightCodeForge.Web/Program.cs) alongside existing recurring job registrations—strictly skipped in Frozen Showcase mode and Standby ownership mode.
   - Reactively add, update, or remove the recurring job whenever a `TaskKind.Scheduled` definition is created, promoted, edited, enabled/disabled, retired (`Cancelled`/`Rejected`), deleted, or synced from disk.
   - Expose two explicit service operations:
     - **`TriggerNowAsync`:** allowed for any `Open` schedule (including disabled schedules, enabling maintainers to test before re-enabling), records a `Manual` row in `ScheduledTaskRunLog`, and enforces pause/air-gapped/overlap guardrails. Fails fast on `Draft`, `Suggested`, `Cancelled`, or `Rejected` schedules.
     - **`DryRunAsync`:** strictly side-effect-free in-memory evaluation returning candidate outcome and diagnostics with **zero database writes**, **zero `ScheduledTaskRunLog` rows**, and **zero spawned tasks**.
2. **Pre-Trigger Safety Guardrails:**
   - **Disabled Race Check:** If a queued `Cron` tick executes after the schedule was disabled or moved out of `Open`, log `SkippedDisabled` and exit immediately.
   - **Global Pause Check:** When global operations are paused, log `SkippedPaused` and exit immediately without running triggers or spawning tasks.
   - **Air-Gapped Governance:** When Air-Gapped mode ([Step 12.20A](../archive/phase-12/STEP_12_20A_AIR_GAPPED_MODE_AND_WEB_SEARCH_DEACTIVATION.md)) is active and the trigger requires external network access (`DependencyUpgrade` always `true`; `AgenticCheckAndUpdate` defaults `true`, configurable; `DeterministicScript` defaults `false`, opt-in via `TriggerConfigJson`), log `SkippedAirGapped` and do NOT attempt outbound calls or bypass air-gap restrictions.
   - **Overlap Protection & Trigger Concurrency:** Two concurrent evaluations of the same schedule MUST never execute simultaneously (if a trigger evaluation is already running for the schedule, log `SkippedOverlap` and return). Beyond trigger-level concurrency, check non-terminal child tasks (`ParentTaskId == scheduledTask.Id` in `Suggested`, `Open`, `Reviewed`, `Implemented`, or `Ready` — tasks with `IsWaitingForHuman == true` are already covered by these statuses, and including `Suggested` prevents duplicate unapproved spawns on consecutive ticks; terminal statuses `Closed`, `Rejected`, `Cancelled`, `Failed` do NOT block new runs):
     - `SkipIfTriggerRunning`: enforce trigger-level concurrency only; existing non-terminal child tasks do NOT block subsequent scheduled evaluations (used by monitoring triggers such as `TestSuiteWatchdog` in [Step 12.65](STEP_12_65_NIGHTLY_E2E_SUITE_AND_FLAKY_TEST_WATCHDOG.md) whose children are deduplicated backlog items).
     - `SkipIfActiveRun` *(default for delivery triggers)*: log `SkippedOverlap` and return without spawning when any non-terminal child exists.
     - `CancelAndReplace`: cancel active non-terminal child run(s) cleanly before proceeding with the new evaluation.
   - **Consecutive Failure Circuit Breaker (Trigger + Child Completion):**
     - Trigger failures increment `ConsecutiveFailureCount` immediately and record `LastOutcome = Failed`.
     - Trigger `NoChanges` outcomes reset `ConsecutiveFailureCount = 0` immediately and record `LastOutcome = NoChanges`.
     - Trigger `FindingsRecorded` outcomes reset `ConsecutiveFailureCount = 0` immediately and record `LastOutcome = FindingsRecorded` (actionable findings recorded without spawning new tasks).
     - Each `IScheduledTaskTrigger` declares whether spawned child pipeline outcomes (`Closed` / `Failed`) feed back into the parent schedule's `ConsecutiveFailureCount` (default `true` for delivery triggers; `false` for monitoring/watchdog triggers such as `TestSuiteWatchdog` so a hard-to-fix bug task cannot auto-pause nightly monitoring).
     - Trigger `SpawnTasks` outcomes record `LastOutcome = Spawned` and leave `ConsecutiveFailureCount` **unchanged** until the spawned child reaches a terminal outcome (when child feedback is enabled, preventing a permanently failing child run from resetting the counter on every spawn):
       - Child closes normally (`Closed`) -> reset `ConsecutiveFailureCount = 0` and record completion on the originating `ScheduledTaskRunLog`.
       - Child closes via `report_no_changes` -> reset `ConsecutiveFailureCount = 0`, update `LastOutcome = NoChanges`, and update the originating `ScheduledTaskRunLog` resolution to `NoChanges`.
       - Child fails fatally (`Failed`) -> increment `ConsecutiveFailureCount`, update `LastOutcome = Failed` and the originating `ScheduledTaskRunLog`, and check the circuit-breaker threshold.
     - Whenever `ConsecutiveFailureCount >= MaxConsecutiveFailures`, automatically set `IsEnabled = false`, remove the Hangfire recurring job, set `LastOutcome = CircuitBreakerPaused`, mirror `enabled: false` back to the schedule's `docs/tasks/*.md` file so subsequent disk syncs cannot silently re-enable it, and record an audit/notification entry alerting the maintainer. Manual UI `IsEnabled` toggles MUST likewise mirror `enabled` back to the schedule markdown file.
3. **Pluggable `IScheduledTaskTrigger` Contract:**
   - Each `ScheduledTriggerKind` resolves to a registered `IScheduledTaskTrigger` implementation (fail fast if a trigger handler is missing—no silent fallback).
   - A trigger evaluation receives the schedule definition, workspace context, and execution mode (`Live` vs `DryRun`) and returns one of four structured outcomes:
     - `NoChanges`: human-readable summary and optional diagnostic breakdown; zero child tasks created.
     - `FindingsRecorded`: evaluation succeeded and persisted actionable findings (e.g., deduplicated test failures or sub-threshold flakes in [Step 12.65](STEP_12_65_NIGHTLY_E2E_SUITE_AND_FLAKY_TEST_WATCHDOG.md), or unfixable transitive advisories in [Step 12.64C](STEP_12_64C_TRANSITIVE_VULNERABILITIES_LICENSE_POLICY_AND_SBOM.md)) without spawning new tasks; resets the circuit breaker without reporting a misleading green `NoChanges`.
     - `SpawnTasks`: one or more task specifications (title, description, optional `PipelineDataBag` seed entries, priority override); in `Live` mode, each is persisted in SQLite as a `TaskKind.Task` with `ParentTaskId = scheduled.Id`, `Origin = TaskOrigin.Scheduled`, inheriting the parent schedule's `WorkflowId` and `MergeMode`, with status `SpawnedTaskStatus` (enqueued into Hangfire if `Open`). Spawned runs are **DB-tracked only** (not mirrored into host `docs/tasks/*.md` or `docs/tasks/archive/` — see §3.4).
     - `Failed`: error details recorded in `ScheduledTaskRunLog` and fed into the circuit breaker.
4. **Built-In Triggers Delivered in This Step:**
   - **`AgenticCheckAndUpdateTrigger`:** Spawns a dated child `ForgeTask` inheriting the schedule's objective/specification, `WorkflowId` (default `scheduled-check-and-update`), and `MergeMode`. Covers **External Contract, Schema & Data-Snapshot Monitors**—such as external pricing pages, upstream OpenAPI/GraphQL/JSON Schema specs, LLM model catalogs, bundled reference datasets (IANA/ISO/currency tables), regulatory notices, upstream changelogs, and expiring test certificates or hardcoded date fixtures—updating checked-in snapshots only when drift exists.
   - **`DeterministicScriptTrigger`:** Delivered as a **self-contained `v0.3` probe trigger** (aligned with [Step 12.9](STEP_12_9_CUSTOM_SCRIPTS_FOR_DETERMINISTIC_STEPS.md) stdout conventions, without making deferred `v0.4+` Step 12.9 a prerequisite):
     - Runs the configured `.sh`, `.py`, or `.ps1` script under `.nightcodeforge/scripts/` inside a clean detached checkout of `base_branch` using the workspace's `Standard` sandbox tier (probe worktree changes are discarded afterward; never commits or pushes).
     - Uses a single unambiguous stdout directive protocol: `::set-databag name=<key>::<value>`.
     - Outcome rules (fail fast, zero silent ambiguity):
       - Exit `0` with `::set-databag name=has_changes::false` -> `NoChanges` (0 spawned tasks, 0 GPU).
       - Exit `0` with `::set-databag name=has_changes::true` -> `SpawnTasks` seeded with all emitted data-bag entries.
       - Exit `0` without an explicit valid `has_changes` directive, missing interpreter binary, or non-zero exit code -> `Failed`.
   - **`DependencyUpgradeTrigger`:** Defined in [Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md) and plugged into this exact `IScheduledTaskTrigger` contract.

### 3.3 Graceful Zero-Change Completion (`report_no_changes`) & Canonical `scheduled-check-and-update` Workflow
1. **Opt-In `AllowNoOpCompletion` Stage Capability:**
   - Add an opt-in boolean capability (`AllowNoOpCompletion`, default `false`) on [`AgenticStageConfig`](../../src/NightCodeForge.Core/Workflow/Configuration/AgenticStageConfig.cs) so standard code-delivery workflows preserve strict non-empty diff enforcement ([Step 12.54A](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md)).
2. **Canonical `report_no_changes(reason)` Tool:**
   - Add `report_no_changes` in [`WorkflowInteractionToolModule`](../../src/NightCodeForge.Agents/Tools/WorkflowInteractionToolModule.cs), exposed **only** when the executing stage has `AllowNoOpCompletion = true`.
   - **Explicit Invocation Required:** Completing a stage with an empty diff *without* invoking `report_no_changes` still fails the non-empty diff gate (ensuring accidental empty runs never masquerade as `NoChanges`).
   - **Clean-Tree Guard:** If the agent invokes `report_no_changes` while uncommitted changes, untracked files, or committed branch diffs relative to `base_branch` exist, **reject the tool call** with a clear remediation message requiring the agent either to revert its edits or to finish normally so the diff is verified and reviewed.
   - **Pipeline Short-Circuit (Shared Outcome):** Expose a canonical pipeline-level `NoChanges` short-circuit outcome on `StageExecutionResult` / [`WorkflowPipelineEngine`](../../src/NightCodeForge.Core/Workflow/WorkflowPipelineEngine.cs), consumed both by the agentic `report_no_changes` tool (this step) and by deterministic stages such as `DeterministicDependencyUpgradeStage` ([Step 12.63C](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md)) when manually triggered with zero qualifying updates. When invoked with a clean worktree, record the reason and a `NoChanges` resolution marker in [`PipelineDataBag`](../../src/NightCodeForge.Core/Workflow/PipelineDataBag.cs) and `ForgeTaskHistory`, short-circuit all remaining pipeline stages (skipping build, test, review, merge, and PR creation), clean up the feature worktree/branch, close the child task cleanly, update the originating `ScheduledTaskRunLog` resolution and parent schedule `LastOutcome = NoChanges`, and reset `ConsecutiveFailureCount = 0`.
3. **Canonical `scheduled-check-and-update` Workflow Preset:**
   - Seed and reconcile `Code = "scheduled-check-and-update"` (`ExecutionMode = BranchAndMerge`, `IsDefault = false`, `WorkspaceId = null`) in [`StandardWorkflowDefinitions`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs) and [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs) with contiguous [`StageQueueTier`](../../src/NightCodeForge.Core/Domain/StageQueueTier.cs) cohorts:
     1. **`check-and-update`** (`Agentic`, `QueueTier.Implementation`, `AgentMode.Full`, `AllowNoOpCompletion = true`): directive instructs the agent to inspect the configured external contract, schema, or data source (e.g., fetching a pricing page, OpenAPI/JSON Schema spec, LLM model catalog, or reference dataset via `mdfetch` strictly governed by [Step 12.20B](STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md) URL whitelists and [Step 12.21A](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) Envoy egress rules, or checking expiring test certificates/fixtures locally), compare against the repository's current snapshot/data file, either update the snapshot (plus any affected generated files/tests) or invoke `report_no_changes(reason)` when nothing changed.
     2. **`deterministic-post-impl`** (`DeterministicComposite`, `QueueTier.Implementation`, `LoopBackStageId = check-and-update`): executes `build,test-with-coverage,format,sast`.
     3. **`code-review-fix`** (`Agentic`, `QueueTier.CodeReview`, `AgentMode.Review`, `LoopBackStageId = check-and-update`): directive checks the updated snapshot diff against the cited source evidence for parsing mistakes, stale timestamps, schema regressions, or unintended edits outside the snapshot scope.
     4. **`deterministic-post-review`** (`DeterministicComposite`, `QueueTier.CodeReview`, `LoopBackStageId = check-and-update`): executes `build,test-with-coverage,sast,security-guardrail`.
   - **Agent Profile Compatibility:** `check-and-update` MUST resolve seamlessly against existing global/workspace `implementation` [`AgentProfile`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs) configurations (matching [Step 12.54A](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md)) without requiring duplicate profile setup.

### 3.4 Bidirectional Markdown Sync (`docs/tasks/*.md`) & Backlog Tools
1. **Frontmatter Extensions ([`TaskFrontmatter`](../../src/NightCodeForge.Core/Services/TaskFrontmatter.cs)):**
   - Extend YAML frontmatter for `TaskKind.Scheduled` templates (reusing canonical `workflow:` and `merge_mode:`):
     - `kind: "scheduled"` (omitted on export when `"task"`).
     - `schedule`: 5-field cron expression string.
     - `timezone`: IANA timezone identifier (omitted when `"UTC"`).
     - `enabled`: boolean (`true` by default; takes effect only once `Status == Open`).
     - `trigger`: `ScheduledTriggerKind` identifier (`"dependency-upgrade"`, `"agentic-check-and-update"`, `"deterministic-script"`; extensible by later steps such as `"sbom-refresh"` and `"test-suite-watchdog"`).
     - `spawn_status`: `"open"` (default) or `"suggested"`.
     - `overlap_policy`: `"skip_if_active_run"` (default for delivery triggers), `"cancel_and_replace"`, or `"skip_if_trigger_running"`.
     - `max_consecutive_failures`: positive integer (default `3`, omitted on export when default).
     - `trigger_config`: optional YAML mapping serialized into `TriggerConfigJson` (must not duplicate `workflow` or `merge_mode`).
2. **Validation & Archival Rules ([`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs)):**
   - Update `TaskMarkdownSyncService.FormatOrigin` / `ParseOrigin` to roundtrip `TaskOrigin.Scheduled` as `"scheduled"`.
   - Fail fast with [`TaskMarkdownSyncException`](../../src/NightCodeForge.Core/Exceptions/TaskMarkdownSyncException.cs) on: missing `schedule:` when `kind: scheduled`, `schedule:`/`trigger:` declared on non-scheduled tasks, invalid cron syntax, invalid IANA timezone, unknown `trigger` kind, `depends_on:` or `parent:` set on a `scheduled` task, non-positive `max_consecutive_failures`, or duplicate `workflow`/`merge_mode` inside `trigger_config`.
   - **Mutable Schedule Definitions on Disk:** Editing schedule frontmatter fields (`schedule`, `timezone`, `enabled`, `trigger`, `spawn_status`, `overlap_policy`, `max_consecutive_failures`, `trigger_config`, `workflow`, `merge_mode`) on `Open` `TaskKind.Scheduled` markdown files MUST remain permitted even after prior evaluations and reactively re-sync Hangfire. Conversely, DB-side `IsEnabled` changes (manual UI toggle or `CircuitBreakerPaused` auto-pause) MUST mirror `enabled` back to the schedule's markdown file on disk.
   - Active `TaskKind.Scheduled` template markdown files stay in `docs/tasks/` (never archived when child runs close) and archive to `docs/tasks/archive/` only when the schedule itself transitions to `Cancelled` or `Rejected`.
   - **No Working-Tree / Archive Pollution from Spawned Runs:** Child tasks with `Origin == TaskOrigin.Scheduled` are tracked in SQLite (with their task spec injected into the isolated feature worktree/prompt) and are **NOT** mirrored into host `docs/tasks/*.md` or `docs/tasks/archive/`.
   - Update [`docs/TASK_MARKDOWN_SPECIFICATION.md`](../TASK_MARKDOWN_SPECIFICATION.md) with schema definitions and an example External Contract/Schema/Data-Snapshot scheduled monitor file (e.g., pricing/model catalog or OpenAPI snapshot check).
3. **Backlog Management Tools ([`BacklogManagementToolModule`](../../src/NightCodeForge.Agents/Tools/BacklogManagementToolModule.cs)):**
   - Expose schedule metadata in `get_task` output and allow Ideation/management sessions to author or update `kind: "scheduled"` tasks via `propose_tasks` and `edit_task` with the exact same fail-fast validation rules. Newly proposed scheduled tasks enter in `Draft` (Ideation) or `Suggested` (triage/non-ideation) status and do **not** register in Hangfire until promoted to `Open`.

---

## 4. Deliverables & Testing Checklist

- [ ] **Domain & Persistence (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Add `TaskKind.Scheduled`, `TaskOrigin.Scheduled`, `ScheduledTriggerKind`, schedule config entity (reusing `ForgeTask.WorkflowId` and `ForgeTask.MergeMode`), `ScheduledTaskRunLog` table (supporting `FindingsRecorded`), and EF Core migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
  - [ ] Enforce fail-fast lifecycle & hierarchy invariants (`Status` vs `IsEnabled`, `ForgeTask.IsRunnable() == false` and exclusion from `DependencyResolutionEngine` / `RuntimeOrphanTaskReconciliationService`, `Task` may parent under `Epic` or `Scheduled` in same workspace, `Scheduled` forbids `ParentTaskId`/`depends_on`, demotion with children rejected, `WorkflowId` must be `BranchAndMerge` and fails fast with `WorkflowNotFoundException` if missing).
- [ ] **Recurring Scheduler & Triggers (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Implement Hangfire recurring job synchronization (`ncf-scheduled-task-{taskId}`) only for `Status == Open && IsEnabled`, with Showcase/Standby skips in [`Program.cs`](../../src/NightCodeForge.Web/Program.cs), `TriggerNowAsync` (allowed on disabled `Open` schedules), and strictly side-effect-free `DryRunAsync`.
  - [ ] Enforce disabled-race check, global pause, Air-Gapped mode skip, trigger-level concurrency + overlap policies (`SkipIfTriggerRunning`, `SkipIfActiveRun`, `CancelAndReplace`), `FindingsRecorded` outcome, trigger + opt-outable child-completion consecutive-failure circuit breaker, and `enabled` mirroring back to `docs/tasks/*.md`.
  - [ ] Implement `IScheduledTaskTrigger`, `AgenticCheckAndUpdateTrigger`, and self-contained `DeterministicScriptTrigger` (`::set-databag name=has_changes::true|false`).
- [ ] **Zero-Change Completion & `scheduled-check-and-update` Preset (`NightCodeForge.Core`, `NightCodeForge.Agents`, `NightCodeForge.Infrastructure`):**
  - [ ] Add `AllowNoOpCompletion` stage capability, shared pipeline-level `NoChanges` short-circuit on `StageExecutionResult` / [`WorkflowPipelineEngine`](../../src/NightCodeForge.Core/Workflow/WorkflowPipelineEngine.cs), and clean-tree-guarded `report_no_changes` tool in [`WorkflowInteractionToolModule`](../../src/NightCodeForge.Agents/Tools/WorkflowInteractionToolModule.cs) with parent RunLog/circuit-breaker updates.
  - [ ] Seed and reconcile `scheduled-check-and-update` in [`StandardWorkflowDefinitions`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs) and [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs) (with `check-and-update` resolving existing `implementation` `AgentProfile`s).
- [ ] **Markdown Sync & Agent Tools (`NightCodeForge.Core`, `NightCodeForge.Agents`, `docs/`):**
  - [ ] Extend [`TaskFrontmatter`](../../src/NightCodeForge.Core/Services/TaskFrontmatter.cs), [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs) (adding `FormatOrigin`/`ParseOrigin` for `"scheduled"`, allowing schedule frontmatter edits on `Open` schedules, mirroring DB-side `IsEnabled` changes to disk, skipping host disk mirroring for `Origin == Scheduled` child runs), [`BacklogManagementToolModule`](../../src/NightCodeForge.Agents/Tools/BacklogManagementToolModule.cs) (`Draft` in Ideation / `Suggested` in triage), and [`docs/TASK_MARKDOWN_SPECIFICATION.md`](../TASK_MARKDOWN_SPECIFICATION.md).
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for hierarchy/`depends_on` invariants, `Status` vs `IsEnabled` gating, IANA timezone/cron validation, overlap checks (including `Suggested` & `IsWaitingForHuman`), Air-Gapped skipping, circuit-breaker trigger + child-failure semantics, `DryRunAsync` zero-side-effects, and `report_no_changes` clean-tree & explicit-call enforcement.
  - [ ] Integration tests for Hangfire job sync, `AgenticCheckAndUpdateTrigger` / `DeterministicScriptTrigger` (`has_changes=false`, `has_changes=true`, missing directive failure), `scheduled-check-and-update` short-circuiting, child completion RunLog updates, and Markdown frontmatter roundtrip/no-host-pollution.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
