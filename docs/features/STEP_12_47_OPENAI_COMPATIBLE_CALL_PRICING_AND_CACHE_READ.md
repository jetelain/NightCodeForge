# 💰 Step 12.47: OpenAI-Compatible Call Pricing & Cached Input Token Tracking

> **Phase 12 Implementation Step (Extend Features - Deep Integrations & Remote Experience)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Agents`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Installer`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Agents.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Installer.Tests`, `tests/NightCodeForge.Web.Tests` | *Status:* Planned

---

## 1. Executive Objective

Today, NightCodeForge only computes and records inference call costs when requests are routed through **OllamaRouter** (via `IOllamaRouterGatewayService.GetSessionUsageAsync`, which returns `RouterSessionUsage` with `Cost`, `ActualCloudCost`, and `CachedInputTokens`). When using `LlmProviderType.OpenAiCompatible` (OpenRouter, OpenAI, DeepSeek, vLLM, etc.), `OpenAiCompatibleGatewayService.GetSessionUsageAsync` returns `null`, leaving `Cost`, `ActualCloudCost`, and `CachedInputTokens` unpopulated on conversations, stage execution records, transcripts, and telemetry.

This step introduces **end-to-end call pricing and prompt-cache accounting for OpenAI-compatible endpoints**, including parsing `pricing.input_cache_read` from `/v1/models` responses (e.g., OpenRouter), capturing `CachedInputTokens` from OpenAI/OpenRouter usage payloads, and computing per-call and per-session USD costs deterministically.

Key Capabilities:
1. **Cache-Read Pricing Metadata (`input_cache_read`):**
   - Extend model discovery parsers (`OpenAiModelsResponseParser` and Installer's `OpenAiProviderConfigurationService`) and domain models (`AvailableModelInfo`, `OpenAiAllowedModel`, `OpenAiDiscoveredModel`) with `CachedInputCostPerMillion` (parsed from `pricing.input_cache_read` and normalized per million tokens).
2. **Runtime Cached Input Token Extraction:**
   - Capture `cached_tokens` / `CachedInputTokenCount` across both streaming and non-streaming calls in `CrucibleAgentHarness`, `ThinkingAndActivityTracingChatClient` (consumed by `IdeationConversationCoordinator`), and `TelemetryChatClient`.
3. **Deterministic OpenAI-Compatible Cost Computation:**
   - Introduce a shared `IOpenAiCallCostCalculator` (in `NightCodeForge.Core.Inference`) that computes USD cost from `(promptTokens, cachedInputTokens, completionTokens)` and the resolved model's pricing (`PromptCostPerMillion`, `CachedInputCostPerMillion`, `CompletionCostPerMillion`), with opportunistic support for authoritative provider-reported `usage.cost` when surfaced (e.g., OpenRouter).
4. **Session & Conversation Usage Integration:**
   - Populate `SessionUsageDelta` (`InputTokens`, `OutputTokens`, `CachedInputTokens`, `Cost`, `ActualCloudCost`, `Currency = "USD"`) for `LlmProviderType.OpenAiCompatible` runs in `CrucibleConversationCoordinator` and `IdeationConversationCoordinator` so existing `Conversation`, `StageExecutionRecord`, `AgentRunMetrics`, `TaskCostSummary`, and Web UI cost displays work identically to OllamaRouter.

---

## 2. Pricing Metadata & `input_cache_read` Support

### 2.1 Domain & Configuration Models
Add `decimal? CachedInputCostPerMillion` (nullable, USD per 1M tokens, default `null`) to:
- [`AvailableModelInfo`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Interfaces/ILlmModelCatalogService.cs#L5-L17).
- [`OpenAiAllowedModel`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Inference/OpenAiCompatibleOptions.cs#L8-L56) (note: this file uses namespace `NightCodeForge.Agents.Inference`) as an optional manual override for cached input pricing per million tokens.
- [`OpenAiDiscoveredModel`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/Core/Models/InstallerModels.cs#L292-L297) (`NightCodeForge.Installer` is a standalone Native AOT project with no project reference to `NightCodeForge.Core`, so its model and parser are updated in parallel).

### 2.2 Parsing `pricing.input_cache_read` & Catalog Propagation
In [`OpenAiModelsResponseParser.Parse`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/Inference/OpenAiModelsResponseParser.cs#L99-L113) and [`OpenAiProviderConfigurationService.TryParseModelsJson`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/Core/Services/OpenAiProviderConfigurationService.cs#L517-L530):
- Inside the `pricing` JSON object, in addition to `"prompt"` and `"completion"`, read `"input_cache_read"` via `TryGetDecimalProperty` and normalize with `NormalizeCostPerMillion`.
- Harden `OpenAiModelsResponseParser.TryGetDecimalProperty` to guard against `double` values outside `[ (double)decimal.MinValue, (double)decimal.MaxValue ]` before casting to `(decimal)` (matching the Installer parser's overflow protection).
- In [`OpenAiCompatibleModelCatalogService`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleModelCatalogService.cs#L319-L395), propagate `CachedInputCostPerMillion` in **all three** `AvailableModelInfo` construction paths:
  1. `ApplyAllowedModelsFilter` matched branch: `m.CachedInputCostPerMillion ?? matched.CachedInputCostPerMillion` (matching `PromptCostPerMillion` and `CompletionCostPerMillion`).
  2. `ApplyAllowedModelsFilter` unmatched `else` branch: `m.CachedInputCostPerMillion`.
  3. `GetManualAllowedModels`: `m.CachedInputCostPerMillion`.

### 2.3 Web Settings UI (`AllowedModelsTable.razor`)
In [`AllowedModelsTable.razor`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Settings/AllowedModelsTable.razor#L183-L296):
- Add an optional **Cache Read ($ / M tokens)** numeric input inside the existing `.amt-grid-pricing` container alongside Prompt and Completion (zero inline styles, per CSS architecture guardrails).
- Copy `CachedInputCostPerMillion` when opening an existing entry in `EditModel`.
- Reject `CachedInputCostPerMillion < 0` in `SaveCurrentEditAsync` alongside Prompt and Completion non-negative validation.

---

## 3. Runtime Token, Cache-Read & Cost Capture

### 3.1 Extracting `CachedInputTokens` & Provider Cost
OpenAI-compatible APIs (OpenAI, OpenRouter, DeepSeek) report cached prompt tokens in `usage.prompt_tokens_details.cached_tokens`. `Microsoft.Extensions.AI` 10.x surfaces this primarily via `UsageDetails.CachedInputTokenCount` (`long?`), and additional counts/properties may appear in `UsageDetails.AdditionalCounts` or `RawRepresentation` (`ChatResponse` / `ChatResponseUpdate` `AdditionalProperties`).
- Note that in OpenAI-compatible payloads, `prompt_tokens` (`InputTokenCount`) **includes** `cached_tokens`.
- Extract `cachedInputTokens` (and opportunistically check for provider-reported `usage.cost` on `AdditionalProperties` / raw `JsonElement` when present, falling back cleanly when not strongly typed on `OpenAI.Chat.ChatTokenUsage`) across both streaming and non-streaming responses in:
  - [`CrucibleAgentHarness`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Crucible/CrucibleAgentHarness.cs#L920-L945) (both `UsageContent` and `RawRepresentation` fallback).
  - [`ThinkingAndActivityTracingChatClient`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Inference/ThinkingAndActivityTracingChatClient.cs#L205-L324) (both `GetResponseAsync` and `GetStreamingResponseAsync`), exposing accumulated `TotalMeasuredCachedInputTokens` (and any captured provider-reported cost) alongside `TotalMeasuredInputTokens` and `TotalMeasuredOutputTokens` so `IdeationConversationCoordinator` consumes deltas consistently.
  - [`TelemetryChatClient`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Inference/TelemetryChatClient.cs) (for live `LlmCallRecord` telemetry).
- When compaction summarizer calls (`PiStyleCrucibleCompactionStrategy`) also contribute prompt tokens to a turn, clamp `cachedInputTokens` against total `promptTokens` so uncached tokens are never negative.

### 3.2 Cost Calculation (`IOpenAiCallCostCalculator`)
Create `IOpenAiCallCostCalculator` and `OpenAiCallCostCalculator` in `src/NightCodeForge.Core/Inference/`, and register them in [`InferenceServiceCollectionExtensions.AddNightCodeForgeInference`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/InferenceServiceCollectionExtensions.cs#L19-L52):
- **Dependencies:** Inject `IOptionsMonitor<LlmProviderOptions>` (not `IOptions<LlmProviderOptions>`) and `IOpenAiModelAllowlistCache` so live Settings updates to `AllowedModels` pricing take effect immediately without restart.
- **Inputs:** `modelId`, `promptTokens` (total input tokens), `cachedInputTokens`, `completionTokens`, and optional `providerReportedCostUsd` (e.g., if OpenRouter surfaces `usage.cost`).
- **Pricing Lookup:** Resolve model pricing in priority order:
  1. `OpenAiCompatibleOptions.AllowedModels` manual entry (matching `ModelId` case-insensitively).
  2. `IOpenAiModelAllowlistCache.TryGetModel(modelId, out var discovered)`.
- **Formula:**
  1. If `providerReportedCostUsd` is present and `>= 0`, use it directly as the authoritative cost.
  2. Otherwise, if `PromptCostPerMillion` or `CompletionCostPerMillion` is available:
     - `effectiveCachedTokens = Math.Clamp(cachedInputTokens, 0, Math.Max(0, promptTokens))`
     - `uncachedInputTokens = Math.Max(0, promptTokens) - effectiveCachedTokens`
     - `cacheReadRate = CachedInputCostPerMillion ?? PromptCostPerMillion ?? 0m` *(if `input_cache_read` is not published by the endpoint, cached tokens are billed at the standard prompt rate rather than silently zeroed)*
     - `costUsd = ((uncachedInputTokens * (PromptCostPerMillion ?? 0m)) + (effectiveCachedTokens * cacheReadRate) + (Math.Max(0, completionTokens) * (CompletionCostPerMillion ?? 0m))) / 1_000_000m`
  3. If neither pricing metadata nor `providerReportedCostUsd` exists, return `null` (do not fabricate synthetic zero costs).

### 3.3 Coordinator & Telemetry Integration
- **Provider Guard:** Only apply `IOpenAiCallCostCalculator` when `_llmGatewayService.ProviderType == LlmProviderType.OpenAiCompatible` so Standalone Ollama or timed-out OllamaRouter sessions (where `GetSessionUsageAsync` returns `null`) are never misclassified or billed as OpenAI-compatible.
- **Crucible Flow ([`CrucibleConversationCoordinator`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Crucible/CrucibleConversationCoordinator.cs#L19-L30) & [`InMemoryCrucibleConversationCoordinator`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Crucible/InMemoryCrucibleConversationCoordinator.cs#L149-L170)):**
  - Extend `CrucibleTranscriptRequest` with `CachedInputTokens`, optional `ProviderReportedCostUsd`, and effective model ID (defaulted compatibly for existing callers / `InMemoryCrucibleConversationCoordinator`).
  - In [`CrucibleConversationCoordinator.SaveTranscriptAsync`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Crucible/CrucibleConversationCoordinator.cs#L840-L887), when `_llmGatewayService.GetSessionUsageAsync` returns `null` and `ProviderType == LlmProviderType.OpenAiCompatible`, construct `SessionUsageDelta` using `PromptTokens`, `CompletionTokens`, `CachedInputTokens`, and computed `costUsd` (`Cost = (double?)costUsd`, `ActualCloudCost = (double?)costUsd`, `ElectricityCost = null`, `CloudSavings = null`, `Currency = costUsd.HasValue ? "USD" : null`).
  - **Invariant:** Assign `state.LastUsageDelta = usageDelta;` **after** fallback `SessionUsageDelta` construction/adjustment so `CrucibleAgentHarness.CurrentMetrics()` sees the computed `Cost`, `ActualCloudCost`, `CachedInputTokens`, and `Currency`.
- **Ideation Flow ([`IdeationConversationCoordinator`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs#L3230-L3325)):**
  - Update `CaptureAndPersistSessionUsageDeltaAsync` and all three call sites (normal completion around line 2268, cancellation around line 2422, and exception around line 2583) to pass the effective model ID, delta `CachedInputTokens` from `ThinkingAndActivityTracingChatClient`, and optional provider-reported cost, applying the `ProviderType == LlmProviderType.OpenAiCompatible` fallback cost calculation when `GetSessionUsageAsync` returns `null`.
- **Per-Call Telemetry ([`LlmCallRecord`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Workflow/OperationsTelemetryModels.cs#L17-L38) & [`TelemetryChatClient`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Inference/TelemetryChatClient.cs)):**
  - Optionally add `double? Cost = null` and `int? CachedInputTokens = null` to `LlmCallRecord` in `src/NightCodeForge.Core/Workflow/OperationsTelemetryModels.cs` so `/monitoring` displays per-call cost and cache hits for OpenAI-compatible calls.
  - **Constructor Constraint (`AGENTS.md`):** Both `TelemetryChatClient` and `OpenAiCompatibleChatClientFactory` already have 10 constructor parameters (the hard cap) and must not use optional service constructor parameters. If `TelemetryChatClient` computes per-call costs directly, group cohesive constructor parameters (e.g., timeouts/endpoint/session context or telemetry options) into a dedicated parameter object rather than adding an 11th constructor parameter.

---

## 4. Cross-Step Coordination Note
Steps **12.47** and **12.48** both extend `AvailableModelInfo`, `OpenAiDiscoveredModel`, `OpenAiModelsResponseParser`, `OpenAiCompatibleModelCatalogService`, and `OpenAiProviderConfigurationService`. Keep default values on new record parameters and use named arguments at call sites so either step can land independently without breaking positional construction.

---

## 5. Verification & Test Plan

- **Infrastructure & Core Tests (`NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Core.Tests`):**
  - `OpenAiModelsResponseParserTests`: verify parsing `pricing.input_cache_read` (string, numeric, scientific notation, `"0"`, `"-1"` -> `null`, and out-of-range float `1e308` without `OverflowException`).
  - `OpenAiCompatibleModelCatalogServiceTests`: verify `CachedInputCostPerMillion` is preserved and overridden correctly across `ApplyAllowedModelsFilter` (matched and unmatched branches) and `GetManualAllowedModels`.
  - `OpenAiCallCostCalculatorTests`: verify uncached + cached + completion cost math, fallback to `PromptCostPerMillion` when `CachedInputCostPerMillion` is `null`, clamping when `cachedInputTokens > promptTokens`, live updates via `IOptionsMonitor<LlmProviderOptions>`, authoritative `providerReportedCostUsd` override, and `null` return when unpriced.
- **Agent / Coordinator Tests (`NightCodeForge.Agents.Tests`):**
  - `ThinkingAndActivityTracingChatClientTests`: verify extraction and accumulation of `CachedInputTokenCount` / `cached_tokens` across streaming and non-streaming calls.
  - `CrucibleConversationCoordinatorTests` & `IdeationConversationCoordinatorTests`: verify `Cost`, `ActualCloudCost`, `CachedInputTokens`, `Currency = "USD"`, and `state.LastUsageDelta` are populated when `ProviderType == LlmProviderType.OpenAiCompatible` and `GetSessionUsageAsync` returns `null`, and verify non-OpenAI providers (Standalone Ollama / timed-out OllamaRouter) do **not** get billed with OpenAI pricing.
- **Installer & Web Tests (`NightCodeForge.Installer.Tests`, `NightCodeForge.Web.Tests`):**
  - Verify `OpenAiProviderConfigurationService.TryParseModelsJson` extracts `CachedInputCostPerMillion` from `pricing.input_cache_read`.
  - Verify `AllowedModelsTable` binds, preserves on edit, and validates non-negative `CachedInputCostPerMillion`.
