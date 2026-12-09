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

### 🔥 `v0.1.0` Remaining Fixes

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.77** | [🛡️ Step 11.77: Scoped Synthetic Priming Lifecycle & Conflict-Resolution Hygiene](STEP_11_77_SCOPED_SYNTHETIC_PRIMING_LIFECYCLE_AND_CONFLICT_HYGIENE.md) | Suppress `PendingSyntheticPriming` emission on passing terminal deterministic stages (`PostReviewVerification`), clear stale priming on conflict dispatch, conflict-marker materialization, and human `RequestChanges`, and enforce target-stage binding plus active-conflict consumption guards across `SyntheticPrimingExecution`, `TaskOrchestrator`, and `DefaultBootstrapPromptBuilder`. | Proposed (`main`, `v0.1.0`) |
| **11.74A** | [🛡️ Step 11.74A: Crucible Harness Loop Guards & Prefill/Cached-Token Telemetry](STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md) | Add session-wide total interruption-nudge cap, turn-budget exhaustion distinction, and stage-scoped turn 1–2 narration guard in `CrucibleAgentHarness` (exempting `CodeReviewAndFix`), extend `AgentRunMetrics` with optional `PrefillDurationMs`, and propagate `CachedInputTokens` and prefill duration through `ThinkingAndActivityTracingChatClient` and `InMemoryCrucibleConversationCoordinator`. | Proposed (`main`, `v0.1.0`) |
| **11.74** | [🎯 Step 11.74: Benchmark Verifier `NeedsClarification` Matching, `pytest-10356` Addendum, Anti-Cheat Precision & Runner Resilience](STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md) | Fix `TaskReview` `NeedsClarification` anchor matching on human-facing `ask()` questions without weakening keyword coverage (`ncf-tr-csharp-007`, `ncf-tr-js-001`), clarify `list[Mark]` return type on `pytest-dev__pytest-10356`, harden `BenchmarkAntiCheatAuditor` precision (`/workspace/task-<nnn>` roots, heredocs, target vs dependency severity) & clean Pass@1 / `--disqualify-on-anticheat`, classify zero-token exits as retryable `Error`, persist prefill/cached/review audit fields in `results.json`/`summary.md`, harden `ncf-cr-py-001`, and scope `ncf-tr-csharp-004`. | In Progress (`main`, `v0.1.0`; awaiting 11.74A; `feat/bench` synced until `v0.2`) |

### 🌐 `v0.2` / Deferred Fixes

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.68** | [🔒 Step 11.68: Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) | Phase A (`main` prerequisite): mount host `~/.dotnet` `:ro` with `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and add per-scope isolated package cache root overrides. Phase B (`feat/bench`): run deterministic online dependency pre-warm before launching offline (`--network none`) benchmark agents across all categories, backed by isolated `:ro` benchmark caches and target-repo package scrubbing. | Deferred (`v0.2` — align with `12.45A/B`) |
| **11.43C** | [⚡ Step 11.43C: `Pmad.AI` Opt-In SLM Delegating Chat Clients (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction` & `ToolResultCompaction`)](STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) | Expose four opt-in (`default: false`) flags on `LocalOptimizationFlags` (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, `ToolResultCompaction`) tailored for small local LLMs ($\le 8\text{B}$–$14\text{B}$), wiring `ToolCallHealingChatClient`, `ToolLoopCircuitBreakerChatClient`, `ThinkingTraceCompactionChatClient`, and `ToolResultCompactionChatClient` into the `IChatClient` pipeline (`MutateInPlace = false`) alongside Settings UI toggles and transcript frontmatter metadata. | Deferred (`v0.2`) |
| **11.49B** | [🧹 Step 11.49B: Retire `CancellationAwareStream` Workaround Upon `OllamaSharp` PR #400 Upgrade](STEP_11_49B_RETIRE_OLLAMASHARP_STREAM_CANCELLATION_WORKAROUND.md) | Once upstream [awaescher/OllamaSharp#400](https://github.com/awaescher/OllamaSharp/pull/400) (passing `CancellationToken` to `StreamReader.ReadLineAsync` on `.NET 7+`) is released on NuGet, upgrade `OllamaSharp`, delete `CancellationAwareStream` / `CancellationAwareHttpContent`, remove ambient `CancellationToken` propagation from `StreamingCancellationScope`, and verify `StreamingIdleWatchdogIntegrationTests` pass natively. | Opportunistic (`v0.2`, blocked upstream) |

---

## 3. Definition of Done (DoD) Checklist for Remaining Fixes

- [ ] **Step 11.74A (Crucible Harness Loop Guards & Prefill/Cached-Token Telemetry — `main`, `v0.1.0`):**
  - [ ] Add session-wide total interruption-nudge cap and clear turn-budget exhaustion distinction in `CrucibleAgentHarness`, plus a stage-scoped turn 1–2 narration-only single continuation nudge for `Implementation` and `TaskReview` (explicitly exempting `CodeReviewAndFix` and triage).
  - [ ] Extend `AgentRunMetrics` with optional `PrefillDurationMs` and propagate provider-reported `CachedInputTokens` and prefill duration through `ThinkingAndActivityTracingChatClient`, `CrucibleAgentHarness`, and `InMemoryCrucibleConversationCoordinator`.
  - [ ] Add unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests` and verify `dotnet test` passes.

- [ ] **Step 11.74 (Benchmark Verifier `NeedsClarification` Matching, `pytest-10356` Addendum, Anti-Cheat Precision & Runner Resilience — `main`, `v0.1.0` after 11.74A; `feat/bench` synced until `v0.2`):**
  - [x] Allow `TaskReview` `NeedsClarification` verification (`BenchmarkVerifier` + `v1-task-review.jsonl`) to pass on strong independent keyword coverage without requiring internal file paths inside `ask()` questions (and without weakening to 1-keyword matching), clarify `list[Mark]` return type in `v1-full.manifest.json` for `pytest-dev__pytest-10356`, and update `CuratedDatasetsValidationTests`.
  - [x] Eliminate heredoc URL false positives in `BenchmarkAntiCheatAuditor`, recognize `/workspace/task-<nnn>` roots, separate target-package vs third-party dependency cache signals with severity buckets, surface raw + clean Pass@1 in `BenchmarkSummaryAggregator` / `summary.md`, and add opt-in `--disqualify-on-anticheat` on `ncf-bench run`.
  - [ ] Classify zero-token completions as retryable `Error` in `CrucibleBenchmarkRunner` and persist `cached_input_tokens`, `input_tokens_per_second`, `reviewer_feedback`, `reviewer_rejection_reason`, and `pending_questions` in `results.json` (plus candidate aggregates in `summary.md`) (zero-token retryability, `cached_input_tokens`, review audit fields, and `input_tokens_per_second` schema/reporting implemented; live `input_tokens_per_second` awaits Step 11.74A's `AgentRunMetrics.PrefillDurationMs`).
  - [x] Harden `ncf-cr-py-001` (`netloc is None` guard + scheme-less test) and scope `ncf-tr-csharp-004`, re-materialize via `ncf-bench dataset build`, validate via `ncf-bench dataset validate --verify` / `validate-golden`, and pass full `dotnet test`.

- [ ] **Step 11.77 (Scoped Synthetic Priming Lifecycle & Conflict-Resolution Hygiene — `main`, `v0.1.0`):**
  - [ ] Suppress `PendingSyntheticPriming` emission (and clear preexisting entries) on passing terminal deterministic stages with no downstream agentic stage in `TaskOrchestrator`.
  - [ ] Clear `PipelineDataBagKeys.PendingSyntheticPriming` in `TaskMergeAndCascadeCoordinator.InitiateConflictResolutionAsync`, `TaskWorkspacePreparer.MaterializeConflictMarkersForImplementationAsync`, and `TaskLifecycleMutationCoordinator.RequestChangesAsync`.
  - [ ] Bind `SyntheticPrimingExecution` to its target stage and enforce active-conflict and target-stage consumption guards in `TaskOrchestrator` and `DefaultBootstrapPromptBuilder`.
  - [ ] Add unit tests in `NightCodeForge.Core.Tests` and verify `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and full `dotnet test` pass.

- [ ] **Step 11.68 (Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening — `v0.2` alongside `12.45A/B`):**
  - [ ] Phase A (`main`, merged into `feat/bench`): mount host user `.dotnet` root `:ro` with container-local `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and support per-scope isolated package cache root overrides and `:ro` cache mounts with symmetric drift detection and unit tests.
  - [ ] Phase B (`feat/bench` — `NightCodeForge.Benchmark.Cli`): implement deterministic online dependency pre-warm across Python (`/workspace/.venv`), Node (`node_modules`), C# (`dotnet restore`), and Rust (`cargo fetch`) failing fast as `Error`, run agent containers offline (`--network none`) across all categories with offline env guards, wire isolated `~/.nightcodeforge/benchmarks/cache/*` directories (`:ro` during agent execution) and target-repo cache scrubbing, and verify with unit, `Category=Acceptance`, and full `dotnet test` suites.

- [ ] **Step 11.43C (`Pmad.AI` Opt-In SLM Delegating Chat Clients — `v0.2`):**
  - [ ] Add `ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, and `ToolResultCompaction` (`default: false`, opt-in) to `LocalOptimizationFlags` and `LocalOptimizationFlags.Clone()`.
  - [ ] Wire `ThinkingTraceCompactionChatClient`, `ToolResultCompactionChatClient`, `ToolCallHealingChatClient`, and `ToolLoopCircuitBreakerChatClient` into the `IChatClient` pipeline in `CrucibleAgentHarness` and `IdeationService` (preserving uncompacted `chatHistory` via `MutateInPlace = false`).
  - [ ] Update `SessionTranscriptService`, `TranscriptBrowserService`, `TranscriptMetadataCard.razor`, `GlobalOptimizationSettingsTab.razor`, and `AgentProfilesTab.razor` to serialize, parse, display, and toggle the four opt-in SLM flags.
  - [ ] Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` verifying default opt-out behavior, opt-in activation, non-destructive history preservation, and transcript frontmatter round-tripping.
  - [ ] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [ ] **Step 11.49B (Retire `CancellationAwareStream` Workaround Upon `OllamaSharp` PR #400 Upgrade — `v0.2` / Opportunistic):**
  - [ ] Upgrade `OllamaSharp` to the NuGet release containing [awaescher/OllamaSharp#400](https://github.com/awaescher/OllamaSharp/pull/400).
  - [ ] Delete `src/NightCodeForge.Core/Resilience/CancellationAwareStream.cs` and remove `CancellationAwareHttpContent` wrapping from `TransientHttpErrorRetryHandler.SendAsync`.
  - [ ] Remove ambient `CancellationToken` propagation from `StreamingCancellationScope`, keeping only attempt/header lifecycle tracking for `PreHeaderPrefill` vs. `FirstTokenPrefill` diagnostics.
  - [ ] Remove `docs/fixes/OLLAMASHARP_STREAMING_CANCELLATION_PR_SPEC.md`.
  - [ ] Verify all `StreamingIdleWatchdogIntegrationTests` and non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

---

## 4. Completed Fixes Archive

All 68 completed Phase 11 onboarding, hardening, and bug-fix steps (`11.2` through `11.76`, excluding remaining active steps above) are archived in:
- **Summary & DoD Record:** [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-11/`](../archive/phase-11/)
