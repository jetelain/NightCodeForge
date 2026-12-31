using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Repositories;

/// <summary>
/// Repository interface for persisting and loading WorkflowDefinition and StageDefinition entities.
/// </summary>
public interface IWorkflowRepository
{
    Task<WorkflowDefinition?> GetByIdWithStagesAsync(int workflowId, CancellationToken cancellationToken = default);
    Task<WorkflowDefinition?> GetDefaultWorkflowWithStagesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorkflowDefinition>> GetWorkflowsAsync(int? workspaceId = null, CancellationToken cancellationToken = default);
    Task<WorkflowDefinition> CreateWorkflowAsync(WorkflowDefinition workflow, CancellationToken cancellationToken = default);
    Task UpdateWorkflowAsync(WorkflowDefinition workflow, CancellationToken cancellationToken = default);
    Task DeleteWorkflowAsync(int workflowId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Lookup helpers for resolving persisted workflows by code with workspace-over-global precedence.
/// </summary>
public static class WorkflowRepositoryExtensions
{
    public static async Task<WorkflowDefinition?> FindByCodeAsync(
        this IWorkflowRepository repository,
        string code,
        int? workspaceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var trimmed = code.Trim();
        var workflows = await repository.GetWorkflowsAsync(workspaceId, cancellationToken).ConfigureAwait(false);

        if (workspaceId.HasValue)
        {
            var scoped = workflows.FirstOrDefault(w =>
                w.WorkspaceId == workspaceId.Value &&
                string.Equals(w.Code, trimmed, StringComparison.OrdinalIgnoreCase));
            if (scoped != null)
            {
                return scoped;
            }
        }

        return workflows.FirstOrDefault(w =>
            w.WorkspaceId == null &&
            string.Equals(w.Code, trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
