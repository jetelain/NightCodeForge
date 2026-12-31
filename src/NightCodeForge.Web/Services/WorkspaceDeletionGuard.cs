using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Evaluates all safety conditions that block deleting a workspace:
/// active task states, active triage sessions (via live telemetry — NOT persisted <c>Status == Triage</c>),
/// active ideation turns scoped to the workspace's conversations, and active Hangfire jobs.
/// </summary>
public sealed class WorkspaceDeletionGuard : IWorkspaceDeletionGuard
{
    private readonly ITaskRepository _taskRepository;
    private readonly IOperationsTelemetryService _operationsTelemetry;
    private readonly IIdeationConversationCoordinator _ideationCoordinator;
    private readonly IControlPlaneQueueProbe _queueProbe;

    public WorkspaceDeletionGuard(
        ITaskRepository taskRepository,
        IOperationsTelemetryService operationsTelemetry,
        IIdeationConversationCoordinator ideationCoordinator,
        IControlPlaneQueueProbe queueProbe)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _operationsTelemetry = operationsTelemetry ?? throw new ArgumentNullException(nameof(operationsTelemetry));
        _ideationCoordinator = ideationCoordinator ?? throw new ArgumentNullException(nameof(ideationCoordinator));
        _queueProbe = queueProbe ?? throw new ArgumentNullException(nameof(queueProbe));
    }

    public async Task<WorkspaceDeletionBlockReason?> CheckDeletionBlockedAsync(
        Workspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var tasks = await _taskRepository.GetByWorkspaceIdAsync(workspace.Id, cancellationToken);
        var workspaceTaskIds = tasks.Select(t => t.Id).ToHashSet();

        var blockingTaskIds = tasks
            .Where(IsActiveTaskState)
            .Select(t => t.Id)
            .ToList();

        // CRITICAL: Finished triage tasks remain Status == Triage, HasExecutionRun == true in SQLite forever.
        // Active triage MUST be determined strictly from live operations telemetry filtered to this workspace's tasks.
        var activeTelemetryTasks = _operationsTelemetry.GetActiveTasks();
        foreach (var activeTask in activeTelemetryTasks)
        {
            if (workspaceTaskIds.Contains(activeTask.TaskId) && !blockingTaskIds.Contains(activeTask.TaskId))
            {
                blockingTaskIds.Add(activeTask.TaskId);
            }
        }

        // Check active ideation turns strictly per workspace conversations (never instance-wide HasActiveTurn).
        var conversations = await _ideationCoordinator.GetWorkspaceConversationsAsync(workspace.Id, cancellationToken);
        var blockingConversationIds = conversations
            .Where(c => _ideationCoordinator.IsConversationGenerating(c.Id))
            .Select(c => c.Id)
            .ToList();

        var hasActiveHangfireJobs = _queueProbe.HasActiveJobsForTasks(workspaceTaskIds);

        var reasons = new List<string>();
        if (blockingTaskIds.Count > 0)
        {
            reasons.Add($"active task(s) [{string.Join(", ", blockingTaskIds.Select(id => $"#{id}"))}]");
        }

        if (blockingConversationIds.Count > 0)
        {
            reasons.Add($"active ideation turn(s) in conversation(s) [{string.Join(", ", blockingConversationIds.Select(id => $"#{id}"))}]");
        }

        if (hasActiveHangfireJobs)
        {
            reasons.Add("active Hangfire background job(s)");
        }

        if (reasons.Count == 0)
        {
            return null;
        }

        return new WorkspaceDeletionBlockReason(
            Reason: $"Workspace has {string.Join(", ", reasons)}.",
            BlockingTaskIds: blockingTaskIds,
            BlockingConversationIds: blockingConversationIds,
            HasActiveHangfireJobs: hasActiveHangfireJobs);
    }

    private static bool IsActiveTaskState(ForgeTask task) =>
        task.Status is TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented or TaskOverallStatus.Ready ||
        (task.Status == TaskOverallStatus.Open && task.HasExecutionRun);
}
