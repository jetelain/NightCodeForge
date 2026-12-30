# 🛠️ Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI

> **Feature Implementation Step (Part 3 of 5 — Mass Provisioning, Memory Hygiene & Declarative Fleet Config)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite Steps:* [Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) | [Step 12.68B: Task Lifecycle Mutations, Remediation CLI & `ncf-operator` Skill](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md)  
> *Companion Steps:* [Step 12.68D: Headless & Interactive CLI Triage and Ideation Sessions](STEP_12_68D_CLI_IDEATION_AND_TRIAGE_INTERACTIVE_STREAMING.md) | [Step 12.68E: Overwatch Control Plane, Live Runtime Ops & Shared Night Watch Core Contract](STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md)  
> *Related Steps:* [Step 12.32A: Workspace Wizard Repo Discovery & Remote Project Picker](../archive/phase-12/STEP_12_32A_WORKSPACE_WIZARD_REPO_DISCOVERY_AND_REMOTE_PROJECT_PICKER.md) | [Step 12.39: Two-Tier Agent Memory Management & Live UI Notifications](../archive/phase-12/STEP_12_39_TWO_TIER_AGENT_MEMORY_MANAGEMENT_AND_UI_NOTIFICATIONS.md) | [Step 12.41: Full-Page Agent Memory Explorer & Quick Ideation Cleanup Prompts](../archive/phase-12/STEP_12_41_WORKSPACE_MEMORY_PAGE_AND_IDEATION_CLEANUP_PROMPTS.md) | [Step 12.35B: Idle-GPU Nightwatch Deep Transcript & Workspace Analysis](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md) | [Step 12.55A: Sandbox Customization Domain, Keyring Secret Store & Handoff Bindings](../archive/phase-12/STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md) | [Step 12.52A: Handoff Core, Machine Bindings & Bundle Engine](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md) | [Step 12.73: Hot-Change Flat Inference Concurrency](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md) | [docs/TASK_MARKDOWN_SPECIFICATION.md](../TASK_MARKDOWN_SPECIFICATION.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

Onboarding multiple repositories, cleaning workspace memory across projects, or reproducing global instance settings currently requires repetitive point-and-click workflows in the Blazor Web UI.

This step extends `/api/v1/*` and `ncf` into a **declarative mass-provisioning and administration tool** enabling both power users and external AI agents to:
1. Probe, register, update, and remove workspaces safely.
2. Export, inspect, and declaratively apply secret-safe instance configuration across machines.
3. Inspect and maintain Tier 2 local workspace memory (aligned with [Step 12.39](../archive/phase-12/STEP_12_39_TWO_TIER_AGENT_MEMORY_MANAGEMENT_AND_UI_NOTIFICATIONS.md), [Step 12.41](../archive/phase-12/STEP_12_41_WORKSPACE_MEMORY_PAGE_AND_IDEATION_CLEANUP_PROMPTS.md), and [Step 12.35B](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md)).

*(Bulk task DAG authoring intentionally stays on `docs/tasks/*.md` + `TaskMarkdownSyncService`, triggered synchronously via `ncf task sync` from [Step 12.68B](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md), rather than duplicating a second manifest format over HTTP.)*

---

## 2. Workspace Provisioning & Administration

### 2.1 Shared Provisioning & Lifecycle Services
1. [`IWorkspaceProvisioningService`](../../src/NightCodeForge.Web/Services/IWorkspaceProvisioningService.cs) currently implements only `ProbeRepositoryAsync`, `InitializeGitRepositoryAsync`, and `ProvisionWorkspaceAsync` (and its implementation is already at **9 of 10** constructor parameters). Promote onboarding into a shared Core/Application service layer and implement **new** dedicated workspace update and removal operations—keeping every constructor at `<= 10` parameters (`AGENTS.md`).
2. Extend `RepositoryProbeResult` with `GitCredentialRedactor`-sanitized remote URLs, and add explicit duplicate `RepositoryPath` and `Name` validation (`409 Conflict`) for workspace creation and updates.
3. Always canonicalize and validate host paths on `probe` and `add` (rejecting relative paths, root drives, and malformed paths), and invoke Git with `-c core.fsmonitor=false` during repository probing/initialization to prevent executing untrusted repository hooks.

### 2.2 Endpoints & CLI Commands
All endpoints in this section—**including `POST /api/v1/workspaces/probe`**—declaratively require `.RequireAuthorization(ControlPlanePolicies.Admin)` (`api` **OR** `api:admin`; `default-key.dat` retains full local access). Mutating endpoints enforce the Standby `409 Conflict` guard.

- **`POST /api/v1/workspaces/probe`** → **`ncf workspace probe <path> [--json]`**
  - Inspects a canonicalized local directory and reports Git status, detected branches, `GitCredentialRedactor`-sanitized remote URLs, and inferred tech stack presets.
- **`POST /api/v1/workspaces`** → **`ncf workspace add <path> [--name <name>] [--branch <branch>] [--mode container|wsl|host] [--emoji <emoji>] [--color <hex>] [--build-timeout <sec>] [--test-timeout <sec>] [--init-git] [--json]`**
  - Executes the full workspace onboarding pipeline. Fails fast with `400`/`409` on invalid/missing directory, duplicate repository path/name, or missing Git repo (unless `initGit: true`). Returns `201 Created` with the provisioned workspace details.
- **`PATCH /api/v1/workspaces/{id}`** → **`ncf workspace update <id|name> [--name ...] [--branch ...] [--mode ...] [--emoji ...] [--color ...] [--build-timeout ...] [--test-timeout ...] [--container-image ...] [--json]`**
  - Validates uniqueness and updates workspace metadata, synchronizing `machine-bindings.json` ([Step 12.52A](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md)) when paths change and notifying live UI/watchers.
- **`DELETE /api/v1/workspaces/{id}`** → **`ncf workspace remove <id|name> --confirm [--json]`**
  - Refuses deletion with `409 Conflict` if the workspace has any task in `Reviewed`, `Implemented`, or `Ready`, any `Open` task with `HasExecutionRun == true` or an active Hangfire job, an active ideation turn (`HasActiveTurn`), or a running triage session.
  - On success, stops the markdown watcher (`StopWatching`), updates `machine-bindings.json`, and removes the database record without deleting the user's host repository directory.

---

## 3. Secret-Safe Settings & Declarative Fleet Configuration

### 3.1 Typed Settings API (Global & Workspace Scopes)
All `GET` routes declare `.RequireAuthorization(ControlPlanePolicies.Read)`; all `PATCH` routes declare `.RequireAuthorization(ControlPlanePolicies.Admin)`.

- **Global scope:** `GET /api/v1/settings/{section}` & `PATCH /api/v1/settings/{section}`
  - Supported typed sections (aligned with existing Core settings services): `llm`, `profiles`, `security`, `web-search`, `optimization`, `sandbox` (from [Step 12.55A](../archive/phase-12/STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md)), and `nightwatch` (when [Step 12.34A](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) lands). Wave 7 ([Step 12.68E](STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md)) extends this surface with `egress` and `mdfetch-safety`.
- **Workspace scope:** `GET /api/v1/workspaces/{id}/settings/{section}` & `PATCH /api/v1/workspaces/{id}/settings/{section}`
  - Supports workspace-scoped overrides for sections that have both global and workspace layers (e.g., `profiles`, `security`, and `sandbox` overrides).
- Unknown section names return `404 Not Found`.
- **Startup-Fixed LLM Provider Semantics:** Because the active LLM provider is fixed at host startup until [Step 12.49A](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md) lands, `PATCH /api/v1/settings/llm` persists changes to `config/config.json` and returns `restartRequired: true` when provider/endpoint changes require a host restart. Wave 7 ([Step 12.73](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md)) routes concurrency-only edits live with `restartRequired: false`.
- **Mandatory Secret Safety:**
  - `GET` responses must **never** return plaintext secrets, API keys, or tokens—represent configured secrets as redacted metadata (e.g., `hasApiKey: true` / `"[REDACTED]"`).
  - `PATCH` accepts write-only secret fields and persists them strictly via `Pmad.KeySharp` (`IApiKeySecretStore` / `ISandboxSecretStore`), never writing raw keys to `SystemSettings` or plaintext JSON.
  - Reject invalid values (out-of-range concurrency/timeouts, invalid model/profile mappings) with `400 Bad Request` before mutating state.

### 3.2 Declarative Export & Apply CLI
- **`ncf config show [<section>] [--workspace <id|name>] [--json]`**: Fetches and displays redacted global (or workspace-override) settings.
- **`ncf config set <section> <key=value...> [--workspace <id|name>] [--json]`**: Patches a single settings section.
- **`ncf config export -o <file.yaml>`**: Exports non-secret instance configuration (global settings sections, workspace definitions, and workspace overrides without local secrets) into a reproducible YAML manifest.
- **`ncf config apply -f|--file <file.yaml> [--dry-run] [--json]`**:
  - Resolves `${ENV_VAR}` placeholders client-side strictly for write-only secret fields (failing fast with exit `2` if a referenced environment variable is unset so secrets never need to be stored in the YAML file).
  - **Transport Guard:** Refuse to transmit resolved `${ENV_VAR}` secrets over non-loopback plaintext `http://` (require explicit loopback or `https://`).
  - Computes a deterministic diff plan showing workspaces to add/update, profiles to update, and settings keys to change.
  - With `--dry-run`, prints the diff plan and exits `0` without calling mutating endpoints.
  - Without `--dry-run`, applies changes sequentially via `/api/v1/settings/*` and `/api/v1/workspaces/*`, surfacing any `restartRequired: true` indicator clearly.

---

## 4. Workspace Memory Management API & CLI

Promote/reuse the existing [`IWorkspaceMemoryUiService`](../../src/NightCodeForge.Web/Services/WorkspaceMemoryUiService.cs) logic into Core so `/api/v1/*` inherits its flat Tier 2 filename validation, `AgentMemoryReparseGuard` symlink rejection, `MemoryUiConstants.MaxMemoryFileBytes` cap, `AgentMemoryFileWriter.AcquireLockAsync` concurrency locking, and `_ideationCoordinator.MarkWorkspaceContextDirty` invalidation.

All memory `GET` routes declare `.RequireAuthorization(ControlPlanePolicies.Read)`; `PUT` and `DELETE` routes declare `.RequireAuthorization(ControlPlanePolicies.Tasks)`.

Routes explicitly disambiguate **Tier 1 (`shared`: committed repository memory — `AGENTS.md`, `.agents/AGENTS.md`, `.agents/memory/*.md`)** from **Tier 2 (`local`: flat files in `~/.nightcodeforge/wks/{id}/memory/`)** to prevent filename collisions:

- **`GET /api/v1/workspaces/{id}/memory`** → **`ncf memory list [--workspace <id|name>] [--json]`**
  - Lists both `shared` (Tier 1) and `local` (Tier 2) files with line counts, byte sizes, last-modified timestamps, and health flags indicating when `MEMORY.md` approaches or exceeds `MaxPinnedMemoryLines` / `MaxPinnedMemoryBytes`.
- **`GET /api/v1/workspaces/{id}/memory/shared/{*relativePath}`** → **`ncf memory show --scope shared <relativePath> [--workspace <id|name>] [--json]`**
  - Read-only access to Tier 1 repository memory (rejecting path traversal such as `..` or absolute paths with `400 Bad Request`).
- **`GET /api/v1/workspaces/{id}/memory/local/{fileName}`** → **`ncf memory show [--scope local] <fileName> [--workspace <id|name>] [--json]`**
  - Reads a Tier 2 local workspace memory file (flat filename validation and reparse/symlink guard enforced).
- **`PUT /api/v1/workspaces/{id}/memory/local/{fileName}`** → **`ncf memory set <fileName> (--body "..." | -f|--file <path> | --stdin) [--workspace <id|name>] [--json]`**
  - Strictly scoped to **Tier 2** local workspace memory. Calls [`IAgentMemoryMonitorService`](../../src/NightCodeForge.Core/Memory/IAgentMemoryMonitorService.cs) (`RecordWrite`) for write-ledger attribution / duplicate suppression, marks warm Ideation context dirty, and emits the SignalR memory-update broadcast so live UI badges refresh immediately.
- **`DELETE /api/v1/workspaces/{id}/memory/local/{fileName}`** → **`ncf memory delete <fileName> [--workspace <id|name>] --confirm [--json]`**
  - Strictly scoped to **Tier 2** topic files; records the mutation, invalidates warm Ideation context, and broadcasts live UI refresh.

---

## 5. Definition of Done (DoD) Checklist

- [ ] Shared Core workspace onboarding/update/remove services keep all constructors `<= 10` parameters, validate duplicate `RepositoryPath`/`Name`, sanitize probe remote URLs via `GitCredentialRedactor`, enforce `-c core.fsmonitor=false` + path canonicalization, require `api`/`api:admin` on `probe`, guard `DELETE` against in-flight tasks/ideation/triage, stop watchers, and update `machine-bindings.json`.
- [ ] Global (`/api/v1/settings/{section}`) and workspace-override (`/api/v1/workspaces/{id}/settings/{section}`) endpoints redact all secrets on read, persist write-only secrets via `Pmad.KeySharp`, return `restartRequired: true` for startup-fixed LLM provider edits, and reject invalid values.
- [ ] `ncf config show|set|export|apply` supports `${ENV_VAR}` secret references (refusing transmission over non-loopback plaintext HTTP) and deterministic `--dry-run` diff output.
- [ ] `/api/v1/workspaces/{id}/memory` with disambiguated `/shared/` and `/local/` routes reuses promoted `WorkspaceMemoryUiService` guards (reparse, flat filename, byte cap, locking, `MarkWorkspaceContextDirty`), records writes via `IAgentMemoryMonitorService`, and emits SignalR UI refresh broadcasts.
- [ ] Declarative `.RequireAuthorization(...)` policy mappings (`Admin` on `workspaces/*` incl. `probe` and `PATCH settings/*`; `Tasks` on `PUT/DELETE memory/local/*`; `Read` on `GET settings/*` and `GET memory/*`) verified with `403 Forbidden` JSON tests for insufficiently scoped keys.
- [ ] Standby `409 Conflict` guards verified across all mutating endpoints.
- [ ] Automated unit/integration/CLI tests added and `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes.
