using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Core.Domain;

/// <summary>
/// Cohesive domain validator enforcing 1-level Epic hierarchy invariants and
/// <see cref="TaskKind"/> / <see cref="WorkflowExecutionMode"/> compatibility.
/// </summary>
public static class TaskHierarchyValidator
{
    public const string TaskKindToken = "task";
    public const string EpicKindToken = "epic";

    /// <summary>
    /// Parses a string token ("task" or "epic") into <see cref="TaskKind"/>.
    /// Returns <see langword="null"/> when <paramref name="rawKind"/> is null or whitespace;
    /// otherwise throws <see cref="TaskHierarchyValidationException"/> on invalid values.
    /// </summary>
    public static TaskKind? ParseKind(string? rawKind, int? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(rawKind))
        {
            return null;
        }

        return rawKind.Trim().ToLowerInvariant() switch
        {
            TaskKindToken => TaskKind.Task,
            EpicKindToken => TaskKind.Epic,
            _ => throw new TaskHierarchyValidationException(
                $"Invalid task kind '{rawKind.Trim()}'. Allowed values are '{TaskKindToken}' and '{EpicKindToken}'.",
                taskId)
        };
    }

    /// <summary>
    /// Parses a numeric task ID with at most one optional leading '#'.
    /// </summary>
    public static bool TryParseNumericTaskId(string? raw, out int taskId)
    {
        taskId = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..];
        }

        return int.TryParse(trimmed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out taskId)
            && taskId > 0;
    }

    /// <summary>
    /// Formats a <see cref="TaskKind"/> as its canonical lowercase token.
    /// </summary>
    public static string FormatKind(TaskKind kind) => kind switch
    {
        TaskKind.Task => TaskKindToken,
        TaskKind.Epic => EpicKindToken,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported TaskKind value.")
    };

    /// <summary>
    /// Validates parent-child hierarchy invariants for a task being created or mutated.
    /// </summary>
    public static void ValidateParentAssignment(
        int? taskId,
        int workspaceId,
        TaskKind kind,
        int? parentTaskId,
        ForgeTask? parentTask)
    {
        if (!parentTaskId.HasValue)
        {
            return;
        }

        if (parentTaskId.Value <= 0)
        {
            throw new TaskHierarchyValidationException(
                $"Invalid parent task ID '{parentTaskId.Value}'. Parent task ID must be a positive integer.",
                taskId,
                parentTaskId);
        }

        if (taskId.HasValue && taskId.Value > 0 && parentTaskId.Value == taskId.Value)
        {
            throw new TaskHierarchyValidationException(
                $"Task #{taskId.Value} cannot reference itself as its parent.",
                taskId,
                parentTaskId);
        }

        if (kind == TaskKind.Epic)
        {
            var label = taskId.HasValue && taskId.Value > 0 ? $"Epic #{taskId.Value}" : "An Epic task";
            throw new TaskHierarchyValidationException(
                $"{label} cannot have a parent task (#{parentTaskId.Value}). Only 1-level Epic hierarchies are supported.",
                taskId,
                parentTaskId);
        }

        if (parentTask == null)
        {
            throw new TaskHierarchyValidationException(
                $"Parent task #{parentTaskId.Value} does not exist.",
                taskId,
                parentTaskId);
        }

        if (parentTask.WorkspaceId != workspaceId)
        {
            throw new TaskHierarchyValidationException(
                $"Parent task #{parentTask.Id} belongs to workspace #{parentTask.WorkspaceId}, not workspace #{workspaceId}.",
                taskId,
                parentTask.Id);
        }

        if (parentTask.Kind != TaskKind.Epic)
        {
            throw new TaskHierarchyValidationException(
                $"Parent task #{parentTask.Id} has kind '{parentTask.Kind}'. Only tasks with kind 'Epic' may be assigned as a parent.",
                taskId,
                parentTask.Id);
        }
    }

    /// <summary>
    /// Validates a change of <see cref="TaskKind"/> on an existing task.
    /// </summary>
    public static void ValidateKindTransition(
        int taskId,
        TaskKind currentKind,
        TaskKind targetKind,
        int? effectiveParentTaskId,
        int existingChildCount)
    {
        if (targetKind == TaskKind.Epic && effectiveParentTaskId.HasValue)
        {
            throw new TaskHierarchyValidationException(
                $"Task #{taskId} cannot be changed to kind 'Epic' while it has parent task #{effectiveParentTaskId.Value}. Clear its parent first.",
                taskId,
                effectiveParentTaskId);
        }

        if (currentKind == TaskKind.Epic && targetKind == TaskKind.Task && existingChildCount > 0)
        {
            throw new TaskHierarchyValidationException(
                $"Epic #{taskId} cannot be demoted to kind 'Task' while it still has {existingChildCount} child task(s). Detach or remove children first.",
                taskId);
        }
    }

    /// <summary>
    /// Validates that a task's <see cref="TaskKind"/> matches its workflow's <see cref="WorkflowExecutionMode"/>.
    /// </summary>
    public static void ValidateWorkflowCompatibility(
        TaskKind kind,
        WorkflowDefinition workflow,
        int? taskId = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        var expectedMode = GetRequiredExecutionMode(kind);
        if (workflow.ExecutionMode != expectedMode)
        {
            var taskLabel = taskId.HasValue && taskId.Value > 0 ? $"Task #{taskId.Value}" : $"A task of kind '{kind}'";
            throw new TaskHierarchyValidationException(
                $"{taskLabel} (kind '{kind}') requires a workflow with ExecutionMode '{expectedMode}', " +
                $"but workflow '{workflow.Code}' (#{workflow.Id}) uses '{workflow.ExecutionMode}'.",
                taskId);
        }
    }

    /// <summary>
    /// Returns the required <see cref="WorkflowExecutionMode"/> for a given <see cref="TaskKind"/>.
    /// </summary>
    public static WorkflowExecutionMode GetRequiredExecutionMode(TaskKind kind) => kind switch
    {
        TaskKind.Task => WorkflowExecutionMode.BranchAndMerge,
        TaskKind.Epic => WorkflowExecutionMode.VerifyOnBaseBranch,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported TaskKind value.")
    };
}
