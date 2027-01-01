# 🔗 Step 12.76: Control-Plane GitHub Workspace Linking & Multi-Solution Onboarding CLI

> **Feature Implementation Step (GitHub Linking API/CLI Parity & Multi-Solution `ncf init` Ergonomics)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Target Release:* `v0.2` (Wave 8 — Multi-Repository Onboarding, Submodules & Sandbox Verification)  
> *Prerequisite Steps:* [Step 12.11A: GitHub Client, Device Auth & Settings](../archive/phase-12/STEP_12_11A_GITHUB_CLIENT_DEVICE_AUTH_AND_SETTINGS.md) | [Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI](../archive/phase-12/STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md) | [Step 12.68E: Overwatch Control Plane, Live Runtime Ops & Night Watch Contract](../archive/phase-12/STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md)  
> *Companion Steps:* [Step 12.74: Git Submodule Support in Ext4 Mirror & Worktrees](STEP_12_74_GIT_SUBMODULE_SUPPORT_IN_MIRROR_AND_WORKTREES.md) | [Step 12.75: Workspace Sandbox Build & Test Verification](STEP_12_75_WORKSPACE_SANDBOX_BUILD_AND_TEST_VERIFICATION.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Onboarding multiple GitHub-linked repositories currently has two ergonomic gaps:
1. **No Control-Plane API or CLI for GitHub Workspace Linking:** [`ControlPlaneSettingsService.cs`](../../src/NightCodeForge.Web/Services/ControlPlaneSettingsService.cs) only exposes `profiles`, `security`, and `sandbox` at workspace scope, and [`WorkspaceCommand.cs`](../../src/NightCodeForge.Cli/Commands/WorkspaceCommand.cs) / [`ControlPlaneWorkspaceService.cs`](../../src/NightCodeForge.Web/Services/ControlPlaneWorkspaceService.cs) have no flags for binding a workspace to GitHub (`owner/repo`, PR Delivery, Issue Triage, Task Mirroring) or cross-platform hygiene / Playwright container capabilities. Every onboarded repository therefore requires repetitive manual Web UI configuration.
2. **Manual Config Edits for Multi-Solution & Zero-Test Repos:** [`InitCommand.cs`](../../src/NightCodeForge.Cli/Commands/InitCommand.cs) warns when multiple `.sln`/`.csproj` files exist (for example, Linux CI solution vs Windows WPF/MSIX solution) but offers no `--solution` / `--allow-no-tests` flag to generate an exact `.nightcodeforge/config.json` in one command.

This step delivers full API/CLI parity for workspace GitHub linking and deterministic multi-solution `ncf init` onboarding.

---

## 2. Required Behaviors & Constraints

### 2.1 Control-Plane GitHub Settings, Status & Probe API
- **Affected Files:**
  [`ControlPlaneSettingsService.cs`](../../src/NightCodeForge.Web/Services/ControlPlaneSettingsService.cs),
  [`ControlPlaneExtendedEndpoints.cs`](../../src/NightCodeForge.Web/Endpoints/ControlPlaneExtendedEndpoints.cs),
  [`ControlPlaneStep1268CDtos.cs`](../../src/NightCodeForge.Web/Endpoints/ControlPlaneStep1268CDtos.cs),
  [`ControlPlaneWorkspaceService.cs`](../../src/NightCodeForge.Web/Services/ControlPlaneWorkspaceService.cs),
  [`GitHubSettingsUiService.cs`](../../src/NightCodeForge.Web/Services/GitHubSettingsUiService.cs),
  [`GitHubIntegrationSettings.cs`](../../src/NightCodeForge.Core/Domain/GitHubIntegrationSettings.cs).
- **Requirements:**
  1. **Workspace `github` Settings Section:** Add `"github"` to `ControlPlaneSettingsSections.WorkspaceSections`:
     - `GET /api/v1/workspaces/{id}/settings/github` (`.RequireAuthorization(AuthPolicyNames.ControlPlaneRead)`, **Standby-safe**): returns non-secret `GitHubIntegrationSettings` fields (never tokens).
     - `PATCH /api/v1/workspaces/{id}/settings/github` (`.RequireAuthorization(AuthPolicyNames.ControlPlaneAdmin)`, **Standby `409` guard** on `adminMutatingGroup`): reuses the validation and persistence semantics of `GitHubSettingsUiService` (trimming strings, preserving `TriagedIssueNumbers` watermark when the repository owner/name is unchanged and clearing it when switched, validating `PollingIntervalMinutes` in `1..1440`, requiring non-empty `repositoryOwner` and `repositoryName` when `enabled: true`, and synchronizing Hangfire recurring jobs via `GitHubIssueSyncService` and `GitHubTaskMirrorService`).
  2. **Constructor Parameter Ceiling Guard (`AGENTS.md`):** `ControlPlaneSettingsService` is already at **9 of 10** constructor parameters. Route GitHub settings through a cohesive facade (matching `ControlPlaneSecuritySettingsFacade`) or a dedicated service rather than exceeding 10 constructor parameters.
  3. **GitHub Connection Status Endpoint:** Add `GET /api/v1/github/status` (`.RequireAuthorization(AuthPolicyNames.ControlPlaneRead)`, **Standby-safe**) returning `{ "isConnected", "authenticatedUserLogin", "errorMessage" }` (strictly secret-free).
  4. **Workspace GitHub Access Probe Endpoint:** Add `POST /api/v1/workspaces/{id}/github/test` (`.RequireAuthorization(AuthPolicyNames.ControlPlaneAdmin)`, **Standby-safe** on `adminReadOnlyGroup`, matching `POST /api/v1/workspaces/probe`) verifying access to the workspace's configured `repositoryOwner`/`repositoryName` via `IGitHubClientService` and returning `{ "success", "repositoryFullName", "hasPushAccess", "hasAdminAccess", "errorMessage" }`. Fail cleanly when GitHub settings are incomplete.
  5. **Probe `originRemoteUrl` Exposure:** Extend `RepositoryProbeResult` and `ControlPlaneWorkspaceProbeResponse` to expose `originRemoteUrl` (or named remotes) alongside `RemoteUrls` so HTTP-only `ncf workspace add --github auto` reliably identifies the `origin` remote even when multiple remotes (e.g., `origin` and `upstream`) exist.
  6. **Single-Call Workspace Provisioning Parity (`POST /api/v1/workspaces`):** Extend `ControlPlaneCreateWorkspaceRequest` with optional:
     - `gitHub` settings payload — **validate before calling `ProvisionWorkspaceAsync`** (fail fast `400` without creating an orphan workspace or mirror), and synchronize Hangfire recurring jobs (`GitHubIssueSyncService` / `GitHubTaskMirrorService`) from `ControlPlaneWorkspaceService` (currently **4/10** constructor parameters) via the shared GitHub settings facade/service when `enabled: true` (keeping `WorkspaceProvisioningService` at `9/10`), and
     - container capability overrides (`includePlaywrightDeps`, `includeAndroidSdk`, `dotnetWorkloads`) alongside the existing `configureCrossPlatformHygiene` flag (`WorkspaceCreationModel` and `WorkspaceProvisioningService` already accept and persist these fields).

### 2.2 `ncf` CLI Workspace GitHub & Config Commands
- **Affected Files:**
  [`WorkspaceCommand.cs`](../../src/NightCodeForge.Cli/Commands/WorkspaceCommand.cs),
  `src/NightCodeForge.Cli/Commands/ConfigCommand*.cs`,
  `src/NightCodeForge.Cli/ControlPlane/*`.
- **Requirements:**
  1. **Extend `ncf workspace add <path>`:**
     - `--github <owner/repo|auto>`: parses an explicit `owner/repo` pair or, when set to `auto`, parses GitHub `owner/repo` from the probed `origin` remote URL (supporting both HTTPS `https://github.com/owner/repo(.git)` and SSH `git@github.com:owner/repo(.git)` formats; fail fast with exit `2` if no GitHub remote can be parsed).
     - `--pr-delivery`, `--pr-draft`, `--issue-triage`, `--issue-scope <assigned-or-unassigned|assigned-only|all>` (mapped explicitly to `GitHubIssueTriageScope`: `AssignedToMeOrUnassigned`, `AssignedToMeOnly`, `AllOpenIssues`), `--issue-label <label>`, `--task-mirroring`.
     - `--configure-hygiene` (maps to `configureCrossPlatformHygiene: true`) and `--playwright-deps` (maps to `includePlaywrightDeps: true`).
  2. **Add `ncf workspace github-test [<id|name>] [--json]`:** Calls `POST /api/v1/workspaces/{id}/github/test` (exit `0` on success with push access, exit `3` when probe fails or push access is missing, exit `2` on usage/ambiguity error, exit `1` on transport/API error).
  3. **Extend `ncf config show|set` & Declarative Manifests:** Support `github` at workspace scope (`ncf config show github --workspace <id|name>`, `ncf config set github ... --workspace <id|name>`) and include non-secret per-workspace `gitHub` settings in `ncf config export` and `ncf config apply` (never exporting OAuth tokens). On export, omit runtime `triagedIssueNumbers` watermarks and skip unconfigured default disabled `github` blocks so manifests stay clean and applying never wipes existing watermarks.

### 2.3 Multi-Solution & Zero-Test Ergonomics in `ncf init` and `ncf audit`
- **Affected Files:**
  [`Program.cs`](../../src/NightCodeForge.Cli/Program.cs),
  [`InitCommand.cs`](../../src/NightCodeForge.Cli/Commands/InitCommand.cs),
  [`ConfigBootstrapper.cs`](../../src/NightCodeForge.Core/Services/ConfigBootstrapper.cs),
  [`AuditCommand.cs`](../../src/NightCodeForge.Cli/Commands/AuditCommand.cs),
  [`CodeStack.cs`](../../src/NightCodeForge.Core/Domain/CodeStack.cs).
- **Requirements:**
  1. **`ncf init --solution <relative-path>` (alias `--target <relative-path>`):**
     - Parse flags in `Program.ParseInitOptions`, validate that the specified target (`.slnx`, `.sln`, `.csproj`, or `.fsproj`) exists inside the repository root, and reject path traversal (`..`) or external absolute paths with exit code `2`.
     - In `ConfigBootstrapper`, persist explicit `buildCommand`, `testCommand`, `formatCommand`, and `coverageCommand` targeting that file in `.nightcodeforge/config.json` — **overwriting** any pre-existing values when `--solution`/`--target` is explicitly supplied (do not silently keep stale values via `??=`).
  2. **`ncf init --allow-no-tests`:**
     - Persist `"allowNoTests": true` in `.nightcodeforge/config.json` (overwriting any previous value when explicitly passed) for repositories onboarded ahead of their baseline test project. Ensure `ConfigBootstrapper` serializes `CoverageCommand` and `AllowNoTests` when explicitly configured.
  3. **Actionable `ncf audit` Guidance:** In Pillar 4 (`Isolation Readiness`), when Windows-only TFMs (`net*-windows`, `UseWPF`, `UseWindowsForms`) are detected in a repository that also has multiple solutions, explicitly suggest `ncf init --solution <linux-solution>` to isolate Linux container builds.

### 2.4 Embedded `ncf-operator` Skill Update
- Update [`skills/ncf-operator/SKILL.md`](../../skills/ncf-operator/SKILL.md) (embedded into `NightCodeForge.Core`) and bump its `version` from `2` to `3` to document `ncf workspace verify` ([Step 12.75](STEP_12_75_WORKSPACE_SANDBOX_BUILD_AND_TEST_VERIFICATION.md)), `ncf workspace add --github`, `ncf workspace github-test`, `ncf config show|set github --workspace`, and `ncf init --solution` / `--allow-no-tests`.

---

## 3. Deliverables & Definition of Done (DoD)

- [ ] `GET/PATCH /api/v1/workspaces/{id}/settings/github`, `GET /api/v1/github/status`, and `POST /api/v1/workspaces/{id}/github/test` implemented with declarative `AuthPolicyNames` policies (`GET` and read-only `github/test` Standby-safe; `PATCH` and `POST /api/v1/workspaces` Standby `409`), Hangfire recurring job synchronization, and watermark preservation/reset semantics.
- [ ] `ControlPlaneSettingsService` and `WorkspaceProvisioningService` remain `<= 10` constructor parameters with zero optional parameters (`ConstructorParameterCeilingTests` green).
- [ ] `RepositoryProbeResult` and `ControlPlaneWorkspaceProbeResponse` expose `originRemoteUrl` (or named remotes) for unambiguous `--github auto` detection.
- [ ] `POST /api/v1/workspaces` validates optional `gitHub` settings before `ProvisionWorkspaceAsync`, syncs Hangfire recurring jobs from `ControlPlaneWorkspaceService`, and supports container capability overrides (`includePlaywrightDeps`, `includeAndroidSdk`, `dotnetWorkloads`).
- [ ] `ncf workspace add` supports `--github <owner/repo|auto>`, `--pr-delivery`, `--pr-draft`, `--issue-triage`, `--issue-scope`, `--issue-label`, `--task-mirroring`, `--configure-hygiene`, and `--playwright-deps`; `ncf workspace github-test` and `ncf config show|set github --workspace` implemented over HTTP with source-generated JSON DTOs.
- [ ] `ncf config export|apply` includes non-secret per-workspace `gitHub` configuration without exporting tokens or `triagedIssueNumbers` watermarks (and omits unconfigured default disabled `github` blocks).
- [ ] `ncf init` parses and supports `--solution` / `--target` (with traversal validation and explicit overwrite semantics in `ConfigBootstrapper`) and `--allow-no-tests`, and `ncf audit` suggests `ncf init --solution <linux-solution>` for multi-solution repos with Windows-only TFMs.
- [ ] [`skills/ncf-operator/SKILL.md`](../../skills/ncf-operator/SKILL.md) updated (bumped `version: 2` → `3`) with the new commands.
- [ ] Unit, API integration (`401`/`403`/`409`/`400`/`200`/`201`), and CLI tests cover HTTPS/SSH GitHub remote parsing, invalid remote rejection, watermark preservation/reset, path-traversal rejection in `--solution`, and `--allow-no-tests` config generation.
- [ ] `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
