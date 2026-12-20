# 🔄 Step 11.98: Hangfire Sleep/Restart Recovery, Non-Destructive Queue Cleanup, Runtime Orphan Reconciliation & Dashboard Queue Accuracy

> **Bug Fix & Resiliency Step (Non-Destructive Dead-Server Cleanup, Resumable In-Process Worker-Restart Cancellation, Periodic Runtime Orphan Reconciliation & Homepage Queue Accuracy)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.1.0` (Priority 5 — High)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Planned  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Web`](../../src/NightCodeForge.Web), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Infrastructure.Tests`](../../tests/NightCodeForge.Infrastructure.Tests), [`tests/NightCodeForge.Web.Tests`](../../tests/NightCodeForge.Web.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

In the live instance, following a machine sleep/resume cycle, Hangfire's `ServerHeartbeatProcess` considered the stale worker server dead and restarted the server **in-process** (same host PID, new `ServerId`). Because the host process itself never restarted, `StartupRecoveryService` did not run. That scenario exposed four interacting defects that permanently orphaned an unblocked `Open` task and silently stalled every downstream dependent task in the DAG:

1. **Destructive Dead-Server Job Purge in `DevQueueService`:** When Hangfire aborts a worker on a dead server and prepares to re-queue its job, the job can remain transiently in Hangfire's `Processing` list referencing the old `ServerId` while `WorkerCount = 1` on the new server is occupied by another task. A UI poll invoking `DevQueueService.GetSnapshotAsync()` → `MapProcessing()` (or `PurgeStaleProcessingJobsAsync()`) unconditionally calls `_backgroundJobClient.Delete(jobId)` on any `Processing` job whose `ServerId` is not in `activeServerIds`—deleting the only active Hangfire job of a still-runnable `Open` task without re-enqueueing it, permanently orphaning the task and blocking every downstream DAG dependent.
2. **Non-Resumable Handling of In-Process Hangfire Worker Cancellations in `TaskOrchestrator`:** When Hangfire cancels a worker during an in-process server restart (`IsPaused == false`, `IsCancelRequested == false`, `IsHostShuttingDown == false`), `TaskOrchestrator.ProcessTaskAsync` enters its generic `else` cancellation branch, marks the active `Conversation` and `StageExecutionRecord` as `Cancelled` (instead of `Interrupted`), omits `InterruptedStageId` / `InterruptedAgentProfileId`, and returns normally—discarding resumable conversation context and relying entirely on Hangfire re-queueing (which `DevQueueService` can then delete).
3. **No Runtime Recovery for Orphaned Runnable Tasks:** `StartupRecoveryService` only runs at process startup, and `TaskLifecycleMutationCoordinator.TryScheduleOpenTaskIfReadyAsync` excludes tasks where `HasExecutionRun == true`. Once a runnable `Open` task loses its Hangfire job while the host process remains alive, nothing ever re-enqueues it until a manual pipeline restart or process reboot.
4. **Misleading Homepage "Running & Next Scheduled Tasks" Fallback:** `HomeDashboardBuilder.BuildRunningAndNextTasks` fallback step (step 4) lists any `IsRunnable()` task from the repository as `Queued` even when Hangfire has zero jobs for it and even when the task is DAG-blocked on unclosed prerequisites, obscuring the fact that nothing is actually queued in Hangfire.

---

## 2. Required Behaviors & Constraints

### 2.1 Non-Destructive Dead-Server Stale Processing Handling (`DevQueueService`)
- **Affected Files:**
  [`DevQueueService.cs`](../../src/NightCodeForge.Web/Services/DevQueueService.cs)
- **Requirements:**
  1. **Preserve Cleanup for Genuinely Stale Dead-Server Jobs:** Continue deleting dead-server `Processing` jobs when the referenced task is missing, not `IsRunnable()`, or already superseded by a different `task.LastHangfireJobId` (keeping existing ghost-entry cleanup and test guarantees intact).
  2. **Never Orphan a Runnable Task on Dead-Server Cleanup:** Do not delete a dead-server `Processing` job that matches `task.LastHangfireJobId` for a still-runnable (`task.IsRunnable()`) task without ensuring recovery:
     - If global operations are paused (`OperationsControlService.IsPaused`), defer the task (`IsDeferredByPause = true`) instead of re-enqueueing it.
     - If the task has unclosed DAG prerequisites, do not re-enqueue it (clear/delete stale job references consistently with `StartupRecoveryService`).
     - If the task is runnable and unblocked, recover it safely—either leaving Hangfire's re-queued job intact or atomically replacing the dead job by re-enqueueing the task to its current stage's queue tier and persisting the new `LastHangfireJobId` under task/scheduling synchronization so concurrent UI polls cannot enqueue duplicate jobs.
  3. **Respect Constructor Parameter Ceiling:** `DevQueueService` already has 10 constructor parameters (`AGENTS.md` ceiling). Resolve any additional scoped collaborators via `IServiceScopeFactory` or extract a cohesive collaborator service rather than adding constructor parameters.

### 2.2 Resumable In-Process Worker-Restart Cancellation (`TaskOrchestrator`)
- **Affected Files:**
  [`TaskOrchestrator.cs`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs)
- **Requirements:**
  1. **Treat Unexpected Non-User, Non-Pause Cancellations as Recoverable:** When a stage is cancelled without an explicit user cancel (`!IsCancelRequested(task.Id)`) and without global pause (`!isPause`)—whether caused by host shutdown (`IsHostShuttingDown`) or an in-process Hangfire server restart / unexpected worker cancellation—preserve resumable execution state instead of recording a terminal cancellation:
     - Mark active running `Conversation` records as `StageExecutionStatus.Interrupted` (preserving turn history for rehydration) rather than `StageExecutionStatus.Cancelled`.
     - Persist `task.InterruptedStageId` and `task.InterruptedAgentProfileId` (and sync `PipelineDataJson`) while keeping the task in its runnable `Open` state.
  2. **Guarantee Re-Execution Without Duplicate Concurrency:** Ensure an unexpected non-shutdown worker cancellation does not leave the task permanently unscheduled if the dead worker's Hangfire job is deleted or not re-executed, coordinating cleanly with Hangfire re-queueing and runtime orphan reconciliation so the task resumes once a worker is free without creating duplicate concurrent executions.
  3. **Preserve Existing Explicit Cancel, Pause, and Shutdown Semantics:**
     - Explicit user cancellation remains terminal (`TaskOverallStatus.Cancelled`, pending questions skipped, conversations marked `Cancelled`).
     - Global pause continues to mark conversations `Interrupted` and set `IsDeferredByPause = true`.
     - Host shutdown continues to mark conversations `Interrupted` and persist `InterruptedStageId` / `InterruptedAgentProfileId` for `StartupRecoveryService`.

### 2.3 Periodic Runtime Orphaned-Task Reconciliation
- **Affected Files:**
  [`StartupRecoveryService.cs`](../../src/NightCodeForge.Core/Services/StartupRecoveryService.cs),
  [`TaskLifecycleMutationCoordinator.cs`](../../src/NightCodeForge.Core/Workflow/TaskLifecycleMutationCoordinator.cs),
  [`HangfireConfigurationExtensions.cs`](../../src/NightCodeForge.Infrastructure/BackgroundJobs/HangfireConfigurationExtensions.cs)
  (plus any cohesive hosted/recurring reconciler service in `NightCodeForge.Core`, `NightCodeForge.Infrastructure`, or `NightCodeForge.Web`).
- **Requirements:**
  1. **Share Recovery Logic Between Startup and Runtime:** Extract/share active-task recovery and conversation-rehydration logic between `StartupRecoveryService` and a lightweight periodic runtime reconciler (e.g., recurring job on the `default` utility queue or hosted timer service) so startup and runtime recovery cannot diverge.
  2. **Standby & Pause Guards:** Skip each reconciliation pass whenever instance ownership is `Standby` or `OperationsControlService.IsPaused` is `true`.
  3. **Detect Orphaned Runnable Tasks Regardless of `HasExecutionRun`:** Identify any runnable task (`IsRunnable()`, `!IsWaitingForHuman`, `!IsDeferredByPause`) whose prerequisites are all `Closed` and whose `LastHangfireJobId` is null/empty or inactive (`!_jobQueue.IsJobActive(task.LastHangfireJobId)`), including tasks orphaned mid-pipeline (`HasExecutionRun == true`) after an in-process Hangfire restart or job purge/expiry.
  4. **Lock-Safe Rehydration & Re-Enqueue:** Acquire the task/workspace lock (or skip if the task currently holds an active lock / is actively executing) to prevent racing with an in-flight worker, rehydrate any `Interrupted` conversation turns using the shared recovery logic, enqueue the task to its current stage queue tier (respecting priority/tier ordering), update `LastHangfireJobId`, and record an auditable `ExecutionLog` entry.
  5. **Idempotency & Blocked-Task Cleanup:** Never double-enqueue a task that already has an active Hangfire job or is actively executing. Clear/delete stale job references on DAG-blocked `Open` tasks consistently with `StartupRecoveryService`.

### 2.4 Accurate Homepage Scheduled-Task Fallback (`HomeDashboardBuilder`)
- **Affected Files:**
  [`HomeDashboardBuilder.cs`](../../src/NightCodeForge.Web/Services/HomeDashboardBuilder.cs)
- **Requirements:**
  1. **Exclude DAG-Blocked Tasks from Fallback Queue Display:** In `HomeDashboardBuilder.BuildRunningAndNextTasks` step 4 (repository fallback when Hangfire has fewer jobs than `MaxScheduledTasks`), do not present DAG-blocked `Open` tasks (tasks with unclosed prerequisites) as `Queued` when Hangfire has no jobs for them.
  2. **Distinguish Unqueued Fallback Tasks from Active Hangfire Jobs:** When unblocked runnable tasks appear via repository fallback between reconciliation ticks, ensure they are clearly distinguished from Hangfire-enqueued jobs rather than misreporting an empty queue as actively scheduled.

---

## 3. Non-Goals / Out of Scope

- Changing Hangfire's `WorkerCount` defaults or replacing `Hangfire.Storage.SQLite`.
- Auto-promoting `Suggested` prerequisite tasks (e.g., an `Open` task depending on a `Suggested` task must remain DAG-blocked until the user promotes/closes or removes that dependency).
- Modifying host OS power management or sleep-prevention policies.

---

## 4. Verification & Acceptance Criteria

1. **Unit & Integration Tests (`NightCodeForge.Core.Tests`, `NightCodeForge.Infrastructure.Tests`, `NightCodeForge.Web.Tests`):**
   - [ ] Verify in `DevQueueServiceTests` that dead-server `Processing` jobs for missing, non-runnable, or superseded tasks are still purged, while a dead-server `Processing` job matching `LastHangfireJobId` of a runnable unblocked task is recovered/re-enqueued (never orphaned), respects global pause and unclosed prerequisites, and does not enqueue duplicates across concurrent polls.
   - [ ] Verify in `TaskOrchestratorCancellationTests` that an unexpected non-user, non-pause, non-shutdown worker cancellation marks active conversations `Interrupted`, persists `InterruptedStageId` / `InterruptedAgentProfileId`, and leaves the task cleanly resumable without altering explicit user cancel or global pause behavior.
   - [ ] Verify in `StartupRecoveryTests` and new runtime orphan reconciliation tests that the runtime reconciler detects and re-enqueues orphaned runnable tasks (both `HasExecutionRun == false` and `HasExecutionRun == true`), rehydrates `Interrupted` conversation turns, skips DAG-blocked tasks, skips when `Standby` or globally paused, and does not duplicate already-active or currently locked jobs.
   - [ ] Verify in `HomeDashboardTests` that `BuildRunningAndNextTasks` does not list DAG-blocked `Open` tasks as `Queued` when Hangfire has no jobs, and accurately distinguishes fallback tasks from Hangfire-enqueued jobs.
2. **Regression Gate:**
   - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` and confirm all tests pass.
