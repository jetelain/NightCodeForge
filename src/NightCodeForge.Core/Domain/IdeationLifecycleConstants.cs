using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Domain;

/// <summary>
/// Centralized constants and lifecycle predicates for Ideation Quick Notes, tri-state proposals,
/// suggestion deletion guards, and automated 24-hour draft TTL pruning.
/// </summary>
public static class IdeationLifecycleConstants
{
    // Quick Note intake defaults
    public const TaskOverallStatus QuickNoteDefaultStatus = TaskOverallStatus.Suggested;
    public const TaskOrigin QuickNoteDefaultOrigin = TaskOrigin.Ideation;
    public const int QuickNoteDefaultPriority = TaskPriority.Normal;
    public const TaskDifficulty QuickNoteDefaultDifficulty = TaskDifficulty.Standard;
    public const MergeMode QuickNoteDefaultMergeMode = MergeMode.ManualReviewRequired;

    // Audit reasons
    public const string QuickNoteAuditReason = "Captured quick note into Ideation Backlog";
    public const string ApproveProposalAuditReason = "Approved draft proposal and queued for execution";
    public const string KeepProposalAsSuggestionAuditReason = "Saved draft proposal to Ideation Backlog as Suggested";
    public const string CreateApprovedProposalAuditReason = "Created and approved task proposal from Ideation";
    public const string CreateSuggestionProposalAuditReason = "Created task proposal from Ideation as Suggested";

    // Automated 24h Draft TTL Pruning (Hangfire recurring job)
    public const string DraftPruningRecurringJobId = "ideation-draft-pruning";
    public const string DraftPruningCronSchedule = "0 3 * * *";
    public const int DraftPruningConcurrentTimeoutSeconds = 60;
    public static readonly TimeSpan DefaultDraftTtl = TimeSpan.FromHours(24);

    /// <summary>
    /// Returns true if a dependent task status blocks deleting a Suggested task from the Ideation Backlog.
    /// Cancelled, Rejected, and Triage dependents do not block deletion.
    /// </summary>
    public static bool IsActiveDependentBlockingSuggestionDeletion(TaskOverallStatus status) =>
        status is not (TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected or TaskOverallStatus.Triage);

    /// <summary>
    /// Returns true if a dependent task status blocks pruning an expired Draft task.
    /// Non-Draft tasks other than Triage, Cancelled, or Rejected block pruning.
    /// </summary>
    public static bool IsActiveDependentBlockingDraftPruning(TaskOverallStatus status) =>
        status is not (TaskOverallStatus.Draft or TaskOverallStatus.Triage or TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected);
}
