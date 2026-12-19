# 🧠 Step 12.57: Migrate Reasoning Normalization, Capability Parsing & OpenAI Metadata Extractors to `Pmad.AI` & `Pmad.AI.OpenAI`

> **Feature Implementation Step — Deduplicate Reasoning Middleware, Model Classifiers, Ollama Show Parsing & OpenAI Metadata Extractors onto Shared `Pmad.AI` Packages**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite / Related Steps:* [Step 12.27: Dynamic Ollama & OllamaRouter Thinking Effort Discovery & Mapping](../archive/phase-12/STEP_12_27_DYNAMIC_OLLAMA_THINKING_EFFORT_MAPPING.md) | [Step 11.93: Ollama Context Discovery, OpenAI-Compatible Reasoning Streams & Provider Hardening](../archive/phase-11/STEP_11_93_OLLAMA_CONTEXT_DISCOVERY_REASONING_STREAMS_AND_PROVIDER_HARDENING.md) | [Step 11.95: OllamaRouter `num_ctx` Preservation, Standalone Ollama Caps & OpenAI-Compatible Hardening](../fixes/STEP_11_95_OLLAMAROUTER_NUM_CTX_STANDALONE_CAPS_AND_OPENAI_PROVIDER_HARDENING.md) | [Step 12.56: Migrate Multimodal Vision Pipeline to `Pmad.AI.Vision` & `Pmad.AI.Vision.ImageSharp`](STEP_12_56_PMAD_AI_MULTIMODAL_VISION_MIGRATION.md)  
> *External Prerequisite:* `Pmad.AI` `0.0.8` (`Pmad.AI.Reasoning` namespace) and `Pmad.AI.OpenAI` `0.0.8` NuGet packages.  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Benchmark.Cli`](../../src/NightCodeForge.Benchmark.Cli), [`src/NightCodeForge.Showcase.Cli`](../../src/NightCodeForge.Showcase.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.1.0` Pre-Release Polish — Ready; `Pmad.AI` `0.0.8`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Motivation

Across [Step 12.27](../archive/phase-12/STEP_12_27_DYNAMIC_OLLAMA_THINKING_EFFORT_MAPPING.md), [Step 11.93](../archive/phase-11/STEP_11_93_OLLAMA_CONTEXT_DISCOVERY_REASONING_STREAMS_AND_PROVIDER_HARDENING.md), and [Step 11.95](../fixes/STEP_11_95_OLLAMAROUTER_NUM_CTX_STANDALONE_CAPS_AND_OPENAI_PROVIDER_HARDENING.md), NightCodeForge battle-tested a set of provider-hardening and reasoning primitives:
- Token-boundary reasoning & temperature-restriction classification (`ReasoningModelClassifier`: excluding `gpt-5-chat*` and `o1-mini`/`o1-preview` from reasoning effort, suppressing `temperature` on `o1`/`o3`/`o4`/`gpt-5` and active-thinking Anthropic Claude models).
- Ollama `POST /api/show` parsing (`OllamaShowParser` + `ModelThinkingCapability` with `AllowsBooleanFalse` for `gpt-oss` and separate `ExplicitNumCtx` vs. architectural `*.context_length`) and canonical rank mapping (`OllamaThinkingEffortMapper`).
- Streaming & non-streaming reasoning normalization (`ReasoningNormalizationChatClient` + `ThinkTagStreamParser` with `delta.reasoning`/`message.reasoning`/`reasoning_content` `JsonPatch` extraction, deduplication against `Microsoft.Extensions.AI.OpenAI`, and literal `<think>` preservation once structured reasoning is active).
- OpenAI SDK `ChatTokenUsage.Patch` / JSON usage metadata extraction (`OpenAiUsageMetadataExtractor`: cached input tokens, input/output counts, and provider-reported USD call costs `$.cost`).

Those reusable building blocks are now shipped in **`Pmad.AI` `0.0.8`** (`Pmad.AI.Reasoning` namespace — MIT, Native AOT-safe, zero vendor SDK dependencies) and **`Pmad.AI.OpenAI` `0.0.8`** (`OpenAiReasoningExtractor`, `OpenAiUsageMetadataExtractor`, `UseOpenAiReasoningNormalization`, `UseOpenAiReasoningOptions`) so NightCodeForge and sibling applications (such as `ComicGenCLI`) share one tested implementation instead of maintaining divergent copies.

This step retires NightCodeForge's duplicated local reasoning and OpenAI metadata plumbing and switches NightCodeForge onto `Pmad.AI` (`Pmad.AI.Reasoning`) and `Pmad.AI.OpenAI` while preserving every NightCodeForge provider, telemetry, compaction, and UI invariant.

---

## 2. Required Behaviors & Migration Scope

### 2.1 Package Upgrade & Layer Dependency Hygiene
1. **Upgrade `Pmad.AI` & Reference `Pmad.AI.OpenAI`:**
   - Upgrade `Pmad.AI` to **`0.0.8`** (which ships `Pmad.AI.Reasoning` and `Pmad.AI.Vision`) and add **`Pmad.AI.OpenAI` `0.0.8`** in [`NightCodeForge.Agents.csproj`](../../src/NightCodeForge.Agents/NightCodeForge.Agents.csproj) (`Pmad.AI.OpenAI` targets `OpenAI >= 2.12.0`; NightCodeForge's `Microsoft.Extensions.AI.OpenAI` `10.11.0` resolves `OpenAI 2.14.0` with zero NuGet downgrade warnings).
2. **Clean Layer Boundaries (Aligned with [Step 12.56](STEP_12_56_PMAD_AI_MULTIMODAL_VISION_MIGRATION.md)):**
   - Reference **`Pmad.AI` `0.0.8`** (pure `Microsoft.Extensions.AI` abstractions, zero vendor SDK dependencies) directly from [`NightCodeForge.Core.csproj`](../../src/NightCodeForge.Core/NightCodeForge.Core.csproj) so `Core`, `Infrastructure`, `Agents`, and `Web` share `Pmad.AI.Reasoning.ModelThinkingCapability`, `Pmad.AI.Reasoning.ReasoningModelClassifier`, and `Pmad.AI.Reasoning.OllamaShowParser` with zero duplicated types or parsing logic across projects.
   - Keep `Pmad.AI.OpenAI` `0.0.8` strictly in `NightCodeForge.Agents.csproj` so vendor OpenAI SDK dependencies stay out of `Core` and `Infrastructure`.
   - Because `Pmad.AI.Reasoning.ModelThinkingCapability` does not carry UI badge formatting, move `FormattedBadge` (`🧠 Reasoning: ...`) to a Web presentation helper and update `AgentProfilesTab.razor`.

### 2.2 Retire Duplicated Local Reasoning & OpenAI Metadata Infrastructure
Following the clean-break policy in [AGENTS.md](../../AGENTS.md), remove NightCodeForge's superseded local implementations rather than maintaining parallel copies:
1. **Reasoning Stream Normalization & `<think>` Parsing (`NightCodeForge.Agents`):**
   - Replace `NightCodeForge.Agents.Inference.ReasoningNormalizationChatClient` and `ThinkTagStreamParser` with `Pmad.AI.Reasoning.ReasoningNormalizationChatClient` / `ThinkTagStreamParser` and `Pmad.AI.OpenAI`'s `UseOpenAiReasoningNormalization()` (or `OpenAiReasoningExtractor` hooks `TryExtractFromCompletion`, `TryExtractFromStreamUpdate`, and `HasNonTextPayload` inside `LlmChatClientFactoryBase.BuildClient` in [`LlmChatClientFactories.cs`](../../src/NightCodeForge.Agents/Inference/LlmChatClientFactories.cs); `OpenAiReasoningExtractor` safely no-ops for non-OpenAI raw representations while preserving `<think>` stream normalization for Ollama).
   - Preserve `TelemetryChatClient`'s reuse of `Pmad.AI.Reasoning.ThinkTagStreamParser` and `ReasoningEffortParser.ResolveEffectiveLabel` (retiring the local duplicate `ThinkTagStreamParser` and inline `ResolveThinkingEffort` switch where equivalent).
2. **OpenAI Usage & Cost Metadata Extraction (`NightCodeForge.Agents`):**
   - Replace `NightCodeForge.Agents.Inference.OpenAiUsageMetadataExtractor` with `Pmad.AI.OpenAI.OpenAiUsageMetadataExtractor` across `TelemetryChatClient` and `ThinkingAndActivityTracingChatClient`.
   - Reuse `UsageDetails.GetEffectiveReasoningTokenCount()` from `Pmad.AI.Reasoning` alongside `TelemetryChatClient` / `ThinkingAndActivityTracingChatClient` reasoning-token accounting where appropriate.
3. **Ollama Thinking Effort Mapping, `ThinkingEffort` Alignment & `/api/show` Parsing (`Core`, `Infrastructure`, `Agents`, `Web`, `Benchmark.Cli`, `Showcase.Cli`):**
   - Replace `NightCodeForge.Agents.Inference.OllamaThinkingEffortMapper` with `Pmad.AI.Reasoning.OllamaThinkingEffortMapper`, which retains the full `Microsoft.Extensions.AI.ReasoningEffort` scale (`None`, `Low`, `Medium`, `High`, `ExtraHigh`) with conservative tie-breaking (e.g., on Qwen models supporting only `["low", "medium", "xhigh"]`, `Low → "low"`, `Medium`/`High → "medium"`, and `ExtraHigh → "xhigh"`; on models supporting both `"high"` and `"xhigh"`, `High → "high"` and `ExtraHigh → "xhigh"`).
   - Align NightCodeForge's `ThinkingEffort` enum in [`Enums.cs`](../../src/NightCodeForge.Core/Domain/Enums.cs) with `Microsoft.Extensions.AI.ReasoningEffort` ordinals (`None = 0`, `Low = 1`, `Medium = 2`, `High = 3`, `ExtraHigh = 4` — replacing `CustomBudget = 4`).
   - Add an **EF Core migration** that remaps persisted `AgentProfiles.ThinkingEffort` (`3` → `4`, preserving existing `4` as `ExtraHigh`), updates serialized `DifficultyOverrides` JSON values accordingly, and clean-break drops the obsolete `ThinkingTokenBudget` column and domain/UI/benchmark/showcase properties (`AgentProfile.ThinkingTokenBudget`, `DifficultyStageOverride.ThinkingTokenBudget`, benchmark/showcase configs, and `AgentProfilesTab.razor`'s custom token budget input), following [AGENTS.md](../../AGENTS.md)'s clean-break policy.
   - Update all `ThinkingEffort` consumers: `OllamaCapabilityResolver`, `OpenAiCapabilityResolver` (normalizing `ExtraHigh` → `ReasoningEffort.High` for OpenAI-compatible endpoints that reject `xhigh`, matching `Pmad.AI.OpenAI`'s `NormalizeEffortForOpenAi`), `AcpAgentHarness` & `AgentProfileAcpPresentationHelper` (handling `ExtraHigh` safely), `AgentProfilesTab.razor`, `AllowedModelsTable.razor` (`DefaultThinkingEffort` options + tolerating/migrating legacy `"CustomBudget"` in `config.json`), `AgentProfileSettingsPresentationHelper`, `NightCodeForge.Benchmark.Cli`, and `NightCodeForge.Showcase.Cli`.
   - Consolidate `NightCodeForge.Infrastructure.Inference.OllamaShowParser` and `ModelThinkingCapability` onto `Pmad.AI.Reasoning.OllamaShowParser` / `ModelThinkingCapability` (keeping UI badge formatting in a Web presentation helper rather than duplicating JSON/regex parsing).
4. **Model Reasoning & Temperature Classification (`Core`, `Infrastructure`, `Agents`, `Web`):**
   - Replace `NightCodeForge.Core.Inference.ReasoningModelClassifier` with `Pmad.AI.Reasoning.ReasoningModelClassifier` so `OpenAiCapabilityResolver`, `OllamaCapabilityResolver`, `OpenAiEndpointProbeService`, and Showcase services all share one classifier.

### 2.3 Preserved NightCodeForge Invariants (Must Not Regress)
1. **Provider Hardening Parity (Step 11.95):**
   - Preserve exact exclusions for `gpt-5-chat*` (non-reasoning + temperature allowed), `o1-mini`/`o1-preview` (non-reasoning + temperature restricted), active-thinking Anthropic Claude temperature suppression (`ThinkingEffort != None`), and `OpenAiAllowedModel.SupportsReasoning` tri-state (`null`/`true`/`false`) opt-out.
   - Preserve Ollama `AllowsBooleanFalse == false` (`gpt-oss`) omission for `ThinkingEffort.None` in both `OllamaCapabilityResolver.CreateChatOptions` and `BuildReasoningProperties`, and cold-cache conservative omission for unknown models.
   - Preserve Qwen `"xhigh"` behavior for migrated legacy `High` profiles (`Low → Low`, `Medium → Medium`, legacy `High` / `CustomBudget → ExtraHigh`) while adopting `Pmad.AI.Reasoning`'s full `None`/`Low`/`Medium`/`High`/`ExtraHigh` semantics (`Low → "low"`, `Medium`/`High → "medium"`, `ExtraHigh → "xhigh"` on Qwen `["low", "medium", "xhigh"]`) and updating `ThinkingEffort` to support `ExtraHigh` and drop `CustomBudget`.
   - Preserve Standalone `Ollama` architectural `*.context_length` capping vs. `OllamaRouter` uncapped Modelfile `num_ctx` semantics using `OllamaShowParser.ParseContextWindowDetails`.
2. **Literal `<think>` Preservation & Dedup:**
   - Preserve deduplication against `Microsoft.Extensions.AI.OpenAI` `TextReasoningContent` and literal `<think>...</think>` preservation once structured reasoning is active (including mid-stream partial `<th` prefix flushing) in both streaming and non-streaming modes.
3. **OpenAI Billing & Telemetry Parity:**
   - Preserve cached input token clamping (`ClampCachedInputTokens`), `ChatTokenUsage.Patch` `$.cost` extraction, raw `AdditionalProperties["usage"]` JSON fallback, and crash-safe `IOpenAiSessionUsageStore` recording.
4. **Service Constructor & UI Hygiene Rules (`AGENTS.md`):**
   - Keep all service constructors free of optional parameters and at or below **10 constructor parameters**.
   - Keep UI badge formatting (`🧠 Reasoning: ...`) in Web presentation helpers (no Razor `@code` formatting drift).

---

## 3. Verification & Definition of Done

- [ ] `NightCodeForge` builds against `Pmad.AI` `0.0.8` (`Pmad.AI.Reasoning`) and `Pmad.AI.OpenAI` `0.0.8` with zero duplicated local copies of `ReasoningNormalizationChatClient`, `ThinkTagStreamParser`, `OpenAiUsageMetadataExtractor`, `OllamaThinkingEffortMapper`, `OllamaShowParser`, or `ReasoningModelClassifier`.
- [ ] EF Core migration cleanly remaps persisted `AgentProfiles.ThinkingEffort` (`3` → `4`) and serialized `DifficultyOverrides` values, and drops `ThinkingTokenBudget` across persistence, domain, UI, benchmark, and showcase models.
- [ ] All Step 11.93, Step 11.95, and Step 12.27 reasoning/provider/usage characterization tests pass (`Step1195AgentsHardeningTests`, `Step1195HardeningTests`, `Step1195RetryAfterAndClassifierTests`, `Step1195UiHardeningTests`, `ReasoningNormalizationChatClientTests`, `OllamaCapabilityResolverTests`, `OpenAiCapabilityResolverTests`, `TelemetryChatClientTests`).
- [ ] Fast test suite passes (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`).
- [ ] Full test suite including E2E tests passes upon completion with zero warnings/errors.
