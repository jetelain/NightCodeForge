# 🗄️ Step 11.87: SQLite PRAGMAs, Hangfire Standby Isolation & Persistent Cloud Usage

> **Bug Fix & Persistence Hardening Step (Per-Connection SQLite Tuning, Standby Worker Safety & Crash-Safe Cloud Spend)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Source Audit:* [v0.1.0 Mainstream Readiness Audit](../V0_1_MAINSTREAM_READINESS_AUDIT.md)  
> *Audit IDs:* `M5`, `M6`, `M7`  
> *Target Release:* `v0.1.1` / `v0.2`  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Proposed  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests)  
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
  1. Register an EF Core `DbConnectionInterceptor` consistently across `AppDbContext` `UseSqlite` sites (`ServiceCollectionExtensions`, `HandoffDatabaseApplier`, `AppDbContextFactory`) so every opened `SqliteConnection` executes `PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 30000; PRAGMA foreign_keys = ON;`.
  2. Configure `Hangfire.Storage.SQLite` via `UseSQLiteStorage(SQLiteDbConnectionFactory, ...)` with `BusyTimeout = TimeSpan.FromSeconds(30)` rather than passing the bare path string with a hardcoded 10s `BusyTimeout`, **explicitly preserving `SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex` and `storeDateTimeAsTicks: true`** so multi-worker Hangfire thread safety is not compromised.

### 2.2 Suppress Hangfire Processing in `Standby` Mode & Guard Background Pruning (`M6`)
- **Affected Files:** [`Program.cs`](../../src/NightCodeForge.Web/Program.cs), [`GracefulHangfireServerHostedService.cs`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/GracefulHangfireServerHostedService.cs), [`IdeationDraftPruningService.cs`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/IdeationDraftPruningService.cs)
- **Requirements:**
  1. Because `AddNightCodeForgeHangfireServers` runs before `builder.Build()`, keep the hosted service registered and check `_ownershipStore.IsStandby` inside `GracefulHangfireServerHostedService.StartAsync` so `NCF-LLM-Inference-Worker` and `NCF-Utility-Worker` do not start when booting in Handoff `Standby` mode.
  2. When transitioning into `Standby` at runtime via `OwnershipChanged`, stop/dispose **only** the active Hangfire server instances—**never** invoke `TaskCancellationManager.NotifyHostShuttingDown()` (because `_isHostShuttingDown` is irreversible while the Web UI remains running). Also define behavior for in-process `HandoffWebService.ReclaimOwnership()` (`Standby → Active` must either recreate and start fresh Hangfire server instances or require a supervised restart).
  3. Add explicit `_ownershipStore.IsStandby || _operationsControlService.IsPaused` guards at the entry point of `IdeationDraftPruningService.PruneExpiredDraftsAsync` (7 → 9 constructor parameters, within `AGENTS.md`'s 10-param ceiling) so no background pruning mutates DB or disk state on a handed-off node.

### 2.3 Persist Incremental Cloud Spend Across Mid-Stage Crashes (`M7`)
- **Affected Files:** [`OpenAiSessionUsageStore.cs`](../../src/NightCodeForge.Core/Inference/OpenAiSessionUsageStore.cs), [`TelemetryChatClient.cs`](../../src/NightCodeForge.Agents/Inference/TelemetryChatClient.cs), [`CrucibleConversationCoordinator.cs`](../../src/NightCodeForge.Agents/Crucible/CrucibleConversationCoordinator.cs), [`IdeationConversationCoordinator.cs`](../../src/NightCodeForge.Agents/Ideation/IdeationConversationCoordinator.cs), [`AppDbContext.cs`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs)
- **Requirements:**
  1. Because `OpenAiSessionUsageStore` is a Singleton in `NightCodeForge.Core` (with no EF Core dependency) keyed by `sessionId` (`LlmSessionIds.ForStage` / `ForIdeation`) and is consumed by `CrucibleConversationCoordinator` and `IdeationConversationCoordinator` (which capture `BaselineUsage` at run start and apply `SessionUsageDelta.Compute` at run end), introduce an Infrastructure-backed durable session-usage checkpoint store + **EF Core migration** (`AppDbContext` uses `Database.MigrateAsync()` and `HandoffManifest.LatestEfMigrationId`) to persist accumulated USD cost and token increments per session ID on each recorded LLM call.
  2. **Crash-Safe Accounting Contract (No Zeroing or Double-Counting):** Track durable accumulated session usage and *already-flushed baseline* cleanly so that:
     - When a crashed stage or ideation session resumes in-place, pre-crash spend is rehydrated into `OpenAiSessionUsageStore` and preserved in both `Conversation` totals and `StageExecutionRecord.Cost`, and
     - `SessionUsageDelta.Compute(finalUsage, baselineUsage)` never subtracts pre-crash spend back to zero and never double-counts calls already checkpointed to SQLite.

---

## 3. Non-Goals / Out of Scope

- Changing `OpenAiCallCostCalculator` pricing discovery mechanics (covered by allowlist warmup in [Step 11.78](STEP_11_78_CLOUD_OPENAI_DEFAULTS_ALLOWLIST_AND_CAPABILITIES.md)).

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`):**
   - `M5`: Verify `DbConnectionInterceptor` applies `synchronous = NORMAL`, `busy_timeout = 30000`, and `foreign_keys = ON` on newly opened EF Core SQLite connections across `UseSqlite` configurations, and Hangfire storage configures a 30s `BusyTimeout` while preserving `SQLiteOpenFlags.FullMutex` and `storeDateTimeAsTicks: true`.
   - `M6`: Verify `GracefulHangfireServerHostedService` does not start Hangfire servers in `Standby` mode, runtime `Standby` transition stops Hangfire without calling `NotifyHostShuttingDown()` (keeping `TaskCancellationManager.IsHostShuttingDown == false`), and `IdeationDraftPruningService` becomes a no-op when `IsStandby` or `IsPaused` is `true`.
   - `M7`: Verify simulated crash-and-resume preserves pre-crash `OpenAiSessionUsageStore` USD totals from SQLite via the EF-migrated checkpoint store without `SessionUsageDelta` zeroing or double-counting in `CrucibleConversationCoordinator`, `IdeationConversationCoordinator`, or `StageExecutionRecord`.
2. **Regression Gate:** Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
