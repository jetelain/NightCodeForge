# 💬 Step 12.58B: Conversation Stream Ergonomics, Markdown Code Copy & Inspector Polish

> **Feature Implementation Step — Stream Filtering, Collapsible Reasoning, Code Copy Buttons, Review Cross-Link & Image Preview**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Step:* [Step 12.58A: Per-Tool Rich Chat Rendering & Unified Tool Call Cards](STEP_12_58A_PER_TOOL_RICH_CHAT_RENDERING.md)  
> *Related Steps:* [Step 12.2D: Multimodal Vision Support & In-Loop Image Inspection](../archive/phase-12/STEP_12_2D_MULTIMODAL_VISION_AND_IN_LOOP_IMAGE_INSPECTION.md) | [Step 12.17: Follow-Trail Auto-Scroll, Inspector & Reasoning Trace](../archive/phase-12/STEP_12_17_FOLLOW_TRAIL_AUTO_SCROLL_INSPECTOR_AND_REASONING_TRACE.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.1.0` Pre-Release Polish — Priority 2) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Long agent executions in [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor) and multi-turn discovery sessions in [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor) suffer from four everyday friction points:
1. Historical `StageTurnRole.Thinking` traces render with `open="true"` by default in Task Inspector, making 40-turn stages exhausting to scroll.
2. Users cannot filter a stream down to just responses, tools, or errors, nor jump quickly to the final response.
3. Fenced `<pre><code>` blocks rendered by [`MarkdownRenderer.razor`](../../src/NightCodeForge.Web/Components/Common/MarkdownRenderer.razor) / `.forge-markdown` lack a copy-to-clipboard button and language indicator.
4. Navigating from Task Inspector back to the Review Room requires leaving the page manually (missing `Inspector → Review` CTA when `Ready`), and visual inspection image chips are non-interactive. Additionally, [`TaskInspector.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskInspector.razor) is the last page in `Components/Pages/` without a colocated `.razor.css` file.

This step addresses all of these in a cohesive, churn-safe polish pass alongside [Step 12.58A](STEP_12_58A_PER_TOOL_RICH_CHAT_RENDERING.md).

---

## 2. Required Behaviors & Constraints

### 2.1 Stream Filter & Collapse Toolbar (`StageConversationViewer` & `Ideation`)
1. **Collapse Historical Thinking by Default:**
   - In [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor), historical `StageTurnRole.Thinking` traces must default to **collapsed** using a Blazor boolean binding (`open="@isExpanded"` — never literal HTML `open="false"`, which browsers treat as open), keeping only the actively live-streaming reasoning trace expanded.
2. **Pure C# Stream Filtering Helper:**
   - Extract stream visibility rules and turn/part counters (thinking count, tool count, error count) into a dedicated pure C# helper in `src/NightCodeForge.Web/Services/` so Razor components remain presentation-only.
3. **Compact Stream Toolbar Controls:**
   - Render a slim toolbar above the turn stream in both `StageConversationViewer.razor` and `Ideation.razor` with:
     - **Expand All / Collapse All** (controls expandable tool cards and thinking traces in view, reliably overriding manual user `<details>` toggles rather than getting out of sync with Blazor's render tree).
     - **Thinking** visibility toggle (shows/hides reasoning traces; displays count).
     - **Tools** visibility toggle (shows/hides tool invocations; displays count).
     - **Errors Only** filter toggle (highlights/filters down to errored tool calls and failures; preserves user/assistant context or clearly indicates active filter count).
     - **Jump to Final Response / Latest** button scrolling smoothly to the latest assistant response or end of stream.

### 2.2 Markdown Fenced Code Block Copy Button & Language Label
1. **Copy Affordance & Language Badge:**
   - Enhance fenced `<pre><code>` blocks rendered inside `.forge-markdown` (covering [`MarkdownRenderer.razor`](../../src/NightCodeForge.Web/Components/Common/MarkdownRenderer.razor), Ideation, Task Inspector, Task Details, Review comments, and optionally aligning `Transcripts.razor` Markdown blocks to include `.forge-markdown`) with a compact **Copy** button displaying transient `✓ Copied` feedback and an optional language label derived safely from the fenced code class (e.g., `language-csharp` → `csharp`) via `textContent` (never `innerHTML`).
2. **XSS, Live-Streaming & Security Invariants:**
   - Strictly preserve [`MarkdownHelper.cs`](../../src/NightCodeForge.Web/Services/MarkdownHelper.cs) Markdig `.DisableHtml()` and removal of `GenericAttributesExtension`. Never allow untrusted Markdown content to inject raw HTML or event handler attributes.
   - Reuse the existing `NightCodeForge.copyTextToClipboard(text)` helper in [`wwwroot/js/app.js`](../../src/NightCodeForge.Web/wwwroot/js/app.js) via a delegated click handler, and perform non-destructive, idempotent DOM enhancement (skipping already-enhanced `<pre>` nodes without reparenting) so live token-streaming `MarkupString` re-renders never fight Blazor's diffing.
3. **Service Worker & CSS Layer Hygiene (`AGENTS.md`):**
   - Update the existing `.forge-markdown pre` rule in `wwwroot/css/base.css` in-place (zero duplicate top-level selectors, zero hardcoded color literals outside `theme.css`).
   - Because `wwwroot/js/app.js` and `wwwroot/css/base.css` are modified, bump `CACHE_NAME` in [`wwwroot/service-worker.js`](../../src/NightCodeForge.Web/wwwroot/service-worker.js) (`ncf-cache-v4` → next version) so installed PWA clients receive the updated assets.

### 2.3 Inspector-to-Review Cross-Link & Visual Image Lightbox
1. **`Inspector → Review` CTA:**
   - In [`TaskExecutionInspector.razor`](../../src/NightCodeForge.Web/Components/Monitoring/TaskExecutionInspector.razor), add a prominent **`Open in Review Room`** button in the header actions (avoiding duplicating the existing `🔍 Refresh` icon) linking via **`WorkspaceUrlHelper.BuildPath(workspaceId, $"review/{taskId}")`** (never raw `/review/{TaskId}`) so workspace-prefixed URL consistency is preserved.
   - Because `_diffResult` is lazy-loaded only when the Diff tab is opened, use a synchronous visibility predicate on `_task`: exclude Stage 0 Triage sessions, and display for `TaskOverallStatus.Ready` **or** `TaskOverallStatus.Closed` when review/diff provenance exists (`HasExecutionRun`, or non-empty `SquashCommitSha` / `FeatureBranch`).
2. **Interactive Visual Inspection Image Preview:**
   - Make `VisualInspectionContentPart` chips clickable in **both** historical and live-streaming messages in [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor), as well as visual inspection chips in [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor).
   - Because `SerializedImageRef` has no `AttachmentId`, match chips against the workspace's `TaskAttachment` list by `SourcePath` (resolved virtual path / `RelativePath` / `SourceRef`) or `Sha256`. When matched, open [`AttachmentPreviewDrawer.razor`](../../src/NightCodeForge.Web/Components/Ideation/AttachmentPreviewDrawer.razor) (rendering it conditionally in `StageConversationViewer` when open so bUnit tests that never click a chip do not require `IAttachmentUiService`).
   - Otherwise (e.g., repository image paths read via `read`), open an inline modal lightbox with Escape-to-close support. Because `AttachmentUiService` is already at the **10-parameter constructor ceiling** (`AGENTS.md`) and `IGitRepositoryBrowserService` does not return raw binary bytes, either resolve repo image bytes through a small dedicated sandbox-safe collaborator (bounded by `VisionConstants.MaxVisionImageBytes`) or cleanly render structured metadata (`SourcePath`, dimensions, media type, SHA-256).

### 2.4 CSS Hygiene & Guardrails (`AGENTS.md`)
1. **Colocate `TaskInspector.razor.css`:**
   - Extract all 21 static inline `style="..."` attributes from [`TaskInspector.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskInspector.razor) into a new colocated `src/NightCodeForge.Web/Components/Pages/TaskInspector.razor.css` file, bringing `Components/Pages/` to 100% scoped CSS coverage.
2. **Guardrail & Responsive Compliance:**
   - Keep zero `<style>` tags in `.razor` files, zero static inline styles in touched components (staying below `MaxInlineStyleAttributes = 414`, currently at `410`), zero hardcoded color literals outside `theme.css` (`NonThemeStylesheets_ContainZeroHardcodedColorLiterals`), `::deep` for any scoped selector targeting child component classes, tokens from [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css), 4-tier responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), and no `transform: scale(...)` animations on clickable controls so [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs) passes.

---

## 3. Deliverables & Testing Checklist

- [ ] **Pure C# Helpers & JS (`NightCodeForge.Web`):**
  - [ ] Add conversation stream filtering/counting helper in `src/NightCodeForge.Web/Services/` supporting Expand/Collapse All, Thinking/Tools toggles, Errors Only filter, and Jump target logic.
  - [ ] Add idempotent, Blazor-streaming-safe fenced code block copy button (reusing `NightCodeForge.copyTextToClipboard`) + safe `textContent` language badge handling in [`wwwroot/js/app.js`](../../src/NightCodeForge.Web/wwwroot/js/app.js), update the existing `.forge-markdown pre` rule in `wwwroot/css/base.css` in-place (zero duplicate selectors or hardcoded colors), and bump `CACHE_NAME` in [`wwwroot/service-worker.js`](../../src/NightCodeForge.Web/wwwroot/service-worker.js).
- [ ] **Razor Components & Scoped Styles (`NightCodeForge.Web`):**
  - [ ] Default historical `StageTurnRole.Thinking` traces to collapsed via Blazor `open="@isExpanded"` binding in [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor) (keeping live streaming expanded) and render the stream toolbar (with reliable Expand/Collapse All) in both `StageConversationViewer.razor` and [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor).
  - [ ] Add workspace-prefixed **`Open in Review Room`** CTA to [`TaskExecutionInspector.razor`](../../src/NightCodeForge.Web/Components/Monitoring/TaskExecutionInspector.razor) using the synchronous `_task` predicate (excluding Stage 0 Triage).
  - [ ] Wire clickable visual inspection chips (both historical and live-streaming in `Ideation.razor`, plus `StageConversationViewer.razor`) to [`AttachmentPreviewDrawer.razor`](../../src/NightCodeForge.Web/Components/Ideation/AttachmentPreviewDrawer.razor) (matched via `SourcePath` / `Sha256`) or fallback image lightbox modal (without adding constructor parameters to `AttachmentUiService`).
  - [ ] Create `src/NightCodeForge.Web/Components/Pages/TaskInspector.razor.css` and remove static inline styles from [`TaskInspector.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskInspector.razor).
- [ ] **Automated Testing (`NightCodeForge.Web.Tests`):**
  - [ ] Unit tests for the stream filter/visibility state helper and `MarkdownHelper` XSS invariants (verifying `.DisableHtml()` and no injected attributes).
  - [ ] bUnit tests for collapsed-by-default thinking traces, stream filter toolbar toggles, `TaskExecutionInspector` Review CTA visibility (`Ready` vs non-reviewable statuses), and visual preview chip click handling.
  - [ ] Run [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs), `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and full test suite including E2E acceptance tests per [AGENTS.md](../../AGENTS.md).
