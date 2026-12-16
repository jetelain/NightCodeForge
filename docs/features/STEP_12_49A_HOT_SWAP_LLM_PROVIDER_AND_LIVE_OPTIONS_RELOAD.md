# 🔄 Step 12.49A: Hot-Swap LLM Provider & Live Options Reload

> **Feature Implementation Step — Runtime Inference Provider Switching**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.25A: Configurable N-Worker LLM Inference Concurrency](../archive/phase-12/STEP_12_25A_CONCURRENT_INFERENCE_WORKERS_AND_MULTI_TASK_TELEMETRY.md) | [Step 12.25B: Multi-Worker Telemetry UI & Concurrency Settings](../archive/phase-12/STEP_12_25B_MULTI_WORKER_TELEMETRY_UI_AND_CONCURRENCY_SETTINGS.md) | [Step 12.31: Interactive Ideation Agent Coordinator](../archive/phase-12/STEP_12_31_INTERACTIVE_IDEATION_AGENT_COORDINATOR_AND_WARM_EXECUTION_CONTEXT.md) | [Step 12.49B: Hot-Change Concurrency & 3-Tier (L/M/S) Hangfire Inference Workers](STEP_12_49B_HOT_CONCURRENCY_AND_TIERED_LMS_HANGFIRE_WORKERS.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`, `tests/NightCodeForge.Web.Tests`  
> *Status:* Deferred (`v0.4+`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

NightCodeForge supports three LLM provider modes (`LlmProviderType`: `Ollama`, `OllamaRouter`, and `OpenAiCompatible`). Today, switching providers or updating the provider endpoint requires a full application restart for four structural reasons:

1. **Startup-Only DI Branching:** [`Program.cs`](../../src/NightCodeForge.Web/Program.cs) reads `LlmProviderOptions.ProviderType` once at startup and passes it to [`AddNightCodeForgeInference`](../../src/NightCodeForge.Infrastructure/InferenceServiceCollectionExtensions.cs) and [`AddNightCodeForgeAgents`](../../src/NightCodeForge.Agents/ServiceCollectionExtensions.cs), binding a single concrete implementation for each of the six provider-scoped abstractions.
2. **Frozen Options & Endpoint Snapshots:** Roughly fifteen consumers across `Agents`, `Infrastructure`, and `Web` inject static `IOptions<LlmProviderOptions>` or `IOptions<LlmEndpointOptions>`, or capture `HttpClient.BaseAddress`, `BaseUrl`, or `_llmOptions = llmOptions.Value` once in singleton/scoped constructors.
3. **Eager Startup Singleton `IChatClient`:** [`ServiceCollectionExtensions`](../../src/NightCodeForge.Agents/ServiceCollectionExtensions.cs) eagerly builds a singleton `IChatClient` via `ILlmChatClientFactory.CreateClient()` at startup (consumed by [`TranscriptDiagnosticService`](../../src/NightCodeForge.Agents/Transcripts/TranscriptDiagnosticService.cs)), locking that client to the startup provider and endpoint.
4. **Missing Reload Source on Fresh Installs:** [`HostConfigurationSources.AddUserConfiguration`](../../src/NightCodeForge.Infrastructure/Configuration/HostConfigurationSources.cs) skips registering a `JsonConfigurationSource` when `config/config.json` does not exist at startup. When a fresh installation first saves settings from `/settings`, `IOptionsMonitor` never fires a reload notification until the process restarts.

This step enables **restart-free hot-swapping of the active LLM provider (`Ollama` / `OllamaRouter` / `OpenAiCompatible`) and endpoint configuration** whenever all LLM inference queues are idle and empty.

---

## 2. Current Baseline & Architectural Inventory

Six provider-scoped interfaces are currently branched by `LlmProviderType` at startup:

| Abstraction | `Ollama` | `OllamaRouter` | `OpenAiCompatible` |
| :--- | :--- | :--- | :--- |
| `ILlmGatewayService` | [`OllamaGatewayService`](../../src/NightCodeForge.Infrastructure/Inference/OllamaGatewayService.cs) | [`OllamaRouterGatewayService`](../../src/NightCodeForge.Infrastructure/Inference/OllamaRouterGatewayService.cs) | [`OpenAiCompatibleGatewayService`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleGatewayService.cs) |
| `ILlmModelCatalogService` | [`OllamaModelCatalogService`](../../src/NightCodeForge.Infrastructure/Inference/OllamaModelCatalogService.cs) | [`OllamaRouterModelCatalogService`](../../src/NightCodeForge.Infrastructure/Inference/OllamaRouterModelCatalogService.cs) | [`OpenAiCompatibleModelCatalogService`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleModelCatalogService.cs) |
| `ILlmModelPreloadService` | [`OllamaModelPreloadService`](../../src/NightCodeForge.Infrastructure/Inference/OllamaModelPreloadService.cs) | [`OllamaRouterModelPreloadService`](../../src/NightCodeForge.Infrastructure/Inference/OllamaRouterModelPreloadService.cs) | [`NoOpModelPreloadService`](../../src/NightCodeForge.Infrastructure/Inference/NoOpModelPreloadService.cs) |
| `IDefaultModelSelector` | [`OllamaDefaultModelSelector`](../../src/NightCodeForge.Core/Inference/OllamaDefaultModelSelector.cs) | [`OllamaDefaultModelSelector`](../../src/NightCodeForge.Core/Inference/OllamaDefaultModelSelector.cs) | [`OpenAiDefaultModelSelector`](../../src/NightCodeForge.Core/Inference/OpenAiDefaultModelSelector.cs) |
| `ILlmCapabilityResolver` | [`OllamaCapabilityResolver`](../../src/NightCodeForge.Agents/Inference/OllamaCapabilityResolver.cs) | [`OllamaCapabilityResolver`](../../src/NightCodeForge.Agents/Inference/OllamaCapabilityResolver.cs) | [`OpenAiCapabilityResolver`](../../src/NightCodeForge.Agents/Inference/OpenAiCapabilityResolver.cs) |
| `ILlmChatClientFactory` | [`StandaloneOllamaChatClientFactory`](../../src/NightCodeForge.Agents/Inference/LlmChatClientFactories.cs) | [`OllamaRouterChatClientFactory`](../../src/NightCodeForge.Agents/Inference/LlmChatClientFactories.cs) | [`OpenAiCompatibleChatClientFactory`](../../src/NightCodeForge.Agents/Inference/OpenAiCompatibleChatClientFactory.cs) |

In addition, four stateful caches and warm-session stores hold provider- or endpoint-dependent state:
- [`LlmChatClientFactoryBase`](../../src/NightCodeForge.Agents/Inference/LlmChatClientFactories.cs) (`_clientCache`, already supporting `InvalidateClientCache()`).
- [`LlmContextWindowCache`](../../src/NightCodeForge.Infrastructure/Inference/LlmContextWindowCache.cs) (caches context window, thinking capability, and vision capability keyed only by model name).
- [`OpenAiModelAllowlistCache`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiModelAllowlistCache.cs) (caches discovered `/models` payloads).
- [`IdeationConversationCoordinator`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs) (`_sessions` warm `HarnessAgentSetup` cache holding bound `IChatClient` instances).

The existing `/settings` UI in [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor) and [`AgentProfilesTab.razor`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor) currently surfaces `"Restart required"` badges and toasts whenever `ProviderType` changes.

---

## 3. Required Behaviors & Constraints

### 3.1 Idle & Empty Inference Queue Precondition (Hot-Swap Gate)
1. **Strict Idle & Empty Gate:** Changing `ProviderType` or altering the active provider endpoint at runtime MUST only succeed when **zero LLM inference jobs are currently processing AND zero LLM inference jobs are enqueued** across all Hangfire LLM inference queues, and **zero autonomous tasks are active** in `IWorkerStateService`.
2. **Utility Queue Independence:** Background utility and Git maintenance jobs running on `NCF-Utility-Worker` (`default` queue) MUST NOT block an LLM provider or endpoint hot-swap.
3. **Fail-Fast Rejection:** If any LLM inference job is processing or enqueued, the hot-swap operation MUST fail fast with a dedicated domain exception / clear user-facing explanation (reporting the active/queued counts and instructing the user to wait or pause/drain the queue first) without mutating persisted or live provider state.
4. **Serialization of Swap Operations:** Concurrent hot-swap requests MUST be serialized with an explicit async mutual-exclusion guard so interleaved saves cannot partially apply options or corrupt cache invalidation.

### 3.2 Always-Reloadable User Configuration (`HostConfigurationSources`)
1. **Fresh-Install Reload Readiness:** [`HostConfigurationSources.AddUserConfiguration`](../../src/NightCodeForge.Infrastructure/Configuration/HostConfigurationSources.cs) MUST register the resilient reload-enabled JSON configuration source for `config/config.json` even when the file does not exist at startup (`Optional = true`, `ReloadOnChange = true`), so creating `config/config.json` via `/settings` (or external write) triggers `IOptionsMonitor<LlmProviderOptions>` change notifications immediately without restart.
2. **Fail-Open Startup & Resilient Hot-Edit Preservation:** Preserve existing startup fail-open semantics (invalid JSON at startup is logged/reported on `stderr` and ignored so factory defaults remain active) and resilient reload semantics (invalid edits made while running keep the previous valid in-memory configuration intact and log an error).

### 3.3 Dynamic Provider Dispatch & Live Options Reload
1. **Dynamic Routing Across All 6 Provider Interfaces:** Register all three provider implementations (`Ollama`, `OllamaRouter`, `OpenAiCompatible`) at startup and expose delegating routers for `ILlmGatewayService`, `ILlmModelCatalogService`, `ILlmModelPreloadService`, `IDefaultModelSelector`, `ILlmCapabilityResolver`, and `ILlmChatClientFactory` that dispatch each call to the implementation matching live `IOptionsMonitor<LlmProviderOptions>.CurrentValue.ProviderType`.
2. **Retire Startup Singleton `IChatClient`:** Remove the eagerly constructed startup singleton `IChatClient` registration in [`ServiceCollectionExtensions`](../../src/NightCodeForge.Agents/ServiceCollectionExtensions.cs) (clean break). Consumers such as [`TranscriptDiagnosticService`](../../src/NightCodeForge.Agents/Transcripts/TranscriptDiagnosticService.cs) MUST resolve an `IChatClient` per invocation through `ILlmChatClientFactory` so they automatically pick up the newly active provider and endpoint.
3. **Migrate Consumers to Live `IOptionsMonitor<LlmProviderOptions>`:**
   - Migrate all runtime consumers — including [`LlmChatClientFactoryBase`](../../src/NightCodeForge.Agents/Inference/LlmChatClientFactories.cs) and subclasses, [`OpenAiCompatibleChatClientFactory`](../../src/NightCodeForge.Agents/Inference/OpenAiCompatibleChatClientFactory.cs), [`HarnessAgentFactory`](../../src/NightCodeForge.Agents/Inference/HarnessAgentFactory.cs), [`OllamaCapabilityResolver`](../../src/NightCodeForge.Agents/Inference/OllamaCapabilityResolver.cs), [`OpenAiCapabilityResolver`](../../src/NightCodeForge.Agents/Inference/OpenAiCapabilityResolver.cs), [`OllamaGatewayServiceBase`](../../src/NightCodeForge.Infrastructure/Inference/OllamaGatewayServiceBase.cs) and subclasses, [`LlmModelCatalogServiceBase`](../../src/NightCodeForge.Infrastructure/Inference/LlmModelCatalogServiceBase.cs) and subclasses, [`OllamaModelPreloadService`](../../src/NightCodeForge.Infrastructure/Inference/OllamaModelPreloadService.cs), [`OllamaRouterModelPreloadService`](../../src/NightCodeForge.Infrastructure/Inference/OllamaRouterModelPreloadService.cs), [`OpenAiCompatibleGatewayService`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleGatewayService.cs), [`LlmConfigurationWriter`](../../src/NightCodeForge.Infrastructure/Configuration/LlmConfigurationWriter.cs), [`VisionCapabilityUiService`](../../src/NightCodeForge.Web/Services/VisionCapabilityUiService.cs), [`WorkerStateService`](../../src/NightCodeForge.Web/Services/WorkerStateService.cs), [`IdeationConversationCoordinator`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs), [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor), and [`AgentProfilesTab.razor`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor) — to read live `IOptionsMonitor<LlmProviderOptions>.CurrentValue` instead of constructor-captured `IOptions<...>.Value` snapshots.
   - Clean-break consolidation/retirement of duplicate [`LlmEndpointOptions`](../../src/NightCodeForge.Infrastructure/Inference/LlmEndpointOptions.cs) in favor of `LlmProviderOptions` is encouraged so endpoint, timeout, and default-model settings never drift across dual option bindings.
4. **Dynamic Endpoint Resolution on `HttpClient` Services:** Gateway, catalog, and preload services MUST resolve `EffectiveEndpoint` and request timeouts dynamically per call (using absolute request URIs or non-frozen endpoint helpers) rather than freezing `HttpClient.BaseAddress` or `BaseUrl` inside a singleton constructor.
5. **Constructor & Error-Handling Hygiene:** All refactored services MUST satisfy [AGENTS.md](../../AGENTS.md) rules (no optional constructor parameters, at most 10 constructor parameters, fail fast on missing required dependencies, zero silent `catch { }` blocks).

### 3.4 Cache Invalidation & Warm Ideation Session Eviction
1. **Chat Client Cache:** On any `LlmProviderOptions` change affecting `ProviderType`, `EffectiveEndpoint`, timeouts, or credentials, invalidate cached session-less clients via `InvalidateClientCache()` across all provider factories.
2. **Model Metadata Caches:** Clear [`LlmContextWindowCache`](../../src/NightCodeForge.Infrastructure/Inference/LlmContextWindowCache.cs) (or partition cache keys by `(ProviderType, EffectiveEndpoint, ModelName)`) and clear [`OpenAiModelAllowlistCache`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiModelAllowlistCache.cs) on provider/endpoint swap so context windows, thinking capabilities, vision capabilities, and allowlists from a previous provider never leak into the newly selected provider.
3. **Warm Ideation Sessions:** On provider or endpoint change, evict idle warm ideation sessions in [`IdeationConversationCoordinator`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs) so the next user turn rebuilds `HarnessAgentSetup` against the new provider without discarding persisted conversation history. If a warm session has an active turn in progress, do not corrupt its stream; mark it for rebuild before its next turn.

### 3.5 Settings UI & Agent Profile Consistency (`OllamaRouterGatewayCard.razor` & `AgentProfilesTab.razor`)
1. **Remove Restart Notices:** Remove the `"Restart required after saving to activate ..."` badge and restart-required toast paths for provider and endpoint changes in [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor).
2. **Hot-Swap Readiness Feedback:** Query and display whether LLM queues are idle/empty in Settings; when active or enqueued inference work prevents a swap, surface the blocking count and clear guidance to wait or pause/drain before switching.
3. **Immediate UI Refresh:** After saving a hot-swap, immediately reload live gateway status, resident models, available model catalog, and `AgentProfilesTab` model catalogs so the Settings UI reflects the newly active provider without a page or process restart.
4. **Cross-Provider Agent Profile Compatibility Warning:** Because persisted SQLite `AgentProfiles` store provider-specific model IDs (e.g., `Qwen3.8-27B:latest` vs. `anthropic/claude-sonnet-4`), detect when existing profiles reference models missing from the new provider's discovered/allowed catalog after a cross-family swap (`Ollama`/`OllamaRouter` ↔ `OpenAiCompatible`) and surface an actionable warning (with an optional 1-click reset/re-sync to the new provider's defaults).
5. **UI Architecture Hygiene:** Keep non-trivial validation, readiness checks, and profile reconciliation logic in dedicated helper/UI services rather than `.razor` `@code` blocks, and keep all styles in colocated `*.razor.css` files with zero inline `<style>` tags or static `style="..."` attributes per [AGENTS.md](../../AGENTS.md).

---

## 4. Deliverables & Testing Checklist

- [ ] **Configuration & Hot-Swap Gate (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Update [`HostConfigurationSources`](../../src/NightCodeForge.Infrastructure/Configuration/HostConfigurationSources.cs) so `config/config.json` hot-reloads via `IOptionsMonitor` even when absent at startup, while preserving fail-open startup and resilient reload behavior.
  - [ ] Introduce a dedicated hot-swap coordination service / gate that enforces mutual exclusion and rejects provider or endpoint swaps fail-fast when any Hangfire LLM inference job is processing or enqueued (ignoring `NCF-Utility-Worker` jobs on `default`).
  - [ ] Consolidate `LlmEndpointOptions` into `LlmProviderOptions` (or bind both consistently) and migrate `LlmConfigurationWriter` and infrastructure consumers to `IOptionsMonitor<LlmProviderOptions>`.
- [ ] **Dynamic Provider Routing & Endpoint Refresh (`NightCodeForge.Infrastructure` & `NightCodeForge.Agents`):**
  - [ ] Register `Ollama`, `OllamaRouter`, and `OpenAiCompatible` implementations under keyed DI and provide delegating routers for `ILlmGatewayService`, `ILlmModelCatalogService`, `ILlmModelPreloadService`, `IDefaultModelSelector`, `ILlmCapabilityResolver`, and `ILlmChatClientFactory`.
  - [ ] Remove the eager startup singleton `IChatClient` and update [`TranscriptDiagnosticService`](../../src/NightCodeForge.Agents/Transcripts/TranscriptDiagnosticService.cs) to resolve clients through `ILlmChatClientFactory`.
  - [ ] Refactor gateway, catalog, preload, capability, and agent factory services to resolve `EffectiveEndpoint` and `LlmProviderOptions` dynamically on each operation without freezing `BaseAddress` or options in constructors.
  - [ ] Wire `IOptionsMonitor<LlmProviderOptions>.OnChange` invalidation for `_clientCache`, `LlmContextWindowCache`, `OpenAiModelAllowlistCache`, and idle warm `IdeationConversationCoordinator` sessions.
- [ ] **Settings Web UI (`NightCodeForge.Web`):**
  - [ ] Remove restart-required badges/toasts for provider and endpoint changes in [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor), surface live queue-idle readiness, and immediately refresh gateway/catalog views after swap.
  - [ ] Detect stale cross-provider `AgentProfiles` model references after a provider family switch and surface actionable remediation in Settings (`AgentProfilesTab.razor` / `OllamaRouterGatewayCard.razor`), respecting [AGENTS.md](../../AGENTS.md) presentation separation and CSS hygiene rules.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Extend [`HostConfigurationSourcesTests`](../../tests/NightCodeForge.Infrastructure.Tests/Configuration/HostConfigurationSourcesTests.cs) to verify `IOptionsMonitor` reload triggers when `config/config.json` is created *after* startup while keeping invalid-JSON fail-open and resilient-reload coverage green.
  - [ ] Add unit/integration tests verifying dynamic routing across all 6 provider interfaces when `LlmProviderOptions.ProviderType` or `Endpoint` changes at runtime, endpoint updates without restarting `HttpClient` singletons, cache/warm-session eviction on swap, and fail-fast rejection when inference jobs are processing or enqueued (while allowing swaps when only `default` utility jobs are active).
  - [ ] Add bUnit component tests for `OllamaRouterGatewayCard` and `AgentProfilesTab` verifying hot-swap UI feedback, immediate catalog refresh, and cross-provider stale profile warnings.
  - [ ] Run fast tests during development (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) and the full test suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
