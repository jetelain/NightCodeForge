# ⚡ Step 12.49B: Hot-Change Concurrency & 3-Tier (L/M/S) Hangfire Inference Workers

> **Feature Implementation Step — Live Concurrency Tuning & Tiered Fleet Dispatch**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Dependencies:* [Step 12.49A: Hot-Swap LLM Provider & Live Options Reload](STEP_12_49A_HOT_SWAP_LLM_PROVIDER_AND_LIVE_OPTIONS_RELOAD.md) | [Step 12.73: Hot-Change Flat Inference Concurrency (Live GPU Scaling)](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md)  
> *Related Steps:* [Step 12.25A: Configurable N-Worker LLM Inference Concurrency](../archive/phase-12/STEP_12_25A_CONCURRENT_INFERENCE_WORKERS_AND_MULTI_TASK_TELEMETRY.md) | [Step 12.25B: Multi-Worker Telemetry UI & Concurrency Settings](../archive/phase-12/STEP_12_25B_MULTI_WORKER_TELEMETRY_UI_AND_CONCURRENCY_SETTINGS.md) | [Step 12.29: Smart Router Model Preload & Context Intent](../archive/phase-12/STEP_12_29_SMART_ROUTER_MODEL_PRELOAD_AND_CONTEXT_INTENT.md) | [Step 12.5B: Task Difficulty & Role Escalation Matrix](../archive/phase-12/STEP_12_5B_TASK_DIFFICULTY_AND_ROLE_ESCALATION_MATRIX.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Web.Tests`  
> *Status:* Deferred (`v0.4+` — flat `1..16` hot concurrency extracted to [Step 12.73](STEP_12_73_HOT_CHANGE_FLAT_INFERENCE_CONCURRENCY.md) in `v0.2`; heterogeneous L/M/S fleet need superseded by Qwen 4 and internal benchmark results) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Steps 12.25A and 12.25B introduced multi-worker inference (`MaxConcurrentInferenceTasks`, `1..16`), but two concurrency limitations remain:

1. **Startup-Fixed Worker Pool:** [`HangfireConfigurationExtensions.AddNightCodeForgeHangfireServers`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs) registers a single static `BackgroundJobServer` (`NCF-LLM-Inference-Worker`) with a startup-fixed `WorkerCount`. Changing concurrency requires restarting NightCodeForge.
2. **Flat Worker Pool on Heterogeneous Multi-Node Fleets:** When running behind `OllamaRouter` across heterogeneous nodes (for example: 1 large node capable of `Ornith-1.5-122B`, 2 nodes capable of `Qwen3.8-27B`, and all 3 nodes capable of `Flint`), a single flat `WorkerCount = 3` pool has two failure modes:
   - It can dispatch 2 or 3 concurrent `Ornith-1.5-122B` jobs even though only 1 node can host it.
   - It can dispatch a `Qwen3.8-27B` or `Flint` job onto the single `Ornith`-capable node even when an `Ornith` job is ready and waiting in the queue.

This step keeps **Hangfire's battle-tested execution, persistence, observability, and error-handling infrastructure** while introducing:
- **Hot-changeable LLM worker concurrency & topology** (gated on idle and empty inference queues so Hangfire servers recycle cleanly with zero in-flight interruption).
- **Fixed 3-tier (`L` / `M` / `S`) model-capability workers and queues** that guarantee per-tier feasibility and enforce scarcity-first dispatch (never occupying an `L`-capable worker with `M`/`S` work while an `L` job is waiting).

---

## 2. Current Baseline & Scoping Guardrails

### 2.1 Existing Building Blocks
- [`HangfireConfigurationExtensions`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs) and [`GracefulHangfireServerHostedService`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/GracefulHangfireServerHostedService.cs) manage `NCF-LLM-Inference-Worker` and `NCF-Utility-Worker`.
- [`HangfireQueues`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireQueues.cs) and [`HangfireTaskJobQueue`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireTaskJobQueue.cs) enqueue `ITaskOrchestrator.ProcessTaskAsync` jobs across priority-ordered queues (`llm-urgent`, `llm-code-review`, `llm-implementation`, `llm-task-review`, `llm-inference`).
- [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs) runs multi-stage cohorts and already implements cooperative yielding (`CohortExitReason.Yielded`) between stages when higher-priority work arrives.
- [`ModelCapabilityProfile`](../../src/NightCodeForge.Core/Inference/ModelCapabilityProfile.cs) and [`LlmProviderOptions.FindModelProfile`](../../src/NightCodeForge.Core/Inference/LlmProviderOptions.cs) already match per-model overrides by longest case-insensitive substring.
- [`WorkerStateService`](../../src/NightCodeForge.Web/Services/WorkerStateService.cs) and [`DevQueueService`](../../src/NightCodeForge.Web/Services/DevQueueService.cs) expose active worker counts and Hangfire queue snapshots to the Web UI.

### 2.2 Explicit Scoping Guardrails
- **Fixed 3-Tier Model (`L` / `M` / `S`):** Models map onto three fixed capability tiers (`Large`, `Medium`, `Small`) rather than creating unbounded dynamic per-model Hangfire queues.
- **Idle & Empty Queues Precondition:** All live worker count / tier topology updates require zero processing and zero enqueued LLM inference jobs; dynamic mid-flight server resizing and live cross-queue job migration are out of scope.
- **Independent Utility Worker:** `NCF-Utility-Worker` (`WorkerCount = 4` on `default`) remains untouched and uninterrupted across LLM topology reloads.

---

## 3. Required Behaviors & Constraints

### 3.1 Model Concurrency Tier Domain & Topology Configuration
1. **Named Tier Enum:** Define an explicit concurrency tier enum in `NightCodeForge.Core` (`ModelConcurrencyTier`: `Small` / `S`, `Medium` / `M`, `Large` / `L`) — zero magic strings or numbers.
2. **Per-Model Tier Mapping (`ModelCapabilityProfile`):**
   - Extend [`ModelCapabilityProfile`](../../src/NightCodeForge.Core/Inference/ModelCapabilityProfile.cs) with an optional `ModelConcurrencyTier? ConcurrencyTier` resolved through the existing longest case-insensitive substring matching (`LlmProviderOptions.FindModelProfile`).
   - Models without an explicit profile or `ConcurrencyTier` fall back to a single documented default tier (`Small` / `S`), so unconfigured setups require zero manual tier assignment.
3. **3-Tier Worker Topology Counts (`LlmProviderOptions`):**
   - Represent worker counts per capability tier (`L`, `M`, `S`), each non-negative (`>= 0`), with total `L + M + S` clamped within `[MinConcurrentInferenceTasks, MaxConcurrentInferenceTasksLimit]` (`1..16`).
   - **Effective Capacity Invariants:**
     - `L` workloads may run only on `L` workers → max concurrent `L` jobs = `L`.
     - `M` workloads may run on `L` or `M` workers → max concurrent `M` jobs = `L + M` (and concurrent `L + M` ≤ `L + M`).
     - `S` workloads may run on `L`, `M`, or `S` workers → max concurrent `S` jobs = `L + M + S` (and total concurrent LLM jobs = `L + M + S`).
     - *Reference example (`L = 1, M = 1, S = 1`):* `Ornith-1.5-122B` (`L`) ≤ 1, `Qwen3.8-27B` (`M`) ≤ 2, `Flint` (`S`) ≤ 3, `Ornith + Qwen3.8` ≤ 2, total ≤ 3.
4. **Simple / Homogeneous Mode:** For Standalone Ollama, OpenAI-Compatible, or homogeneous multi-GPU setups that do not split nodes by model size, configuring a single total concurrency `N` maps directly to `L = N, M = 0, S = 0` — running one `L`-class server of `N` workers without special-case dispatch code.
5. **Fail-Fast Capacity Validation:** Configuration persistence and enqueue-time validation MUST reject or fail fast when an active/configured model maps to a tier with zero capable workers (e.g., an `L`-tier model configured while `L == 0`, or an `M`-tier model configured while `L + M == 0`), surfacing a clear domain error rather than letting jobs sit unpolled in Hangfire.

### 3.2 Fixed 12-Queue Hangfire Layout & Scarcity-First Polling Order
1. **Tiered Queue Partitioning:** Define named lowercase ASCII (`[a-z0-9_-]`) queue constants in [`HangfireQueues`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireQueues.cs) partitioning all four priority tiers across `L`, `M`, and `S`:
   - Urgent: `llm-urgent-l`, `llm-urgent-m`, `llm-urgent-s`
   - Code Review: `llm-code-review-l`, `llm-code-review-m`, `llm-code-review-s`
   - Implementation: `llm-implementation-l`, `llm-implementation-m`, `llm-implementation-s`
   - Task Review: `llm-task-review-l`, `llm-task-review-m`, `llm-task-review-s`
   - Legacy/upgrade queues (`llm-urgent`, `llm-code-review`, `llm-implementation`, `llm-task-review`, `llm-inference`) MUST either be migrated cleanly at startup to the appropriate tiered queues or drained by the highest active server tier so no existing queued work is orphaned.
   - `llm-urgent` MUST be split by tier so an `S`-only worker can never dequeue an `L` urgent job.
2. **Up to Three Lightweight Hangfire LLM Servers:** Instantiate one lightweight (`IsLightweightServer = true`) Hangfire `BackgroundJobServer` per tier whose configured worker count is `> 0` (omit servers whose count is `0`):
   - **`NCF-LLM-Worker-L`** (`WorkerCount = L`):
     `[llm-urgent-l, llm-urgent-m, llm-urgent-s, llm-code-review-l, llm-implementation-l, llm-task-review-l, llm-code-review-m, llm-implementation-m, llm-task-review-m, llm-code-review-s, llm-implementation-s, llm-task-review-s]`
     *(Preserves P1 Urgent preemption while ensuring normal `M` or `S` jobs are never dispatched to an `L` worker when any `L` job is ready.)*
   - **`NCF-LLM-Worker-M`** (`WorkerCount = M`):
     `[llm-urgent-m, llm-urgent-s, llm-code-review-m, llm-implementation-m, llm-task-review-m, llm-code-review-s, llm-implementation-s, llm-task-review-s]`
     *(Ensures `M` jobs are never bypassed for `S` jobs on `M` workers, and `L` jobs are never touched.)*
   - **`NCF-LLM-Worker-S`** (`WorkerCount = S`):
     `[llm-urgent-s, llm-code-review-s, llm-implementation-s, llm-task-review-s]`
3. **Server Naming & Lifecycle Safety:** Server options MUST preserve `ShutdownTimeout`, `StopTimeout`, `InvisibilityTimeout`, and graceful shutdown cancellation semantics from [`HangfireConfigurationExtensions`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs) and [`GracefulHangfireServerHostedService`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/GracefulHangfireServerHostedService.cs).

### 3.3 Managed Hangfire LLM Server Lifecycle & Live Reload
1. **Managed Server Host (`LlmHangfireServerManager`):** Replace static `AddHangfireServer` registration of `NCF-LLM-Inference-Worker` with a managed `IHostedService` owning the active `L` / `M` / `S` `BackgroundJobServer` instances while keeping `NCF-Utility-Worker` separate.
2. **Idle & Empty Inference Queues Gate:** Live concurrency/topology changes MUST acquire an async mutual-exclusion lock (`SemaphoreSlim`) and verify that **zero LLM inference jobs are processing AND zero LLM inference jobs are enqueued** across all inference queues (and zero autonomous tasks are active in `IWorkerStateService`). If active or queued inference work exists, fail fast with a dedicated domain exception / clear user-facing explanation without stopping or mutating the running servers.
3. **Clean Live Reload Sequence:** When the gate passes:
   - Stop and dispose the existing LLM `BackgroundJobServer` instances cleanly (`SendStop` + await shutdown).
   - Persist the validated `L` / `M` / `S` counts and `ModelProfiles` tier mappings to `config/config.json` (integrating with Step 12.49A's configuration pipeline so provider + topology changes can commit atomically in one save).
   - Instantiate and start the updated `L` / `M` / `S` `BackgroundJobServer` set (omitting `0`-count tiers).
   - Notify `WorkerStateService` so `ConfiguredWorkerCount` (`L + M + S`) refreshes live across connected clients.

### 3.4 Enqueue-Time Tier Resolution & Multi-Stage Cohort Handoff
1. **Enqueue-Time Model & Tier Resolution:**
   - Extend [`ITaskJobQueue`](../../src/NightCodeForge.Core/Workflow/ITaskJobQueue.cs) / [`HangfireTaskJobQueue`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireTaskJobQueue.cs) (and task-scheduling callers) to route each enqueued job into the `llm-{priority}-{l|m|s}` queue matching its next stage's required `ModelConcurrencyTier`.
   - Resolve the effective model using the task's current/initial stage, workspace `AgentProfile` overrides, `DifficultyOverrides`, and `LlmProviderOptions` defaults (`ArchitectModelId` / `CoderModelId` / `ExpertModelId` / `DefaultModelId`).
   - When the task's next stage is deterministic (e.g., Stage 2 build or Stage 4 test), look ahead to the **first upcoming agentic stage** in the pipeline so the job lands on a worker capable of running its next LLM stage.
   - Fail fast with a clear domain exception if the resolved tier has zero capable workers configured (`L == 0` for `L`, or `L + M == 0` for `M`).
2. **Worker Tier Tracking via Hangfire `IServerFilter`:**
   - Attach a Hangfire `IServerFilter` that reads the executing server's tier (`L` / `M` / `S` from server name or server tag) and populates an `AsyncLocal` execution context for the duration of `ITaskOrchestrator.ProcessTaskAsync`, keeping the serialized Hangfire job signature unchanged.
3. **Multi-Stage Cohort Cooperative Yielding (`TaskOrchestrator`):**
   - Inside [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs)'s cohort loop, before executing each **agentic** stage, compare the stage's required tier (`nextTier`) against the current worker's capability tier (`workerTier`) and reuse the existing `CohortExitReason.Yielded` cooperative yield mechanism under two conditions:
     1. **Mandatory Up-Tier Yield (`nextTier > workerTier`):** For example, a task that ran Implementation (`M`) on `NCF-LLM-Worker-M` and advances to Code Review (`L`). The `M` worker MUST NOT execute an `L` model stage; it yields and re-enqueues into the `L` queue so an `L` worker runs it.
     2. **Scarcity-Preserving Down-Tier Yield (`nextTier < workerTier` when higher-tier work is waiting):** For example, an `L` worker finishes Task Review (`L`) and reaches Implementation (`M` or `S`). If any higher-tier queue (up to `workerTier`) currently has enqueued jobs, the `L` worker yields and re-enqueues the task into the lower-tier queue so the `L` worker immediately picks up the waiting scarce-model job. If no higher-tier job is waiting, the `L` worker continues inline to avoid unnecessary re-enqueue overhead.
   - Deterministic stages (`build`, `test`, `format`, `sast`) run locally on CPU without requiring a GPU tier upgrade.

### 3.5 DevQueue Observability, Worker Telemetry & Settings UI
1. **`DevQueueService` Aggregation & Tier-Preserving Promotion:**
   - Update [`DevQueueService`](../../src/NightCodeForge.Web/Services/DevQueueService.cs) to aggregate `*-l`, `*-m`, and `*-s` queues back into the existing four priority buckets (`Urgent`, `Code Review`, `Implementation`, `Task Review`) in `/dev-queue` while surfacing each queued/processing job's `L` / `M` / `S` tier badge.
   - Update `PromoteToUrgentAsync` to preserve the job's tier (`llm-urgent-{l|m|s}`) rather than stripping its tier onto a single non-tiered urgent queue.
   - Update `HasUrgentJobsWaitingAsync` and `ReorderInferenceQueueByPriorityAsync` to inspect and reorder across all tiered inference queues.
2. **Live `WorkerStateService` Updates:**
   - Update [`WorkerStateService`](../../src/NightCodeForge.Web/Services/WorkerStateService.cs) to read `ConfiguredWorkerCount` (`L + M + S`) live from `IOptionsMonitor<LlmProviderOptions>` and emit `OnWorkerStateChanged` on topology reload so navigation badges and monitoring cards reflect the new worker count immediately without restart.
3. **Settings UI (`OllamaRouterGatewayCard.razor` & Model Tier Mapping):**
   - Remove the `"Restart required"` badge and restart-required toast for concurrency changes in [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor).
   - Provide controls for both:
     - **Simple total concurrency** (`L = N, M = 0, S = 0`) when tiering is disabled/not used, and
     - **3-Tier Fleet Worker Counts (`L`, `M`, `S`)** with a live computed capacity summary (e.g., `L: max 1 | M: max 2 | S: max 3 | Total: 3`).
   - Provide UI controls to assign `L` / `M` / `S` tiers to `ModelProfiles` entries (substring patterns or discovered models).
   - Enforce and display the idle/empty-queue readiness gate in Settings, clearly showing blocking active/queued inference counts if a topology change cannot yet be applied.
   - Keep presentation helpers in `NightCodeForge.Web.Services` / `Core` (not `.razor` `@code` blocks) and place all styling in colocated `*.razor.css` files with zero inline `<style>` tags or static `style="..."` attributes per [AGENTS.md](../../AGENTS.md).

---

## 4. Deliverables & Testing Checklist

- [ ] **Domain & Configuration (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Add `ModelConcurrencyTier` (`Small`, `Medium`, `Large`), extend `ModelCapabilityProfile` with `ConcurrencyTier`, and extend `LlmProviderOptions` with validated `L`/`M`/`S` worker counts (`1..16` total) and capacity validation helpers.
  - [ ] Define the 12 tiered queue constants and per-tier server polling order lists in [`HangfireQueues`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireQueues.cs).
- [ ] **Managed Hangfire Servers & Tiered Dispatch (`NightCodeForge.Infrastructure` & `NightCodeForge.Core`):**
  - [ ] Implement `LlmHangfireServerManager` (preserving graceful cancellation on shutdown) supporting live reload of `L` / `M` / `S` `BackgroundJobServer` instances gated by an async lock and strict idle/empty inference queue checks.
  - [ ] Update `ITaskJobQueue` / `HangfireTaskJobQueue` and scheduling call sites to resolve the target `ModelConcurrencyTier` (looking ahead past deterministic stages to the next agentic stage) and fail fast if zero capable workers exist.
  - [ ] Add the Hangfire `IServerFilter` + `AsyncLocal` worker-tier context and implement up-tier mandatory yield and scarcity-preserving down-tier yield in [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs).
- [ ] **Observability & Settings UI (`NightCodeForge.Web`):**
  - [ ] Update [`DevQueueService`](../../src/NightCodeForge.Web/Services/DevQueueService.cs) (and DevQueue UI components if needed for tier badges) to aggregate tiered queues, preserve tier on `PromoteToUrgentAsync`, and support `HasUrgentJobsWaitingAsync` / `ReorderInferenceQueueByPriorityAsync` across tiered queues.
  - [ ] Update [`WorkerStateService`](../../src/NightCodeForge.Web/Services/WorkerStateService.cs) to track `L + M + S` via `IOptionsMonitor` and raise `OnWorkerStateChanged` on live topology changes.
  - [ ] Update [`OllamaRouterGatewayCard.razor`](../../src/NightCodeForge.Web/Components/Settings/OllamaRouterGatewayCard.razor) (and helper/CSS files) to configure simple or `L` / `M` / `S` worker counts, configure per-model tier mappings, display effective tier caps, surface idle-queue readiness, and remove restart-required notices.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests verifying effective capacity invariants, `ModelCapabilityProfile` longest-substring tier matching + default tier fallback, and fail-fast validation when a configured model tier has `0` capable workers.
  - [ ] Unit/integration tests verifying `HangfireQueues` server polling order (urgent preemption, scarcity-first `L > M > S` ordering on `L` and `M` servers, strict exclusion of `L`/`M` on `S` server), `DevQueueService` aggregation, and tier-preserving `PromoteToUrgentAsync`.
  - [ ] Unit/integration tests verifying `LlmHangfireServerManager` live server creation/teardown across topology changes (including `0`-count tier omission and `L=N, M=0, S=0` homogeneous mode), fail-fast rejection when inference jobs are processing or enqueued, and `WorkerStateService` live `ConfiguredWorkerCount` updates.
  - [ ] Unit tests for `TaskOrchestrator` verifying mandatory up-tier yield (`M -> L`), scarcity-preserving down-tier yield (`L -> M` when an `L` job is queued), and inline continuation (`L -> M` when `L` queues are empty).
  - [ ] Component tests (`NightCodeForge.Web.Tests`) covering the tiered concurrency & model-tier Settings UI and readiness gate.
  - [ ] Run fast tests during development (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) and the full test suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
