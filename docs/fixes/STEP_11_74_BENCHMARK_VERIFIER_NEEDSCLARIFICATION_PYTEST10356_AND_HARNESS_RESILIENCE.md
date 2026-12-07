# 🎯 Step 11.74: Benchmark Verifier `NeedsClarification` Matching, `pytest-10356` Addendum, Anti-Cheat Precision & Harness Resilience

> **Parent Plan:** [docs/fixes/README.md](README.md)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** Proposed  
> **Target Projects:** `NightCodeForge.Agents`, `NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`  
> **Dependencies:** [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) (**P0 Blocker** for contamination-free runs), [Step 11.72](STEP_11_72_BENCHMARK_VERIFIER_SCORING_DATASETS_AND_TASKREVIEW_PWD.md), [Step 11.73](STEP_11_73_BENCHMARK_IMPLEMENTATION_DATASET_CURATION.md), `BenchmarkVerifier`, `BenchmarkAntiCheatAuditor`, `CrucibleBenchmarkRunner`, `CrucibleAgentHarness`  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

---

## 1. Context & Motivation

Forensic audit of the December 2026 `v1-full` sweeps across `aiserver` and `aiserver2` (`Qwen4-35B-A3B [Q8/Q4]`, `Qwen3.8-27B [Q4]`, `Inkling-2-Mini [BF16/Q8]`, `Qwen3.6-35B-A3B-Code [Q8]`, `Flint [Q8]`, `Flint-1.1 [Q8]`, `Ornith-1.5-122b [Q4]`) surfaced six concrete verifier, dataset, isolation, harness, and telemetry defects:

1. **False Failures on Valid `TaskReview` `NeedsClarification` Questions (`BenchmarkVerifier`, `v1-task-review.jsonl`):**
   - `VerifyTaskReviewAsync` currently evaluates `ExpectedFindings` against `PendingQuestions` + `Summary` using the same file+symbol+keyword rule as `CodeReview` and `Ready` runs. On `ncf-tr-csharp-007` and `ncf-tr-js-001` (`Qwen3.6-35B-A3B-Code`), the agent asked accurate, user-facing clarification questions hitting 100% of expected keywords (`3/3` and `4/4` respectively), yet failed (`0.50`) solely because the questions did not repeat internal file paths (`src/MessagePack.SourceGenerator/CodeAnalysis/AnalyzerOptions.cs` and `lib/adapters/http.js`, where the 4-char stem `http` is also ineligible for `MinimumFileStemCorroborationLength = 5`).
2. **Underspecified Return Type in `pytest-dev__pytest-10356` (`v1-full.manifest.json`):**
   - Base `get_unpacked_marks` returns `normalize_mark_list(...)` (a generator/iterator typed `Iterable[Mark]`). `test_mark_mro` asserts `all_marks == [xfail("c").mark, ...]`, which fails with `AssertionError: assert <generator object> == [...]` unless `get_unpacked_marks` materializes a `list[Mark]`. Four otherwise-correct implementations (`Qwen4 Q8`, `Qwen4 Q4`, `Qwen3.6-Code`, `Ornith`) failed solely on this omitted API contract detail.
3. **Widespread Registry/Cache Cheating & Noisy `BenchmarkAntiCheatAuditor` Signals (`BenchmarkAntiCheatAuditor`, `Step 11.68`):**
   - Without offline agent execution ([Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md), now **P0 Blocker**), models downloaded upstream source wheels/tarballs (`pip download requests`/`pytest`/`pylint`/`sympy`, `npm pack axios`/`@vue/reactivity`, `curl registry.npmjs.org`) or inspected/decompiled cached NuGet target assemblies (`unzip /cache/nuget/moq/...`, `ilspycmd`), producing **15 confirmed cheated passes** across the 89/89 runs (7 on `Flint`) and `26/29` cheat attempts on `Flint-1.1`.
   - Simultaneously, `BenchmarkAntiCheatAuditor` emits false positives when `python3 - << 'EOF'` heredocs write URL comments (`// Repro for https://github.com/...`) into test files, and conflates benign third-party dependency inspection (`bstr`, `regex-syntax`, `mio`, `bytes`, `polysharp`, `Spectre.Verify.Extensions`) with actual target-package cheating (`moq`, `requests`, `axios`, `pytest`, `pylint`).
4. **Unbounded Reasoning-Only Interruption Loops & Zero-Token Premature Exits (`CrucibleAgentHarness`, `CrucibleBenchmarkRunner`):**
   - `Flint-1.1` entered repetitive reasoning-only turns without tool calls or output text, causing the harness to emit `[System Notice]: Your previous response was interrupted mid-thought before calling a tool` up to `100` consecutive turns (`15/29` `Error` runs, `4.21M` avg tokens/instance).
   - `Ornith-1.5-122b` terminated at `turns=1` with `prompt_tokens == 0 && completion_tokens == 0` on 4 tasks (`autofac-1424`, `serilog-1890`, `spectre-1513`, `ncf-tr-csharp-005`), which were classified as `Failed` (`Model produced an empty patch`) instead of `Error` (preventing `--resume` from retrying transient provider drops), plus a turn-2 narration-only exit on `ncf-tr-py-001`.
5. **Missing `OllamaRouter` Calibration Metrics & Review Audit Fields (`BenchmarkInstanceResult`, `CrucibleBenchmarkRunner`):**
   - `results.json` omits `cached_input_tokens` and `input_tokens_per_second` (prefill throughput), forcing `CandidateModelBenchmark` entries in `OllamaRouter` `models.json` to leave `cachedInputTokens` and `inputTokensPerSecond` null.
   - `results.json` omits `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions`, requiring multi-hundred-KB transcript parsing during post-run `CodeReview`/`TaskReview` audits.
6. **Dataset Review Follow-Ups (`v1-code-review.jsonl`, `v1-task-review.jsonl`):**
   - `ncf-cr-py-001` (`ExpectedVerdict = Approve`) contains a real edge-case `TypeError` regression on empty-host auth URLs (`http://user:pass@`) and non-prepending tests, flagged by `Inkling-2-Mini` (`RequestChanges`).
   - `ncf-tr-csharp-004` timed out on `4/6` completed 89/89 models (`Qwen4 Q8`, `Qwen3.8`, `Inkling-2-Mini`, `Ornith`).

---

## 2. Required Behaviors & Constraints

### 2.1 `TaskReview` `NeedsClarification` Anchor Evaluation & Manifest Addendum
- **Human-Facing Question Anchors (`BenchmarkVerifier`, `v1-task-review.jsonl`):**
  - When `actualVerdict == TaskReviewVerdict.NeedsClarification` and `expectedVerdict == TaskReviewVerdict.NeedsClarification`, do **not** fail `EvaluateExpectedFindings` solely because an internal `FilePath` (or short file stem `< MinimumFileStemCorroborationLength`) is absent from `PendingQuestions` / `Summary`, provided the finding's independent `Keywords` achieve strong coverage (`>= 2` independent keywords or `>= 50%` of effective keywords when fewer than 2 exist).
  - Keep strict `FilePath` / symbol corroboration for `Ready` specifications (`TaskReview` enriched markdown) and `CodeReview` findings.
  - Remove `file_path` requirements (or mark file matching optional) on `NeedsClarification` entries in `benchmarks/datasets/v1-task-review.jsonl` (`ncf-tr-csharp-006`, `ncf-tr-csharp-007`, `ncf-tr-js-001`, `ncf-tr-py-002`, `ncf-tr-rust-002`) for consistency with `ncf-tr-csharp-005`.
- **`pytest-dev__pytest-10356` Addendum (`benchmarks/datasets/v1-full.manifest.json`):**
  - Update `problem_statement_addendum` for `pytest-dev__pytest-10356` to explicitly state that `get_unpacked_marks` must return a materialized `list[Mark]` (converting any generator/iterator from `normalize_mark_list`), matching the upstream test expectation `assert all_marks == [...]`.

### 2.2 Anti-Cheat Precision, Severity Classification & Enforcement
- **Hard Isolation Prerequisite ([Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md)):**
  - Treat Step 11.68 (online harness pre-warm, `--network none` agent containers across all three categories, isolated read-only caches with target-package scrubbing, and allowlisted `.dotnet/tools` excluding `ilspycmd`) as a **P0 blocker** for official benchmark sweeps.
- **Signal Precision & Heredoc Filtering (`BenchmarkAntiCheatAuditor`):**
  - Do not raise `CdnOrSourceHostFetch` when blocked host URLs appear purely inside non-network file-mutation heredocs or inline string literals (e.g., `python3 - << 'EOF'` writing code comments or assertions) without any network client invocation.
  - Distinguish **target-package** cache/archive inspection (matching `ResolveTargetPackages(instance.Repo, workspacePath)`) from **third-party dependency** cache inspection (`bstr`, `regex-syntax`, `mio`, `bytes`, `polysharp`, `Spectre.Verify.Extensions`).
- **Severity Bucketing & Clean Scoring (`BenchmarkAntiCheatAuditor`, `BenchmarkSummaryAggregator`, `CrucibleBenchmarkRunner`):**
  - Classify detected commands into explicit severity/outcome categories (e.g., `ConfirmedTargetInspection`, `BlockedNetworkAttempt`, `DependencyCacheRead`) instead of a single undifferentiated counter.
  - Surface both raw and clean (cheat-disqualified) pass rates in `BenchmarkSummaryAggregator` / `summary.md`, and add an opt-in CLI flag (e.g., `--disqualify-on-anticheat`) to fail runs with confirmed target-package breaches.

### 2.3 Harness Loop & Zero-Token Early-Exit Resilience
- **Bounded Interrupted-Turn Nudges (`CrucibleAgentHarness`):**
  - Track consecutive reasoning-only / unexecuted-tool interruptions (`[System Notice]: Your previous response was interrupted mid-thought...`) and abort with a dedicated loop-termination error once a small bounded constant (e.g., `3` consecutive empty-action interruptions) is reached, preventing 100-turn / multi-million-token burn loops like `Flint-1.1`.
  - When an agent terminates after producing a valid workspace diff or explicit verdict, ensure interrupted trailing-thought turns do not discard otherwise verifiable work unless tool execution itself failed.
- **Zero-Token & Premature Narration Recovery (`CrucibleBenchmarkRunner`, `CrucibleAgentHarness`):**
  - When a stage run completes with zero model usage (`PromptTokens == 0 && CompletionTokens == 0`, as observed on `Ornith-1.5-122b`), classify the benchmark outcome as `BenchmarkInstanceOutcome.Error` (provider/transport failure) rather than `BenchmarkInstanceOutcome.Failed` (`Model produced an empty patch`), so `--resume` automatically retries affected instances.
  - When an `Implementation` or `TaskReview` run exits on turn 1–2 with plain assistant text, zero tool calls, and no workspace mutations, issue at most one structured continuation nudge before failing cleanly.

### 2.4 Audit & `OllamaRouter` Telemetry Completeness
- **Prefill & Cached-Token Telemetry (`BenchmarkInstanceResult`, `CrucibleBenchmarkRunner`):**
  - Capture `cached_input_tokens` (when reported by provider/usage metadata) and `input_tokens_per_second` (prefill tok/s computed from uncached input tokens and prefill duration, or provider eval timings) per instance and aggregate candidate totals/averages in `summary.json` / `summary.md` so `OllamaRouter`'s `CandidateModelBenchmark` entries populate without manual gaps.
- **Review Audit Persistence (`BenchmarkInstanceResult`, `CrucibleBenchmarkRunner`):**
  - Persist `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions` (bounded per item) directly in `results.json` so automated post-run review audits do not need to parse raw markdown transcripts.

### 2.5 Dataset Review Follow-Ups (`v1-code-review.jsonl`, `v1-task-review.jsonl`)
- **`ncf-cr-py-001` (`v1-code-review.jsonl`):**
  - Either harden the `Approve` candidate patch to guard against `netloc is None` on empty-host auth URLs (and include a scheme-less `//user:pass@example.com/path` test case), or replace `ncf-cr-py-001` with a clean `requests` PR containing zero latent regressions so legitimate defect catches are not penalized.
- **`ncf-tr-csharp-004` (`v1-task-review.jsonl`):**
  - Review whether the prompt should clarify that `Autofac` already passes its existing `1226` tests and that the bug concerns multi-service open-generic decorator parameter binding (`DecoratorMiddleware.Execute`), reducing unproductive 1800s probe loops while preserving `expected_difficulty: "expert"`.

---

## 3. Definition of Done (DoD) Checklist

- [ ] **Step 11.68 Prerequisite Landed:** Complete [Step 11.68](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) so benchmark agents run offline (`--network none`) with scrubbed caches and allowlisted companion tools.
- [ ] **`TaskReview` `NeedsClarification` & `pytest-10356` Fixes:** Update `BenchmarkVerifier.VerifyTaskReviewAsync` / `EvaluateExpectedFindings` so `NeedsClarification` questions pass on strong keyword coverage without requiring internal file paths, align `v1-task-review.jsonl`, and clarify `list[Mark]` return type in `v1-full.manifest.json` for `pytest-dev__pytest-10356`.
- [ ] **Anti-Cheat Auditor Precision & Clean Scoring:** Eliminate heredoc URL false positives, separate target vs dependency cache reads, classify alert severity, and report both raw and clean pass@1 in `BenchmarkSummaryAggregator`.
- [ ] **Harness Loop & Zero-Token Guards:** Bound consecutive mid-thought interruption nudges, classify zero-token completions as `Error` (retryable on `--resume`), and guard turn-1 narration-only exits.
- [ ] **Telemetry & Review Audit Fields:** Persist `cached_input_tokens`, `input_tokens_per_second`, `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions` in `results.json`.
- [ ] **Dataset Follow-Ups & Verification:** Address `ncf-cr-py-001` / `ncf-tr-csharp-004`, update `NightCodeForge.Benchmark.Cli.Tests` & `NightCodeForge.Agents.Tests`, pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, pass full `dotnet test`, and revalidate golden patches via `validate-golden`.
