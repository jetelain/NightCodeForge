# ⚙️ Step 12.54A: Workflow Engine Generalization, Path-Scope Safeguards & Docs/Skills Preset

> **Feature Implementation Step — Flexible Workflows & Non-Code Pipeline Safeguards**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.54B: Minimal TaskKind, 1-Level Epic Hierarchy, Markdown Sync & Child Auto-Gating](STEP_12_54B_TASK_KIND_EPIC_HIERARCHY_AND_AUTO_GATING.md) | [Step 12.54C: Automated Epic Business-Goal Verification Workflow & Linked Ideation Maturation](STEP_12_54C_EPIC_AUTOMATED_VERIFICATION_AND_IDEATION_MATURATION.md) | [Step 12.54D: Per-Epic Overview, Scoped Kanban Board & Scoped Visual DAG UI](STEP_12_54D_PER_EPIC_OVERVIEW_KANBAN_AND_DAG_UI.md)  
> *Related Steps:* [Step 12.7B: DiffGuard Post-Review Guardrail Backend](../archive/phase-12/STEP_12_7B_DIFFGUARD_POST_REVIEW_GUARDRAIL_BACKEND.md) | [Step 12.9: Custom Repository Scripts for Deterministic Steps](STEP_12_9_CUSTOM_SCRIPTS_FOR_DETERMINISTIC_STEPS.md) | [Step 12.14: Global Skills Injection & Stack Tooling](../archive/phase-12/STEP_12_14_GLOBAL_SKILLS_INJECTION_AND_STACK_TOOLING.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md) | [docs/TASK_MARKDOWN_SPECIFICATION.md](../TASK_MARKDOWN_SPECIFICATION.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `src/NightCodeForge.Web`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`, `tests/NightCodeForge.Web.Tests`  
> *Status:* Proposed (`v0.2`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

NightCodeForge's workflow engine is persisted in SQLite via [`WorkflowDefinition`](../../src/NightCodeForge.Core/Domain/WorkflowDefinition.cs) and [`StageDefinition`](../../src/NightCodeForge.Core/Domain/StageDefinition.cs), yet runtime orchestration still assumes the canonical 6-stage `standard-3-agent` sequence in multiple places:

1. **Hardcoded `StandardStageIds` Coupling:** [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs), [`TaskMergeAndCascadeCoordinator`](../../src/NightCodeForge.Core/Workflow/TaskMergeAndCascadeCoordinator.cs), and [`WorkflowPipelineEngine`](../../src/NightCodeForge.Core/Workflow/WorkflowPipelineEngine.cs) branch on literal stage IDs (`task-review`, `implementation`, `deterministic-post-review`) for GitHub issue claiming, status transitions (`Open` -> `Reviewed` -> `Implemented` -> `Ready`), empty-diff enforcement, and merge conflict resolution targeting.
2. **No Fast Track for Non-Code Tasks:** Updating skills (`skills/**/SKILL.md`), documentation (`docs/**/*.md`), or repository instructions (`AGENTS.md`, `README.md`) currently runs through `task-review` (a full architect investigation pass), pre-implementation `build + test`, full post-implementation `format + build + test-with-coverage + sast`, and post-review `build + test-with-coverage`. This wastes GPU time and build minutes while adding no value when no compilable source code is touched.
3. **Missing Path-Scope Safeguards When Skipping Build & Tests:** Simply deleting build/test stages from a workflow would let an agent accidentally edit `.cs`, `.csproj`, `.razor`, or script files without compiler or test verification.
4. **No User-Facing Workflow Selection in Markdown, Ideation, or Creation UI:** `ForgeTask.WorkflowId` exists in the domain model, but neither [`TaskFrontmatter`](../../src/NightCodeForge.Core/Services/TaskFrontmatter.cs), [`TaskProposal`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs), [`BacklogManagementToolModule`](../../src/NightCodeForge.Agents/Tools/BacklogManagementToolModule.cs), nor task creation UI exposes workflow selection by `WorkflowDefinition.Code`.

This step generalizes the pipeline engine so arbitrary workflows execute cleanly without hardcoded stage-ID assumptions, introduces a **fail-and-loop-back** deterministic path-scope safeguard (`DeterministicPathScopeStage`), seeds the canonical `docs-and-skills` workflow preset, and exposes workflow selection across Markdown sync, agent proposals, and the Web UI.

---

## 2. Current Baseline & Target Architecture

```mermaid
flowchart TB
    subgraph Standard ["standard-3-agent (Default for Code Tasks)"]
        direction LR
        S1["task-review\n(Agentic)"] --> S2["deterministic-pre-impl\n(build, test-with-coverage)"]
        S2 --> S3["implementation\n(Agentic)"]
        S3 --> S4["deterministic-post-impl\n(format, build, test, sast)"]
        S4 -->|Fail| S3
        S4 -->|Pass| S5["code-review-fix\n(Agentic)"]
        S5 -->|RequestChanges| S3
        S5 -->|Approve| S6["deterministic-post-review\n(build, test, sast, security-guardrail)"]
        S6 -->|Fail| S3
        S6 -->|Pass| SReady["Ready -> Merge"]
    end

    subgraph DocsSkills ["docs-and-skills (Lightweight Tasks with Safeguards)"]
        direction LR
        D1["implementation\n(Agentic: Docs & Skills)"] --> D2["deterministic-scope-guard\n(path-scope)"]
        D2 -->|"Out-of-scope file touched\n(Fail & Loop Back)"| D1
        D2 -->|Allowlist Pass| D3["code-review-fix\n(Agentic: Docs Review)"]
        D3 -->|RequestChanges| D1
        D3 -->|Approve| D4["deterministic-post-review-guard\n(path-scope, security-guardrail)"]
        D4 -->|Out-of-scope Fail| D1
        D4 -->|Pass| DReady["Ready -> Merge\n(Auto-merge blocked if guard violated)"]
    end
```

---

## 3. Required Behaviors & Constraints

### 3.1 Workflow & Stage Capability Decoupling
1. **Eliminate Hardcoded Stage-ID Branches:** Refactor [`WorkflowPipelineEngine`](../../src/NightCodeForge.Core/Workflow/WorkflowPipelineEngine.cs), [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs), and [`TaskMergeAndCascadeCoordinator`](../../src/NightCodeForge.Core/Workflow/TaskMergeAndCascadeCoordinator.cs) so lifecycle progression derives from pipeline structure and stage/workflow metadata rather than assuming `StandardStageIds.TaskReview`, `StandardStageIds.Implementation`, or `StandardStageIds.PostReviewVerification` exist in every workflow:
   - **Terminal Stage Readiness:** Transition a task to `TaskOverallStatus.Ready` whenever the final stage of its resolved [`IWorkflowPipeline`](../../src/NightCodeForge.Core/Workflow/IWorkflowPipeline.cs) succeeds (not only when `StageId == PostReviewVerification`). Intermediate `TaskOverallStatus` transitions (`Reviewed`, `Implemented`) MUST remain valid whether a workflow starts at `task-review` or directly at `implementation` (or uses custom stage IDs).
   - **Initial Stage GitHub Claim:** Trigger GitHub issue claim / auto-creation on first execution (`!task.HasExecutionRun`) whenever the task is on its pipeline's initial stage, regardless of whether that stage is `task-review` or `implementation`.
   - **Non-Empty Diff Gate Scoping:** Enforce non-empty git diff verification only on stages/workflows configured to produce repository changes (e.g., an explicit stage or workflow capability flag), rather than matching stage IDs. Review/audit stages and verification workflows (Step 12.54C) MUST NOT fail on an empty diff.
   - **Conflict Resolution Target Resolution:** Resolve the target stage for merge conflict remediation from workflow/stage capability metadata (e.g., an explicit `IsConflictResolutionTarget` stage property, falling back to the first `Agentic` `Full`-mode stage in the pipeline if unambiguous), throwing [`WorkflowValidationException`](../../src/NightCodeForge.Core/Exceptions/WorkflowValidationException.cs) fail-fast if a `BranchAndMerge` workflow has no conflict-resolution target.
2. **Preserve `QueueTier` Cohort Integrity:** Keep [`WorkflowDefinitionValidator`](../../src/NightCodeForge.Core/Workflow/WorkflowDefinitionValidator.cs) strict: every stage must declare a valid `StageQueueTier` and stages sharing a tier must remain contiguous in `SequenceOrder`.

### 3.2 Deterministic Path-Scope Safeguard (`DeterministicPathScopeStage`)
1. **New Registered Deterministic Stage Type:** Add a canonical constant in [`StageImplementationTypes`](../../src/NightCodeForge.Core/Workflow/StageImplementationTypes.cs) and register `DeterministicPathScopeStage` in [`WorkflowStageRegistry`](../../src/NightCodeForge.Core/Workflow/WorkflowStageRegistry.cs) so it can run both as a standalone stage and as a sub-stage key (`path-scope`) inside [`CompositeDeterministicStage`](../../src/NightCodeForge.Core/Workflow/Stages/CompositeDeterministicStage.cs).
2. **Diff & Workspace Path Inspection:**
   - Determine all changed, added, renamed, and deleted files between `task.BaseBranch` and the task worktree (`HEAD` plus any uncommitted/untracked files), normalized to repository-relative forward-slash paths.
   - Evaluate every touched path against configured glob allowlists and denylists using [`GlobPatternMatcher`](../../src/NightCodeForge.Core/Security/GlobPatternMatcher.cs).
   - Configuration MUST be read from [`DeterministicStageConfig.ExtraParameters`](../../src/NightCodeForge.Core/Workflow/Configuration/DeterministicStageConfig.cs) (supporting comma/semicolon/newline-separated `AllowPatterns` and `DenyPatterns`, with denylist always taking precedence over allowlist). Missing/empty `AllowPatterns` MUST fail fast with [`WorkflowValidationException`](../../src/NightCodeForge.Core/Exceptions/WorkflowValidationException.cs) rather than silently allowing all files.
3. **Default `docs-and-skills` Allowlist & Denylist:**
   - **Allowed by default in `docs-and-skills`:** documentation, markdown, and skill/instruction files (`docs/**`, `skills/**`, `**/*.md`, `AGENTS.md`). (Task markdown files under `docs/tasks/**` remain governed by existing task-sync baseline invariants.)
   - **Explicitly denied by default:** source code, project/build definitions, scripts, workflows, and configuration executables (`**/*.cs`, `**/*.csproj`, `**/*.slnx`, `**/*.sln`, `**/*.razor`, `**/*.css`, `**/*.js`, `**/*.ts`, `**/*.py`, `**/*.rs`, `**/*.go`, `**/*.ps1`, `**/*.sh`, `.github/**`, `**/Directory.Build.*`).
4. **Fail & Loop-Back Enforcement:**
   - If **any** touched file violates the allowlist or matches the denylist, `DeterministicPathScopeStage` MUST fail (`StageExecutionResult.Failure(...)`) and route back to `LoopBackStageId` (`implementation`).
   - Inject the exact list of violating file paths and structured remediation feedback into [`PipelineDataBag`](../../src/NightCodeForge.Core/Workflow/PipelineDataBag.cs) (consumed by the `implementation` prompt template alongside `reviewer_feedback` / `compiler_errors`) instructing the agent to revert all out-of-scope file edits on the feature branch—or invoke `ask` if the task genuinely requires code changes outside the `docs-and-skills` workflow.
5. **Defense-in-Depth Merge Guard:**
   - Include `path-scope` in the post-review deterministic composite gate (`deterministic-post-review-guard`) so minor fixes made during `code-review-fix` are verified identically.
   - If an out-of-scope file violation is somehow still recorded when a task reaches `Ready`, hard-downgrade `MergeMode.Automatic` to `MergeMode.ManualReviewRequired` (matching the [`DeterministicSecurityGuardrailStage`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicSecurityGuardrailStage.cs) guardrail pattern) and attach an explicit audit warning.
6. **Telemetry & Reporting:** Emit `AgentActivityKind.DeterministicGateResult` events and populate `PipelineDataBagKeys` stage command/output metadata consistently with other deterministic gates so the Execution Inspector and Review Room render the exact checked paths and pass/fail verdict.

### 3.3 Canonical `docs-and-skills` Workflow Preset
1. **Seed & Reconcile Preset:** Add a canonical factory method on [`StandardWorkflowDefinitions`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs) for code `"docs-and-skills"` (`IsDefault = false`, `WorkspaceId = null`) and reconcile its stage definitions alongside `standard-3-agent` in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs).
2. **Pipeline Stages (Contiguous Queue Tiers):**
   - **Stage 1 — `implementation`** (`Agentic`, `QueueTier.Implementation`, `RequiredMode = AgentMode.Full`): directive tailored for documentation, `SKILL.md` authoring, prompt/instruction updates, link verification, and `docs/tasks/` checklist accuracy; explicitly notes that compilation/unit test runs are skipped and that edits outside documentation/skills paths will be rejected by the scope gate.
   - **Stage 2 — `deterministic-scope-guard`** (`Deterministic`, `QueueTier.Implementation`, `DeterministicPathScopeStage`, `LoopBackStageId = implementation`): runs `path-scope` with the default allowlist/denylist and `FailOnError = true`.
   - **Stage 3 — `code-review-fix`** (`Agentic`, `QueueTier.CodeReview`, `RequiredMode = AgentMode.Review`, `LoopBackStageId = implementation`): directive focused on technical accuracy against the repository, clarity, adherence to [`AGENTS.md`](../../AGENTS.md) / skill conventions, valid relative links, and zero leaked secrets—without requiring unit tests or `dotnet build`.
   - **Stage 4 — `deterministic-post-review-guard`** (`DeterministicComposite`, `QueueTier.CodeReview`, `LoopBackStageId = implementation`): runs `path-scope,security-guardrail`, preserving DiffGuard static risk scanning at zero build cost.
3. **Agent Profile Compatibility:** Existing global/workspace `implementation` and `code-review-fix` [`AgentProfile`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs) configurations MUST work seamlessly with `docs-and-skills` without requiring duplicate profile setup.

### 3.4 Workflow Selection Across Markdown, Ideation/Triage & UI
1. **Markdown Frontmatter (`workflow:`):**
   - Add optional `workflow` (`[YamlMember(Alias = "workflow")] string? Workflow`) to [`TaskFrontmatter`](../../src/NightCodeForge.Core/Services/TaskFrontmatter.cs), storing the `WorkflowDefinition.Code` (e.g., `"standard-3-agent"`, `"docs-and-skills"`).
   - Update [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs) to resolve `workflow` on import/sync and write `workflow` on export when non-default (or explicitly set). Unknown workflow codes MUST fail fast with [`TaskMarkdownSyncException`](../../src/NightCodeForge.Core/Exceptions/TaskMarkdownSyncException.cs); never silently fall back or create synthetic workflows per [AGENTS.md](../../AGENTS.md).
   - Document the `workflow` frontmatter field in [`docs/TASK_MARKDOWN_SPECIFICATION.md`](../TASK_MARKDOWN_SPECIFICATION.md).
2. **Agent Proposals & Backlog Mutation Tools:**
   - Add optional `workflow` (`string?`) to [`TaskProposal`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs) and expose it in `propose_tasks` and `edit_task` inside [`BacklogManagementToolModule`](../../src/NightCodeForge.Agents/Tools/BacklogManagementToolModule.cs) (and persist it in [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs) `PendingProposals` handling). Validate unknown workflow codes fail-fast.
3. **Web UI Authoring & Editing:**
   - Add a Workflow selector dropdown (populated from workspace + global `WorkflowDefinition` records) in [`CreateTask.razor`](../../src/NightCodeForge.Web/Components/Pages/CreateTask.razor) and [`TaskCreationModal.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskCreationModal.razor).
   - Display the assigned workflow badge in [`TaskDetailDrawer.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskDetailDrawer.razor) and [`TaskDetail.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskDetail.razor), allowing workflow changes while `!task.HasExecutionRun` and `Status is Draft or Suggested or Open`.
   - Keep mapping/validation in [`TaskCreationUiService`](../../src/NightCodeForge.Web/Services/TaskCreationUiService.cs) and [`TaskMutationService`](../../src/NightCodeForge.Web/Services/TaskMutationService.cs) rather than `.razor` `@code` blocks, and keep all styles in colocated `*.razor.css` files with zero inline `<style>` or static `style="..."` attributes per [AGENTS.md](../../AGENTS.md).

---

## 4. Deliverables & Testing Checklist

- [ ] **Workflow Generalization (`NightCodeForge.Core`):**
  - [ ] Remove hardcoded `StandardStageIds` lifecycle assumptions from [`WorkflowPipelineEngine`](../../src/NightCodeForge.Core/Workflow/WorkflowPipelineEngine.cs), [`TaskOrchestrator`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs), and [`TaskMergeAndCascadeCoordinator`](../../src/NightCodeForge.Core/Workflow/TaskMergeAndCascadeCoordinator.cs), replacing them with pipeline/stage capability metadata and fail-fast [`WorkflowValidationException`](../../src/NightCodeForge.Core/Exceptions/WorkflowValidationException.cs) checks.
- [ ] **Deterministic Path-Scope Gate & `docs-and-skills` Preset (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Implement `DeterministicPathScopeStage`, register it in [`WorkflowStageRegistry`](../../src/NightCodeForge.Core/Workflow/WorkflowStageRegistry.cs) / [`StageImplementationTypes`](../../src/NightCodeForge.Core/Workflow/StageImplementationTypes.cs), and wire `path-scope` in [`CompositeDeterministicStage`](../../src/NightCodeForge.Core/Workflow/Stages/CompositeDeterministicStage.cs).
  - [ ] Seed and reconcile `docs-and-skills` in [`StandardWorkflowDefinitions`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs) and [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs), including fail-and-loop-back remediation prompts and `MergeMode.Automatic` defense-in-depth downgrade.
- [ ] **Markdown Sync, Agent Tools & Web UI (`NightCodeForge.Core`, `NightCodeForge.Agents`, `NightCodeForge.Web`, `docs/`):**
  - [ ] Add `workflow:` to [`TaskFrontmatter`](../../src/NightCodeForge.Core/Services/TaskFrontmatter.cs), [`TaskMarkdownSyncService`](../../src/NightCodeForge.Core/Services/TaskMarkdownSyncService.cs), and [`docs/TASK_MARKDOWN_SPECIFICATION.md`](../TASK_MARKDOWN_SPECIFICATION.md) with fail-fast validation on unknown codes.
  - [ ] Extend [`TaskProposal`](../../src/NightCodeForge.Core/Domain/ForgeTask.cs), [`BacklogManagementToolModule`](../../src/NightCodeForge.Agents/Tools/BacklogManagementToolModule.cs), and `PendingProposals` persistence to carry `workflow`.
  - [ ] Add workflow selection/display to [`CreateTask.razor`](../../src/NightCodeForge.Web/Components/Pages/CreateTask.razor), [`TaskCreationModal.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskCreationModal.razor), [`TaskDetailDrawer.razor`](../../src/NightCodeForge.Web/Components/Backlog/TaskDetailDrawer.razor), and [`TaskDetail.razor`](../../src/NightCodeForge.Web/Components/Pages/TaskDetail.razor) following [AGENTS.md](../../AGENTS.md) presentation and CSS rules.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests covering generalized pipeline progression (workflows without `task-review`, custom stage IDs, terminal `Ready` transition, conflict target resolution).
  - [ ] Unit tests for `DeterministicPathScopeStage` covering allowed docs/skills paths, denied `.cs`/`.razor`/`.ps1`/`.sh` paths, denylist precedence, untracked files, fail-and-loop-back routing, and missing allowlist fail-fast validation.
  - [ ] Integration tests verifying `docs-and-skills` seeding/reconciliation, `TaskMarkdownSyncService` `workflow:` roundtrip & unknown-code rejection, and end-to-end execution of a `docs-and-skills` task (including an injected `.cs` edit looping back to `implementation`).
  - [ ] bUnit tests for workflow selector/display and `CssArchitectureGuardrailTests`; run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
