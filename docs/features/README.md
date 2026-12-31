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

### ✅ `v0.1.0` — Completed

All `v0.1.0` feature streams—Tier 1 Ideation Backlog Management & Mobile/Tailscale Status (`12.1A`, `12.13A`, `12.13B`, `12.24`, `12.16A`, `12.8A`), Common Trunk (`12.31`, `12.2D`, `12.39`, `11.54`), Native AOT Installer (`12.18A/B/C`), Standalone Crucible Benchmark (`12.23A/B/C`), `v0.1.0` Features (`12.4`, `12.7A/B/C`, `12.22A/B`, `12.32A/B`, `12.40`, `12.41`, `12.42`, `12.44`, `12.46A/B`, `12.47`, `12.48`, `12.50`, `12.51A/B`, `12.52A/B`), and Pre-Release UX Polish, `Pmad.AI` Integration & CLI Polish (`12.56`, `12.57`, `12.58A/B`, `12.59`, `12.60`, `12.61`, `12.62`, `12.66`)—are completed and archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md) (`docs/archive/phase-12/`).

*(Optional opportunistic fix [`11.43C`](../fixes/STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) remains available if desired.)*

---

### 🛡️ `v0.2` — Container Infrastructure, Security, Epics & Operator CLI

#### Track 2A — Cross-Platform Layered Container Images & Isolated Toolchains
*(Completed — `12.45A`, `12.45B`, and `12.45C` archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md), and aligned fix [`11.68`](../archive/phase-11/STEP_11_68_OFFLINE_BENCHMARK_PREWARM_AND_CACHE_ISOLATION.md) archived in [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md).)*

#### Track 2B — Sandbox Customization, Keyring Secrets & Reference Mounts

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.55A** | [🔐 Step 12.55A: Sandbox Customization Domain, Keyring Secret Store, Two-Tier Catalog & Handoff Bindings](../archive/phase-12/STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Adds two-tier Global + Workspace env vars/secrets (`Pmad.KeySharp` `ISandboxSecretStore`, `ISecretRedactor` snapshot, Showcase isolation), strictly `:ro` `/workspace/refs/<alias>` mounts, reserved denylist, security-tier-filtered `ISandboxCustomizationResolver`, and `machine-bindings.json` `SandboxReferencePaths` Handoff readiness. | Completed (`v0.2`) |
| **12.55B** | [🐳 Step 12.55B: Sandbox Runtime Mounts, Secret-Safe Env Injection, Drift Detection & Agent Prompt Context](../archive/phase-12/STEP_12_55B_SANDBOX_RUNTIME_MOUNTS_ENV_DRIFT_AND_AGENT_CONTEXT.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Routes resolution through `ExecutionEnvironmentProvider` (`ContainerEnvironmentFactory` 10/10), pre-creates `wks/{id}/refs/<alias>` stubs, hardens `:ro` & inline script guards in `SandboxPathResolver`, injects Docker secrets safely with `ncf.custom-env.sha256` drift & `TelemetryProcessRunner` redaction, supports `WslDirect`/`BareHost` parity + invalidation, and adds Layer 3 `<sandbox_context>` & Doctor checks. | Completed (`v0.2`) |
| **12.55C** | [🎛️ Step 12.55C: Sandbox Customization Settings UI, Diagnostics & Handoff UX](../archive/phase-12/STEP_12_55C_SANDBOX_CUSTOMIZATION_SETTINGS_UI_DIAGNOSTICS_AND_HANDOFF_UX.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Adds `ISandboxCustomizationUiService`, `GlobalSandboxCustomizationTab.razor`, and `WorkspaceSandboxCustomizationTab.razor` in `Settings.razor` (`scope`/`tab` deep-linking, masked keyring secrets, inline edits, sibling `clone/` picker, `Standard` vs `Ideation` preview, Apply & Recreate), plus `/diagnostics/shell` and `/handoff` readiness integration under `CssArchitectureGuardrailTests`. | Completed (`v0.2`) |

#### Track 2C — Optional Container Network Egress, SSRF & Web UI Security

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.20B** | [🛡️ Step 12.20B: `mdfetch` Documentation Whitelist & SSRF Governance](../archive/phase-12/STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Opt-in `IMarkdownFetchSafetyService` (`EnforceWhitelist = false` by default; broad HTTP/HTTPS access preserved unless enabled), `~/.nightcodeforge/mdfetch-safety.json` generation (with always-on hardcoded `169.254.169.254` cloud metadata deny), `--safety-config` CLI injection, `:ro` container mount + drift symmetry, and `MdfetchSecuritySettingsTab.razor`. | Completed (`v0.2`) |
| **12.21A** | [🛡️ Step 12.21A: Envoy Egress Proxy Sidecar & Transparent `iptables` Container Redirection](../archive/phase-12/STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Opt-in (`Enabled = false`, `Unrestricted` default — broad container network access preserved unless users/admins restrict). `IEnvoyConfigGenerator` (`tls_inspector` SNI / `http_inspector` / `dynamic_forward_proxy`), `IEnvoyEgressProxyManager` (`ENVOY_UID=1337`, `NET_ADMIN` / `iptables` fallback, multi-workspace RFC 1123 names & per-sidecar DNS alias, `AirGappedMode`/`StrictAirGapped` `--network none`), and symmetric 4-mode `ContainerMountAndDriftBuilder` integration. | Completed (`v0.2`) |
| **12.21B** | [🛡️ Step 12.21B: Container Egress Settings UI & Live Blocked-Connection Telemetry](../archive/phase-12/STEP_12_21B_CONTAINER_EGRESS_SETTINGS_UI_AND_BLOCKED_TELEMETRY.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* `IEnvoyEgressAuditService` streaming blocked outbound connection alerts over SignalR to `/monitoring` and `TaskExecutionInspector`, sidecar `docker logs -f` tailing with replay/suppression guards, and `ContainerEgressSettingsTab.razor` (default `Unrestricted`, opt-in egress profiles, WSL-aware `NET_ADMIN` probe, domain tester, and live audit log table). | Completed (`v0.2`) |

#### Track 2D — Workflow Generalization, Task Kinds & Epics

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.54A** | [⚙️ Step 12.54A: Workflow Engine Generalization, Path-Scope Safeguards & Docs/Skills Preset](../archive/phase-12/STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Decouples `TaskOrchestrator`/`WorkflowPipelineEngine` from hardcoded `StandardStageIds`, introduces fail-and-loop-back `DeterministicPathScopeStage` with merge guardrails, seeds the `docs-and-skills` workflow preset, and exposes `workflow:` selection across markdown sync, agent proposals, and creation/detail UI. | Completed (`v0.2`) |
| **12.54B** | [🎯 Step 12.54B: Minimal TaskKind, 1-Level Epic Hierarchy, Markdown Sync & Child Auto-Gating](../archive/phase-12/STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Adds `TaskKind` (`Task`, `Epic`) and 1-level `ParentTaskId` on `ForgeTask` with EF migration & fail-fast hierarchy invariants, separates `parent:` from `depends_on:`, auto-gates `Open` Epics until all active children are `Closed` (cascading unblocks on child completion/rejection/cancellation), and supports batch `kind:`/`parent:` sync in `docs/tasks/*.md` and `propose_tasks`. | Completed (`v0.2`) |
| **12.54C** | [🧭 Step 12.54C: Automated Epic Business-Goal Verification Workflow & Linked Ideation Maturation](../archive/phase-12/STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Adds `WorkflowExecutionMode.VerifyOnBaseBranch`, `ApproveAndCloseEpicAsync`, and the `epic-verification` workflow (`epic-integrated-baseline` + `epic-goal-audit` with child ledger & `SquashCommitSha` context) that emits `Suggested` follow-up tasks on gaps (human-in-the-loop Round N+1) and binds Ideation sessions (`Conversation.TaskId`) to Epics with strict `StageRun` isolation. | Completed (`v0.2`) |
| **12.54D** | [📊 Step 12.54D: Per-Epic Overview, Scoped Kanban Board & Scoped Visual DAG UI](../archive/phase-12/STEP_12_54D_PER_EPIC_OVERVIEW_KANBAN_AND_DAG_UI.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Adds the `🎯 Epics` portfolio view and `/epics/{EpicId}` scope selector to `Backlog.razor`, pinned Epic context header & optional Group-by-Epic swimlanes in `KanbanBoard.razor`, Epic-scoped `DagLayoutEngine` / `DagVisualizer.razor` with external prerequisite ghost nodes and terminal Epic Verification Gate sink node, plus atomic bulk Epic+children promotion and Epic sign-off UI. | Completed (`v0.2`) |

#### Track 2E — Local Control-Plane API & `ncf` Operator CLI

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.68A** | [🛠️ Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](../archive/phase-12/STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Native ASP.NET Core auth/authorization (`AddLocalApiKey` + declarative `Read`/`Tasks`/`Admin` policies via `.RequireAuthorization(...)`) on `/api/v1/*` (Standby-safe, secret-redacted, JSON error/exception handling, zero raw SQL) + HTTP-only control-plane commands (`ncf status`, `workspace list|show`, `task list|show|logs|diff|conversations`, `doctor`) with loopback-guarded `default-key.dat` auth and Epic/workflow fields (`12.54A–B`). | Completed (`v0.2`) |
| **12.68B** | [🛠️ Step 12.68B: Task Lifecycle Mutations, Remediation CLI & Embedded `ncf-operator` Skill](../archive/phase-12/STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md) | *(Completed — archived in [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md).)* Promotes `RestartCurrentStageAsync` and shared environment remediation to Core (shared with `12.34A` Night Watch, `<= 10` ctor params), adds `AuditActors.Cli` / strict `X-Ncf-Actor`, Standby `409` guards, `--confirm` / `--dry-run`, `ncf task sync|promote|reject|cancel|answer|approve|request-changes|retry-stage|restart` (incl. `ApproveAndCloseEpicAsync` from `12.54C`, keeping `docs/tasks/*.md` as the single authoring surface), `ncf env`, `ncf ops`, and optional `ncf-operator` skill in `Core`. | Completed (`v0.2`) |
| **12.68C** | [🛠️ Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI](STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md) | Shared workspace onboarding/update/remove (`ncf workspace probe|add|update|remove`), secret-safe global/workspace settings (`restartRequired` on `llm` provider/endpoint edits, `ncf config show|set|export|apply` with `${ENV_VAR}` secrets & `--dry-run`), and disambiguated Tier 1/2 memory API (`/shared/`, `/local/`, `ncf memory`). | Planned (`v0.2`) |
| **12.68D** | [🛠️ Step 12.68D: Headless & Interactive CLI Triage and Ideation Sessions (SSE Streaming)](STEP_12_68D_CLI_IDEATION_AND_TRIAGE_INTERACTIVE_STREAMING.md) | Exposes `ITriageService` (persisted `runId`, cancel, passive stream) and `IIdeationConversationCoordinator` (SSE heartbeats/redaction, non-deadlocking `ask` + answer endpoint, `Draft` proposal accept/purge, reusing `12.54C` `StageRun` filtering & Epic-linked Ideation) over `/api/v1/*`, plus `ncf triage` and `ncf ideate` (`list`/`delete`, headless JSON + interactive TTY REPL). | Planned (`v0.2`) |
| **12.68E** | [🦉 Step 12.68E: Overwatch Control Plane, Live Runtime Ops & Shared Night Watch Core Contract](STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md) | Shared Core contracts (`IQueueControlService`, `ILlmRuntimeControlService`, `IOverwatchDiagnosticsService`, `IControlPlaneEventStreamService`) reused by `v0.3` Night Watch; `ncf queue`, `ncf llm`, `egress`/`mdfetch-safety` config parity & `ncf egress blocked`, `ncf workflow`, granular `config profile`/`config sandbox` helpers, `ncf task friction`, `ncf metrics`, allowlisted redacted `ncf logs`, reactive `ncf watch` SSE, and expanded `ncf-operator` skill. | Planned (`v0.2`) |

#### Track 2F — Task Suspension & Live GPU Concurrency

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.71** | [⏸️ Step 12.71: Return Task to Suggested (Suspend & Rework Lifecycle)](STEP_12_71_RETURN_TASK_TO_SUGGESTED_SUSPEND_WORKFLOW.md) | Reversible Core transition returning `Open`/`Reviewed`/`Implemented`/`Ready`/`Failed`/`Cancelled` tasks back to neutral `Suggested` (clearing pending questions/badges, superseding `StageRun` convs, cleaning container/worktree when started, preserving spec/attachments/DAG dependencies and Epic child/parent links, keeping `docs/tasks/*.md` active), `POST /api/v1/tasks/{id}/demote`, `ncf task demote\|suspend`, confirmation modal & entry points across Task Detail/Drawer, Inspector, Review, Inbox, and Kanban card `⋯` menu. | Planned (`v0.2`) |
| **12.73** | [⚡ Step 12.73: Hot-Change Flat Inference Concurrency (Live GPU Scaling)](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md) | Restart-free resizing of the flat `NCF-LLM-Inference-Worker` (`1..16`) reusing `GracefulHangfireServerHostedService` (`processing == 0` gate preserving enqueued jobs, optional deferred `ApplyWhenIdle` between stages), live `WorkerStateService` & `OllamaRouterGatewayCard` UI (no restart banner for concurrency-only edits), `/api/v1/ops/concurrency`, and `ncf ops concurrency`. | Planned (`v0.2`) |

---

### 🦉 `v0.3` — Night Watch, Scheduled Tasks & Supply-Chain Hardening

#### Track 3A — Autonomous Night Watch & Self-Healing

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.34A** | [🦉 Step 12.34A: Autonomous Nightwatch — Harness Issue Ledger, Tiered Triage Engine & Orchestrator Failure Recovery](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) | `HarnessIssue` & `NightwatchInterventionRecord` EF Core persistence, `INightwatchSettingsService`, unified `/nightcodeforge/` Nightwatch virtual root, `query_database` SQLite tool, Nightwatch admin tools, and lock-safe reactive stage/pipeline auto-recovery. | Planned (`v0.3`) |
| **12.34B** | [🆘 Step 12.34B: Agent-Invocable Nightwatch SOS Tool (`report_environment_issue`) & In-Flight Environment Remediation](STEP_12_34B_AGENT_NIGHTWATCH_SOS_TOOL_AND_ENVIRONMENT_REMEDIATION.md) | Canonical `report_environment_issue` SOS tool in `WorkflowInteractionToolModule`, in-flight environment/lock/mount probes, automated container/WSL2 repair, and fallback to `WaitingForHuman`. | Planned (`v0.3`) |
| **12.34C** | [📊 Step 12.34C: Nightwatch Telemetry UI, Harness Issue Ledger (`/diagnostics/nightwatch`) & Self-Improvement Task Promotion](STEP_12_34C_NIGHTWATCH_TELEMETRY_HARNESS_ISSUES_UI_AND_SELF_HEALING_BACKLOG.md) | `NightwatchDashboard.razor` (`/diagnostics/nightwatch`), 1-click **Promote to Backlog Task** / **Refine in Ideation**, Nightwatch timeline badges, and `NightwatchSettingsTab.razor`. | Planned (`v0.3`) |
| **12.35B** | [🦉 Step 12.35B: Idle-GPU Nightwatch Deep Transcript & Workspace Analysis (Replacing Legacy AI Diagnostics)](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md) | `INightwatchIdleAnalysisService` using idle GPU windows to scan transcripts, codebases, and two-tier agent memory (`12.41`) and route fixes/cleanup/promotions into `Suggested` tasks and NCF improvements into `HarnessIssue` ledger. | Planned (`v0.3`) |

#### Track 3B — Scheduled Tasks & Automated Dependency Upgrades

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.63A** | [⏰ Step 12.63A: Scheduled TaskKind, Cron Trigger Engine, Markdown Sync & Generic Check-and-Update Workflow](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md) | Adds `TaskKind.Scheduled`, `TaskOrigin.Scheduled`, `ScheduledTriggerKind`, schedule config + `ScheduledTaskRunLog` persistence (`FindingsRecorded` outcome), Hangfire recurring job sync (`ncf-scheduled-task-{id}`) with `Status` vs `IsEnabled`/pause/Air-Gapped/overlap (`SkipIfTriggerRunning`, `SkipIfActiveRun`, `CancelAndReplace`)/circuit-breaker guardrails, pluggable `IScheduledTaskTrigger` (`AgenticCheckAndUpdate` for external contract/schema/data-snapshot monitors like pricing/OpenAPI/model catalogs, self-contained `DeterministicScript`), clean-tree-guarded `report_no_changes` tool & shared pipeline `NoChanges` short-circuit, `scheduled-check-and-update` preset, and `docs/tasks/*.md` sync. | Planned (`v0.3`) |
| **12.63B** | [📦 Step 12.63B: Deterministic Dependency Scanner, Maturity/Vulnerability Policy Engine & Ecosystem Adapters](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md) | Adds workspace/per-schedule dependency upgrade policies (`AlwaysLatest` vs `VulnerabilitiesOnly`, `MinimumReleaseAgeDays` with `MissingPublishTimestamp` fail-safe, CVE age bypass, ordered glob `PackageRules`, grouping modes), `IVulnerabilityAdvisoryProvider` (NuGet index + OSV.dev, canonical `SecurityFindingSeverity`, host-side egress checks), extensible `IDependencyEcosystemAdapter` (`NuGet` + `npm` first-class, aligned for PyPI/Cargo/Go), and `ScheduledTriggerKind.DependencyUpgrade`. | Planned (`v0.3`) |
| **12.63C** | [🛡️ Step 12.63C: Conditional Pipeline Routing, Deterministic Upgrade Workflow & Mandatory Silent-Breaking-Change Review](STEP_12_63C_DEPENDENCY_UPGRADE_WORKFLOW_AND_BREAKING_CHANGE_REVIEW.md) | Adds forward-only `OnPassNextStageId`/`OnFailNextStageId` routing (mutually exclusive with explicit `LoopBackStageId`) in `WorkflowPipelineEngine`, `DeterministicDependencyUpgradeStage`, `anti-downgrade` sub-stage, fail-safe risk assessment & `MergeMode.Automatic` downgrades, and the 6-stage `dependency-upgrade` preset (green build/test skips `upgrade-fix`; mandatory `dependency-review` checks silent breaking changes on every run). | Planned (`v0.3`) |
| **12.63D** | [🗓️ Step 12.63D: Scheduled Tasks UI, Dependency Upgrade Policy Settings & Upgrade Review Diagnostics](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md) | Adds `⏰ Schedules` view (exempt from 7-day cutoff) and `/schedules` routes in `Backlog.razor`, `Kind = Scheduled` authoring with cron/next-run preview and contract/schema/snapshot monitor templates, modular `📦 Dependencies` workspace Settings tab (`DependencyPolicySettingsTab.razor`) with live dry-run scanner & rules editor, and reusable Upgrade Summary Card across Review Room, Task Inspector, and Task Detail. | Planned (`v0.3`) |

#### Track 3C — Supply-Chain Hardening, Toolchain Pinning & Nightly Test Watchdog

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.64A** | [🐳 Step 12.64A: CI Workflows, Container Base Images & Toolchain Pin Maintenance](STEP_12_64A_CI_CONTAINER_AND_TOOLCHAIN_PIN_MAINTENANCE.md) | Adds `DockerContainerAdapter` (`FROM` tag-variant preservation + `@sha256:` pinning), `GitHubActionsAdapter` (40-char commit SHA pinning + `# vX.Y.Z` comments), and `ToolchainPinAdapter` (`global.json`, `.config/dotnet-tools.json`, `.nvmrc`, `packageManager`, `rust-toolchain.toml`, `go.mod` `toolchain` directive only) plugged into Step `12.63B`/`12.63C` with `12.64B` pinning coordination. | Planned (`v0.3`) |
| **12.64B** | [🔐 Step 12.64B: Package Integrity, Cryptographic Signatures, Provenance Verification & Build-Hook Guardrails](STEP_12_64B_PACKAGE_INTEGRITY_SIGNATURES_AND_PROVENANCE.md) | Adds `WorkspaceSupplyChainPolicy`, `IPackageIntegrityVerifier` (locked restores, NuGet signatures & `packageSourceMapping`, npm `sha512` & Sigstore provenance, OCI digest/optional Cosign, Actions SHA pins), pre-review `supply-chain-guard` (`AgentLoopback` on remediable new-dep errors), and non-looping post-review `security-guardrail` (build-hook tamper + mature new deps) integrated into Step `12.7A–C`. | Planned (`v0.3`) |
| **12.64C** | [📜 Step 12.64C: Transitive Vulnerability Scanning, License Compliance Policy & Deterministic SBOM Generation](STEP_12_64C_TRANSITIVE_VULNERABILITIES_LICENSE_POLICY_AND_SBOM.md) | Adds `ITransitiveDependencyGraphExtractor` (NuGet & npm lockfiles), 3-tier transitive remediation (direct bump -> opt-in `TransitiveSecurityPin` incl. CPM flag -> `FindingsRecorded` unfixable report), `WorkspaceLicensePolicy` (compound SPDX `AND`/`OR`, pre-review `FailGate` vs non-looping `BlockAutoMerge`), deterministic CycloneDX 1.5 / SPDX 2.3 JSON SBOM export, optional in-PR refresh, and `ScheduledTriggerKind.SbomRefresh`. | Planned (`v0.3`) |
| **12.65** | [🧪 Step 12.65: Nightly Slow / E2E Test Suite & Deterministic Flaky-Test Watchdog](STEP_12_65_NIGHTLY_E2E_SUITE_AND_FLAKY_TEST_WATCHDOG.md) | Adds `ScheduledTriggerKind.TestSuiteWatchdog` (`SkipIfTriggerRunning`, infra-only circuit breaker), structured TRX/JUnit parsing in `TestDiagnosticsParser`, targeted failed-test re-runs classifying `DeterministicRegression` (with suspect commits) vs `ConfirmedFlake`, rolling `TestHealthEntry` ledger with strict `ActiveLinkedTaskId` deduplication (`FindingsRecorded`), `.trx` attachments, and Watchdog UI panel. | Planned (`v0.3`) |

#### Track 3D — Shared `Pmad.AI` Package Deduplication

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.67** | [✂️ Step 12.67: Migrate Pi-Style Context Compaction to `Pmad.AI` & `Pmad.AI.Agents`](STEP_12_67_PMAD_AI_PI_STYLE_COMPACTION_MIGRATION.md) | Retires NightCodeForge's local compaction classes under `src/NightCodeForge.Agents/Compaction/` and migrates all 8 callers onto shared `Pmad.AI` (`ModelCalibratedTokenEstimator`, `FileOperationTracker`, `ConversationSerializer`) and `Pmad.AI.Agents` (`PiStyleCompactionStrategy`, `PiStyleCompactionOptions`), preserving task-anchor, cold-resume, multimodal window, and provider-specific summarizer callbacks. | Planned (`v0.3`) |

---

### 🔭 `v0.4+` — Future Backlog (VM Sandboxes, Extensibility, Ecosystem & Nice-to-Haves)

*(Aligned with Deferred/Opportunistic Bug Fix [Step 11.43C](../fixes/STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md).)*

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **12.53A** | [🖥️ Step 12.53A: Cross-Platform VM Sandbox Core, Incremental Sync & `remote_terminal` Tool](STEP_12_53A_REMOTE_VM_SANDBOX_CORE_DELTA_SYNC_AND_REMOTE_TERMINAL_TOOL.md) | Host-brokered `remote_terminal` tool in `CanonicalTools`, single warm VM lifecycle with lazy start & per-task isolation, strictly one-way incremental `git ls-files` delta sync (preserving in-VM `bin/`/`obj/`), `Pmad.KeySharp` token storage, `RestrictedReadOnly` guard, and `TaskContainerReaper` cleanup. | Deferred (`v0.4+`) |
| **12.53B** | [🪟🍎 Step 12.53B: Windows QEMU & macOS Tart VM Drivers, Guest Isolation & Remote LAN Runner Daemon](STEP_12_53B_WINDOWS_QEMU_AND_MACOS_TART_VM_DRIVERS_AND_RUNNER_DAEMON.md) | Headless QEMU driver (`-accel whpx` on Windows Home/Pro alongside WSL2, `-accel kvm` on Linux) with `qcow2` CoW overlays, QMP saved-state checkpoints, `virtio-serial` guest agent & Win32 Job Objects; Apple Silicon Tart APFS CoW driver (`tart exec`); LAN/host-isolated networking with optional `12.21A`-style egress filtering or strict air-gap; and authenticated `ncf-runner` LAN daemon. | Deferred (`v0.4+`) |
| **12.53C** | [🛠️ Step 12.53C: Cross-Platform VM Sandbox Settings UI, Deterministic Gates & Live Diagnostics](STEP_12_53C_REMOTE_VM_SANDBOX_SETTINGS_UI_DETERMINISTIC_GATES_AND_DIAGNOSTICS.md) | `RemoteSandboxesSettingsTab.razor`, per-workspace target opt-in in `WorkspaceSettingsTab.razor`, live VM status cards & lifecycle controls, `ncf` CLI diagnostics, `remote_terminal` transcript badges, and optional post-Linux deterministic cross-OS verification gate with Stage 3 loopback. | Deferred (`v0.4+`) |
| **12.9** | [📜 Step 12.9: Custom Repository Scripts for Deterministic Steps (Bash, Python, PowerShell)](STEP_12_9_CUSTOM_SCRIPTS_FOR_DETERMINISTIC_STEPS.md) | Execution of custom repository scripts in `.nightcodeforge/scripts/` during deterministic stages across Bash, Python, and PowerShell. Injection of `PipelineDataBag` environment variables and output directives. | Deferred (`v0.4+`) |
| **12.10A** | [⚡ Step 12.10A: Remote HTTP/SSE Model Context Protocol (MCP) Server Integration](STEP_12_10A_MCP_HTTP_SERVER_INTEGRATION.md) | Official `ModelContextProtocol` (`v2.2.0`) integration, `IMcpSession`, `HttpClientTransport`, tool discovery & namespacing (`mcp_{server}_{tool}`), `CrucibleAgentHarness` wiring, and transcript/telemetry logging. | Deferred (`v0.4+`) |
| **12.10B** | [⚡ Step 12.10B: Isolated Stdio MCP Servers inside `ContainerSandbox`](STEP_12_10B_MCP_CONTAINER_SANDBOX_STDIO_INTEGRATION.md) | Interactive `docker exec -i -w ...` `StdioClientTransport` builder, WSL/Container/Host dispatch matrix, and sandbox security tier enforcement. | Deferred (`v0.4+`) |
| **12.49A** | [🔄 Step 12.49A: Hot-Swap LLM Provider & Live Options Reload](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md) | Enables restart-free switching between `Ollama`, `OllamaRouter`, and `OpenAiCompatible` (and endpoint updates) when LLM inference queues are idle and empty via keyed DI routing facades, live `IOptionsMonitor<LlmProviderOptions>`, fresh-install reloadable `HostConfigurationSources`, cache/warm-session eviction, and updated Settings UX. | Deferred (`v0.4+`) |
| **12.49B** | [⚡ Step 12.49B: Hot-Change Concurrency & 3-Tier (L/M/S) Hangfire Inference Workers](STEP_12_49B_HOT_CONCURRENCY_AND_TIERED_LMS_HANGFIRE_WORKERS.md) | Partitions Hangfire inference into fixed `L`/`M`/`S` model-capability tiers (builds on `12.73` flat hot concurrency and `12.49A` provider hot-swap). *(Deferred: flat live concurrency `1..16` is delivered in `v0.2` via [`12.73`](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md); Qwen 4 arrival and internal benchmarks showing Ornith/Flint underperformance removed the immediate need for heterogeneous L/M/S fleet scheduling.)* | Deferred (`v0.4+`) |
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
* **12.56:** Migrated Multimodal Vision Pipeline to `Pmad.AI.Vision` & `Pmad.AI.Vision.ImageSharp` (`0.0.8`).
* **12.57:** Migrated Reasoning Normalization, Capability Parsing & OpenAI Metadata Extractors to `Pmad.AI.Reasoning` & `Pmad.AI.OpenAI` (`0.0.8`) with `ThinkingEffort.ExtraHigh` EF migration.
* **12.58A:** Per-Tool Rich Chat Rendering & Unified Tool Call Cards across Ideation, Task Inspector (incl. Stage 0 Triage), and Transcripts.
* **12.58B:** Conversation Stream Ergonomics, Markdown Code Copy (`ncf-cache-v5`), Inspector-to-Review CTA, Visual Image Lightbox & `TaskInspector.razor.css`.
* **12.62:** Rich Markdown & Multiline Rendering for `ask` Tool Cards & Question Inbox with safe inline option chips and `MarkdownLinkContext` routing.
* **12.59:** Ideation Model Catalog Override Picker, Session Rename/Delete Management & Per-Session Draft Persistence (`ncf-cache-v6`).
* **12.60:** Review Room Diff Ergonomics, Fingerprint-Keyed Viewed Tracking, File/Hunk Navigation & Sticky Actions (`ncf-cache-v7`).
* **12.61:** Global Command Palette (`Ctrl+K` / `Cmd+K`) with ARIA listbox navigation, workspace switching, smart task routing, and Standby-safe global actions (`ncf-cache-v8`).
* **12.45A, 12.45B & 12.45C:** Cross-Platform Layered Container Images (`ncf-agent-base:v7` w/ Chromium `t64` libs + `fonts-noto-color-emoji` & `ncf.dockerfile.sha12` auto-rebuild), Multi-Stage Stack Layers (incl. JDK-only MAUI/Android), Named Toolchain Volumes (`ncf-android-sdk-{arch}` auto-bootstrap), Container-Native `agy`, Runtime Hardening, `ContainerToolchainsTab`, `EnvironmentDoctorProbe` Upgrade, Multi-Distro/macOS Installer & Pinned-Image Auto-Resolve UX.
* **12.66:** `ncf` CLI Server Control (`status`/`start`/`stop`/`restart`/`logs`), context-aware `ncf web` (`ui`/`open`) launcher, `ncf installer`/`ncf upgrade` shortcuts, shared `CliInstanceResolver`, `InstanceLifecycleState.ListeningUrls`, and per-command `--help`.

---

## 3. Completed Features Archive

Completed feature steps (`12.1A`, `12.1B`, `12.2A`, `12.2B`, `12.2C`, `12.2D`, `12.3`, `12.4`, `12.5A`, `12.5B`, `12.6`, `12.7A`, `12.7B`, `12.7C`, `12.8A`, `12.8B`, `12.8C`, `12.11A`, `12.11B`, `12.11C`, `12.11D`, `12.13A`, `12.13B`, `12.14`, `12.16A`, `12.16B`, `12.17`, `12.18A`, `12.18B`, `12.18C`, `12.19`, `12.20A`, `12.20B`, `12.21A`, `12.21B`, `12.22A`, `12.22B`, `12.23A`, `12.23B`, `12.23C`, `12.24`, `12.25A`, `12.25B`, `12.26`, `12.27`, `12.29`, `12.30`, `12.31`, `12.32A`, `12.32B`, `12.33A`, `12.33B`, `12.35A`, `12.36A`, `12.36B`, `12.37`, `12.38`, `12.39`, `12.40`, `12.41`, `12.42`, `12.44`, `12.45A`, `12.45B`, `12.45C`, `12.46A`, `12.46B`, `12.47`, `12.48`, `12.50`, `12.51A`, `12.51B`, `12.52A`, `12.52B`, `12.55A`, `12.55B`, `12.55C`, `12.56`, `12.57`, `12.58A`, `12.58B`, `12.59`, `12.60`, `12.61`, `12.62`, `12.66`, `12.69`, `12.70`, `12.72`) are archived in:
- **Summary & DoD Record:** [`docs/archive/12_EXTEND_FEATURES.md`](../archive/12_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-12/`](../archive/phase-12/)
