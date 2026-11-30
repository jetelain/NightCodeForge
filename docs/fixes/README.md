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
| **11.67** | [🛡️ Step 11.67: Benchmark Anti-Cheat CDN/Audit Telemetry, Python Child Image & TaskReview Parity](STEP_11_67_BENCHMARK_ANTICHEAT_PYTHON_IMAGE_AND_TASKREVIEW_PARITY.md) | Extend `BlockedAntiCheatHosts` with package-browsing CDNs/source mirrors without blocking primary registries, add post-run bash anti-cheat audit telemetry across `results.json`/`summary.md`, synchronize `TaskReview` `<task>` `id`/`title` with on-disk frontmatter, align `TaskReview` network parity (`disableNetwork: false`) with strict out-of-scope modification zero-scoring, introduce an on-demand `ncf-bench-python-3.11:v1` child image (`ripgrep`, `git`, `jq`, `procps`, etc.), and make `/tmp/ncf-bench-venv` unconditional for all Python verification runs (`feat/bench`-only scope). | Completed |
| **11.68** | [🔒 Step 11.68: Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) | Phase A (`main` prerequisite): mount host `~/.dotnet` `:ro` with `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and add per-scope isolated package cache root overrides. Phase B (`feat/bench`): run deterministic online dependency pre-warm before launching offline (`--network none`) benchmark agents across all categories, backed by isolated `:ro` benchmark caches and target-repo package scrubbing. | Proposed |
| **11.69** | [🎯 Step 11.69: Benchmark Anti-Cheat Auditor Precision, Reporting & Provenance Completeness, TaskReview Guidance Parity & Dataset Hygiene](STEP_11_69_BENCHMARK_AUDITOR_PRECISION_REPORTING_AND_DATASET_HYGIENE.md) | Target-aware anti-cheat auditing (eliminating local `ilspycmd` and third-party dependency crate false positives while flagging direct registry fetches), `TaskReview` `sandboxGuidance` parity and reverted bash mutation telemetry (preserving default workflow directives and build/test capabilities), non-null `OptimizationFlags` provenance, candidate inference config snapshots, `ByCategory` breakdowns, phase durations, `ncf-cr-rust-001` reframing, and `pytest-dev__pytest-10081` smoke replacement (`feat/bench`-only scope). | Completed |
| **11.70** | [🛡️ Step 11.70: Detect Empty Assistant Turns & `FinishReason.Length` + Drop `MaxOutputTokens` Generation](STEP_11_70_EMPTY_ASSISTANT_TURN_TRUNCATION_AND_DROP_MAX_OUTPUT_TOKENS.md) | Detect `ChatFinishReason.Length` and empty assistant passes across streaming/non-streaming Crucible paths (preventing silent `Completed` exits and `UsageContent`-only history pollution), and remove `MaxOutputTokens` / `max_tokens` / `num_predict` generation codebase-wide while preserving context compaction `ReserveTokens` headroom. | Ready for Implementation |
| **11.71** | [🎯 Step 11.71: Benchmark Dataset Hygiene, Anti-Cheat Precision & Verification Logging/Error Reporting](STEP_11_71_BENCHMARK_DATASET_HYGIENE_AND_ANTICHEAT_PRECISION.md) | Eliminate anti-cheat false positives on local inline URL test scripts, unversioned/wildcarded third-party NuGet/Cargo cache reads, dependency-scoped `find` queries, and third-party `.nupkg` inspection; collapse verbatim-duplicated imported `problem_statement`s and add validator hygiene diagnostics; replace underspecified/image-coupled `v1-full` C# entries, backfill zero-`pass_to_pass` tests, reframe `ncf-cr-js-002` as an unambiguous Tier-1 `MinorFix`; emit Vitest console+JUnit reporters, prioritize compiler/runtime errors over trailing warnings in `BenchmarkVerifier` zero-result summaries, and isolate `restsharp__restsharp-1962` to `DownloadFileTests` (`feat/bench`-only scope). | Completed |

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

- [x] **Step 11.67 (Benchmark Anti-Cheat CDN/Audit Telemetry, Python Child Image & TaskReview Parity — `feat/bench` only):**
  - [x] Add package-browsing CDNs and source mirrors (`unpkg.com`, `cdn.jsdelivr.net`, `esm.sh`, `skypack.dev`, `cdnjs.cloudflare.com`, `deps.dev`, `fuget.org`, `nuget.info`, `sourcegraph.com`, `grep.app`, `searchcode.com`) to `BenchmarkDefaults.BlockedAntiCheatHosts` while keeping primary package registries unblocked, and add post-run bash anti-cheat audit telemetry (`results.json`, `BenchmarkCandidateSummary`, `BenchmarkReportFormatter`), with unit tests.
  - [x] Synchronize `TaskReview` `ephemeralTask.Id` and full non-truncated `ephemeralTask.Title` from on-disk task markdown frontmatter in `CrucibleBenchmarkRunner`, with unit tests.
  - [x] Align `TaskReview` network access (`disableNetwork: false` with `BlockedAntiCheatHosts`) in `CrucibleBenchmarkRunner.BuildExecutionScope` and preserve/verify strict `0.0` `DeterministicScore` enforcement for `ModifiedFilesOutsideDocsTasks` in `BenchmarkVerifier.VerifyTaskReviewAsync`, with unit tests.
  - [x] Build on-demand `ncf-bench-python-3.11:v1` child image (`ripgrep`, `git`, `jq`, `procps`, `curl`, `ca-certificates`, `unzip` on `python:3.11-bookworm`) in `NightCodeForge.Benchmark.Cli`, make `/tmp/ncf-bench-venv` unconditional for unconstrained Python verification in `BenchmarkTestCommandResolver.WrapPythonContainerCommand`, update Python dataset/manifest entries (`v1-smoke.manifest.json`, `v1-full.manifest.json`, `v1-code-review.jsonl`, `v1-task-review.jsonl`) and re-materialize local datasets, with unit tests and live Python `ncf-bench dataset validate --verify` passing.
  - [x] Verify zero changes outside `NightCodeForge.Benchmark.Cli`, `NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`, and `docs/`, and run `dotnet test`.

- [ ] **Step 11.68 (Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening — `main` then `feat/bench`):**
  - [ ] Phase A (`main`, merged into `feat/bench`): mount host user `.dotnet` root `:ro` with container-local `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and support per-scope isolated package cache root overrides and `:ro` cache mounts with symmetric drift detection and unit tests.
  - [ ] Phase B (`feat/bench` — `NightCodeForge.Benchmark.Cli`): implement deterministic online dependency pre-warm across Python (`/workspace/.venv`), Node (`node_modules`), C# (`dotnet restore`), and Rust (`cargo fetch`) failing fast as `Error`, run agent containers offline (`--network none`) across all categories with offline env guards, wire isolated `~/.nightcodeforge/benchmarks/cache/*` directories (`:ro` during agent execution) and target-repo cache scrubbing, and verify with unit, `Category=Acceptance`, and full `dotnet test` suites.

- [x] **Step 11.69 (Benchmark Anti-Cheat Auditor Precision, Reporting & Provenance Completeness, TaskReview Guidance Parity & Dataset Hygiene — `feat/bench` only):**
  - [x] Make `BenchmarkAntiCheatAuditor` target-repo-aware for cache reads, anchor decompiler detection to command position and non-workspace targets, add primary package registry fetch telemetry without modifying `BlockedAntiCheatHosts`, and add unit tests.
  - [x] Preserve default `StandardWorkflowDefinitions` directives and `ProjectConfig`/build-test capabilities in `TaskReview`, append `sandboxGuidance` to `TaskReview` bootstrap prompts, audit reverted mid-run bash writes outside `docs/tasks/` into `ToolCallTelemetryBreakdown`, and add unit tests.
  - [x] Record non-null effective `OptimizationFlags` in `BenchmarkRunProvenance`, persist per-candidate inference settings on `BenchmarkCandidateSummary`, add `ByCategory` aggregation and Markdown/ASCII/JSON tables (single & comparison), record `AgentDurationMs`/`VerificationDurationMs`/`PrewarmDurationMs` on `BenchmarkInstanceResult`, and add unit tests.
  - [x] Reframe `ncf-cr-rust-001` `task_specification` in `benchmarks/datasets/v1-code-review.jsonl` as an unambiguous Tier 1 `MinorFix`, replace `pytest-dev__pytest-10356` with `pytest-dev__pytest-10081` in `benchmarks/datasets/v1-smoke.manifest.json`, re-materialize local `v1-smoke.jsonl`, and pass `ncf-bench dataset validate --dataset ~/.nightcodeforge/benchmarks/datasets/v1-smoke.jsonl --verify`.
  - [x] Verify zero changes outside `src/NightCodeForge.Benchmark.Cli`, `tests/NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`, and `docs/`, and pass `dotnet test`.

- [ ] **Step 11.70 (Detect Empty Assistant Turns & `FinishReason.Length` + Drop `MaxOutputTokens` Generation):**
  - [ ] Track `FinishReason` across both streaming (`AgentResponseUpdate.FinishReason`) and non-streaming (`AgentResponse.FinishReason`) passes in `CrucibleAgentHarness`, scoped to the final model call of each pass.
  - [ ] Detect empty assistant passes distinctly from prior `chatHistory` messages and trigger the continuation-nudge / fail-fast circuit-breaker flow in `CrucibleAgentHarness` and `InterruptedGenerationDetector`.
  - [ ] Prevent `PerServiceCallChatHistoryPersistingChatClient` from persisting `UsageContent`-only / empty assistant messages and enforce clean chat history alternation before injecting `TruncationContinuationPrompt`.
  - [ ] Remove `MaxOutputTokens` / `max_tokens` / `num_predict` generation and configuration across `Core`, `Agents`, `Infrastructure` (with forward EF Core migration), `Installer`, `Web`, and `Benchmark.Cli`, while keeping `CrucibleCompactionOptions.ReserveTokens` and `TriggerThresholdTokens` intact.
  - [ ] Add/update unit and integration tests across affected test projects and verify all tests pass (including E2E).

- [x] **Step 11.71 (Benchmark Dataset Hygiene, Anti-Cheat Precision & Verification Logging/Error Reporting — `feat/bench` only):**
  - [x] Refine `BenchmarkAntiCheatAuditor` to eliminate false positives on local inline script URL literals, unversioned/wildcarded/variable third-party NuGet and Cargo cache reads, dependency-scoped `find` commands, and third-party cache `.nupkg` reads while strictly preserving true-positive detection, and add unit tests.
  - [x] Collapse verbatim 2x duplicated `problem_statement` text in `ExternalBenchmarkDatasetImporterBase`, add dataset hygiene diagnostics in `BenchmarkDatasetValidator`, and add unit tests.
  - [x] Replace underspecified/image-coupled `v1-full` C# entries (`polly-1579`, `polly-1898`, `ardalis__cleanarchitecture-546`), backfill verified `pass_to_pass` tests on zero-`pass_to_pass` implementation entries, reframe `ncf-cr-js-002` `task_specification` in `benchmarks/datasets/v1-code-review.jsonl`, update `CuratedDatasetsValidationTests`, re-materialize local datasets, and validate with `ncf-bench dataset validate --verify`.
  - [x] Emit Vitest `default` + `junit` reporters (`--outputFile.junit=...`) and strip `--outputFile.<reporter>` for agent commands in `BenchmarkTestCommandResolver` and `vuejs/core` manifests, prioritize deduplicated compiler/build/runtime error lines over trailing warnings in `BenchmarkVerifier` zero-result failure summaries, isolate `restsharp__restsharp-1962` to `DownloadFileTests` with `xunit.parallelizeTestCollections=false`, and add unit tests.
  - [x] Verify zero changes outside `src/NightCodeForge.Benchmark.Cli`, `tests/NightCodeForge.Benchmark.Cli.Tests`, `benchmarks/datasets/`, and `docs/`, and pass `dotnet test`.

---

## 4. Completed Fixes Archive

All 61 completed Phase 11 onboarding, hardening, and bug-fix steps (`11.2` through `11.66`) are archived in:
- **Summary & DoD Record:** [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-11/`](../archive/phase-11/)
