namespace NightCodeForge.Core.Domain;

using NightCodeForge.Core.Workflow;

/// <summary>
/// Canonical domain workflow definitions and templates decoupled from persistence.
/// </summary>
public static class StandardWorkflowDefinitions
{
    public const string Standard3AgentCode = "standard-3-agent";
    public const string DocsAndSkillsCode = "docs-and-skills";
    public const string EpicVerificationCode = "epic-verification";

    public const string ScopeGuardStageId = "deterministic-scope-guard";
    public const string PostReviewGuardStageId = "deterministic-post-review-guard";

    public const string DefaultDocsAndSkillsAllowPatterns = "docs/**,skills/**,**/*.md,AGENTS.md";
    public const string DefaultDocsAndSkillsDenyPatterns = "**/*.cs,**/*.csproj,**/*.slnx,**/*.sln,**/*.razor,**/*.css,**/*.js,**/*.ts,**/*.py,**/*.rs,**/*.go,**/*.ps1,**/*.sh,.github/**,**/Directory.Build.*";

    /// <summary>
    /// Creates the standard 3-agent pipeline with deterministic quality gates.
    /// </summary>
    public static WorkflowDefinition CreateStandard3AgentWorkflow()
    {
        var workflow = new WorkflowDefinition
        {
            Name = "Standard 3-Agent Pipeline",
            Code = Standard3AgentCode,
            Icon = "⚡",
            Description = "Default autonomous pipeline: ForgeTask Review -> Pre-Impl Baseline -> Implementation -> Post-Impl Gates -> Code Review & Fix -> Post-Review Verification.",
            IsDefault = true,
            WorkspaceId = null,
            ExecutionMode = WorkflowExecutionMode.BranchAndMerge,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Stages = new List<StageDefinition>
            {
                new StageDefinition
                {
                    StageId = StandardStageIds.TaskReview,
                    DisplayName = "ForgeTask Review",
                    Icon = "🔍",
                    SequenceOrder = 1,
                    QueueTier = StageQueueTier.TaskReview,
                    Kind = WorkflowStageKind.Agentic,
                    CsharpImplementationType = StageImplementationTypes.Agentic,
                    ConfigurationJson = """
                    {
                      "AgentProfileId": null,
                      "RequiredMode": 1,
                      "MaxRetries": 6,
                      "TimeoutMinutes": 30,
                      "StageDirective": "You are a Staff Software Architect & Requirements Investigator.\n1. Thoroughly investigate the task requirements and inspect the codebase using 'read' and 'bash' (ls, rg, find) to locate affected files, dependencies, and interfaces.\n2. MANDATORY FILE EDIT: You must edit the task specification document on disk (specified in [ForgeTask Specification Document] or docs/tasks/) using 'edit' (or 'write'). Enrich it with your approved technical architecture, affected files/classes, step-by-step implementation plan, and testable acceptance criteria. Also evaluate the task's true technical complexity ('standard', 'difficult', or 'expert') after inspecting the codebase and update 'difficulty:' in the YAML frontmatter symmetrically—keeping 'standard' by default, escalating to 'difficult' or 'expert' only when genuine technical complexity warrants it, and downgrading an overstated tier (e.g., 'expert' to 'difficult' or 'difficult' to 'standard') when inspection shows lower complexity. Apply these PR-calibrated rubric tiers: 'standard' (expected default) for well-specified PRs—including multi-file changes—with straightforward control flow, localized bug fixes, routine feature plumbing (DTO, options, configuration, or UI wiring), and unit/integration test additions or assertion migrations; 'difficult' for non-trivial stateful logic (retry/recovery/caching state machines, latches, bounded polling), subtle algorithmic/encoding/parsing/boundary invariants, or complex cross-subsystem behavioral invariants with high regression risk; 'expert' for deep concurrency/re-entrancy/scheduling/reactivity internals, compiler/DI/pipeline resolution mechanics, or deep cross-cutting architectural invariants. File count alone, routine DTO/config/UI plumbing, documentation updates, or updating assertions across multiple test suites do NOT warrant escalation. When you finish, the system automatically reads back the file from disk to update the task specification and guide the implementation agent. Always preserve the YAML frontmatter block (between --- and ---) at the top of the file without modifying the id or status fields. Do not append conversational chat history, transcript dialogue, or duplicate reasoning monologues. The task markdown document must remain a structured, clean technical specification.\n3. Gather all questions and ambiguities into a single 'ask' call using the question list, expecting all answers at once. Include affected file path(s) and key symbol(s) in each 'ask' prompt or rationale. Follow-up asks are permitted only for newly discovered blockers after answers arrive. CRITICAL: Never output questions as conversational plain text. If you require answers from the maintainer, you MUST invoke the 'ask' tool. Plain text questions cannot be processed and will trigger a stage failure. Do not guess.\n4. Do not write or modify production code in this stage.",
                      "PromptTemplate": "Execute stage '{{ stage.display_name }}' for task #{{ task.id }}: {{ task.title }}\nPlease review the task specification in the system prompt and [ForgeTask Specification Document] below to begin execution.\n{{- if context.task_markdown_path }}\n\n[ForgeTask Specification Document]:\n{{ context.task_markdown_path }}\n(CRITICAL: Stage completion is strictly gated on writing or editing this markdown document on disk using 'edit' or 'write'. You are required to edit this file directly to document your approved architecture, step-by-step implementation plan, and acceptance criteria. Your disk changes will be read back automatically upon stage completion. Maintainer questions must use the 'ask' tool rather than conversational plain text. Preserve the top YAML frontmatter block without modifying the task status.)\n{{- end }}\n{{- if context.answered_questions }}\n\n[Human Clarifications & Answers]:\n{{ for qa in context.answered_questions }}\nQ: {{ qa.prompt }}\nA: {{ qa.answer }}\n{{ end }}\n{{- end }}"
                    }
                    """,
                },
                new StageDefinition
                {
                    StageId = StandardStageIds.PreImplementationBaseline,
                    DisplayName = "Pre-Implementation Baseline",
                    Icon = "⚙️",
                    SequenceOrder = 2,
                    QueueTier = StageQueueTier.Implementation,
                    Kind = WorkflowStageKind.Deterministic,
                    CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
                    ConfigurationJson = """{"Action": "CompositeBaseline", "FailOnError": false, "TimeoutSeconds": 600, "ExtraParameters": {"Stages": "build,test-with-coverage"}}"""
                },
                new StageDefinition
                {
                    StageId = StandardStageIds.Implementation,
                    DisplayName = "Implementation",
                    Icon = "💻",
                    SequenceOrder = 3,
                    QueueTier = StageQueueTier.Implementation,
                    Kind = WorkflowStageKind.Agentic,
                    CsharpImplementationType = StageImplementationTypes.Agentic,
                    IsConflictResolutionTarget = true,
                    RequiresNonEmptyDiff = true,
                    ConfigurationJson = """
                    {
                      "AgentProfileId": null,
                      "RequiredMode": 1,
                      "MaxRetries": 6,
                      "TimeoutMinutes": 60,
                      "StageDirective": "You are a Senior Software Engineer & TDD Practitioner.\n1. Implement clean, robust, and maintainable code adhering to the task specification document in docs/tasks/, the approved plan, human answers, and prior reviewer feedback. If editing docs/tasks/, preserve the YAML frontmatter block intact without modifying the id or status fields.\n2. Keep the blast radius minimal: avoid unnecessary refactoring or file churn outside the approved scope.\n3. Apply precision edits with 'edit' (or 'write' for new files). Follow repository .editorconfig formatting standards.\n4. Continuously verify your changes: execute builds and tests incrementally using 'bash'. When source files are edited, always run 'dotnet build' before running 'dotnet test --no-build' to compile your changes. Fix all compiler errors and test failures.\n5. Write comprehensive unit tests covering all new logic and edge cases. If unexpected breaking blockers arise, invoke 'ask'.",
                      "PromptTemplate": "Execute stage '{{ stage.display_name }}' for task #{{ task.id }}: {{ task.title }}\nPlease review the task specification in the system prompt and [ForgeTask Specification Document] below to begin execution.\n{{- if context.task_markdown_path }}\n\n[ForgeTask Specification Document]:\n{{ context.task_markdown_path }} (You can read or update this document with read/edit tools.)\n{{- end }}\n{{- if context.approved_plan }}\n\n[Approved Implementation Plan]:\n{{ context.approved_plan }}\n{{- end }}\n{{- if context.reviewer_feedback }}\n\n[Reviewer Requested Changes / Feedback]:\n{{ context.reviewer_feedback }}\nNotice: You are required to implement a dedicated automated test for every bug or defect identified in the reviewer's feedback before completing your implementation.\n{{- end }}\n{{- if context.compiler_errors }}\n\n[Prior Diagnostic Failures to Remediate]:\n{{ for err in context.compiler_errors }}\n{{ err }}\n{{ end }}\n{{- end }}\n{{- if context.answered_questions }}\n\n[Human Clarifications & Answers]:\n{{ for qa in context.answered_questions }}\nQ: {{ qa.prompt }}\nA: {{ qa.answer }}\n{{ end }}\n{{- end }}"
                    }
                    """
                },
                new StageDefinition
                {
                    StageId = StandardStageIds.PostImplementationGates,
                    DisplayName = "Post-Implementation Gates",
                    Icon = "🧪",
                    SequenceOrder = 4,
                    QueueTier = StageQueueTier.Implementation,
                    Kind = WorkflowStageKind.Deterministic,
                    CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
                    ConfigurationJson = """{"Action": "CompositeVerification", "LoopBackStageId": "{LOOPBACK}", "FailOnError": true, "TimeoutSeconds": 900, "ExtraParameters": {"Stages": "build,test-with-coverage,format,sast"}}"""
                        .Replace("{LOOPBACK}", StandardStageIds.Implementation)
                },
                new StageDefinition
                {
                    StageId = StandardStageIds.CodeReviewAndFix,
                    DisplayName = "Code Review & Fix",
                    Icon = "🧐",
                    SequenceOrder = 5,
                    QueueTier = StageQueueTier.CodeReview,
                    Kind = WorkflowStageKind.Agentic,
                    CsharpImplementationType = StageImplementationTypes.Agentic,
                    ConfigurationJson = """
                    {
                      "AgentProfileId": null,
                      "RequiredMode": 2,
                      "LoopBackStageId": "{LOOPBACK}",
                      "MaxRetries": 6,
                      "TimeoutMinutes": 30,
                      "StageDirective": "You are a Principal Code Reviewer and Quality Gatekeeper.\n1. Review the git diff against the base branch (provided below or inspect via 'bash' / 'read'). Compare against the specification in docs/tasks/ and the implementation claims.\n2. TIER 0 - APPROVE (NO EDITS): If the implementation satisfies all requirements, includes the required tests, and has no functional defects, approve it immediately without modifying any files. Do NOT make unsolicited cosmetic, formatting, or line-wrapping edits on clean PRs.\n3. TIER 1 - MINOR FIX (DIRECT EDIT): Choose this ONLY when the core implementation is sound, existing tests and the PR's new tests pass, and only a localized edge-case guard, missing boundary/null check, or minor localized bug fix (roughly <= 10 lines across 1-2 files) is needed without rewriting core logic or authoring missing test suites. Apply precision fixes directly using 'edit', verify with 'bash' (build and test, adding a targeted test if practical), and Approve.\n4. TIER 2 - REJECTION GATE: Reject the implementation immediately via RequestChanges (without editing files to fix it yourself) if ANY of the following apply:\n   - Required unit or integration tests specified in the task are missing or omitted from the PR;\n   - Existing tests or the PR's own tests fail, indicating core defects rather than an untested boundary case;\n   - Core requirements are broken, inverted, or violate safety invariants (e.g., silent exception swallowing / bare catch blocks, unhandled overflow or crash, dropped inputs, or silent synthetic fallbacks);\n   - Major features or modules are missing, or architectural rework is required.{{- if tools.has_request_changes }}\n   - Invoke the 'request_changes(feedback, reason)' tool immediately to reject.{{- else }}\n   - Conclude your final response with:\n     <request_changes>\n     [Detailed explanation of missing features, broken requirements, and instructions for rework]\n     </request_changes>{{- end }}\n   MANDATORY BUG REGRESSION POLICY: When rejecting due to bugs, regressions, or unfulfilled requirements, your feedback MUST explicitly require the implementation agent to create a dedicated automated test (unit or integration test) reproducing each bug found before declaring the fix complete.",
                      "PromptTemplate": "Execute stage '{{ stage.display_name }}' for task #{{ task.id }}: {{ task.title }}\nPlease review the task specification in the system prompt and [ForgeTask Specification Document] below to begin execution.\n{{- if context.task_markdown_path }}\n\n[ForgeTask Specification Document]:\n{{ context.task_markdown_path }}\n{{- end }}\n{{- if context.approved_plan }}\n\n[Approved Implementation Plan]:\n{{ context.approved_plan }}\n{{- end }}\n{{- if context.implementation_summary }}\n\n[Implementation Agent Completion Summary]:\n{{ context.implementation_summary }}\n(Note: Treat these reported achievements as claims to verify against the git diff and test results. Do not assume claims are true without checking the code.)\n{{- end }}\n{{- if context.review_diff }}\n\n[Git Diff ({{ task.base_branch }}...{{ task.feature_branch }})]:\n```diff\n{{ context.review_diff }}\n```\nTo inspect additional details or run git commands, use 'bash' (e.g. git diff, git log).\n{{- else if context.review_diff_stat }}\n\n[Git Diff Summary]:\n```diff\n{{ context.review_diff_stat }}\n```\nTo inspect the diff of a specific file against base branch '{{ task.base_branch }}', run:\ngit diff {{ task.base_branch }}...{{ task.feature_branch }} -- <file-path>\n{{- end }}"
                    }
                    """.Replace("{LOOPBACK}", StandardStageIds.Implementation)
                },
                new StageDefinition
                {
                    StageId = StandardStageIds.PostReviewVerification,
                    DisplayName = "Post-Review Verification",
                    Icon = "🛡️",
                    SequenceOrder = 6,
                    QueueTier = StageQueueTier.CodeReview,
                    Kind = WorkflowStageKind.Deterministic,
                    CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
                    ConfigurationJson = """{"Action": "CompositeVerification", "LoopBackStageId": "{LOOPBACK}", "FailOnError": true, "TimeoutSeconds": 600, "ExtraParameters": {"Stages": "build,test-with-coverage,sast,security-guardrail"}}"""
                        .Replace("{LOOPBACK}", StandardStageIds.Implementation)
                }
            }
        };

        foreach (var stage in workflow.Stages)
        {
            stage.Workflow = workflow;
        }

        return workflow;
    }

    /// <summary>
    /// Creates the lightweight docs-and-skills pipeline skipping compilation/tests while enforcing deterministic path-scope guardrails.
    /// </summary>
    public static WorkflowDefinition CreateDocsAndSkillsWorkflow()
    {
        var workflow = new WorkflowDefinition
        {
            Name = "Docs & Skills",
            Code = DocsAndSkillsCode,
            Icon = "📚",
            Description = "Lightweight pipeline for documentation, skills, and instruction updates. Skips build/tests and enforces deterministic path-scope guardrails.",
            IsDefault = false,
            WorkspaceId = null,
            ExecutionMode = WorkflowExecutionMode.BranchAndMerge,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Stages = new List<StageDefinition>
            {
                new StageDefinition
                {
                    StageId = StandardStageIds.Implementation,
                    DisplayName = "Implementation",
                    Icon = "📝",
                    SequenceOrder = 1,
                    QueueTier = StageQueueTier.Implementation,
                    Kind = WorkflowStageKind.Agentic,
                    CsharpImplementationType = StageImplementationTypes.Agentic,
                    IsConflictResolutionTarget = true,
                    RequiresNonEmptyDiff = true,
                    ConfigurationJson = """
                    {
                      "AgentProfileId": null,
                      "RequiredMode": 1,
                      "MaxRetries": 6,
                      "TimeoutMinutes": 45,
                      "StageDirective": "You are a Staff Technical Writer & Agent Skills Author.\n1. Execute this documentation, SKILL.md, prompt, or repository instruction update adhering strictly to the task specification and repository conventions (AGENTS.md).\n2. Build and unit test steps are intentionally skipped in this workflow. Do NOT modify source code, project files, stylesheets, scripts, or CI workflows—any edit outside the allowed documentation/skills paths will be rejected and looped back by the deterministic path-scope guardrail.\n3. Verify all relative markdown links, YAML frontmatter syntax, checklist accuracy in docs/tasks/, and technical accuracy against the repository.\n4. If the task genuinely requires source code changes outside documentation/skills paths, invoke the 'ask' tool instead of editing out-of-scope files.",
                      "PromptTemplate": "Execute stage '{{ stage.display_name }}' for task #{{ task.id }}: {{ task.title }}\nPlease review the task specification in the system prompt and [ForgeTask Specification Document] below to begin execution.\n{{- if context.task_markdown_path }}\n\n[ForgeTask Specification Document]:\n{{ context.task_markdown_path }} (You can read or update this document with read/edit tools.)\n{{- end }}\n{{- if context.path_scope_feedback }}\n\n[Path-Scope Guardrail Violations to Remediate]:\n{{ context.path_scope_feedback }}\n{{- end }}\n{{- if context.reviewer_feedback }}\n\n[Reviewer Requested Changes / Feedback]:\n{{ context.reviewer_feedback }}\n{{- end }}\n{{- if context.answered_questions }}\n\n[Human Clarifications & Answers]:\n{{ for qa in context.answered_questions }}\nQ: {{ qa.prompt }}\nA: {{ qa.answer }}\n{{ end }}\n{{- end }}"
                    }
                    """
                },
                new StageDefinition
                {
                    StageId = ScopeGuardStageId,
                    DisplayName = "Path-Scope Guardrail",
                    Icon = "🚧",
                    SequenceOrder = 2,
                    QueueTier = StageQueueTier.Implementation,
                    Kind = WorkflowStageKind.Deterministic,
                    CsharpImplementationType = StageImplementationTypes.DeterministicPathScope,
                    ConfigurationJson = """{"Action": "PathScope", "LoopBackStageId": "{LOOPBACK}", "FailOnError": true, "TimeoutSeconds": 120, "ExtraParameters": {"AllowPatterns": "{ALLOW}", "DenyPatterns": "{DENY}"}}"""
                        .Replace("{LOOPBACK}", StandardStageIds.Implementation)
                        .Replace("{ALLOW}", DefaultDocsAndSkillsAllowPatterns)
                        .Replace("{DENY}", DefaultDocsAndSkillsDenyPatterns)
                },
                new StageDefinition
                {
                    StageId = StandardStageIds.CodeReviewAndFix,
                    DisplayName = "Code Review & Fix",
                    Icon = "🧐",
                    SequenceOrder = 3,
                    QueueTier = StageQueueTier.CodeReview,
                    Kind = WorkflowStageKind.Agentic,
                    CsharpImplementationType = StageImplementationTypes.Agentic,
                    ConfigurationJson = """
                    {
                      "AgentProfileId": null,
                      "RequiredMode": 2,
                      "LoopBackStageId": "{LOOPBACK}",
                      "MaxRetries": 6,
                      "TimeoutMinutes": 30,
                      "StageDirective": "You are a Principal Documentation & Skills Reviewer.\n1. Review the git diff against the base branch for technical accuracy against the actual repository, clarity, adherence to AGENTS.md and skill authoring conventions, valid relative links, valid YAML frontmatter, and zero leaked secrets.\n2. Compilation and unit test runs are NOT required in this workflow. Do NOT edit or create source code, project files, scripts, or CI workflows.\n3. TIER 0 - APPROVE (NO EDITS): If the docs/skills changes are accurate, complete, and clean, approve immediately without modifying files.\n4. TIER 1 - MINOR FIX (DIRECT EDIT): For small typos, broken relative links, or concise wording fixes strictly within documentation/skills paths, apply precision edits directly using 'edit' and approve.\n5. TIER 2 - REJECTION GATE: Reject via RequestChanges if documentation contradicts repository behavior, omits required sections, violates path scope, or contains leaked secrets.{{- if tools.has_request_changes }}\n   - Invoke the 'request_changes(feedback, reason)' tool immediately to reject.{{- else }}\n   - Conclude your final response with:\n     <request_changes>\n     [Detailed explanation of defects and required corrections]\n     </request_changes>{{- end }}",
                      "PromptTemplate": "Execute stage '{{ stage.display_name }}' for task #{{ task.id }}: {{ task.title }}\nPlease review the task specification in the system prompt and [ForgeTask Specification Document] below to begin execution.\n{{- if context.task_markdown_path }}\n\n[ForgeTask Specification Document]:\n{{ context.task_markdown_path }}\n{{- end }}\n{{- if context.implementation_summary }}\n\n[Implementation Agent Completion Summary]:\n{{ context.implementation_summary }}\n(Verify all claims directly against the git diff and referenced repository files.)\n{{- end }}\n{{- if context.review_diff }}\n\n[Git Diff ({{ task.base_branch }}...{{ task.feature_branch }})]:\n```diff\n{{ context.review_diff }}\n```\nTo inspect additional details, use 'bash' (e.g. git diff, git log).\n{{- else if context.review_diff_stat }}\n\n[Git Diff Summary]:\n```diff\n{{ context.review_diff_stat }}\n```\nTo inspect the diff of a specific file against base branch '{{ task.base_branch }}', run:\ngit diff {{ task.base_branch }}...{{ task.feature_branch }} -- <file-path>\n{{- end }}"
                    }
                    """.Replace("{LOOPBACK}", StandardStageIds.Implementation)
                },
                new StageDefinition
                {
                    StageId = PostReviewGuardStageId,
                    DisplayName = "Post-Review Scope & Security Guard",
                    Icon = "🛡️",
                    SequenceOrder = 4,
                    QueueTier = StageQueueTier.CodeReview,
                    Kind = WorkflowStageKind.Deterministic,
                    CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
                    ConfigurationJson = """{"Action": "CompositeVerification", "LoopBackStageId": "{LOOPBACK}", "FailOnError": true, "TimeoutSeconds": 300, "ExtraParameters": {"Stages": "path-scope,security-guardrail", "AllowPatterns": "{ALLOW}", "DenyPatterns": "{DENY}"}}"""
                        .Replace("{LOOPBACK}", StandardStageIds.Implementation)
                        .Replace("{ALLOW}", DefaultDocsAndSkillsAllowPatterns)
                        .Replace("{DENY}", DefaultDocsAndSkillsDenyPatterns)
                }
            }
        };

        foreach (var stage in workflow.Stages)
        {
            stage.Workflow = workflow;
        }

        return workflow;
    }

    /// <summary>
    /// Creates the canonical Epic business-goal verification workflow executing directly on the base branch.
    /// </summary>
    public static WorkflowDefinition CreateEpicVerificationWorkflow()
    {
        var workflow = new WorkflowDefinition
        {
            Name = "Epic Verification",
            Code = EpicVerificationCode,
            Icon = "🧭",
            Description = "Automated Epic business-goal verification pipeline on base branch: Integrated Baseline (build + test) -> Business-Goal Audit.",
            IsDefault = false,
            WorkspaceId = null,
            ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Stages = new List<StageDefinition>
            {
                new StageDefinition
                {
                    StageId = StandardStageIds.EpicIntegratedBaseline,
                    DisplayName = "Integrated Baseline",
                    Icon = "🧪",
                    SequenceOrder = 1,
                    QueueTier = StageQueueTier.Implementation,
                    Kind = WorkflowStageKind.Deterministic,
                    CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
                    ConfigurationJson = """{"Action": "CompositeBaseline", "FailOnError": false, "TimeoutSeconds": 900, "ExtraParameters": {"Stages": "build,test"}}"""
                },
                new StageDefinition
                {
                    StageId = StandardStageIds.EpicGoalAudit,
                    DisplayName = "Business-Goal Audit",
                    Icon = "🧭",
                    SequenceOrder = 2,
                    QueueTier = StageQueueTier.CodeReview,
                    Kind = WorkflowStageKind.Agentic,
                    CsharpImplementationType = StageImplementationTypes.Agentic,
                    IsConflictResolutionTarget = false,
                    RequiresNonEmptyDiff = false,
                    ConfigurationJson = """
                    {
                      "AgentProfileId": null,
                      "RequiredMode": 0,
                      "MaxRetries": 4,
                      "TimeoutMinutes": 45,
                      "StageDirective": "You are a Principal Product & Systems Auditor verifying an Epic's end-to-end business objective on the integrated base branch.\n1. You are running in a clean detached verification checkout of the base branch. Do NOT attempt to edit files, write files, commit, or push branches.\n2. Audit the integrated codebase using 'read' and targeted 'bash' verification commands against the Epic specification, the child task ledger, the integrated baseline build/test results, and any prior verification round reports.\n3. Verify that all merged child tasks integrate cleanly together with no missed wiring, regressions, or unmet business criteria.\n4. OUTCOME A — GOAL ACHIEVED: If every business objective and acceptance criterion is satisfied and the integrated baseline passes, write a clear Verification Report citing verified files and test runs, and finish WITHOUT calling 'propose_tasks'.\n5. OUTCOME B — GAPS OR FAILURES FOUND: If any business criterion is unmet, wiring is missing, or integrated build/tests failed, invoke 'propose_tasks' to propose concrete, PR-sized follow-up tasks (with depends_on_ids/dependsOnTitles, workflow, affectedFiles, and acceptanceCriteria) addressing each gap. Explain every finding and proposed task clearly in your final Verification Report. Every proposed task enters human review as 'Suggested' and re-gates this Epic until resolved.\n6. If a genuine business ambiguity blocks verification, invoke 'ask' instead of guessing.",
                      "PromptTemplate": "Execute Epic verification round #{{ context.verification_round }} ('{{ stage.display_name }}') for Epic #{{ task.id }}: {{ task.title }}\nBase branch verification checkout: {{ task.base_branch }}\n\n[Epic Specification]:\n{{ task.description }}\n{{- if context.epic_ledger }}\n\n[Child Task Ledger]:\n{{ context.epic_ledger }}\n{{- end }}\n{{- if context.baseline_results }}\n\n[Stage 1 Integrated Baseline Results]:\n{{ context.baseline_results }}\n{{- end }}\n{{- if context.prior_verification_rounds }}\n\n[Prior Verification Rounds History]:\n{{ context.prior_verification_rounds }}\n{{- end }}\n{{- if context.answered_questions }}\n\n[Human Clarifications & Answers]:\n{{ for qa in context.answered_questions }}\nQ: {{ qa.prompt }}\nA: {{ qa.answer }}\n{{ end }}\n{{- end }}"
                    }
                    """
                }
            }
        };

        foreach (var stage in workflow.Stages)
        {
            stage.Workflow = workflow;
        }

        return workflow;
    }
}
