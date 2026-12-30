# 🦉 Step 12.68E: Overwatch Control Plane, Live Runtime Ops & Shared Night Watch Core Contract

> **Feature Implementation Step (Part 5 of 5 — External Agent Overwatch Surface & `v0.3` Night Watch Reusable Core Services)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite Steps:* [Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) | [Step 12.68B: Task Lifecycle Mutations, Remediation CLI & `ncf-operator` Skill](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md) | [Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI](STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md) | [Step 12.68D: Headless & Interactive CLI Triage and Ideation Sessions](STEP_12_68D_CLI_IDEATION_AND_TRIAGE_INTERACTIVE_STREAMING.md) | [Step 12.73: Hot-Change Flat Inference Concurrency](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md) | [Step 12.54A: Workflow Engine Generalization & Docs/Skills Preset](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | [Step 12.54B: Minimal TaskKind & 1-Level Epic Hierarchy](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | [Step 12.54C: Automated Epic Goal Verification & Linked Ideation](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md) | [Step 12.20B: `mdfetch` Documentation Whitelist & SSRF Governance](../archive/phase-12/STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md) | [Step 12.21A: Envoy Egress Proxy Sidecar](STEP_12_21A_ENVOY_EGRESS_PROXY_SIDECAR_AND_IPTABLES_REDIRECTION.md) | [Step 12.21B: Container Egress Settings UI & Blocked Telemetry](STEP_12_21B_CONTAINER_EGRESS_SETTINGS_UI_AND_BLOCKED_TELEMETRY.md)  
> *Related Steps:* [Step 12.34A: Autonomous Nightwatch — Harness Issue Ledger & Tiered Triage](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md) | [Step 12.34B: Agent-Invocable Nightwatch SOS Tool](STEP_12_34B_AGENT_NIGHTWATCH_SOS_TOOL_AND_ENVIRONMENT_REMEDIATION.md) | [Step 12.35A: Transcript Friction Categorization](../archive/phase-12/STEP_12_35A_TRANSCRIPT_FRICTION_CATEGORIZATION_AND_RECENT_WINDOW.md) | [Step 12.35B: Idle-GPU Nightwatch Deep Transcript & Workspace Analysis](STEP_12_35B_NIGHTWATCH_IDLE_DEEP_ANALYSIS_AND_LEGACY_DIAGNOSTIC_REPLACEMENT.md) | [Step 12.50: Agent Profile Settings UI Redesign](../archive/phase-12/STEP_12_50_AGENT_PROFILE_SETTINGS_UI_REDESIGN.md) | [Step 12.55A–C: Sandbox Customization](../archive/phase-12/STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective

Steps `12.68A–D` give external AI coding agents and terminal operators forensics, task lifecycle control, workspace/memory/config CRUD, and streaming triage/ideation. However, an external agent actively **overwatching** NightCodeForge — and autonomous **Night Watch** arriving in `v0.3` ([Steps 12.34A/B](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md)) — still need live visibility and tuning over:
1. Hangfire queues, job urgency/reordering, and live GPU worker concurrency ([Step 12.73](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md)).
2. Active LLM gateway health, resident VRAM models, live model catalog, and preloading.
3. Full configuration parity covering Wave 4 (`egress`, `mdfetch-safety`), Wave 5 (`workflows`), and granular `profiles` / `sandbox` CLI mutations without hand-editing raw JSON blobs.
4. Compact transcript friction digests ([`ITranscriptAnalysisService`](../../src/NightCodeForge.Core/Services/ITranscriptAnalysisService.cs)), cost/failure metrics, redacted application/Hangfire logs, and a reactive SSE event stream (`ncf watch`) so agents do not burn context polling.

This step defines cohesive, audited **Core control-plane contracts** shared by both `/api/v1/*` + `ncf` in `v0.2` and autonomous Night Watch in `v0.3`, keeping all security, redaction, and constructor-ceiling invariants intact.

---

## 2. Shared Core Contract & `v0.3` Night Watch Policy Boundary

### 2.1 Cohesive Core Application Services (`NightCodeForge.Core`)
Extract/define four focused service interfaces so Web UI, `/api/v1/*`, and future `v0.3` Night Watch (`12.34A/B`) execute identical audited logic — each strictly adhering to `AGENTS.md` (zero optional constructor parameters, `<= 10` constructor parameters, fail fast with domain exceptions, zero bare `catch { }` blocks, zero magic strings/numbers):

1. **`IQueueControlService`:** Wraps processing + enqueued Hangfire inference queue inspection, `promote-urgent`, and priority reordering (reused by `DevQueueService` in `NightCodeForge.Web` to eliminate duplicate logic — note `DevQueueService` is already at **10/10** constructor parameters, so replace existing queue/storage dependencies with `IQueueControlService` rather than adding an 11th).
2. **`ILlmRuntimeControlService`:** Wraps sanitized gateway health, resident VRAM model status, OllamaRouter node diagnostics, live/allowed model catalog queries, and `ILlmModelPreloadService` warmups.
3. **`IOverwatchDiagnosticsService`:** Wraps deterministic transcript friction digests ([`ITranscriptAnalysisService`](../../src/NightCodeForge.Core/Services/ITranscriptAnalysisService.cs)), workspace/instance metrics rollups (token/cost burn, stage failure counts, retry hotspots), allowlisted redacted log tailing (`app` | `hangfire`), and Envoy blocked-egress queries (`IEnvoyEgressAuditService` from [Step 12.21B](STEP_12_21B_CONTAINER_EGRESS_SETTINGS_UI_AND_BLOCKED_TELEMETRY.md)).
4. **`IControlPlaneEventStreamService`:** Multiplexes redacted live domain events (task transitions, stage failures, `WaitingForHuman`, Envoy blocked egress, queue/concurrency changes) to SSE subscribers with bounded per-subscriber buffering and zero impact on producer threads when slow readers disconnect.

### 2.2 Explicit Safety Tier & Night Watch Reuse Matrix
| Tier | Capabilities | `ControlPlanePolicies` (HTTP) | `v0.3` Night Watch Autonomy (`12.34A/B`) |
| :--- | :--- | :--- | :--- |
| **Read & Diagnostics** | `queue list`, `llm status\|models`, `egress blocked`, `workflow list\|show`, `task friction`, `metrics`, `logs`, `events/stream` (`watch`) | `ControlPlanePolicies.Read` (`api` or `api:read`) | **Allowed** (read-only diagnostics, redacted) |
| **Safe Runtime Ops** | `queue promote-urgent`, `llm preload`, plus `12.68B` remediation (`env purge-locks\|recreate-container\|reset-affinity`, `task retry-stage`) | `ControlPlanePolicies.Tasks` (`api` or `api:tasks`) | **Allowed under Night Watch budgets** |
| **Scoped Runtime / Queue Tuning** | `queue reorder`, `ops concurrency` (`12.73`, immediate or `--when-idle`), `config profile set` (model/effort validated against catalog) | `ControlPlanePolicies.Admin` (`api` or `api:admin`) | **Policy-gated** (opt-in allowlist in `NightwatchOptions` in `v0.3`) |
| **Privileged / Destructive** | Secret writes (`sandbox` secrets, API keys), relaxing `egress`/`mdfetch-safety` rules, `workspace remove`, `task approve`, `hard-reset` | `ControlPlanePolicies.Admin` (`api` or `api:admin`) | **Forbidden** (explicit human/admin action only) |

---

## 3. Control-Plane Endpoints & `ncf` CLI Commands

All CLI commands remain **strictly HTTP-only** (`NightCodeForge.Cli` makes zero direct SQLite/EF Core/Infrastructure calls), use `System.Text.Json` source generation, honor global flags from [Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) (`--install-dir`, `--url`, `--api-key-file`, `--api-key-stdin`, `--allow-insecure-http`, `--json`, `--as user|agent`, `--help`), and follow the standard exit-code contract (`0` / `1` / `2` / `3`). All mutating endpoints enforce the Standby `409 Conflict` (`INSTANCE_STANDBY`) guard and return uniform JSON `{ "error", "code" }` error envelopes.

### 3.1 Queue & Worker Operations (`ncf queue`, `ncf ops concurrency`)
- **`GET /api/v1/queue`** (`Read`) → **`ncf queue list [--json]`**
  - Returns currently processing and enqueued Hangfire inference jobs grouped by priority bucket (`Urgent`, `CodeReview`, `Implementation`, `TaskReview`; surface any non-empty legacy `llm-inference` draining queue entries under a `Legacy` bucket so nothing is hidden), including `jobId`, `taskId`, `workspaceId`, `taskTitle`, `stageId`, `queueName`, and age/enqueued timestamp.
- **`POST /api/v1/queue/{taskId}/promote-urgent`** (`Tasks`) → **`ncf queue promote-urgent <taskId> [--json]`**
  - Moves the task's queued inference job to `llm-urgent`, failing fast with `404` if no queued job exists for `taskId`.
- **`POST /api/v1/queue/reorder`** (`Admin`) → **`ncf queue reorder [--json]`**
  - Reorders waiting inference jobs by current task priority and creation order via `IQueueControlService`.
- **Live GPU Concurrency ([Step 12.73](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md)):**
  - Verify `GET /api/v1/ops/concurrency`, `PUT /api/v1/ops/concurrency`, and `DELETE /api/v1/ops/concurrency/pending` integrate cleanly with `ncf ops concurrency [<N>] [--when-idle] [--cancel-pending] [--json]` and publish live updates to `IControlPlaneEventStreamService`.

### 3.2 LLM Gateway, VRAM & Catalog Introspection (`ncf llm`)
- **`GET /api/v1/llm/status`** (`Read`) → **`ncf llm status [--json]`**
  - Returns active provider type (`Ollama` / `OllamaRouter` / `OpenAiCompatible`), sanitized endpoint host (never exposing query secrets or credentials), gateway health, resident VRAM models (size, context length, expiry/keep-alive where reported), and OllamaRouter node health summaries when applicable.
- **`GET /api/v1/llm/models`** (`Read`) → **`ncf llm models [--search <text>] [--json]`**
  - Returns the live discovered or OpenAI allowlisted model catalog (model ID, provider/group, context window, vision/thinking capabilities, and pricing metadata when available).
- **`POST /api/v1/llm/preload`** (`Tasks`) → **`ncf llm preload <model> [--context-tokens <N>] [--json]`**
  - Triggers warmup via `ILlmModelPreloadService`; returns `400`/`404` if `<model>` is missing from the active provider's allowlist/catalog when strict allowlisting applies, or `200 OK` with warmup outcome and duration.

### 3.3 Full Config Surface Parity (Wave 4 + Wave 5 + Granular CLI Helpers)
1. **Extend `/api/v1/settings/{section}` & `ncf config export|apply` ([Step 12.68C](STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md)):**
   - Add typed global sections `egress` (`12.21A/B` `ContainerEgressOptions` — default `Enabled = false`, `Unrestricted`) and `mdfetch-safety` (`12.20B` `MarkdownFetchSafetyConfig` — default `EnforceWhitelist = false`, hardcoded metadata deny preserved read-only and never disableable via API).
   - Add workspace-scoped overrides for `egress` / `mdfetch-safety` if supported by Wave 4 domain models; otherwise return `404` cleanly for unsupported workspace sections.
   - Include both sections in `ncf config export` and `ncf config apply` (with `--dry-run` diffs and fail-fast validation against invalid profiles, CIDR/domain patterns, or attempts to disable hardcoded SSRF metadata deny).
2. **Blocked Egress Telemetry (`ncf egress`):**
   - **`GET /api/v1/egress/blocked`** (`Read`) → **`ncf egress blocked [--workspace <id|name>] [--task <id>] [--tail <N>] [--json]`**
   - Returns recent bounded blocked outbound connection events from `IEnvoyEgressAuditService` (`timestamp`, `workspaceId`, `taskId`, `destinationHost`, `port`, `protocol`, `profile`, `reason`). When Envoy egress proxying is disabled (`Unrestricted`), returns an empty list with `egressEnabled: false` so agents clearly distinguish *"nothing blocked"* from *"proxy inactive"*.
3. **Workflow Introspection (`ncf workflow`):**
   - **`GET /api/v1/workflows`** (`Read`) → **`ncf workflow list [--workspace <id|name>] [--json]`**
   - **`GET /api/v1/workflows/{code}`** (`Read`) → **`ncf workflow show <code> [--json]`**
   - Returns persisted `WorkflowDefinition` metadata (`code`, `name`, `executionMode` `BranchAndMerge`/`VerifyOnBaseBranch`, `isDefault`, `workspaceId`) and ordered `StageDefinition` pipeline stages (including `standard-3-agent`, `docs-and-skills`, and `epic-verification` from [Steps 12.54A–C](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md)).
4. **Granular CLI Helpers (Built on Typed `/api/v1/settings/*` Routes):**
   - **`ncf config profile set --role <role> [--difficulty <d>] --model <id> [--thinking <effort>] [--workspace <id|name>] [--json]`**: reads/patches the specific global or workspace `profiles` slot without rewriting unrelated profiles. Validates role, difficulty, and thinking effort fail-fast (`400` / exit `2`), and validates `<id>` against the live catalog when the gateway is reachable (requiring explicit `--skip-catalog-check` only when offline).
   - **`ncf config sandbox env-set (<KEY=VALUE> | <KEY> --secret (--value-env <ENV_VAR> | --stdin)) [--scope standard|ideation|both] [--workspace <id|name>] [--json]`**:
     - For **secret** entries (`--secret`): **never accept secret values as CLI arguments** — reject `KEY=VALUE` when `--secret` is specified (exit `2`), require `--value-env <ENV_VAR>` or `--stdin` (matching [Step 12.68A](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md)'s credential-safety rule), enforce loopback or `https://` transport, and persist write-only into `Pmad.KeySharp` (`ISandboxSecretStore`).
     - Enforces reserved env var denylist and `Standard` vs `Ideation` security-tier validation from [Step 12.55A](../archive/phase-12/STEP_12_55A_SANDBOX_CUSTOMIZATION_DOMAIN_KEYRING_AND_HANDOFF_BINDINGS.md).
   - **`ncf config sandbox env-unset <KEY> [--workspace <id|name>] [--json]`**: removes a non-secret env var or keyring secret entry.
   - **`ncf config sandbox ref-add <alias> <hostPath> [--workspace <id|name>] [--json]`** & **`ncf config sandbox ref-remove <alias> [--workspace <id|name>] [--json]`**: manages strictly `:ro` `/workspace/refs/<alias>` reference mount bindings (canonicalizing `<hostPath>` and validating alias/collisions fail-fast).

### 3.4 Compact Forensics, Redacted Logs & Reactive Watch Stream
- **`GET /api/v1/tasks/{id}/friction`** (`Read`) → **`ncf task friction <id> [--json]`** (and optional `--include-friction` flag on `ncf task show`)
  - Returns the deterministic transcript friction digest produced by [`ITranscriptAnalysisService`](../../src/NightCodeForge.Core/Services/ITranscriptAnalysisService.cs) (loop counts, repeated tool failures, truncation/empty-turn counts, top friction categories, affected stages) — giving agents high-signal diagnostics without blowing context windows on raw transcripts. Returns `404` when task `<id>` does not exist.
- **`GET /api/v1/metrics/summary`** (`Read`) → **`ncf metrics [--workspace <id|name>] [--days <N>] [--json]`**
  - Returns bounded window rollups (default `days = 7`, clamped to safe max): task counts by terminal outcome, total tokens (`prompt`, `cachedInput`, `completion`), estimated cost / cloud savings per currency, stage failure counts, and top retry hotspots (task IDs/stages).
- **`GET /api/v1/logs`** (`Read`) → **`ncf logs [--source app|hangfire] [--level <lvl>] [--tail <N>] [--json]`**
  - Strictly allowlisted log source (`app` or `hangfire` — zero arbitrary file path parameter, preventing traversal). Applies bounded `tail` (default `100`, safe max), optional minimum log level filter, and passes every line through `ISecretRedactor` before returning.
- **`GET /api/v1/events/stream`** (`Read`, SSE) → **`ncf watch [--workspace <id|name>] [--events <types>] [--json]`**
  - Streams newline-delimited SSE events (`task_status_changed`, `stage_completed`, `stage_failed`, `waiting_for_human`, `egress_blocked`, `concurrency_changed`, `operations_paused`) filtered by optional `workspaceId` and `events` allowlist.
  - Enforces full SSE hygiene: `Cache-Control: no-cache`, `X-Accel-Buffering: no`, 15–30s `: keepalive\n\n` heartbeats, `ISecretRedactor` on every payload, passive observer disconnect (never affecting background runs), and CLI `HttpCompletionOption.ResponseHeadersRead` + `Timeout.InfiniteTimeSpan`.
  - In `--json` mode, emits one compact NDJSON event per line so external agents can tail reactively with zero polling.

### 3.5 Updated Embedded `ncf-operator` Skill (`NightCodeForge.Core`)
Expand the optional `ncf-operator` skill introduced in [Step 12.68B](STEP_12_68B_TASK_LIFECYCLE_REMEDIATION_CLI_AND_OPERATOR_SKILL.md) (still excluded from `RequiredSkills` and `ncf init`) with the complete overwatch playbook:
- Prefer `ncf watch --json` for reactive monitoring instead of polling `ncf status` in a loop.
- Run `ncf task friction <id> --json` before pulling full `ncf task conversations <id>` transcripts.
- Check `ncf egress blocked --json` when container restores or network calls fail under a restrictive egress profile.
- Check `ncf llm status --json` / `ncf llm models --json` before tuning `ncf config profile set` or `ncf ops concurrency <N> --when-idle`.
- Inspect `ncf workflow list --json` when choosing `workflow:` values (`standard-3-agent`, `docs-and-skills`, `epic-verification`) in `docs/tasks/*.md`.
- Preserve all mandatory safety rules: never run destructive approvals/rejections/cancellations/hard-resets or pass raw secrets as CLI args, and never relax `egress` / `mdfetch-safety` rules without explicit human authorization.

---

## 4. Deliverables & Testing Checklist (DoD)

- [ ] **Shared Core Services (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`):**
  - [ ] Implement `IQueueControlService`, `ILlmRuntimeControlService`, `IOverwatchDiagnosticsService`, and `IControlPlaneEventStreamService` (all constructors `<= 10` params, zero optional params, fail fast on invalid input, zero bare `catch { }` blocks).
  - [ ] Refactor `DevQueueService` queue inspection/promote/reorder paths to delegate cleanly to `IQueueControlService` without duplication.
- [ ] **Control-Plane API (`NightCodeForge.Web`):**
  - [ ] Wire `GET /api/v1/queue`, `POST /api/v1/queue/{taskId}/promote-urgent`, `POST /api/v1/queue/reorder`, `GET /api/v1/llm/status`, `GET /api/v1/llm/models`, `POST /api/v1/llm/preload`, `GET /api/v1/egress/blocked`, `GET /api/v1/workflows`, `GET /api/v1/workflows/{code}`, `GET /api/v1/tasks/{id}/friction`, `GET /api/v1/metrics/summary`, `GET /api/v1/logs`, and `GET /api/v1/events/stream` (SSE).
  - [ ] Extend `/api/v1/settings/{section}` and `ncf config export|apply` with `egress` and `mdfetch-safety` (hardcoded metadata deny immutable).
  - [ ] Enforce declarative `ControlPlanePolicies` (`Read` / `Tasks` / `Admin`), Standby `409` guards on every mutation, `ISecretRedactor` on all outputs (`logs`, `events/stream`, `llm/status`, `friction`), allowlisted log sources (zero path traversal), and SSE keepalive/passive disconnect semantics.
- [ ] **CLI & Operator Skill (`NightCodeForge.Cli`, `NightCodeForge.Core`):**
  - [ ] Implement HTTP-only source-generated commands: `ncf queue list|promote-urgent|reorder`, `ncf llm status|models|preload`, `ncf egress blocked`, `ncf workflow list|show`, `ncf config profile set`, `ncf config sandbox env-set|env-unset|ref-add|ref-remove` (secret values via `--value-env` or `--stdin` only, never raw CLI arg), `ncf task friction`, `ncf metrics`, `ncf logs`, and `ncf watch` (NDJSON with `--json`).
  - [ ] Update embedded `ncf-operator` skill in `NightCodeForge.Core` (remaining under `OptionalSkills`).
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for all 4 Core services (`QueueControl`, `LlmRuntimeControl`, `OverwatchDiagnostics`, `ControlPlaneEventStream`) including slow-subscriber backpressure & disconnect safety.
  - [ ] API integration tests covering `401`/`403` scope isolation across `Read`/`Tasks`/`Admin`, Standby `409` guards, `egress`/`mdfetch-safety` immutable metadata deny rejection, `logs` source allowlist & secret redaction, SSE keepalive/filtering/disconnect, and `egressEnabled: false` signaling.
  - [ ] CLI tests covering `--json` output, exit codes, secret transport/arg rejection on `config sandbox env-set --secret`, catalog check on `config profile set`, and `ncf watch` NDJSON parsing.
  - [ ] Verify `ConstructorParameterCeilingTests` passes; run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) at wave end per [AGENTS.md](../../AGENTS.md).
