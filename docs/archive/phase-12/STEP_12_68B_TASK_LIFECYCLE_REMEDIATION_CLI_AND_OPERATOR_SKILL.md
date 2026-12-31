# 🛠️ Step 12.68B: Task Lifecycle Mutations, Remediation API/CLI & Embedded `ncf-operator` Skill

> **Feature Implementation Step (Part 2 of 5 — Shared Remediation Core, Task Lifecycle Control & External Agent Operator Skill)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite Steps:* [Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md)  
> *Companion Steps:* [Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI](STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md) | [Step 12.68D: Headless & Interactive CLI Triage and Ideation Sessions](STEP_12_68D_CLI_IDEATION_AND_TRIAGE_INTERACTIVE_STREAMING.md) | [Step 12.68E: Overwatch Control Plane, Live Runtime Ops & Shared Night Watch Core Contract](STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md)  
> *Related Steps:* [Step 12.34A: Autonomous Nightwatch — Harness Issue Ledger & Tiered Triage](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) | [Step 12.34B: Agent-Invocable Nightwatch SOS Tool & In-Flight Remediation](STEP_12_34B_AGENT_NIGHTWATCH_SOS_TOOL_AND_ENVIRONMENT_REMEDIATION.md) | [Step 12.43: Secure Web UI Access, OTP Pairing & Scoped Session Authentication](../archive/phase-12/STEP_12_43_SECURE_WEB_UI_ACCESS_AUTHENTICATION.md) | [Step 12.52A: Handoff Core, Machine Bindings & Bundle Engine](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md) | [Step 12.54A: Workflow Engine Generalization & Docs/Skills Preset](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | [Step 12.54C: Automated Epic Goal Verification & Linked Ideation](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md) | [Step 12.71: Return Task to Suggested (Suspend & Rework Lifecycle)](STEP_12_71_RETURN_TASK_TO_SUGGESTED_SUSPEND_WORKFLOW.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`skills/`](../../skills), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

With [Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) providing read-only forensics, this step adds the **"hands" of Night Watch** and full task-lifecycle control over `/api/v1/*` and `ncf`. Crucially, it extracts and promotes the orchestration/remediation logic currently trapped in Web-layer services (such as `DevQueueService.RetryCurrentStageAsync`) into shared Core services—so Blazor UI, the `/api/v1/*` control plane, and future `v0.3` autonomous Night Watch ([Step 12.34A](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md)) all execute the exact same audited code paths.

It also ships an optional managed **`ncf-operator` skill** embedded in `NightCodeForge.Core` and installable via `ncf skills install`, teaching external AI agents how to operate NightCodeForge safely through `ncf` instead of touching SQLite, Hangfire, or WSL internals directly.

---

## 2. Core Service Refactoring & Safety Invariants (Shared with Step `12.34A`)

### 2.1 Audit Actor Attribution (`AuditActors.Cli`)
1. Add `public const string Cli = "Cli";` to [`AuditActors`](../../src/NightCodeForge.Core/Domain/AuditActors.cs).
2. Support an optional `X-Ncf-Actor` request header on mutating `/api/v1/*` calls validated against a **strict allowlist**: only `cli:user`, `cli:agent`, or omitted (defaulting to `AuditActors.Cli`). Any other value must be rejected with `400 Bad Request` (`INVALID_ACTOR_HEADER`). Note that `X-Ncf-Actor` is strictly advisory operator tagging for audit clarity, never an authorization boundary.
3. Plumb `changedBy` explicitly through the Core lifecycle mutation methods (`ITaskLifecycleMutationCoordinator`, `CompleteTaskAndCascadeAsync`, `CloseExternallyMergedTaskAsync`, and promoted `TaskDiskSyncCoordinator`) that currently hardcode `AuditActors.User` / `AuditActors.TaskOrchestrator`, so `ForgeTaskHistory` and `ExecutionLogs` accurately attribute CLI/agent mutations.

### 2.2 Promote `RestartCurrentStageAsync` to Core Orchestration
1. Align directly with [Step 12.34A §3.2](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md): promote stage-level restart orchestration into [`ITaskLifecycleMutationCoordinator`](../../src/NightCodeForge.Core/Workflow/ITaskLifecycleMutationCoordinator.cs) / `ITaskOrchestrator`, supporting:
   - `changedBy` attribution and audit reason.
   - Optional `recoveryHint` persisted in `PipelineDataBag` and injected once as a recovery notice into the next stage execution context, then cleared upon consumption.
   - Optional `.git/*.lock` purging across host repository, ext4 mirror, and task worktree before re-enqueue.
   - Optional sandbox container teardown/recreation so the next stage run starts from a clean container.
   - Optional release of sticky LLM router session affinity (`ILlmGatewayService.ReleaseSessionAffinityAsync`).
   - Explicit flag controlling whether Nightwatch retry counters are preserved or reset (manual user/CLI retry resets counters unless explicitly preserved).
2. **Constructor Parameter Ceiling (`AGENTS.md`):** `TaskLifecycleMutationCoordinator` is currently at **9 of 10** constructor parameters (enforced by `ConstructorParameterCeilingTests`). Inject the single cohesive Core remediation service from §2.3 (or extract collaborator responsibilities) so neither `TaskLifecycleMutationCoordinator` nor `TaskOrchestrator` exceeds 10 constructor parameters.
3. Refactor `DevQueueService.RetryCurrentStageAsync` in `NightCodeForge.Web` to delegate directly to the promoted Core orchestration service, eliminating duplicate locking, conversation superseding, and Hangfire enqueue logic in the Web layer.

### 2.3 Shared Environment Remediation Service
1. Introduce a focused Core remediation service (reused by `RestartCurrentStageAsync`, `/api/v1/remediation/*`, and future `12.34A`/`12.34B` Nightwatch tools) wrapping:
   - Stale Git lock purging via [`IWorkspaceGitRecoveryService`](../../src/NightCodeForge.Core/Interfaces/IWorkspaceGitRecoveryService.cs) across host clone, ext4 mirror, and task worktree (never deleting locks held by an active running `git` process).
   - Container teardown and recreation via [`IEnvironmentDiagnosticShellService`](../../src/NightCodeForge.Core/Interfaces/IEnvironmentDiagnosticShellService.cs) (`RecreateEnvironmentContainerAsync`).
   - Sticky router session affinity release via `ILlmGatewayService`.

### 2.4 Standby, Scope, Confirmation & Hard-Error Guardrails
1. **Standby Write Guard:** Every mutating (`POST`/`PATCH`/`PUT`/`DELETE`) endpoint under `/api/v1/*` must fail fast with `409 Conflict` (`INSTANCE_STANDBY`) when the instance is in Handoff `Standby` ownership mode.
2. **Declarative ASP.NET Core Authorization Policies (`.RequireAuthorization(...)`):** Attach native named policies from [Step 12.68A §2.2](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) declaratively to every endpoint (no manual scope checks inside handlers):
   - **`ControlPlanePolicies.Tasks`** (`api` **OR** `api:tasks`): `sync-tasks`, `promote`, `promote-batch`, `reject`, `cancel`, `answer`, `request-changes`, `retry-stage`, and `restart` (`preserve_work`).
   - **`ControlPlanePolicies.Admin`** (`api` **OR** `api:admin`): `remediation/*` (`purge-git-locks`, `recreate-container`, `reset-router-affinity`), `operations/*` (`pause`/`resume`), `approve`, and `hard-reset` (`TaskRestartGitMode.HardResetToBaseBranch`).
   - Authenticated keys lacking the required policy scope automatically fail with `403 Forbidden` JSON via ASP.NET Core authorization middleware.
3. **Destructive-Action CLI Guard:** `ncf` must refuse to execute high-impact or irreversible operations (`task approve`, `task reject`, `task cancel`, `task restart --mode hard-reset`) unless `--confirm` is explicitly passed, exiting with code **`2`** (per [Step 12.68A §2.4.5](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md)).
4. **Hard Errors on Missing Entities & Invalid Transitions (`AGENTS.md`):**
   - Return `404` for unknown workspace/task/question IDs.
   - Return `409` or `400` with explicit error codes for illegal state transitions (e.g., rejecting promoting a task that is not `Suggested`, answering an already-answered question, or approving a task that is not `Ready`). Never silently skip invalid mutations or fabricate defaults.

---

## 3. Endpoints & CLI Commands

All CLI commands accept global connection flags from [Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) (`--install-dir`, `--url`, `--api-key-file`, `--api-key-stdin`, `--allow-insecure-http`, `--json`, `--help` / `-h`), plus optional `--as user|agent` (setting `X-Ncf-Actor`).

### 3.1 Task Sync & Lifecycle Mutations

> **Single Authoring Surface:** Task creation, editing, and bulk DAG authoring intentionally stay on `docs/tasks/*.md` + `TaskMarkdownSyncService` ([docs/TASK_MARKDOWN_SPECIFICATION.md](../TASK_MARKDOWN_SPECIFICATION.md)). `POST /api/v1/workspaces/{id}/sync-tasks` bridges the asynchronous `FileSystemWatcher` gap so agents and scripts get immediate allocated IDs and validation feedback after writing Markdown files.

- **`POST /api/v1/workspaces/{id}/sync-tasks`** → **`ncf task sync [--workspace <id|name>] [--json]`**
  - **Watcher Concurrency Guard:** Add a per-workspace `SemaphoreSlim` inside `TaskMarkdownSyncService` serializing `FileSystemWatcher` (`ProcessFileChangedAsync`) against `SyncAllTasksFromDiskAsync` and cancelling pending `_debounceTokens` for that workspace when synchronous sync begins—preventing duplicate `ForgeTask` creation or file-rename races when an agent writes `docs/tasks/*.md` and immediately calls `ncf task sync`.
  - **Shared Sync Pipeline & Result Shape:** Promote/extend `TaskDiskSyncCoordinator` (plumbing `changedBy`, retaining ext4 `clone/docs/tasks/` mirroring and `TaskBadgeCounter.SynchronizeBadgeCountsAsync`) and return a structured sync report from `ITaskMarkdownSyncService` distinguishing `created`, `updated`, and `unchanged` (with `markdownPath`) rather than the current flat list.
  - **Atomic Error Semantics:** Preserve fail-fast atomic YAML/DAG validation—on invalid frontmatter, missing title, duplicate ID, unresolved dependency, or cycle, abort without partial ingestion and return `400` / `422` using the uniform JSON error envelope with `file` and `error` details. On success, return `200 OK` with `{ "created": [...], "updated": [...], "unchangedCount": N }`.
- **`POST /api/v1/tasks/{id}/promote`** & **`POST /api/v1/tasks/promote-batch`** → **`ncf task promote [<id...>] [--all-suggested --workspace <w>] [--priority 1-5] [--merge-mode manual|auto|pr] [--difficulty ...] [--dry-run] [--json]`**
  - Delegates to `ITaskLifecycleMutationCoordinator.PromoteSuggestedTaskAsync` (respecting dependency gating and DAG scheduling).
  - Batch mode supports `dryRun=true`, returning the exact tasks that would be promoted (or skipped with reasons) without modifying state.
- **`POST /api/v1/tasks/{id}/reject`** → **`ncf task reject <id> [--reason "..."] --confirm [--json]`**
  - Rejects a task via `ITaskLifecycleMutationCoordinator.RejectTaskAsync` (transitioning to `TaskOverallStatus.Rejected`).
- **`POST /api/v1/tasks/{id}/cancel`** → **`ncf task cancel <id> [--reason "..."] --confirm [--json]`**
  - Cancels an active or queued task execution (transitioning to `TaskOverallStatus.Cancelled`, aborting active Hangfire/in-flight execution cleanly via the same path as `DevQueueService.CancelJobAsync` promoted into Core).
- **`POST /api/v1/tasks/{id}/answer`** → **`ncf task answer <id> (--question <qid> --answer "..." | -f|--file <json> | --stdin) [--json]`**
  - Submits answers to pending `WaitingForHuman` questions via `ITaskLifecycleMutationCoordinator.SubmitAnswersAsync` and resumes scheduling cleanly.
- **`POST /api/v1/tasks/{id}/approve`** → **`ncf task approve <id> [--commit-message "..."] --confirm [--json]`**
  - Approves a `Ready` task:
    - For local merge modes (`ManualReviewRequired`, `Automatic`), delegates to `ITaskOrchestrator.CompleteTaskAndCascadeAsync(taskId, commitMessage)` (not `TaskReviewService`). Returns `200 OK` with merge outcome and commit SHA, **`202 Accepted`** when `CompleteTaskStatus.ConflictResolutionDispatched` triggers autonomous conflict remediation, or `409 Conflict` on hard merge/gate errors.
    - For `TaskKind.Epic` (`WorkflowExecutionMode.VerifyOnBaseBranch` from Wave 5 [Step 12.54C](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md)), delegates to `ApproveAndCloseEpicAsync(taskId, commitMessage, ...)` instead of Git merge/PR logic.
    - For `MergeMode.ExternalPullRequest`, promote `CreateOrSyncPullRequestAsync` out of `NightCodeForge.Web.Services.TaskReviewService` into Core/Application services and route through `CreateOrSyncPullRequestAsync` / `CloseExternallyMergedTaskAsync` (with `changedBy` plumbed) returning PR number/URL and closure status.
- **`POST /api/v1/tasks/{id}/request-changes`** → **`ncf task request-changes <id> --notes "..." [--json]`**
  - Delegates to `ITaskLifecycleMutationCoordinator.RequestChangesAsync`, returning the task from `Ready` back into revision.

### 3.2 Stage & Pipeline Recovery (Night Watch Primitives)
- **`POST /api/v1/tasks/{id}/retry-stage`** → **`ncf task retry-stage <id> [--hint "..."] [--purge-locks] [--recreate-container] [--no-release-affinity] [--json]`**
  - Calls the promoted Core `RestartCurrentStageAsync` with optional recovery hint, lock purge, container teardown/recreation, and router session affinity release (enabled by default).
- **`POST /api/v1/tasks/{id}/restart`** (`.RequireAuthorization(ControlPlanePolicies.Tasks)`) & **`POST /api/v1/tasks/{id}/hard-reset`** (`.RequireAuthorization(ControlPlanePolicies.Admin)`) → **`ncf task restart <id> --mode preserve-work|hard-reset [--hint "..."] [--confirm] [--json]`**
  - Split into two separate routes so declarative ASP.NET Core policies enforce least-privilege cleanly without inspecting request bodies (`preserve-work` → `/restart`; `hard-reset` → `/hard-reset`). Calls `ITaskLifecycleMutationCoordinator.RestartTaskPipelineAsync` with actor attribution and optional recovery hint. CLI requires `--confirm` (exiting `2` if omitted) when `--mode hard-reset` is specified.

### 3.3 Environment Remediation & Global Operations
- **`POST /api/v1/remediation/purge-git-locks`** → **`ncf env purge-locks [--workspace <w>] [--task <id>] [--json]`**
  - Purges stale `.git/*.lock` files for the resolved workspace (and optionally task worktree), returning the exact list of removed lock paths.
- **`POST /api/v1/remediation/recreate-container`** → **`ncf env recreate-container [--workspace <w>] [--task <id>] [--readonly] [--json]`**
  - Tears down and recreates the target sandbox container and returns post-recreation health status.
- **`POST /api/v1/remediation/reset-router-affinity`** → **`ncf env reset-affinity --session-id <id> [--json]`** (or `--task <id> --stage <stageId>` convenience lookup)
  - Releases sticky LLM router session affinity for the specified stage/session.
- **`POST /api/v1/operations/pause`** & **`POST /api/v1/operations/resume`** → **`ncf ops pause [--json]`** & **`ncf ops resume [--json]`**
  - Delegates to `IOperationsControlService`, immediately updating queue admission state and broadcasting live status over SignalR.

---

## 4. Embedded `ncf-operator` Skill (`ncf skills install`)

Bundle a new managed skill **`ncf-operator`** alongside existing embedded skills in **`NightCodeForge.Core`** (`NightCodeForge.Core.csproj` embedded resources, sourced from `skills/` and surfaced via `ncf skills install` / `list` / `show`):

1. **Optional Skill (Excluded from `RequiredSkills` AND `ncf init`):** Do **not** add `ncf-operator` to `SkillsInstaller.RequiredSkills`, and update `SkillsInstaller` to distinguish repo-default `RequiredSkills` from `OptionalSkills` (currently `InstallSkillsToDirectory` extracts *all* embedded skills under `SkillsResourcePrefix`). Ensure `ncf init` installs only `RequiredSkills`, `ncf audit` ignores `OptionalSkills`, and `ncf skills install` supports opting into `ncf-operator` explicitly (e.g., `--skill ncf-operator` or `--include-optional`).
2. **Purpose:** Instructs external coding agents on diagnosing and operating a live NightCodeForge instance cleanly through `ncf`:
   - Start with `ncf server status` (if verifying whether the host process is running) and `ncf status --json` / `ncf task show <id> --json` / `logs` / `diff` / `conversations` instead of opening `nightcodeforge.db` directly.
   - Run `ncf doctor` before retrying environment-related failures.
   - Use `ncf env purge-locks`, `ncf env recreate-container`, `ncf env reset-affinity`, and `ncf task retry-stage --hint "..."` for recoverable operational/harness friction.
   - To file or edit tasks (including multi-task DAGs), write/update `docs/tasks/*.md` following `ncf-backlog` conventions, run `ncf task sync --json` to get allocated numeric IDs and validate frontmatter/dependencies immediately, and then use `ncf task promote` as needed.
3. **Mandatory Safety Rules inside the Skill:**
   - Never run `ncf task approve`, `ncf task reject`, `ncf task cancel`, or `ncf task restart --mode hard-reset` without explicit human user confirmation.
   - Always inspect `ncf task diff` and exact `qualityGateMetrics` before attributing a quality-gate failure to code vs. infrastructure/flakiness.
   - Prefer `ncf` commands with `--as agent` for clear audit attribution.

---

## 5. Definition of Done (DoD) Checklist

- [ ] `AuditActors.Cli` added; `X-Ncf-Actor` validated via strict allowlist (`cli:user`, `cli:agent`, or omitted) with `changedBy` plumbed into Core mutation methods and verified in `ForgeTaskHistory` / `ExecutionLogs`.
- [ ] `RestartCurrentStageAsync` promoted into Core orchestration with recovery-hint injection, lock purge, container recreation, and affinity release; `DevQueueService.RetryCurrentStageAsync` delegates directly to it with zero duplicated orchestration code; `TaskLifecycleMutationCoordinator` and `TaskOrchestrator` stay within the 10-parameter constructor ceiling.
- [ ] Shared Core environment remediation service implemented and wired for both `/api/v1/remediation/*` and future Step `12.34A` reuse.
- [ ] Standby write guard returns `409 Conflict` JSON on every mutating `/api/v1/*` endpoint; `.RequireAuthorization(ControlPlanePolicies.Tasks)` and `.RequireAuthorization(ControlPlanePolicies.Admin)` are applied declaratively (with `/restart` vs `/hard-reset` split into separate routes) and tested for `403 Forbidden` JSON when invoked with an insufficiently scoped key (e.g., `api:read`-only calling `POST /api/v1/workspaces/{id}/sync-tasks` or `POST /api/v1/tasks/{id}/promote`, or `api:tasks`-only calling `approve` / `hard-reset` / `remediation/*`).
- [ ] `POST /api/v1/workspaces/{id}/sync-tasks` uses a per-workspace `SemaphoreSlim` inside `TaskMarkdownSyncService` (cancelling pending debounce tokens), preserves clone mirroring and badge sync via promoted `TaskDiskSyncCoordinator` (with `changedBy`), and returns structured `created` / `updated` / `unchangedCount` results (or fail-fast `400`/`422` JSON on YAML/DAG errors); distinct `reject` (`Rejected`) vs `cancel` (`Cancelled`), `approve` via `CompleteTaskAndCascadeAsync` (including `202` conflict-resolution dispatch and promoted `CreateOrSyncPullRequestAsync` / `CloseExternallyMergedTaskAsync` with `changedBy`), and `MergeMode` (`manual|auto|pr`) implemented and tested.
- [ ] `ncf task sync|promote|reject|cancel|answer|approve|request-changes|retry-stage|restart`, `ncf env purge-locks|recreate-container|reset-affinity`, and `ncf ops pause|resume` implemented with standardized `-f`/`--file`, `--json`, `--dry-run`, and `--confirm` (exit `2` when missing) guards.
- [ ] Embedded `ncf-operator` skill added to `NightCodeForge.Core` under `OptionalSkills` (excluded from both `RequiredSkills` and `ncf init`), installable explicitly via `ncf skills install`, and visible in `ncf skills list` / `show`.
- [ ] `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes across affected test suites.
