# 📸 Step 12.51A: Frozen Showcase Host Mode & Live Telemetry Hydration

> **Phase 12 Implementation Step (Extend Features - Marketing, Documentation & Demo Ergonomics)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Step:* [Step 12.51B: Live Showcase Snapshot Curator & Automated Playwright Screenshot Pipeline](STEP_12_51B_SHOWCASE_SNAPSHOT_CURATOR_AND_PLAYWRIGHT_CAPTURE.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Web.Tests` | *Status:* Completed

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

Capturing authentic marketing screenshots or interactive demo walkthroughs from a live NightCodeForge instance requires showing every task lifecycle state simultaneously (`Suggested`, `Open`, dependency-blocked `Open`, in-flight `Running`, `WaitingForHuman`, `Ready` with diffs, `Closed`, and `Failed`) along with populated queues, telemetry, and cluster status—without background workers mutating state mid-capture.

Simply reusing global operations pause (`IOperationsControlService` / `OperationsControl.IsPaused`) or omitting Hangfire worker servers is insufficient for four architectural reasons:
1. **UI Contamination:** `OperationsControl.IsPaused` and `IsDeferredByPause` (`GetDeferredTaskCountAsync() > 0`) render prominent amber/crimson *"Global Operations Paused"* and *"Deferred Task(s) Pending Dispatch"* warning banners and buttons on [`Backlog.razor`](../../src/NightCodeForge.Web/Components/Pages/Backlog.razor), [`ActiveOperationsHero.razor`](../../src/NightCodeForge.Web/Components/Monitoring/ActiveOperationsHero.razor), and [`TopNavBar.razor`](../../src/NightCodeForge.Web/Components/Layout/TopNavBar.razor) that distort screenshots of normal operation.
2. **Mutating Startup Pipelines:** On startup, [`Program.cs`](../../src/NightCodeForge.Web/Program.cs) runs `ILlmModelCatalogService.GetDefaultModelAsync()` probing, `EnsureDefaultGlobalAgentProfilesAsync` / `EnsureDefaultWorkflowsAsync` DB seeding, `StartupRecoveryService.ReconcileWorkspacesAsync()` (converting `Running` stages/conversations to `Interrupted` and re-enqueuing active tasks), `DevQueueService.ReorderInferenceQueueByPriorityAsync()`, `TaskDiskSyncCoordinator.SynchronizeWorkspacesOnStartupAsync(...)` (with bidirectional `docs/tasks/*.md` file watchers that can overwrite curated DB state or write back to live repositories), GitHub recurring sync jobs, `TailscaleServeHostedService`, and host-level file writes (`InstanceLifecycleStateStore` writing `logs/instance-lifecycle.json` and `IApiKeyStore.GetDefaultKey()` writing `config/default-key.dat`).
3. **In-Memory Runtime State:** Top-bar worker status (`WorkerStateService`) and the `/monitoring` console (`OperationsTelemetryUiService`, `InMemoryOperationsTelemetryService`, and `ILlmGatewayService`) rely on in-memory telemetry and live gateway probes rather than SQLite alone; on a frozen cold boot they appear idle and offline.
4. **Hangfire Server Liveness Filtering:** `/dev-queue` (`DevQueueService.MapProcessing`) queries Hangfire's SQLite storage (`nightcodeforge_hangfire.db`), but rejects `Processing` jobs whose `ServerId` is absent from active `monitoring.Servers()` (when servers exist) or whose task is non-runnable, missing, or mismatched on `LastHangfireJobId` when no active server claims them—and mutates Hangfire storage via `TryDeleteStaleProcessingJob`. In showcase mode it must preserve frozen processing jobs read-only without purging them.

This step introduces an opt-in **Frozen Showcase Host Mode** for `NightCodeForge.Web`:
1. **Opt-In Isolated Activation & Live-DB Guard:** Dedicated CLI/configuration flags (`--showcase`, `--showcase-dir <path>`, `Showcase:Enabled`, `Showcase:OverlayPath`) with a fail-fast guard preventing showcase mode from booting against default live database files, and **zero UI watermarks or pause banners**.
2. **Frozen Background Execution & Write Guardrails:** Disables Hangfire worker servers, startup recovery, disk sync/watchers, GitHub sync, and Tailscale serve, while preventing interactive clicks from mutating live repositories, launching LLMs, or enqueueing real jobs.
3. **Startup Telemetry & Gateway Hydration (`showcase-overlay.json` + DB Derivation):** Hydrates in-memory `IOperationsTelemetryService` (`ActiveTasks`, `LlmCallRecord`, `ShellCommandRecord`, `ModelPreloadTelemetryRecord`) and `ILlmGatewayService` cluster/endpoint/VRAM status so `/` , `/backlog`, `/tasks`, `/inspector`, and `/monitoring` render an authentically active instance with zero live LLM/Docker/GitHub dependencies.
4. **Frozen Dev-Queue Visibility:** Preserves enqueued, processing, and workspace-lock visibility in `/dev-queue` without requiring active Hangfire worker servers.

---

## 2. Activation, Isolation & Safety Constraints

### 2.1 Configuration & CLI Activation
- Showcase mode MUST be disabled by default and strictly opt-in via configuration (`Showcase:Enabled = true`, `Showcase:OverlayPath`, `Showcase:Directory`) or host CLI arguments (e.g., `--showcase`, `--showcase-dir <path>`).
- Because `appsettings.json` defines default `ConnectionStrings:DefaultConnection` and `ConnectionStrings:HangfireConnection` and [`Program.cs`](../../src/NightCodeForge.Web/Program.cs) layers `<ContentRoot>/config/config.json` via `HostConfigurationSources.AddUserConfiguration`, showcase configuration precedence MUST enforce:
  - When showcase mode is active, skip/isolate `<ContentRoot>/config/config.json` (unless an explicit showcase config path is specified) so live user settings—such as database paths, live LLM endpoints, or Tailscale flags—cannot leak into showcase mode.
  - When `--showcase-dir <path>` (or `Showcase:Directory`) is supplied, override the `appsettings.json` default connection strings and resolve the showcase bundle files relative to that directory (yielding only to explicit CLI or environment connection-string overrides):
    - Main SQLite database: `nightcodeforge.db`
    - Hangfire SQLite database: `nightcodeforge_hangfire.db`
    - Optional runtime overlay: `showcase-overlay.json`
    - Optional bundled attachments directory: `attachments/wks/{workspaceId}/...` (resolved directly on the host filesystem via showcase-mode `IWorkspacePathResolver` so `AttachmentHostPathResolver` and `AttachmentUiService` render bundled previews/thumbnails without invoking WSL2 or `wsl.exe`)
- **Host Runtime Artifact Isolation:** When showcase mode is active, isolate `Logging:LogsDirectory` (e.g., `<showcaseDir>/logs` or an ephemeral temp directory when no directory is specified unless explicitly overridden), and bypass or isolate `InstanceLifecycleStateStore` (`instance-lifecycle.json`) and `IApiKeyStore.GetDefaultKey()` (`config/default-key.dat`) so running a showcase instance alongside a live `NightCodeForge.Web` never collides on lifecycle markers or mutates the live host's `config/` directory.

### 2.2 Fail-Fast Live Database Guard
- Because showcase mode hydrates curated/frozen state and suppresses normal recovery, accidentally booting it against a user's live production database must never happen silently.
- On startup when showcase mode is enabled, validate the resolved `DefaultConnection` and `HangfireConnection` SQLite paths before running database initialization or hydration:
  - If either path resolves to the host's default live database location (i.e., `nightcodeforge.db` or `nightcodeforge_hangfire.db` directly under `AppContext.BaseDirectory` or the development `NightCodeForge.Web` project directory) without being isolated in a distinct showcase directory/path, **fail fast** at startup with a clear domain/startup exception explaining why showcase mode refused to open the live database.
  - Per `AGENTS.md`, never fall back silently to a synthetic database or alternate path.

### 2.3 Authentic UI & Zero-Prerequisite Invariants
- **No UI Contamination:**
  - Showcase mode MUST NOT set `OperationsControl.IsPaused = true`, and MUST NOT inject "Showcase Mode" banners, badges, or watermarks into the rendered Razor UI by default. Captured views must be pixel-identical to normal NightCodeForge execution.
  - Regardless of any persisted `Operations.IsPaused` (`SystemSettings`) or `ForgeTask.IsDeferredByPause` rows in a cloned database, showcase mode's `IOperationsControlService` MUST always report `IsPaused == false` and `GetDeferredTaskCountAsync() == 0` so `#backlog-paused-banner`, `#gamer-mode-paused-card`, `#deferred-tasks-retry-card`, and `#nav-btn-retry-deferred` never render.
- **Zero External Runtime Prerequisites:** In showcase mode, `NightCodeForge.Web` MUST boot cleanly to a healthy serving state when:
  - No LLM inference backend (`Ollama`, `OllamaRouter`, or OpenAI-compatible endpoint) is reachable.
  - No container runtime (`Docker` / `Podman`) or WSL2 distribution is running (including `IWorkspacePathResolver` / `IWslMetadataService` paths).
  - No GitHub credentials, OS keyring entries (`Pmad.KeySharp`), or network connectivity are available.
  - Configured workspace `RepositoryPath` directories do not exist on disk (e.g., when a showcase bundle captured on one machine is served on another).
- Bypass or tolerate startup Git CLI preflight checks (`IGitWorkspaceManager.ValidateGitVersionAsync`) and startup LLM model-catalog network probing when showcase mode is active so startup never stalls or fails on offline/CI machines.

---

## 3. Frozen Background Execution & Side-Effect Suppression

### 3.1 Hangfire Server Suppression (Storage Retained)
- Retain `AddNightCodeForgeHangfire(...)` so `JobStorage` and Hangfire's `IMonitoringApi` remain available to `/dev-queue` and `/hangfire`.
- **Do not register or start any Hangfire background job processing servers** (`NCF-LLM-Inference-Worker`, `NCF-Utility-Worker`, or any tiered L/M/S inference servers introduced by Step 12.49B).
- Ensure no recurring Hangfire jobs are registered or triggered in showcase mode.

### 3.2 Startup Mutator Suppression
When showcase mode is active in [`Program.cs`](../../src/NightCodeForge.Web/Program.cs), skip all startup routines that probe external services or mutate task state, profiles/workflows, queues, disk files, or external integrations:
1. **`IStartupRecoveryService.ReconcileWorkspacesAsync()`:** Must be skipped so tasks with `Running` `StageExecutionRecord` / `Conversation` rows remain `Running`, containers are not reaped, and tasks are not re-enqueued.
2. **`IDevQueueService.ReorderInferenceQueueByPriorityAsync()`:** Must be skipped so curated Hangfire queue ordering and job distribution remain frozen.
3. **`TaskDiskSyncCoordinator.SynchronizeWorkspacesOnStartupAsync(...)` & `FileSystemWatcher`s:** Must be skipped so `docs/tasks/*.md` files on disk neither overwrite curated showcase database rows nor receive writes from showcase state; `ITaskMarkdownSyncService` writes must be suppressed.
4. **GitHub Sync Jobs:** Skip `GitHubIssueSyncService.SynchronizeAllRecurringJobsAsync(...)` and `GitHubTaskMirrorService.SynchronizeAllPrMergeRecurringJobsAsync(...)`.
5. **Tailscale Serve:** Skip `TailscaleServeHostedService` background host registration/startup.
6. **Startup LLM Catalog Probing & Default Profile/Workflow Seeding:** Skip startup `ILlmModelCatalogService.GetDefaultModelAsync()` probing and `EnsureDefaultGlobalAgentProfilesAsync` / `EnsureDefaultWorkflowsAsync` DB seeding so showcase mode neither stalls on offline LLM probes nor mutates curated showcase agent profiles/workflows.

### 3.3 Interactive Browsing Safety Guardrails
Because showcase mode may be browsed interactively (`serve` in Step 12.51B) for manual screenshots or demo videos:
- External side-effect and mutation adapters MUST be guarded in showcase mode so accidental clicks or page initializations cannot touch real repositories, dispatch real LLM calls, contact external APIs, or mutate showcase DB state:
  - `ITaskJobQueue` enqueue/delete and `DevQueueService` queue/task mutation actions.
  - `ITaskMarkdownSyncService` disk writes and `TaskDiskSyncCoordinator` sync calls.
  - Git workspace mutation/merge/push operations and `IGitHubPullRequestDeliveryService` (both mutating deliveries and `IsPullRequestDeliveryAvailableAsync`, avoiding OS keyring and network probes on `/review`).
  - `ILlmGatewayService.ReclaimVramAsync`, `ILlmModelPreloadService`, and `IOperationsControlService` (`PauseOperationsAsync` / `ResumeOperationsAsync`).
  - `IIdeationConversationCoordinator`: suppress `TriggerBackgroundWarmup` (which otherwise triggers git clone/WSL setup and model preloading) and guard `SendMessageAsync` / `StartTurnAsync` / `StartConversationAsync` so opening `/w/{workspaceId}/ideation` displays persisted `ConversationType.Ideation` history read-only without creating new DB rows or launching LLMs.
  - `IAttachmentIntakeService`: guard upload, host-file attach, and delete mutations while keeping read-only preview and thumbnail loading working against bundled attachments.
- Guarded operations MUST log a clear informational/warning message and either return a clean showcase-safe result or raise a clear non-fatal error surfaced via normal UI notifications—never swallow exceptions with bare `catch { }` blocks.
- Read-only UI paths—including `TaskReviewService` reading pre-snapshotted `PipelineDataBagKeys.ReviewFiles` from `ForgeTask.PipelineDataJson` and `SquashCommitSha` metadata, and `AttachmentUiService` reading bundled attachments—MUST operate normally without requiring local git worktrees or WSL2.

---

## 4. Runtime State Hydration (`showcase-overlay.json` + DB Derivation)

On startup (after database schema verification and before serving requests), a dedicated showcase hydration component initializes in-memory runtime state from the optional `showcase-overlay.json` in the showcase directory, falling back to deterministic derivation from the showcase SQLite database when overlay sections are omitted.

### 4.1 Overlay Contract (`showcase-overlay.json`)
`showcase-overlay.json` is a versioned JSON document (`schemaVersion`) with optional sections aligned with NightCodeForge's telemetry and gateway models:
- **`activeTasks`:** List of currently executing task summaries matching `ActiveTaskSummary` (`taskId`, `taskTitle`, `currentStageId`, `priority`, `queueType`, `startedAt`, `hardwareTarget`).
- **`worker`:** Optional worker/top-bar metadata matching `WorkerStatusSnapshot` / `LlmProviderOptions` (`configuredWorkerCount`, optional `branchName`, `harness`, `model`, plus optional `pendingQuestionCount` and `pendingReviewCount` overrides which otherwise derive from the showcase DB via `TaskBadgeCounter`).
- **`activeLlmCalls` / `recentLlmCalls`:** `LlmCallRecord` entries (`callId`, `model`, `targetBackend`, `startTime`, `durationMs`, `promptTokens`, `completionTokens`, `tokensPerSecond`, `promptPreview`, `completionPreview`, `status`, `errorMessage`, `reasoningTokens`, `endpoint`, `thinkingEffort`, `retryAttempt`, `maxRetries`, `lastRetryReason`, `sessionId`, `taskId`, `stageId`), plus optional forward-compatible pricing/cache fields (`cost`, `cachedInputTokens`) mapped once Step 12.47 extends `LlmCallRecord`.
- **`activeShellCommands` / `recentShellCommands`:** `ShellCommandRecord` entries (`commandId`, `commandLine`, `workingDirectory`, `startTime`, `durationMs`, `exitCode`, `status`, `outputPreview`, `errorPreview`, `recoveryStage`).
- **`latestModelPreload`:** Optional `ModelPreloadTelemetryRecord` (`model`, `selectedTarget`, `success`, `numCtx`, `keepAliveSeconds`, `durationMs`, `reason`, `timestamp`, `isActive`) for the JIT warmup badge in `ActiveOperationsHero`.
- **`gateway`:** Optional gateway and cluster telemetry snapshot matching `GatewayStatusReport` (`providerType`, `isConnected`, `baseUrl`, `version`, `fleetTargets` matching `FleetTargetStatus` with hardware hints/VRAM/latency/active model/in-flight count, and `residentModels` matching `ResidentModelInfo` for `/api/ps`).
- **`devQueue`:** Optional Dev-Queue overrides (`processingJobs` when supplementing Hangfire storage, and `activeLocks` matching `ActiveLockSnapshot` representing held workspace/task concurrency locks).

All timestamps in the overlay may be specified as ISO-8601 UTC timestamps or relative offsets so captured overlays remain clean and reproducible.

### 4.2 Worker & Live Telemetry Hydration (`IOperationsTelemetryService` & `WorkerStateService`)
- **Active Task & Top-Bar Worker Pill:**
  - When `activeTasks` is provided in `showcase-overlay.json`, register each entry in `IOperationsTelemetryService` via `RecordActiveTask(...)` (and apply `worker` metadata if provided) so `WorkerStateService` and `OperationsTelemetryUiService` immediately reflect `WorkerExecutionStatus.Running`, the active task count, active stage badge, and elapsed execution time.
  - When `activeTasks` is omitted from the overlay, derive active tasks from showcase DB tasks that have a `StageExecutionRecord` in `StageExecutionStatus.Running` or an active `Conversation` filtered strictly to `ConversationType == ConversationType.TaskStage` with `TaskId != null` and `Status == StageExecutionStatus.Running` (matching `AutonomousTaskClassifier.IsAutonomousTask`, never misclassifying `ConversationType.Ideation` sessions as running autonomous tasks) while not waiting for human input, using the task's title, stage ID, and persisted timestamps.
  - Hydrate `PendingQuestionCount` and `PendingReviewCount` from the showcase DB via `TaskBadgeCounter.ComputeCountsAsync` / `IOperationsTelemetryService.RecordPendingCounts` (unless explicitly overridden in `worker`).
- **LLM Inference Stream & Active LLM Hero (`/monitoring`):**
  - Hydrate `recentLlmCalls` and `activeLlmCalls` into `IOperationsTelemetryService` (`RecordLlmCallStarted` / `RecordLlmCallCompleted`).
  - If `recentLlmCalls` is omitted, synthesize representative recent `LlmCallRecord` entries from recent persisted `ConversationTurn` and `StageExecutionRecord` rows in the showcase DB (preserving model names, token counts, cost/cache-read metrics, and stage context) so `/monitoring` is never blank even with an empty overlay.
- **Shell & CLI Execution Stream (`/monitoring`):**
  - Hydrate `recentShellCommands` and `activeShellCommands` into `IOperationsTelemetryService`.
  - If omitted, synthesize representative `ShellCommandRecord` entries from recent persisted `ExecutionLog` / deterministic stage output records in the showcase DB.
- **Model Preload Telemetry:** If `latestModelPreload` is present in the overlay, hydrate it into `IOperationsTelemetryService` so the warmup indicator renders cleanly.

### 4.3 Gateway & Cluster Monitor Hydration (`ILlmGatewayService`)
- In showcase mode, `ILlmGatewayService` MUST be backed by a showcase implementation/decorator that serves `GetGatewayStatusAsync` and `GetResidentModelsAsync` directly from the overlay's `gateway` section without making outbound HTTP calls.
- Support all three `LlmProviderType` views (`OllamaRouter`, `Ollama`, `OpenAiCompatible`) so screenshots can showcase either local multi-GPU fleet routing or remote OpenAI-compatible endpoints.
- When `gateway` is omitted from `showcase-overlay.json`, return a healthy connected `GatewayStatusReport` matching the configured `LlmProviderType` with a sensible synthetic single-host target and empty/minimal resident model list rather than reporting `Gateway Offline`.
- `DetectProviderAsync`, `ResolveContextWindowAsync`, `ResolveThinkingCapabilityAsync`, `ResolveVisionCapabilityAsync`, `GetSessionUsageAsync`, `ReleaseSessionAffinityAsync`, and `GetRecommendationsAsync` must resolve offline from overlay/defaults without attempting network I/O.

### 4.4 Frozen Dev-Queue Hydration (`IDevQueueService`)
- `/dev-queue` MUST display all persisted Hangfire enqueued jobs (`llm-urgent`, `llm-code-review`, `llm-implementation`, `llm-task-review`, `llm-inference`, `default`, and any tiered L/M/S queues when Step 12.49B is active) and failed jobs from `nightcodeforge_hangfire.db`.
- **Processing Jobs Without Active Hangfire Server:** In normal mode, `DevQueueService.MapProcessing` rejects `Processing` jobs whose `ServerId` is absent from `monitoring.Servers()` (when servers exist) or whose task is non-runnable/missing/mismatched when no active server claims them, and calls `TryDeleteStaleProcessingJob` to purge them from Hangfire storage. In showcase mode, disable `TryDeleteStaleProcessingJob` completely, bypass server-heartbeat liveness checks, and treat processing jobs persisted in Hangfire storage (as well as any `devQueue.processingJobs` specified in `showcase-overlay.json`) as active `Running` processing items so the Processing section of `/dev-queue` reflects in-flight work accurately and read-only.
- **Workspace Concurrency Locks:** Surface `devQueue.activeLocks` (`ActiveLockSnapshot`) from `showcase-overlay.json` alongside any in-process locks in `DevQueueSnapshot.ActiveLocks` so concurrency lock visualization is testable and screenshot-ready.
- **Constructor Cap Constraint (`AGENTS.md`):** `DevQueueService` already has 10 constructor parameters (the hard cap) and must not exceed 10 constructor parameters. Implement showcase behavior via a showcase `IDevQueueService` / `IWorkspaceLockProvider` decorator or by extracting a cohesive collaborator rather than adding an 11th constructor parameter to `DevQueueService`.

---

## 5. Cross-Step Coordination Notes

- **Step 12.49A (Hot-Swap LLM Provider & Live Options Reload):** Showcase mode's offline `ILlmGatewayService` must take precedence over hot-swappable HTTP gateway facades so provider telemetry on `/monitoring` never falls back to live probing.
- **Step 12.49B (Hot-Change Concurrency & 3-Tier L/M/S Hangfire Workers):** Showcase mode must suppress all Hangfire server registrations across both single-server and tiered L/M/S worker configurations, and `DevQueueService` showcase processing-job preservation must work uniformly across all queue names.
- **Step 12.47 (OpenAI-Compatible Call Pricing & Cached Input Token Tracking):** `Conversation` and `StageExecutionRecord` already persist `Cost`, `ActualCloudCost`, and `CachedInputTokens`; hydrated `LlmCallRecord` entries must preserve optional `Cost` and `CachedInputTokens` fields when present in `showcase-overlay.json` once Step 12.47 extends `LlmCallRecord`.
- **Step 12.43 (Secure Web UI Access & User Authentication, Post-v0.1.0):** When authentication is later added, showcase mode bound to loopback must permit automated Playwright capture (Step 12.51B) without interactive login prompts blocking unauthenticated screenshot runs.
- **Step 12.51B:** Produces the self-contained showcase bundle (`nightcodeforge.db`, `nightcodeforge_hangfire.db`, `showcase-overlay.json`, and optional attachments) consumed by this step's `--showcase` / `--showcase-dir` runtime.

---

## 6. Verification & Acceptance Criteria

- [x] **Startup Guard & Isolation Tests (`NightCodeForge.Web.Tests`, `NightCodeForge.Infrastructure.Tests`):**
  - Enabling showcase mode while pointing at the default live `nightcodeforge.db` or `nightcodeforge_hangfire.db` path fails fast at startup with a descriptive error and does not open or modify the live files.
  - Booting `NightCodeForge.Web --showcase --showcase-dir <tempBundle>` ignores `<ContentRoot>/config/config.json`, isolates logs/lifecycle/default-key files outside the live host directory, and succeeds with zero Hangfire server registrations (`monitoring.Servers()` is empty), no Ollama/OllamaRouter endpoint running, no Docker daemon, no WSL2 distribution, and non-existent workspace `RepositoryPath` values.
- [x] **State Preservation & Write Suppression Tests (`NightCodeForge.Core.Tests` / `NightCodeForge.Infrastructure.Tests` / `NightCodeForge.Web.Tests`):**
  - Persisted `StageExecutionRecord` and `Conversation` rows in `StageExecutionStatus.Running` remain `Running` after showcase startup (never transitioned to `Interrupted`).
  - Persisted `docs/tasks/*.md` files on disk are not read to overwrite showcase DB tasks and are not written to during showcase startup or browsing.
  - Even when the cloned showcase DB contains `Operations.IsPaused = "true"` or `ForgeTask.IsDeferredByPause = true`, `IOperationsControlService.IsPaused` evaluates to `false`, `GetDeferredTaskCountAsync()` returns `0`, and no paused/deferred/showcase warning banner renders on `/`, `/backlog`, or `/monitoring`.
  - Guarded write adapters (`ITaskJobQueue` enqueue/delete, markdown disk sync, git mutation, `IGitHubPullRequestDeliveryService`, `IAttachmentIntakeService`, and `IIdeationConversationCoordinator` warmup/send) do not mutate external/DB state or throw unhandled silent failures; opening `/w/{workspaceId}/ideation` renders persisted ideation history read-only without invoking warmup or creating a new `Conversation`.
  - `DevQueueService` in showcase mode preserves persisted `Processing` jobs without invoking `TryDeleteStaleProcessingJob`.
- [x] **Hydration & UI Surface Tests (`NightCodeForge.Web.Tests`):**
  - With `showcase-overlay.json`: `WorkerStateService` reports `Running` with expected active tasks; `/monitoring` renders connected gateway targets, resident models, active hero cards, and LLM/shell history streams; `/dev-queue` renders enqueued, processing, failed, and active-lock entries.
  - Without `showcase-overlay.json`: `Running` `TaskStage` DB stages/conversations populate `WorkerStateService` (while `ConversationType.Ideation` rows are excluded from active autonomous tasks), recent `ConversationTurn`/`ExecutionLog` rows still populate `/monitoring` history, and `ILlmGatewayService` still reports a connected offline-safe status.
  - `/review` renders snapshotted diffs from `PipelineDataBagKeys.ReviewFiles` even when workspace repo paths do not exist on disk, and bundled attachments in `<showcaseDir>/attachments/wks/{workspaceId}/...` preview/render via showcase `IWorkspacePathResolver` without WSL2.

---

## 7. Definition of Done (DoD) Checklist

- [x] Opt-in `--showcase`, `--showcase-dir`, `--showcase-overlay`, and `--showcase-config` CLI/configuration isolation (`ShowcaseCommandLine`, `ShowcaseHostConfigurator`, `HostConfigurationSources`) with fail-fast live-DB protection (`ShowcaseLiveDatabaseGuard`) and isolated logs, lifecycle markers, and ephemeral API keys (`ShowcaseApiKeyStore`).
- [x] Frozen background execution and side-effect suppression in `Program.cs` and `ShowcaseServiceCollectionExtensions` (no Hangfire servers, startup recovery, disk sync/watchers, GitHub sync, Tailscale serve, or live config/OS-keyring writes; offline/guarded adapters for `ITaskJobQueue`, `ITaskMarkdownSyncService`, `ITaskDiskSyncCoordinator`, `IGitWorkspaceManager`, `IGitSyncService`, `IGitHubPullRequestDeliveryService`, `IGitHubTokenStore`, `IApiKeySecretStore`, `IAttachmentIntakeService`, `IIdeationConversationCoordinator`, `ITaskOrchestrator`, `ILlmGatewayService`, `ILlmModelCatalogService`, `IOpenAiEndpointProbeService`, `ILlmModelPreloadService`, `ILlmConfigurationWriter`, `ITailscaleConfigurationWriter`, `ITailscaleServeService`, `IWorkspacePathResolver`, `IWslMetadataService`, and `IOperationsControlService`).
- [x] Startup telemetry hydration (`ShowcaseTelemetryHydrator`, `ShowcaseOverlayLoader`, `ShowcaseTimestampParser`) supporting `showcase-overlay.json` and SQLite DB derivation while preserving worker badge and concurrency overrides across page refreshes (`WorkerStateService`).
- [x] Frozen read-only `/dev-queue` visibility (`ShowcaseDevQueueService`, `DevQueueMappingHelper`, `ShowcaseWorkspaceLockProvider`) preserving persisted Hangfire processing jobs and overlay locks without purging stale processing records.
- [x] All non-E2E unit, component, and host-process integration tests pass (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`, 7,087 passed, 0 failed).
