# 🧹 Step 11.100: Git Sync Promotion Errors, Windows Daemon Detachment & Doctor/DiffGuard Hygiene

> **Bug Fix & Resiliency Step (Task Promotion Branch Push Guard, Unstarted Worktree Warning Suppression, Windows Job-Object Detachment & Diagnostics Hygiene)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.2` (Wave 8 — Diagnostics Hardening, Submodules, Sandbox Verification & Onboarding CLI)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Planned (`v0.2`)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

During `v0.2` live validation on `ComicGenCLI` (Task `#323`), four non-blocking operational noise and reliability issues were observed:

1. **Premature `feature/task-<id>` Push `ERR` on Task Promotion:** Immediately after promoting Task `#323`, `TaskWorkspacePreparer.SyncTaskMarkdownAndMirrorAsync` attempted to push `feature/task-323` to `host-origin` before that local branch existed, logging a spurious error (`src refspec feature/task-323 does not match any`).
2. **Spurious Missing-Worktree Startup Warning for Unstarted Blocked Tasks:** `WorkspaceGitRecoveryService` logged a startup warning for missing worktree path `/home/gruearbre/.nightcodeforge/wks/2/task-308` even though Task `#308` is a DAG-blocked `Open` task that has never started executing (`HasExecutionRun == false`).
3. **Detached `ncf server start` Killed by Parent Windows Job Object:** When invoked from an automation shell attached to a Windows Job Object, detached `ncf server start` reported a healthy startup and then exited silently (`UncleanTerminationDetected`, with no shutdown log) as soon as the invoking shell terminated. Workaround during validation required running `ncf server start --foreground` as a daemon process.
4. **Minor `ncf doctor` & DiffGuard Diagnostics Noise:**
   - `ncf doctor` emitted a degraded Storage warning for `/cache/pnpm=RO` even when the configured writable fallback (`/tmp/ncf-pnpm-store=RW`) was ready and healthy.
   - `DiffGuardEndpointResolver` warned that the DiffGuard judge (`Qwen4-35B-A3B:latest`) shares the `qwen` model family with the implementation model without concise actionable remediation guidance.

---

## 2. Required Behaviors & Constraints

### 2.1 Guard Branch Push Before Feature Branch Exists (`TaskWorkspacePreparer`)
- **Affected Files:**
  [`TaskWorkspacePreparer.cs`](../../src/NightCodeForge.Core/Workflow/TaskWorkspacePreparer.cs)
- **Requirements:**
  1. **Check Local Branch Existence Before Pushing:** In `SyncTaskMarkdownAndMirrorAsync` (and any sibling mirror-push path invoked during promotion), verify whether the task's `feature/task-<id>` branch exists locally before attempting to push it to `host-origin`. **Constructor Ceiling:** `TaskWorkspacePreparer` is already at **10/10** constructor parameters (`ConstructorParameterCeilingTests`) — guard branch existence using existing dependencies (e.g., `_gitWorkspaceManager`) or inside `GitMirrorSyncService.PushToHostAsync` without adding an 11th parameter.
  2. **Skip Cleanly Without Spurious Errors or Fallback Alerts:** When the feature branch has not yet been created, skip the push **before** the primary push in `PushToHostAsync` so the dirty-host-tree fallback (`feature/task-<id>-ncf` + `Host Working Tree Dirty` alert) is never triggered, and log at most a `Debug` message (no `Error`). Real push failures on an *existing* branch must continue to log and fail loudly.

### 2.2 Suppress Missing-Worktree Warnings for Never-Started Tasks (`WorkspaceGitRecoveryService`)
- **Affected Files:**
  [`WorkspaceGitRecoveryService.cs`](../../src/NightCodeForge.Core/Services/WorkspaceGitRecoveryService.cs)
- **Requirements:**
  1. **Differentiate Unstarted vs. Previously Executed Tasks:** Do not emit a missing-worktree `Warning` during startup recovery when a task has never started execution (`HasExecutionRun == false`), such as DAG-blocked `Open` tasks waiting on prerequisites.
  2. **Preserve Warnings for Real Missing Worktrees:** Continue warning (and performing appropriate recovery) when a task with `HasExecutionRun == true` is missing its expected worktree directory.

### 2.3 Harden Windows Detached Server Launch Against Job Objects (`ncf server start`)
- **Affected Files:**
  Server lifecycle/process-spawn helper in [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli)
- **Requirements:**
  1. **Attempt Job Breakaway When Supported:** On Windows, investigate and spawn the detached server process with `CREATE_BREAKAWAY_FROM_JOB` / `DETACHED_PROCESS` (when permitted by the parent job object) so exiting the invoking shell does not terminate the server host.
  2. **Explicit Diagnostic When Breakaway Is Disallowed:** If the parent Windows Job Object prohibits breakaway (`JOB_OBJECT_LIMIT_BREAKAWAY_OK` not set or spawn rejected), do not silently pretend the server will outlive the parent shell — extend `IServerProcessController.TryStartDetached` (or return a structured start result with a warning field) so `ServerCommand` emits a clear actionable warning recommending `ncf server start --foreground` under a daemon/service supervisor (or Windows Scheduled Task / service) without failing startup.
  3. **Preserve Non-Windows Behavior:** Keep Linux/macOS detachment semantics intact.

### 2.4 `ncf doctor` Storage Warning & DiffGuard Guidance Hygiene
- **Affected Files:**
  [`EnvironmentDoctorProbe.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDoctorProbe.cs),
  [`DiffGuardEndpointResolver.cs`](../../src/NightCodeForge.Infrastructure/Execution/DiffGuardEndpointResolver.cs)
- **Requirements:**
  1. **Writable Fallback Aware Storage Check:** `EnvironmentDoctorProbe.ParseStorage` already checks both `/cache/npm` (fallback `/tmp/ncf-npm-cache`) and `/cache/pnpm` (fallback `/tmp/ncf-pnpm-store`) uniformly, but reports fallback-ready mounts as `DoctorCheckStatus.Warning`. When a cache mount is read-only (`RO`) *and* its configured fallback store is verified writable (`RW`), report the check as `DoctorCheckStatus.Passed` (with informational fallback context) rather than `DoctorCheckStatus.Warning`. Continue warning/failing if neither path is writable.
  2. **Actionable DiffGuard Model-Family Warning:** When `DiffGuardEndpointResolver` detects the judge shares a model family with the implementation model, include clear, concise guidance identifying which config setting/profile to adjust to restore cross-family independence.

---

## 3. Non-Goals / Out of Scope

- Changing git branch naming conventions or auto-creating feature branches during promotion before stage execution starts.
- Silently disabling DiffGuard model-family independence warnings or altering default judge routing.
- Installing a Windows OS Service wrapper automatically as part of `ncf server start`.

---

## 4. Verification Expectations

- Unit tests verifying `TaskWorkspacePreparer` skips pushing a missing local feature branch and still surfaces push failures when the branch exists.
- Unit tests verifying `WorkspaceGitRecoveryService` ignores missing worktrees for `HasExecutionRun == false` tasks while continuing to warn for `HasExecutionRun == true` tasks.
- Unit tests verifying `EnvironmentDoctorProbe` treats `/cache/pnpm=RO` with healthy `/tmp/ncf-pnpm-store=RW` as non-degraded, and still warns/fails when fallback is unavailable.
- Unit tests verifying `DiffGuardEndpointResolver` overlap warning text includes actionable remediation guidance.
- Unit/platform tests (or explicit manual verification on Windows) confirming detached server launch behavior or breakaway warning output.
- `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
