# 🛡️ Step 11.77: Scoped Synthetic Priming Lifecycle & Conflict-Resolution Hygiene

> **Parent Plan:** [docs/fixes/README.md](README.md)  
> **Target Branch:** `main` (`v0.1.0`)  
> **Target Framework:** .NET 10 (C# 13)  
> **Status:** Completed  
> **Target Projects:** `NightCodeForge.Core`, `NightCodeForge.Core.Tests`  
> **Dependencies:** `SyntheticPrimingExecution`, `TaskOrchestrator`, `TaskMergeAndCascadeCoordinator`, `TaskWorkspacePreparer`, `TaskLifecycleMutationCoordinator`, `DefaultBootstrapPromptBuilder`  
> **Aligns With:** `AGENTS.md`, `docs/PLAN.md`

> [!IMPORTANT]
> **Specification Disclaimer:** This document is a behavioral specification. It defines required behaviors, architectural invariants, and verification criteria. Specific internal helper names and implementation details remain at the discretion of the implementer within these constraints.

---

## 1. Context & Motivation

During autonomous merge conflict resolution, implementation agents receive a synthetic assistant `bash` tool call and `Exit Code: 0` result at the start of their conversation history (for example, `dotnet build && dotnet test ... && devskim ... && diffguard ...` reporting `Build succeeded`, all tests passed, and clean SAST/DiffGuard checks). This directly contradicts the active `[CRITICAL: Autonomous Merge Conflict Resolution Required]` directive and causes reasoning models to distrust their tool history and waste turns reconciling contradictory state.

Root-cause tracing across the orchestration and priming lifecycle shows a stale priming leak across three layers:

1. **Passing Terminal Deterministic Stages Emit Unintended Priming (`TaskOrchestrator`):**
   - When `PostReviewVerification` (`build,test-with-coverage,sast,security-guardrail`) succeeds, `TaskOrchestrator.SetSyntheticPrimingFromDeterministicStageAsync` resolves the downstream agentic stage via `pipeline.GetNextStage(...)`. Because `PostReviewVerification` is terminal (`GetNextStage(...) == null`), target-stage resolution falls back to `StandardStageIds.Implementation` and persists a passing (`Exit Code: 0`) `PendingSyntheticPriming` payload in `PipelineDataBag`.
2. **Out-of-Band Transitions & Worktree Mutations Leave Stale Priming Intact (`TaskMergeAndCascadeCoordinator`, `TaskWorkspacePreparer`, `TaskLifecycleMutationCoordinator`):**
   - When Gate 2 or squash-merge subsequently detects a merge conflict and routes back to `Implementation` via `TaskMergeAndCascadeCoordinator.InitiateConflictResolutionAsync`, or when a maintainer requests revisions on a task via `TaskLifecycleMutationCoordinator.RequestChangesAsync`, the stale `PendingSyntheticPriming` entry remains in `PipelineDataJson`.
   - At the start of `Implementation`, `TaskWorkspacePreparer.MaterializeConflictMarkersForImplementationAsync` mutates the worktree into an unmerged conflict state without invalidating `PendingSyntheticPriming`.
3. **Unscoped Consumption Injects Contradictory History (`TaskOrchestrator`, `DefaultBootstrapPromptBuilder`, `SyntheticPrimingExecution`):**
   - `SyntheticPrimingExecution` records `SourceStageId` but does not bind the payload to its intended target stage.
   - `TaskOrchestrator` passes `PendingSyntheticPriming` into `AgentSessionContext` without checking whether active conflict resolution is in progress or whether the executing stage matches the priming's intended target stage, and `DefaultBootstrapPromptBuilder` suppresses `CompilerErrors` (`omitDuplicateDiagnostics`) whenever a failing `PendingSyntheticPriming` exists regardless of stage or conflict relevance.

---

## 2. Required Behaviors & Constraints

### 2.1 Suppress Synthetic Priming on Passing Terminal Deterministic Stages (`TaskOrchestrator`)
- In `TaskOrchestrator.SetSyntheticPrimingFromDeterministicStageAsync`, when a deterministic stage succeeds (`IsSuccess == true`) and no explicit target stage override is provided (`explicitTargetStageId` is null/empty), if no downstream `Agentic` stage can be resolved (including when `pipelineContext.Pipeline` is null with no routing override, or when advancing through downstream stages yields `next == null`), **do not** write `PendingSyntheticPriming`, **remove** any preexisting `PipelineDataBagKeys.PendingSyntheticPriming` entry from `PipelineDataBag`, and return before target-profile resolution or output formatting.
- Preserve all valid synthetic priming paths:
  - Forward-pass priming to an actual downstream `Agentic` stage in the pipeline (e.g., `PreImplementationBaseline` $\rightarrow$ `Implementation`, `PostImplementationGates` $\rightarrow$ `CodeReviewAndFix`).
  - Failure-loopback priming when a deterministic gate fails and routes backward (e.g., failed `PostImplementationGates`, `PostReviewVerification`, or Gate 2 base-branch re-verification via `PrepareInProcessLoopBackAsync` / `HandleCrossCohortLoopBackAsync` looping back to `Implementation`), continuing to emit failing `PendingSyntheticPriming` bound to `Implementation`.

### 2.2 Clear `PendingSyntheticPriming` on Out-of-Band Transitions & Worktree Mutations
- Remove `PipelineDataBagKeys.PendingSyntheticPriming` whenever an out-of-band workflow transition or worktree mutation invalidates prior deterministic outputs:
  - In `TaskMergeAndCascadeCoordinator.InitiateConflictResolutionAsync`, clear `PendingSyntheticPriming` **unconditionally at entry** so both normal conflict dispatch (before syncing `PipelineDataBag` and enqueuing `Implementation`) and the early-return human-escalation path when `LifetimeConflictDetections` reaches `MaxLifetimeConflictDetections` purge any stale priming.
  - In `TaskWorkspacePreparer.MaterializeConflictMarkersForImplementationAsync`, clear `PendingSyntheticPriming` whenever `ConflictFiles` is non-empty and `SyncFromBaseBranchAsync` runs — covering both when conflict markers are materialized (`HasConflict == true`) and when the sync merge cleanly resolves the previously reported conflict and clears `ConflictFiles` (`HasConflict == false`), since both outcomes mutate the worktree and invalidate prior deterministic outputs.
  - In `TaskLifecycleMutationCoordinator.RequestChangesAsync`, clear `PendingSyntheticPriming` when a maintainer routes a task back for revisions so prior `PostReviewVerification` outputs cannot leak into the revision `Implementation` turn.

### 2.3 Target-Stage Binding & Consumption-Time Guards (`SyntheticPrimingExecution`, `TaskOrchestrator`, `DefaultBootstrapPromptBuilder`)
- Extend `SyntheticPrimingExecution` with an optional trailing `TargetStageId` property (defaulting to `null` for direct harness/coordinator test construction compatibility), always populated with the resolved target stage ID when `TaskOrchestrator.SetSyntheticPrimingFromDeterministicStageAsync` produces `PendingSyntheticPriming`.
- Enforce strict consumption-time eligibility with no legacy unscoped-priming fallback (per the `AGENTS.md` clean-break policy): `PendingSyntheticPriming` is eligible **only** when active merge conflict resolution is **not** in progress (`PipelineDataBagKeys.ConflictFiles` is null or empty) **and** `TargetStageId` is non-empty and matches the currently executing stage ID (case-insensitive comparison). Payloads with a missing/blank or mismatched `TargetStageId` are rejected.
- Enforce evaluation order, pause-resume preservation, and mutation ownership at consumption time:
  - In `TaskOrchestrator`, evaluate `PendingSyntheticPriming` eligibility **before** `stage.BuildBootstrapPrompt` and `harness.RunStageAsync`:
    - If ineligible (active conflict or missing/mismatched `TargetStageId`), remove `PendingSyntheticPriming` from `PipelineDataBag` immediately so it is excluded from bootstrap prompt rendering and cannot survive a mid-stage pause or persist into later turns or stages.
    - If eligible, preserve existing pause-resume semantics by keeping `PendingSyntheticPriming` in `PipelineDataBag` until after `harness.RunStageAsync` completes without cancellation (so pausing mid-harness still replays valid priming on resume), supplying it to `AgentSessionContext` only when `SyntheticConversationPriming` is enabled.
  - In `DefaultBootstrapPromptBuilder`, remain side-effect-free (do not mutate `PipelineDataBag`), read `PipelineDataBagKeys.ConflictFiles` before computing `omitDuplicateDiagnostics`, and enforce the exact same active-conflict and strict target-stage eligibility criteria so direct callers and unit tests never suppress `CompilerErrors` or `FailedTests` (including conflict-verification diagnostics) due to an ineligible `PendingSyntheticPriming`.
- Update existing `NightCodeForge.Core.Tests` setups that seed `PipelineDataBagKeys.PendingSyntheticPriming` directly (`TaskOrchestratorSyntheticPrimingTests`, `TaskOrchestratorPauseTests`) to populate `TargetStageId` for their target stage so forward-priming, pause-resume, and disabled-flag tests exercise their intended code paths.
- Respect `AGENTS.md` architectural invariants: keep all service constructors within the 10-parameter ceiling, avoid optional constructor parameters, and apply the clean-break policy without legacy compatibility shims.

### 2.4 Automated Verification (`NightCodeForge.Core.Tests`)
- Add and update unit tests in `NightCodeForge.Core.Tests` covering:
  - A passing terminal deterministic stage (such as `PostReviewVerification`) does not emit `PendingSyntheticPriming` and removes any preexisting entry from `PipelineDataBag`.
  - A failing terminal deterministic stage or Gate 2 base-branch re-verification failure looping back to `Implementation` continues to emit failing `PendingSyntheticPriming` bound to `Implementation`.
  - `InitiateConflictResolutionAsync` removes `PendingSyntheticPriming` on both normal conflict dispatch and lifetime-budget human escalation.
  - `MaterializeConflictMarkersForImplementationAsync` removes `PendingSyntheticPriming` on both `HasConflict == true` (conflict markers materialized) and `HasConflict == false` (conflict cleanly auto-resolved during sync).
  - `RequestChangesAsync` removes `PendingSyntheticPriming`.
  - When `ConflictFiles` is non-empty, `TaskOrchestrator` removes the stale `PendingSyntheticPriming` before prompt construction/harness launch (supplying `null` `SyntheticPriming` to `AgentSessionContext`), and `DefaultBootstrapPromptBuilder` does not mutate `PipelineDataBag` and does not omit `CompilerErrors` or `FailedTests` (including conflict-verification diagnostics) due to `PendingSyntheticPriming`.
  - `PendingSyntheticPriming` with a missing/blank `TargetStageId` or a mismatched `TargetStageId` (e.g., bound to `CodeReviewAndFix` when executing `Implementation`) is rejected and cleared by `TaskOrchestrator` prior to prompt construction/harness launch, and ignored without mutating `PipelineDataBag` in `DefaultBootstrapPromptBuilder`.
  - Existing forward-pass, failure-loopback, and pause-during-harness-execution tests (with valid matching `TargetStageId` and no active conflicts) continue to pass without regression, preserving valid priming across pause/resume.

---

## 3. Definition of Done (DoD) Checklist

- [x] Suppress `PendingSyntheticPriming` emission (and clear preexisting entries) when a deterministic stage passes with no resolvable downstream `Agentic` stage and no explicit target stage override in `TaskOrchestrator`, returning before target-profile resolution or output formatting.
- [x] Clear `PipelineDataBagKeys.PendingSyntheticPriming` unconditionally at entry in `TaskMergeAndCascadeCoordinator.InitiateConflictResolutionAsync`, on both `HasConflict == true` and `HasConflict == false` sync outcomes in `TaskWorkspacePreparer.MaterializeConflictMarkersForImplementationAsync`, and in `TaskLifecycleMutationCoordinator.RequestChangesAsync`.
- [x] Extend `SyntheticPrimingExecution` with `TargetStageId` (populated by `SetSyntheticPrimingFromDeterministicStageAsync`) and enforce strict active-conflict and target-stage consumption guards in `TaskOrchestrator` (before prompt rendering/harness launch while preserving valid priming across mid-harness pauses) and side-effect-free in `DefaultBootstrapPromptBuilder`.
- [x] Update existing `NightCodeForge.Core.Tests` priming fixtures with `TargetStageId`, add unit tests covering all new guards and clearing paths, verify `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes, and verify full `dotnet test` passes.
