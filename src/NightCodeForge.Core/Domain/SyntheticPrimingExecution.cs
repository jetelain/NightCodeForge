namespace NightCodeForge.Core.Domain;

/// <summary>
/// Immutable record capturing deterministic stage execution outputs used to pre-seed
/// downstream agent conversation history (Synthetic Conversation Priming).
/// </summary>
public sealed record SyntheticPrimingExecution(
    string SourceStageId,
    string ToolName = CanonicalToolNames.Bash,
    string Command = "",
    string Output = "",
    bool IsSuccess = true,
    long? DurationMs = null,
    bool IsPreFiltered = false,
    string? TargetStageId = null)
{
    public bool IsEligibleForStage(string stageId, bool hasActiveConflict) =>
        !hasActiveConflict &&
        !string.IsNullOrWhiteSpace(stageId) &&
        !string.IsNullOrWhiteSpace(TargetStageId) &&
        string.Equals(TargetStageId, stageId, StringComparison.OrdinalIgnoreCase);
}
