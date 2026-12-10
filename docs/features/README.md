# 🚀 Features & Integrations Roadmap

> **Active Feature & Integration Specifications**  
> *Parent Index:* [docs/PLAN.md](../PLAN.md) | *Completed Features Archive:* [docs/archive/12_EXTEND_FEATURES.md](../archive/12_EXTEND_FEATURES.md) (`docs/archive/phase-12/`)  
> *Target Framework:* .NET 10 (C# 13)

---

## 1. Overview & Strategic Prioritization

This directory contains the active technical specifications for remaining **new features, developer ergonomics, and ecosystem integrations** (historically tracked under Phase 12). Multi-layer features are decomposed into focused, self-contained `A` / `B` / `C` steps so each step is straightforward to implement, test, and review.

Once a feature step is implemented and verified, its specification document is moved to [`docs/archive/phase-12/`](../archive/phase-12/) and recorded in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).

---

## 2. Remaining Feature Steps

### 🎯 Priority Tier 1: MVP Focus (Ideation Backlog Management & Mobile/Tailscale Status) — Completed ✅

All Tier 1 MVP feature specifications have been implemented, verified, and archived:
- **Track 1A — Manage Backlog with Ideation Chat (`12.1A`, `12.13A`, `12.13B`):** Archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md) (`docs/archive/phase-12/`).
- **Track 1B — Check Status on Phone / Tablet & Basic Tailscale Connectivity (`12.24`, `12.16A`, `12.8A`):** Archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md) (`docs/archive/phase-12/`).

---

### 🔥 `v0.1.0` Parallel Execution Plan (4 Streams)

To accelerate delivery of **`v0.1.0`**, remaining work is organized into four streams. Once the **Common Trunk** stabilizes `NightCodeForge.Core` and `NightCodeForge.Agents` contracts, the **Installer**, **Benchmark**, and **`v0.1` Features** streams execute in parallel:

#### 1. Common Trunk — Stabilize Internals (`v0.1.0` Critical Path) — Completed ✅
*All `v0.1.0` Common Trunk steps (`12.31`, `12.2D`, `12.39`, `11.54`) have been implemented, verified, and archived (`docs/archive/phase-12/` and `docs/archive/phase-11/`).*  
*(Note: Fix [Step 11.49B](../fixes/STEP_11_49B_RETIRE_OLLAMASHARP_STREAM_CANCELLATION_WORKAROUND.md) remains opportunistic on the trunk if `OllamaSharp` releases upstream; [Step 11.43C](../fixes/STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) is deferred to `v0.2`.)*

---

#### 2. Installer Stream (`v0.1.0` — Parallel) — Completed ✅
*All Installer stream steps (`12.18A`, `12.18B`, `12.18C`) have been implemented, verified, and archived (`docs/archive/phase-12/`).*

---

#### 3. Benchmark Stream (`v0.1.0` — Parallel Dedicated Standalone CLI) — Completed ✅
*All Benchmark stream steps (`12.23A`, `12.23B`, `12.23C`) have been implemented, verified, and archived (`docs/archive/phase-12/`).*

---

#### 4. `v0.1.0` Features Stream (Final Release Sprint)
*High-value user-facing features targeted for `v0.1.0` (recommended execution sequence alongside remaining fixes: [Step 11.74A](../fixes/STEP_11_74A_CRUCIBLE_HARNESS_LOOP_GUARDS_AND_PREFILL_TELEMETRY.md) $\rightarrow$ [Step 11.74](../fixes/STEP_11_74_BENCHMARK_VERIFIER_NEEDSCLARIFICATION_PYTEST10356_AND_HARNESS_RESILIENCE.md) $\rightarrow$ **12.47** $\rightarrow$ **12.4** $\rightarrow$ **12.52A** $\rightarrow$ **12.52B**).*

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.47** | [💰 Step 12.47: OpenAI-Compatible Call Pricing & Cached Input Token Tracking](STEP_12_47_OPENAI_COMPATIBLE_CALL_PRICING_AND_CACHE_READ.md) | Parses `pricing.input_cache_read` from `/v1/models`, extracts `CachedInputTokens` (`prompt_tokens_details.cached_tokens`) and `usage.cost` per call in `TelemetryChatClient` via `IOpenAiCallCostCalculator`, and exposes `IOpenAiSessionUsageStore` through `OpenAiCompatibleGatewayService.GetSessionUsageAsync` so `SessionUsageDelta` / `Conversation` / `StageExecutionRecord` billing stays provider-agnostic. | Completed (`v0.1.0`) |
| **12.4** | [💡 Step 12.4: Ideation Quick Notes, Tri-State Proposal Cards & 24h Draft Pruning](STEP_12_4_IDEATION_QUICK_NOTES_SUGGESTIONS_AND_DRAFT_PRUNING.md) | Quick notes intake bar saving directly to `Suggested` state, proposal card tri-state actions (`Approve` $\rightarrow$ `Open`, `Keep as Suggestion` $\rightarrow$ `Suggested`, `Discard` $\rightarrow$ Delete), `IdeationBacklogTab.razor`, and 24-hour `IdeationDraftPruningService`. | Completed (`v0.1.0`) |
| **12.52A** | [🧳 Step 12.52A: Handoff Mode Core — State Separation, Machine Bindings & `.ncf-handoff` Bundle Engine](STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md) | Adds `Workspace.Uid`, `config/machine-bindings.json` (with local `RoutingTargetOverride`), Effective Paused State gate, Standby ownership locking (`svc:ncf` teardown, watcher/sync suppression), SQLite `VACUUM INTO` snapshotter, and zero-secret `.ncf-handoff` archive packager/applier (100% local / air-gapped). | Planned (`v0.1.0`) |
| **12.52B** | [🔄 Step 12.52B: Handoff Web UI, `ncf handoff` CLI, Taildrop & Atomic Launcher Restart-Swap](STEP_12_52B_HANDOFF_WEB_UI_CLI_TAILDROP_AND_LAUNCHER_SWAP.md) | Adds `ExitCodeRestartRequested` Launcher swap + pre-EF Core `Program.cs` apply hook, optional `tailscale file cp`/`get` Taildrop transport, `ncf handoff` CLI, global Standby banner + Reclaim modal, and `/handoff` Export/Import & Workspace Binding Mapper UI. | Planned (`v0.1.0`) |

---

### 🌐 `v0.2` Backlog (Security, Cross-Platform, Ergonomics & Extensibility)

The following specifications are deferred to **`v0.2`** (note: [Step 11.68](../fixes/STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) is also aligned with `12.45A`/`12.45B` in `v0.2`):

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.9** | [📜 Step 12.9: Custom Repository Scripts for Deterministic Steps (Bash, Python, PowerShell)](STEP_12_9_CUSTOM_SCRIPTS_FOR_DETERMINISTIC_STEPS.md) | Execution of custom repository scripts in `.nightcodeforge/scripts/` during deterministic stages across Bash, Python, and PowerShell. Injection of `PipelineDataBag` environment variables and output directives. | Deferred (`v0.2`) |
| **12.10A** | [⚡ Step 12.10A: Remote HTTP/SSE Model Context Protocol (MCP) Server Integration](STEP_12_10A_MCP_HTTP_SERVER_INTEGRATION.md) | Official `ModelContextProtocol` (`v2.2.0`) integration, `IMcpSession`, `HttpClientTransport`, tool discovery & namespacing (`mcp_{server}_{tool}`), `CrucibleAgentHarness` wiring, and transcript/telemetry logging. | Deferred (`v0.2`) |
| **12.10B** | [⚡ Step 12.10B: Isolated Stdio MCP Servers inside `ContainerSandbox`](STEP_12_10B_MCP_CONTAINER_SANDBOX_STDIO_INTEGRATION.md) | Interactive `docker exec -i -w ...` `StdioClientTransport` builder, WSL/Container/Host dispatch matrix, and sandbox security tier enforcement. | Deferred (`v0.2`) |
| **12.20B** | [🛡️ Step 12.20B: `mdfetch` Documentation Whitelist & SSRF Governance](STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md) | `IMarkdownFetchSafetyService`, `~/.nightcodeforge/mdfetch-safety.json` generation (with hardcoded `169.254.169.254` cloud metadata deny), `--safety-config` CLI injection, and `MdfetchSecuritySettingsTab.razor`. | Deferred (`v0.2`) |
| **12.21A** | [🛡️ Step 12.21A: Envoy Egress Proxy Sidecar & Transparent `iptables` Container Redirection](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) | `IEnvoyConfigGenerator` (`tls_inspector` SNI filtering), `IEnvoyEgressProxyManager` (`--net=container:ncf-envoy-task<id>` + explicit `HTTP_PROXY` fallback), and `NightCodeForgeContainerExecutor` integration. | Deferred (`v0.2`) |
| **12.21B** | [🛡️ Step 12.21B: Container Egress Settings UI & Live Blocked-Connection Telemetry](STEP_12_21B_CONTAINER_EGRESS_SETTINGS_UI_AND_BLOCKED_TELEMETRY.md) | `IEnvoyEgressAuditService` streaming blocked outbound connection alerts to `/monitoring`, and `ContainerEgressSettingsTab.razor` (egress profiles, redirection mode switcher, domain tester, and live audit log table). | Deferred (`v0.2`) |
| **12.43** | [🔒 Step 12.43: Secure Web UI Access & User Authentication](STEP_12_43_SECURE_WEB_UI_ACCESS_AUTHENTICATION.md) | Cookie/session authentication for Blazor Web UI and SignalR hubs, OS keyring/hashed owner credentials, and safe non-loopback / Tailscale access control while preserving `default-key.dat` companion API auth. | Deferred (`v0.2`) |
| **12.45A** | [📦 Step 12.45A: Cross-Platform Layered Container Images, Named Toolchain Volumes & Runtime Hardening](STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md) | Clean-break removal of host-ABI SDK/shared-lib bind-mounting (`HostSdkDiscoveryService`, `/usr/lib/x86_64-linux-gnu`), `ncf-agent-base:v7` + multi-stage `COPY --from=` stack images (`dotnet` + `dotnetWorkloads`/MAUI Android, `node`, `python`, `rust`, `go`, `jvm`, Playwright deps, `.nightcodeforge/Dockerfile`), architecture-qualified Docker named volumes (`ncf-ms-playwright-{arch}`, `ncf-android-sdk-{arch}`, `ncf-acp-tools-{arch}`, `ncf-cache-cargo-{arch}` + macOS caches), container-native `agy` provisioning, DB-free `AddNightCodeForgeExecutionInfrastructure()` + `NightCodeForge.Benchmark.Cli` alignment, and `IContainerRuntimeDetector` (rootless Docker/Podman, SELinux `label=disable`, macOS UID `1000:1000` + `/private/*` path canonicalization, Windows/WSL2 preserved). | Deferred (`v0.2`) |
| **12.45B** | [🛠️ Step 12.45B: Sandbox Toolchain Management UI, Environment Doctor & Multi-Distro/macOS Installer Alignment](STEP_12_45B_SANDBOX_TOOLCHAIN_UI_DIAGNOSTICS_AND_MULTI_DISTRO_INSTALLER.md) | Replaces `HostSdkInspectorTab.razor` with `ContainerToolchainsTab.razor` (`v7` stack images, named volumes including `ncf-cache-cargo-{arch}`, container-native `agy`/tools; no Benchmark Web UI), aligns `WizardStep3Environment.razor` & `WorkspaceSettingsTab.razor` (`v7` stack image preview, MAUI Android/Playwright toggles, hiding `WslDirect` on Linux/macOS), upgrades `EnvironmentDoctorProbe` (`/cache/cargo`, `DOTNET_ROLL_FORWARD`, runtime/SELinux/volumes), and updates `EnvironmentProvisioner` for `dnf`/`pacman`/`zypper`/`apk`/Podman/macOS + optional host .NET 10 SDK & air-gapped `v7` OCI `.tar` loading. | Deferred (`v0.2`) |
| **12.49A** | [🔄 Step 12.49A: Hot-Swap LLM Provider & Live Options Reload](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md) | Enables restart-free switching between `Ollama`, `OllamaRouter`, and `OpenAiCompatible` (and endpoint updates) when LLM inference queues are idle and empty via keyed DI routing facades, live `IOptionsMonitor<LlmProviderOptions>`, fresh-install reloadable `HostConfigurationSources`, cache/warm-session eviction, and updated Settings UX. | Deferred (`v0.2`) |

---

### 🔭 `v0.3+` Backlog (Autonomy, Multi-Tier Fleets & Nice-to-Haves)

The following specifications are deferred to **`v0.3+`**:

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.12** | [🎙️ Step 12.12: Voice Support, Continuous Dictation & Hands-Free Operations](STEP_12_12_VOICE_SUPPORT_AND_CONTINUOUS_DICTATION.md) | Hands-free voice operations via Web Speech API (`SpeechRecognition`) and Blazor JS Interop. Continuous dictation with 1500ms silence detection and `VoiceInputButton.razor` embedded in Ideation, Quick Notes, and Inbox. | Deferred (`v0.3+`) |
| **12.34A** | [🦉 Step 12.34A: Autonomous Nightwatch — Harness Issue Ledger, Tiered Triage Engine & Orchestrator Failure Recovery](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) | `HarnessIssue` & `NightwatchInterventionRecord` EF Core persistence, `INightwatchSettingsService`, unified `/nightcodeforge/` Nightwatch virtual root, `query_database` SQLite tool, Nightwatch admin tools, and lock-safe reactive stage/pipeline auto-recovery. | Deferred (`v0.3+`) |
| **12.34B** | [🆘 Step 12.34B: Agent-Invocable Nightwatch SOS Tool (`report_environment_issue`) & In-Flight Environment Remediation](STEP_12_34B_AGENT_NIGHTWATCH_SOS_TOOL_AND_ENVIRONMENT_REMEDIATION.md) | Canonical `report_environment_issue` SOS tool in `WorkflowInteractionToolModule`, in-flight environment/lock/mount probes, automated container/WSL2 repair, and fallback to `WaitingForHuman`. | Deferred (`v0.3+`) |
| **12.34C** | [📊 Step 12.34C: Nightwatch Telemetry UI, Harness Issue Ledger (`/diagnostics/nightwatch`) & Self-Improvement Task Promotion](STEP_12_34C_NIGHTWATCH_TELEMETRY_HARNESS_ISSUES_UI_AND_SELF_HEALING_BACKLOG.md) | `NightwatchDashboard.razor` (`/diagnostics/nightwatch`), 1-click **Promote to Backlog Task** / **Refine in Ideation**, Nightwatch timeline badges, and `NightwatchSettingsTab.razor`. | Deferred (`v0.3+`) |
| **12.35B** | [🦉 Step 12.35B: Idle-GPU Nightwatch Deep Transcript & Workspace Analysis (Replacing Legacy AI Diagnostics)](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md) | `INightwatchIdleAnalysisService` using idle GPU windows to scan transcripts, codebases, and two-tier agent memory (`12.41`) and route fixes/cleanup/promotions into `Suggested` tasks and NCF improvements into `HarnessIssue` ledger. | Deferred (`v0.3+`) |
| **12.49B** | [⚡ Step 12.49B: Hot-Change Concurrency & 3-Tier (L/M/S) Hangfire Inference Workers](STEP_12_49B_HOT_CONCURRENCY_AND_TIERED_LMS_HANGFIRE_WORKERS.md) | Adds restart-free concurrency/topology reloading and partitions Hangfire inference into fixed `L`/`M`/`S` model-capability tiers. *(Deferred: Qwen 4 arrival and internal benchmarks showing Ornith/Flint underperformance removed the immediate need for heterogeneous L/M/S fleet scheduling.)* | Deferred (`v0.3+`) |
| **12.52C** | [🌐 Step 12.52C: Direct Tailscale P2P Handoff, Incremental Delta Streaming & `Pmad.LocalApi` OTP Peering](STEP_12_52C_HANDOFF_P2P_TAILSCALE_STREAMING_AND_LOCALAPI_PAIRING.md) | Upgrades `12.52A`/`12.52B` with `Pmad.LocalApi` OTP-to-API-key Tailscale peer pairing (`IOneTimePasswordStore`, `ApiKeyConstraints`, `LocalApiKeyDelegatingHandler`), incremental Git/attachment delta negotiation (`/api/handoff/*`), and 2-phase commit P2P ownership transfer with automatic rollback. | Deferred (`v0.3+`) |

---

### ✅ Recently Completed (Phase 12)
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
* **12.48:** OpenRouter Model Grouping ("Free" & Company) and Capability Filtering.
* **12.50:** Agent Profile Settings UI Redesign & Per-Role Difficulty Escalation.
* **12.51A & 12.51B:** Frozen Showcase Host Mode, Live Telemetry Hydration, Snapshot Curator & Playwright Screenshot Pipeline.

---

## 3. Completed Features Archive

Completed feature steps (`12.1A`, `12.1B`, `12.2A`, `12.2B`, `12.2C`, `12.2D`, `12.3`, `12.5A`, `12.5B`, `12.6`, `12.7A`, `12.7B`, `12.7C`, `12.8A`, `12.8B`, `12.8C`, `12.11A`, `12.11B`, `12.11C`, `12.11D`, `12.13A`, `12.13B`, `12.14`, `12.16A`, `12.16B`, `12.17`, `12.18A`, `12.18B`, `12.18C`, `12.19`, `12.20A`, `12.22A`, `12.22B`, `12.23A`, `12.23B`, `12.23C`, `12.24`, `12.25A`, `12.25B`, `12.26`, `12.27`, `12.29`, `12.30`, `12.31`, `12.32A`, `12.32B`, `12.33A`, `12.33B`, `12.35A`, `12.36A`, `12.36B`, `12.37`, `12.38`, `12.39`, `12.40`, `12.41`, `12.42`, `12.44`, `12.46A`, `12.46B`, `12.48`, `12.50`, `12.51A`, `12.51B`) are archived in:
- **Summary & DoD Record:** [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-12/`](../archive/phase-12/)
