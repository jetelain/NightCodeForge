# 💰 Step 12.47: OpenAI-Compatible Call Pricing & Cached Input Token Tracking

> **Phase 12 Implementation Step (Extend Features - Deep Integrations & Remote Experience)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Agents`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Installer`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Agents.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Installer.Tests`, `tests/NightCodeForge.Web.Tests` | *Status:* Completed

---

## 1. Executive Objective

Today, NightCodeForge only computes and records inference call costs when requests are routed through **OllamaRouter** (via `IOllamaRouterGatewayService.GetSessionUsageAsync`, which returns `RouterSessionUsage` with `Cost`, `ActualCloudCost`, and `CachedInputTokens`). When using `LlmProviderType.OpenAiCompatible` (OpenRouter, OpenAI, DeepSeek, vLLM, etc.), `OpenAiCompatibleGatewayService.GetSessionUsageAsync` returns `null`, leaving `Cost`, `ActualCloudCost`, and `CachedInputTokens` unpopulated on conversations, stage execution records, transcripts, and telemetry.

This step introduces **end-to-end call pricing and prompt-cache accounting for OpenAI-compatible endpoints**, including parsing `pricing.input_cache_read` from `/v1/models` responses (e.g., OpenRouter), capturing `CachedInputTokens` from OpenAI/OpenRouter usage payloads, and computing per-call and per-session USD costs deterministically.

Key Capabilities:
1. **Cache-Read Pricing Metadata (`input_cache_read`):**
   - Extend model discovery parsers (`OpenAiModelsResponseParser` and Installer's `OpenAiProviderConfigurationService`) and domain models (`AvailableModelInfo`, `OpenAiAllowedModel`, `OpenAiDiscoveredModel`) with `CachedInputCostPerMillion` (parsed from `pricing.input_cache_read` and normalized per million tokens), and preserve it in Web Settings (`AllowedModelsTable.razor` and `OllamaRouterGatewayCard.razor`).
2. **Runtime Cached Input Token & Provider-Cost Extraction:**
   - Building on [Step 11.74A](../fixes/STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md)'s `CachedInputTokenCount` / `AdditionalCounts` accumulation in `ThinkingAndActivityTracingChatClient`, centralize extraction of `cached_tokens` / `CachedInputTokenCount` and opportunistic provider-reported `usage.cost` across streaming and non-streaming calls in `OpenAiUsageMetadataExtractor`, consumed at the inference boundary in `TelemetryChatClient`.
3. **Deterministic Per-Call OpenAI-Compatible Cost Computation:**
   - Introduce a shared `IOpenAiCallCostCalculator` (in `NightCodeForge.Core.Inference`) that computes USD cost from `(promptTokens, cachedInputTokens, completionTokens)` and the resolved model's pricing (`PromptCostPerMillion`, `CachedInputCostPerMillion`, `CompletionCostPerMillion`), with opportunistic support for authoritative provider-reported `usage.cost` when surfaced (e.g., OpenRouter).
4. **Provider-Agnostic Session Usage & Gateway Integration (`IOpenAiSessionUsageStore`):**
   - Introduce `IOpenAiSessionUsageStore` / `OpenAiSessionUsageStore` (bounded, 24h sliding-TTL in-memory store in `NightCodeForge.Core.Inference`) wired into `TelemetryChatClient` (via `OpenAiCompatibleChatClientFactory` / `LlmChatClientFactoryBase`) and queried by `OpenAiCompatibleGatewayService.GetSessionUsageAsync(sessionId)`.
   - Because all Crucible primary calls, Ideation turns, and `PiStyleCrucibleCompactionStrategy` summarizer calls flow through session-bound `TelemetryChatClient` instances (with per-call `options.ModelId` respected, including distinct `SummarizerModelId`), `CrucibleConversationCoordinator`, `IdeationConversationCoordinator`, `CrucibleAgentHarness`, and `PiStyleCrucibleCompactionStrategy` remain **100% provider-agnostic** and consume `SessionUsageDelta.Compute(finalUsage, baselineUsage)` identically to OllamaRouter (while `TaskCostPresentationHelper.FormatCost` normalizes ISO codes like `"USD"` -> `"$"` and `"EUR"` -> `"€"`).

---

## 2. Pricing Metadata & `input_cache_read` Support

### 2.1 Domain & Configuration Models
Add `decimal? CachedInputCostPerMillion` (nullable, USD per 1M tokens, default `null`) to:
- [`AvailableModelInfo`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Interfaces/ILlmModelCatalogService.cs#L5-L55).
- [`OpenAiAllowedModel`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Inference/OpenAiCompatibleOptions.cs#L8-L51) (note: this file uses namespace `NightCodeForge.Agents.Inference`) as an optional manual override for cached input pricing per million tokens.
- [`OpenAiDiscoveredModel`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/Core/Models/InstallerModels.cs#L292-L300) (`NightCodeForge.Installer` is a standalone Native AOT project with no project reference to `NightCodeForge.Core`, so its model and parser are updated in parallel).

### 2.2 Parsing `pricing.input_cache_read` & Catalog Propagation
In [`OpenAiModelsResponseParser.TryParse`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/Inference/OpenAiModelsResponseParser.cs#L110-L124) and [`OpenAiProviderConfigurationService.TryParseModelsJson`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Installer/Core/Services/OpenAiProviderConfigurationService.cs#L521-L534):
- Inside the `pricing` JSON object, in addition to `"prompt"` and `"completion"`, read `"input_cache_read"` via `TryGetDecimalProperty` and normalize with `NormalizeCostPerMillion`.
- Harden `OpenAiModelsResponseParser.TryGetDecimalProperty` to guard against `double` values outside `[ (double)decimal.MinValue, (double)decimal.MaxValue ]` (or safe decimal bounds matching the Installer parser's overflow protection) before casting to `(decimal)`.
- In [`OpenAiEndpointProbeService`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/Inference/OpenAiEndpointProbeService.cs#L267-L484) (which `OpenAiCompatibleModelCatalogService` delegates to), propagate `CachedInputCostPerMillion` in **all three** `AvailableModelInfo` construction paths:
  1. `ApplyAllowedModelsFilter` matched branch (`#L450-L466`): `m.CachedInputCostPerMillion ?? matched.CachedInputCostPerMillion` (matching `PromptCostPerMillion` and `CompletionCostPerMillion`).
  2. `ApplyAllowedModelsFilter` unmatched `else` branch (`#L467-L480`): `m.CachedInputCostPerMillion`.
  3. `GetManualAllowedModels` (`#L267-L294`): `m.CachedInputCostPerMillion`.
- Propagate `CachedInputCostPerMillion` in parity `AvailableModelInfo` projections from `OpenAiAllowedModel` (`OpenAiCompatibleChatClientFactory`, `OpenAiCompatibleGatewayService`, `ShowcaseOpenAiEndpointProbeService`, `ShowcaseLlmModelCatalogService`) where applicable.

### 2.3 Web Settings UI (`AllowedModelsTable.razor` & `OllamaRouterGatewayCard.razor`)
In [`AllowedModelsTable.razor`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Settings/AllowedModelsTable.razor#L178-L309):
- Add an optional **Cache Read ($ / M tokens)** numeric input inside the existing `.amt-grid-pricing` container alongside Prompt and Completion (zero inline styles, per CSS architecture guardrails).
- Copy `CachedInputCostPerMillion` when opening an existing entry in `EditModel`.
- Reject `CachedInputCostPerMillion < 0` in `SaveCurrentEditAsync` alongside Prompt and Completion non-negative validation.

In [`OllamaRouterGatewayCard.razor`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor#L650-L661):
- Copy `CachedInputCostPerMillion = m.CachedInputCostPerMillion` when hydrating `_allowedModels` from `LlmProviderOptions.OpenAiCompatible.AllowedModels` so saving Settings never silently drops cached-input pricing overrides.

---

## 3. Runtime Token, Cache-Read & Cost Capture

### 3.1 Extracting `CachedInputTokens` & Provider Cost
OpenAI-compatible APIs (OpenAI, OpenRouter, DeepSeek) report cached prompt tokens in `usage.prompt_tokens_details.cached_tokens`. `Microsoft.Extensions.AI` 10.10.0 + `Microsoft.Extensions.AI.OpenAI` 10.11.0 surface this primarily via `UsageDetails.CachedInputTokenCount` (`long?`), and additional counts/properties may appear in `UsageDetails.AdditionalCounts`.
- Note that in OpenAI-compatible payloads, `prompt_tokens` (`InputTokenCount`) **includes** `cached_tokens`.
- Building on [Step 11.74A](../fixes/STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md)'s `CachedInputTokenCount` / `AdditionalCounts` accumulation in `ThinkingAndActivityTracingChatClient`, centralize cached-token and provider-reported `usage.cost` extraction in [`OpenAiUsageMetadataExtractor`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Inference/OpenAiUsageMetadataExtractor.cs) across both streaming and non-streaming responses:
  - **OpenAI SDK `usage.cost` extraction:** `OpenAIChatClient` leaves `ChatResponse.AdditionalProperties` and `ChatResponseUpdate.AdditionalProperties` as `null` and stores unknown JSON fields inside `"usage"` (such as OpenRouter's `"cost"`) in **`OpenAI.Chat.ChatTokenUsage.Patch`** (`[Experimental("SCME0001")]`, JSON path `"$.cost"`), accessible via `UsageContent.RawRepresentation as ChatTokenUsage`, `(ChatResponse.RawRepresentation as ChatCompletion)?.Usage`, or `(ChatResponseUpdate.RawRepresentation as StreamingChatCompletionUpdate)?.Usage`. Inspect `ChatTokenUsage.Patch` (with an `AdditionalProperties` fallback only for custom/non-OpenAI-SDK providers) and degrade cleanly when `"cost"` is absent.
  - **Targets:**
    - [`TelemetryChatClient`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Inference/TelemetryChatClient.cs) extracts cached prompt tokens and provider-reported `usage.cost` per inference call, computes per-call USD cost via `IOpenAiCallCostCalculator` (only when `ProviderType == LlmProviderType.OpenAiCompatible`), populates `LlmCallRecord.Cost` and `LlmCallRecord.CachedInputTokens` for live `/monitoring` telemetry, and records completed/usage-bearing calls into `IOpenAiSessionUsageStore` under `sessionId`.
    - [`ThinkingAndActivityTracingChatClient`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Inference/ThinkingAndActivityTracingChatClient.cs) delegates cached-token extraction to `OpenAiUsageMetadataExtractor` (with per-call clamping against each call's input tokens) so traced `TotalMeasuredCachedInputTokens` remains consistent without duplicating JSON parsing or carrying provider-specific billing logic.
- Clamp `cachedInputTokens` against total `promptTokens` per call so uncached tokens are never negative.

### 3.2 Cost Calculation (`IOpenAiCallCostCalculator`)
Create `IOpenAiCallCostCalculator` and `OpenAiCallCostCalculator` in `src/NightCodeForge.Core/Inference/` (`NightCodeForge.Core` already references `Microsoft.Extensions.Options` and owns `IOpenAiModelAllowlistCache` and `LlmProviderOptions`, requiring zero new package or project references), and register both `IOpenAiCallCostCalculator` and `IOpenAiSessionUsageStore` with `TryAddSingleton` in **both** [`InferenceServiceCollectionExtensions.AddNightCodeForgeInference`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/InferenceServiceCollectionExtensions.cs#L27-L63) and [`NightCodeForge.Agents/ServiceCollectionExtensions.AddNightCodeForgeAgents`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/ServiceCollectionExtensions.cs#L106-L109) (mirroring `IOpenAiModelAllowlistCache` so agents-only and gateway-only DI scopes resolve cleanly):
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

### 3.3 Gateway Session Usage Store, Currency Display & Telemetry Integration
- **Gateway Session Store (`IOpenAiSessionUsageStore` & `OpenAiCompatibleGatewayService`):**
  - Implement [`IOpenAiSessionUsageStore`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Inference/IOpenAiSessionUsageStore.cs) / [`OpenAiSessionUsageStore`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Inference/OpenAiSessionUsageStore.cs) as a thread-safe, bounded (`MaxTrackedSessions = 1024`), sliding-TTL (`24h` via `TimeProvider`) accumulator of per-session `OpenAiSessionCallUsage` (`InputTokens`, `CachedInputTokens`, `OutputTokens`, `ElapsedMs`, `CostUsd`).
  - Wire [`OpenAiCompatibleGatewayService.GetSessionUsageAsync`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleGatewayService.cs) to return `_sessionUsageStore.GetSessionUsage(sessionId)` as `RouterSessionUsage` (`Cost`, `ActualCloudCost`, `CachedInputTokens`, `Currency = TaskCostSummary.DefaultCurrency` `"$"` when any call was priced, or `null` when all recorded calls were unpriced).
  - Do **not** clear the store in `ReleaseSessionAffinityAsync`: emergency compaction in `CrucibleAgentHarness` releases affinity mid-stage before `SaveTranscriptAsync` captures final session usage; sliding TTL handles cleanup automatically without losing mid-stage usage.
- **Provider-Agnostic Coordinators & Compaction:**
  - `OpenAiCompatibleChatClientFactory` (via `OpenAiChatClientDependencies` and `LlmChatClientFactoryBase`) passes `ProviderType`, `IOpenAiCallCostCalculator`, and `IOpenAiSessionUsageStore` into `TelemetryChatClientSettings`, while Ollama / OllamaRouter factories leave `OpenAiSessionUsageStore` unset (`null`).
  - Because `CrucibleAgentHarness` (primary and `PiStyleCrucibleCompactionStrategy` summarizer calls via `HarnessAgentFactory`'s `baseClient`) and `IdeationConversationCoordinator` all route inference through session-bound `TelemetryChatClient` instances (`options.ModelId` overrides such as `SummarizerModelId` are priced per call automatically), `CrucibleConversationCoordinator`, `InMemoryCrucibleConversationCoordinator`, `CrucibleAgentHarness`, `PiStyleCrucibleCompactionStrategy`, and `IdeationConversationCoordinator` require **zero provider-specific billing code or dependencies** and consume `SessionUsageDelta.Compute(finalUsage, baselineUsage)` identically to OllamaRouter.
  - Cancelled streams that produced no output or server usage metadata do not record synthetic costs into `LlmCallRecord` or `IOpenAiSessionUsageStore`.
- **Currency Normalization (`TaskCostPresentationHelper` & `RouterSessionUsage`):**
  - Emit `Currency = TaskCostSummary.DefaultCurrency` (`"$"`, matching OllamaRouter and existing cost tests) in `OpenAiSessionUsageStore` — never emit literal `"USD"` into `TaskCostPresentationHelper.FormatCost`.
  - Also harden [`TaskCostPresentationHelper.FormatCost`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Web/Services/TaskCostPresentationHelper.cs#L153-L169) to normalize ISO currency codes (`"USD"` -> `"$"`, `"EUR"` -> `"€"`) so any persisted or showcase `"USD"` records render cleanly.
- **Per-Call Telemetry ([`LlmCallRecord`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Core/Workflow/OperationsTelemetryModels.cs#L17-L38) & [`TelemetryChatClient`](file:///c:/Users/Julien/source/repos/jetelain/NightCodeForge/src/NightCodeForge.Agents/Inference/TelemetryChatClient.cs)):**
  - Add `double? Cost = null` and `int? CachedInputTokens = null` to `LlmCallRecord` in `src/NightCodeForge.Core/Workflow/OperationsTelemetryModels.cs` so `/monitoring` (`LlmCallsHistoryTable.razor` and `InferenceInspectionModal.razor`) displays per-call cost and cache hits for OpenAI-compatible calls (zero static inline `style=` attributes per `CssArchitectureGuardrailTests`, guarding `Cost` with `double.IsFinite(callCost) && callCost >= 0`).
  - **Constructor Constraint (`AGENTS.md`):** Both `TelemetryChatClient` and `OpenAiCompatibleChatClientFactory` already sit near the 10-parameter hard cap; group cohesive telemetry parameters into `TelemetryChatClientSettings` and OpenAI factory dependencies into `OpenAiChatClientDependencies` so every service constructor remains `<= 10` parameters with zero optional parameters.

---

## 4. Cross-Step Coordination Note
- **[Step 11.74A](../fixes/STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md)** lands first and introduces upstream `CachedInputTokenCount` / `AdditionalCounts` accumulation in `ThinkingAndActivityTracingChatClient` as well as `CachedInputTokens` / `PrefillDurationMs` propagation in `CrucibleConversationCoordinator` and `InMemoryCrucibleConversationCoordinator`. Build on those extensions without duplicating cached-token counters or breaking `PrefillDurationMs`.
- **Step 12.48** (model capability metadata on `AvailableModelInfo`, `OpenAiDiscoveredModel`, `OpenAiModelsResponseParser`, `OpenAiEndpointProbeService`, and `OpenAiProviderConfigurationService`) is already completed and archived; keep default values on new record parameters and use named arguments at call sites to preserve clean positional compatibility.

---

## 5. Verification & Test Plan

- [x] **Infrastructure & Core Tests (`NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Core.Tests`):**
  - `OpenAiModelsResponseParserTests`: verify parsing `pricing.input_cache_read` (string, numeric, scientific notation, `"0"`, `"-1"` -> `null`, and out-of-range float `1e308` without `OverflowException`).
  - `OpenAiEndpointProbeServiceTests` (and catalog delegation): verify `CachedInputCostPerMillion` is preserved and overridden correctly across `ApplyAllowedModelsFilter` (matched and unmatched branches) and `GetManualAllowedModels`.
  - `OpenAiCallCostCalculatorTests`: verify uncached + cached + completion cost math, fallback to `PromptCostPerMillion` when `CachedInputCostPerMillion` is `null`, clamping when `cachedInputTokens > promptTokens`, live updates via `IOptionsMonitor<LlmProviderOptions>`, authoritative `providerReportedCostUsd` override, overflow-safe rate sanitization, and `null` return when unpriced.
  - `OpenAiSessionUsageStoreTests` & `OpenAiCompatibleGatewayServiceTests`: verify per-session call accumulation, unpriced vs priced/$0.00 accumulation, `SessionUsageDelta.Compute` deltas, sliding TTL expiration, bounded capacity eviction, and `OpenAiCompatibleGatewayService.GetSessionUsageAsync` delegation.
- [x] **Agent / Coordinator Tests (`NightCodeForge.Agents.Tests`):**
  - `ModelCallTracingTests` & `TelemetryChatClientTests`: verify extraction and per-call clamping of `CachedInputTokenCount` / `cached_tokens` and OpenAI SDK `ChatTokenUsage.Patch` (`"$.cost"`) across streaming and non-streaming calls, recording into `IOpenAiSessionUsageStore` only for `OpenAiCompatible` with a valid `SessionId`, and suppressing cost on cancelled empty streams.
  - `CrucibleConversationCoordinatorLifecycleTests` & `IdeationConversationCoordinatorTests`: verify end-to-end provider-agnostic flow (`TelemetryChatClient` -> `OpenAiSessionUsageStore` -> `OpenAiCompatibleGatewayService.GetSessionUsageAsync` -> `SessionUsageDelta.Compute`) populates `Cost`, `ActualCloudCost`, `CachedInputTokens`, `Currency = "$"` across primary calls, distinct `SummarizerModelId` compaction calls, and warm multi-turn `$0.00`/mixed turns, while non-OpenAI providers with `GetSessionUsageAsync == null` do **not** get billed with OpenAI pricing.
- [x] **Installer & Web Tests (`NightCodeForge.Installer.Tests`, `NightCodeForge.Web.Tests`):**
  - Verify `OpenAiProviderConfigurationService.TryParseModelsJson` extracts `CachedInputCostPerMillion` from `pricing.input_cache_read`.
  - Verify `AllowedModelsTable` binds, preserves on edit, and validates non-negative `CachedInputCostPerMillion`, and verify `OllamaRouterGatewayCard` settings hydration preserves `CachedInputCostPerMillion` without dropping it on save.
  - Verify `TaskCostPresentationHelper.FormatCost` renders `"$"` and normalizes `"USD"` -> `"$"` and `"EUR"` -> `"€"`.

---

## 6. Definition of Done (DoD) Checklist

- [x] Extend `AvailableModelInfo`, `OpenAiAllowedModel`, and `OpenAiDiscoveredModel` with `CachedInputCostPerMillion`, parse `pricing.input_cache_read` (with `MaxSafeDecimalDouble` overflow protection in `OpenAiModelsResponseParser.TryGetDecimalProperty`) in `OpenAiModelsResponseParser` and `OpenAiProviderConfigurationService`, and propagate `CachedInputCostPerMillion` across `OpenAiEndpointProbeService`, `OpenAiCompatibleChatClientFactory`, `OpenAiCompatibleGatewayService`, `ShowcaseOpenAiEndpointProbeService`, and `ShowcaseLlmModelCatalogService`.
- [x] Update Web Settings (`AllowedModelsTable.razor` Cache Read input, edit copy, and non-negative validation; `OllamaRouterGatewayCard.razor` hydration preservation) and harden `TaskCostPresentationHelper.FormatCost` to normalize ISO currency codes (`"USD"` -> `"$"`, `"EUR"` -> `"€"`).
- [x] Centralize cached-token and OpenAI SDK `ChatTokenUsage.Patch` (`"$.cost"`) extraction in `OpenAiUsageMetadataExtractor` (with `ThinkingAndActivityTracingChatClient` delegating cached-token extraction and per-call clamping).
- [x] Implement `IOpenAiCallCostCalculator` / `OpenAiCallCostCalculator` and `IOpenAiSessionUsageStore` / `OpenAiSessionUsageStore` (registered with `TryAddSingleton` in both `InferenceServiceCollectionExtensions` and `NightCodeForge.Agents.ServiceCollectionExtensions`), wire per-call cost capture and session accumulation into `TelemetryChatClient` (`TelemetryChatClientSettings`), `LlmChatClientFactoryBase`, and `OpenAiCompatibleChatClientFactory` (`OpenAiChatClientDependencies`), expose accumulated `RouterSessionUsage` via `OpenAiCompatibleGatewayService.GetSessionUsageAsync` so `CrucibleConversationCoordinator` and `IdeationConversationCoordinator` stay provider-agnostic, and surface per-call cost/cache hits in monitoring UI (`LlmCallsHistoryTable.razor`, `LlmCallsHistoryTable.razor.css`, `InferenceInspectionModal.razor`) within `<= 10` constructor parameter and CSS architecture guardrails.
- [x] All unit, integration, E2E, and Acceptance tests pass (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`: 7,897 passed, 0 failed; full suite across all 8 test projects including Playwright E2E and container Acceptance tests: 0 failures).
