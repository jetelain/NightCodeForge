# 🩺 Step 11.101: Environment Doctor Scope Awareness for System Nightwatch & Read-Only Workspace Clones

> **Bug Fix & Resiliency Step (Base-Image Tool Probing & Intentional Read-Only `/workspace` Mount Semantics)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.2` (Wave 8 — Multi-Repository Onboarding, Submodules & Sandbox Verification)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Planned (`v0.2`)  
> *Prerequisite Steps:* [Step 12.45A: Cross-Platform Layered Container Images & Toolchain Volumes](../archive/phase-12/STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md) | [Step 12.45B: Sandbox Toolchain UI, Environment Doctor & Multi-Distro Installer](../archive/phase-12/STEP_12_45B_SANDBOX_TOOLCHAIN_UI_DIAGNOSTICS_AND_MULTI_DISTRO_INSTALLER.md)  
> *Related Steps:* [Step 11.100: Git Sync Promotion Errors, Windows Daemon Detachment & Doctor/DiffGuard Hygiene](STEP_11_100_GIT_SYNC_PROMOTION_ERRORS_WINDOWS_DAEMON_DETACH_AND_DOCTOR_HYGIENE.md) | [Step 12.75: Workspace Sandbox Build & Test Verification](../features/STEP_12_75_WORKSPACE_SANDBOX_BUILD_AND_TEST_VERIFICATION.md)  
> *Target Projects:* [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Live validation of `ncf doctor` against a healthy NightCodeForge `v1.0.0` host and an active workspace (`ComicGenCLI`) revealed two false-negative failures that prevent `ncf doctor` from acting as a reliable onboarding readiness gate:

1. **System Nightwatch Base-Image Probe Requires `.NET` Tools (Exit Code `127`):** `ncf doctor` executes in `SystemNightwatch` scope against `ncf-agent-base:v7` (where `Stacks` is empty / `IsBaseImage` is `true`). Because [`EnvironmentDoctorProbe.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDoctorProbe.cs) currently treats an empty `Stacks` collection as *"probe every stack including `.NET`"*, it fails with `Missing core tool(s): dotnet`, missing `.NET` companion tools (`csnav`, `mdfetch`, `codecondenser`, `ncf`), a failed `.NET & ICU Readiness` probe, and overall exit code `127` — even though `.NET` was intentionally moved to `ncf-agent-dotnet:v7` in [Step 12.45A](../archive/phase-12/STEP_12_45A_CROSS_PLATFORM_LAYERED_CONTAINER_IMAGES_AND_TOOLCHAIN_VOLUMES.md).
2. **`WorkspaceClone` Scope Fails on Intentionally Read-Only Working Directory (`/workspace/clone`):** `ncf doctor --workspace <id>` resolves `SandboxScopeKind.WorkspaceClone` with default `SecurityTier = Standard` ([`ControlPlaneQueryService.cs`](../../src/NightCodeForge.Web/Services/ControlPlaneQueryService.cs)). Because the `WorkspaceClone` scope keeps `/workspace` `:rw` while intentionally mounting `scope.DefaultWorkingDirectory` (`/workspace/clone`) read-only via `ProtectCloneWorkingTree = true` when no `taskId` is provided, [`EnvironmentDoctorProbe.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDoctorProbe.cs)'s identity check currently fails with `/workspace/clone is not writable`, since it only permits a read-only working directory when `securityTier == SandboxSecurityTier.RestrictedReadOnly`.

---

## 2. Required Behaviors & Constraints

### 2.1 Base-Image & System Nightwatch Tool Probing
- **Affected Files:**
  [`EnvironmentDoctorProbe.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDoctorProbe.cs),
  [`EnvironmentDiagnosticShellService.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDiagnosticShellService.cs)
- **Requirements:**
  1. **Explicit Base-Image / Scope Awareness:** Propagate explicit base-image and scope intent (`IsBaseImage` and/or `SandboxScopeKind.SystemNightwatch`) into the doctor probe context constructed by `EnvironmentDiagnosticShellService` so the probe distinguishes a *base-only container* from an *unconfigured multi-stack workspace*. Note `EnvironmentDiagnosticShellService` is already at **9/10** constructor parameters (`ConstructorParameterCeilingTests`) — avoid unnecessary new dependencies.
  2. **Base-Only Tool & Globalization Checks:** When probing a `SystemNightwatch` or base-only container image (`ncf-agent-base:v7`), require only base OS tools (e.g., `git`, `rg`) and verify `libicu` presence cleanly without requiring `dotnet` or `.NET`-packaged companion tools (`csnav`, `mdfetch`, `codecondenser`, `ncf`), and without invoking `dotnet --list-sdks` or `dotnet nuget list source` (eliminating exit code `127`).
  3. **Preserve Full `.NET` Workspace Checks:** Keep full `.NET` SDK, `dotnet --info`, `dotnet --list-sdks`, NuGet source listing, and companion-tool (`csnav`, `mdfetch`, `codecondenser`, `ncf`) verification unchanged for `.NET` stack workspaces and task worktrees.

### 2.2 Read-Only Workspace Clone Identity Check
- **Affected Files:**
  [`EnvironmentDoctorProbe.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDoctorProbe.cs),
  [`EnvironmentDiagnosticShellService.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDiagnosticShellService.cs)
- **Requirements:**
  1. **Derive Expected Working-Directory Writability from Mount Contract:** In `WorkspaceClone` (`Standard` security tier), `/workspace` itself is mounted `:rw` while `scope.DefaultWorkingDirectory` (`/workspace/clone`) is mounted `:ro` via `ProtectCloneWorkingTree = true`, and `EnvironmentDoctorProbe.BuildPosixScript` tests `[ -w {scope.DefaultWorkingDirectory} ]`. Determine whether the probed working directory is expected to be read-only from `SandboxSecurityTier`, `ScopeKind`, `ProtectCloneWorkingTree`, **and** longest-prefix matching of `scope.DefaultWorkingDirectory` against the resolved mount entries (not strictly literal `/workspace`).
  2. **Propagate Context / Expected Flags to `ParseOutput`:** Because `EnvironmentDoctorProbe.ParseOutput` does not currently receive `EnvironmentDoctorContext` or `expectedMounts`, pass the needed context/expected-RO flags into `ParseOutput` or emit explicit script markers (e.g., `IS_BASE_IMAGE`, `WORKSPACE_EXPECTED_RO`) so parsing remains deterministic and self-contained.
  3. **Pass Intentional Read-Only Mounts:** When `scope.DefaultWorkingDirectory` is intentionally mounted read-only (such as `WorkspaceClone` or `SystemNightwatch`), report the identity check as `Passed` with a clear informational note (e.g., `/workspace/clone read-only (expected for WorkspaceClone)`), rather than `Failed`.
  4. **Preserve Real Permission Failures:** Continue reporting `Failed` when a writable `TaskWorktree` (`Standard` security tier) cannot write to `scope.DefaultWorkingDirectory`, or when `$HOME` is not writable in any scope.

### 2.3 Coordination with `Step 11.100`
- Together with [Step 11.100](STEP_11_100_GIT_SYNC_PROMOTION_ERRORS_WINDOWS_DAEMON_DETACH_AND_DOCTOR_HYGIENE.md) (which addresses `/cache/pnpm=RO` with writable `/tmp/ncf-pnpm-store=RW` fallback hygiene), a healthy host and workspace MUST yield a clean `Healthy` (exit code `0`) result for both `ncf doctor` and `ncf doctor --workspace <id>`.

---

## 3. Non-Goals / Out of Scope

- Adding the `.NET` SDK or `.NET` companion tools back into `ncf-agent-base:v7`.
- Making `WorkspaceClone` `/workspace` mounts writable.
- Executing repository `buildCommand` or `testCommand` inside `ncf doctor` (owned by [Step 12.75](../features/STEP_12_75_WORKSPACE_SANDBOX_BUILD_AND_TEST_VERIFICATION.md)).

---

## 4. Verification Expectations

- Unit tests in `NightCodeForge.Agents.Tests` confirming:
  - `SystemNightwatch` / base-only script generation and output parsing do not require `dotnet` or `.NET` companion tools, do not invoke `dotnet --list-sdks` / `dotnet nuget list source`, and report `Passed` with `libicu` and base tools present.
  - `.NET` stack workspace/task-worktree probes still fail when `dotnet` or companion tools are missing.
  - `WorkspaceClone` identity check reports `Passed` when `scope.DefaultWorkingDirectory` (`/workspace/clone`) is intentionally read-only.
  - `TaskWorktree` (`Standard` security tier) identity check still reports `Failed` when `scope.DefaultWorkingDirectory` is read-only.
  - Unwritable `$HOME` continues to report `Failed` in every scope.
- Unit/API tests in `NightCodeForge.Web.Tests` verifying `GET /api/v1/diagnostics/doctor` reports `isHealthy: true` for healthy `SystemNightwatch` and `WorkspaceClone` scopes.
- `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
