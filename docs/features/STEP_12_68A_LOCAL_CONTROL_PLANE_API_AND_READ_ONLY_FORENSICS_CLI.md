# 🛠️ Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI (`ncf status`, `workspace`, `task`, `doctor`)

> **Feature Implementation Step (Part 1 of 5 — Local Control-Plane Foundation & Read-Only Observability)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite Steps:* [Step 12.37: Companion API Key Store (`default-key.dat`) & Assay Handoff Endpoints](../archive/phase-12/STEP_12_37_COMPANION_API_KEY_STORE_AND_ASSAY_HANDOFF_ENDPOINTS.md) | [Step 12.66: `ncf` CLI Server Control, Web Launcher & Maintenance Shortcuts](../archive/phase-12/STEP_12_66_CLI_SERVER_CONTROL_AND_WEB_LAUNCHER.md) | [Step 12.22A: Container Diagnostic Shell Service & Environment Doctor](../archive/phase-12/STEP_12_22A_DIAGNOSTIC_SHELL_SERVICE_AND_CONTAINER_SIGINT_RECOVERY.md)  
> *Companion Steps:* [Step 12.68B: Task Lifecycle Mutations, Remediation CLI & `ncf-operator` Skill](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md) | [Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI](STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md) | [Step 12.68D: Headless & Interactive CLI Triage and Ideation Sessions](STEP_12_68D_CLI_IDEATION_AND_TRIAGE_INTERACTIVE_STREAMING.md) | [Step 12.68E: Overwatch Control Plane, Live Runtime Ops & Shared Night Watch Core Contract](STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md)  
> *Related Steps:* [Step 12.43: Secure Web UI Access, OTP Pairing & Scoped Session Authentication](../archive/phase-12/STEP_12_43_SECURE_WEB_UI_ACCESS_AUTHENTICATION.md) | [Step 12.54A–B: Workflow Generalization & Minimal TaskKind/Epics](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | [Step 12.34A: Autonomous Nightwatch — Harness Issue Ledger & Tiered Triage](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) | [Step 12.52A: Handoff Core, Machine Bindings & Bundle Engine](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md) | [Step 12.52C: Direct Tailscale P2P Handoff & `Pmad.LocalApi` OTP Peering](STEP_12_52C_HANDOFF_P2P_TAILSCALE_STREAMING_AND_LOCALAPI_PAIRING.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Motivation

Developers and external AI coding agents (Antigravity, Claude Code, Codex) investigating live NightCodeForge runs currently lack a sanctioned, machine-readable read API. Diagnosing a failed task or quality-gate loop requires ad-hoc direct reads against `nightcodeforge.db` (which suffer from SQLite WAL visibility gaps and couple callers to EF Core internals), manual log-file hunting, and WSL path guessing.

This step introduces the versioned **`/api/v1/*` local control-plane API** (secured by `Pmad.LocalApi.Security`) and matching **read-only forensics commands in `ncf`** (`status`, `workspace list|show`, `task list|show|logs|diff|conversations`, and `doctor`). It gives external agents and terminal users the "eyes" of Night Watch immediately—battle-testing the exact diagnostic data shapes needed by [Step 12.34A](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) before `v0.3` autonomous Night Watch lands.

---

## 2. Architecture & Security Constraints

### 2.1 Route Namespace, Error Envelope & Exception Handling
1. Preserve existing `/api/companion/*` endpoints ([`CompanionEndpoints.cs`](../../src/NightCodeForge.Web/Endpoints/CompanionEndpoints.cs)) unchanged for NightCodeAssay handoff compatibility.
2. Expose all new control-plane endpoints under `/api/v1/*` with antiforgery disabled (`DisableAntiforgery()`) so non-browser API-key clients authenticate cleanly.
3. Return a uniform JSON error envelope across all `/api/v1/*` error responses (`400`, `401`, `403`, `404`, `409`, `500`):
   ```json
   {
     "error": "Human-readable diagnostic message.",
     "code": "STABLE_MACHINE_ERROR_CODE"
   }
   ```
4. Neither `app.UseStatusCodePagesWithReExecute` nor `app.UseExceptionHandler("/Error", ...)` may convert `/api/v1/*` error responses (including unmatched `404`, wrong-method `405`, and unhandled `500 Internal Server Error` exceptions) into HTML pages. Disable `IStatusCodePagesFeature` for `/api/*` requests and emit the JSON error envelope for empty `404`/`405` and unhandled `500` responses (`code: "INTERNAL_ERROR"` with a redacted, non-sensitive message while logging full details server-side).

### 2.2 Native ASP.NET Core Authentication & Fine-Grained Authorization (`Pmad.LocalApi.AspNetCore`)
1. **Use Native Middleware (No Custom Endpoint Filters):** Do **not** reinvent header parsing, API-key validation, or scope checks in custom `IEndpointFilter` implementations for `/api/v1/*`. Add `Pmad.LocalApi.AspNetCore` (`0.1.1`) to `NightCodeForge.Web.csproj` and wire the standard ASP.NET Core authentication and authorization middleware (`app.UseAuthentication()` followed by `app.UseAuthorization()`, strictly after `app.UseForwardedHeaders()`) using `AddLocalApiKey(options => options.RequiredScope = null)`.
   - Leaving `RequiredScope = null` on `AddLocalApiKey` is essential so the authentication handler validates keys, enforces request constraints, and populates `LocalApiClaimTypes.Scope` claims without prematurely rejecting least-privilege keys (`api:read`, `api:tasks`, `api:admin`, `handoff`) before ASP.NET Core authorization policies evaluate them.
   - This shares the exact authentication pipeline defined in [Step 12.43](../archive/phase-12/STEP_12_43_SECURE_WEB_UI_ACCESS_AUTHENTICATION.md); if `12.68A` lands before `12.43`, it registers `AddLocalApiKey(...)` + `UseAuthentication()` / `UseAuthorization()` directly so `12.43` simply layers `AddLocalApiCookie(...)` onto the same pipeline without rework.
2. **Declarative Named Authorization Policies (`AddAuthorizationBuilder`):** Define named ASP.NET Core authorization policies pinned explicitly to `LocalApiAuthenticationDefaults.ApiKeyScheme` (so browser `webui`-scoped session cookies and `webui` keys can never satisfy API policies) and checking `LocalApiClaimTypes.Scope` claims with explicit OR-acceptance of `ApiKeyScopes.Api` (no assumed prefix hierarchy):
   - **`ControlPlanePolicies.Read`**: `ApiKeyScopes.Api` **OR** `api:read` — applied via `.RequireAuthorization(ControlPlanePolicies.Read)` to all read-only `GET /api/v1/*` endpoints.
   - **`ControlPlanePolicies.Tasks`**: `ApiKeyScopes.Api` **OR** `api:tasks` — applied to task sync & lifecycle, Tier 2 memory, triage, ideation, and safe runtime-op endpoints ([Steps 12.68B–E](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md)).
   - **`ControlPlanePolicies.Admin`**: `ApiKeyScopes.Api` **OR** `api:admin` — applied to workspace probe/provisioning/removal, remediation, settings mutations, `operations/*`, `ops/concurrency`, `queue/reorder`, `approve`, and `hard_reset` endpoints ([Steps 12.68B–E](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md), [Step 12.73](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md)).
   - Register the fine-grained scope constants (`api:read`, `api:tasks`, `api:admin`) in coordination with [Step 12.43](../archive/phase-12/STEP_12_43_SECURE_WEB_UI_ACCESS_AUTHENTICATION.md). Local same-user `default-key.dat` carries `ApiKeyScopes.Api` (satisfying all three policies), while named keys in `api-keys.json` can be restricted to least-privilege scopes.
3. **Uniform JSON `401` / `403` Responses (Scoped to `/api/*`):** Handle `/api/*` authentication challenges and authorization failures through native ASP.NET Core hooks (`IAuthorizationMiddlewareResultHandler` scoped strictly to `/api/*` so Web UI `/login` redirects remain unaffected, plus scheme challenge events) so both always return the uniform JSON error envelope—never HTML or empty bodies:
   - **`401 Unauthorized` (`UNAUTHORIZED`, `WWW-Authenticate: Bearer`):** missing, invalid, expired, constraint-failing, or duplicate `Authorization` / `X-Api-Key` headers, **and** `webui` browser **cookies** presented without an API-key header.
   - **`403 Forbidden` (`FORBIDDEN`):** any valid API key presented via `Authorization` / `X-Api-Key` whose scope does not satisfy the route policy (including `webui`-scoped API keys, `api:read`, `api:tasks`, or `handoff`).

### 2.3 Secret Redaction & No Raw SQL over HTTP
1. **Strict Secret Redaction:** `/api/v1/*` responses must never expose raw API keys, OAuth tokens, passwords, signing secrets, or unredacted `SystemSettings` secret entries from `config.json`, SQLite, or the OS keyring. Sanitize conversation turns, tool arguments/results, execution logs, diff hunks, and error messages through existing secret-redaction helpers (`ISecretRedactor`) before returning payloads.
2. **No Raw SQL Endpoint:** Do **not** expose `query_database` or any raw SQL execution endpoint over HTTP. External callers must rely exclusively on typed, versioned REST endpoints so they remain decoupled from EF Core table schemas and cannot bypass `SystemSettings` redaction.

### 2.4 HTTP-Only Control-Plane CLI Client (`NightCodeForge.Cli`)
1. **Strict HTTP Boundary for Control-Plane Commands:** `NightCodeForge.Cli.csproj` already references `NightCodeForge.Infrastructure` to support offline `ncf handoff` operations when the Web host is stopped. However, **all control-plane commands** (`status`, `workspace`, `task`, `doctor`, `env`, `ops`, `config`, `memory`, `triage`, `ideate`) must communicate strictly over HTTP with `/api/v1/*` and make **zero** direct SQLite, EF Core, or `NightCodeForge.Infrastructure` service calls.
2. **Package & Serialization:** Add `Pmad.LocalApi.Security` (and optionally `Pmad.LocalApi.Client` for `LocalApiKeyDelegatingHandler`) to `NightCodeForge.Cli.csproj` for `default-key.dat` unwrapping, and use `System.Text.Json` source generation for CLI HTTP DTOs to minimize runtime reflection and keep HTTP serialization AOT-ready.
3. **Host Discovery & Loopback-Guarded Credentials:**
   - Use `CliInstanceResolver` ([Step 12.66](../archive/phase-12/STEP_12_66_CLI_SERVER_CONTROL_AND_WEB_LAUNCHER.md)) to resolve the target installation root and base URL (honoring explicit `--url <url>` and `--install-dir <path>` overrides).
   - **Never send `default-key.dat` to a non-loopback host:** automatic loading of `<installRoot>/config/default-key.dat` is restricted strictly to explicit loopback URIs (`CliInstanceResolver.IsExplicitLoopbackUri(baseUrl)`).
   - For non-loopback `--url`, refuse to load `default-key.dat`, require explicit credentials via `--api-key-file <path>`, `--api-key-stdin`, or `NCF_API_KEY`, and require `https://` unless `--allow-insecure-http` is explicitly passed.
   - **Do not accept raw API keys via a CLI argument** (avoiding exposure in process lists, WMI, `/proc/<pid>/cmdline`, and shell history). Resolve credentials strictly in precedence order: `--api-key-file <path>` → `--api-key-stdin` → `NCF_API_KEY` → loopback-only `default-key.dat`.
   - Emit an actionable error and non-zero exit code when the server is unreachable (hinting to run `ncf server start`) or when authentication fails (`401`).
4. **Output Formatting & Workspace Resolution:**
   - Every command supports `--json` producing deterministic camelCase JSON, plus concise human-readable tabular/structured output by default.
   - Do **not** call `WorkspaceContextDetector.TryDetectWorkspaceId` in control-plane commands (it opens `nightcodeforge.db` directly and would fail or resolve wrong IDs against remote `--url` targets). Reuse only `WorkspaceContextDetector.FindGitRepositoryRoot(cwd)` and match the normalized repository path against `GET /api/v1/workspaces`.
   - **Workspace Resolution Precedence:** explicit `--workspace <id|name>` → detected repository-root match → usage error (exit `2`) unless `--all` is passed or the command is global. Because `Workspace.Name` is not unique in SQLite, if `--workspace <name>` matches multiple workspaces, fail fast (`409` / exit `2`, `AMBIGUOUS_WORKSPACE_NAME`) and list the matching workspace IDs and paths.
5. **Standard Exit-Code Contract (Shared across `12.68A–E`):**
   - `0`: Success / healthy check result.
   - `1`: Runtime, API, authentication, or transport error (unreachable server, `401`, `404`, `409`, `500`).
   - `2`: CLI usage, argument validation, or workspace-resolution ambiguity error.
   - `3`: Unhealthy diagnostic probe results returned by `ncf doctor`.

### 2.5 Standby Mode Compatibility
1. All read-only `GET /api/v1/*` endpoints must remain fully operational when the NightCodeForge instance is in Handoff `Standby` ownership mode ([Step 12.52A](../archive/phase-12/STEP_12_52A_HANDOFF_CORE_MACHINE_BINDINGS_AND_BUNDLE_ENGINE.md)), allowing operators and agents to inspect state on either host.

---

## 3. Read-Only API Endpoints & CLI Commands

All CLI commands below accept global connection flags (`--install-dir <path>`, `--url <url>`, `--api-key-file <path>`, `--api-key-stdin`, `--allow-insecure-http`, `--json`, `--help` / `-h`).

### 3.1 Instance & Queue Status
- **`GET /api/v1/status`** → **`ncf status [--json]`**
  - Returns the live orchestrator, queue, and task snapshot (distinct from existing `ncf server status` from [Step 12.66](../archive/phase-12/STEP_12_66_CLI_SERVER_CONTROL_AND_WEB_LAUNCHER.md), which inspects local OS process/launcher state and health even when the Web server is stopped):
    - Version, listening URL, ownership state (`Active` / `Standby`), global operations paused flag, air-gapped mode indicator.
    - Active worker count and Hangfire queue summary (enqueued/processing/scheduled counts per queue tier).
    - Aggregate task counts grouped by real `TaskOverallStatus` values (`Suggested`, `Open`, `Reviewed`, `Implemented`, `Ready`, `Closed`, `Rejected`, `Cancelled`, `Failed`), excluding internal `Draft` and `Triage` rows from backlog counts (or surfacing them in a separate `internalCounts` object), plus a derived `inFlightCount` (`Open` tasks with `HasExecutionRun == true`, plus `Reviewed` and `Implemented`) and `waitingForHumanCount`.
    - Compact list of currently in-flight tasks, failed tasks, and tasks waiting for human answers (`id`, `workspaceId`, `workspaceName`, `title`, `status`, `currentStageId`, `updatedAt`).

### 3.2 Workspaces
- **`GET /api/v1/workspaces`** → **`ncf workspace list [--json]`**
  - Lists all registered workspaces ordered by name and ID: `id`, `name`, `emoji`, `colorCode`, `repositoryPath`, `defaultBaseBranch`, `executionMode`, `defaultWorkflowId`, task counts by real `TaskOverallStatus` (plus `inFlightCount`), `pendingReviewTaskCount`, and `waitingForHumanTaskCount`.
- **`GET /api/v1/workspaces/{id}`** → **`ncf workspace show [<id|name>] [--json]`**
  - Returns full non-secret workspace metadata (including timeouts, container image override, GitHub mirror enabled state without credentials, and per-status task summary).
  - Returns `404 Not Found` (`WORKSPACE_NOT_FOUND`) when the workspace does not exist; never fabricates defaults.

### 3.3 Tasks & Quality-Gate Forensics
- **`GET /api/v1/tasks`** → **`ncf task list [--workspace <id|name> | --all] [--status <status>] [--stage <stageId>] [--waiting] [--search <text>] [--limit <N>] [--json]`**
  - Supports filtering by `workspaceId`, `status` (repeatable or comma-separated `TaskOverallStatus` values), `stageId`, `waitingForHuman`, `search`, and `limit` (default `50`, capped safely).
  - Returns concise task summaries including `id`, `workspaceId`, `title`, `kind` (`Task`/`Epic`), `parentTaskId`, `workflowCode`, `status`, `hasExecutionRun`, `currentStageId`, `priority`, `mergeMode`, `difficulty`, `workflowId`, `baseBranch`, `featureBranch`, `isWaitingForHuman`, `retryCount`, `dependsOn`, `blockedByTaskIds`, `createdAt`, and `updatedAt` (with optional `kind` filter aligning with Wave 5 [Step 12.54B](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md)).
- **`GET /api/v1/tasks/{id}`** → **`ncf task show <id> [--json]`**
  - Returns full forensic task state:
    - Core task metadata, description/markdown path, `kind` (`Task`/`Epic`), `parentTaskId` (and `childTaskIds` / blocking child counts for Epics per [Step 12.54B](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md)), `workflowCode`, branch names, squash commit SHA, workflow ID, version, `hasExecutionRun`, and origin.
    - `dependsOn` and reverse dependent task IDs, plus unresolved blocker IDs.
    - Ordered `stageExecutions` (`StageExecutionRecords`): `stageId`, `stageKind`, `status`, `harnessId`, `modelName`, `startedAt`, `completedAt`, `durationMs`, `promptTokens`, `cachedInputTokens`, `completionTokens`, `totalTokens`, `cost`, `cloudSavings`, `currency`, `targetRouting`.
    - **`qualityGateMetrics`**: both formatted percentages and **exact unrounded floating-point values** from `PipelineDataBag` (`coverage.baseline.line_rate`, `coverage.current.line_rate`, `coverage.delta`, test baseline/current/passed/failed counts, duration, warning baseline/current/delta, SAST status and blocking/advisory counts, and any failure reason stored under `PipelineDataBagKeys`: `coverage.failure.reason`, `test.failure.reason`, `build.failure.reason`, `format.failure.reason`, `sast.failure.reason`, `ratchet.failure.reason`).
    - Retry counters (`Workflow.RetryCount`, per-stage retries) and recent diagnostic/compiler error messages.
    - Open and answered `questions` (`id`, `prompt`, `options`, `answer`, `askedAt`, `answeredAt`, `stageId`).
  - Returns `404 Not Found` (`TASK_NOT_FOUND`) when missing.

### 3.4 Task Logs & Deterministic Stage Outputs
- **`GET /api/v1/tasks/{id}/logs`** → **`ncf task logs <id> [--stage <stageId>] [--level <level>] [--tail <N>] [--include-stage-output] [--json]`**
  - Returns chronological, secret-redacted `ExecutionLogs` entries (filtered by `stageId`, minimum `level`, and bounded by `tail`, default `100`).
  - When `includeStageOutput=true`, includes recorded deterministic stage command strings and redacted outputs (e.g. `build`, `test-with-coverage`, `format`, `sast`, sub-stage outputs) from `PipelineDataBag`, respecting payload truncation caps.

### 3.5 Task Diff
- **`GET /api/v1/tasks/{id}/diff`** → **`ncf task diff <id> [--stat] [--json]`**
  - Reuses the diff computation logic from [`ITaskDiffService`](../../src/NightCodeForge.Web/Services/ITaskDiffService.cs) / [`TaskReviewService`](../../src/NightCodeForge.Web/Services/TaskReviewService.cs) promoted to a shared Core/Application service so endpoints do not depend on Blazor UI helpers.
  - Because `TaskReviewService.LoadTaskDiffAsync` currently swallows Git exceptions and returns empty diff summaries for some terminal/closed states, expose a **strict-error diff path** for `/api/v1/tasks/{id}/diff` that returns an explicit conflict/error status with diagnostic message when branches, commits, or worktrees are unavailable—never silently returning an empty diff on Git failure.
  - Pass all returned diff hunk content through `ISecretRedactor` before serializing.

### 3.6 Task Conversation History
- **`GET /api/v1/tasks/{id}/conversations`** → **`ncf task conversations <id> [--stage <stageId>] [--tail <N>] [--json]`** (with `conversation` accepted as a CLI alias)
  - Returns an ordered array of stage conversations (`ConversationType.StageRun`) and their sanitized turns/tool calls (`conversationId`, `stageId`, `startedAt`, `completedAt`, `modelName`, and bounded `turns` with `role`, `timestamp`, redacted/truncated `text`, redacted `toolCalls` argument/result previews, and token counts).

### 3.7 Environment Doctor Diagnostics
- **`GET /api/v1/diagnostics/doctor`** → **`ncf doctor [--workspace <id|name>] [--task <id>] [--json]`**
  - Delegates to [`IEnvironmentDiagnosticShellService`](../../src/NightCodeForge.Core/Interfaces/IEnvironmentDiagnosticShellService.cs) (`RunEnvironmentDoctorAsync`) across the resolved scope (`SystemNightwatch` when no workspace/task is supplied, `WorkspaceClone` when only `--workspace` is supplied, or `TaskWorktree` when `--task` is supplied).
  - Returns structured probe results aligned with `EnvironmentDoctorCheckItem` (`category`, `name`, `status`, `summary`, `diagnosticOutput`, and optional `remediationHint` when available).
  - Exits `0` when all checks pass, `3` when unhealthy/failing checks are detected, `2` on CLI usage/ambiguity error, and `1` on API/transport/auth error.

---

## 4. Definition of Done (DoD) Checklist

- [ ] `Pmad.LocalApi.AspNetCore` (`0.1.1`) added to `NightCodeForge.Web.csproj`; native ASP.NET Core `UseAuthentication()` + `UseAuthorization()` pipeline wired (after `UseForwardedHeaders()`) with `AddLocalApiKey(o => o.RequiredScope = null)` (zero custom `IEndpointFilter` auth reinvention), returning the JSON error envelope for `401` (`UNAUTHORIZED` on missing/invalid/expired/duplicate-header keys and `webui` cookies without an API key), `403` (`FORBIDDEN` when a valid API key—including `webui`, `api:read`, `api:tasks`, or `handoff`—lacks the required policy scope), unmatched `404`/`405` (`IStatusCodePagesFeature` disabled for `/api/*`), and unhandled `500` exceptions (neither `UseStatusCodePagesWithReExecute` nor `UseExceptionHandler` emits HTML for `/api/v1/*`).
- [ ] Named authorization policies (`ControlPlanePolicies.Read`, `Tasks`, `Admin`) pinned to `LocalApiAuthenticationDefaults.ApiKeyScheme` explicitly OR-accept `ApiKeyScopes.Api` alongside `api:read` / `api:tasks` / `api:admin`, and every read-only `GET /api/v1/*` route declares `.RequireAuthorization(ControlPlanePolicies.Read)`.
- [ ] Zero raw SQL endpoints exposed; secret-redaction tests confirm no API keys, tokens, or `SystemSettings` secrets leak from logs, conversations, diffs (`ISecretRedactor`), or error payloads.
- [ ] Read-only `GET /api/v1/*` endpoints verified to succeed when instance ownership is `Standby`.
- [ ] `GET /api/v1/status`, `/workspaces`, `/workspaces/{id}`, `/tasks`, `/tasks/{id}` (exact unrounded coverage metrics, real `TaskOverallStatus` counts, dot-separated `PipelineDataBagKeys` failure reasons, `StageExecutionRecords`), `/tasks/{id}/logs`, `/tasks/{id}/diff` (strict-error + redacted), `/tasks/{id}/conversations`, and `/diagnostics/doctor` covered by automated tests.
- [ ] Control-plane commands in `NightCodeForge.Cli` (`ncf status`, `workspace list|show`, `task list|show|logs|diff|conversations`, `doctor`) operate strictly over HTTP with source-generated JSON DTOs, `FindGitRepositoryRoot` + API workspace matching, ambiguous-name failure, loopback-only `default-key.dat` loading, `--api-key-file` / `--api-key-stdin` / `NCF_API_KEY` (no raw `--api-key`), `--json` output, and the standard exit-code contract (`0`/`1`/`2`/`3`).
- [ ] CLI argument parsing, security guardrails (refusing `default-key.dat` on non-loopback URLs), error handling, and mock HTTP client tests added to `NightCodeForge.Cli.Tests`.
- [ ] `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes across affected test suites.
