namespace NightCodeForge.Web.Services;

/// <summary>
/// Categorizes which rich presentation view <c>ToolCallCard</c> renders for an invocation.
/// </summary>
public enum ToolCallPreviewKind
{
    Edit,
    Write,
    Read,
    ImageRead,
    Bash,
    WebSearch,
    Ask,
    ProposeTasks,
    RequestChanges,
    SkillMarkdown,
    SkillScript,
    BacklogMutation,
    GenericJson
}

/// <summary>
/// Line change classification inside a unified <c>edit</c> mini-diff.
/// </summary>
public enum ToolDiffLineKind
{
    Unchanged,
    Inserted,
    Deleted
}

/// <summary>
/// Single rendered line inside a syntax-highlighted unified mini-diff.
/// </summary>
public sealed record ToolDiffLine(
    ToolDiffLineKind Kind,
    int? OldLineNumber,
    int? NewLineNumber,
    string Text,
    string HighlightedHtml);

/// <summary>
/// One edit chunk inside an <c>edit</c> tool call (single edit or entry of <c>edits</c> array).
/// </summary>
public sealed record ToolEditChunkViewModel(
    int Index,
    bool ReplaceAll,
    int AddedCount,
    int RemovedCount,
    IReadOnlyList<ToolDiffLine> DiffLines);

/// <summary>
/// Rich preview model for canonical <c>edit</c> calls.
/// </summary>
public sealed record ToolEditPreviewModel(
    string FilePath,
    string? FileViewerUrl,
    bool ReplaceAll,
    int AddedCount,
    int RemovedCount,
    IReadOnlyList<ToolEditChunkViewModel> Chunks,
    string? ResultSummary,
    string? ErrorMessage,
    string? PreviewTruncationNote = null);

/// <summary>
/// Rich preview model for canonical <c>write</c> calls.
/// </summary>
public sealed record ToolWritePreviewModel(
    string FilePath,
    string? FileViewerUrl,
    int LineCount,
    long? ByteCount,
    string LanguageLabel,
    IReadOnlyList<string> HighlightedLines,
    string RawContent,
    string? ResultSummary,
    string? ErrorMessage,
    string? PreviewTruncationNote = null);

/// <summary>
/// Single prefix-stripped, syntax-highlighted line in a text <c>read</c> output.
/// </summary>
public sealed record ToolReadLine(
    int LineNumber,
    string Text,
    string HighlightedHtml);

/// <summary>
/// Rich preview model for text <c>read</c> calls.
/// </summary>
public sealed record ToolReadPreviewModel(
    string FilePath,
    string? FileViewerUrl,
    int? StartLine,
    int? EndLine,
    string? LineRangeLabel,
    string LanguageLabel,
    IReadOnlyList<ToolReadLine> Lines,
    string? TruncationFooter,
    string? ErrorMessage);

/// <summary>
/// Rich preview model for image <c>read</c> calls whose result contains normalized image metadata text.
/// </summary>
public sealed record ToolImageReadPreviewModel(
    string FilePath,
    string? FileViewerUrl,
    int? WidthPx,
    int? HeightPx,
    string? MediaType,
    int? EstimatedTokens,
    string? StatusMessage,
    string? ErrorMessage);

/// <summary>
/// Rich preview model for canonical <c>bash</c> calls.
/// </summary>
public sealed record ToolBashPreviewModel(
    string Command,
    string? WorkingDirectory,
    int? TimeoutSeconds,
    int? ExitCode,
    bool IsTimeout,
    bool IsReadOnlyViolation,
    string? Stdout,
    string? Stderr,
    string? FooterNote,
    string? ErrorMessage);

/// <summary>
/// Structured clickable result entry parsed from <c>web_search</c> plain-text output.
/// </summary>
public sealed record ToolWebSearchResultItem(
    int Index,
    string Title,
    string Url,
    bool IsSafeLink,
    string? Snippet,
    string? FullContentNote);

/// <summary>
/// Rich preview model for canonical <c>web_search</c> calls.
/// </summary>
public sealed record ToolWebSearchPreviewModel(
    string Query,
    int? ReportedCount,
    IReadOnlyList<ToolWebSearchResultItem> Items,
    string? FooterNote,
    string? EmptyOrErrorMessage);

/// <summary>
/// Concise preview item for an <c>ask</c> question rendered inside <c>ToolCallCard</c>.
/// </summary>
public sealed record ToolAskQuestionPreview(
    int Index,
    string PromptMarkdown,
    string? RationaleMarkdown,
    IReadOnlyList<string> Options);

/// <summary>
/// Rich preview model for canonical <c>ask</c> calls rendered through <c>ToolCallCard</c> (errors and Transcripts).
/// </summary>
public sealed record ToolAskPreviewModel(
    IReadOnlyList<ToolAskQuestionPreview> Questions,
    string? AnswerText,
    string? ErrorMessage);

/// <summary>
/// Structured proposed task item extracted from <c>propose_tasks</c> arguments and enriched with JSON results.
/// </summary>
public sealed record ToolProposedTaskItem(
    int? CreatedTaskId,
    string Title,
    int Priority,
    string PriorityLabel,
    string? Difficulty,
    IReadOnlyList<int> DependsOnIds,
    IReadOnlyList<string> DependsOnTitles,
    IReadOnlyList<int> AttachmentIds,
    string? DescriptionMarkdown);

/// <summary>
/// Rich preview model for canonical <c>propose_tasks</c> calls.
/// </summary>
public sealed record ToolProposeTasksPreviewModel(
    IReadOnlyList<ToolProposedTaskItem> Tasks,
    string? ErrorMessage);

/// <summary>
/// Rich preview model for canonical <c>request_changes</c> review-verdict calls.
/// </summary>
public sealed record ToolRequestChangesPreviewModel(
    string? Reason,
    string FeedbackMarkdown,
    string? ErrorMessage);

/// <summary>
/// Rich preview model for <c>load_skill</c> and <c>read_skill_resource</c> calls.
/// </summary>
public sealed record ToolSkillMarkdownPreviewModel(
    string Label,
    string? FrontmatterText,
    string BodyMarkdown,
    bool IsMarkdownBody,
    IReadOnlyList<string> HighlightedCodeLines,
    string? ErrorMessage,
    string? PreviewTruncationNote = null);

/// <summary>
/// Rich preview model for defensive <c>run_skill_script</c> calls.
/// </summary>
public sealed record ToolSkillScriptPreviewModel(
    string? SkillName,
    string? ScriptName,
    string? Command,
    string? Stdout,
    string? Stderr,
    int? ExitCode,
    bool IsTimeout,
    bool IsReadOnlyViolation,
    string? ErrorMessage);

/// <summary>
/// Pretty-printed JSON fallback preview model for unknown, ACP, or MCP tool calls.
/// </summary>
public sealed record ToolGenericJsonPreviewModel(
    string? FormattedArguments,
    string? FormattedResult);

/// <summary>
/// Complete presentation view model consumed by <c>ToolCallCard.razor</c>.
/// </summary>
public sealed record ToolCallPresentationModel(
    string DisplayToolName,
    string? CanonicalToolName,
    string Icon,
    string HeaderSummary,
    string? HeaderSecondaryBadge,
    bool HeaderSecondaryBadgeIsError,
    bool HeaderSecondaryBadgeIsSuccess,
    ToolCallPreviewKind PreviewKind,
    bool IsError,
    bool IsRunning,
    bool IsMalformedOrPartialArgs,
    string? RawArguments,
    string? RawResult,
    BacklogMutationCard? BacklogCard = null,
    ToolEditPreviewModel? Edit = null,
    ToolWritePreviewModel? Write = null,
    ToolReadPreviewModel? Read = null,
    ToolImageReadPreviewModel? ImageRead = null,
    ToolBashPreviewModel? Bash = null,
    ToolWebSearchPreviewModel? WebSearch = null,
    ToolAskPreviewModel? Ask = null,
    ToolProposeTasksPreviewModel? ProposeTasks = null,
    ToolRequestChangesPreviewModel? RequestChanges = null,
    ToolSkillMarkdownPreviewModel? SkillMarkdown = null,
    ToolSkillScriptPreviewModel? SkillScript = null,
    ToolGenericJsonPreviewModel? GenericJson = null);
