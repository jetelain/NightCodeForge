using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Shared constants for workspace sandbox build and fast-test verification.
/// </summary>
public static class WorkspaceVerificationConstants
{
    public const int MaxVerificationSummaryLength = 4096;
    public const int MaxVerifiedCommitShaLength = 64;
    public const int MaxOutputTailLength = 4000;
    public const int MinTimeoutSeconds = 10;
    public const int MaxTimeoutSeconds = 3600;
    public const string ConfigRelativePath = ".nightcodeforge/config.json";
}

/// <summary>
/// Identifies a phase of the 4-phase workspace verification pipeline.
/// </summary>
public enum WorkspaceVerificationPhaseKind
{
    WorktreeCheckout = 0,
    EnvironmentDoctor = 1,
    Build = 2,
    Test = 3
}

/// <summary>
/// Outcome status of a single verification phase.
/// </summary>
public enum WorkspaceVerificationPhaseStatus
{
    Passed = 0,
    Warning = 1,
    Failed = 2,
    Skipped = 3
}

/// <summary>
/// Options controlling a single workspace sandbox verification run.
/// </summary>
public sealed record WorkspaceVerificationRequest(
    bool SkipTests = false,
    int? TimeoutSeconds = null);

/// <summary>
/// Parsed test summary reported by the verification test phase.
/// </summary>
public sealed record WorkspaceVerificationTestSummary(
    int Total,
    int Passed,
    int Failed,
    bool AllowNoTests,
    bool UsedFastCategoryFilter);

/// <summary>
/// Result of a single phase inside the workspace verification pipeline.
/// </summary>
public sealed record WorkspaceVerificationPhaseResult(
    WorkspaceVerificationPhaseKind Phase,
    string Name,
    WorkspaceVerificationPhaseStatus Status,
    int? ExitCode,
    long DurationMs,
    string? Command,
    string Summary,
    string? StdoutTail = null,
    string? StderrTail = null);

/// <summary>
/// Structured result returned by <see cref="IWorkspaceVerificationService.VerifyWorkspaceAsync"/>.
/// </summary>
public sealed record WorkspaceVerificationResult(
    int WorkspaceId,
    string WorkspaceName,
    WorkspaceVerificationStatus Status,
    DateTime VerifiedAtUtc,
    string? BaseBranch,
    string? VerifiedCommitSha,
    string? ContainerImage,
    string? ContainerName,
    string ExecutionMode,
    bool SkipTests,
    long TotalDurationMs,
    string Summary,
    IReadOnlyList<WorkspaceVerificationPhaseResult> Phases,
    WorkspaceVerificationTestSummary? TestSummary,
    IReadOnlyList<string> RemediationHints);

/// <summary>
/// Executes a non-destructive, repeatable 4-phase in-sandbox build and fast-test smoke check
/// to verify a workspace is genuinely ready for autonomous tasks.
/// </summary>
public interface IWorkspaceVerificationService
{
    Task<WorkspaceVerificationResult> VerifyWorkspaceAsync(
        int workspaceId,
        WorkspaceVerificationRequest request,
        CancellationToken cancellationToken = default);
}
