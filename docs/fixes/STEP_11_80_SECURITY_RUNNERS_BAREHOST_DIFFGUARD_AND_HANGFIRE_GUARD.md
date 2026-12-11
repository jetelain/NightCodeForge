# 🛡️ Step 11.80: Security Runners (`BareHost`), DiffGuard Defaults & `/hangfire` Loopback Guard

> **Bug Fix & Security Hardening Step (Mainstream DiffGuard Defaults, Windows `BareHost` Support & Hangfire Auth Bypass Fix)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `C3`, `C7`, `H10`  
> *Target Release:* `v0.1.0` (Must Fix)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`README.md`](../../README.md), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Three release-blocking security/workflow issues affect mainstream `v0.1.0` users out of the box:
1. **`C3` — DiffGuard LLM Judge Enabled & Fail-Closed with Author-Personal Models:** `SecurityGuardrailOptions` defaults `Enabled = true`, `EnableLlmJudge = true`, `FailClosedOnError = true`, and `PreferredJudgeModels = ["jetelain/Flint", "jetelain/Gemma-4-26B-A4B"]`. Any mainstream user lacking those author-personal models gets `JudgeModelUnavailable = true`, downgrading every `MergeMode.Automatic` task to `ManualReviewRequired`.
2. **`C7` — Windows `BareHost` Security Runners Unconditionally Require WSL2:** `DevSkimSastRunner` and `DiffGuardCliRunner` set `useWsl = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)` regardless of `workspace.ExecutionMode`, breaking Stage 4 (`sast`) and Stage 6 (`security-guardrail`) on Windows `BareHost` setups even when native Windows `.NET`, `devskim`, and `diffguard` exist. Furthermore, their `useWsl == false` branches spawn `"bash"`, so native Windows execution requires a proper native Windows process-launch path.
3. **`H10` — `/hangfire` Host-Header Auth Bypass & `v0.1` Trust Boundary Notice:** `HangfireLocalRequestsOnlyAuthorizationFilter` authorizes any remote request carrying `Host: localhost` or `Host: 127.0.0.1` regardless of `RemoteIpAddress` (compounded by `"AllowedHosts": "*"`). Meanwhile, `v0.1` intentionally assumes a trusted LAN / private Tailscale tailnet boundary (full Web UI authentication arrives in `v0.2` via `12.43`), which must be clearly communicated so users do not expose NCF to untrusted networks.

---

## 2. Required Behaviors & Constraints

### 2.1 Mainstream DiffGuard LLM Judge Defaults (`C3`)
- **Affected Files:** [`SecuritySettings.cs`](../../src/NightCodeForge.Core/Security/SecuritySettings.cs), [`DiffGuardEndpointResolver.cs`](../../src/NightCodeForge.Infrastructure/Execution/DiffGuardEndpointResolver.cs), [`DiffGuardCliRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DiffGuardCliRunner.cs), [`SecurityPresentationHelper.cs`](../../src/NightCodeForge.Web/Services/SecurityPresentationHelper.cs), [`SecuritySettingsTab.razor`](../../src/NightCodeForge.Web/Components/Settings/SecuritySettingsTab.razor)
- **Requirements:**
  1. Remove all author-personal model identifiers (`"jetelain/Flint"`, `"jetelain/Gemma-4-26B-A4B"`) from `SecurityGuardrailOptions.PreferredJudgeModels` defaults (default to `[]`), `SecurityPresentationHelper` (`PresetFlintModelId`, `PresetGemma4ModelId`, `BuildJudgeModelSuggestions`), `SecuritySettingsTab.razor` quick-preset buttons / `"Auto (Preferred List)"` copy, and `DiffGuardCliRunner.CreateJudgeUnavailableFinding`.
  2. Default `SecurityGuardrailOptions.EnableLlmJudge` to `false` out-of-the-box while keeping deterministic DiffGuard checks (`Enabled = true`) active so `MergeMode.Automatic` works cleanly for both local OllamaRouter and Cloud users without custom judge models.
  3. Keep `EnableLlmJudge` easily opt-in via **Settings → Security** with an explicit judge model selector; when a user enables `EnableLlmJudge = true` and no explicit/preferred/catalog judge model is available, display a clear configuration warning in **Settings → Security** (keeping fail-closed behavior only when the user explicitly opted into the LLM Judge).

### 2.2 Native Windows Execution for `BareHost` in `DevSkimSastRunner` & `DiffGuardCliRunner` (`C7`)
- **Affected Files:** [`DevSkimSastRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DevSkimSastRunner.cs), [`DiffGuardCliRunner.cs`](../../src/NightCodeForge.Infrastructure/Execution/DiffGuardCliRunner.cs)
- **Requirements:**
  1. Compute `useWsl = isWindowsHost && request.Workspace.ExecutionMode != ExecutionMode.BareHost` in both runners (propagating `request.Workspace.WslDistribution` when `useWsl == true`). *Constructor Ceiling Constraint:* `DiffGuardCliRunner` is already at 10/10 constructor parameters per `AGENTS.md`; do **not** add new constructor parameters—pass `isWindowsHost` into `BuildProcessStartSpec` (or reuse `_isWindowsOverride`) to keep Windows `BareHost` spec construction testable on Linux/macOS.
  2. Replace the single `"bash"` assumption in `BuildProcessStartSpec` when `useWsl == false`: on Windows (`BareHost`), launch native Windows executables **directly** via `ProcessStartInfo` + `ArgumentList` (never `cmd.exe /c`, which corrupts globs like `**/*` and paths/branches with `&`/`%`/`^`). Because `CreateProcessW` resolves `FileName` using the parent process's `PATH` rather than `EnvironmentVariables["PATH"]`, resolve `FileName` directly to `%USERPROFILE%\.dotnet\tools\{tool}.exe` when present (falling back to `{tool}`) while also prepending `%USERPROFILE%\.dotnet\tools` to the inherited `PATH` in `EnvironmentVariables` (so child tools like `git` resolve and newly auto-installed global tools work in-process), and pass expanded `hostWorkingDirectory` (never raw `~/...`). Keep POSIX `bash -c` on Linux/macOS.
  3. Ensure on-demand `dotnet tool install -g` (when `AllowMissingTool` / auto-install triggers outside `AirGappedMode`) uses native Windows `dotnet` for `BareHost` and WSL `dotnet` (with [Step 11.79](STEP_11_79_WSL_DISTRO_PROPAGATION_GIT_AND_DOTNET_PATH.md) `~/.dotnet` bootstrap) for WSL modes.

### 2.3 Fix `/hangfire` Host-Header Bypass & Document `v0.1` Trusted-LAN/Tailscale Scope (`H10`)
- **Affected Files:** [`HangfireLocalRequestsOnlyAuthorizationFilter.cs`](../../src/NightCodeForge.Web/Services/HangfireLocalRequestsOnlyAuthorizationFilter.cs), [`TailscaleSettingsCard.razor`](../../src/NightCodeForge.Web/Components/Settings/TailscaleSettingsCard.razor), [`README.md`](../../README.md)
- **Requirements:**
  1. Remove the `Request.Host.Host` (`"localhost"` / `"127.0.0.1"`) check from `HangfireLocalRequestsOnlyAuthorizationFilter`. Authorize `/hangfire` **strictly** when `httpContext` is non-null, `httpContext.Connection.RemoteIpAddress` is non-null, and `IPAddress.IsLoopback(remoteIp)` is `true` (rejecting both `httpContext == null` and `RemoteIpAddress == null` in production).
  2. Add a clear, concise `v0.1` security-boundary notice in Tailscale settings UI (using CSS classes in `TailscaleSettingsCard.razor.css` with zero static inline `style="..."` per `AGENTS.md`) and `README.md` stating that `v0.1` assumes a trusted LAN / private Tailscale tailnet and must not be exposed to untrusted public networks until Web UI authentication ships in `v0.2` (`12.43`).

---

## 3. Non-Goals / Out of Scope

- Full Web UI / SignalR / Handoff authentication & session login (intentionally deferred to `v0.2` Step `12.43`).
- Fixing `~/.dotnet` `PATH` resolution inside WSL2 (covered in [Step 11.79](STEP_11_79_WSL_DISTRO_PROPAGATION_GIT_AND_DOTNET_PATH.md)).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Web.Tests`):**
   - `C3`: Verify default `SecurityGuardrailOptions` has `EnableLlmJudge == false` and empty `PreferredJudgeModels`, zero `jetelain/*` strings remain in `SecurityPresentationHelper`, `SecuritySettingsTab`, or `DiffGuardCliRunner`, and Stage 6 deterministic DiffGuard passes without downgrading `MergeMode.Automatic`.
   - `C7`: Verify `DevSkimSastRunner` and `DiffGuardCliRunner` set `useWsl == false` for `ExecutionMode.BareHost` on Windows, resolve `%USERPROFILE%\.dotnet\tools\*.exe` directly with `ArgumentList` (without `"bash"`, `wsl.exe`, or `cmd.exe /c`), and expand `hostWorkingDirectory`.
   - `H10`: Verify `HangfireLocalRequestsOnlyAuthorizationFilter` rejects non-loopback `RemoteIpAddress` (e.g., `100.64.0.10` or `192.168.1.50`) even when `Host: localhost` or `Host: 127.0.0.1` is sent, rejects `null` `httpContext` and `null` `RemoteIpAddress`, and allows `127.0.0.1` / `::1`.
2. **Regression Gate:** Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
