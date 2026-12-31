using System.Text.Json;
using System.Threading.Channels;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Thrown when an ideation session operation cannot proceed because a turn is actively running.
/// </summary>
public sealed class IdeationTurnInProgressException : Exception
{
    public IdeationTurnInProgressException(int sessionId, string message)
        : base(message)
    {
        SessionId = sessionId;
    }

    public int SessionId { get; }
}

/// <summary>
/// Thrown when an ideation proposal (<c>Draft</c> <see cref="ForgeTask"/>) does not exist in the workspace.
/// </summary>
public sealed class IdeationProposalNotFoundException : Exception
{
    public IdeationProposalNotFoundException(int proposalId)
        : base($"Draft proposal #{proposalId} was not found in this workspace.")
    {
        ProposalId = proposalId;
    }

    public int ProposalId { get; }
}

/// <summary>
/// Thrown when a proposal cannot be accepted or rejected due to status or blocking dependents.
/// </summary>
public sealed class IdeationProposalConflictException : Exception
{
    public IdeationProposalConflictException(int proposalId, string message)
        : base(message)
    {
        ProposalId = proposalId;
    }

    public int ProposalId { get; }
}

/// <summary>
/// Result returned from a non-streaming (<c>Accept: application/json</c>) ideation turn.
/// </summary>
public sealed record ControlPlaneIdeationJsonTurnOutcome(
    int StatusCode,
    ControlPlaneIdeationTurnResponse? Payload,
    ControlPlaneErrorResponse? ErrorPayload);

/// <summary>
/// Application service backing Step 12.68D <c>/api/v1/workspaces/{id}/ideation/*</c> and
/// <c>/api/v1/ideation/sessions/*</c> endpoints with strict <see cref="ConversationType.Ideation"/>
/// scoping, non-deadlocking JSON question pauses, SSE streaming secret redaction, and
/// <see cref="IIdeationProposalService"/> reuse.
/// </summary>
public interface IControlPlaneIdeationService
{
    Task<ControlPlaneIdeationSessionsResponse> ListSessionsAsync(
        int workspaceId,
        int? taskId,
        CancellationToken cancellationToken);

    Task<ControlPlaneIdeationSessionDetailResponse> CreateSessionAsync(
        int workspaceId,
        ControlPlaneCreateIdeationSessionRequest request,
        CancellationToken cancellationToken);

    Task<ControlPlaneIdeationSessionDetailResponse> GetSessionAsync(
        int sessionId,
        CancellationToken cancellationToken);

    Task<ControlPlaneDeleteIdeationSessionResponse> DeleteSessionAsync(
        int sessionId,
        CancellationToken cancellationToken);

    Task<ControlPlaneIdeationJsonTurnOutcome> SendMessageJsonAsync(
        int sessionId,
        ControlPlaneSendIdeationMessageRequest request,
        CancellationToken cancellationToken);

    Task StreamMessageAsync(
        int sessionId,
        ControlPlaneSendIdeationMessageRequest request,
        HttpResponse response,
        CancellationToken abortCancellationToken);

    Task<ControlPlaneAnswerQuestionResponse> AnswerQuestionsAsync(
        int sessionId,
        Guid questionGroupId,
        ControlPlaneAnswerQuestionRequest request,
        CancellationToken cancellationToken);

    Task<ControlPlaneCancelIdeationTurnResponse> CancelTurnAsync(
        int sessionId,
        CancellationToken cancellationToken);

    Task<ControlPlaneAcceptProposalResponse> AcceptProposalAsync(
        int sessionId,
        int proposalId,
        ControlPlaneAcceptProposalRequest request,
        CancellationToken cancellationToken);

    Task<ControlPlaneRejectProposalResponse> RejectProposalAsync(
        int sessionId,
        int proposalId,
        CancellationToken cancellationToken);
}

public sealed class ControlPlaneIdeationService : IControlPlaneIdeationService
{
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskRepository _taskRepository;
    private readonly IIdeationConversationCoordinator _coordinator;
    private readonly IIdeationProposalService _proposalService;
    private readonly IdeationRefinementService _refinementService;
    private readonly ISecretRedactor _secretRedactor;
    private readonly ILogger<ControlPlaneIdeationService> _logger;

    public ControlPlaneIdeationService(
        IWorkspaceRepository workspaceRepository,
        ITaskRepository taskRepository,
        IIdeationConversationCoordinator coordinator,
        IIdeationProposalService proposalService,
        IdeationRefinementService refinementService,
        ISecretRedactor secretRedactor,
        ILogger<ControlPlaneIdeationService> logger)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _proposalService = proposalService ?? throw new ArgumentNullException(nameof(proposalService));
        _refinementService = refinementService ?? throw new ArgumentNullException(nameof(refinementService));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ControlPlaneIdeationSessionsResponse> ListSessionsAsync(
        int workspaceId,
        int? taskId,
        CancellationToken cancellationToken)
    {
        _ = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var summaries = await _taskRepository
            .GetAllIdeationConversationSummariesAsync(workspaceId, taskId, cancellationToken)
            .ConfigureAwait(false);
        var workspaceTasks = await _taskRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        var draftIds = workspaceTasks
            .Where(t => t.Status == TaskOverallStatus.Draft)
            .Select(t => t.Id)
            .ToHashSet();

        var result = new List<ControlPlaneIdeationSessionSummaryDto>(summaries.Count);
        foreach (var summary in summaries)
        {
            var conv = summary.Conversation;
            var inFlight = _coordinator.GetInFlightSnapshot(conv.Id);
            var fullConv = await _taskRepository.GetConversationWithTurnsAsync(conv.Id, cancellationToken).ConfigureAwait(false) ?? conv;
            var projected = IdeationTurnRehydrationMapper.ProjectConversation(fullConv, workspaceAttachments: null, workspaceTasks, maxTurnIndexInclusive: null, _logger);

            var proposalTaskIds = projected.Proposals
                .Where(p => p.TaskId is > 0 && draftIds.Contains(p.TaskId.Value))
                .Select(p => p.TaskId!.Value)
                .ToHashSet();

            if (inFlight?.DiscoveredProposals != null)
            {
                foreach (var live in inFlight.DiscoveredProposals)
                {
                    if (live.TaskId is > 0 && draftIds.Contains(live.TaskId.Value))
                    {
                        proposalTaskIds.Add(live.TaskId.Value);
                    }
                }
            }

            var modelOverride = !string.IsNullOrWhiteSpace(inFlight?.Options?.ModelOverride)
                ? inFlight.Options.ModelOverride
                : conv.ModelName;

            result.Add(new ControlPlaneIdeationSessionSummaryDto(
                SessionId: conv.Id,
                WorkspaceId: workspaceId,
                Title: Redact(conv.Title ?? "Ideation Session"),
                TaskId: conv.TaskId,
                ModelOverride: modelOverride == null ? null : Redact(modelOverride),
                HasActiveTurn: _coordinator.IsConversationGenerating(conv.Id),
                ProposalCount: proposalTaskIds.Count,
                UpdatedAt: ToUtcOffset(summary.UpdatedAt)));
        }

        return new ControlPlaneIdeationSessionsResponse(workspaceId, result);
    }

    public async Task<ControlPlaneIdeationSessionDetailResponse> CreateSessionAsync(
        int workspaceId,
        ControlPlaneCreateIdeationSessionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        _ = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var options = !string.IsNullOrWhiteSpace(request.ModelOverride)
            ? new IdeationSessionOptions(ModelOverride: request.ModelOverride.Trim())
            : null;

        if (request.TaskId.HasValue)
        {
            var task = await _taskRepository.GetByIdAsync(request.TaskId.Value, cancellationToken).ConfigureAwait(false);
            if (task == null || task.WorkspaceId != workspaceId)
            {
                throw new TaskNotFoundException(request.TaskId.Value, $"Task #{request.TaskId.Value} was not found in workspace #{workspaceId}.");
            }

            if (task.Kind == TaskKind.Epic)
            {
                var epicHandle = await _coordinator.StartConversationAsync(
                    workspaceId,
                    title: request.Title,
                    options: options,
                    cancellationToken: cancellationToken,
                    taskId: task.Id).ConfigureAwait(false);
                return await BuildSessionDetailAsync(epicHandle.Conversation, workspaceId, seedPrompt: null, cancellationToken).ConfigureAwait(false);
            }

            var refinement = await _refinementService.InitializeTaskRefinementAsync(workspaceId, task.Id, cancellationToken).ConfigureAwait(false);
            if (options != null)
            {
                await _coordinator.UpdateSessionOptionsAsync(workspaceId, refinement.Conversation.Id, options, cancellationToken).ConfigureAwait(false);
            }
            return await BuildSessionDetailAsync(refinement.Conversation, workspaceId, refinement.IsNew ? refinement.SeedPrompt : null, cancellationToken).ConfigureAwait(false);
        }

        var handle = await _coordinator.StartConversationAsync(
            workspaceId,
            title: request.Title,
            options: options,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return await BuildSessionDetailAsync(handle.Conversation, workspaceId, seedPrompt: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ControlPlaneIdeationSessionDetailResponse> GetSessionAsync(
        int sessionId,
        CancellationToken cancellationToken)
    {
        var conv = await RequireIdeationConversationAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return await BuildSessionDetailAsync(conv, conv.WorkspaceId!.Value, seedPrompt: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ControlPlaneDeleteIdeationSessionResponse> DeleteSessionAsync(
        int sessionId,
        CancellationToken cancellationToken)
    {
        var conv = await RequireIdeationConversationAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (_coordinator.IsConversationGenerating(sessionId))
        {
            throw new IdeationTurnInProgressException(
                sessionId,
                $"Cannot delete ideation session #{sessionId} while a turn is actively running. Cancel it first.");
        }

        try
        {
            await _coordinator.DeleteConversationAsync(conv.WorkspaceId!.Value, sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new IdeationTurnInProgressException(sessionId, ex.Message);
        }

        return new ControlPlaneDeleteIdeationSessionResponse(sessionId, Deleted: true);
    }

    public async Task<ControlPlaneIdeationJsonTurnOutcome> SendMessageJsonAsync(
        int sessionId,
        ControlPlaneSendIdeationMessageRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            throw new ArgumentException("Field 'prompt' is required and cannot be blank.", nameof(request));
        }

        var conv = await RequireIdeationConversationAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var workspaceId = conv.WorkspaceId!.Value;
        var sendRequest = BuildSendRequest(conv, workspaceId, request);

        var channel = Channel.CreateUnbounded<IdeationStreamUpdate>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        // CRITICAL: subscribe BEFORE calling StartTurnAsync so fast/synchronous updates are never lost.
        using var subscription = _coordinator.Subscribe(sessionId, update => channel.Writer.TryWrite(update));

        bool started;
        started = await _coordinator.StartTurnAsync(sendRequest, cancellationToken).ConfigureAwait(false);

        if (!started)
        {
            throw new IdeationTurnInProgressException(
                sessionId,
                $"Ideation session #{sessionId} already has an active turn in progress.");
        }

        var accumulatedText = new System.Text.StringBuilder();
        var toolCalls = new Dictionary<string, ControlPlaneIdeationToolCallDto>(StringComparer.Ordinal);
        var proposals = new List<ControlPlaneIdeationProposalDto>();

        await foreach (var update in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            switch (update.Kind)
            {
                case IdeationStreamUpdateKind.MessageDelta when !string.IsNullOrEmpty(update.TextDelta):
                    accumulatedText.Append(update.TextDelta);
                    break;

                case IdeationStreamUpdateKind.ToolCallStarted when update.ToolCall != null:
                    toolCalls[GetToolKey(update.ToolCall)] = ToToolCallDto(update.ToolCall);
                    break;

                case IdeationStreamUpdateKind.ToolCallCompleted when update.ToolCall != null:
                    toolCalls[GetToolKey(update.ToolCall)] = ToToolCallDto(update.ToolCall);
                    break;

                case IdeationStreamUpdateKind.ProposalDiscovered when update.Proposal != null:
                    if (update.Proposal.TaskId is > 0)
                    {
                        var existingIdx = proposals.FindIndex(p => p.ProposalId == update.Proposal.TaskId);
                        var dto = ToProposalDto(update.Proposal, TaskOverallStatus.Draft);
                        if (existingIdx >= 0)
                        {
                            proposals[existingIdx] = dto;
                        }
                        else
                        {
                            proposals.Add(dto);
                        }
                    }
                    else
                    {
                        proposals.Add(ToProposalDto(update.Proposal, TaskOverallStatus.Draft));
                    }
                    break;

                case IdeationStreamUpdateKind.QuestionAsked:
                    // Unsubscribe immediately and return 202 Accepted while leaving the coordinator turn suspended.
                    if (!update.QuestionGroupId.HasValue || update.QuestionGroupId.Value == Guid.Empty)
                    {
                        throw new InvalidOperationException(
                            $"Ideation session #{sessionId} raised QuestionAsked without a valid questionGroupId.");
                    }
                    var questionGroupId = update.QuestionGroupId.Value;
                    var questions = MapLiveQuestions(update.Questions, update.Question);
                    return new ControlPlaneIdeationJsonTurnOutcome(
                        StatusCodes.Status202Accepted,
                        new ControlPlaneIdeationTurnResponse(
                            Status: ControlPlaneRunStatuses.WaitingForQuestion,
                            SessionId: sessionId,
                            AssistantMessage: accumulatedText.Length > 0 ? Redact(accumulatedText.ToString()) : null,
                            ToolCalls: toolCalls.Values.ToList(),
                            Proposals: proposals,
                            QuestionGroupId: questionGroupId,
                            Questions: questions),
                        ErrorPayload: null);

                case IdeationStreamUpdateKind.Completed:
                    var finalResult = update.FinalResult;
                    var assistantMessage = !string.IsNullOrEmpty(finalResult?.AssistantMessage)
                        ? finalResult.AssistantMessage
                        : accumulatedText.ToString();

                    if (finalResult?.ToolCalls is { Count: > 0 })
                    {
                        foreach (var tc in finalResult.ToolCalls)
                        {
                            toolCalls[GetToolKey(tc)] = ToToolCallDto(tc);
                        }
                    }

                    if (finalResult?.ProposedTasks is { Count: > 0 })
                    {
                        foreach (var prop in finalResult.ProposedTasks)
                        {
                            if (!proposals.Any(p => p.ProposalId.HasValue && p.ProposalId == prop.TaskId && prop.TaskId.HasValue))
                            {
                                proposals.Add(ToProposalDto(prop, TaskOverallStatus.Draft));
                            }
                        }
                    }

                    ControlPlaneIdeationTokenUsageDto? usageDto = null;
                    if (finalResult?.UsageDelta != null)
                    {
                        var u = finalResult.UsageDelta;
                        usageDto = new ControlPlaneIdeationTokenUsageDto(
                            PromptTokens: u.InputTokens,
                            CompletionTokens: u.OutputTokens,
                            TotalTokens: u.InputTokens + u.OutputTokens,
                            CachedInputTokens: u.CachedInputTokens);
                    }

                    return new ControlPlaneIdeationJsonTurnOutcome(
                        StatusCodes.Status200OK,
                        new ControlPlaneIdeationTurnResponse(
                            Status: ControlPlaneRunStatuses.IdeationCompleted,
                            SessionId: sessionId,
                            AssistantMessage: Redact(assistantMessage),
                            ToolCalls: toolCalls.Values.ToList(),
                            Proposals: proposals,
                            TokenUsage: usageDto,
                            IsCancelled: finalResult?.IsCancelled ?? false),
                        ErrorPayload: null);

                case IdeationStreamUpdateKind.Error:
                    return new ControlPlaneIdeationJsonTurnOutcome(
                        StatusCodes.Status500InternalServerError,
                        Payload: null,
                        ErrorPayload: new ControlPlaneErrorResponse(
                            Redact(update.ErrorMessage ?? "Ideation turn failed."),
                            ControlPlaneErrorCodes.OperationFailed));
            }
        }

        return new ControlPlaneIdeationJsonTurnOutcome(
            StatusCodes.Status500InternalServerError,
            Payload: null,
            ErrorPayload: new ControlPlaneErrorResponse(
                "Ideation stream closed unexpectedly before completion.",
                ControlPlaneErrorCodes.OperationFailed));
    }

    public async Task StreamMessageAsync(
        int sessionId,
        ControlPlaneSendIdeationMessageRequest request,
        HttpResponse response,
        CancellationToken abortCancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);

        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            throw new ArgumentException("Field 'prompt' is required and cannot be blank.", nameof(request));
        }

        var conv = await RequireIdeationConversationAsync(sessionId, abortCancellationToken).ConfigureAwait(false);
        var workspaceId = conv.WorkspaceId!.Value;
        var sendRequest = BuildSendRequest(conv, workspaceId, request);

        var channel = Channel.CreateUnbounded<IdeationStreamUpdate>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        // CRITICAL: subscribe BEFORE calling StartTurnAsync so fast/synchronous updates are never lost.
        using var subscription = _coordinator.Subscribe(sessionId, update => channel.Writer.TryWrite(update));

        bool started;
        started = await _coordinator.StartTurnAsync(sendRequest, abortCancellationToken).ConfigureAwait(false);

        if (!started)
        {
            throw new IdeationTurnInProgressException(
                sessionId,
                $"Ideation session #{sessionId} already has an active turn in progress.");
        }

        // Streaming begins only after StartTurnAsync succeeds so 400/404/409 return normal JSON envelopes.
        SseStreamWriter.ConfigureHeaders(response);

        var thinkingBuffer = new StreamingSecretRedactorBuffer(_secretRedactor);
        var messageBuffer = new StreamingSecretRedactorBuffer(_secretRedactor);
        var sawTerminal = false;
        var waitingForQuestion = false;

        async Task FlushDeltaBuffersAsync()
        {
            var flushedThinking = thinkingBuffer.Flush();
            if (flushedThinking.Length > 0)
            {
                await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Reasoning, new
                {
                    sessionId,
                    text = flushedThinking
                }, abortCancellationToken).ConfigureAwait(false);
            }

            var flushedMessage = messageBuffer.Flush();
            if (flushedMessage.Length > 0)
            {
                await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Delta, new
                {
                    sessionId,
                    text = flushedMessage
                }, abortCancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            while (!abortCancellationToken.IsCancellationRequested && !sawTerminal)
            {
                var waitTask = channel.Reader.WaitToReadAsync(abortCancellationToken).AsTask();
                var delayTask = Task.Delay(SseStreamWriter.DefaultHeartbeatInterval, abortCancellationToken);
                var completed = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);

                if (completed == delayTask)
                {
                    abortCancellationToken.ThrowIfCancellationRequested();
                    await SseStreamWriter.WriteKeepaliveAsync(response, abortCancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!await waitTask.ConfigureAwait(false))
                {
                    break;
                }

                while (channel.Reader.TryRead(out var update) && !sawTerminal)
                {
                    switch (update.Kind)
                    {
                        case IdeationStreamUpdateKind.ThinkingDelta when !string.IsNullOrEmpty(update.TextDelta):
                            waitingForQuestion = false;
                            var emittedThinking = thinkingBuffer.Append(update.TextDelta);
                            if (emittedThinking.Length > 0)
                            {
                                await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Reasoning, new
                                {
                                    sessionId,
                                    text = emittedThinking
                                }, abortCancellationToken).ConfigureAwait(false);
                            }
                            break;

                        case IdeationStreamUpdateKind.MessageDelta when !string.IsNullOrEmpty(update.TextDelta):
                            waitingForQuestion = false;
                            var emittedDelta = messageBuffer.Append(update.TextDelta);
                            if (emittedDelta.Length > 0)
                            {
                                await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Delta, new
                                {
                                    sessionId,
                                    text = emittedDelta
                                }, abortCancellationToken).ConfigureAwait(false);
                            }
                            break;

                        case IdeationStreamUpdateKind.ToolCallStarted when update.ToolCall != null:
                            waitingForQuestion = false;
                            await FlushDeltaBuffersAsync().ConfigureAwait(false);
                            await SseStreamWriter.WriteEventAsync(
                                response,
                                ControlPlaneSseEventTypes.ToolStart,
                                ToToolCallDto(update.ToolCall),
                                abortCancellationToken).ConfigureAwait(false);
                            break;

                        case IdeationStreamUpdateKind.ToolCallCompleted when update.ToolCall != null:
                            waitingForQuestion = false;
                            await FlushDeltaBuffersAsync().ConfigureAwait(false);
                            await SseStreamWriter.WriteEventAsync(
                                response,
                                ControlPlaneSseEventTypes.ToolResult,
                                ToToolCallDto(update.ToolCall),
                                abortCancellationToken).ConfigureAwait(false);
                            break;

                        case IdeationStreamUpdateKind.ProposalDiscovered when update.Proposal != null:
                            waitingForQuestion = false;
                            await FlushDeltaBuffersAsync().ConfigureAwait(false);
                            await SseStreamWriter.WriteEventAsync(
                                response,
                                ControlPlaneSseEventTypes.ProposalCreated,
                                ToProposalDto(update.Proposal, TaskOverallStatus.Draft),
                                abortCancellationToken).ConfigureAwait(false);
                            break;

                        case IdeationStreamUpdateKind.QuestionAsked:
                            await FlushDeltaBuffersAsync().ConfigureAwait(false);
                            if (!update.QuestionGroupId.HasValue || update.QuestionGroupId.Value == Guid.Empty)
                            {
                                await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Error, new
                                {
                                    sessionId,
                                    code = ControlPlaneErrorCodes.OperationFailed,
                                    error = $"Ideation session #{sessionId} raised QuestionAsked without a valid questionGroupId."
                                }, abortCancellationToken).ConfigureAwait(false);
                                sawTerminal = true;
                                break;
                            }
                            var questions = MapLiveQuestions(update.Questions, update.Question);
                            waitingForQuestion = true;
                            await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Question, new
                            {
                                sessionId,
                                questionGroupId = update.QuestionGroupId.Value,
                                questions
                            }, abortCancellationToken).ConfigureAwait(false);
                            break;

                        case IdeationStreamUpdateKind.Completed:
                            await FlushDeltaBuffersAsync().ConfigureAwait(false);
                            var usage = update.FinalResult?.UsageDelta;
                            await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Completed, new
                            {
                                sessionId,
                                status = ControlPlaneRunStatuses.IdeationCompleted,
                                assistantMessage = Redact(update.FinalResult?.AssistantMessage ?? string.Empty),
                                isCancelled = update.FinalResult?.IsCancelled ?? false,
                                tokenUsage = usage == null ? null : new ControlPlaneIdeationTokenUsageDto(
                                    usage.InputTokens,
                                    usage.OutputTokens,
                                    usage.InputTokens + usage.OutputTokens,
                                    usage.CachedInputTokens)
                            }, abortCancellationToken).ConfigureAwait(false);
                            sawTerminal = true;
                            break;

                        case IdeationStreamUpdateKind.Error:
                            await FlushDeltaBuffersAsync().ConfigureAwait(false);
                            await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Error, new
                            {
                                sessionId,
                                code = ControlPlaneErrorCodes.OperationFailed,
                                error = Redact(update.ErrorMessage ?? "Ideation turn failed.")
                            }, abortCancellationToken).ConfigureAwait(false);
                            sawTerminal = true;
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (abortCancellationToken.IsCancellationRequested && !sawTerminal)
        {
            // Asymmetric cancellation: aborting an active ideation SSE stream cancels the turn,
            // EXCEPT when paused on QuestionAsked so external/headless clients can answer later via /answer.
            if (!waitingForQuestion)
            {
                await CancelTurnOnDisconnectAsync(sessionId).ConfigureAwait(false);
            }
            return;
        }

        if (!sawTerminal && !waitingForQuestion && abortCancellationToken.IsCancellationRequested)
        {
            await CancelTurnOnDisconnectAsync(sessionId).ConfigureAwait(false);
        }
    }

    public async Task<ControlPlaneAnswerQuestionResponse> AnswerQuestionsAsync(
        int sessionId,
        Guid questionGroupId,
        ControlPlaneAnswerQuestionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        _ = await RequireIdeationConversationAsync(sessionId, cancellationToken).ConfigureAwait(false);

        if (request.Answers == null || request.Answers.Count == 0)
        {
            throw new ArgumentException("Field 'answers' must contain at least one answer entry.", nameof(request));
        }

        var (formatted, metadataJson) = IdeationPresentationHelper.FormatSubmission(request.Answers, questions: null);
        var effectiveFormatted = !string.IsNullOrWhiteSpace(request.FormattedAnswer)
            ? request.FormattedAnswer
            : formatted;

        var accepted = await _coordinator.SubmitQuestionAnswersAsync(
            sessionId,
            questionGroupId,
            request.Answers,
            effectiveFormatted,
            metadataJson,
            cancellationToken).ConfigureAwait(false);

        if (!accepted)
        {
            throw new InvalidOperationException(
                $"Ideation session #{sessionId} is not awaiting answers for question group '{questionGroupId}'.");
        }

        return new ControlPlaneAnswerQuestionResponse(sessionId, questionGroupId, Accepted: true);
    }

    public async Task<ControlPlaneCancelIdeationTurnResponse> CancelTurnAsync(
        int sessionId,
        CancellationToken cancellationToken)
    {
        _ = await RequireIdeationConversationAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await _coordinator.CancelActiveTurnAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return new ControlPlaneCancelIdeationTurnResponse(sessionId, Cancelled: true);
    }

    public async Task<ControlPlaneAcceptProposalResponse> AcceptProposalAsync(
        int sessionId,
        int proposalId,
        ControlPlaneAcceptProposalRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var conv = await RequireIdeationConversationAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var workspaceId = conv.WorkspaceId!.Value;
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var task = await _taskRepository.GetByIdAsync(proposalId, cancellationToken).ConfigureAwait(false);
        if (task == null || task.WorkspaceId != workspaceId)
        {
            throw new IdeationProposalNotFoundException(proposalId);
        }

        if (task.Status != TaskOverallStatus.Draft || task.HasExecutionRun)
        {
            throw new IdeationProposalConflictException(
                proposalId,
                $"Proposal #{proposalId} cannot be accepted because its status is '{task.Status}' (HasExecutionRun={task.HasExecutionRun}).");
        }

        var depIds = await _taskRepository.GetDependenciesAsync(task.Id, cancellationToken).ConfigureAwait(false);
        var vm = BuildProposalViewModel(task, depIds, request);

        try
        {
            var outcome = request.Promote
                ? await _proposalService.ApproveAndQueueProposalAsync(workspace, vm, cancellationToken).ConfigureAwait(false)
                : await _proposalService.KeepProposalAsSuggestionAsync(workspace, vm, cancellationToken).ConfigureAwait(false);

            return new ControlPlaneAcceptProposalResponse(
                SessionId: sessionId,
                ProposalId: proposalId,
                TaskId: outcome.CreatedTask.Id,
                Status: outcome.CreatedTask.Status.ToString(),
                WasScheduled: outcome.WasScheduled,
                MarkdownSyncWarning: outcome.MarkdownSyncWarning == null ? null : Redact(outcome.MarkdownSyncWarning));
        }
        catch (TaskCannotBeModifiedException ex)
        {
            throw new IdeationProposalConflictException(proposalId, ex.Message);
        }
    }

    public async Task<ControlPlaneRejectProposalResponse> RejectProposalAsync(
        int sessionId,
        int proposalId,
        CancellationToken cancellationToken)
    {
        var conv = await RequireIdeationConversationAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var workspaceId = conv.WorkspaceId!.Value;
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var task = await _taskRepository.GetByIdAsync(proposalId, cancellationToken).ConfigureAwait(false);
        if (task == null || task.WorkspaceId != workspaceId)
        {
            throw new IdeationProposalNotFoundException(proposalId);
        }

        if (task.Status != TaskOverallStatus.Draft || task.HasExecutionRun)
        {
            throw new IdeationProposalConflictException(
                proposalId,
                $"Proposal #{proposalId} cannot be rejected because its status is '{task.Status}' (HasExecutionRun={task.HasExecutionRun}).");
        }

        var vm = new IdeationProposalViewModel
        {
            CreatedTaskId = task.Id,
            Title = task.Title,
            Description = task.Description,
            PersistedStatus = task.Status
        };

        try
        {
            await _proposalService.PurgeDraftProposalAsync(workspace, vm, cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCannotBeModifiedException ex)
        {
            throw new IdeationProposalConflictException(proposalId, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            throw new IdeationProposalConflictException(proposalId, ex.Message);
        }

        return new ControlPlaneRejectProposalResponse(sessionId, proposalId, Deleted: true);
    }

    private async Task<Conversation> RequireIdeationConversationAsync(int sessionId, CancellationToken cancellationToken)
    {
        if (sessionId <= 0)
        {
            throw new ConversationNotFoundException(sessionId, $"Ideation session #{sessionId} was not found.");
        }

        var conv = await _taskRepository.GetConversationWithTurnsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (conv == null || conv.ConversationType != ConversationType.Ideation || !conv.WorkspaceId.HasValue)
        {
            throw new ConversationNotFoundException(sessionId, $"Ideation session #{sessionId} was not found.");
        }

        return conv;
    }

    private async Task<ControlPlaneIdeationSessionDetailResponse> BuildSessionDetailAsync(
        Conversation conv,
        int workspaceId,
        string? seedPrompt,
        CancellationToken cancellationToken)
    {
        var fullConv = conv.Turns != null && conv.Turns.Count > 0
            ? conv
            : (await _taskRepository.GetConversationWithTurnsAsync(conv.Id, cancellationToken).ConfigureAwait(false) ?? conv);

        var workspaceTasks = await _taskRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        var tasksById = workspaceTasks.ToDictionary(t => t.Id);

        var projected = IdeationTurnRehydrationMapper.ProjectConversation(
            fullConv,
            workspaceAttachments: null,
            workspaceTasks,
            maxTurnIndexInclusive: null,
            _logger);

        var messages = projected.Messages
            .Select(m => new ControlPlaneIdeationMessageDto(
                Role: m.Role,
                Content: Redact(m.GetEffectiveHistoryContent()),
                Thinking: string.IsNullOrWhiteSpace(m.ThinkingTrace) ? null : Redact(m.ThinkingTrace),
                Timestamp: ToUtcOffset(m.Timestamp ?? fullConv.StartedAt),
                ToolCalls: m.ToolCalls?.Select(ToToolCallDto).ToList()))
            .ToList();

        var toolCalls = projected.Messages
            .SelectMany(m => m.ToolCalls ?? [])
            .Select(ToToolCallDto)
            .ToList();

        var proposals = new List<ControlPlaneIdeationProposalDto>();
        var seenTaskIds = new HashSet<int>();
        foreach (var p in projected.Proposals)
        {
            if (p.TaskId.HasValue && p.TaskId.Value > 0 && seenTaskIds.Add(p.TaskId.Value))
            {
                var status = tasksById.TryGetValue(p.TaskId.Value, out var task)
                    ? task.Status
                    : TaskOverallStatus.Draft;
                proposals.Add(ToProposalDto(p, status));
            }
            else if (!p.TaskId.HasValue)
            {
                proposals.Add(ToProposalDto(p, TaskOverallStatus.Draft));
            }
        }

        var pendingQuestions = new List<ControlPlaneIdeationPendingQuestionDto>();
        var inFlight = _coordinator.GetInFlightSnapshot(fullConv.Id);
        if (inFlight != null)
        {
            var projectedLive = IdeationTurnRehydrationMapper.ProjectInFlightSnapshot(inFlight);
            foreach (var part in projectedLive.Parts.OfType<QuestionContentPart>())
            {
                if (!part.IsAnswered && part.PendingQuestions is { Count: > 0 })
                {
                    pendingQuestions.Add(new ControlPlaneIdeationPendingQuestionDto(
                        part.GroupId,
                        MapLiveQuestions(part.PendingQuestions, singleQuestion: null)));
                }
            }

            if (inFlight.DiscoveredProposals != null)
            {
                foreach (var liveProp in inFlight.DiscoveredProposals)
                {
                    if (liveProp.TaskId is > 0 && seenTaskIds.Add(liveProp.TaskId.Value))
                    {
                        var status = tasksById.TryGetValue(liveProp.TaskId.Value, out var task)
                            ? task.Status
                            : TaskOverallStatus.Draft;
                        proposals.Add(ToProposalDto(liveProp, status));
                    }
                }
            }
        }

        var latestTurn = fullConv.Turns?
            .Select(t => (DateTime?)t.Timestamp)
            .Max();
        var updatedAt = latestTurn ?? fullConv.StartedAt;
        var modelOverride = !string.IsNullOrWhiteSpace(inFlight?.Options?.ModelOverride)
            ? inFlight.Options.ModelOverride
            : fullConv.ModelName;

        return new ControlPlaneIdeationSessionDetailResponse(
            SessionId: fullConv.Id,
            WorkspaceId: workspaceId,
            Title: Redact(fullConv.Title ?? "Ideation Session"),
            TaskId: fullConv.TaskId,
            ModelOverride: modelOverride == null ? null : Redact(modelOverride),
            HasActiveTurn: _coordinator.IsConversationGenerating(fullConv.Id),
            UpdatedAt: ToUtcOffset(updatedAt),
            Messages: messages,
            ToolCalls: toolCalls,
            Proposals: proposals,
            PendingQuestions: pendingQuestions,
            SeedPrompt: seedPrompt == null ? null : Redact(seedPrompt));
    }

    private IdeationSendRequest BuildSendRequest(
        Conversation conv,
        int workspaceId,
        ControlPlaneSendIdeationMessageRequest request)
    {
        var inFlight = _coordinator.GetInFlightSnapshot(conv.Id);
        IdeationSessionOptions? options = null;
        if (!string.IsNullOrWhiteSpace(request.ModelOverride))
        {
            options = new IdeationSessionOptions(ModelOverride: request.ModelOverride.Trim());
        }
        else if (inFlight?.Options != null)
        {
            options = inFlight.Options;
        }
        else if (!string.IsNullOrWhiteSpace(conv.ModelName))
        {
            options = new IdeationSessionOptions(ModelOverride: conv.ModelName);
        }

        return new IdeationSendRequest(workspaceId, conv.Id, request.Prompt!, options);
    }

    private async Task CancelTurnOnDisconnectAsync(int sessionId)
    {
        try
        {
            await _coordinator.CancelActiveTurnAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cancel active turn for ideation session #{SessionId} after SSE disconnect.", sessionId);
        }
    }

    private static IdeationProposalViewModel BuildProposalViewModel(
        ForgeTask task,
        IReadOnlyList<int> depIds,
        ControlPlaneAcceptProposalRequest request)
    {
        var difficulty = task.Difficulty;
        if (!string.IsNullOrWhiteSpace(request.Difficulty) &&
            Enum.TryParse<TaskDifficulty>(request.Difficulty.Trim(), ignoreCase: true, out var parsedDiff) &&
            Enum.IsDefined(parsedDiff))
        {
            difficulty = parsedDiff;
        }

        var mergeMode = task.MergeMode;
        if (!string.IsNullOrWhiteSpace(request.MergeMode) &&
            Enum.TryParse<MergeMode>(request.MergeMode.Trim(), ignoreCase: true, out var parsedMerge) &&
            Enum.IsDefined(parsedMerge))
        {
            mergeMode = parsedMerge;
        }

        return new IdeationProposalViewModel
        {
            CreatedTaskId = task.Id,
            Title = string.IsNullOrWhiteSpace(request.Title) ? task.Title : request.Title.Trim(),
            Description = request.Description ?? task.Description,
            Priority = request.Priority ?? task.Priority,
            Difficulty = difficulty,
            MergeMode = mergeMode,
            SelectedDependencyIds = depIds.ToList(),
            SelectedAttachmentIds = task.AttachmentLinks?.Select(a => a.TaskAttachmentId).ToList() ?? [],
            PersistedStatus = task.Status
        };
    }

    private IReadOnlyList<ControlPlaneIdeationQuestionItemDto> MapLiveQuestions(
        IReadOnlyList<IdeationQuestion>? questions,
        IdeationQuestion? singleQuestion)
    {
        var list = questions is { Count: > 0 }
            ? questions
            : (singleQuestion != null ? [singleQuestion] : Array.Empty<IdeationQuestion>());

        return list.Select((q, idx) => new ControlPlaneIdeationQuestionItemDto(
            Index: idx,
            Prompt: Redact(q.Prompt),
            Rationale: string.IsNullOrWhiteSpace(q.Rationale) ? null : Redact(q.Rationale),
            Options: (q.Options ?? []).Select(Redact).ToList())).ToList();
    }

    private ControlPlaneIdeationToolCallDto ToToolCallDto(IdeationToolCallInfo tc) => new(
        ToolCallId: tc.ToolCallId ?? string.Empty,
        ToolName: Redact(tc.ToolName),
        Arguments: Redact(tc.Arguments),
        Result: tc.Result == null ? null : Redact(tc.Result),
        IsError: tc.IsError,
        DurationMs: tc.DurationMs);

    private ControlPlaneIdeationToolCallDto ToToolCallDto(IdeationToolCallViewModel tc) => new(
        ToolCallId: tc.ToolCallId ?? string.Empty,
        ToolName: Redact(tc.ToolName),
        Arguments: Redact(tc.Arguments),
        Result: tc.Result == null ? null : Redact(tc.Result),
        IsError: tc.IsError,
        DurationMs: tc.DurationMs);

    private ControlPlaneIdeationProposalDto ToProposalDto(IdeationProposal p, TaskOverallStatus status) => new(
        ProposalId: p.TaskId,
        Title: Redact(p.Title),
        Description: Redact(p.Description),
        Priority: p.Priority,
        Difficulty: p.Difficulty,
        Status: status.ToString(),
        DependsOnIds: p.DependsOnIds);

    private string Redact(string? value) =>
        value == null ? string.Empty : (_secretRedactor.Redact(value) ?? string.Empty);

    private static DateTimeOffset ToUtcOffset(DateTime dt) =>
        new(DateTime.SpecifyKind(dt, DateTimeKind.Utc));

    private static string GetToolKey(IdeationToolCallInfo tc) =>
        !string.IsNullOrEmpty(tc.ToolCallId) ? tc.ToolCallId : $"{tc.ToolName}:{tc.Arguments.GetHashCode()}";
}
