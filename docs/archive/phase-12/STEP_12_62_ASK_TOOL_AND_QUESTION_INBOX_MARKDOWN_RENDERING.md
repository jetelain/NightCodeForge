# ❓ Step 12.62: Rich Markdown & Multiline Rendering for `ask` Tool Cards & Question Inbox

> **Feature Implementation Step — Multiline Formatting, Safe Inline Option Markdown & Context-Aware Links Across Question Surfaces**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.58A: Per-Tool Rich Chat Rendering & Unified Tool Call Cards](STEP_12_58A_PER_TOOL_RICH_CHAT_RENDERING.md) | [Step 12.58B: Conversation Stream Ergonomics, Markdown Code Copy & Inspector Polish](STEP_12_58B_CONVERSATION_STREAM_ERGONOMICS_AND_INSPECTOR_POLISH.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.46B: Context-Aware Markdown Link Builder](../archive/phase-12/STEP_12_46B_CONTEXT_AWARE_MARKDOWN_LINK_BUILDER.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.1.0` Pre-Release Polish — Priority 6) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

All interactive clarification surfaces—the Question Inbox (`/inbox` via [`QuestionCard.razor`](../../src/NightCodeForge.Web/Components/Inbox/QuestionCard.razor)), Task Inspector ([`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor)), and Ideation Chat ([`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor))—share [`AgentQuestionTurnCard.razor`](../../src/NightCodeForge.Web/Components/Monitoring/AgentQuestionTurnCard.razor).

Today, five rendering gaps make detailed agent questions difficult to read:
1. **`q.Prompt` and `q.Rationale` render as raw text inside plain `<span>` elements** with no `white-space: pre-wrap` or Markdown processing. Multiline questions (such as multi-paragraph context followed by `(A)` / `(B)` / `(C)` choices and inline `` `code` `` identifiers) collapse into an unreadable single line.
2. **`.agent-question-prompt` applies `font-weight: 600` across the entire prompt** and centers multi-question badges vertically (`align-items-center`), reducing legibility on long prompts and misaligning the `Q1` / `Q2` badges.
3. **Suggested option chips (`.agent-option-chip`) render raw text inside full-pill (`--radius-full`) buttons**, ignoring inline Markdown (backticks, bold, line breaks) and distorting on multi-sentence or multiline options.
4. **Answered user responses (`.agent-question-answer-content`) render as plain `pre-wrap` text**, even though the card's **`💻 + Code Snippet`** button inserts fenced Markdown code blocks.
5. **The external task context header link** uses hardcoded `/inspector/@TaskId.Value` instead of workspace-prefixed routing when workspace context is available.

This step fixes all five gaps through the existing safe [`MarkdownHelper`](../../src/NightCodeForge.Web/Services/MarkdownHelper.cs) pipeline and keeps option submission semantics unchanged.

---

## 2. Required Behaviors & Constraints

### 2.1 Rich Markdown Rendering for Prompt, Rationale & User Answer (`AgentQuestionTurnCard.razor`)
1. **Prompt Rendering (`.prompt-title`):**
   - Render `q.Prompt` through [`MarkdownHelper`](../../src/NightCodeForge.Web/Services/MarkdownHelper.cs) / [`MarkdownRenderer.razor`](../../src/NightCodeForge.Web/Components/Common/MarkdownRenderer.razor) (`.forge-markdown`), preserving paragraph breaks (`\n\n`), single soft line breaks (`<br />` via `.UseSoftlineBreakAsHardlineBreak()`), inline `` `code` ``, fenced code blocks (automatically inheriting Step 12.58B's Copy button), bold/italic, lists, blockquotes, and tables.
   - Align multi-question `Q1` / `Q2` badges to the top (`align-items: flex-start`) and use normal readable prose weight for Markdown body text (letting `<strong>`, headings, and `<code>` provide visual hierarchy instead of bolding the entire multi-paragraph prompt).
   - Give the prompt body `flex: 1; min-width: 0;` so wide code blocks or tables scroll horizontally inside `.agent-question-item-card` rather than overflowing the card.
2. **Rationale Rendering (`.rationale-text`):**
   - Present a compact `💡 Context / Rationale:` label alongside a `.forge-markdown` body so both short single-line and multiline/list rationales read clearly.
3. **Answered User Response (`.agent-question-answer-content`):**
   - Render answered `Answer` text via `.forge-markdown` so fenced code blocks (including snippets inserted via **`💻 + Code Snippet`**) and numbered batch responses render cleanly with formatting intact.

### 2.2 Safe Inline Markdown & Adaptive Layout for Option Chips
1. **Pure C# Inline Markdown Helper (`src/NightCodeForge.Web/Services/`):**
   - Extract safe inline Markdown formatting and option-layout classification into a dedicated pure C# helper (extending `MarkdownHelper` or adding a cohesive `QuestionPresentationHelper`, unit-testable without Blazor rendering context).
   - Format safe inline Markdown (`<code>`, `<strong>`, `<em>`, `<br />`) inside option chip labels while **strictly forbidding nested interactive `<a>` links or block `<p>` wrappers inside `<button>`** to preserve HTML5 validity and keyboard accessibility.
2. **Preserve Raw Option Values:**
   - Keep the exact raw `optionText` as the value populated into the response textarea, submitted via `OnAnswerSubmitted` / `OnBatchAnswersSubmitted`, and matched by `StageConversationParser.IsOptionSelected`. Formatted markup is strictly presentational.
3. **Adaptive Chip Geometry:**
   - Keep short single-line options as compact pill chips (`--radius-full`).
   - When an option is long (exceeding a concise length threshold) or contains a newline, switch it to a left-aligned, card-like wrapped button (`--radius-md`, `text-align: left`, `white-space: normal`, wrapping cleanly) so multi-sentence options stay legible on both desktop and mobile viewports.

### 2.3 Context-Aware Links (`MarkdownLinkContext`), Workspace Routing & Transcript Parity
1. **Optional Link & Workspace Parameters on `AgentQuestionTurnCard.razor`:**
   - Add optional `[Parameter] public MarkdownLinkContext? LinkContext { get; set; }` and `[Parameter] public int? WorkspaceId { get; set; }` parameters, degrading gracefully to `null` when omitted.
   - Pass them from [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor) (`IdeationLinkContext`), [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor) (`StageLinkContext`), and [`QuestionCard.razor`](../../src/NightCodeForge.Web/Components/Inbox/QuestionCard.razor) (constructed from `Question.ForgeTask` when present).
2. **Workspace-Prefixed Task Header Link:**
   - Route the external task context link via `WorkspaceUrlHelper.BuildPath(WorkspaceId, $"inspector/{TaskId.Value}")` when `WorkspaceId` is provided, falling back to `/inspector/@TaskId.Value` when `null`.
3. **Transcript & Failed-`ask` Parity (Step 12.58A):**
   - Ensure `ask` tool calls rendered in `ToolCallCard.razor` (in [`Transcripts.razor`](../../src/NightCodeForge.Web/Components/Pages/Transcripts.razor) Dialogue tab and failed `ask` turns in `StageConversationViewer.razor`, per [Step 12.58A](STEP_12_58A_PER_TOOL_RICH_CHAT_RENDERING.md)) also render multiline/Markdown prompts and rationales safely via `MarkdownHelper` rather than collapsing them to a single line.

### 2.4 Security, Blazor CSS Isolation & Test Compatibility (`AGENTS.md`)
1. **XSS & Link-Safety Invariants:**
   - Strictly preserve [`MarkdownHelper.cs`](../../src/NightCodeForge.Web/Services/MarkdownHelper.cs) defenses (`.DisableHtml()`, `GenericAttributesExtension` removed, unsafe URL schemes neutralized).
2. **CSS Architecture & Guardrails:**
   - Keep all component styles in [`AgentQuestionTurnCard.razor.css`](../../src/NightCodeForge.Web/Components/Monitoring/AgentQuestionTurnCard.razor.css) using tokens from [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css) — zero hardcoded color literals outside `theme.css`, zero `<style>` tags in `.razor` files, zero static inline `style="..."` attributes, 4-tier responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), and no `transform: scale(...)` animations on clickable controls.
   - Any scoped rules in `AgentQuestionTurnCard.razor.css` targeting elements generated inside `.forge-markdown` (`p`, `code`, `pre`, `ul`, `ol`, `blockquote`) must use `::deep` (or live in `wwwroot/css/base.css` with zero duplicate top-level selectors) so Blazor CSS isolation styles apply to `MarkupString` HTML and [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs) stays green.
3. **Preserved DOM Hooks & Selectors:**
   - Preserve existing selectors and attributes asserted by tests (`.prompt-title`, `.rationale-text`, `.option-btn`, `.agent-question-answer-content`, `#task-link-*`, `#badge-stage-*`, `#badge-profile-*`, `data-testid` attributes).

---

## 3. Deliverables & Testing Checklist

- [ ] **Pure C# Presentation Helper (`NightCodeForge.Web`):**
  - [ ] Add safe inline Markdown rendering for option labels (supporting `<code>`, `<strong>`, `<em>`, `<br />`; zero nested `<a>` or `<p>` tags) and long/multiline option layout classification in `src/NightCodeForge.Web/Services/`.
- [ ] **Razor Components & Scoped Styles (`NightCodeForge.Web`):**
  - [ ] Upgrade [`AgentQuestionTurnCard.razor`](../../src/NightCodeForge.Web/Components/Monitoring/AgentQuestionTurnCard.razor) and [`AgentQuestionTurnCard.razor.css`](../../src/NightCodeForge.Web/Components/Monitoring/AgentQuestionTurnCard.razor.css) to render `q.Prompt`, `q.Rationale`, and `Answer` via `.forge-markdown` (with top-aligned `Q1`/`Q2` badges, readable body weight, `min-width: 0` overflow safety, and `::deep` isolation rules), adaptive inline-formatted option chips (preserving raw `optionText`), and optional `LinkContext` / `WorkspaceId` parameters.
  - [ ] Wire `LinkContext` and `WorkspaceId` from [`QuestionCard.razor`](../../src/NightCodeForge.Web/Components/Inbox/QuestionCard.razor), [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor), and [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor), and ensure `ToolCallCard.razor`'s `ask` rendering (Step 12.58A) also preserves multiline/Markdown formatting.
- [ ] **Automated Testing (`NightCodeForge.Web.Tests`):**
  - [ ] Pure C# unit tests for inline-safe option Markdown rendering (inline `` `code` ``, `**bold**`, soft/hard line breaks, raw HTML escaping, zero `<a>` / `<p>` tags inside buttons) and long/multiline option classification.
  - [ ] bUnit tests covering multiline prompts (including multi-paragraph context + `(A)`/`(B)`/`(C)` options + inline backticks), multiline Markdown rationales, inline-code and long wrapped option chips (verifying raw `optionText` is populated and submitted), fenced-code user answers, `MarkdownLinkContext` link rewriting, and workspace-prefixed task header links.
  - [ ] Regression verification across `QuestionCardTests`, `InboxPageTests`, `IdeationPageAskToolTests`, `StageConversationViewerAskToolTests`, `IdeationCoordinatorWebIntegrationTests`, and [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs).
  - [ ] Fast test suite (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) and full test suite including E2E acceptance tests pass per [AGENTS.md](../../AGENTS.md).
