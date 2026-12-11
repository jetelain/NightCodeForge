# 🌐 Step 11.86: Cloud-Aware Doctor/Upgrade/`install.ps1` & Full `AirGappedMode` Enforcement

> **Bug Fix & Security Hardening Step (Cloud-Friendly Maintenance Tooling & Complete Air-Gap Isolation)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `M1`, `M2`, `M3`, `M4`, `L7` (Installer subset)  
> *Target Release:* `v0.1.1` / `v0.2`  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Proposed  
> *Target Projects:* [`src/NightCodeForge.Installer`](../../src/NightCodeForge.Installer), [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`install.ps1`](../../install.ps1), [`tests/NightCodeForge.Installer.Tests`](../../tests/NightCodeForge.Installer.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Installer/maintenance utilities currently assume every user runs a local `OllamaRouter` at `http://localhost:11434`, and `AirGappedMode` leaves three outbound network paths unguarded:
1. **`M1` — Forge Doctor Fails for Cloud-Only & Remote-OllamaRouter Users:** `ForgeDoctorService` unconditionally probes `http://localhost:11434/api/router/info` and marks it `Fail` even when `ProviderType == "OpenAiCompatible"`, while `MaintenanceHubViewModel` hardcodes `http://localhost:11434` (breaking remote-OllamaRouter users too).
2. **`M2` — "Upgrade All Components" Installs OllamaRouter When Opted Out:** `AllComponentUpgradeService` flags `!discovery.OllamaRouter.IsInstalled` as an available update and deploys OllamaRouter in both Maintenance Hub and headless CLI `upgrade`.
3. **`M3` — `install.ps1` Mandates Local Ollama:** Without `-SkipOllamaCheck`, `install.ps1` forcibly installs local Ollama and exits with code `1` on failure even for Cloud-only or remote-OllamaRouter setups.
4. **`M4` — Incomplete `AirGappedMode` Enforcement:** `SecurityOptions.AirGappedMode` disables web search, GitHub sync, and online `dotnet tool install`, but does not block outbound `OpenAiCompatible` cloud endpoints, `TailscaleServeHostedService`, or remote MCP server URLs forwarded to external ACP agents.
5. **`L7` (Installer subset) — `ProviderType`-Blind Recommendation Sync:** `OllamaRouterRecommendationSyncService.ResolveEffectiveBaseUrl` reads `LlmProvider:Endpoint` without checking `LlmProvider:ProviderType`.

---

## 2. Required Behaviors & Constraints

### 2.1 Provider-Aware Forge Doctor, Upgrade All & `install.ps1` (`M1`, `M2`, `M3`, `L7` [Installer])
- **Affected Files:** [`ForgeDoctorService.cs`](../../src/NightCodeForge.Installer/Core/Services/ForgeDoctorService.cs), [`InstallerModels.cs`](../../src/NightCodeForge.Installer/Core/Models/InstallerModels.cs), [`MaintenanceHubViewModel.cs`](../../src/NightCodeForge.Installer/ViewModels/MaintenanceHubViewModel.cs), [`AllComponentUpgradeService.cs`](../../src/NightCodeForge.Installer/Core/Services/AllComponentUpgradeService.cs), [`IAllComponentUpgradeService.cs`](../../src/NightCodeForge.Installer/Core/Services/IAllComponentUpgradeService.cs), [`InstallerCliParser.cs`](../../src/NightCodeForge.Installer/Cli/InstallerCliParser.cs), [`InstallerCliRunner.cs`](../../src/NightCodeForge.Installer/Cli/InstallerCliRunner.cs), [`OllamaRouterRecommendationSyncService.cs`](../../src/NightCodeForge.Installer/Core/Services/OllamaRouterRecommendationSyncService.cs), [`install.ps1`](../../install.ps1)
- **Requirements:**
  1. **`M1`:** Read `config/config.json` (`LlmProvider:ProviderType` and `LlmProvider:Endpoint`) in `ForgeDoctorService` and across all hardcoded `DefaultOllamaRouterEndpoint` call sites in `MaintenanceHubViewModel` (Forge Doctor, OllamaRouter Wizard, and Recommendation Sync).
     - When `ProviderType == "OpenAiCompatible"`, report local OllamaRouter as not applicable (`DoctorCheckStatus.Pass` with explicit N/A summary like `CheckWsl2`, or add `DoctorCheckStatus.Skipped` alongside UI badge bindings—without returning `Fail`).
     - When `ProviderType == "OllamaRouter"`, probe the configured `LlmProvider:Endpoint` (`/api/router/info`); when `ProviderType == "Ollama"` (standalone), probe `/api/tags` or `/api/version` rather than `/api/router/info` (which returns 404 on standalone Ollama).
  2. **`M2`:** Update `AllComponentUpgradeService` (`CheckAvailableUpdatesAsync` and `UpgradeAllAsync`, ensuring `UpgradeAllAsync` inspects `_installationDetector.Detect(...)`) and `MaintenanceHubViewModel.BuildUpgradeSummary` so OllamaRouter is only treated as updatable/installed when `discovery.OllamaRouter.IsInstalled` is already `true` or the user explicitly opts in via Maintenance Hub / CLI flag (`--include-ollamarouter` across `InstallerCliParser`, `InstallerCliRunner`, and `IAllComponentUpgradeService`).
  3. **`M3`:** Update `install.ps1` so local Ollama installation is optional (controlled by explicit provider selection or non-fatal warning when omitted, while preserving backward-compatible `-SkipOllamaCheck` support) rather than exiting with code `1` for Cloud-only or remote-OllamaRouter users.
  4. **`L7` (Installer):** In `OllamaRouterRecommendationSyncService.ResolveEffectiveBaseUrl`, verify `LlmProvider:ProviderType == "OllamaRouter"` before treating `LlmProvider:Endpoint` as an OllamaRouter base URL.

### 2.2 Complete `AirGappedMode` Network Guardrails (`M4`)
- **Affected Files:** [`SecurityOptions.cs`](../../src/NightCodeForge.Core/Security/SecurityOptions.cs), [`OpenAiEndpointProbeService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiEndpointProbeService.cs), [`OpenAiCompatibleModelCatalogService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleModelCatalogService.cs), [`OpenAiCompatibleChatClientFactory.cs`](../../src/NightCodeForge.Agents/Inference/OpenAiCompatibleChatClientFactory.cs), [`TailscaleServeHostedService.cs`](../../src/NightCodeForge.Web/Tailscale/TailscaleServeHostedService.cs), [`McpClientManager.cs`](../../src/NightCodeForge.Agents/Mcp/McpClientManager.cs)
- **Requirements:**
  1. **Outbound `OpenAiCompatible` Blocking:** When `SecurityOptions.AirGappedMode == true`, block non-loopback `OpenAiCompatible` endpoints centrally in **both** `OpenAiEndpointProbeService` (covering Settings → Gateway "Test Connection" and catalog probing) and `OpenAiCompatibleChatClientFactory` (placed on `OpenAiChatClientDependencies` because the factory is at 9/10 constructor parameters per `AGENTS.md`) with an explicit `SecurityException` / domain air-gap error (allowing only explicit loopback endpoints such as `localhost`, `127.0.0.1`, `::1`). Update `OpenAiCompatibleModelCatalogService` to **rethrow** air-gap `SecurityException` rather than swallowing it into a generic warning.
  2. **Tailscale Serve Blocking:** Inject `IOptionsMonitor<SecurityOptions>` into `TailscaleServeHostedService` (7 → 8 constructor parameters). When `AirGappedMode == true`, refuse to enable or maintain `tailscale serve` exposure (tearing down active routes immediately on runtime `AirGappedMode` enablement and guarding `HandleOwnershipChangedAsync` so leaving Standby cannot reactivate Tailscale under `AirGappedMode`) and log the air-gap policy enforcement.
  3. **Remote MCP Server Filtering:** *Constructor Ceiling Constraint:* `AcpAgentHarness` is already at 10/10 constructor parameters per `AGENTS.md`—enforce MCP air-gap filtering inside `McpClientManager` (injecting `IOptions<SecurityOptions>` and `ILogger<McpClientManager>`, and replacing its bare `catch` block). When `AirGappedMode == true`, exclude remote HTTP/SSE MCP server URLs with a clear warning log (explicitly permitting local stdio `command` MCP servers and clarifying loopback-only URL handling consistently).

---

## 3. Non-Goals / Out of Scope

- Replacing `dotnet tool install` in `AirGappedMode` with offline bundle distribution (handled by existing air-gapped installer bundle flows).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Installer.Tests`, `NightCodeForge.Agents.Tests`, `NightCodeForge.Web.Tests`):**
   - `M1`: Verify `ForgeDoctorService` does not return `Fail` on `OpenAiCompatible` configurations, probes custom non-localhost `OllamaRouter` endpoints, probes `/api/tags` (not `/api/router/info`) for standalone `Ollama`, and `MaintenanceHubViewModel` passes configured endpoints instead of hardcoded `localhost:11434`.
   - `M2`: Verify `AllComponentUpgradeService` (`CheckAvailableUpdatesAsync` and `UpgradeAllAsync`) skips OllamaRouter when `!discovery.OllamaRouter.IsInstalled` unless explicitly opted in.
   - `M4`: Verify `AirGappedMode == true` blocks external `OpenAiCompatible` endpoints in `OpenAiEndpointProbeService`, `OpenAiCompatibleModelCatalogService` (rethrows `SecurityException`), and `OpenAiCompatibleChatClientFactory` (while allowing loopback), prevents and tears down `TailscaleServeHostedService` (including across Standby transitions), and filters remote HTTP/SSE MCP URLs in `McpClientManager` while allowing local stdio MCP servers.
   - `L7`: Verify `OllamaRouterRecommendationSyncService` ignores `LlmProvider:Endpoint` when `ProviderType != "OllamaRouter"`.
2. **Regression Gate:** Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
