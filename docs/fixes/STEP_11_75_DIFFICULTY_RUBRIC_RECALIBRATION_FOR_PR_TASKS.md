# 🎯 Step 11.75: Recalibrate Task Difficulty Rubric for PR-Sized Tasks & Break Escalation Feedback Loop

> **Parent Plan:** [docs/fixes/README.md](README.md)  
> **Target Branch:** `main` (runtime & prompts only — zero `NightCodeForge.Benchmark.Cli` or `benchmarks/datasets/` changes)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** Completed  
> **Target Projects:** `NightCodeForge.Core`, `NightCodeForge.Agents`, `NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Infrastructure.Tests`  
> **Follow-Up Step:** [Step 11.76](STEP_11_76_BENCHMARK_TASKREVIEW_DIFFICULTY_RUBRIC_ALIGNMENT.md) (`feat/bench` benchmark alignment)  
> **Dependencies:** [Step 12.5B](../archive/phase-12/STEP_12_5B_TASK_DIFFICULTY_AND_ROLE_ESCALATION_MATRIX.md), [Step 12.50](../archive/phase-12/STEP_12_50_AGENT_PROFILE_SETTINGS_UI_REDESIGN.md), `StandardWorkflowDefinitions`, `IdeationSystemPromptBuilder`, `BacklogManagementToolModule`, `AgentMemoryGuidelines`, `AppDbContext.EnsureDefaultWorkflowsAsync`  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

> [!NOTE]
> **Branch Scope (`main` Only):**
> This step covers all non-benchmark runtime, prompt, and test changes on `main`. Benchmark dataset curation, verifier coverage, and `NightCodeForge.Benchmark.Cli` alignment are tracked separately in [Step 11.76](STEP_11_76_BENCHMARK_TASKREVIEW_DIFFICULTY_RUBRIC_ALIGNMENT.md) on `feat/bench` once this step is merged.

---

## 1. Context & Motivation

Forensic review of the live NightCodeForge instance database (`2026-12-09`) revealed that agents now escalate virtually every `Standard` task during `TaskReview` (and over-rate wide-surface tasks in `Ideation`), even for straightforward fixes:

- **Before the benchmark rubric commits ([Step 11.61](../archive/phase-11/STEP_11_61_BENCHMARK_SOLUTION_DISCOVERY_NODE_PROVISIONING_AND_REVIEW_GRADING.md) / [Step 11.65](../archive/phase-11/STEP_11_65_BENCHMARK_DATASET_PARITY_SCORING_FAIRNESS_AND_TELEMETRY_ACCURACY.md), Nov 16–26):** `agent:task-review` escalated `8` of `39` `Standard` tasks (`20.5%`) and kept `31` (`79.5%`) as `Standard`.
- **After the benchmark rubric commits (Nov 28–Dec 9):** `agent:task-review` escalated **`9` of `9` `Standard` tasks (`100%`)** to `Difficult`. Even on single-production-file control-flow fixes (e.g., `OllamaRouter` `#187`), the agent explicitly noted in its reasoning that the fix belonged to a single service method, yet escalated because *"1 production file + 2 doc-comment files + 3 test files"* matched the rubric's `"multi-file"` trigger.

### Root Causes

1. **SWE-Bench Micro-Fix Rubric Applied to PR-Sized Tasks (`StandardWorkflowDefinitions`):**
   - The `TaskReview` `StageDirective` currently restricts `'standard'` to *"localized single-method/single-file changes ... with isolated unit tests"* and defines `'difficult'` as *"**multi-file** or stateful changes, complex encoding/parsing/boundary mechanics across subsystems, or cross-component API-boundary coordination"*.
   - Conversely, `IdeationSystemPromptBuilder` explicitly forbids single-method/single-file micro-tasks and mandates full PR-sized tasks. Because almost every real PR touches multiple files (DTOs, options, service, tests), `"multi-file"` fires on ~100% of real tasks.
2. **One-Way Escalation Framing:**
   - The `TaskReview` directive only instructs the agent to *"update `difficulty:` in the YAML frontmatter when escalation to `difficult` or `expert` is warranted"*, without establishing `'standard'` as the expected default for well-specified multi-file PRs or allowing downgrades when an upstream rating is overstated.
3. **Workspace Memory Escalation Precedent Loop (`AgentMemoryGuidelines`):**
   - Previous `task-review` sessions wrote `"escalated standard -> difficult"` decisions into `/workspace/memory/*.md`, and subsequent sessions cited those past escalations as precedent to justify escalating new tasks.
4. **Missing Difficulty Guidance in Ideation & Backlog Tools (`IdeationSystemPromptBuilder`, `BacklogManagementToolModule`):**
   - `IdeationSystemPromptBuilder` provides no difficulty tier definitions, and `BacklogManagementToolModule` (`propose_tasks` / `edit_task`) only lists the three tier names (`standard, difficult, or expert`). As a result, Ideation over-rated wide-surface wiring tasks (e.g., `#184`) as `Expert` solely due to large file size or broad touch surface.

---

## 2. Required Behaviors & Constraints

### 2.1 PR-Calibrated `TaskReview` Difficulty Rubric (`StandardWorkflowDefinitions`)

- Update the canonical `TaskReview` `StageDirective` in `src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs` (which automatically propagates to existing SQLite databases on startup via `AppDbContext.EnsureDefaultWorkflowsAsync`) so the rubric reflects PR-sized NightCodeForge work:
  - **`standard` (expected default):** Well-specified PRs with straightforward control flow, localized bug fixes, routine feature plumbing (DTO, options, configuration, or UI wiring), and unit/integration test additions or assertion migrations — **explicitly including multi-file changes**.
  - **`difficult`:** Genuine technical complexity such as non-trivial stateful logic (retry/recovery/caching state machines, latches, bounded polling), subtle algorithmic/encoding/parsing/boundary invariants, or complex cross-subsystem behavioral invariants with high regression risk.
  - **`expert`:** Deep concurrency/re-entrancy/scheduling/reactivity internals, compiler/DI/pipeline resolution mechanics, or deep cross-cutting architectural invariants.
- Explicitly state in the directive that **file count alone, routine DTO/config/UI plumbing, documentation updates, or updating assertions across multiple test suites do NOT warrant escalation**.
- Make complexity evaluation **symmetric**: keep `'standard'` by default, escalate only when technical complexity genuinely warrants it, and permit downgrading an overstated frontmatter `difficulty:` (e.g., `'expert'` → `'difficult'` or `'difficult'` → `'standard'`) after codebase inspection.
- Preserve all existing `TaskReview` directive invariants:
  - Mandatory disk edit of the task specification document (`docs/tasks/` or `[ForgeTask Specification Document]`).
  - Preservation of the top YAML frontmatter block without modifying `id` or `status`.
  - Single batched `'ask'` call for genuine ambiguities (never conversational plain-text questions).
  - Zero production code edits during `TaskReview`.
- Preserve exact token compatibility expected by existing `BenchmarkStagePolicyResolverTests` on `main` (`docs/tasks/`, `'standard'`, `'difficult'`, `'expert'`, `'ask'`) and `WorkflowDefinitionReconciliationTests` invariants (`"Never output questions as conversational plain text"` in `StageDirective` and unchanged `PromptTemplate`).

### 2.2 Ideation & Backlog Tool Difficulty Calibration (`IdeationSystemPromptBuilder`, `BacklogManagementToolModule`)

- Add concise difficulty tier guidance to `IdeationSystemPromptBuilder` aligned with `StandardWorkflowDefinitions`:
  - Default to `standard` for normal PR-sized tasks, including multi-file features, DTO/UI/config plumbing, and test updates.
  - Use `difficult` only for genuinely stateful, algorithmic/boundary-heavy, or high-regression-risk changes.
  - Reserve `expert` strictly for deep concurrency, scheduling, compiler/DI, or runtime-internals work — never merely because a target file is large or a PR touches broad wiring/UI surface.
- Refine the `difficulty` parameter descriptions on `propose_tasks` (covering both single proposals and per-item/top-level batch proposals) and `edit_task` in `BacklogManagementToolModule` so both Ideation and Triage agents see that `standard` is the default and have concise criteria distinguishing `difficult` and `expert` without prompt bloat, while preserving existing schema invariants (e.g., `merge_mode` omitted on `propose_tasks` and retained on `edit_task`).

### 2.3 Workspace Memory Hygiene Against Escalation Precedents (`AgentMemoryGuidelines`)

- Update `AgentMemoryGuidelines.Pipeline` so agents record durable codebase facts, architectural conventions, and debugging discoveries — and explicitly **MUST NOT** record per-task difficulty ratings or escalations as precedents for future tasks.
- Each task's `difficulty` MUST be evaluated independently from the current codebase and the rubric rather than inherited from historical task-difficulty notes in `/workspace/memory/`.

### 2.4 Automated Verification & Guardrails

- Update `StandardWorkflowDefinitionsTests` to replace the three obsolete SWE-Bench rubric assertions (`"localized single-method/single-file changes"`, `"bounds/overflow clamps"`, and `"complex encoding/parsing/boundary mechanics"`) with assertions verifying the PR-calibrated rubric invariants:
  - Multi-file `standard` default and explicit non-escalation on file count / routine plumbing / test-suite migrations.
  - Technical criteria for `difficult` and `expert`.
  - Symmetric reassessment (keeping `standard` by default, escalating when warranted, or downgrading overstated tiers).
  - Preservation of YAML frontmatter and `'ask'` tool invariants.
- Add automated mid-pipeline downgrade verification in `NightCodeForge.Core.Tests` (`Step125BTaskDifficultyTests`) confirming that `TaskReview` disk read-back (`TaskMarkdownSyncService` / `TaskOrchestrator`) persists a downgraded `difficulty:` (e.g., `difficult` → `standard` or `expert` → `difficult`) into `ForgeTask` and `ForgeTaskHistory`.
- Add or update unit tests in `NightCodeForge.Agents.Tests` verifying:
  - `IdeationSystemPromptBuilder` includes the aligned `standard` / `difficult` / `expert` guidance.
  - `BacklogManagementToolModule` exposes calibrated `difficulty` parameter descriptions on `propose_tasks` and `edit_task`.
  - `AgentMemoryGuidelines.Pipeline` prohibits logging per-task difficulty escalations as precedents.
- Add or update coverage in `NightCodeForge.Infrastructure.Tests` (`WorkflowDefinitionReconciliationTests`) verifying `AppDbContext.EnsureDefaultWorkflowsAsync` updates an existing `StageDefinition.ConfigurationJson` row containing the legacy SWE-Bench `task-review` `StageDirective` to the canonical PR-calibrated directive.

---

## 3. Definition of Done (DoD) Checklist

- [x] Update `StandardWorkflowDefinitions` `TaskReview` `StageDirective` with the PR-calibrated `standard` / `difficult` / `expert` rubric, explicit non-escalation clause for multi-file plumbing and test migrations, and symmetric downgrade/preservation wording (preserving YAML frontmatter, `'ask'`, and `BenchmarkStagePolicyResolverTests` token invariants).
- [x] Add aligned difficulty tier guidance to `IdeationSystemPromptBuilder` and calibrate `difficulty` parameter descriptions on `propose_tasks` and `edit_task` in `BacklogManagementToolModule`.
- [x] Update `AgentMemoryGuidelines.Pipeline` to forbid recording per-task difficulty escalations as precedents in workspace memory.
- [x] Update `StandardWorkflowDefinitionsTests`, add mid-pipeline downgrade coverage in `Step125BTaskDifficultyTests`, add/update `NightCodeForge.Agents.Tests` coverage for Ideation prompts, backlog tools, and memory guidelines, and verify `AppDbContext.EnsureDefaultWorkflowsAsync` updates legacy `task-review` stage directives in `WorkflowDefinitionReconciliationTests`.
- [x] Verify non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, then run full `dotnet test` upon completion.
