namespace NightCodeForge.Core.Domain;

/// <summary>
/// Verdict emitted by an automated Epic business-goal verification round.
/// </summary>
public enum EpicVerificationVerdict
{
    Passed = 0,
    GapsFound = 1
}

/// <summary>
/// Structured record persisted in <c>PipelineDataBag</c> and audit history for each automated Epic verification round.
/// </summary>
public sealed record EpicVerificationRoundRecord(
    int RoundIndex,
    DateTime CompletedAtUtc,
    string StageId,
    string? ModelId,
    bool BuildSucceeded,
    int TestsTotal,
    int TestsPassed,
    int TestsFailed,
    string BaselineSummary,
    EpicVerificationVerdict Verdict,
    string ReportBody,
    IReadOnlyList<int> ProposedTaskIds);

/// <summary>
/// Concise ledger entry representing one child task under an Epic during business-goal verification.
/// </summary>
public sealed record EpicChildTaskLedgerEntry(
    int Id,
    string Title,
    TaskOverallStatus Status,
    MergeMode MergeMode,
    string? SquashCommitSha,
    string Summary,
    string DiffStat);
