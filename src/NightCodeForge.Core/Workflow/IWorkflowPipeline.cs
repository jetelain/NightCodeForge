using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Sequence of stages defining an end-to-end task execution workflow.
/// </summary>
public interface IWorkflowPipeline
{
    WorkflowExecutionMode ExecutionMode => WorkflowExecutionMode.BranchAndMerge;
    IReadOnlyList<IWorkflowStage> Stages { get; }
    IWorkflowStage? InitialStage => Stages.FirstOrDefault();
    IWorkflowStage? GetNextStage(string currentStageId);
    IWorkflowStage? GetStage(string stageId);
    IWorkflowStage ResolveConflictResolutionTargetStage() =>
        WorkflowPipelineConflictTargetResolver.Resolve(this);
}

/// <summary>
/// Resolves the designated merge conflict resolution target stage for a pipeline.
/// </summary>
public static class WorkflowPipelineConflictTargetResolver
{
    public static IWorkflowStage Resolve(IWorkflowPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);

        if (pipeline.ExecutionMode != WorkflowExecutionMode.BranchAndMerge)
        {
            throw new WorkflowValidationException(
                $"Workflow execution mode '{pipeline.ExecutionMode}' does not support merge conflict resolution.");
        }

        var explicitTargets = pipeline.Stages.Where(s => s.IsConflictResolutionTarget).ToList();
        if (explicitTargets.Count == 1)
        {
            return explicitTargets[0];
        }

        if (explicitTargets.Count > 1)
        {
            var ids = string.Join(", ", explicitTargets.Select(s => s.StageId));
            throw new WorkflowValidationException(
                $"Workflow defines multiple conflict resolution target stages: [{ids}]. Exactly one is allowed.");
        }

        var fullAgenticStages = pipeline.Stages
            .Where(s => s.Kind == WorkflowStageKind.Agentic && s.RequiredMode == AgentMode.Full)
            .ToList();

        if (fullAgenticStages.Count == 1)
        {
            return fullAgenticStages[0];
        }

        if (fullAgenticStages.Count > 1)
        {
            var ids = string.Join(", ", fullAgenticStages.Select(s => s.StageId));
            throw new WorkflowValidationException(
                $"Workflow contains multiple Agentic Full-mode stages ([{ids}]) and none is marked IsConflictResolutionTarget.");
        }

        throw new WorkflowValidationException(
            "BranchAndMerge workflow must define a conflict resolution target stage (IsConflictResolutionTarget = true) or a single Agentic Full-mode stage.");
    }
}

/// <summary>
/// Default implementation of an ordered workflow pipeline.
/// </summary>
public class WorkflowPipeline : IWorkflowPipeline
{
    public WorkflowExecutionMode ExecutionMode { get; }
    public IReadOnlyList<IWorkflowStage> Stages { get; }
    public IWorkflowStage? InitialStage => Stages.FirstOrDefault();

    public WorkflowPipeline(IEnumerable<IWorkflowStage> stages)
        : this(stages, WorkflowExecutionMode.BranchAndMerge)
    {
    }

    public WorkflowPipeline(IEnumerable<IWorkflowStage> stages, WorkflowExecutionMode executionMode)
    {
        if (stages == null) throw new ArgumentNullException(nameof(stages));
        Stages = stages.ToList().AsReadOnly();
        ExecutionMode = executionMode;
    }

    public IWorkflowStage? GetStage(string stageId)
    {
        return Stages.FirstOrDefault(s => string.Equals(s.StageId, stageId, StringComparison.OrdinalIgnoreCase));
    }

    public IWorkflowStage ResolveConflictResolutionTargetStage() =>
        WorkflowPipelineConflictTargetResolver.Resolve(this);

    public IWorkflowStage? GetNextStage(string currentStageId)
    {
        if (string.IsNullOrWhiteSpace(currentStageId))
        {
            return Stages.FirstOrDefault();
        }

        var index = Stages.ToList().FindIndex(s => string.Equals(s.StageId, currentStageId, StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && index + 1 < Stages.Count)
        {
            return Stages[index + 1];
        }

        return null;
    }
}
