using System.Text.Json.Serialization;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Endpoints;

// ---- Shared SSE Constants ----

public static class ControlPlaneSseEventTypes
{
    public const string Started = "started";
    public const string Delta = "delta";
    public const string Reasoning = "reasoning";
    public const string ToolStart = "tool_start";
    public const string ToolResult = "tool_result";
    public const string ProposalCreated = "proposal_created";
    public const string Question = "question";
    public const string Completed = "completed";
    public const string Error = "error";
}

public static class ControlPlaneRunStatuses
{
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
    public const string WaitingForQuestion = "waiting_for_question";
    public const string IdeationCompleted = "completed";
}

// ---- Triage DTOs ----

public sealed record ControlPlaneStartTriageRequest(
    [property: JsonPropertyName("reportMarkdown")] string? ReportMarkdown = null,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("baseBranch")] string? BaseBranch = null,
    [property: JsonPropertyName("origin")] string? Origin = null,
    [property: JsonPropertyName("externalSource")] string? ExternalSource = null,
    [property: JsonPropertyName("externalReferenceId")] string? ExternalReferenceId = null);

public sealed record ControlPlaneStartTriageResponse(
    [property: JsonPropertyName("runId")] int RunId,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("statusUrl")] string StatusUrl,
    [property: JsonPropertyName("streamUrl")] string StreamUrl);

public sealed record ControlPlaneTriageRunStatusResponse(
    [property: JsonPropertyName("runId")] int RunId,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("baseBranch")] string BaseBranch,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("startedAt")] DateTimeOffset StartedAt,
    [property: JsonPropertyName("completedAt")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CompletedAt,
    [property: JsonPropertyName("createdTaskIds")] IReadOnlyList<int> CreatedTaskIds,
    [property: JsonPropertyName("modifiedTaskIds")] IReadOnlyList<int> ModifiedTaskIds,
    [property: JsonPropertyName("removedTaskIds")] IReadOnlyList<int> RemovedTaskIds,
    [property: JsonPropertyName("summary")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary,
    [property: JsonPropertyName("error")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error);

// ---- Ideation Session DTOs ----

public sealed record ControlPlaneIdeationSessionSummaryDto(
    [property: JsonPropertyName("sessionId")] int SessionId,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("taskId")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TaskId,
    [property: JsonPropertyName("modelOverride")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelOverride,
    [property: JsonPropertyName("hasActiveTurn")] bool HasActiveTurn,
    [property: JsonPropertyName("proposalCount")] int ProposalCount,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset UpdatedAt);

public sealed record ControlPlaneIdeationSessionsResponse(
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("sessions")] IReadOnlyList<ControlPlaneIdeationSessionSummaryDto> Sessions);

public sealed record ControlPlaneCreateIdeationSessionRequest(
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("taskId")] int? TaskId = null,
    [property: JsonPropertyName("modelOverride")] string? ModelOverride = null);

public sealed record ControlPlaneIdeationToolCallDto(
    [property: JsonPropertyName("toolCallId")] string ToolCallId,
    [property: JsonPropertyName("toolName")] string ToolName,
    [property: JsonPropertyName("arguments")] string Arguments,
    [property: JsonPropertyName("result")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Result = null,
    [property: JsonPropertyName("isError")] bool IsError = false,
    [property: JsonPropertyName("durationMs")] long DurationMs = 0);

public sealed record ControlPlaneIdeationMessageDto(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("thinking")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Thinking = null,
    [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp = default,
    [property: JsonPropertyName("toolCalls")] IReadOnlyList<ControlPlaneIdeationToolCallDto>? ToolCalls = null);

public sealed record ControlPlaneIdeationProposalDto(
    [property: JsonPropertyName("proposalId")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ProposalId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("difficulty")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Difficulty = null,
    [property: JsonPropertyName("status")] string Status = nameof(TaskOverallStatus.Draft),
    [property: JsonPropertyName("dependsOnIds")] IReadOnlyList<int>? DependsOnIds = null);

public sealed record ControlPlaneIdeationQuestionItemDto(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("rationale")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Rationale,
    [property: JsonPropertyName("options")] IReadOnlyList<string> Options);

public sealed record ControlPlaneIdeationPendingQuestionDto(
    [property: JsonPropertyName("questionGroupId")] Guid QuestionGroupId,
    [property: JsonPropertyName("questions")] IReadOnlyList<ControlPlaneIdeationQuestionItemDto> Questions);

public sealed record ControlPlaneIdeationTokenUsageDto(
    [property: JsonPropertyName("promptTokens")] int PromptTokens,
    [property: JsonPropertyName("completionTokens")] int CompletionTokens,
    [property: JsonPropertyName("totalTokens")] int TotalTokens,
    [property: JsonPropertyName("cachedInputTokens")] int CachedInputTokens = 0);

public sealed record ControlPlaneIdeationSessionDetailResponse(
    [property: JsonPropertyName("sessionId")] int SessionId,
    [property: JsonPropertyName("workspaceId")] int WorkspaceId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("taskId")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TaskId,
    [property: JsonPropertyName("modelOverride")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelOverride,
    [property: JsonPropertyName("hasActiveTurn")] bool HasActiveTurn,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("messages")] IReadOnlyList<ControlPlaneIdeationMessageDto> Messages,
    [property: JsonPropertyName("toolCalls")] IReadOnlyList<ControlPlaneIdeationToolCallDto> ToolCalls,
    [property: JsonPropertyName("proposals")] IReadOnlyList<ControlPlaneIdeationProposalDto> Proposals,
    [property: JsonPropertyName("pendingQuestions")] IReadOnlyList<ControlPlaneIdeationPendingQuestionDto> PendingQuestions,
    [property: JsonPropertyName("seedPrompt")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SeedPrompt = null);

public sealed record ControlPlaneDeleteIdeationSessionResponse(
    [property: JsonPropertyName("sessionId")] int SessionId,
    [property: JsonPropertyName("deleted")] bool Deleted);

// ---- Ideation Turn / Question / Proposal DTOs ----

public sealed record ControlPlaneSendIdeationMessageRequest(
    [property: JsonPropertyName("prompt")] string? Prompt = null,
    [property: JsonPropertyName("modelOverride")] string? ModelOverride = null);

public sealed record ControlPlaneIdeationTurnResponse(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("sessionId")] int SessionId,
    [property: JsonPropertyName("assistantMessage")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssistantMessage = null,
    [property: JsonPropertyName("toolCalls")] IReadOnlyList<ControlPlaneIdeationToolCallDto>? ToolCalls = null,
    [property: JsonPropertyName("proposals")] IReadOnlyList<ControlPlaneIdeationProposalDto>? Proposals = null,
    [property: JsonPropertyName("questionGroupId")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? QuestionGroupId = null,
    [property: JsonPropertyName("questions")] IReadOnlyList<ControlPlaneIdeationQuestionItemDto>? Questions = null,
    [property: JsonPropertyName("tokenUsage")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ControlPlaneIdeationTokenUsageDto? TokenUsage = null,
    [property: JsonPropertyName("isCancelled")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsCancelled = false);

public sealed record ControlPlaneAnswerQuestionRequest(
    [property: JsonPropertyName("answers")] Dictionary<int, string>? Answers = null,
    [property: JsonPropertyName("formattedAnswer")] string? FormattedAnswer = null);

public sealed record ControlPlaneAnswerQuestionResponse(
    [property: JsonPropertyName("sessionId")] int SessionId,
    [property: JsonPropertyName("questionGroupId")] Guid QuestionGroupId,
    [property: JsonPropertyName("accepted")] bool Accepted);

public sealed record ControlPlaneCancelIdeationTurnResponse(
    [property: JsonPropertyName("sessionId")] int SessionId,
    [property: JsonPropertyName("cancelled")] bool Cancelled);

public sealed record ControlPlaneAcceptProposalRequest(
    [property: JsonPropertyName("promote")] bool Promote = false,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("priority")] int? Priority = null,
    [property: JsonPropertyName("difficulty")] string? Difficulty = null,
    [property: JsonPropertyName("mergeMode")] string? MergeMode = null);

public sealed record ControlPlaneAcceptProposalResponse(
    [property: JsonPropertyName("sessionId")] int SessionId,
    [property: JsonPropertyName("proposalId")] int ProposalId,
    [property: JsonPropertyName("taskId")] int TaskId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("wasScheduled")] bool WasScheduled,
    [property: JsonPropertyName("markdownSyncWarning")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MarkdownSyncWarning = null);

public sealed record ControlPlaneRejectProposalResponse(
    [property: JsonPropertyName("sessionId")] int SessionId,
    [property: JsonPropertyName("proposalId")] int ProposalId,
    [property: JsonPropertyName("deleted")] bool Deleted);
