# ✅ Step 12.75: Workspace Sandbox Build & Test Verification (Onboarding Smoke Check)

> **Feature Implementation Step (In-Sandbox Onboarding Baseline Verification — Core, API, CLI & Web UI)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Target Release:* `v0.2` (Wave 8 — Multi-Repository Onboarding, Submodules & Sandbox Verification)  
> *Prerequisite Steps:* [Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI](../archive/phase-12/STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md) | [Step 12.54C: Automated Epic Business-Goal Verification](../archive/phase-12/STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md) | [Step 11.101: Environment Doctor Scope Awareness](../fixes/STEP_11_101_DOCTOR_SCOPE_AWARENESS_FOR_NIGHTWATCH_AND_CLONE.md) | [Step 12.74: Git Submodule Support in Ext4 Mirror & Worktrees](STEP_12_74_GIT_SUBMODULE_SUPPORT_IN_MIRROR_AND_WORKTREES.md)  
> *Companion Steps:* [Step 12.76: Control-Plane GitHub Workspace Linking & Multi-Solution Onboarding CLI](STEP_12_76_CONTROL_PLANE_GITHUB_INTEGRATION_AND_ONBOARDING_CLI.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Today, there is a blind spot between repository onboarding and the first real agent task:
- `ncf audit` runs build and fast tests on the **host OS** (e.g., Windows), so it cannot catch Linux case-sensitivity issues, container `.NET` roll-forward quirks, missing Linux native libraries, or broken container mounts.
- `ncf doctor --workspace <id>` validates container mounts, tools, and ICU inside the sandbox, but never runs the repository's actual `buildCommand` or `testCommand`.

As a result, onboarding defects are only discovered when the first real task runs and wastes inference tokens. This step adds a non-destructive, repeatable **in-sandbox build & fast-test smoke check** (`ncf workspace verify`, `POST /api/v1/workspaces/{id}/verify`, and Web UI status/trigger) to prove a workspace is genuinely ready before starting tasks.

---

## 2. Required Behaviors & Constraints

### 2.1 Core Verification Service (`IWorkspaceVerificationService`)
- **Non-Destructive 4-Phase Pipeline:**
  1. **Mirror Sync & Dedicated Throwaway Detached Worktree:** Acquire the workspace lock (`IWorkspaceLockProvider`), pull the latest `DefaultBaseBranch` from `host-origin`, and create a clean detached verification worktree using a **dedicated non-`-task-<int>` identity** (e.g., `verify` worktree + container name `ncf-sandbox-{workspaceId}-verify`, following the existing `SandboxScopeDescriptor.BuildTriageContainerBaseName` `-triage` pattern) via a dedicated verification checkout/remove overload on `IGitWorkspaceManager` (reusing `CheckoutVerificationWorktreeAsync`'s internals). Do **not** pass `taskId <= 0` (which `SandboxScopeDescriptor`, `ContainerEnvironmentFactory`, and `ContainerMountAndDriftBuilder` collapse into read-only `WorkspaceClone`) or a synthetic positive `int` (which `ListTaskContainerIdsAsync` / `TaskContainerReaper` would kill mid-run because `ShouldReapTaskContainer(null) == true`, and `GitWorktreeMetadataSanitizer` / `WorkspaceGitRecoveryService` would misidentify as a real task worktree). Hydrate submodules per [Step 12.74](STEP_12_74_GIT_SUBMODULE_SUPPORT_IN_MIRROR_AND_WORKTREES.md). Record the verified commit SHA. **Never** write to, commit to, or push back to the host repository. Note `ContainerEnvironmentFactory` is already at **10/10** constructor parameters — do not add an 11th parameter.
  2. **Container & Environment Readiness:** Resolve and ensure the workspace's target container stack image (e.g., `ncf-agent-dotnet:v7` or `ncf-stack-*:v7`), obtain a writable verification sandbox scope, and run Environment Doctor checks ([Step 11.101](../fixes/STEP_11_101_DOCTOR_SCOPE_AWARENESS_FOR_NIGHTWATCH_AND_CLONE.md)). Abort with `Failed` if critical environment checks fail.
  3. **Deterministic Build Gate:** Execute the workspace's resolved `buildCommand` inside the sandbox using the same project config resolution, `.NET` hygiene (`--no-incremental` / `--nologo`), and `BuildTimeoutSeconds` (or explicit caller timeout override) as `DeterministicBuildStage`.
  4. **Deterministic Fast Test Gate (Optional via `skipTests`):** When `skipTests` is `false`, execute the workspace's resolved `testCommand` inside the sandbox:
     - Apply `FastTestCategoryFilter` for VSTest `.NET` commands (matching `DeterministicTestStage` and `AuditCommand`).
     - Detect zero-test execution: if `0` tests ran and `allowNoTests` is `true` in `.nightcodeforge/config.json`, mark overall status as `PassedWithWarnings`; if `allowNoTests` is `false`, mark overall status as `Failed` with an actionable hint suggesting adding a test project or setting `allowNoTests: true`.
- **Guaranteed Teardown & Cache Eviction:** Always remove the throwaway verification worktree, remove any ephemeral verification container (`RemoveContainerAsync`), **and** evict its entry from `ExecutionEnvironmentProvider`'s scope cache inside a `finally` block — including on timeout, build/test failure, or cancellation.
- **Structured Result & Remediation Hints:**
  - Report per-phase status, exit codes, durations, resolved container image tag, verified base branch & commit SHA, secret-redacted stdout/stderr tails (`ISecretRedactor`), parsed test summary (when available), and deterministic remediation hints (e.g., Windows-only TFM failure in Linux container → suggest `ncf init --solution <linux-solution>`; missing submodule files → check `.gitmodules` & [Step 12.74](STEP_12_74_GIT_SUBMODULE_SUPPORT_IN_MIRROR_AND_WORKTREES.md); 0 tests executed → suggest `allowNoTests: true` or baseline tests; `.NET` SDK mismatch → check `global.json`).
- **Standby & Concurrency Safety:**
  - Refuse execution when the instance is in `Standby` ownership mode (`409 INSTANCE_STANDBY`).
  - Serialize concurrent verification runs for the same workspace safely via workspace locking so two verifications cannot clobber the same throwaway worktree.

### 2.2 Domain Persistence & EF Core Migration
- **Affected Files:**
  [`Workspace.cs`](../../src/NightCodeForge.Core/Domain/Workspace.cs) + EF Core configuration/migration in `src/NightCodeForge.Infrastructure`.
- **Requirements:**
  1. Introduce `WorkspaceVerificationStatus` enum (`Unverified = 0`, `Passed = 1`, `PassedWithWarnings = 2`, `Failed = 3`).
  2. Persist nullable verification summary fields on `Workspace`: `LastVerifiedAtUtc`, `LastVerifiedCommitSha`, `LastVerificationStatus`, and `LastVerificationSummary` (bounded, secret-redacted text).
  3. Add an EF Core migration on `AppDbContext` cleanly updating existing workspaces to `Unverified` (only `EfCoreWorkspaceRepository` + `MachineBindingSyncingWorkspaceRepository` exist in `src/` — no `InMemoryWorkspaceRepository` parity is needed).
  4. Expose persisted verification metadata (`status`, `verifiedAtUtc`, `verifiedCommitSha`, `summary`) in both `ControlPlaneWorkspaceSummaryDto` and `ControlPlaneWorkspaceDetailDto`. **Performance & Constructor Guard:** Because `GET /api/v1/workspaces` runs on every `ncf workspace list`, `ncf config export`, and `ControlPlaneWorkspaceResolver` lookup, do **not** run serial WSL2 `git rev-parse` calls per workspace on list endpoints. Restrict live base-HEAD staleness resolution (nullable `isVerificationStale: bool?`, never failing the request if HEAD cannot be read) to `GET /api/v1/workspaces/{id}` (detail) or a fast cached lookup. Note `ControlPlaneQueryService` is already at **9/10** constructor parameters — do not exceed 10.

### 2.3 Control-Plane API & `ncf` CLI
- **Affected Files:**
  [`ControlPlaneExtendedEndpoints.cs`](../../src/NightCodeForge.Web/Endpoints/ControlPlaneExtendedEndpoints.cs),
  [`WorkspaceCommand.cs`](../../src/NightCodeForge.Cli/Commands/WorkspaceCommand.cs),
  `src/NightCodeForge.Cli/ControlPlane/*`.
- **Requirements:**
  1. **`POST /api/v1/workspaces/{id}/verify`** (`.RequireAuthorization(AuthPolicyNames.ControlPlaneAdmin)`, Standby `409` guard):
     - Optional JSON request body: `{ "skipTests": false, "timeoutSeconds": null }`.
     - Returns structured JSON containing overall status (`Passed`, `PassedWithWarnings`, `Failed`), commit SHA, container image, phase results, redacted output tails, and remediation hints.
     - Returns `404` (`WORKSPACE_NOT_FOUND`) for unknown workspace IDs and `400` for invalid timeout values.
  2. **`ncf workspace verify [<id|name>] [--skip-tests] [--timeout <sec>] [--json]`:**
     - Strictly HTTP-only using source-generated JSON DTOs in `ControlPlaneJsonContext`.
     - Prints readable phase-by-phase summary (or camelCase JSON with `--json`).
     - Exit codes: `0` on `Passed` or `PassedWithWarnings`, `3` on `Failed`, `2` on usage/ambiguity error, `1` on transport/API/auth error.

### 2.4 Web UI Integration
- **Affected Files:**
  [`WorkspaceSettingsTab.razor`](../../src/NightCodeForge.Web/Components/Workspaces/WorkspaceSettingsTab.razor),
  [`WizardStep4Provisioning.razor`](../../src/NightCodeForge.Web/Components/Workspaces/Steps/WizardStep4Provisioning.razor),
  [`Home.razor`](../../src/NightCodeForge.Web/Components/Pages/Home.razor),
  dedicated helper/service under `src/NightCodeForge.Web/Services/`, colocated `*.razor.css` files.
- **Requirements:**
  1. **Verification Status Badge:** Display `Verified`, `Warnings`, `Failed`, or `Unverified` (plus timestamp, short commit SHA, and stale indicator on detail views when base HEAD has moved) in `WorkspaceSettingsTab.razor` and workspace overview cards in `Home.razor`.
  2. **Trigger & Diagnostics View:** Add a **Verify Sandbox Build & Tests** action in `WorkspaceSettingsTab.razor` and an optional post-provisioning **Verify Build & Tests Now** CTA in `WizardStep4Provisioning.razor` rendering phase-by-phase results, redacted error tails, and remediation hints.
  3. **UI, CSS & Constructor Hygiene (`AGENTS.md`):** Keep verification orchestration and formatting logic in dedicated Web services (not `.razor` `@code`), place all new styles in colocated `*.razor.css` referencing `theme.css` tokens (`CssArchitectureGuardrailTests` green), and keep every service constructor `<= 10` parameters with zero optional parameters (`ConstructorParameterCeilingTests` green).
  4. **Showcase Parity:** Provide a safe read-only/stub registration in Frozen Showcase mode so Showcase startup never attempts container execution.

---

## 3. Deliverables & Definition of Done (DoD)

- [ ] `IWorkspaceVerificationService` executes the non-destructive 4-phase sandbox verification pipeline with guaranteed `finally` worktree/container cleanup, `Standby` refusal, workspace locking, secret redaction, and deterministic remediation hints.
- [ ] `WorkspaceVerificationStatus` and nullable verification metadata persisted via EF Core migration and exposed in workspace summary/detail API DTOs (with staleness indicator).
- [ ] `POST /api/v1/workspaces/{id}/verify` enforces `AuthPolicyNames.ControlPlaneAdmin` (`403` tests for lower scopes) and `409 INSTANCE_STANDBY`.
- [ ] `ncf workspace verify [<id|name>] [--skip-tests] [--timeout <sec>] [--json]` works over HTTP with source-generated DTOs and documented exit codes (`0`/`1`/`2`/`3`).
- [ ] Web UI displays verification badges and 1-click verification triggers/results in `WorkspaceSettingsTab.razor`, `WizardStep4Provisioning.razor`, and `Home.razor` with `CssArchitectureGuardrailTests` green and Showcase parity.
- [ ] Unit, API integration, bUnit, and CLI tests cover: full pass, `allowNoTests` warning pass, `0 tests` failure when `allowNoTests` is false, build failure with remediation hint, `skipTests: true`, guaranteed cleanup on failure/cancellation, `Standby` `409`, and authorization scopes.
- [ ] `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
