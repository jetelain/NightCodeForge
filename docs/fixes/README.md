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

### 🐳 `v0.2` — Container Infrastructure & Security (Aligned Fixes)

*Completed — Step `11.68` (Phase A & Phase B on `main`) is archived in [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md) (`docs/archive/phase-11/`).*

### 🔍 `v0.2` — Wave 8 Diagnostics & Hardening Fixes

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.99** | [🐳 Step 11.99: Eager Container Image-Tag Drift Recovery & Safe `ncf-stack-*` Image Pruning](STEP_11_99_CONTAINER_IMAGE_DRIFT_RECOVERY_AND_STACK_IMAGE_PRUNING.md) | Detect/recreate stale sandbox containers eagerly on recovery via Core abstraction when derived `ncf-stack-*` tags change, report orphaned images host-side in doctor diagnostics, and add dry-run-first HTTP-only pruning. | Planned (`v0.2`) |
| **11.100** | [🧹 Step 11.100: Git Sync Promotion Errors, Windows Daemon Detachment & Doctor/DiffGuard Hygiene](STEP_11_100_GIT_SYNC_PROMOTION_ERRORS_WINDOWS_DAEMON_DETACH_AND_DOCTOR_HYGIENE.md) | Guard premature `feature/task-<id>` push on promotion, suppress missing-worktree warnings for unstarted (`HasExecutionRun == false`) blocked tasks, harden/warn on Windows Job-Object termination for detached `ncf server start`, and clean up `/cache/npm` + `/cache/pnpm` writable-fallback & DiffGuard overlap diagnostics. | Planned (`v0.2`) |
| **11.101** | [🩺 Step 11.101: Environment Doctor Scope Awareness for System Nightwatch & Read-Only Workspace Clones](STEP_11_101_DOCTOR_SCOPE_AWARENESS_FOR_NIGHTWATCH_AND_CLONE.md) | Avoid requiring `.NET` / companion tools or failing `dotnet` probes on base-only `SystemNightwatch` containers (`ncf-agent-base:v7`), and treat intentionally read-only `/workspace` mounts (`WorkspaceClone`, `SystemNightwatch`) as `Passed` while keeping writable `TaskWorktree` failures fatal. | Planned (`v0.2`) |
| **11.102** | [📊 Step 11.102: Coverage Gate Rounding-Noise Tolerance & Invariant Culture Formatting](STEP_11_102_COVERAGE_GATE_ROUNDING_TOLERANCE_AND_INVARIANT_FORMATTING.md) | Ignore sub-`0.01%` floating-point jitter in `DeterministicTestWithCoverageGate`, normalize `-0.0` in `QualityGateMetricsExtractor`, prevent contradictory `"85.47% to 85.47% (Delta: -0.00%)"` failures, and format all gate percentages with `CultureInfo.InvariantCulture`. | Planned (`v0.2`) |
| **11.103** | [🛡️ Step 11.103: DevSkim Sanitized Command & In-Container Reproducibility](STEP_11_103_DEVSKIM_SANITIZED_COMMAND_AND_CONTAINER_REPRODUCIBILITY.md) | Sanitize DevSkim `ExecutedCommand` (`-I .`, container-safe `-O`, scrub host/temp paths from output/errors) and bake `Microsoft.CST.DevSkim.CLI` into `.NET` and non-`.NET` stack containers (`DOTNET_ROLL_FORWARD=LatestMajor`, offline parity) while keeping `ncf-agent-base:v7` base-only. | Planned (`v0.2`) |

### 🔭 `v0.4+` / Opportunistic Fixes

| Step | Specification | Focus & Key Deliverables | Status |
| :--- | :--- | :--- | :--- |
| **11.43C** | [⚡ Step 11.43C: `Pmad.AI` Opt-In SLM Delegating Chat Clients (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction` & `ToolResultCompaction`)](STEP_11_43C_PMAD_AI_SLM_DELEGATING_CHAT_CLIENTS_OPT_IN.md) | Expose four opt-in (`default: false`) flags on `LocalOptimizationFlags` (`ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, `ToolResultCompaction`) tailored for small local LLMs ($\le 8\text{B}$–$14\text{B}$), wiring `ToolCallHealingChatClient`, `ToolLoopCircuitBreakerChatClient`, `ThinkingTraceCompactionChatClient`, and `ToolResultCompactionChatClient` into the `IChatClient` pipeline (`MutateInPlace = false`) alongside Settings UI toggles and transcript frontmatter metadata. | Deferred (`v0.4+`) |

---

## 3. Definition of Done (DoD) Checklist for Remaining Fixes

- [ ] **Step 11.99 (Container Image-Tag Drift Recovery & Stack Image Pruning — `v0.2`):**
  - [ ] Detect derived `ncf-stack-*` image tag drift eagerly during startup/task recovery via Core abstraction and recreate drifted non-running sandbox containers while preserving worktree and named volumes.
  - [ ] Report orphaned `ncf-stack-*` images host-side and add dry-run/safe HTTP-only operator pruning (never removing images used by containers or active workspace/task targets).
  - [ ] Add unit/API/CLI tests covering eager drift detection and safe pruning selection, and pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.
- [ ] **Step 11.100 (Git Sync Promotion Errors, Windows Daemon Detachment & Doctor/DiffGuard Hygiene — `v0.2`):**
  - [ ] Guard `TaskWorkspacePreparer` mirror push (staying at 10/10 ctor params) so missing `feature/task-<id>` branches are skipped cleanly on promotion while real failures on existing branches still surface.
  - [ ] Suppress missing-worktree startup warnings in `WorkspaceGitRecoveryService` for tasks with `HasExecutionRun == false` while preserving warnings for previously started tasks.
  - [ ] Attempt Windows Job-Object breakaway for detached `ncf server start` when allowed and emit an explicit actionable warning via `IServerProcessController` when disallowed.
  - [ ] Treat `/cache/npm=RO` and `/cache/pnpm=RO` with healthy writable `/tmp` fallbacks as non-degraded in `EnvironmentDoctorProbe`, and add actionable remediation guidance to `DiffGuardEndpointResolver` model-family overlap warnings.
  - [ ] Add targeted unit tests and pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.
- [ ] **Step 11.101 (Environment Doctor Scope Awareness for System Nightwatch & Read-Only Workspace Clones — `v0.2`):**
  - [ ] Propagate explicit base-image / `SystemNightwatch` scope context into `EnvironmentDoctorProbe` so `ncf-agent-base:v7` does not fail on missing `dotnet`/companion tools or exit `127`.
  - [ ] Treat intentionally read-only `/workspace` mounts (`WorkspaceClone`, `SystemNightwatch`) as `Passed` while keeping read-only writable `TaskWorktree` and unwritable `$HOME` failing.
  - [ ] Add targeted unit/API tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Web.Tests`, and pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.
- [ ] **Step 11.102 (Coverage Gate Rounding-Noise Tolerance & Invariant Culture Formatting — `v0.2`):**
  - [ ] Add a named rounding-noise tolerance constant in `DeterministicTestWithCoverageGate` so sub-`0.01%` drops that round to `0.00%` pass cleanly while genuine drops (`>= 0.01%`) continue failing with non-contradictory messages.
  - [ ] Format all percentage values in `DeterministicTestWithCoverageGate` with `CultureInfo.InvariantCulture` (never host-locale commas/spaces like `85,47 %` or `-0,00 %`).
  - [ ] Normalize `-0.0` negative zero to `0.0` in `QualityGateMetricsExtractor.Extract` rounded display metrics while keeping raw `CoverageDelta` accurate.
  - [ ] Add unit tests in `DifferentialGateTests` (noise pass, `0.01%` boundary fail, `fr-FR` culture invariant formatting, `-0.0` normalization) and pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.
- [ ] **Step 11.103 (DevSkim Sanitized Command & In-Container Reproducibility — `v0.2`):**
  - [ ] Separate host execution args from sanitized `ExecutedCommand` (`-I .`, omit host temp `-O` or use `/tmp/devskim.sarif`, preserve `-f sarif`/`-g`/`--ignore-rule-ids`) and scrub host/WSL temp paths (including `cliSarifPath`) from `DevSkimScanResult.RawOutput` and exception messages in `DevSkimSastRunner`.
  - [ ] Bake `SecurityConstants.DevSkimPackageId` into `/opt/ncf-dotnet-tools` for both `.NET` (`DotnetCompanionPackages` with `BuildHomePath`/`BuildNuGetPackagesPath` isolation) and non-`.NET` stack images (`ncf-mdfetch-stage` + `ENV DOTNET_ROLL_FORWARD=LatestMajor` + offline NuGet parity), keeping `ncf-agent-base:v7` base-only.
  - [ ] Add unit tests in `NightCodeForge.Infrastructure.Tests` covering sanitized command/output redaction and `.NET`/non-`.NET` Dockerfile generation (online & offline), and pass `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.
- [ ] **Step 11.43C (`Pmad.AI` Opt-In SLM Delegating Chat Clients — `v0.4+`):**
  - [ ] Add `ToolCallHealing`, `ToolLoopCircuitBreaker`, `ThinkingTraceCompaction`, and `ToolResultCompaction` (`default: false`, opt-in) to `LocalOptimizationFlags` and `LocalOptimizationFlags.Clone()`.
  - [ ] Wire `ThinkingTraceCompactionChatClient`, `ToolResultCompactionChatClient`, `ToolCallHealingChatClient`, and `ToolLoopCircuitBreakerChatClient` into the `IChatClient` pipeline in `CrucibleAgentHarness` and `IdeationService` (preserving uncompacted `chatHistory` via `MutateInPlace = false`).
  - [ ] Update `SessionTranscriptService`, `TranscriptBrowserService`, `TranscriptMetadataCard.razor`, `GlobalOptimizationSettingsTab.razor`, and `AgentProfilesTab.razor` to serialize, parse, display, and toggle the four opt-in SLM flags.
  - [ ] Add unit tests in `NightCodeForge.Agents.Tests` and `NightCodeForge.Core.Tests` verifying default opt-out behavior, opt-in activation, non-destructive history preservation, and transcript frontmatter round-tripping.
  - [ ] Verify all non-E2E tests pass via `dotnet test --filter "Category!=Acceptance&Category!=E2E"`.

---

## 4. Completed Fixes Archive

All 95 completed Phase 11 onboarding, hardening, and bug-fix steps (`11.2` through `11.98`, excluding `11.43C` listed above) are archived in:
- **Summary & DoD Record:** [`docs/archive/11_EXTEND_FEATURES.md`](../archive/11_EXTEND_FEATURES.md)
- **Step Specifications:** [`docs/archive/phase-11/`](../archive/phase-11/)
