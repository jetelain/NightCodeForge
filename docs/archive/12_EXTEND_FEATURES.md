# 🧩 Phase 12 (Archive): Completed Features & Integrations

> **Archived Feature Specifications**  
> *Parent Index:* [docs/PLAN.md](../PLAN.md) | *Archive Index:* [docs/archive/README.md](README.md) | *Remaining Features:* [docs/features/README.md](../features/README.md)  
> *Status:* Completed Steps Archive | *Target Framework:* .NET 10 (C# 13)

---

## 1. Overview

This document archives the **completed feature steps** from Phase 12. All remaining planned and active feature specifications now reside in **[`docs/features/README.md`](../features/README.md)**.

---

## 2. Completed Feature Steps (Archive)

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.1A** | [🔗 Step 12.1A: Backlog Context Digest, Agent Dependency Directives & In-Tool Cycle Rejection](phase-12/STEP_12_1A_BACKLOG_CONTEXT_DIGEST_AND_IN_TOOL_CYCLE_REJECTION.md) | `IWorkspaceBacklogSummaryService` (`<existing_workspace_tasks>` top 20 active tasks in Layer 3 so Ideation immediately knows `#ID`, title, status, priority, and dependencies), numeric `#ID` resolution in `IdeationProposalViewModel`, and immediate in-tool cycle rejection via `ITaskMarkdownValidator` in `CanonicalTools`. | Completed |
| **12.1B** | [🔗 Step 12.1B: Dynamic Task Suspension on Unclosed Prerequisites & UI Blocker Badges](phase-12/STEP_12_1B_ORCHESTRATOR_PREREQUISITE_SUSPENSION_AND_BLOCKER_UI.md) | Post-Stage-1 prerequisite audit in `TaskOrchestrator` via `ITaskMergeAndCascadeCoordinator` (suspending to clean pre-Stage-1 `Open` state, cleaning container/worktree, and deleting stale `feature/task-{id}` branch via `ITaskWorkspacePreparer` so DAG cascade re-branches cleanly), `TaskDependencyPresentationHelper`, and `⏸️ Blocked on #X` badges & suspension banners in `KanbanCard.razor`, `TaskDetail.razor`, & `TaskDetailDrawer.razor`. | Completed |
| **12.2A** | [📎 Step 12.2A: Attachments Store, Intake Service & MarkItDown Conversion](phase-12/STEP_12_2A_ATTACHMENTS_STORE_INTAKE_AND_MARKITDOWN.md) | `TaskAttachment` (`ContentKind`, `MediaType`, `WidthPx`, `HeightPx`) & `TaskAttachmentLink` EF Core migration, `manifest.json`, `IAttachmentIntakeService` (file drop, WSL2 POSIX symlink mapping `/mnt/c/...`, SSRF-guarded URL capture, SHA-256 dedup, magic-byte image passthrough, `Pmad.Markitdown` companion generation), and read-only Docker mount (`/workspace/attachments:ro`). | Completed |
| **12.2B** | [📎 Step 12.2B: `/workspace/attachments` Read/Bash Access, Citation Links & Prompt Digest Injection](phase-12/STEP_12_2B_AGENT_ATTACHMENT_TOOLS_AND_PROMPT_DIGEST.md) | Agents inspect `/workspace/attachments/` via canonical `read`/`bash` across `ContainerSandbox`, `WslDirect`, and `BareHost` (with broken-symlink `AttachmentTargetNotFoundException` guards in `WorkspaceFileToolModule.ReadAsync`, Stage 0 Triage mount exclusion, `@attachment:{id}` citation linking, and `<workspace_attachments>` / `<task_attachments>` Layer 3 prompt digests). | Completed |
| **12.2C** | [📎 Step 12.2C: Attachments Web UI (Ideation Drop Zone, Preview Drawer & `/tasks/new` Picker)](phase-12/STEP_12_2C_ATTACHMENTS_WEB_UI_AND_TASK_PICKER.md) | Ideation chat drop zone + "Attach Host File" input + attachment status/symlink chips, Workspace Attachments panel, `AttachmentPreviewDrawer.razor` (Markdown + inline image preview), `/tasks/new` Attachments picker, and user-only delete with link-impact confirmation. | Completed |
| **12.3** | [🎨 Step 12.3: Conversational UI Unification, Review Room & Task Detail Ergonomics, Inspector Grouping & Running State Hygiene](phase-12/STEP_12_3_CONVERSATIONAL_UI_UNIFICATION_AND_REVIEW_ERGONOMICS.md) | Reuse `AgentQuestionTurnCard` in `/inbox`, fix `PipelineStepper` false "Pending" state during active runs, unify `StageConversationViewer` with `Ideation` compact bubble layout, provide sticky file tree with `/inspector` and `/tasks/{id}` links, hierarchical tree view preventing path truncation, DiffViewer syntax highlighting, in-flight task display in live telemetry, `<optgroup>` status grouping in Task Inspector, strict pending reviews filtering in Review Room, dedicated "Changes" diff tab in Task Details with "Open in Review Room" button, and pulsing running markers on Kanban cards. | Completed |
| **12.5A** | [🔌 Step 12.5A: ACP Harness Catalog, Antigravity (`agy acp`) Authentication & Container-Ready Rework (with `PiRpc` Removal)](phase-12/STEP_12_5A_ACP_HARNESS_CATALOG_ANTIGRAVITY_AND_CONTAINER_REWORK.md) | Removes `PiRpc`, introduces `IAcpHarnessCatalogService` with Google Antigravity (`agy acp`) discovery, auth check, tier & model catalog, reworks `AcpAgentHarness` JSON-RPC protocol & SQLite conversation recording, and bind-mounts `~/.local/bin/agy` & `~/.gemini` into `ContainerSandbox`. | Completed |
| **12.5B** | [🧠 Step 12.5B: Task Difficulty Classification & Role-Based Harness/Model Escalation Matrix](phase-12/STEP_12_5B_TASK_DIFFICULTY_AND_ROLE_ESCALATION_MATRIX.md) | `TaskDifficulty` (`Standard`, `Difficult`, `Expert`), Role-Based Difficulty Matrix (`Architecture & Review` vs `Coder / Implementation` across `Crucible` and `Antigravity ACP`), Stage 1 dynamic difficulty upgrades, harness-aware JIT preload skipping, and UI difficulty badges. | Completed |
| **12.6** | [🧹 Step 12.6: Smart CLI & Build Tool Output Filtering, `/tmp` Offload & Unified Output Limits](phase-12/STEP_12_6_SMART_CLI_AND_BASH_OUTPUT_FILTERING.md) | `ICliOutputFilterRegistry` (`DotNetCliOutputFilter`, `NodeTscCliFilter`, `CargoCliFilter`), always-on `/tmp/bash-*.txt` raw output offload across `Standard` and `RestrictedReadOnly` scopes, unified `WorkflowDefaults.MaxToolInlineChars = 51_200` (`50 KB`) across `bash`/`read`/`web_search`, `SmartCliOutputFiltering` flag replacing `StructuredDiagnosticExtractor`, and filtered deterministic stage priming. | Completed |
| **12.8A** | [📱 Step 12.8A: Mobile-Responsive Layout, Navigation Drawer & Touch Ergonomics](phase-12/STEP_12_8A_MOBILE_RESPONSIVE_LAYOUT_AND_TOUCH_ERGONOMICS.md) | Off-canvas hamburger navigation drawer (`< 768px`), compact tablet sidebar (`768px–1024px`), `100dvh` & safe-area insets, $\ge 44\times 44\text{px}$ touch targets, mobile pane switcher in `Ideation.razor`, `/inbox?taskId=` deep-linking, mobile bottom-sheet `TaskDetailDrawer.razor`, card-stack layouts for Home/DevQueue/Review/Inspector, and multi-viewport Playwright E2E tests ($375\times 667$, $390\times 844$, $768\times 1024$). | Completed |
| **12.8B** | [📱 Step 12.8B: Installable Progressive Web App (PWA) Manifest & Service Worker Shell](phase-12/STEP_12_8B_PROGRESSIVE_WEB_APP_MANIFEST_AND_SERVICE_WORKER.md) | `manifest.webmanifest`, `icon-192.png` / `icon-512.png`, `service-worker.js` static shell caching (bypassing `/_blazor`, `/hubs/`, `/hangfire`), CSP `manifest-src 'self'`, and `App.razor` registration. | Completed |
| **12.8C** | [🔔 Step 12.8C: Web Worker Notifications, SignalR Catch-Up & Per-Subject Preferences](phase-12/STEP_12_8C_WEB_WORKER_NOTIFICATIONS_AND_SUBJECT_PREFERENCES.md) | `notifications.js` (`ServiceWorkerRegistration.showNotification`), `notificationclick` deep-linking, `WebNotificationService` with SignalR + wakeup catch-up and deduplication, `NotificationPreferences` (`localStorage`), and `WebNotificationsSettingsTab.razor`. | Completed |
| **12.11A** | [🐙 Step 12.11A: GitHub App Device Flow, KeySharp OS Keyring Token Store, REST Client & Workspace Settings UI](phase-12/STEP_12_11A_GITHUB_CLIENT_DEVICE_AUTH_AND_SETTINGS.md) | GitHub App Device Flow (`IGitHubDeviceAuthService`, `ClientId = "Iv23lienpd2ZF3rkKyfg"`), 8h refresh rotation, `Pmad.KeySharp` OS keyring token store (`IGitHubTokenStore`), `IGitHubClientService`, `GitHubIntegrationSettings`, and `GitHubSettingsTab.razor`. | Completed |
| **12.11B** | [🐙 Step 12.11B: GitHub Outbound Pull Request Delivery (`MergeMode.ExternalPullRequest`)](phase-12/STEP_12_11B_GITHUB_PULL_REQUEST_DELIVERY.md) | `MergeMode.ExternalPullRequest`, `MergeModeHelper`, `GitCliRunner` auth header redaction & `-c` network timeouts, `PullFromHostAsync` ancestor check, raw-URL explicit ref lease push (`ncf/{login}/task-{id}` excluding local `docs/tasks/*.md`), non-destructive Stage 6 delivery failure recovery, `CloseExternallyMergedTaskAsync` DAG cascade closure, and Review Room PR UI. | Completed |
| **12.11C** | [🐙 Step 12.11C: GitHub Untrusted Issue Intake & Automated Triage (`GitHubIssueSyncService`)](phase-12/STEP_12_11C_GITHUB_UNTRUSTED_ISSUE_INTAKE_AND_TRIAGE.md) | `GitHubIssueSyncService` routing external issues to `ITriageService.TriageExternalReportAsync` (`RestrictedReadOnly`, with multi-user `GitHubIssueTriageScope` assignee filtering, `AirGappedMode` & concurrency guards, cross-instance `ncf:*` labels & `TriagedIssueNumbers` local 0-proposal watermark). | Completed |
| **12.11D** | [🐙 Step 12.11D: GitHub Bi-Directional Task Mirroring, Multi-User Issue Claiming & PR-Merge Closure (`GitHubTaskMirrorService`)](phase-12/STEP_12_11D_GITHUB_TASK_MIRRORING_AND_MULTI_USER_CLAIMING.md) | `GitHubTaskMirrorService` with pre-flight issue claim checks (suspending with an actionable `/inbox` `Question` or cancelling on conflict), auto-assign, `ncf:*` status labels (with 1:N sibling task closure guard), milestone comments, and shared `CloseExternallyMergedTaskAsync` PR-merge closure + DAG cascade unblocking. | Completed |
| **12.13A** | [📋 Step 12.13A: Ideation Backlog Mutation Tools & Zero-Surprise Prompt Policy](phase-12/STEP_12_13A_IDEATION_BACKLOG_MUTATION_TOOLS_AND_PROMPT_POLICY.md) | `TaskCannotBeModifiedException`, `IBacklogMutationToolService` (`get_task`, `edit_task`, `set_task_priority`, `rework_priorities`, `remove_task`) in `CanonicalTools` with DAG cycle validation, `AuditActors.IdeationAgent` audit logs, markdown disk sync, upfront functional ambiguity resolution prompt policy, and `skills/ncf-backlog/SKILL.md` alignment. | Completed |
| **12.13B** | [📋 Step 12.13B: "Refine in Ideation" Workflow & Mutation Tool Cards (Web UI)](phase-12/STEP_12_13B_REFINE_IN_IDEATION_WORKFLOW_AND_MUTATION_UI.md) | Unified **"💡 Refine in Ideation"** button on `TaskDetail.razor` and `TaskDetailDrawer.razor` routing to `/w/{wsId}/ideation?taskId={id}` with pre-seeded refinement conversation, compact mutation tool call cards in `Ideation.razor`, and LLM-free Playwright E2E tests. | Completed |
| **12.14** | [📦 Step 12.14: Global Skills Injection & Stack-Specific Tool Provisioning (csnav, mdfetch, codecondenser)](phase-12/STEP_12_14_GLOBAL_SKILLS_INJECTION_AND_STACK_TOOLING.md) | Central global skills store (`~/.nightcodeforge/skills/`), stack-driven skill mapping via `CodeStackPresets`, transparent worktree injection (symlink / bind-mount with zero git pollution), and integration of `csnav` (C# navigation & BCL/NuGet decompiler), `mdfetch` (markdown fetcher), and `codecondenser` (clone detection). | Completed |
| **12.16A** | [🔒 Step 12.16A: Basic Tailscale Connectivity (`TailscaleServeHostedService` & Forwarded Headers MVP)](phase-12/STEP_12_16A_TAILSCALE_SERVE_SERVICE_AND_FORWARDED_HEADERS.md) | `ForwardedHeadersOptions` (`X-Forwarded-For`, `X-Forwarded-Proto`) in `Program.cs` for reverse-proxy compatibility, `TailscaleServeHostedService` (`tailscale serve` device or `svc:ncf` mode, dynamic Kestrel port detection, `--tailscale` CLI / `config.json` activation, graceful shutdown reset), and Playwright reverse-proxy header E2E verification. | Completed |
| **12.16B** | [🔒 Step 12.16B: Tailscale Settings UI, QR Code Mobile Onboarding & Live Mesh Status](phase-12/STEP_12_16B_TAILSCALE_SETTINGS_UI_AND_LIVE_STATUS.md) | `TailscaleSettingsCard.razor` in `/settings` with hot-apply controls (`svc:ncf` vs Device Node), live daemon status pill, MagicDNS URL copy button, and inline SVG QR code for instant mobile onboarding. | Completed |
| **12.17** | [📜 Step 12.17: Follow Trail Auto-Scroll & Bottom-Right Action in Task Execution Inspector & Reasoning Trace](phase-12/STEP_12_17_FOLLOW_TRAIL_AUTO_SCROLL_INSPECTOR_AND_REASONING_TRACE.md) | Universal reasoning trace auto-scroll tracking in Ideation Chat and Task Execution Inspector, mounting a floating follow-trail button at the bottom-right of `StageConversationViewer`, dual-tier pinning of stream and open `.think-content`, non-intrusive decoupling on manual upward scroll, and bUnit test coverage. | Completed |
| **12.19** | [🛡️ Step 12.19: Air-Gapped & Offline Web Application Hardening](phase-12/STEP_12_19_AIR_GAPPED_OFFLINE_WEB_APP_HARDENING.md) | Total elimination of external Google Fonts and CDN dependencies; local bundling of Inter and JetBrains Mono WOFF2 typography with native system fallbacks; strict Content Security Policy (CSP) guardrails; zero-telemetry privacy guarantee; and automated static analysis subresource tests. | Completed |
| **12.20A** | [🛡️ Step 12.20A: Air-Gapped Mode & External Web Search Deactivation](phase-12/STEP_12_20A_AIR_GAPPED_MODE_AND_WEB_SEARCH_DEACTIVATION.md) | `SecurityOptions.AirGappedMode` (`NCF_AIR_GAPPED=true`), `AirGappedOperationException`, omitting `web_search` in `CanonicalAIFunctionFactory`, and Air-Gapped warning banner in `WebSearchSettingsTab.razor`. | Completed |
| **12.24** | [🔍 Step 12.24: Home Page Pending Human Code Review Tasks](phase-12/STEP_12_24_HOME_PAGE_PENDING_HUMAN_CODE_REVIEW_TASKS.md) | `HomePendingReviewItem` aggregation in `HomeDashboardBuilder`, top Command Center **Review Room** button & badge (`#home-review-btn`), independent clickable `🔍 Review: N` badges on workspace summary cards, dedicated **Tasks Awaiting Human Code Review** section (`#home-pending-reviews-section`) with 1-click `🔍 Review & Merge` deep-links, and LLM-free Playwright E2E tests. | Completed |
| **12.25A** | [⚡ Step 12.25A: Configurable $N$-Worker LLM Inference Concurrency & Multi-Task Telemetry](phase-12/STEP_12_25A_CONCURRENT_INFERENCE_WORKERS_AND_MULTI_TASK_TELEMETRY.md) | Configurable `MaxConcurrentInferenceTasks` (`WorkerCount = N`, `1..16`) in `LlmProviderOptions` and `HangfireConfigurationExtensions.CreateLlmInferenceServerOptions`, plural active telemetry APIs (`GetActiveTasks()`, `GetActiveLlmCalls()`, `GetActiveShellCommands()`) in `IOperationsTelemetryService`, SQLite `busy_timeout = 30000` hardening, and `BareHost` workspace-level serialization guard. | Completed |
| **12.25B** | [⚡ Step 12.25B: Multi-Worker Telemetry UI, Worker Status Cards & Concurrency Settings](phase-12/STEP_12_25B_MULTI_WORKER_TELEMETRY_UI_AND_CONCURRENCY_SETTINGS.md) | Multi-slot state tracking (`ActiveLlmCalls`, `ActiveShellCommands`, `ActiveTasks`) in `OperationsTelemetryUiService` and `WorkerStateService`, multi-operation rendering in `ActiveOperationsHero.razor` and `WorkerStatusCard.razor` (showing concurrent `OllamaRouter` node streams & `N / M` worker utilization), and `MaxConcurrentInferenceTasks` configuration in `/settings`. | Completed |
| **12.26** | [🎨 Step 12.26: Workspace Visual Identity — Custom Emoji, Color Code & Settings Management](phase-12/STEP_12_26_WORKSPACE_EMOJI_COLOR_CODE_AND_SETTINGS.md) | Custom workspace emoji and hex color codes across navigation bar, workspace cards, and drawer headers; EF Core migration for `Workspace.Emoji` and `Workspace.ColorCode`; `WorkspacePresentationHelper` with luminance contrast calculation and curated palette swatches; interactive visual identity editor in `WorkspaceSettingsTab.razor`; and browser Playwright E2E tests. | Completed |
| **12.27** | [🧠 Step 12.27: Dynamic Ollama & OllamaRouter Thinking Effort Discovery & Mapping (`/api/show`)](phase-12/STEP_12_27_DYNAMIC_OLLAMA_THINKING_EFFORT_MAPPING.md) | Dynamic capability discovery via `POST /api/show` parsing of `thinking.values` & `thinking.default` in `OllamaShowParser`, `ModelThinkingCapability` metadata, `OllamaThinkingEffortMapper` (dynamic mapping of `None`/`Low`/`Medium`/`High` to `false`, boolean `true`, or ranked string levels like `"xhigh"`), and capability caching. | Completed |
| **12.29** | [🚀 Step 12.29: Smart OllamaRouter Model Preload & Context-Intent Warmup](phase-12/STEP_12_29_SMART_ROUTER_MODEL_PRELOAD_AND_CONTEXT_INTENT.md) | JIT model preloading with explicit `contextIntentTokens` via `POST /api/router/models/{model}/preload`, letting OllamaRouter select the optimal target node (idle-first, server-class for high context), `/api/ps` residency confirmation, and placement telemetry broadcasting. | Completed |
| **12.30** | [📋 Step 12.30: Tasks QoL — 24h Failed/Closed Highlights, 7-Day Backlog Cutoff, All-Tasks List Page & Inspector Ordering](phase-12/STEP_12_30_TASKS_QOL_RECENT_HIGHLIGHTS_ALL_TASKS_LIST_AND_INSPECTOR_ORDERING.md) | Highlight `Failed` and `Closed` tasks from the last 24 hours with badges in Kanban and Visual DAG plus a dedicated section on the Home page (`Home.razor`); hide tasks closed > 7 days ago from Kanban and DAG (preserving prerequisite resolution) while introducing a full searchable/sortable **All Tasks** list page (`/tasks`); and add a dedicated `❌ Failed` section with deterministic `#ID` sorting to the Task Inspector dropdown (`TaskInspectorGroupingHelper`). | Completed |
| **12.33A** | [🚀 Step 12.33A: OllamaRouter Session Affinity Lease Release & Session Cost Tracking Engine](phase-12/STEP_12_33A_OLLAMAROUTER_SESSION_AFFINITY_RELEASE_AND_COST_COLLECTION.md) | Gateway integration for OllamaRouter `POST /api/router/sessions/affinity/release` and `GET /api/router/monitor/sessions/{id}`, delta-based session cost accounting (preventing double-counting across resumed turns and stage retries), automatic affinity release on conversation end, and EF Core persistence on `StageExecutionRecord` and `Conversation`. | Completed |
| **12.33B** | [📊 Step 12.33B: Task Estimated Cost Telemetry, Roll-up Aggregates & UI Presentation](phase-12/STEP_12_33B_TASK_ESTIMATED_COST_TELEMETRY_AND_UI_PRESENTATION.md) | Task-level cost roll-up (`TaskCostSummary`), presentation separation with `TaskCostPresentationHelper`, estimated task cost and breakdown tooltips in `TaskDetail.razor` & `TaskDetailDrawer.razor`, per-stage timeline cost badges, Kanban card cost chips, Ideation session cost indicators, and live activity streaming. | Completed |
| **12.35A** | [📊 Step 12.35A: Deterministic Transcript Friction Categorization, Actionable Breakdowns & Recent-Session Windowing](phase-12/STEP_12_35A_TRANSCRIPT_FRICTION_CATEGORIZATION_AND_RECENT_WINDOW.md) | Deterministic categorization of recommendations (`UserCodebase` vs `NightCodeForge`), structured breakdowns for high-friction/split-candidate files, failing tools, failing/hanging bash commands, and compiler error codes, plus recent-transcript windowing (default `50`) across `TranscriptAnalysisService`, UI, and CLI. | Completed |
| **12.36A** | [🧱 Step 12.36A: Declarative Sandbox Mount Table, Async Environment Provisioning & Container Lifecycle Redesign](phase-12/STEP_12_36A_DECLARATIVE_SANDBOX_MOUNT_TABLE_AND_CONTAINER_LIFECYCLE_REDESIGN.md) | `SandboxScopeDescriptor` (`WorkspaceClone`, `TaskWorktree`, `SystemNightwatch`), symlink-free declarative `SandboxMountTable` & `ISandboxPathResolver`, singleton async `IExecutionEnvironmentProvider` (`GetEnvironmentAsync`), `-ro` container isolation, and decomposition of `NightCodeForgeContainerExecutor` (`ContainerMountAndDriftBuilder`, `PersistentContainerShellSession` with `\x03` `SIGINT` recovery). | Completed |
| **12.36B** | [🧰 Step 12.36B: `CanonicalTools` Modular Decomposition, Composable Tool Modules & Unified Interruption Pipeline](phase-12/STEP_12_36B_CANONICAL_TOOLS_MODULAR_DECOMPOSITION_AND_INTERRUPTION_PIPELINE.md) | Decomposition of `CanonicalTools` into cohesive `IAgentToolModule` units (`WorkspaceFile`, `SandboxBash`, `WorkflowInteraction`, `BacklogManagement`, `ResearchAndSkills`, with per-call `IServiceScopeFactory` DB hygiene and plug-in `AdditionalModules`) and `ToolTurnInterruptionController` for clean `FunctionInvokingChatClient` turn unwinding. | Completed |
| **12.37** | [🧪 Step 12.37: Companion API Key Store (`default-key.dat`) & NightCode Assay Handoff Endpoints (`/api/companion/*`)](phase-12/STEP_12_37_COMPANION_API_KEY_STORE_AND_ASSAY_HANDOFF_ENDPOINTS.md) | `Pmad.LocalApi.Security` (`IApiKeyStore`, `IKeyProtector`, `ApiKeyHeaderParser`) managing `config/default-key.dat` & `config/api-keys.json`, `CompanionApiKeyEndpointFilter`, `/api/companion/config` & `/api/companion/workspaces` discovery endpoints, `POST /api/companion/workspaces/{id}/triage` & `/ideation` handoff (`ICompanionTriageDraftStore`), and `?draftId={id}` deep-linking in `Triage.razor` & `Ideation.razor`. | Completed |
| **12.38** | [🛡️ Step 12.38: Triage Task Lifecycle, Verbatim Intake Persistence, Scoped Backlog Mutations & Inspector Visibility](phase-12/STEP_12_38_TRIAGE_TASK_LIFECYCLE_BACKLOG_MUTATIONS_AND_INSPECTOR_VIEW.md) | Non-backlog `TaskOverallStatus.Triage` session task with verbatim intake persistence and prompt-injection isolation, triage-scoped `propose_tasks`/`get_task`/`edit_task`/`remove_task` (`BacklogMutationSessionPolicy.ForTriage`), single-stage Task Inspector view without `<PipelineStepper>`, and live **"Watch Live in Task Inspector (#ID)"** link in `Triage.razor`. | Completed |
| **12.31** | [💡 Step 12.31: Interactive Ideation Agent Coordinator & Warm Execution Context](phase-12/STEP_12_31_INTERACTIVE_IDEATION_AGENT_COORDINATOR_AND_WARM_EXECUTION_CONTEXT.md) | Replace `IIdeationService` with singleton `IIdeationConversationCoordinator` managing warm `CanonicalToolsetSession`/`HarnessAgent` contexts, 48k model preload on page open, structured SQLite turn persistence surviving browser reloads mid-turn, non-blocking disk sync, and thin `Ideation.razor` presentation separation. | Completed |
| **12.2D** | [👁️ Step 12.2D: Multimodal Vision Support, In-Loop Image Inspection & Context Compaction](phase-12/STEP_12_2D_MULTIMODAL_VISION_AND_IN_LOOP_IMAGE_INSPECTION.md) | Zero-KV-loss native multimodal vision via `OllamaShowParser`/`ModelCapabilityProfile` discovery + `ModelVisionNotSupportedException`, `SixLabors.ImageSharp` downscaling in canonical `read` + `MultimodalToolInjectionChatClient`, upfront image turns in Ideation & `AcpAgentHarness` (keeping Stage 0 Triage isolated), tile-based `ModelCalibratedTokenEstimator`, `"image_ref"` SQLite serialization, and `PiStyleCrucibleCompactionStrategy` `MaxImagesInActiveWindow = 5` eviction. | Completed |
| **12.39** | [🧠 Step 12.39: Two-Tier Agent Memory Management, Selective `:rw` Memory Mount & Live UI Notifications](phase-12/STEP_12_39_TWO_TIER_AGENT_MEMORY_MANAGEMENT_AND_UI_NOTIFICATIONS.md) | Two-tier auditable Markdown memory (`AGENTS.md` + `.agents/memory/*.md` and `~/.nightcodeforge/wks/{id}/memory/`), selective `:rw` `/workspace/memory` mount for Ideation `-ro` and Stages 1–3 (`:ro` for Stage 0 Triage & Nightwatch), progressive-disclosure `<workspace_memory>` + `<memory_catalog>`, `IAgentMemoryMonitorService` SignalR notifications, `🧠 Memory` badges, and `WorkspaceMemoryDrawer.razor`. | Completed |
| **12.22A** | [🖥️ Step 12.22A: Container Diagnostic Shell Service, Environment Doctor & `SIGINT` Cancellation Fix](phase-12/STEP_12_22A_DIAGNOSTIC_SHELL_SERVICE_AND_CONTAINER_SIGINT_RECOVERY.md) | `IEnvironmentDiagnosticShellService` (`AgentBashTool` via `SandboxBashToolModule` vs `RawExecutionEnvironment` pipelines, `RunEnvironmentDoctorAsync`, `RecreateEnvironmentContainerAsync`) across `WorkspaceClone`, `TaskWorktree`, and `SystemNightwatch` scopes, plus in-process shell telemetry events and `SIGINT` cancellation partial output recovery. | Completed |
| **12.22B** | [🖥️ Step 12.22B: Interactive Container Diagnostic Bash Console Web UI (`/diagnostics/shell`)](phase-12/STEP_12_22B_DIAGNOSTIC_BASH_CONSOLE_WEB_UI.md) | `EnvironmentDiagnosticShell.razor` (`/diagnostics/shell`, `/w/{WorkspaceId:int}/diagnostics/shell`) with `NavMenu` link, scope selector, Environment & Mounts Inspector card, 1-click diagnostic presets, Environment Doctor report view, and live streaming terminal with `SIGINT` stop button. | Completed |
| **12.32A** | [📁 Step 12.32A: Workspace Wizard Local Git Discovery, Provider-Agnostic Remote Hosting & Existing Project Picker](phase-12/STEP_12_32A_WORKSPACE_WIZARD_REPO_DISCOVERY_AND_REMOTE_PROJECT_PICKER.md) | `ILocalRepositoryDiscoveryService` scanning Windows/Linux/WSL directories, searchable autocomplete in `WizardStep1PathProbe.razor`, provider-agnostic `IVcsHostingProvider` / `IVcsHostingProviderRegistry` (GitHub/GitLab), remote repository browser, and 1-click clone into local disk. | Completed |
| **12.32B** | [⚡ Step 12.32B: From-Scratch Workspace Templates (Native CLI Clean Architecture) & Remote Forge Publishing](phase-12/STEP_12_32B_WORKSPACE_TEMPLATES_NATIVE_CLI_SCAFFOLDING_AND_REMOTE_PUBLISH.md) | Wizard mode switcher ("Onboard Existing" vs "Create New from Template"), native CLI template scaffolding (`dotnet new`), 4 Clean Architecture templates (Web App, Web API, CLI, Class Library), `git init -b main`, and optional remote repository publishing via `IVcsHostingProvider`. | Completed |
| **12.41** | [🧠 Step 12.41: Full-Page Agent Memory Explorer, Quick Ideation Cleanup Prompts & Nightwatch Memory Audit](phase-12/STEP_12_41_WORKSPACE_MEMORY_PAGE_AND_IDEATION_CLEANUP_PROMPTS.md) | Replaces `WorkspaceMemoryDrawer.razor` modal with dedicated `/memory` (`/w/{id}/memory`) page + `NavMenu` link showing Tier 2 Local and Tier 1 Committed Repository memory, deep-link `scope`/`path` support, and Quick Ideation Prompts (`IdeationMemoryPromptHelper`) for compacting/pruning/promoting memory. | Completed |
| **12.42** | [🔧 Step 12.42: Non-Incremental Deterministic Build (`--no-incremental`) & Combined Build+Test Conversation Seed](phase-12/STEP_12_42_DETERMINISTIC_NO_INCREMENTAL_BUILD_AND_COMBINED_PRIMING.md) | Defaults .NET deterministic build gates (`DeterministicBuildStage`, `DeterministicStageConstants`, `CodeStackPresets.DotNet`) to `dotnet build --no-incremental` for accurate warning counts, and updates `TaskOrchestrator.SetSyntheticPrimingFromDeterministicStage` to emit a single chained `build && test` synthetic `bash` call without double-filtering. | Completed |
| **12.46A** | [📂 Step 12.46A: Git Branch Repository File Viewer (`/files`)](phase-12/STEP_12_46A_GIT_BRANCH_FILE_VIEWER.md) | Read-only Git repository browser via `IGitCliRunner` (binary-safe raw-byte stdout capture, `BinaryContentDetector`, `feature/task-{nnn}` fallback to `SquashCommitSha` / `BaseBranch`, `ls-tree`/`cat-file`/`show` with traversal, size & binary guards) and `Files.razor` (`/w/{id}/files`) with `#L` / `#L-L` line-range highlighting and Markdown Rendered/Raw toggle. | Completed |
| **12.46B** | [🔗 Step 12.46B: Context-Aware Markdown Link Builder & Unified UI Integration](phase-12/STEP_12_46B_CONTEXT_AWARE_MARKDOWN_LINK_BUILDER.md) | Synchronous, thread-safe, XSS-safe `MarkdownLinkContext` link builder inside `MarkdownHelper` / `MarkdownRenderer.razor` rewriting relative and `/workspace/(clone|task-{nnn}|memory)/...` links to `/memory`, `/tasks/{id}` (`/tasks/by-file` resolver), and `/files` (`#L` / `:line` anchors), unified across all Web UI Markdown rendering surfaces. | Completed |
| **12.18A** | [🖥️ Step 12.18A: Installer Core Services, NuGet Tooling, Air-Gapped Bundle & Uninstaller](phase-12/STEP_12_18A_INSTALLER_CORE_HARDWARE_RELEASE_AND_PROVISIONER.md) | Native AOT `NightCodeForge.Installer` scaffold, `IEnvironmentProvisioner`, `IInstallationDetector`, `ICompanionNuGetProvisioner` (`NightCodeForge.Cli`, `NightCodeForge.Assay`, `Pmad.CSharpNav`, `Pmad.MarkdownFetch`, `Pmad.CodeCondenser` on Host & WSL2), `IReleaseManager` (Online GitHub Releases + Air-Gapped Local Bundle `.zip`/`.tar.gz` + atomic `.backup` upgrade preserving `config/`/`data/`/`logs/`), `package.ps1` bundle scripts, and `IOsIntegrationService` / `IUninstallService`. | Completed |
| **12.18B** | [🖥️ Step 12.18B: OllamaRouter Setup Wizard Integration, Role Recommendation Sync & Custom Protocol Shortcut](phase-12/STEP_12_18B_INSTALLER_OLLAMA_MANAGER_AND_128K_MICRO_BENCHMARK.md) | `IOllamaRouterSetupHandoffService` (`ollamarouter setup --wizard --wait`), `IOllamaRouterRecommendationSyncService` (source-generated `System.Text.Json` via `InstallerJsonContext` syncing `/api/router/recommendations` into `<InstallDir>/config/config.json`), `ILlmGatewayService.GetRecommendationsAsync()`, and `ollamarouter://` protocol shortcuts + role differentiation in `OllamaRouterGatewayCard.razor`. | Completed |
| **12.18C** | [🖥️ Step 12.18C: Avalonia OOBE Setup Wizard, Maintenance Hub, Interactive Uninstaller & GitHub Actions Release](phase-12/STEP_12_18C_INSTALLER_AVALONIA_OOBE_WIZARD_AND_MAINTENANCE_HUB.md) | Native AOT 0-VRAM pure software-rendered Avalonia 12.1.6 (`Semi.Avalonia` + `NightCodeForgeTheme.axaml`) 5-step OOBE Wizard (Online & Air-Gapped), Maintenance & All-Component In-Place Updater Hub, Forge Doctor diagnostics, Interactive/Headless Uninstaller, 6-RID publish profiles, and `.github/workflows/ci.yml` publishing `NightCodeForge.Cli` to NuGet.org and multi-RID GitHub Releases. | Completed |
| **12.23A** | [🏁 Step 12.23A: Standalone Crucible Benchmark Engine, Mock DB & Verifier](phase-12/STEP_12_23A_CRUCIBLE_BENCHMARK_ENGINE_AND_CONTAINER_VERIFIER.md) | `IBenchmarkDatasetLoader` (Implementation, Code Review, and ForgeTask Review JSONL/JSON problems), `IBenchmarkWorkspaceManager` (leak-free `git init` + `git fetch <cache> <BaseCommit>` + category workspace setup), decoupled turn sink & mock/in-memory coordinator for `CrucibleAgentHarness`, category-accurate tool/skill gating, multi-stack (`.trx`/JUnit XML/`cargo`) container verification, deterministic review checks, and optional `IBenchmarkLlmJudge`. | Completed |
| **12.23B** | [🏁 Step 12.23B: Standalone Benchmark CLI (`NightCodeForge.Benchmark.Cli`)](phase-12/STEP_12_23B_BENCHMARK_CLI_AND_LEADERBOARD_WEB_UI.md) | Dedicated `ncf-bench` CLI (`run` / `report`) sweeping models with provider/config selection, `--resume`, `BenchmarkRunProvenance` capture, live progress, `predictions.jsonl`, `results.json`, `summary.md`, `transcripts/`, and single-run + cross-commit baseline regression leaderboards with per-language breakdown (standalone CLI only; no Benchmark Web UI). | Completed |
| **12.23C** | [🏁 Step 12.23C: Multi-Stack Benchmark Datasets, Importers & Crafted Scenarios](phase-12/STEP_12_23C_BENCHMARK_DATASETS_IMPORTERS_AND_SCENARIOS.md) | C#-first (`SWE-Sharp-Bench`) + TS/JS + Python + Rust tiered suite manifests (`v1-smoke` / `v1-full`), `IBenchmarkDatasetImporter`, crafted Code Review (`Approve`/`MinorFix`/`RequestChanges`) & ForgeTask Review (`Ready`/`NeedsClarification`) scenarios, and `ncf-bench dataset import/validate` pre-flight container checks. | Completed |
| **12.40** | [🛡️ Step 12.40: Tool Output & File Read Binary Content Guard](phase-12/STEP_12_40_TOOL_OUTPUT_BINARY_CONTENT_GUARD.md) | Deterministic binary content guard across `SandboxBashToolModule` (`bash`) and `WorkspaceFileToolModule` (`read`) to prevent binary/replacement-character payloads from inflating LLM context (non-bypassable even with `disable_filter: true`). | Completed |
| **12.44** | [🎨 Step 12.44: CSS Architecture Rationalization, Blazor Scoped Styles & Design Token Consolidation](phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md) | Removes unused `wwwroot/lib/bootstrap/` (~8.3 MB) and orphaned `ReconnectModal.*` template files, enables Blazor CSS isolation (`NightCodeForge.Web.styles.css`), decomposes monolithic `app.css` (9,243L) and mixed `theme.css` (676L) into layered global sheets (`theme.css`, `base.css`, `layout.css`, `components.css`) + colocated `*.razor.css`, eliminates inline `<style>` tags, harmonizes tokens/primitives/breakpoints, cuts static inline `style=""` sprawl by $\ge 70\%$, and adds CSS hygiene/budget tests. | Completed |
| **12.48** | [🧭 Step 12.48: OpenRouter Model Grouping ("Free" & Company) and Capability Filtering](phase-12/STEP_12_48_INSTALLER_OPENROUTER_MODEL_GROUPING_AND_FILTERING.md) | Filters discovered OpenRouter models to agent-compatible models (text input/output + `tools` support) and groups them into a special `"Free"` category and by company ID prefix (`anthropic/`, `openai/`, `google/`, etc.) in both the Installer Wizard (`WizardStep4AiFleetView`) and Web Agent Configuration (`AgentProfilesTab.razor`). | Completed |
| **12.50** | [🎨 Step 12.50: Agent Profile Settings UI Redesign & Per-Role Difficulty Escalation](phase-12/STEP_12_50_AGENT_PROFILE_SETTINGS_UI_REDESIGN.md) | Removes the duplicated top Escalation Matrix and embeds 3-row stacked `Standard` / `Difficult` / `Expert` difficulty overrides directly inside each lifecycle-ordered pipeline role card (`task-review`, `implementation`, `code-review-fix`) with explicit Inherit vs Customize rows, unifies `AgentProfile.ResolveForDifficulty` to strictly self-contained per-role inheritance (removing implicit `implementation` $\rightarrow$ `task-review` fallback), collapses low-frequency behavior/optimization/prompt settings into per-card drawers, and adds a compact provider health strip and sticky unsaved-changes bar. | Completed |
| **12.51A** | [📸 Step 12.51A: Frozen Showcase Host Mode & Live Telemetry Hydration](phase-12/STEP_12_51A_SHOWCASE_MODE_HOST_AND_TELEMETRY_HYDRATION.md) | Adds opt-in `--showcase` / `--showcase-dir` host mode with fail-fast live-DB protection and zero UI watermark, disables Hangfire servers/startup recovery/disk sync/GitHub sync/Tailscale, guards writes, hydrates in-memory worker/LLM/shell/gateway telemetry (`showcase-overlay.json` + DB derivation), and preserves `/dev-queue` processing job visibility. | Completed |
| **12.51B** | [🎬 Step 12.51B: Live Showcase Snapshot Curator & Automated Playwright Screenshot Pipeline](phase-12/STEP_12_51B_SHOWCASE_SNAPSHOT_CURATOR_AND_PLAYWRIGHT_CAPTURE.md) | Standalone `NightCodeForge.Showcase.Cli` (`snapshot`, `capture`, `serve`, `run`) that clones live SQLite DBs safely via online backup, scrubs secrets/private identifiers, freezes live git diffs into `ReviewFiles`, curates all task statuses + DAG dependencies, shifts timestamps to `UtcNow`, builds synchronized `nightcodeforge_hangfire.db` + `showcase-overlay.json`, and exports HiDPI desktop/mobile screenshots via Playwright. | Completed |

---

## 3. Completed Definition of Done (DoD) Record

- [x] **Step 12.1A (Backlog Context Digest, Agent Dependency Directives & In-Tool Cycle Rejection):**
  - [x] Implement `IWorkspaceBacklogSummaryService` generating compact `<existing_workspace_tasks>` digests filtering out terminal/archived tasks and sorting by `Priority ASC` then `UpdatedAt DESC` (capped to 20 with overflow notice).
  - [x] Inject backlog summary into `IdeationService` system prompt and Stage 1 Task Review prompt in `PromptPrefixStabilizer` strictly within Layer 3 (Task Scope).
  - [x] Update Stage 1 directive in `CrucibleAgentHarness` and `IdeationProposalViewModel.ResolveDependencies` in `IdeationSessionState` to support numeric IDs (`101`, `#101`).
  - [x] Add frontmatter dependency validation in `CanonicalTools` for `edit` and `write` targeting `docs/tasks/*.md` using `IDependencyResolutionEngine.HasCycle`.

- [x] **Step 12.3 (Conversational UI Unification, Review Room & Task Detail Ergonomics, Inspector Grouping & Running State Hygiene):**
  - [x] Enhance `AgentQuestionTurnCard.razor` with task metadata header (Task #Id, Title, Stage, Time) and reuse in `Inbox.razor` / `QuestionCard.razor`.
  - [x] Fix `PipelineStepper.razor` to preserve `StageExecutionStatus.Running` when `OverallStatus == TaskOverallStatus.InProgress` or stage conversation is running.
  - [x] Explicitly pass `CurrentStageStatus` in `TaskExecutionInspector.razor` to `<PipelineStepper>`.
  - [x] Unify `StageConversationViewer.razor` with `Ideation.razor` compact chat bubble architecture, avatar column, inline `<details class="think-trace">`, and compact `<details class="tool-trace">`.
  - [x] Style `.file-tree` in `Review.razor` with sticky positioning (`position: sticky; top: 1rem; max-height: calc(100vh - 2rem)`).
  - [x] Add deep link buttons to `/inspector/@_snapshot.TaskId` and `/tasks/@_snapshot.TaskId` in `Review.razor` header.
  - [x] Update `TaskReviewService.GetPendingReviewsAsync` and `Review.razor` to strictly filter out closed and merged tasks (`Status != TaskOverallStatus.Closed`).
  - [x] Implement `ReviewFileTreeBuilder` helper class in `NightCodeForge.Web.Services` creating hierarchical `ReviewFileTreeNode` tree with folder grouping and single-child compression.
  - [x] Update `Review.razor` left panel to render hierarchical tree view ensuring filename is always visible.
  - [x] Implement `ISyntaxHighlightingService` / `SimpleSyntaxHighlighter` tokenizing C#, TS/JS, Python, JSON, XML, Shell code lines into safe HTML spans.
  - [x] Integrate syntax highlighting in `DiffViewer.razor` for both Side-by-Side and Unified views.
  - [x] Implement `TaskInspectorGroupingHelper` in `NightCodeForge.Web.Services` and update `TaskExecutionInspector.razor` dropdown with `<optgroup>` categories (Running, In Flight waiting for slot, Waiting for Human, Closed) sorted by priority.
  - [x] Add an In-Flight Task Card / Banner in `ActiveOperationsHero.razor` on `/monitoring` showing active task metadata, active stage, and direct navigation links.
  - [x] Implement `ITaskDiffService` and add a "Changes" (Diff) tab in `TaskDetail.razor` embedding `DiffViewer.razor` for both active and closed/merged tasks.
  - [x] Add a prominent `🔍 Open in Review Room` primary action button in `TaskDetail.razor` header when `task.Status == TaskOverallStatus.Ready`.
  - [x] Add explicit running indicator badges (`● Running` with pulse glow animation) and active stage styling on `KanbanCard.razor` matching the DAG view in-flight indicator.

- [x] **Step 12.8A (Mobile-Responsive Layout, Navigation Drawer & Touch Ergonomics):**
  - [x] Update viewport meta tag in `App.razor` (`viewport-fit=cover`) and add `100dvh`, `env(safe-area-inset-*)`, and mobile breakpoint rules to `app.css`.
  - [x] Implement hamburger toggle in `TopNavBar.razor` and off-canvas mobile drawer with backdrop in `MainLayout.razor` / `NavMenu.razor` for `< 768px`.
  - [x] Enforce minimum $44\times 44\text{px}$ touch targets and eliminate horizontal root overflow.
  - [x] Adapt `Home.razor`, `Monitoring.razor`, `Ideation.razor` (mobile chat/proposals switcher), `Inbox.razor` (`[SupplyParameterFromQuery] int? TaskId`), `TaskDetailDrawer.razor` (bottom-sheet), and Review Room for mobile viewports.
  - [x] Playwright E2E mobile and tablet viewport tests across $375\times 667\text{px}$ (iPhone SE), $390\times 844\text{px}$ (iPhone 14), and $768\times 1024\text{px}$ (iPad).

- [x] **Step 12.8B (Installable Progressive Web App (PWA) Manifest & Service Worker Shell):**
  - [x] Create `wwwroot/manifest.webmanifest` and raster icons (`wwwroot/icon-192.png`, `wwwroot/icon-512.png`) with maskable purpose.
  - [x] Ensure `.webmanifest` is served with `application/manifest+json`.
  - [x] Implement `wwwroot/service-worker.js` with `GET`-only network-first static asset caching, navigational `/` fallback (`Response.error()` when uncached offline), and `/_blazor` + `/hubs/` + `/hangfire` bypass.
  - [x] Update `ContentSecurityPolicyMiddleware.cs` to include `manifest-src 'self';`.
  - [x] Wire manifest link and meta tags in `App.razor`, and secure-context Service Worker registration in `app.js`.
  - [x] Author unit and integration tests in `PwaManifestAndServiceWorkerTests.cs` and `ContentSecurityPolicyMiddlewareTests.cs` in `NightCodeForge.Web.Tests`.

- [x] **Step 12.8C (Web Worker Notifications, SignalR Catch-Up & Per-Subject Preferences):**
  - [x] Implement `wwwroot/js/notifications.js` (`ServiceWorkerRegistration.showNotification` + permission management + preferences storage + multi-tab guard).
  - [x] Add `notificationclick` deep-link handler to `wwwroot/service-worker.js`.
  - [x] Include `<script src="js/notifications.js"></script>` in `App.razor`.
  - [x] Implement `NotificationPreferences` model and `WebNotificationService` in `NightCodeForge.Web/Services` with SignalR subscription, wakeup catch-up, workspace-aware active route suppression, and signature deduplication.
  - [x] Mount `WebNotificationService` listener in `MainLayout.razor`.
  - [x] Build `WebNotificationsSettingsTab.razor` with permission state detection, user-click permission request, test notification trigger, iOS Safari guidance, and per-subject preference toggles.
  - [x] Register `WebNotificationsSettingsTab` under Global System Settings in `Settings.razor`.
  - [x] Author unit tests in `WebNotificationServiceTests.cs` and bUnit tests in `WebNotificationsSettingsTabTests.cs` and `SettingsComponentTests.cs`.

- [x] **Step 12.13A (Ideation Backlog Mutation Tools & Zero-Surprise Prompt Policy):**
  - [x] Implement `TaskCannotBeModifiedException` domain exception for started/terminal tasks.
  - [x] Implement `IBacklogMutationToolService` (`get_task`, `edit_task`, `set_task_priority`, `rework_priorities`, `remove_task`) in `CanonicalTools` with DAG cycle validation, markdown disk sync, and `AuditActors.IdeationAgent` audit history attribution.
  - [x] Update `skills/ncf-backlog/SKILL.md` and Ideation prompt policy with upfront ambiguity resolution mandate.

- [x] **Step 12.13B ("Refine in Ideation" Workflow & Mutation Tool Cards):**
  - [x] Add "💡 Refine in Ideation" primary action button on unstarted tasks in `TaskDetail.razor` and `TaskDetailDrawer.razor` routing to `/w/{wsId}/ideation?taskId={id}`.
  - [x] Support pre-seeded refinement conversation in `Ideation.razor` via `[SupplyParameterFromQuery] int? TaskId`.
  - [x] Render compact mutation tool cards in `Ideation.razor` chat transcript for backlog mutation tool calls and results.
  - [x] Add LLM-free Playwright E2E browser tests in `HitlAndObservabilityE2ETests.cs`.

- [x] **Step 12.14 (Global Skills Injection & Stack-Specific Tool Provisioning):**
  - [x] Implement `IWorkspaceSkillsService` and `IBundledSkillsProvider` providing stack-driven global skills (`csharp-nav`, `mdfetch`, `codecondenser`) without repository git pollution.
  - [x] Implement `ICompanionToolInstaller` auto-installing companion tools via `dotnet tool install -g`.
  - [x] Mount host global skills directory and `~/.dotnet/tools` read-only into sandbox containers.

- [x] **Step 12.16A (Basic Tailscale Connectivity - TailscaleServeHostedService & Forwarded Headers MVP):**
  - [x] Implement `ITailscaleServeService` / `TailscaleServeHostedService` with dynamic Kestrel port detection, `svc:ncf` service mode, device fallback mode, hot-apply support, and graceful shutdown reset.
  - [x] Add factory default `Tailscale` configuration, CLI `--tailscale*` flags, and `ForwardedHeadersOptions` in `Program.cs`.
  - [x] Add Playwright reverse-proxy header E2E test verifying Blazor InteractiveServer circuit connectivity.

- [x] **Step 12.16B (Tailscale Settings UI, QR Code Mobile Onboarding & Live Mesh Status):**
  - [x] Extend `TailscaleStatusParser` and `ITailscaleServeService` / `TailscaleServeHostedService` with live status snapshot reporting, in-memory option override for immediate hot-apply, and atomic `config/config.json` `"Tailscale"` section persistence.
  - [x] Implement a self-contained SVG QR code generator helper in `NightCodeForge.Web` (`QrCodeSvgGenerator`).
  - [x] Build `TailscaleSettingsCard.razor` and integrate it into `Settings.razor` (Global Scope $\rightarrow$ `🔒 Remote & Tailscale` tab).
  - [x] Author unit and bUnit tests in `TailscaleServeTests.cs`, `TailscaleSettingsCardTests.cs`, and `SettingsComponentTests.cs` in `NightCodeForge.Web.Tests`.

- [x] **Step 12.17 (Follow Trail Auto-Scroll & Bottom-Right Action in Task Execution Inspector & Reasoning Trace):**
  - [x] Implement auto-scroll tracking and floating follow-trail button at the bottom-right of `StageConversationViewer` and `Ideation`.
  - [x] Support dual-tier pinning of outer stream and open `.think-content` containers with manual upward scroll decoupling.

- [x] **Step 12.19 (Air-Gapped & Offline Web Application Hardening - Quick Win):**
  - [x] Bundle optimized Latin-subset WOFF2 font files for Inter and JetBrains Mono in `src/NightCodeForge.Web/wwwroot/fonts/`.
  - [x] Create `wwwroot/css/fonts.css` with local `@font-face` definitions using `font-display: swap;`.
  - [x] Refactor `App.razor` to completely excise `https://fonts.googleapis.com` and `https://fonts.gstatic.com` preconnect and stylesheet tags.
  - [x] Update `theme.css` with robust native system font stacks (`system-ui`, `ui-monospace`) as fallbacks.
  - [x] Implement ASP.NET Core Content Security Policy (CSP) middleware / headers restricting subresources to `'self'`, local WebSockets (`ws:`, `wss:`), and data URIs.
  - [x] Add `AirGappedSubresourcesTests` in `NightCodeForge.Web.Tests` asserting zero external HTTP/HTTPS subresource references across all client-facing files.

- [x] **Step 12.20A (Air-Gapped Mode & External Web Search Deactivation):**
  - [x] Add `AirGappedOperationException` in `NightCodeForge.Core` and bind default `SecurityOptions` (`Security:AirGappedMode` + `NCF_AIR_GAPPED` override) in `NightCodeForge.Agents`.
  - [x] Update `IWebSearchService`, `OllamaWebSearchService`, and `MockWebSearchService` with `IsEnabled`, `DisabledReason`, and fail-fast `AirGappedOperationException`.
  - [x] Update `CanonicalTools` and `CanonicalAIFunctionFactory` to omit `web_search` from advertised tools when `!IsWebSearchEnabled` and return the air-gapped error message if invoked via `LenientToolDispatcher`.
  - [x] Update `WebSearchSettingsTab.razor` with the Air-Gapped warning banner and disabled input state.
  - [x] Author unit and bUnit tests in `NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`, and `NightCodeForge.Web.Tests`.

- [x] **Step 12.24 (Home Page Pending Human Code Review Tasks):**
  - [x] Implement `HomePendingReviewItem` and extend `HomeDashboardSnapshot` in `NightCodeForge.Web.Services` with `PendingReviewTasks` and `PendingReviewCount`.
  - [x] Add top Command Center `#home-review-btn` (`href="/review"`) and `#home-review-count-badge` in `Home.razor`.
  - [x] Add independent clickable `#home-ws-review-{ws.Id}` badge on recent workspace summary cards.
  - [x] Add `#home-pending-reviews-section` in `Home.razor` with 1-click `#home-review-task-btn-{taskId}` links to Review Room.
  - [x] Add Playwright E2E browser tests in `HitlAndObservabilityE2ETests.cs`.

- [x] **Step 12.25A (Configurable $N$-Worker LLM Inference Concurrency & Multi-Task Telemetry):**
  - [x] Add `MaxConcurrentInferenceTasks` (`WorkerCount = N`, `1..16`, defaulting to `1`) to `LlmProviderOptions` and configure `HangfireConfigurationExtensions.CreateLlmInferenceServerOptions`.
  - [x] Extend `IOperationsTelemetryService` with plural active snapshot APIs (`GetActiveTasks()`, `GetActiveLlmCalls()`, `GetActiveShellCommands()`), preserve backwards-compatible singular accessors, and add `OnActiveTasksChanged` event.
  - [x] Update `SignalRActivityBridgeService.DispatchActivityEventAsync` to prevent transitioning global worker status to `WaitingForHuman` or `Idle` when sibling tasks remain running.
  - [x] Configure SQLite `Default Timeout=30` and `CommandTimeout(30)` on `UseSqlite` to avoid `SQLITE_BUSY` contention during parallel worker writes.
  - [x] Enforce workspace-level execution serialization for `BareHost` mode via a shared task execution lock while allowing full concurrency for `ContainerSandbox` and `WslDirect`.
  - [x] Author unit tests in `NightCodeForge.Infrastructure.Tests` and `NightCodeForge.Core.Tests`.

- [x] **Step 12.25B (Multi-Worker Telemetry UI, Worker Status Cards & Concurrency Settings):**
  - [x] Extend `OperationsTelemetryUiService` to track multiple concurrent items (`ActiveLlmCalls`, `ActiveShellCommands`, `ActiveTasks`) without singular overwrites.
  - [x] Update `WorkerStatusSnapshot` and `WorkerStateService` with `ConfiguredWorkerCount` and multi-task awareness, keeping `Status == Running` while at least one task is active.
  - [x] Update `WorkerStatusCard.razor` to display worker utilization (e.g. `2 / 2 Workers Active`) and list all active tasks.
  - [x] Update `ActiveOperationsHero.razor` with multi-slot cards for concurrent LLM inferences, shell commands, and autonomous tasks.
  - [x] Add `MaxConcurrentInferenceTasks` numeric input to `OllamaRouterGatewayCard.razor` in `/settings` with restart required notice.
  - [x] Author unit and bUnit tests in `NightCodeForge.Web.Tests`.

- [x] **Step 12.26 (Workspace Visual Identity — Custom Emoji, Color Code & Settings Management):**
  - [x] Add `Emoji` and `ColorCode` properties to `Workspace` entity and create EF Core migration `AddWorkspaceEmojiAndColorCode`.
  - [x] Implement `WorkspacePresentationHelper` with hex color validation, luminance-based text contrast calculation, fallback emoji assignment, and curated preset color palettes.
  - [x] Update `WorkspaceCreationModel`, `WorkspaceProvisioningService`, and `WorkspaceStateService` to support visual identity defaults and persistence.
  - [x] Update `TopNavBar.razor`, `Home.razor`, and `WizardStep1PathProbe.razor` to render custom workspace emoji and color badges.
  - [x] Create visual identity settings UI in `WorkspaceSettingsTab.razor` with real-time preview, emoji picker, and color palette chips.
  - [x] Author unit tests in `NightCodeForge.Web.Tests` and Playwright E2E tests in `WorkspaceVisualIdentityE2ETests.cs`.

- [x] **Step 12.29 (Smart OllamaRouter Model Preload & Context-Intent Warmup):**
  - [x] Add `ModelPreloadOptions`, `ModelPreloadCandidate`, and `ModelPreloadResult` records to `NightCodeForge.Core.Interfaces`.
  - [x] Update `ILlmModelPreloadService.PreloadModelAsync` signature to accept `ModelPreloadOptions?` and return `Task<ModelPreloadResult>`.
  - [x] Update `DeterministicBuildStage` and post-review deterministic quality gate lookahead to trigger JIT model preload with target and context intent.
  - [x] Implement `OllamaRouterModelPreloadService` for `POST /api/router/models/{model}/preload` with candidate parsing, soft-intent fallback on `503`, and pause check.
  - [x] Implement `OllamaModelPreloadService` for standalone Ollama and `NoOpModelPreloadService` for OpenAI-compatible providers.
  - [x] Surface live preload state and target residency in `OperationsTelemetryUiService`, `ActiveOperationsHero.razor`, and `WorkerStatusCard.razor`.
  - [x] Author unit tests in `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Core.Tests`, and `NightCodeForge.Web.Tests`.

- [x] **Step 12.30 (Tasks QoL — 24h Failed/Closed Highlights, 7-Day Backlog Cutoff, All-Tasks List Page & Inspector Ordering):**
  - [x] Add `TaskInspectorGroupingHelper.GroupFailed` (`"❌ Failed"`) for `TaskOverallStatus.Failed` tasks and sort tasks within all `TaskInspectorGroupingHelper` optgroups by `Task.Id` ascending.
  - [x] Add 24-hour recency detection for `Failed` and `Closed` tasks and render a compact recent badge in `KanbanCard.razor` and `DagVisualizer.razor` / `DagLayoutEngine.cs`.
  - [x] Add `RecentFailedAndClosedTasks` (last 24 hours) to `HomeDashboardSnapshot` / `HomeDashboardBuilder` and render the dedicated **Recent Failed & Closed Tasks (Last 24h)** section in `Home.razor`.
  - [x] Exclude tasks closed more than 7 days ago from Kanban and DAG in `Backlog.razor` while preserving accurate prerequisite satisfaction checks for dependent `Open` tasks.
  - [x] Create the **All Tasks** list page (`Tasks.razor` at `/tasks` and `/w/{WorkspaceId:int}/tasks`) with search, status/priority/recency filters, and column sorting, and link it in `NavMenu.razor` and `Backlog.razor`.
  - [x] Author unit and bUnit tests in `NightCodeForge.Web.Tests`.

- [x] **Step 12.27 (Dynamic Ollama & OllamaRouter Thinking Effort Discovery & Mapping (`/api/show`)):**
  - [x] Define `ModelThinkingCapability` record (with `FormattedBadge`) in `NightCodeForge.Core.Interfaces` and add `ThinkingCapability` to `AvailableModelInfo`.
  - [x] Extend `OllamaShowParser` with `ParseThinkingCapability(JsonElement root)` handling `thinking.values`, `thinking.default`, legacy `capabilities: ["thinking"]`, and non-thinking payloads.
  - [x] Extend `ILlmContextWindowCache` and `LlmContextWindowCache` with `TryGetThinkingCapability` and `SetThinkingCapability`.
  - [x] Implement `OllamaThinkingEffortMapper` mapping `ThinkingEffort` (`None`, `Low`, `Medium`, `High`, `CustomBudget`) and string efforts deterministically based on `ModelThinkingCapability`.
  - [x] Update `OllamaModelCatalogService` and `OllamaRouterModelCatalogService` to inject `ILlmContextWindowCache`, probe `POST /api/show`, and cache `ModelThinkingCapability`.
  - [x] Add `ResolveThinkingCapabilityAsync` to `ILlmGatewayService` / `OllamaGatewayServiceBase` and invoke it in `HarnessAgentFactory.CreateAsync` before `CreateChatOptions` so cold-start worker runs always warm the capability cache.
  - [x] Update `OllamaCapabilityResolver` to require `ILlmContextWindowCache` and resolve `"think"` parameters via `OllamaThinkingEffortMapper` with fallback to `ModelProfiles` when uncached.
  - [x] Display `ModelThinkingCapability.FormattedBadge` in `AgentProfilesTab.razor`.
  - [x] Author unit and integration tests in `OllamaShowParserTests`, `OllamaThinkingEffortMapperTests`, `OllamaCapabilityResolverTests`, and `LlmModelCatalogServiceTests`.
  - [x] Verify all tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 12.33A (OllamaRouter Session Affinity Lease Release & Session Cost Tracking Engine):**
  - [x] Add `RouterSessionAffinityRelease` and `RouterMonitorSessionsPrefix` route constants to `OllamaApiPaths` in `LlmEndpointOptions.cs`.
  - [x] Define `RouterSessionUsage`, `RouterSessionUsageTargetItem`, `RouterSessionAffinityReleaseResult`, and `SessionUsageDelta` (with null-preserving cost delta math and `ApplyTo(Conversation)`) in `IOllamaRouterGatewayService.cs`.
  - [x] Extend `ILlmGatewayService`, `OllamaRouterGatewayService` (with `StatusTimeout` and structured warning logging), `OllamaGatewayServiceBase`, and `OpenAiCompatibleGatewayService` with `GetSessionUsageAsync` and `ReleaseSessionAffinityAsync`.
  - [x] Add cost and token properties (`Cost`, `ActualCloudCost`, `ElectricityCost`, `CloudSavings`, `Currency`, `CachedInputTokens`, `InputTokens`, `OutputTokens`) to `StageExecutionRecord`, `Conversation`, and `AgentRunMetrics`, and map them in `TaskOrchestrator.MapAgentRunResultToStageResult`.
  - [x] Implement `UpdateConversationUsageAsync` in `ITaskRepository`, `EfCoreTaskRepository`, and `InMemoryTaskRepository`, and add EF Core migration `20261110110000_AddSessionCostAndTokenMetrics` with pre-migration baselining in `AppDbContext`.
  - [x] Wire baseline snapshot capture, final delta computation, conversation usage accumulation, and session affinity release into `CrucibleConversationCoordinator` and `CrucibleAgentHarness` (preserving the $\le 10$ constructor parameter ceiling).
  - [x] Wire deterministic ideation session IDs (`LlmSessionIds.ForIdeation`), per-turn delta accounting in `IdeationService`, and explicit session affinity release in `Ideation.razor` on session switch, reset, cancellation, task refinement switch, workspace change, and disposal.
  - [x] Author unit, integration, and component tests in `OllamaRouterGatewayServiceTests`, `OllamaGatewayServiceTests`, `OpenAiCompatibleGatewayServiceTests`, `SessionDeltaAccountingTests`, `EfCoreConversationResumptionTests`, `CrucibleConversationCoordinatorLifecycleTests`, `IdeationLifecycleTests`, and `IdeationPageTests`, and verify all tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 12.33B (Task Estimated Cost Telemetry, Roll-up Aggregates & UI Presentation):**
  - [x] Defined `TaskCostSummary` in `src/NightCodeForge.Core/Workflow/TaskCostSummary.cs` with `DefaultCurrency = "$"` and `Empty`.
  - [x] Created `TaskCostPresentationHelper` in `src/NightCodeForge.Web/Services/TaskCostPresentationHelper.cs` with roll-up math, delta accumulation, and formatting without UI rendering context dependencies.
  - [x] Added `AgentActivityMetadataKeys` constants (`Cost`, `Currency`, `ElectricityCost`, `ActualCloudCost`, `CloudSavings`, `CachedInputTokens`) in `src/NightCodeForge.Core/Streaming/AgentActivityModels.cs`.
  - [x] Wired cost metadata broadcasting into `CrucibleAgentHarness.cs` and `IdeationService.cs` on `AgentActivityKind.StageCompleted`.
  - [x] Added estimated task spend badge and stage execution timeline cost pills to `TaskDetail.razor` and `TaskDetailDrawer.razor`.
  - [x] Added compact estimated spend badge to `KanbanCard.razor` for tasks with recorded inference spend.
  - [x] Added active session cost badge and multi-turn accumulation to `Ideation.razor` and `IdeationSessionState.cs`.
  - [x] Authored and verified all unit, integration, and bUnit component tests in `TaskCostPresentationHelperTests`, `TaskDetailCostDisplayTests`, `KanbanCardCostTests`, `IdeationCostDisplayTests`, `IdeationSessionStateTests`, and `LiveCostTelemetryTests`.

- [x] **Step 12.11A (GitHub App Device Flow, KeySharp OS Keyring Token Store, REST Client & Workspace Settings UI):**
  - [x] Implement `GitHubIntegrationSettings` (`Workspace.GitHub` owned entity + EF Core migration) and `GitHubDeviceAuth` / `GitHubApp` options.
  - [x] Implement `IGitHubTokenStore` (`Pmad.KeySharp` native OS keyring store) and `IGitHubDeviceAuthService` (GitHub App Device Flow, 8h token refresh & rotating `refresh_token` persistence, concurrent refresh deduplication).
  - [x] Implement `IGitHubClientService` in `NightCodeForge.Infrastructure/GitHub` with fail-fast domain exceptions (`GitHubAuthenticationException`, `GitHubApiException`) and reactive `401` refresh retry.
  - [x] Build `GitHubSettingsTab.razor` in `Settings.razor` under Workspace Scope with repository dropdowns, Device Flow connect/disconnect UI, connection test, and sub-feature toggles.
  - [x] Author unit and mock tests for `IGitHubDeviceAuthService`, `IGitHubTokenStore`, and `IGitHubClientService`.

- [x] **Step 12.35A (Deterministic Transcript Friction Categorization, Actionable Breakdowns & Recent-Session Windowing):**
  - [x] Add `TranscriptAnalysisDefaults`, `TranscriptWindowResult<T>`, `RecommendationTarget`, `FrictionCategory`, `FrictionRecommendation`, `FileFrictionEntry`, `ToolFrictionEntry`, `BashCommandFrictionEntry`, `CompilerErrorEntry`, `RepeatedToolLoopEntry`, `SlowTurnEntry`, `TranscriptBehavioralSignals`, and `WorkspaceFrictionHotspots` to `NightCodeForge.Core`, and update `TranscriptAnalysis`.
  - [x] Implement section boundary splitting, 3-pattern turn correlation, deterministic per-file/per-tool/bash/compiler/loop/latency extraction, `UserCodebase` vs `NightCodeForge` recommendation categorization, and `GetWorkspaceFrictionHotspotsAsync` in `TranscriptAnalysisService`.
  - [x] Add `maxTranscripts` recent-window limiting (default `50`) across `ITranscriptAnalysisService`, `ITranscriptBrowserService`, `Transcripts.razor`, `FleetAnalysisDashboard.razor`, and `TranscriptCommand.cs` (`--limit`).
  - [x] Update `TranscriptAnalysisViewer.razor`, `FleetAnalysisDashboard.razor`, and `TranscriptPresentationHelper` to display categorized recommendations and actionable breakdown panels.
  - [x] Register `ITranscriptAnalysisService` in `AddNightCodeForgeAgents` and wire `<workspace_friction_hotspots>` into Ideation via `IAgentWorkspaceContextService` (obeying the 10-parameter constructor ceiling).
  - [x] Update and expand unit/component tests across `NightCodeForge.Core.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Cli.Tests`, and `NightCodeForge.Web.Tests`.

- [x] **Step 12.36A (Declarative Sandbox Mount Table, Async Environment Provisioning & Container Lifecycle Redesign):**
  - [x] Define `SandboxScopeKind`, `SandboxScopeDescriptor`, `SandboxMountTable`, `VirtualMountEntry`, and `ISandboxPathResolver` (`SandboxPathResolver`) in `NightCodeForge.Core` / `NightCodeForge.Infrastructure`.
  - [x] Implement symlink-free virtual mount resolution for Host C# file operations, WSL2 `bash` path translation, and Docker `:ro`/`:rw` bind mounts in `ContainerMountAndDriftBuilder`.
  - [x] Promote `IExecutionEnvironmentProvider` to a Singleton, migrate all callers to async `GetEnvironmentAsync` / `CreateContainerEnvironmentAsync`, align `AcpHostRpcHandler` with `ISandboxPathResolver`, and support `SandboxScopeKind.SystemNightwatch`.
  - [x] Enforce `-ro` container name isolation (`{baseName}-ro`, `ncf-nightwatch-ro`) for `SandboxSecurityTier.RestrictedReadOnly`.
  - [x] Decompose `NightCodeForgeContainerExecutor` by extracting `ContainerMountAndDriftBuilder` and `PersistentContainerShellSession` (including `\x03` `SIGINT` sentinel recovery on cancellation).
  - [x] Add unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Infrastructure.Tests`.

- [x] **Step 12.36B (`CanonicalTools` Modular Decomposition, Composable Tool Modules & Unified Interruption Pipeline):**
  - [x] Define `IAgentToolModule` and decompose `CanonicalTools` / `CanonicalAIFunctionFactory` into `WorkspaceFileToolModule`, `SandboxBashToolModule`, `WorkflowInteractionToolModule`, `BacklogManagementToolModule`, and `ResearchAndSkillsToolModule` with per-call `IServiceScopeFactory` DB hygiene.
  - [x] Wire `WorkspaceFileToolModule` and `SandboxBashToolModule` to `ISandboxPathResolver`.
  - [x] Implement `ToolTurnInterruptionController` and refactor `CrucibleAgentHarness` to use it for `ask`, `request_changes`, and future terminal tool interruptions.
  - [x] Support `AdditionalModules` in `CanonicalToolsetRequest` / `ICanonicalToolsetFactory`.
  - [x] Verify all existing and new unit tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests` pass.

- [x] **Step 12.11B (GitHub Outbound Pull Request Delivery — `MergeMode.ExternalPullRequest`):**
  - [x] Add `MergeMode.ExternalPullRequest = 2`, `ExternalSource`, `ExternalReferenceId`, `PullRequestNumber`, and `PullRequestUrl` on `ForgeTask`, EF Core migration + pre-migration baselining, `MergeModeHelper`, `TaskMarkdownSyncService`, `BacklogMutationToolService`, and `WebNotificationService`.
  - [x] Redact `http.extraHeader` / `Authorization:` / URL credentials in `GitCliRunner` and guard `GitMirrorSyncService.PullFromHostAsync` with `git merge-base --is-ancestor`.
  - [x] Implement remote `BaseBranch` fetch, pathspec-safe `docs/tasks/*.md` stripping, raw-URL explicit ref lease push (`ncf/{sanitizedLogin}/task-{id}`), non-destructive Stage 6 recovery, and `CloseExternallyMergedTaskAsync` with DAG cascade unblocking.
  - [x] Extract PR creation/sync and external-merge closure into `TaskReviewService` and wire UI across `Review.razor`, `CreateTask.razor`, `TaskDetail.razor`, `TaskDetailDrawer.razor`, `KanbanCard.razor`, and `DagVisualizer.razor`.
  - [x] Author and verify unit, real-Git bare-repo integration, orchestrator/EF Core, and bUnit tests.

- [x] **Step 12.11C (GitHub Untrusted Issue Intake & Automated Triage — `GitHubIssueSyncService`):**
  - [x] Propagate `Origin` (`TaskOrigin.GitHubIssue`), `ExternalSource` (`"GitHub"`), and `ExternalReferenceId` (`issue.Number.ToString()`) in `TriageReportRequest` and `TriageService`.
  - [x] Implement `GitHubIssueSyncService` with `AirGappedMode` / pause guards, per-workspace concurrency serialization, PR filtering, `GitHubIssueTriageScope` assignee filtering, `(WorkspaceId, ExternalSource, ExternalReferenceId)` + `TriagedIssueNumbers` + `ncf:*` / `<!-- ncf:triaged -->` deduplication, and `RestrictedReadOnly` triage dispatch.
  - [x] Author and verify unit and SQLite integration tests in `NightCodeForge.Infrastructure.Tests`.

- [x] **Step 12.11D (GitHub Bi-Directional Task Mirroring, Multi-User Issue Claiming & PR-Merge Closure — `GitHubTaskMirrorService`):**
  - [x] Implement `TryClaimIssueForExecutionAsync` pre-flight ownership/claim verification (transitioning to `Cancelled` on externally closed issues or suspending with `IsWaitingForHuman = true` + `/inbox` `Question` on teammate-claimed issues) and `AutoAssignIssueOnStart`.
  - [x] Implement `GitHubTaskMirrorService` lifecycle and stage transition mirroring (`ncf:backlog`, `ncf:in-progress`, `ncf:gates-passed`, `ncf:ready-for-review`, `ncf:closed` with 1:N sibling task closure guard and milestone comments).
  - [x] Implement `CloseTaskOnPrMerge` polling delegating merged PRs to `ITaskMergeAndCascadeCoordinator.CloseExternallyMergedTaskAsync`.
  - [x] Author and verify unit and integration tests in `NightCodeForge.Infrastructure.Tests` and `NightCodeForge.Core.Tests`.

- [x] **Step 12.2A (Attachments Store, Intake Service & MarkItDown Conversion):**
  - [x] Add `TaskAttachment` (`ContentKind`, `MediaType`, `WidthPx`, `HeightPx`), `TaskAttachmentLink`, `TaskAttachmentSourceKind`, `TaskAttachmentContentKind`, `AttachmentNotFoundException`, `AttachmentTargetNotFoundException`, `AttachmentConversionException`, and `IWorkspacePathResolver.GetAttachmentsPath` / `/workspace/attachments` mapping.
  - [x] Add `TaskAttachments` and `TaskAttachmentLinks` to `AppDbContext` with EF Core migration, pre-migration baselining, `ITaskAttachmentRepository`, and `manifest.json` synchronization.
  - [x] Integrate `Pmad.Markitdown` (`0.0.2`) and implement `IAttachmentIntakeService` (file drop, WSL2 `/mnt/<drive>/...` POSIX `ln -sfn` symlinks, Air-Gapped & SSRF-guarded URL capture, SHA-256 dedup, image magic-byte validation, MarkItDown companion conversion, and host-safe delete).
  - [x] Register `/workspace/attachments:ro` in `ContainerEnvironmentFactory`, `SandboxMountTable`, and `ContainerMountAndDriftBuilder`, and verify with unit & integration tests.

- [x] **Step 12.2B (`/workspace/attachments` Read/Bash Access, Citation Links & Prompt Digest Injection):**
  - [x] Register `/workspace/attachments` (`isReadOnly: true`) in `SandboxMountTable` across `ContainerEnvironmentFactory.BuildWorkspaceScope`, `IdeationService`, and `WorkspacePathResolverSandboxAdapter`, while omitting it from `TriageService` (`Stage 0`).
  - [x] Enforce broken-symlink `AttachmentTargetNotFoundException` guards in `WorkspaceFileToolModule.ReadAsync`, `SandboxPathResolver`, and `ReadOutputFormatter`.
  - [x] Wire `@attachment:{id}` citation linking and `<workspace_attachments>` / `<task_attachments>` Layer 3 prompt digests in `PromptPrefixStabilizer`, `IdeationService`, and `TaskMarkdownSyncService`, and verify with unit & integration tests.

- [x] **Step 12.2C (Attachments Web UI — Ideation Drop Zone, Preview Drawer & `/tasks/new` Picker):**
  - [x] Implement `AttachmentPresentationHelper`, `IAttachmentUiService`, `IdeationProposalViewModel.SelectedAttachmentIds`, `IdeationPresentationHelper`, and `TaskCreationUiService` link persistence.
  - [x] Add Ideation drop zone, "Attach Host File" input, clickable attachment chips, and collapsible Workspace Attachments panel in `Ideation.razor`.
  - [x] Build `AttachmentPreviewDrawer.razor` (Markdown companion + inline image preview, provenance, symlink reachability, linked tasks, and user-only delete confirmation) and wire attachment chips/pickers in `IdeationProposalCard.razor`, `TaskDetail.razor`, `TaskDetailDrawer.razor`, and `CreateTask.razor`, verified with unit & bUnit tests.

- [x] **Step 12.5A (ACP Harness Catalog, Antigravity (`agy acp`) Authentication & Container-Ready Rework with `PiRpc` Removal):**
  - [x] Remove `PiRpc` harness, options, DI registrations, and tests, normalizing stored `"pirpc"` profile rows to `Crucible`.
  - [x] Implement `IAcpHarnessCatalogService` / `AcpHarnessCatalogService` discovering `agy` (WSL2 & Host), checking `antigravity-oauth-token`, and probing `initialize` + `session/new` for version, tier, and models.
  - [x] Rework `AcpAgentHarness` JSON-RPC protocol (`protocolVersion: 1`, `session/new`, `session/set_model`, `session/set_config_option`, `session/prompt`, `result.usage`), bind-mount `~/.local/bin/agy` & `~/.gemini` into `ContainerSandbox` via `IAcpProcessLauncher`, and persist ACP conversations in SQLite.
  - [x] Extract `AgentProfileAcpPresentationHelper` and update `AgentProfilesTab.razor` with Antigravity ACP status badge, harness selector, model/thinking selectors, and automated unit/bUnit tests.

- [x] **Step 12.5B (Task Difficulty Classification & Role-Based Harness/Model Escalation Matrix):**
  - [x] Add `TaskDifficulty` (`Standard`, `Difficult`, `Expert`), `DifficultyStageOverride`, `AgentProfile.DifficultyOverrides` (`ResolveForDifficulty`), EF Core migration & baselining, `TaskMarkdownSyncService` 3-way `difficulty` frontmatter sync, and Stage 1 dynamic difficulty upgrades.
  - [x] Wire difficulty-aware profile resolution in `IWorkspaceRepository` / `TaskWorkspacePreparer` / `TaskOrchestrator` and harness-aware lookahead preload skipping in `DeterministicBuildStage`.
  - [x] Extract `AgentProfileDifficultyMatrixHelper` and `TaskDifficultyPresentationHelper`, update `AgentProfilesTab.razor` with the Role-Based Task Difficulty Matrix, add difficulty selectors/badges across task UIs, and verify with unit, integration, and bUnit tests.

- [x] **Step 12.37 (Companion API Key Store (`default-key.dat`) & NightCode Assay Handoff Endpoints (`/api/companion/*`)):**
  - [x] Reference `Pmad.LocalApi.Security` (`0.1.0`), register `IKeyProtector`, `IApiKeyStore`, and `ICompanionTriageDraftStore`, eagerly initialize `default-key.dat` in `Program.cs`, and ignore `default-key.dat` / `api-keys.json` in `.gitignore`.
  - [x] Implement `CompanionEndpoints` (`/api/companion/config`, `/api/companion/workspaces`, `POST .../triage`, `POST .../ideation`) protected by `CompanionApiKeyEndpointFilter` and add `"api"` to `WorkspaceUrlHelper.NonWorkspaceRootSegments`.
  - [x] Wire `?draftId={id}` deep-linking in `Triage.razor` (`TriageSubmissionModel.TryApplyCompanionDraft`) and `Ideation.razor` (`IdeationRefinementHelper`), and verify with unit, integration, and bUnit tests.

- [x] **Step 12.1B (Dynamic Task Suspension on Unclosed Prerequisites & UI Blocker Badges):**
  - [x] Reuse `DeleteTaskBranchAsync` / `DeleteTaskBranchSafeAsync` during suspension cleanup and add `GetUnclosedPrerequisiteIdsAsync` + `SetTaskDependenciesAsync` (`ITaskDependencyStore`) kept in sync across `TaskMarkdownSyncService`, `TaskMutationService`, and `TaskOrchestrator`.
  - [x] Suspend and cleanly reset tasks in `TaskOrchestrator.ProcessTaskAsync` when Stage 1 discovers unclosed prerequisites (`Open`, empty `CurrentStageId`, `HasExecutionRun = false`, preserved config overrides in `PipelineDataJson`, `Skipped` pending Stage 1 questions, cleared checkpoint memory, container/worktree/`feature/task-{id}` branch cleanup, and live SignalR refresh), while updating `TaskMergeAndCascadeCoordinator.CascadeUnblockDependentTasksAsync` and `StartupRecoveryService`.
  - [x] Extract `TaskDependencyPresentationHelper`, update `BacklogStatusClassifier` / `DagLayoutEngine` / `Backlog.razor`, and render `⏸️ Blocked on #X` badges, upstream warnings, interactive `🔗 Prereq: #X` chips, and suspension banners in `KanbanCard.razor`, `TaskDetail.razor`, and `TaskDetailDrawer.razor`, verified by unit, Git integration, and bUnit tests plus full `dotnet test`.

- [x] **Step 12.6 (Smart CLI & Build Tool Output Filtering, `/tmp` Offload & Unified Output Limits):**
  - [x] Unify inline tool output cap at `WorkflowDefaults.MaxToolInlineChars = 50 * 1024` (`51_200` / `50 KB`) across `bash`, `read`, and `web_search`, and mount `SandboxTmpMount` (`:ro`) in `RestrictedReadOnly` container scopes.
  - [x] Implement `ICliOutputFilterRegistry`, `DotNetCliOutputFilter`, `NodeTscCliFilter`, and `CargoCliFilter`, delete `StructuredDiagnosticExtractor`, and replace `StructuredDiagnosticExtraction` with `SmartCliOutputFiltering` across `LocalOptimizationFlags`, transcripts, and Settings UI.
  - [x] Wire always-on `/tmp/bash-*.txt` offload, smart CLI filtering, generic truncation, `disable_filter`, full-output audit metadata, and filtered deterministic stage priming in `SandboxBashToolModule` and `TaskOrchestrator`, verified with unit tests and containerized `[Trait("Category", "Acceptance")]` `ContainerCliOutputFilterTests`.

- [x] **Step 12.38 (Triage Task Lifecycle, Verbatim Intake Persistence, Scoped Backlog Mutations & Inspector Visibility):**
  - [x] Introduce `TaskOverallStatus.Triage = -2` excluded from Markdown sync, Kanban/DAG, backlog counters, runnable dispatch, and container reaping; persist verbatim intake before `RunStageAsync` in `TriageService`; and isolate untrusted intake in `CrucibleAgentHarness.BuildTaskScope` (`<untrusted_external_report>`).
  - [x] Add `BacklogMutationSessionPolicy.ForTriage` and `DefaultAgentTools.Triage` granting `propose_tasks`, `get_task`, `edit_task`, and `remove_task` for triage-origin unstarted tasks with cross-session refinement and origin/state guardrails.
  - [x] Add single-stage triage view in `TaskExecutionInspector` (without `<PipelineStepper>`) and live **"Watch Live in Task Inspector (#ID)"** link in `Triage.razor` + `CompanionEndpoints`, verified with unit, integration, bUnit, and full `dotnet test` (5,011 passed, 0 failed, 0 skipped).

- [x] **Step 12.31 (Interactive Ideation Agent Coordinator & Warm Execution Context):**
  - [x] Replace `IIdeationService` with singleton `IIdeationConversationCoordinator` managing warm `CanonicalToolsetSession`/`HarnessAgent` execution contexts, `ContextIntentTokens = 49152` model preload on page open, deterministic `RouterSessionId` (`LlmSessionIds.ForIdeation`), and non-blocking backlog sync.
  - [x] Persist structured Ideation turns in SQLite, support mid-turn browser reload / disconnect-reconnect continuity with active `ask` questions, and extract presentation/orchestration logic out of `Ideation.razor` into `IdeationSessionState` / `IdeationPresentationHelper`.
  - [x] Verify with unit tests in `NightCodeForge.Agents.Tests` and bUnit component tests in `NightCodeForge.Web.Tests`.

- [x] **Step 12.2D (Multimodal Vision Support, In-Loop Image Inspection & Context Compaction):**
  - [x] Add `SupportsVision` capability discovery (`OllamaShowParser`, `OpenAiModelsResponseParser`, `LlmContextWindowCache`), `ModelVisionNotSupportedException`, and `"image_ref"` serialization in `ConversationHistorySerializer`.
  - [x] Implement `SixLabors.ImageSharp` downscaling in `WorkspaceFileToolModule.ReadAsync`, `MultimodalToolInjectionChatClient` + `IMultimodalAttachmentQueue` (compaction-aligned), tile-based `ModelCalibratedTokenEstimator`, upfront image turns in `IIdeationConversationCoordinator` and `AcpAgentHarness` (with Stage 0 Triage isolated), and `PiStyleCrucibleCompactionStrategy` `MaxImagesInActiveWindow = 5` eviction.
  - [x] Surface `👁️ Vision` badges and composer clipboard/drop image gating in `NightCodeForge.Web`, verified with unit, integration, and bUnit tests.

- [x] **Step 12.39 (Two-Tier Agent Memory Management, Selective `:rw` Memory Mount & Live UI Notifications):**
  - [x] Implement Tier 1 (`AGENTS.md` + `.agents/memory/*.md`) and Tier 2 (`~/.nightcodeforge/wks/{id}/memory/`) Markdown memory with `VirtualMountEntry.AllowWriteInReadOnlyScope` mounting `/workspace/memory` `:rw` for Ideation `-ro` and Stages 1–3 while keeping Stage 0 Triage (`ncf-sandbox-{id}-triage-ro`) and Nightwatch `:ro`.
  - [x] Inject bounded `<workspace_memory>` and `<memory_catalog>` in `AgentsMdService` / `PromptPrefixStabilizer` / `IIdeationConversationCoordinator` / `AcpHostRpcHandler`, and add `IAgentMemoryMonitorService` SignalR notifications (`ReceiveMemoryUpdated`).
  - [x] Add `MemoryPresentationHelper`, `WorkspaceMemoryUiService`, `🧠 Memory` chat/inspector badges, and `WorkspaceMemoryDrawer.razor` (`.DisableHtml()` preview, Local CRUD, and Committed Repo Memory inspection), verified with unit and bUnit tests.

- [x] **Step 12.22A (Container Diagnostic Shell Service, Environment Doctor & `SIGINT` Cancellation Fix):**
  - [x] Define `IEnvironmentDiagnosticShellService`, `EnvironmentInspectionSnapshot` (`WorkspaceClone`, `TaskWorktree`, `SystemNightwatch`), and in-process `IOperationsTelemetryService` shell command events (`OnShellCommandChanged`, `OnShellCommandOutput`).
  - [x] Implement `IsContainerRunningAsync` liveness hook and `EnvironmentDiagnosticShellService` supporting `AgentBashTool` (`SandboxBashToolModule`) and `RawExecutionEnvironment`, cancellation partial output recovery, `RunEnvironmentDoctorAsync`, and `RecreateEnvironmentContainerAsync`, verified with unit tests.

- [x] **Step 12.22B (Interactive Container Diagnostic Bash Console Web UI `/diagnostics/shell`):**
  - [x] Create `EnvironmentDiagnosticShell.razor` (`/diagnostics/shell`, `/w/{WorkspaceId:int}/diagnostics/shell`), add `NavMenu.razor` link, extract presentation/preset helpers, and wire live shell telemetry streaming, command history, Doctor report view, and `SIGINT` stop button, verified with bUnit and unit tests.

- [x] **Step 12.32A (Workspace Wizard Local Git Discovery, Provider-Agnostic Remote Hosting & Existing Project Picker):**
  - [x] Implement `ILocalRepositoryDiscoveryService`, `IVcsHostingProvider` / `IVcsHostingProviderRegistry` (GitHub/GitLab), `WorkspaceCreationModel` remote clone support, and searchable autocomplete/remote project picker in `WorkspaceCreationWizardModal.razor` / `WizardStep1PathProbe.razor`, verified with unit and bUnit tests.

- [x] **Step 12.32B (From-Scratch Workspace Templates & Remote Forge Publishing):**
  - [x] Add wizard mode switcher ("Onboard Existing" vs "Create New from Template"), native CLI Clean Architecture scaffolding (`dotnet new`, Web App/API/CLI/Library), automated `git init -b main`, and optional remote publishing via `IVcsHostingProvider`, verified with unit, integration, and bUnit tests.

- [x] **Step 12.41 (Full-Page Agent Memory Explorer & Quick Ideation Cleanup Prompts):**
  - [x] Replace `WorkspaceMemoryDrawer.razor` with full-page `Memory.razor` (`/memory`, `/w/{WorkspaceId:int}/memory`), `NavMenu.razor` link, simultaneous Tier 2 CRUD + Tier 1 read-only browsing, deep-link `scope`/`path` query support across all entry points, and `IdeationMemoryPromptHelper` Quick Ideation Prompts, verified with unit and bUnit tests.

- [x] **Step 12.42 (Non-Incremental Deterministic Build & Combined Build+Test Conversation Seed):**
  - [x] Default .NET deterministic build commands to `dotnet build --no-incremental`, combine executed shell sub-stages into a single `build && test` synthetic `bash` call in `TaskOrchestrator.SetSyntheticPrimingFromDeterministicStage`, and prevent double-filtering in `CrucibleConversationCoordinator.FilterSyntheticPriming`, verified with unit tests.

- [x] **Step 12.46A (Git Branch Repository File Viewer `/files`):**
  - [x] Add binary-safe raw-byte capture to `IProcessRunner` / `IGitCliRunner` + `BinaryContentDetector`, implement the read-only Git repository browser service with traversal/size/binary guards and branch fallback, and build `Files.razor` (`/files`, `/w/{WorkspaceId:int}/files`) with tree view, syntax highlighting, `#L` / `#L-L` range highlighting, and Markdown toggle, verified with unit and bUnit tests.

- [x] **Step 12.46B (Context-Aware Markdown Link Builder & Unified UI Integration):**
  - [x] Implement thread-safe, XSS-safe `MarkdownLinkContext` link rewriting in `MarkdownHelper` / `MarkdownRenderer.razor`, add `/tasks/by-file` resolver routing, and migrate all Web UI Markdown surfaces, verified with unit and bUnit tests.

- [x] **Step 12.18A (Installer Core Services — Environment Provisioner, NuGet Tooling, Air-Gapped Bundle & Uninstaller):**
  - [x] Scaffold Native AOT `src/NightCodeForge.Installer` & `tests/NightCodeForge.Installer.Tests` in `NightCodeForge.slnx`, add NuGet tool packaging metadata to `NightCodeForge.Cli.csproj`, and implement `IEnvironmentProvisioner`, `ICompanionNuGetProvisioner`, `IInstallationDetector`, `IReleaseManager` (Online & Air-Gapped `.zip`/`.tar.gz` + atomic rollback), `IOsIntegrationService`, `IUninstallService`, and `package.ps1` scripts, verified with unit tests.

- [x] **Step 12.18B (OllamaRouter Setup Wizard Integration, Role Recommendation Sync & Custom Protocol Shortcut):**
  - [x] Add `OllamaApiPaths.RouterRecommendations`, `RouterRecommendationsDto`, and `GetRecommendationsAsync` on `ILlmGatewayService` / `OllamaRouterGatewayService`, implement Native AOT `IOllamaRouterRecommendationSyncService` & `IOllamaRouterSetupHandoffService` in `NightCodeForge.Installer`, and update `OllamaRouterGatewayCard.razor` with `ollamarouter://open`, `ollamarouter://wizard`, **Sync Recommended Models**, and role differentiation, verified with unit tests.

- [x] **Step 12.18C (Avalonia OOBE Setup Wizard, Maintenance Hub, Interactive Uninstaller & GitHub Actions Release):**
  - [x] Implement pure software-rendered Avalonia `12.1.6` + `Semi.Avalonia` (`NightCodeForgeTheme.axaml`) 5-step OOBE Wizard, Maintenance Hub (with Forge Doctor & 1-click updater), Interactive/Headless Uninstaller, 6-RID publish profiles, and `.github/workflows/ci.yml` for NuGet & GitHub Releases, verified with `NightCodeForge.Installer.Tests` (193 passed, 0 failed, 0 skipped).

- [x] **Step 12.23A (Crucible Benchmark Engine, Leak-Free Workspaces & Container Verifier):**
  - [x] Define `BenchmarkInstance`, `BenchmarkModelCandidate`, `BenchmarkRunProvenance`, `BenchmarkJudgeConfig`, `BenchmarkRunRequest`, `BenchmarkInstanceResult`, `ToolCallTelemetryBreakdown`, `BenchmarkCandidateSummary`, and `BenchmarkRunReport`.
  - [x] Implement `IBenchmarkDatasetLoader`, `IBenchmarkWorkspaceManager` (cached canonical clones, leak-free `git init` + `git fetch`), `ICrucibleBenchmarkRunner` (with in-memory `ICrucibleConversationCoordinator`, category-specific tool/skill gating, `LenientDispatchTelemetry` + `OnBashExecutionAudited` telemetry, and `predictions.jsonl`), `IBenchmarkVerifier`, and optional `IBenchmarkLlmJudge`, verified with `NightCodeForge.Benchmark.Cli.Tests`.

- [x] **Step 12.23B (Standalone Benchmark CLI `NightCodeForge.Benchmark.Cli`):**
  - [x] Create dedicated `src/NightCodeForge.Benchmark.Cli` (`ncf-bench`) and `tests/NightCodeForge.Benchmark.Cli.Tests` projects with DB-free `AddNightCodeForgeExecutionInfrastructure()` DI and mock/in-memory DB stubs (no SQLite, Hangfire, SignalR, or `NightCodeForge.Web` dependency).
  - [x] Implement `run` and `report` commands supporting `Implementation`, `CodeReview`, and `TaskReview` datasets, `--models` / `--config`, `--resume`, `--judge-*`, `BenchmarkRunProvenance`, and single-run + cross-commit baseline regression reporting, verified with unit tests.

- [x] **Step 12.23C (Multi-Stack Benchmark Datasets, Importers & Crafted Scenarios):**
  - [x] Define pinned selection manifests (`v1-smoke.manifest.json`, `v1-full.manifest.json`) and crafted `CodeReview` (`v1-code-review.jsonl`) & `TaskReview` (`v1-task-review.jsonl`) datasets under `benchmarks/datasets/`.
  - [x] Implement `IBenchmarkDatasetImporter` (`swe-sharp-bench`, `swebench-multilingual`, `multi-swe-bench`, `swebench-verified`), `ncf-bench dataset import`, and `ncf-bench dataset validate`, verified with `NightCodeForge.Benchmark.Cli.Tests` (365 passed, 0 failed, 0 skipped).

- [x] **Step 12.40 (Tool Output & File Read Binary Content Guard):**
  - [x] Enforce deterministic binary content detection across `SandboxBashToolModule` (`bash`) and `WorkspaceFileToolModule` (`read`) to block binary/replacement-character payloads from inflating LLM context (non-bypassable even with `disable_filter: true`), verified with unit tests.

- [x] **Step 12.44 (CSS Architecture Rationalization, Blazor Scoped Styles & Design Token Consolidation):**
  - [x] Remove unused `wwwroot/lib/bootstrap/` and orphaned `ReconnectModal.*` files, enable Blazor CSS isolation (`NightCodeForge.Web.styles.css`), decompose `app.css` and `theme.css` into layered global sheets (`theme.css`, `base.css`, `layout.css`, `components.css`) + colocated `*.razor.css`, eliminate inline `<style>` tags, reduce static inline `style=""` sprawl, and add `CssArchitectureGuardrailTests`.

- [x] **Step 12.48 (OpenRouter Model Grouping "Free" & Company and Capability Filtering):**
  - [x] Filter discovered OpenRouter models to agent-compatible models (text input/output + `tools` support) and group them into `"Free"` and company ID prefix categories across `WizardStep4AiFleetView` and `AgentProfilesTab.razor`, verified with unit and bUnit tests.

- [x] **Step 12.50 (Agent Profile Settings UI Redesign & Per-Role Difficulty Escalation):**
  - [x] Embed 3-row stacked `Standard` / `Difficult` / `Expert` overrides directly inside each lifecycle-ordered pipeline role card (`task-review`, `implementation`, `code-review-fix`), unify `AgentProfile.ResolveForDifficulty` to self-contained per-role inheritance, collapse low-frequency settings into drawers, and add a provider health strip and sticky unsaved-changes bar, verified with unit and bUnit tests.

- [x] **Step 12.51A (Frozen Showcase Host Mode & Live Telemetry Hydration):**
  - [x] Implement opt-in `--showcase` / `--showcase-dir` host mode with fail-fast live-DB protection, background-service suppression, write guards, `showcase-overlay.json` + DB telemetry hydration, and `/dev-queue` processing job visibility, verified with unit and integration tests.

- [x] **Step 12.51B (Live Showcase Snapshot Curator & Automated Playwright Screenshot Pipeline):**
  - [x] Implement standalone `NightCodeForge.Showcase.Cli` (`snapshot`, `capture`, `serve`, `run`) with online SQLite backup cloning, secret/PII scrubbing, frozen `ReviewFiles` git diffs, curated task statuses + DAG dependencies, `UtcNow` timestamp shifting, synchronized `nightcodeforge_hangfire.db` + `showcase-overlay.json`, and automated HiDPI Playwright desktop/mobile screenshot export, verified with unit and integration tests.

