# 🔄 Step 12.52B: Handoff Web UI, `ncf handoff` CLI, Taildrop & Atomic Launcher Restart-Swap

> **Feature Implementation Step — Sovereign Desktop ↔ Laptop Handoff Experience (Transport, Lifecycle & UI)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Related Steps:* [Step 12.52A: Handoff Mode Core & `.ncf-handoff` Bundle Engine](STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md) | [Step 12.52C: Direct Tailscale P2P Handoff & `Pmad.LocalApi` Pairing](STEP_12_52C_HANDOFF_P2P_TAILSCALE_STREAMING_AND_LOCALAPI_PAIRING.md) | [Step 12.16A: Tailscale Serve Service](../archive/phase-12/STEP_12_16A_TAILSCALE_SERVE_SERVICE_AND_FORWARDED_HEADERS.md) | [Step 12.16B: Tailscale Settings UI](../archive/phase-12/STEP_12_16B_TAILSCALE_SETTINGS_UI_AND_LIVE_STATUS.md) | [Step 12.44: CSS Architecture & Scoped Styles](../archive/phase-12/STEP_12_44_CSS_ARCHITECTURE_RATIONALIZATION_AND_SCOPED_STYLES.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Launcher`, `src/NightCodeForge.Cli`, `src/NightCodeForge.Web`, `src/NightCodeForge.Installer`, `tests/NightCodeForge.Web.Tests`, `tests/NightCodeForge.Cli.Tests`, `tests/NightCodeForge.Installer.Tests`, `tests/NightCodeForge.Acceptance.Tests`  
> *Status:* Planned (`v0.1.0`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

Building on the transport-agnostic Handoff Core and `.ncf-handoff` bundle engine specified in [Step 12.52A](STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md), this step delivers the end-to-end user experience for `v0.1.0`:
1. **Atomic Launcher Restart-Swap** so a live Web UI instance can safely replace `nightcodeforge.db` and `nightcodeforge_hangfire.db` while offline and come right back online on the new state.
2. **Optional Taildrop Transfer (`tailscale file cp` / `tailscale file get`)** over the user's Tailscale network while keeping plain local `.ncf-handoff` file export/import 100% air-gapped and offline-capable.
3. **`ncf handoff` CLI** commands for scripted or headless workflows.
4. **Handoff Web UI (`/handoff`) and Global Standby Banner** allowing frictionless Desktop $\leftrightarrow$ Laptop transitions and first-time workspace path/GPU binding.
5. **Lightweight Install Wizard & Maintenance Hub Touchpoints** in `NightCodeForge.Installer` (first-boot `/handoff?tab=import` launch shortcut, read-only `Standby` status badge, version-parity upgrade guidance, and config preservation during in-place upgrades) without pulling EF Core, SQLite, or Handoff domain logic into the Native AOT installer binary.

---

## 2. Required Behaviors & Constraints

### 2.1 Atomic Launcher Restart-Swap (`NightCodeForge.Launcher` & `NightCodeForge.Web/Program.cs`)
Because `AppDbContext` and Hangfire hold active SQLite WAL file locks while the ASP.NET Core host is running, replacing `nightcodeforge.db` MUST happen atomically across a clean process boundary:

1. **Launcher Restart Exit Code (`ExitCodeClassifier` & `LauncherSupervisor`):**
   - Define a dedicated `ExitCodeRestartRequested` constant in [`ExitCodeClassifier`](../../src/NightCodeForge.Launcher/ExitCodeClassifier.cs) (distinct from `ExitCodeSuccess`, configuration/launch error codes, and OS signal codes).
   - Update [`LauncherSupervisor`](../../src/NightCodeForge.Launcher/LauncherSupervisor.cs) to recognize `ExitCodeRestartRequested` as an intentional restart request: spawn a fresh Web host immediately with zero crash-backoff delay and without incrementing consecutive rapid-crash counters.
   - Launch the supervised child process with an explicit environment indicator (e.g., `NCF_SUPERVISED_BY_LAUNCHER=1`) so the Web host knows whether in-place restart-swap is available.
2. **Staged Import Protocol (While Web Host Is Running):**
   - Validate bundle checksums, Zip-Slip safety, schema migration compatibility, and `config/machine-bindings.json` completeness *before* modifying live files.
   - Restore workspace Git/attachment/memory/docs payloads and stage the incoming `nightcodeforge.db` snapshot + a deterministic `handoff-pending-apply.json` marker (recording staged DB path, desired post-apply `KeepPaused` flag, and bundle metadata) into a staging directory under the content root.
   - If running under `NightCodeForge.Launcher`, persist updated `config/machine-bindings.json`, trigger graceful host shutdown (`IHostApplicationLifetime.StopApplication()`), and exit the process with `ExitCodeRestartRequested`.
   - If running **unsupervised** (e.g., `dotnet run` during development or manual launch), complete staging, surface a clear prompt instructing the user to restart NightCodeForge, and complete the swap automatically on next boot.
3. **Early Startup Apply (`Program.cs` — Pre-EF Core / Pre-Hangfire):**
   - Strictly **before** registering or opening any SQLite connection (`AppDbContext` or Hangfire), [`Program.cs`](../../src/NightCodeForge.Web/Program.cs) MUST inspect for `handoff-pending-apply.json`:
     1. Ensure the target SQLite directory exists (`NoDatabase` bootstrap case); if an existing `nightcodeforge.db` is present (`FreshEmptyDatabase` or `NonEmptyDatabase`), back it up to `nightcodeforge.db.pre-handoff-<utcTimestamp>.bak` and remove any stale `-wal`/`-shm` sidecars for the replaced live file.
     2. Atomically move the staged SQLite snapshot into `nightcodeforge.db` (replacing any seeded fresh defaults cleanly).
     3. Delete stale `nightcodeforge_hangfire.db` (+ `-wal`/`-shm`) if present so Hangfire initializes cleanly against the imported tasks.
     4. Open `AppDbContext`, run `EnsureDatabaseCreatedAndWalAsync()`, apply `config/machine-bindings.json` to update every `Workspace` row's local `RepositoryPath`, `Ext4MirrorPath`, `UseWslForContainers`, and `WslDistribution`, and clear stale `ForgeTask.LastHangfireJobId` values.
     5. Enforce `Operations.IsPaused` according to the staged marker (`true` by default unless the user explicitly checked auto-resume on import) and transition local `config/handoff-state.json` ownership to `Active`.
     6. Delete `handoff-pending-apply.json` and staging leftovers, then proceed seamlessly into normal startup recovery ([`IStartupRecoveryService`](../../src/NightCodeForge.Core/Services/IStartupRecoveryService.cs)`.ReconcileWorkspacesAsync()`, [`DevQueueService`](../../src/NightCodeForge.Web/Services/DevQueueService.cs)`.ReorderInferenceQueueByPriorityAsync()`, [`TaskDiskSyncCoordinator`](../../src/NightCodeForge.Web/Services/TaskDiskSyncCoordinator.cs), GitHub recurring job sync, and [`TailscaleServeHostedService`](../../src/NightCodeForge.Web/Tailscale/TailscaleServeHostedService.cs)).
4. **Offline CLI Import Safety:**
   - When `ncf handoff import` runs while NightCodeForge is stopped (verified via [`InstanceLifecycleStateStore`](../../src/NightCodeForge.Web/Lifecycle/InstanceLifecycleStateStore.cs)), it MAY apply the staged swap directly without a Launcher restart. If a live Web instance is detected running, `ncf handoff import` MUST fail fast unless `--stage` is specified.

### 2.2 Taildrop Integration (`ITailscaleCliRunner`)
1. **Peer Discovery:** Reuse [`ITailscaleCliRunner`](../../src/NightCodeForge.Web/Tailscale/TailscaleCliRunner.cs) (`tailscale status --json`) to enumerate peers on the user's tailnet (displaying hostname, DNS name, OS, and online/offline status).
2. **Export via Taildrop:** Allow optional direct push of the generated `.ncf-handoff` bundle to a selected tailnet peer via `tailscale file cp <bundlePath> <peerTarget>:`.
3. **Import from Taildrop:** Allow scanning and receiving pending Taildrop files into a controlled staging folder via `tailscale file get <incomingStagingDir>`, filtering for `.ncf-handoff` archives and inspecting their `manifest.json` immediately.
4. **Graceful Offline / Air-Gapped Degradation:** If the Tailscale daemon is offline, unauthenticated, or Taildrop is disabled on the tailnet, surface a clear actionable error message while keeping local `.ncf-handoff` file save/upload 100% functional.

### 2.3 `ncf handoff` CLI (`NightCodeForge.Cli`)
Add a `handoff` command group to [`NightCodeForge.Cli`](../../src/NightCodeForge.Cli/Program.cs) sharing the same Core/Infrastructure services:
- `ncf handoff status`: prints current ownership state (`Active` / `Standby`), paused status, workspace binding summary, and active blockers if any.
- `ncf handoff export [--output <path>] [--send-to <tailscale-peer>] [--dirty-policy <include|skip|abort>] [--backup-only]`: enforces Effective Paused State, exports `.ncf-handoff`, optionally pushes via Taildrop, and transitions to `Standby` (unless `--backup-only`).
- `ncf handoff import [<bundlePath>] [--from-taildrop] [--auto-bind] [--default-repo-root <path>] [--force-overwrite-active] [--resume] [--stage]`: inspects manifest, classifies target DB (`NoDatabase` / `FreshEmptyDatabase` / `NonEmptyDatabase`), resolves/validates `machine-bindings.json` (with `--auto-bind` matching existing repos discovered by [`LocalRepositoryDiscoveryService`](../../src/NightCodeForge.Infrastructure/Git/LocalRepositoryDiscoveryService.cs) via `HostRootCommits` and cloning missing repos under `--default-repo-root` using the default WSL2 distro), restores workspaces, and applies or stages DB swap (`--force-overwrite-active` required only when overwriting an `Active` non-empty DB).
- `ncf handoff bindings`: displays and validates `config/machine-bindings.json` against known workspaces and local directories.
- `ncf handoff reclaim [--force]`: clears `Standby` ownership locally after explicit confirmation (warning about potential split-brain if the peer still holds changes).

### 2.4 Handoff Web UI (`NightCodeForge.Web`)
1. **Fresh-Install Entry Point (`WorkspaceEmptyStateHero.razor`):**
   - On a freshly installed instance with `0` workspaces ([`Home.razor`](../../src/NightCodeForge.Web/Components/Pages/Home.razor)), [`WorkspaceEmptyStateHero.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceEmptyStateHero.razor) MUST surface a secondary **"🧳 Import Handoff Bundle"** button linking directly to `/handoff?tab=import` alongside **"Setup New Workspace"**, so a newly installed Laptop can bootstrap directly from a Desktop handoff without creating a dummy workspace.
2. **Global Standby Banner & Operational Guardrails:**
   - When `InstanceOwnershipState == Standby`, render a prominent global banner in the application shell showing the target peer/label, handoff timestamp, and direct actions: **Import Return Bundle** (`/handoff?tab=import`) and **Reclaim Ownership Here** (opens an explicit split-brain warning confirmation modal before unlocking).
   - Disable or guard the TopNav unpause toggle while in `Standby` so users cannot accidentally resume execution without acknowledging Reclaim.
3. **Dedicated `/handoff` Page (Accessible from Settings, Empty-State Hero & TopNav/Standby Banner):**
   - **Export / Hand Off Tab:**
     - **Readiness Gate Card:** Shows real-time Effective Paused State checks (`Operations.IsPaused`, active workers, Hangfire processing inference jobs, active Ideation turns) with a 1-click **"Pause & Drain Now"** action when unpaused.
     - **Workspace Pre-Flight Table:** Lists each workspace with clean/dirty Git status, uncommitted file count, attachment count, and per-workspace `HandoffDirtyTreePolicy` selector (`Include uncommitted patch`, `Committed only`, `Abort if dirty`).
     - **Delivery Mode:** Save/download `.ncf-handoff` file locally OR send directly to an online Tailscale peer via Taildrop (`tailscale status --json` picker).
     - **Post-Export Confirmation:** Displays SHA-256 checksum, bundle size, and confirmation that the instance entered `Standby` and released `svc:ncf`.
   - **Import / Take Over Tab:**
     - **Bundle Source:** Upload/select local `.ncf-handoff` path OR scan Taildrop incoming queue.
     - **Target DB & Pre-Import Manifest Preview:** Shows source machine name, export timestamp, NCF version & schema compatibility status, workspace summary, dirty-patch indicators, and a clear Target DB classification banner:
       - *Fresh / Empty Instance — Ready for Initial Handoff* (no collision warning when `Workspaces == 0 && Tasks == 0`),
       - *Standby Return Handoff* (round-trip back to a `Standby` machine), or
       - *Active Non-Empty Instance Warning* (requires explicit confirmation checkbox showing existing workspace/task counts before overwriting).
     - **Workspace Binding Mapper & Bulk Auto-Bind:**
       - Includes a **Default Repositories Root** input and a 1-click **"Auto-Bind All"** action for unbound workspaces (matching existing local repos via `LocalRepositoryDiscoveryService` + `HostRootCommits` verification, pre-filling `<DefaultRepositoryRoot>/<SourceRepoFolderName>` with `"Create & Clone from Bundle"` for repos not yet on this machine, and pre-selecting this machine's default WSL2 distro).
       - Previously bound workspaces are pre-filled and marked **Ready** (with target dirty-tree safety indicator).
       - Any individual workspace can still be overridden manually via path picker, and if imported `AgentProfiles` contain `OllamaRoutingTarget.Local`, surface a one-time notice offering this machine's `RoutingTargetOverride` in `config/machine-bindings.json` (e.g., *"Map `Local` profiles to `Remote` on this machine"*).
     - **Import Options & Restart UX:** Default-checked **"Keep operations paused after takeover"** toggle. While the supervised Launcher restarts the Web host, display a clear reconnecting overlay/status view that automatically reloads once the Web host is back online in `Active` mode.
4. **Post-Import Readiness Checklist (While Paused After Takeover):**
   - Immediately after an import completes and the host boots into `Active` (with operations paused by default), display a dismissible readiness checklist banner/panel before the user resumes execution:
     - Workspaces bound & WSL2 `clone` mirrors verified
     - Local `LlmProvider` endpoint reachability check (Tailscale AI servers / local OllamaRouter)
     - Docker/Podman + WSL2 sandbox readiness check
     - Machine-local `Pmad.KeySharp` credentials check (warns only when imported workspaces enable GitHub integration or `config/config.json` / `WebSearchSettings` reference API keys not yet configured on this machine)
     - Tailscale `svc:ncf` advertisement status
5. **Architecture & CSS Hygiene (`AGENTS.md`):**
   - Keep all manifest parsing, Taildrop orchestration, readiness checks, and binding resolution in dedicated Web UI helper/application services (`src/NightCodeForge.Web/Services/`) rather than `.razor` `@code` blocks.
   - Follow the 3-layer CSS cascade with colocated `*.razor.css` scoped styles, zero inline `<style>` tags, zero static `style="..."` attributes, no `transform: scale(...)` animations on clickable controls, and `CssArchitectureGuardrailTests` compliance.

### 2.5 Install Wizard & Maintenance Hub Touchpoints (`NightCodeForge.Installer`)
1. **Strict Native AOT & Dependency Isolation:** [`NightCodeForge.Installer`](../../src/NightCodeForge.Installer/NightCodeForge.Installer.csproj) MUST remain a trim-clean Native AOT executable (`PublishAot=true`) with zero references to `NightCodeForge.Core`, `NightCodeForge.Infrastructure`, EF Core, SQLite, or Handoff bundle/Git-packaging logic. All handoff execution remains exclusively in `NightCodeForge.Web`, `NightCodeForge.Cli`, and `NightCodeForge.Launcher`.
2. **OOBE Wizard Step 5 Launch Shortcut ([`WizardStep5ReadyView.axaml`](../../src/NightCodeForge.Installer/Views/Wizard/WizardStep5ReadyView.axaml)):**
   - Alongside the primary "Launch NightCodeForge" button, provide a secondary **"🧳 Launch & Import Handoff Bundle"** action that starts NightCodeForge and opens `<WebUrl>/handoff?tab=import` directly in the browser, streamlining fresh-Laptop onboarding after OOBE configuration (`config/config.json`) completes.
3. **Maintenance Hub Read-Only Status & Version Parity ([`MaintenanceHubViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/MaintenanceHubViewModel.cs)):**
   - Read `config/handoff-state.json` via AOT-safe `System.Text.Json` source generation (failing open if absent or unreadable) and surface a read-only **`Standby` status badge** (displaying target peer label and timestamp when handed off) with a quick **"Open Handoff"** link (`<WebUrl>/handoff`).
   - When `NightCodeForge.Web`'s `/handoff` schema compatibility guard rejects an incoming bundle because its `LatestEfMigrationId` requires a newer NightCodeForge release, surface clear guidance directing the user to the Maintenance Hub's 1-click **"⬆️ Upgrade All Components"** action so Desktop and Laptop remain on matching versions.
4. **In-Place Upgrade Preservation Invariant ([`ReleaseManager.cs`](../../src/NightCodeForge.Installer/Core/Services/ReleaseManager.cs) & [`AllComponentUpgradeService.cs`](../../src/NightCodeForge.Installer/Core/Services/AllComponentUpgradeService.cs)):**
   - In-place upgrades, local-bundle reinstalls, and component updates MUST preserve `config/machine-bindings.json` and `config/handoff-state.json` alongside `config/config.json` and database files, never resetting machine-local bindings or ownership state.

---

## 3. Deliverables & Testing Checklist

- [ ] **Launcher & Startup Swap (`NightCodeForge.Launcher`, `NightCodeForge.Web`):**
  - [ ] Add `ExitCodeRestartRequested` to [`ExitCodeClassifier`](../../src/NightCodeForge.Launcher/ExitCodeClassifier.cs) and immediate zero-backoff restart handling + `NCF_SUPERVISED_BY_LAUNCHER` marker in [`LauncherSupervisor`](../../src/NightCodeForge.Launcher/LauncherSupervisor.cs).
  - [ ] Implement early `Program.cs` pending-handoff apply hook (`NoDatabase` / `FreshEmptyDatabase` / `NonEmptyDatabase` handling, DB backup, atomic DB swap, Hangfire DB wipe, `EnsureDatabaseCreatedAndWalAsync`, binding application, `LastHangfireJobId` cleanup, ownership transition to `Active`).
- [ ] **Taildrop & CLI (`NightCodeForge.Web`, `NightCodeForge.Cli`):**
  - [ ] Extend Tailscale integration via `ITailscaleCliRunner` for peer enumeration and `tailscale file cp` / `tailscale file get` Taildrop transfers with clear offline error handling.
  - [ ] Implement `ncf handoff` subcommands (`status`, `export`, `import` with `--auto-bind` / `--default-repo-root` / `--force-overwrite-active`, `bindings`, `reclaim`) with live-instance liveness guard via `InstanceLifecycleStateStore`.
- [ ] **Web UI & Services (`NightCodeForge.Web`):**
  - [ ] Add **"Import Handoff Bundle"** entry CTA to `WorkspaceEmptyStateHero.razor`.
  - [ ] Implement Handoff Web UI services, global Standby banner + Reclaim confirmation modal, Post-Import Readiness Checklist, and `/handoff` Export & Import tabs with Target DB classification banner, Bulk Auto-Bind Workspace Binding Mapper, schema-mismatch Maintenance Hub upgrade guidance, and Launcher restart reconnect feedback.
  - [ ] Satisfy `AGENTS.md` presentation separation and `CssArchitectureGuardrailTests` rules.
- [ ] **Install Wizard & Maintenance Hub (`NightCodeForge.Installer`):**
  - [ ] Add **"🧳 Launch & Import Handoff Bundle"** (`<WebUrl>/handoff?tab=import`) action to `WizardStep5ReadyView`.
  - [ ] Add AOT-safe read-only `config/handoff-state.json` reader + `Standby` badge and **"Open Handoff"** link in `MaintenanceHubViewModel` / `MaintenanceHubView`.
  - [ ] Verify in-place upgrade/reinstall preservation of `config/machine-bindings.json` and `config/handoff-state.json` without introducing any Core/EF/SQLite dependencies into `NightCodeForge.Installer`.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for `ExitCodeClassifier` and `LauncherSupervisor` verifying immediate restart on `ExitCodeRestartRequested` without crash-loop throttling.
  - [ ] Unit tests for mocked `ITailscaleCliRunner` Taildrop push/pull flows and error paths, plus `ncf handoff` CLI command tests (including fresh-machine `--default-repo-root` bootstrap).
  - [ ] Unit tests in `NightCodeForge.Installer.Tests` for AOT-safe `config/handoff-state.json` parsing (`Active` / `Standby` / absent / corrupt fail-open), Step 5 `/handoff?tab=import` launch target, and upgrade preservation of `config/machine-bindings.json` and `config/handoff-state.json`.
  - [ ] Integration tests for `Program.cs` / startup swap applier verifying `NoDatabase` & `FreshEmptyDatabase` bootstrap, pre-handoff `.bak` creation, Hangfire DB reset, binding remapping, and `Standby` $\rightarrow$ `Active` transition.
  - [ ] bUnit tests for `WorkspaceEmptyStateHero` handoff CTA, Standby banner, Reclaim modal, Post-Import Readiness Checklist, `/handoff` Export readiness gate, and `/handoff` Import Target DB banner + Bulk Auto-Bind mapper.
  - [ ] Run fast tests during development (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) and the full test suite (including E2E acceptance test covering fresh-instance initial import as well as Desktop export $\rightarrow$ Standby $\rightarrow$ Import $\rightarrow$ reverse handoff) on completion per [AGENTS.md](../../AGENTS.md).
