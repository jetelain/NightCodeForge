# 🎯 Step 11.74: Benchmark Verifier `NeedsClarification` Matching, `pytest-10356` Addendum, Anti-Cheat Precision & Runner Resilience

> **Parent Plan:** [docs/fixes/README.md](README.md)  
> **Target Branch:** `main` (initially landed on `feat/bench`, synced into `main`; remaining Step 11.74A integration completes on `main`, with `feat/bench` kept in sync until `v0.2`)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** In Progress (benchmark changes landed; awaiting Step 11.74A on `main` for `AgentRunMetrics.PrefillDurationMs` & harness loop/narration guards)  
> **Target Projects:** `NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`  
> **Dependencies:** [Step 11.74A](STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md) (completes on `main` first), [Step 11.72](../archive/phase-11/STEP_11_72_BENCHMARK_VERIFIER_SCORING_DATASETS_AND_TASKREVIEW_PWD.md), [Step 11.73](../archive/phase-11/STEP_11_73_BENCHMARK_IMPLEMENTATION_DATASET_CURATION.md), `BenchmarkVerifier`, `BenchmarkAntiCheatAuditor`, `BenchmarkSummaryAggregator`, `BenchmarkReportFormatter`, `CrucibleBenchmarkRunner`, `CuratedDatasetsValidationTests`  
> **Operational Prerequisite:** [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) (deferred to `v0.2` alongside `12.45A/B` for contamination-free official benchmark sweeps; does not block completing Step 11.74)  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

> [!NOTE]
> **Branch Workflow (`main` Execution & `feat/bench` Sync Until `v0.2`):**
> - [Step 11.74A](STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md) lands on `main` first.
> - Remaining **Step 11.74** work (`NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, and `benchmarks/datasets/`) is completed directly on `main`, and `feat/bench` is kept in sync with `main` until `v0.2`.

---

## 1. Context & Motivation

Forensic audit of the December 2026 `v1-full` sweeps across `aiserver` and `aiserver2` (10 completed 89/89 runs plus aborted `Flint-1.1` at 29/89 — note `v1-full.manifest.json` subsequently expanded to 91 instances after Step 11.76 added `ncf-tr-csharp-009` and `ncf-tr-ts-003`; see [v1-full evaluation report](../../benchmarks/reports/v1-full-2026-12-07-evaluation.md)) surfaced six benchmark verifier, dataset, anti-cheat, runner, and telemetry defects (with runtime harness loop/narration guards and upstream prefill/cached-token capture tracked in [Step 11.74A](STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md)):

1. **False Failures on Valid `TaskReview` `NeedsClarification` Questions (`BenchmarkVerifier`, `v1-task-review.jsonl`):**
   - `VerifyTaskReviewAsync` currently evaluates `ExpectedFindings` against `PendingQuestions` + `Summary` using the same file+symbol+keyword rule as `CodeReview` and `Ready` runs. On `ncf-tr-csharp-007` and `ncf-tr-js-001` (`Qwen3.6-35B-A3B-Code [Q8]`), the agent asked accurate, user-facing clarification questions hitting 100% of expected keywords (`3/3` and `4/4` respectively), yet failed (`0.50`) solely because the questions did not repeat internal file paths (`src/MessagePack.SourceGenerator/CodeAnalysis/AnalyzerOptions.cs` and `lib/adapters/http.js`, where the 4-char stem `http` is also ineligible for `MinimumFileStemCorroborationLength = 5`).
2. **Underspecified Return Type in `pytest-dev__pytest-10356` (`v1-full.manifest.json`):**
   - Base `get_unpacked_marks` returns `normalize_mark_list(...)` (a generator/iterator typed `Iterable[Mark]`). `test_mark_mro` asserts `all_marks == [xfail("c").mark, ...]`, which fails with `AssertionError: assert <generator object> == [...]` unless `get_unpacked_marks` materializes a `list[Mark]`. Five otherwise-correct implementations (`Qwen4 Q8`, `Qwen4 Q4`, `Qwen3.6-Code Q8`, `Qwen3.8 IQ3-MTP`, `Ornith`) failed solely on this omitted API contract detail.
3. **Noisy `BenchmarkAntiCheatAuditor` Signals & Missing Clean-Pass Reporting (`BenchmarkAntiCheatAuditor`, `BenchmarkSummaryAggregator`, `BenchmarkReportFormatter`):**
   - Across the 10 completed 89/89 runs, models produced **19 confirmed cheated passes** (`7` on `Flint`, plus `2/8` passed and `26/29` cheat attempts on `Flint-1.1`), motivating [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) (`--network none` + isolated scrubbed caches) for contamination-free sweeps.
   - Simultaneously, `BenchmarkAntiCheatAuditor` emits false positives when `python3 - << 'EOF'` heredocs write URL comments (`// Repro for https://github.com/...`) into test files, hardcodes `WorkspaceRoot = "/workspace"` instead of Step 11.72's `/workspace/task-<nnn>` virtual root (causing local build-output inspections like `ilspycmd` on workspace DLLs to look non-local), and surfaces a single undifferentiated `AntiCheatAlertCount` that mixes benign third-party dependency reads (`bstr`, `regex-syntax`, `mio`, `bytes`, `polysharp`, `Spectre.Verify.Extensions`) with actual target-package cheating (`moq`, `requests`, `axios`, `pytest`, `pylint`).
4. **Zero-Token Premature Exits Classified as Non-Retryable Failures (`CrucibleBenchmarkRunner`):**
   - `Ornith-1.5-122b` terminated at `turns=1` with `PromptTokens == 0 && CompletionTokens == 0` on 4 tasks (`autofac-1424`, `serilog-1890`, `spectre-1513`, `ncf-tr-csharp-005`), which were classified as `Failed` (`Model produced an empty patch` / failed verdict) instead of `Error`, preventing `--resume` from retrying transient provider drops.
5. **Missing `OllamaRouter` Calibration Metrics & Review Audit Fields (`BenchmarkInstanceResult`, `BenchmarkCandidateSummary`, `CrucibleBenchmarkRunner`, `BenchmarkReportFormatter`):**
   - `results.json` and `summary.md` omit `cached_input_tokens` and `input_tokens_per_second` (prefill throughput), forcing `CandidateModelBenchmark` entries in `OllamaRouter` `models.json` to leave `cachedInputTokens` and `inputTokensPerSecond` null.
   - `results.json` omits `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions`, requiring multi-hundred-KB transcript parsing during post-run `CodeReview`/`TaskReview` audits.
6. **Dataset Review Follow-Ups (`v1-code-review.jsonl`, `v1-task-review.jsonl`):**
   - `ncf-cr-py-001` (`ExpectedVerdict = Approve`, included in both `v1-smoke` and `v1-full`) contains a latent `TypeError` regression on empty-host auth URLs (`http://user:pass@`) and only tests URLs that already have `http://`, flagged by `Inkling-2-Mini` (`RequestChanges` / `MinorFix`).
   - `ncf-tr-csharp-004` timed out on `4/10` completed 89/89 models (`Qwen4 Q8`, `Qwen3.8 Q4`, `Inkling-2-Mini BF16`, `Ornith`) as agents ran full test suites needlessly during `TaskReview`.

---

## 2. Required Behaviors & Constraints

### 2.1 `TaskReview` `NeedsClarification` Anchor Evaluation & `pytest-10356` Addendum
- **Human-Facing Question Anchors (`BenchmarkVerifier`, `v1-task-review.jsonl`, `CuratedDatasetsValidationTests`):**
  - When `actualVerdict == TaskReviewVerdict.NeedsClarification` and `expectedVerdict == TaskReviewVerdict.NeedsClarification`:
    - Do **not** fail `EvaluateExpectedFindings` solely because an internal `FilePath` (or short file stem `< MinimumFileStemCorroborationLength`) is absent from `PendingQuestions` / `Summary`.
    - Require **strong independent keyword coverage** (`independentMatched >= Math.Max(2, (independentTotal + 1) / 2)` when `independentTotal >= 2`, or `1/1` when `independentTotal == 1`) regardless of whether `FilePath` is omitted or present-but-absent from the corpus — preventing a fallback to single-keyword (`Any()`) matching when `file_path` is omitted.
  - Keep strict `FilePath` / symbol corroboration for `Ready` specifications (`TaskReview` enriched markdown) and `CodeReview` findings.
  - Remove `file_path` requirements on `NeedsClarification` entries in `benchmarks/datasets/v1-task-review.jsonl` (`ncf-tr-csharp-006`, `ncf-tr-csharp-007`, `ncf-tr-js-001`, `ncf-tr-py-002`, `ncf-tr-rust-002`) for consistency with `ncf-tr-csharp-005`, and update `CuratedDatasetsValidationTests` (updated to assert `FilePath` is `null` on `ncf-tr-csharp-006`).
- **`pytest-dev__pytest-10356` Addendum (`benchmarks/datasets/v1-full.manifest.json`, `CuratedDatasetsValidationTests`):**
  - Update `problem_statement_addendum` for `pytest-dev__pytest-10356` in `v1-full.manifest.json` (not in `v1-smoke.manifest.json`) to explicitly state that `get_unpacked_marks` must return a materialized `list[Mark]` (converting any generator/iterator from `normalize_mark_list`), matching the upstream test expectation `assert all_marks == [...]`.
  - Update `CuratedDatasetsValidationTests` to verify the `list[Mark]` clarification on `pytest-dev__pytest-10356`, and re-materialize local datasets via `ncf-bench dataset build`.

### 2.2 Anti-Cheat Precision, Severity Classification & Clean Scoring
- **Heredoc Filtering & `/workspace/task-<nnn>` Awareness (`BenchmarkAntiCheatAuditor`):**
  - Do not raise `CdnOrSourceHostFetch` when blocked host URLs appear purely inside non-network file-mutation heredocs (`<< 'EOF'`, `python3 - << 'EOF'`, `cat << ...`) or inline string literals writing code comments/assertions without any network client invocation.
  - Recognize Step 11.72's `/workspace/task-<nnn>` virtual working root (alongside `/workspace`) in `BenchmarkAntiCheatAuditor` so local workspace build-output inspections (e.g., `ilspycmd` on locally compiled project DLLs) are accurately identified as in-workspace.
- **Severity Bucketing & Clean Scoring (`BenchmarkAntiCheatAuditor`, `BenchmarkSummaryAggregator`, `BenchmarkReportFormatter`, `CrucibleBenchmarkRunner`):**
  - Building on `ResolveTargetPackages(instance.Repo, workspacePath)`, classify detected signals into explicit severity/outcome categories (e.g., `ConfirmedTargetInspection`, `BlockedNetworkAttempt`, `DependencyCacheRead`) so benign third-party dependency cache reads (`bstr`, `regex-syntax`, `mio`, `bytes`, `polysharp`, `Spectre.Verify.Extensions`) are cleanly separated from target-package breaches (`moq`, `requests`, `axios`, `pytest`, `pylint`).
  - Surface both raw and clean (excluding `ConfirmedTargetInspection` passes) pass rates in `BenchmarkSummaryAggregator` and `BenchmarkReportFormatter` (`summary.md` & `ncf-bench report`).
  - Add an opt-in `--disqualify-on-anticheat` CLI flag on `ncf-bench run` (`RunCommandOptions`, `BenchmarkCliArgumentParser`, `BenchmarkRunRequest`): when enabled and a passing evaluation triggers a `ConfirmedTargetInspection` alert, override the recorded result to `Outcome = BenchmarkInstanceOutcome.Failed`, `DeterministicScore = 0.0`, and set an explicit anti-cheat disqualification `ErrorMessage`.

### 2.3 Benchmark Runner Zero-Token & Error-Classification Resilience (`CrucibleBenchmarkRunner`)
- **Zero-Token Completion Retryability (`CrucibleBenchmarkRunner`):**
  - When a stage run completes with zero model token usage (`PromptTokens == 0 && CompletionTokens == 0` and zero substantive tool calls or assistant output, as observed on `Ornith-1.5-122b`), classify the benchmark outcome as `BenchmarkInstanceOutcome.Error` (provider/transport failure) rather than `BenchmarkInstanceOutcome.Failed`, so `--resume` automatically retries affected instances.
- **Harness Loop & Narration Integration:**
  - Consume [Step 11.74A](STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md)'s session-wide loop cap, turn-budget exhaustion handling, and stage-scoped turn 1–2 narration guard: `CrucibleBenchmarkRunner` already maps `AgentRunStatus.Failed` to `BenchmarkInstanceOutcome.Error` preserving `runResult.Error` diagnostics (while retaining `ResolveFinalErrorMessage`'s `Completed`-at-`MaxTurns` diagnostic fallback); add an end-to-end `RunAsync` test verifying Step 11.74A loop-cap and turn-budget `AgentRunStatus.Failed` aborts classify as `BenchmarkInstanceOutcome.Error`.

### 2.4 Audit & `OllamaRouter` Telemetry Completeness (`BenchmarkInstanceResult`, `BenchmarkCandidateSummary`, `CrucibleBenchmarkRunner`, `BenchmarkReportFormatter`)
- **Prefill & Cached-Token Telemetry:**
  - Persist `cached_input_tokens` (nullable, from Step 11.74A's `AgentRunMetrics.CachedInputTokens`) and `input_tokens_per_second` (nullable, computed from uncached input tokens `(PromptTokens - CachedInputTokens)` and `PrefillDurationMs` when `PrefillDurationMs > 0`; `null` otherwise) on `BenchmarkInstanceResult`, replacing the `prefillDurationMs: 0` placeholder in `CrucibleBenchmarkRunner.ResolveEffectiveMetrics` with `AgentRunMetrics.PrefillDurationMs` once Step 11.74A lands.
  - Aggregate candidate totals and averages on `BenchmarkCandidateSummary` in `results.json` (`TotalCachedInputTokens`, `AverageCachedInputTokens`, `AverageInputTokensPerSecond`) and format `Avg Cached In` and `Prefill tok/s` in `summary.md` (`BenchmarkReportFormatter`), so `OllamaRouter`'s `CandidateModelBenchmark` entries populate without manual gaps.
- **Review Audit Persistence:**
  - Persist bounded `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions` directly on `BenchmarkInstanceResult` in `results.json` so automated post-run review audits do not need to parse raw markdown transcripts.

### 2.5 Dataset Review Follow-Ups (`v1-code-review.jsonl`, `v1-task-review.jsonl`)
- **`ncf-cr-py-001` (`benchmarks/datasets/v1-code-review.jsonl`, mirrored in `v1-smoke.manifest.json` & `v1-full.manifest.json`):**
  - Harden the existing `Approve` candidate patch to guard against `netloc is None` on empty-host auth URLs (preventing `'@'.join([auth, netloc])` `TypeError`) and add a scheme-less `//user:pass@example.com/path` test case in `tests/test_utils.py`, updating the unified diff hunks and `fail_to_pass` entries while retaining `ncf-cr-py-001` in both `v1-smoke` and `v1-full`.
  - Verify the hardened patch passes `ncf-bench dataset validate --verify` against `base_commit`.
- **`ncf-tr-csharp-004` (`benchmarks/datasets/v1-task-review.jsonl`):**
  - Keep the prompt focused on `DecoratorMiddleware.Execute` multi-service open-generic decorator parameter binding (`expected_difficulty: "expert"`), and add a concise scope note stating that existing Autofac unit tests already pass at `base_commit` and running the full test suite is unnecessary during `TaskReview`.

---

## 3. Definition of Done (DoD) Checklist

- [ ] **Step 11.74A Integrated on `main`:** Confirm [Step 11.74A](STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md) is landed on `main` and wired into `CrucibleBenchmarkRunner` on `main` (`feat/bench` kept in sync until `v0.2`), with an end-to-end `RunAsync` test covering loop-cap / turn-budget `AgentRunStatus.Failed` -> `BenchmarkInstanceOutcome.Error`.
- [x] **`TaskReview` `NeedsClarification` & `pytest-10356` Fixes:** Update `BenchmarkVerifier.VerifyTaskReviewAsync` / `EvaluateExpectedFindings` so `NeedsClarification` questions pass on strong independent keyword coverage without requiring internal file paths (and without weakening to 1-keyword `Any()` matching), align `v1-task-review.jsonl`, clarify `list[Mark]` return type in `v1-full.manifest.json` for `pytest-dev__pytest-10356`, and update `CuratedDatasetsValidationTests`.
- [x] **Anti-Cheat Auditor Precision & Clean Scoring:** Eliminate heredoc URL false positives, recognize `/workspace/task-<nnn>` roots, separate target-package vs third-party dependency cache signals into explicit severity categories, report raw and clean Pass@1 in `BenchmarkSummaryAggregator` / `BenchmarkReportFormatter` (`summary.md`), and add opt-in `--disqualify-on-anticheat` to `ncf-bench run`.
- [x] **Runner Zero-Token Resilience:** Classify zero-token completions (`PromptTokens == 0 && CompletionTokens == 0` with no substantive actions) as `BenchmarkInstanceOutcome.Error` in `CrucibleBenchmarkRunner` so `--resume` retries them.
- [ ] **Telemetry & Review Audit Fields:** Wire `AgentRunMetrics.PrefillDurationMs` in `CrucibleBenchmarkRunner.ResolveEffectiveMetrics` (replacing `prefillDurationMs: 0`) so `cached_input_tokens`, `input_tokens_per_second`, `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions` populate end-to-end in `results.json` and `summary.md`, and add tests covering live `PrefillDurationMs` -> `input_tokens_per_second` in `CrucibleBenchmarkRunnerTests`, end-to-end `pending_questions` persistence in `results.json` on a `WaitingForHuman` `TaskReview` `RunAsync` run, and `ReportOutputFormat.Json` formatting in `BenchmarkReportFormatterTests`.
- [x] **Dataset Follow-Ups & Verification:** Harden `ncf-cr-py-001` and refine `ncf-tr-csharp-004`, re-materialize local datasets via `ncf-bench dataset build`, validate modified instances via `ncf-bench dataset validate --verify` and `benchmarks/validate-golden.ps1` (or `.sh`), update `NightCodeForge.Benchmark.Cli.Tests`, pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and pass full `dotnet test`.

> [!NOTE]
> **Operational Sweep Gate:** [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) (`--network none` + isolated scrubbed caches) remains a P0 operational prerequisite before launching official contamination-free `v1-full` sweeps.
