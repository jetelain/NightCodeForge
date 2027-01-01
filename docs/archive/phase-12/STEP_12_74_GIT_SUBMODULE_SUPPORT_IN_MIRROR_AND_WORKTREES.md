# 🧩 Step 12.74: Git Submodule Support in Ext4 Mirror, Task Worktrees & Readiness Auditing

> **Feature Implementation Step (Multi-Repository Onboarding — First-Class Git Submodules)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Target Release:* `v0.2` (Wave 8 — Multi-Repository Onboarding, Submodules & Sandbox Verification)  
> *Prerequisite Steps:* [Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI](../archive/phase-12/STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md)  
> *Related Steps:* [Step 12.75: Workspace Sandbox Build & Test Verification](STEP_12_75_WORKSPACE_SANDBOX_BUILD_AND_TEST_VERIFICATION.md) | [Step 12.76: Control-Plane GitHub Workspace Linking & Multi-Solution Onboarding CLI](STEP_12_76_CONTROL_PLANE_GITHUB_INTEGRATION_AND_ONBOARDING_CLI.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Multi-project repositories that consume shared libraries via `.gitmodules` (such as `QrfHq` referencing `bis-file-formats` and `PmadWiki`, or `ArmaRealMap` referencing `bis-file-formats`) currently fail to build inside NightCodeForge's Linux Ext4 mirror and task worktrees.

Today, [`GitMirrorSyncService.cs`](../../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs) clones host repositories without `--recurse-submodules` or `git submodule update --init --recursive`, and [`GitWorkspaceManager.cs`](../../src/NightCodeForge.Infrastructure/Git/GitWorkspaceManager.cs) runs plain `git worktree add` without hydrating submodules. As a result, submodule directories are empty inside task worktrees, causing missing `ProjectReference` errors at build time.

This step adds first-class Git submodule detection, auditing, Ext4 mirror synchronization, container-portable worktree hydration, and diff/cleanup hygiene.

---

## 2. Required Behaviors & Constraints

### 2.1 Repository Probing & Readiness Auditing
- **Affected Files:**
  [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs),
  [`AuditCommand.cs`](../../src/NightCodeForge.Cli/Commands/AuditCommand.cs),
  [`ControlPlaneStep1268CDtos.cs`](../../src/NightCodeForge.Web/Endpoints/ControlPlaneStep1268CDtos.cs)
- **Requirements:**
  1. **Probe Detection:** When probing a Git repository in `ProbeRepositoryAsync`, detect `.gitmodules` and inspect recursive submodule status (count of declared submodules, uninitialized entries, dirty/mismatched pointers). Surface submodule presence/count and any uninitialized or dirty submodule warning in `RepositoryProbeResult` and `POST /api/v1/workspaces/probe`.
  2. **Audit Gate (`ncf audit`):** Under Pillar 1 (`Git Health`), when `.gitmodules` exists, evaluate `git submodule status --recursive`:
     - Report uninitialized submodules (`-` prefix) as a blocker with explicit remediation (`git submodule update --init --recursive`).
     - Report dirty or pointer-mismatched submodules (`+` prefix) clearly with remediation guidance so baseline commits stay reproducible.
     - Keep repositories with an empty `.gitmodules` file (zero declared submodules) healthy with no false warning.

### 2.2 Ext4 Mirror Submodule Initialization & Synchronization
- **Affected Files:**
  [`GitMirrorSyncService.cs`](../../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs)
- **Requirements:**
  1. **Initialize on Mirror Clone:** In `InitializeMirrorAsync`, when `.gitmodules` exists in the checked-out mirror working tree, synchronize submodule configuration (`git submodule sync --recursive`) and initialize/update submodules recursively (`git submodule update --init --recursive`).
  2. **Synchronize on Base-Branch Pull:** In `PullFromHostAsync`, when `.gitmodules` exists (or after advancing the base branch changes submodule gitlink commits), re-run submodule sync/update so the canonical mirror stays aligned with the host repository's pinned submodule SHAs.
  3. **Local-First Seeding, `protocol.file.allow=always` & `AirGappedMode` Respect:** Where the host repository already has initialized submodule clones, prefer local seeding/reference objects to minimize redundant network fetches and support restricted or offline environments. Because Git ≥ 2.38.1 (CVE-2022-39253) blocks local `file://` / path-based submodule clones and `--reference` by default, pass scoped `-c protocol.file.allow=always` **strictly on trusted local mirror/worktree seeding commands** (never set globally). Handle relative `.gitmodules` URLs (which resolve against the cloned `origin` host path) separately from absolute HTTPS/SSH URLs; under `AirGappedMode`, fail fast rather than attempting external network fetches when not locally seedable (injecting `IOptionsMonitor<SecurityOptions>` into `GitMirrorSyncService` moves it from `7` to `8/10` constructor parameters).
  4. **Fail Loudly with Redacted Diagnostics:** If submodule hydration fails, throw/surface a clear error with credential-redacted output (`GitCredentialRedactor`) instead of silently leaving empty submodule directories.
  5. **Host Probing Safety:** Keep `-c core.fsmonitor=false` active on host probing commands.

### 2.3 Task & Verification Worktree Hydration & Container Portability
- **Affected Files:**
  [`GitWorkspaceManager.cs`](../../src/NightCodeForge.Infrastructure/Git/GitWorkspaceManager.cs)
- **Requirements:**
  1. **Hydrate Task & Verification Worktrees:** In `EnsureWorktreeAsync`, `CheckoutVerificationWorktreeAsync`, and any non-`-task-<int>` verification worktree overload introduced by [Step 12.75](STEP_12_75_WORKSPACE_SANDBOX_BUILD_AND_TEST_VERIFICATION.md) (share the hydration helper across both verification paths), when `.gitmodules` exists in the checked-out worktree, initialize and update submodules recursively — using scoped `-c protocol.file.allow=always` with `--reference` to the canonical mirror's initialized submodule object stores when available so creation is fast and resilient offline.
  2. **Relative-Path Portability Inside Containers:** Ensure worktree path normalization (`EnsureWorktreeRelativePathsAsync` and `GitWorktreeMetadataSanitizer`) normalizes **both** `<worktree>/<submodule>/.git` pointer files **and** host-absolute `core.worktree` entries written by Git inside `.git/worktrees/<name>/modules/<submodule>/config` so Linux container Git operations, `dotnet build`, and SourceLink never encounter broken host-absolute paths inside `/workspace`.
  3. **Safe Worktree Removal:** Ensure `RemoveWorktreeAsync` cleanly removes worktrees containing initialized submodules (`--force` / submodule-aware teardown) without leaving orphaned directories, stuck lock metadata, or corrupting the mirror's `.git/modules/`.

### 2.4 Diff, Checkpoint, Reset & Squash-Merge Hygiene
- **Affected Files:**
  [`GitWorkspaceManager.cs`](../../src/NightCodeForge.Infrastructure/Git/GitWorkspaceManager.cs)
- **Requirements:**
  1. **Avoid Spurious Dirty Submodule Noise:** Pass `--ignore-submodules=dirty` on diff, stat, and clean-tree status checks (`BuildDiffArgs`, `GenerateLiveDiffAsync`, `GenerateDiffStatAsync`, `SyncFromBaseBranchAsync`) so unrelated dirty working-tree status inside unmodified submodules (e.g., line-ending or filemode drift) never pollutes agent diffs, WIP checkpoints, or squash merges.
  2. **Preserve Intentional Gitlink Updates & Refresh on Reset:** Allow an agent task that explicitly modifies a submodule pointer commit to surface that gitlink SHA change normally in diffs, review, and merges. In `ResetTaskBranchToBaseAsync`, refresh/sync submodules after `git reset --hard` so submodule checkouts match the reset commit.

### 2.5 Architectural & `AGENTS.md` Guardrails
- Zero optional constructor parameters and maximum 10 constructor parameters across all modified/new services (`ConstructorParameterCeilingTests` — `GitMirrorSyncService` currently has 7, `GitWorkspaceManager` currently has 7).
- No bare `catch { }` blocks; use dedicated exceptions or logged handling with credential redaction.
- Use constants/enums for Git flags and submodule status prefixes rather than duplicated magic strings.

---

## 3. Deliverables & Definition of Done (DoD)

- [ ] `RepositoryProbeResult` and `POST /api/v1/workspaces/probe` report submodule presence/count and uninitialized/dirty warnings when `.gitmodules` declares submodules.
- [ ] `ncf audit` Pillar 1 checks `git submodule status --recursive` (handling empty `.gitmodules`, uninitialized `-`, and pointer-mismatched `+` entries cleanly).
- [ ] `GitMirrorSyncService` initializes and updates recursive submodules in `InitializeMirrorAsync` and `PullFromHostAsync` with local-first seeding, `AirGappedMode` awareness, and credential-redacted hard failures.
- [ ] `GitWorkspaceManager` hydrates submodules in `EnsureWorktreeAsync` and `CheckoutVerificationWorktreeAsync`, maintains container-portable relative paths inside `/workspace`, avoids spurious dirty-submodule noise in diffs/merges, and cleanly removes worktrees with submodules.
- [ ] Integration tests using real temporary Git repositories with local submodules verify the full lifecycle: clone → mirror init → host submodule commit bump → `PullFromHostAsync` → `EnsureWorktreeAsync` → `CheckoutVerificationWorktreeAsync` → `RemoveWorktreeAsync`, plus empty `.gitmodules` handling and error redaction.
- [ ] Unit tests in `NightCodeForge.Cli.Tests` and `NightCodeForge.Web.Tests` verify `AuditCommand` and workspace probe reporting for submodules.
- [ ] `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
