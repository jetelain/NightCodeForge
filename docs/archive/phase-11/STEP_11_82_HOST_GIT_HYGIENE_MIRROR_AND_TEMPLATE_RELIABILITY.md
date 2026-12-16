# 🧩 Step 11.82: Host Git Hygiene, Visible Mirror Failures & Template Reliability

> **Bug Fix & Workspace Onboarding Step (Explicit Host Git Hygiene, Mirror Error Visibility & Template Retry Safety)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `C5`, `H6`, `M12`, `M15`, `L1`, `L2`  
> *Target Release:* `v0.1.0` (OOBE Readiness)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Workspace creation and repository onboarding currently suffer from silent mutations, swallowed errors, and retry-breaking side effects:
1. **`C5` — Unannounced Host Auto-Commits & Dead Toggle:** `GitMirrorSyncService.ConfigureHostRepositoryAsync` silently edits `.gitattributes` (`* text=auto eol=lf`), `.editorconfig`, and `.gitignore`, flips `core.autocrlf false`, and runs `git add <file>` + `git commit` on the user's active host branch—sweeping any pre-staged user files into NCF's commit and swallowing commit failures (`LogDebug`) when `user.name`/`user.email` is unset. Worse, `WizardStep2StackBranch.razor` renders an `Auto-Configure` toggle (`Model.ConfigureCrossPlatformHygiene`) that has **zero C# readers** and is completely ignored.
2. **`H6` — Swallowed Ext4 Mirror Errors & Fabricated Placeholder Path:** `WorkspaceProvisioningService` catches `InitializeMirrorAsync` exceptions at `LogWarning`, leaves `Ext4MirrorPath = null`, and reports `"Workspace provisioning complete!"`, while `WizardStep4Provisioning.razor` masks `null` with a fabricated `~/.nightcodeforge/wks/{Id}/clone` string and `WizardStep3Environment.razor` silently falls back to `"WSL2: Ubuntu"` if distro discovery fails.
3. **`M12` — Hardcoded 120s Clone Timeout:** `GitMirrorSyncService` hardcodes a 120s timeout on `git clone` over WSL2 9p (`/mnt/c/...`), which can time out on larger `.NET` repositories.
4. **`M15` — Partial Directory Breaks Template Retry:** `WorkspaceTemplateService.ScaffoldWorkspaceAsync` creates `fullTargetPath` without rollback on failure, so clicking **Retry Provisioning** fails `ValidateAndResolveTargetPath`.
5. **`L1` — Hidden WSL Distro Selector for `ContainerSandbox`:** `WizardStep3Environment.razor` hides `Model.WslDistribution` for `ContainerSandbox`, even though Docker runs inside WSL2 on Windows.
6. **`L2` — Ignored `.gitkeep` in `docs/tasks/`:** `WorkspaceHygieneWriter` writes `docs/tasks/.gitkeep` inside a `.gitignore`d directory.
7. **Unconfigured Git Author Identity on Task & Squash-Merge Commits:** NCF's automated Git operations (`GitWorkspaceManager.CreateWipCheckpointAsync`, `SquashAndMergeAsync`, `SyncFromBaseBranchAsync`, `ConflictResolutionVerifier`, `WorkspaceGitRecoveryService`, and `GitHubPullRequestDeliveryService`) run `git commit` / `git merge` / `git commit-tree` without supplying an explicit author or committer identity. In fresh WSL2 distros (which do not inherit Windows host `~/.gitconfig`) or environments with unset `user.name`/`user.email`, the first WIP checkpoint (e.g., `git commit --allow-empty -m "WIP: ..." --no-verify` in `~/.nightcodeforge/wks/{id}/task-{taskId}`) fails with exit code `128` (`Author identity unknown` / `fatal: empty ident name (...) not allowed`). Even when a developer identity is configured, NCF-generated commits on task branches and squashed commits merged onto the developer/base branch (`main`/`master`/etc.) should be deterministically authored by `NightCodeForge <nightcodeforge@localhost>`.

---

## 2. Required Behaviors & Constraints

### 2.1 Explicit Opt-In & Index-Safe Host Git Hygiene (`C5`)
- **Affected Files:** [`GitMirrorSyncService.cs`](../../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs), [`WizardStep2StackBranch.razor`](../../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep2StackBranch.razor), [`WorkspaceCreationWizardModal.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceCreationWizardModal.razor), [`WorkspaceCreationModel.cs`](../../src/NightCodeForge.Web/Models/WorkspaceCreationModel.cs), [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs), [`TaskWorkspacePreparer.cs`](../../src/NightCodeForge.Core/Workflow/TaskWorkspacePreparer.cs)
- **Requirements:**
  1. **Separate Mandatory Mirror Config from Optional Host Hygiene:** Keep `receive.denyCurrentBranch=updateInstead` mandatory for all non-`BareHost` mirrors (required for mirror push-back regardless of `ConfigureCrossPlatformHygiene`) and completely separate from optional host file edits (`.gitattributes`, `.editorconfig`, `.gitignore`, `core.autocrlf`).
  2. **Honor `ConfigureCrossPlatformHygiene` End-to-End (Including `TaskWorkspacePreparer` & `.gitignore`):**
     - Default `Model.ConfigureCrossPlatformHygiene` to `false` (explicit opt-in) and wire it end-to-end. Display an explicit preview/notice in Wizard Step 2 listing which host files (`.gitattributes`, `.editorconfig`, `.gitignore`) and Git config settings (`core.autocrlf`) will be modified and whether a commit will be created when enabled.
     - Split mandatory mirror setup (`receive.denyCurrentBranch=updateInstead`, called by `InitializeMirrorAsync` and `TaskWorkspacePreparer`) from one-time opt-in host hygiene (called only during workspace provisioning when `ConfigureCrossPlatformHygiene == true`) so `TaskWorkspacePreparer` never silently re-mutates the host repository on subsequent task runs. *Constructor Ceiling Constraint:* `TaskWorkspacePreparer` is already at 10/10 constructor parameters per `AGENTS.md`—do not add dependencies to it.
     - Ensure `WorkspaceProvisioningService.EnsureGitIgnoreEntriesAsync` also respects `ConfigureCrossPlatformHygiene` (never mutating `.gitignore` when opt-in hygiene is disabled).
  3. **Index-Safe Host Commits Without Unhandled Failures:**
     - Before creating any host hygiene commit, inspect staged index entries (`git diff --cached --name-only`). If unrelated staged user changes exist, **skip auto-committing** and surface a clear non-fatal warning leaving the hygiene files unstaged (do **not** run `git commit --only -- <files>` blindly, which fails on newly created untracked files and on unborn `HEAD`).
     - When no unrelated staged changes exist, supply NCF's per-command commit identity (`NightCodeForge <nightcodeforge@localhost>`, see Section 2.6) without mutating host `.git/config`, stage only the modified/created NCF files, and create a **single batch commit**; never swallow real commit failures (such as `commit.gpgsign=true` or hook rejections) at `LogDebug`—surface an actionable error/warning instead. Do not mutate `core.autocrlf` when `ConfigureCrossPlatformHygiene` is disabled.

### 2.2 Surface Mirror Provisioning & WSL Probe Failures Visibly (`H6`)
- **Affected Files:** [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs), [`WorkspaceCreationWizardModal.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceCreationWizardModal.razor), [`WizardStep3Environment.razor`](../../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep3Environment.razor), [`WizardStep4Provisioning.razor`](../../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep4Provisioning.razor), [`IWslMetadataService.cs`](../../src/NightCodeForge.Core/Interfaces/IWslMetadataService.cs), [`WslMetadataService.cs`](../../src/NightCodeForge.Infrastructure/Execution/WslMetadataService.cs)
- **Requirements:**
  1. Skip Ext4 mirroring (`InitializeMirrorAsync`) for `ExecutionMode.BareHost` workspaces during provisioning, and ensure `WizardStep4Provisioning.razor` does not display a `"Not initialized"` mirror warning for `BareHost`.
  2. For WSL/Container modes, do not swallow `InitializeMirrorAsync` exceptions; mark mirror provisioning as failed with the real diagnostic error, roll back/delete the newly inserted `Workspace` DB row (or reuse the pending workspace across retries) so clicking **Retry Provisioning** never creates orphan duplicate `Workspace` records, and enable **Retry Provisioning** rather than falsely reporting `"Workspace provisioning complete!"`.
  3. Remove the fabricated fallback string `$"~/.nightcodeforge/wks/{CreatedWorkspace.Id}/clone"` in `WizardStep4Provisioning.razor` (display actual `Ext4MirrorPath` or an explicit `"Not initialized"` warning for non-`BareHost` modes).
  4. Expose a diagnostic WSL probe method on `IWslMetadataService`/`WslMetadataService` (which currently catches all errors and silently returns `"Ubuntu"`) so `WizardStep3Environment.razor` displays real WSL probe status/errors and does not silently write `"Ubuntu"` into `Model.WslDistribution` when discovery fails.
  5. Handle unborn `HEAD` repositories cleanly: during explicit "Initialize Git" (`InitializeGitRepositoryAsync`), create an initial empty commit (`git commit --allow-empty`) using the canonical `NightCodeForge <nightcodeforge@localhost>` per-command identity (see Section 2.6) without mutating host `.git/config`, avoiding accidentally committing untracked files/secrets; and when onboarding an existing external repository with an unborn `HEAD`, fail or handle cleanly with an actionable message rather than failing unpredictably on the first task branch/worktree.

### 2.3 Configurable / Higher `git clone` & `git fetch` Timeout (`M12`)
- **Affected Files:** [`GitMirrorSyncService.cs`](../../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs)
- **Requirements:**
  1. Replace the hardcoded `120`s timeout on `git clone` (both WSL2 9p and local branches) and `PullFromHostAsync` (`git fetch`) with a dedicated configuration-bound options class (e.g., `GitMirrorOptions`, registered with no optional constructor parameters per `AGENTS.md`) carrying a significantly higher default (e.g., `600` seconds or progress-aware idle timeout) so medium/large `.NET` repositories do not fail prematurely over `/mnt/c/...`.

### 2.4 Roll Back Partial Directory on Template Failure (`M15`)
- **Affected Files:** [`WorkspaceTemplateService.cs`](../../src/NightCodeForge.Infrastructure/Templates/WorkspaceTemplateService.cs)
- **Requirements:**
  1. Track whether `ScaffoldWorkspaceAsync` created `fullTargetPath` or populated a pre-existing empty directory, and track whether local scaffolding completed (`localScaffoldCompleted`).
  2. **Rollback Boundary:** Execute rollback **only** if failure occurs **before** `localScaffoldCompleted` becomes `true` (never delete the local repository if Step 4 remote forge publishing fails afterward, preserving **Retry Remote Publish** and **Continue Local-Only**).
  3. When rolling back, delete `fullTargetPath` if newly created (or delete only created children if it pre-existed empty), clearing `FileAttributes.ReadOnly` on `.git/objects/*` before deletion on Windows so clicking **Retry Provisioning** succeeds cleanly against `ValidateAndResolveTargetPath`.

### 2.5 Show WSL Distribution Selector for `ContainerSandbox` & Stop Writing Ignored `.gitkeep` (`L1`, `L2`)
- **Affected Files:** [`WizardStep3Environment.razor`](../../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep3Environment.razor), [`WorkspaceHygieneWriter.cs`](../../src/NightCodeForge.Infrastructure/Templates/WorkspaceHygieneWriter.cs)
- **Requirements:**
  1. Render the `Model.WslDistribution` selector on Windows for **both** `ExecutionMode.WslDirect` and `ExecutionMode.ContainerSandbox`.
  2. Stop creating `docs/tasks/.gitkeep` in `WorkspaceHygieneWriter` because `docs/tasks/` is included in `.gitignore`.

### 2.6 Deterministic NightCodeForge Git Commit Identity
- **Affected Files:** [`GitWorkspaceManager.cs`](../../src/NightCodeForge.Infrastructure/Git/GitWorkspaceManager.cs), [`ConflictResolutionVerifier.cs`](../../src/NightCodeForge.Core/Workflow/ConflictResolutionVerifier.cs), [`WorkspaceGitRecoveryService.cs`](../../src/NightCodeForge.Core/Services/WorkspaceGitRecoveryService.cs), [`GitHubPullRequestDeliveryService.cs`](../../src/NightCodeForge.Infrastructure/GitHub/GitHubPullRequestDeliveryService.cs), [`GitSyncService.cs`](../../src/NightCodeForge.Web/Services/GitSyncService.cs), [`GitMirrorSyncService.cs`](../../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs), [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs), [`WorkspaceTemplateModels.cs`](../../src/NightCodeForge.Core/Domain/WorkspaceTemplateModels.cs), [`WorkspaceTemplateService.cs`](../../src/NightCodeForge.Infrastructure/Templates/WorkspaceTemplateService.cs)
- **Requirements:**
  1. **Shared Identity Constants:** Define shared constants (no magic strings per `AGENTS.md`) for NCF's Git identity: author/committer name `"NightCodeForge"` and email `"nightcodeforge@localhost"` (`NightCodeForge <nightcodeforge@localhost>`), and align `WorkspaceTemplateConstants.DefaultGitUserEmail` (currently `"forge@localhost"`) to `"nightcodeforge@localhost"`.
  2. **Deterministic Authorship on Task Branches & Squashed Base-Branch Commits:** Every NCF-automated commit on task/feature branches (`feature/task-*`) and every squashed commit merged onto the target developer/base branch (`main`/`master`/configured base branch) must set **both author and committer** to `NightCodeForge <nightcodeforge@localhost>` explicitly per command (e.g., via per-invocation `-c user.name=... -c user.email=...` and/or `GIT_AUTHOR_*`/`GIT_COMMITTER_*` environment variables, noting that `--author` alone is insufficient when committer identity is unset). This guarantees identical behavior whether global/local `user.name`/`user.email` is unset (preventing exit code `128` in fresh WSL2/Linux/Windows setups) or configured to a personal developer identity. Must cover:
     - `GitWorkspaceManager.CreateWipCheckpointAsync` (`git commit` and `git commit --allow-empty`).
     - `GitWorkspaceManager.SquashAndMergeAsync` (squashed `git commit` onto `main`/`master`/base branch pushed to the developer branch).
     - `GitWorkspaceManager.SyncFromBaseBranchAsync` (`git merge --no-edit` non-fast-forward merge commits).
     - `ConflictResolutionVerifier` (post-conflict `git commit --no-edit`).
     - `WorkspaceGitRecoveryService.RescueUncommittedChangesCoreAsync` (`WIP-RECOVERY` crash-recovery commits).
     - `GitHubPullRequestDeliveryService` (`docs/tasks` strip commits in both working-tree `git commit` and plumbing `git commit-tree`).
     - `GitSyncService` host dirty-tree reconciliation (`git stash push` and rescue-branch `git merge` when host identity is unset).
  3. **No Mutation of Host `.git/config`:** Never write `user.name` or `user.email` into the user's host repository `.git/config` (essential for `BareHost` mode and `C5` host hygiene). Supply the identity per command for NCF commits, opt-in host hygiene commits (Section 2.1.3), and `InitializeGitRepositoryAsync` initial empty commits (Section 2.2.5); for `WorkspaceTemplateService` initial template commits, keep falling back to the shared `NightCodeForge <nightcodeforge@localhost>` identity only when no Git identity is configured.

---

## 3. Non-Goals / Out of Scope

- Fixing `WslMetadataService` distro parsing and `-c safe.directory=*` (covered in [Step 11.79](STEP_11_79_WSL_DISTRO_PROPAGATION_GIT_AND_DOTNET_PATH.md)).
- Template Pillar 5 `.nightcodeforge/config.json` generation (covered in [Step 11.88](STEP_11_88_NCF_CLI_HARDENING_AND_WEB_UI_CSS_CLEANUP.md)).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Component Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Web.Tests`):**
   - [x] `C5`: Verify `ConfigureCrossPlatformHygiene` defaults to `false`, skips host hygiene edits/commits (including `EnsureGitIgnoreEntriesAsync` and `TaskWorkspacePreparer` runs) while still applying mandatory `receive.denyCurrentBranch=updateInstead` for mirrors; verify `ConfigureCrossPlatformHygiene = true` skips committing when unrelated staged files exist, handles newly created untracked files in a single batch commit without touching user index entries, and surfaces commit failures.
   - [x] `H6`: Verify `BareHost` skips mirroring; verify `WorkspaceProvisioningService` surfaces `InitializeMirrorAsync` failures without leaving orphan duplicate `Workspace` rows on retry; verify `WizardStep4Provisioning` does not fabricate a placeholder path and `WizardStep3Environment` surfaces real WSL probe errors.
   - [x] `M12`: Verify mirror `git clone` and `PullFromHostAsync` (`git fetch`) honor `GitMirrorOptions` (> 120s default).
   - [x] `M15`: Verify failed `ScaffoldWorkspaceAsync` before `localScaffoldCompleted` rolls back newly created files (including `.git/objects/*` read-only attributes on Windows and pre-existing empty directories) so retry passes `ValidateAndResolveTargetPath`, while remote-publish failures preserve the local repo.
   - [x] `L1` & `L2`: Verify `WizardStep3Environment` shows `WslDistribution` for `ContainerSandbox` on Windows, and `WorkspaceHygieneWriter` does not emit `docs/tasks/.gitkeep`.
   - [x] **Deterministic Git Identity (Section 2.6):** Verify in isolated repositories with **no** global/system/local `user.name`/`user.email` (and separately with a different personal identity configured) that `CreateWipCheckpointAsync`, `SquashAndMergeAsync`, non-FF `SyncFromBaseBranchAsync`, `ConflictResolutionVerifier`, `WorkspaceGitRecoveryService.RescueUncommittedChangesAsync`, and `GitHubPullRequestDeliveryService` strip commits succeed without exit code `128`, record author and committer as `NightCodeForge <nightcodeforge@localhost>`, and never write `user.name`/`user.email` to the host repository's `.git/config`; also verify `WorkspaceTemplateConstants.DefaultGitUserEmail` equals `"nightcodeforge@localhost"`.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
   - [x] Run `dotnet test --filter "Category=E2E"` and confirm all end-to-end tests pass.
