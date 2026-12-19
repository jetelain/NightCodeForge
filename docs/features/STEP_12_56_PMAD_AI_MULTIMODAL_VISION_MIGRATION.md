# 👁️ Step 12.56: Migrate Multimodal Vision Pipeline to `Pmad.AI.Vision` & `Pmad.AI.Vision.ImageSharp`

> **Feature Implementation Step — Deduplicate Multimodal Vision Infrastructure onto Shared `Pmad.AI` Packages**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite / Related Steps:* [Step 12.2D: Multimodal Vision Support, In-Loop Image Inspection & Context Compaction](../archive/phase-12/STEP_12_2D_MULTIMODAL_VISION_AND_IN_LOOP_IMAGE_INSPECTION.md) | [Step 11.43B: `Pmad.AI` `LenientToolDispatcher` & Delegating Chat Client Migration](../archive/phase-11/STEP_11_43B_PMAD_AI_LENIENT_TOOL_DISPATCHER_AND_DELEGATING_CHAT_CLIENT_MIGRATION.md) | [Step 11.43C: `Pmad.AI` Opt-In SLM Delegating Chat Clients](../fixes/STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md)  
> *External Prerequisite:* `Pmad.AI` `0.0.8` (`Pmad.AI.Vision` namespace) and `Pmad.AI.Vision.ImageSharp` `0.0.8` NuGet packages.  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.1.0` Pre-Release Polish — Ready; `Pmad.AI` `0.0.8`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Motivation

[Step 12.2D](../archive/phase-12/STEP_12_2D_MULTIMODAL_VISION_AND_IN_LOOP_IMAGE_INSPECTION.md) introduced NightCodeForge's zero-KV-loss multimodal vision architecture: magic-byte header validation, decompression-bomb protection, `SixLabors.ImageSharp` downscaling, paired `ChatRole.Tool` + `ChatRole.User(DataContent)` injection (`MultimodalToolInjectionChatClient` + `IMultimodalAttachmentQueue`), tile-based token budgeting, and sliding-window image eviction.

That reusable core has now been extracted into **`Pmad.AI`** (`Pmad.AI.Vision` namespace — MIT, zero new external dependencies, Native AOT-safe) and **`Pmad.AI.Vision.ImageSharp`** (`ImageSharpVisionImageNormalizer`) so NightCodeForge and sibling applications (such as `ComicGenCLI`) share one battle-tested implementation instead of maintaining duplicate forks.

This step retires NightCodeForge's duplicated local vision plumbing and switches NightCodeForge onto `Pmad.AI.Vision` and `Pmad.AI.Vision.ImageSharp` while preserving every NightCodeForge security, compaction, persistence, and UX invariant.

---

## 2. Required Behaviors & Migration Scope

### 2.1 Package Upgrade & Dependency Hygiene
1. **Upgrade `Pmad.AI` & Reference `Pmad.AI.Vision.ImageSharp`:**
   - Upgrade `Pmad.AI` to **`0.0.8`** (which ships `Pmad.AI.Vision` and `Pmad.AI.Reasoning`) and add **`Pmad.AI.Vision.ImageSharp` `0.0.8`** in [`NightCodeForge.Agents.csproj`](../../src/NightCodeForge.Agents/NightCodeForge.Agents.csproj) (`SixLabors.ImageSharp` `4.1.3` aligns cleanly with zero NuGet downgrade warnings).
2. **Clean Layer Boundaries (Aligned with [Step 12.57](STEP_12_57_PMAD_AI_REASONING_AND_OPENAI_EXTRACTOR_MIGRATION.md)):**
   - Reference **`Pmad.AI` `0.0.8`** (pure `Microsoft.Extensions.AI` abstractions, zero vendor SDK dependencies) directly from [`NightCodeForge.Core.csproj`](../../src/NightCodeForge.Core/NightCodeForge.Core.csproj) so `Core` (`AttachmentIntakeService`, `VisionConstants`, `ConversationHistorySerializer`), `Infrastructure`, `Agents`, and `Web` (`AttachmentPresentationHelper`, `AttachmentUiService`) all share `Pmad.AI.Vision.ImageHeaderInspector` and `Pmad.AI.Vision.VisionDefaults` with **zero duplicated PNG/JPEG/WebP/GIF header-parsing code** across the solution.
   - Keep `Pmad.AI.Vision.ImageSharp` `0.0.8` (and `SixLabors.ImageSharp`) confined to `NightCodeForge.Agents.csproj` (which `NightCodeForge.Web` already references).

### 2.2 Retire Duplicated Local Vision Infrastructure
Following the clean-break policy in [AGENTS.md](../../AGENTS.md), remove NightCodeForge's superseded local implementations rather than maintaining parallel copies:
1. **Attachment Queue & Tool-Injection Middleware:**
   - Replace `NightCodeForge.Agents.Vision.StagedVisualContent`, `IMultimodalAttachmentQueue`, `MultimodalAttachmentQueue`, and `MultimodalToolInjectionChatClient` with their `Pmad.AI.Vision` counterparts (`UseMultimodalToolInjection` / `MultimodalToolInjectionChatClient`).
   - Configure `MultimodalToolInjectionOptions` with NightCodeForge's canonical `read` re-invocation eviction hint (e.g., `re-invoke read("<path>") if needed`) so evicted-image markers remain identical to [Step 12.2D](../archive/phase-12/STEP_12_2D_MULTIMODAL_VISION_AND_IN_LOOP_IMAGE_INSPECTION.md).
2. **Image Normalization & Thumbnails:**
   - Replace `NightCodeForge.Agents.Vision.VisionImageNormalizer` with `Pmad.AI.Vision.ImageSharp.ImageSharpVisionImageNormalizer` (an instance class implementing `IVisionImageNormalizer` — not a static helper).
   - Note that `TryCreateThumbnailBytes` is exposed on the concrete `ImageSharpVisionImageNormalizer` class (always decoding via `Image.Load` with `SingleFrameDecoderOptions` and enforcing `MaxImageBytes`).
   - Note the `NormalizedVisionImage.Sha256` behavioral improvement: `ImageSharpVisionImageNormalizer.NormalizeBytes` hashes the **normalized output bytes** actually dispatched to the model (rather than the pre-resize raw input bytes); preserve `AttachmentIntakeService`'s raw-file SHA-256 deduplication independently.
   - Because `AttachmentUiService` is already at the **10-parameter constructor ceiling** (`AGENTS.md`), do **not** add a new constructor parameter to `AttachmentUiService` when switching its thumbnail call to `ImageSharpVisionImageNormalizer`.
3. **Domain Exception Mapping (Fail-Fast):**
   - Map `Pmad.AI.Vision.VisionImageException` to `NightCodeForge.Core.Exceptions.AttachmentConversionException` at NightCodeForge's domain boundaries (`WorkspaceFileToolModule`, Ideation upfront attachment resolution, `AcpAgentHarness`, and `AttachmentIntakeService`) so callers and tests continue receiving NightCodeForge domain exceptions with zero silent fallbacks.
4. **Constants, Formatters & Token Estimation:**
   - Delegate shared limits, `vision.*` `AdditionalProperties` keys, message/transcript formatters, and tile-based vision token estimation in `VisionConstants` and `ModelCalibratedTokenEstimator` to `Pmad.AI.Vision.VisionDefaults` and `Pmad.AI.Vision.VisionTokenEstimator`.
   - Update callers of `MultimodalToolInjectionChatClient.PropNewlyInjectedInMiddleware` to use `Pmad.AI.Vision.VisionDefaults.PropNewlyInjectedInMiddleware` (and `MultimodalToolInjectionChatClient.IsNewlyInjectedInMiddleware`).
   - Retain only NightCodeForge-specific UI/domain constants (`VisionBadgeLabel`, `MaxClipboardSignalRMessageBytes`, `InLoopVisualInspectionLabel`, `DefaultImageOnlyPrompt`, `VisionNotSupportedEnvironmentHint`) and the NightCodeForge-specific `read("<path>")` eviction marker wrapper delegating to `VisionDefaults.FormatEvictedImageMarker` in [`VisionConstants`](../../src/NightCodeForge.Core/Domain/VisionConstants.cs).

### 2.3 Preserved NightCodeForge Invariants (Must Not Regress)
1. **Minimalist Tool Policy (`AGENTS.md`):**
   - Keep visual inspection folded into the existing canonical `read` tool ([`WorkspaceFileToolModule.ReadAsync`](../../src/NightCodeForge.Agents/Tools/WorkspaceFileToolModule.cs)).
   - Do **not** register `Pmad.AI.Vision.VisionTool` as a separate tool in `CanonicalToolNames` or `DefaultAgentTools`.
2. **Sandbox, Symlink & Triage Isolation:**
   - Preserve `ISandboxPathResolver` containment, `/workspace/attachments` symlink and manifest/DB validation, `AttachmentTargetNotFoundException`, `ModelVisionNotSupportedException`, and Stage 0 Untrusted Intake Triage `SupportsVision = false` isolation.
3. **Compaction & KV-Cache Parity:**
   - Preserve `PiStyleCrucibleCompactionStrategy` `SentMessageCount` adjustment using `MultimodalToolInjectionChatClient.IsNewlyInjectedInMiddleware` / `CountNewlyInjectedMessages`, `EstimateUnmaterializedVisualTokens`, `PruneToIncludedMessages`, and `ModelCalibratedTokenEstimator` exact byte-count parity (`ComputeActualMessageBytes`).
   - Preserve verbatim `[M_0 .. Assistant(tool_call)]` reference identity across turns so KV-cache prefixes stay intact.
4. **Reference-Only SQLite Persistence, Ideation & ACP:**
   - Preserve zero-Base64 `image_ref` serialization and disk rehydration in `ConversationHistorySerializer` and `CrucibleAgentHarness`.
   - Preserve `[image: ...]` transcript formatting in `ThinkingAndActivityTracingChatClient`, upfront Ideation attachments, and `AcpAgentHarness` `session/prompt` image blocks.
5. **Service Constructor Rules (`AGENTS.md`):**
   - Keep all service constructors free of optional parameters and at or below **10 constructor parameters**.

---

## 3. Verification & Definition of Done

- [ ] `NightCodeForge.Core`, `NightCodeForge.Agents`, and `NightCodeForge.Web` build against `Pmad.AI` `0.0.8` (`Pmad.AI.Vision`) and `Pmad.AI.Vision.ImageSharp` `0.0.8` with zero duplicated local copies of `MultimodalAttachmentQueue`, `MultimodalToolInjectionChatClient`, `VisionImageNormalizer`, or `ImageHeaderInspector`.
- [ ] Canonical `read` tool schema, `ModelVisionNotSupportedException` / `AttachmentConversionException` / `AttachmentTargetNotFoundException` contracts, and Stage 0 Triage isolation remain unchanged.
- [ ] All existing vision and multimodal serialization tests pass (`VisionImageNormalizerAndReadToolTests`, `MultimodalToolInjectionChatClientTests`, `MultimodalCompactionAndCheckpointTests`, `IdeationAndAcpMultimodalTests`, `ConversationHistorySerializerMultimodalTests`).
- [ ] Fast test suite passes (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`).
- [ ] Full test suite including E2E tests passes upon completion with zero warnings/errors.
