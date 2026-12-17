# 🧠 Step 11.95: OllamaRouter `num_ctx` Preservation, Standalone Ollama Caps & OpenAI-Compatible Endpoint/Allowlist/Reasoning Hardening

> **Bug Fix & LLM Provider Step (OllamaRouter Dynamic Context Preservation, Standalone Ollama Context Caps & Preload Parity, OpenAI-Compatible Base URL / Allowlist / Reasoning Hardening)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.1.0` (Priority 2 — High)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Reviewing `OllamaRouter`, Standalone `Ollama`, and `OpenAI-compatible` provider flows for mainstream `.NET` usage reveals four high-severity runtime issues and several provider-compatibility rough edges:
1. **Settings Save & Tier Handlers Defeat `OllamaRouter` Dynamic `num_ctx` Scaling:** Step `11.93` omits `options.num_ctx` for `OllamaRouter` when `AgentProfile.ContextWindowTokens` is `null` so OllamaRouter can scale context per node. However, saving profiles in `AgentProfilesTab` (`SynchronizeProfileForSave`, `NormalizeDifficultyOverridesForSave`, `ApplyDiscoveredContextWindowIfUnchanged`, `ApplyTierHarnessChange`, and `ApplyTierModelChange`) stamps the catalog's discovered `RecommendedContextWindow` (e.g., `131072` or `262144`) into `profile.ContextWindowTokens` and `DifficultyOverrides` with no UI mechanism to edit or reset it to `null` (and without `IsProfileDirty`/`DifficultyOverridesEqual` tracking `ContextWindowTokens`), pinning every subsequent OllamaRouter turn to fleet-max `num_ctx` and locking out smaller local workstation GPUs—while also persisting stale caps on Standalone `Ollama` profiles.
2. **Standalone `Ollama` Raw Architectural `*.context_length` OOMs, Preload Reloads & Cold-Start Auto-Select:** When a model has no Modelfile `num_ctx`, `OllamaShowParser` falls back to `model_info["*.context_length"]` (`131072`/`262144`/`1048576`) without distinguishing origin, `OllamaModelCatalogService` / `OllamaGatewayServiceBase` cache it, and `HarnessAgentFactory` injects that full architectural limit as `options.num_ctx` on Standalone Ollama—causing VRAM OOMs or CPU offloading on 8–24 GB GPUs. Separately, `OllamaModelPreloadService` omits `options.num_ctx` from its preload request (and `DeterministicBuildStage` / `IdeationConversationCoordinator` pass mismatched or null context intents relative to Standalone's cap, causing turn 1 to unload/reload the model), and `OllamaChatClientFactoryBase` lacks lazy catalog warmup when `DefaultModelId` is unset and Ollama starts after NightCodeForge.
3. **Bare OpenAI-Compatible Endpoints Fail With HTTP 404 & `_allowlistCache` Overrides `AllowedModels`:** Saving a bare OpenAI-compatible `Endpoint` (`http://localhost:1234`, `https://openrouter.ai`, `https://api.openai.com`) without clicking **Test Connection** first passes health/model probing (via `/v1/models` or `/api/v1/models`) and reports "Connected", yet `EndpointVerificationResult.ResolvedBaseUrl` is never persisted into `OpenAiCompatibleOptions.Endpoint` (before keyring/config save) or cached for `OpenAiCompatibleChatClientFactory`—resulting in `POST <bare>/chat/completions` HTTP 404 errors. Additionally, `OpenAiCompatibleChatClientFactory.TryResolveEffectiveModelId` and `OpenAiCompatibleGatewayService.ResolveContextWindowAsync` prioritize `_allowlistCache` over explicit `AllowedModels`, and neither `OnOpenAiOptionsChanged` nor `OllamaRouterGatewayCard.SaveSettingsAsync` clears `_allowlistCache` when `AllowedModels` changes, triggering `ModelNotAllowedException` during auto-selection.
4. **Reasoning/Temperature Mismatches, Tight Probe Timeouts & Stream Normalization Gaps:**
   - `ReasoningModelClassifier` includes `gpt-5-chat-latest` and `o1-mini`/`o1-preview` as `reasoning_effort`-capable (HTTP 400 on OpenAI; note `o1-mini`/`o1-preview` still reject `temperature`, whereas `gpt-5-chat-latest` accepts `temperature`); Anthropic extended-thinking models on OpenRouter receive Ideation's `temperature: 0.3f` alongside `Reasoning.Effort = High` (HTTP 400, because `ILlmCapabilityResolver.ShouldSuppressTemperature` lacks active-reasoning context); and `OpenAiAllowedModel.SupportsReasoning` is non-nullable `bool`, preventing explicit opt-out across `AllowedModelsTable.razor`, `OpenAiEndpointProbeService`, `OpenAiCapabilityResolver`, and Showcase services.
   - `OllamaCapabilityResolver.SupportsReasoning` falls back to `IsTemperatureRestrictedModelName` on a cold cache, and both `OllamaThinkingEffortMapper` and `OllamaCapabilityResolver.BuildReasoningProperties` send `think: false` for `ThinkingEffort.None` even on models whose `thinking.values` only allow string levels (`gpt-oss`).
   - Gateway readiness probes (`2.5s`–`3s`) time out intermittently on OpenRouter's ~2 MB `/api/v1/models` payload (and transient `OpenAiCompatibleGatewayService` instances lack shared short-lived caching), and `AgentProfilesTab` double-fetches `/models` such that a fast status timeout hides `ModelCatalogFilterBar` even when catalog loading succeeded.
   - Both `ReasoningNormalizationChatClient` and `TelemetryChatClient` still strip literal `<think>...</think>` text even when structured reasoning is active, and `TransientHttpErrorRetryHandler` can sleep up to 30 minutes on large `Retry-After` headers.

---

## 2. Required Behaviors & Constraints

### 2.1 Preserve `AgentProfile.ContextWindowTokens = null` by Default & Add Reset Control
- **Affected Files:**
  [`AgentProfileAcpPresentationHelper.cs`](../../src/NightCodeForge.Web/Services/AgentProfileAcpPresentationHelper.cs),
  [`AgentProfileSettingsPresentationHelper.cs`](../../src/NightCodeForge.Web/Services/AgentProfileSettingsPresentationHelper.cs),
  [`AgentProfilesTab.razor`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor),
  [`AgentProfilesTab.razor.css`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor.css),
  [`HarnessAgentFactory.cs`](../../src/NightCodeForge.Agents/Inference/HarnessAgentFactory.cs)
- **Requirements:**
  1. **Stop Auto-Stamping Across All Crucible Providers:** Stop auto-stamping discovered `RecommendedContextWindow` values into `AgentProfile.ContextWindowTokens` (or `DifficultyOverrides`) during profile Save normalization and tier harness/model selection handlers across all Crucible providers (`OllamaRouter`, Standalone `Ollama`, and `OpenAiCompatible`) so profiles do not persist stale caps that defeat `OllamaRouter` dynamic per-node scaling or Standalone `Ollama` runtime discovery.
  2. **Explicit Override & Reset Control (Baseline & Per-Tier):** Treat `AgentProfile.ContextWindowTokens` strictly as an optional user override (leaving `null` = Auto) and expose optional override editing plus a reset-to-Auto (`null`) control in the Agent Profiles UI for both baseline `ContextWindowTokens` and per-difficulty overrides so previously stamped values in either location can be cleared back to `null` (preserving UI/presentation separation and `AgentProfilesTab.razor.css` Layer 3 CSS hygiene with zero static inline `style=`). Update `IsProfileDirty` and `DifficultyOverridesEqual` so editing or resetting `ContextWindowTokens` marks the profile dirty and enables Save.

### 2.2 Cap Standalone `Ollama` Architectural `*.context_length`, Preload `num_ctx` & Lazy Warmup
- **Affected Files:**
  [`OllamaShowParser.cs`](../../src/NightCodeForge.Infrastructure/Inference/OllamaShowParser.cs),
  [`OllamaGatewayServiceBase.cs`](../../src/NightCodeForge.Infrastructure/Inference/OllamaGatewayServiceBase.cs),
  [`OllamaGatewayService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OllamaGatewayService.cs),
  [`OllamaModelCatalogService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OllamaModelCatalogService.cs),
  [`OllamaRouterModelCatalogService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OllamaRouterModelCatalogService.cs),
  [`HarnessAgentFactory.cs`](../../src/NightCodeForge.Agents/Inference/HarnessAgentFactory.cs),
  [`OllamaModelPreloadService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OllamaModelPreloadService.cs),
  [`DeterministicBuildStage.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicBuildStage.cs),
  [`IdeationConversationCoordinator.cs`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs),
  [`LlmChatClientFactories.cs`](../../src/NightCodeForge.Agents/Inference/LlmChatClientFactories.cs),
  [`ServiceCollectionExtensions.cs`](../../src/NightCodeForge.Agents/ServiceCollectionExtensions.cs)
- **Requirements:**
  1. **Distinguish Modelfile `num_ctx` from Architectural `*.context_length` (Standalone vs. `OllamaRouter`):** Update `OllamaShowParser` so explicit Modelfile `num_ctx` is distinguishable from raw architectural `model_info["*.context_length"]`. For Standalone `Ollama` (in both `OllamaGatewayService` and `OllamaModelCatalogService`, so catalog warmup does not poison `_contextWindowCache` with raw 128k–1M values), when no explicit profile or Modelfile `num_ctx` exists, cap `effectiveNumCtx` using the configured `LlmProviderOptions.ContextWindowTokens` ceiling (never exceeding `*.context_length`, and honoring live changes to `LlmProviderOptions.ContextWindowTokens`), while keeping `OllamaRouter` (`OllamaRouterGatewayService` and `OllamaRouterModelCatalogService`) uncapped.
  2. **Forward `num_ctx` & Ensure Turn-1 Preload Parity:** Include `options.num_ctx` in `OllamaModelPreloadService` preload payloads whenever `ContextIntentTokens > 0`, and ensure Standalone `Ollama` preload callers (`DeterministicBuildStage` when `profile.ContextWindowTokens` is `null` and `IdeationConversationCoordinator` whose `49152` default exceeds Standalone's default `32768` cap) align their preload context intent with Turn 1 effective `num_ctx` so turn 1 does not evict and reload the model.
  3. **Lazy Catalog Warmup for `Ollama` / `OllamaRouter`:** Add lazy catalog warmup and auto-model resolution fallback in `OllamaChatClientFactoryBase` (matching `OpenAiCompatibleChatClientFactory`) so if `DefaultModelId` is unset and Ollama/OllamaRouter starts after NightCodeForge, inference recovers automatically without requiring a restart. Group lazy warmup dependencies into a cohesive collaborator/dependencies wrapper (mirroring `OpenAiChatClientDependencies` / `OpenAiAllowlistWarmupCoordinator`) so `OllamaRouterChatClientFactory` stays within `AGENTS.md`'s 10-constructor-parameter limit, and register `IDefaultModelSelector` in `NightCodeForge.Agents` DI.

### 2.3 OpenAI-Compatible Bare Endpoint Resolution & Authoritative `AllowedModels` Precedence
- **Affected Files:**
  [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor),
  [`OpenAiCompatibleOptions.cs`](../../src/NightCodeForge.Core/Inference/OpenAiCompatibleOptions.cs),
  [`IOpenAiModelAllowlistCache.cs`](../../src/NightCodeForge.Core/Interfaces/IOpenAiModelAllowlistCache.cs),
  [`OpenAiModelAllowlistCache.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiModelAllowlistCache.cs),
  [`OpenAiEndpointProbeService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiEndpointProbeService.cs),
  [`OpenAiCompatibleModelCatalogService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleModelCatalogService.cs),
  [`OpenAiAllowlistWarmupCoordinator.cs`](../../src/NightCodeForge.Agents/Inference/OpenAiAllowlistWarmupCoordinator.cs),
  [`OpenAiCompatibleChatClientFactory.cs`](../../src/NightCodeForge.Agents/Inference/OpenAiCompatibleChatClientFactory.cs),
  [`OpenAiCompatibleGatewayService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleGatewayService.cs),
  [`OpenAiModelAllowlistValidator.cs`](../../src/NightCodeForge.Core/Inference/OpenAiModelAllowlistValidator.cs)
- **Requirements:**
  1. **Resolve & Persist Canonical `Endpoint` on Save and Cache Runtime `ResolvedBaseUrl`:** When saving OpenAI-compatible Gateway settings—even if the user did not click **Test Connection** first—probe bare endpoints **before** persisting the API key to the OS keyring and saving `config.json`, persisting the canonical resolved versioned `OpenAiCompatibleOptions.Endpoint` (e.g., `/v1` or `/api/v1`) when discovered so keyring storage, saved config, and inference share the same canonical URL. Additionally, for bare endpoints configured directly in `config/config.json` (or saved while the server was offline), cache the runtime-discovered `ResolvedBaseUrl` (cleared whenever `Endpoint` changes, and ensuring `OpenAiAllowlistWarmupCoordinator` still runs warmup for bare endpoints even when `AllowedModels` is non-empty) and use it consistently in `OpenAiCompatibleChatClientFactory`.
  2. **Authoritative `AllowedModels` Precedence & Cache Invalidation:** Update `OpenAiCompatibleChatClientFactory.TryResolveEffectiveModelId` and `OpenAiCompatibleGatewayService.ResolveContextWindowAsync` so non-empty `options.OpenAiCompatible.AllowedModels` strictly constrains auto-selection ahead of `_allowlistCache` (consistent with `OpenAiModelAllowlistValidator`), and invalidate `_allowlistCache` whenever `AllowedModels` changes in both `OpenAiCompatibleChatClientFactory.OnOpenAiOptionsChanged` (`IOptionsMonitor`) and `OllamaRouterGatewayCard.SaveSettingsAsync`.

### 2.4 Reasoning/Temperature Compatibility, Gateway Probe Resilience & Stream/Retry Guards
- **Affected Files:**
  [`ReasoningModelClassifier.cs`](../../src/NightCodeForge.Core/Inference/ReasoningModelClassifier.cs),
  [`OpenAiCapabilityResolver.cs`](../../src/NightCodeForge.Agents/Inference/OpenAiCapabilityResolver.cs),
  [`ILlmCapabilityResolver.cs`](../../src/NightCodeForge.Agents/Inference/ILlmCapabilityResolver.cs),
  [`HarnessAgentFactory.cs`](../../src/NightCodeForge.Agents/Inference/HarnessAgentFactory.cs),
  [`OpenAiCompatibleOptions.cs`](../../src/NightCodeForge.Core/Inference/OpenAiCompatibleOptions.cs),
  [`AllowedModelsTable.razor`](../../src/NightCodeForge.Web/Components/Settings/AllowedModelsTable.razor),
  [`AttachmentPresentationHelper.cs`](../../src/NightCodeForge.Web/Services/AttachmentPresentationHelper.cs),
  [`OpenAiEndpointProbeService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiEndpointProbeService.cs),
  [`ShowcaseLlmModelCatalogService.cs`](../../src/NightCodeForge.Infrastructure/Showcase/ShowcaseLlmModelCatalogService.cs),
  [`ShowcaseOpenAiEndpointProbeService.cs`](../../src/NightCodeForge.Infrastructure/Showcase/ShowcaseOpenAiEndpointProbeService.cs),
  [`ModelThinkingCapability.cs`](../../src/NightCodeForge.Core/Interfaces/ModelThinkingCapability.cs),
  [`OllamaCapabilityResolver.cs`](../../src/NightCodeForge.Agents/Inference/OllamaCapabilityResolver.cs),
  [`OllamaThinkingEffortMapper.cs`](../../src/NightCodeForge.Agents/Inference/OllamaThinkingEffortMapper.cs),
  [`OllamaShowParser.cs`](../../src/NightCodeForge.Infrastructure/Inference/OllamaShowParser.cs),
  [`GatewayReadinessUiService.cs`](../../src/NightCodeForge.Web/Services/GatewayReadinessUiService.cs),
  [`OpenAiCompatibleGatewayService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleGatewayService.cs),
  [`AgentProfilesTab.razor`](../../src/NightCodeForge.Web/Components/Settings/AgentProfilesTab.razor),
  [`TransientHttpErrorRetryHandler.cs`](../../src/NightCodeForge.Core/Resilience/TransientHttpErrorRetryHandler.cs),
  [`RetryPolicyOptions.cs`](../../src/NightCodeForge.Core/Resilience/RetryPolicyOptions.cs),
  [`ReasoningNormalizationChatClient.cs`](../../src/NightCodeForge.Agents/Inference/ReasoningNormalizationChatClient.cs),
  [`TelemetryChatClient.cs`](../../src/NightCodeForge.Agents/Inference/TelemetryChatClient.cs)
- **Requirements:**
  1. **Accurate Reasoning & Temperature Gating:** Exclude `gpt-5-chat-latest` (`gpt-5-chat*`) from **both** `reasoning_effort` injection and temperature restriction, and exclude `o1-mini`/`o1-preview` from `reasoning_effort` injection while **retaining** their temperature restriction. Suppress both profile `Temperature` and `request.DefaultTemperature` (Ideation `0.3f`) on Anthropic extended-thinking models (`anthropic/claude-*` / `claude-*`) **when extended thinking/reasoning is active** (updating `ILlmCapabilityResolver` / `HarnessAgentFactory` plumbing accordingly, while still allowing `temperature` when `ThinkingEffort == ThinkingEffort.None`). Change `OpenAiAllowedModel.SupportsReasoning` to nullable `bool?` (default `null` = Auto/Detect, `true` = Force On, `false` = Explicit Opt-Out), updating `AllowedModelsTable.razor` (tri-state selector matching `SupportsVision`), `AttachmentPresentationHelper`, `OpenAiEndpointProbeService.ApplyAllowedModelsFilter` (honoring explicit `false`), `OpenAiCapabilityResolver`, and Showcase services.
  2. **Ollama Thinking Capabilities & `think: false` Safety:** Align `OllamaCapabilityResolver.SupportsReasoning` cold-cache fallback with reasoning/thinking detection rather than `IsTemperatureRestrictedModelName`. Track whether `thinking.values` permits boolean `false` on `ModelThinkingCapability` (parsed in `OllamaShowParser`) and omit `think` for `ThinkingEffort.None` in **both** `OllamaThinkingEffortMapper` and `OllamaCapabilityResolver.BuildReasoningProperties` when `false` is not permitted (e.g., `gpt-oss`).
  3. **Gateway Readiness Caching & Single-Fetch UI Consistency:** Because `OpenAiCompatibleGatewayService` is registered as transient (`AddHttpClient`), back short-lived readiness/catalog caching with a shared singleton or `IMemoryCache` keyed by endpoint/options (invalidated on settings/secret save) alongside adequate probe timeouts for large `/models` responses (e.g., OpenRouter ~2 MB), and eliminate the redundant `AgentProfilesTab` double-fetch by deriving `_isOllamaOnline` from catalog success (`_availableModels.Count > 0`) so a short probe timeout never hides `ModelCatalogFilterBar` when catalog models loaded cleanly.
  4. **Literal `<think>` Preservation & Bounded `Retry-After`:** Preserve literal `<think>...</think>` text when structured reasoning is active in **both** `ReasoningNormalizationChatClient` (streaming—flushing any buffered partial `<th` prefix as literal text if structured reasoning begins mid-stream—and non-streaming) and `TelemetryChatClient`. Clamp `Retry-After` delays in `TransientHttpErrorRetryHandler` to a dedicated bounded per-attempt ceiling (e.g., `60s`, still bounded by remaining `MaxRetryDuration`), rather than clamping to `RetryPolicyOptions.MaxDelay` (so existing `12s`–`18s` `Retry-After` behavior is preserved while 30-minute sleeps are prevented).

---

## 3. Non-Goals / Out of Scope

- Changing OllamaRouter server-side VRAM eviction or cluster scheduling algorithms.
- Hot-swapping `ProviderType` at runtime without restarting the host (deferred to `v0.4+` under `12.49A/B`).

---

## 4. Verification & Acceptance Criteria

1. **Unit, Integration & Component Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Web.Tests`):**
   - [x] Verify saving Agent Profiles or switching tiers stops auto-stamping `ContextWindowTokens` across Crucible providers, UI reset-to-Auto clears both baseline and per-tier overrides back to `null` (updating dirty tracking), and `OllamaRouter` omits `options.num_ctx` at runtime when unset (updating legacy `Step125BDifficultyUiTests` expectations as needed).
   - [x] Verify Standalone `Ollama` caps raw architectural `*.context_length` to `LlmProviderOptions.ContextWindowTokens` in both `OllamaGatewayService` and `OllamaModelCatalogService` (leaving `OllamaRouter` uncapped), `OllamaModelPreloadService` / preload callers match Turn 1 `num_ctx`, and `OllamaChatClientFactoryBase` warms/resolves auto-models lazily within `AGENTS.md`'s constructor limit.
   - [x] Verify OpenAI-compatible Save probes bare endpoints before keyring/config persistence to store canonical `Endpoint`, caches runtime `ResolvedBaseUrl` for config-seeded bare endpoints, and enforces `AllowedModels` precedence over `_allowlistCache` with invalidation on `AllowedModels` changes in both `IOptionsMonitor` and Settings save.
   - [x] Verify `gpt-5-chat-latest` (non-reasoning + temperature-allowed) vs. `o1-mini`/`o1-preview` (non-reasoning + temperature-restricted), active-thinking Anthropic temperature suppression, tri-state `SupportsReasoning` opt-out, `gpt-oss` `ThinkingEffort.None` omission in both mapper and capability resolver, shared readiness caching + `AgentProfilesTab` single-fetch online state, structured-reasoning `<think>` preservation in both normalization and telemetry clients, and bounded per-attempt `Retry-After` clamping.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
