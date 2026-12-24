# 🧪 Step 12.65: Nightly Slow / E2E Test Suite & Deterministic Flaky-Test Watchdog

> **Feature Implementation Step — Scheduled Slow/E2E Regression Detection & Flake Quarantine Ledger**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.64A: CI Workflows, Container Base Images & Toolchain Pin Maintenance](STEP_12_64A_CI_CONTAINER_AND_TOOLCHAIN_PIN_MAINTENANCE.md) | [Step 12.64B: Package Integrity, Cryptographic Signatures, Provenance Verification & Build-Hook Guardrails](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md) | [Step 12.64C: Transitive Vulnerability Scanning, License Compliance Policy & Deterministic SBOM Generation](STEP_12_64C_TRANSITIVE_VULNERABILITIES_LICENSE_POLICY_AND_SBOM.md)  
> *Prerequisite & Related Steps:* [Step 12.63A: Scheduled TaskKind, Cron Trigger Engine, Markdown Sync & Generic Check-and-Update Workflow](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md) | [Step 12.63D: Scheduled Tasks UI, Dependency Upgrade Policy Settings & Upgrade Review Diagnostics](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md) | [Step 12.53C: Cross-Platform VM Sandbox Settings UI & Deterministic Gates](STEP_12_53C_REMOTE_VM_SANDBOX_SETTINGS_UI_DETERMINISTIC_GATES_AND_DIAGNOSTICS.md) *(deferred `v0.4+` — optional future remote-VM target, not a prerequisite)* | [Step 12.34A: Nightwatch Domain Ledger](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) | [Step 12.35B: Idle-GPU Nightwatch Deep Transcript & Workspace Analysis](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Web.Tests`  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Fast PR pipelines intentionally skip slow test categories (e.g., `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, Playwright suites, or optional future cross-OS VM verification from deferred `v0.4+` [Step 12.53C](STEP_12_53C_REMOTE_VM_SANDBOX_SETTINGS_UI_DETERMINISTIC_GATES_AND_DIAGNOSTICS.md)). That creates three recurring operational gaps:

1. **Silent Regressions on `main`:** Integration, browser, or cross-OS regressions can sit unnoticed for days until a release cut.
2. **Undiagnosed Flaky Tests:** Intermittent failures waste developer and agent retry loops because teams cannot distinguish a genuine deterministic break from a timing/race flake.
3. **Alert Fatigue from Duplicate Bug Tasks:** Naively creating a new task on every nightly failure floods the backlog with duplicates for the same broken or flaky test.

This step adds **`ScheduledTriggerKind.TestSuiteWatchdog`** on top of [Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)'s scheduler—executing slow/E2E suites against clean `base_branch` checkouts, deterministically re-running only failed tests to classify **Regressions vs Flakes**, maintaining a rolling **Test Health Ledger**, and creating strictly **deduplicated** bug/stabilization tasks with attached diagnostics.

---

## 2. Target Architecture

```mermaid
flowchart TB
    Sched["TaskKind.Scheduled\n(ScheduledTriggerKind = TestSuiteWatchdog\nOverlap = SkipIfTriggerRunning)"] --> Checkout["Clean Detached base_branch Checkout\n(Zero GPU, No Feature Branch)"]
    Checkout --> Run["Execute Slow / E2E Test Command\n(e.g. Category=E2E|Acceptance, Playwright)"]
    Run -->|All Pass| Green["Record Green TestWatchdogRunRecord\nUpdate LastGreenCommitSha -> NoChanges (0 tasks)"]
    Run -->|Infrastructure Crash / 0 Parsed Results| InfraFail["Record Failed -> Counts Toward\nSchedule Circuit Breaker"]
    Run -->|Test Failures Parsed| Rerun["Deterministic Re-Run Matrix\n(Re-run ONLY failed tests up to N attempts\non identical commit SHA)"]

    Rerun --> Classify{"Pass Count\nAcross N Re-Runs"}
    Classify -->|"0 / N passes"| Reg["DeterministicRegression\n(Attach git log suspect commits)"]
    Classify -->|"1..N-1 / N passes"| Flake["Confirmed Flake\n(Check Rolling Window Threshold)"]

    Reg --> Ledger["Update TestHealthEntry Ledger\n(Deduplicate via ActiveLinkedTaskId)"]
    Flake --> Ledger
    Ledger -->|New or threshold reached| Spawn["Create Deduplicated ForgeTask\n(Origin = Scheduled + TRX/Screenshot Attachments)"]
    Ledger -->|Existing task or sub-threshold flake| Update["Append Occurrence Note ->\nReturn FindingsRecorded (0 new tasks)"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 `ScheduledTriggerKind.TestSuiteWatchdog` & Configuration (`IScheduledTaskTrigger`)
1. **Trigger Registration:**
   - Extend `ScheduledTriggerKind` ([Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)) with `TestSuiteWatchdog` (`"test-suite-watchdog"` in `docs/tasks/*.md` frontmatter) and implement its `IScheduledTaskTrigger` handler.
   - **Default `WorkflowId`:** When omitted on a `TestSuiteWatchdog` schedule, default to the workspace default workflow (e.g., `standard-3-agent`, matching `DeterministicScript`).
   - **Default `OverlapPolicy`:** Default to `SkipIfTriggerRunning` ([Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)) so trigger-level concurrency is enforced while existing non-terminal child bug/flake tasks do **not** block subsequent nightly watchdog evaluations (deduplication is handled via `ActiveLinkedTaskId`).
   - **Child Circuit-Breaker Opt-Out:** Declare that spawned child bug-task outcomes (`Closed` / `Failed`) do **not** feed into the parent schedule's `ConsecutiveFailureCount` (only trigger-level infrastructure/harness/parse failures do).
   - `RequiresExternalNetwork` defaults to `false` (opt-in via `TriggerConfigJson` when tests contact external endpoints).
2. **Trigger Configuration (`TriggerConfigJson`):**
   - `TestCommand`: explicit test command (e.g., `dotnet test --filter "Category=E2E|Category=Acceptance"`, `npx playwright test`, or an optional future cross-OS remote target per deferred `v0.4+` Step 12.53C). Falls back to workspace full test command if omitted; fails fast if neither is configured.
   - `TimeoutSeconds`: default `1800` (30 minutes), accommodating long E2E/Playwright runs per [AGENTS.md](../../AGENTS.md).
   - `FlakeRerunAttempts`: integer `0..5` (default `3`; `0` disables targeted re-runs and classifies every failure as `DeterministicRegression`).
   - `TargetedRerunCommandTemplate`: optional filter template for re-running only failed test IDs (with built-in support for `dotnet test --filter "FullyQualifiedName=..."`, Playwright `--grep`, and pytest `-k`; falls back to full suite re-run **only** if explicitly opted in).
   - `CreateTaskForRegressions`: boolean (default `true` — opens a deduplicated task immediately upon first confirmed deterministic regression).
   - `CreateTaskForFlakyTests`: boolean (default `true`) gated by `MinFlakeOccurrencesToAlert` (default `2` failures inside rolling `FlakeWindowRuns`, default `10`) so one-off transient blips are recorded in the ledger without spamming the backlog.
   - `CaptureArtifactGlobs`: optional globs (e.g., `**/TestResults/**/*.trx`, `**/playwright-report/**`, failure screenshots) ingested into [`TaskAttachment`](../../src/NightCodeForge.Core/Domain/TaskAttachment.cs) storage when spawning a task. Add `.trx` (`application/xml`) to `AttachmentConstants.PlainTextExtensions` / `ExtensionMediaTypes` in [`TaskAttachment.cs`](../../src/NightCodeForge.Core/Domain/TaskAttachment.cs); skip unsupported binary extensions matched by globs (e.g., `.zip`, `.webm`) with a diagnostic note rather than failing attachment ingestion.

### 3.2 Deterministic Flake Classification Engine & Suspect-Commit Attribution
1. **Structured Test Result Parsing:**
   - Extend [`TestDiagnosticsParser`](../../src/NightCodeForge.Core/Workflow/TestDiagnosticsParser.cs) with structured per-test parsing (TRX and JUnit XML formats) capturing: fully qualified test name, outcome, duration, failure message, and stack trace.
2. **Targeted Re-Run Quarantine Matrix:**
   - When the initial run records one or more failed tests, execute up to `FlakeRerunAttempts` isolated re-runs of **only** those failed test IDs against the exact same commit SHA:
     - **`DeterministicRegression`:** failed initial run AND failed every re-run attempt (`0 / N` passes). Collect `git log --oneline <LastGreenCommitSha>..HEAD` suspect commits and changed file stats to embed in the bug task context.
     - **`ConfirmedFlake`:** failed initial run AND passed at least once during re-runs (`1..N-1 / N` passes). Record pass/fail ratio and preserve the failing attempt's stack trace and captured artifacts.
3. **Zero-GPU Green Runs:**
   - When all tests pass on the initial run, persist a green `TestWatchdogRunRecord`, update `LastGreenCommitSha`, return `NoChanges` to Step 12.63A's scheduler (resetting the circuit breaker), and spawn zero tasks.
4. **Circuit-Breaker Semantics Override:**
   - Valid failing **repository tests** discovered by `TestSuiteWatchdog` are expected watchdog findings and **MUST NOT** trip the schedule's consecutive-failure circuit breaker (`ConsecutiveFailureCount` is reset/unaffected once results parse successfully). Likewise, child bug-task pipeline failures (`Closed`/`Failed`) do **not** feed back into the watchdog's `ConsecutiveFailureCount`.
   - Only **infrastructure/harness failures** (missing test runner binary, git checkout failure, command timeout, or crash with zero parseable test results) increment `ConsecutiveFailureCount` and may trip `CircuitBreakerPaused`.

### 3.3 Rolling Test Health Ledger & Deduplicated Task Creation
1. **Persistence (`AppDbContext` EF Core Migration):**
   - **`TestWatchdogRunRecord`:** `Id`, `ScheduledTaskId`, `WorkspaceId`, `CommitSha`, `StartedAtUtc`, `CompletedAtUtc`, `DurationMs`, `TotalTests`, `PassedTests`, `FailedTests`, `FlakyTests`, `DeterministicRegressions`, `InfraErrorMessage`.
   - **`TestHealthEntry`:** `Id`, `WorkspaceId`, `ScheduledTaskId`, `TestFullyQualifiedName`, `NormalizedFingerprint`, `RollingRunCount`, `RollingFailureCount`, `RollingFlakeCount`, `AverageDurationMs`, `LastStatus` (`Passing`, `Flaky`, `Regression`), `LastFailureCommitSha`, `LastFailureSnippet`, `LastObservedAtUtc`, `ActiveLinkedTaskId`.
2. **Strict Deduplication & `FindingsRecorded` Outcome:**
   - Before spawning a bug or flake-stabilization task for a failing/flaky test, check `ActiveLinkedTaskId` and any non-terminal task matching the normalized test fingerprint (`Suggested`, `Open`, `Reviewed`, `Implemented`, `Ready`).
   - If a matching non-terminal task already exists, **do NOT create a duplicate**: append a concise occurrence note (commit SHA, timestamp, rolling flake ratio, latest error snippet) to that task's history/metadata.
   - When test failures are observed and all are either deduplicated into an existing `ActiveLinkedTaskId` or recorded as sub-threshold flakes without spawning a new task, return [Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)'s **`FindingsRecorded`** outcome (resetting `ConsecutiveFailureCount = 0` without reporting a misleading green `NoChanges`).
   - When creating a new task: set `ParentTaskId = scheduledTask.Id`, `Origin = TaskOrigin.Scheduled`, status `SpawnedTaskStatus` (recommending `Suggested` for flakes and configurable `Suggested`/`Open` for deterministic regressions), attach captured TRX/log/screenshot artifacts via `TaskAttachment`, and link `ActiveLinkedTaskId`.
   - When a linked task transitions to `Closed` and the test passes cleanly in the next watchdog run, clear `ActiveLinkedTaskId` and reset `LastStatus = Passing`.

### 3.4 Test Health & Flake Watchdog Web UI ([Step 12.63D](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md) Integration)
1. **Dedicated Watchdog Panel:**
   - Inside the `⏰ Schedules` view and Task Detail page for `TestSuiteWatchdog` tasks, render a **Test Health & Flake Watchdog** panel displaying:
     - Nightly pass-rate history bar/sparkline, total/passed/flaky/regressed counts, and `LastGreenCommitSha`.
     - Active **Deterministic Regressions** list with suspect commit range links.
     - Top **Flaky Tests** table (test name, rolling flake ratio `X/Y`, average duration, last failure SHA, linked task badge, and 1-click **Create / Open Task** action).
   - Keep aggregation, flake-rate sorting, and sparkline projection in a dedicated C# UI service under `src/NightCodeForge.Web/Services/`, using colocated `*.razor.css` scoped styles with zero inline `<style>` or static `style="..."` attributes per [AGENTS.md](../../AGENTS.md).

---

## 4. Deliverables & Testing Checklist

- [ ] **Trigger & Ledger Persistence (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Add `ScheduledTriggerKind.TestSuiteWatchdog` (defaulting `WorkflowId` to workspace default, `OverlapPolicy` to `SkipIfTriggerRunning`, and opting out of child circuit-breaker feedback), `TestWatchdogRunRecord`, `TestHealthEntry`, and EF Core migration in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
  - [ ] Add `.trx` (`application/xml`) to `AttachmentConstants.PlainTextExtensions` / `ExtensionMediaTypes` in [`TaskAttachment.cs`](../../src/NightCodeForge.Core/Domain/TaskAttachment.cs) and skip unsupported binary glob matches with a diagnostic note.
  - [ ] Override circuit-breaker handling for `TestSuiteWatchdog` so parsed test failures and child bug-task outcomes do not trip `CircuitBreakerPaused` while infrastructure/parse failures do.
- [ ] **Parser, Flake Classifier & Deduplication (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Extend [`TestDiagnosticsParser`](../../src/NightCodeForge.Core/Workflow/TestDiagnosticsParser.cs) for structured TRX & JUnit XML per-test results.
  - [ ] Implement `TestSuiteWatchdogTrigger` with targeted failed-test re-runs, `DeterministicRegression` vs `ConfirmedFlake` classification, `git log` suspect-commit attribution, artifact ingestion into [`TaskAttachment`](../../src/NightCodeForge.Core/Domain/TaskAttachment.cs), strict `ActiveLinkedTaskId`/fingerprint deduplication, and `FindingsRecorded` outcome for deduplicated or sub-threshold runs.
- [ ] **Watchdog Web UI (`NightCodeForge.Web`):**
  - [ ] Add Test Health & Flake Watchdog panel inside `Schedules` / `TaskDetail` views adhering to `AGENTS.md` presentation separation and pure-CSS 3-layer scoped styles.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for TRX/JUnit parsing, classification matrix (`0/N` regression vs `1..N-1/N` flake vs `N/N` green), rolling flake threshold gating, deduplication (appends note and returns `FindingsRecorded` instead of spawning duplicate), `.trx` attachment registration / unsupported binary skip, and circuit-breaker infra-vs-test-failure (and child-outcome opt-out) separation.
  - [ ] Integration tests verifying green runs return `NoChanges`, deterministic regressions capture suspect commits + artifacts, and `ActiveLinkedTaskId` clears cleanly after task closure + green run.
  - [ ] bUnit tests for the Test Health panel and `CssArchitectureGuardrailTests`; run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
