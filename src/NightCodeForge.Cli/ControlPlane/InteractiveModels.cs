using System.Text.Json.Serialization;

namespace NightCodeForge.Cli.ControlPlane;

// ---- Triage DTOs ----

public sealed record StartTriageRequestDto(
    string ReportMarkdown,
    string? Title,
    string? BaseBranch,
    string? Origin,
    string? ExternalSource,
    string? ExternalReferenceId);

public sealed record StartTriageResponseDto(
    int RunId,
    int WorkspaceId,
    string Title,
    string Status,
    string StatusUrl,
    string StreamUrl);

public sealed record TriageRunStatusDto(
    int RunId,
    int WorkspaceId,
    string Title,
    string BaseBranch,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<int> CreatedTaskIds,
    IReadOnlyList<int> ModifiedTaskIds,
    IReadOnlyList<int> RemovedTaskIds,
    string? Summary,
    string? Error);

// ---- Ideation DTOs ----

public sealed record IdeationSessionSummaryDto(
    int SessionId,
    int WorkspaceId,
    string Title,
    int? TaskId,
    string? ModelOverride,
    bool HasActiveTurn,
    int ProposalCount,
    DateTimeOffset UpdatedAt);

public sealed record IdeationSessionsResponseDto(
    int WorkspaceId,
    IReadOnlyList<IdeationSessionSummaryDto> Sessions);

public sealed record CreateIdeationSessionRequestDto(
    string? Title,
    int? TaskId,
    string? ModelOverride);

public sealed record IdeationToolCallDto(
    string ToolCallId,
    string ToolName,
    string Arguments,
    string? Result,
    bool IsError,
    long DurationMs);

public sealed record IdeationMessageDto(
    string Role,
    string Content,
    string? Thinking,
    DateTimeOffset Timestamp,
    IReadOnlyList<IdeationToolCallDto>? ToolCalls);

public sealed record IdeationProposalDto(
    int? ProposalId,
    string Title,
    string Description,
    int Priority,
    string? Difficulty,
    string Status,
    IReadOnlyList<int>? DependsOnIds);

public sealed record IdeationQuestionItemDto(
    int Index,
    string Prompt,
    string? Rationale,
    IReadOnlyList<string> Options);

public sealed record IdeationPendingQuestionDto(
    Guid QuestionGroupId,
    IReadOnlyList<IdeationQuestionItemDto> Questions);

public sealed record IdeationTokenUsageDto(
    int PromptTokens,
    int CompletionTokens,
    int TotalTokens,
    int CachedInputTokens);

public sealed record IdeationSessionDetailDto(
    int SessionId,
    int WorkspaceId,
    string Title,
    int? TaskId,
    string? ModelOverride,
    bool HasActiveTurn,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<IdeationMessageDto> Messages,
    IReadOnlyList<IdeationToolCallDto> ToolCalls,
    IReadOnlyList<IdeationProposalDto> Proposals,
    IReadOnlyList<IdeationPendingQuestionDto> PendingQuestions,
    string? SeedPrompt);

public sealed record DeleteIdeationSessionResponseDto(
    int SessionId,
    bool Deleted);

public sealed record SendIdeationMessageRequestDto(
    string Prompt,
    string? ModelOverride);

public sealed record IdeationTurnResponseDto(
    string Status,
    int SessionId,
    string? AssistantMessage,
    IReadOnlyList<IdeationToolCallDto>? ToolCalls,
    IReadOnlyList<IdeationProposalDto>? Proposals,
    Guid? QuestionGroupId,
    IReadOnlyList<IdeationQuestionItemDto>? Questions,
    IdeationTokenUsageDto? TokenUsage,
    bool IsCancelled);

public sealed record AnswerQuestionRequestDto(
    Dictionary<int, string> Answers,
    string? FormattedAnswer);

public sealed record AnswerQuestionResponseDto(
    int SessionId,
    Guid QuestionGroupId,
    bool Accepted);

public sealed record CancelIdeationTurnResponseDto(
    int SessionId,
    bool Cancelled);

public sealed record AcceptProposalRequestDto(
    bool Promote,
    string? Title,
    string? Description,
    int? Priority,
    string? Difficulty,
    string? MergeMode);

public sealed record AcceptProposalResponseDto(
    int SessionId,
    int ProposalId,
    int TaskId,
    string Status,
    bool WasScheduled,
    string? MarkdownSyncWarning);

public sealed record RejectProposalResponseDto(
    int SessionId,
    int ProposalId,
    bool Deleted);

// ---- SSE Payload Helpers ----

public sealed record SseDeltaPayloadDto(
    string? Text,
    int? RunId,
    int? SessionId);

public sealed record SseToolPayloadDto(
    string? ToolCallId,
    string? ToolName,
    string? Arguments,
    string? Result,
    string? Content,
    bool? IsError,
    long? DurationMs);

public sealed record SseQuestionPayloadDto(
    int? SessionId,
    Guid QuestionGroupId,
    IReadOnlyList<IdeationQuestionItemDto>? Questions);

public sealed record SseErrorPayloadDto(
    int? RunId,
    int? SessionId,
    string? Status,
    string? Code,
    string? Error);

public sealed record SseCompletedPayloadDto(
    int? RunId,
    int? SessionId,
    string? Status,
    string? Summary,
    string? AssistantMessage,
    IReadOnlyList<int>? CreatedTaskIds,
    IReadOnlyList<int>? ModifiedTaskIds,
    IReadOnlyList<int>? RemovedTaskIds,
    IdeationTokenUsageDto? TokenUsage,
    bool? IsCancelled);
