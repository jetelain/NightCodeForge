# 🚀 Features & Integrations Roadmap

> **Active Feature & Integration Specifications**  
> *Parent Index:* [docs/PLAN.md](../PLAN.md) | *Completed Features Archive:* [docs/archive/12_EXTEND_FEATURES.md](../archive/12_EXTEND_FEATURES.md) (`docs/archive/phase-12/`)  
> *Target Framework:* .NET 10 (C# 13)

---

## 1. Overview & Strategic Prioritization

This directory contains the active technical specifications for remaining **new features, developer ergonomics, and ecosystem integrations** (historically tracked under Phase 12). Multi-layer features are decomposed into focused, self-contained `A` / `B` / `C` / `D` steps so each step is straightforward to implement, test, and review.

Once a feature step is implemented and verified, its specification document is moved to [`docs/archive/phase-12/`](../archive/phase-12/) and recorded in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).

---

## 2. Roadmap by Release

### ✅ `v0.1.0` Baseline — Completed

All `v0.1.0` feature streams—Tier 1 Ideation Backlog Management & Mobile/Tailscale Status (`12.1A`, `12.13A`, `12.13B`, `12.24`, `12.16A`, `12.8A`), Common Trunk (`12.31`, `12.2D`, `12.39`, `11.54`), Native AOT Installer (`12.18A/B/C`), Standalone Crucible Benchmark (`12.23A/B/C`), and `v0.1.0` Features (`12.4`, `12.7A/B/C`, `12.22A/B`, `12.32A/B`, `12.40`, `12.41`, `12.42`, `12.44`, `12.46A/B`, `12.47`, `12.48`, `12.50`, `12.51A/B`, `12.52A/B`)—are completed and archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md) (`docs/archive/phase-12/`).

---

### ✨ `v0.1.0` — Pre-Release UX Polish & `Pmad.AI` Integration

*(Targeted, churn-safe UX polish and upstream `Pmad.AI` deduplication scheduled inside the `v0.1.0` pre-release window; zero overlap with `v0.2` container/security or `v0.3` Epics/NightWatch surfaces. Optional opportunistic fixes [`11.43C`](../fixes/STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) and [`11.49B`](../fixes/STEP_11_49B_RETIRE_OLLAMASHARP_STREAM_CANCELLATION_WORKAROUND.md) remain available if desired.)*

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.58A** | [🛠️ Step 12.58A: Per-Tool Rich Chat Rendering & Unified Tool Call Cards](STEP_12_58A_PER_TOOL_RICH_CHAT_RENDERING.md) | Pure C# `ToolCallPresentationParser`, unified `ToolCallCard` across Ideation, Task Inspector (including Stage 0 Triage), and Transcripts covering all 16 canonical tools (including `ask` errors/summaries, `edit` mini-diff via `DiffPlex`, `write`/`read` syntax previews + `/files` links, `bash` `working_directory` & terminal output/exit badge, plain-text `web_search` safe links, `propose_tasks`, `request_changes` Markdown, skill tools, reused `BacklogMutationCardParser`), universal `{ } Raw` toggle, in-place `ToolActivityStrip` upgrades, and `ToolCallCard.razor.css` inline-style cleanup. | Planned (`v0.1.0` — Priority 1) |
| **12.58B** | [💬 Step 12.58B: Conversation Stream Ergonomics, Markdown Code Copy & Inspector Polish](STEP_12_58B_CONVERSATION_STREAM_ERGONOMICS_AND_INSPECTOR_POLISH.md) | Collapsed-by-default historical thinking traces, stream filter/collapse toolbar (Expand/Collapse All, Thinking/Tools toggles, Errors Only, Jump to Final Response), XSS-safe Markdown fenced code block copy button & language badge (`service-worker.js` cache bump), workspace-prefixed `Inspector → Review Room` CTA, clickable visual inspection image lightbox/drawer, and colocated `TaskInspector.razor.css`. | Planned (`v0.1.0` — Priority 2) |
| **12.56** | [👁️ Step 12.56: Migrate Multimodal Vision Pipeline to `Pmad.AI.Vision` & `Pmad.AI.Vision.ImageSharp`](STEP_12_56_PMAD_AI_MULTIMODAL_VISION_MIGRATION.md) | Retires NightCodeForge's duplicated vision queue, injection middleware, header inspector, and ImageSharp normalizer onto `Pmad.AI` `0.0.8` (`Pmad.AI.Vision`) and `Pmad.AI.Vision.ImageSharp` `0.0.8` while preserving canonical `read` vision, `PiStyleCrucibleCompactionStrategy` parity, `image_ref` SQLite persistence, and Stage 0 Triage isolation. | Planned (`v0.1.0` — Ready; `Pmad.AI` `0.0.8`) |
| **12.57** | [🧠 Step 12.57: Migrate Reasoning Normalization, Capability Parsing & OpenAI Metadata Extractors to `Pmad.AI` & `Pmad.AI.OpenAI`](STEP_12_57_PMAD_AI_REASONING_AND_OPENAI_EXTRACTOR_MIGRATION.md) | Retires NightCodeForge's duplicated reasoning normalization middleware, `<think>` stream parser, `ReasoningModelClassifier`, `OllamaShowParser`, `OllamaThinkingEffortMapper`, and `OpenAiUsageMetadataExtractor` onto `Pmad.AI` `0.0.8` (`Pmad.AI.Reasoning`) and `Pmad.AI.OpenAI` `0.0.8`, aligns `ThinkingEffort.ExtraHigh` (dropping `CustomBudget`/`ThinkingTokenBudget` with EF migration), and preserves all Step 11.93/11.95/12.27 invariants. | Planned (`v0.1.0` — Ready; `Pmad.AI` `0.0.8`) |
| **12.59** | [💡 Step 12.59: Ideation Model Catalog Override Picker & Session Management](STEP_12_59_IDEATION_MODEL_PICKER_AND_SESSION_MANAGEMENT.md) | Replaces free-text model override with catalog picker (`ModelCatalogOptions` / `ModelCatalogFilterBar` + custom fallback & live vision badge refresh), adds inline Rename/Delete session controls with confirmation & `IsGenerating` guard, enriches dropdown labels, and persists unsent composer drafts per `(WorkspaceId, ConversationId)`. | Planned (`v0.1.0` — Priority 3) |
| **12.60** | [🔍 Step 12.60: Review Room Diff Ergonomics, Viewed Tracking & Sticky Actions](STEP_12_60_REVIEW_ROOM_DIFF_ERGONOMICS_AND_NAVIGATION.md) | Fingerprint-keyed per-file **Viewed** tracking (`X / N viewed`, auto-invalidation on changed diff), `Prev`/`Next File` buttons + guarded `Alt+ArrowUp`/`Alt+ArrowDown` shortcuts, clickable `/files` deep link + Copy Path + `Prev`/`Next Hunk` in `DiffViewer`, and sticky Review Room action bar across all 4 responsive breakpoints. | Planned (`v0.1.0` — Priority 4) |
| **12.61** | [⌘ Step 12.61: Global Command Palette (`Ctrl+K` / `Cmd+K`)](STEP_12_61_GLOBAL_COMMAND_PALETTE.md) | Additive keyboard-first modal overlay in `MainLayout` (+ `TopNavBar` trigger pill) searching all 17 sidebar pages, Switch Workspace, Tasks (`#id` priority & smart routing via `WorkerStateService.ActiveTaskIds`), and Global Actions (`Pause/Resume` guarded by `IInstanceOwnershipStore.IsStandby`, shared `Quick Note` trigger, `New Task`, `Setup New Workspace`) with ARIA listbox semantics and `service-worker.js` cache bump. | Planned (`v0.1.0` — Priority 5) |
| **12.62** | [❓ Step 12.62: Rich Markdown & Multiline Rendering for `ask` Tool Cards & Question Inbox](STEP_12_62_ASK_TOOL_AND_QUESTION_INBOX_MARKDOWN_RENDERING.md) | Renders `ask` prompt, rationale, and user responses via safe `.forge-markdown` (preserving line breaks, lists, inline/fenced code), adds inline-safe adaptive option chips (no nested `<a>`/`<p>` inside `<button>`, raw `optionText` preserved), optional `MarkdownLinkContext` + workspace-prefixed task header links, and `::deep` scoped CSS polish across Inbox, Task Inspector, Ideation, and Transcripts. | Planned (`v0.1.0` — Priority 6) |

---

### 🛡️ `v0.2` — Container Infrastructure & Security

#### Track 2A — Cross-Platform Layered Container Images & Isolated Toolchains
*(Aligned with Bug Fix [Step 11.68: Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening](../fixes/STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md).)*

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.45A** | [📦 Step 12.45A: Cross-Platform Layered Container Images, Named Toolchain Volumes & Runtime Hardening](STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md) | Clean-break removal of host-ABI SDK/shared-lib bind-mounting (`HostSdkDiscoveryService`, `/usr/lib/x86_64-linux-gnu`), `ncf-agent-base:v7` + multi-stage `COPY --from=` stack images (`dotnet` + `dotnetWorkloads`/MAUI Android, `node`, `python`, `rust`, `go`, `jvm`, Playwright deps, `.nightcodeforge/Dockerfile`), architecture-qualified Docker named volumes (`ncf-ms-playwright-{arch}`, `ncf-android-sdk-{arch}`, `ncf-acp-tools-{arch}`, `ncf-cache-cargo-{arch}` + macOS caches), container-native `agy` provisioning, DB-free `AddNightCodeForgeExecutionInfrastructure()` + `NightCodeForge.Benchmark.Cli` alignment, and `IContainerRuntimeDetector` (rootless Docker/Podman, SELinux `label=disable`, macOS UID `1000:1000` + `/private/*` path canonicalization, Windows/WSL2 preserved). | Planned (`v0.2`) |
| **12.45B** | [🛠️ Step 12.45B: Sandbox Toolchain Management UI, Environment Doctor & Multi-Distro/macOS Installer Alignment](STEP_12_45B_SANDBOX_TOOLCHAIN_UI_DIAGNOSTICS_AND_MULTI_DISTRO_INSTALLER.md) | Replaces `HostSdkInspectorTab.razor` with `ContainerToolchainsTab.razor` (`v7` stack images, named volumes including `ncf-cache-cargo-{arch}`, container-native `agy`/tools; no Benchmark Web UI), aligns `WizardStep3Environment.razor` & `WorkspaceSettingsTab.razor` (`v7` stack image preview, MAUI Android/Playwright toggles, hiding `WslDirect` on Linux/macOS), upgrades `EnvironmentDoctorProbe` (`/cache/cargo`, `DOTNET_ROLL_FORWARD`, runtime/SELinux/volumes), and updates `EnvironmentProvisioner` for `dnf`/`pacman`/`zypper`/`apk`/Podman/macOS + optional host .NET 10 SDK & air-gapped `v7` OCI `.tar` loading. | Planned (`v0.2`) |

#### Track 2B — Sandbox Customization, Keyring Secrets & Reference Mounts

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.55A** | [🔐 Step 12.55A: Sandbox Customization Domain, Keyring Secret Store, Two-Tier Catalog & Handoff Bindings](STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md) | Adds two-tier Global + Workspace environment variables/secrets (`Pmad.KeySharp` `ISandboxSecretStore` with `ISecretRedactor` snapshot & Showcase isolation), strictly read-only `/workspace/refs/<alias>` reference mounts (`WorkspaceClone` working-clone-only or `HostDirectory`), reserved env var denylist, security-tier-filtered `ISandboxCustomizationResolver`, and `machine-bindings.json` `SandboxReferencePaths` Handoff portability. | Planned (`v0.2`) |
| **12.55B** | [🐳 Step 12.55B: Sandbox Runtime Mounts, Secret-Safe Env Injection, Drift Detection & Agent Prompt Context](STEP_12_55B_SANDBOX_RUNTIME_MOUNTS_ENV_DRIFT_AND_AGENT_CONTEXT.md) | Wires `ISandboxCustomizationResolver` into `ContainerEnvironmentFactory` (within 10-param ceiling), pre-creates `wks/{id}/refs/<alias>` stubs, enforces `:ro` in `SandboxPathResolver` and Triage/Nightwatch isolation, injects secrets without CLI/log leaks with `ncf.custom-env.sha256` drift detection, supports `WslDirect` (`WSLENV`) & `BareHost` parity + cache invalidation, and surfaces `<sandbox_context>` & Doctor checks. | Planned (`v0.2`) |
| **12.55C** | [🎛️ Step 12.55C: Sandbox Customization Settings UI, Diagnostics & Handoff UX](STEP_12_55C_SANDBOX_CUSTOMIZATION_SETTINGS_UI_DIAGNOSTICS_AND_HANDOFF_UX.md) | Adds `ISandboxCustomizationUiService`, `GlobalSandboxCustomizationTab.razor`, and `WorkspaceSandboxCustomizationTab.razor` in `Settings.razor` (masked keyring secrets, sibling working-clone picker, host directory bindings, `Standard` vs `Ideation` preview, Apply & Recreate), plus `/diagnostics/shell` and `/handoff` readiness integration under `CssArchitectureGuardrailTests`. | Planned (`v0.2`) |

#### Track 2C — Container Network Egress, SSRF & Web UI Security

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.20B** | [🛡️ Step 12.20B: `mdfetch` Documentation Whitelist & SSRF Governance](STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md) | `IMarkdownFetchSafetyService`, `~/.nightcodeforge/mdfetch-safety.json` generation (with hardcoded `169.254.169.254` cloud metadata deny), `--safety-config` CLI injection, and `MdfetchSecuritySettingsTab.razor`. | Planned (`v0.2`) |
| **12.21A** | [🛡️ Step 12.21A: Envoy Egress Proxy Sidecar & Transparent `iptables` Container Redirection](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) | `IEnvoyConfigGenerator` (`tls_inspector` SNI filtering), `IEnvoyEgressProxyManager` (`--net=container:ncf-envoy-task<id>` + explicit `HTTP_PROXY` fallback), and `NightCodeForgeContainerExecutor` integration. | Planned (`v0.2`) |
| **12.21B** | [🛡️ Step 12.21B: Container Egress Settings UI & Live Blocked-Connection Telemetry](STEP_12_21B_CONTAINER_EGRESS_SETTINGS_UI_AND_BLOCKED_TELEMETRY.md) | `IEnvoyEgressAuditService` streaming blocked outbound connection alerts to `/monitoring`, and `ContainerEgressSettingsTab.razor` (egress profiles, redirection mode switcher, domain tester, and live audit log table). | Planned (`v0.2`) |
| **12.43** | [🔒 Step 12.43: Secure Web UI Access & User Authentication](STEP_12_43_SECURE_WEB_UI_ACCESS_AUTHENTICATION.md) | Cookie/session authentication for Blazor Web UI and SignalR hubs, OS keyring/hashed owner credentials, and safe non-loopback / Tailscale access control while preserving `default-key.dat` companion API auth. | Planned (`v0.2`) |

---

### 🦉 `v0.3` — Night Watch, Epics & Task Kinds

#### Track 3A — Workflow Generalization, Task Kinds & Epics

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.54A** | [⚙️ Step 12.54A: Workflow Engine Generalization, Path-Scope Safeguards & Docs/Skills Preset](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | Decouples `TaskOrchestrator`/`WorkflowPipelineEngine` from hardcoded `StandardStageIds`, introduces fail-and-loop-back `DeterministicPathScopeStage` with merge guardrails, seeds the `docs-and-skills` workflow preset, and exposes `workflow:` selection across markdown sync, agent proposals, and creation UI. | Planned (`v0.3`) |
| **12.54B** | [🎯 Step 12.54B: Minimal TaskKind, 1-Level Epic Hierarchy, Markdown Sync & Child Auto-Gating](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | Adds `TaskKind` (`Task`, `Epic`) and 1-level `ParentTaskId` on `ForgeTask` with EF migration & fail-fast hierarchy invariants, separates `parent:` from `depends_on:`, auto-gates `Open` Epics until all active children are `Closed` (cascading unblocks on child completion/rejection), and supports batch `kind:`/`parent:` sync in `docs/tasks/*.md` and `propose_tasks`. | Planned (`v0.3`) |
| **12.54C** | [🧭 Step 12.54C: Automated Epic Business-Goal Verification Workflow & Linked Ideation Maturation](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md) | Adds `WorkflowExecutionMode.VerifyOnBaseBranch`, `ApproveAndCloseEpicAsync`, and the `epic-verification` workflow (`epic-integrated-baseline` + `epic-goal-audit` with child ledger & `SquashCommitSha` context) that emits `Suggested` follow-up tasks on gaps (human-in-the-loop Round N+1) and binds Ideation sessions (`Conversation.TaskId`) to Epics for idea maturation. | Planned (`v0.3`) |
| **12.54D** | [📊 Step 12.54D: Per-Epic Overview, Scoped Kanban Board & Scoped Visual DAG UI](STEP_12_54D_PER_EPIC_OVERVIEW_KANBAN_AND_DAG_UI.md) | Adds the `🎯 Epics` portfolio view and `/epics/{EpicId}` scope selector to `Backlog.razor`, pinned Epic context header & optional Group-by-Epic swimlanes in `KanbanBoard.razor`, Epic-scoped `DagLayoutEngine` / `DagVisualizer.razor` with external prerequisite ghost nodes and terminal Epic Verification Gate sink node, plus bulk Epic+children promotion and Epic sign-off UI. | Planned (`v0.3`) |

#### Track 3B — Autonomous Night Watch & Self-Healing

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.34A** | [🦉 Step 12.34A: Autonomous Nightwatch — Harness Issue Ledger, Tiered Triage Engine & Orchestrator Failure Recovery](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) | `HarnessIssue` & `NightwatchInterventionRecord` EF Core persistence, `INightwatchSettingsService`, unified `/nightcodeforge/` Nightwatch virtual root, `query_database` SQLite tool, Nightwatch admin tools, and lock-safe reactive stage/pipeline auto-recovery. | Planned (`v0.3`) |
| **12.34B** | [🆘 Step 12.34B: Agent-Invocable Nightwatch SOS Tool (`report_environment_issue`) & In-Flight Environment Remediation](STEP_12_34B_AGENT_NIGHTWATCH_SOS_TOOL_AND_ENVIRONMENT_REMEDIATION.md) | Canonical `report_environment_issue` SOS tool in `WorkflowInteractionToolModule`, in-flight environment/lock/mount probes, automated container/WSL2 repair, and fallback to `WaitingForHuman`. | Planned (`v0.3`) |
| **12.34C** | [📊 Step 12.34C: Nightwatch Telemetry UI, Harness Issue Ledger (`/diagnostics/nightwatch`) & Self-Improvement Task Promotion](STEP_12_34C_NIGHTWATCH_TELEMETRY_HARNESS_ISSUES_UI_AND_SELF_HEALING_BACKLOG.md) | `NightwatchDashboard.razor` (`/diagnostics/nightwatch`), 1-click **Promote to Backlog Task** / **Refine in Ideation**, Nightwatch timeline badges, and `NightwatchSettingsTab.razor`. | Planned (`v0.3`) |
| **12.35B** | [🦉 Step 12.35B: Idle-GPU Nightwatch Deep Transcript & Workspace Analysis (Replacing Legacy AI Diagnostics)](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md) | `INightwatchIdleAnalysisService` using idle GPU windows to scan transcripts, codebases, and two-tier agent memory (`12.41`) and route fixes/cleanup/promotions into `Suggested` tasks and NCF improvements into `HarnessIssue` ledger. | Planned (`v0.3`) |

---

### 🔭 `v0.4+` — Future Backlog (VM Sandboxes, Extensibility, Ecosystem & Nice-to-Haves)

*(Aligned with Deferred/Opportunistic Bug Fixes [Step 11.43C](../fixes/STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) and [Step 11.49B](../fixes/STEP_11_49B_RETIRE_OLLAMASHARP_STREAM_CANCELLATION_WORKAROUND.md).)*

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.53A** | [🖥️ Step 12.53A: Cross-Platform VM Sandbox Core, Incremental Sync & `remote_terminal` Tool](STEP_12_53A_REMOTE_VM_SANDBOX_CORE_DELTA_SYNC_AND_REMOTE_TERMINAL_TOOL.md) | Host-brokered `remote_terminal` tool in `CanonicalTools`, single warm VM lifecycle with lazy start & per-task isolation, strictly one-way incremental `git ls-files` delta sync (preserving in-VM `bin/`/`obj/`), `Pmad.KeySharp` token storage, `RestrictedReadOnly` guard, and `TaskContainerReaper` cleanup. | Deferred (`v0.4+`) |
| **12.53B** | [🪟🍎 Step 12.53B: Windows QEMU & macOS Tart VM Drivers, Guest Isolation & Remote LAN Runner Daemon](STEP_12_53B_WINDOWS_QEMU_AND_MACOS_TART_VM_DRIVERS_AND_RUNNER_DAEMON.md) | Headless QEMU driver (`-accel whpx` on Windows Home/Pro alongside WSL2, `-accel kvm` on Linux) with `qcow2` CoW overlays, QMP saved-state checkpoints, `virtio-serial` guest agent & Win32 Job Objects; Apple Silicon Tart APFS CoW driver (`tart exec`); LAN/host-isolated networking with optional `12.21A`-style egress filtering or strict air-gap; and authenticated `ncf-runner` LAN daemon. | Deferred (`v0.4+`) |
| **12.53C** | [🛠️ Step 12.53C: Cross-Platform VM Sandbox Settings UI, Deterministic Gates & Live Diagnostics](STEP_12_53C_REMOTE_VM_SANDBOX_SETTINGS_UI_DETERMINISTIC_GATES_AND_DIAGNOSTICS.md) | `RemoteSandboxesSettingsTab.razor`, per-workspace target opt-in in `WorkspaceSettingsTab.razor`, live VM status cards & lifecycle controls, `ncf` CLI diagnostics, `remote_terminal` transcript badges, and optional post-Linux deterministic cross-OS verification gate with Stage 3 loopback. | Deferred (`v0.4+`) |
| **12.9** | [📜 Step 12.9: Custom Repository Scripts for Deterministic Steps (Bash, Python, PowerShell)](STEP_12_9_CUSTOM_SCRIPTS_FOR_DETERMINISTIC_STEPS.md) | Execution of custom repository scripts in `.nightcodeforge/scripts/` during deterministic stages across Bash, Python, and PowerShell. Injection of `PipelineDataBag` environment variables and output directives. | Deferred (`v0.4+`) |
| **12.10A** | [⚡ Step 12.10A: Remote HTTP/SSE Model Context Protocol (MCP) Server Integration](STEP_12_10A_MCP_HTTP_SERVER_INTEGRATION.md) | Official `ModelContextProtocol` (`v2.2.0`) integration, `IMcpSession`, `HttpClientTransport`, tool discovery & namespacing (`mcp_{server}_{tool}`), `CrucibleAgentHarness` wiring, and transcript/telemetry logging. | Deferred (`v0.4+`) |
| **12.10B** | [⚡ Step 12.10B: Isolated Stdio MCP Servers inside `ContainerSandbox`](STEP_12_10B_MCP_CONTAINER_SANDBOX_STDIO_INTEGRATION.md) | Interactive `docker exec -i -w ...` `StdioClientTransport` builder, WSL/Container/Host dispatch matrix, and sandbox security tier enforcement. | Deferred (`v0.4+`) |
| **12.49A** | [🔄 Step 12.49A: Hot-Swap LLM Provider & Live Options Reload](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md) | Enables restart-free switching between `Ollama`, `OllamaRouter`, and `OpenAiCompatible` (and endpoint updates) when LLM inference queues are idle and empty via keyed DI routing facades, live `IOptionsMonitor<LlmProviderOptions>`, fresh-install reloadable `HostConfigurationSources`, cache/warm-session eviction, and updated Settings UX. | Deferred (`v0.4+`) |
| **12.49B** | [⚡ Step 12.49B: Hot-Change Concurrency & 3-Tier (L/M/S) Hangfire Inference Workers](STEP_12_49B_HOT_CONCURRENCY_AND_TIERED_LMS_HANGFIRE_WORKERS.md) | Adds restart-free concurrency/topology reloading and partitions Hangfire inference into fixed `L`/`M`/`S` model-capability tiers. *(Deferred: Qwen 4 arrival and internal benchmarks showing Ornith/Flint underperformance removed the immediate need for heterogeneous L/M/S fleet scheduling.)* | Deferred (`v0.4+`) |
| **12.52C** | [🌐 Step 12.52C: Direct Tailscale P2P Handoff, Incremental Delta Streaming & `Pmad.LocalApi` OTP Peering](STEP_12_52C_HANDOFF_P2P_TAILSCALE_STREAMING_AND_LOCALAPI_PAIRING.md) | Upgrades `12.52A`/`12.52B` with `Pmad.LocalApi` OTP-to-API-key Tailscale peer pairing (`IOneTimePasswordStore`, `ApiKeyConstraints`, `LocalApiKeyDelegatingHandler`), incremental Git/attachment delta negotiation (`/api/handoff/*`), and 2-phase commit P2P ownership transfer with automatic rollback. | Deferred (`v0.4+`) |
| **12.12** | [🎙️ Step 12.12: Voice Support, Continuous Dictation & Hands-Free Operations](STEP_12_12_VOICE_SUPPORT_AND_CONTINUOUS_DICTATION.md) | Hands-free voice operations via Web Speech API (`SpeechRecognition`) and Blazor JS Interop. Continuous dictation with 1500ms silence detection and `VoiceInputButton.razor` embedded in Ideation, Quick Notes, and Inbox. | Deferred (`v0.4+`) |

---

### ✅ Recently Completed (Phase 12)
* **12.4:** Ideation Quick Notes, Tri-State Proposal Cards & 24h Draft Pruning.
* **12.7A, 12.7B & 12.7C:** Unified Security Findings Foundation, Diff-Scoped DevSkim SAST Backend, DiffGuard Post-Review Guardrail Backend, Unified Security Review UI & Security Settings.
* **12.18A, 12.18B & 12.18C:** Native AOT Desktop Installer, Companion NuGet Tool Provisioning, OllamaRouter Setup Wizard Handoff & Role Sync, Avalonia OOBE/Maintenance Hub & GitHub Actions CI/Release.
* **12.22A & 12.22B:** Container Diagnostic Shell Service, `SIGINT` Partial-Output Recovery & Interactive `/diagnostics/shell` Web Console.
* **12.23A, 12.23B & 12.23C:** Standalone Crucible Benchmark Engine, Leak-Free Workspaces, Container Verifier, `NightCodeForge.Benchmark.Cli` (`ncf-bench`), Multi-Stack Importers & Crafted Review Scenarios.
* **12.32A & 12.32B:** Workspace Wizard Local Git Discovery, Provider-Agnostic Remote Hosting (`IVcsHostingProvider`), From-Scratch Clean Architecture Templates & Remote Forge Publishing.
* **12.40:** Tool Output & File Read Binary Content Guard.
* **12.41:** Full-Page Agent Memory Explorer (`/memory`) & Quick Ideation Cleanup Prompts.
* **12.42:** Non-Incremental Deterministic Build (`--no-incremental`) & Combined `build && test` Synthetic Conversation Seed.
* **12.44:** CSS Architecture Rationalization, Blazor Scoped Styles & Design Token Consolidation.
* **12.46A & 12.46B:** Git Branch Repository File Viewer (`/files`), Context-Aware Markdown Link Builder & `/tasks/by-file` Resolver.
* **12.47:** OpenAI-Compatible Call Pricing & Cached Input Token Tracking.
* **12.48:** OpenRouter Model Grouping ("Free" & Company) and Capability Filtering.
* **12.50:** Agent Profile Settings UI Redesign & Per-Role Difficulty Escalation.
* **12.51A & 12.51B:** Frozen Showcase Host Mode, Live Telemetry Hydration, Snapshot Curator & Playwright Screenshot Pipeline.
* **12.52A & 12.52B:** Handoff Mode Core, Machine Bindings, `.ncf-handoff` Bundle Engine, Handoff Web UI, `ncf handoff` CLI, Taildrop & Atomic Launcher Restart-Swap.

---

## 3. Completed Features Archive

Completed feature steps (`12.1A`, `12.1B`, `12.2A`, `12.2B`, `12.2C`, `12.2D`, `12.3`, `12.4`, `12.5A`, `12.5B`, `12.6`, `12.7A`, `12.7B`, `12.7C`, `12.8A`, `12.8B`, `12.8C`, `12.11A`, `12.11B`, `12.11C`, `12.11D`, `12.13A`, `12.13B`, `12.14`, `12.16A`, `12.16B`, `12.17`, `12.18A`, `12.18B`, `12.18C`, `12.19`, `12.20A`, `12.22A`, `12.22B`, `12.23A`, `12.23B`, `12.23C`, `12.24`, `12.25A`, `12.25B`, `12.26`, `12.27`, `12.29`, `12.30`, `12.31`, `12.32A`, `12.32B`, `12.33A`, `12.33B`, `12.35A`, `12.36A`, `12.36B`, `12.37`, `12.38`, `12.39`, `12.40`, `12.41`, `12.42`, `12.44`, `12.46A`, `12.46B`, `12.47`, `12.48`, `12.50`, `12.51A`, `12.51B`, `12.52A`, `12.52B`) are archived in:
- **Summary & DoD Record:** [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-12/`](../archive/phase-12/)
