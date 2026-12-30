# 💬 Step 12.69: Ideation Chat Streamlined Layout, Activity Grouping & Compact Proposal Cards

> **Feature Implementation Step — Maximize Chat Reading Room, Collapsible/Resizable Proposals Pane, Unified Composer, Decluttered Tool Rows & Compact Proposal Headers**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.4: Ideation Quick Notes, Suggestions & Draft Pruning](../archive/phase-12/STEP_12_4_IDEATION_QUICK_NOTES_SUGGESTIONS_AND_DRAFT_PRUNING.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.58A: Per-Tool Rich Chat Rendering](../archive/phase-12/STEP_12_58A_PER_TOOL_RICH_CHAT_RENDERING.md) | [Step 12.58B: Conversation Stream Ergonomics & Inspector Polish](../archive/phase-12/STEP_12_58B_CONVERSATION_STREAM_ERGONOMICS_AND_INSPECTOR_POLISH.md) | [Step 12.59: Ideation Model Catalog Override Picker & Session Management](../archive/phase-12/STEP_12_59_IDEATION_MODEL_PICKER_AND_SESSION_MANAGEMENT.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

During active discovery sessions, the Ideation Chat view ([`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor)) leaves only roughly **25–30% of the viewport** for actual conversation due to accumulated chrome and rigid layout proportions:

1. **Stacked Top Chrome:** Above the first message, the page stacks `TopNavBar`, `1.75rem` outer canvas padding, a redundant hero `<h1>` + tagline, a wrapped 8-item session/status header (including a duplicate `Memory` button already shown in the sidebar), a permanent Quick Prompts bar, and a full-width stream filter toolbar.
2. **Rigid Two-Pane Split:** `.ideation-grid` locks the view to `minmax(0, 1.15fr) minmax(0, 1fr)` (~53/47), forcing Proposals to occupy nearly half the screen even when empty or when all proposals are already saved/queued.
3. **Oversized Composer:** `.chat-input-area` permanently stacks 3 rows (upload + host-file path input bar, 3-row textarea, and footer with `Clear Chat`, character counter, and `Send`).
4. **Layout-Breaking Proposal Card Headers:** In [`IdeationProposalCard.razor`](../../src/NightCodeForge.Web/Components/Ideation/IdeationProposalCard.razor), verbose priority option labels (`"1 - Critical / Urgent (Highest)"`, `"3 - Normal (Default)"`, `"5 - Lowest / Trivial"`) force `.proposal-card-header` to wrap awkwardly onto multiple rows, and already-`Saved`/`Queued` proposals continue displaying full-height editor cards.
5. **Noisy Collapsed Tool Rows & Long Trace Runs:** In [`ToolCallCard.razor`](../../src/NightCodeForge.Web/Components/Transcripts/ToolCallCard.razor), the redundant amber `TOOL_CALL` badge plus always-visible `{ } Raw`, `Args`, and `Output` buttons truncate file paths and shell commands on every collapsed row; completed turns with dozens of tool calls/reasoning traces bury the agent's final response.

This step streamlines the Ideation workspace to reclaim vertical and horizontal space for chat, introduces a collapsible/resizable right pane, unifies the composer, compacts proposal card headers, and declutters tool/trace display—without altering the underlying ideation agent harness or persistence contracts.

---

## 2. Required Behaviors & Constraints

### 2.1 Single-Row Ideation Top Bar, Config Modal/Popover & Tighter Framing
1. **Empty-State Discovery Hero (Preserve Orientation Without Stealing Active Space):**
   - Remove the persistent hero `<h1>` / subtitle block from above the active chat in [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor) (once a conversation is underway, the top breadcrumb and active sidebar item already identify the page).
   - Instead of discarding that discovery copy, move the heading and explanation (`"Interactive requirement elicitation, architecture brainstorming, and automatic backlog task formulation."`) into `.chat-empty-state` when `Session.Messages.Count == 0` (paired with the preset Quick Prompts), so first-time users still learn how Ideation works while active sessions reclaim full viewport height.
   - Remove the duplicate `Memory` button from the Ideation header (the sidebar navigation already displays **Agent Memory** with its live update badge) and clean up any now-unused `MemoryUpdateTracker` subscription in `Ideation.razor` to avoid unnecessary re-renders.
2. **Consolidate into One Compact Toolbar:**
   - Place session controls, quiet status, configuration trigger, and pane toggle on a single compact top row:
     - **Left:** Session selector `<select>` and a `⋯` session actions menu housing **New / Clear Chat**, **Rename**, **Delete** (preserving confirmation dialog), and **View Transcript**. Destructive **Delete** and session-level **Clear Chat** are kept out of the primary toolbar and composer, while all mutating session actions remain disabled while `Session.IsGenerating` is true.
     - **Right:** A quiet status indicator (compact idle dot when ready; text label shown when actively deliberating), a combined clickable Target / Model / Cost pill that opens the Config panel as a lightweight modal or popover (instead of pushing the grid downward), and a right-pane collapse/expand toggle showing live badge counts for Proposals, Suggestions, and Attachments.
   - Keep `#ideation-model-override-input` and existing model catalog override / manual fallback behavior from [Step 12.59](../archive/phase-12/STEP_12_59_IDEATION_MODEL_PICKER_AND_SESSION_MANAGEMENT.md) intact inside the Config popover/modal.
3. **Tighter Desktop Framing:**
   - Reduce outer canvas padding and `.ideation-grid` gap on desktop for the full-viewport Ideation view so more screen real estate is dedicated to the chat stream and side pane. Note that `.forge-main-content`'s `1.75rem` padding is defined in global `layout.css` (and `Ideation.razor.css` hardcodes `height: calc(100vh - 64px - 3.5rem)`), so tightening requires either scoped negative margins with adjusted `calc(...)` in `Ideation.razor.css` or an explicit compact-canvas modifier class in `layout.css`.

### 2.2 Contextual Quick Prompts & Slimmed Stream Controls
1. **Move Quick Prompts to Empty State:**
   - Remove the permanent Quick Prompts chip bar from above the message stream.
   - Render the 4 preset discovery prompt chips inside `.chat-empty-state` alongside the discovery hero copy when `Session.Messages.Count == 0` (optionally reachable mid-session through a compact trigger/popover in the composer).
2. **Streamline Stream Filter Controls:**
   - Remove the redundant `↓ Latest` button on Ideation where the floating scroll-to-bottom button already serves the same purpose.
   - Hide the `Errors Only` toggle when `ErrorCount == 0`.
   - Merge `Expand All` and `Collapse All` into a single state-aware toggle control.
   - Integrate the remaining compact filter pills (`🧠 N`, `⚙️ N`, and `Errors` when non-zero) without stacking a heavy full-width toolbar row above the chat transcript.
   - Keep [`ConversationStreamToolbar.razor`](../../src/NightCodeForge.Web/Components/Common/ConversationStreamToolbar.razor) backward-compatible with its other consumer, [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor).

### 2.3 Collapsible, Resizable Right Pane & Auto-Reveal
1. **Chat-First Split with Persistence:**
   - Replace the locked `minmax(0, 1.15fr) minmax(0, 1fr)` split in [`Ideation.razor.css`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor.css) with a default desktop split favoring the conversation (approximately **65% / 35%**).
   - Provide both a collapse/expand toggle and a drag-resizable splitter between the chat and side panes; persist the pane width and collapsed state in client-side `localStorage` (falling back cleanly to defaults if storage is unavailable).
2. **Focused Reading Width When Collapsed:**
   - When the right pane is collapsed on desktop, center the chat stream inside a comfortable reading max-width (approximately `960px–1000px`) so prose stays scannable while code blocks and tool output retain generous room.
3. **Smart Default Visibility & Auto-Open:**
   - Start with the right pane collapsed when there are zero pending proposals (keeping live badge counts visible on the top-bar toggle button).
   - **Auto-open** the right pane whenever the agent emits a new proposal (required both for immediate discoverability and so Playwright E2E flows such as `AutonomousFeatureLifecycleTests` see `.proposal-card` without manual clicking).
4. **Mobile Breakpoint Parity:**
   - Preserve the `< 768px` segmented switcher (`#ideation-tab-chat`, `#ideation-tab-proposals`, `#ideation-tab-suggestions`, `#ideation-tab-attachments`) validated by `MobileResponsiveLayoutE2ETests`.

### 2.4 Compact Proposal Card Header & Auto-Collapsed Saved Proposals
1. **Concise Priority Labels:**
   - Replace verbose priority `<option>` labels in [`IdeationProposalCard.razor`](../../src/NightCodeForge.Web/Components/Ideation/IdeationProposalCard.razor) (`"1 - Critical / Urgent (Highest)"`, `"3 - Normal (Default)"`, `"5 - Lowest / Trivial"`) with concise, scannable labels (e.g., `P1 · Critical`, `P2 · High`, `P3 · Normal`, `P4 · Low`, `P5 · Trivial`).
   - Source these labels from a pure C# presentation helper/constants class (avoiding magic strings) while preserving the underlying `TaskPriority` enum values (`"1"`–`"5"`).
2. **Single-Row Compact Header:**
   - Streamline `.proposal-card-header` so the proposal/state badge and the compact Priority, Difficulty, and Merge selectors fit cleanly on **one row** without breaking layout even at a ~35% side-pane width.
   - Replace wide inline text labels (`Priority:`, `Difficulty:`, `Merge:`) with compact visual treatments or tight labels paired with descriptive `aria-label` and `title` attributes for accessibility.
3. **Auto-Collapse Saved / Queued Proposal Cards:**
   - Render already-`Saved` (`Suggestion`) and `Queued` (`Approved`) proposal cards collapsed by default into a compact single-line summary row (state pill, `#TaskId`, truncated title, quick links, and expand chevron) that expands into the full card on click.
   - Keep pending/unreviewed proposals expanded by default so users can inspect, edit, approve, keep, or discard them immediately.

### 2.5 Unified Single-Container Chat Composer
1. **Single Rounded Input Box:**
   - Replace the 3-row `.chat-input-area` with one unified rounded composer container containing an auto-growing `<textarea>` starting at 1–2 rows and expanding smoothly up to a capped max height as content grows.
2. **Consolidated Attachment Controls:**
   - Replace the permanently pinned upload + host-file path bar with a single compact `📎 Attach` trigger/menu inside the composer footer offering:
     - **Upload / Drop File** (reusing existing `InputFile` validation and limits)
     - **Attach Host File Path…** (revealing the host-file path input on demand rather than keeping it pinned)
     - **Cite Workspace Attachment** (opening/jumping to selection or inserting `@attachment:N`)
   - Keep drag-and-drop file attachment active across the entire composer container.
3. **Minimal Footer Chrome:**
   - Replace the bulky `Vision` pill badge with a subtle icon + tooltip.
   - Move `Clear Chat` into the session `⋯` menu (Section 2.1).
   - Display the character counter only when input exceeds a meaningful length threshold (e.g., `> 500` characters).
   - Render staged attachment chips inside the top of the composer only when at least one chip is attached.
   - Preserve per-session unsent draft persistence ([Step 12.59](../archive/phase-12/STEP_12_59_IDEATION_MODEL_PICKER_AND_SESSION_MANAGEMENT.md)) and text-only image warnings.

### 2.6 Decluttered Tool Call Rows & Per-Turn Activity Grouping
1. **Cleaner Collapsed Tool Headers ([`ToolCallCard.razor`](../../src/NightCodeForge.Web/Components/Transcripts/ToolCallCard.razor)):**
   - Remove the redundant amber `TOOL_CALL` badge on completed tool calls; display status badges only when meaningful (`Running`, `Failed`, or concise `exit N` / duration metadata).
   - Move `{ } Raw`, `Args`, and `Output` action buttons inside the expanded card body (or reveal them only on hover/focus) and replace `.tool-summary-text`'s `max-width: 340px` cap in `ToolCallCard.razor.css` with flex truncation (`flex: 1; min-width: 0;`) so collapsed rows across Ideation, Task Inspector, and Transcripts actually show readable file paths and bash commands.
2. **Per-Turn Collapsible Activity Summary:**
   - Group consecutive exploration reasoning traces and tool calls (`>= 2` consecutive items) within completed assistant turns into a single collapsible activity summary line (e.g., `⚡ Explored codebase — 12 tool calls, 3 reasoning traces (1.4s) ▸`).
   - **Exclude `ToolCallPreviewKind.BacklogMutation` cards** from folding (keep user-facing backlog mutation confirmation cards directly visible, preserving `RefineInIdeationE2ETests`) and ensure single-tool memory badges remain directly clickable (`ToolCallMemoryBadge_NavigatesToMemoryPageDeepLink`).
   - Keep activity live and visible while the turn is actively streaming, then auto-fold once the turn finishes so the human↔agent dialogue stays front and center.
   - Respect global Expand/Collapse and stream filter toggles (`Thinking`, `Tools`, `Errors Only`); if a grouped trace block contains errors and `Errors Only` is active, ensure errored items remain directly visible without hiding failures.

### 2.7 Architecture, CSS Guardrails & Test Hygiene (`AGENTS.md`)
1. **UI & Service Separation:**
   - Keep all compact label formatting (priority labels, toolbar counts, status labels), per-turn activity-group aggregation, and split-pane/collapse state persistence helpers in `src/NightCodeForge.Web/Services/`—never inside Razor `@code` blocks.
   - Keep all new or modified service constructors free of optional parameters and at or below **10 constructor parameters**.
2. **CSS Architecture & Service Worker:**
   - Keep all new styles scoped in colocated `*.razor.css` files (`Ideation.razor.css`, `IdeationProposalCard.razor.css`, `ToolCallCard.razor.css`, `ConversationStreamToolbar.razor.css`) using tokens defined in [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css). Any new runtime custom property (e.g., `--ideation-split` for resizable pane width) must declare a local default in the same `.razor.css` file (or `theme.css`) because `CssArchitectureGuardrailTests` allowlists only `--ws-accent`.
   - Follow the 4-tier responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), zero inline `<style>` tags, zero static inline `style="..."` attributes (runtime-only CSS vars/widths such as split pane width are permitted), and no `transform: scale(...)` animations on clickable controls so `CssArchitectureGuardrailTests` passes.
   - If `src/NightCodeForge.Web/wwwroot/js/app.js` or any other static file under `wwwroot/` is modified or added (e.g., auto-growing textarea or splitter drag/persistence interop), increment `CACHE_NAME` in [`service-worker.js`](../../src/NightCodeForge.Web/wwwroot/service-worker.js) and update `PRECACHE_URLS` for any added physical files.
3. **Clean-Break Test Alignment:**
   - Update existing unit, bUnit, and Playwright tests whose selectors or text assertions change due to the streamlined chrome and compact labels—specifically covering:
     - `IdeationProposalCardTests` (compact priority label assertions and collapsed saved/queued card toggle)
     - `IdeationPageTests` (header/menu actions including removed `#ideation-memory-btn` and relocated `Clear Chat`, empty-state quick prompts, auto-open on new proposal, and clickable memory badge on completed single-tool turn)
     - `IdeationCoordinatorWebIntegrationTests` (Config modal/popover trigger and `#ideation-model-override-input`)
     - `Step1259IdeationModelPickerAndSessionManagementTests` (Rename/Delete via `⋯` session menu and draft persistence)
     - `Step122CAttachmentsWebUiTests` (on-demand `Attach` menu wrapping `#ideation-host-file-input`, `#btn-attach-host-file`, `#ideation-attachment-file-input`)
     - `Step124IdeationQuickNotesAndProposalsTests` (compact proposal/note layout updates)
     - `ConversationStreamErgonomicsTests` (merged Expand/Collapse toggle, removed `stream-jump-latest`, hidden `stream-toggle-errors` when `ErrorCount == 0`)
     - `ToolCallPresentationTests` / `TranscriptComponentTests` (cleaned collapsed headers and moved `[data-testid='tool-raw-toggle']` inside expanded body)
     - `AutonomousFeatureLifecycleTests`, `RefineInIdeationE2ETests` (preserved `BacklogMutation` cards), and `MobileResponsiveLayoutE2ETests` (proposal auto-reveal and `< 768px` pane switcher)

---

## 3. Deliverables & Testing Checklist

- [ ] **Services & Helpers (`src/NightCodeForge.Web/Services/`):**
  - [ ] Add pure C# helper/constants for compact proposal priority labels (`P1 · Critical` … `P5 · Trivial`) and collapsed proposal summary formatting.
  - [ ] Add per-turn activity grouping helper for consecutive reasoning traces and tool calls (streaming vs completed folding, error-filter awareness).
  - [ ] Add split-pane width/collapse state helper and persistence coordination for `localStorage`.
- [ ] **Razor Components & Scoped Styles (`src/NightCodeForge.Web/Components/`):**
  - [ ] Streamline `Ideation.razor` / `Ideation.razor.css` into the single-row top bar with `⋯` session menu, Config modal/popover, tightened desktop framing, empty-state Quick Prompts, and unified auto-growing composer with on-demand `Attach` menu.
  - [ ] Implement the collapsible, drag-resizable right pane (~65/35 default split, centered reading max-width when collapsed, auto-open on new proposal, `< 768px` mobile switcher preserved).
  - [ ] Update `IdeationProposalCard.razor` / `IdeationProposalCard.razor.css` with concise priority labels, single-row header layout, and auto-collapsed summary rows for `Saved`/`Queued` proposals.
  - [ ] Slim `ConversationStreamToolbar.razor` / `ConversationStreamToolbar.razor.css` (without breaking `StageConversationViewer.razor`) and integrate compact stream toggles cleanly in Ideation.
  - [ ] Declutter `ToolCallCard.razor` / `ToolCallCard.razor.css` collapsed headers and add collapsible per-turn activity summary rendering for completed turns.
- [ ] **JS Interop & Service Worker (`src/NightCodeForge.Web/wwwroot/`):**
  - [ ] Add minimal JS interop for textarea auto-grow and splitter resize/persistence if needed; bump `CACHE_NAME` in `service-worker.js` and update `PRECACHE_URLS` for any added files.
- [ ] **Automated Verification (`tests/NightCodeForge.Web.Tests/`):**
  - [ ] Add/update unit tests for compact priority labels, activity-group aggregation, and split-pane state helpers.
  - [ ] Update and expand bUnit tests covering the single-row header/`⋯` menu, Config popover, empty-state Quick Prompts, collapsible/auto-opening side pane, compact/auto-collapsed proposal cards, unified composer, and decluttered `ToolCallCard`.
  - [ ] Pass `CssArchitectureGuardrailTests` and fast test suite (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`).
  - [ ] Pass full test suite including Playwright E2E tests (`AutonomousFeatureLifecycleTests`, `MobileResponsiveLayoutE2ETests`, `RefineInIdeationE2ETests`) per [AGENTS.md](../../AGENTS.md).
