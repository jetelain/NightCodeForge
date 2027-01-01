# 🐳 Step 11.99: Eager Container Image-Tag Drift Recovery & Safe `ncf-stack-*` Image Pruning

> **Bug Fix & Resiliency Step (Startup/Recovery Container Drift Detection & Superseded Stack Image Garbage Collection)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.2` (Wave 8 — Diagnostics Hardening, Submodules, Sandbox Verification & Onboarding CLI)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Planned (`v0.2`)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

During `v0.2` live validation on `ComicGenCLI` (Task `#323`), rebuilding NCF with updates to [`ContainerStackImageBuilder`](../../src/NightCodeForge.Infrastructure/Execution/ContainerStackImageBuilder.cs) surfaced two container-lifecycle gaps:

1. **Stale Container Image Tag Across Host Restarts:** When `ContainerStackImageBuilder` derives a new image tag (e.g., `ncf-stack-fed40b018131:v7` → `ncf-stack-d49afa2e60c2:v7` → `ncf-stack-335528a94b7d:v7`), an existing task sandbox container (e.g., `ncf-sandbox-task-323`) remains pinned to the older image during cold-resume / startup recovery. Because [`ContainerMountAndDriftBuilder`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs) checks image drift lazily on container `exec` rather than eagerly during startup/task recovery, resumed tasks can run early recovery/LLM compaction work against or alongside a stale container until a manual `ncf env recreate-container` or `ncf task retry-stage --recreate-container` is issued.
2. **Unbounded Accumulation of Superseded `ncf-stack-*` Images:** Each superseded derived stack image remains on disk indefinitely (~8.8 GB each; e.g., `ncf-stack-fed40b018131:v7` at 8.79 GB and `ncf-stack-d49afa2e60c2:v7` at 8.78 GB persisted alongside active `ncf-stack-335528a94b7d:v7` at 8.78 GB). Without safe pruning, iterative stack updates rapidly consume tens of gigabytes of Docker/WSL2 storage.

---

## 2. Required Behaviors & Constraints

### 2.1 Eager Container Image-Tag Drift Detection & Recreation on Recovery
- **Affected Files:**
  [`StartupRecoveryService.cs`](../../src/NightCodeForge.Core/Services/StartupRecoveryService.cs),
  [`ContainerMountAndDriftBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs),
  [`ContainerStackImageBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerStackImageBuilder.cs)
- **Requirements:**
  1. **Detect Tag Drift Before Resumed Execution:** During cold-resume / startup recovery (and before executing recovered task stages), compare each existing sandbox container's actual image tag/ID against the currently computed target stack image tag for that workspace/task.
  2. **Recreate Safely Without Losing Worktree State:** When drift is detected for a recoverable task container that is not actively executing, recreate the container onto the active stack image while preserving the host-mounted worktree, toolchain named volumes, and sandbox configuration.
  3. **Auditability & Fail-Fast Behavior:** Log an auditable event recording the previous image tag, target image tag, and recreation outcome. If image build or container recreation fails, surface a clear failure rather than silently continuing on a stale image.
  4. **Reuse Single Source of Truth & Respect Clean Architecture:** Avoid duplicating drift-detection logic between startup recovery and lazy container-exec checks; share a cohesive comparison helper in `NightCodeForge.Infrastructure`. Because `StartupRecoveryService` lives in `NightCodeForge.Core` (which cannot reference `NightCodeForge.Infrastructure`), invoke eager drift detection/recreation through a Core abstraction (e.g., `IExecutionEnvironmentProvider` in `IExecutionEnvironment.cs` or a dedicated Core contract). Note `ContainerEnvironmentFactory` is already at **10/10** constructor parameters — do not add an 11th parameter.

### 2.2 Safe Garbage Collection / Pruning of Superseded `ncf-stack-*` Images
- **Affected Files:**
  [`ContainerStackImageBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerStackImageBuilder.cs),
  [`EnvironmentDiagnosticShellService.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDiagnosticShellService.cs),
  control-plane remediation endpoint & CLI command in [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web) and [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli)
- **Requirements:**
  1. **Safety Invariant (Never Delete Active or Referenced Images):** Never remove an `ncf-stack-*` image that is:
     - Referenced by any existing (running or stopped) container; or
     - Equal to the currently computed target stack image tag for any registered workspace or open/active task.
  2. **Host-Side Operator Visibility & Dry-Run-First HTTP Contract:** Because `EnvironmentDoctorProbe` executes *inside* the sandbox container (with no Docker CLI or daemon socket), compute and append orphaned/superseded `ncf-stack-*` image count and approximate reclaimable disk space **host-side** in `EnvironmentDiagnosticShellService.RunEnvironmentDoctorAsync` / host-side doctor diagnostics (note `EnvironmentDiagnosticShellService` is at **9/10** constructor parameters — do not exceed 10). Expose safe pruning strictly via an HTTP-only Control-Plane API & CLI contract (e.g., `POST /api/v1/remediation/prune-stack-images` with `AuthPolicyNames.ControlPlaneAdmin`, dry-run preview by default or `--dry-run`, Standby `409 INSTANCE_STANDBY` guard on actual deletion, and `ncf env prune-images [--dry-run] [--json]`). Note `ControlPlaneMutationService` is at **9/10** constructor parameters — prefer a cohesive facade or dedicated remediation service rather than exceeding 10.
  3. **Optional Bounded Retention / Cleanup Policy:** Keep pruning predictable and opt-in or bounded so active builds and rollbacks are not unexpectedly disrupted.
  4. **Respect Constructor & Error Guidelines:** Follow `AGENTS.md` (no optional constructor parameters, `<= 10` constructor parameters, no bare `catch { }` blocks, constants for image prefixes/patterns).

---

## 3. Non-Goals / Out of Scope

- Pruning base images outside the `ncf-stack-*` naming prefix or pruning user-managed Docker images/volumes.
- Deleting named toolchain/cache volumes (e.g., NuGet, Android SDK, pnpm stores).
- Changing the image content-hash formula itself.

---

## 4. Verification Expectations

- Unit tests verifying eager drift detection identifies mismatched image tags and preserves matching containers untouched.
- Unit tests verifying stack image pruning candidate selection excludes images referenced by running/stopped containers and active workspace/task targets, while selecting unreferenced superseded `ncf-stack-*` images.
- `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
