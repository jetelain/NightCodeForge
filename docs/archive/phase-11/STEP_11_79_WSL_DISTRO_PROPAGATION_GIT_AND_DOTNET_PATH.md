# 🐧 Step 11.79: WSL2 Distro Propagation, Git Ownership & `.NET` Path Resolution

> **Bug Fix & Execution Environment Step (Windows WSL2 Distro Alignment, Git `safe.directory` & `~/.dotnet` Tooling)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `C6`, `H5`, `M8`, `M9`  
> *Target Release:* `v0.1.0` (Must Fix)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Installer`](../../src/NightCodeForge.Installer), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Installer.Tests`](../../tests/NightCodeForge.Installer.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

On mainstream Windows (`WSL2`) machines—especially those with Docker Desktop installed, multiple WSL distros, non-English Windows locales, or user-local `~/.dotnet` installations—toolchain discovery, Git mirroring, and sandboxed builds break due to distro mismatches and non-login shell assumptions:
1. **`C6` — WSL Distro Mismatch & Missing `safe.directory`:** The Installer provisions `Ubuntu` (or `--wsl-distro`) with `.NET 10 SDK`, `git`, `ripgrep`, and Docker without persisting the chosen distro to `config/config.json` or updating the default distro. Meanwhile, `WslMetadataService` can return `docker-desktop` or localized header text (e.g., `"NOM"` on French Windows), runs `wsl.exe bash -c "echo $USER"` without `-d <distro>`, and `GitMirrorSyncService` / `GitCliRunner` ignore `workspace.WslDistribution` and omit `-c safe.directory=*` when cloning `/mnt/c/...`. Because `ncf-agent-base:v6` relies on bind-mounting the Linux `.NET 10 SDK` from WSL2, any distro mismatch triggers `bash: dotnet: command not found`.
2. **`H5` — `~/.dotnet` Failures & `WslDirect` Companion Gap:** `CompanionToolInstaller`, `DevSkimSastRunner`, and `DiffGuardCliRunner` run non-login `wsl.exe dotnet ...` / `bash -c` without `$HOME/.dotnet` or `DOTNET_ROOT` (missing `dotnet-install.sh` installs or falling back to Windows `dotnet.exe`), and `ExecutionEnvironmentProvider` skips `ICompanionToolInstaller` entirely for `WslDirect`.
3. **`M8` — `WslDirect` Non-Login Shell & Unsafe Double-Quoting:** `WslExecutionEnvironment` uses non-login `bash -c` and interpolates `workingDirectory` inside double quotes (`"..."`), breaking on paths containing `$`, `` ` ``, or `"` and missing `~/.dotnet` / `nvm`.
4. **`M9` — `~/.dotnet` Omitted in `RestrictedReadOnly` Containers:** `ContainerMountAndDriftBuilder` skips user `~/.dotnet` mounts, `PATH`, and `DOTNET_ROOT` when `IsRestrictedReadOnly == true`, breaking `dotnet` and `csnav` in Ideation and Stage 0 Triage.

---

## 2. Required Behaviors & Constraints

### 2.1 Persist & Propagate WSL Distribution and Git `safe.directory` (`C6`)
- **Affected Files:** [`ServiceCollectionExtensions.cs`](../../src/NightCodeForge.Infrastructure/ServiceCollectionExtensions.cs), [`InstallerUserConfigWriter.cs`](../../src/NightCodeForge.Installer/Core/Services/InstallerUserConfigWriter.cs), [`WizardStep3SoftwareViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep3SoftwareViewModel.cs), [`ReleaseManager.cs`](../../src/NightCodeForge.Installer/Core/Services/ReleaseManager.cs), [`AllComponentUpgradeService.cs`](../../src/NightCodeForge.Installer/Core/Services/AllComponentUpgradeService.cs), [`EnvironmentProvisioner.cs`](../../src/NightCodeForge.Installer/Core/Services/EnvironmentProvisioner.cs), [`IWslMetadataService.cs`](../../src/NightCodeForge.Core/Interfaces/IWslMetadataService.cs), [`WslMetadataService.cs`](../../src/NightCodeForge.Infrastructure/Execution/WslMetadataService.cs), [`ShowcaseWslMetadataService.cs`](../../src/NightCodeForge.Infrastructure/Showcase/ShowcaseWslMetadataService.cs), [`IGitCliRunner.cs`](../../src/NightCodeForge.Core/Interfaces/IGitCliRunner.cs), [`IGitMirrorSyncService.cs`](../../src/NightCodeForge.Core/Interfaces/IGitMirrorSyncService.cs), [`GitMirrorSyncService.cs`](../../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs), [`GitCliRunner.cs`](../../src/NightCodeForge.Infrastructure/Git/GitCliRunner.cs), [`GitWorkspaceManager.cs`](../../src/NightCodeForge.Infrastructure/Git/GitWorkspaceManager.cs), [`GitSyncService.cs`](../../src/NightCodeForge.Web/Services/GitSyncService.cs), [`WorkspacePathResolver.cs`](../../src/NightCodeForge.Infrastructure/Execution/WorkspacePathResolver.cs), [`ContainerEnvironmentFactory.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs), [`ExecutionEnvironmentProvider.cs`](../../src/NightCodeForge.Infrastructure/Execution/ExecutionEnvironmentProvider.cs)
- **Requirements:**
  1. **Bind & Persist Chosen Distro:**
     - Bind `ExecutionEnvironmentProviderOptions` (`SectionName = "ExecutionEnvironment"`, property `DefaultWslDistribution`) to `IConfiguration` in `AddNightCodeForgeExecutionInfrastructure` (`ServiceCollectionExtensions.cs`), rather than registering bare `AddOptions`.
     - Persist `ExecutionEnvironment:DefaultWslDistribution` via `InstallerUserConfigWriter` during OOBE deployment configuration (`WizardStep3SoftwareViewModel` / `ReleaseManager`) and headless upgrade (`AllComponentUpgradeService`)—not solely in `EnvironmentProvisioner`, because Step 2 skips `EnvironmentProvisioner` when prerequisites (such as Docker Desktop + existing Ubuntu) are already satisfied and `ProvisioningOptions` lacks `InstallDirectory`.
     - Enforce strict distribution resolution precedence in `WslMetadataService.GetDefaultDistributionName()`: `NCF_WSL_DISTRIBUTION` > configured `ExecutionEnvironment:DefaultWslDistribution` > `wsl.exe` discovery > `"Ubuntu"` fallback.
  2. **Fix `WslMetadataService` Discovery & Per-Distro User Lookup:**
     - Exclude Docker Desktop internal helper distributions (`docker-desktop`, `docker-desktop-data`) when resolving the default/first available Linux distribution.
     - Parse `wsl.exe` distribution output locale-independently (setting `WSL_UTF8=1` and using `wsl.exe -l -q` or skipping the header row positionally rather than matching English `"NAME"` / `"STATE"` strings) so non-English Windows locales never return `"NOM"` or header labels.
     - Extend `IWslMetadataService.GetDefaultUserName` to accept an optional/target distribution (with per-distro caching rather than a single `_cachedUserName`, updating `ShowcaseWslMetadataService` accordingly), and always pass `-d <distro>` when resolving the Linux username.
  3. **Respect `workspace.WslDistribution` Across Git & Execution Services:** Thread `workspace.WslDistribution` (falling back to `IWslMetadataService.GetDefaultDistributionName()`, never leaving `-d` unset) through `IGitCliRunner`, `IGitMirrorSyncService` (including `PullFromHostAsync`, `PushToHostAsync`, `PushBaseBranchToHostAsync`), `GitWorkspaceManager`, `GitSyncService`, `WorkspacePathResolver`, `ContainerEnvironmentFactory`, and `ExecutionEnvironmentProvider` so `git clone`, mirror sync, and sandbox operations execute inside the exact distro where the workspace's container/SDK lives.
  4. **Configure `safe.directory` on WSL Git Invocations:** Pass `-c safe.directory=*` (or equivalent explicit safe-directory config) on WSL `git` commands operating on `/mnt/...` host mounts so NTFS ownership mismatches never abort `git clone` or sync.

### 2.2 Login-Profile / `~/.dotnet` Bootstrap & `WslDirect` Companion Auto-Install (`H5`)
- **Affected Files:** [`CompanionToolInstaller.cs`](../../src/NightCodeForge.Infrastructure/Execution/CompanionToolInstaller.cs), [`DevSkimSastRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DevSkimSastRunner.cs), [`DiffGuardCliRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DiffGuardCliRunner.cs), [`ExecutionEnvironmentProvider.cs`](../../src/NightCodeForge.Infrastructure/Execution/ExecutionEnvironmentProvider.cs)
- **Requirements:**
  1. Replace direct `wsl.exe dotnet ...` and bare `$HOME/.dotnet/tools` `PATH` prepends in `CompanionToolInstaller`, `DevSkimSastRunner`, and `DiffGuardCliRunner` with a consistent shell environment bootstrap that:
     - Targets the workspace/configured WSL distro (`-d <distro>`).
     - Detects `$HOME/.dotnet` (if present), sets `DOTNET_ROOT="$HOME/.dotnet"`, and prepends `"$HOME/.dotnet:$HOME/.dotnet/tools"` before existing `PATH` entries (preventing WSL interop from resolving Windows `dotnet.exe`).
  2. Invoke `ICompanionToolInstaller.EnsureToolsInstalledAsync` for `ExecutionMode.WslDirect` workspaces (respecting `scope.MountHostDotnetTools` such as `SystemNightwatch`, resolving `targetDistro` via `IWslMetadataService`, and relying on `CompanionToolInstaller`'s built-in `AirGappedMode` enforcement without adding optional constructor parameters) so `csnav`, `mdfetch`, and `codecondenser` are installed consistently with `ContainerSandbox`.

### 2.3 Safe `WslDirect` Quoting & Login-Shell Environment (`M8`)
- **Affected Files:** [`WslExecutionEnvironment.cs`](../../src/NightCodeForge.Infrastructure/Execution/WslExecutionEnvironment.cs)
- **Requirements:**
  1. Apply consistent POSIX single-quote escaping (`'...'` with internal `'` escaped as `'\''`) for `workingDirectory` and home fallback paths on **both** the Windows WSL branch and the non-Windows Unix branch.
  2. Execute commands inside a login/initialized shell environment (e.g., `bash -lc` or sourcing `/etc/profile`, `~/.profile`, and `~/.dotnet` paths cleanly) so `.NET`, global tools, and `nvm`/language toolchains resolve reliably in `WslDirect`.

### 2.4 Mount User `~/.dotnet` Read-Only in `RestrictedReadOnly` Containers (`M9`)
- **Affected Files:** [`ContainerMountAndDriftBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs), [`PersistentContainerShellSession.cs`](../../src/NightCodeForge.Infrastructure/Execution/PersistentContainerShellSession.cs)
- **Requirements:**
  1. When `IsRestrictedReadOnly == true` (Ideation Chat and Stage 0 Triage) and the host `.NET` SDK resides under a user home directory (`IsNonRootUserDotnetRoot`, i.e., `~/.dotnet`), bind-mount that SDK directory **read-only (`:ro`)** (updating all `!options.IsRestrictedReadOnly` SDK mount, `PATH`, `DOTNET_ROOT`, and drift-check guards).
  2. *Writable `$HOME` Preservation Constraint:* In `RestrictedReadOnly` mode, `/tmp` is mounted `:ro` while `/ncf-home` is a writable `tmpfs`, and `PersistentContainerShellSession` currently checks `[ ! -w /ncf-home/.dotnet ]` and falls back to `HOME=/tmp/ncf-home-$(id -u)`. Therefore, either mount user `~/.dotnet:ro` at a dedicated read-only root outside `/ncf-home` (such as `/opt/ncf-dotnet:ro`, alongside `/opt/ncf-tools`, with `DOTNET_ROOT=/opt/ncf-dotnet` and `PATH` updated) **or** update `PersistentContainerShellSession` so a read-only `/ncf-home/.dotnet` does not redirect `HOME` into read-only `/tmp`—ensuring `dotnet` and `csnav` sockets/writes succeed during Ideation and Triage.

---

## 3. Non-Goals / Out of Scope

- Bundling the entire `.NET 10` SDK inside `ncf-agent-base:v6` (tracked separately under `12.45A/B` layered containers).
- Fixing `systemd=true` activation and `docker` group membership during fresh `--no-launch` Ubuntu installs (covered in [Step 11.81](STEP_11_81_INSTALLER_OOBE_READINESS_WSL_SYSTEMD_AND_LAUNCHER.md)).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Installer.Tests`):**
   - [x] `C6`: Verify `ExecutionEnvironmentProviderOptions` binds from `config/config.json`, Installer Step 3 / upgrade persists `ExecutionEnvironment:DefaultWslDistribution`, `WslMetadataService` respects `NCF_WSL_DISTRIBUTION > DefaultWslDistribution > wsl.exe > Ubuntu` with localized headers (`NOM / ÉTAT / VERSION`) and `* docker-desktop` filtering, `GetDefaultUserName(distro)` passes `-d <distro>` with per-distro caching, and `GitCliRunner`/`GitMirrorSyncService`/`GitWorkspaceManager`/`ContainerEnvironmentFactory` propagate `workspace.WslDistribution` and `-c safe.directory=*`.
   - [x] `H5`: Verify `CompanionToolInstaller`, `DevSkimSastRunner`, and `DiffGuardCliRunner` include `$HOME/.dotnet`, `$HOME/.dotnet/tools`, and `DOTNET_ROOT` on WSL invocations, and that `ExecutionEnvironmentProvider` invokes companion tool installation for `WslDirect` (respecting `MountHostDotnetTools`).
   - [x] `M8`: Verify `WslExecutionEnvironment` safely quotes paths containing `$VAR`, backticks, spaces, and `"` on both Windows and Linux paths.
   - [x] `M9`: Verify `ContainerMountAndDriftBuilder` generates a `:ro` user `.dotnet` mount, `PATH`, `DOTNET_ROOT`, and drift detection when `IsRestrictedReadOnly == true`, and `PersistentContainerShellSession` keeps `HOME` writable (never redirecting into read-only `/tmp`).
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
   - [x] Run full suite (including Acceptance/E2E) and confirm all tests pass.
