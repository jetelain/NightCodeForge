# 🛡️ Bug Fixes, Resiliency & Hardening Roadmap

> **Active Bug Fixes & Resiliency Specifications**  
> *Parent Index:* [docs/PLAN.md](../PLAN.md) | *Completed Fixes Archive:* [docs/archive/11_EXTEND_FEATURES.md](../archive/11_EXTEND_FEATURES.md) (`docs/archive/phase-11/`)  
> *Target Framework:* .NET 10 (C# 13)

---

## 1. Overview

This directory contains the active technical specifications for remaining **bug fixes, system hardening, code factorization, and resilience improvements** (historically tracked under Phase 11).

Once a step is implemented and all unit, integration, and end-to-end tests pass, its specification document is moved to [`docs/archive/phase-11/`](../archive/phase-11/) and recorded in [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md).

---

## 2. Remaining Steps

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.43C** | [⚡ Step 11.43C: `Pmad.AI` Opt-In SLM Delegating Chat Clients (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction` & `ToolResultCompaction`)](STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) | Expose four opt-in (`default: false`) flags on `LocalOptimizationFlags` (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, `ToolResultCompaction`) tailored for small local LLMs ($\le 8\text{B}$–$14\text{B}$), wiring `ToolCallHealingChatClient`, `ToolLoopCircuitBreakerChatClient`, `ThinkingTraceCompactionChatClient`, and `ToolResultCompactionChatClient` into the `IChatClient` pipeline (`MutateInPlace = false`) alongside Settings UI toggles and transcript frontmatter metadata. | Deferred (v0.2) |
| **11.49B** | [🧹 Step 11.49B: Retire `CancellationAwareStream` Workaround Upon `OllamaSharp` PR #400 Upgrade](STEP_11_49B_RETIRE_OLLAMASHARP_STREAM_CANCELLATION_WORKAROUND.md) | Once upstream [awaescher/OllamaSharp#400](https://github.com/awaescher/OllamaSharp/pull/400) (passing `CancellationToken` to `StreamReader.ReadLineAsync` on `.NET 7+`) is released on NuGet, upgrade `OllamaSharp`, delete `CancellationAwareStream` / `CancellationAwareHttpContent`, remove ambient `CancellationToken` propagation from `StreamingCancellationScope`, and verify `StreamingIdleWatchdogIntegrationTests` pass natively. | Proposed (Blocked on upstream release) |
| **11.68** | [🔒 Step 11.68: Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) | Phase A (`main` prerequisite): mount host `~/.dotnet` `:ro` with `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and add per-scope isolated package cache root overrides. Phase B (`feat/bench`): run deterministic online dependency pre-warm before launching offline (`--network none`) benchmark agents across all categories, backed by isolated `:ro` benchmark caches and target-repo package scrubbing. | Proposed (**P0 Blocker**) |
| **11.72** | [🎯 Step 11.72: Benchmark Verifier Scoring, Dataset Specifications & TaskReview PWD Parity](STEP_11_72_BENCHMARK_VERIFIER_SCORING_DATASETS_AND_TASKREVIEW_PWD.md) | Eliminate `TaskReview` initial-spec anchor leakage (`NeedsClarification` question-only & `Ready` diff-scoped), ignore UTF-8 BOM (`\uFEFF`) in `IsWhitespaceOnlyPatch`, zero anchor credit on wrong `Approve` verdicts, exclude symbol-duplicate keywords, surface JUnit failure details in logs, fix `ncf-cr-csharp-010`, `ncf-tr-csharp-006`, `ncf-tr-rust-001`, `pallets__flask-5014`, and `tokio-rs__axum-691`, and mount benchmark agent containers across all categories at `/workspace/task-<nnn>` via existing `SandboxScopeDescriptor` / `ForgeTask.Id` runtime interfaces. | In Progress |
| **11.73** | [🎯 Step 11.73: Implementation Benchmark Dataset Curation & Problem Statement Hygiene](STEP_11_73_BENCHMARK_IMPLEMENTATION_DATASET_CURATION.md) | Replace unsolvable/contradictory `v1-full` `Implementation` instances (`serilog__serilog-1955`, `spectreconsole__spectre-console-1503`, `axios__axios-6539`, `devlooped__moq-1076`), curate ambiguous/misclassified entries (`serilog__serilog-1903`, `spectreconsole__spectre-console-1308`, `polly-1316`, `pytest-dev__pytest-10356`, `vuejs__core-11899`, `spectreconsole__spectre-console-1338`/`1513`), and extend `ExternalBenchmarkDatasetImporterBase` / `BenchmarkDatasetValidator` / `BenchmarkVerificationResult` for code-block-safe HTML `<img>` & boilerplate `<!-- -->` stripping, prefix-duplicate collapsing, and `pass_to_pass` `BaseCommit + test_patch` validation. | Completed |
| **11.74A** | [🛡️ Step 11.74A: Crucible Harness Loop Guards & Prefill/Cached-Token Telemetry](STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md) | Add session-wide total interruption-nudge cap, turn-budget exhaustion distinction, and stage-scoped turn 1–2 narration guard in `CrucibleAgentHarness` (exempting `CodeReviewAndFix`), extend `AgentRunMetrics` with optional `PrefillDurationMs`, and propagate `CachedInputTokens` and prefill duration through `ThinkingAndActivityTracingChatClient` and `InMemoryCrucibleConversationCoordinator`. | Proposed (`main`) |
| **11.74** | [🎯 Step 11.74: Benchmark Verifier `NeedsClarification` Matching, `pytest-10356` Addendum, Anti-Cheat Precision & Runner Resilience](STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md) | Fix `TaskReview` `NeedsClarification` anchor matching on human-facing `ask()` questions without weakening keyword coverage (`ncf-tr-csharp-007`, `ncf-tr-js-001`), clarify `list[Mark]` return type on `pytest-dev__pytest-10356`, harden `BenchmarkAntiCheatAuditor` precision (`/workspace/task-<nnn>` roots, heredocs, target vs dependency severity) & clean Pass@1 / `--disqualify-on-anticheat`, classify zero-token exits as retryable `Error`, persist prefill/cached/review audit fields in `results.json`/`summary.md`, harden `ncf-cr-py-001`, and scope `ncf-tr-csharp-004`. | Proposed (`feat/bench`, after 11.74A) |
| **11.75** | [🎯 Step 11.75: Recalibrate Task Difficulty Rubric for PR-Sized Tasks & Break Escalation Feedback Loop](STEP_11_75_DIFFICULTY_RUBRIC_RECALIBRATION_FOR_PR_TASKS.md) | Recalibrate `StandardWorkflowDefinitions`'s `TaskReview` difficulty rubric so multi-file PRs, routine DTO/config/UI plumbing, and test-suite migrations default to `standard` (with symmetric reassessment/downgrades), add aligned tier guidance to `IdeationSystemPromptBuilder` and `BacklogManagementToolModule`, and stop `AgentMemoryGuidelines.Pipeline` from logging per-task difficulty escalations as precedents. | Completed (`main`) |
| **11.76** | [🧪 Step 11.76: Benchmark TaskReview Dataset & Verifier Alignment with PR-Calibrated Difficulty Rubric](STEP_11_76_BENCHMARK_TASKREVIEW_DIFFICULTY_RUBRIC_ALIGNMENT.md) | Keep `BenchmarkStagePolicyResolver` 1:1 aligned with `StandardWorkflowDefinitions` (no prompt fork), audit `v1-task-review.jsonl` against Step 11.75's rubric, add multi-file `standard` anti-false-escalation and genuine `difficult`-tier `Ready` coverage across `v1-task-review.jsonl`, `v1-full`, and `v1-smoke` manifests, and add symmetric downgrade/preservation tests in `BenchmarkVerifierAndJudgeTests` and `CuratedDatasetsValidationTests`. | Proposed (`feat/bench`, 11.75 merged) |

---

## 3. Definition of Done (DoD) Checklist for Remaining Fixes

- [ ] **Step 11.43C (`Pmad.AI` Opt-In SLM Delegating Chat Clients — `ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction` & `ToolResultCompaction`):**
  - [ ] Add `ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, and `ToolResultCompaction` (`default: false`, opt-in) to `LocalOptimizationFlags` and `LocalOptimizationFlags.Clone()`.
  - [ ] Wire `ThinkingTraceCompactionChatClient`, `ToolResultCompactionChatClient`, `ToolCallHealingChatClient`, and `ToolLoopCircuitBreakerChatClient` into the `IChatClient` pipeline in `CrucibleAgentHarness` and `IdeationService` (preserving uncompacted `chatHistory` via `MutateInPlace = false`).
  - [ ] Update `SessionTranscriptService`, `TranscriptBrowserService`, `TranscriptMetadataCard.razor`, `GlobalOptimizationSettingsTab.razor`, and `AgentProfilesTab.razor` to serialize, parse, display, and toggle the four opt-in SLM flags.
  - [ ] Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` verifying default opt-out behavior, opt-in activation, non-destructive history preservation, and transcript frontmatter round-tripping.
  - [ ] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [ ] **Step 11.49B (Retire `CancellationAwareStream` Workaround Upon `OllamaSharp` PR #400 Upgrade):**
  - [ ] Upgrade `OllamaSharp` to the NuGet release containing [awaescher/OllamaSharp#400](https://github.com/awaescher/OllamaSharp/pull/400).
  - [ ] Delete `src/NightCodeForge.Core/Resilience/CancellationAwareStream.cs` and remove `CancellationAwareHttpContent` wrapping from `TransientHttpErrorRetryHandler.SendAsync`.
  - [ ] Remove ambient `CancellationToken` propagation from `StreamingCancellationScope`, keeping only attempt/header lifecycle tracking for `PreHeaderPrefill` vs. `FirstTokenPrefill` diagnostics.
  - [ ] Remove `docs/fixes/OLLAMASHARP_STREAMING_CANCELLATION_PR_SPEC.md`.
  - [ ] Verify all `StreamingIdleWatchdogIntegrationTests` and non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [ ] **Step 11.68 (Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening — `main` then `feat/bench`):**
  - [ ] Phase A (`main`, merged into `feat/bench`): mount host user `.dotnet` root `:ro` with container-local `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and support per-scope isolated package cache root overrides and `:ro` cache mounts with symmetric drift detection and unit tests.
  - [ ] Phase B (`feat/bench` — `NightCodeForge.Benchmark.Cli`): implement deterministic online dependency pre-warm across Python (`/workspace/.venv`), Node (`node_modules`), C# (`dotnet restore`), and Rust (`cargo fetch`) failing fast as `Error`, run agent containers offline (`--network none`) across all categories with offline env guards, wire isolated `~/.nightcodeforge/benchmarks/cache/*` directories (`:ro` during agent execution) and target-repo cache scrubbing, and verify with unit, `Category=Acceptance`, and full `dotnet test` suites.

- [ ] **Step 11.72 (Benchmark Verifier Scoring, Dataset Specifications & TaskReview PWD Parity):**
  - [ ] Fix `BenchmarkVerifier` & `TestResultParsers`: ignore line-1 leading UTF-8 BOM (`\uFEFF`) in `IsWhitespaceOnlyPatch`, zero anchor credit on wrong `Approve` verdicts in `VerifyCodeReviewAsync`, exclude symbol/file-stem duplicate keywords in `EvaluateExpectedFindings`, diff-scope `Ready` (with multi-word span stripping) and exclude `UpdatedTaskMarkdown` on `NeedsClarification` in `VerifyTaskReviewAsync`, and append missing JUnit failure details to `VerificationLog`.
  - [ ] Fix dataset & manifest bugs (`benchmarks/datasets/`): `ncf-cr-csharp-010`, `ncf-cr-csharp-003`/`004` & `v1-task-review.jsonl` duplicate keywords, `ncf-tr-csharp-006`, `ncf-tr-rust-001` difficulty, `pallets__flask-5014` (`v1-smoke` & `v1-full`), and `tokio-rs__axum-691`, updating `CuratedDatasetsValidationTests`.
  - [ ] Mount benchmark agent containers across all categories at `/workspace/task-<nnn>` (`BenchmarkDefaults.DefaultBenchmarkTaskId = 1` or frontmatter `id` for `TaskReview`) using existing `ForgeTask.Id`, `SandboxMountTable.ForWorkspace`, and `SandboxScopeDescriptor` runtime interfaces (with zero runtime changes), align `TaskReview` bootstrap prompt with `[ForgeTask Specification Document]:`, and strip `/workspace/task-<nnn>` in `TaskReview` mutation auditing.
  - [ ] Add unit tests in `NightCodeForge.Benchmark.Cli.Tests`, and verify full `dotnet test` passes.

- [x] **Step 11.73 (Implementation Benchmark Dataset Curation & Problem Statement Hygiene):**
  - [x] Replace unsolvable/contradictory `v1-full` `Implementation` instances (`serilog__serilog-1955`, `spectreconsole__spectre-console-1503`, `axios__axios-6539`, `devlooped__moq-1076`) with verified, self-contained replacements preserving suite count, language/stack distribution, `pass_to_pass` coverage, and `v1-smoke` parity.
  - [x] Curate retained ambiguous/misclassified entries (`serilog__serilog-1903` replacement preferred, `spectreconsole__spectre-console-1308` reclassifying modified `TextPathTests` to `fail_to_pass` alongside `GH-1307` with `pass_to_pass` backfill, `polly-1316` reclassifying `Ctor_Defaults`/`Ctor_Generic_Defaults` to `fail_to_pass` with `pass_to_pass` backfill, `pytest-dev__pytest-10356`, `vuejs__core-11899`, `spectreconsole__spectre-console-1338`, and `spectreconsole__spectre-console-1513`).
  - [x] Extend `ExternalBenchmarkDatasetImporterBase`, `BenchmarkDatasetValidator`, and `BenchmarkVerificationResult` to detect/strip outside-code external HTML `<img>` tags, strip outside-code boilerplate HTML PR-checklist comments and collapse duplicated issue blocks followed by trailing PR text at import time, and fail `Implementation` validation when `BaseCommit + test_patch` produces `ParsedOutcomeCount > 0` with failing `pass_to_pass` tests (while tolerating `ParsedOutcomeCount == 0` compile errors).
  - [x] Update `CuratedDatasetsValidationTests` and `BenchmarkDatasetValidatorTests`, add unit tests in `NightCodeForge.Benchmark.Cli.Tests`, re-materialize local `~/.nightcodeforge/benchmarks/datasets/` from raw upstream exports after active runs complete, pass `ncf-bench dataset validate --verify`, and verify full `dotnet test` passes.

- [ ] **Step 11.74A (Crucible Harness Loop Guards & Prefill/Cached-Token Telemetry — `main`):**
  - [ ] Add session-wide total interruption-nudge cap and clear turn-budget exhaustion distinction in `CrucibleAgentHarness`, plus a stage-scoped turn 1–2 narration-only single continuation nudge for `Implementation` and `TaskReview` (explicitly exempting `CodeReviewAndFix` and triage).
  - [ ] Extend `AgentRunMetrics` with optional `PrefillDurationMs` and propagate provider-reported `CachedInputTokens` and prefill duration through `ThinkingAndActivityTracingChatClient`, `CrucibleAgentHarness`, and `InMemoryCrucibleConversationCoordinator`.
  - [ ] Add unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests` and verify `dotnet test` passes.

- [ ] **Step 11.74 (Benchmark Verifier `NeedsClarification` Matching, `pytest-10356` Addendum, Anti-Cheat Precision & Runner Resilience — `feat/bench`, after 11.74A):**
  - [ ] Allow `TaskReview` `NeedsClarification` verification (`BenchmarkVerifier` + `v1-task-review.jsonl`) to pass on strong independent keyword coverage without requiring internal file paths inside `ask()` questions (and without weakening to 1-keyword matching), clarify `list[Mark]` return type in `v1-full.manifest.json` for `pytest-dev__pytest-10356`, and update `CuratedDatasetsValidationTests`.
  - [ ] Eliminate heredoc URL false positives in `BenchmarkAntiCheatAuditor`, recognize `/workspace/task-<nnn>` roots, separate target-package vs third-party dependency cache signals with severity buckets, surface raw + clean Pass@1 in `BenchmarkSummaryAggregator` / `summary.md`, and add opt-in `--disqualify-on-anticheat` on `ncf-bench run`.
  - [ ] Classify zero-token completions as retryable `Error` in `CrucibleBenchmarkRunner` and persist `cached_input_tokens`, `input_tokens_per_second`, `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions` in `results.json` (plus candidate aggregates in `summary.md`).
  - [ ] Harden `ncf-cr-py-001` (`netloc is None` guard + scheme-less test) and scope `ncf-tr-csharp-004`, re-materialize via `ncf-bench dataset build`, validate via `ncf-bench dataset validate --verify` / `validate-golden`, and pass full `dotnet test`.
- [x] **Step 11.75 (Recalibrate Task Difficulty Rubric for PR-Sized Tasks & Break Escalation Feedback Loop — `main`):**
  - [x] Update `StandardWorkflowDefinitions` `TaskReview` `StageDirective` with the PR-calibrated `standard` / `difficult` / `expert` rubric, explicit non-escalation on file count / routine plumbing / test migrations, and symmetric downgrade/preservation wording.
  - [x] Add aligned tier guidance to `IdeationSystemPromptBuilder` and calibrate `difficulty` parameter descriptions on `propose_tasks` and `edit_task` in `BacklogManagementToolModule`.
  - [x] Update `AgentMemoryGuidelines.Pipeline` to forbid recording per-task difficulty escalations as precedents in workspace memory.
  - [x] Update `StandardWorkflowDefinitionsTests`, add mid-pipeline downgrade coverage in `Step125BTaskDifficultyTests`, add/update `NightCodeForge.Agents.Tests` coverage, verify `AppDbContext.EnsureDefaultWorkflowsAsync` sync in `WorkflowDefinitionReconciliationTests`, and pass `dotnet test`.

- [ ] **Step 11.76 (Benchmark TaskReview Dataset & Verifier Alignment with PR-Calibrated Difficulty Rubric — `feat/bench`):**
  - [ ] Confirm `BenchmarkStagePolicyResolver` retains 1:1 `TaskReview` directive parity with `StandardWorkflowDefinitions` and update `BenchmarkStagePolicyResolverTests` invariants if needed.
  - [ ] Audit `benchmarks/datasets/v1-task-review.jsonl`, add at least one multi-file `standard` anti-false-escalation `Ready` instance and at least one `difficult` `Ready` instance (both starting with frontmatter `difficulty: standard`), and mirror in `v1-smoke.manifest.json` and `v1-full.manifest.json` preserving stack-mix bounds and superset parity.
  - [ ] Add `BenchmarkVerifierAndJudgeTests` coverage for symmetric downgrade / preservation alongside false-escalation and missed-escalation checks.
  - [ ] Update `CuratedDatasetsValidationTests` to require `standard`, `difficult`, and `expert` `Ready` coverage in both `v1-full` and `v1-smoke`, re-materialize via `ncf-bench dataset build`, pass `ncf-bench dataset validate`, and pass `dotnet test`.

---

## 4. Completed Fixes Archive

All 65 completed Phase 11 onboarding, hardening, and bug-fix steps (`11.2` through `11.71`) are archived in:
- **Summary & DoD Record:** [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-11/`](../archive/phase-11/)
