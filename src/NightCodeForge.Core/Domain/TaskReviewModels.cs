using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Domain;

/// <summary>
/// Snapshot of task review state for presentation in review workflows.
/// </summary>
public record TaskReviewSnapshot(
    int TaskId,
    string Title,
    string FeatureBranch,
    string BaseBranch,
    MergeMode MergeMode,
    TaskOverallStatus Status,
    IReadOnlyList<FileDiffSummary> Files,
    QualityGateMetrics GateMetrics,
    bool HasResolvedConflict = false,
    bool HasExecutionRun = false,
    int? PullRequestNumber = null,
    string? PullRequestUrl = null,
    string? ExternalSource = null,
    string? ExternalReferenceId = null,
    int WorkspaceId = 0,
    TaskSecurityReport? SecurityReport = null);

/// <summary>
/// Quality gate metrics associated with a task review.
/// </summary>
public record QualityGateMetrics(
    double BaselineCoverage,
    double CurrentCoverage,
    double CoverageDelta,
    int BaselineWarnings,
    int CurrentWarnings,
    int WarningDelta,
    int TotalTests,
    int PassedTests,
    int FailedTests,
    int DurationMs);
