# 🛡️ Step 11.74A: Crucible Harness Loop Guards & Prefill/Cached-Token Telemetry

> **Parent Plan:** [docs/fixes/README.md](README.md)  
> **Target Branch:** `main` (runtime & telemetry only — zero `NightCodeForge.Benchmark.Cli` or `benchmarks/datasets/` changes)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** Proposed  
> **Target Projects:** `NightCodeForge.Core`, `NightCodeForge.Agents`, `NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`  
> **Follow-Up Step:** [Step 11.74](STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md) (`feat/bench` benchmark verifier, anti-cheat, telemetry persistence, and dataset fixes)  
> **Dependencies:** `CrucibleAgentHarness`, `InterruptedGenerationDetector`, `ThinkingAndActivityTracingChatClient`, `InMemoryCrucibleConversationCoordinator`, `AgentRunMetrics`  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

> [!NOTE]
> **Branch Scope (`main` Only):**
> This step covers all non-benchmark runtime, harness, and telemetry changes on `main`. Benchmark verifier scoring, anti-cheat precision, `results.json` persistence, and dataset curation are tracked separately in [Step 11.74](STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md) on `feat/bench` once this step is merged.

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
3. **Missing Upstream Cached-Token & Prefill Timing Telemetry (`AgentRunMetrics`, `ThinkingAndActivityTracingChatClient`, `InMemoryCrucibleConversationCoordinator`):**
   - `AgentRunMetrics` carries `CachedInputTokens` and combined `InferenceDurationMs`, but lacks prefill duration (`PrefillDurationMs`), preventing downstream consumers (including `OllamaRouter` calibration) from separating prefill throughput (`input_tokens_per_second`) from decode throughput.
   - `ThinkingAndActivityTracingChatClient` only tracks cumulative `TotalInferenceDurationMs` without separating prefill duration or accumulating provider-reported cached input tokens from `UsageDetails.AdditionalCounts`, and `InMemoryCrucibleConversationCoordinator.SaveTranscriptAsync` constructs `AgentRunMetrics` without propagating `CachedInputTokens` or prefill duration.

---

## 2. Required Behaviors & Constraints

### 2.1 Session-Wide Interruption Nudge Cap & Turn-Budget Distinction (`CrucibleAgentHarness`)
- Keep `MaxConsecutiveTruncationNudges = 3` for consecutive interrupted passes, and introduce a bounded session-wide total interruption-nudge cap (e.g., `MaxTotalTruncationNudges`) across the stage run so oscillating `tool call -> interrupted pass` cycles fail fast instead of burning the entire `MaxTurns` budget.
- Explicitly distinguish turn-budget exhaustion (`modelCallsUsed >= maxTurns` or hitting `MaximumIterationsPerRequest` on the final iteration) from mid-thought truncation so reaching the turn limit reports a clear turn-budget failure rather than misleading unexecuted-tool-call continuation diagnostics.
- Preserve any already-captured explicit stage verdict or interruption (`RequestChanges` / `HumanInterruptionException`), and do not discard valid completed terminal responses solely because trailing reasoning chunks were empty.

### 2.2 Turn 1–2 Narration-Only Continuation Guard (`CrucibleAgentHarness`)
- For tool-driven execution stages (`StandardStageIds.Implementation` and `StandardStageIds.TaskReview`), when the model attempts to terminate within turns 1–2 with plain assistant text, zero executed tool calls, and no `ask` / `request_changes` invocation, inject **at most one** bounded continuation nudge instructing the model to inspect the workspace and invoke its required stage tools before completing or failing cleanly.
- Explicitly **exempt** `StandardStageIds.CodeReviewAndFix` (where zero-tool-call `Approve` on an inline diff is valid) and read-only/triage sessions from this narration nudge.

### 2.3 Cached Input Token & Prefill Duration Propagation (`AgentRunMetrics`, `ThinkingAndActivityTracingChatClient`, `InMemoryCrucibleConversationCoordinator`)
- Extend `AgentRunMetrics` (`NightCodeForge.Core`) with an optional prefill duration property (`PrefillDurationMs`, defaulting to `0` or `null` to preserve source compatibility with existing callers) alongside `CachedInputTokens` and `InferenceDurationMs`.
- Update `ThinkingAndActivityTracingChatClient` (`NightCodeForge.Agents`) to:
  - Accumulate provider-reported cached input tokens from `UsageDetails.AdditionalCounts` when present (preserving `null` when no provider reports cached tokens — never synthesizing values).
  - Accumulate cumulative prefill duration across calls, preferring provider-reported prompt evaluation timing (such as Ollama `prompt_eval_duration` when exposed in usage metadata/properties) and falling back to time-to-first-content-chunk on streaming calls when provider prompt timing is unavailable, without altering `TotalInferenceDurationMs`.
- Propagate `CachedInputTokens` and `PrefillDurationMs` in both `CrucibleAgentHarness.CurrentMetrics()` and `InMemoryCrucibleConversationCoordinator.SaveTranscriptAsync` (keeping `null` / `0` when unreported).

### 2.4 Automated Verification (`NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`)
- Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` covering:
  - Session-wide total interruption-nudge abort when tool-call passes oscillate with interrupted passes (preventing `MaxTurns` runaway loops).
  - Clear turn-budget exhaustion reporting when `modelCallsUsed >= maxTurns`.
  - Single turn 1–2 narration-only continuation nudge on `Implementation` and `TaskReview`, plus verification that `CodeReviewAndFix` `Approve` with zero tool calls passes without nudging.
  - `CachedInputTokens` and `PrefillDurationMs` accumulation and propagation in `ThinkingAndActivityTracingChatClient`, `CrucibleAgentHarness`, and `InMemoryCrucibleConversationCoordinator` (both when reported and when omitted).

---

## 3. Definition of Done (DoD) Checklist

- [ ] Add session-wide total interruption-nudge cap and clear turn-budget exhaustion handling in `CrucibleAgentHarness` while preserving captured verdicts/interruptions.
- [ ] Add stage-scoped turn 1–2 narration-only single continuation nudge for `Implementation` and `TaskReview` in `CrucibleAgentHarness` (explicitly exempting `CodeReviewAndFix` and triage).
- [ ] Extend `AgentRunMetrics` with optional `PrefillDurationMs` and propagate provider-reported `CachedInputTokens` and prefill duration through `ThinkingAndActivityTracingChatClient`, `CrucibleAgentHarness`, and `InMemoryCrucibleConversationCoordinator`.
- [ ] Add unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests`, pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and pass full `dotnet test`.
