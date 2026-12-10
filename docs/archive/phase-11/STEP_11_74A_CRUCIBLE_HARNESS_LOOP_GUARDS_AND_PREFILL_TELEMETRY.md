# 🛡️ Step 11.74A: Crucible Harness Loop Guards & Prefill/Cached-Token Telemetry

> **Parent Plan:** [docs/fixes/README.md](README.md)  
> **Target Branch:** `main` (runtime & telemetry only — zero `NightCodeForge.Benchmark.Cli` or `benchmarks/datasets/` changes)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** Completed  
> **Target Projects:** `NightCodeForge.Core`, `NightCodeForge.Agents`, `NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`  
> **Follow-Up Step:** [Step 11.74](STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md) (`main` benchmark verifier, anti-cheat, telemetry persistence, and dataset fixes; `feat/bench` kept in sync until `v0.2`)  
> **Dependencies:** `CrucibleAgentHarness`, `InterruptedGenerationDetector`, `ThinkingAndActivityTracingChatClient`, `CrucibleConversationCoordinator`, `InMemoryCrucibleConversationCoordinator`, `AgentRunMetrics`  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

> [!NOTE]
> **Branch Scope (`main` Only):**
> This step covers all non-benchmark runtime, harness, and telemetry changes on `main`. Benchmark verifier scoring, anti-cheat precision, `results.json` persistence, and dataset curation are completed in [Step 11.74](STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md) on `main` once this step lands (`feat/bench` kept in sync until `v0.2`).

---

## 1. Context & Motivation

Forensic analysis of the December 2026 `v1-full` sweeps (10 completed 89/89 candidates plus `Flint-1.1` stopped at 29/89) surfaced three runtime harness and telemetry gaps in `NightCodeForge.Core` and `NightCodeForge.Agents`:

1. **Oscillating Interruption Loops Bypass `MaxConsecutiveTruncationNudges` (`CrucibleAgentHarness`):**
   - `CrucibleAgentHarness` already enforces `MaxConsecutiveTruncationNudges = 3` across consecutive interrupted passes, **but** resets `consecutiveTruncationNudges = 0` whenever `sawToolCallInPass` is `true`.
   - Models that interleave occasional tool calls with repeated empty/truncated/unexecuted-tool-call passes (e.g., `Flint-1.1` entering end-of-task reasoning-only repetition loops across `15/29` `Error` runs averaging `4.21M` tokens/instance, and `Qwen3.6-35B-A3B-Code [Q4]` hitting 100-turn loops on `messagepack-1842` and `polly-2068`) repeatedly reset the consecutive counter and burn all `100` turns.
   - In addition, reaching `MaximumIterationsPerRequest` while a pass still holds an unexecuted `FunctionCallContent` surfaces as an `UnexecutedToolCall` interruption rather than cleanly distinguishing turn-budget exhaustion.
2. **Premature Turn 1–2 Narration-Only Exits on Tool-Driven Stages (`CrucibleAgentHarness`):**
   - On `ncf-tr-py-001`, `Ornith-1.5-122b` exited on turn 2 with plain assistant narration and zero tool calls (`read`, `edit`, `write`, `bash`, or `ask`), missing the stage's mandatory workspace inspection and disk edit.
   - Conversely, `CodeReviewAndFix` `Approve` runs can legitimately inspect an inline git diff from the prompt and approve cleanly with zero tool calls, so any premature-narration guard must be strictly stage-scoped.
3. **Missing Upstream Cached-Token & Prefill Timing Telemetry (`AgentRunMetrics`, `ThinkingAndActivityTracingChatClient`, `CrucibleConversationCoordinator`, `InMemoryCrucibleConversationCoordinator`):**
   - `AgentRunMetrics` carries `CachedInputTokens` and combined `InferenceDurationMs`, but lacks prefill duration (`PrefillDurationMs`), preventing downstream consumers (including `OllamaRouter` calibration) from separating prefill throughput (`input_tokens_per_second`) from decode throughput.
   - `ThinkingAndActivityTracingChatClient` only tracks cumulative `TotalInferenceDurationMs` without separating prefill duration or accumulating provider-reported cached input tokens from `UsageDetails.CachedInputTokenCount` / `UsageDetails.AdditionalCounts`.
   - `InMemoryCrucibleConversationCoordinator.SaveTranscriptAsync` constructs `AgentRunMetrics` without propagating `CachedInputTokens` or prefill duration, and `CrucibleConversationCoordinator.SaveTranscriptAsync` likewise omits `PrefillDurationMs` while synthesizing `CachedInputTokens: 0` when `GetSessionUsageAsync` returns `null`.

---

## 2. Required Behaviors & Constraints

### 2.1 Session-Wide Interruption Nudge Cap & Turn-Budget Distinction (`CrucibleAgentHarness`)
- Keep `MaxConsecutiveTruncationNudges = 3` for consecutive interrupted passes, and introduce a bounded session-wide total interruption-nudge cap (e.g., `MaxTotalTruncationNudges`, set `>= 5` such as `6`) across the stage run so oscillating `tool call -> interrupted pass` cycles fail fast instead of burning the entire `MaxTurns` budget, while preserving legitimate multi-tool recovery sequences (existing tests require up to 4 total nudges across a tool-call reset).
- Explicitly check turn-budget exhaustion (`modelCallsUsed >= maxTurns`) **before** consecutive/total truncation-nudge threshold checks so reaching the turn limit always reports turn-budget exhaustion clearly rather than misleading repeated-truncation diagnostics (preserving unexecuted-tool-call details when applicable so existing `CrucibleContinuationLoopTests` assertions stay aligned or are updated intentionally).
- Account for `FunctionInvokingChatClient` (`MaximumIterationsPerRequest = maxTurns`), which allows up to `maxTurns` tool iterations plus one final tool-stripped model call: do not fail a valid, clean terminal completion on that final allowed call.
- Preserve any already-captured explicit stage verdict or interruption (`RequestChanges` / `HumanInterruptionException`), and do not discard valid completed terminal responses solely because trailing reasoning chunks were empty.
- Respect the `AGENTS.md` constructor ceiling: `CrucibleAgentHarness` already has 10 constructor parameters (the hard cap), so do not add constructor parameters.

### 2.2 Turn 1–2 Narration-Only Continuation Guard (`CrucibleAgentHarness`)
- For tool-driven execution stages (`StandardStageIds.Implementation` and `StandardStageIds.TaskReview`, including legacy `"stage-1"` / `"stage-2"` aliases if supported), inject **at most one** bounded continuation nudge instructing the model to inspect the workspace and invoke its required stage tools before completing or failing cleanly **only when all of the following hold**:
  - the model attempts to terminate within turns 1–2 with plain assistant text and zero executed tool calls across the entire run so far;
  - the run is **not** a resumed conversation (`!IsResumedConversation`);
  - the run is **not** a triage or read-only session (`!isTriageSession && !canonicalScopeIsReadOnly`);
  - the stage actually has permitted tools (`permittedTools.Count > 0`) and remaining turn budget (`modelCallsUsed < maxTurns`); and
  - no `ask`, `request_changes`, or `<request_changes>` routing verdict has been captured.
- Explicitly **exempt** `StandardStageIds.CodeReviewAndFix` (where zero-tool-call `Approve` on an inline diff is valid) and read-only/triage sessions from this narration nudge.
- Review and align existing `NightCodeForge.Agents.Tests` unit tests that run zero-tool single-turn mocked completions under `StageId = "implementation"` (such as `CrucibleContinuationLoopTests`, `CrucibleTransientRetryTests`, and `CrucibleAgentHarnessReviewFixesTests`) with this guard.

### 2.3 Cached Input Token & Prefill Duration Propagation (`AgentRunMetrics`, `ThinkingAndActivityTracingChatClient`, `CrucibleConversationCoordinator`, `InMemoryCrucibleConversationCoordinator`)
- Extend `AgentRunMetrics` (`src/NightCodeForge.Core/Domain/AgentRunResult.cs`) by appending `long PrefillDurationMs = 0` to the positional record (matching `long InferenceDurationMs = 0` and `CrucibleBenchmarkRunner.ComputeInputTokensPerSecond`, preserving source compatibility across callers and `ConstructorParameterCeilingTests` compliance) alongside `CachedInputTokens` and `InferenceDurationMs`.
- Update `ThinkingAndActivityTracingChatClient` (`NightCodeForge.Agents`) to:
  - Accumulate provider-reported cached input tokens by reading `UsageDetails.CachedInputTokenCount` **first** (populated by `Microsoft.Extensions.AI.OpenAI` from `InputTokenDetails.CachedTokenCount`, which is not placed in `UsageDetails.AdditionalCounts`), falling back to `UsageDetails.AdditionalCounts` (`cached_tokens` / `cache_read_input_tokens`) and raw streaming `AdditionalProperties["usage"]` (`prompt_tokens_details.cached_tokens`) when present (preserving `null` when no provider reports cached tokens — never synthesizing `0`).
  - Accumulate cumulative prefill duration across calls, preferring provider-reported prompt evaluation timing from `ChatResponse.AdditionalProperties["prompt_eval_duration"]` / `ChatResponseUpdate.AdditionalProperties["prompt_eval_duration"]` (exposed by `OllamaSharp` as `TimeSpan`, plus `ChatDoneResponseStream.PromptEvalDuration` nanoseconds in `RawRepresentation` — not in `UsageDetails`) and falling back on streaming calls to elapsed inference time up to the first non-empty content chunk (`TextContent`, `TextReasoningContent`, `FunctionCallContent`, non-empty `update.Text`, or tool-call deltas — ignoring empty, role-only, or usage-only metadata chunks), committing each call's prefill at call completion so final-chunk provider timing overrides provisional streaming time-to-first-content without altering `TotalInferenceDurationMs`.
- Propagate `CachedInputTokens` and `PrefillDurationMs` in `CrucibleAgentHarness.CurrentMetrics()`, `InMemoryCrucibleConversationCoordinator.SaveTranscriptAsync`, **and** `CrucibleConversationCoordinator.SaveTranscriptAsync` (removing the hardcoded `CachedInputTokens: 0` fallback synthesis when `GetSessionUsageAsync` returns `null`, and merging router vs tracing-client cached counts while preserving `null` when unreported).
- Note: [Step 12.47](../features/STEP_12_47_OPENAI_COMPATIBLE_CALL_PRICING_AND_CACHE_READ.md) builds on `ThinkingAndActivityTracingChatClient`'s cached-token accumulation and `CrucibleConversationCoordinator.SaveTranscriptAsync` once this step lands.

### 2.4 Automated Verification (`NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`)
- Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` covering:
  - Session-wide total interruption-nudge abort when tool-call passes oscillate with interrupted passes (preventing `MaxTurns` runaway loops while keeping legitimate >= 4-nudge tool-recovery sequences passing).
  - Turn-budget exhaustion precedence and reporting when `modelCallsUsed >= maxTurns` (and clean completion on the final tool-stripped `MaximumIterationsPerRequest` pass).
  - Single turn 1–2 narration-only continuation nudge on `Implementation` and `TaskReview`, plus verification that `CodeReviewAndFix` `Approve` with zero tool calls, read-only/triage sessions, and resumed sessions pass without nudging.
  - `CachedInputTokens` (`UsageDetails.CachedInputTokenCount`, `AdditionalCounts`, and streaming raw fallback) and `PrefillDurationMs` (`AdditionalProperties["prompt_eval_duration"]`, `ChatDoneResponseStream.PromptEvalDuration`, and streaming time-to-first-content fallback) accumulation and propagation across `ThinkingAndActivityTracingChatClient`, `CrucibleAgentHarness`, `CrucibleConversationCoordinator`, and `InMemoryCrucibleConversationCoordinator` (both when reported and when omitted).

---

## 3. Definition of Done (DoD) Checklist

- [x] Add session-wide total interruption-nudge cap (`MaxTotalTruncationNudges >= 5`) and turn-budget exhaustion precedence in `CrucibleAgentHarness` while preserving captured verdicts/interruptions and respecting the 10-parameter constructor cap.
- [x] Add stage-scoped turn 1–2 narration-only single continuation nudge for `Implementation` and `TaskReview` in `CrucibleAgentHarness` (explicitly exempting `CodeReviewAndFix`, read-only/triage, resumed, and budget-exhausted runs) and align affected existing unit tests.
- [x] Extend `AgentRunMetrics` with `long PrefillDurationMs = 0` and propagate provider-reported `CachedInputTokens` (`UsageDetails.CachedInputTokenCount` / `AdditionalCounts`) and prefill duration (`AdditionalProperties["prompt_eval_duration"]` / TTFC fallback) through `ThinkingAndActivityTracingChatClient`, `CrucibleAgentHarness`, `CrucibleConversationCoordinator`, and `InMemoryCrucibleConversationCoordinator`.
- [x] Add unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests`, pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and pass full `dotnet test`.
