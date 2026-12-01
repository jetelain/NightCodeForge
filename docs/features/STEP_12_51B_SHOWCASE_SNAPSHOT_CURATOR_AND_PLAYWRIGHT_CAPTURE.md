# 🎬 Step 12.51B: Live Showcase Snapshot Curator & Automated Playwright Screenshot Pipeline

> **Phase 12 Implementation Step (Extend Features - Marketing, Documentation & Demo Ergonomics)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Depends On:* [Step 12.51A: Frozen Showcase Host Mode & Live Telemetry Hydration](STEP_12_51A_SHOWCASE_MODE_HOST_AND_TELEMETRY_HYDRATION.md)  
> *Project Target:* `src/NightCodeForge.Showcase.Cli`, `tests/NightCodeForge.Showcase.Cli.Tests`, `NightCodeForge.slnx` | *Status:* Completed

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

Once **Step 12.51A** enables `NightCodeForge.Web` to boot cleanly in frozen `--showcase` mode, producing website-ready screenshots still requires two error-prone manual steps if done by hand:
1. Cloning a live SQLite database without corrupting WAL state, stripping sensitive tokens/paths, pinning real tasks into every representative lifecycle status, capturing real git diffs before worktrees disappear, shifting stale timestamps forward, and building a matching `nightcodeforge_hangfire.db` + `showcase-overlay.json`.
2. Re-shooting every desktop and mobile page cleanly at HiDPI resolution whenever NightCodeForge's UI or CSS evolves.

Following the standalone tooling pattern established by [`NightCodeForge.Benchmark.Cli`](../../src/NightCodeForge.Benchmark.Cli/NightCodeForge.Benchmark.Cli.csproj) in [`NightCodeForge.slnx`](../../NightCodeForge.slnx), this step introduces a dedicated **`NightCodeForge.Showcase.Cli`** project (`ncf-showcase`) and test suite (`NightCodeForge.Showcase.Cli.Tests`):
1. **Isolated Standalone Tooling:** Keeps Playwright, database curation, and screenshot orchestration completely out of `NightCodeForge.Web` and the end-user onboarding tool `NightCodeForge.Cli` (`ncf`).
2. **Safe Live Snapshot & Declarative Curation (`snapshot`):** Clones a live instance's database via SQLite's online backup API, scrubs secrets and optional private identifiers, freezes live git diffs into `PipelineDataBagKeys.ReviewFiles`, curates all representative task lifecycle states, re-anchors timestamps to `UtcNow`, and emits a self-contained portable showcase bundle (`nightcodeforge.db`, `nightcodeforge_hangfire.db`, `showcase-overlay.json`, and copied attachments).
3. **Interactive & Automated Capture (`serve` / `capture` / `run`):** Boots `NightCodeForge.Web --showcase --showcase-dir <bundle>` on an ephemeral loopback port for interactive browsing/video recording or headless HiDPI Playwright screenshot batch export driven by a declarative shot manifest (`showcase-shots.json`).

---

## 2. Standalone Showcase CLI (`NightCodeForge.Showcase.Cli`)

### 2.1 Project Placement & Responsibilities
- Create `src/NightCodeForge.Showcase.Cli` and `tests/NightCodeForge.Showcase.Cli.Tests` and register both in [`NightCodeForge.slnx`](../../NightCodeForge.slnx).
- Reference `NightCodeForge.Core` and `NightCodeForge.Infrastructure` (plus `Microsoft.Playwright`, using lightweight CLI argument parsing aligned with `NightCodeForge.Benchmark.Cli`) so curation reuses canonical EF Core models, Hangfire SQLite queue setup, and git diff helpers rather than duplicating SQL schemas or adding unnecessary CLI package dependencies.
- Extract the pure unified-diff parser currently in [`TaskReviewService.ParseGitDiff`](../../src/NightCodeForge.Web/Services/TaskReviewService.cs) into `NightCodeForge.Core` so both `TaskReviewService` and `NightCodeForge.Showcase.Cli` share the canonical `FileDiffSummary` parser without duplication or referencing `NightCodeForge.Web`.
- Do **not** add Playwright or curation dependencies to `NightCodeForge.Web` or `NightCodeForge.Cli`.

### 2.2 Composable CLI Subcommands
1. **`snapshot`** — Reads a live instance's `nightcodeforge.db` (read-only/online-backup), optional live gateway telemetry, and a `showcase-recipe.json` curation recipe, and writes a self-contained showcase bundle directory (`--source-db`, `--recipe`, `--out-dir`, optional `--attachments-dir`, `--gateway-url`).
2. **`capture`** — Boots `NightCodeForge.Web --showcase --showcase-dir <bundle>` on a free loopback port, executes a `showcase-shots.json` manifest (or the built-in default website shot catalog) with Playwright Chromium, exports PNG/WebP assets (`--bundle`, `--shots`, `--out`, `--web-project`/`--web-dll`), writes a capture summary report JSON, and tears down the host process cleanly.
3. **`serve`** — Boots `NightCodeForge.Web --showcase --showcase-dir <bundle>` on a specified or ephemeral loopback port and keeps running until `Ctrl+C` so a human can browse interactively, take ad-hoc screenshots, or record demo videos/GIFs.
4. **`run`** — End-to-end convenience command executing `snapshot` followed by `capture` into a target asset directory (optionally writing the intermediate bundle to a temporary or retained folder).

---

## 3. Safe Live Snapshot & Declarative Curation (`snapshot` & `showcase-recipe.json`)

### 3.1 Non-Destructive Live Database Capture
- **Read-Only Live Source:** Never open the live `nightcodeforge.db` in read-write mode, and never require stopping the live NightCodeForge instance.
- **SQLite Online Backup:** Copy the live SQLite database into the bundle's staging `nightcodeforge.db` using SQLite's online backup API (`SqliteConnection.BackupDatabase`) so active WAL frames are checkpointed cleanly and consistently into the copy without touching the source WAL/SHM files.
- **Attachment Portability:** Copy each retained `TaskAttachment`'s primary file (and `MarkdownPath` file, if present) into `<bundle>/attachments/wks/{workspaceId}/{RelativePath}` (matching Step 12.51A's showcase `IWorkspacePathResolver` layout). Materialize symlinked attachments (`IsSymlink == true`) into regular copied files inside the bundle, setting `IsSymlink = false` and clearing or normalizing machine-specific `SourceRef` paths so `AttachmentHostPathResolver` and `AttachmentUiService` render attachment previews and multimodal vision evidence offline without accessing source-machine host paths.

### 3.2 Workspace/Task Selection, Secret Scrubbing & Optional Anonymization
- **Workspace & Task Filtering (`showcase-recipe.json`):**
  - Allow selecting specific workspace IDs/names and task IDs (plus optional auto-fill limits so additional rich real tasks fill out the board), or automatically selecting the richest workspaces/tasks when explicit IDs are omitted.
  - Prune unselected workspaces, tasks, orphaned attachments, and unrelated records cleanly so the bundle contains only curated showcase data.
- **Mandatory Secret Scrubbing & Pause Reset:**
  - Unconditionally scrub legacy plaintext API keys/secrets from `SystemSettings` (per `LegacyPlaintextSecretDetector`), embedded credentials in URLs (`ForgeTask.PullRequestUrl`, repository/remote URLs), and credential, bearer-token, or API-key patterns across `ExecutionLogs`, `ConversationTurns`, `ForgeTask.PipelineDataJson`, and `TaskAttachment.SourceRef` before persisting the bundle.
  - Reset global pause and deferral flags during curation: set `SystemSettings["Operations.IsPaused"]` to `"false"` (or remove it) and clear `ForgeTask.IsDeferredByPause = false` on curated tasks so snapshots captured from a paused live instance never carry pause banners or deferred retries into showcase bundles.
- **Optional Anonymization / Path Normalization:**
  - Support declarative rewrite rules in `showcase-recipe.json` (workspace display names, emojis/colors, repository paths, usernames, `Workspace.GitHubSettings` identifiers such as `RepositoryOwner`, `RepositoryName`, and `ClientId`—noting OAuth tokens live in the OS keyring rather than SQLite—and regex/literal string replacements across task titles, descriptions, logs, and diffs) so private repositories or machine-specific filesystem paths (`C:\Users\...`, `/home/...`) can be sanitized cleanly while leaving public open-source repositories untouched when desired.

### 3.3 Representative Lifecycle Coverage
`snapshot` transforms the copied database according to `showcase-recipe.json` (preferring real tasks already in the desired state, or consistently mutating designated real tasks across `ForgeTask`, `StageExecutionRecord`, `Conversation`, `Question`, and `TaskDependency`) so the curated bundle guarantees simultaneous coverage of every key UI state:

1. **`Suggested` (`TaskOverallStatus.Suggested`):** Fresh ideation/triage proposals populating the Backlog Suggested column and Ideation view.
2. **`Open` + Visual DAG (`TaskOverallStatus.Open`):** Approved backlog tasks ready to run, including at least one multi-task dependency chain ($\ge 2$ tasks linked via `TaskDependency`) so the **Visual DAG** displays directed edges, dependency badges, and blocked states.
3. **Active / In-Flight (`Reviewed` or `Implemented` with `StageExecutionStatus.Running`):** At least one task actively executing a stage (`HasExecutionRun = true`, `CurrentStageId` set, a `Running` `StageExecutionRecord` and `ConversationType.TaskStage` `Conversation`) so the top-bar worker pill, Kanban active indicator, `/inspector`, and `/monitoring` appear genuinely live.
4. **Human-in-the-Loop Blocked (`IsWaitingForHuman = true`):** A task paused awaiting human input with at least one `Pending` `Question` (including realistic single/multiple-choice options or free-text prompt) so the Home page Question Inbox alert banner and `/inbox` screen showcase HITL workflows.
5. **`Ready` with Frozen Diffs (`TaskOverallStatus.Ready` & `HasExecutionRun = true`):** At least one review-ready task with populated quality gate metrics (`tests.*`, `coverage.*`, `warnings.*`) and **real git diffs captured from the live workspace/branch/worktree/commit into `ForgeTask.PipelineDataJson` under `PipelineDataBagKeys.ReviewFiles`** before leaving the source machine. This guarantees `/review` displays full syntax-highlighted file diffs without needing live worktrees on disk.
6. **`Closed` (`TaskOverallStatus.Closed`):** Completed & merged tasks retaining `SquashCommitSha`, rich agent conversation transcripts (`ConversationTurn`), and token/cost/cache-read telemetry.
7. **`Failed` (`TaskOverallStatus.Failed`):** At least one task with realistic failure stage records and execution logs so error diagnostics and retry actions are visible in `/tasks`, `/backlog`, and `/inspector`.
8. **Active Ideation Session (`ConversationType.Ideation`, `Status = StageExecutionStatus.Running`):** Retain or curate at least one active Ideation `Conversation` for the primary showcase workspace with realistic `ConversationTurn` entries (user prompt, read-only tool calls, assistant response, and structured task proposals referencing curated tasks) so `/w/{workspaceId}/ideation` renders a populated discovery chat and proposal panel rather than an empty session.

### 3.4 Relative Timestamp Re-Anchoring
- Inspect the maximum activity timestamp across retained showcase entities (`ForgeTask.UpdatedAt`, `StageExecutionRecord`, `StageCheckpoint`, `Conversation`, `ConversationTurn`, `ForgeTaskHistory`, `Question`, `ExecutionLog`, `TaskAttachment.CreatedAt`).
- Shift all timestamps uniformly forward by `referenceNow - maxTimestamp` (where `referenceNow` defaults to `UtcNow` minus a small buffer such as 2 minutes, configurable in the recipe) so relative UI age badges read naturally (`"2m ago"`, `"18m ago"`, `"3h ago"`) while preserving exact chronological ordering and stage durations.
- **7-Day Backlog Retention Constraint:** Because [`Backlog.razor`](../../src/NightCodeForge.Web/Components/Pages/Backlog.razor) archives `Closed` / `Rejected` tasks whose `UpdatedAt` is older than 7 days (`ArchivedCutoffCount`), ensure curated `Closed` tasks intended to populate the Kanban `Closed` column have their `UpdatedAt` anchored within the 7-day retention window (e.g., `[referenceNow - 6d, referenceNow]`) while preserving internal stage/turn chronological order.
- Keep `Running` stage/task start timestamps anchored shortly before `referenceNow` so live duration counters look realistic.

### 3.5 Synchronized Hangfire Queue & Overlay Generation
- **Fresh `nightcodeforge_hangfire.db`:** Initialize a clean Hangfire SQLite database inside the bundle and populate jobs referencing the curated showcase task IDs across [`HangfireQueues`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireQueues.cs) (`llm-urgent`, `llm-code-review`, `llm-implementation`, `llm-task-review`, `default`, and tiered L/M/S queues when Step 12.49B is active)—including at least one job in `Processing` state matching the active `Running` task and an optional failed job matching a `Failed` task—so `/dev-queue` matches the Kanban/DAG board 1:1.
  - Note: Because `Hangfire.States.ProcessingState` has an internal constructor in Hangfire 1.8, seed `Processing` jobs via a custom `IState` implementation with `Name = ProcessingState.StateName` (serializing `ServerId`, `WorkerId`, and `StartedAt`) and/or emit `devQueue.processingJobs` in `showcase-overlay.json`, align the curated `Running` task's `LastHangfireJobId` with the seeded processing job ID, and set `OriginalEnqueuedAt` job parameters on enqueued jobs matching the re-anchored timeline (`FailedState` has a public constructor and can be applied directly).
- **`showcase-overlay.json` Generation:**
  - Generate `activeTasks` (and optional `worker` metadata) matching the curated `Running` task(s).
  - Synthesize `recentLlmCalls` and `recentShellCommands` from real persisted `ConversationTurn`, `StageExecutionRecord`, and `ExecutionLog` rows (shifted to the re-anchored timeline), plus an active `Running` `LlmCallRecord` and/or `ShellCommandRecord` (`activeLlmCalls` / `activeShellCommands`) matching the in-flight task.
  - Populate the `gateway` section either by capturing a live snapshot from a reachable local Ollama/OllamaRouter/OpenAI-compatible endpoint at snapshot time or from `showcase-recipe.json` defaults.
  - Optionally include `devQueue.activeLocks` (`ActiveLockSnapshot`) reflecting the active workspace/task lock of the running task, and `latestModelPreload` when appropriate.

---

## 4. Automated Playwright Screenshot Pipeline (`capture` & `showcase-shots.json`)

### 4.1 Isolated Host Lifecycle
- `capture` spawns `NightCodeForge.Web --showcase --showcase-dir <bundle>` on an ephemeral loopback port (`http://127.0.0.1:<port>`), reusing the clean process launch, HTTP readiness polling, stdout/stderr log buffering, and guaranteed process teardown pattern established in [`PlaywrightWebHostFixture`](../../tests/NightCodeForge.Web.Tests/E2E/PlaywrightWebHostFixture.cs).
- When launching a compiled `NightCodeForge.Web.dll` from build output (`--web-dll` / `--web-project`), pass `--contentRoot` pointing to the web project (or published app) directory and set `ASPNETCORE_ENVIRONMENT=Development` for build output (or launch a published output) so .NET 10 `MapStaticAssets()` resolves `NightCodeForge.Web.styles.css` and `wwwroot/css/*` cleanly.
- Never point Playwright against a user's running live instance during automated `capture`.

### 4.2 Declarative Shot Manifest (`showcase-shots.json`)
Each shot entry in `showcase-shots.json` defines:
- **`id` / `output`:** Unique shot identifier and output file path (supporting `.png` and/or `.webp`).
- **`route`:** Target relative URL supporting bundle token substitution resolved automatically from the curated SQLite database:
  - `{workspaceId}` (primary showcase workspace ID)
  - `{readyTaskId}` (primary `Ready` task for `/review`)
  - `{runningTaskId}` (primary `Running` task for `/inspector`)
  - `{closedTaskId}` (primary `Closed` task with rich transcript)
  - `{waitingTaskId}` (primary `WaitingForHuman` task)
  - `{failedTaskId}` (primary `Failed` task)
- **`viewports`:** One or more viewport profiles (e.g., `desktop` = `1440×900`, `deviceScaleFactor: 2`; `mobile` = `390×844`, `deviceScaleFactor: 2`; or custom `{ width, height, deviceScaleFactor }`).
- **`actions` (optional):** Ordered pre-capture Playwright interactions (click selector, select tab/toggle such as switching Backlog from Kanban to Visual DAG or Monitoring from LLM Stream to Shell Executions, wait for selector, expand diff/modal, scroll element into view).
- **`capture`:** Mode (`viewport`, `fullPage`, or `selector` element crop with optional padding) and optional `waitForSelector` / `stabilizeMs`.

### 4.3 Deterministic Readiness & Error Gating
Before capturing each screenshot, the pipeline MUST wait for:
1. Blazor Interactive Server circuit attachment and route render completion.
2. Disappearance of transient loading indicators/spinners (and on `/monitoring`, SignalR status settlement on `#signalr-connection-badge` so it shows `SignalR Live` rather than transient `Connecting...`).
3. Webfont readiness (`document.fonts.ready`) and SVG/layout stabilization (especially important for the Visual DAG).
4. Optional deterministic visual stabilization (emulating `ReducedMotion` and hiding blinking text carets) so consecutive captures are crisp and reproducible.
5. **Zero Silent Broken Captures:** Fail the `capture` command fast if the browser records any uncaught `pageerror`, any HTTP 5xx response, or any Blazor/UI failure or contamination state while rendering a shot—including visible `.forge-error-boundary`, visible `#blazor-error-ui`, visible `#components-reconnect-modal`, or unexpected pause banners (`#backlog-paused-banner`, `#gamer-mode-paused-card`)—outputting the failing shot ID, route, and diagnostic details.

### 4.4 Built-In Default Website Shot Catalog
When `--shots` is omitted, `capture` runs a built-in default shot catalog targeting the core showcase surfaces:

| Shot ID | Target Route / View | Viewports | Purpose |
| :--- | :--- | :--- | :--- |
| `home-overview` | `/` | Desktop (`1440×900 @2x`), Mobile (`390×844 @2x`) | Command center, Question Inbox alert, recent workspaces, worker status |
| `backlog-kanban` | `/w/{workspaceId}/backlog` | Desktop, Mobile | Full Kanban lifecycle columns (`Suggested` → `Closed`) |
| `backlog-dag` | `/w/{workspaceId}/backlog` *(click Visual DAG)* | Desktop | Interactive dependency graph with edges & blocked states |
| `review-room` | `/w/{workspaceId}/review/{readyTaskId}` | Desktop | Quality gate summary, file diff viewer, review actions |
| `question-inbox` | `/inbox` | Desktop, Mobile | Human-in-the-loop pending clarification prompt & options |
| `task-inspector` | `/w/{workspaceId}/inspector/{runningTaskId}` | Desktop | Stage pipeline timeline, live/historical execution & transcript view |
| `monitoring-live` | `/monitoring` | Desktop | Active operations hero, cluster/endpoint VRAM monitor, LLM stream |
| `dev-queue` | `/dev-queue` | Desktop | Tiered Hangfire queues, active processing job, workspace locks |
| `ideation-chat` | `/w/{workspaceId}/ideation` | Desktop | Interactive ideation conversation & structured task proposals |

Write a `capture-report.json` manifest alongside the exported images recording resolved routes, viewport pixel dimensions, file paths, and capture timestamps.

---

## 5. Verification & Acceptance Criteria

- [x] **Snapshot & Curation Tests (`NightCodeForge.Showcase.Cli.Tests`):**
  - **Live DB Immutability:** Running `snapshot` against a WAL-mode live SQLite DB leaves the source `.db` and `-wal` files untouched (identical byte checksums / modification timestamps while active writers continue committing).
  - **Secret Scrubbing, Pause Reset & Anonymization:** Verifies API keys, GitHub tokens, Bearer tokens, URL credentials, and configured private strings/paths are completely absent from every table (`SystemSettings`, `Workspaces`, `Tasks`, `ExecutionLogs`, `ConversationTurns`, `PipelineDataJson`, `TaskAttachments`) and from `showcase-overlay.json`; verifies `Operations.IsPaused` and `ForgeTask.IsDeferredByPause` are reset even when sourced from a paused DB; and verifies symlinked attachments are materialized (`IsSymlink == false`) into `<bundle>/attachments/wks/{workspaceId}/...` with scrubbed `SourceRef`.
  - **Lifecycle, Ideation & DAG Invariants:** Curated bundle contains at least one task in each required state (`Suggested`, `Open`, `Running` stage, `WaitingForHuman` with `Pending` `Question`, `Ready` with `PipelineDataBagKeys.ReviewFiles`, `Closed`, and `Failed`), valid `TaskDependency` edges, and an active `ConversationType.Ideation` (`Status == StageExecutionStatus.Running`) with populated turns/proposals.
  - **Timestamp Re-Anchoring & Retention Window:** Verifies relative durations and chronological ordering remain invariant while the latest task/stage timestamps shift cleanly to the target reference window, and curated `Closed` tasks intended for the Kanban board have `UpdatedAt` within 7 days of `referenceNow`.
  - **Hangfire Queue Sync:** Verifies generated `nightcodeforge_hangfire.db` jobs reference curated showcase task IDs across the expected `HangfireQueues` and include `Processing` state alignment (with `LastHangfireJobId` matching).
- [x] **Playwright Capture End-to-End Test (`NightCodeForge.Showcase.Cli.Tests`, `[Trait("Category", "E2E")]`):**
  - Boots `NightCodeForge.Web --showcase` via `NightCodeForge.Showcase.Cli` against a curated synthetic bundle (with no live Ollama, Docker, WSL2, or GitHub dependencies), executes the default shot catalog, and asserts:
    - Every expected PNG file exists, is non-empty, and matches expected HiDPI pixel dimensions (e.g., `2880×1800` for `1440×900 @2x`, `780×1688` for `390×844 @2x`), plus custom manifest WebP selector crop export (`RIFF....WEBP`).
    - Zero browser `pageerror` events, zero HTTP 5xx responses, zero visible `.forge-error-boundary`, `#blazor-error-ui`, or `#components-reconnect-modal` elements, and zero visible pause banners (`#backlog-paused-banner`, `#gamer-mode-paused-card`) in captured DOM.
    - `capture-report.json` is emitted cleanly and the `NightCodeForge.Web` child process exits cleanly on completion.

---

## 6. Definition of Done (DoD) Checklist

- [x] Shared canonical unified diff parser extracted to `NightCodeForge.Core` (`UnifiedDiffParser`) and reused by both `TaskReviewService.ParseGitDiff` and `ShowcaseGitDiffFreezer` (`UnifiedDiffParserTests`, `TaskReviewServiceTests`).
- [x] Standalone `NightCodeForge.Showcase.Cli` (`ncf-showcase`) and `NightCodeForge.Showcase.Cli.Tests` created and registered in `NightCodeForge.slnx` without adding Playwright/curation dependencies to `NightCodeForge.Web` or `NightCodeForge.Cli`.
- [x] Composable subcommands (`snapshot`, `capture`, `serve`, `run`) implemented (`Program`, `ShowcaseCliArgumentParser`, `SnapshotCommand`, `CaptureCommand`, `ServeCommand`, `RunCommand`).
- [x] Safe live snapshot pipeline implemented (`ShowcaseSnapshotPipeline`, `SqliteOnlineBackupService`, `ShowcaseDatabasePruner`, `ShowcaseGitDiffFreezer`, `ShowcaseAttachmentBundler`, `ShowcaseLifecycleCurator`, `ShowcaseTimestampReanchorService`, `ShowcaseScrubber`, `ShowcaseHangfireSeeder`, `ShowcaseLiveGatewayProbe`, `ShowcaseOverlayGenerator`).
- [x] Isolated showcase host runner and deterministic Playwright capture pipeline implemented (`ShowcaseWebHostLocator`, `ShowcaseWebHostProcess`, `ShowcaseBundleTokenResolver`, `DefaultShowcaseShotCatalog`, `ImageDimensionReader`, `PlaywrightCaptureRunner`), plus `IGitWorkspaceManager` Singleton registration fix in `ShowcaseServiceCollectionExtensions` for `Development` DI scope validation.
- [x] All solution non-E2E tests (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`: 7,105 passed, 0 failed) and Showcase CLI unit/integration/E2E tests (`NightCodeForge.Showcase.Cli.Tests`: 16 passed, 0 failed) pass cleanly.
