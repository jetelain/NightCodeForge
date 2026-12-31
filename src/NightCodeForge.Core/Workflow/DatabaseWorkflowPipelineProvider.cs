using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Database-driven pipeline provider constructing dynamic IWorkflowPipeline sequences
/// from persisted WorkflowDefinition and StageDefinition metadata.
/// </summary>
public class DatabaseWorkflowPipelineProvider : IWorkflowPipelineProvider
{
    private readonly IWorkflowRepository _workflowRepo;
    private readonly IWorkflowStageFactory _stageFactory;

    public DatabaseWorkflowPipelineProvider(IWorkflowRepository workflowRepo, IWorkflowStageFactory stageFactory)
    {
        _workflowRepo = workflowRepo ?? throw new ArgumentNullException(nameof(workflowRepo));
        _stageFactory = stageFactory ?? throw new ArgumentNullException(nameof(stageFactory));
    }

    public async Task<IWorkflowPipeline> GetPipelineAsync(ForgeTask task, CancellationToken cancellationToken = default)
    {
        if (task == null) throw new ArgumentNullException(nameof(task));

        WorkflowDefinition? workflow = null;
        if (task.WorkflowId.HasValue && task.WorkflowId.Value > 0)
        {
            workflow = await _workflowRepo.GetByIdWithStagesAsync(task.WorkflowId.Value, cancellationToken);
            if (workflow == null)
            {
                throw new WorkflowNotFoundException(task.WorkflowId.Value);
            }
        }
        else if (task.Kind == TaskKind.Epic)
        {
            workflow = await _workflowRepo.FindByCodeAsync(
                StandardWorkflowDefinitions.EpicVerificationCode,
                task.WorkspaceId,
                cancellationToken);
            if (workflow == null)
            {
                throw new WorkflowNotFoundException(
                    $"Default Epic workflow '{StandardWorkflowDefinitions.EpicVerificationCode}' is not seeded for workspace {task.WorkspaceId}.");
            }
            workflow = await _workflowRepo.GetByIdWithStagesAsync(workflow.Id, cancellationToken)
                ?? throw new WorkflowNotFoundException(
                    $"Default Epic workflow '{StandardWorkflowDefinitions.EpicVerificationCode}' (#{workflow.Id}) was not found when loading stages.");
        }
        else
        {
            workflow = await _workflowRepo.GetDefaultWorkflowWithStagesAsync(cancellationToken);
        }

        if (workflow == null || workflow.Stages.Count == 0)
        {
            throw new WorkflowNotFoundException(
                task.Kind == TaskKind.Epic
                    ? $"Default Epic workflow '{StandardWorkflowDefinitions.EpicVerificationCode}' contains no stages."
                    : "Default workflow is not seeded or contains no stages.");
        }

        TaskHierarchyValidator.ValidateWorkflowCompatibility(task.Kind, workflow, task.Id > 0 ? task.Id : null);

        if (!task.WorkflowId.HasValue || task.WorkflowId.Value <= 0)
        {
            task.WorkflowId = workflow.Id;
        }

        WorkflowDefinitionValidator.Validate(workflow);

        var stages = workflow.Stages
            .OrderBy(s => s.SequenceOrder)
            .Select(_stageFactory.CreateStage)
            .ToList();

        return new WorkflowPipeline(stages, workflow.ExecutionMode);
    }

    public async Task<int> ResolveWorkflowIdByCodeAsync(string workflowCode, int? workspaceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workflowCode))
        {
            throw new WorkflowValidationException("Workflow code cannot be empty.");
        }

        var workflow = await _workflowRepo.FindByCodeAsync(workflowCode, workspaceId, cancellationToken).ConfigureAwait(false);
        if (workflow == null)
        {
            throw new WorkflowNotFoundException(
                $"Unknown workflow code '{workflowCode.Trim()}' for workspace {workspaceId?.ToString() ?? "global"}.");
        }

        return workflow.Id;
    }
}
