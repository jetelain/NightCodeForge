# 🛠️ Step 12.53C: Cross-Platform VM Sandbox Settings UI, Deterministic Gates & Live Diagnostics

> **Feature Implementation Step — Web UI, CLI Diagnostics & Post-Linux Deterministic Verification**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.53A: Cross-Platform VM Sandbox Core, Incremental Sync & `remote_terminal` Tool](STEP_12_53A_REMOTE_VM_SANDBOX_CORE_DELTA_SYNC_AND_REMOTE_TERMINAL_TOOL.md) | [Step 12.53B: Windows QEMU & macOS Tart VM Drivers, Guest Isolation & Remote LAN Runner Daemon](STEP_12_53B_WINDOWS_QEMU_AND_MACOS_TART_VM_DRIVERS_AND_RUNNER_DAEMON.md)  
> *Related Steps:* [Step 12.45B: Sandbox Toolchain Management UI, Environment Doctor & Multi-Distro/macOS Installer Alignment](STEP_12_45B_SANDBOX_TOOLCHAIN_UI_DIAGNOSTICS_AND_MULTI_DISTRO_INSTALLER.md) | [Step 12.22B: Diagnostic Bash Console Web UI](../archive/phase-12/STEP_12_22B_DIAGNOSTIC_BASH_CONSOLE_WEB_UI.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md) | [docs/ARCHITECTURE.md](../ARCHITECTURE.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Web`, `src/NightCodeForge.Cli`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Web.Tests`, `tests/NightCodeForge.Acceptance.Tests`  
> *Status:* Proposed (`v0.3+`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

With the core warm-VM lifecycle, incremental delta sync, `remote_terminal` tool ([Step 12.53A](STEP_12_53A_REMOTE_VM_SANDBOX_CORE_DELTA_SYNC_AND_REMOTE_TERMINAL_TOOL.md)), and QEMU/Tart/`ncf-runner` backends ([Step 12.53B](STEP_12_53B_WINDOWS_QEMU_AND_MACOS_TART_VM_DRIVERS_AND_RUNNER_DAEMON.md)) in place, operators need clear configuration, health validation, live VM observability, and optional automated post-Linux cross-platform quality gates.

This step delivers:
1. Global Cross-Platform Runners configuration UI (`RemoteSandboxesSettingsTab.razor`) and CLI diagnostics.
2. Per-workspace target opt-in & sanitized-git configuration inside [`WorkspaceSettingsTab.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceSettingsTab.razor).
3. Live warm-VM status telemetry, manual operator lifecycle controls (**Warm Now**, **Stop / Suspend**, **Reset Checkpoint**), and Task Inspector / Transcript badges for `remote_terminal` calls.
4. An optional **post-Linux deterministic cross-platform verification gate** (0 GPU tokens) integrated with Stage 4 / Stage 6 loopback to Stage 3.

---

## 2. Required Behaviors & Constraints

### 2.1 Global Cross-Platform Runners Settings (`RemoteSandboxesSettingsTab.razor`)
1. **Target CRUD & Configuration:**
   - Provide a dedicated Settings tab to add, edit, enable/disable, and remove global platform targets (`win-x64`, `macos-arm64`, etc.).
   - Expose clear configuration fields per target: driver kind (`QemuWindows` / `TartMacOs`), locality (`Local` vs. `Remote LAN ncf-runner URL`), OS-keyring bearer token entry (write-only masked field backed by `Pmad.KeySharp`, never displaying stored secrets), golden image / checkpoint reference, vCPU & memory limits, idle suspend timeout, command timeout ceiling, network isolation mode (`InternetOnly` default blocking host/LAN, optional `Filtered` using `EgressProfile` from [Step 12.21A](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md), or `StrictAirGapped`), and background checkpoint-reset policy.
2. **Pre-Flight "Test Connection & Probe Guest" Action:**
   - Validate local hypervisor prerequisites (`HypervisorPlatform`/`WHP` on Windows, `KVM` on Linux, `tart` on macOS) or remote `ncf-runner` authentication and TLS/LAN reachability.
   - Probe guest agent readiness and report detected in-guest toolchains (`.NET SDK`, `pwsh`, `git`, Xcode CLT / `clang` where applicable).
   - Surface actionable domain error messages and remediation steps (e.g., missing Windows `HypervisorPlatform` feature, missing golden image, invalid runner token) instead of generic failures.

### 2.2 Per-Workspace Target Assignment (`WorkspaceSettingsTab.razor`)
1. **Workspace Target Opt-In:**
   - Allow enabling or disabling configured global platform targets per workspace inside [`WorkspaceSettingsTab.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceSettingsTab.razor) (persisted in workspace settings / synced with `.nightcodeforge/config.json`).
   - Display a clear notice when a workspace has `RestrictedReadOnly` / untrusted intake scope explaining that `remote_terminal` remains disabled for untrusted triage.
2. **Sync & Verification Overrides:**
   - Expose the per-workspace `InitializeSanitizedGit` toggle for repositories whose tests shell out to `git`.
   - Allow optional target-specific build/test command overrides when a repository's cross-OS verification command differs from its Linux preset.

### 2.3 Live VM Status, Operator Controls & Transcript Telemetry
1. **Live Warm-VM Telemetry & Manual Lifecycle Controls:**
   - Broadcast real-time per-target VM state transitions (`Stopped`, `Starting`, `Warm`, `Resetting`, `Unreachable`) over SignalR, displaying current active task ID (if any), last sync delta byte/file count, and idle suspend countdown.
   - Provide manual operator actions per target:
     - **Warm Now:** Pre-warms the VM on demand before overnight runs.
     - **Stop / Suspend:** Cleanly stops or saves state immediately.
     - **Reset to Clean Checkpoint:** Discards the working overlay / re-clones from golden state. MUST refuse safely (or queue until idle) when a task command is actively executing.
2. **CLI Diagnostics (`ncf`):**
   - Extend `ncf` CLI diagnostics (`ncf doctor` / target status subcommand) to verify configured local hypervisor prerequisites and remote `ncf-runner` connectivity headlessly.
3. **Inspector & Session Transcript Presentation:**
   - Render distinct platform badges (`win-x64`, `macos-arm64`), shell indicators (`pwsh` / `zsh`), cold-wake indicator, and incremental sync summary (files/bytes synced, duration) on `remote_terminal` tool invocations inside the Task Execution Inspector and session transcripts.

### 2.4 Optional Post-Linux Deterministic Cross-Platform Verification Gate
1. **CPU-Only Post-Linux Execution Order:**
   - Provide an opt-in deterministic workflow stage (alongside [`DeterministicBuildStage`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicBuildStage.cs) and [`DeterministicTestStage`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicTestStage.cs)) consuming **0 GPU tokens**.
   - Execute **only after** Linux deterministic build and tests succeed, avoiding slow cross-OS VM work on broken Linux edits.
2. **Unified Warm-VM & Delta-Sync Execution + Stage 3 Loopback:**
   - Run the workspace's configured build/test commands against each enabled verification target using [Step 12.53A](STEP_12_53A_REMOTE_VM_SANDBOX_CORE_DELTA_SYNC_AND_REMOTE_TERMINAL_TOOL.md)'s exact warm-VM lifecycle and one-way incremental sync engine.
   - On failure, capture platform-tagged compiler diagnostics and failed test summaries into `PipelineDataBag` and trigger the existing **in-job loopback to Stage 3 (`Implementation`)**, enabling the agent to inspect and fix the failure directly using `remote_terminal`.

### 2.5 UI Architecture & CSS Hygiene Constraints (`AGENTS.md`)
1. **Presentation/Logic Separation:**
   - Keep `.razor` files strictly focused on presentation, layout, and user interaction; extract target validation, token masking state, diagnostics formatting, and state mapping into dedicated UI services/helpers in `NightCodeForge.Web` or `NightCodeForge.Core`.
2. **Pure-CSS 3-Layer Cascade & Guardrails:**
   - Place all component-specific styles in colocated `*.razor.css` files with zero `<style>` tags, zero static `style="..."` attributes, design tokens strictly from `theme.css`, `box-shadow` instead of `transform: scale(...)` on clickable controls, and full compliance across the 4 responsive breakpoints verified by `CssArchitectureGuardrailTests`.

---

## 3. Deliverables & Testing Checklist

- [ ] **Settings, Telemetry & Diagnostics UI (`NightCodeForge.Web`, `NightCodeForge.Cli`):**
  - [ ] `RemoteSandboxesSettingsTab.razor` + colocated `.razor.css` + extracted presentation/validation helper service.
  - [ ] Per-workspace target toggles, `InitializeSanitizedGit`, and verification overrides in `WorkspaceSettingsTab.razor`.
  - [ ] Real-time VM state cards (`Stopped`/`Starting`/`Warm`/`Resetting`/`Unreachable`), manual **Warm Now** / **Stop** / **Reset Checkpoint** actions, and `remote_terminal` transcript/inspector badges.
  - [ ] `ncf` CLI cross-platform runner diagnostics probe.
- [ ] **Post-Linux Deterministic Gate (`NightCodeForge.Core`):**
  - [ ] Opt-in deterministic cross-platform verification stage running after Linux build/test gates, populating `PipelineDataBag` with platform-tagged errors/failures, and triggering Stage 3 loopback.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for deterministic cross-platform gate: skipped when no targets enabled, skipped if Linux gate failed, executes delta sync + configured commands on pass, injects platform-tagged diagnostics and triggers Stage 3 loopback on failure.
  - [ ] bUnit tests for `RemoteSandboxesSettingsTab`, `WorkspaceSettingsTab` target assignment, masked keyring token UX, active-task guard on checkpoint reset, and `remote_terminal` transcript badge rendering.
  - [ ] Run `CssArchitectureGuardrailTests` and fast unit/integration tests (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) during development, and full test suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
