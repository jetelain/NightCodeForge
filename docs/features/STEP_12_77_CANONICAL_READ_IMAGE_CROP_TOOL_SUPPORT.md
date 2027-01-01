# 🔍 Step 12.77: Canonical `read` Tool Normalized Image Cropping (`crop`)

> **Feature & Agent Ergonomics Step (In-Memory Native-Resolution Screenshot Zoom via Canonical `read`)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Target Release:* `v0.3` (Track 3E — Multimodal Vision & Agent Ergonomics)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Planned (`v0.3`)  
> *Prerequisite Steps:* [Step 12.56: `Pmad.AI.Vision` / `Pmad.AI.Vision.ImageSharp` Migration](../archive/phase-12/STEP_12_56_PMAD_AI_MULTIMODAL_VISION_MIGRATION.md)  
> *Target Projects:* [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Agents reviewing Playwright visual audits or user-attached screenshots inspect images through the canonical `read` tool ([`WorkspaceFileToolModule.cs`](../../src/NightCodeForge.Agents/Tools/WorkspaceFileToolModule.cs)), which routes images through `Pmad.AI.Vision.ImageSharp.ImageSharpVisionImageNormalizer`. High-resolution screenshots (e.g., `1440×900`, `1920×1080`) are downscaled to fit the vision token budget, causing fine UI defects (text clipping, border misalignment, small icons, toolbar overflow) to lose sharpness.

Currently, agents have no built-in way to zoom into a specific region of a screenshot:
- Sandbox containers do not guarantee `imagemagick` or `python3-pil`.
- Shell-based cropping wastes extra turns and risks leaving temporary PNG artifacts inside the Git worktree.

Per the minimalist tool policy in `AGENTS.md`, extending the existing canonical `read` tool with an optional in-memory `crop` parameter solves this with zero new tools and zero temporary files.

---

## 2. Required Behaviors & Constraints

### 2.1 Optional `crop` Parameter on Canonical `read`
- **Affected Files:**
  [`WorkspaceFileToolModule.cs`](../../src/NightCodeForge.Agents/Tools/WorkspaceFileToolModule.cs),
  `NightCodeForgeToolDispatcher` (inside [`LenientToolDispatcher.cs`](../../src/NightCodeForge.Agents/Dispatcher/LenientToolDispatcher.cs), wrapping `Pmad.AI.Tools.LenientToolDispatcher`, if argument normalization/aliases are needed)
- **Requirements:**
  1. **Zero New Tools:** Add a single optional `crop` parameter directly to the existing canonical `read` tool (no standalone `crop_image` tool).
  2. **Normalized `0..1000` Coordinate Space:** Accept bounding-box coordinates formatted as `x1,y1,x2,y2` in the resolution-independent `0..1000` range (e.g., `"0,0,1000,120"` for the top bar, `"500,0,1000,1000"` for the right half). Leniently accept optional brackets and whitespace (e.g., `"[0, 0, 1000, 120]"`).
     - Using normalized `0..1000` coordinates ensures boxes derived from a downscaled full-image read remain accurate and match native VLM grounding conventions.

### 2.2 Crop Unscaled Source Pixels *Before* Normalization
- **Requirements:**
  1. **In-Memory Full-Resolution Crop:** Load the original full-resolution source image in memory via `SixLabors.ImageSharp` (currently pulled transitively via `Pmad.AI.Vision.ImageSharp` — add a direct `<PackageReference Include="SixLabors.ImageSharp" />` in `NightCodeForge.Agents.csproj` or add a crop helper in `Pmad.AI.Vision.ImageSharp`), crop the requested rectangle from the **unscaled source image**, and then pass the cropped image through `ImageSharpVisionImageNormalizer` so the model receives native-resolution detail for that region while still honoring all vision size, token, and media-type limits.
  2. **Zero Temp Files:** Never write intermediate cropped images to the host or container filesystem.
  3. **Uniform Staging & Path Scope:** Stage cropped images through the existing `IMultimodalAttachmentQueue` pipeline and support workspace files, `/workspace/attachments/*`, and `/workspace/refs/*` identically while preserving all existing symlink/sandbox security checks and `ModelVisionNotSupportedException` guards.

### 2.3 Dimension & Region Feedback
- **Affected Files:**
  [`VisionConstants.cs`](../../src/NightCodeForge.Core/Domain/VisionConstants.cs) / [`WorkspaceFileToolModule.cs`](../../src/NightCodeForge.Agents/Tools/WorkspaceFileToolModule.cs)
- **Requirements:**
  1. **Include Original Dimensions:** Report the original unscaled source dimensions (`origW×origH`) alongside normalized dimensions in the `read` image tool result message (note `VisionConstants.FormatReadImageToolResult` currently delegates directly to `Pmad.AI.Vision.VisionDefaults.FormatLoadedImageToolResult`, so add a local formatter/overload rather than breaking `VisionDefaults`).
  2. **Report Applied Crop Box:** When `crop` is used, explicitly state the applied normalized crop coordinates and resulting pixel region/output dimensions so the model can iteratively zoom or pan with precision.

### 2.4 Fail-Fast Validation & `AGENTS.md` Compliance
- Return a clear validation error when `crop` is:
  - Supplied on a non-image (text or binary) file;
  - Malformed (wrong arity, non-numeric values);
  - Out of bounds or inverted (`0 <= x1 < x2 <= 1000`, `0 <= y1 < y2 <= 1000`); or
  - Maps to a rectangle smaller than `1×1` pixel on the source image.
- Follow `AGENTS.md`: no optional constructor parameters, `<= 10` constructor parameters, named constants for coordinate bounds (`0`–`1000`), and no bare `catch { }` blocks.

---

## 3. Non-Goals / Out of Scope

- Adding a separate `crop_image` tool.
- Persisting or mutating image files on disk.
- Installing `imagemagick`, `ffmpeg`, or `python3-pil` into container images.

---

## 4. Verification Expectations

- Unit tests in [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests) covering:
  - Full-image `read` reports original source dimensions.
  - Valid normalized `crop` crops from unscaled source pixels (preserving native sharpness over a downscaled full read) and stages the cropped image on `IMultimodalAttachmentQueue`.
  - Bracketed and whitespace-padded `crop` formats (`"[0, 0, 500, 500]"`) parse cleanly.
  - Invalid/out-of-bounds/inverted/malformed `crop` values and `crop` on non-image files return clear fail-fast errors.
  - Vision-disabled models still throw/return `ModelVisionNotSupportedException`.
  - Sandbox/attachment symlink security checks remain enforced.
- `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
