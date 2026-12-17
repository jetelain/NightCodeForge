# 🪟 Step 11.97: Windows + WSL2 Installer OOBE, Real Distro Probing, Shell Framing & Git Locale/Mirror Resilience

> **Bug Fix & Host Integration Step (Installer `~/.dotnet` Bootstrap & Probe Reset, Provider-Switch Restart, Real WSL Distro Probing, Safe Shell Framing & Git Locale/Mirror Resilience)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.1.0` (Priority 4 — High)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Installer`](../../src/NightCodeForge.Installer), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Installer.Tests`](../../tests/NightCodeForge.Installer.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Auditing Windows 11 + WSL2 onboarding, host-to-WSL shell/path bridging, and Git mirror operations identifies four clusters of high/medium reliability issues:
1. **Installer OOBE Gaps (`~/.dotnet` Bootstrap, Stale Probe, Provider-Switch Restart & WSL2-Only Docker):**
   - `CompanionNuGetProvisioner` runs `wsl.exe -d <distro> -- dotnet ...` directly without bootstrapping `/etc/profile.d/dotnet.sh` or `$HOME/.dotnet`, failing Step 3, Maintenance Hub updates, and Forge Doctor when WSL2 .NET 10/11 SDK was installed via `dotnet-install.sh`.
   - Editing `WslDistroName` in Step 1 clears downstream step states but leaves `_state.LatestProbe` populated (and an in-flight `RescanEnvironmentAsync` can still overwrite `_state.LatestProbe` after `WslDistroName` changed), causing Step 2 to evaluate prerequisites against the old distro and Step 3 to deploy/persist `DefaultWslDistribution` for the old distro.
   - Re-running the Setup Wizard while `NightCodeForge.Web` is running restarts the server in Step 3 *before* Step 4 changes `LlmProvider:ProviderType`, leaving Step 5 opening the browser against the old provider.
   - In `EnvironmentProvisioner`, if a conflicting/stopped Docker Desktop WSL shim is encountered, `BuildLinuxToolchainScript` treats `/usr/bin/docker` as already installed and `WaitForWslDockerReadyAsync` polls the full 30-second timeout before failing opaquely instead of failing fast and guiding the user to native Docker Engine in WSL2; `ForgeDoctorService` still mentions Docker Desktop on Windows; and Installer/Doctor do not enforce Git's `>= 2.38.0` minimum version required by `NightCodeForge.Web` at startup.
2. **Mocked `WslMetadataService.ProbeEnvironment()` & Unsanitized Username Fallback:** Because the Installer writes `ExecutionEnvironment:DefaultWslDistribution` to `config/config.json`, `WslMetadataService.ProbeEnvironment()` short-circuits without executing `wsl.exe --list --verbose`, hiding other installed distros in Workspace Wizard Step 3 and falsely reporting `IsAvailable = true` even when the configured distro is broken or uninstalled (and `WorkspaceProvisioningService` never validates an explicitly supplied `WslDistribution` against installed distros). `GetDefaultUserName` also reads `$USER` instead of `id -un` and falls back to unsanitized `Environment.UserName` (which may contain spaces).
3. **Unsafe Shell Framing, Unquoted Path Translation & Reload Gaps:** `WslExecutionEnvironment` and Linux `BareHostExecutionEnvironment` concatenate `cd {dir} && {bootstrap} && {cmd}`, causing syntax errors on leading `#` comments and allowing multi-line / `;` / `||` commands to run in `$HOME` when `cd` fails. `SandboxPathResolver.TranslateBashCommand` injects unquoted paths when Windows usernames or repo paths contain spaces; `WslPathConverter` / `WorkspacePathResolver` mishandle bare `/mnt/c`, `\\wsl\...`, `//wsl.localhost/...`, dead `\\wsl.localhost\` checks after slash normalization, and `/mnt/c/...` in `ResolveCruciblePath`; and `BindConfigurationSectionAsDefault<TOptions>` omits `IOptionsChangeTokenSource<TOptions>`.
4. **Git Locale Fragility & Mirror/Worktree Edge Cases:** `GitCliRunner` does not enforce English diagnostic messages, so localized Git output (e.g., French `[rejeté]`, `non-avance rapide`) breaks non-fast-forward push detection and pushes to `<baseBranch>-ncf` instead of pulling and retrying. `GitMirrorSyncService.PullFromHostAsync` can hard-reset the wrong branch after a failed `checkout` and swallows `OperationCanceledException`; `InitializeMirrorAsync` wipes existing mirrors over `\\wsl.localhost` inside a bare `catch (Exception)` block and lacks a cold-stopped WSL `test -d` check; cold-stopped WSL distros lack `wsl.exe test -d` fallback in `GitCliRunner` / `GitWorkspaceManager`; and `WorkspaceProvisioningService.ResolveDefaultBaseBranch` lowercases branch names like `Main`.

---

## 2. Required Behaviors & Constraints

### 2.1 Installer OOBE & WSL2 Provisioning Fixes (`~/.dotnet` Bootstrap, Stale Probe, Provider-Switch Restart & WSL2-Only Docker)
- **Affected Files:**
  [`CompanionNuGetProvisioner.cs`](../../src/NightCodeForge.Installer/Core/Services/CompanionNuGetProvisioner.cs),
  [`SetupWizardViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/SetupWizardViewModel.cs),
  [`SetupWizardState.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/SetupWizardState.cs),
  [`WizardStep1WelcomeViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep1WelcomeViewModel.cs),
  [`WizardStep2ProvisioningViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep2ProvisioningViewModel.cs),
  [`WizardStep3SoftwareViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep3SoftwareViewModel.cs),
  [`WizardStep4AiFleetViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep4AiFleetViewModel.cs),
  [`WizardStep5ReadyViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep5ReadyViewModel.cs),
  [`IReleaseManager.cs`](../../src/NightCodeForge.Installer/Core/Services/IReleaseManager.cs),
  [`ReleaseManager.cs`](../../src/NightCodeForge.Installer/Core/Services/ReleaseManager.cs),
  [`AllComponentUpgradeService.cs`](../../src/NightCodeForge.Installer/Core/Services/AllComponentUpgradeService.cs),
  [`EnvironmentProvisioner.cs`](../../src/NightCodeForge.Installer/Core/Services/EnvironmentProvisioner.cs),
  [`ForgeDoctorService.cs`](../../src/NightCodeForge.Installer/Core/Services/ForgeDoctorService.cs),
  [`InstallerModels.cs`](../../src/NightCodeForge.Installer/Core/Models/InstallerModels.cs),
  [`InstallerConstants.cs`](../../src/NightCodeForge.Installer/Core/Constants/InstallerConstants.cs)
- **Requirements:**
  1. **Bootstrap `$HOME/.dotnet` in `CompanionNuGetProvisioner`:** Execute WSL `dotnet` invocations via `bash -lc` sourcing `/etc/profile.d/dotnet.sh` and prepending `$HOME/.dotnet:$HOME/.dotnet/tools` to `PATH` (matching `EnvironmentProvisioner`'s WSL `.NET` bootstrap), forwarding arguments safely (e.g., `exec dotnet "$@"`) so Windows temp `NuGet.Config` paths with spaces are not word-split, and ensure `IsWslUnavailableError` recognizes shell `dotnet: not found` / `command not found` diagnostics.
  2. **Invalidate `_state.LatestProbe` on Distro/Config Change:** Clear `_state.LatestProbe` inside `SetupWizardViewModel.ResetDownstreamSteps()` whenever `WslDistroName` (or key Step 1 provisioning inputs) changes AND guard in-flight `WizardStep1WelcomeViewModel.RescanEnvironmentAsync` so an older scan cannot overwrite `_state.LatestProbe` with stale distro results, ensuring Step 2 re-probes/provisions the newly chosen distro and Step 3 deploys/persists for that distro.
  3. **Restart `NightCodeForge.Web` After Step 4 Provider Changes:** When re-running the Setup Wizard while `NightCodeForge.Web` is running or Step 4 (`WizardStep4AiFleetViewModel`) updates `LlmProvider` settings (especially `ProviderType`), ensure the server restarts before Step 5 opens the Web UI, does not remain stopped if the user completes the wizard via Finish or switches to Maintenance Hub without clicking Launch, and restarts again if the user navigates Back from Step 5 to Step 4 to switch providers.
  4. **Enforce Native WSL2 Docker Engine & Git `>= 2.38.0` Validation:** In `EnvironmentProvisioner`, fail fast (without waiting out the 30s Docker readiness poll or silently installing conflicting `docker.io`) when a conflicting or stopped Docker Desktop shim blocks Docker inside WSL2, failing with an actionable message directing the user to install/enable native Docker Engine inside WSL2. Update Windows-specific `ForgeDoctorService` Docker remediation text accordingly, and parse `git --version` against `>= 2.38.0` in Installer provisioning and `ForgeDoctorService` (surfacing the detected Git version in probe results / Forge Doctor to match `GitWorkspaceManager`).

### 2.2 Real `WslMetadataService.ProbeEnvironment()` & Safe Username Fallback
- **Affected Files:**
  [`WslMetadataService.cs`](../../src/NightCodeForge.Infrastructure/Execution/WslMetadataService.cs),
  [`WizardStep3Environment.razor`](../../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep3Environment.razor),
  [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs)
- **Requirements:**
  1. **Always Probe Real Installed Distros & Surface Mismatches:** Run `wsl.exe --list --verbose` in `ProbeEnvironment()` on Windows even when `ExecutionEnvironment:DefaultWslDistribution` or `NCF_WSL_DISTRIBUTION` is set, populating `AvailableDistributions` with all real non-helper distributions. When valid distributions exist: select the configured distro as `DefaultDistribution` (`IsAvailable = true`) if present; if the configured distro is missing, fall back `DefaultDistribution` to the real WSL default (`IsAvailable = true`) and populate `ErrorMessage` with a clear warning (surfaced by `WizardStep3Environment.razor` even when `IsAvailable == true`); if no valid distributions exist or `wsl.exe` fails, return `IsAvailable = false`. In `WorkspaceProvisioningService`, validate any explicitly provided `model.WslDistribution` against `ProbeEnvironment().AvailableDistributions` and fail fast with an actionable error if it is not installed.
  2. **Reliable User Detection & Sanitization:** Use `id -un` rather than `echo $USER` in `GetDefaultUserName` and sanitize any `Environment.UserName` fallback (matching `EnvironmentProvisioner.SanitizeWslUserName`) so spaces in Windows usernames never produce malformed UNC/Linux paths.

### 2.3 Safe Shell Framing (`WslExecutionEnvironment` / `BareHost`), Path Quoting & Config Reload
- **Affected Files:**
  [`WslExecutionEnvironment.cs`](../../src/NightCodeForge.Infrastructure/Execution/WslExecutionEnvironment.cs),
  [`BareHostExecutionEnvironment.cs`](../../src/NightCodeForge.Infrastructure/Execution/BareHostExecutionEnvironment.cs),
  [`SandboxPathResolver.cs`](../../src/NightCodeForge.Core/Interfaces/SandboxPathResolver.cs),
  [`WslPathConverter.cs`](../../src/NightCodeForge.Infrastructure/Git/WslPathConverter.cs),
  [`WorkspacePathResolver.cs`](../../src/NightCodeForge.Infrastructure/Execution/WorkspacePathResolver.cs),
  [`HttpClientBuilderExtensions.cs`](../../src/NightCodeForge.Infrastructure/Resilience/HttpClientBuilderExtensions.cs)
- **Requirements:**
  1. **Safe Multi-Line, Comment & Heredoc Command Framing:** Replace raw `cd {dir} && {bootstrap} && {cmd}` concatenation in `WslExecutionEnvironment` and Linux `BareHostExecutionEnvironment` with newline-separated framing (`cd {dir} || exit $?` + bootstrap + command on separate lines) so leading `#` comments, multi-line scripts, `;`, `||`, and heredocs (`<<'EOF'`) execute safely without syntax errors or leaking into `$HOME` when `cd` fails.
  2. **Context-Aware Quoting for Translated Paths with Spaces:** Properly quote/escape translated host paths in `SandboxPathResolver.TranslateBashCommand` only when the translated target contains whitespace or shell metacharacters (preserving unquoted output for simple paths), tracking active quote state (`none` / `single` / `double`) so already-quoted virtual paths are not broken, quoting only the translated prefix so trailing globs (`/*.cs`) keep expanding, and using `cmd.exe`-compatible double quoting on Windows `BareHost` vs. POSIX quoting on `WslDirect` / Unix `BareHost`.
  3. **Path Conversion Edge Cases:** Update `WslPathConverter` to handle bare drive roots (`/mnt/c`), `\\wsl\<distro>\...`, and forward-slash `//wsl.localhost/...` (normalizing `//wsl.localhost/...` and `\\wsl\...` in `ToWslUncPath`), and update both `WorkspacePathResolver.ResolveCruciblePath` overloads to handle `/mnt/c/...` roots, `//...` UNC paths (fixing the dead `\\wsl.localhost\` check after slash normalization), and empty WSL metadata guards consistently with `ToHostPath`.
  4. **Configuration Change Token Registration:** Update `BindConfigurationSectionAsDefault<TOptions>` in `HttpClientBuilderExtensions` to register `IOptionsChangeTokenSource<TOptions>` (handling null `IConfiguration` cleanly via `NullChangeToken.Singleton` and deduplicating per `(TOptions, sectionName)`), enabling live reload for `IOptionsMonitor<T>`/`IOptionsSnapshot<T>` consumers (such as `SecurityOptions`; converting singleton `IOptions<T>` consumers like `ExecutionEnvironmentProviderOptions` and `LocalDiscoveryOptions` is out of scope for this step).

### 2.4 Git Locale Enforcement & Mirror/Worktree Resilience
- **Affected Files:**
  [`GitCliRunner.cs`](../../src/NightCodeForge.Infrastructure/Git/GitCliRunner.cs),
  [`GitMirrorSyncService.cs`](../../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs),
  [`GitWorkspaceManager.cs`](../../src/NightCodeForge.Infrastructure/Git/GitWorkspaceManager.cs),
  [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs)
- **Requirements:**
  1. **Force UTF-8-Safe English Git Diagnostics:** Inject UTF-8-safe English locale variables (`LC_ALL=C.UTF-8` alongside `LC_MESSAGES=C` and `LANGUAGE=en`, explicitly avoiding ASCII `LC_ALL=C` which corrupts/octal-escapes UTF-8 filenames and commit messages while still neutralizing inherited non-English `LC_ALL`) in `GitCliRunner.BuildProcessStartSpec` so non-fast-forward push detection, directory errors, and diff summary parsing work deterministically on non-English Windows/WSL locales without mangling UTF-8 paths.
  2. **Safe Mirror Pull Recovery & No Bare Catch Wipe:** In `GitMirrorSyncService.PullFromHostAsync`, only execute `git reset --hard host-origin/<baseBranch>` when `HEAD` is confirmed on `<baseBranch>`, and never catch/swallow `OperationCanceledException`. In `InitializeMirrorAsync`, add a cold-stopped WSL `wsl.exe -d <distro> -- test -d` fallback before assuming a mirror does not exist, and remove the bare `catch (Exception)` that wipes an existing mirror on transient errors (propagating cancellations and wiping only when genuinely unrecoverable/missing) using required `IProcessRunner` injection (within `AGENTS.md`'s 10-parameter constructor limit) to execute `wsl.exe -d <distro> [-u root] -- rm -rf` (guarded against unsafe deletion targets matching `GitWorkspaceManager`) rather than `\\wsl.localhost` file deletion.
  3. **Cold-Stopped WSL Probe & Branch Case Preservation:** Add `wsl.exe -d <distro> -- test -d` fallback for cold-stopped WSL distros in both the UNC and POSIX branches of `GitCliRunner.ValidateWslDirectoryExists` and in `GitWorkspaceManager.GetCanonicalWorkingPath` (extracting the Linux path cleanly for both POSIX and UNC `Ext4MirrorPath` values, matching `WorktreeDirectoryExists`), and preserve exact matched branch casing in `WorkspaceProvisioningService.ResolveDefaultBaseBranch`.

---

## 3. Non-Goals / Out of Scope

- Adding Docker Desktop WSL integration provisioning or support.
- Removing defensive `docker-desktop` / `docker-desktop-data` helper-distro filtering from WSL enumeration.

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Installer.Tests`, `NightCodeForge.Web.Tests`):**
   - [x] Verify `CompanionNuGetProvisioner` bootstraps `$HOME/.dotnet` and forwards spaced arguments safely for WSL `dotnet` commands, `SetupWizardViewModel` clears `_state.LatestProbe` on distro change (and Step 1 rescans do not overwrite with stale results), Step 4 provider changes ensure server restart across Launch/Finish/Back flows, and Git `< 2.38.0` / conflicting Docker Desktop shims fail fast with actionable diagnostics.
   - [x] Verify `WslMetadataService.ProbeEnvironment()` probes real distros via `wsl --list --verbose` even when `DefaultWslDistribution` is configured (warning cleanly on missing configured distros), `WorkspaceProvisioningService` rejects uninstalled explicit distros, and `GetDefaultUserName` uses `id -un` with sanitized fallback.
   - [x] Verify `WslExecutionEnvironment` and `BareHostExecutionEnvironment` safely execute `# comment`, multi-line, `;`, `||`, and heredoc commands without leaking past failed `cd`, `SandboxPathResolver.TranslateBashCommand` quotes spaced paths cleanly for both `BareHost` and `WslDirect` without breaking quotes or globs, and `WslPathConverter` / `WorkspacePathResolver` / `BindConfigurationSectionAsDefault` handle all edge cases.
   - [x] Verify `GitCliRunner` sets UTF-8-safe English locale env vars (`LC_ALL=C.UTF-8` / `LC_MESSAGES=C` / `LANGUAGE=en`), `PullFromHostAsync` / `InitializeMirrorAsync` do not clobber branches or wipe mirrors on transient errors/cancellations, cold-stopped WSL directory checks fall back to `wsl.exe test -d` across `InitializeMirrorAsync`, `ValidateWslDirectoryExists`, and `GetCanonicalWorkingPath`, and `ResolveDefaultBaseBranch` preserves branch casing.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
