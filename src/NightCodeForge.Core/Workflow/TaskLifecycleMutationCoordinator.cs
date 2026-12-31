using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;

namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Default implementation of <see cref="ITaskLifecycleMutationCoordinator"/> handling human answers,
/// change requests, suggested task promotions, rejections, pipeline restarts, and execution cancellation tracking.
/// </summary>
public class TaskLifecycleMutationCoordinator : ITaskLifecycleMutationCoordinator
{
    private readonly ITaskRepository _taskRepository;
    private readonly ITaskWorkspacePreparer _workspacePreparer;
    private readonly ITaskMergeAndCascadeCoordinator _mergeAndCascadeCoordinator;
    private readonly IWorkflowPipelineProvider _pipelineProvider;
    private readonly ITaskJobQueue _jobQueue;
    private readonly ITaskCancellationManager _cancellationManager;
    private readonly IAgentActivityStreamer _streamer;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly IEnvironmentRemediationService _environmentRemediationService;
    private readonly ILogger<TaskLifecycleMutationCoordinator> _logger;

    public TaskLifecycleMutationCoordinator(
        ITaskRepository taskRepository,
        ITaskWorkspacePreparer workspacePreparer,
        ITaskMergeAndCascadeCoordinator mergeAndCascadeCoordinator,
        IWorkflowPipelineProvider pipelineProvider,
        ITaskJobQueue jobQueue,
        ITaskCancellationManager cancellationManager,
        IAgentActivityStreamer streamer,
        IOperationsTelemetryService telemetryService,
        IEnvironmentRemediationService environmentRemediationService,
        ILogger<TaskLifecycleMutationCoordinator> logger)
    {
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _workspacePreparer = workspacePreparer ?? throw new ArgumentNullException(nameof(workspacePreparer));
        _mergeAndCascadeCoordinator = mergeAndCascadeCoordinator ?? throw new ArgumentNullException(nameof(mergeAndCascadeCoordinator));
        _pipelineProvider = pipelineProvider ?? throw new ArgumentNullException(nameof(pipelineProvider));
        _jobQueue = jobQueue ?? throw new ArgumentNullException(nameof(jobQueue));
        _cancellationManager = cancellationManager ?? throw new ArgumentNullException(nameof(cancellationManager));
        _streamer = streamer ?? throw new ArgumentNullException(nameof(streamer));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _environmentRemediationService = environmentRemediationService ?? throw new ArgumentNullException(nameof(environmentRemediationService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private static string NormalizeActor(string? changedBy) =>
        string.IsNullOrWhiteSpace(changedBy) ? AuditActors.User : changedBy.Trim();

    public CancellationTokenSource RegisterExecutionCancellation(int taskId, CancellationToken externalToken = default) =>
        _cancellationManager.Register(taskId, externalToken);

    public void UnregisterExecutionCancellation(int taskId, CancellationTokenSource cts) =>
        _cancellationManager.Unregister(taskId, cts);

    public bool CancelExecution(int taskId) =>
        _cancellationManager.Cancel(taskId);

    public bool IsCancelRequested(int taskId) =>
        _cancellationManager.IsCancelRequested(taskId);

    public bool IsPauseRequested(int taskId) =>
        _cancellationManager.IsPauseRequested(taskId);

    public bool IsHostShuttingDown =>
        _cancellationManager.IsHostShuttingDown;

    public bool CanRestoreCheckpointMemory(IEnumerable<Conversation>? conversations, StageCheckpoint? checkpoint, string? stageId) =>
        CanRestoreCheckpointMemoryInternal(conversations, checkpoint, stageId);

    public async Task SubmitHumanAnswerAsync(int questionId, string answer, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new ArgumentException("Answer cannot be blank or empty.", nameof(answer));
        }

        var question = await _taskRepository.GetQuestionByIdAsync(questionId, cancellationToken);
        if (question == null)
        {
            throw new KeyNotFoundException($"Question #{questionId} not found.");
        }

        await SubmitAnswersAsync(question.TaskId, new Dictionary<int, string> { [questionId] = answer }, cancellationToken);
    }

    public Task SubmitAnswersAsync(int taskId, IReadOnlyDictionary<int, string> answers, CancellationToken cancellationToken = default) =>
        SubmitAnswersAsync(taskId, answers, AuditActors.User, cancellationToken);

    public async Task SubmitAnswersAsync(
        int taskId,
        IReadOnlyDictionary<int, string> answers,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = NormalizeActor(changedBy);
        if (answers == null || answers.Count == 0)
        {
            throw new ArgumentException("Answers collection cannot be null or empty.", nameof(answers));
        }

        foreach (var (qId, ans) in answers)
        {
            if (string.IsNullOrWhiteSpace(ans))
            {
                throw new ArgumentException($"Answer for question #{qId} cannot be blank or empty.", nameof(answers));
            }
        }

        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");
        }

        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage session records cannot receive clarification answers or resume pipeline stages.");
        }

        using var lockReleaser = await _workspacePreparer.AcquireTaskLockAsync(task.WorkspaceId, task.Id, cancellationToken);

        // Reload fresh task under lock
        task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");

        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage session records cannot receive clarification answers or resume pipeline stages.");
        }

        var questionMap = task.Questions.ToDictionary(q => q.Id);
        var updatedBatchIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (qId, ans) in answers)
        {
            if (!questionMap.TryGetValue(qId, out var question))
            {
                question = await _taskRepository.GetQuestionByIdAsync(qId, cancellationToken);
                if (question == null)
                {
                    throw new KeyNotFoundException($"Question #{qId} not found.");
                }
                if (question.TaskId != taskId)
                {
                    throw new InvalidOperationException($"Question #{qId} belongs to task #{question.TaskId}, not task #{taskId}.");
                }
                task.Questions.Add(question);
                questionMap[qId] = question;
            }
            else if (question.TaskId != taskId)
            {
                throw new InvalidOperationException($"Question #{qId} belongs to task #{question.TaskId}, not task #{taskId}.");
            }

            if (question.Status == QuestionStatus.Answered || !string.IsNullOrWhiteSpace(question.Answer))
            {
                throw new InvalidOperationException($"Question #{qId} has already been answered.");
            }

            question.Answer = ans.Trim();
            question.Status = QuestionStatus.Answered;
            question.AnsweredAt = DateTime.UtcNow;

            if (!string.IsNullOrEmpty(question.BatchId))
            {
                updatedBatchIds.Add(question.BatchId);
            }
        }

        if (updatedBatchIds.Count > 1)
        {
            throw new ArgumentException("Submitted questions span multiple clarification batches.", nameof(answers));
        }

        // Determine if all questions in the interruption batch are answered
        string? activeBatchId = updatedBatchIds.FirstOrDefault();
        bool hasPendingQuestionsInBatch = !string.IsNullOrEmpty(activeBatchId)
            ? task.Questions.Any(q =>
                string.Equals(q.BatchId, activeBatchId, StringComparison.OrdinalIgnoreCase) &&
                q.Status == QuestionStatus.Pending)
            : task.Questions.Any(q => q.Status == QuestionStatus.Pending);

        if (hasPendingQuestionsInBatch)
        {
            // Partial submission: keep task waiting
            await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                Level = LogLevel.Information,
                Source = effectiveActor,
                Message = $"Partial human answers submitted for task #{taskId} ({answers.Count} question(s) answered; awaiting remaining batch questions)",
                Timestamp = DateTime.UtcNow
            }, cancellationToken);
            return;
        }

        // Atomic check-and-clear: resume exactly once
        if (!task.IsWaitingForHuman)
        {
            await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
            return;
        }

        task.IsWaitingForHuman = false;

        // Format numbered question/answer pairs of the current batch
        var batchQuestions = (!string.IsNullOrEmpty(activeBatchId)
            ? task.Questions.Where(q => string.Equals(q.BatchId, activeBatchId, StringComparison.OrdinalIgnoreCase))
            : task.Questions)
            .Where(q => q.Status == QuestionStatus.Answered && !string.IsNullOrWhiteSpace(q.Answer))
            .OrderBy(q => q.Id)
            .ToList();

        bool isClaimConflictBatch = batchQuestions.Any(q =>
            !string.IsNullOrWhiteSpace(q.BatchId) &&
            q.BatchId.StartsWith(GitHubClaimConflictConstants.ClaimConflictBatchPrefix, StringComparison.OrdinalIgnoreCase));

        if (isClaimConflictBatch)
        {
            await HandleClaimConflictSubmissionAsync(task, activeBatchId, batchQuestions, effectiveActor, cancellationToken);
            return;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < batchQuestions.Count; i++)
        {
            if (i > 0) sb.AppendLine();
            sb.AppendLine($"{i + 1}. Question: {batchQuestions[i].Prompt}");
            sb.AppendLine($"   Answer: {batchQuestions[i].Answer}");
        }
        var formattedQna = sb.ToString().TrimEnd();

        var answerEntries = new List<QuestionAnswerEntry>();
        for (int i = 0; i < batchQuestions.Count; i++)
        {
            var q = batchQuestions[i];
            var ans = q.Answer ?? string.Empty;
            int? selectedOptionIndex = null;
            string? selectedOption = null;

            if (!string.IsNullOrWhiteSpace(q.OptionsJson))
            {
                try
                {
                    var options = JsonSerializer.Deserialize<List<string>>(q.OptionsJson);
                    if (options != null)
                    {
                        for (int optIdx = 0; optIdx < options.Count; optIdx++)
                        {
                            if (string.Equals(options[optIdx]?.Trim(), ans.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                selectedOptionIndex = optIdx;
                                selectedOption = options[optIdx];
                                break;
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // Ignore malformed options JSON
                }
            }

            answerEntries.Add(new QuestionAnswerEntry(
                QuestionIndex: i,
                QuestionId: q.Id,
                SelectedOptionIndex: selectedOptionIndex,
                SelectedOption: selectedOption,
                AnswerText: ans));
        }

        var structuredJson = JsonSerializer.Serialize(answerEntries);

        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        bag.Set(PipelineDataBagKeys.LastHumanAnswer, formattedQna);
        bag.Set(PipelineDataBagKeys.LastHumanAnswerJson, structuredJson);

        // Complete pending tool call in saved conversation memory
        var currentMemory = bag.Get<string>(PipelineDataBagKeys.RecoveredSerializedMemory)
            ?? bag.Get<string>(PipelineDataBagKeys.SerializedMemory);

        if (string.IsNullOrEmpty(currentMemory))
        {
            var lastCheckpoint = task.Checkpoints.OrderByDescending(c => c.CreatedAt).FirstOrDefault();
            var targetStageId = batchQuestions.FirstOrDefault()?.StageId ?? task.CurrentStageId;
            IEnumerable<Conversation>? latestConvs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
            latestConvs ??= task.Conversations?.Where(c => c.ConversationType == ConversationType.StageRun);
            if (CanRestoreCheckpointMemoryInternal(latestConvs, lastCheckpoint, targetStageId))
            {
                currentMemory = lastCheckpoint!.SerializedMemory;
            }
        }

        if (!string.IsNullOrEmpty(currentMemory))
        {
            var updatedMemory = ConversationHistorySerializer.CompletePendingAskToolCall(currentMemory, formattedQna);
            bag.Set(PipelineDataBagKeys.RecoveredSerializedMemory, updatedMemory);
            bag.Set(PipelineDataBagKeys.SerializedMemory, updatedMemory);
        }

        task.PipelineDataJson = bag.ToJson();

        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, cancellationToken);
        await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

        var blockedStage = await ResolveBlockedStageAsync(task, cancellationToken);

        // Persist ToolResult turn immediately in the waiting conversation so Task Inspector and conversation history
        // reflect the user's answers without having to wait for the worker to schedule and execute the agent.
        var questionStageId = batchQuestions.FirstOrDefault()?.StageId;
        var waitingConv = !string.IsNullOrWhiteSpace(questionStageId)
            ? await _taskRepository.GetWaitingConversationAsync(task.Id, questionStageId, cancellationToken)
            : null;

        if (waitingConv == null)
        {
            waitingConv = await _taskRepository.GetWaitingConversationAsync(task.Id, blockedStage.StageId, cancellationToken);
        }
        if (waitingConv == null && !string.IsNullOrWhiteSpace(task.CurrentStageId))
        {
            waitingConv = await _taskRepository.GetWaitingConversationAsync(task.Id, task.CurrentStageId, cancellationToken);
        }
        if (waitingConv == null)
        {
            var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
            var candidate = convs.LastOrDefault(c => c.Status == StageExecutionStatus.WaitingForHuman)
                ?? convs.LastOrDefault(c => !string.IsNullOrWhiteSpace(questionStageId) && string.Equals(c.StageId, questionStageId, StringComparison.OrdinalIgnoreCase))
                ?? convs.LastOrDefault(c => !string.IsNullOrWhiteSpace(task.CurrentStageId) && string.Equals(c.StageId, task.CurrentStageId, StringComparison.OrdinalIgnoreCase))
                ?? convs.LastOrDefault();
            if (candidate != null)
            {
                waitingConv = await _taskRepository.GetConversationWithTurnsAsync(candidate.Id, cancellationToken);
            }
        }

        if (waitingConv != null)
        {
            var askTurn = waitingConv.Turns?.LastOrDefault(t => t.Role == StageTurnRole.Tool && string.Equals(t.ToolName, CanonicalToolNames.Ask, StringComparison.OrdinalIgnoreCase));
            var callId = ConversationHistorySerializer.ExtractCallId(askTurn?.MetadataJson);
            if (string.IsNullOrEmpty(callId))
            {
                callId = Guid.NewGuid().ToString("N");
            }

            bool alreadyHasToolResult = waitingConv.Turns != null && waitingConv.Turns.Any(t =>
                t.Role == StageTurnRole.ToolResult &&
                string.Equals(t.ToolName, CanonicalToolNames.Ask, StringComparison.OrdinalIgnoreCase) &&
                ((t.MetadataJson != null && t.MetadataJson.Contains(callId)) || (string.IsNullOrEmpty(t.MetadataJson) && t.ToolResult == formattedQna)));

            if (!alreadyHasToolResult)
            {
                var metaDict = new Dictionary<string, object?> { ["CallId"] = callId };
                if (!string.IsNullOrWhiteSpace(structuredJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(structuredJson);
                        metaDict["Answers"] = doc.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed JSON
                    }
                }
                var meta = JsonSerializer.Serialize(metaDict);

                await _taskRepository.AddConversationTurnAsync(
                    waitingConv.Id,
                    StageTurnRole.ToolResult,
                    toolName: CanonicalToolNames.Ask,
                    toolResult: formattedQna,
                    metadataJson: meta,
                    cancellationToken: cancellationToken);
            }
        }

        await _streamer.BroadcastAsync(new AgentActivityEvent(
            SessionId: Guid.NewGuid().ToString("N"),
            TaskId: task.Id,
            StageId: blockedStage.StageId,
            Kind: AgentActivityKind.ToolCompleted,
            Content: formattedQna,
            Timestamp: DateTime.UtcNow,
            Metadata: new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.ToolName] = CanonicalToolNames.Ask
            }
        ), cancellationToken);

        await EnqueueResumedStageAsync(task, blockedStage, activeBatchId, effectiveActor, cancellationToken);
    }

    private async Task HandleClaimConflictSubmissionAsync(
        ForgeTask task,
        string? activeBatchId,
        IReadOnlyList<Question> batchQuestions,
        string changedBy,
        CancellationToken cancellationToken)
    {
        var effectiveActor = NormalizeActor(changedBy);
        task.InterruptedStageId = null;
        task.InterruptedAgentProfileId = null;

        var conflictWorkspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
        if (conflictWorkspace != null &&
            await _workspacePreparer.TryHandleClaimConflictAnswerAsync(task, conflictWorkspace, batchQuestions, cancellationToken))
        {
            await _workspacePreparer.SyncMarkdownTaskSafeAsync(conflictWorkspace, task, cancellationToken);
            await _workspacePreparer.ArchiveTaskMarkdownSafeAsync(conflictWorkspace, task, cancellationToken);
            await _workspacePreparer.MirrorTaskClosedAsync(task, conflictWorkspace, cancellationToken);
            return;
        }

        var blockedStage = await ResolveBlockedStageAsync(task, cancellationToken);
        task.CurrentStageId = blockedStage.StageId;

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: effectiveActor,
            reason: $"Maintainer overrode GitHub issue claim conflict for task #{task.Id} and resumed at stage '{blockedStage.StageId}'.",
            cancellationToken: cancellationToken);
        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, cancellationToken);
        await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

        if (conflictWorkspace != null)
        {
            await _workspacePreparer.SyncMarkdownTaskSafeAsync(conflictWorkspace, task, cancellationToken);
        }

        await EnqueueResumedStageAsync(task, blockedStage, activeBatchId, effectiveActor, cancellationToken);
    }

    private async Task<IWorkflowStage> ResolveBlockedStageAsync(ForgeTask task, CancellationToken cancellationToken)
    {
        var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
        return (!string.IsNullOrWhiteSpace(task.CurrentStageId) ? pipeline.GetStage(task.CurrentStageId) : null)
            ?? pipeline.InitialStage
            ?? throw new WorkflowValidationException($"No active or initial stage found for task #{task.Id}.");
    }

    private async Task EnqueueResumedStageAsync(
        ForgeTask task,
        IWorkflowStage blockedStage,
        string? activeBatchId,
        string changedBy,
        CancellationToken cancellationToken)
    {
        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Source = NormalizeActor(changedBy),
            Message = $"Human answers submitted for task #{task.Id} (batch {activeBatchId ?? "default"} completed); resumed and enqueued to stage queue {blockedStage.QueueTier}",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        task.LastHangfireJobId = _jobQueue.EnqueueStage(task.Id, blockedStage.QueueTier, task.Priority);
        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
    }

    public Task RequestChangesAsync(int taskId, string revisionNotes, CancellationToken cancellationToken = default) =>
        RequestChangesAsync(taskId, revisionNotes, AuditActors.User, cancellationToken);

    public async Task RequestChangesAsync(
        int taskId,
        string revisionNotes,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = NormalizeActor(changedBy);
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");
        }

        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage session records cannot enter change-request pipeline loops.");
        }

        var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
        var currentStage = !string.IsNullOrWhiteSpace(task.CurrentStageId) ? pipeline.GetStage(task.CurrentStageId) : null;

        var targetStageId = currentStage?.LoopBackStageId
            ?? pipeline.Stages.LastOrDefault(s => !string.IsNullOrWhiteSpace(s.LoopBackStageId))?.LoopBackStageId
            ?? pipeline.ResolveConflictResolutionTargetStage().StageId;

        var targetStage = pipeline.GetStage(targetStageId)
            ?? throw new WorkflowValidationException($"Workflow does not contain stage '{targetStageId}'.");

        // Re-route task back to dynamic target stage
        task.Status = TaskOverallStatus.Open;
        task.CurrentStageId = targetStageId;
        task.IsWaitingForHuman = false;
        task.InterruptedStageId = null;
        task.InterruptedAgentProfileId = null;

        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        bag.Set(PipelineDataBagKeys.ReviewerFeedback, revisionNotes);
        bag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
        task.PipelineDataJson = bag.ToJson();

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: effectiveActor,
            reason: $"Reviewer requested changes (routing back to '{targetStageId}'): {revisionNotes}",
            cancellationToken: cancellationToken);
        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Open, cancellationToken);
        await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Source = effectiveActor,
            Message = $"Reviewer requested changes for task #{task.Id} (routing back to '{targetStageId}'): {revisionNotes}",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        // Enqueue to target stage queue tier
        task.LastHangfireJobId = _jobQueue.EnqueueStage(task.Id, targetStage.QueueTier, task.Priority);
        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);
    }

    public Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch = null,
        CancellationToken cancellationToken = default) =>
        PromoteSuggestedTaskAsync(taskId, targetStatus, priority, mergeMode, baseBranch, difficulty: null, cancellationToken);

    public Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        CancellationToken cancellationToken = default) =>
        PromoteSuggestedTaskAsync(taskId, targetStatus, priority, mergeMode, baseBranch, difficulty, AuditActors.User, cancellationToken);

    public async Task PromoteSuggestedTaskAsync(
        int taskId,
        TaskOverallStatus targetStatus,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = NormalizeActor(changedBy);
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");
        }

        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage session records cannot be promoted or dispatched into the coding pipeline.");
        }

        if (targetStatus == TaskOverallStatus.Open)
        {
            task.Status = TaskOverallStatus.Open;
            task.Priority = priority;
            task.MergeMode = mergeMode;
            if (difficulty.HasValue)
            {
                task.Difficulty = difficulty.Value;
            }
            if (!string.IsNullOrWhiteSpace(baseBranch))
            {
                task.BaseBranch = baseBranch.Trim();
            }
            task.UpdatedAt = DateTime.UtcNow;

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: effectiveActor,
                reason: $"Promoted task from Suggested to Open with Priority P{priority}, {mergeMode}, Difficulty {task.Difficulty}, and BaseBranch '{task.BaseBranch}'.",
                cancellationToken: cancellationToken);
            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Open, cancellationToken);

            var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
            if (workspace != null)
            {
                await _workspacePreparer.MirrorTaskOpenedAsync(task, workspace, cancellationToken);
                await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
            }

            var isReady = await _mergeAndCascadeCoordinator.IsReadyForExecutionAsync(task.Id, cancellationToken);
            if (isReady)
            {
                var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
                var initialStage = pipeline.InitialStage
                    ?? throw new WorkflowValidationException($"Workflow does not contain an initial stage for task #{task.Id}.");
                task.LastHangfireJobId = _jobQueue.EnqueueStage(task.Id, initialStage.QueueTier, task.Priority);

                await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
            }
        }
        else if (targetStatus == TaskOverallStatus.Rejected)
        {
            await RejectTaskAsync(taskId, "Rejected suggested task.", effectiveActor, cancellationToken);
            return;
        }
        else
        {
            throw new ArgumentException($"Invalid target status '{targetStatus}' for promotion of suggested task. Must be Open or Rejected.", nameof(targetStatus));
        }

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Source = effectiveActor,
            Message = $"ForgeTask #{task.Id} promoted to status {targetStatus} (Priority: {priority}, MergeMode: {mergeMode}, BaseBranch: {task.BaseBranch}).",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);
    }

    public Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(
        IReadOnlyList<int> taskIds,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        CancellationToken cancellationToken = default) =>
        PromoteSuggestedBatchAsync(taskIds, priority, mergeMode, baseBranch, difficulty, AuditActors.User, cancellationToken);

    public async Task<IReadOnlyList<int>> PromoteSuggestedBatchAsync(
        IReadOnlyList<int> taskIds,
        int priority,
        MergeMode mergeMode,
        string? baseBranch,
        TaskDifficulty? difficulty,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = NormalizeActor(changedBy);
        ArgumentNullException.ThrowIfNull(taskIds);
        var orderedUniqueIds = taskIds
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        if (orderedUniqueIds.Count == 0)
        {
            return Array.Empty<int>();
        }

        // Acquire per-task locks in deterministic sorted ID order to prevent deadlocks.
        var lockOrderIds = orderedUniqueIds.OrderBy(id => id).ToList();
        var lockReleasers = new List<IDisposable>(lockOrderIds.Count);
        var snapshots = new List<(ForgeTask Task, TaskOverallStatus Status, int Priority, MergeMode MergeMode, TaskDifficulty Difficulty, string BaseBranch, DateTime UpdatedAt)>(orderedUniqueIds.Count);
        var committed = new List<(ForgeTask Task, TaskOverallStatus Status, int Priority, MergeMode MergeMode, TaskDifficulty Difficulty, string BaseBranch, DateTime UpdatedAt)>(orderedUniqueIds.Count);

        try
        {
            var initialTasks = await _taskRepository.GetByIdsAsync(lockOrderIds, cancellationToken)
                ?? Array.Empty<ForgeTask>();
            var initialMap = initialTasks.ToDictionary(t => t.Id);

            foreach (var taskId in lockOrderIds)
            {
                if (!initialMap.TryGetValue(taskId, out var initial))
                {
                    throw new TaskNotFoundException(taskId, $"ForgeTask #{taskId} was not found.");
                }

                lockReleasers.Add(await _workspacePreparer.AcquireTaskLockAsync(initial.WorkspaceId, taskId, cancellationToken));
            }

            // Re-read and validate EVERY task under lock before mutating ANY task.
            var lockedTasks = new Dictionary<int, ForgeTask>(orderedUniqueIds.Count);
            foreach (var taskId in orderedUniqueIds)
            {
                var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
                    ?? throw new TaskNotFoundException(taskId, $"ForgeTask #{taskId} was not found.");

                if (task.Status == TaskOverallStatus.Triage)
                {
                    throw new TaskCannotBeModifiedException(taskId, "triage session records cannot be promoted or dispatched into the coding pipeline.");
                }

                if (task.Status != TaskOverallStatus.Suggested)
                {
                    throw new TaskCannotBeModifiedException(
                        taskId,
                        $"task #{taskId} must be in Suggested status to be promoted in a batch (current status: {task.Status}).");
                }

                lockedTasks[taskId] = task;
                snapshots.Add((task, task.Status, task.Priority, task.MergeMode, task.Difficulty, task.BaseBranch, task.UpdatedAt));
            }

            // Phase A: Commit ALL DB status transitions (in caller order: children before Epic) with rollback on failure.
            var trimmedBranch = string.IsNullOrWhiteSpace(baseBranch) ? null : baseBranch.Trim();
            foreach (var snapshot in snapshots)
            {
                var task = snapshot.Task;
                task.Status = TaskOverallStatus.Open;
                task.Priority = priority;
                task.MergeMode = mergeMode;
                if (difficulty.HasValue)
                {
                    task.Difficulty = difficulty.Value;
                }
                if (trimmedBranch != null)
                {
                    task.BaseBranch = trimmedBranch;
                }
                task.UpdatedAt = DateTime.UtcNow;

                try
                {
                    await _taskRepository.UpdateWithHistoryAsync(
                        task,
                        dependsOn: null,
                        changedBy: effectiveActor,
                        reason: $"Batch-promoted task from Suggested to Open with Priority P{priority}, {mergeMode}, Difficulty {task.Difficulty}, and BaseBranch '{task.BaseBranch}'.",
                        cancellationToken: cancellationToken);
                    committed.Add(snapshot);
                }
                catch
                {
                    // Roll back previously committed tasks so no partial batch remains in Open.
                    foreach (var prev in committed.AsEnumerable().Reverse())
                    {
                        try
                        {
                            prev.Task.Status = prev.Status;
                            prev.Task.Priority = prev.Priority;
                            prev.Task.MergeMode = prev.MergeMode;
                            prev.Task.Difficulty = prev.Difficulty;
                            prev.Task.BaseBranch = prev.BaseBranch;
                            prev.Task.UpdatedAt = prev.UpdatedAt;
                            await _taskRepository.UpdateWithHistoryAsync(
                                prev.Task,
                                dependsOn: null,
                                changedBy: effectiveActor,
                                reason: "Rolled back batch promotion because a sibling task failed to promote.",
                                cancellationToken: CancellationToken.None);
                        }
                        catch (Exception rollbackEx)
                        {
                            _logger.LogError(rollbackEx, "Failed rolling back Task #{TaskId} after batch promotion failure.", prev.Task.Id);
                        }
                    }

                    throw;
                }
            }

            // Phase B: Update dependency store & mirror/sync markdown AFTER all DB transitions succeeded.
            foreach (var snapshot in committed)
            {
                var task = snapshot.Task;
                await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Open, cancellationToken);

                var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
                if (workspace != null)
                {
                    await _workspacePreparer.MirrorTaskOpenedAsync(task, workspace, cancellationToken);
                    await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
                }
            }

            // Phase C: Enqueue Hangfire jobs strictly AFTER all DB & dependency transitions committed.
            foreach (var snapshot in committed)
            {
                var task = snapshot.Task;
                var isReady = await _mergeAndCascadeCoordinator.IsReadyForExecutionAsync(task.Id, cancellationToken);
                if (isReady)
                {
                    var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
                    var initialStage = pipeline.InitialStage
                        ?? throw new WorkflowValidationException($"Workflow does not contain an initial stage for task #{task.Id}.");
                    task.LastHangfireJobId = _jobQueue.EnqueueStage(task.Id, initialStage.QueueTier, task.Priority);
                    await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);
                }

                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = task.Id,
                    Level = LogLevel.Information,
                    Source = effectiveActor,
                    Message = $"ForgeTask #{task.Id} batch-promoted to status Open (Priority: {priority}, MergeMode: {mergeMode}, BaseBranch: {task.BaseBranch}).",
                    Timestamp = DateTime.UtcNow
                }, cancellationToken);
            }

            return orderedUniqueIds;
        }
        finally
        {
            for (int i = lockReleasers.Count - 1; i >= 0; i--)
            {
                lockReleasers[i].Dispose();
            }
        }
    }

    public async Task<bool> TryScheduleOpenTaskIfReadyAsync(int taskId, CancellationToken cancellationToken = default)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");

        if (!IsCandidateOpenTask(task))
        {
            return false;
        }

        using var lockReleaser = await _workspacePreparer.AcquireTaskLockAsync(task.WorkspaceId, task.Id, cancellationToken);

        task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");

        if (!IsEligibleForOpenScheduling(task))
        {
            return false;
        }

        if (await _mergeAndCascadeCoordinator.IsTaskWaitingForHumanInStoreAsync(task.Id, cancellationToken))
        {
            return false;
        }

        var unclosedPrerequisites = await _mergeAndCascadeCoordinator.GetUnclosedPrerequisiteIdsAsync(
            task.Id,
            task.Dependencies?.Select(d => d.DependsOnTaskId),
            cancellationToken);
        if (unclosedPrerequisites.Count > 0)
        {
            return false;
        }

        if (task.Kind == TaskKind.Epic &&
            !await _mergeAndCascadeCoordinator.IsReadyForExecutionAsync(task.Id, cancellationToken))
        {
            return false;
        }

        var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
        var targetStage = (!string.IsNullOrWhiteSpace(task.CurrentStageId) ? pipeline.GetStage(task.CurrentStageId) : null)
            ?? pipeline.InitialStage
            ?? throw new WorkflowValidationException($"Workflow does not contain a valid stage for task #{task.Id}.");

        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, cancellationToken);
        await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
        if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
        {
            await _taskRepository.UpdateLastHangfireJobIdAsync(task.Id, null, cancellationToken);
            task.LastHangfireJobId = null;
        }

        var jobId = _jobQueue.EnqueueStage(task.Id, targetStage.QueueTier, task.Priority);
        task.IsDeferredByPause = false;
        task.LastHangfireJobId = jobId;

        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);

        _logger.LogInformation(
            "Scheduled Open task #{TaskId} to stage '{StageId}' (tier: {QueueTier}, priority: P{Priority}, jobId: {JobId}) after dependencies became ready.",
            task.Id, targetStage.StageId, targetStage.QueueTier, task.Priority, jobId);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            StageId = targetStage.StageId,
            Level = LogLevel.Information,
            Source = AuditActors.TaskOrchestrator,
            Message = $"Task #{task.Id} unblocked and scheduled to stage '{targetStage.StageId}' ({targetStage.QueueTier}, JobId: {jobId}).",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        return true;
    }

    private static bool IsCandidateOpenTask(ForgeTask task) =>
        task.Status == TaskOverallStatus.Open &&
        !task.IsWaitingForHuman &&
        !task.HasExecutionRun;

    private bool IsEligibleForOpenScheduling(ForgeTask task) =>
        IsCandidateOpenTask(task) &&
        !_jobQueue.IsJobActive(task.LastHangfireJobId);

    public Task RejectTaskAsync(int taskId, string? reason = null, CancellationToken cancellationToken = default) =>
        RejectTaskAsync(taskId, reason, AuditActors.User, cancellationToken);

    private static bool IsActiveConversationStatus(StageExecutionStatus status) =>
        status is StageExecutionStatus.Running or StageExecutionStatus.WaitingForHuman or StageExecutionStatus.Interrupted;

    private static bool IsActiveOrPendingConversationStatus(StageExecutionStatus status) =>
        IsActiveConversationStatus(status) || status == StageExecutionStatus.Pending;

    private static bool IsActiveStageRunConversation(Conversation conversation) =>
        conversation.ConversationType == ConversationType.StageRun &&
        IsActiveConversationStatus(conversation.Status);

    private static bool IsActiveOrPendingStageRunConversation(Conversation conversation) =>
        conversation.ConversationType == ConversationType.StageRun &&
        IsActiveOrPendingConversationStatus(conversation.Status);

    public async Task RejectTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default)
    {
        var effectiveActor = NormalizeActor(changedBy);
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            throw new KeyNotFoundException($"ForgeTask #{taskId} not found.");
        }

        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage session records cannot be rejected or archived as backlog tasks.");
        }

        if (task.Status == TaskOverallStatus.Closed || task.Status == TaskOverallStatus.Rejected)
        {
            throw new InvalidOperationException($"Task #{taskId} is already in a terminal state ({task.Status}).");
        }

        try
        {
            _cancellationManager.Cancel(task.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cancel active execution token for rejected Task #{TaskId}", taskId);
        }

        if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
        {
            try
            {
                _jobQueue.Delete(task.LastHangfireJobId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cancel Hangfire job {JobId} for rejected Task #{TaskId}", task.LastHangfireJobId, taskId);
            }
            task.LastHangfireJobId = null;
        }

        TaskTerminalStateHelper.ApplyTerminalState(task, TaskOverallStatus.Rejected);

        var rejectionReason = string.IsNullOrWhiteSpace(reason)
            ? "Task manually rejected by maintainer."
            : reason;

        var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
        foreach (var c in convs.Where(IsActiveStageRunConversation))
        {
            await _taskRepository.CompleteConversationAsync(
                c.Id,
                StageExecutionStatus.Cancelled,
                summary: rejectionReason,
                cancellationToken: cancellationToken);
        }

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: effectiveActor,
            reason: rejectionReason,
            cancellationToken: cancellationToken);

        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Rejected, cancellationToken);
        await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

        var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
        if (workspace != null)
        {
            await _workspacePreparer.RemoveWorktreeSafeAsync(workspace, task.Id, "rejected", cancellationToken);
            await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, "rejected", cancellationToken);
            await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
            await _workspacePreparer.ArchiveTaskMarkdownSafeAsync(workspace, task, cancellationToken);
            await _workspacePreparer.MirrorTaskClosedAsync(task, workspace, cancellationToken);
        }

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Warning,
            Source = effectiveActor,
            Message = $"ForgeTask #{task.Id} was rejected by maintainer. Reason: {rejectionReason}",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        if (task.ParentTaskId.HasValue && task.ParentTaskId.Value > 0)
        {
            await _mergeAndCascadeCoordinator.TryReevaluateParentEpicAsync(task.ParentTaskId.Value, cancellationToken);
        }
    }

    public async Task CancelTaskAsync(int taskId, string? reason, string changedBy, CancellationToken cancellationToken = default)
    {
        var effectiveActor = NormalizeActor(changedBy);
        var initialTask = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        EnsureCancelTaskEligible(initialTask);

        try
        {
            _cancellationManager.Cancel(taskId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cancel active execution token for cancelled Task #{TaskId}", taskId);
        }

        int? parentTaskIdToReevaluate;
        using (var lockReleaser = await _workspacePreparer.AcquireTaskLockAsync(initialTask.WorkspaceId, taskId, cancellationToken))
        {
            var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
                ?? throw new TaskNotFoundException(taskId);

            EnsureCancelTaskEligible(task);

            if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
            {
                try
                {
                    _jobQueue.Delete(task.LastHangfireJobId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to cancel Hangfire job {JobId} for cancelled Task #{TaskId}", task.LastHangfireJobId, taskId);
                }
                task.LastHangfireJobId = null;
            }

            var cancelReason = string.IsNullOrWhiteSpace(reason)
                ? $"Task cancelled by {effectiveActor}."
                : reason.Trim();

            TaskTerminalStateHelper.ApplyTerminalState(task, TaskOverallStatus.Cancelled);
            task.IsWaitingForHuman = false;
            foreach (var q in task.Questions.Where(q => q.Status == QuestionStatus.Pending))
            {
                q.Status = QuestionStatus.Skipped;
            }

            var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken);
            foreach (var c in convs.Where(IsActiveStageRunConversation))
            {
                await _taskRepository.CompleteConversationAsync(
                    c.Id,
                    StageExecutionStatus.Cancelled,
                    summary: cancelReason,
                    cancellationToken: cancellationToken);
            }

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: effectiveActor,
                reason: cancelReason,
                cancellationToken: cancellationToken);

            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Cancelled, cancellationToken);
            await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

            var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
            if (workspace != null)
            {
                await _workspacePreparer.RemoveWorktreeSafeAsync(workspace, task.Id, "cancelled", cancellationToken);
                await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, "cancelled", cancellationToken);
                await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);
                await _workspacePreparer.ArchiveTaskMarkdownSafeAsync(workspace, task, cancellationToken);
                await _workspacePreparer.MirrorTaskClosedAsync(task, workspace, cancellationToken);
            }

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                Level = LogLevel.Warning,
                Source = effectiveActor,
                Message = $"ForgeTask #{task.Id} was cancelled by {effectiveActor}. Reason: {cancelReason}",
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            parentTaskIdToReevaluate = task.ParentTaskId;
        }

        // Re-evaluate parent Epic strictly after releasing TaskLock(child) to prevent lock-ordering inversions.
        if (parentTaskIdToReevaluate.HasValue && parentTaskIdToReevaluate.Value > 0)
        {
            await _mergeAndCascadeCoordinator.TryReevaluateParentEpicAsync(parentTaskIdToReevaluate.Value, cancellationToken);
        }
    }

    private static void EnsureCancelTaskEligible(ForgeTask task)
    {
        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(task.Id, "triage session records cannot be cancelled as pipeline tasks.");
        }

        if (task.Status is TaskOverallStatus.Closed or TaskOverallStatus.Rejected or TaskOverallStatus.Cancelled)
        {
            throw new InvalidOperationException($"Task #{task.Id} is already in a terminal state ({task.Status}).");
        }
    }

    public async Task<ReturnToSuggestedResult> ReturnToSuggestedAsync(
        int taskId,
        string? reason,
        bool confirmDiscardWork,
        string changedBy,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = NormalizeActor(changedBy);

        var initialTask = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        EnsureReturnToSuggestedEligible(initialTask);

        var isLiveRunRegistered = _cancellationManager.IsRegistered(taskId);

        // Check confirmation BEFORE cancelling any active run so an unconfirmed request never disrupts an in-flight worker.
        if ((initialTask.HasExecutionRun || initialTask.PullRequestNumber.HasValue || isLiveRunRegistered) && !confirmDiscardWork)
        {
            var initialDependents = await GetOutgoingDependentIdsAsync(initialTask.WorkspaceId, initialTask.Id, cancellationToken);
            throw new ReturnToSuggestedConfirmationRequiredException(
                initialTask.Id,
                initialTask.HasExecutionRun || isLiveRunRegistered,
                initialTask.PullRequestNumber.HasValue,
                initialDependents);
        }

        if (confirmDiscardWork && isLiveRunRegistered)
        {
            try
            {
                _cancellationManager.Cancel(taskId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cancel active execution token for suspended Task #{TaskId}", taskId);
            }
        }

        const string teardownReason = "suspended";
        int? parentTaskIdToReevaluate;
        ReturnToSuggestedResult result;

        using (var lockReleaser = await _workspacePreparer.AcquireTaskLockAsync(initialTask.WorkspaceId, taskId, cancellationToken))
        {
            var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
                ?? throw new TaskNotFoundException(taskId);

            EnsureReturnToSuggestedEligible(task);

            var hadExecutionRun = task.HasExecutionRun;
            var previousPullRequestNumber = task.PullRequestNumber;
            var previousStatus = task.Status;
            var dependentTaskIds = await GetOutgoingDependentIdsAsync(task.WorkspaceId, task.Id, cancellationToken);

            // Atomic re-check under task lock before deleting Hangfire jobs or mutating any state.
            var liveRunUnderLock = _cancellationManager.IsRegistered(taskId);
            if ((hadExecutionRun || previousPullRequestNumber.HasValue || liveRunUnderLock) && !confirmDiscardWork)
            {
                throw new ReturnToSuggestedConfirmationRequiredException(
                    task.Id,
                    hadExecutionRun || liveRunUnderLock,
                    previousPullRequestNumber.HasValue,
                    dependentTaskIds);
            }

            if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
            {
                try
                {
                    _jobQueue.Delete(task.LastHangfireJobId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete Hangfire job {JobId} for suspended Task #{TaskId}", task.LastHangfireJobId, taskId);
                }
                task.LastHangfireJobId = null;
            }

            var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);

            if (hadExecutionRun && workspace != null)
            {
                await _workspacePreparer.CleanupTaskContainerSafeAsync(workspace, task.Id, teardownReason, cancellationToken);
                await _workspacePreparer.RemoveWorktreeSafeAsync(workspace, task.Id, teardownReason, cancellationToken);
                await _workspacePreparer.DeleteTaskBranchSafeAsync(workspace, task.Id, teardownReason, cancellationToken);
            }

            task.ResetToSuggested(clearFeatureBranch: hadExecutionRun, updatedAt: DateTime.UtcNow);

            var skippedQuestionCount = 0;
            if (task.Questions != null)
            {
                foreach (var question in task.Questions.Where(q =>
                    q.Status == QuestionStatus.Pending ||
                    (q.Status == QuestionStatus.Answered &&
                     !string.IsNullOrWhiteSpace(q.BatchId) &&
                     q.BatchId.StartsWith(GitHubClaimConflictConstants.ClaimConflictBatchPrefix, StringComparison.OrdinalIgnoreCase))))
                {
                    question.Status = QuestionStatus.Skipped;
                    skippedQuestionCount++;
                }
            }

            if (task.Checkpoints != null)
            {
                foreach (var checkpoint in task.Checkpoints.Where(c => !string.IsNullOrEmpty(c.SerializedMemory)))
                {
                    checkpoint.SerializedMemory = string.Empty;
                }
            }

            var trimmedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            var auditReason = trimmedReason != null
                ? $"Returned task from {previousStatus} to Suggested: {trimmedReason}"
                : $"Returned task from {previousStatus} to Suggested by {effectiveActor}.";

            var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken) ?? Array.Empty<Conversation>();
            foreach (var c in convs.Where(IsActiveOrPendingStageRunConversation))
            {
                await _taskRepository.CompleteConversationAsync(
                    c.Id,
                    StageExecutionStatus.Superseded,
                    summary: auditReason,
                    cancellationToken: cancellationToken);
            }

            await _taskRepository.UpdateWithHistoryAsync(
                task,
                dependsOn: null,
                changedBy: effectiveActor,
                reason: auditReason,
                cancellationToken: cancellationToken);

            await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Suggested, cancellationToken);
            await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
            await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

            if (workspace != null)
            {
                await _workspacePreparer.SyncMarkdownTaskSafeAsync(workspace, task, cancellationToken);
                await _workspacePreparer.MirrorTaskDemotedAsync(task, workspace, trimmedReason, cancellationToken);
            }

            await _taskRepository.AddExecutionLogAsync(new ExecutionLog
            {
                TaskId = task.Id,
                Level = LogLevel.Information,
                Source = effectiveActor,
                Message = auditReason,
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            try
            {
                await _streamer.BroadcastAsync(new AgentActivityEvent(
                    Guid.NewGuid().ToString("N"),
                    task.Id,
                    string.Empty,
                    AgentActivityKind.Notice,
                    auditReason,
                    DateTime.UtcNow,
                    new Dictionary<string, object?>
                    {
                        [AgentActivityMetadataKeys.ActionType] = AgentActivityConstants.ActionTypeTaskSuspended,
                        [AgentActivityMetadataKeys.WorkspaceId] = task.WorkspaceId,
                        [AgentActivityMetadataKeys.TaskTitle] = task.Title,
                        [AgentActivityMetadataKeys.Reason] = auditReason
                    }), cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed broadcasting task suspended event for Task #{TaskId}", task.Id);
            }

            parentTaskIdToReevaluate = task.ParentTaskId;
            result = new ReturnToSuggestedResult(
                TaskId: task.Id,
                Status: TaskOverallStatus.Suggested,
                HadExecutionRun: hadExecutionRun,
                DiscardedWork: hadExecutionRun || previousPullRequestNumber.HasValue,
                ClearedPullRequestNumber: previousPullRequestNumber,
                SkippedQuestionCount: skippedQuestionCount,
                DependentTaskIds: dependentTaskIds);
        }

        // Re-evaluate parent Epic strictly after releasing TaskLock(child) to prevent lock-ordering inversions.
        if (parentTaskIdToReevaluate.HasValue && parentTaskIdToReevaluate.Value > 0)
        {
            await _mergeAndCascadeCoordinator.TryReevaluateParentEpicAsync(parentTaskIdToReevaluate.Value, cancellationToken);
        }

        return result;
    }

    private static void EnsureReturnToSuggestedEligible(ForgeTask task)
    {
        if (!string.IsNullOrWhiteSpace(task.SquashCommitSha) || task.Status == TaskOverallStatus.Closed)
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                "cannot return an already merged/closed task to Suggested.");
        }

        if (task.Status is not (
            TaskOverallStatus.Open or
            TaskOverallStatus.Reviewed or
            TaskOverallStatus.Implemented or
            TaskOverallStatus.Ready or
            TaskOverallStatus.Failed or
            TaskOverallStatus.Cancelled))
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                $"cannot return task in status '{task.Status}' to Suggested.");
        }
    }

    private static void EnsureRestartCurrentStageEligible(ForgeTask task)
    {
        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                "triage execution sessions are not pipeline tasks and cannot be retried.");
        }

        if (task.Status == TaskOverallStatus.Closed)
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                "cannot retry stage for closed task.");
        }

        if (task.Status is not (
            TaskOverallStatus.Open or
            TaskOverallStatus.Reviewed or
            TaskOverallStatus.Implemented or
            TaskOverallStatus.Ready or
            TaskOverallStatus.Failed or
            TaskOverallStatus.Cancelled))
        {
            throw new TaskCannotBeModifiedException(
                task.Id,
                $"cannot retry stage for task in status '{task.Status}'.");
        }
    }

    private async Task<IReadOnlyList<int>> GetOutgoingDependentIdsAsync(
        int workspaceId,
        int taskId,
        CancellationToken cancellationToken)
    {
        var allDependencies = await _taskRepository.GetWorkspaceDependenciesAsync(workspaceId, cancellationToken)
            ?? new Dictionary<int, IReadOnlyList<int>>();

        return allDependencies
            .Where(kvp => kvp.Key != taskId && kvp.Value != null && kvp.Value.Contains(taskId))
            .Select(kvp => kvp.Key)
            .OrderBy(id => id)
            .ToList();
    }

    public async Task<bool> RestartCurrentStageAsync(
        int taskId,
        StageRestartOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var effectiveActor = NormalizeActor(options.ChangedBy);

        var initialTask = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        EnsureRestartCurrentStageEligible(initialTask);

        if (_cancellationManager.IsRegistered(taskId))
        {
            _cancellationManager.Cancel(taskId);
        }

        using var lockReleaser = await _workspacePreparer.AcquireTaskLockAsync(initialTask.WorkspaceId, taskId, cancellationToken);

        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new TaskNotFoundException(taskId);

        EnsureRestartCurrentStageEligible(task);

        var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken)
            ?? throw new WorkspaceNotFoundException(task.WorkspaceId);

        if (options.PurgeGitLocks)
        {
            await _environmentRemediationService.PurgeGitLocksForWorkspaceAsync(workspace, task.Id, effectiveActor, cancellationToken);
        }

        if (options.RecreateContainer)
        {
            await _environmentRemediationService.RecreateContainerForTaskAsync(workspace, task.Id, readOnly: false, cancellationToken);
        }

        if (task.Status == TaskOverallStatus.Failed || task.Status == TaskOverallStatus.Cancelled)
        {
            task.Status = TaskOverallStatus.Open;
        }

        task.IsWaitingForHuman = false;
        task.InterruptedAgentProfileId = null;
        task.InterruptedStageId = null;
        task.IsDeferredByPause = false;
        task.UpdatedAt = DateTime.UtcNow;

        if (task.Questions != null)
        {
            foreach (var question in task.Questions.Where(q =>
                q.Status == QuestionStatus.Pending ||
                (q.Status == QuestionStatus.Answered &&
                 !string.IsNullOrWhiteSpace(q.BatchId) &&
                 q.BatchId.StartsWith(GitHubClaimConflictConstants.ClaimConflictBatchPrefix, StringComparison.OrdinalIgnoreCase) &&
                 GitHubClaimConflictConstants.IsCancelAnswer(q.Answer))))
            {
                question.Status = QuestionStatus.Skipped;
            }
        }

        if (task.Checkpoints != null)
        {
            foreach (var checkpoint in task.Checkpoints.Where(c => !string.IsNullOrEmpty(c.SerializedMemory)))
            {
                checkpoint.SerializedMemory = string.Empty;
            }
        }

        var pipelineContext = new PipelineContext(task, workspace);
        if (options.ResetRetryCounters)
        {
            pipelineContext.ResetRetries();
        }

        pipelineContext.DataBag.Remove(PipelineDataBagKeys.RecoveredSerializedMemory);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.SerializedMemory);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswer);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.LastHumanAnswerJson);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.CompilerErrors);
        pipelineContext.DataBag.Remove(PipelineDataBagKeys.FailedTests);

        if (!string.IsNullOrWhiteSpace(options.RecoveryHint))
        {
            pipelineContext.DataBag.Set(PipelineDataBagKeys.RecoveryHint, options.RecoveryHint.Trim());
        }
        else
        {
            pipelineContext.DataBag.Remove(PipelineDataBagKeys.RecoveryHint);
        }

        pipelineContext.SyncDataBagToTask();

        var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken) ?? Array.Empty<Conversation>();
        foreach (var c in convs.Where(IsActiveOrPendingStageRunConversation))
        {
            await _taskRepository.CompleteConversationAsync(
                c.Id,
                StageExecutionStatus.Superseded,
                summary: "Stage restarted; previous conversation superseded.",
                cancellationToken: cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
        {
            _jobQueue.Delete(task.LastHangfireJobId);
            task.LastHangfireJobId = null;
        }

        var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
        var stage = (!string.IsNullOrWhiteSpace(task.CurrentStageId) ? pipeline.GetStage(task.CurrentStageId) : null)
            ?? pipeline.InitialStage
            ?? throw new InvalidOperationException($"Task #{task.Id} has no initial or active stage.");

        if (options.ReleaseSessionAffinity)
        {
            await _environmentRemediationService.ReleaseStageSessionAffinityAsync(task.Id, stage.StageId, cancellationToken);
        }

        var rescheduleReason = !string.IsNullOrWhiteSpace(options.Reason)
            ? options.Reason.Trim()
            : $"Rescheduled task execution for stage '{stage.StageId}' by {effectiveActor} (Status: {task.Status})";

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: effectiveActor,
            reason: rescheduleReason,
            cancellationToken: cancellationToken);

        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, task.Status, cancellationToken);
        await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

        var jobId = _jobQueue.EnqueueStage(taskId, stage.QueueTier, task.Priority);
        task.LastHangfireJobId = jobId;
        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);

        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            StageId = stage.StageId,
            Level = LogLevel.Information,
            Source = effectiveActor,
            Message = $"{rescheduleReason} (JobId: {jobId})",
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);

        _logger.LogInformation(
            "Retried stage for Task #{TaskId} (Stage: {StageId}, Actor: {Actor}, JobId: {JobId}, Tier: {Tier})",
            taskId, stage.StageId, effectiveActor, jobId, stage.QueueTier);
        return true;
    }

    public Task<bool> RestartTaskPipelineAsync(
        int taskId,
        TaskRestartGitMode gitMode = TaskRestartGitMode.PreserveWork,
        CancellationToken cancellationToken = default) =>
        RestartTaskPipelineAsync(taskId, gitMode, AuditActors.User, recoveryHint: null, cancellationToken);

    public async Task<bool> RestartTaskPipelineAsync(
        int taskId,
        TaskRestartGitMode gitMode,
        string changedBy,
        string? recoveryHint,
        CancellationToken cancellationToken = default)
    {
        var effectiveActor = NormalizeActor(changedBy);
        // 1. Initial snapshot check
        var initialSnapshot = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"Task #{taskId} not found.");

        if (initialSnapshot.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage session records cannot be restarted as coding pipeline tasks.");
        }

        if (initialSnapshot.SquashCommitSha != null || initialSnapshot.Status == TaskOverallStatus.Closed)
        {
            throw new InvalidOperationException("Cannot restart a task that has already been merged.");
        }

        // 2. Active execution cancellation: signal if currently registered before awaiting release
        if (_cancellationManager.IsRegistered(taskId))
        {
            _cancellationManager.Cancel(taskId);
        }

        // 3. Workspace / Task Mutual Exclusion Lock: awaits release of any running worker
        using var lockReleaser = await _workspacePreparer.AcquireTaskLockAsync(initialSnapshot.WorkspaceId, taskId, cancellationToken);

        // 4. Reload task entity after acquiring lock to guarantee fresh state
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken)
            ?? throw new KeyNotFoundException($"Task #{taskId} not found.");

        if (task.Status == TaskOverallStatus.Triage)
        {
            throw new TaskCannotBeModifiedException(taskId, "triage session records cannot be restarted as coding pipeline tasks.");
        }

        if (!string.IsNullOrWhiteSpace(task.SquashCommitSha) || task.Status == TaskOverallStatus.Closed)
        {
            throw new InvalidOperationException("Cannot restart a task that has already been merged.");
        }

        // 5. Delete lingering Hangfire job if present and clear LastHangfireJobId before saving
        // so a fast worker picking up the newly enqueued job does not read the old ID and self-abort.
        if (!string.IsNullOrWhiteSpace(task.LastHangfireJobId))
        {
            _jobQueue.Delete(task.LastHangfireJobId);
            task.LastHangfireJobId = null;
        }

        var workspace = await _workspacePreparer.GetWorkspaceAsync(task, cancellationToken);
        if (workspace == null)
        {
            throw new InvalidOperationException($"Workspace #{task.WorkspaceId} not found for task #{taskId}.");
        }

        // 6. Hard Reset Path: Container teardown FIRST, then Git reset
        if (gitMode == TaskRestartGitMode.HardResetToBaseBranch)
        {
            try
            {
                await _workspacePreparer.ResetTaskWorkspaceToBaseAsync(workspace, task.Id, task.BaseBranch, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed resetting workspace and Git state during pipeline restart for Task #{TaskId}", task.Id);
                task.Status = TaskOverallStatus.Failed;
                await _taskRepository.UpdateWithHistoryAsync(
                    task,
                    dependsOn: null,
                    changedBy: AuditActors.TaskOrchestrator,
                    reason: $"Pipeline restart failed: {ex.Message}",
                    cancellationToken: cancellationToken);
                await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Failed, cancellationToken);
                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = task.Id,
                    Level = LogLevel.Error,
                    Message = $"Pipeline restart failed during environment/Git reset: {ex.Message}",
                    Timestamp = DateTime.UtcNow
                }, cancellationToken);
                throw;
            }

            // Purge pipeline execution data bag and execution run flag only on HardReset
            task.PipelineDataJson = "{}";
            task.HasExecutionRun = false;
            task.MaxExecutedStageOrder = 0;
        }
        else if (!string.IsNullOrWhiteSpace(task.PipelineDataJson) && task.PipelineDataJson != "{}")
        {
            var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
            bool modified = false;
            modified |= bag.Remove(PipelineDataBagKeys.RecoveredSerializedMemory);
            modified |= bag.Remove(PipelineDataBagKeys.SerializedMemory);
            modified |= bag.Remove(PipelineDataBagKeys.LastHumanAnswer);
            modified |= bag.Remove(PipelineDataBagKeys.LastHumanAnswerJson);
            modified |= bag.Remove(PipelineDataBagKeys.PendingSyntheticPriming);
            modified |= bag.Remove(PipelineDataBagKeys.RecoveryHint);
            modified |= bag.Remove(PipelineDataBagKeys.RetryCount);
            modified |= bag.Remove(PipelineDataBagKeys.StageRetries);
            modified |= bag.Remove(PipelineDataBagKeys.CompilerErrors);
            modified |= bag.Remove(PipelineDataBagKeys.FailedTests);
            modified |= bag.Remove(PipelineDataBagKeys.ReviewerFeedback);
            modified |= bag.Remove(PipelineDataBagKeys.ReviewDiff);
            modified |= bag.Remove(PipelineDataBagKeys.ReviewDiffStat);
            if (modified)
            {
                task.PipelineDataJson = bag.ToJson();
            }
        }

        if (!string.IsNullOrWhiteSpace(recoveryHint))
        {
            var hintBag = PipelineDataBag.FromJson(task.PipelineDataJson);
            hintBag.Set(PipelineDataBagKeys.RecoveryHint, recoveryHint.Trim());
            task.PipelineDataJson = hintBag.ToJson();
        }

        // 7. Reset Task State
        task.Status = TaskOverallStatus.Open;
        task.SquashCommitSha = null;
        task.IsWaitingForHuman = false;
        task.InterruptedStageId = null;
        task.InterruptedAgentProfileId = null;
        task.UpdatedAt = DateTime.UtcNow;

        if (task.Questions != null)
        {
            foreach (var question in task.Questions.Where(q =>
                q.Status == QuestionStatus.Pending ||
                (q.Status == QuestionStatus.Answered &&
                 !string.IsNullOrWhiteSpace(q.BatchId) &&
                 q.BatchId.StartsWith(GitHubClaimConflictConstants.ClaimConflictBatchPrefix, StringComparison.OrdinalIgnoreCase) &&
                 (gitMode == TaskRestartGitMode.HardResetToBaseBranch || GitHubClaimConflictConstants.IsCancelAnswer(q.Answer)))))
            {
                question.Status = QuestionStatus.Skipped;
            }
        }

        if (task.Checkpoints != null)
        {
            foreach (var checkpoint in task.Checkpoints.Where(c => !string.IsNullOrEmpty(c.SerializedMemory)))
            {
                checkpoint.SerializedMemory = string.Empty;
            }
        }

        // 8. Stage Conversations - mark active, interrupted, or pending StageRun conversations as Superseded
        var convs = await _taskRepository.GetConversationsAsync(task.Id, cancellationToken) ?? Array.Empty<Conversation>();
        foreach (var c in convs.Where(IsActiveOrPendingStageRunConversation))
        {
            await _taskRepository.CompleteConversationAsync(c.Id, StageExecutionStatus.Superseded, summary: "Pipeline restarted; previous conversation superseded.", cancellationToken: cancellationToken);
        }

        // 9. Resolve Initial Stage
        var pipeline = await _pipelineProvider.GetPipelineAsync(task, cancellationToken);
        var initialStage = pipeline.InitialStage ?? throw new InvalidOperationException($"Task #{task.Id} has no initial workflow stage.");
        task.CurrentStageId = initialStage.StageId;

        // 10. Update DB Record with History
        var changeReason = gitMode == TaskRestartGitMode.HardResetToBaseBranch
            ? $"Pipeline restarted from Stage 1 with Hard Reset to '{task.BaseBranch}' (discards previous work)"
            : "Pipeline restarted from Stage 1 with preserved worktree changes";

        await _taskRepository.UpdateWithHistoryAsync(
            task,
            dependsOn: null,
            changedBy: effectiveActor,
            reason: changeReason,
            cancellationToken: cancellationToken);

        await _mergeAndCascadeCoordinator.UpdateTaskStatusInStoreAsync(task.Id, TaskOverallStatus.Open, cancellationToken);
        await _mergeAndCascadeCoordinator.SetWaitingForHumanInStoreAsync(task.Id, false, cancellationToken);
        await TaskBadgeCounter.SynchronizeBadgeCountsAsync(_taskRepository, _telemetryService, cancellationToken);

        // 11. Execution Log
        await _taskRepository.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            Level = LogLevel.Information,
            Source = effectiveActor,
            Message = changeReason,
            Timestamp = DateTime.UtcNow
        }, cancellationToken);

        // 12. SignalR Telemetry Event
        try
        {
            await _streamer.BroadcastAsync(new AgentActivityEvent(
                Guid.NewGuid().ToString("N"),
                task.Id,
                initialStage.StageId,
                AgentActivityKind.Notice,
                $"Pipeline restarted for task #{task.Id} from stage '{initialStage.StageId}' ({gitMode})",
                DateTime.UtcNow,
                new Dictionary<string, object?>
                {
                    ["IsRestart"] = true,
                    ["RestartMode"] = gitMode.ToString(),
                    [AgentActivityMetadataKeys.TaskTitle] = task.Title,
                    [AgentActivityMetadataKeys.Priority] = task.Priority,
                    [AgentActivityMetadataKeys.StageKind] = initialStage.Kind.ToString(),
                    [AgentActivityMetadataKeys.QueueType] = initialStage.Kind == WorkflowStageKind.Deterministic
                        ? DeterministicStageConstants.CpuDeterministicQueue
                        : DeterministicStageConstants.LlmInferenceQueue
                }), cancellationToken);
        }
        catch (Exception sex)
        {
            _logger.LogDebug(sex, "Failed broadcasting stage restarted event for task #{TaskId}", task.Id);
        }

        // 13. Re-enqueue Initial Stage
        task.IsDeferredByPause = false;
        var newJobId = _jobQueue.EnqueueStage(task.Id, initialStage.QueueTier, task.Priority);
        task.LastHangfireJobId = newJobId;
        await _taskRepository.UpdateAsync(task, cancellationToken: cancellationToken);

        // 14. Markdown Sync
        await _workspacePreparer.SyncTaskMarkdownAndMirrorAsync(task, workspace, cancellationToken);

        _logger.LogInformation("Successfully restarted pipeline for Task #{TaskId} (Mode: {GitMode}, InitialStage: {StageId}, JobId: {JobId})",
            taskId, gitMode, initialStage.StageId, newJobId);

        return true;
    }

    public Task<bool> TryReevaluateParentEpicAsync(int parentEpicTaskId, CancellationToken cancellationToken = default) =>
        _mergeAndCascadeCoordinator.TryReevaluateParentEpicAsync(parentEpicTaskId, cancellationToken);

    public Task<int> ResolveWorkflowIdByCodeAsync(string workflowCode, int? workspaceId, CancellationToken cancellationToken = default) =>
        _pipelineProvider.ResolveWorkflowIdByCodeAsync(workflowCode, workspaceId, cancellationToken);

    internal static bool CanRestoreCheckpointMemoryInternal(IEnumerable<Conversation>? conversations, StageCheckpoint? checkpoint, string? stageId)
    {
        if (checkpoint == null || string.IsNullOrEmpty(checkpoint.SerializedMemory))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(stageId) &&
            !string.Equals(checkpoint.StageId, stageId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var targetStageId = !string.IsNullOrWhiteSpace(stageId) ? stageId : checkpoint.StageId;
        var stageConvs = conversations?
            .Where(c => string.Equals(c.StageId, targetStageId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (stageConvs == null || stageConvs.Count == 0)
        {
            return true;
        }

        var latestStageConv = stageConvs
            .OrderByDescending(c => c.AttemptIndex)
            .ThenByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .First();

        bool isLatestResumable = latestStageConv.Status == StageExecutionStatus.WaitingForHuman ||
                                 latestStageConv.Status == StageExecutionStatus.Interrupted ||
                                 latestStageConv.Status == StageExecutionStatus.Running;
        if (!isLatestResumable)
        {
            return false;
        }

        var lastSupersededConv = stageConvs
            .Where(c => c.Status == StageExecutionStatus.Superseded)
            .OrderByDescending(c => c.CompletedAt ?? c.StartedAt)
            .ThenByDescending(c => c.Id)
            .FirstOrDefault();

        if (lastSupersededConv != null &&
            checkpoint.CreatedAt <= (lastSupersededConv.CompletedAt ?? lastSupersededConv.StartedAt))
        {
            return false;
        }

        return true;
    }
}

