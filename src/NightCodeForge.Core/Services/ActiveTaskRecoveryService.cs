using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Default implementation of <see cref="IActiveTaskRecoveryService"/> shared by
/// <see cref="StartupRecoveryService"/>, runtime orphan reconciliation, and dead-server queue recovery.
/// </summary>
public class ActiveTaskRecoveryService : IActiveTaskRecoveryService
{
    public const string StartupRecoverySource = "Host reboot recovery";

    private const string RecoveryNoticeContent = "[System Notice: Host restarted unexpectedly; workspace restored; resuming from previous conversation turn]";
    private const string InterruptedAgenticConversationSummary = "Interrupted by host restart; session will resume in this conversation.";
    private const string InterruptedDeterministicConversationSummary = "Process terminated unexpectedly mid-execution. Stage reset for clean re-run.";
    private const string SupersededStartupConversationSummary = "Process terminated unexpectedly mid-execution. Superseded by startup recovery.";

    private static readonly TaskOverallStatus[] ActiveRecoveryStatuses =
    [
        TaskOverallStatus.Open,
        TaskOverallStatus.Implemented,
        TaskOverallStatus.Reviewed
    ];

    private readonly ITaskRepository _taskRepository;
    private readonly IWorkflowPipelineProvider _pipelineProvider;
    private readonly ITaskJobQueue _jobQueue;
    private readonly IOperationsControlService _operationsControlService;
    private readonly ILogger<ActiveTaskRecoveryService> _logger;

    public ActiveTaskRecoveryService(
        ITaskRepository taskRepository,
        IWorkflowPipelineProvider pipelineProvider,
        ITaskJobQueue jobQueue,
        IOperationsControlService operationsControlService,
        ILogger<ActiveTaskRecoveryService> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _pipelineProvider = pipelineProvider ?? throw new ArgumentNullException(nameof(pipelineProvider));
        _jobQueue = jobQueue ?? throw new ArgumentNullException(nameof(jobQueue));
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<bool> HasUnclosedPrerequisitesAsync(ForgeTask task, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);

        var prerequisiteIds = new HashSet<int>();
        var repoDeps = await _taskRepository.GetDependenciesAsync(task.Id, cancellationToken);
        if (repoDeps != null)
        {
            foreach (var depId in repoDeps)
            {
                if (depId > 0)
                {
                    prerequisiteIds.Add(depId);
                }
            }
        }

        if (task.Dependencies != null)
        {
            foreach (var dep in task.Dependencies)
            {
                if (dep.DependsOnTaskId > 0)
                {
                    prerequisiteIds.Add(dep.DependsOnTaskId);
                }
            }
        }

        foreach (var prereqId in prerequisiteIds)
        {
            if (await _taskRepository.GetStatusAsync(prereqId, cancellationToken) != TaskOverallStatus.Closed)
            {
                return true;
            }
        }

        return false;
    }

    public async Task CleanupBlockedTaskAsync(
        ForgeTask task,
        string recoverySource,
        string? staleJobIdToDelete = null,
        bool deleteViaQueue = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId) || task.IsDeferredByPause || !string.IsNullOrWhiteSpace(staleJobIdToDelete))
        {
            if (deleteViaQueue)
            {
                if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
                {
                    _jobQueue.Delete(task.LastHangfireJobId);
                }

                if (!string.IsNullOrWhiteSpace(staleJobIdToDelete) &&
                    !string.Equals(staleJobIdToDelete, task.LastHangfireJobId, StringComparison.Ordinal))
                {
                    _jobQueue.Delete(staleJobIdToDelete);
                }
            }

            await _taskRepository.UpdateSchedulingStateAsync(task.Id, jobId: null, isDeferredByPause: false, cancellationToken);
            task.LastHangfireJobId = null;
            task.IsDeferredByPause = false;
        }

        var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken) ?? Array.Empty<Conversation>();
        foreach (var runningConv in convs.Where(c => c.Status == StageExecutionStatus.Running))
        {
            await _taskRepository.CompleteConversationAsync(
                runningConv.Id,
                StageExecutionStatus.Interrupted,
                summary: InterruptedAgenticConversationSummary,
                cancellationToken: cancellationToken);
        }

        _logger.LogInformation("{Source}: Skipping blocked Open task #{TaskId} with unclosed prerequisites.", recoverySource, task.Id);
    }

    public async Task<int> RecoverAllActiveTasksAsync(string recoverySource, CancellationToken cancellationToken = default)
    {
        var candidateTasks = new List<ForgeTask>();
        var seenTaskIds = new HashSet<int>();

        foreach (var status in ActiveRecoveryStatuses)
        {
            var tasks = await _taskRepository.GetByStatusAsync(status, cancellationToken);
            foreach (var t in tasks.Where(task => !task.IsWaitingForHuman && seenTaskIds.Add(task.Id)))
            {
                candidateTasks.Add(t);
            }
        }

        var resolvedCandidates = new List<(ForgeTask Task, IWorkflowPipeline Pipeline, IWorkflowStage Stage, int StageIndex)>();

        foreach (var task in candidateTasks)
        {
            if (task.Status == TaskOverallStatus.Open && await HasUnclosedPrerequisitesAsync(task, cancellationToken))
            {
                await CleanupBlockedTaskAsync(task, recoverySource, cancellationToken: cancellationToken);
                continue;
            }

            var (pipeline, stage) = await NormalizeAndResolveStageAsync(task, cancellationToken);
            var stageIndex = pipeline.Stages.ToList().FindIndex(s => string.Equals(s.StageId, stage.StageId, StringComparison.OrdinalIgnoreCase));
            resolvedCandidates.Add((task, pipeline, stage, stageIndex));
        }

        // Order candidates so tasks already furthest along in the pipeline are enqueued first:
        // 1. Priority ascending (P1 Urgent first, P2, P3...)
        // 2. QueueTier descending (CodeReview = 3 first, Implementation = 2, TaskReview = 1)
        // 3. StageIndex descending (later stages first within same queue tier)
        // 4. UpdatedAt ascending (earlier modified first)
        var orderedCandidates = resolvedCandidates
            .OrderBy(c => c.Task.Priority)
            .ThenByDescending(c => c.Stage.QueueTier)
            .ThenByDescending(c => c.StageIndex)
            .ThenBy(c => c.Task.UpdatedAt)
            .ToList();

        var reconciledCount = 0;
        var options = new ActiveTaskRecoveryOptions(
            RecoverySource: recoverySource,
            StaleJobIdToDelete: null,
            DeleteExistingLastHangfireJobId: true,
            DeleteStaleJobViaQueue: true);

        foreach (var (task, _, stage, _) in orderedCandidates)
        {
            var result = await RecoverResolvedTaskAsync(task, stage, options, cancellationToken);
            if (result.Outcome is ActiveTaskRecoveryOutcome.ReEnqueued or ActiveTaskRecoveryOutcome.DeferredByPause)
            {
                reconciledCount++;
            }
        }

        return reconciledCount;
    }

    public async Task<ActiveTaskRecoveryResult> RecoverSingleTaskAsync(
        ForgeTask task,
        ActiveTaskRecoveryOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(options);

        if (task.IsWaitingForHuman || task.Status is not (TaskOverallStatus.Open or TaskOverallStatus.Implemented or TaskOverallStatus.Reviewed))
        {
            return new ActiveTaskRecoveryResult(ActiveTaskRecoveryOutcome.Skipped);
        }

        if (task.Status == TaskOverallStatus.Open && await HasUnclosedPrerequisitesAsync(task, cancellationToken))
        {
            await CleanupBlockedTaskAsync(
                task,
                options.RecoverySource,
                options.StaleJobIdToDelete,
                options.DeleteStaleJobViaQueue,
                cancellationToken);
            return new ActiveTaskRecoveryResult(ActiveTaskRecoveryOutcome.BlockedByPrerequisites);
        }

        var (_, stage) = await NormalizeAndResolveStageAsync(task, cancellationToken);
        return await RecoverResolvedTaskAsync(task, stage, options, cancellationToken);
    }

    private async Task<(IWorkflowPipeline Pipeline, IWorkflowStage Stage)> NormalizeAndResolveStageAsync(
        ForgeTask task,
        CancellationToken cancellationToken)
    {
        var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);

        // Normalize legacy status Implemented / Reviewed
        if (task.Status is TaskOverallStatus.Implemented or TaskOverallStatus.Reviewed)
        {
            var targetStageId = task.Status == TaskOverallStatus.Implemented
                ? StandardStageIds.PostImplementationGates
                : StandardStageIds.PostReviewVerification;

            var targetStage = pipeline.GetStage(targetStageId)
                ?? throw new WorkflowValidationException($"Cannot migrate legacy task #{task.Id} with status '{task.Status}': stage '{targetStageId}' is not defined in workflow.");

            task.CurrentStageId = targetStage.StageId;
            task.Status = TaskOverallStatus.Open;
            task.HasExecutionRun = true;

            var logMsg = $"Legacy status migration: Normalized task #{task.Id} to Open at stage '{task.CurrentStageId}'.";
            _logger.LogInformation("{Message}", logMsg);

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: AuditActors.System,
                reason: logMsg,
                cancellationToken: cancellationToken);
        }

        IWorkflowStage stage;
        if (!string.IsNullOrWhiteSpace(task.CurrentStageId))
        {
            stage = pipeline.GetStage(task.CurrentStageId)
                ?? throw new WorkflowValidationException($"No workflow stage '{task.CurrentStageId}' found in workflow for task #{task.Id}.");
        }
        else
        {
            stage = pipeline.InitialStage
                ?? throw new WorkflowValidationException($"No initial workflow stage resolved for task #{task.Id}.");
            task.CurrentStageId = stage.StageId;
        }

        return (pipeline, stage);
    }

    private async Task<ActiveTaskRecoveryResult> RecoverResolvedTaskAsync(
        ForgeTask task,
        IWorkflowStage stage,
        ActiveTaskRecoveryOptions options,
        CancellationToken cancellationToken)
    {
        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);

        if (stage.Kind == WorkflowStageKind.Agentic)
        {
            await RehydrateAgenticTaskAsync(task, stage, bag, options.RecoverySource, cancellationToken);
        }
        else
        {
            await ResetDeterministicTaskAsync(task, stage, bag, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(task.CurrentStageId))
        {
            task.CurrentStageId = stage.StageId;
        }

        task.PipelineDataJson = bag.ToJson();

        var previousJobId = task.LastHangfireJobId;
        var previousIsDeferredByPause = task.IsDeferredByPause;

        if (_operationsControlService.IsPaused)
        {
            if (options.DeleteExistingLastHangfireJobId && !string.IsNullOrWhiteSpace(previousJobId))
            {
                _jobQueue.Delete(previousJobId);
            }

            if (options.DeleteStaleJobViaQueue &&
                !string.IsNullOrWhiteSpace(options.StaleJobIdToDelete) &&
                !string.Equals(options.StaleJobIdToDelete, previousJobId, StringComparison.Ordinal))
            {
                _jobQueue.Delete(options.StaleJobIdToDelete);
            }

            task.LastHangfireJobId = null;
            task.InterruptedStageId = stage.StageId;
            task.IsDeferredByPause = true;
            await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                StageId = stage.StageId,
                Level = LogLevel.Information,
                Source = AuditActors.System,
                Message = $"{options.RecoverySource}: Operations are paused. Held task #{task.Id} at stage '{stage.StageId}' without enqueuing.",
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            return new ActiveTaskRecoveryResult(ActiveTaskRecoveryOutcome.DeferredByPause, stage.StageId);
        }

        // Clear LastHangfireJobId before enqueueing so a worker that picks up the new job immediately
        // does not compare against the stale ID and self-abort as superseded.
        task.LastHangfireJobId = null;
        task.IsDeferredByPause = false;
        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);

        string newJobId;
        try
        {
            // Stage-tier priority re-enqueue (P1 routes to urgent, others to their stage tier)
            newJobId = _jobQueue.EnqueueStage(task.Id, stage.QueueTier, task.Priority);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "{Source}: Failed to re-enqueue task #{TaskId} to stage queue {QueueTier} (Priority: {Priority}); restoring previous scheduling state.",
                options.RecoverySource,
                task.Id,
                stage.QueueTier,
                task.Priority);

            // Restore previous scheduling state so the caller never loses track of the old job if enqueue failed.
            if (!string.IsNullOrWhiteSpace(previousJobId) || previousIsDeferredByPause)
            {
                task.LastHangfireJobId = previousJobId;
                task.IsDeferredByPause = previousIsDeferredByPause;
                try
                {
                    await _taskRepository.UpdateSchedulingStateAsync(
                        task.Id,
                        previousJobId,
                        previousIsDeferredByPause,
                        CancellationToken.None);
                }
                catch (Exception restoreEx)
                {
                    _logger.LogError(
                        restoreEx,
                        "{Source}: Failed to restore scheduling state (JobId: '{PreviousJobId}', IsDeferredByPause: {PreviousDeferred}) for task #{TaskId} after enqueue failure.",
                        options.RecoverySource,
                        previousJobId,
                        previousIsDeferredByPause,
                        task.Id);
                }
            }

            throw;
        }

        task.LastHangfireJobId = newJobId;
        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            StageId = stage.StageId,
            Level = LogLevel.Warning,
            Source = AuditActors.System,
            Message = $"{options.RecoverySource}: Re-enqueued task #{task.Id} to stage queue {stage.QueueTier} (Priority: {task.Priority}, JobId: {newJobId}).",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        // Delete superseded old job references only after the replacement job has been enqueued and persisted.
        if (options.DeleteExistingLastHangfireJobId &&
            !string.IsNullOrWhiteSpace(previousJobId) &&
            !string.Equals(previousJobId, newJobId, StringComparison.Ordinal))
        {
            _jobQueue.Delete(previousJobId);
        }

        if (options.DeleteStaleJobViaQueue &&
            !string.IsNullOrWhiteSpace(options.StaleJobIdToDelete) &&
            !string.Equals(options.StaleJobIdToDelete, previousJobId, StringComparison.Ordinal) &&
            !string.Equals(options.StaleJobIdToDelete, newJobId, StringComparison.Ordinal))
        {
            _jobQueue.Delete(options.StaleJobIdToDelete);
        }

        return new ActiveTaskRecoveryResult(ActiveTaskRecoveryOutcome.ReEnqueued, stage.StageId, newJobId);
    }

    private async Task RehydrateAgenticTaskAsync(
        ForgeTask task,
        IWorkflowStage stage,
        PipelineDataBag bag,
        string recoverySource,
        CancellationToken cancellationToken)
    {
        var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
        var activeConv = convs
            .Where(c => string.Equals(c.StageId, stage.StageId, StringComparison.OrdinalIgnoreCase) &&
                        (c.Status == StageExecutionStatus.Running ||
                         c.Status == StageExecutionStatus.WaitingForHuman ||
                         c.Status == StageExecutionStatus.Interrupted))
            .OrderByDescending(c => c.AttemptIndex)
            .ThenByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .FirstOrDefault();

        // Supersede any older running/waiting/interrupted conversations left dangling by previous crashes
        foreach (var other in convs.Where(c =>
            (c.Status == StageExecutionStatus.Running ||
             c.Status == StageExecutionStatus.WaitingForHuman ||
             c.Status == StageExecutionStatus.Interrupted) &&
            (activeConv == null || c.Id != activeConv.Id)))
        {
            await _taskRepository.CompleteConversationAsync(
                other.Id,
                StageExecutionStatus.Superseded,
                summary: BuildSupersededConversationSummary(recoverySource),
                cancellationToken: cancellationToken);
        }

        if (activeConv != null)
        {
            var convWithTurns = await _taskRepository.GetConversationWithTurnsAsync(activeConv.Id, cancellationToken)
                ?? throw new InvalidOperationException($"Conversation #{activeConv.Id} of task #{task.Id} disappeared during recovery.");

            var wasAlreadyInterrupted = activeConv.Status == StageExecutionStatus.Interrupted;
            var pendingHumanAnswer = bag.Get<string>(PipelineDataBagKeys.LastHumanAnswer);
            var isWaitingWithAnswer = activeConv.Status == StageExecutionStatus.WaitingForHuman && !string.IsNullOrWhiteSpace(pendingHumanAnswer);

            if (convWithTurns.Turns.Count > 0)
            {
                var orderedExisting = convWithTurns.Turns.OrderBy(t => t.TurnIndex).ToList();
                IReadOnlyList<ConversationTurn> allTurns;

                if (isWaitingWithAnswer)
                {
                    allTurns = orderedExisting;
                }
                else if (!wasAlreadyInterrupted)
                {
                    var lastTurn = orderedExisting.LastOrDefault();
                    if (lastTurn == null || lastTurn.Role != StageTurnRole.System || !string.Equals(lastTurn.Content, RecoveryNoticeContent, StringComparison.Ordinal))
                    {
                        var noticeTurn = await _taskRepository.AddConversationTurnAsync(
                            activeConv.Id,
                            StageTurnRole.System,
                            content: RecoveryNoticeContent,
                            cancellationToken: cancellationToken);

                        allTurns = orderedExisting
                            .Where(t => t.Id != noticeTurn.Id)
                            .Append(noticeTurn)
                            .OrderBy(t => t.TurnIndex)
                            .ToList();
                    }
                    else
                    {
                        allTurns = orderedExisting;
                    }

                    // Transition the crashed conversation to Interrupted so CrucibleAgentHarness resumes it in-place.
                    await _taskRepository.CompleteConversationAsync(
                        activeConv.Id,
                        StageExecutionStatus.Interrupted,
                        summary: InterruptedAgenticConversationSummary,
                        cancellationToken: cancellationToken);
                }
                else
                {
                    allTurns = orderedExisting;
                }

                var reconstructedHistory = ConversationHistorySerializer.Serialize(allTurns);
                if (isWaitingWithAnswer)
                {
                    reconstructedHistory = ConversationHistorySerializer.CompletePendingAskToolCall(reconstructedHistory, pendingHumanAnswer!);
                }

                bag.Set(PipelineDataBagKeys.RecoveredSerializedMemory, reconstructedHistory);
                task.InterruptedStageId = stage.StageId;

                _logger.LogWarning("Rehydrated agentic session memory from {Count} turns for orphaned task #{TaskId}.", allTurns.Count, task.Id);
            }
            else if (wasAlreadyInterrupted || isWaitingWithAnswer)
            {
                bag.Remove(PipelineDataBagKeys.RecoveredSerializedMemory);
                task.InterruptedStageId = stage.StageId;
            }
            else
            {
                // Interrupted by crash before first turn was recorded; close conversation and resume cleanly from scratch/checkpoint
                await _taskRepository.CompleteConversationAsync(
                    activeConv.Id,
                    StageExecutionStatus.Failed,
                    summary: InterruptedAgenticConversationSummary,
                    cancellationToken: cancellationToken);

                bag.Remove(PipelineDataBagKeys.RecoveredSerializedMemory);
                _logger.LogWarning("Running conversation #{ConvId} for task #{TaskId} had 0 turns; resuming cleanly from last checkpoint or bootstrap prompt.", activeConv.Id, task.Id);
            }
        }
        else
        {
            // No interrupted conversation was persisted: drop stale in-flight memory so the orchestrator resumes cleanly.
            bag.Remove(PipelineDataBagKeys.RecoveredSerializedMemory);
            _logger.LogWarning("No running conversation found for orphaned agentic task #{TaskId} at stage '{StageId}'; resuming from last checkpoint.", task.Id, stage.StageId);
        }
    }

    private static string BuildSupersededConversationSummary(string recoverySource) =>
        string.Equals(recoverySource, StartupRecoverySource, StringComparison.Ordinal)
            ? SupersededStartupConversationSummary
            : $"Process terminated unexpectedly mid-execution. Superseded by {recoverySource}.";

    private async Task ResetDeterministicTaskAsync(
        ForgeTask task,
        IWorkflowStage stage,
        PipelineDataBag bag,
        CancellationToken cancellationToken)
    {
        var deterministicKeys = new[]
        {
            PipelineDataBagKeys.TestsCurrentTotal,
            PipelineDataBagKeys.TestsCurrentPassed,
            PipelineDataBagKeys.TestsCurrentFailed,
            PipelineDataBagKeys.TestsCurrentDurationMs,
            PipelineDataBagKeys.CoverageCurrentLineRate,
            PipelineDataBagKeys.WarningsCurrentTotal,
            PipelineDataBagKeys.WarningsNew,
            PipelineDataBagKeys.FailedTests,
            PipelineDataBagKeys.BuildFailureReason,
            PipelineDataBagKeys.TestFailureReason,
            PipelineDataBagKeys.CoverageFailureReason,
            PipelineDataBagKeys.SastFailureReason,
            PipelineDataBagKeys.SastReport,
            PipelineDataBagKeys.SecurityGuardrailReport,
            PipelineDataBagKeys.SastGateStatus,
            PipelineDataBagKeys.SastFindingsSummary,
            PipelineDataBagKeys.RatchetFailureReason,
            PipelineDataBagKeys.StageCommand(stage.StageId),
            PipelineDataBagKeys.StageOutput(stage.StageId),
            PipelineDataBagKeys.StageToolResultMetadata(stage.StageId),
            PipelineDataBagKeys.StageToolResultMetadata($"{stage.StageId}-{DeterministicStageConstants.SastSubStage}"),
            PipelineDataBagKeys.StageToolResultMetadata($"{stage.StageId}-{DeterministicStageConstants.SecurityGuardrailSubStage}")
        };

        foreach (var key in deterministicKeys)
        {
            if (!string.IsNullOrEmpty(key))
            {
                bag.Remove(key);
            }
        }

        var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
        foreach (var runningConv in convs.Where(c => c.Status == StageExecutionStatus.Running || c.Status == StageExecutionStatus.WaitingForHuman))
        {
            await _taskRepository.CompleteConversationAsync(
                runningConv.Id,
                StageExecutionStatus.Failed,
                summary: InterruptedDeterministicConversationSummary,
                cancellationToken: cancellationToken);
        }

        _logger.LogWarning("Reset metrics for deterministic stage on orphaned task #{TaskId}.", task.Id);
    }
}
