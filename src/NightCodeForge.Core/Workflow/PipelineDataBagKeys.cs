namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Canonical keys and helpers for accessing workflow state in <see cref="PipelineDataBag"/>.
/// </summary>
public static class PipelineDataBagKeys
{
    public const string LastHumanAnswer = "LastHumanAnswer";
    public const string LastHumanAnswerJson = "LastHumanAnswerJson";
    public const string ApprovedPlan = "Stage1.ApprovedPlan";
    public const string CompilerErrors = "diagnostics.compiler_errors";
    public const string PendingProposals = "PendingProposals";
    public const string TriageCreatedTaskIds = "triage.created_task_ids";
    public const string TriageModifiedTaskIds = "triage.modified_task_ids";
    public const string TriageRemovedTaskIds = "triage.removed_task_ids";
    public const string TaskMarkdownPath = "TaskMarkdownPath";
    public const string SerializedMemory = "SerializedMemory";
    public const string ReviewerFeedback = "ReviewerFeedback";
    public const string ReviewDiffStat = "ReviewDiffStat";
    public const string ReviewDiff = "ReviewDiff";
    public const string MaxRetries = "Workflow.MaxRetries";
    public const string RetryCount = "Workflow.RetryCount";
    public const string StageRetries = "Workflow.StageRetries";
    public const string LoopBackId = "Stage.LoopBackId";
    public const string BuildCommand = "build.command";
    public const string TestCommand = "test.command";
    public const string FormatCommand = "format.command";
    public const string SastCommand = "sast.command";
    public const string CoverageCommand = "coverage.command";
    public const string BuildTimeoutSeconds = "build.timeout_seconds";
    public const string TestTimeoutSeconds = "test.timeout_seconds";
    public const string TestsCurrentTotal = "tests.current.total";
    public const string TestsCurrentPassed = "tests.current.passed";
    public const string TestsCurrentFailed = "tests.current.failed";
    public const string TestsCurrentDurationMs = "tests.current.duration_ms";
    public const string TestsBaselineTotal = "tests.baseline.total";
    public const string CoverageCurrentLineRate = "coverage.current.line_rate";
    public const string CoverageBaselineLineRate = "coverage.baseline.line_rate";
    public const string CoverageDelta = "coverage.delta";
    public const string CoverageCurrent = "coverage.current";
    public const string CoverageBaseline = "coverage.baseline";
    public const string TestsTotal = "tests.total";
    public const string TestsPassed = "tests.passed";
    public const string TestsFailed = "tests.failed";
    public const string TestsDurationMs = "tests.duration_ms";
    public const string WarningsCurrentCount = "warnings.current.count";
    public const string WarningsBaselineCount = "warnings.baseline.count";
    public const string FailedTests = "diagnostics.failed_tests";
    public const string FailedTestsTruncated = "diagnostics.failed_tests_truncated";
    public const string AllowNoTests = "tests.allow_no_tests";
    public const string IgnoreFormatFailures = "format.ignore_failures";
    public const string TestFailureReason = "test.failure.reason";
    public const string BuildFailureReason = "build.failure.reason";
    public const string FormatFailureReason = "format.failure.reason";
    public const string CoverageFailureReason = "coverage.failure.reason";
    public const string SastFailureReason = "sast.failure.reason";
    public const string SastReport = "sast.report";
    public const string SecurityGuardrailReport = "security.guardrail.report";
    public const string PathScopeReport = "path_scope.report";
    public const string PathScopeViolations = "path_scope.violations";
    public const string PathScopeRemediationFeedback = "path_scope.remediation_feedback";
    public const string SastGateStatus = "sast.gate.status";
    public const string SastFindingsSummary = "sast.findings.summary";
    public const string RatchetFailureReason = "ratchet.failure.reason";
    public const string WarningsCurrentTotal = "warnings.current.total";
    public const string WarningsBaselineTotal = "warnings.baseline.total";
    public const string WarningsDelta = "warnings.delta";
    public const string WarningsNew = "warnings.new";
    public const string ReviewFiles = "ReviewFiles";
    public const string DiscoveredSymbols = "DiscoveredSymbols";
    public const string OptimizationFlags = "OptimizationFlags";
    public const string PendingSyntheticPriming = "PendingSyntheticPriming";
    /// <summary>One-shot operator or remediation recovery hint injected into the next stage execution context and cleared upon consumption.</summary>
    public const string RecoveryHint = "RecoveryHint";
    /// <summary>Conversation history rebuilt from database turns by startup recovery; consumed once by the orchestrator.</summary>
    public const string RecoveredSerializedMemory = "RecoveredSerializedMemory";

    // Autonomous Git Conflict Management & Re-Review Lifecycle
    public const string ConflictFiles = "conflict.files";
    public const string ConflictBaseBranch = "conflict.base_branch";
    public const string ConflictDetectedAt = "conflict.detected_at";
    public const string ConflictResolutionAttempts = "conflict.resolution_attempts";
    public const string TotalConflictResolutionAttempts = "conflict.total_resolution_attempts";
    public const string LifetimeConflictDetections = "conflict.lifetime_detections";
    public const string HasResolvedConflict = "conflict.has_resolved";

    // Automated Epic Verification Rounds & Context
    public const string EpicVerificationRound = "epic.verification_round";
    public const string EpicVerificationRounds = "epic.verification_rounds";
    public const string EpicVerificationContext = "epic.verification_context";
    public const string EpicChildLedger = "epic.child_ledger";
    public const string EpicBaselineSummary = "epic.baseline_summary";
    public const string EpicBaselineBuildSucceeded = "epic.baseline_build_succeeded";

    public static string StageSummary(string stageId) => $"StageSummary_{stageId}";
    public static string StageCommand(string stageId) => $"{stageId}.command";
    public static string StageOutput(string stageId) => $"{stageId}.output";
    public static string StageCommands(string stageId) => $"{stageId}.commands";
    public static string StageToolResultMetadata(string stageId) => $"{stageId}.tool_result_metadata";
}
