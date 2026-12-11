# 🚀 Step 11.81: Installer OOBE Readiness, WSL `systemd`/Docker Group & Launcher Fast-Fail

> **Bug Fix & OOBE Reliability Step (Installer Launch Readiness, Fresh WSL2 Provisioning & Startup Fast-Fail)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `H1`, `H2`, `H3`  
> *Target Release:* `v0.1.0` (OOBE Readiness)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Installer`](../../src/NightCodeForge.Installer), [`src/NightCodeForge.Launcher`](../../src/NightCodeForge.Launcher), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`install.ps1`](../../install.ps1), [`tests/NightCodeForge.Installer.Tests`](../../tests/NightCodeForge.Installer.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Brand-new Windows users running the Native AOT OOBE Wizard or `install.ps1` hit three high-friction launch and provisioning failures:
1. **`H1` — Browser Cold-Start Race (`ERR_CONNECTION_REFUSED`):** Clicking **"Launch NightCodeForge Web"** in Step 5 spawns `ncf-web.exe` detached and opens `http://localhost:5270` immediately before Kestrel finishes SQLite/Hangfire/Git startup (2–5s), landing on `ERR_CONNECTION_REFUSED`.
2. **`H2` — Fresh WSL2 Ubuntu (`--no-launch`) Leaves `systemd` Inactive & No User in `docker` Group:** `EnvironmentProvisioner` provisions WSL with `--no-launch` as `root` before any `UID >= 1000` user exists (so `usermod -aG docker "$u"` adds nobody), writes `systemd=true` to `/etc/wsl.conf` without running `wsl --terminate <distro>` (leaving `systemd` inactive), and masks daemon errors with `service docker start || true`. (`install.ps1` likewise omits `wsl --terminate` and uses `|| true`.)
3. **`H3` — Missing Git for Windows Crash & 20s+ Launcher Crash Loop:** Step 2 probes `HostGitInstalled` on Windows but never provisions Git for Windows. On launch, `ValidateGitVersionAsync()` (or a port `5270` conflict) throws an unhandled exception, causing `LauncherSupervisor` to crash-loop 5 times with 5s backoff (~20–25s+ delay) instead of failing fast with an actionable diagnostic.

---

## 2. Required Behaviors & Constraints

### 2.1 Poll Kestrel Readiness Before Opening Browser in OOBE Step 5 (`H1`)
- **Affected Files:** [`HostAppControlService.cs`](../../src/NightCodeForge.Installer/Core/Services/HostAppControlService.cs), [`WizardStep5ReadyViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep5ReadyViewModel.cs), [`MaintenanceHubViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/MaintenanceHubViewModel.cs), [`InstallerServiceContainer.cs`](../../src/NightCodeForge.Installer/InstallerServiceContainer.cs)
- **Requirements:**
  1. After `StartWebServerAsync` spawns `bin/ncf-web.exe` (Launcher, or `NightCodeForge.Web.exe` fallback), poll the configured local URL (`GetConfiguredWebUrl`) health endpoint (`{baseUrl}/api/handoff/health`, verifying NightCodeForge's health payload rather than bare `/` so an unrelated process on port `5270` cannot cause a false positive) using per-request short timeouts and a bounded overall timeout (e.g., 30s) while displaying a `"Starting NightCodeForge Web..."` progress state in Step 5 (and keep `MaintenanceHubViewModel.StartServerAsync` consistent).
  2. Open the browser only once `/api/handoff/health` confirms readiness; detect early child exit via `IsWebServerRunning()` (after a brief grace period) or timeout cleanly by surfacing an actionable error message in the Wizard rather than opening a broken tab. Keep `HostAppControlService` constructor parameters free of optional parameters per `AGENTS.md`.

### 2.2 Activate `systemd` & Configure Non-Root `docker` Group Membership on Fresh WSL2 (`H2`)
- **Affected Files:** [`EnvironmentProvisioner.cs`](../../src/NightCodeForge.Installer/Core/Services/EnvironmentProvisioner.cs), [`install.ps1`](../../install.ps1)
- **Requirements:**
  1. Whenever `/etc/wsl.conf` is created or updated with `systemd=true` (both in `EnvironmentProvisioner.ProvisionWindowsAsync`—strictly scoped to `isWsl == true` so native Linux provisioning is unaffected—and in `install.ps1`), terminate the target distribution from the **Windows host side** (`wsl.exe --terminate <distro>`, because in-WSL scripts cannot terminate themselves) and re-enter it so `systemd` and Docker actually start. Also ensure `install.ps1` replaces an existing `systemd=false` setting rather than only checking `grep -q "systemd=true"`.
  2. Verify Docker daemon availability explicitly after restart (polling `docker info` / `systemctl is-active docker` over a bounded window to accommodate async cold `systemd` boot, with clear failure reporting) instead of masking errors with `service docker start || true`.
  3. Handle both fresh Ubuntu 22.04 (`--no-launch`, zero `UID >= 1000` users) and Ubuntu 24.04 (`ubuntu` UID 1000 present, but `/etc/wsl.conf` lacking `[user]\ndefault=<user>`): if no user with `1000 <= UID < 60000` exists, create a deterministic default non-root user (such as sanitized Windows username or `ncf`) with `/bin/bash` and `sudo` membership; write `[user]\ndefault=<username>` into `/etc/wsl.conf` whenever unset; add that user to the `docker` group; and run `wsl --terminate <distro>` before verifying `docker` as the default non-root user.

### 2.3 Provision Git for Windows & Fail Fast on Fatal Startup/Port Errors (`H3`)
- **Affected Files:** [`EnvironmentProvisioner.cs`](../../src/NightCodeForge.Installer/Core/Services/EnvironmentProvisioner.cs), [`WizardStep2ProvisioningViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep2ProvisioningViewModel.cs), [`InstallerConstants.cs`](../../src/NightCodeForge.Installer/Core/Constants/InstallerConstants.cs), [`GitWorkspaceManager.cs`](../../src/NightCodeForge.Infrastructure/Git/GitWorkspaceManager.cs), [`Program.cs`](../../src/NightCodeForge.Web/Program.cs), [`HostLifecycleMonitor.cs`](../../src/NightCodeForge.Web/Lifecycle/HostLifecycleMonitor.cs), [`LauncherSupervisor.cs`](../../src/NightCodeForge.Launcher/LauncherSupervisor.cs), [`ExitCodeClassifier.cs`](../../src/NightCodeForge.Launcher/ExitCodeClassifier.cs)
- **Requirements:**
  1. On Windows, include Git for Windows (`HostGitInstalled`) in Step 2 prerequisite gating (`AreSelectedPrerequisitesSatisfied`, `PopulatePlannedSteps`) and provisioning (`ProvisionWindowsAsync`), installing via `winget` (`WingetGitPackageId = "Git.Git"` constant in `InstallerConstants`, or surfacing a clear manual install URL when `winget` is unavailable), refreshing process `PATH`, and probing standard install paths (`%ProgramFiles%\Git\cmd\git.exe`) so post-provisioning validation sees Git in-process. Clarify/wire `ProvisioningOptions` gating consistently.
  2. In `GitWorkspaceManager.ValidateGitVersionAsync` and `Program.cs`, throw a dedicated domain exception (e.g., `GitPrerequisiteException`, or isolate `try/catch` narrowly around `ValidateGitVersionAsync` so unrelated `InvalidOperationException`s are never misclassified), unwrap `IOException` / `InnerException` / `AggregateException` chains from Kestrel startup to catch `AddressInUseException` / `SocketError.AddressAlreadyInUse` (port `5270` conflict), log a clear actionable diagnostic, record `exitCode: 2` on `HostLifecycleMonitor.RecordFatalStartupOrHostException`, and terminate with `ExitCodeConfigurationError = 2` (mirrored in `NightCodeForge.Core` with parity to `ExitCodeRestartRequested = 75`).
  3. Update `ExitCodeClassifier` and `LauncherSupervisor` so non-recoverable configuration/startup exit codes (`ExitCodeConfigurationError = 2`) stop supervision immediately without entering the 5-attempt, 20s+ rapid-crash retry loop.

---

## 3. Non-Goals / Out of Scope

- Propagating `workspace.WslDistribution` across Git/Sandbox services (covered in [Step 11.79](STEP_11_79_WSL_DISTRO_PROPAGATION_GIT_AND_DOTNET_PATH.md)).
- Cloud-aware `install.ps1` `-SkipOllamaCheck` adjustments (covered in [Step 11.86](STEP_11_86_CLOUD_AWARE_DOCTOR_UPGRADE_AND_AIRGAP_ENFORCEMENT.md)).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Installer.Tests`, `NightCodeForge.Web.Tests`):**
   - `H1`: Verify `HostAppControlService` / `WizardStep5ReadyViewModel` polls `/api/handoff/health` before launching the browser, and reports an error on timeout or early child exit (`!IsWebServerRunning()`) without opening a dead browser tab.
   - `H2`: Verify `EnvironmentProvisioner` issues `wsl --terminate <distro>` from the Windows host side when writing `systemd=true` (leaving native Linux untouched), creates/configures a default `[user]\ndefault=<user>` in the `docker` group even when zero `UID >= 1000` users exist or `/etc/wsl.conf` lacks `[user]`, and surfaces Docker startup failures instead of masking with `|| true`.
   - `H3`: Verify `WizardStep2ProvisioningViewModel` checks `HostGitInstalled` on Windows, `Program.cs` returns `ExitCodeConfigurationError` (`2`) (recording `exitCode: 2`) on missing Git or wrapped `AddressInUseException` without catching unrelated `InvalidOperationException`s, and `LauncherSupervisor` exits immediately without retrying on exit code `2`.
2. **Regression Gate:** Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
