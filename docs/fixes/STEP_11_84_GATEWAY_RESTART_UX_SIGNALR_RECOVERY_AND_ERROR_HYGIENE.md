# 🔄 Step 11.84: Gateway Restart UX, SignalR Recovery & Error/Startup Hygiene

> **Bug Fix & Web UX Resiliency Step (Gateway Restart Banner/Action, SignalR Recovery Modal, Standby Guards & Code Hygiene)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `H4`, `H12`, `L4`, `L5`, `L7` (Web subset)  
> *Target Release:* `v0.1.0` (OOBE Readiness)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Web UI runtime changes, disconnect handling, and core/UI error handling exhibit confusing dead-ends and silent inconsistencies:
1. **`H4` — Stale Gateway Config Without Restart Warning or Restart Button:** Chat client factories, Gateway/Catalog services, and `OllamaRouterGatewayCard.razor` inject `IOptions<LlmProviderOptions>` (startup snapshot), and `HostConfigurationSources` registers no `FileSystemWatcher` if `config/config.json` did not exist at startup. Editing Endpoint URL, `OrganizationId`, `DefaultModelId`, `CoderModelId`, `ArchitectModelId`, or `AllowedModels` without changing `ProviderType` shows a green success toast with no restart warning, yet inference silently keeps using the old config. Even when restart *is* flagged, the card lacks a 1-click **Restart Now** button despite `LauncherSupervisor` supporting `ExitCodeRestartRequested = 75` via `IHandoffHostRestartService`.
2. **`H12` — SignalR Disconnect Dead-End, Standby Resume Button & Missing Offline Warnings:**
   - `#components-reconnect-modal` has `pointer-events: none` with no Reload button on `.components-reconnect-failed`, and `.components-reconnect-rejected` has no CSS rule (leaving a dead UI).
   - `ActiveOperationsHero` omits the `IInstanceOwnershipStore.IsStandby` guard (rendering an enabled `Resume Operations` button during Standby).
   - Neither `Home.razor` nor `Ideation.razor` proactively warns the user when the LLM gateway is offline or an OpenAI API key is missing before attempting inference.
3. **`L4` — Bare `catch { }` Blocks Without Logging:** `TopNavBar.razor`, `ActiveOperationsHero.razor`, `OllamaChatClient.cs` (plus `WorkspaceProvisioningService.cs` / `AuditCommand.cs`) contain bare `catch` blocks violating `AGENTS.md`.
4. **`L5` — Sync-Over-Async in `OperationsControlService`:** `OperationsControlService` calls `.GetAwaiter().GetResult()` on async `IOperationsStateStore` methods.
5. **`L7` (Web subset) — Duplicate Config Write & HTTPS Redirect Warning:** `OllamaRouterGatewayCard.razor` saves `AllowedModels` twice on save, and `Program.cs` unconditionally calls `app.UseHttpsRedirection()` against an HTTP-only `http://localhost:5270` binding.

---

## 2. Required Behaviors & Constraints

### 2.1 Accurate Gateway Restart Warning & 1-Click Restart (`H4`)
- **Affected Files:** [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor), [`HostConfigurationSources.cs`](../../src/NightCodeForge.Infrastructure/Configuration/HostConfigurationSources.cs), [`HandoffHostRestartService.cs`](../../src/NightCodeForge.Web/Services/HandoffHostRestartService.cs)
- **Requirements:**
  1. Register `config/config.json` with `Optional = true, ReloadOnChange = reloadOnChange` in `HostConfigurationSources` even when the file does not yet exist at startup (preserving `UserConfigLoadStatus.Absent` return status and respecting callers that pass `reloadOnChange: false`, such as CLI tools).
  2. In `OllamaRouterGatewayCard.razor`, detect **any** runtime-affecting change (`Endpoint`, `OrganizationId`, `DefaultModelId`, `CoderModelId`, `ArchitectModelId`, `AllowedModels`, `ProviderType`, `MaxConcurrentTasks`—including writes performed by `SyncRecommendedModelsAsync`), display the restart-required banner/toast rather than a misleading all-clear success toast, and provide a **1-click "Restart Now"** button **strictly guarded on `IHandoffHostRestartService.IsSupervisedByLauncher`** (because calling `RequestRestartSwap()` standalone terminates the host without restarting it; display clear manual restart instructions when running standalone).

### 2.2 SignalR Reconnect Modal Recovery, Standby Hero Guard & Offline Gateway Banner (`H12`)
- **Affected Files:** [`MainLayout.razor`](../../src/NightCodeForge.Web/Components/Layout/MainLayout.razor), [`layout.css`](../../src/NightCodeForge.Web/wwwroot/css/layout.css), [`ActiveOperationsHero.razor`](../../src/NightCodeForge.Web/Components/Monitoring/ActiveOperationsHero.razor), [`Home.razor`](../../src/NightCodeForge.Web/Components/Pages/Home.razor), [`Ideation.razor`](../../src/NightCodeForge.Web/Components/Pages/Ideation.razor), [`OpenAiCompatibleGatewayService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleGatewayService.cs)
- **Requirements:**
  1. Update `#components-reconnect-modal` (`MainLayout.razor` + `layout.css`) so `.components-reconnect-failed` and `.components-reconnect-rejected` are both visible (`display: flex/block`), interactive (`pointer-events: auto`), and render a working **Reload Page** button/action (using CSS classes in `layout.css`, zero static inline `style="..."` per `AGENTS.md`).
  2. Inject `IInstanceOwnershipStore` into `ActiveOperationsHero.razor` and disable/hide the `Resume Operations` control when `IsStandby` is `true` (matching `TopNavBar.razor`'s `"Standby (Locked)"` UX).
  3. Surface a concise, non-blocking warning banner (styled via CSS classes, linking to `/settings`) on `Home.razor` and `Ideation.razor` when the active LLM provider gateway is unreachable or required API credentials are missing. Note that `OpenAiCompatibleGatewayService.GetGatewayStatusAsync()` is currently a hardcoded stub returning `IsConnected: true`: detect `OpenAiCompatible` unconfigured/offline states without blocking page navigation on slow HTTP probes (e.g., checking missing API key on non-loopback endpoints via `IApiKeySettingsUiService` and empty `IOpenAiModelAllowlistCache` when no manual `AllowedModels` are configured).

### 2.3 Eliminate Bare `catch` Blocks, Sync-Over-Async & Startup/Config Noise (`L4`, `L5`, `L7` [Web])
- **Affected Files:** [`TopNavBar.razor`](../../src/NightCodeForge.Web/Components/Layout/TopNavBar.razor), [`ActiveOperationsHero.razor`](../../src/NightCodeForge.Web/Components/Monitoring/ActiveOperationsHero.razor), [`OllamaChatClient.cs`](../../src/NightCodeForge.Agents/Inference/OllamaChatClient.cs), [`WorkspaceProvisioningService.cs`](../../src/NightCodeForge.Web/Services/WorkspaceProvisioningService.cs), [`AuditCommand.cs`](../../src/NightCodeForge.Cli/Commands/AuditCommand.cs), [`McpClientManager.cs`](../../src/NightCodeForge.Agents/Mcp/McpClientManager.cs), [`OperationsControlService.cs`](../../src/NightCodeForge.Core/Services/OperationsControlService.cs), [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor), [`Program.cs`](../../src/NightCodeForge.Web/Program.cs)
- **Requirements:**
  1. **`L4`:** Replace all bare `catch { }` blocks in `TopNavBar.razor`, `ActiveOperationsHero.razor`, `OllamaChatClient.cs`, `WorkspaceProvisioningService.cs` (5 bare catches, including 2 in static helpers), `AuditCommand.cs`, and `McpClientManager.cs` with specific exception handling (`OperationCanceledException` / `ObjectDisposedException` / `JSDisconnectedException` / `IOException` / `UnauthorizedAccessException` / `Exception ex`) and structured logging where unexpected.
  2. **`L5`:** Remove `.GetAwaiter().GetResult()` calls from `OperationsControlService` constructor and event handler. **Do not** defer initialization to an `IHostedService` (because `StartupRecoveryService.ReconcileWorkspacesAsync()` reads `OperationsControlService.IsPaused` in `Program.cs` *before* `app.Run()`): add an async `InitializeAsync()` method on `IOperationsControlService` and `await` it in `Program.cs` immediately after `EnsureDatabaseCreatedAndWalAsync()` (matching `LoadFlagsAsync()` / `LoadSettingsAsync()`). In `OnOwnershipChanged`, update `_isPaused = true` and notify subscribers synchronously before persisting asynchronously with error logging so no race window opens on Standby transitions.
  3. **`L7` (Web):** Remove the redundant second `SaveAllowedModelsAsync` call in `OllamaRouterGatewayCard.razor` (updating corresponding test expectations), and invoke `app.UseHttpsRedirection()` in `Program.cs` only when an explicit HTTPS endpoint/port is configured (`ASPNETCORE_URLS`, `Urls`, `Kestrel:Endpoints`, `ASPNETCORE_HTTPS_PORT`, `https_port`), preserving local HTTPS dev profiles while eliminating warnings on HTTP-only `http://localhost:5270` and redirect loops behind Tailscale TLS termination.

---

## 3. Non-Goals / Out of Scope

- Full hot-swap of `IChatClient` factories without restarting the host (deferred to `v0.2` Step `12.49A`).
- `OllamaRouterRecommendationSyncService` `ProviderType` check (covered in [Step 11.86](STEP_11_86_CLOUD_AWARE_DOCTOR_UPGRADE_AND_AIRGAP_ENFORCEMENT.md)).

---

## 4. Verification & Acceptance Criteria

1. **Unit, Component & Guardrail Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Web.Tests`):**
   - [x] `H4`: bUnit test verifying `OllamaRouterGatewayCard` flags restart-required and enables **Restart Now** (only when `IsSupervisedByLauncher == true`, showing manual guidance when standalone) when `Endpoint`, `DefaultModelId`, `OrganizationId`, or `SyncRecommendedModelsAsync` changes without changing `ProviderType`; verify `HostConfigurationSources` preserves `UserConfigLoadStatus.Absent`.
   - [x] `H12`: Verify `ActiveOperationsHero` disables Resume in Standby; verify `Home` and `Ideation` render a gateway/API-key warning banner when offline/unconfigured (including `OpenAiCompatible` missing key / empty allowlist); verify `layout.css` styles `.components-reconnect-rejected` and enables `pointer-events: auto` on failed/rejected states.
   - [x] `L4`/`L5`/`L7`: Verify zero bare `catch` blocks in targeted files, `OperationsControlService.InitializeAsync()` runs before `StartupRecoveryService` without blocking, single write on Gateway save, and no `Failed to determine the https port for redirect` warning on default HTTP launch.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
