# 🛠️ Step 12.58A: Per-Tool Rich Chat Rendering & Unified Tool Call Cards

> **Feature Implementation Step — Rich Per-Tool Previews Across Ideation, Task Inspector, Transcripts & Monitoring**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Step:* [Step 12.58B: Conversation Stream Ergonomics, Markdown Code Copy & Inspector Polish](STEP_12_58B_CONVERSATION_STREAM_ERGONOMICS_AND_INSPECTOR_POLISH.md)  
> *Related Steps:* [Step 12.3: Conversational UI Unification & Review Ergonomics](../archive/phase-12/STEP_12_3_CONVERSATIONAL_UI_UNIFICATION_AND_REVIEW_ERGONOMICS.md) | [Step 12.13A: Ideation Backlog Mutation Tools & Prompt Policy](../archive/phase-12/STEP_12_13A_IDEATION_BACKLOG_MUTATION_TOOLS_AND_PROMPT_POLICY.md) | [Step 12.44: CSS Architecture Rationalization & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | [Step 12.46A: Git Branch File Viewer](../archive/phase-12/STEP_12_46A_GIT_BRANCH_FILE_VIEWER.md) | [Step 12.46B: Context-Aware Markdown Link Builder](../archive/phase-12/STEP_12_46B_CONTEXT_AWARE_MARKDOWN_LINK_BUILDER.md) | [Step 12.62: Rich Markdown & Multiline Rendering for `ask` Tool Cards & Question Inbox](STEP_12_62_ASK_TOOL_AND_QUESTION_INBOX_MARKDOWN_RENDERING.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Status:* Planned (`v0.1.0` Pre-Release Polish — Priority 1) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Currently, [`IdeationToolCall.razor`](../../src/NightCodeForge.Web/Components/Transcripts/IdeationToolCall.razor) renders custom compact cards only for the five backlog mutation tools via [`BacklogMutationCardParser.cs`](../../src/NightCodeForge.Web/Services/BacklogMutationCardParser.cs). All other tool invocations—and every non-`ask` tool rendered inside [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor) (Task Inspector, including Stage 0 Triage) and [`Transcripts.razor`](../../src/NightCodeForge.Web/Components/Pages/Transcripts.razor) (Dialogue tab)—fall back to raw JSON `<pre><code>` blocks inside [`ToolCallCard.razor`](../../src/NightCodeForge.Web/Components/Transcripts/ToolCallCard.razor).

This forces developers to mentally unescape `\n` and `\"` strings to understand `edit` diffs, `write` payloads, `bash` commands, `web_search` results, and `request_changes` review verdicts.

This step introduces a unified, pure-C#-backed rich tool call renderer covering all 16 canonical tools in [`CanonicalToolNames.cs`](../../src/NightCodeForge.Core/Domain/CanonicalToolNames.cs) (plus aliased, ACP, and future MCP tools), reuses existing `DiffPlex`, [`ISyntaxHighlightingService`](../../src/NightCodeForge.Web/Services/ISyntaxHighlightingService.cs), [`MarkdownHelper`](../../src/NightCodeForge.Web/Services/MarkdownHelper.cs), and [`FileViewerPresentationHelper`](../../src/NightCodeForge.Web/Services/FileViewerPresentationHelper.cs), and removes remaining inline styles from `ToolCallCard.razor`.

---

## 2. Current Baseline & Target Architecture

```mermaid
flowchart LR
    Sources["Ideation.razor\nStageConversationViewer.razor\nTranscripts.razor"] --> Unified["Unified ToolCallCard.razor\n(+ ToolCallCard.razor.css)"]
    Unified --> Parser["ToolCallPresentationParser\n(Pure C#, Web/Services/)"]
    Parser --> Backlog["BacklogMutationCardParser\n(reused for 5 backlog tools)"]
    Parser --> Diff["DiffPlex + ISyntaxHighlightingService\n(edit / write / read)"]
    Parser --> Links["FileViewerPresentationHelper\n(/files deep links)"]
    Parser --> Md["MarkdownHelper\n(request_changes / load_skill)"]
    Strip["ToolActivityStrip.razor\n(Monitoring)"] --> Summary["Shared Per-Tool Summary Helper"]
    Parser --> Summary
```

---

## 3. Required Behaviors & Constraints

### 3.1 Presentation Separation & Unified Pipeline (`AGENTS.md`)
1. **Pure C# Tool Presentation Parser:**
   - Extract all tool-name canonicalization/alias resolution, argument JSON extraction, result classification, collapsed header summary formatting, and typed preview view-model mapping into a dedicated pure C# service/helper in `src/NightCodeForge.Web/Services/` (unit-testable without Blazor rendering context).
   - Extend/reuse [`BacklogMutationCardParser.cs`](../../src/NightCodeForge.Web/Services/BacklogMutationCardParser.cs) and [`ChatPresentationHelper.cs`](../../src/NightCodeForge.Web/Services/ChatPresentationHelper.cs) rather than duplicating icon tables, alias switches, or error-prefix detection.
2. **Unify `ToolCallCard` & `IdeationToolCall`:**
   - Route [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor), [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor) (including Stage 0 Triage via `/inspector/{triageTaskId}`), and [`Transcripts.razor`](../../src/NightCodeForge.Web/Components/Pages/Transcripts.razor) (Dialogue tab) through one unified tool call card component pipeline so backlog mutation cards, diffs, and skill previews render identically everywhere. (Note: [`TranscriptAnalysisViewer.razor`](../../src/NightCodeForge.Web/Components/Transcripts/TranscriptAnalysisViewer.razor) is an analytics scorecard and does not render tool cards.)
   - Add optional link-context parameters (e.g., `MarkdownLinkContext` or `WorkspaceId` / `GitRef` / `TaskId`) on [`ToolCallCard.razor`](../../src/NightCodeForge.Web/Components/Transcripts/ToolCallCard.razor) so `/files` deep links and workspace-scoped `/tasks/{id}` links work across all three callers and degrade gracefully when omitted.
   - Preserve `data-testid="backlog-mutation-card"`, `data-tool`, and original tool-name/result display compatibility for existing bUnit tests (`TranscriptComponentTests`, `TaskExecutionInspectorComponentTests`, `IdeationRefinementTests`, `MemoryPageTests`). If `ToolCallCard.razor` injects `ISyntaxHighlightingService`, update those test fixtures accordingly.
   - Keep `IdeationToolCall.razor` either retired cleanly (updating `IdeationRefinementTests` and `MemoryPageTests` per the clean-break policy in `AGENTS.md`) or reduced to a trivial forwarding wrapper only if external test callers require it.
3. **Service Constructor Rules:**
   - Keep any new DI services free of optional constructor parameters and at or below 10 constructor parameters.

### 3.2 Per-Tool Rich Rendering Matrix (`CanonicalToolNames.All` + External)

Every card renders a concise collapsed summary header and a rich expanded body:

| Canonical Tool(s) | Collapsed Header Summary | Expanded Rich Preview |
| :--- | :--- | :--- |
| **`edit`** | `✏️ edit <file> (+N -M)` (plus `replace_all` badge when set) | Syntax-highlighted unified mini-diff reusing `DiffPlex` and `ISyntaxHighlightingService` (supporting both single edit payloads and multi-chunk `edits` arrays, accepting camelCase `oldText`/`newText`/`replaceAll`, snake_case `old_text`/`new_text`/`replace_all`, and dispatcher aliases), plus a clickable `/files` link built via `FileViewerPresentationHelper.BuildFileViewerUrl`. |
| **`write`** | `📝 write <file> (N lines)` | Clickable `/files` link, line/byte count badges (line count computed from `content` in arguments since the tool result reports only byte count), and a syntax-highlighted collapsible code preview rendering unescaped file content (never raw escaped JSON strings). |
| **`read`** | `📄 read <file>:L{start}–L{end}` (or `🖼️ image`) | Clickable `/files` link and syntax-highlighted snippet with line numbers. Strip the tool's existing `"{lineNum,5} \| "` prefixes before highlighting (avoiding double line numbers/broken tokens) and derive `L{start}–L{end}` from parsed output lines when `offset`/`limit` are omitted. Because image `read` results contain metadata text (`Loaded image '...'`) rather than raw bytes, render a rich dimension/media-type metadata chip (plus an inline thumbnail only when matched to a workspace attachment). |
| **`bash`** | `⚡ bash <command preview>` + exit-code badge (`exit 0` / failure) | Terminal-style `$ <command>` block (with optional working-directory pill read from canonical `working_directory` plus `workingDirectory`/`cwd`/`workdir` aliases, and `timeout` pill when present) and clean monospace stdout/stderr output area parsing `"Exit Code: <N>"`, `[STDERR]`, `[TIMEOUT]`, and `[READ-ONLY VIOLATION]` markers from the result. |
| **`web_search`** | `🌐 web_search "<query>"` (+ result count pill) | Query header pill and structured clickable search result items parsed from the tool's **formatted plain-text output** (`[N] {Title} ({Url})` + indented snippet lines, including optional `[full content: ...]` suffix — not JSON), handling titles/URLs containing parentheses safely. Only `http` / `https` URLs may be rendered as anchors; unsafe schemes (`javascript:`, `data:`, etc.) must be neutralized to plain text. |
| **`ask`** | `❓ ask (N question(s))` | Normal `ask` calls in Ideation and `StageConversationViewer` continue rendering via `AgentQuestionTurnCard`; `ask` errors in `StageConversationViewer` and all `ask` turns in `Transcripts.razor` flow through `ToolCallCard` and should display the question count, concise prompts/options summary (rendering multiline/Markdown prompts and rationales safely via `MarkdownHelper`, aligned with [Step 12.62](STEP_12_62_ASK_TOOL_AND_QUESTION_INBOX_MARKDOWN_RENDERING.md)), and human answer or error text. |
| **`propose_tasks`** | `📋 propose_tasks (N tasks)` | Compact structured list of proposed task titles with priority pills (`P1`–`P5`) and dependency tags/chips (supporting both batch `tasks: [...]` arrays and flat single-task top-level arguments `title`, `description`, `priority`, `depends_on_ids`, `difficulty`, `attachment_ids`, and enriching with created `#id` from JSON results when available). |
| **`request_changes`** | `📝 request_changes` | Highlighted review-verdict card displaying optional `reason` (header/pill) alongside Markdown-rendered `feedback` via `MarkdownHelper` (honoring Markdig safe-HTML rules). |
| **`load_skill`**, **`read_skill_resource`**, **`run_skill_script`** | `📚 load_skill <name>` / `📖 read_skill_resource <path>` / `⚡ run_skill_script <script>` | Skill/resource metadata pill plus Markdown-rendered body (`load_skill`, handling optional YAML frontmatter `--- ... ---` cleanly, and `read_skill_resource`) or terminal-style script command & output (`run_skill_script`). Note: `read_skill_resource` and `run_skill_script` are declared in `CanonicalToolNames.All` but not yet implemented in `CanonicalAIFunctionFactory`/`ResearchAndSkillsToolModule`; parse their fields defensively/leniently. |
| **`get_task`**, **`edit_task`**, **`set_task_priority`**, **`rework_priorities`**, **`remove_task`** | Existing `BacklogMutationCard` header & task link | Reused inside the unified card pipeline so **Stage 0 Triage in Task Inspector** renders rich mutation cards identically to Ideation. |
| **Unknown / ACP / MCP tools** | `⚙️ <toolName> (<smart summary>)` | Pretty-printed indented JSON fallback preserving readability for external or future tools. |

### 3.3 Universal Card Controls, Resilience & Monitoring Integration
1. **Universal `{ } Raw` Toggle:**
   - Provide a `{ } Raw` toggle button on every tool card so developers can inspect the exact original JSON arguments and raw result string on demand without losing debugging fidelity.
2. **Preserved Metadata & Interactive Controls:**
   - Preserve existing card capabilities: **Copy Args**, **Copy Output**, **Memory badge** (`OnMemoryBadgeClick`), **Priming badge & tooltip**, **Duration / Offset**, **Running spinner**, and **Error highlighting** (auto-expanding errored or running cards).
3. **Streaming & Malformed JSON Resilience:**
   - While a tool call is actively streaming partial arguments or if an LLM emitted malformed JSON, never throw from the parser or Razor template. Gracefully degrade to the raw/partial text preview until valid JSON arrives.
4. **Monitoring `ToolActivityStrip.razor` Upgrade (In-Place):**
   - [`ToolActivityStrip.razor`](../../src/NightCodeForge.Web/Components/Monitoring/ToolActivityStrip.razor) is an existing standalone monitoring component covered by `ToolActivityStripTests.cs` (not currently mounted in `Monitoring.razor`). Update it in-place to reuse the shared concise per-tool summary helper for pill tooltips (replacing raw `preview.Substring(0, 80)`), render each pill as a clickable link navigating to `/inspector/{TaskId}` only when `TaskId > 0` (respecting workspace route helper when available), move its 9 static inline styles into `ToolActivityStrip.razor.css`, and keep `ToolActivityStripTests` passing.

### 3.4 CSS Architecture & Guardrails (`AGENTS.md`)
1. **Eliminate Inline Styles in `ToolCallCard.razor`:**
   - Move the 7 static inline `style="..."` attributes out of [`ToolCallCard.razor`](../../src/NightCodeForge.Web/Components/Transcripts/ToolCallCard.razor) into the existing [`ToolCallCard.razor.css`](../../src/NightCodeForge.Web/Components/Transcripts/ToolCallCard.razor.css) (122 lines), replacing hardcoded hex colors (`#93c5fd`, `#fca5a5`, `#86efac`) with tokens from [`theme.css`](../../src/NightCodeForge.Web/wwwroot/css/theme.css).
2. **Guardrail & Responsive Compliance:**
   - Zero `<style>` tags in `.razor` files, zero static inline `style="..."` attributes (staying well under `MaxInlineStyleAttributes = 414`, currently at `410`), zero hardcoded color literals outside `theme.css` (`NonThemeStylesheets_ContainZeroHardcodedColorLiterals`), no undefined custom properties, 4-tier responsive breakpoints (`> 1024px`, `<= 1024px`, `<= 767.98px`, `<= 479.98px`), and no `transform: scale(...)` animations on clickable controls so [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs) stays green.

---

## 4. Deliverables & Testing Checklist

- [ ] **Pure C# Presentation Layer (`NightCodeForge.Web`):**
  - [ ] Implement the unified tool call presentation parser/view-models in `src/NightCodeForge.Web/Services/` covering all 16 tools in `CanonicalToolNames.All` plus aliased/external/MCP names, reusing `BacklogMutationCardParser`, `ChatPresentationHelper`, `DiffPlex`, `ISyntaxHighlightingService`, `MarkdownHelper`, and `FileViewerPresentationHelper`.
  - [ ] Share the concise per-tool summary formatter with `ToolActivityStrip.razor`.
- [ ] **Razor Components & Scoped Styles (`NightCodeForge.Web`):**
  - [ ] Upgrade [`ToolCallCard.razor`](../../src/NightCodeForge.Web/Components/Transcripts/ToolCallCard.razor) (+ existing [`ToolCallCard.razor.css`](../../src/NightCodeForge.Web/Components/Transcripts/ToolCallCard.razor.css)) with optional link-context parameters to render rich per-tool views with universal `{ } Raw` toggle, zero static inline styles, and zero hardcoded color literals.
  - [ ] Unify tool rendering across [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor), [`StageConversationViewer.razor`](../../src/NightCodeForge.Web/Components/Monitoring/StageConversationViewer.razor) (including Stage 0 Triage backlog mutation cards), and [`Transcripts.razor`](../../src/NightCodeForge.Web/Components/Pages/Transcripts.razor) (Dialogue tab).
  - [ ] Update [`ToolActivityStrip.razor`](../../src/NightCodeForge.Web/Components/Monitoring/ToolActivityStrip.razor) in-place with tooltips, link pills to `/inspector/{TaskId}` (when `TaskId > 0`), and scoped styles in `ToolActivityStrip.razor.css`.
- [ ] **Automated Testing (`NightCodeForge.Web.Tests`):**
  - [ ] Pure C# unit tests for every canonical tool parser branch (including multi-chunk camelCase/snake_case `edit`, unescaped `write`, prefix-stripped and image `read`, `bash` `working_directory` & exit codes, plain-text `web_search` parsing & URL scheme neutralization, `ask` errors/summaries, batch and single-task `propose_tasks`, `request_changes` reason/feedback, skill tools including YAML frontmatter and defensive `read_skill_resource`/`run_skill_script`, backlog tools, unknown JSON fallback, and partial/malformed streaming JSON).
  - [ ] bUnit tests verifying rich rendering, `{ } Raw` toggle switching, preserved Copy/Memory/Priming badges, Stage 0 Triage backlog cards in `StageConversationViewer`, and `ToolActivityStrip` link/tooltip output.
  - [ ] Run [`CssArchitectureGuardrailTests`](../../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs), `dotnet test --filter "Category!=Acceptance&Category!=E2E"`, and full test suite including E2E acceptance tests per [AGENTS.md](../../AGENTS.md).
