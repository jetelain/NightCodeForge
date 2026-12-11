# ☁️ Step 11.78: Cloud/OpenAI Defaults, Allowlist Warmup, Capabilities & 429 Fast-Fail

> **Bug Fix & Provider Hardening Step (Cloud / OpenAI-Compatible OOBE & Inference Reliability)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `C1`, `C2`, `C4`, `H9`, `L6`  
> *Target Release:* `v0.1.0` (Must Fix)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Installer`](../../src/NightCodeForge.Installer), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Brand-new mainstream users configuring **OpenRouter, OpenAI, DeepSeek, or other OpenAI-compatible cloud providers** (or skipping OOBE Step 4 / selecting Auto-select) currently hit immediate release-blocking failures:
1. **`C1` — Cold-Start `ModelNotAllowedException`:** OOBE Step 4 saves `DefaultModelId` and clears `OpenAiCompatible.AllowedModels` (`ClearForDynamicDiscovery`), causing `Program.cs` to skip catalog warmup on startup. `IOpenAiModelAllowlistCache` starts empty, and **Settings → Gateway** uses `IOpenAiEndpointProbeService` (which deliberately skips mutating the allowlist cache), so opening Ideation or running a task throws `ModelNotAllowedException` on restart or existing workspaces.
2. **`C2` — Developer-Local Defaults in Factory Shipping Config:** `src/NightCodeForge.Web/appsettings.json` ships `"ModelId": "Qwen4-35B-A3B:latest"` and `"ContextWindowTokens": 225280`, and `KnownDefaultModels.DefaultBaseline` also hardcodes `"Qwen4-35B-A3B:latest"`. Users who skip Step 4 or select Auto-select (`DefaultModelId: null`) silently inherit an author-local model and an oversized context window.
3. **`C4` — Broken Reasoning & Temperature Handling for Cloud Models:** `OpenAiCapabilityResolver` sets `AdditionalProperties["reasoning_effort"]` (ignored by `Microsoft.Extensions.AI.OpenAI`'s `OpenAIChatClient.ToOpenAIOptions`, silently dropping reasoning effort instead of populating `ChatOptions.Reasoning`), while `HarnessAgentFactory` omits `DefaultTemperature` only for `o1`/`o3`, causing HTTP 400 errors on `o4` (`o4-mini`) and `gpt-5` reasoning models in Ideation or with explicit profile temperatures.
4. **`H9` — 6–8 Minute Retry Hang on Quota/Billing 429s:** `TransientHttpErrorRetryHandler` inspects response bodies only on HTTP `500`/`503`, retrying HTTP `429` `insufficient_quota` / billing errors up to 20 times before failing.
5. **`L6` — Speculative `"gemini-4-argon"` Fallback:** `AgentProfile` hardcodes `"gemini-4-argon"` when `ExpertHarnessId == "acp"` and `ExpertModelId` is unset.

---

## 2. Required Behaviors & Constraints

### 2.1 Cold-Start & Runtime Allowlist Cache Warmup (`C1`)
- **Affected Files:** [`Program.cs`](../../src/NightCodeForge.Web/Program.cs), [`ILlmChatClientFactory.cs`](../../src/NightCodeForge.Agents/Inference/ILlmChatClientFactory.cs), [`OpenAiCompatibleChatClientFactory.cs`](../../src/NightCodeForge.Agents/Inference/OpenAiCompatibleChatClientFactory.cs), [`ServiceCollectionExtensions.cs`](../../src/NightCodeForge.Agents/ServiceCollectionExtensions.cs), [`HarnessAgentFactory.cs`](../../src/NightCodeForge.Agents/Inference/HarnessAgentFactory.cs), [`TranscriptBrowserService.cs`](../../src/NightCodeForge.Web/Services/TranscriptBrowserService.cs), [`OpenAiModelAllowlistValidator.cs`](../../src/NightCodeForge.Core/Inference/OpenAiModelAllowlistValidator.cs), [`OpenAiModelAllowlistCache.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiModelAllowlistCache.cs), [`OpenAiCallCostCalculator.cs`](../../src/NightCodeForge.Core/Inference/OpenAiCallCostCalculator.cs), [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor), [`OpenAiEndpointProbeService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiEndpointProbeService.cs), [`OpenAiProviderConfigurationService.cs`](../../src/NightCodeForge.Installer/Core/Services/OpenAiProviderConfigurationService.cs)
- **Requirements:**
  1. On Web startup, whenever `ProviderType == OpenAiCompatible` (and outside Showcase/Standby modes), warm `IOpenAiModelAllowlistCache` via catalog discovery **even when `DefaultModelId` is already populated**. Startup warmup must use a bounded timeout and log a clear warning (without crashing the web host) if the remote endpoint is temporarily unreachable.
  2. In `OpenAiCompatibleChatClientFactory`, if the allowlist cache is empty/unwarmed at chat-client creation/first-use time (e.g., transient network outage during startup), perform a **single-flight lazy catalog warmup** before running `OpenAiModelAllowlistValidator.ValidateModelAllowed` so valid dynamically discovered models do not fail with `ModelNotAllowedException`.
     - *Async & DI Lifetime Constraint:* `ILlmChatClientFactory.CreateClient` is currently synchronous and `OpenAiCompatibleChatClientFactory` is a **Singleton** (currently at 9/10 constructor parameters per `AGENTS.md`), whereas `ILlmModelCatalogService` uses transient `AddHttpClient<...>()`. Lazy warmup **must not** use sync-over-async (`.GetAwaiter().GetResult()`) or capture a transient `HttpClient` directly inside a singleton. Either expose an async warmup/creation path invoked by async callers (`HarnessAgentFactory`, `TranscriptBrowserService`) or perform lazy warmup inside an async delegating `IChatClient` wrapper resolving catalog services via `IServiceScopeFactory`. Place any new factory collaborator on `OpenAiChatClientDependencies` so `OpenAiCompatibleChatClientFactory` stays within the 10-parameter constructor limit.
  3. When a user tests or saves an `OpenAiCompatible` configuration in **Settings → Gateway** (`OllamaRouterGatewayCard.razor`), refresh `IOpenAiModelAllowlistCache` from the discovered catalog (fixing the gap where `IOpenAiEndpointProbeService` left the cache empty) **only when the active runtime provider is `OpenAiCompatible` and the probed/saved endpoint matches the active runtime `EffectiveEndpoint`**, so unsaved draft probes against different endpoints do not poison live inference caches while active-endpoint tests/saves populate pricing, vision, and reasoning capabilities immediately.

### 2.2 Eliminate Author-Local Model & Context Defaults (`C2`)
- **Affected Files:** [`appsettings.json`](../../src/NightCodeForge.Web/appsettings.json), [`KnownDefaultModels.cs`](../../src/NightCodeForge.Core/Domain/KnownDefaultModels.cs), [`LlmProviderOptions.cs`](../../src/NightCodeForge.Core/Inference/LlmProviderOptions.cs), [`ILlmProviderOptions.cs`](../../src/NightCodeForge.Core/Interfaces/ILlmProviderOptions.cs), [`OpenAiCompatibleOptions.cs`](../../src/NightCodeForge.Core/Inference/OpenAiCompatibleOptions.cs), [`CrucibleCompactionOptions.cs`](../../src/NightCodeForge.Agents/Compaction/CrucibleCompactionOptions.cs), [`LlmChatClientFactories.cs`](../../src/NightCodeForge.Agents/Inference/LlmChatClientFactories.cs), [`OllamaChatClientFactory.cs`](../../src/NightCodeForge.Agents/Inference/OllamaChatClientFactory.cs), [`OpenAiCompatibleGatewayService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleGatewayService.cs), [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs), [`Program.cs`](../../src/NightCodeForge.Web/Program.cs), [`AgentProfile.cs`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs), [`ShowcaseOverlayGenerator.cs`](../../src/NightCodeForge.Showcase.Cli/Snapshot/ShowcaseOverlayGenerator.cs), [`ShowcaseLifecycleCurator.cs`](../../src/NightCodeForge.Showcase.Cli/Snapshot/ShowcaseLifecycleCurator.cs)
- **Requirements:**
  1. Remove `"ModelId": "Qwen4-35B-A3B:latest"` and `"ContextWindowTokens": 225280` from shipping [`appsettings.json`](../../src/NightCodeForge.Web/appsettings.json). Ship with an empty/unset default model ID and align conservative fallback context-window defaults (such as `32768` across `appsettings.json` / `LlmProviderOptions.DefaultContextWindowTokens` / `OpenAiCompatibleOptions.DefaultDiscoveredContextTokens` / `CrucibleCompactionOptions.ContextWindowTokens`) used only when neither config nor discovery supplies a context limit.
  2. Remove `"Qwen4-35B-A3B:latest"` from `KnownDefaultModels.DefaultBaseline` and all runtime fallback references (`DefaultLlmProviderOptions`, factories, `OpenAiCompatibleGatewayService`, `WorkspaceProvisioningService`); move Showcase snapshot generation (`ShowcaseOverlayGenerator`, `ShowcaseLifecycleCurator`) to a dedicated showcase fixture model constant so no developer-private model tag leaks into runtime defaults.
  3. When `DefaultModelId` is unset/Auto-select and catalog discovery fails or returns no models, do not silently seed `AgentProfile` records with a synthetic non-existent model and do not crash DI startup on eager `IChatClient` resolution; leave model configuration visibly unconfigured/pending and fail fast with an actionable domain error on inference until a valid model is discovered or configured (per `AGENTS.md` no-synthetic-defaults policy).

### 2.3 OpenAI-Compatible Reasoning Effort & Temperature Gating (`C4`)
- **Affected Files:** [`OpenAiCapabilityResolver.cs`](../../src/NightCodeForge.Agents/Inference/OpenAiCapabilityResolver.cs), [`ILlmCapabilityResolver.cs`](../../src/NightCodeForge.Agents/Inference/ILlmCapabilityResolver.cs), [`OpenAiModelsResponseParser.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiModelsResponseParser.cs), [`OpenAiCompatibleOptions.cs`](../../src/NightCodeForge.Core/Inference/OpenAiCompatibleOptions.cs), [`HarnessAgentFactory.cs`](../../src/NightCodeForge.Agents/Inference/HarnessAgentFactory.cs), [`TelemetryChatClient.cs`](../../src/NightCodeForge.Agents/Inference/TelemetryChatClient.cs)
- **Requirements:**
  1. Populate `ChatOptions.Reasoning` (`ReasoningOptions.Effort`)—rather than relying on `AdditionalProperties["reasoning_effort"]`—so `Microsoft.Extensions.AI.OpenAI` serializes reasoning effort onto wire requests (retaining `"xhigh"` → `High` normalization for OpenAI, and leaving `BuildReasoningProperties` free of ignored `reasoning_effort` entries).
  2. Update `OpenAiModelsResponseParser` to detect token-matched `o4`, `gpt-5`, and `reasoner` (e.g., `deepseek-reasoner`) alongside `o1`/`o3`/`qwq` so `SupportsReasoning` is populated accurately even when `/v1/models` omits capability metadata. Gate `ChatOptions.Reasoning` strictly on model capability: emit reasoning effort **only** when the resolved model's `SupportsReasoning` is `true` (from `IOpenAiModelAllowlistCache`, explicit profile config, or the token-matched reasoning-family check). Never send reasoning effort to non-reasoning models (`gpt-4o`, `gpt-4.1`, `deepseek-chat`, etc.).
  3. Update `TelemetryChatClient` / logging to read reasoning effort from `ChatOptions.Reasoning?.Effort` **before** any `options?.AdditionalProperties == null` short-circuit (keeping telemetry accurate when `AdditionalProperties` is null).
  4. Broaden temperature suppression in `HarnessAgentFactory` (and `OpenAiCapabilityResolver` when building options) using token-boundary matching (not raw substring `.Contains(...)`) so `DefaultTemperature`—and any explicit `AgentProfile.Temperature` unless explicitly supported—is omitted for reasoning models (`SupportsReasoning == true`, or token-matched `o1`/`o3`/`o4`/`gpt-5`/`reasoner` families), preventing HTTP 400 rejections on `o4-mini` and `gpt-5`.

### 2.4 Fail Fast on Non-Retryable HTTP 429 Quota & Billing Errors (`H9`)
- **Affected Files:** [`TransientHttpErrorRetryHandler.cs`](../../src/NightCodeForge.Core/Resilience/TransientHttpErrorRetryHandler.cs), [`TransientErrorDetector.cs`](../../src/NightCodeForge.Core/Resilience/TransientErrorDetector.cs)
- **Requirements:**
  1. Extend non-retryable response-body inspection in `TransientHttpErrorRetryHandler` to HTTP `429 TooManyRequests` responses, inspecting up to a bounded diagnostic limit without throwing on arbitrarily large error payloads and preserving full response content readability for downstream callers (`OpenAIClient`).
  2. Detect non-transient billing/quota error payloads (such as `insufficient_quota`, `billing_hard_limit_reached`, `credit_balance`, `account_deactivated`, `quota_exceeded`, `exceeded your current quota`) and return immediately on attempt 1 without waiting through the 20-retry backoff loop.
  3. Standard transient rate-limit `429` responses (requests-per-minute / tokens-per-minute throttling without billing/quota exhaustion) must continue to honor `Retry-After` and the existing retry policy.

### 2.5 Remove Speculative `"gemini-4-argon"` Fallback (`L6`)
- **Affected Files:** [`AgentProfile.cs`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs), [`LlmProviderOptions.cs`](../../src/NightCodeForge.Core/Inference/LlmProviderOptions.cs), [`AgentProfilesTab.razor`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor), [`AcpHarnessCatalogService.cs`](../../src/NightCodeForge.Agents/Acp/AcpHarnessCatalogService.cs)
- **Requirements:**
  1. Remove the hardcoded `"gemini-4-argon"` fallback when `ExpertHarnessId == StandardHarnessIds.Acp` and `ExpertModelId` is unset; leave `ExpertModelId` unset (`null`/empty) unless explicitly configured by the user or catalog.
  2. Clean up `"gemini-4-argon"` placeholder/doc references in `AgentProfilesTab.razor` and `LlmProviderOptions.cs` (and verify/clean any speculative default in `AcpHarnessCatalogService.cs` if not backed by an actual discovered ACP catalog entry).

---

## 3. Non-Goals / Out of Scope

- Hot-swapping `IOptions<LlmProviderOptions>` without restart (tracked in [Step 11.84](STEP_11_84_GATEWAY_RESTART_UX_SIGNALR_RECOVERY_AND_ERROR_HYGIENE.md) and `12.49A`).
- Persisting per-call cloud spend in SQLite across crashes (tracked in [Step 11.87](STEP_11_87_SQLITE_PRAGMAS_HANGFIRE_STANDBY_AND_COST_PERSISTENCE.md)).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Web.Tests`):**
   - [x] `C1`: Verify startup warms `IOpenAiModelAllowlistCache` even when `DefaultModelId` is already set; verify async single-flight lazy warmup prevents `ModelNotAllowedException` without sync-over-async when cache starts empty; verify Settings → Gateway test/save populates the allowlist cache only for the active matching `OpenAiCompatible` endpoint.
   - [x] `C2`: Verify neither `appsettings.json` nor `KnownDefaultModels.DefaultBaseline` contains `"Qwen4-35B-A3B:latest"` or `225280`, Showcase fixtures use their own constant, and `Auto-select` with no discovered models does not seed synthetic author models or crash DI startup.
   - [x] `C4`: Verify `OpenAiModelsResponseParser` detects `o4`/`gpt-5`/`deepseek-reasoner`, `ChatOptions.Reasoning` is populated only when `SupportsReasoning == true` (omitted for `gpt-4o`/`gpt-4.1`/`deepseek-chat`), `TelemetryChatClient` resolves effort even when `AdditionalProperties == null`, and `Temperature` is omitted for `o1`/`o3`/`o4-mini`/`gpt-5` in Ideation and task execution.
   - [x] `H9`: Verify HTTP `429` with `insufficient_quota` returns on attempt 1 with preserved readable error content (including large payloads), while standard `429` rate limits still retry.
   - [x] `L6`: Verify `AgentProfile` ACP expert overrides and UI placeholders do not default to `"gemini-4-argon"`.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
   - [ ] Run full suite (including Acceptance/E2E) before tagging `v0.1.0`.
