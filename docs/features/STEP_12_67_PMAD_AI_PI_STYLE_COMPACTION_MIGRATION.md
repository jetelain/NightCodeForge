# ✂️ Step 12.67: Migrate Pi-Style Context Compaction to `Pmad.AI` & `Pmad.AI.Agents`

> **Feature Implementation Step — Deduplicate Pi-Style Context Compaction onto Shared `Pmad.AI` Packages**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite / Related Steps:* [Step 12.56: Migrate Multimodal Vision Pipeline to `Pmad.AI.Vision` & `Pmad.AI.Vision.ImageSharp`](../archive/phase-12/STEP_12_56_PMAD_AI_MULTIMODAL_VISION_MIGRATION.md) | [Step 12.57: Migrate Reasoning Normalization & OpenAI Extractors to `Pmad.AI.Reasoning` & `Pmad.AI.OpenAI`](../archive/phase-12/STEP_12_57_PMAD_AI_REASONING_AND_OPENAI_EXTRACTOR_MIGRATION.md) | [Step 11.45: Measured-Token Compaction Trigger & `Pmad.AI` Estimator](../archive/phase-11/STEP_11_45_MEASURED_TOKEN_COMPACTION_TRIGGER_AND_PMAD_AI_ESTIMATOR.md) | [Step 11.47: Compaction Checkpoint Persistence, Resume Fidelity & In-Flight Telemetry](../archive/phase-11/STEP_11_47_COMPACTION_CHECKPOINT_PERSISTENCE_RESUME_FIDELITY_AND_IN_FLIGHT_TELEMETRY.md) | [Step 11.48: Large-Context Timeout KV-Cache Compaction Recovery](../archive/phase-11/STEP_11_48_LARGE_CONTEXT_TIMEOUT_KV_CACHE_COMPACTION_RECOVERY.md) | [Crucible Context Compaction Specification](../CRUCIBLE_CONTEXT_COMPACTION.md)  
> *External Prerequisite:* `Pmad.AI` (`Pmad.AI.Tokens.ModelCalibratedTokenEstimator`, `Pmad.AI.Compaction.FileOperationTracker`, `Pmad.AI.Compaction.ConversationSerializer`) and `Pmad.AI.Agents` (`Pmad.AI.Agents.Compaction.PiStyleCompactionStrategy`, `PiStyleCompactionOptions`, `CompactionGroupTokenEstimator`, `CompactionCheckpointNotification`) NuGet packages *(published from `PmadAI` `feat/pi-style-compaction`)*.  
> *Target Projects:* [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`docs/CRUCIBLE_CONTEXT_COMPACTION.md`](../CRUCIBLE_CONTEXT_COMPACTION.md)  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Motivation

NightCodeForge's Pi-style context compaction engine (`PiStyleCrucibleCompactionStrategy`, `CrucibleCompactionOptions`, `ModelCalibratedTokenEstimator`, `FileOperationTracker`, and `ConversationSerializer`) was battle-tested across long-horizon autonomous coding runs, small 32k models, cold-cache resumption, multimodal windows, and emergency timeout recovery.

Mirroring [Step 12.56](../archive/phase-12/STEP_12_56_PMAD_AI_MULTIMODAL_VISION_MIGRATION.md) and [Step 12.57](../archive/phase-12/STEP_12_57_PMAD_AI_REASONING_AND_OPENAI_EXTRACTOR_MIGRATION.md), that reusable core has been extracted into:
- **`Pmad.AI`** (AOT-safe, pure `Microsoft.Extensions.AI` abstractions): `ModelCalibratedTokenEstimator`, `FileOperationTracker`, and `ConversationSerializer`.
- **`Pmad.AI.Agents`** (Microsoft Agent Framework companion package): `PiStyleCompactionStrategy`, `PiStyleCompactionOptions`, `PiStyleCompactionPrompts`, `CompactionGroupTokenEstimator`, and `CompactionCheckpointNotification`.

This step retires NightCodeForge's duplicated local compaction implementation under `src/NightCodeForge.Agents/Compaction/` and migrates all NightCodeForge callers onto the shared `Pmad.AI` and `Pmad.AI.Agents` packages so NightCodeForge and sibling applications (such as `ComicGenCLI`) share one implementation without drift.

---

## 2. Required Behaviors & Migration Scope

### 2.1 Package Upgrade & Clean Layer Boundaries
1. **Upgrade `Pmad.AI` & Reference `Pmad.AI.Agents`:**
   - Upgrade `Pmad.AI` (and aligned `Pmad.AI.OpenAI` / `Pmad.AI.Vision.ImageSharp`) in [`NightCodeForge.Agents.csproj`](../../src/NightCodeForge.Agents/NightCodeForge.Agents.csproj) to the release containing `feat/pi-style-compaction` and add a `PackageReference` to **`Pmad.AI.Agents`**.
   - Keep `Microsoft.Agents.AI` and `Pmad.AI.Agents` strictly confined to `NightCodeForge.Agents` — never leak agent-framework references into `NightCodeForge.Core`.
2. **Pre-Release `Pmad.AI.Agents` Contract Alignment:**
   - Before cutting the NuGet version consumed by this step, ensure the `PmadAI` `feat/pi-style-compaction` code review fixes land cleanly (in particular: iterative compaction cut-point handling around summary/excluded groups, post-mutation token estimation parity, exact prefix `StripCheckpointPreamble`, non-mutating bail-outs / full emergency rollback, `JsonElement` `SummaryPropertyKey` handling, `TokenEstimatorModelId` decoupling, and forwarding MAF's `ILogger` argument).

### 2.2 Clean-Break Retirement of Duplicated Local Compaction Files
Following the clean-break policy in [AGENTS.md](../../AGENTS.md), remove NightCodeForge's superseded local implementations under `src/NightCodeForge.Agents/Compaction/`:
- `ModelCalibratedTokenEstimator.cs`
- `FileOperationTracker.cs`
- `ConversationSerializer.cs`
- `CrucibleCompactionOptions.cs`
- `PiStyleCrucibleCompactionStrategy.cs`

Migrate all 8 callers in `src/NightCodeForge.Agents/` to the shared `Pmad.AI` / `Pmad.AI.Agents` types:
- `Crucible/CrucibleAgentHarness.cs`
- `Crucible/CrucibleConversationCoordinator.cs`
- `Crucible/InMemoryCrucibleConversationCoordinator.cs`
- `Crucible/ChatClients/PerServiceCallChatHistoryPersistingChatClient.cs`
- `Ideation/IdeationConversationCoordinator.cs`
- `Inference/HarnessAgentFactory.cs`
- `Inference/ModelCapabilityResolver.cs`
- `Inference/TelemetryChatClient.cs`

### 2.3 Preserved NightCodeForge-Specific Configuration & Invariants
1. **Hierarchical Context-Window Resolution (`ModelCapabilityResolver.BuildCompactionStrategy`):**
   - Preserve NightCodeForge's resolution order (`AgentProfile` → `ModelCapabilityProfile` → `LlmProviderOptions` → 32k default) and proportional small-window reserve/keep-recent budgeting.
   - Configure `PiStyleCompactionOptions` with:
     - `PreserveInitialUserAnchor = true` (immutable `messages[0]` task specification anchor).
     - `SummaryMessageRole = ChatRole.User` and `CheckpointHeader = ConversationHistorySerializer.CompactionCheckpointHeader`.
     - `EvictedImageMarkerFormatter = path => VisionConstants.FormatEvictedImageMarker(path)` (preserving NightCodeForge's canonical `read("<path>")` re-invocation hint).
     - `FileOperationTrackerFactory` (when extending default tool names with NightCodeForge-specific `CanonicalToolNames`, if any differ from `Pmad.AI`'s built-in defaults).
     - `ConfigureSummarizerChatOptions` callback encapsulating NightCodeForge's provider-specific summarizer options (OpenAI-compatible `ReasoningEffort.Low` when `SupportsReasoning`; Ollama `think = false` when `SupportsThinking` and `OllamaOption.NumCtx` when `NumCtx > 0`), keeping `OllamaSharp` and `LlmProviderType` out of `Pmad.AI.Agents`.
     - `EnableEmergencyCompaction = true`, keeping NightCodeForge's 30-minute large-context timeout threshold (`LargeContextTimeoutRecoveryThresholdTokens`) in NightCodeForge's coordinator/harness orchestration calling `CompactEmergencyAsync(...)`.
2. **Telemetry, Checkpoints, Multimodal Queue & Resume Parity:**
   - Preserve measured-token projection (`RecordMeasuredCallTokens`, `ResetMeasuredBaseline`), cold-resume gating (`ArmColdResumeCompaction`, `ColdResumeThresholdTokens`), multimodal queue attachment and pruning (`AttachMultimodalAttachmentQueue`), `OnCompacting` / `OnCompacted` persistence callbacks, and summarizer token/duration counters (`TotalSummarizerInputTokens`, `TotalSummarizerOutputTokens`, `TotalSummarizerInferenceDurationMs`).
3. **Service Constructor Rules (`AGENTS.md`):**
   - Keep all service constructors free of optional parameters and at or below **10 constructor parameters**.
4. **Documentation Sync:**
   - Update [`docs/CRUCIBLE_CONTEXT_COMPACTION.md`](../CRUCIBLE_CONTEXT_COMPACTION.md) to reflect that the reusable Pi-style engine now lives in `Pmad.AI` and `Pmad.AI.Agents`, documenting only NightCodeForge's host policy and configuration layer.

---

## 3. Verification & Definition of Done

- [ ] `NightCodeForge.Agents` references the published `Pmad.AI` + `Pmad.AI.Agents` packages with zero duplicated local compaction classes under `src/NightCodeForge.Agents/Compaction/`.
- [ ] `NightCodeForge.Core` remains free of `Microsoft.Agents.AI` and `Pmad.AI.Agents` references.
- [ ] All NightCodeForge-specific compaction integration and regression tests are adapted and passing (`CompactionReviewRegressionTests`, `CrucibleCompactionIntegrationTests`, `Step1131DynamicCompactionBudgetTests`, `Step1145MeasuredTokenCompactionTests`, `Step1147CompactionResumeAndTelemetryTests`, `Step1148LargeContextTimeoutRecoveryTests`, `Step1193CompactionSummarizerTests`, `MultimodalCompactionAndCheckpointTests`); pure unit tests now owned by `Pmad.AI.Tests` and `Pmad.AI.Agents.Tests` are retired to avoid duplication.
- [ ] `docs/CRUCIBLE_CONTEXT_COMPACTION.md` is updated to match the new package ownership.
- [ ] Fast test suite passes (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`).
- [ ] Full test suite including E2E tests passes upon completion with zero warnings and zero errors.
