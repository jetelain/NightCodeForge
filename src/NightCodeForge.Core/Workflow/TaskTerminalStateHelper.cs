using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Shared helper applying terminal task state transitions (skipping pending questions
/// and clearing transient conflict-resolution PipelineDataBag keys).
/// </summary>
internal static class TaskTerminalStateHelper
{
    internal static void ApplyTerminalState(
        ForgeTask task,
        TaskOverallStatus terminalStatus,
        bool clearCurrentStageId = false)
    {
        task.Status = terminalStatus;
        if (clearCurrentStageId)
        {
            task.CurrentStageId = string.Empty;
        }
        task.IsWaitingForHuman = false;
        task.InterruptedStageId = null;
        task.InterruptedAgentProfileId = null;
        task.UpdatedAt = DateTime.UtcNow;

        if (task.Questions != null)
        {
            foreach (var question in task.Questions.Where(q => q.Status == QuestionStatus.Pending))
            {
                question.Status = QuestionStatus.Skipped;
            }
        }

        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        bag.Remove(PipelineDataBagKeys.HasResolvedConflict);
        bag.Remove(PipelineDataBagKeys.ConflictResolutionAttempts);
        bag.Remove(PipelineDataBagKeys.TotalConflictResolutionAttempts);
        bag.Remove(PipelineDataBagKeys.LifetimeConflictDetections);
        task.PipelineDataJson = bag.ToJson();
    }
}
