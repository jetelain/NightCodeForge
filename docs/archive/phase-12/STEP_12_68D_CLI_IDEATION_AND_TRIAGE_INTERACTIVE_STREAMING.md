# 🛠️ Step 12.68D: Headless & Interactive CLI Triage and Ideation Sessions (SSE Streaming)

> **Feature Implementation Step (Part 4 of 5 — Terminal & Agent-Driven Triage and Ideation Streaming)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite Steps:* [Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) | [Step 12.68B: Task Lifecycle Mutations, Remediation CLI & `ncf-operator` Skill](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md)  
> *Companion Steps:* [Step 12.68E: Overwatch Control Plane, Live Runtime Ops & Shared Night Watch Core Contract](STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md)  
> *Related Steps:* [Step 12.31: Interactive Ideation Agent Coordinator & Warm Execution Context](../archive/phase-12/STEP_12_31_INTERACTIVE_IDEATION_AGENT_COORDINATOR_AND_WARM_EXECUTION_CONTEXT.md) | [Step 12.13A: Ideation Backlog Mutation Tools & Prompt Policy](../archive/phase-12/STEP_12_13A_IDEATION_BACKLOG_MUTATION_TOOLS_AND_PROMPT_POLICY.md) | [Step 12.13B: Refine in Ideation Workflow & Mutation UI](../archive/phase-12/STEP_12_13B_REFINE_IN_IDEATION_WORKFLOW_AND_MUTATION_UI.md) | [Step 12.37: Companion API Key Store & Assay Handoff Endpoints](../archive/phase-12/STEP_12_37_COMPANION_API_KEY_STORE_AND_ASSAY_HANDOFF_ENDPOINTS.md) | [Step 12.38: Triage Task Lifecycle, Backlog Mutations & Inspector View](../archive/phase-12/STEP_12_38_TRIAGE_TASK_LIFECYCLE_BACKLOG_MUTATIONS_AND_INSPECTOR_VIEW.md) | [Step 12.59: Ideation Model Picker & Session Management](../archive/phase-12/STEP_12_59_IDEATION_MODEL_PICKER_AND_SESSION_MANAGEMENT.md) | [Step 12.54C: Automated Epic Goal Verification & Linked Ideation Maturation](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md) | [Step 12.35B: Idle-GPU Nightwatch Deep Transcript & Workspace Analysis](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

Today, NightCodeForge's **Stage 0 Triage** ([`ITriageService`](../../src/NightCodeForge.Core/Workflow/ITriageService.cs)) and **warm Ideation** ([`IIdeationConversationCoordinator`](../../src/NightCodeForge.Core/Interfaces/IIdeationConversationCoordinator.cs)) engines can only be interacted with interactively through the Blazor Web UI (with `/api/companion/*` offering fire-and-forget draft staging for NightCodeAssay).

This step exposes both engines cleanly over `/api/v1/*` with **Server-Sent Events (SSE) streaming** and non-deadlocking JSON modes, plus **`ncf triage`** and **`ncf ideate`** CLI commands. Power users and external AI agents can run headless scripted triage/ideation turns, answer in-flight `ask` questions, accept or discard generated `Draft` proposals, or hold a multi-turn interactive terminal REPL—all backed by the exact same SQLite `Conversation` persistence so every session remains seamlessly visible and resumable in the Web UI.

---

## 2. Triage Execution, Persistence & Streaming

### 2.1 Endpoints (`/api/v1/*`)
- **`POST /api/v1/workspaces/{id}/triage`**
  - Submits a markdown report (`reportMarkdown`, optional `title`, `baseBranch`, `origin`) to `ITriageService` without requiring a browser redirect.
  - Binds `runId` directly to the persisted `TaskOverallStatus.Triage` `ForgeTask.Id` (so status lookup and history survive host restarts).
  - Returns `202 Accepted` with `runId`, `workspaceId`, `title`, and `statusUrl`.
  - Fails fast with `404` for unknown workspace, `400` for blank report markdown, and `409` when in `Standby` ownership mode.
- **`GET /api/v1/triage/{runId}`**
  - Returns persisted triage run status (`Pending`, `Running`, `Completed`, `Failed`, `Cancelled`), timestamps, created/modified/removed task IDs, diagnostic summary, and any redacted error message.
  - Returns `404` for unknown `runId`.
- **`GET /api/v1/triage/{runId}/stream`**
  - Streams progress as SSE (`text/event-stream`) emitting typed events: `started`, `delta`, `tool_start`, `tool_result`, `completed` (including created/modified/removed task IDs), and `error`.
  - Replays persisted `ConversationTurn`s / buffered run events to late subscribers so events emitted between `POST /triage` and `GET /stream` are never lost, and closes cleanly once the terminal event is emitted.
  - **Passive Observer Disconnect:** Disconnecting `GET .../stream` **detaches the observer only**—it must **not** cancel the `202 Accepted` background triage run.
- **`POST /api/v1/triage/{runId}/cancel`**
  - Explicitly cancels an active triage run and transitions its persisted status to `Cancelled`.

### 2.2 CLI (`ncf triage`)
- **`ncf triage [--workspace <id|name>] (-f|--file <report.md> | --stdin) [--title "..."] [--base-branch <branch>] [--wait] [--stream] [--cancel-on-interrupt] [--json]`**
  - Without `--wait` / `--stream`, submits the run, prints the `runId`, and exits `0`.
  - With `--stream`, consumes `/stream` and prints live tool/progress updates until completion. On `Ctrl+C`, detaches cleanly by default and only calls `POST /api/v1/triage/{runId}/cancel` when `--cancel-on-interrupt` is explicitly passed.
  - With `--wait`, polls/streams until completion and prints the created/modified/removed task IDs (or deterministic JSON with `--json`). Exits `0` on completion, `1` on triage failure.
- **`ncf triage cancel <runId> [--json]`** — explicitly cancels an active triage run.

---

## 3. Ideation Session Management, Questions & Proposal Endpoints

### 3.1 Session CRUD Endpoints
- **`sessionId` Identifier & Metadata:** `sessionId` is the persisted integer `Conversation.Id`. Derive `updatedAt` from the latest `ConversationTurn` timestamp (falling back to `StartedAt`), and surface `modelOverride` from active session options (or persisted metadata if extended).
- **`Conversation.TaskId` Safety Rule (Refinement & Epic Sessions):** Wave 5 ([Step 12.54C](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md)) introduces Epic-linked Ideation sessions on `Conversation.TaskId`. Reuse its strict `ConversationType.StageRun` filtering on `EfCoreTaskRepository.GetConversationsAsync(taskId)` and all task-lifecycle callers (never leaking Ideation sessions into task inspector transcripts or letting task retry/rejection cancel live Ideation sessions); for non-Epic task refinement ("Refine in Ideation" per [Step 12.13B](../archive/phase-12/STEP_12_13B_REFINE_IN_IDEATION_WORKFLOW_AND_MUTATION_UI.md)), delegate directly to `IdeationRefinementService` (title-prefix convention) or confirm `StageRun` filtering is active.
- **`GET /api/v1/workspaces/{id}/ideation/sessions`**
  - Lists persisted ideation sessions for the workspace (`sessionId`, `title`, linked `taskId` if any, `modelOverride`, `hasActiveTurn`, `proposalCount`, `updatedAt`).
- **`POST /api/v1/workspaces/{id}/ideation/sessions`**
  - Creates a new ideation session backed by the exact same `Conversation` persistence used by the Web UI. Supports optional `title`, optional `taskId` (refinement), and optional `modelOverride` ([Step 12.59](../archive/phase-12/STEP_12_59_IDEATION_MODEL_PICKER_AND_SESSION_MANAGEMENT.md)).
- **`GET /api/v1/ideation/sessions/{sessionId}`**
  - Returns session metadata, sanitized message history, tool call summaries, pending `Draft` proposals, and pending questions.
- **`DELETE /api/v1/ideation/sessions/{sessionId}`**
  - Deletes the session (failing with `409 Conflict` if a turn is actively running unless cancelled first).

### 3.2 Turn Execution, Streaming, In-Flight `ask` Questions & Cancellation
- **`POST /api/v1/ideation/sessions/{sessionId}/messages`**
  - Dispatches the user prompt through [`IIdeationConversationCoordinator`](../../src/NightCodeForge.Core/Interfaces/IIdeationConversationCoordinator.cs) using the session's warm execution context.
  - Supports content negotiation via `Accept` header:
    - **`Accept: text/event-stream` (SSE Streaming):** emits typed, newline-delimited SSE events: `delta`, `reasoning`, `tool_start`, `tool_result`, `proposal_created`, `question` (including `questionGroupId` and `questions`), `completed` (including token usage and summary), and `error`.
    - **`Accept: application/json` (Non-Deadlocking JSON Mode):** awaits turn completion **unless** the agent invokes `ask` (`IdeationStreamUpdateKind.QuestionAsked`). When a question is asked, the endpoint must **not** hang indefinitely waiting on the coordinator's `TaskCompletionSource`; instead, it returns **`202 Accepted`** with `status: "waiting_for_question"`, `sessionId`, `questionGroupId`, and `questions` so the caller can submit answers and resume/stream completion.
- **`POST /api/v1/ideation/sessions/{sessionId}/questions/{questionGroupId}/answer`**
  - Unblocks a paused in-flight `ask` prompt by delegating to `IIdeationConversationCoordinator.SubmitQuestionAnswersAsync`. Returns `404`/`409` if the session or `questionGroupId` is not awaiting answers.
- **`POST /api/v1/ideation/sessions/{sessionId}/cancel`**
  - Cancels an in-flight turn (including any suspended `ask` wait) on the specified session cleanly and releases active-turn state.

### 3.3 Proposal Resolution Endpoints (`Draft` `ForgeTask` Semantics)
Proposals in NightCodeForge are persisted as `TaskOverallStatus.Draft` `ForgeTask` rows keyed by integer `ForgeTask.Id` (`proposalId` == `Draft` `ForgeTask.Id`). Note that [`IdeationProposalService`](../../src/NightCodeForge.Web/Services/IdeationProposalService.cs) is already at **10 of 10** constructor parameters (`AGENTS.md` ceiling); extract/promote reusable logic cleanly without exceeding 10 parameters.

- **`POST /api/v1/ideation/sessions/{sessionId}/proposals/{proposalId}/accept`**
  - Delegates to `IIdeationProposalService` (promoted to Core/Application layer if coupled to Web UI) to accept/promote the `Draft` `ForgeTask` into a real backlog task (syncing `docs/tasks/*.md`). Supports optional `promote: true` to promote directly to `Open`.
- **`POST /api/v1/ideation/sessions/{sessionId}/proposals/{proposalId}/reject`**
  - Delegates to `IIdeationProposalService.PurgeDraftProposalAsync`, deleting the `Draft` `ForgeTask` row and maintaining full Web UI parity (returning `409 Conflict` if active tasks depend on the draft).

---

## 4. CLI (`ncf ideate`)

- **`ncf ideate [--workspace <id|name>] [--session <id>] [--task <id>] [--title "..."] [--model <id>] [--prompt "..." | -f|--file <path> | --stdin] [--json]`**
  - **Headless / Agent Mode (when `--prompt`, `-f`/`--file`, or `--stdin` is provided):**
    - Uses `--session <id>` if supplied; otherwise creates a new session (optionally bound to `--task <id>` and `--model <id>`).
    - Executes a single turn against `/api/v1/ideation/sessions/{sessionId}/messages`.
    - In default human mode, streams markdown text and compact tool-call indicators live; with `--json`, emits a single deterministic JSON object containing `status` (`completed` | `waiting_for_question`), `sessionId`, `assistantMessage`, `toolCalls`, `proposals`, `questionGroupId`/`questions` (when paused on `ask`), and `tokenUsage` so automated agents can answer questions or resume the same session.
  - **Interactive TTY Mode (when invoked without `--prompt`/`--file`/`--stdin` in an interactive terminal):**
    - Launches a stateful terminal REPL showing streamed assistant responses, concise reasoning indicators, tool execution summaries, numbered proposal cards, and interactive prompts whenever the agent raises an `ask` question (posting answers to `.../questions/{questionGroupId}/answer` automatically).
    - Supports local REPL slash commands:
      - `/sessions` — list/switch workspace sessions
      - `/proposals` — display active `Draft` proposal cards with indices
      - `/accept <n> [--promote]` — accept proposal `<n>` (and optionally promote to `Open`)
      - `/reject <n>` — discard/purge `Draft` proposal `<n>`
      - `/answer` — re-prompt and submit answers for an active pending question
      - `/cancel` — cancel the active turn
      - `/exit` — leave the REPL cleanly (session remains persisted in SQLite and resumable from `/ideation` in Web UI or `--session <id>`)
    - If neither prompt input nor an interactive TTY is available, fail fast with exit code `2` and usage guidance.
- **`ncf ideate list [--workspace <id|name>] [--json]`** — lists persisted ideation sessions.
- **`ncf ideate delete <sessionId> --confirm [--json]`** — deletes an idle ideation session.

---

## 5. Concurrency, SSE Transport Hygiene, Redaction & Cancellation

1. **Standby Write Guard:** All mutating triage and ideation endpoints (`POST`, `DELETE`) return `409 Conflict` (`INSTANCE_STANDBY`) when ownership state is `Standby`. Session listing/reading (`GET`) remains allowed.
2. **Per-Session Single-Active-Turn Guard:** Reject concurrent `POST .../messages` requests against a session that already has an active turn with `409 Conflict` (`SESSION_TURN_IN_PROGRESS`).
3. **Idle Night Watch Preemption Compatibility:** Turns started through `/api/v1/ideation/*` must go through `IIdeationConversationCoordinator` so `HasActiveTurn` and `OnTurnActivityChanged` accurately reflect CLI-initiated activity—ensuring future idle-GPU Night Watch ([Step 12.35B](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md)) yields immediately.
4. **SSE Transport Hygiene & Streaming Secret Redaction:**
   - Set `Cache-Control: no-cache` and `X-Accel-Buffering: no` on all SSE responses.
   - Emit periodic SSE heartbeat comments (`: keepalive\n\n` every 15–30 seconds) so proxies such as Tailscale Serve do not drop idle streams during long tool calls or LLM prefill.
   - CLI streaming clients must send requests with `HttpCompletionOption.ResponseHeadersRead` and `Timeout.InfiniteTimeSpan` (relying on explicit cancellation rather than default 100s `HttpClient` timeouts).
   - Pass all streamed delta, reasoning, and tool payloads through `StreamingSecretRedactorBuffer` / `ISecretRedactor` before writing to the SSE stream.
5. **Cancellation Asymmetry:**
   - Aborting a `POST /api/v1/ideation/sessions/{sessionId}/messages` SSE connection (or pressing `Ctrl+C` in `ncf ideate`) propagates cancellation to the server-side ideation turn cleanly without leaving orphaned active-turn locks.
   - Aborting a passive `GET /api/v1/triage/{runId}/stream` observer detaches cleanly **without** cancelling the background triage run; explicit cancellation goes through `POST /api/v1/triage/{runId}/cancel`.
6. **Declarative ASP.NET Core Authorization Policies (`.RequireAuthorization(...)`):** Apply the native named policies from [Step 12.68A §2.2](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) declaratively:
   - **`ControlPlanePolicies.Read`** (`api` **OR** `api:read`): `GET /api/v1/triage/{runId}`, `GET /api/v1/triage/{runId}/stream`, `GET /api/v1/workspaces/{id}/ideation/sessions`, and `GET /api/v1/ideation/sessions/{sessionId}`.
   - **`ControlPlanePolicies.Tasks`** (`api` **OR** `api:tasks`): `POST /api/v1/workspaces/{id}/triage`, `POST /api/v1/triage/{runId}/cancel`, `POST /api/v1/workspaces/{id}/ideation/sessions`, `DELETE /api/v1/ideation/sessions/{sessionId}`, `POST /api/v1/ideation/sessions/{sessionId}/messages`, `POST /api/v1/ideation/sessions/{sessionId}/questions/{questionGroupId}/answer`, `POST /api/v1/ideation/sessions/{sessionId}/cancel`, and `POST /api/v1/ideation/sessions/{sessionId}/proposals/{proposalId}/accept|reject`.
7. **Web UI Parity:** Every session, turn, tool call, question, and accepted/discarded `Draft` proposal created through the CLI must appear identically in the Blazor Web UI (`/ideation`, `/triage`).

---

## 6. Definition of Done (DoD) Checklist

- [ ] `POST /api/v1/workspaces/{id}/triage` (persisted `runId` == `Triage` `ForgeTask.Id`), `GET /api/v1/triage/{runId}`, `GET /api/v1/triage/{runId}/stream` (replay + passive detach), and `POST /api/v1/triage/{runId}/cancel` implemented and tested.
- [ ] `ncf triage` supports `-f`/`--file`, `--stdin`, `--wait`, `--stream`, `--cancel-on-interrupt`, `--json`, and `ncf triage cancel <runId>`.
- [ ] Ideation session endpoints (`GET/POST/DELETE`), `POST .../messages` (SSE streaming + non-deadlocking `202` JSON on `QuestionAsked`), `POST .../questions/{questionGroupId}/answer`, `POST .../cancel`, and proposal `accept`/`reject` (`PurgeDraftProposalAsync`, constructor ceiling `<= 10`) implemented with `ConversationType.StageRun` isolation guaranteed.
- [ ] SSE transport headers (`Cache-Control: no-cache`, `X-Accel-Buffering: no`), 15–30s `: keepalive` heartbeats, `StreamingSecretRedactorBuffer` redaction, and `ResponseHeadersRead` / `Timeout.InfiniteTimeSpan` CLI handling verified.
- [ ] Declarative `.RequireAuthorization(ControlPlanePolicies.Read)` / `.RequireAuthorization(ControlPlanePolicies.Tasks)` policies applied and verified with `403 Forbidden` JSON tests when a read-only (`api:read`) key calls mutating triage/ideation routes.
- [ ] Standby `409 Conflict`, per-session `409 Conflict` concurrent-turn guard, and asymmetric cancellation behavior verified by automated tests.
- [ ] `ncf ideate` supports headless single-turn mode (`--prompt` / `-f` / `--stdin`, `--json` returning `sessionId` and `waiting_for_question` payloads), interactive TTY REPL with `ask` prompting and slash commands (`/sessions`, `/proposals`, `/accept`, `/reject`, `/answer`, `/cancel`, `/exit`), `ncf ideate list`, and `ncf ideate delete --confirm`.
- [ ] Sessions and proposals created via CLI verified compatible with Web UI `/ideation` persistence.
- [ ] `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes across affected test suites.
