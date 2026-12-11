# 🔍 NightCodeForge `v0.1.0` Mainstream Readiness Audit

> **Target Persona:** Mainstream Windows (`WSL2`) developers using **OllamaRouter** (local/LAN GPU) or an **OpenAI-compatible Cloud provider** (OpenRouter, OpenAI, DeepSeek, etc.) to create **new .NET (Core) applications** from scratch or modify **existing .NET (Core) applications**.  
> **Scope:** End-to-end codebase audit across Installer/Launcher, LLM Providers, Workspace/CLI/Sandbox/Git/.NET Core workflows, Core Orchestration/Security/Resilience, Blazor Web UI, and Documentation.

---

## 📊 1. Executive Summary

While NightCodeForge `v0.1.0` has completed its planned feature roadmap, auditing the codebase from the perspective of a **brand-new mainstream Windows (.NET / WSL2) user** reveals several release-blocking defaults, OOBE gaps, and cross-subsystem mismatches that did not surface in developer-centric test runs:

| Severity | Count | Key Themes |
| :--- | :---: | :--- |
| **🔴 Critical (Release Blockers)** | **7** | Developer-local defaults leaking into OOBE (`Qwen4-35B-A3B:latest`, `jetelain/Flint`, `jetelain/Gemma-4-26B-A4B`); cold-start OpenRouter/OpenAI `ModelNotAllowedException`; HTTP 400s on `o4`/`gpt-5` reasoning models & silently dropped `reasoning_effort`; silent host auto-commits; WSL distro mismatches (breaking toolchain/SDK discovery); `BareHost` Windows security runners failing without WSL2. |
| **🟠 High (Major Friction & Security Footguns)** | **13** | Installer cold-start race (`ERR_CONNECTION_REFUSED`), `systemd`/Docker group incomplete after `--no-launch`, missing Git for Windows + 20s+ crash loop, Gateway settings changes silently stale without restart, `~/.dotnet` non-login WSL failures, swallowed ext4 mirror errors, opaque Docker/NuGet errors, 429 `insufficient_quota` 6–8 min retry hang, `/hangfire` Host-header auth bypass (plus documenting the `v0.1` trusted-LAN/Tailscale boundary), unredacted secrets in transcripts, SignalR disconnect dead-ends, and `README.md` / `docs/` drift. |
| **🟡 Medium (Usability & Reliability Gaps)** | **15** | Cloud-hostile Forge Doctor / Upgrade / `install.ps1` assumptions, `AirGappedMode` gaps, SQLite concurrency/Hangfire timeout stripping, Hangfire running in Standby mode, in-memory-only cloud cost accumulation, `WslDirect` quoting/non-login shell, `RestrictedReadOnly` omitting `~/.dotnet`, `ncf init`/`ncf audit` edge cases, 120s WSL clone cap, partial template directory breaking Retry, and UI polish bugs (`v1.0.0-rc`, hardcoded `WorkerCount = 1`, missing `.spinner-border`). |
| **🟢 Low (Minor Cleanup & Consistency)** | **7** | Hidden WSL distro selector in Wizard Step 3 for `ContainerSandbox`, `.gitkeep` inside ignored folder, unstyled `NotFound`/`Error` pages, bare `catch { }` blocks, sync-over-async in `OperationsControlService`, speculative `gemini-4-argon` fallback, redundant config writes / HTTPS redirect warning. |

---

## 🔴 2. Critical Issues (Release Blockers)

### C1 — Cold-Start `ModelNotAllowedException` for OpenRouter / OpenAI Users After OOBE Step 4
- **Files:**
  - [OpenAiProviderConfigurationService.cs](../src/NightCodeForge.Installer/Core/Services/OpenAiProviderConfigurationService.cs#L324-L326)
  - [Program.cs](../src/NightCodeForge.Web/Program.cs#L337-L368)
  - [OpenAiCompatibleChatClientFactory.cs](../src/NightCodeForge.Agents/Inference/OpenAiCompatibleChatClientFactory.cs#L155)
  - [OpenAiModelAllowlistValidator.cs](../src/NightCodeForge.Core/Inference/OpenAiModelAllowlistValidator.cs#L35-L48)
  - [OpenAiCallCostCalculator.cs](../src/NightCodeForge.Core/Inference/OpenAiCallCostCalculator.cs#L50)
  - [WizardStep3Environment.razor](../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep3Environment.razor#L219)
  - [OllamaRouterGatewayCard.razor](../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor#L943-L956)
  - [OpenAiEndpointProbeService.cs](../src/NightCodeForge.Infrastructure/Inference/OpenAiEndpointProbeService.cs#L15)
- **What happens:** In OOBE Step 4, when model discovery succeeds (OpenRouter, OpenAI, DeepSeek, Mistral), `SaveConfigurationAsync` persists `DefaultModelId` and calls `ClearForDynamicDiscovery` (removing `OpenAiCompatible.AllowedModels` from `config/config.json`). On startup, `Program.cs` only calls `catalogService.GetDefaultModelAsync()`—the sole startup path that populates `IOpenAiModelAllowlistCache`—when `string.IsNullOrWhiteSpace(llmOptions.DefaultModelId)`. Because `DefaultModelId` is populated, `OpenAiModelAllowlistCache` starts **empty**. On a brand-new DB with 0 workspaces, going through Workspace Wizard Step 3 (`WizardStep3Environment.razor:219`) incidentally warms the cache for that initial session, so the failure reliably triggers after any server restart or when opening an existing workspace. Worse, visiting **Settings → Gateway** does **not** actually warm `IOpenAiModelAllowlistCache` for `OpenAiCompatible` (`OllamaRouterGatewayCard.razor:943-956` skips `GetAvailableModelsAsync()` and relies on `IOpenAiEndpointProbeService`, which deliberately avoids mutating the cache). If the user opens Ideation Chat or runs a task directly, `ValidateModelAllowed` throws `ModelNotAllowedException`. Pricing and capability caches also stay unwarmed.
- **Impact:** Breaks the primary happy path for cloud OpenAI-compatible / OpenRouter users after every server restart and on existing workspaces.

### C2 — Hardcoded Developer Model `"Qwen4-35B-A3B:latest"` & `225280` Context in Factory `appsettings.json`
- **Files:**
  - [appsettings.json](../src/NightCodeForge.Web/appsettings.json#L48-L54)
  - [LlmProviderOptions.cs](../src/NightCodeForge.Core/Inference/LlmProviderOptions.cs#L75-L114)
  - [KnownDefaultModels.cs](../src/NightCodeForge.Core/Domain/KnownDefaultModels.cs#L12)
  - [Program.cs](../src/NightCodeForge.Web/Program.cs#L337-L369)
- **What happens:** Factory `appsettings.json` ships with `"ModelId": "Qwen4-35B-A3B:latest"` and `"ContextWindowTokens": 225280`. Because ASP.NET Core layers `appsettings.json` beneath `config/config.json`, omitting `ModelId` or saving `DefaultModelId: null` ("Auto-select") in `config/config.json` still binds `"Qwen4-35B-A3B:latest"` via `LlmProviderOptions.ModelId`. `Program.cs` sees a non-empty `DefaultModelId`, skips catalog auto-detection, and seeds all default global `AgentProfile` records with `Qwen4-35B-A3B:latest`. Additionally, `KnownDefaultModels.DefaultBaseline` is hardcoded to `"Qwen4-35B-A3B:latest"`, so removing `ModelId` from `appsettings.json` alone leaves `"Qwen4-35B-A3B:latest"` as the code fallback when catalog discovery fails.
- **Impact:** Every user who skips Step 4 or chooses Auto-select fails immediately on their first Ideation or task run (and `225280` context risks HTTP 400 overflows on smaller models when discovery is unavailable).

### C3 — DiffGuard LLM Judge Enabled & Fail-Closed by Default with Author-Personal Models
- **Files:**
  - [SecuritySettings.cs](../src/NightCodeForge.Core/Security/SecuritySettings.cs#L39) (`SecurityGuardrailOptions` lines `112-118`)
  - [DiffGuardEndpointResolver.cs](../src/NightCodeForge.Infrastructure/Execution/DiffGuardEndpointResolver.cs#L145-L204)
  - [DiffGuardCliRunner.cs](../src/NightCodeForge.Infrastructure/Execution/DiffGuardCliRunner.cs#L214-L219)
- **What happens:** `SecurityGuardrailOptions` defaults to `Enabled = true`, `EnableLlmJudge = true`, `FailClosedOnError = true`, and `PreferredJudgeModels = ["jetelain/Flint", "jetelain/Gemma-4-26B-A4B"]`. `ResolveJudgeModelAsync` checks `ExplicitJudgeModelId` and `PreferredJudgeModels` (including short-name matching on `Flint` / `Gemma-4-26B-A4B`) against the catalog and returns `null` when absent. `DiffGuardCliRunner` then injects a blocking `DIFFGUARD-LLM-UNAVAILABLE` finding (`HumanReviewRequired`).
- **Impact:** Out of the box, mainstream setups without those models (both standard OllamaRouter and Cloud) hit `JudgeModelUnavailable = true`, downgrading every `MergeMode.Automatic` task to `ManualReviewRequired` (logged as a warning and in `ExecutionLog`).

### C4 — OpenAI-Compatible `temperature` Triggers HTTP 400 on `o4`/`gpt-5` & `reasoning_effort` Is Silently Dropped
- **Files:**
  - [OpenAiCapabilityResolver.cs](../src/NightCodeForge.Agents/Inference/OpenAiCapabilityResolver.cs#L68-L92)
  - [OpenAiCompatibleOptions.cs](../src/NightCodeForge.Core/Inference/OpenAiCompatibleOptions.cs#L29)
  - [HarnessAgentFactory.cs](../src/NightCodeForge.Agents/Inference/HarnessAgentFactory.cs#L191-L199)
- **What happens:**
  - `OpenAiCapabilityResolver.CreateChatOptions` sets `AdditionalProperties["reasoning_effort"]` whenever `profile.ThinkingEffort != ThinkingEffort.None` (and seeded profiles default to `Medium`/`High`), ignoring `OpenAiAllowedModel.SupportsReasoning` (which defaults to `false`). **However**, `Microsoft.Extensions.AI.OpenAI` (`OpenAIChatClient.ToOpenAIOptions`) ignores `AdditionalProperties["reasoning_effort"]` and only serializes `ChatOptions.Reasoning?.Effort` — so `reasoning_effort` is **not** sent over HTTP (no HTTP 400 on `gpt-4o`/`gpt-4.1`/`deepseek-chat`), and instead reasoning effort is silently dropped on reasoning models. Once fixed to populate `ChatOptions.Reasoning`, gating on `SupportsReasoning` becomes required to prevent HTTP 400s on non-reasoning models.
  - `HarnessAgentFactory.CreateAsync` suppresses `DefaultTemperature` (`0.3f` in Ideation, and any profile with explicit `Temperature`) only when `effectiveModel` contains `"o1"` or `"o3"`, missing `"o4"` (`o4-mini`) and `"gpt-5"` reasoning models, which reject non-default `temperature` with HTTP 400.
- **Impact:** Breaks first-party OpenAI and OpenAI-compatible cloud providers on `o4`/`gpt-5` models in Ideation (or with explicit profile temperatures), and silently drops configured reasoning effort on reasoning models.

### C5 — Unannounced Auto-Commits & Staged-Change Hijacking on User's Host Repository During Onboarding
- **Files:**
  - [GitMirrorSyncService.cs](../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs#L48-L188)
  - [WizardStep2StackBranch.razor](../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep2StackBranch.razor#L96-L99)
  - [WorkspaceCreationModel.cs](../src/NightCodeForge.Web/Models/WorkspaceCreationModel.cs#L58)
- **What happens:** `InitializeMirrorAsync` → `ConfigureHostRepositoryAsync` silently edits `.gitattributes` (appending `* text=auto eol=lf`), `.editorconfig`, and `.gitignore`, sets `core.autocrlf false`, and runs `git add <file>` + `git commit -m "chore: ..."` directly on the user's active host branch.
  - Worse, Wizard Step 2 exposes an `Auto-Configure` toggle (`Model.ConfigureCrossPlatformHygiene` in `WizardStep2StackBranch.razor:96-99`) that has **zero C# readers**—unchecking it still runs `ConfigureHostRepositoryAsync` and auto-commits all three files.
  - Any files the user already had staged in `git index` are swept into NCF's commit.
  - If `user.name`/`user.email` is unset on Windows, `git commit` failure is silently swallowed (`LogDebug`), leaving `.gitattributes`, `.editorconfig`, and `.gitignore` dirty/staged on the host—breaking subsequent `receive.denyCurrentBranch=updateInstead` pushes.
  - Flipping `core.autocrlf false` + `* text=auto eol=lf` on CRLF Windows repos can immediately mark tracked files dirty.
- **Impact:** Trust-breaking mutation of existing developer repositories and subtle Git sync failures.

### C6 — WSL2 `git clone /mnt/c/...` Missing `safe.directory` & WSL Distro Mismatch Across Installer, `WslMetadataService`, `GitMirrorSyncService`, and `GitCliRunner`
- **Files:**
  - [EnvironmentProvisioner.cs](../src/NightCodeForge.Installer/Core/Services/EnvironmentProvisioner.cs#L375-L430) (and lines `438-533`)
  - [WslMetadataService.cs](../src/NightCodeForge.Infrastructure/Execution/WslMetadataService.cs#L57-L108) (and lines `132-160, 185-221`)
  - [GitMirrorSyncService.cs](../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs#L224-L226) (and lines `270-272, 288-292`)
  - [GitCliRunner.cs](../src/NightCodeForge.Infrastructure/Git/GitCliRunner.cs#L194-L202) (and lines `223-251`)
- **What happens:**
  - Installer provisions `Ubuntu` (or `--wsl-distro`)—including `.NET 10 SDK`, `ripgrep`, `git`, and Docker inside that distro (`EnvironmentProvisioner.cs:438-533`)—without calling `wsl --set-default` or persisting the distro to `config/config.json` / `NCF_WSL_DISTRIBUTION`.
  - `GitMirrorSyncService` and `GitCliRunner.TryResolveWslTarget` query `_wslMetadataService.GetDefaultDistributionName()`, **ignoring `workspace.WslDistribution`**.
  - `WslMetadataService.ParseDefaultDistribution` returns `docker-desktop` if Docker Desktop is the `*` default distro, and `GetDefaultUserName()` runs `wsl.exe bash -c "echo $USER"` **without `-d <distro>`**. Non-English Windows (`NOM / ÉTAT`) fallback parsing can return `"NOM"` as a distro name.
  - `GitCliRunner` invokes `wsl.exe ... git` without `-c safe.directory=*`, triggering `fatal: detected dubious ownership in repository at '/mnt/c/...'` on NTFS mounts.
  - *(Downstream impact on `.NET 10` SDK)*: Because `ContainerSandbox` relies on bind-mounting the Linux `.NET 10 SDK` from WSL2 rather than bundling it in `ncf-agent-base:v6`, a distro mismatch (or bypassing OOBE) causes `bash: dotnet: command not found` at build time even though the OOBE wizard provisioned `.NET 10` into the target distro.
- **Impact:** Breaks onboarding, SDK/toolchain discovery, and execution on machines with Docker Desktop as default WSL distro, multiple distros, non-English Windows locales, or strict Git ownership checks.

### C7 — `DevSkimSastRunner` and `DiffGuardCliRunner` Unconditionally Require WSL2 on Windows Even for `BareHost` Workspaces
- **Files:**
  - [DevSkimSastRunner.cs](../src/NightCodeForge.Infrastructure/Execution/DevSkimSastRunner.cs#L61) (`BuildProcessStartSpec` lines `502-515`)
  - [DiffGuardCliRunner.cs](../src/NightCodeForge.Infrastructure/Execution/DiffGuardCliRunner.cs#L107) (`BuildProcessStartSpec` lines `375-393`)
  - [SecuritySettings.cs](../src/NightCodeForge.Core/Security/SecuritySettings.cs#L14) (and lines `18, 39`)
- **What happens:** Both runners set `useWsl = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)` regardless of `workspace.ExecutionMode`. With `Sast.Enabled = true`, `Sast.AllowMissingTool = false`, and `Guardrail.Enabled = true` by default, any Windows `BareHost` user without WSL2 (or without WSL `.NET SDK`) hits `SecurityToolUnavailableException` / `SecurityGuardrailExecutionException` at Stage 4 / Stage 6. *(Remediation caveat: the `useWsl == false` branch in both `BuildProcessStartSpec` methods currently spawns `"bash"`, so Windows `BareHost` also needs a native Windows process-launch path rather than merely setting `useWsl = false`.)*
- **Impact:** Breaks Windows `BareHost` execution even when native Windows `.NET`, `devskim`, and `diffguard` are present.

---

## 🟠 3. High Issues (Major Mainstream Friction & Security Footguns)

### H1 — Installer Step 5 "Launch NightCodeForge Web" Races Kestrel Cold Start (`ERR_CONNECTION_REFUSED`)
- **Files:** [HostAppControlService.cs](../src/NightCodeForge.Installer/Core/Services/HostAppControlService.cs#L61-L97), [WizardStep5ReadyViewModel.cs](../src/NightCodeForge.Installer/ViewModels/Wizard/WizardStep5ReadyViewModel.cs#L188-L205)
- **Details:** `StartWebServerAsync` spawns `ncf-web.exe` detached and returns immediately without polling `http://localhost:5270`, so opening the browser races SQLite/Hangfire/Git startup (2–5s) and hits `ERR_CONNECTION_REFUSED`.

### H2 — Fresh WSL2 Ubuntu Provisioning (`--no-launch`) Leaves `systemd` Inactive & No User in `docker` Group
- **Files:** [EnvironmentProvisioner.cs](../src/NightCodeForge.Installer/Core/Services/EnvironmentProvisioner.cs#L251-L274) (and lines `378-409, 504-533`), [install.ps1](../install.ps1#L398-L409) (and lines `540-572`)
- **Details:** `wsl.exe --install -d Ubuntu --web-download --no-launch` in `EnvironmentProvisioner.cs` runs provisioning as `root` before Ubuntu OOBE creates a `UID >= 1000` user, so `usermod -aG docker "$u"` adds nobody. Writing `systemd=true` to `/etc/wsl.conf` without `wsl --terminate <distro>` leaves `systemd` inactive, and `service docker start || true` masks failures. *(Note: `install.ps1:398-401` omits `--no-launch`, though `install.ps1:540-572` still writes `systemd=true` without `wsl --terminate` and masks `service docker start || true`.)*

### H3 — Missing Git for Windows Causes Hard Startup Crash; Launcher Enters 20s+ Crash Loop on Missing Git or Port 5270 Conflict
- **Files:** [EnvironmentProvisioner.cs](../src/NightCodeForge.Installer/Core/Services/EnvironmentProvisioner.cs#L61) (`313-542`), [Program.cs](../src/NightCodeForge.Web/Program.cs#L372-L373) (`437-455`), [LauncherSupervisor.cs](../src/NightCodeForge.Launcher/LauncherSupervisor.cs#L128-L173), [ExitCodeClassifier.cs](../src/NightCodeForge.Launcher/ExitCodeClassifier.cs#L8-L33)
- **Details:** Step 2 probes `HostGitInstalled` on Windows but never provisions Git for Windows (only WSL `git`). On launch, `ValidateGitVersionAsync()` throws an unhandled exception. Similarly, a Port `5270` conflict throws unhandled, causing `LauncherSupervisor` to launch 5 times total (1 initial + **4** restarts with 5s backoff = 20s sleep + 5× startup overhead, ~20–25s+ total) instead of failing fast with an actionable diagnostic.

### H4 — Gateway Settings Saves Endpoint/Model Changes Without Restart Warning While `ChatClientFactory` Holds Stale `IOptions<LlmProviderOptions>`
- **Files:** [OllamaRouterGatewayCard.razor](../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor#L91-L102) (`1104-1180`), [LlmChatClientFactories.cs](../src/NightCodeForge.Agents/Inference/LlmChatClientFactories.cs#L22) (`36, 72`), [OpenAiCompatibleChatClientFactory.cs](../src/NightCodeForge.Agents/Inference/OpenAiCompatibleChatClientFactory.cs#L59), [HostConfigurationSources.cs](../src/NightCodeForge.Infrastructure/Configuration/HostConfigurationSources.cs#L127-L131)
- **Details:** Factories (as well as Gateway/Catalog services and `OllamaRouterGatewayCard.razor` itself) inject `IOptions<LlmProviderOptions>` (startup snapshot, not `IOptionsMonitor`), and `HostConfigurationSources` registers no `FileSystemWatcher` at all if `config/config.json` did not exist at startup. Editing Endpoint URL, `OrganizationId`, or `DefaultModelId` without changing `ProviderType` displays a green success toast with no restart warning, yet runtime inference keeps using the old snapshot. Also, even when restart *is* flagged, the card lacks a 1-click "Restart Now" button despite `Launcher` (`ExitCodeRestartRequested = 75`) supporting supervised restarts.

### H5 — `CompanionToolInstaller`, `DevSkimSastRunner`, and `DiffGuardCliRunner` Fail for `~/.dotnet` Installs & `WslDirect` Skips Companion Auto-Install
- **Files:** [CompanionToolInstaller.cs](../src/NightCodeForge.Infrastructure/Execution/CompanionToolInstaller.cs#L74-L91) (`298-318`), [DevSkimSastRunner.cs](../src/NightCodeForge.Infrastructure/Execution/DevSkimSastRunner.cs#L22-L23), [DiffGuardCliRunner.cs](../src/NightCodeForge.Infrastructure/Execution/DiffGuardCliRunner.cs#L25-L26), [ExecutionEnvironmentProvider.cs](../src/NightCodeForge.Infrastructure/Execution/ExecutionEnvironmentProvider.cs#L468-L473) (`498-507`)
- **Details:** Running `wsl.exe dotnet ...` directly (non-login shell, no `$HOME/.dotnet` in `PATH`) fails when Linux `.NET` was installed via `dotnet-install.sh` (or falls back to Windows `dotnet.exe`). `DevSkimSastRunner`/`DiffGuardCliRunner` prepend `$HOME/.dotnet/tools` without `$HOME/.dotnet` or `DOTNET_ROOT`. Additionally, `ExecutionEnvironmentProvider` skips `CompanionToolInstaller` for `WslDirect`.

### H6 — Ext4 Mirror Setup Failures During Wizard Provisioning Are Silently Swallowed
- **Files:** [WorkspaceProvisioningService.cs](../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs#L210-L238) (`275-287`), [WizardStep3Environment.razor](../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep3Environment.razor#L194-L209), [WizardStep4Provisioning.razor](../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep4Provisioning.razor#L43)
- **Details:** If `InitializeMirrorAsync` throws (WSL stopped, `safe.directory` error, or 120s timeout), `WorkspaceProvisioningService` logs a warning, leaves `Ext4MirrorPath = null`, and reports `"Workspace provisioning complete!"`. `WizardStep4Provisioning` further hides the `null` mirror on the green "Ready" card by fabricating `@(CreatedWorkspace.Ext4MirrorPath ?? $"~/.nightcodeforge/wks/{CreatedWorkspace.Id}/clone")`. *(Note: an unborn HEAD after "Initialize Git" typically exits 0 on `git clone` and breaks downstream during branching/worktrees rather than throwing inside `InitializeMirrorAsync`.)* `WizardStep3Environment` also falls back to displaying `"WSL2 Confinement Active — WSL2: Ubuntu"` if `GetDefaultDistributionName()` fails.

### H7 — Docker Desktop WSL Integration & Offline `ncf-agent-base:v6` Build Errors Are Opaque
- **Files:** [ContainerMountAndDriftBuilder.cs](../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs#L1731-L1748) (`1842-1981`), [NightCodeForgeContainerExecutor.cs](../src/NightCodeForge.Infrastructure/Execution/NightCodeForgeContainerExecutor.cs#L122) (`718-740`)
- **Details:** `ShellExecutable` is hardcoded to `"docker"`. When Docker is reachable but an offline/proxy `BuildLocalAgentBaseImage` fails, the real diagnostic is swallowed (`LogWarning`) and `EnsureContainerRunning` surfaces a misleading `Unable to find image 'ncf-agent-base:v6' locally / pull access denied` error; when Docker Desktop WSL integration is disabled for the target distro, `docker run` surfaces Docker's WSL stub or `execvpe(docker) failed` without preflight diagnostics. Furthermore, `IsImageFresh` expires `ncf-agent-base:v6` every 30 days and forces an online `apt-get` rebuild (ignoring `AirGappedMode`).

### H8 — Private NuGet Feeds (`NuGet.Config`) Not Mounted & Cold WSL NuGet Cache Breaks Container Builds
- **Files:** [ContainerMountAndDriftBuilder.cs](../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs#L246-L251), [NightCodeForgeContainerExecutor.cs](../src/NightCodeForge.Infrastructure/Execution/NightCodeForgeContainerExecutor.cs#L101) (`107, 213`)
- **Details:** `ContainerSandbox` sets `HOME=/ncf-home` and mounts WSL `~/.nuget/packages` to `/cache/nuget`, but never mounts `~/.nuget/NuGet/NuGet.Config` (nor Windows `%APPDATA%\NuGet\NuGet.Config`), breaking user/machine-level private feeds (`NU1101`; only repo-local `nuget.config` inside `/workspace` remains visible). Meanwhile, Windows users' warm caches live in `%USERPROFILE%\.nuget\packages` while WSL's cache starts empty, causing offline/`AirGappedMode` failures.

### H9 — HTTP 429 `insufficient_quota` / Billing Errors Retry 20 Times (6–8 Minutes) Instead of Failing Fast
- **Files:** [TransientHttpErrorRetryHandler.cs](../src/NightCodeForge.Core/Resilience/TransientHttpErrorRetryHandler.cs#L160-L213), [appsettings.json](../src/NightCodeForge.Web/appsettings.json#L29-L35)
- **Details:** Non-retryable body inspection only runs on HTTP 500/503. HTTP 429 is unconditionally retried up to `MaxRetries = 20` (jittered backoff up to `30s`, averaging ~6 min and ranging 4–8 min, or up to 30 min if `Retry-After` is honored), stalling tasks while broadcasting `"Inference endpoint unreachable"` on each retry before returning HTTP 429 on exhaustion.

### H10 — Host-Header Auth Bypass on `/hangfire` (and `v0.1` Trusted-LAN/Tailscale Scope Note)
- **Files:** [HangfireLocalRequestsOnlyAuthorizationFilter.cs](../src/NightCodeForge.Web/Services/HangfireLocalRequestsOnlyAuthorizationFilter.cs#L30-L32), [appsettings.json](../src/NightCodeForge.Web/appsettings.json#L47), [Program.cs](../src/NightCodeForge.Web/Program.cs#L401-L429), [HandoffEndpoints.cs](../src/NightCodeForge.Web/Endpoints/HandoffEndpoints.cs#L16-L34)
- **Details:**
  - **Bug (`v0.1` fix required):** `HangfireLocalRequestsOnlyAuthorizationFilter` allows any request with `Request.Host.Host` equal to `"localhost"` or `"127.0.0.1"` regardless of `RemoteIpAddress` (compounded by `"AllowedHosts": "*"`, enabling a trivial `Host: localhost` header bypass of the local-only restriction).
  - **By-design `v0.1` scope (deferred to `v0.2`):** `v0.1` intentionally assumes a trusted LAN / private Tailscale tailnet security boundary (full authentication/authorization arrives in `v0.2` via `12.43`). Web UI, `/hubs/orchestrator`, and `/api/handoff/bundles/{guid}` are intentionally unauthenticated inside that trusted boundary (and while random per-process GUIDs prevent bundle guessing, any user on the trusted network can trigger a fresh export on `/handoff`); the `v0.1` action is simply to state this boundary clearly in UI/docs so users do not expose NCF to untrusted networks.

### H11 — No Secret Redaction in `SessionTranscriptService`, `ConversationTurns`, or Agent Tool Outputs (`bash` / `read`)
- **Files:** [SessionTranscriptService.cs](../src/NightCodeForge.Agents/Transcripts/SessionTranscriptService.cs#L66-L351), [HandoffSecurityGuards.cs](../src/NightCodeForge.Infrastructure/Handoff/HandoffSecurityGuards.cs#L119-L178)
- **Details:** `GitCredentialRedactor` protects Git CLI and GitHub mirroring, but not agent `bash`/`read` outputs, `ConversationTurns` in SQLite, markdown transcripts (`docs/transcripts/`, steps at lines `193–253` and model calls at `260–351`), or SignalR deltas. `HandoffSecurityGuards.AssertZeroSecrets` only inspects archive filenames, not DB or transcript contents, so secrets inspected by an agent (`env`, `.env`, `dotnet user-secrets list`) persist in DB/transcripts and Handoff bundles.

### H12 — SignalR Disconnect Dead-End, Standby "Resume" Button Bug & Missing Gateway Warning on Home/Ideation
- **Files:** [MainLayout.razor](../src/NightCodeForge.Web/Components/Layout/MainLayout.razor#L24-L27), [layout.css](../src/NightCodeForge.Web/wwwroot/css/layout.css#L432-L457), [ActiveOperationsHero.razor](../src/NightCodeForge.Web/Components/Monitoring/ActiveOperationsHero.razor#L13-L48), [Home.razor](../src/NightCodeForge.Web/Components/Pages/Home.razor), [Ideation.razor](../src/NightCodeForge.Web/Components/Pages/Ideation.razor)
- **Details:**
  - `#components-reconnect-modal` has `pointer-events: none` and an infinite spinner with no Reload button on `.components-reconnect-failed`, while `.components-reconnect-rejected` has no CSS rule (stays hidden, leaving a dead UI).
  - `ActiveOperationsHero` does not check `IInstanceOwnershipStore.IsStandby` (unlike `TopNavBar.razor`), rendering an enabled `Resume Operations` button during Standby (though clicking it is still blocked server-side by `OperationsControlService` throwing `InstanceStandbyException` to show an error toast).
  - Neither `Home` nor `Ideation` proactively surfaces an offline LLM gateway or missing OpenAI API key banner before a user attempts inference.

### H13 — `README.md` & Architecture Documentation Drift
- **Files:** [README.md](../README.md#L46-L92) (and lines `111, 172`), [PLAN.md](PLAN.md#L37-L40) (`77`), [ARCHITECTURE.md](ARCHITECTURE.md#L8)
- **Details:**
  - `README.md` marks DevSkim & DiffGuard (`12.7`) as `Planned v0.2` (already implemented in `v0.1`), marks NightWatch as `Planned v0.2` (`PLAN.md` defers it to `v0.3+`), links to nonexistent `docs/LOCAL_LLM_OPTIMIZATIONS.md`, omits the Native AOT Installer / OOBE Wizard quickstart, and omits `v0.1` features (`/handoff`, `/diagnostics/shell`, `/files`, `/memory`).
  - `PLAN.md` and `ARCHITECTURE.md` still reference removed `PiRpc` (`PI.md`, which still exists on disk as a stale doc), `PLAN.md` links to nonexistent `docs/REFERENCES.md`, and `ARCHITECTURE.md` contains 43 hardcoded `file:///c:/Users/Julien/...` local machine URIs.

---

## 🟡 4. Medium Issues (Usability & Reliability Gaps)

1. **Forge Doctor fails `OllamaRouter Endpoint` for Cloud-only & remote-OllamaRouter users** — [ForgeDoctorService.cs](../src/NightCodeForge.Installer/Core/Services/ForgeDoctorService.cs#L60-L78) (`171-281`) unconditionally marks missing `http://localhost:11434/api/router/info` as `Fail` even when `ProviderType == "OpenAiCompatible"`, and [MaintenanceHubViewModel.cs](../src/NightCodeForge.Installer/ViewModels/MaintenanceHubViewModel.cs#L900-L904) hardcodes `http://localhost:11434` (breaking remote-OllamaRouter users too).
2. **Maintenance Hub "Upgrade All Components" installs OllamaRouter even when opted out** — [AllComponentUpgradeService.cs](../src/NightCodeForge.Installer/Core/Services/AllComponentUpgradeService.cs#L89-L91) (`130-153`) treats `!discovery.OllamaRouter.IsInstalled` as an available update.
3. **`install.ps1` mandates local Ollama unless `-SkipOllamaCheck` is passed** — [install.ps1](../install.ps1#L320-L355) exits with code `1` for cloud-only or remote-OllamaRouter users.
4. **`AirGappedMode` does not block outbound `OpenAiCompatible` endpoints, Tailscale Serve, or remote MCP servers** — [SecurityOptions.cs](../src/NightCodeForge.Core/Security/SecurityOptions.cs#L19-L23), [OpenAiCompatibleChatClientFactory.cs](../src/NightCodeForge.Agents/Inference/OpenAiCompatibleChatClientFactory.cs), [TailscaleServeHostedService.cs](../src/NightCodeForge.Web/Tailscale/TailscaleServeHostedService.cs), [McpClientManager.cs](../src/NightCodeForge.Agents/Mcp/McpClientManager.cs).
5. **SQLite per-connection PRAGMAs & Hangfire dropping `Default Timeout=30`** — [AppDbContext.cs](../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs#L632-L637) only applies `synchronous = NORMAL` and `busy_timeout = 30000` on startup's connection (no `DbConnectionInterceptor`, though `Microsoft.Data.Sqlite` `Default Timeout=30` still provides a 30s managed busy-retry loop); [HangfireConfigurationExtensions.cs](../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs#L50-L70) extracts `Data Source=...` only because `Hangfire.Storage.SQLite` uses `SQLite-net` (hardcoded `BusyTimeout = 10s`), so fixing Hangfire timeouts requires `UseSQLiteStorage(SQLiteDbConnectionFactory, ...)` rather than preserving `Default Timeout=30` in the path string.
6. **Hangfire processing servers still start in Handoff `Standby` mode** — [Program.cs](../src/NightCodeForge.Web/Program.cs#L216-L219) (`320-324`) skips Hangfire servers only in Showcase mode, not `Standby`; while `TaskOrchestrator` and GitHub sync jobs guard on `IsPaused`/`IsStandby`, [IdeationDraftPruningService.cs](../src/NightCodeForge.Infrastructure/BackgroundJobs/IdeationDraftPruningService.cs#L64-L152) (`ideation-draft-pruning`) has zero Standby/Paused checks and can delete expired Draft tasks and markdown files on a handed-off node.
7. **`OpenAiSessionUsageStore` is in-memory only** — [OpenAiSessionUsageStore.cs](../src/NightCodeForge.Core/Inference/OpenAiSessionUsageStore.cs#L19) loses pre-crash USD spend if the host crashes and resumes a stage in-place.
8. **`WslDirect` uses non-login `bash -c` and unsafe double-quoting for `workingDirectory`** — [WslExecutionEnvironment.cs](../src/NightCodeForge.Infrastructure/Execution/WslExecutionEnvironment.cs#L76-L98) (and non-Windows branch `127-131`) misses `~/.dotnet`/`~/.dotnet/tools`/`nvm` and breaks on paths containing `$`, `` ` ``, or `"`.
9. **User-installed `~/.dotnet` omitted in `RestrictedReadOnly` containers** — [ContainerMountAndDriftBuilder.cs](../src/NightCodeForge.Infrastructure/Execution/ContainerMountAndDriftBuilder.cs#L361-L371) (`1385-1397`, `1611-1616`) skips `isUserDotnetRoot` mount, `PATH` entry, and `DOTNET_ROOT` when `IsRestrictedReadOnly == true`, breaking `dotnet` and `csnav` in Ideation / Stage 0 Triage.
10. **`ncf init` runs `dotnet format --no-restore` on un-restored repos & appends `.editorconfig` `root = true` at EOF** — [InitCommand.cs](../src/NightCodeForge.Cli/Commands/InitCommand.cs#L148-L158) (logs warning on failure without failing exit code), [EditorConfigPreparer.cs](../src/NightCodeForge.Core/Services/EditorConfigPreparer.cs#L13-L16) can place `root = true` after existing `[sections]` and override existing C# rules with `[*]`.
11. **`ncf audit` fails on shell-compound `BuildCommand`/`TestCommand` & template workspaces fail Pillar 5** — [AuditCommand.cs](../src/NightCodeForge.Cli/Commands/AuditCommand.cs#L212-L295), [CliProcessHelper.cs](../src/NightCodeForge.Cli/Common/CliProcessHelper.cs#L7-L34), [WorkspaceHygieneWriter.cs](../src/NightCodeForge.Infrastructure/Templates/WorkspaceHygieneWriter.cs#L56-L84) (templates don't write `.nightcodeforge/config.json` or `.agents/skills/`).
12. **Hardcoded 120s timeout on `git clone` over WSL2 9p (`/mnt/c/...`)** — [GitMirrorSyncService.cs](../src/NightCodeForge.Infrastructure/Git/GitMirrorSyncService.cs#L288-L292) can time out on large `.NET` repositories (and fail silently via H6).
13. **UI State & Version Polish Bugs:**
    - Hardcoded `v1.0.0-rc` in [NavMenu.razor](../src/NightCodeForge.Web/Components/Layout/NavMenu.razor#L125).
    - [DevQueue.razor](../src/NightCodeForge.Web/Components/Pages/DevQueue.razor#L24) (`65, 76, 87, 96, 118`) hardcodes `WorkerCount = 1` / `Worker: 1` even when `MaxConcurrentTasks > 1`.
    - [OllamaRouterClusterMonitor.razor](../src/NightCodeForge.Web/Components/Monitoring/OllamaRouterClusterMonitor.razor#L96-L101) shows `"Checking cluster targets..."` forever when the `OllamaRouter` gateway is offline.
    - [Ideation.razor](../src/NightCodeForge.Web/Components/Pages/Ideation.razor#L195-L252) renders the full live chat pane and quick-prompt chips beneath `<WorkspaceEmptyStateHero />` when no workspace exists.
    - [Monitoring.razor](../src/NightCodeForge.Web/Components/Pages/Monitoring.razor#L122-L130) (`144-155`) swallows manual SignalR reconnect failures at `LogDebug` (`L144-155`) and calls `InvokeAsync(StateHasChanged)` without a `_disposed` guard (`L124, 129`).
14. **CSS / Markup Hygiene Drift:**
    - [TopNavBar.razor](../src/NightCodeForge.Web/Components/Layout/TopNavBar.razor#L120-L126) uses undefined Bootstrap classes (`bg-danger-subtle`, `border`, `border-danger-subtle`; `.badge`, `.text-danger`, `.ms-1` are defined in `components.css`) + static inline `style=`.
    - [Transcripts.razor](../src/NightCodeForge.Web/Components/Pages/Transcripts.razor#L98), [Backlog.razor](../src/NightCodeForge.Web/Components/Pages/Backlog.razor#L89), and [Inbox.razor](../src/NightCodeForge.Web/Components/Pages/Inbox.razor#L37) use undefined `.spinner-border` (invisible spinner).
    - [GitSync.razor](../src/NightCodeForge.Web/Components/Pages/GitSync.razor#L38) (`41, 62`) duplicates class tokens, and 482 inline `style="..."` attributes remain across Razor pages (passing [CssArchitectureGuardrailTests.cs](../tests/NightCodeForge.Web.Tests/CssArchitectureGuardrailTests.cs#L9) because `MaxInlineStyleAttributes = 782`).
15. **From-Scratch template provisioning leaves a partial directory on failure, breaking Wizard "Retry Provisioning"** — [WorkspaceTemplateService.cs](../src/NightCodeForge.Infrastructure/Templates/WorkspaceTemplateService.cs#L117-L170) (`589-616`) calls `Directory.CreateDirectory(fullTargetPath)` before CLI scaffolding without rollback on failure, so clicking **Retry Provisioning** fails `ValidateAndResolveTargetPath` (*"Target directory already exists and is not empty"*).

---

## 🟢 5. Low Issues (Minor Cleanup & Consistency)

1. **Wizard Step 3 hides WSL distribution selector for `ContainerSandbox`** — [WizardStep3Environment.razor](../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep3Environment.razor#L42-L83) only renders the WSL distro field for `WslDirect`, even though `ContainerSandbox` runs Docker inside WSL2 on Windows.
2. **`WorkspaceHygieneWriter` writes `docs/tasks/.gitkeep` inside a `.gitignore`d directory** — [WorkspaceHygieneWriter.cs](../src/NightCodeForge.Infrastructure/Templates/WorkspaceHygieneWriter.cs#L79).
3. **Unstyled / boilerplate fallback pages** — [NotFound.razor](../src/NightCodeForge.Web/Components/Pages/NotFound.razor#L6-L7) has bare `<h3>Not Found</h3>` with no home link; [Error.razor](../src/NightCodeForge.Web/Components/Pages/Error.razor#L16-L25) shows default `ASPNETCORE_ENVIRONMENT=Development` boilerplate.
4. **Bare `catch { }` blocks without logging** — [TopNavBar.razor](../src/NightCodeForge.Web/Components/Layout/TopNavBar.razor#L346), [ActiveOperationsHero.razor](../src/NightCodeForge.Web/Components/Monitoring/ActiveOperationsHero.razor#L328), and [OllamaChatClient.cs](../src/NightCodeForge.Agents/Inference/OllamaChatClient.cs#L203-L206).
5. **Sync-over-async in `OperationsControlService`** — [OperationsControlService.cs](../src/NightCodeForge.Core/Services/OperationsControlService.cs#L61) (`65, 79`) calls `.GetAwaiter().GetResult()` on async DB store methods.
6. **Speculative `"gemini-4-argon"` fallback** — [AgentProfile.cs](../src/NightCodeForge.Core/Domain/AgentProfile.cs#L297) defaults `ExpertHarnessId == "acp"` to `"gemini-4-argon"` when `ExpertModelId` is unset.
7. **Minor config / startup noise** — [OllamaRouterGatewayCard.razor](../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor#L1129-L1166) writes `AllowedModels` twice on save; [Program.cs](../src/NightCodeForge.Web/Program.cs#L409) logs `UseHttpsRedirection()` warning against HTTP-only `http://localhost:5270` production binding; [OllamaRouterRecommendationSyncService.cs](../src/NightCodeForge.Installer/Core/Services/OllamaRouterRecommendationSyncService.cs#L230-L241) reads `LlmProvider:Endpoint` without checking `ProviderType`.

---

## 🛠️ 6. Recommended Pre-Release Triage Order

| Priority Bucket | Action Items |
| :--- | :--- |
| **Must Fix Before `v0.1.0` Tag** | **C1** (warm `IOpenAiModelAllowlistCache` on startup even when `DefaultModelId` is set), **C2** (remove `"Qwen4-35B-A3B:latest"` from factory `appsettings.json` and `KnownDefaultModels.DefaultBaseline`), **C3** (disable or soft-fail DiffGuard LLM Judge when author models aren't configured), **C4** (suppress `temperature` for `o4`/`gpt-5` & wire `ChatOptions.Reasoning` gated on `SupportsReasoning`), **C6** (propagate chosen WSL distro + `safe.directory=*` + `-d` in `GetDefaultUserName`), **C7** (run `DevSkim`/`DiffGuard` natively on Windows for `BareHost` via a native process-launch path), **H10** (fix `/hangfire` `Host` header bypass; clearly document the `v0.1` trusted-LAN/Tailscale boundary until `v0.2` auth). |
| **Should Fix for Smooth Mainstream OOBE** | **C5** (explicitly preview/confirm or isolate host `.gitattributes`/`.editorconfig` onboarding edits, wire up `ConfigureCrossPlatformHygiene`, & guard `git index`), **H1** (poll Kestrel readiness before opening browser), **H2** (restart WSL distro after `systemd=true` & handle no-OOBE user), **H3** (provision or fail fast cleanly on missing Git for Windows / Port 5270 conflict), **H4** (`IOptionsMonitor` or restart banner + 1-click Restart button on Gateway edits), **H5–H9** (`~/.dotnet` login shell, surface mirror/Docker errors, NuGet config mount, 429 `insufficient_quota` fast-fail), **H11–H13** (secret redaction in transcripts, SignalR failed modal reload button, `README.md` accuracy), **M15** (roll back partial directory on failed template provisioning). |
| **Track for `v0.1.1` / `v0.2`** | **M1–M14** (Cloud-aware Forge Doctor & Upgrade All, `AirGappedMode` completeness, Hangfire Standby skip, persistent `OpenAiSessionUsageStore`, `ncf init`/`audit` polish, UI/CSS cleanup) and **L1–L7**. |
