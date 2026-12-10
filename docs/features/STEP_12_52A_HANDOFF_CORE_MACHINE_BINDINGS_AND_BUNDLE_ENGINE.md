# 🧳 Step 12.52A: Handoff Mode Core — State Separation, Machine Bindings & `.ncf-handoff` Bundle Engine

> **Feature Implementation Step — Sovereign Desktop ↔ Laptop Workspace & Orchestrator Handoff (Core & Storage)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.52B: Handoff Web UI, `ncf handoff` CLI, Taildrop & Atomic Launcher Restart-Swap](STEP_12_52B_HANDOFF_WEB_UI_CLI_TAILDROP_AND_LAUNCHER_SWAP.md) | [Step 12.52C: Direct Tailscale P2P Handoff & `Pmad.LocalApi` Pairing](STEP_12_52C_HANDOFF_P2P_TAILSCALE_STREAMING_AND_LOCALAPI_PAIRING.md) | [Step 12.16A: Tailscale Serve Service](../archive/phase-12/STEP_12_16A_TAILSCALE_SERVE_SERVICE_AND_FORWARDED_HEADERS.md) | [Step 12.16B: Tailscale Settings UI](../archive/phase-12/STEP_12_16B_TAILSCALE_SETTINGS_UI_AND_LIVE_STATUS.md) | [Step 11.54: KeySharp OS Keyring Storage](../archive/phase-11/STEP_11_54_KEYSHARP_OS_KEYRING_STORAGE_FOR_API_KEYS.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`  
> *Status:* Planned (`v0.1.0`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

NightCodeForge users regularly switch between a primary workstation (Desktop) and a portable machine (Laptop), sharing dedicated inference nodes (e.g., Ollama / OllamaRouter instances) over a private Tailscale network without relying on any external cloud service or GitHub remote.

Naive directory synchronization (Syncthing, OneDrive, `rsync`) cannot safely transfer a NightCodeForge instance across machines for five architectural reasons:
1. **SQLite WAL Integrity:** [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs) operates in SQLite WAL mode (`nightcodeforge.db` + `-wal` + `-shm`). Copying live database files without an atomic WAL-consolidated snapshot risks database corruption.
2. **Machine-Local Paths Persisted in SQLite:** [`Workspace`](../../src/NightCodeForge.Core/Domain/Workspace.cs) rows store `RepositoryPath`, `Ext4MirrorPath`, `UseWslForContainers`, and `WslDistribution`, which are valid only on the originating machine (e.g., different drive letters, folder roots, or WSL distribution/user names across Desktop and Laptop).
3. **Split NTFS + WSL2 Ext4 Git Topology:** Host repositories reside on the Windows filesystem (`RepositoryPath`), whereas NightCodeForge's canonical `clone` and `task-{id}` worktrees reside in WSL2 ext4 (`~/.nightcodeforge/wks/{id}/`, resolved by [`WorkspacePathResolver`](../../src/NightCodeForge.Infrastructure/Execution/WorkspacePathResolver.cs)) with the `clone`'s `origin` remote pointing at the host path.
4. **Split-Brain & Service Ownership Conflicts:** Two active instances sharing the same database state would race on Hangfire background jobs, GitHub issue/PR sync jobs, `docs/tasks/` markdown watchers, and the shared Tailscale Service route (`svc:ncf`).
5. **Machine-Bound OS Keyring Secrets:** API keys and GitHub OAuth credentials live in the local OS credential store via `Pmad.KeySharp` ([`KeySharpApiKeySecretStore`](../../src/NightCodeForge.Infrastructure/Security/KeySharpApiKeySecretStore.cs), [`GitHubTokenStore`](../../src/NightCodeForge.Infrastructure/GitHub/GitHubTokenStore.cs)) and must remain configured once per machine.

This step defines the **transport-agnostic Handoff Core**, the **portable `.ncf-handoff` bundle engine**, **machine-local workspace bindings**, **Effective Paused State gating**, and **Standby ownership locking**. It operates 100% locally / air-gapped and forms the shared foundation consumed by both the `v0.1.0` bundle/Taildrop/CLI/Web experience (`12.52B`) and the `v0.3+` incremental peer-to-peer Tailscale streaming transport (`12.52C`).

---

## 2. State Classification Matrix

Every artifact in a NightCodeForge installation MUST belong to exactly one of four lifecycle buckets:

| Bucket | Scope & Artifacts | Handoff Behavior |
| :--- | :--- | :--- |
| **1. Portable Orchestrator & Workspace State** *(Transferred)* | • `nightcodeforge.db` (atomic WAL-consolidated snapshot)<br>• Host repository Git state (full commit history, local branches, tags, `HEAD`, sanitized remote definitions)<br>• Optional uncommitted host working-tree changes (staged + unstaged diffs, untracked non-ignored files)<br>• Gitignored NightCodeForge workspace artifacts (`docs/tasks/`, `docs/transcripts/`, untracked `.nightcodeforge/` excluding machine-local secrets)<br>• NCF ext4 `clone` Git state (full commit history and all refs including `feature/task-*`, base branches, WIP checkpoints)<br>• Workspace `attachments/` store and two-tier `memory/` store | Packaged deterministically into `.ncf-handoff` (or streamed via delta in `12.52C`) and restored atomically on the receiving machine. |
| **2. Machine-Local Configuration & Bindings** *(Never Overwritten)* | • `config/config.json` (LLM provider endpoint, Tailscale options, local discovery scan paths)<br>• `config/machine-bindings.json` (workspace `Uid` $\rightarrow$ local `RepositoryPath`, `WslDistribution`, `UseWslForContainers`, plus machine-local `RoutingTargetOverride`)<br>• Host log files (`logs/`) and instance lifecycle metadata | Strictly preserved per machine. Importing a bundle MUST NEVER overwrite `config/config.json` or another machine's local paths. |
| **3. Reconstructed / Ephemeral Artifacts** *(Skipped — Zero Transfer)* | • `nightcodeforge_hangfire.db` (+ `-wal`, `-shm`)<br>• Ephemeral `task-{id}` Git worktree working directories (and their `bin/`, `obj/`, `node_modules/`, `target/` build outputs)<br>• Docker/Podman containers, `tmp/` scratch directories, container shells | Never packaged. On import, stale Hangfire state and stale `task-{id}` directories are cleared; NightCodeForge startup recovery ([`IStartupRecoveryService`](../../src/NightCodeForge.Core/Services/IStartupRecoveryService.cs)) and [`GitWorkspaceManager`](../../src/NightCodeForge.Infrastructure/Git/GitWorkspaceManager.cs) reconstruct Hangfire jobs and `task-{id}` worktrees cleanly from `feature/task-*` refs. |
| **4. Secrets & Credentials** *(Zero-Secret Invariant)* | • OS keyring entries (`Pmad.KeySharp` API keys and GitHub App OAuth tokens)<br>• `config/default-key.dat` and `config/api-keys.json`<br>• Embedded userinfo/tokens inside Git remote URLs | **Strictly excluded.** Credentials are configured once per machine and MUST NEVER be written into any handoff manifest or bundle archive. |

---

## 3. Required Behaviors & Constraints

### 3.1 Stable Workspace Identity (`Workspace.Uid`)
1. **Immutable Cross-Machine Identifier:** Add a non-null, unique `Guid Uid` property to [`Workspace`](../../src/NightCodeForge.Core/Domain/Workspace.cs) via an EF Core migration (with corresponding baseline column detection in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs)).
2. **Deterministic Backfill:** Existing databases upgrading to this migration MUST backfill non-empty, unique `Uid` values for every existing workspace row. Newly provisioned workspaces MUST generate a `Guid` at creation time.
3. **Invariant Across Handoffs:** Even if integer `Workspace.Id` values remain identical across DB snapshots, `Workspace.Uid` is the authoritative key for matching portable workspace payloads to machine-local bindings (`config/machine-bindings.json`).

### 3.2 Machine-Local Bindings & GPU Routing Override (`config/machine-bindings.json`)
1. **Per-Machine Binding Store:** Introduce a dedicated JSON store (`config/machine-bindings.json` under the application content root, alongside `config/config.json`) holding:
   - **`DefaultRepositoryRoot`:** optional local parent directory used when cloning newly arrived workspaces that do not yet exist on this machine (e.g., `C:\Users\<user>\source\repos`).
   - **`Workspaces` map keyed by `Workspace.Uid`:** stores this machine's local `RepositoryPath`, `UseWslForContainers`, `WslDistribution`, and optional `LastBoundAtUtc`.
   - **Machine-local inference routing override (`RoutingTargetOverride`):** allows a machine without a local GPU (e.g., Laptop on the road) to override [`OllamaRoutingTarget`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs) locally at inference dispatch time (e.g., `None`, `RemapLocalToRemote`, `ForceRemote`, `ForceAuto`) **without mutating persisted `AgentProfile.RoutingTarget` rows in SQLite**, so Desktop's `Local` profiles remain intact when handed back.
2. **Automatic Local Synchronization:** Whenever a workspace is created, cloned, or edited on the current machine, its `Uid` entry in `config/machine-bindings.json` MUST be updated automatically so subsequent exports and round-trip imports require zero re-prompting.
3. **Clean-Break Path Materialization:** Before any workspace payload is imported or applied on a target machine, every incoming workspace MUST have a resolved valid local binding (`RepositoryPath`, `WslDistribution` / `UseWslForContainers`). Missing bindings MUST fail fast during validation unless supplied by the caller/UI (`12.52B`), never falling back to the source machine's paths.
4. **WSL2 Default Resolution & Pre-Flight Reachability:** While both Desktop and Laptop target Windows + WSL2, binding resolution MUST auto-suggest the target machine's default WSL2 distribution via [`WslMetadataService`](../../src/NightCodeForge.Infrastructure/Execution/WslMetadataService.cs) (`GetDefaultDistributionName()`) for newly bound workspaces and derive `Ext4MirrorPath` and canonical `clone` paths dynamically through [`IWorkspacePathResolver`](../../src/NightCodeForge.Infrastructure/Execution/WorkspacePathResolver.cs) for the target machine's current WSL distribution and WSL username rather than copying `/home/<sourceUser>/...` verbatim. Before staging any import, verify that the selected WSL2 distribution is reachable, `git` is executable inside it, and `~/.nightcodeforge/wks/` is writable—failing fast if WSL2 is uninitialized or unreachable.

### 3.3 Effective Paused State Gate (Pre-Flight Requirement)
1. **Mandatory Paused Invariant:** Generating a handoff bundle MUST require NightCodeForge to be in an **effective paused state** verified across all four signals:
   - [`OperationsControlService`](../../src/NightCodeForge.Core/Services/OperationsControlService.cs)`.IsPaused == true` (persisted in SQLite via [`OperationsStateStore`](../../src/NightCodeForge.Infrastructure/Data/OperationsStateStore.cs)).
   - Zero active autonomous task executions reported by [`IWorkerStateService`](../../src/NightCodeForge.Core/Interfaces/IWorkerStateService.cs).
   - Zero LLM inference jobs currently in `Processing` state in Hangfire.
   - Zero active streaming Ideation turns in [`IdeationConversationCoordinator`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs) (`HasActiveTurn == false`).
2. **No Mid-Turn Forced Interruption:** Handoff MUST NOT forcibly abort or kill a mid-flight agent turn to fabricate a pause; if any worker or ideation turn is active, the pre-flight check MUST fail fast (or require the user to pause and let active turns drain first) and report structured blocker details identifying which component is still active.
3. **Ephemeral Worktree Cleanliness Guard:** Before exporting, verify that existing `task-{id}` worktrees for non-closed tasks match committed refs (or report uncommitted worktree changes clearly so no unrecorded sandbox edits are silently lost when `task-{id}` directories are omitted).

### 3.4 Instance Ownership & Standby Mode (Split-Brain Prevention)
1. **Machine-Local Ownership Ledger:** Persist local instance ownership state in a machine-local file under `config/` (e.g., `config/handoff-state.json`, **never** inside `nightcodeforge.db` so ownership state is never overwritten by database import or carried over to the target machine). States:
   - `Active`: Normal host operation.
   - `Transferring`: Transient guard while an export/handoff transaction is executing.
   - `Standby`: Instance has handed off ownership (records `HandedOffAtUtc`, `BundleId`, optional `TargetPeerLabel`, `SourceMachineName`).
2. **Standby Mode Behavioral Locks:** When `Standby` is active on a machine:
   - Global operations MUST remain paused; normal `ResumeOperationsAsync` calls MUST be rejected with a dedicated domain exception until the user explicitly invokes **Reclaim Ownership** (surfacing a split-brain warning if work continued on the other machine).
   - [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs) filesystem watchers MUST be stopped/suppressed so edits or stale files on the standby machine do not mutate the frozen standby database.
   - GitHub recurring sync jobs ([`GitHubIssueSyncService`](../../src/NightCodeForge.Infrastructure/GitHub/GitHubIssueSyncService.cs), [`GitHubTaskMirrorService`](../../src/NightCodeForge.Infrastructure/GitHub/GitHubTaskMirrorService.cs)) MUST NOT trigger automated intake or mutations while in `Standby`.
   - [`TailscaleServeHostedService`](../../src/NightCodeForge.Web/Tailscale/TailscaleServeHostedService.cs) MUST tear down/unadvertise the active `tailscale serve` route (e.g., `svc:ncf`) upon entering `Standby` without overwriting `TailscaleOptions.AutoServe` in `config/config.json`, so your mobile/PWA bookmark cleanly follows ownership to the target machine and automatically re-activates when ownership returns.
3. **Export Ownership Transition:** By default, a successful handoff export transitions the source instance into `Standby` once the bundle is finalized and verified. Support an explicit non-transferring backup mode (`KeepActive` / backup-only flag) only if explicitly requested by the caller/CLI, clearly labeled as a backup rather than a live handoff.

### 3.5 `.ncf-handoff` Bundle Format & Transport-Agnostic Packager / Applier
1. **Archive Container:** Use a standard `.zip`-based `.ncf-handoff` archive (via built-in .NET `System.IO.Compression.ZipArchive`, introducing zero external compression binaries or native library dependencies) with a root `manifest.json` entry so manifests can be inspected in $O(1)$ without decompressing payloads.
2. **Manifest Contract (`manifest.json`):** Must include:
   - `FormatVersion` (integer schema version, starting at `1`).
   - `BundleId` (`Guid`), `CreatedAtUtc`, `SourceMachineName`, `SourceOsDescription`, `ApplicationVersion`.
   - `LatestEfMigrationId` (the latest applied migration ID from `__EFMigrationsHistory`, enabling strict forward-compatibility checks).
   - `IsBackupOnly` (`bool`) and `SourcePaused` (`bool`, must be `true` for handoff bundles).
   - `Workspaces[]`: `Uid`, `Name`, `SourceRepoFolderName`, `DefaultBaseBranch`, `HasHostGitBundle`, `HostRootCommits[]` (root/initial commit SHA(s) from `git rev-list --max-parents=0 HEAD`), `HostHeadRef` / `HostHeadCommit`, `HostBranches[]` (name + SHA), `DirtyTreeIncluded`, `HasDirtyPatch`, `UntrackedFileCount`, `DocsArtifactCount`, `HasCloneGitBundle`, `CloneRefs[]` (ref name + SHA), `AttachmentDigests[]` (`Sha256`, `RelativePath`, `SizeBytes`), `MemoryFileCount`.
   - `Entries[]`: archive-relative path, uncompressed byte size, and lowercase hex `Sha256` checksum for every file in the bundle.
3. **Atomic SQLite Snapshot (`VACUUM INTO`):**
   - Export MUST obtain a consistent, WAL-consolidated, standalone database snapshot using SQLite `VACUUM INTO '<tempSnapshotPath>'` against `nightcodeforge.db` rather than copying raw `-wal`/`-shm` files.
   - Before snapshot or during sanitization, clear or neutralize transient runtime-only values if needed (e.g., `ForgeTask.LastHangfireJobId` becomes stale on target and MUST be cleared on apply; `Operations.IsPaused` MUST be preserved/enforced as `true`).
4. **100% Local Git & Artifact Packaging:**
   - **Host Repository (`RepositoryPath`):**
     - Generate `host.bundle` via `git bundle create <file> --all` covering all local branches, tags, and `HEAD` (handling empty/unborn repos gracefully via manifest flag).
     - Record `HEAD` symbolic ref or detached commit SHA and non-secret remote URLs (explicitly stripping or rejecting any URL containing embedded credentials such as `https://user:token@...`).
     - Support an explicit **`HandoffDirtyTreePolicy`** per workspace on export:
       - `IncludeAsPatch` *(default when dirty)*: capture staged diff (`git diff --cached --binary`), unstaged diff (`git diff --binary`), and untracked non-ignored files (`git ls-files --others --exclude-standard`) into the workspace payload.
       - `CommittedOnly`: omit uncommitted working-tree changes and record that they were skipped.
       - `AbortOnDirty`: fail fast if any workspace has uncommitted changes.
     - Explicitly copy gitignored NightCodeForge workspace directories from the host repository (`docs/tasks/`, `docs/transcripts/`, and untracked `.nightcodeforge/` files excluding any credential/secret patterns).
   - **NCF Ext4 `clone` (`~/.nightcodeforge/wks/{id}/clone`):**
     - Generate `clone.bundle` via `git bundle create <file> --all` so all `feature/task-*` branches, base branches, and WIP checkpoint commits transfer without needing GitHub.
   - **Attachments & Memory:**
     - Package every file under `attachments/` (verifying `Sha256` against [`TaskAttachment`](../../src/NightCodeForge.Core/Domain/TaskAttachment.cs) records) and `memory/` (`~/.nightcodeforge/wks/{id}/memory/`).
5. **Security & Integrity Validation on Inspection / Apply:**
   - Reject any archive entry containing `..`, rooted paths, drive prefixes, backslashes/control characters, or duplicate normalized paths (strict Zip-Slip protection).
   - Validate every entry's actual SHA-256 digest and byte length against `manifest.json` before mutating any workspace directory or staging database.
   - **Schema Compatibility Guard:** Compare `manifest.LatestEfMigrationId` against the target application's known migrations in `AppDbContext`; if unknown (meaning the bundle was produced by a newer NightCodeForge version), fail fast with a clear actionable error instructing the user to upgrade NightCodeForge on the target machine.
   - **Zero-Secret Audit:** Export MUST assert that `config/config.json`, `config/default-key.dat`, `config/api-keys.json`, and known secret filenames/patterns are never added to the archive.
6. **Safe Git & Workspace Restoration on Target:**
   - **Git Root-Commit Matching & Collision Guard:** When resolving bindings for an unbound workspace (such as initial Laptop setup), auto-match against existing local repositories discovered by [`LocalRepositoryDiscoveryService`](../../src/NightCodeForge.Infrastructure/Git/LocalRepositoryDiscoveryService.cs) **only when the candidate shares at least one root commit SHA with `HostRootCommits`** (never blindly by folder name). Similarly, if a user manually selects an existing Git repository whose commit history is completely unrelated to `host.bundle` (zero shared root commits when `HostRootCommits` is non-empty), fail fast rather than overwriting or polluting an unrelated repository.
   - **Target Host Repo (`RepositoryPath` from `config/machine-bindings.json`):**
     - If the target directory does not exist (or is empty), initialize and unbundle `host.bundle`, checking out `HostHeadRef` and recreating sanitized remotes, then apply dirty-tree patches/untracked files and restore `docs/tasks/`, `docs/transcripts/`, and `.nightcodeforge/` artifacts.
     - If the target directory already contains a Git repository, verify it is clean before overwriting refs (fail fast on dirty target working tree unless an explicit overwrite/stash flag was chosen), create local safety backup refs (`refs/ncf-pre-handoff/<utcTimestamp>/*`) for existing branch tips before fast-forwarding/updating refs from `host.bundle`, restore `HEAD`, apply dirty-tree patches/untracked files if present, and restore `docs/tasks/`, `docs/transcripts/`, and `.nightcodeforge/` artifacts.
     - Ensure [`GitMirrorSyncService`](../../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs)`.ConfigureHostRepositoryAsync` runs on newly cloned or first-bound host repositories so `receive.denyCurrentBranch updateInstead`, `core.autocrlf false`, and NCF `.gitattributes`/`.gitignore`/`.editorconfig` invariants are active on the target machine.
   - **Target Ext4 `clone` (`~/.nightcodeforge/wks/{id}/clone`):**
     - Remove any stale `task-{id}` worktree directories on target and prune stale Git worktree metadata.
     - Initialize or update `clone` from `clone.bundle`, force-update `feature/task-*` and base branch refs (recording `refs/ncf-pre-handoff/...` safety refs if an existing `clone` had divergent tips), and **re-point `clone`'s `origin` remote to the target machine's `WorkspacePathResolver.GetHostRemoteUrl(targetRepositoryPath)`** via `GitMirrorSyncService` conventions.
     - Restore `attachments/` and `memory/` under the target's `GetAgentWorkspaceRootPath(workspaceId)`.
7. **Transport-Agnostic Core Abstractions (v0.3 `12.52C` Ready):**
   - Separate manifest/inventory calculation, selective delta filtering (accepting known Git commit tips and known attachment SHA-256 sets so `12.52C` can export incremental Git bundles and skip already-present attachments), and payload application from the `.ncf-handoff` ZIP archive container so P2P streaming plugs in cleanly in `v0.3+` without rewriting core logic.

### 3.6 Target Database State Classification & Initial Machine Bootstrap
Because a freshly installed machine (e.g., first Laptop setup) starts with either no database yet or an auto-seeded standard database (`WorkflowDefinitions`, default `AgentProfiles`, `0` workspaces, `0` tasks), import validation MUST classify the target database state deterministically into one of three modes:

1. **`NoDatabase` (e.g., CLI import prior to first Web launch):**
   - `nightcodeforge.db` does not exist at the configured path.
   - Ensure the target database directory exists, write the imported `nightcodeforge.db` snapshot directly, and skip `.pre-handoff.bak` backup creation and Hangfire DB deletion cleanly without error.
2. **`FreshEmptyDatabase` (fresh Web installation with seeded defaults only):**
   - `nightcodeforge.db` exists, `Workspaces` count is `0`, and `Tasks` count is `0` (even though startup seeding populated default `WorkflowDefinitions` and global `AgentProfiles`).
   - Treated as an intentional initial bootstrap with **zero collision warning**: atomically replace the entire fresh database with the imported `nightcodeforge.db` snapshot (preserving a `.pre-handoff.bak` backup copy and deleting `nightcodeforge_hangfire.db` if present), so all workspaces, tasks, custom workflows, customized agent profiles, conversations, and `SystemSettings` transfer cleanly.
3. **`NonEmptyDatabase` (`Workspaces > 0 || Tasks > 0`):**
   - **Target ownership is `Standby` (expected return/round-trip handoff):** proceed directly with atomic replacement + `.pre-handoff.bak` backup.
   - **Target ownership is `Active` (unexpected collision with potentially unsynced local work):** fail fast / block import until the caller or user provides an explicit overwrite confirmation (`AllowOverwriteActiveNonEmpty`), surfacing existing workspace and task counts.

---

## 4. Deliverables & Testing Checklist

- [ ] **Domain & EF Core Persistence (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`):**
  - [ ] Add `Workspace.Uid` (`Guid`), EF Core migration with deterministic backfill, unique index, and `AppDbContext` baseline guard.
  - [ ] Add `config/machine-bindings.json` store (`DefaultRepositoryRoot`, workspace `Uid` $\rightarrow$ local `RepositoryPath` / WSL settings + machine-local `RoutingTargetOverride`), WSL2 default distro pre-fill & reachability pre-flight, and wire inference routing override cleanly without mutating SQLite `AgentProfiles`.
  - [ ] Add machine-local `config/handoff-state.json` ownership store (`Active` / `Transferring` / `Standby`) and integrate Standby guards into `OperationsControlService`, `TaskMarkdownSyncService`, `GitHubIssueSyncService`, `GitHubTaskMirrorService`, and `TailscaleServeHostedService`.
- [ ] **Handoff Core & Bundle Engine (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`):**
  - [ ] Implement Effective Paused State pre-flight verifier (checking `OperationsControlService.IsPaused`, `IWorkerStateService`, Hangfire processing inference jobs, and `IdeationConversationCoordinator.HasActiveTurn`).
  - [ ] Implement Target DB state classifier (`NoDatabase` / `FreshEmptyDatabase` / `NonEmptyDatabase` with `Active` collision guard).
  - [ ] Implement SQLite `VACUUM INTO` snapshotter, manifest generator/validator (including `HostRootCommits[]` & `SourceRepoFolderName`), SHA-256 integrity & Zip-Slip guard, and schema migration compatibility verifier.
  - [ ] Implement 100% local host repo + ext4 `clone` Git bundling/restoration (including `HostRootCommits` auto-matching & unrelated-repo rejection, `DefaultRepositoryRoot` cloning, `GitMirrorSyncService.ConfigureHostRepositoryAsync`, `HandoffDirtyTreePolicy`, `docs/tasks/` + `docs/transcripts/`, `attachments/`, `memory/`, safety backup refs, and `origin` remote re-pointing to target `GetHostRemoteUrl`).
  - [ ] Keep inventory & bundle creation parameterized by optional known Git tips / attachment SHA-256 digests so `12.52C` incremental P2P delta sync reuses the exact same engine.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for `Workspace.Uid` migration/backfill, `MachineBindingsStore` CRUD & `RoutingTargetOverride` resolution, Effective Paused State blocker reporting, and Target DB state classification (`NoDatabase`, `FreshEmptyDatabase`, `Standby` `NonEmptyDatabase`, and `Active` `NonEmptyDatabase` rejection/override).
  - [ ] Unit tests for `Standby` mode locks (blocking unpause without reclaim, stopping markdown watchers, suppressing GitHub sync, tearing down `svc:ncf` without mutating `config/config.json`).
  - [ ] Integration tests using real SQLite WAL databases + temporary Git repos verifying: `VACUUM INTO` consistency under active WAL writes, fresh-DB replacement carrying over custom profiles/workflows, `HostRootCommits` auto-matching & unrelated-repo rejection, `DefaultRepositoryRoot` cloning, full Git bundle + dirty patch + untracked file + `docs/tasks/` + `feature/task-*` + attachment + memory round-trip, target `origin` URL re-pointing, safety backup refs on divergent target, WSL2 pre-flight reachability error handling, and schema forward-compatibility rejection.
  - [ ] Security tests verifying Zip-Slip rejection, tampered-entry SHA-256 rejection, credential-stripping on Git remote URLs, and a zero-secret audit ensuring `config.json`, `default-key.dat`, `api-keys.json`, and keyring secrets never appear in `.ncf-handoff`.
  - [ ] Run fast tests during development (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) and the full test suite on completion per [AGENTS.md](../../AGENTS.md).
