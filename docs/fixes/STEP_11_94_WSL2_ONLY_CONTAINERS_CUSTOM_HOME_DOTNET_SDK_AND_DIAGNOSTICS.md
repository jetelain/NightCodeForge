# 🐳 Step 11.94: WSL2-Only Windows Containers, Custom Image Writable $HOME, .NET SDK Alignment & Docker Diagnostics

> **Bug Fix & Execution Hardening Step (WSL2-Only Windows Containers, Custom Image Home Permissions, Container .NET SDK Alignment & Docker Diagnostics)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.1.0` (Priority 1 — Critical)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`src/NightCodeForge.Benchmark.Cli`](../../src/NightCodeForge.Benchmark.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

End-to-end review of Windows 11 (`WSL2`) containerized `.NET` execution reveals four critical/high-impact container and environment failures:
1. **Broken & Unwanted Non-WSL Windows Docker Desktop Mode:** NightCodeForge requires WSL2 + Docker inside WSL2 on Windows (`ContainerSandbox` backed by an Ext4 mirror), yet Workspace Wizard Step 3, Workspace Settings, Handoff bindings/UI, `ExecutionEnvironmentProviderOptions`, `Workspace`, CLI/Benchmark tooling, and `ContainerEnvironmentFactory` still expose a non-WSL Windows Docker Desktop toggle (`UseWslForContainers = false`) and `AutoDetectWsl`. Choosing that path skips Ext4 mirror creation and causes `ContainerEnvironmentFactory` / `ContainerMountAndDriftBuilder` to create `tmp/`, `memory/`, `attachments/`, `skills/`, and untracked `clone/` + `clone/.git/` directories directly inside the user's live host Git repository—even though `TaskWorkspacePreparer`, `DevSkimSastRunner`, and `DiffGuardCliRunner` already enforce WSL2 unconditionally on Windows for non-`BareHost` (`ContainerSandbox`) workspaces. Meanwhile, `EnvironmentDiagnosticShellService.BuildNightwatchScope` defaults `useWsl` to `false` on Windows when `ExecutionEnvironment:UseWslForContainers` is unset, mounting the empty Windows `%USERPROFILE%\.nightcodeforge\wks` folder instead of the WSL2 workspace root.
2. **Unwritable `$HOME` in Custom Container Images:** For non-managed images (anything other than `ncf-agent-base*` / `nightcodeforge-agent*`), container `HOME` is set to `/tmp/ncf-home-<uid>` and `NuGet.Config` is bind-mounted at `/tmp/ncf-home-<uid>/.nuget/NuGet/NuGet.Config:ro`. In `Standard` mode, Docker daemon (running as `root`) creates `/tmp/ncf-home-<uid>` and `.nuget/NuGet` as `root:root` (`0755`) inside `<hostWorkspacePath>/tmp`, causing `$HOME` writes (`mkdir -p "$HOME/.dotnet"`, VSTest artifacts, `git config --global safe.directory`) under `--user 1000:1000` to fail with `Permission denied`. In `RestrictedReadOnly` mode, `ContainerEnvironmentFactory` bind-mounts `<hostWorkspacePath>/tmp` to `/tmp:ro` (suppressing the writable `--tmpfs /tmp` and preventing nested tmpfs creation in `runc`), leaving `$HOME` completely read-only.
3. **Container `.NET` SDK Split-Brain (`PATH` vs. `DOTNET_ROOT`) & `/root/.dotnet`:** When a WSL2 distro has both a user-local SDK in `~/.dotnet` (e.g., .NET 10/11 via `dotnet-install.sh`) and a system package in `/usr/share/dotnet` or `/usr/lib/dotnet` (e.g., .NET 8 via `apt`), `ComputePathEnvironmentVariable` preserves discovery order (placing `/ncf-home/.dotnet` first on `PATH`), whereas `ResolveDotnetRootPath` hardcodes `/usr/lib/dotnet` and `/usr/share/dotnet` ahead of `~/.dotnet`. Additionally, `HostSdkDiscoveryService.ProbeScript` omits `$HOME/.dotnet` from `PATH`, `IsNonRootUserDotnetRoot` ignores `/root/.dotnet` when the WSL default user is `root`, and `DetectContainerDriftCoreAsync` only validates `DOTNET_ROOT` drift in `RestrictedReadOnly` mode rather than `Standard`-mode managed containers.
4. **Missing Docker Diagnosis (`ExitCode = -1`), Base Image ID Drift & Persistent Shell Leakage:** `SystemProcessRunner.Run`/`RunAsync` catches `Win32Exception` / `FileNotFoundException` and returns `ExitCode = -1`, making downstream `Win32Exception` catch blocks unreachable while `TryDiagnoseDockerAvailabilityFailure` fails to classify `ExitCode = -1` launch errors (including localized non-English Windows errors) as `DockerUnavailableException`. Furthermore, `DetectContainerDriftCoreAsync` compares only the image tag string (`{{.Config.Image}}`) instead of also checking the resolved image ID (`{{.Image}}`), so rebuilding an expired `ncf-agent-base:v6` never recreates running containers; and `PersistentContainerShellSession` leaks per-command environment variables across commands while appending duplicate `safe.directory = *` lines on every command.

---

## 2. Required Behaviors & Constraints

### 2.1 Enforce WSL2 + Docker in WSL2 on Windows (Remove Non-WSL Windows Docker Desktop Mode)
- **Affected Files:**
  [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs),
  [`WizardStep3Environment.razor`](../../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep3Environment.razor),
  [`WorkspaceSettingsTab.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceSettingsTab.razor),
  [`WorkspaceSettingsTab.razor.css`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceSettingsTab.razor.css),
  [`WorkspaceCreationModel.cs`](../../src/NightCodeForge.Web/Models/WorkspaceCreationModel.cs),
  [`Workspace.cs`](../../src/NightCodeForge.Core/Domain/Workspace.cs),
  [`MachineBindingsModels.cs`](../../src/NightCodeForge.Core/Handoff/MachineBindingsModels.cs),
  [`HandoffManifest.cs`](../../src/NightCodeForge.Core/Handoff/HandoffManifest.cs),
  [`SandboxMountTable.cs`](../../src/NightCodeForge.Core/Interfaces/SandboxMountTable.cs),
  [`AppDbContext.cs`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs),
  [`ExecutionEnvironmentProvider.cs`](../../src/NightCodeForge.Infrastructure/Execution/ExecutionEnvironmentProvider.cs),
  [`ContainerEnvironmentFactory.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs),
  [`ContainerMountAndDriftBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs),
  [`TaskWorkspacePreparer.cs`](../../src/NightCodeForge.Core/Workflow/TaskWorkspacePreparer.cs),
  [`EnvironmentDiagnosticShellService.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDiagnosticShellService.cs),
  [`EnvironmentDoctorProbe.cs`](../../src/NightCodeForge.Agents/Diagnostics/EnvironmentDoctorProbe.cs),
  [`AcpProcessLauncher.cs`](../../src/NightCodeForge.Agents/Acp/AcpProcessLauncher.cs),
  [`DevSkimSastRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DevSkimSastRunner.cs),
  [`DiffGuardCliRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DiffGuardCliRunner.cs),
  [`HandoffImportTab.razor`](../../src/NightCodeForge.Web/Components/Handoff/HandoffImportTab.razor),
  [`HandoffImportTab.razor.css`](../../src/NightCodeForge.Web/Components/Handoff/HandoffImportTab.razor.css),
  [`HandoffReadinessChecklistService.cs`](../../src/NightCodeForge.Web/Services/HandoffReadinessChecklistService.cs),
  [`HandoffWebModels.cs`](../../src/NightCodeForge.Web/Services/HandoffWebModels.cs),
  [`HandoffWebService.cs`](../../src/NightCodeForge.Web/Services/HandoffWebService.cs),
  [`HandoffBindingResolver.cs`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffBindingResolver.cs),
  [`HandoffBundleEngine.cs`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffBundleEngine.cs),
  [`HandoffDatabaseApplier.cs`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffDatabaseApplier.cs),
  [`HandoffGitWorkspaceEngine.cs`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffGitWorkspaceEngine.cs),
  [`MachineBindingSyncingWorkspaceRepository.cs`](../../src/NightCodeForge.Infrastructure/Handoff/MachineBindingSyncingWorkspaceRepository.cs),
  [`HandoffCommand.cs`](../../src/NightCodeForge.Cli/Commands/HandoffCommand.cs),
  [`BenchmarkCustomImageBuilder.cs`](../../src/NightCodeForge.Benchmark.Cli/Verification/BenchmarkCustomImageBuilder.cs)
- **Requirements:**
  1. **Mandatory WSL2 Containers on Windows (Clean Break Removal of `UseWslForContainers` & `AutoDetectWsl`):** Per the `AGENTS.md` Clean Break Policy, remove `UseWslForContainers` (including an EF Core migration dropping the column on `Workspace`) and obsolete `AutoDetectWsl` across domain models, options, UI components, Handoff models/engines, diagnostics, ACP launcher, CLI, and benchmark image builders. On Windows hosts, `ExecutionMode.ContainerSandbox` MUST always require WSL2, execute Docker inside WSL2, and use an Ext4 mirror; on Linux/macOS hosts, `ContainerSandbox` never uses WSL.
  2. **Clean UI, CSS & Security Parity:** Remove the `"Skipping Ext4 mirror (Windows Docker Desktop mode)..."` branch in `WorkspaceProvisioningService`, remove Windows Docker Desktop toggles and fallback branches from `WizardStep3Environment.razor`, `WorkspaceSettingsTab.razor`, and `HandoffImportTab.razor`, and clean up the resulting dead scoped CSS rules (`.wsl-toggle-check` in `HandoffImportTab.razor.css` and `.ws-wsl-tile*` in `WorkspaceSettingsTab.razor.css`) per `AGENTS.md` CSS hygiene rules. Preserve and verify the existing unconditional WSL2 enforcement for Windows non-`BareHost` (`ContainerSandbox`) workspaces in `TaskWorkspacePreparer`, `DevSkimSastRunner`, and `DiffGuardCliRunner`.
  3. **Handoff `BareHost` Preservation:** Record `ExecutionMode` on `HandoffWorkspaceManifest` so Handoff binding, import UI, readiness checklist, database applier, and Git workspace restoration distinguish Windows `BareHost` workspaces (which do not require WSL2) from Windows `ContainerSandbox` / `WslDirect` workspaces (which unconditionally require WSL2) without relying on a `UseWslForContainers` toggle.
  4. **Nightwatch Diagnostic Scope WSL2 Resolution:** Update `EnvironmentDiagnosticShellService.BuildNightwatchScope` so strictly on **Windows** hosts it automatically uses WSL2 (`useWsl = true`, preserving `useWsl = false` on Linux/macOS), resolving the configured `DefaultWslDistribution` and passing it into `IWorkspacePathResolver.ToHostPath(...)` when resolving the WSL `wks` root path rather than defaulting to `%USERPROFILE%\.nightcodeforge\wks`.
  5. **Defensive Guard Against Live Repo `clone/` Fabrication:** Harden `ContainerMountAndDriftBuilder.TryResolveInWorkspaceCloneSubPath` so when `CanonicalClonePath` is `null` or whitespace, it returns `false` rather than fabricating `<HostWorkspacePath>/clone` inside the workspace root.
  6. **Retain Helper Distro Filtering & Update Docker Guidance:** Keep `docker-desktop` and `docker-desktop-data` helper-distro filtering in WSL distro enumeration so helper distros are never selected as a target Linux distro. Update Docker unavailability remediation messages in `ContainerMountAndDriftBuilder` to direct Windows users to install/start Docker Engine inside WSL2 rather than Docker Desktop WSL integration.

### 2.2 Custom Container Image Writable `$HOME` (`Standard` & `RestrictedReadOnly`)
- **Affected Files:**
  [`ContainerMountAndDriftBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs),
  [`ContainerEnvironmentFactory.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs),
  [`PersistentContainerShellSession.cs`](../../src/NightCodeForge.Infrastructure/Execution/PersistentContainerShellSession.cs)
- **Requirements:**
  1. **Writable `$HOME` for Custom Images:** Guarantee that non-managed / custom container images always receive a container-user-writable `$HOME` (`/tmp/ncf-home-<uid>`) under both `Standard` and `RestrictedReadOnly` security tiers.
  2. **Prevent `root:root` Parent Directory Creation from `NuGet.Config` Mount:** Account for Linux NuGet behavior: NuGet on Linux does **not** honor a `NUGET_CONFIG_FILE` environment variable, bind-mounting a file inside a tmpfs still causes the Docker daemon (`root`) to create `root:root` (`0755`) parent directories (`.nuget/NuGet`), and relying solely on machine-wide NuGet config lets NuGet auto-create a higher-precedence default user `$HOME/.nuget/NuGet/NuGet.Config` (overriding `<clear />`). Therefore, mount sanitized `NuGet.Config` at a dedicated read-only location outside `$HOME` and expose it to user-level NuGet resolution without Docker creating `root:root` directories inside `$HOME` (e.g., creating `$HOME/.nuget/NuGet` as the container user and symlinking to the mounted read-only config, alongside machine-wide fallback if needed for non-shell `docker exec` invocations).
  3. **`RestrictedReadOnly` Tmpfs Parity & Drift Detection:** In `RestrictedReadOnly` mode, do **not** bind-mount `<hostWorkspacePath>/tmp` to `/tmp:ro` (which suppresses `--tmpfs /tmp` and prevents nested tmpfs creation in `runc`). Back `/tmp` (and custom `$HOME`) with a writable tmpfs so `git config --global safe.directory '*'`, `$HOME/.dotnet`, and VSTest artifact directories succeed without `Permission denied`. Update container drift detection to flag existing containers running with the legacy read-only `/tmp` or in-`$HOME` `NuGet.Config` mount layout.

### 2.3 Container `.NET` SDK `PATH` vs. `DOTNET_ROOT` Alignment & `/root/.dotnet` Support
- **Affected Files:**
  [`HostSdkDiscoveryService.cs`](../../src/NightCodeForge.Infrastructure/Execution/HostSdkDiscoveryService.cs),
  [`ContainerEnvironmentFactory.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerEnvironmentFactory.cs),
  [`ContainerMountAndDriftBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs),
  [`NightCodeForgeContainerExecutor.cs`](../../src/NightCodeForge.Infrastructure/Execution/NightCodeForgeContainerExecutor.cs)
- **Requirements:**
  1. **Align `DOTNET_ROOT` with `PATH` Precedence:** Update `HostSdkDiscoveryService.ProbeScript` to include `$HOME/.dotnet` in `PATH` so `CommandPaths["dotnet"]` resolves accurately for `dotnet-install.sh` setups, propagate discovered `DOTNET_ROOT` / `dotnet` command paths into container options, and update `ContainerMountAndDriftBuilder.ResolveDotnetRootPath` to honor discovery order (matching `ComputePathEnvironmentVariable`) rather than hardcoding `/usr/lib/dotnet` and `/usr/share/dotnet` ahead of `~/.dotnet`. Also validate `DOTNET_ROOT` drift in `DetectContainerDriftCoreAsync` for `Standard`-mode managed base image containers (not only `RestrictedReadOnly` with `/opt/ncf-dotnet`).
  2. **Support `/root/.dotnet`:** Generalize `IsNonRootUserDotnetRoot` naming/logic (e.g., `IsUserDotnetRoot`) to recognize `/root/.dotnet` alongside `~/.dotnet` and `/home/*/.dotnet` so when the WSL default user is `root`, `/root/.dotnet` is mounted to an accessible container path (including in `-ro` mode) and resolved consistently for both `PATH` and `DOTNET_ROOT`.

### 2.4 Docker Availability Diagnosis (`ExitCode = -1`), Base Image ID Drift & Persistent Shell Hygiene
- **Affected Files:**
  [`SystemProcessRunner.cs`](../../src/NightCodeForge.Core/Execution/SystemProcessRunner.cs),
  [`ContainerMountAndDriftBuilder.cs`](../../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs),
  [`NightCodeForgeContainerExecutor.cs`](../../src/NightCodeForge.Infrastructure/Execution/NightCodeForgeContainerExecutor.cs),
  [`PersistentContainerShellSession.cs`](../../src/NightCodeForge.Infrastructure/Execution/PersistentContainerShellSession.cs)
- **Requirements:**
  1. **Locale-Independent Diagnosis of `ExitCode = -1` Process-Start Failures:** Update `SystemProcessRunner` and `TryDiagnoseDockerAvailabilityFailure` so `ExitCode = -1` launch failures (`Win32Exception` / `FileNotFoundException` for missing `docker` or `wsl.exe`) are classified reliably in a **locale-independent** way (not relying on English-only Windows `Win32Exception.Message` substrings) and throw `DockerUnavailableException` rather than falling through to `ContainerImageBuildException (-1)`.
  2. **Image ID Drift Detection:** Update `DetectContainerDriftCoreAsync` to retain tag validation (`{{.Config.Image}}`) alongside comparing the running container's resolved image ID (`{{.Image}}`) against the target tag's current image ID (`docker image inspect -f {{.Id}}`), handling non-zero `docker image inspect` exit codes deterministically (without silent exceptions) so rebuilding an expired managed base image triggers container recreation.
  3. **Persistent Shell Env Isolation & `safe.directory` Idempotency:** Scope per-command `environmentVariables` in `PersistentContainerShellSession` strictly to the framed command subshell/execution (never leaking exported variables into subsequent commands in the persistent shell) while keeping base session environment exports intact (since per-command overrides no longer overwrite the outer shell) and preserving `RestrictedReadOnly` sensitive-env filtering and proxy clearing. Configure `git config --global safe.directory '*'` once per session startup (or idempotently via `--replace-all`) instead of appending duplicate entries on every command.

---

## 3. Non-Goals / Out of Scope

- Supporting native Windows Docker Desktop containers without WSL2.
- Altering native Linux or macOS Docker daemon execution behavior.
- Introducing cross-platform layered container images or named toolchain volumes (tracked for `v0.2` under `12.45A/B`).

---

## 4. Verification & Acceptance Criteria

1. **Unit, Integration & E2E Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Web.Tests`, `NightCodeForge.Cli.Tests`):**
   - [x] Verify Windows `ContainerSandbox` provisioning, `TaskWorkspacePreparer`, `EnvironmentDiagnosticShellService.BuildNightwatchScope` (Windows WSL2 vs. Linux/macOS non-WSL), `DevSkimSastRunner`, and `DiffGuardCliRunner` enforce WSL2 + Ext4 mirror unconditionally (with no `UseWslForContainers` / `AutoDetectWsl` toggle or Windows Docker Desktop fallback), Handoff preserves `BareHost` via `HandoffWorkspaceManifest.ExecutionMode`, `TryResolveInWorkspaceCloneSubPath` returns `false` when `CanonicalClonePath` is absent, and legacy Step 11.90 Windows-Docker-Desktop / `HandoffLifecycleE2ETests` expectations are updated cleanly.
   - [x] Verify custom container images mount writable `$HOME` (`/tmp/ncf-home-<uid>`) and writable `/tmp` without `root:root` directory side effects in both `Standard` and `RestrictedReadOnly` modes, and drift detection catches legacy mount layouts.
   - [x] Verify `ResolveDotnetRootPath` matches `PATH` precedence when both `~/.dotnet` and `/usr/share/dotnet` (or `/usr/lib/dotnet`) exist, handles `/root/.dotnet` cleanly, and detects `DOTNET_ROOT` drift in `Standard`-mode managed containers.
   - [x] Verify `TryDiagnoseDockerAvailabilityFailure` raises `DockerUnavailableException` on `ExitCode = -1` process-start errors (including non-English Windows error messages), `DetectContainerDriftCoreAsync` detects image ID mismatch after base image rebuilds (updating existing `DetectContainerDrift` mocks as needed), and `PersistentContainerShellSession` isolates per-command env vars without corrupting base session exports or duplicating `safe.directory`.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
