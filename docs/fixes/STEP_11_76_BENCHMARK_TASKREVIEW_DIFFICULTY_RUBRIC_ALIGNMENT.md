# 🧪 Step 11.76: Benchmark TaskReview Dataset & Verifier Alignment with PR-Calibrated Difficulty Rubric

> **Parent Plan:** [docs/fixes/README.md](README.md)  
> **Target Branch:** `feat/bench` (benchmark-only — MUST NOT modify `NightCodeForge.Core`, `NightCodeForge.Agents`, or `NightCodeForge.Infrastructure`)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** Proposed  
> **Target Projects:** `NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`  
> **Dependencies:** [Step 11.75](STEP_11_75_DIFFICULTY_RUBRIC_RECALIBRATION_FOR_PR_TASKS.md) (must be implemented on `main` and merged into `feat/bench` first), [Step 11.72](STEP_11_72_BENCHMARK_VERIFIER_SCORING_DATASETS_AND_TASKREVIEW_PWD.md), [Step 11.74](STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md), `BenchmarkStagePolicyResolver`, `BenchmarkVerifier`, `CuratedDatasetsValidationTests`  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

> [!WARNING]
> **Branch Workflow Split (`main` First, Then `feat/bench`):**
> Per repository branch rules, `feat/bench` MUST NOT modify `NightCodeForge.Core`, `NightCodeForge.Agents`, or `NightCodeForge.Infrastructure`.
> - [Step 11.75](STEP_11_75_DIFFICULTY_RUBRIC_RECALIBRATION_FOR_PR_TASKS.md) lands on `main` first and is merged into `feat/bench`.
> - This step (**Step 11.76**) is implemented exclusively in `NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, and `benchmarks/datasets/` on `feat/bench` once Step 11.75 is merged.

---

## 1. Context & Motivation

`BenchmarkStagePolicyResolver` derives the benchmark `TaskReview` `StageDirective` directly from `StandardWorkflowDefinitions` (`BenchmarkProblemCategory.TaskReview => directive`). Once [Step 11.75](STEP_11_75_DIFFICULTY_RUBRIC_RECALIBRATION_FOR_PR_TASKS.md) lands on `main` and removes `"multi-file"` as an automatic trigger for `'difficult'`, the benchmark suite on `feat/bench` must be audited and expanded so it tests both directions of the PR-calibrated rubric:

1. **Zero `difficult`-Tier Coverage on `feat/bench`:**
   - After [Step 11.72](STEP_11_72_BENCHMARK_VERIFIER_SCORING_DATASETS_AND_TASKREVIEW_PWD.md) reclassified `ncf-tr-rust-001` from `"difficult"` to `"standard"`, `benchmarks/datasets/v1-task-review.jsonl` contains `7` `"standard"`, **`0` `"difficult"`**, and `2` `"expert"` `Ready` instances (`ncf-tr-csharp-004` Autofac open-generic decorator DI middleware and `ncf-tr-ts-002` Vue reactivity `endBatch`/`batchDepth`).
   - Without at least one `"difficult"` `Ready` instance, benchmark sweeps cannot verify that models still escalate genuine stateful/algorithmic complexity to `"difficult"` after relaxing `"multi-file"`.
2. **No Anti-False-Escalation Multi-File `standard` Probe:**
   - All `7` existing `"standard"` `Ready` entries in `v1-task-review.jsonl` (`Serilog`, `RestSharp`, `Polly`, `Moq`, `Docusaurus`, `requests`, `ripgrep`) are localized single-file/single-method fixes.
   - None of them tests whether an agent correctly keeps `difficulty: standard` on a straightforward PR spanning multiple files or multiple test suites — the exact failure mode observed in production (`OllamaRouter` `#187`).
3. **Symmetric Downgrade & Unchanged-Tier Verification:**
   - `BenchmarkVerifier` and its unit test suite should verify unchanged `standard`, escalated `difficult`/`expert`, and downgrades of overstated initial frontmatter `difficulty:` values without introducing any benchmark-only divergence from the production `TaskReview` directive.

---

## 2. Required Behaviors & Constraints

### 2.1 Single-Source Prompt Parity (`BenchmarkStagePolicyResolver`)

- `BenchmarkStagePolicyResolver` MUST continue sourcing the `TaskReview` `StageDirective` directly from `StandardWorkflowDefinitions` with no benchmark-only rubric override, ensuring benchmark scores reflect the exact production prompt shipped to users.
- Update `BenchmarkStagePolicyResolverTests` as needed so it asserts the key invariants of the PR-calibrated `TaskReview` directive without coupling to brittle full-sentence prose.

### 2.2 `v1-task-review.jsonl` Difficulty Audit & Curation

- Audit every `Ready` instance in `benchmarks/datasets/v1-task-review.jsonl` against the PR-calibrated rubric from [Step 11.75](STEP_11_75_DIFFICULTY_RUBRIC_RECALIBRATION_FOR_PR_TASKS.md):
  - Confirm `ncf-tr-csharp-001`, `ncf-tr-csharp-002`, `ncf-tr-csharp-003`, `ncf-tr-csharp-008`, `ncf-tr-ts-001`, `ncf-tr-py-001`, and `ncf-tr-rust-001` remain `expected_difficulty: "standard"`.
  - Confirm `ncf-tr-csharp-004` and `ncf-tr-ts-002` remain `expected_difficulty: "expert"`.
- Add/curate coverage in `benchmarks/datasets/v1-task-review.jsonl` (and mirror identically in `benchmarks/datasets/v1-smoke.manifest.json` and `benchmarks/datasets/v1-full.manifest.json`, preserving strict superset parity):
  - **Multi-file straightforward `"standard"` sentinel:** At least one `Ready` instance touching multiple production files and/or multiple test files with straightforward control flow or routine DTO/config/test plumbing (`expected_difficulty: "standard"`), ensuring false escalation driven solely by file count or test-suite blast radius fails the difficulty gate.
  - **Genuine `"difficult"` tier coverage:** At least one `Ready` instance featuring non-trivial stateful logic (e.g., retry/recovery/caching state machine), subtle algorithmic/encoding/boundary invariants, or complex cross-subsystem invariants short of concurrency/compiler/DI internals (`expected_difficulty: "difficult"`), ensuring all three tiers (`standard`, `difficult`, `expert`) are exercised in `v1-task-review.jsonl`.

### 2.3 `BenchmarkVerifier` Grading Invariants

- Preserve strict difficulty gate behavior in `BenchmarkVerifier.EvaluateTaskDifficulty`:
  - Exact tier match passes (`Passed = true`, `Score = 1.0`).
  - Adjacent high-complexity escalation (`difficult` ↔ `expert`) passes with partial credit (`0.75`).
  - Both false escalations (`expected = standard`, `actual = difficult|expert`) and missed escalations (`expected = difficult|expert`, `actual = standard`) fail (`Passed = false`, `Score = 0.0`).
- Verify `BenchmarkVerifier.VerifyTaskReviewAsync` cleanly handles instances whose input `task_specification` frontmatter starts at `difficult` or `expert` and is downgraded (or preserved) during `TaskReview`, adding dedicated unit tests in `BenchmarkVerifierAndJudgeTests`.

### 2.4 Dataset Validation, Re-Materialization & Test Coverage

- Update `CuratedDatasetsValidationTests` to assert that `v1-task-review.jsonl` includes `Ready` instances across all three difficulty tiers (`standard`, `difficult`, and `expert`) and maintains manifest parity across `v1-smoke.manifest.json` and `v1-full.manifest.json`.
- Run `ncf-bench dataset validate` (and re-materialize local `~/.nightcodeforge/benchmarks/datasets/` when manifests change) to verify all new/curated instances against their pinned `base_commit` and container images.
- Verify all `NightCodeForge.Benchmark.Cli.Tests` and the full `dotnet test` suite pass.

---

## 3. Definition of Done (DoD) Checklist

- [ ] Confirm `BenchmarkStagePolicyResolver` retains 1:1 `TaskReview` directive parity with `StandardWorkflowDefinitions` (no benchmark-only rubric fork) and update `BenchmarkStagePolicyResolverTests` invariants if needed.
- [ ] Audit `benchmarks/datasets/v1-task-review.jsonl` against the Step 11.75 rubric, add at least one multi-file `standard` anti-false-escalation `Ready` instance and at least one `difficult` `Ready` instance, and mirror updates in `v1-smoke.manifest.json` and `v1-full.manifest.json` preserving superset parity.
- [ ] Add `BenchmarkVerifierAndJudgeTests` coverage for symmetric downgrade / preservation when input `task_specification` starts at `difficult` or `expert`, keeping false-escalation and missed-escalation checks failing (`0.0`).
- [ ] Update `CuratedDatasetsValidationTests` to require `standard`, `difficult`, and `expert` `Ready` coverage in `v1-task-review.jsonl` and pass `ncf-bench dataset validate` (plus local dataset re-materialization as needed).
- [ ] Verify non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, then run full `dotnet test` upon completion.
