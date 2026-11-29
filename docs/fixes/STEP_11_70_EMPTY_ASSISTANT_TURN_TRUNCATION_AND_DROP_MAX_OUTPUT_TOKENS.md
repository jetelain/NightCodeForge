# 🛡️ Step 11.70: Detect Empty Assistant Turns & `FinishReason.Length` + Drop `MaxOutputTokens` Generation

> **Bug Fix, Crucible Resiliency & Inference Specification**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Ready for Implementation  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Installer`](../../src/NightCodeForge.Installer), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Benchmark.Cli`](../../src/NightCodeForge.Benchmark.Cli), and corresponding `tests/*.Tests`  
> *Related Steps:* [Step 11.49: Two-Phase Streaming Idle Watchdog, Output Token Cap & Timeout Diagnostics](../archive/phase-11/STEP_11_49_STREAMING_IDLE_WATCHDOG_OUTPUT_TOKEN_CAP_AND_TIMEOUT_DIAGNOSTICS.md)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a **specification**: it states required behaviors, architectural invariants, removal scope, and verification criteria rather than implementations. Specific helper signatures and code structure remain at the discretion of the implementer within these constraints.

---

## 1. Problem Statement & Observed Failure Mode

In the `v1-full` benchmark run targeting an OpenAI-compatible reasoning model (`particle-ai/particle-1:free` via OpenRouter, `thinking_effort: medium`), two instances (`serilog__serilog-1897` on turn 5 and `autofac__autofac-1424` on turn 49) silently exited mid-investigation with `AgentRunStatus.Completed` and an empty final assistant pass (`0` visible text, `0` tool calls).

### Verified Root-Cause Chain

1. **Unrequested Output Token Ceiling (`MaxOutputTokens`):**
   - `OpenAiCapabilityResolver` resolved a fallback `MaxOutputTokens = 8192` (`OpenAiAllowedModel.MaxOutputTokens` / `LlmProviderOptions.DefaultMaxOutputTokens`), which `Microsoft.Extensions.AI.OpenAI` forwards as `MaxOutputTokenCount` (`max_tokens` / `max_completion_tokens`) alongside `reasoning_effort: "medium"`.
   - On OpenAI-compatible reasoning models, `max_tokens` caps internal reasoning and visible output tokens combined. A deep-thinking turn exhausted all 8,192 tokens inside reasoning and stopped with `finish_reason: "length"` before emitting any visible text or tool calls.
2. **Unmapped Reasoning Deltas in `Microsoft.Extensions.AI.OpenAI`:**
   - `OpenAI.Chat.ChatClient.AsIChatClient()` does not map OpenRouter's `delta.reasoning` / `delta.reasoning_content` fields into `TextReasoningContent`.
   - Consequently, the final model pass produced zero `TextContent`, zero `FunctionCallContent`, and zero `TextReasoningContent`—yielding either a `UsageContent`-only streaming update or no substantive assistant items at all.
3. **Silent Pass-Through in History Persistence & Truncation Detection:**
   - `PerServiceCallChatHistoryPersistingChatClient` either appended a `UsageContent`-only assistant `ChatMessage` (on streaming passes when `assistantContents` contained `UsageContent`) or appended nothing at all (when zero `AIContent` items and empty text were returned).
   - `CrucibleAgentHarness` never inspected `FinishReason` (`ChatFinishReason.Length`), and evaluated `InterruptedGenerationDetector.IsTruncated(chatHistory.LastOrDefault(m => m.Role == ChatRole.Assistant))`:
     - When no message was appended, `LastOrDefault(...)` inspected the **previous** turn's `FunctionCallContent` message and returned `false`.
     - When a `UsageContent`-only message was appended (or no assistant message existed), `IsTruncated` returned `false` because both `text` and `TextReasoningContent` were empty (`if (string.IsNullOrWhiteSpace(text)) return !string.IsNullOrWhiteSpace(reasoning);`).
   - Additionally, on the non-streaming fallback path (`agent.RunAsync`), `Microsoft.Agents.AI.AgentResponse.ToAgentResponseUpdates()` only attaches `FinishReason` onto updates constructed from `AgentResponse.Messages`. When `AgentResponse.Messages` is empty and `Usage != null`, the resulting `UsageContent`-only `AgentResponseUpdate` has `FinishReason == null`, dropping `AgentResponse.FinishReason`.
   - As a result, the continuation-nudge loop exited cleanly and marked the stage `AgentRunStatus.Completed` with a stale summary from an earlier turn or the default fallback summary.

---

## 2. Fix 1: Detect Empty Assistant Turns & `ChatFinishReason.Length` in Crucible Execution

### 2.1 Core Behavioral Invariants

1. **Never Silently Complete on Empty Passes or `Length` Truncation:**
   - A Crucible pass MUST NEVER terminate as `AgentRunStatus.Completed` when its final model call stopped with `ChatFinishReason.Length` or produced no substantive assistant output (no non-whitespace `TextContent` and no `FunctionCallContent`).
2. **Observe `FinishReason` Across Both Streaming and Non-Streaming Paths:**
   - **Streaming (`agent.RunStreamingAsync`):** `CrucibleAgentHarness` MUST track `AgentResponseUpdate.FinishReason` across updates produced during the pass.
   - **Non-streaming (`agent.RunAsync`):** `CrucibleAgentHarness` MUST observe `AgentResponse.FinishReason` directly **after** iterating `response.ToAgentResponseUpdates()`, because `ToAgentResponseUpdates()` stamps `FinishReason` onto earlier message updates (including `Tool` result messages) and appends a `UsageContent` update with `FinishReason == null` when `AgentResponse.Messages` is empty.
   - **Multi-call pass isolation:** Within a single `HarnessAgent` pass (which may execute multiple LLM calls via `FunctionInvokingChatClient`), per-call tracking (`finalCallFinishReason` and final-call substantive-output flags) MUST reset whenever `FunctionResultContent` is processed so an earlier tool-call turn's `ChatFinishReason.ToolCalls` or `FunctionCallContent` never masks or bleeds into the final model call's evaluation.
   - **Retry and fallback isolation:** Per-pass `FinishReason` and substantive-output tracking MUST reset across transient stream retries, timeout-recovery compaction retries, and fallback from streaming to non-streaming. Additionally, `streamingFailed` MUST be scoped/reset per continuation-loop pass (not persisted across passes) so a non-streaming fallback on one pass does not cause a subsequent continuation pass to run both streaming and non-streaming.
3. **Distinguish Current Pass Output from Prior `chatHistory`:**
   - `CrucibleAgentHarness` MUST NOT misattribute an earlier turn's `ChatRole.Assistant` message (e.g., a prior `FunctionCallContent` message or earlier assistant text) as the output of an empty final pass.
   - Specifically, when the final model call in a pass produces zero substantive assistant output (whether zero `AIContent`, `UsageContent`-only, whitespace-only `TextContent`, or `TextReasoningContent`-only), the harness MUST recognize that the current pass ended empty/truncated—even if `chatHistory` was not appended for that final call.
4. **Trigger Continuation Nudge & Fail-Fast Circuit Breaker:**
   - Update `InterruptedGenerationDetector` and the continuation-nudge loop in `CrucibleAgentHarness` so that **both** of the following trigger the continuation-nudge path:
     - `finalFinishReason == ChatFinishReason.Length` (unless a tool call was successfully parsed and invoked cleanly on that turn without truncation; note that if `Length` occurred after earlier tool calls in the same pass and the final call emitted no substantive completion, it MUST nudge).
     - An empty assistant pass (no `FunctionCallContent` and no non-whitespace `TextContent`, including `UsageContent`-only, empty/whitespace text, `TextReasoningContent`-only, or missing assistant message for the final model call).
   - Preserve existing `sawToolCallInPass` semantics: if one or more tool calls were executed earlier in the same pass, `consecutiveTruncationNudges` resets to `0` before evaluating whether the pass's final model call was truncated or empty; if that final model call was empty or `ChatFinishReason.Length`, the loop MUST still increment `consecutiveTruncationNudges` (to `1`) and inject `TruncationContinuationPrompt` rather than exiting as `Completed`.
   - When `consecutiveTruncationNudges > MaxConsecutiveTruncationNudges` or `modelCallsUsed >= maxTurns`, fail fast (`AgentRunStatus.Failed`) with a clear diagnostic error message distinguishing truncation/empty-response exhaustion from turn-budget exhaustion.
   - Broadcast an `AgentActivityKind.Notice` and log a warning when injecting `TruncationContinuationPrompt`, noting whether the interruption was caused by `finish_reason: length`, an empty assistant pass, or mid-thought text truncation.
5. **History Hygiene Before Injecting `TruncationContinuationPrompt`:**
   - `PerServiceCallChatHistoryPersistingChatClient` MUST enforce empty/metadata-only omission symmetrically across **both** `GetResponseAsync` and `GetStreamingResponseAsync`: any `ChatRole.Assistant` message that has no meaningful content (no non-whitespace `TextContent`, no `FunctionCallContent`, no non-whitespace `TextReasoningContent`, and no other non-metadata content such as `DataContent` or `UriContent`, excluding `UsageContent`) MUST be omitted from persisted history, and `UsageContent` items MUST NOT be persisted into `chatHistory`.
   - `CrucibleAgentHarness.FlushTurnToHistory()` MUST NOT append a whitespace-only `ChatRole.Assistant` message to `chatHistory` when `accumulatedText` contains only whitespace and `accumulatedReasoning` is empty.
   - Before appending `TruncationContinuationPrompt` to `chatHistory` (and enqueueing it to `conversationState`), `CrucibleAgentHarness` MUST strip any trailing empty, whitespace-only, or `UsageContent`-only `ChatRole.Assistant` message so no malformed assistant turn remains in `chatHistory`.
   - Valid message-role alternation MUST be preserved for OpenAI-compatible and Ollama chat templates: if `chatHistory` already ends with a `ChatRole.User` message whose text matches `TruncationContinuationPrompt` (i.e., back-to-back empty passes where no assistant or tool turn was persisted in between), do **not** stack duplicate consecutive `TruncationContinuationPrompt` user messages in `chatHistory` or `conversationState` (still increment `consecutiveTruncationNudges`, log the warning, and broadcast the `AgentActivityKind.Notice` with the attempt counter).

### 2.2 `InterruptedGenerationDetector` Semantics

- `InterruptedGenerationDetector.IsTruncated(ChatMessage?)` MUST treat any non-null assistant message lacking both `FunctionCallContent` and non-whitespace visible `TextContent` (including empty `Contents`, whitespace-only `TextContent`, `UsageContent`-only, or `TextReasoningContent`-only) as truncated (`true`), while returning `false` for `null` (leaving pass-level missing-message detection to the pass-level evaluator).
- `InterruptedGenerationDetector.IsTruncated(string?)` MUST retain its existing behavior for raw string evaluation (`null`/whitespace returns `false`; dangling/unclosed markers return `true`).
- `CrucibleAgentHarness` MUST evaluate truncation at the pass level (via an explicit pass-level overload or helper combining `ChatMessage? lastAssistantMessage`, `ChatFinishReason? finishReason`, and `bool hasSubstantivePassOutput`) so that both `ChatFinishReason.Length` and an empty final pass (including when no assistant message was appended to `chatHistory`) trigger the continuation-nudge flow without breaking raw-text heuristics.

---

## 3. Fix 2: Drop `max_tokens` / `MaxOutputTokens` / `num_predict` Generation in All Cases (Clean Break)

### 3.1 Core Behavioral Invariants

1. **Zero Output Token Ceilings Sent to Any LLM Provider:**
   - NightCodeForge MUST NOT set `ChatOptions.MaxOutputTokens`, `HarnessAgentOptions.MaxOutputTokens`, OpenAI `max_tokens` / `max_completion_tokens`, or Ollama `options.num_predict` on any inference request across any harness, resolver, background service, or benchmark runner.
   - Inference providers (OpenRouter, vLLM, OpenAI, LM Studio, Ollama, OllamaRouter) will apply their native model output limits so reasoning models never exhaust a synthetic 8,192 / 16,384 token cap in internal thinking.
2. **Preserve Context Compaction Headroom Budgeting (Critical Distinction):**
   - Dropping output token caps on inference requests MUST NOT disable, weaken, or alter context window compaction budgeting.
   - `CrucibleCompactionOptions.ReserveTokens` (default `8,192`), `TriggerThresholdTokens = ContextWindowTokens - ReserveTokens`, `KeepRecentTokens`, `SafetyMarginTokens`, `MaxCompactedContextTokens`, `MaxSummarizerInputTokens`, and `ModelCapabilityResolver.BuildCompactionStrategy(...)` MUST remain intact.
   - Because `HarnessAgentFactory` always supplies an explicit `CompactionStrategy` (`PiStyleCrucibleCompactionStrategy`) on `HarnessAgentOptions`, leaving `HarnessAgentOptions.MaxOutputTokens = null` preserves compaction in `Microsoft.Agents.AI.HarnessAgent` while guaranteeing `HarnessAgent.BuildChatOptions` never populates `ChatOptions.MaxOutputTokens`.

### 3.2 Clean-Break Removal Scope Across the Codebase

Per `AGENTS.md` ("we are still in early development stage. Do not try to have backward compatibility"), perform a clean removal of `MaxOutputTokens` configuration, UI, persistence, and inference wiring across all audited components:

| Layer / Project | Component / Symbol | Required Change |
| :--- | :--- | :--- |
| **`NightCodeForge.Core`** | `AgentProfile` | Remove `MaxOutputTokens` property and its propagation in `ResolveForDifficulty` and `CloneWithExecutionSettings`. |
| **`NightCodeForge.Core`** | `DifficultyStageOverride` | Remove `MaxOutputTokens` property and its copy in `Clone()`. |
| **`NightCodeForge.Core`** | `LlmProviderOptions` | Remove `DefaultMaxOutputTokens` constant and `MaxOutputTokens` property; update the stale comment on `DefaultStreamIdleTimeoutMinutes` that references `16384 tokens`. |
| **`NightCodeForge.Core`** | `OpenAiAllowedModel` | Remove `MaxOutputTokens` property. |
| **`NightCodeForge.Core`** | `ModelCapabilityProfile` | Remove `MaxOutputTokens` property. |
| **`NightCodeForge.Agents`** | `OpenAiCapabilityResolver` | Remove `ResolveMaxOutputTokens` and stop setting `ChatOptions.MaxOutputTokens` in `CreateChatOptions`. |
| **`NightCodeForge.Agents`** | `OllamaCapabilityResolver` | Remove `ResolveMaxOutputTokens` and stop setting `ChatOptions.MaxOutputTokens` in `CreateChatOptions`. |
| **`NightCodeForge.Agents`** | `HarnessAgentFactory` | Remove `profile.MaxOutputTokens` override on `chatOptions` and stop setting `HarnessAgentOptions.MaxOutputTokens` (leave `null`). |
| **`NightCodeForge.Agents`** | `PiStyleCrucibleCompactionStrategy` | Remove `MaxOutputTokens` assignment from the summarizer's `ChatOptions` while keeping `ModelId`, `AdditionalProperties` (`think: false`, `reasoning_effort: "low"`), and input-side token budgeting (`_options.MaxSummarizerInputTokens`, `_options.ReserveTokens`) intact. |
| **`NightCodeForge.Agents`** | `TriageService` | Remove `MaxOutputTokens` copy in sanitized profile cloning. |
| **`NightCodeForge.Agents`** | `IdeationConversationCoordinator` | Remove `MaxOutputTokens` copy in effective profile cloning. |
| **`NightCodeForge.Agents`** | `ThinkingAndActivityTracingChatClient` | Retain the conditional `if (options.MaxOutputTokens.HasValue)` line in `DescribeOptions` as a passive diagnostic canary (emits nothing when `null`, immediately flags regressions if any caller ever sets it). |
| **`NightCodeForge.Infrastructure`** | `LlmConfigurationWriter` | Remove `MaxOutputTokens` normalization in `NormalizeAllowedModels`. |
| **`NightCodeForge.Infrastructure`** | `AppDbContext` & Migrations | Add `AppDbContext.DropAgentProfileMaxOutputTokensMigrationId` and a forward EF Core migration `DropAgentProfileMaxOutputTokens` dropping `MaxOutputTokens` from `AgentProfiles`, and update `AppDbContextModelSnapshot`. Keep historical `20261110074050_AddAgentProfileMaxOutputTokens` intact, and in `BaselineExistingPreMigrationDatabaseAsync` keep `AddAgentProfileMaxOutputTokensMigrationId` conditional on `pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens'` while **not** baselining `DropAgentProfileMaxOutputTokensMigrationId`. |
| **`NightCodeForge.Installer`** | `InstallerConstants` & `OpenAiProviderConfigurationService` | Remove `LlmOpenAiMaxOutputTokensKey`, `DefaultOpenAiMaxOutputTokens`, and stop writing `"MaxOutputTokens"` into generated `AllowedModels` JSON. |
| **`NightCodeForge.Web`** | `AllowedModelsTable.razor` & `.razor.css` | Remove the "Max Output" table column, the `#input-max-output` editor field, `MaxOutputTokens` initialization/validation, and the unused `.max-output-cell` CSS class (required by `CssArchitectureGuardrailTests`). |
| **`NightCodeForge.Web`** | `OllamaRouterGatewayCard.razor` | Remove `MaxOutputTokens` copy when cloning `_allowedModels`. |
| **`NightCodeForge.Web`** | `AgentProfileAcpPresentationHelper` | Remove `MaxOutputTokens` copies in `CloneGlobalProfileToWorkspace` and `SynchronizeProfileForSave`. |
| **`NightCodeForge.Web`** | `AgentProfileDifficultyMatrixHelper` | Remove `DifficultyMatrixCellModel.MaxOutputTokens` and its mappings in `BuildCell`, `ApplyCellToProfiles`, and `CopyArchitectToCoder`. |
| **`NightCodeForge.Benchmark.Cli`** | `BenchmarkModelCandidate`, `BenchmarkCandidateConfigLoader`, `CrucibleBenchmarkRunner` | Remove `MaxOutputTokens` from `BenchmarkModelCandidate`, `CandidateJsonEntry`, validation, mapping, and ephemeral `AgentProfile` construction. *(Note: `BenchmarkLlmJudge` already omits `MaxOutputTokens` on `ChatOptions`.)* |

---

## 4. Settled Design Decisions & Architectural Constraints

1. **EF Core / SQLite Column Removal & Pre-Migration Baseline Invariant (`AgentProfiles.MaxOutputTokens`):**
   - Keep the historical `20261110074050_AddAgentProfileMaxOutputTokens` migration intact and add a new forward migration (`DropAgentProfileMaxOutputTokens` with `AppDbContext.DropAgentProfileMaxOutputTokensMigrationId`) that drops `MaxOutputTokens` from `AgentProfiles`, updating `AppDbContextModelSnapshot` and `DatabaseMigrationTests`.
   - In `BaselineExistingPreMigrationDatabaseAsync`, keep the `AddAgentProfileMaxOutputTokensMigrationId` check conditional on `pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens'` and do **not** baseline `DropAgentProfileMaxOutputTokensMigrationId`:
     - Legacy databases that already have `MaxOutputTokens` record `AddAgentProfileMaxOutputTokens` as applied and execute only `DropAgentProfileMaxOutputTokens`.
     - Legacy pre-migration databases without `MaxOutputTokens` and post-11.70 `EnsureCreatedAsync` databases cleanly execute `AddAgentProfileMaxOutputTokens` followed by `DropAgentProfileMaxOutputTokens`.
2. **Ollama `num_predict` Omission:**
   - Verified via `OllamaSharp` decompilation (`AbstractionMapper.ToOllamaSharpChatRequest`): when `ChatOptions.MaxOutputTokens` is `null`, `RequestOptions.NumPredict` remains `null` and `num_predict` is omitted from the JSON payload.
   - Omit `num_predict` completely so Ollama uses its model default (typically unlimited/`-1` or Modelfile default), relying on `StreamIdleTimeoutMinutes` and `RequestTimeoutMinutes` watchdogs to catch runaway stalls.
3. **Non-Crucible Callers (`Compaction Summarizer`, `Ideation`, `Triage`, `BenchmarkLlmJudge`):**
   - **Compaction summarizer (`PiStyleCrucibleCompactionStrategy`):** Drop `MaxOutputTokens` from the summarizer's `ChatOptions`, relying on `think: false`, `reasoning_effort: "low"`, and concise summarization instructions rather than a hard token cap (avoiding `finish_reason: length` truncation when reasoning models act as summarizer).
   - **`IdeationConversationCoordinator`:** Only remove `MaxOutputTokens` profile copying; Ideation empty/`Length` continuation-nudge handling stays out of scope for Step 11.70 (tracked separately if needed).
   - **`BenchmarkLlmJudge`:** Already omits `MaxOutputTokens`; add a regression test assertion verifying `ChatOptions.MaxOutputTokens == null`.
4. **Message-Role Alternation on Consecutive Empty Passes:**
   - Strip any trailing empty, whitespace-only, or `UsageContent`-only `ChatRole.Assistant` message before injecting `TruncationContinuationPrompt`.
   - When `chatHistory` already ends with `ChatRole.User` containing `TruncationContinuationPrompt` (consecutive empty passes with no assistant/tool turn persisted in between), do not stack duplicate consecutive `TruncationContinuationPrompt` entries in `chatHistory` or `conversationState` (still increment `consecutiveTruncationNudges`, log the warning, and broadcast the notice).
5. **Legacy JSON Config Tolerance (`appsettings.json`, `config.json`, Benchmark Candidate Manifests):**
   - Rely on `System.Text.Json`'s default `UnmappedMemberHandling.Skip` (already active in `BenchmarkCandidateConfigLoader.ConfigJsonOptions`) and the .NET `IConfiguration` binder to silently ignore obsolete `"MaxOutputTokens"` / `"maxOutputTokens"` properties on read while never validating or emitting them.
6. **Passive Canary in `ThinkingAndActivityTracingChatClient.DescribeOptions`:**
   - Retain `if (options.MaxOutputTokens.HasValue) sb.AppendLine(...)` in `ThinkingAndActivityTracingChatClient.DescribeOptions` as a passive diagnostic canary so any regression setting `MaxOutputTokens` immediately surfaces in model-call traces.

---

## 5. Verification & Test Criteria

### 5.1 Fix 1 — Empty Turn & `ChatFinishReason.Length` Tests (`NightCodeForge.Agents.Tests`)
- **Streaming `ChatFinishReason.Length` with empty output:** Simulate an OpenRouter-style response returning only `UsageContent` (or zero `AIContent`) and `FinishReason = ChatFinishReason.Length`; verify `CrucibleAgentHarness` does **not** return `Completed`, injects `TruncationContinuationPrompt`, and either recovers on the next turn or fails after `MaxConsecutiveTruncationNudges`.
- **Non-streaming `ChatFinishReason.Length` with empty output:** Verify the `agent.RunAsync` fallback path observes `AgentResponse.FinishReason == ChatFinishReason.Length` even when `AgentResponse.Messages` is empty and `ToAgentResponseUpdates()` yields only a `UsageContent` update with `FinishReason == null`.
- **Empty pass after prior tool calls (silent-drop regression):** Simulate Turn N executing tool calls (`FunctionCallContent` + `FunctionResultContent`) followed in the same pass by a final model call that emits `0` text and `0` tool calls (with `FinishReason = ChatFinishReason.Length` or `ChatFinishReason.Stop`); verify `consecutiveTruncationNudges` resets on the tool call, then increments and nudges rather than inspecting the prior turn's `FunctionCallContent` and exiting as `Completed`.
- **Consecutive empty passes & alternation hygiene:** Simulate back-to-back empty passes and verify `chatHistory` / outbound requests do not stack duplicate consecutive `TruncationContinuationPrompt` user messages, whitespace-only assistant text is not persisted in `FlushTurnToHistory()`, `streamingFailed` resets per continuation pass, and the circuit breaker fails fast once `consecutiveTruncationNudges > MaxConsecutiveTruncationNudges`.
- **History hygiene:** Verify `PerServiceCallChatHistoryPersistingChatClient` does not persist `UsageContent`-only or empty assistant messages into `chatHistory` across both `GetResponseAsync` and `GetStreamingResponseAsync`, and that retry requests sent to the model contain no malformed/empty assistant messages.
- **Exhaustion & turn budget:** Verify `MaxConsecutiveTruncationNudges` exhaustion and `maxTurns` exhaustion both fail fast with `AgentRunStatus.Failed` and clear error messages.
- **`InterruptedGenerationDetector` unit tests:** Verify `IsTruncated(ChatMessage?)` returns `true` for `UsageContent`-only, empty/whitespace `TextContent`, and `TextReasoningContent`-only assistant messages, `false` when `FunctionCallContent` or complete `TextContent` is present, and `false` for `null`; verify pass-level evaluation triggers on `null` assistant message with `ChatFinishReason.Length` or missing substantive output.

### 5.2 Fix 2 — Drop `MaxOutputTokens` Tests
- **Capability resolvers (`OpenAiCapabilityResolverTests`, `OllamaCapabilityResolverTests`):** Verify `CreateChatOptions` leaves `ChatOptions.MaxOutputTokens == null` regardless of profile, model profile, allowlist, or provider config.
- **Factory & compaction (`HarnessAgentFactoryTests`, `PiStyleCrucibleCompactionStrategyTests`):** Verify `HarnessAgentOptions.MaxOutputTokens == null` and `ChatOptions.MaxOutputTokens == null`, while `PiStyleCrucibleCompactionStrategy` still configures `ReserveTokens` and `TriggerThresholdTokens = ContextWindowTokens - ReserveTokens` properly; verify summarizer `ChatOptions.MaxOutputTokens == null`.
- **Wire payload (`StreamingIdleWatchdogIntegrationTests`):** Remove `MaxOutputTokens = 16384` fixture initializers and replace `OutboundRequestBody_ContainsNumPredict_Ceiling` with a test using `OllamaCapabilityResolver.CreateChatOptions(...)` (with `MaxOutputTokens = null`) asserting the outbound Ollama JSON request body does **not** contain `num_predict`.
- **Benchmark judge & candidate loader (`BenchmarkVerifierAndJudgeTests`, `BenchmarkCandidateConfigLoaderTests`):** Verify `BenchmarkLlmJudge` sends `MaxOutputTokens == null` and candidate loading cleanly omits `MaxOutputTokens` while still loading legacy JSON manifests containing `"maxOutputTokens"` without throwing.
- **Database migrations (`DatabaseMigrationTests`):** Update expected migration counts (`14` $\to$ `15`), assert `AppDbContext.DropAgentProfileMaxOutputTokensMigrationId` is applied on both fresh and upgraded SQLite databases, confirm `EnsureDatabaseCreatedAndWalAsync_BaselinesExistingPreMigrationDatabase_WithoutError` passes, and verify `pragma_table_info('AgentProfiles')` no longer contains `MaxOutputTokens`.
- **Installer (`OpenAiProviderConfigurationServiceTests`):** Verify `WriteManualModels` does not emit `"MaxOutputTokens"` in generated `AllowedModels` JSON.
- **Web UI & config writer (`AllowedModelsTableTests`, `LlmConfigurationWriterTests`, `Step125BTaskDifficultyTests`, `CssArchitectureGuardrailTests`):** Update/remove tests asserting `MaxOutputTokens` UI fields, config emission, and difficulty override copying; verify CSS guardrails remain green with `.max-output-cell` removed.

### 5.3 Full Suite Verification
- During implementation: `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.
- Upon completion of implementation: full test run including E2E tests (`dotnet test`) per `AGENTS.md`.

---

## 6. Definition of Done (DoD) Checklist

- [ ] Track `FinishReason` across both streaming (`AgentResponseUpdate.FinishReason`) and non-streaming (`AgentResponse.FinishReason`) passes in `CrucibleAgentHarness`, scoped to the final model call of each pass.
- [ ] Detect empty assistant passes (zero substantive `TextContent` and zero `FunctionCallContent`) distinctly from prior `chatHistory` messages and trigger the continuation-nudge / fail-fast circuit-breaker flow in `CrucibleAgentHarness` and `InterruptedGenerationDetector`.
- [ ] Prevent `PerServiceCallChatHistoryPersistingChatClient` from persisting `UsageContent`-only / empty assistant messages and enforce clean chat history alternation before injecting `TruncationContinuationPrompt`.
- [ ] Remove `MaxOutputTokens` / `max_tokens` / `num_predict` generation and configuration across `Core`, `Agents`, `Infrastructure` (with forward EF Core migration), `Installer`, `Web`, and `Benchmark.Cli`, while keeping `CrucibleCompactionOptions.ReserveTokens` and `TriggerThresholdTokens` intact.
- [ ] Update and add unit/integration tests across all affected test assemblies covering Fix 1 and Fix 2.
- [ ] Verify all tests pass (including `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and full `dotnet test` with E2E tests).
