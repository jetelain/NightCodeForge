# 🛡️ Bug Fixes, Resiliency & Hardening Roadmap

> **Active Bug Fixes & Resiliency Specifications**  
> *Parent Index:* [docs/PLAN.md](../PLAN.md) | *Completed Fixes Archive:* [docs/archive/11_EXTEND_FEATURES.md](../archive/11_EXTEND_FEATURES.md) (`docs/archive/phase-11/`)  
> *Target Framework:* .NET 10 (C# 13)

---

## 1. Overview

This directory contains the active technical specifications for remaining **bug fixes, system hardening, code factorization, and resilience improvements** (historically tracked under Phase 11).

Once a step is implemented and all unit, integration, and end-to-end tests pass, its specification document is moved to [`docs/archive/phase-11/`](../archive/phase-11/) and recorded in [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md).

---

## 2. Remaining Steps

### 🔥 `v0.1.0` Mainstream Readiness Audit Fixes (Completed)
*Earlier `v0.1.0` fix steps (`11.74A`, `11.74`, `11.77`) are completed and archived in [`docs/archive/phase-11/`](../archive/phase-11/) and [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md). The following steps address all `v0.1.0` Critical and High findings from the [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md):*

| Step | Specification | Audit IDs & Focus | Status |
| :--- | :--- | :--- | :--- |
| **11.78** | [☁️ Step 11.78: Cloud/OpenAI Defaults, Allowlist Warmup, Capabilities & 429 Fast-Fail](STEP_11_78_CLOUD_OPENAI_DEFAULTS_ALLOWLIST_AND_CAPABILITIES.md) | `C1`, `C2`, `C4`, `H9`, `L6` — Warm `IOpenAiModelAllowlistCache` on startup/miss/Gateway, remove `"Qwen4-35B-A3B:latest"`/`225280` defaults, wire `ChatOptions.Reasoning` gated on `SupportsReasoning` + suppress `temperature` for `o4`/`gpt-5`, fail fast on 429 `insufficient_quota`, and remove `"gemini-4-argon"`. | Completed (`v0.1.0` Must Fix) |
| **11.79** | [🐧 Step 11.79: WSL2 Distro Propagation, Git Ownership & `.NET` Path Resolution](STEP_11_79_WSL_DISTRO_PROPAGATION_GIT_AND_DOTNET_PATH.md) | `C6`, `H5`, `M8`, `M9` — Persist/propagate chosen WSL distro, fix locale/Docker-Desktop parsing and `-d` in `GetDefaultUserName`, pass `-c safe.directory=*`, fix `~/.dotnet` non-login PATH + `WslDirect` companion install/quoting, and mount `~/.dotnet` `:ro` in `RestrictedReadOnly`. | Completed (`v0.1.0` Must Fix) |
| **11.80** | [🛡️ Step 11.80: Security Runners (`BareHost`), DiffGuard Defaults & `/hangfire` Loopback Guard](STEP_11_80_SECURITY_RUNNERS_BAREHOST_DIFFGUARD_AND_HANGFIRE_GUARD.md) | `C3`, `C7`, `H10` — Clear author-personal DiffGuard judge defaults & disable LLM Judge by default, add native Windows process launch for `BareHost` `DevSkim`/`DiffGuard`, remove spoofable `Host` header check on `/hangfire`, and document `v0.1` trusted-LAN/Tailscale scope. | Completed (`v0.1.0` Must Fix) |
| **11.81** | [🚀 Step 11.81: Installer OOBE Readiness, WSL `systemd`/Docker Group & Launcher Fast-Fail](STEP_11_81_INSTALLER_OOBE_READINESS_WSL_SYSTEMD_AND_LAUNCHER.md) | `H1`, `H2`, `H3` — Poll Kestrel readiness before opening Step 5 browser, run `wsl --terminate` after `systemd=true` and configure non-root `docker` user on `--no-launch`, provision Git for Windows in Step 2, and fail fast on `ExitCodeConfigurationError = 2`. | Completed (`v0.1.0` OOBE) |
| **11.82** | [🧩 Step 11.82: Host Git Hygiene, Visible Mirror Failures & Template Reliability](STEP_11_82_HOST_GIT_HYGIENE_MIRROR_AND_TEMPLATE_RELIABILITY.md) | `C5`, `H6`, `M12`, `M15`, `L1`, `L2` — Wire `ConfigureCrossPlatformHygiene` with index-safe path-scoped commits, surface mirror errors & remove fabricated Step 4 path, raise `git clone` timeout, roll back failed template dirs, show WSL distro for `ContainerSandbox`, drop ignored `.gitkeep`, and enforce deterministic `NightCodeForge <nightcodeforge@localhost>` authorship on task-branch and squashed base-branch commits without mutating host `.git/config`. | Completed (`v0.1.0` OOBE) |
| **11.83** | [🐳 Step 11.83: Docker Diagnostics, Air-Gapped Image Freshness & Private NuGet Feeds](STEP_11_83_DOCKER_DIAGNOSTICS_AIRGAP_IMAGE_AND_NUGET_CONFIG.md) | `H7`, `H8` — Add Docker/WSL integration preflight, propagate image build stderr, preserve existing local images offline/in `AirGappedMode`, mount user/Windows `NuGet.Config` `:ro`, and mitigate cold WSL NuGet caches. | Completed (`v0.1.0` OOBE) |
| **11.84** | [🔄 Step 11.84: Gateway Restart UX, SignalR Recovery & Error/Startup Hygiene](STEP_11_84_GATEWAY_RESTART_UX_SIGNALR_RECOVERY_AND_ERROR_HYGIENE.md) | `H4`, `H12`, `L4`, `L5`, `L7` (Web) — Detect all Gateway edits + add 1-click Restart button, fix `#components-reconnect-modal` recovery & Standby hero button, surface offline gateway banner, remove bare `catch` blocks & sync-over-async, and eliminate duplicate config writes / HTTPS warnings. | Completed (`v0.1.0` OOBE) |
| **11.85** | [🔒 Step 11.85: Transcript Secret Redaction & `v0.1.0` Documentation Sync](STEP_11_85_TRANSCRIPT_SECRET_REDACTION_AND_V01_DOCS_SYNC.md) | `H11`, `H13` — Add unified `ISecretRedactor` across tool outputs, `ConversationTurns`, SignalR, transcripts & Handoff bundles; sync `README.md`, `docs/PLAN.md`, and `docs/ARCHITECTURE.md` (fixing broken links, stale `PiRpc` refs, and 43 local URIs). | Completed (`v0.1.0` OOBE) |

### 🛠️ `v0.1.1` / `v0.2` Audit Follow-Up Fixes (Completed)

| Step | Specification | Audit IDs & Focus | Status |
| :--- | :--- | :--- | :--- |
| **11.86** | [🌐 Step 11.86: Cloud-Aware Doctor/Upgrade/`install.ps1` & Full `AirGappedMode` Enforcement](STEP_11_86_CLOUD_AWARE_DOCTOR_UPGRADE_AND_AIRGAP_ENFORCEMENT.md) | `M1`, `M2`, `M3`, `M4`, `L7` (Installer) — Make Forge Doctor, Upgrade All, `install.ps1`, and recommendation sync provider-aware; enforce `AirGappedMode` on `OpenAiCompatible`, Tailscale Serve, and remote MCP servers. | Completed (`v0.1.1` / `v0.2`) |
| **11.87** | [🗄️ Step 11.87: SQLite PRAGMAs, Hangfire Standby Isolation & Persistent Cloud Usage](STEP_11_87_SQLITE_PRAGMAS_HANGFIRE_STANDBY_AND_COST_PERSISTENCE.md) | `M5`, `M6`, `M7` — Apply EF Core per-connection PRAGMAs + 30s Hangfire `BusyTimeout`, skip Hangfire servers in `Standby` + guard `IdeationDraftPruningService`, and persist incremental cloud USD spend across crashes. | Completed (`v0.1.1` / `v0.2`) |
| **11.88** | [🎨 Step 11.88: `ncf` CLI Hardening & Web UI / CSS Cleanup](STEP_11_88_NCF_CLI_HARDENING_AND_WEB_UI_CSS_CLEANUP.md) | `M10`, `M11`, `M13`, `M14`, `L3` — Restore before `ncf init` format & fix `.editorconfig` precedence, shell-wrap compound `ncf audit` commands & scaffold Pillar 5 config, fix UI version/worker/offline/disposal polish, replace `.spinner-border` & undefined Bootstrap classes, and style `NotFound`/`Error`. | Completed (`v0.1.1` / `v0.2`) |

> [!NOTE]
> **Recommended Implementation Sequencing & Constructor Guardrails (`AGENTS.md`):**
> - **Cross-Step Ordering:** Land **11.79** before **11.80**, **11.82**, and **11.83** (shared `WslMetadataService`, `GitMirrorSyncService`, `DevSkimSastRunner`/`DiffGuardCliRunner`, and `ContainerMountAndDriftBuilder` foundations); land **11.78** before **11.84** and **11.86** (shared `OllamaRouterGatewayCard.razor`, `Program.cs`, and `OpenAiChatClientDependencies`); land **11.81** before **11.86** (`install.ps1` and installer provisioning); and land **11.82** + **11.84** before **11.88** (shared `WorkspaceHygieneWriter`, `WorkspaceTemplateService`, `TopNavBar.razor`, `Ideation.razor`, and `AuditCommand.cs`).
> - **Constructor Ceiling (`<= 10` params, no optional params):** `TaskWorkspacePreparer`, `DiffGuardCliRunner`, `CrucibleAgentHarness`, `AcpAgentHarness`, and `IdeationConversationCoordinator` are already at `10/10` parameters, and `OpenAiCompatibleChatClientFactory` and `ContainerEnvironmentFactory` are at `9/10`. Use the designated collaborator/chokepoint designs specified in each step (`OpenAiChatClientDependencies`, `ContainerExecutorOptions`, `McpClientManager`, `EfCoreTaskRepository`, `SignalRActivityBridgeService`, etc.) rather than adding constructor parameters directly to capped classes.

### 🌐 `v0.2` / Deferred Fixes

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.68** | [🔒 Step 11.68: Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening](STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) | Phase A (`main` prerequisite): mount host `~/.dotnet` `:ro` with `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and add per-scope isolated package cache root overrides. Phase B (`feat/bench`): run deterministic online dependency pre-warm before launching offline (`--network none`) benchmark agents across all categories, backed by isolated `:ro` benchmark caches and target-repo package scrubbing. | Deferred (`v0.2` — align with `12.45A/B`) |
| **11.43C** | [⚡ Step 11.43C: `Pmad.AI` Opt-In SLM Delegating Chat Clients (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction` & `ToolResultCompaction`)](STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) | Expose four opt-in (`default: false`) flags on `LocalOptimizationFlags` (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, `ToolResultCompaction`) tailored for small local LLMs ($\le 8\text{B}$–$14\text{B}$), wiring `ToolCallHealingChatClient`, `ToolLoopCircuitBreakerChatClient`, `ThinkingTraceCompactionChatClient`, and `ToolResultCompactionChatClient` into the `IChatClient` pipeline (`MutateInPlace = false`) alongside Settings UI toggles and transcript frontmatter metadata. | Deferred (`v0.2`) |
| **11.49B** | [🧹 Step 11.49B: Retire `CancellationAwareStream` Workaround Upon `OllamaSharp` PR #400 Upgrade](STEP_11_49B_RETIRE_OLLAMASHARP_STREAM_CANCELLATION_WORKAROUND.md) | Once upstream [awaescher/OllamaSharp#400](https://github.com/awaescher/OllamaSharp/pull/400) (passing `CancellationToken` to `StreamReader.ReadLineAsync` on `.NET 7+`) is released on NuGet, upgrade `OllamaSharp`, delete `CancellationAwareStream` / `CancellationAwareHttpContent`, remove ambient `CancellationToken` propagation from `StreamingCancellationScope`, and verify `StreamingIdleWatchdogIntegrationTests` pass natively. | Opportunistic (`v0.2`, blocked upstream) |

---

## 3. Definition of Done (DoD) Checklist for Remaining Fixes

- [x] **Step 11.78 (Cloud/OpenAI Defaults, Allowlist Warmup, Capabilities & 429 Fast-Fail — `v0.1.0`):**
  - [x] Warm `IOpenAiModelAllowlistCache` on startup (`ProviderType == OpenAiCompatible` even with `DefaultModelId` set), asynchronously on cache miss without sync-over-async (keeping `OpenAiCompatibleChatClientFactory` within 10 params via `OpenAiChatClientDependencies`), and on active-endpoint Gateway save/test.
  - [x] Remove `"Qwen4-35B-A3B:latest"` and `225280` from `appsettings.json` and `KnownDefaultModels.DefaultBaseline` (giving Showcase its own constant); remove `"gemini-4-argon"` fallback in `AgentProfile` / UI.
  - [x] Detect `o4`/`gpt-5`/`deepseek-reasoner` in `OpenAiModelsResponseParser`, populate `ChatOptions.Reasoning` gated on `SupportsReasoning == true`, update `TelemetryChatClient` before `AdditionalProperties == null`, suppress `Temperature` with token matching for reasoning models, and fail fast on non-retryable HTTP `429` billing/quota errors.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.79 (WSL2 Distro Propagation, Git Ownership & `.NET` Path Resolution — `v0.1.0`):**
  - [x] Bind `ExecutionEnvironmentProviderOptions`, persist OOBE-selected WSL distro via Step 3/upgrade to `config/config.json`, exclude `docker-desktop*`, fix locale-independent `WslMetadataService` parsing (`NCF_WSL_DISTRIBUTION > DefaultWslDistribution > wsl.exe > Ubuntu`) and per-distro `-d` `GetDefaultUserName`, propagate `workspace.WslDistribution` across Git/Execution services, and pass `-c safe.directory=*`.
  - [x] Bootstrap `$HOME/.dotnet` and `DOTNET_ROOT` in `CompanionToolInstaller`, `DevSkimSastRunner`, and `DiffGuardCliRunner`; run companion tool installation for `WslDirect`; fix `WslExecutionEnvironment` quoting and login shell; mount `~/.dotnet` `:ro` in `RestrictedReadOnly` without breaking writable `$HOME`.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.80 (Security Runners (`BareHost`), DiffGuard Defaults & `/hangfire` Loopback Guard — `v0.1.0`):**
  - [x] Clear `jetelain/*` defaults across `SecuritySettings`, `SecurityPresentationHelper`, `SecuritySettingsTab`, and `DiffGuardCliRunner`, and default `SecurityGuardrailOptions.EnableLlmJudge = false` (keeping deterministic DiffGuard active).
  - [x] Run `DevSkimSastRunner` and `DiffGuardCliRunner` natively on Windows when `ExecutionMode == BareHost` via direct `ProcessStartInfo` + `ArgumentList` (no `"bash"`, `wsl.exe`, or `cmd.exe /c`, resolving `%USERPROFILE%\.dotnet\tools\*.exe` directly and staying within `DiffGuardCliRunner`'s 10-param ceiling).
  - [x] Enforce strict loopback `RemoteIpAddress` in `HangfireLocalRequestsOnlyAuthorizationFilter` (rejecting `httpContext == null`, `RemoteIpAddress == null`, and removing `Request.Host.Host` fallback) and document `v0.1` trusted-LAN/Tailscale scope in UI and `README.md`.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.81 (Installer OOBE Readiness, WSL `systemd`/Docker Group & Launcher Fast-Fail — `v0.1.0`):**
  - [x] Poll `{baseUrl}/api/handoff/health` readiness (and check `IsWebServerRunning()`) before opening the browser in Step 5 (`HostAppControlService` / `WizardStep5ReadyViewModel`).
  - [x] Call `wsl --terminate <distro>` from the Windows host side after writing `systemd=true`, verify Docker readiness without `|| true`, and configure `[user]\ndefault=<user>` in the `docker` group for fresh `--no-launch` / Ubuntu 24.04 installs.
  - [x] Provision/validate Git for Windows in Step 2, exit `NightCodeForge.Web` with `ExitCodeConfigurationError = 2` (and record `exitCode: 2`) on missing Git / wrapped port conflict, and stop `LauncherSupervisor` from retrying on exit code `2`.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.82 (Host Git Hygiene, Visible Mirror Failures & Template Reliability — `v0.1.0`):**
  - [x] Wire `ConfigureCrossPlatformHygiene` end-to-end (`default: false`, separating mandatory `receive.denyCurrentBranch=updateInstead` from opt-in host hygiene in `TaskWorkspacePreparer` and `EnsureGitIgnoreEntriesAsync`), skip auto-committing when unrelated staged files exist, and surface errors cleanly.
  - [x] Skip mirroring for `BareHost`, stop swallowing `InitializeMirrorAsync` errors without leaving orphan duplicate `Workspace` DB rows on retry, remove the fabricated Step 4 path and `"Ubuntu"` fallback, increase/configure `GitMirrorOptions` clone/fetch timeouts, roll back failed templates only before `localScaffoldCompleted`, show WSL distro for `ContainerSandbox`, and stop writing `docs/tasks/.gitkeep`.
  - [x] Author NCF-automated task-branch, recovery, PR-strip, and squashed base-branch commits deterministically as `NightCodeForge <nightcodeforge@localhost>` per command (aligning `WorkspaceTemplateConstants.DefaultGitUserEmail`) without mutating host `.git/config`.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.83 (Docker Diagnostics, Air-Gapped Image Freshness & Private NuGet Feeds — `v0.1.0`):**
  - [x] Add Docker/WSL integration preflight diagnostics, propagate `BuildLocalAgentBaseImage` stderr, and preserve existing local `ncf-agent-base:v6` images when `AirGappedMode == true` (via `ContainerExecutorOptions`) or offline.
  - [x] Mount native WSL `NuGet.Config` `:ro` or a sanitized Linux copy of Windows `%APPDATA%\NuGet\NuGet.Config` `:ro` under `{containerHome}/.nuget/NuGet/NuGet.Config` (excluding `IsRestrictedReadOnly`), conditionally mitigate cold WSL NuGet caches (`NUGET_FALLBACK_PACKAGES`), and keep drift detection symmetric.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.84 (Gateway Restart UX, SignalR Recovery & Error/Startup Hygiene — `v0.1.0`):**
  - [x] Register `config/config.json` with `Optional = true, ReloadOnChange = reloadOnChange` (preserving `UserConfigLoadStatus.Absent`), flag restart-required on any Gateway config edit (including `SyncRecommendedModelsAsync`), guard **Restart Now** (`IHandoffHostRestartService`) on `IsSupervisedByLauncher`, and remove duplicate `AllowedModels` write + HTTP-only `UseHttpsRedirection()` warning.
  - [x] Enable interactive Reload on `#components-reconnect-modal` failed/rejected states, disable Standby Resume in `ActiveOperationsHero`, add Home/Ideation offline/unconfigured-gateway banner (beyond `OpenAiCompatibleGatewayService`'s stub), remove bare `catch` blocks, and await `OperationsControlService.InitializeAsync()` in `Program.cs` before `StartupRecoveryService`.
  - [x] Verify unit/bUnit tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.85 (Transcript Secret Redaction & `v0.1.0` Documentation Sync — `v0.1.0`):**
  - [x] Apply `ISecretRedactor` (backed by `IApiKeySecretStore`/`IGitHubTokenStore` snapshots) at centralized persistence and streaming chokepoints (`EfCoreTaskRepository`, `SignalRActivityBridgeService`, `IdeationConversationCoordinator`, `HarnessActivityRecorder`, `SessionTranscriptService`) across Crucible, Ideation, and ACP, and scan/redact exported text artifacts in Handoff bundles before manifest hashing (excluding binary `*.db`/`*.bundle`).
  - [x] Sync `README.md`, `docs/PLAN.md`, and `docs/ARCHITECTURE.md` (shipped `v0.1` capabilities/routes, `v0.3+` NightWatch, OOBE quickstart, valid links, no `PiRpc`, no `file:///c:/Users/...` URIs).
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.86 (Cloud-Aware Doctor/Upgrade/`install.ps1` & Full `AirGappedMode` Enforcement — `v0.1.1` / `v0.2`):**
  - [x] Make `ForgeDoctorService` (`/api/tags` for standalone `Ollama`, non-fail for `OpenAiCompatible`), `MaintenanceHubViewModel`, `AllComponentUpgradeService` (`--include-ollamarouter`), `install.ps1`, and `OllamaRouterRecommendationSyncService` provider-aware.
  - [x] Enforce `AirGappedMode` across `OpenAiEndpointProbeService`, `OpenAiCompatibleModelCatalogService` (rethrow `AirGappedOperationException`), `OpenAiCompatibleChatClientFactory` (via `OpenAiChatClientDependencies`), `TailscaleServeHostedService` (`IOptionsMonitor<SecurityOptions>`), and `McpClientManager` (staying under `AcpAgentHarness`'s 10-param ceiling).
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.87 (SQLite PRAGMAs, Hangfire Standby Isolation & Persistent Cloud Usage — `v0.1.1` / `v0.2`):**
  - [x] Add EF Core `DbConnectionInterceptor` for per-connection SQLite PRAGMAs across `UseSqlite` sites and configure Hangfire `SQLiteDbConnectionFactory` with 30s `BusyTimeout` preserving `SQLiteOpenFlags.FullMutex`.
  - [x] Skip Hangfire servers in `Standby` mode (stopping/disposing without triggering irreversible `NotifyHostShuttingDown()` on `Active → Standby` and recreating/restarting in-process on `Standby → Active`), guard `IdeationDraftPruningService` with `IsStandby || IsPaused`, and persist/rehydrate incremental `OpenAiSessionUsageStore` checkpoints in SQLite via an EF Core migration without `SessionUsageDelta` zeroing or double-counting.
  - [x] Verify unit/integration tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [x] **Step 11.88 (`ncf` CLI Hardening & Web UI / CSS Cleanup — `v0.1.1` / `v0.2`):**
  - [x] Run `dotnet restore` before `ncf init` formatting, preserve `ManagedBlockConstants.Header` while fixing `.editorconfig` precedence, shell-wrap compound `ncf audit` commands, and lift shared Pillar 5 skills/`NcfVersion` into `Core` so template scaffolding passes Pillar 5.
  - [x] Fix `NavMenu` version, `DevQueue` worker badges, `OllamaRouterClusterMonitor` offline state, `Ideation` empty-workspace layout, `Monitoring` `_disposed`/error state, all six `.spinner-border` components, `GitSync`/`HostDirtyReconcileDrawer` duplicate classes, `MaxInlineStyleAttributes` CSS hygiene, and `NotFound` / `Error` styling.
  - [x] Verify CLI/bUnit/CSS guardrail tests and `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [ ] **Step 11.68 (Clean Offline Benchmark Pre-Warm, Isolated Caches & Host Tool/Mount Hardening — `v0.2` alongside `12.45A/B`):**
  - [ ] Phase A (`main`, merged into `feat/bench`): mount host user `.dotnet` root `:ro` with container-local `DOTNET_CLI_HOME=/tmp/ncf-dotnet-home`, allowlist host `.dotnet/tools` (`csnav`, `codecondenser`, `mdfetch`) to stop `ilspycmd` exposure, and support per-scope isolated package cache root overrides and `:ro` cache mounts with symmetric drift detection and unit tests.
  - [ ] Phase B (`feat/bench` — `NightCodeForge.Benchmark.Cli`): implement deterministic online dependency pre-warm across Python (`/workspace/.venv`), Node (`node_modules`), C# (`dotnet restore`), and Rust (`cargo fetch`) failing fast as `Error`, run agent containers offline (`--network none`) across all categories with offline env guards, wire isolated `~/.nightcodeforge/benchmarks/cache/*` directories (`:ro` during agent execution) and target-repo cache scrubbing, and verify with unit, `Category=Acceptance`, and full `dotnet test` suites.

- [ ] **Step 11.43C (`Pmad.AI` Opt-In SLM Delegating Chat Clients — `v0.2`):**
  - [ ] Add `ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, and `ToolResultCompaction` (`default: false`, opt-in) to `LocalOptimizationFlags` and `LocalOptimizationFlags.Clone()`.
  - [ ] Wire `ThinkingTraceCompactionChatClient`, `ToolResultCompactionChatClient`, `ToolCallHealingChatClient`, and `ToolLoopCircuitBreakerChatClient` into the `IChatClient` pipeline in `CrucibleAgentHarness` and `IdeationService` (preserving uncompacted `chatHistory` via `MutateInPlace = false`).
  - [ ] Update `SessionTranscriptService`, `TranscriptBrowserService`, `TranscriptMetadataCard.razor`, `GlobalOptimizationSettingsTab.razor`, and `AgentProfilesTab.razor` to serialize, parse, display, and toggle the four opt-in SLM flags.
  - [ ] Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` verifying default opt-out behavior, opt-in activation, non-destructive history preservation, and transcript frontmatter round-tripping.
  - [ ] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

- [ ] **Step 11.49B (Retire `CancellationAwareStream` Workaround Upon `OllamaSharp` PR #400 Upgrade — `v0.2` / Opportunistic):**
  - [ ] Upgrade `OllamaSharp` to the NuGet release containing [awaescher/OllamaSharp#400](https://github.com/awaescher/OllamaSharp/pull/400).
  - [ ] Delete `src/NightCodeForge.Core/Resilience/CancellationAwareStream.cs` and remove `CancellationAwareHttpContent` wrapping from `TransientHttpErrorRetryHandler.SendAsync`.
  - [ ] Remove ambient `CancellationToken` propagation from `StreamingCancellationScope`, keeping only attempt/header lifecycle tracking for `PreHeaderPrefill` vs. `FirstTokenPrefill` diagnostics.
  - [ ] Remove `docs/fixes/OLLAMASHARP_STREAMING_CANCELLATION_PR_SPEC.md`.
  - [ ] Verify all `StreamingIdleWatchdogIntegrationTests` and non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

---

## 4. Completed Fixes Archive

All 71 completed Phase 11 onboarding, hardening, and bug-fix steps (`11.2` through `11.77`, excluding remaining deferred `v0.2` steps above) are archived in:
- **Summary & DoD Record:** [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-11/`](../archive/phase-11/)
