# ⚡ Step 12.73: Hot-Change Flat Inference Concurrency (Live GPU Scaling)

> **Feature Implementation Step — Restart-Free Tuning of Flat LLM Worker Concurrency (`1..16`)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Prerequisite Steps:* [Step 12.25A: Configurable N-Worker LLM Inference Concurrency](../archive/phase-12/STEP_12_25A_CONCURRENT_INFERENCE_WORKERS_AND_MULTI_TASK_TELEMETRY.md) | [Step 12.25B: Multi-Worker Telemetry UI & Concurrency Settings](../archive/phase-12/STEP_12_25B_MULTI_WORKER_TELEMETRY_UI_AND_CONCURRENCY_SETTINGS.md) | [Step 12.68A: Local Control-Plane API (`/api/v1/*`) & Read-Only Forensics CLI](STEP_12_68A_LOCAL_CONTROL_PLANE_API_AND_READ_ONLY_FORENSICS_CLI.md) | [Step 12.68C: Workspace Provisioning, Memory & Declarative Config CLI](STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md)  
> *Companion Steps:* [Step 12.68E: Overwatch Control Plane, Live Runtime Ops & Shared Night Watch Core Contract](STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md)  
> *Related Steps:* [Step 12.49A: Hot-Swap LLM Provider & Live Options Reload](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md) *(Deferred)* | [Step 12.49B: Hot-Change Concurrency & 3-Tier (L/M/S) Hangfire Inference Workers](STEP_12_49B_HOT_CONCURRENCY_AND_TIERED_LMS_HANGFIRE_WORKERS.md) *(Deferred)*  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`src/NightCodeForge.Cli`](../../src/NightCodeForge.Cli), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests), [`tests/NightCodeForge.Cli.Tests`](../../tests/NightCodeForge.Cli.Tests)  
> *Status:* Planned (`v0.2`) | *Target Framework:* .NET 10 (C# 13)
>
> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Operators frequently tune how many GPUs / concurrent LLM inference workers NightCodeForge uses (for example, scaling `2 → 1` to free VRAM for another workload, or `1 → 3` for an overnight batch). Today, changing `LlmProviderOptions.MaxConcurrentInferenceTasks` (`1..16`) requires a full host restart because [`HangfireConfigurationExtensions.AddNightCodeForgeHangfireServers`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs) creates `NCF-LLM-Inference-Worker` with a startup-fixed `WorkerCount`.

Full [Step 12.49B](STEP_12_49B_HOT_CONCURRENCY_AND_TIERED_LMS_HANGFIRE_WORKERS.md) bundles hot concurrency with a high-risk 12-queue, 3-tier (`L`/`M`/`S`) Hangfire partition and depends on [Step 12.49A](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md)'s provider-routing refactor. However, NightCodeForge's existing infrastructure already makes **flat-pool live concurrency scaling low-risk and self-contained** — and safer for overnight backlogs because queue names never change and enqueued jobs do not need to be drained.

This step delivers restart-free resizing of the single flat `NCF-LLM-Inference-Worker` (`1..16`) with both immediate and deferred (`ApplyWhenIdle`) modes across Settings UI, `/api/v1/*`, and `ncf ops concurrency`.

---

## 2. Current Baseline & Scoping Guardrails

### 2.1 Existing Building Blocks
- [`GracefulHangfireServerHostedService`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/GracefulHangfireServerHostedService.cs) already implements safe runtime stop, dispose, and fresh restart of Hangfire `BackgroundJobServer` instances behind `_gate` (`SemaphoreSlim`) and `_innerFactory` for Handoff `Active` ↔ `Standby` transitions.
- [`HangfireConfigurationExtensions`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs) already isolates `NCF-LLM-Inference-Worker` (`IsLightweightServer = true`, queues `HangfireQueues.InferenceQueues`) from `NCF-Utility-Worker` (`WorkerCount = 4`, queue `default`), and defines `MinInferenceWorkerCount = 1`, `DefaultInferenceWorkerCount = 1`, and `MaxInferenceWorkerCount = 16`.
- [`HostConfigurationSources`](../../src/NightCodeForge.Infrastructure/Configuration/HostConfigurationSources.cs) already registers the optional, reload-enabled `config/config.json` provider even when the file is absent at startup.
- [`LlmConfigurationWriter`](../../src/NightCodeForge.Infrastructure/Configuration/LlmConfigurationWriter.cs) and [`WorkerStateService`](../../src/NightCodeForge.Web/Services/WorkerStateService.cs) already consume `IOptionsMonitor<LlmProviderOptions>`.
- [`IHangfireInferenceActivityProbe`](../../src/NightCodeForge.Infrastructure/Handoff/HangfireInferenceActivityProbe.cs) already reports active Hangfire inference processing state.
- [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor) hosts the concurrency input in `/settings`.

### 2.2 Explicit Scoping Guardrails
- **Flat Worker Pool Only:** Keep the single `NCF-LLM-Inference-Worker` and all existing `HangfireQueues.InferenceQueues` unchanged. Zero changes to `TaskOrchestrator` cohort yielding, `ITaskJobQueue` dispatch, `IServerFilter`/`AsyncLocal` worker tiers, or `DevQueueService` queue partitioning.
- **No Provider / Endpoint Hot-Swap:** Switching `ProviderType` or altering endpoints remains startup-fixed (`restartRequired: true`) until deferred [Step 12.49A](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md) lands.
- **Independent Utility Worker:** `NCF-Utility-Worker` (`default` queue) remains untouched and uninterrupted across every inference concurrency resize.
- **Constructor & Error Hygiene (`AGENTS.md`):** Zero optional parameters in service constructors, maximum 10 constructor parameters (`ConstructorParameterCeilingTests`), explicit constants/enums (no magic numbers or strings), zero bare `catch { }` blocks, and dedicated domain exceptions for policy violations.

---

## 3. Required Behaviors & Constraints

### 3.1 Managed Flat LLM Worker Server (`ILlmWorkerConcurrencyManager`)
1. **Core Contract (`NightCodeForge.Core`):**
   - Introduce `ILlmWorkerConcurrencyManager` exposing:
     - Current snapshot: live `ActiveWorkerCount`, configured `ConfiguredWorkerCount`, `PendingTargetWorkerCount` (nullable `int`), `ProcessingJobCount`, `EnqueuedJobCount`, `CanApplyImmediately` (`bool`), and `IsStandby` (`bool`).
     - `RequestConcurrencyChangeAsync(int workerCount, bool applyWhenIdle, string changedBy, CancellationToken cancellationToken)`.
     - `CancelPendingChangeAsync(string changedBy, CancellationToken cancellationToken)`.
     - Live status change notification event so Web UI and SSE streams ([Step 12.68E](STEP_12_68E_OVERWATCH_CONTROL_PLANE_LIVE_OPS_AND_NIGHTWATCH_CONTRACT.md)) refresh immediately.
   - Validate `workerCount` strictly within `[LlmProviderOptions.MinConcurrentInferenceTasks, LlmProviderOptions.MaxConcurrentInferenceTasksLimit]` (`1..16`, noting `LlmProviderOptions` is in `NightCodeForge.Core/Inference` under namespace `NightCodeForge.Agents.Inference`, and both its setter and `HangfireConfigurationExtensions.CreateLlmInferenceServerOptions` silently clamp with `Math.Clamp` — callers MUST validate the raw input *before* assigning or calling those helpers); fail fast with an explicit validation exception on out-of-range values rather than silently clamping on API/CLI mutations.
2. **Lifecycle Reuse & Handoff `Standby` Safety (`NightCodeForge.Infrastructure`):**
   - Reuse [`GracefulHangfireServerHostedService`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/GracefulHangfireServerHostedService.cs)'s stop/dispose/start lifecycle pattern (coordinating cleanly via `_gate`) so `NCF-LLM-Inference-Worker` is recycled with the new `WorkerCount` while `NCF-Utility-Worker` keeps running undisturbed.
   - Preserve `ShutdownTimeout`, `StopTimeout`, `InvisibilityTimeout`, and graceful host shutdown cancellation semantics.
   - Respect Handoff `Standby` ownership: refuse runtime concurrency mutations when `IInstanceOwnershipStore.IsStandby` is `true` (throwing a dedicated Standby exception / returning HTTP `409 Conflict` `INSTANCE_STANDBY`), and never instantiate an active Hangfire server while in `Standby`.

### 3.2 Processing-Only Idle Gate & Deferred Apply (`ApplyWhenIdle`)
1. **Enqueued Jobs Are Preserved (Key Advantage Over `12.49B`):**
   - Because queue names and routing semantics are unchanged, enqueued inference jobs in SQLite are safe across a flat-pool recycle and resume immediately once the resized `NCF-LLM-Inference-Worker` starts.
   - The idle gate MUST require **zero processing inference jobs** (`processing == 0` verified via `IHangfireInferenceActivityProbe` and `IWorkerStateService.ActiveTaskIds.Count` under mutual exclusion `SemaphoreSlim`) — it MUST **not** require `enqueued == 0`.
2. **Immediate Mode (`applyWhenIdle: false`):**
   - If `processing == 0` (and not `Standby`): recycle `NCF-LLM-Inference-Worker` to `workerCount`, persist `MaxConcurrentInferenceTasks = workerCount` to `config/config.json` via `ILlmConfigurationWriter`, clear any pending target, and broadcast live state updates.
   - If `processing > 0`: fail fast with a dedicated domain exception (`LlmConcurrencyUpdateBlockedException`, HTTP `409 Conflict`, code `INFERENCE_ACTIVE`) including the active processing count and enqueued count — without stopping or mutating the running server.
3. **Deferred Mode (`applyWhenIdle: true`):**
   - If `processing == 0`: apply immediately using the exact same path as immediate mode.
   - If `processing > 0`: record the validated `PendingTargetWorkerCount` (and requesting actor/timestamp) without interrupting in-flight stages or cancelling jobs. If a later deferred request arrives, replace the pending target atomically.
   - Observe active-task/processing completion transitions; the moment `processing == 0` under the lock (and operations are not entering host shutdown or `Standby`), execute the exact same recycle → persist → notify sequence cleanly between stages.
   - Support cancelling a pending target via `CancelPendingChangeAsync` without modifying the currently running worker count or `config/config.json`.
   - When recycling succeeds and `processing` briefly overlaps with new dequeue attempts, ensure the gate pauses/stops dequeueing before rebuilding (calling `SendStop` / disposing the old server before starting the new server) so worker counts never temporarily double to `old + new`.

### 3.3 Persistence, Audit Attribution & Live UI Sync
1. **Configuration Persistence:** Persist updated `MaxConcurrentInferenceTasks` via [`ILlmConfigurationWriter`](../../src/NightCodeForge.Infrastructure/Configuration/LlmConfigurationWriter.cs) to `config/config.json` (preserving all other LLM and non-LLM sections). Keep `IOptionsMonitor<LlmProviderOptions>` in sync immediately without requiring a process restart.
2. **Audit Logging:** Log every applied, deferred, and cancelled concurrency change with explicit `changedBy` (`AuditActors.User`, `AuditActors.Cli` / validated `X-Ncf-Actor`, or future `AuditActors.Nightwatch` from [Step 12.34A](STEP_12_34A_NIGHTWATCH_DOMAIN_LEDGER_AND_ORCHESTRATOR_REACTIVE_TRIAGE.md)), previous worker count, target worker count, and mode (`Immediate` vs `ApplyWhenIdle`).
3. **`WorkerStateService` Live Refresh:** Ensure [`WorkerStateService`](../../src/NightCodeForge.Web/Services/WorkerStateService.cs) (which injects `IOptionsMonitor<LlmProviderOptions>` but does not yet subscribe to `OnChange`) reflects the updated `ConfiguredWorkerCount` immediately and raises `OnWorkerStateChanged` whenever `IOptionsMonitor<LlmProviderOptions>` reloads or `ILlmWorkerConcurrencyManager` finishes a recycle, so header/monitoring badges update across all connected Blazor circuits.
4. **Handoff & Showcase Parity:** Register a safe no-op/read-only implementation for Frozen Showcase mode so Showcase startup remains isolated from live Hangfire workers.

### 3.4 Settings UI (`OllamaRouterGatewayCard.razor`)
1. **Remove Restart Notice for Concurrency-Only Changes:** In [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor), stop displaying the `"Restart required"` badge and toast when only `MaxConcurrentInferenceTasks` changes. Keep the restart-required indicator strictly for `ProviderType` / endpoint changes until [Step 12.49A](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md) lands.
2. **Live Status & Deferred-Apply Controls:**
   - Display live `ActiveWorkerCount`, `ConfiguredWorkerCount`, and current `ProcessingJobCount` / `EnqueuedJobCount`.
   - When `processing == 0`: offer **Apply Now** for immediate restart-free resize.
   - When `processing > 0`: clearly explain that active inference is running, keep **Apply Now** disabled/blocked with rationale, and offer **Apply When Idle** (between stages) so operators can queue a resize safely without draining their backlog.
   - When `PendingTargetWorkerCount` is set: render a prominent pending-change banner (e.g., *"Scaling from 2 → 1 workers once active stage finishes"*) with a **Cancel** action.
3. **UI Architecture & CSS Hygiene (`AGENTS.md`):** Keep validation, status text formatting, and concurrency manager dispatch inside a dedicated UI helper/service under `src/NightCodeForge.Web/Services/` (not `.razor` `@code`). Place all styles in [`OllamaRouterGatewayCard.razor.css`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor.css) with zero inline `<style>` tags, zero static `style="..."` attributes, `theme.css` tokens, and 4-tier responsive breakpoints (`CssArchitectureGuardrailTests` green).

### 3.5 Control-Plane API & `ncf` CLI Integration
1. **Endpoints (Declarative `ControlPlanePolicies`, Standby `409` Guard):**
   - **`GET /api/v1/ops/concurrency`** (`.RequireAuthorization(ControlPlanePolicies.Read)`): returns `{ "activeWorkerCount", "configuredWorkerCount", "pendingTargetWorkerCount", "processingJobCount", "enqueuedJobCount", "canApplyImmediately", "minWorkerCount", "maxWorkerCount" }`.
   - **`PUT /api/v1/ops/concurrency`** (`.RequireAuthorization(ControlPlanePolicies.Admin)`): accepts `{ "workerCount": N, "applyWhenIdle": bool }`.
     - Returns `200 OK` (`status: "applied"`) when applied immediately.
     - Returns `202 Accepted` (`status: "pending"`) when queued via `applyWhenIdle: true` while `processing > 0`.
     - Returns `409 Conflict` (`INFERENCE_ACTIVE`) when `applyWhenIdle: false` and `processing > 0`, or `409 Conflict` (`INSTANCE_STANDBY`) in `Standby`.
     - Returns `400 Bad Request` (`INVALID_WORKER_COUNT`) when outside `1..16`.
   - **`DELETE /api/v1/ops/concurrency/pending`** (`.RequireAuthorization(ControlPlanePolicies.Admin)`): cancels a pending deferred resize (`200 OK`), or returns `404 Not Found` (`NO_PENDING_CHANGE`) if none exists.
   - **`PATCH /api/v1/settings/llm` Coordination ([Step 12.68C](STEP_12_68C_WORKSPACE_PROVISIONING_MEMORY_AND_DECLARATIVE_CONFIG_CLI.md)):** When a `PATCH /api/v1/settings/llm` request changes **only** `MaxConcurrentInferenceTasks`, route it through `ILlmWorkerConcurrencyManager` (`applyWhenIdle: false`) and return `restartRequired: false`. Provider/endpoint edits continue returning `restartRequired: true`.
2. **CLI (`ncf ops concurrency`):**
   - **`ncf ops concurrency [--json]`**: queries `GET /api/v1/ops/concurrency` and prints active, configured, pending, processing, and enqueued counts.
   - **`ncf ops concurrency <N> [--when-idle] [--json]`**: invokes `PUT /api/v1/ops/concurrency` (HTTP-only, source-generated JSON DTOs, `--as user|agent` attribution, exit `0` on applied/pending, `1` on conflict/API error, `2` on invalid `<N>`).
   - **`ncf ops concurrency --cancel-pending [--json]`**: invokes `DELETE /api/v1/ops/concurrency/pending`.

---

## 4. Deliverables & Testing Checklist (DoD)

- [ ] **Core & Infrastructure (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`):**
  - [ ] Define `ILlmWorkerConcurrencyManager`, snapshot DTO, and `LlmConcurrencyUpdateBlockedException` / validation exception in `NightCodeForge.Core` (zero optional constructor params, `<= 10` params).
  - [ ] Implement flat-pool live recycle reusing [`GracefulHangfireServerHostedService`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/GracefulHangfireServerHostedService.cs) lifecycle semantics without altering `HangfireQueues.InferenceQueues` or `NCF-Utility-Worker`.
  - [ ] Enforce `processing == 0` (preserving enqueued jobs), strict `1..16` range check, Handoff `Standby` refusal, mutual exclusion preventing overlapping `old + new` servers, `applyWhenIdle` pending target execution between stages, cancellation, `ILlmConfigurationWriter` persistence, and audit logging.
  - [ ] Wire Showcase safe stub/read-only implementation.
- [ ] **Web UI (`NightCodeForge.Web`):**
  - [ ] Update [`WorkerStateService`](../../src/NightCodeForge.Web/Services/WorkerStateService.cs) to emit live `OnWorkerStateChanged` on concurrency reload.
  - [ ] Update [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor) (+ helper service & `.razor.css`) removing `"Restart required"` for concurrency-only edits, displaying live active/configured/processing/enqueued counts, **Apply When Idle**, and pending target banner with **Cancel**.
- [ ] **Control-Plane API & CLI (`NightCodeForge.Web`, `NightCodeForge.Cli`):**
  - [ ] Add `GET /api/v1/ops/concurrency`, `PUT /api/v1/ops/concurrency`, and `DELETE /api/v1/ops/concurrency/pending` with declarative `ControlPlanePolicies`, Standby `409` guards, and `PATCH /api/v1/settings/llm` concurrency-only `restartRequired: false` routing.
  - [ ] Add HTTP-only `ncf ops concurrency [<N>] [--when-idle] [--cancel-pending] [--json]`.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit/integration tests verifying immediate resize (`processing == 0` with `enqueued > 0` preserved), `409 INFERENCE_ACTIVE` rejection (`processing > 0`, `applyWhenIdle: false`), deferred `applyWhenIdle: true` firing automatically once `processing` reaches `0`, pending target replacement & cancellation, Standby refusal, out-of-range `1..16` rejection, and `NCF-Utility-Worker` uninterrupted.
  - [ ] API integration tests (`401`/`403` for `api:read`/`api:tasks` on `PUT`/`DELETE`, `409` Standby, `200`/`202`/`404`/`400`), CLI tests (`--json`, exit codes), bUnit component tests for `OllamaRouterGatewayCard`, `CssArchitectureGuardrailTests`, and `ConstructorParameterCeilingTests`.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) at wave end per [AGENTS.md](../../AGENTS.md).
