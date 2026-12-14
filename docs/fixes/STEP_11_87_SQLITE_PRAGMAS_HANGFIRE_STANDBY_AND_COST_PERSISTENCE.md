# 🗄️ Step 11.87: SQLite PRAGMAs, Hangfire Standby Isolation & Persistent Cloud Usage

> **Bug Fix & Persistence Hardening Step (Per-Connection SQLite Tuning, Standby Worker Safety & Crash-Safe Cloud Spend)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `M5`, `M6`, `M7`  
> *Target Release:* `v0.1.1` / `v0.2`  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Completed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

Under concurrent inference (`MaxConcurrentInferenceTasks > 1`), Handoff Standby transitions, and mid-stage host crashes, three persistence/background-job gaps emerge:
1. **`M5` — Per-Connection SQLite PRAGMAs & Hangfire 10s Timeout:** `AppDbContext.EnsureDatabaseCreatedAndWalAsync` applies `PRAGMA synchronous = NORMAL` and `PRAGMA busy_timeout = 30000` only on startup's connection (with no `DbConnectionInterceptor`), so subsequent EF Core connections revert `synchronous` to `FULL` (though `Default Timeout=30` in `Microsoft.Data.Sqlite` provides a 30s managed busy-retry loop). Meanwhile, `HangfireConfigurationExtensions` passes a raw DB path to `UseSQLiteStorage(string, ...)` because `Hangfire.Storage.SQLite` uses `SQLite-net`—silently falling back to `SQLite-net`'s hardcoded `BusyTimeout = 10s`.
2. **`M6` — Hangfire Processing Servers Active in Handoff `Standby` Mode:** `Program.cs` skips Hangfire processing servers only in Showcase mode, not `Standby`. Moreover, `IdeationDraftPruningService` (`ideation-draft-pruning`) lacks any `IsStandby` or `IsPaused` guard and can delete expired Draft tasks and markdown files on a handed-off node.
3. **`M7` — In-Memory-Only `OpenAiSessionUsageStore`:** `OpenAiSessionUsageStore` keeps per-call USD spend exclusively in memory until `SaveTranscriptAsync` completes, losing all pre-crash spend if the host crashes mid-stage and resumes in-place.

---

## 2. Required Behaviors & Constraints

### 2.1 Per-Connection EF Core SQLite PRAGMAs & 30s Hangfire `BusyTimeout` (`M5`)
- **Affected Files:** [`AppDbContext.cs`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs), [`AppDbContextFactory.cs`](../../src/NightCodeForge.Infrastructure/Data/AppDbContextFactory.cs), [`HandoffDatabaseApplier.cs`](../../src/NightCodeForge.Infrastructure/Handoff/HandoffDatabaseApplier.cs), [`ServiceCollectionExtensions.cs`](../../src/NightCodeForge.Infrastructure/ServiceCollectionExtensions.cs), [`HangfireConfigurationExtensions.cs`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs)
- **Requirements:**
  1. Register a stateless singleton EF Core `DbConnectionInterceptor` consistently across `AppDbContext` `UseSqlite` sites (`ServiceCollectionExtensions`, `HandoffDatabaseApplier`, `AppDbContextFactory`)—avoiding `ManyServiceProvidersCreatedWarning`—that overrides **both** `ConnectionOpened` and `ConnectionOpenedAsync` so every opened `SqliteConnection` executes `PRAGMA synchronous = NORMAL;`, `PRAGMA busy_timeout` using `AppDbContext.SqliteBusyTimeoutSeconds` (no magic `30000`), and `PRAGMA foreign_keys = ON;` (keeping `PRAGMA journal_mode = WAL;` exclusively in `AppDbContext.EnsureDatabaseCreatedAndWalAsync`, and verifying no existing test fixtures insert orphaned child rows).
  2. Configure `Hangfire.Storage.SQLite` via `UseSQLiteStorage(SQLiteDbConnectionFactory, ...)` with `BusyTimeout = TimeSpan.FromSeconds(30)` rather than passing the bare path string with a hardcoded 10s `BusyTimeout`, **explicitly preserving `SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex` and `storeDateTimeAsTicks: true`** so multi-worker Hangfire thread safety is not compromised, and keeping `:memory:` connection strings (used by Hangfire tests) supported.

### 2.2 Suppress Hangfire Processing in `Standby` Mode & Guard Background Pruning (`M6`)
- **Affected Files:** [`Program.cs`](../../src/NightCodeForge.Web/Program.cs), [`HangfireConfigurationExtensions.cs`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs), [`GracefulHangfireServerHostedService.cs`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/GracefulHangfireServerHostedService.cs), [`IdeationDraftPruningService.cs`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/IdeationDraftPruningService.cs)
- **Requirements:**
  1. Because `AddNightCodeForgeHangfireServers` runs before `builder.Build()`, wrap the Hangfire server factory (`Func<IHostedService>`) in `HangfireConfigurationExtensions.WrapHangfireHostedServices` and inject `IInstanceOwnershipStore` into `GracefulHangfireServerHostedService` (3 → 4 constructor parameters). Skip instantiating/starting inner Hangfire servers (`NCF-LLM-Inference-Worker` and `NCF-Utility-Worker`) during `GracefulHangfireServerHostedService.StartAsync` when booting in Handoff `Standby` mode.
  2. Handle runtime `OwnershipChanged` transitions in-process behind a `SemaphoreSlim` (matching `TailscaleServeHostedService`):
     - On `Active → Standby`: stop and dispose **only** the active inner Hangfire server instances—**never** invoke `TaskCancellationManager.NotifyHostShuttingDown()` (because `_isHostShuttingDown` is irreversible while the Web UI remains running; invoke `NotifyHostShuttingDown()` only during host `StopAsync`).
     - On `Standby → Active` (e.g., `HandoffWebService.ReclaimOwnership()` or `HandoffWebService.ExportAsync` Taildrop rollback): recreate and start fresh inner Hangfire server instances from the wrapped factory when the hosted service is started and not stopping/disposed.
  3. Add explicit `_ownershipStore.IsStandby || _operationsControlService.IsPaused` guards at the entry point of `IdeationDraftPruningService.PruneExpiredDraftsAsync` (7 → 9 constructor parameters, within `AGENTS.md`'s 10-param ceiling; `GitHubIssueSyncService` and `GitHubTaskMirrorService` already guard) so no background pruning mutates DB or disk state on a handed-off node.

### 2.3 Persist Incremental Cloud Spend Across Mid-Stage Crashes (`M7`)
- **Affected Files:** [`IOpenAiSessionUsageStore.cs`](../../src/NightCodeForge.Core/Inference/IOpenAiSessionUsageStore.cs), [`OpenAiSessionUsageStore.cs`](../../src/NightCodeForge.Core/Inference/OpenAiSessionUsageStore.cs), [`IOllamaRouterGatewayService.cs`](../../src/NightCodeForge.Core/Interfaces/IOllamaRouterGatewayService.cs), [`OpenAiCompatibleGatewayService.cs`](../../src/NightCodeForge.Infrastructure/Inference/OpenAiCompatibleGatewayService.cs), [`InferenceServiceCollectionExtensions.cs`](../../src/NightCodeForge.Infrastructure/InferenceServiceCollectionExtensions.cs), [`ServiceCollectionExtensions.cs`](../../src/NightCodeForge.Infrastructure/ServiceCollectionExtensions.cs), [`TelemetryChatClient.cs`](../../src/NightCodeForge.Agents/Inference/TelemetryChatClient.cs), [`CrucibleConversationCoordinator.cs`](../../src/NightCodeForge.Agents/Crucible/CrucibleConversationCoordinator.cs), [`IdeationConversationCoordinator.cs`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs), [`AppDbContext.cs`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs), [`Migrations`](../../src/NightCodeForge.Infrastructure/Migrations)
- **Requirements:**
  1. **DI Boundaries & Constructor Ceiling:** `OpenAiSessionUsageStore` is a Singleton in `NightCodeForge.Core` (with no EF Core dependency), while DB-free hosts (`NightCodeForge.Benchmark.Cli` and unit tests) call `AddNightCodeForgeInference` / `AddNightCodeForgeAgents` without registering `IDbContextFactory<AppDbContext>`. Register the SQLite-backed durable checkpoint store in `AddNightCodeForgeCoreAndInfrastructure` while retaining the in-memory store for DB-free hosts (with zero optional/nullable service constructor parameters per `AGENTS.md`). Furthermore, `IdeationConversationCoordinator` is already at **10/10** constructor parameters per `AGENTS.md` and **must not** add an 11th parameter—interact via `ILlmGatewayService` or resolve scoped services via `_scopeFactory`.
  2. **Schema & EF Core Migration:** Add an EF Core migration (dynamically discovered by `SqliteSnapshotService.GetKnownEfMigrationIds()` for `HandoffManifest.LatestEfMigrationId`) and register a corresponding migration ID constant and `sqlite_master` table check in `AppDbContext.BaselineExistingPreMigrationDatabaseAsync`. Key the checkpoint table by normalized `SessionId` (`LlmSessionIds.ForStage` / `ForIdeation`) with **no foreign keys** to `Tasks` or `Conversations` so transient/synthetic session IDs and pruning remain valid under `PRAGMA foreign_keys = ON`.
  3. **Crash-Safe Watermark Accounting Contract (No Zeroing or Double-Counting):** Persist both cumulative totals (`Accumulated*`) and flushed watermark totals (`Flushed*`) per `SessionId` so that:
     - On each LLM call (`RecordCall`), atomically increment `Accumulated*` in memory and SQLite (using short-lived `IDbContextFactory<AppDbContext>` contexts, thread-safe with no C# `lock` across `await`) without advancing `Flushed*`.
     - At run/turn start (`CrucibleConversationCoordinator.BeginAsync` / `IdeationConversationCoordinator.TryGetBaselineUsageAsync`), capture baseline from the **flushed watermark** for `OpenAiCompatible` (leaving `OllamaRouter` unchanged).
     - At run/turn end (`SaveTranscriptAsync` / `CaptureAndPersistSessionUsageDeltaAsync`), compute `delta = SessionUsageDelta.Compute(finalAccumulated, baseline)`, persist `UpdateConversationUsageAsync` (feeding downstream `CrucibleAgentHarness.CurrentMetrics()` → `TaskOrchestrator` → `StageExecutionRecord.Cost` / `ActualCloudCost`), and **only after DB persistence succeeds**, advance `Flushed*` to `finalAccumulated`.
     - **TTL Guard:** Unflushed crash checkpoints (`Accumulated > Flushed`) must not expire under the 24h `DefaultSessionTtl`; only fully flushed idle entries may expire/be pruned.

---

## 3. Non-Goals / Out of Scope

- Changing `OpenAiCallCostCalculator` pricing discovery mechanics (covered by allowlist warmup in [Step 11.78](STEP_11_78_CLOUD_OPENAI_DEFAULTS_ALLOWLIST_AND_CAPABILITIES.md)).
- Applying runtime `DbConnectionInterceptor` / Hangfire concurrency hardening to single-process `NightCodeForge.Showcase.Cli` SQLite helpers (`ShowcaseBundleTokenResolver`, `ShowcaseSnapshotPipeline`, `ShowcaseHangfireSeeder`).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Agents.Tests`):**
   - [x] `M5`: Verify `DbConnectionInterceptor` applies `synchronous = NORMAL`, `busy_timeout = 30000`, and `foreign_keys = ON` on both sync and async newly opened EF Core SQLite connections across `UseSqlite` configurations (with zero `ManyServiceProvidersCreatedWarning`), and Hangfire storage configures a 30s `BusyTimeout` while preserving `SQLiteOpenFlags.FullMutex`, `storeDateTimeAsTicks: true`, and `:memory:` support.
   - [x] `M6`: Verify `GracefulHangfireServerHostedService` does not start Hangfire servers in `Standby` mode, runtime `Active → Standby` stops Hangfire without calling `NotifyHostShuttingDown()` (keeping `TaskCancellationManager.IsHostShuttingDown == false`), runtime `Standby → Active` recreates and starts fresh Hangfire server instances, and `IdeationDraftPruningService` becomes a no-op when `IsStandby` or `IsPaused` is `true`.
   - [x] `M7`: Verify simulated crash-and-resume and HITL pause-and-resume preserve pre-crash `OpenAiSessionUsageStore` USD totals from SQLite via the EF-migrated checkpoint store (even past 24h for unflushed checkpoints) without `SessionUsageDelta` zeroing or double-counting in `CrucibleConversationCoordinator`, `IdeationConversationCoordinator`, or `StageExecutionRecord`, and verify DB-free hosts using `AddNightCodeForgeInference` / `AddNightCodeForgeAgents` continue working without `IDbContextFactory<AppDbContext>`.
2. **Regression Gate:**
   - [x] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
