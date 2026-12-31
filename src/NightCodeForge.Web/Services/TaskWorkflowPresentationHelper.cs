using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure presentation and editability helpers for displaying and selecting a task's execution workflow.
/// </summary>
public static class TaskWorkflowPresentationHelper
{
    public static bool CanEditWorkflow(ForgeTask? task) =>
        task != null &&
        !task.HasExecutionRun &&
        task.Status is TaskOverallStatus.Draft or TaskOverallStatus.Suggested or TaskOverallStatus.Open;

    public static WorkflowDefinition? ResolveAssignedWorkflow(
        ForgeTask? task,
        IReadOnlyList<WorkflowDefinition>? availableWorkflows)
    {
        if (task == null)
        {
            return null;
        }

        if (task.WorkflowId.HasValue && task.WorkflowId.Value > 0)
        {
            if (availableWorkflows is { Count: > 0 })
            {
                var matched = availableWorkflows.FirstOrDefault(w => w.Id == task.WorkflowId.Value);
                if (matched != null)
                {
                    return matched;
                }
            }

            if (task.Workflow != null && task.Workflow.Id == task.WorkflowId.Value)
            {
                return task.Workflow;
            }

            // Explicit WorkflowId is missing from loaded workflows; never misrepresent it as the default workflow.
            return null;
        }

        if (task.Workflow != null)
        {
            return task.Workflow;
        }

        return availableWorkflows?.FirstOrDefault(w => w.IsDefault);
    }

    public static string GetBadgeLabel(WorkflowDefinition? workflow, ForgeTask? task = null)
    {
        if (workflow == null)
        {
            if (task?.WorkflowId is > 0)
            {
                return $"⚠️ Missing Workflow (#{task.WorkflowId.Value})";
            }

            return "Default Workflow";
        }

        var icon = string.IsNullOrWhiteSpace(workflow.Icon) ? "⚡" : workflow.Icon.Trim();
        return $"{icon} {workflow.Name}";
    }

    public static string GetBadgeTitle(WorkflowDefinition? workflow)
    {
        if (workflow == null)
        {
            return "Assigned execution workflow pipeline";
        }

        return $"{workflow.Name} ({workflow.Code}): {workflow.Description}".Trim();
    }

    public static string GetBadgeCssClass(WorkflowDefinition? workflow)
    {
        if (workflow == null)
        {
            return "badge-neutral";
        }

        if (string.Equals(workflow.Code, StandardWorkflowDefinitions.DocsAndSkillsCode, StringComparison.OrdinalIgnoreCase))
        {
            return "badge-info";
        }

        if (string.Equals(workflow.Code, StandardWorkflowDefinitions.EpicVerificationCode, StringComparison.OrdinalIgnoreCase))
        {
            return "badge-purple";
        }

        return "badge-neutral";
    }

    public static bool IsNonDefaultWorkflow(WorkflowDefinition? workflow) =>
        workflow != null && !workflow.IsDefault;

    public static IReadOnlyList<WorkflowDefinition> FilterCompatibleWorkflows(
        IReadOnlyList<WorkflowDefinition> workflows,
        TaskKind kind)
    {
        ArgumentNullException.ThrowIfNull(workflows);
        var requiredMode = TaskHierarchyValidator.GetRequiredExecutionMode(kind);
        return workflows.Where(w => w.ExecutionMode == requiredMode).ToList();
    }

    public static string GetOptionLabel(WorkflowDefinition workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var icon = string.IsNullOrWhiteSpace(workflow.Icon) ? "⚡" : workflow.Icon.Trim();
        var defaultSuffix = workflow.IsDefault ? " (Default)" : string.Empty;
        return $"{icon} {workflow.Name} [{workflow.Code}]{defaultSuffix}";
    }

    public static int? ParseSelectedWorkflowId(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        return int.TryParse(rawValue.Trim(), out var parsedId) && parsedId > 0
            ? parsedId
            : null;
    }
}
