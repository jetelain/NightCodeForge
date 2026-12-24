# 🛡️ Step 12.63C: Conditional Pipeline Routing, Deterministic Upgrade Workflow & Mandatory Silent-Breaking-Change Review

> **Feature Implementation Step — Hybrid Deterministic Upgrade, Conditional Fix Agent & Mandatory Breaking-Change Audit**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *Companion Steps:* [Step 12.63A: Scheduled TaskKind, Cron Trigger Engine, Markdown Sync & Generic Check-and-Update Workflow](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md) | [Step 12.63B: Deterministic Dependency Scanner, Maturity/Vulnerability Policy Engine & Ecosystem Adapters](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md) | [Step 12.63D: Scheduled Tasks UI, Dependency Upgrade Policy Settings & Upgrade Review Diagnostics](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md)  
> *Related Steps:* [Step 12.54A: Workflow Engine Generalization, Path-Scope Safeguards & Docs/Skills Preset](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md) | [Step 12.7B: DiffGuard Post-Review Guardrail Backend](../archive/phase-12/STEP_12_7B_DIFFGUARD_POST_REVIEW_GUARDRAIL_BACKEND.md) | [Step 12.20B: `mdfetch` Documentation Whitelist & SSRF Governance](STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* `src/NightCodeForge.Core`, `src/NightCodeForge.Infrastructure`, `src/NightCodeForge.Agents`, `tests/NightCodeForge.Core.Tests`, `tests/NightCodeForge.Infrastructure.Tests`, `tests/NightCodeForge.Agents.Tests`  
> *Status:* Planned (`v0.3`) | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Problem Statement

Dependency upgrades have a distinct risk profile compared to feature development:

1. **Routine Upgrades Should Not Waste a Coding Agent:** When a deterministic manifest/lockfile bump compiles cleanly and passes all unit/integration tests, invoking an implementation LLM wastes GPU cycles and risks unnecessary edits.
2. **Broken Upgrades Need Targeted Remediation:** When a bump causes compilation errors or test failures, a fix agent should step in automatically with exact diagnostics—without taking the easy shortcut of downgrading packages or deleting failing tests.
3. **Green Tests Do Not Catch Silent Breaking Changes:** Libraries routinely change default behaviors (JSON casing, ORM translation, TLS/HTTP defaults, DI lifetimes, culture/timezone handling) while still compiling and passing existing tests. **Every** dependency upgrade—even when initial build and tests pass—MUST undergo a specialized agent review for silent breaking changes.

This step adds **conditional forward stage routing** to [`WorkflowPipelineEngine`](../../src/NightCodeForge.Core/Workflow/WorkflowPipelineEngine.cs), registers the deterministic **`DeterministicDependencyUpgradeStage`**, adds an **Anti-Downgrade Guard**, and seeds the canonical 6-stage **`dependency-upgrade`** workflow preset.

---

## 2. Target Architecture

```mermaid
flowchart TB
    S1["Stage 1: deterministic-dep-upgrade\n(Apply DependencyUpgradePlan + Lockfiles)"] --> S2["Stage 2: deterministic-upgrade-verify\n(build, test-with-coverage, sast)"]
    S2 --> Branch{"Initial Build & Tests\nPassed?"}
    Branch -->|"PASS (Skip Fix Agent — 0 coding GPU)"| S5["Stage 5: dependency-review\n(Mandatory Silent-Breaking-Change Audit)"]
    Branch -->|"FAIL (Route with Diagnostics)"| S3["Stage 3: upgrade-fix\n(Agentic Fix — No Downgrades Allowed)"]
    S3 --> S4["Stage 4: deterministic-post-fix-gates\n(build, test-with-coverage, format, sast)"]
    S4 -->|Fail| S3
    S4 -->|Pass| S5
    S5 -->|RequestChanges| S3
    S5 -->|Approve + Emit Risk Assessment| S6["Stage 6: deterministic-post-review\n(anti-downgrade, security-guardrail,\n+ build/test if tree changed)"]
    S6 -->|Fail / Downgrade Detected| S3
    S6 -->|Pass| Guard{"Risk-Aware\nMerge Guard"}
    Guard -->|Allowed| Ready["Ready -> Auto-Merge or Manual Review"]
    Guard -->|Downgraded| Manual["Ready (ManualReviewRequired)"]
```

---

## 3. Required Behaviors & Constraints

### 3.1 Conditional Forward Stage Routing & Validation
1. **Declarative Routing Configuration ([`DeterministicStageConfig`](../../src/NightCodeForge.Core/Workflow/Configuration/DeterministicStageConfig.cs)):**
   - Support optional `OnPassNextStageId` and `OnFailNextStageId` fields on deterministic stages to express conditional forward branching without hardcoding stage IDs in the engine.
2. **Engine Execution Semantics ([`WorkflowPipelineEngine`](../../src/NightCodeForge.Core/Workflow/WorkflowPipelineEngine.cs)):**
   - When a deterministic stage succeeds and `OnPassNextStageId` is configured, advance `CurrentStageId` to `OnPassNextStageId` (skipping intermediate stages cleanly).
   - When a deterministic stage fails and `OnFailNextStageId` is configured, `OnFailNextStageId` takes precedence over `DeterministicStageConfig`'s default `LoopBackStageId` (`"implementation"`) and routes `CurrentStageId` **forward** to `OnFailNextStageId` **without** incrementing the failing stage's retry circuit breaker (preserving failure diagnostics—`CompilerErrors`, `FailedTests`, and synthetic priming—in [`PipelineDataBag`](../../src/NightCodeForge.Core/Workflow/PipelineDataBag.cs) for the target remediation agent).
   - Standard backward `LoopBackStageId` semantics remain unchanged (incrementing retries and tripping the circuit breaker on exhaustion).
3. **Strict Graph Validation ([`WorkflowDefinitionValidator`](../../src/NightCodeForge.Core/Workflow/WorkflowDefinitionValidator.cs)):**
   - Both `OnPassNextStageId` and `OnFailNextStageId` (when specified) MUST reference an existing stage in the same workflow with `SequenceOrder > currentStage.SequenceOrder` (strictly forward, preventing hidden cycles).
   - Explicitly configuring both `LoopBackStageId` and `OnFailNextStageId` on the same stage MUST fail fast with [`WorkflowValidationException`](../../src/NightCodeForge.Core/Exceptions/WorkflowValidationException.cs) (the default unconfigured `LoopBackStageId` value is ignored when `OnFailNextStageId` is specified).
   - Violations MUST fail fast with [`WorkflowValidationException`](../../src/NightCodeForge.Core/Exceptions/WorkflowValidationException.cs).

### 3.2 Deterministic Upgrade Application & Conditional Verification Stages
1. **`DeterministicDependencyUpgradeStage`:**
   - Add a canonical constant in [`StageImplementationTypes`](../../src/NightCodeForge.Core/Workflow/StageImplementationTypes.cs) and register the stage in [`WorkflowStageRegistry`](../../src/NightCodeForge.Core/Workflow/WorkflowStageRegistry.cs).
   - Reads the pre-computed `DependencyUpgradePlan` from [`PipelineDataBag`](../../src/NightCodeForge.Core/Workflow/PipelineDataBag.cs). If a `dependency-upgrade` task is triggered manually without a pre-computed plan, invokes the deterministic planner ([Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)) once to produce the plan (failing fast or completing via [Step 12.63A](STEP_12_63A_SCHEDULED_TASK_KIND_CRON_ENGINE_AND_CHECK_WORKFLOW.md)'s shared pipeline-level `NoChanges` short-circuit result if nothing qualifies).
   - Applies upgrades deterministically via the matching `IDependencyEcosystemAdapter` inside the task's execution environment, including lockfile regeneration.
   - Enforces a non-empty diff and persists a structured `DependencyUpgradeManifest` into `PipelineDataBag` containing: exact direct package before/after versions, notable transitive version shifts extracted from lockfiles, advisory/CVE references, release notes URLs, and baseline git tree SHA.
   - Fatal registry, authentication, or manifest-parsing errors fail fast with `DependencyRegistryException` (terminating the stage without looping back to an AI agent).
2. **Conditional Verification Integration ([`CompositeDeterministicStage`](../../src/NightCodeForge.Core/Workflow/Stages/CompositeDeterministicStage.cs)):**
   - When Stage 2 (`deterministic-upgrade-verify`) finishes, record `upgrade.initial_verify_passed` (`true`/`false`), the verified git tree SHA, and structured build/test diagnostics in `PipelineDataBag`.
   - On PASS, advance directly to Stage 5 (`dependency-review`), recording that Stage 3 (`upgrade-fix`) and Stage 4 (`deterministic-post-fix-gates`) were intentionally skipped.
   - On FAIL, route forward to Stage 3 (`upgrade-fix`) with full compiler errors, failing test traces, and upgrade manifest context.

### 3.3 Canonical `dependency-upgrade` Workflow Preset
1. **Seed & Reconcile Preset:** Add `Code = "dependency-upgrade"` (`ExecutionMode = BranchAndMerge`, `IsDefault = false`, `WorkspaceId = null`) in [`StandardWorkflowDefinitions`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs) and reconcile it in [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs) alongside `standard-3-agent`.
2. **6-Stage Pipeline (Contiguous [`StageQueueTier`](../../src/NightCodeForge.Core/Domain/StageQueueTier.cs) Cohorts):**
   - **Stage 1 — `deterministic-dep-upgrade`** (`Deterministic`, `QueueTier.Implementation`, `DeterministicDependencyUpgradeStage`): applies planned manifest & lockfile updates deterministically.
   - **Stage 2 — `deterministic-upgrade-verify`** (`DeterministicComposite`, `QueueTier.Implementation`, `OnPassNextStageId = dependency-review`, `OnFailNextStageId = upgrade-fix`): executes `build,test-with-coverage,sast`.
   - **Stage 3 — `upgrade-fix`** (`Agentic`, `QueueTier.Implementation`, `AgentMode.Full`): conditional remediation agent invoked **only** when Stage 2 fails, Stage 4 fails, Stage 5 calls `request_changes`, or Stage 6 fails. Prompt receives `DependencyUpgradeManifest`, compiler/test failures, and reviewer feedback.
     - **Strict Remediation Guardrails:** Directive explicitly forbids downgrading/reverting any planned upgraded package, suppressing/deleting/weakening tests, or adding bare `catch { }` / silent fallbacks. If an irreconcilable dependency conflict or architectural choice requires human judgment, the agent MUST invoke `ask`.
   - **Stage 4 — `deterministic-post-fix-gates`** (`DeterministicComposite`, `QueueTier.Implementation`, `LoopBackStageId = upgrade-fix`): executes `build,test-with-coverage,format,sast`.
   - **Stage 5 — `dependency-review`** (`Agentic`, `QueueTier.CodeReview`, `AgentMode.Review`, `LoopBackStageId = upgrade-fix`): **ALWAYS runs** on every upgrade (whether Stage 3 ran or was skipped).
     - **Silent-Breaking-Change Audit Checklist:** Inspects `DependencyUpgradeManifest` (including notable transitive bumps), searches repository call sites using `read`/`bash`, and—when Air-Gapped mode is inactive—fetches release notes/migration guides via `mdfetch` (governed by [Step 12.20B](STEP_12_20B_MDFETCH_DOCUMENTATION_WHITELIST_AND_SSRF_GOVERNANCE.md)). Explicitly checks: serialization/JSON defaults, ORM/database behavior, DI/middleware ordering, HTTP/TLS/auth defaults, deprecated or obsoleted APIs, culture/rounding/timezone semantics, and (when Stage 3 ran) verifies fixes are minimal, idiomatic, and preserve test strength.
     - **Structured Assessment Output (Fail-Safe):** Emits a machine-parseable **Upgrade Risk & Compatibility Assessment** (`RiskLevel`: `Low` | `Medium` | `High`, checked areas, silent breaking-change findings, release-note highlights, and whether Stage 3 modifications were reviewed) persisted in `PipelineDataBag` for Review Room display ([Step 12.63D](STEP_12_63D_SCHEDULED_TASKS_UI_AND_DEPENDENCY_POLICY_SETTINGS.md)). If the assessment is missing or unparseable, the pipeline MUST NOT silently default to `Low` risk—treat it fail-safe as `High` risk (forcing `MergeMode.ManualReviewRequired` with an audit warning) or fail/retry the stage.
     - Supports Tier 0 (Approve, 0 edits), Tier 1 (localized <=10-line compatibility guard/test fix), Tier 2 (`request_changes` looping back to `upgrade-fix` with mandatory regression test instructions), and `ask`.
   - **Stage 6 — `deterministic-post-review`** (`DeterministicComposite`, `QueueTier.CodeReview`, `LoopBackStageId = upgrade-fix`): executes `anti-downgrade`, `security-guardrail`, and `build,test-with-coverage,sast`.
     - **Fast-Path Skip Optimization:** When `upgrade.initial_verify_passed == true`, the current git tree SHA matches the SHA verified in Stage 2, and Stage 5 made zero edits, Stage 6 MAY skip redundant `build,test-with-coverage,sast` while **ALWAYS** running `anti-downgrade` and `security-guardrail`.
   - **Agent Profile Compatibility:** `upgrade-fix` MUST resolve seamlessly against existing global/workspace `implementation` [`AgentProfile`](../../src/NightCodeForge.Core/Domain/AgentProfile.cs) configurations, and `dependency-review` MUST resolve against existing `code-review-fix` profiles (matching [Step 12.54A](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md)) without requiring duplicate profile setup.
3. **Anti-Downgrade Guard (`anti-downgrade` Sub-Stage):**
   - Deterministically compares the resulting manifest versions on the feature branch against every target package version recorded in `DependencyUpgradeManifest` (complementing DiffGuard's generic base-branch `DependencyDowngrade` check).
   - Any missing package or silently downgraded version fails the gate and loops back to `upgrade-fix` with the exact package list (and acts as a defense-in-depth merge guardrail alongside [`DeterministicSecurityGuardrailStage`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicSecurityGuardrailStage.cs)).

### 3.4 Risk-Aware Merge Guardrails
1. **Automatic Merge Downgrade Rules:**
   - When a `dependency-upgrade` task reaches `TaskOverallStatus.Ready` with `MergeMode.Automatic`, hard-downgrade to `MergeMode.ManualReviewRequired` and attach an explicit audit warning if **any** of the following hold:
     - `dependency-review` rated `RiskLevel == High`, or its structured assessment was missing/unparseable.
     - The upgrade includes a **Major** SemVer bump and `AllowAutoMergeMajor` is `false` ([Step 12.63B](STEP_12_63B_DETERMINISTIC_DEPENDENCY_SCANNER_AND_POLICY_ENGINE.md)).
     - Defense-in-depth invariant (matching [Step 12.54A](STEP_12_54A_WORKFLOW_ENGINE_GENERALIZATION_AND_DOCS_SKILLS_SAFEGUARDS.md)): `anti-downgrade` or `security-guardrail` recorded an unresolved violation at `Ready`.

---

## 4. Deliverables & Testing Checklist

- [ ] **Conditional Routing (`NightCodeForge.Core`):**
  - [ ] Support `OnPassNextStageId` / `OnFailNextStageId` in [`DeterministicStageConfig`](../../src/NightCodeForge.Core/Workflow/Configuration/DeterministicStageConfig.cs), [`WorkflowPipelineEngine`](../../src/NightCodeForge.Core/Workflow/WorkflowPipelineEngine.cs) (`OnFailNextStageId` precedence over default `LoopBackStageId`), and forward-only + mutual-exclusivity validation in [`WorkflowDefinitionValidator`](../../src/NightCodeForge.Core/Workflow/WorkflowDefinitionValidator.cs).
- [ ] **Upgrade & Guard Stages (`NightCodeForge.Core` & `NightCodeForge.Infrastructure`):**
  - [ ] Register and implement `DeterministicDependencyUpgradeStage` in [`StageImplementationTypes`](../../src/NightCodeForge.Core/Workflow/StageImplementationTypes.cs) and [`WorkflowStageRegistry`](../../src/NightCodeForge.Core/Workflow/WorkflowStageRegistry.cs), emitting `DependencyUpgradeManifest`, reusing Step 12.63A's `NoChanges` short-circuit on empty manual plans, and failing fast on `DependencyRegistryException`.
  - [ ] Implement the `anti-downgrade` deterministic sub-stage in [`CompositeDeterministicStage`](../../src/NightCodeForge.Core/Workflow/Stages/CompositeDeterministicStage.cs) and Stage 6 tree-SHA fast-path skip optimization.
- [ ] **`dependency-upgrade` Preset & Merge Guardrails (`NightCodeForge.Core`, `NightCodeForge.Infrastructure`, `NightCodeForge.Agents`):**
  - [ ] Seed and reconcile `dependency-upgrade` in [`StandardWorkflowDefinitions`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs) and [`AppDbContext`](../../src/NightCodeForge.Infrastructure/Data/AppDbContext.cs) (resolving existing `implementation` / `code-review-fix` `AgentProfile`s), including fail-safe machine-parseable **Upgrade Risk & Compatibility Assessment** persistence and `MergeMode.Automatic` risk downgrade rules.
- [ ] **Automated Testing (`*.Tests`):**
  - [ ] Unit tests for conditional forward routing (PASS skip, FAIL forward without consuming retry count, explicit `LoopBackStageId` + `OnFailNextStageId` rejected, invalid/backward target rejected by `WorkflowDefinitionValidator`).
  - [ ] Unit tests for `anti-downgrade` detection, Stage 6 tree-SHA skip condition (runs `build,test` whenever any edit occurs; skips only on identical verified SHA), and risk-aware `MergeMode.Automatic` downgrade (`High` risk, missing/unparseable risk assessment, major bump with `AllowAutoMergeMajor = false`).
  - [ ] Integration tests covering both paths of `dependency-upgrade`: (a) green build/test skips Stage 3–4 and runs mandatory Stage 5 `dependency-review`, and (b) failing build/test routes to Stage 3 `upgrade-fix` -> Stage 4 -> Stage 5 -> Stage 6 -> `Ready`.
  - [ ] Run `dotnet test --filter "Category!=Acceptance&Category!=E2E"` during development and the full suite (including E2E) on completion per [AGENTS.md](../../AGENTS.md).
