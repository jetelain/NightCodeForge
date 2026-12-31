using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Represents an executable step (agentic or deterministic) within a workflow pipeline.
/// </summary>
public interface IWorkflowStage
{
    string StageId { get; }
    string DisplayName { get; }
    WorkflowStageKind Kind { get; }
    StageQueueTier QueueTier { get; set; }
    string StageDirective => string.Empty;
    AgentMode RequiredMode => AgentMode.Full;
    string? PromptTemplate => null;
    string? LoopBackStageId => null;
    bool IsConflictResolutionTarget => false;
    bool RequiresNonEmptyDiff => false;
    int MaxRetries => WorkflowDefaults.DefaultMaxStageRetries;
    string BuildBootstrapPrompt(ForgeTask task, PipelineContext context, string? stageDirective = null) =>
        DefaultBootstrapPromptBuilder.Build(this, task, context, stageDirective);
    Task<StageExecutionResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken = default);
}
