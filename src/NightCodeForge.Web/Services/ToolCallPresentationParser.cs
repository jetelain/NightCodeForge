using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure C# presentation parser transforming raw tool invocations across all 16 canonical tools
/// (plus aliases, ACP, and MCP tools) into typed view models for <c>ToolCallCard</c> and concise
/// tooltips for <c>ToolActivityStrip</c>. Never throws on partial or malformed streaming JSON.
/// </summary>
public static partial class ToolCallPresentationParser
{
    private const int DefaultSummaryMaxLength = 60;
    private const int CompactTooltipMaxLength = 80;
    private const int QuerySummaryMaxLength = 45;
    private const int SingleTaskTitleMaxLength = 40;
    private const int MaxHighlightedCodeLines = 400;
    private const int MaxDiffInputChars = 32_000;
    private const int MaxDiffLinesPerChunk = 400;
    private const double MillisecondsPerSecond = 1000.0;
    private const string DefaultToolDisplayName = "Tool Invocation";
    private const string ImageIcon = "🖼️";
    private const string StderrMarker = "[STDERR]";
    private const string TimeoutMarker = "[TIMEOUT]";
    private const string ReadOnlyViolationMarker = "[READ-ONLY VIOLATION]";
    private const string FrontmatterDelimiter = "---";

    private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true };

    private static readonly string[] PathKeys =
        ["path", "file_path", "filePath", "filepath", "file", "filename", "target_file", "targetFile", "target", "uri", "absolute_path", "relative_path"];

    private static readonly string[] ReadOffsetKeys =
        ["offset", "start_line", "startLine", "line_start", "from_line", "from", "start", "line_offset", "lineOffset"];

    private static readonly string[] ReadEndLineKeys =
        ["end_line", "endLine", "line_end", "lineEnd", "to_line", "toLine", "to", "end"];

    private static readonly string[] ReadLimitKeys =
        ["limit", "max_lines", "maxLines", "line_count", "lineCount", "count", "lines", "num_lines"];

    private static readonly string[] EditChunksKeys =
        ["edits", "replacementChunks", "replacement_chunks", "chunks", "changes", "patches", "modifications", "replacements", "operations", "items"];

    private static readonly string[] EditOldTextKeys =
        ["old_text", "oldText", "old_str", "oldStr", "old_string", "oldString", "search", "target", "find", "original", "target_string", "targetString", "targetContent", "target_content", "from", "old"];

    private static readonly string[] EditNewTextKeys =
        ["new_text", "newText", "new_str", "newStr", "new_string", "newString", "replace", "replacement", "updated", "replacementContent", "replacement_content", "to", "content", "value", "new"];

    private static readonly string[] EditReplaceAllKeys =
        ["replace_all", "replaceAll", "all", "global", "multi", "allowMultiple", "replace_all_occurrences", "replaceAllOccurrences"];

    private static readonly string[] WriteContentKeys =
        ["content", "code", "CodeContent", "code_content", "contents", "text", "body", "data", "file_content", "new_content", "value"];

    private static readonly string[] BashCommandKeys =
        ["command", "CommandLine", "cmd", "command_line", "commandLine", "exec", "script", "bash_command", "shell_command", "input"];

    private static readonly string[] BashWorkDirKeys =
        ["working_directory", "workingDirectory", "cwd", "workdir", "working_dir", "dir", "directory", "folder", "work_dir"];

    private static readonly string[] BashTimeoutSecondsKeys =
        ["timeout", "timeout_sec", "timeout_seconds"];

    private static readonly string[] BashTimeoutMsKeys =
        ["timeout_ms", "wait_ms"];

    private static readonly string[] WebSearchQueryKeys =
        ["query", "Query", "q", "search_query", "searchQuery", "term", "keywords", "text"];

    private static readonly string[] ProposeTasksArrayKeys =
        ["tasks", "proposals", "items", "follow_up_tasks", "task_list", "task"];

    private static readonly string[] ProposalTitleKeys =
        ["title", "name", "task_title", "summary", "header"];

    private static readonly string[] ProposalDescriptionKeys =
        ["description", "desc", "details", "body", "prompt", "specification", "spec", "content"];

    private static readonly string[] ProposalPriorityKeys =
        ["priority", "prio", "order", "rank", "importance"];

    private static readonly string[] ProposalDifficultyKeys =
        ["difficulty", "task_difficulty", "taskDifficulty", "complexity", "tier"];

    private static readonly string[] ProposalDependsOnIdsKeys =
        ["depends_on_ids", "dependsOnIds", "depends_on", "dependsOn", "dependencies", "dependency_ids", "dependencyIds", "prerequisites", "prerequisite_ids", "deps"];

    private static readonly string[] ProposalDependsOnTitlesKeys =
        ["dependsOnTitles", "depends_on_titles"];

    private static readonly string[] ProposalAttachmentIdsKeys =
        ["attachment_ids", "attachmentIds", "AttachmentIds"];

    private static readonly string[] RequestChangesFeedbackKeys =
        ["feedback", "comments", "review_feedback", "review", "message", "details", "issues", "findings", "changes", "critique", "text", "body", "description"];

    private static readonly string[] RequestChangesReasonKeys =
        ["reason", "comment", "summary", "rationale", "cause", "why", "title"];

    private static readonly string[] SkillNameKeys =
        ["skill_name", "name", "skill", "skillName", "id", "skill_id"];

    private static readonly string[] SkillResourcePathKeys =
        ["path", "resource", "resource_path", "resourcePath", "file", "file_path", "filePath", "name"];

    private static readonly string[] SkillScriptNameKeys =
        ["script", "script_name", "scriptName", "path", "name", "file", "command"];

    private static readonly string[] SkillScriptArgsKeys =
        ["args", "arguments", "parameters", "params"];

    private static readonly string[] SkillExplicitCommandKeys =
        ["command", "CommandLine", "cmd", "command_line", "commandLine", "exec", "bash_command", "shell_command"];

    private static readonly string[] AskQuestionsKeys =
        ["questions", "question_items", "questionItems", "items", "prompts", "queries"];

    private static readonly string[] AskPromptKeys =
        ["prompt", "question", "text", "message", "query", "title", "label", "description"];

    private static readonly string[] AskRationaleKeys =
        ["rationale", "reason", "why", "context", "explanation", "header", "category", "section", "topic", "group"];

    private static readonly string[] AskOptionsKeys =
        ["options", "choices", "values", "candidates", "answers", "select_options", "selectOptions", "options_json", "optionsJson"];

    /// <summary>
    /// Resolves a raw, aliased, or namespaced tool name (e.g. <c>mcp:server.edit_file</c>)
    /// to its canonical name in <see cref="CanonicalToolNames"/>, or <c>null</c> for unknown tools.
    /// </summary>
    public static string? ResolveCanonicalToolName(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        var backlog = BacklogMutationCardParser.ResolveBacklogToolName(toolName);
        if (backlog != null)
        {
            return backlog;
        }

        var clean = ChatPresentationHelper.StripToolPrefix(toolName).ToLowerInvariant();
        return clean switch
        {
            CanonicalToolNames.Read or "view_file" or "read_file" or "readfile" or "read_file_content" or "cat" or "get_file_content" or "get_file_contents" or "open_file" or "view_code"
                => CanonicalToolNames.Read,

            CanonicalToolNames.Edit or "replace_file_content" or "replacefilecontent" or "replace_content" or "replacecontent" or "multi_replace_file_content" or "apply_diff" or "edit_file" or "editfile" or "patch_file" or "update_file" or "modify_file" or "str_replace" or "replace_in_file" or "multi_edit"
                => CanonicalToolNames.Edit,

            CanonicalToolNames.Write or "write_file" or "writefile" or "write_to_file" or "create_file" or "new_file" or "save_file" or "overwrite_file"
                => CanonicalToolNames.Write,

            CanonicalToolNames.Bash or "run_command" or "runcommand" or "run_cmd" or "execute" or "execute_command" or "shell" or "terminal" or "cmd" or "powershell" or "exec" or "sh" or "run_bash"
                => CanonicalToolNames.Bash,

            CanonicalToolNames.Ask or "ask_user" or "ask_human" or "ask_human_question" or "askhumanquestion" or "askhuman" or "ask_question" or "ask_questions" or "clarify" or "question" or "prompt_user" or "request_clarification"
                => CanonicalToolNames.Ask,

            CanonicalToolNames.WebSearch or "search_web" or "websearch" or "google" or "internet_search" or "bing_search"
                => CanonicalToolNames.WebSearch,

            CanonicalToolNames.ProposeTasks or "propose_task" or "proposetask" or "propose_single_task" or "create_task" or "create_tasks" or "add_task" or "add_tasks" or "new_task" or "new_tasks" or "proposetasks" or "submit_tasks" or "propose_backlog" or "propose_follow_up" or "follow_up_tasks"
                => CanonicalToolNames.ProposeTasks,

            CanonicalToolNames.RequestChanges or "reject_changes" or "reject_implementation" or "requestchanges" or "rejectimplementation" or "send_back" or "sendback" or "reject_stage" or "loopback" or "request_rework" or "changes_requested" or "fail_review" or "reject_review" or "reject" or "return_to_implementation"
                => CanonicalToolNames.RequestChanges,

            CanonicalToolNames.LoadSkill or "get_skill" or "read_skill" or "use_skill" or "useskill" or "loadskill" or "activate_skill" or "skill"
                => CanonicalToolNames.LoadSkill,

            CanonicalToolNames.ReadSkillResource or "readskillresource" or "get_skill_resource" or "skill_resource"
                => CanonicalToolNames.ReadSkillResource,

            CanonicalToolNames.RunSkillScript or "runskillscript" or "exec_skill_script" or "skill_script"
                => CanonicalToolNames.RunSkillScript,

            _ => null
        };
    }

    /// <summary>
    /// Formats a concise one-line summary for collapsed tool headers and monitoring tooltips.
    /// Shared by <c>ToolCallCard</c> and <c>ToolActivityStrip</c>.
    /// </summary>
    public static string FormatCompactSummary(string? toolName, string? arguments, string? result = null)
    {
        var canonical = ResolveCanonicalToolName(toolName);
        using var argsDoc = TryParseJson(arguments, out _);
        var argsRoot = argsDoc?.RootElement;

        if (canonical == null)
        {
            return ChatPresentationHelper.Truncate(ChatPresentationHelper.GetToolSummary(arguments), CompactTooltipMaxLength);
        }

        if (BacklogMutationCardParser.IsBacklogMutationTool(canonical))
        {
            var card = BacklogMutationCardParser.Parse(toolName, arguments, result, isError: false, isRunning: false);
            return card != null ? card.Heading : string.Empty;
        }

        return canonical switch
        {
            CanonicalToolNames.Read => BuildCompactReadSummary(argsRoot, result),
            CanonicalToolNames.Edit => BuildCompactEditSummary(argsRoot),
            CanonicalToolNames.Write => BuildCompactWriteSummary(argsRoot),
            CanonicalToolNames.Bash => BuildCompactBashSummary(argsRoot, arguments),
            CanonicalToolNames.WebSearch => BuildCompactWebSearchSummary(argsRoot, result),
            CanonicalToolNames.Ask => BuildCompactAskSummary(argsRoot),
            CanonicalToolNames.ProposeTasks => BuildCompactProposeTasksSummary(argsRoot),
            CanonicalToolNames.RequestChanges => BuildCompactRequestChangesSummary(argsRoot),
            CanonicalToolNames.LoadSkill => ReadString(argsRoot, SkillNameKeys) ?? string.Empty,
            CanonicalToolNames.ReadSkillResource => ReadString(argsRoot, SkillResourcePathKeys) ?? ReadString(argsRoot, SkillNameKeys) ?? string.Empty,
            CanonicalToolNames.RunSkillScript => ReadString(argsRoot, SkillScriptNameKeys) ?? string.Empty,
            _ => ChatPresentationHelper.GetToolSummary(arguments)
        };
    }

    /// <summary>
    /// Formats a tooltip string for <c>ToolActivityStrip</c> pills.
    /// </summary>
    public static string FormatActivityTooltip(int taskId, string? toolName, string? arguments)
    {
        var displayName = string.IsNullOrWhiteSpace(toolName) ? DefaultToolDisplayName : toolName.Trim();
        var summary = FormatCompactSummary(toolName, arguments);
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = ChatPresentationHelper.Truncate(arguments, CompactTooltipMaxLength);
        }

        var taskPrefix = taskId > 0 ? $" (Task #{taskId})" : string.Empty;
        return string.IsNullOrWhiteSpace(summary)
            ? $"{displayName}{taskPrefix}"
            : $"{displayName}{taskPrefix}: {summary}";
    }

    /// <summary>
    /// Parses a tool invocation into a rich <see cref="ToolCallPresentationModel"/> without ever throwing.
    /// </summary>
    public static ToolCallPresentationModel Parse(
        string? toolName,
        string? arguments,
        string? result,
        bool isError,
        bool isRunning,
        ISyntaxHighlightingService syntaxHighlighter,
        MarkdownLinkContext? linkContext = null)
    {
        ArgumentNullException.ThrowIfNull(syntaxHighlighter);

        var displayName = string.IsNullOrWhiteSpace(toolName) ? DefaultToolDisplayName : toolName.Trim();
        var canonical = ResolveCanonicalToolName(toolName);
        var icon = ChatPresentationHelper.GetToolIcon(toolName);
        var effectiveError = isError || BacklogMutationCardParser.IsErrorResult(result);

        // Backlog mutation tools delegate directly to BacklogMutationCardParser
        if (canonical != null && BacklogMutationCardParser.IsBacklogMutationTool(canonical))
        {
            var card = BacklogMutationCardParser.Parse(toolName, arguments, result, effectiveError, isRunning);
            if (card != null)
            {
                return new ToolCallPresentationModel(
                    DisplayToolName: displayName,
                    CanonicalToolName: canonical,
                    Icon: card.Icon,
                    HeaderSummary: card.Heading,
                    HeaderSecondaryBadge: null,
                    HeaderSecondaryBadgeIsError: false,
                    HeaderSecondaryBadgeIsSuccess: false,
                    PreviewKind: ToolCallPreviewKind.BacklogMutation,
                    IsError: card.IsError,
                    IsRunning: card.IsRunning,
                    IsMalformedOrPartialArgs: false,
                    RawArguments: arguments,
                    RawResult: result,
                    BacklogCard: card);
            }
        }

        using var argsDoc = TryParseJson(arguments, out var malformedJson);
        var argsRoot = argsDoc?.RootElement;

        // Streaming / malformed JSON arguments degrade gracefully to raw preview.
        // Plain-string bash commands (not starting with '{') are still rendered in the terminal view.
        var isPlainStringBash = canonical is CanonicalToolNames.Bash &&
                                !string.IsNullOrWhiteSpace(arguments) &&
                                !arguments.TrimStart().StartsWith('{');
        if (malformedJson || (canonical is CanonicalToolNames.Bash && !isPlainStringBash && argsDoc == null && !string.IsNullOrWhiteSpace(arguments)))
        {
            return BuildGenericJsonModel(displayName, canonical, icon, arguments, result, effectiveError, isRunning, isMalformedOrPartialArgs: true);
        }

        return canonical switch
        {
            CanonicalToolNames.Edit => BuildEditModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning, syntaxHighlighter, linkContext),
            CanonicalToolNames.Write => BuildWriteModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning, syntaxHighlighter, linkContext),
            CanonicalToolNames.Read => BuildReadModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning, syntaxHighlighter, linkContext),
            CanonicalToolNames.Bash => BuildBashModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning),
            CanonicalToolNames.WebSearch => BuildWebSearchModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning),
            CanonicalToolNames.Ask => BuildAskModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning),
            CanonicalToolNames.ProposeTasks => BuildProposeTasksModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning),
            CanonicalToolNames.RequestChanges => BuildRequestChangesModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning),
            CanonicalToolNames.LoadSkill => BuildLoadSkillModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning),
            CanonicalToolNames.ReadSkillResource => BuildReadSkillResourceModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning, syntaxHighlighter),
            CanonicalToolNames.RunSkillScript => BuildRunSkillScriptModel(displayName, icon, argsRoot, arguments, result, effectiveError, isRunning),
            _ => BuildGenericJsonModel(displayName, canonical, icon, arguments, result, effectiveError, isRunning, isMalformedOrPartialArgs: false)
        };
    }

    private static ToolCallPresentationModel BuildEditModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning,
        ISyntaxHighlightingService syntaxHighlighter,
        MarkdownLinkContext? linkContext)
    {
        var filePath = ReadString(args, PathKeys) ?? string.Empty;
        var topReplaceAll = ReadBool(args, EditReplaceAllKeys) ?? false;
        var chunks = new List<ToolEditChunkViewModel>();
        var differ = new Differ();
        var totalAdded = 0;
        var totalRemoved = 0;
        var anyReplaceAll = topReplaceAll;
        var anyChunkTruncated = false;

        if (args is { ValueKind: JsonValueKind.Object } root)
        {
            if (TryReadArray(root, EditChunksKeys, out var editsArray))
            {
                var chunkIndex = 1;
                foreach (var item in editsArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var oldText = ReadString(item, EditOldTextKeys) ?? string.Empty;
                    var newText = ReadString(item, EditNewTextKeys) ?? string.Empty;
                    var chunkReplaceAll = ReadBool(item, EditReplaceAllKeys) ?? topReplaceAll;
                    anyReplaceAll |= chunkReplaceAll;

                    var chunk = BuildEditChunk(chunkIndex++, oldText, newText, chunkReplaceAll, filePath, differ, syntaxHighlighter, out var chunkTruncated);
                    anyChunkTruncated |= chunkTruncated;
                    totalAdded += chunk.AddedCount;
                    totalRemoved += chunk.RemovedCount;
                    chunks.Add(chunk);
                }
            }
            else if (TryReadStringProperty(root, EditOldTextKeys, out var oldSingle) |
                     TryReadStringProperty(root, EditNewTextKeys, out var newSingle))
            {
                var chunk = BuildEditChunk(1, oldSingle ?? string.Empty, newSingle ?? string.Empty, topReplaceAll, filePath, differ, syntaxHighlighter, out var chunkTruncated);
                anyChunkTruncated |= chunkTruncated;
                totalAdded += chunk.AddedCount;
                totalRemoved += chunk.RemovedCount;
                chunks.Add(chunk);
            }
        }

        var viewerUrl = !string.IsNullOrWhiteSpace(filePath)
            ? FileViewerPresentationHelper.BuildFileViewerUrl(
                linkContext?.WorkspaceId,
                linkContext?.ActiveBranchOrRef,
                filePath,
                linkContext?.TaskId)
            : null;

        var summary = string.IsNullOrWhiteSpace(filePath)
            ? string.Empty
            : chunks.Count > 0
                ? $"{ShortenDisplayPath(filePath)} (+{totalAdded} -{totalRemoved})"
                : ShortenDisplayPath(filePath);

        var previewTruncationNote = anyChunkTruncated
            ? $"Diff preview capped at {MaxDiffLinesPerChunk} lines per chunk to keep rendering responsive."
            : null;

        var model = new ToolEditPreviewModel(
            filePath,
            viewerUrl,
            anyReplaceAll,
            totalAdded,
            totalRemoved,
            chunks,
            isError ? null : result,
            isError ? result : null,
            previewTruncationNote);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.Edit,
            icon,
            summary,
            anyReplaceAll ? "replace_all" : null,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.Edit,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            Edit: model);
    }

    private static ToolEditChunkViewModel BuildEditChunk(
        int index,
        string oldText,
        string newText,
        bool replaceAll,
        string filePath,
        Differ differ,
        ISyntaxHighlightingService syntaxHighlighter,
        out bool isTruncated)
    {
        var normalizedOld = NormalizeNewlines(oldText);
        var normalizedNew = NormalizeNewlines(newText);
        isTruncated = false;

        // Avoid running DiffPlex synchronously on oversized payloads during streaming re-renders.
        if (normalizedOld.Length + normalizedNew.Length > MaxDiffInputChars)
        {
            var oldLines = FileViewerPresentationHelper.SplitLines(normalizedOld);
            var newLines = FileViewerPresentationHelper.SplitLines(normalizedNew);
            var fallbackLines = new List<ToolDiffLine>(Math.Min(oldLines.Count + newLines.Count, MaxDiffLinesPerChunk));
            var oldIdx = 1;
            foreach (var oldLine in oldLines)
            {
                if (fallbackLines.Count >= MaxDiffLinesPerChunk)
                {
                    isTruncated = true;
                    break;
                }

                fallbackLines.Add(new ToolDiffLine(ToolDiffLineKind.Deleted, oldIdx++, null, oldLine, syntaxHighlighter.HighlightLine(oldLine, filePath)));
            }

            var newIdx = 1;
            foreach (var newLine in newLines)
            {
                if (fallbackLines.Count >= MaxDiffLinesPerChunk)
                {
                    isTruncated = true;
                    break;
                }

                fallbackLines.Add(new ToolDiffLine(ToolDiffLineKind.Inserted, null, newIdx++, newLine, syntaxHighlighter.HighlightLine(newLine, filePath)));
            }

            return new ToolEditChunkViewModel(index, replaceAll, newLines.Count, oldLines.Count, fallbackLines);
        }

        var diffBuilder = new InlineDiffBuilder(differ);
        var diffModel = diffBuilder.BuildDiffModel(normalizedOld, normalizedNew, ignoreWhitespace: false);

        var lines = new List<ToolDiffLine>(Math.Min(diffModel.Lines.Count, MaxDiffLinesPerChunk));
        var oldNum = 1;
        var newNum = 1;
        var added = 0;
        var removed = 0;

        foreach (var line in diffModel.Lines)
        {
            if (line.Type == ChangeType.Imaginary)
            {
                continue;
            }

            var text = line.Text ?? string.Empty;
            var captureLine = lines.Count < MaxDiffLinesPerChunk;
            if (!captureLine)
            {
                isTruncated = true;
            }

            switch (line.Type)
            {
                case ChangeType.Inserted:
                    added++;
                    if (captureLine)
                    {
                        lines.Add(new ToolDiffLine(ToolDiffLineKind.Inserted, null, newNum, text, syntaxHighlighter.HighlightLine(text, filePath)));
                    }
                    newNum++;
                    break;
                case ChangeType.Deleted:
                    removed++;
                    if (captureLine)
                    {
                        lines.Add(new ToolDiffLine(ToolDiffLineKind.Deleted, oldNum, null, text, syntaxHighlighter.HighlightLine(text, filePath)));
                    }
                    oldNum++;
                    break;
                default:
                    if (captureLine)
                    {
                        lines.Add(new ToolDiffLine(ToolDiffLineKind.Unchanged, oldNum, newNum, text, syntaxHighlighter.HighlightLine(text, filePath)));
                    }
                    oldNum++;
                    newNum++;
                    break;
            }
        }

        return new ToolEditChunkViewModel(index, replaceAll, added, removed, lines);
    }

    private static ToolCallPresentationModel BuildWriteModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning,
        ISyntaxHighlightingService syntaxHighlighter,
        MarkdownLinkContext? linkContext)
    {
        var filePath = ReadString(args, PathKeys) ?? string.Empty;
        var content = ReadString(args, WriteContentKeys) ?? string.Empty;
        var rawLines = FileViewerPresentationHelper.SplitLines(content);
        var lineCount = rawLines.Count;

        long? byteCount = content.Length > 0
            ? Encoding.UTF8.GetByteCount(content)
            : ParseByteCountFromResult(result);

        var previewTruncated = lineCount > MaxHighlightedCodeLines;
        var highlightedLines = rawLines
            .Take(MaxHighlightedCodeLines)
            .Select(line => syntaxHighlighter.HighlightLine(line, filePath))
            .ToList();

        var languageLabel = FileViewerPresentationHelper.DetectLanguageLabel(filePath);
        var viewerUrl = !string.IsNullOrWhiteSpace(filePath)
            ? FileViewerPresentationHelper.BuildFileViewerUrl(
                linkContext?.WorkspaceId,
                linkContext?.ActiveBranchOrRef,
                filePath,
                linkContext?.TaskId)
            : null;

        var summary = string.IsNullOrWhiteSpace(filePath)
            ? string.Empty
            : lineCount > 0
                ? $"{ShortenDisplayPath(filePath)} ({FileViewerPresentationHelper.FormatLineCountLabel(lineCount)})"
                : ShortenDisplayPath(filePath);

        var previewTruncationNote = previewTruncated
            ? $"Preview showing first {MaxHighlightedCodeLines} of {lineCount} lines."
            : null;

        var model = new ToolWritePreviewModel(
            filePath,
            viewerUrl,
            lineCount,
            byteCount,
            languageLabel,
            highlightedLines,
            content,
            isError ? null : result,
            isError ? result : null,
            previewTruncationNote);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.Write,
            icon,
            summary,
            null,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.Write,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            Write: model);
    }

    private static ToolCallPresentationModel BuildReadModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning,
        ISyntaxHighlightingService syntaxHighlighter,
        MarkdownLinkContext? linkContext)
    {
        var filePath = ReadString(args, PathKeys) ?? string.Empty;
        var offset = ReadInt(args, ReadOffsetKeys);
        var limit = ReadInt(args, ReadLimitKeys);
        var endLineArg = ReadInt(args, ReadEndLineKeys);

        // Check if this is an image read result ("Loaded image '/path' (WxH, media/type, ~N vision tokens).")
        if (!string.IsNullOrWhiteSpace(result))
        {
            var imageMatch = LoadedImageRegex().Match(result.Trim());
            if (imageMatch.Success)
            {
                var imagePath = string.IsNullOrWhiteSpace(filePath) ? imageMatch.Groups[1].Value : filePath;
                var width = int.TryParse(imageMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ? w : (int?)null;
                var height = int.TryParse(imageMatch.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? h : (int?)null;
                var mediaType = imageMatch.Groups[4].Value.Trim();
                var tokens = imageMatch.Groups[5].Success && int.TryParse(imageMatch.Groups[5].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : (int?)null;

                var imgUrl = !string.IsNullOrWhiteSpace(imagePath)
                    ? FileViewerPresentationHelper.BuildFileViewerUrl(
                        linkContext?.WorkspaceId,
                        linkContext?.ActiveBranchOrRef,
                        imagePath,
                        linkContext?.TaskId)
                    : null;

                var dimLabel = width.HasValue && height.HasValue ? $"{width.Value}×{height.Value}" : "image";
                var imgSummary = string.IsNullOrWhiteSpace(imagePath)
                    ? $"image ({dimLabel})"
                    : $"{ShortenDisplayPath(imagePath)} ({dimLabel})";

                var imageModel = new ToolImageReadPreviewModel(
                    imagePath,
                    imgUrl,
                    width,
                    height,
                    mediaType,
                    tokens,
                    result.Trim(),
                    isError ? result : null);

                return new ToolCallPresentationModel(
                    displayName,
                    CanonicalToolNames.Read,
                    ImageIcon,
                    imgSummary,
                    mediaType,
                    HeaderSecondaryBadgeIsError: false,
                    HeaderSecondaryBadgeIsSuccess: false,
                    ToolCallPreviewKind.ImageRead,
                    isError,
                    isRunning,
                    IsMalformedOrPartialArgs: false,
                    rawArgs,
                    result,
                    ImageRead: imageModel);
            }
        }

        // Parse text read lines, stripping "{lineNum,5} | " prefixes
        var lines = new List<ToolReadLine>();
        string? truncationFooter = null;
        int? totalStartLine = null;
        int? totalEndLine = null;
        var previewCapped = false;
        var totalParsedLines = 0;

        if (!isError && !string.IsNullOrEmpty(result))
        {
            var rawLines = NormalizeNewlines(result).Split('\n');
            var fallbackLineNum = offset is > 0 ? offset.Value : 1;

            foreach (var rawLine in rawLines)
            {
                if (IsReadFooterLine(rawLine))
                {
                    truncationFooter = truncationFooter == null
                        ? rawLine.Trim()
                        : truncationFooter + "\n" + rawLine.Trim();
                    continue;
                }

                var prefixMatch = ReadLinePrefixRegex().Match(rawLine);
                int lineNum;
                string code;
                if (prefixMatch.Success &&
                    int.TryParse(prefixMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLineNum))
                {
                    lineNum = parsedLineNum;
                    code = prefixMatch.Groups[2].Success ? prefixMatch.Groups[2].Value : string.Empty;
                    fallbackLineNum = parsedLineNum + 1;
                }
                else
                {
                    // Skip a blank separator immediately preceding a truncation footer
                    if (rawLine.Length == 0 && truncationFooter != null)
                    {
                        continue;
                    }

                    lineNum = fallbackLineNum;
                    code = rawLine;
                    fallbackLineNum++;
                }

                totalParsedLines++;
                totalStartLine ??= lineNum;
                totalEndLine = lineNum;

                if (lines.Count < MaxHighlightedCodeLines)
                {
                    lines.Add(new ToolReadLine(lineNum, code, syntaxHighlighter.HighlightLine(code, filePath)));
                }
                else
                {
                    previewCapped = true;
                }
            }

            // Trim trailing empty line added purely before truncation footer
            if (truncationFooter != null && lines.Count > 0 && lines[^1].Text.Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
                if (!previewCapped)
                {
                    totalEndLine = lines.Count > 0 ? lines[^1].LineNumber : totalStartLine;
                    totalParsedLines = Math.Max(0, totalParsedLines - 1);
                }
            }

            if (previewCapped)
            {
                var capNote = $"Preview showing first {MaxHighlightedCodeLines} of {totalParsedLines} lines.";
                truncationFooter = truncationFooter == null ? capNote : $"{capNote}\n{truncationFooter}";
            }
        }

        int? startLine = totalStartLine ?? (offset is > 0 ? offset : null);
        int? endLine = totalEndLine ??
            (endLineArg is > 0
                ? endLineArg
                : (startLine.HasValue && limit is > 0 ? startLine.Value + limit.Value - 1 : startLine));

        var lineRangeLabel = FormatLineRangeLabel(startLine, endLine);
        var lineRange = startLine.HasValue
            ? new FileLineRange(startLine.Value, endLine ?? startLine.Value)
            : null;

        var viewerUrl = !string.IsNullOrWhiteSpace(filePath)
            ? FileViewerPresentationHelper.BuildFileViewerUrl(
                linkContext?.WorkspaceId,
                linkContext?.ActiveBranchOrRef,
                filePath,
                linkContext?.TaskId,
                lineRange)
            : null;

        var summary = string.IsNullOrWhiteSpace(filePath)
            ? lineRangeLabel ?? string.Empty
            : lineRangeLabel != null
                ? $"{ShortenDisplayPath(filePath)}:{lineRangeLabel}"
                : ShortenDisplayPath(filePath);

        var readModel = new ToolReadPreviewModel(
            filePath,
            viewerUrl,
            startLine,
            endLine,
            lineRangeLabel,
            FileViewerPresentationHelper.DetectLanguageLabel(filePath),
            lines,
            truncationFooter,
            isError ? result : null);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.Read,
            icon,
            summary,
            null,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.Read,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            Read: readModel);
    }

    private static ToolCallPresentationModel BuildBashModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning)
    {
        var command = ReadString(args, BashCommandKeys);
        if (string.IsNullOrWhiteSpace(command) && !string.IsNullOrWhiteSpace(rawArgs) && !rawArgs.TrimStart().StartsWith('{'))
        {
            command = rawArgs.Trim();
        }
        command ??= string.Empty;

        var workingDirectory = ReadString(args, BashWorkDirKeys);
        var timeoutSeconds = ReadInt(args, BashTimeoutSecondsKeys);
        if (!timeoutSeconds.HasValue)
        {
            var timeoutMs = ReadInt(args, BashTimeoutMsKeys);
            if (timeoutMs is > 0)
            {
                timeoutSeconds = (int)Math.Ceiling(timeoutMs.Value / MillisecondsPerSecond);
            }
        }

        var (exitCode, isTimeout, isReadOnlyViolation, stdout, stderr, footerNote) = ParseBashResult(result);

        var effectiveError = isError || isTimeout || isReadOnlyViolation || (exitCode.HasValue && exitCode.Value != 0);
        string? badge = null;
        var badgeIsError = false;
        var badgeIsSuccess = false;

        if (isReadOnlyViolation)
        {
            badge = "read-only";
            badgeIsError = true;
        }
        else if (isTimeout)
        {
            badge = "timeout";
            badgeIsError = true;
        }
        else if (exitCode.HasValue)
        {
            badge = $"exit {exitCode.Value}";
            badgeIsError = exitCode.Value != 0;
            badgeIsSuccess = exitCode.Value == 0;
        }

        var markerErrorOnly = (isTimeout || isReadOnlyViolation) && string.IsNullOrEmpty(stderr) && !string.IsNullOrEmpty(stdout);
        var model = new ToolBashPreviewModel(
            command,
            string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory.Trim(),
            timeoutSeconds is > 0 ? timeoutSeconds : null,
            exitCode,
            isTimeout,
            isReadOnlyViolation,
            markerErrorOnly ? null : stdout,
            stderr,
            footerNote,
            markerErrorOnly
                ? stdout
                : (effectiveError && string.IsNullOrEmpty(stdout) && string.IsNullOrEmpty(stderr) ? result : null));

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.Bash,
            icon,
            ChatPresentationHelper.Truncate(SingleLine(command), DefaultSummaryMaxLength),
            badge,
            badgeIsError,
            badgeIsSuccess,
            ToolCallPreviewKind.Bash,
            effectiveError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            Bash: model);
    }

    private static (int? ExitCode, bool IsTimeout, bool IsReadOnlyViolation, string? Stdout, string? Stderr, string? FooterNote)
        ParseBashResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            return (null, false, false, null, null, null);
        }

        var working = NormalizeNewlines(result);
        int? exitCode = null;
        var isTimeout = false;
        var isReadOnlyViolation = false;
        string? footerNote = null;

        var exitMatch = ExitCodePrefixRegex().Match(working);
        if (exitMatch.Success)
        {
            if (int.TryParse(exitMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
            {
                exitCode = code;
            }

            working = working[exitMatch.Length..];
            if (working.StartsWith('\n'))
            {
                working = working[1..];
            }
        }

        if (working.TrimStart().StartsWith(TimeoutMarker, StringComparison.OrdinalIgnoreCase))
        {
            isTimeout = true;
        }

        if (working.TrimStart().StartsWith(ReadOnlyViolationMarker, StringComparison.OrdinalIgnoreCase))
        {
            isReadOnlyViolation = true;
        }

        // Extract trailing /tmp/bash-* footer note if present
        var footerIdx = working.LastIndexOf("\n[Full ", StringComparison.OrdinalIgnoreCase);
        if (footerIdx >= 0 && working.IndexOf(']', footerIdx) > footerIdx)
        {
            footerNote = working[(footerIdx + 1)..].Trim();
            working = working[..footerIdx];
        }

        string? stdout = null;
        string? stderr = null;

        var stderrToken = "\n" + StderrMarker + "\n";
        var stderrIdx = working.IndexOf(stderrToken, StringComparison.OrdinalIgnoreCase);
        if (stderrIdx >= 0)
        {
            stdout = working[..stderrIdx];
            stderr = working[(stderrIdx + stderrToken.Length)..];
        }
        else if (working.StartsWith(StderrMarker + "\n", StringComparison.OrdinalIgnoreCase))
        {
            stderr = working[(StderrMarker.Length + 1)..];
        }
        else if (string.Equals(working.Trim(), StderrMarker, StringComparison.OrdinalIgnoreCase))
        {
            stderr = string.Empty;
        }
        else
        {
            stdout = working;
        }

        return (
            exitCode,
            isTimeout,
            isReadOnlyViolation,
            string.IsNullOrEmpty(stdout) ? null : stdout,
            string.IsNullOrEmpty(stderr) ? null : stderr,
            footerNote);
    }

    private static ToolCallPresentationModel BuildWebSearchModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning)
    {
        var query = ReadString(args, WebSearchQueryKeys) ?? string.Empty;
        int? reportedCount = null;
        var items = new List<ToolWebSearchResultItem>();
        string? footerNote = null;
        string? emptyOrError = null;

        if (isError)
        {
            emptyOrError = result;
        }
        else if (!string.IsNullOrWhiteSpace(result))
        {
            var lines = NormalizeNewlines(result).Split('\n');
            ToolWebSearchResultItemBuilder? current = null;

            foreach (var rawLine in lines)
            {
                var trimmed = rawLine.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                // Header: "Web search results for: 'query' (N items):"
                var headerMatch = WebSearchHeaderRegex().Match(trimmed);
                if (headerMatch.Success)
                {
                    if (string.IsNullOrWhiteSpace(query))
                    {
                        query = headerMatch.Groups[1].Value;
                    }

                    if (int.TryParse(headerMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount))
                    {
                        reportedCount = parsedCount;
                    }
                    continue;
                }

                // Footer note: "[Full untruncated web search results ..." or "[Web search results ..."
                if (trimmed.StartsWith("[Full untruncated web search results", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("[Web search results", StringComparison.OrdinalIgnoreCase))
                {
                    footerNote = trimmed;
                    continue;
                }

                // Result entry: "[N] {Title} ({Url})" (+ optional "[full content: ...]" or "[123 chars]")
                if (TryParseWebSearchItemLine(trimmed, out var index, out var title, out var url, out var fullContentNote))
                {
                    if (current != null)
                    {
                        items.Add(current.Build());
                    }

                    current = new ToolWebSearchResultItemBuilder(
                        index,
                        title,
                        url,
                        IsSafeHttpUrl(url),
                        fullContentNote);
                    continue;
                }

                // Indented snippet lines attach to current item
                if (current != null && (rawLine.StartsWith("    ", StringComparison.Ordinal) || rawLine.StartsWith('\t') || rawLine.StartsWith("  ", StringComparison.Ordinal)))
                {
                    current.AppendSnippet(trimmed);
                    continue;
                }

                if (current == null && items.Count == 0)
                {
                    emptyOrError = emptyOrError == null ? trimmed : emptyOrError + "\n" + trimmed;
                }
                else
                {
                    current?.AppendSnippet(trimmed);
                }
            }

            if (current != null)
            {
                items.Add(current.Build());
            }
        }

        var count = items.Count > 0 ? items.Count : reportedCount;
        var summary = string.IsNullOrWhiteSpace(query)
            ? string.Empty
            : $"\"{ChatPresentationHelper.Truncate(query, QuerySummaryMaxLength)}\"";
        var countBadge = count.HasValue
            ? count.Value == 1 ? "1 result" : $"{count.Value} results"
            : null;

        var model = new ToolWebSearchPreviewModel(
            query,
            count,
            items,
            footerNote,
            emptyOrError);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.WebSearch,
            icon,
            summary,
            countBadge,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.WebSearch,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            WebSearch: model);
    }

    private static bool TryParseWebSearchItemLine(
        string line,
        out int index,
        out string title,
        out string url,
        out string? fullContentNote)
    {
        index = 0;
        title = string.Empty;
        url = string.Empty;
        fullContentNote = null;

        var idxMatch = WebSearchIndexPrefixRegex().Match(line);
        if (!idxMatch.Success ||
            !int.TryParse(idxMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
        {
            return false;
        }

        var rest = line[idxMatch.Length..].Trim();

        // Strip optional trailing "[full content: ...]" or "[123 chars]" suffix
        var suffixMatch = WebSearchSuffixRegex().Match(rest);
        if (suffixMatch.Success)
        {
            fullContentNote = suffixMatch.Groups[1].Value.Trim();
            rest = rest[..suffixMatch.Index].TrimEnd();
        }

        // Safely extract trailing balanced "(url)" allowing parentheses in both titles and URLs
        if (rest.EndsWith(')'))
        {
            var depth = 0;
            var openIdx = -1;
            for (var i = rest.Length - 1; i >= 0; i--)
            {
                if (rest[i] == ')')
                {
                    depth++;
                }
                else if (rest[i] == '(')
                {
                    depth--;
                    if (depth == 0)
                    {
                        openIdx = i;
                        break;
                    }
                }
            }

            if (openIdx > 0)
            {
                var candidateTitle = rest[..openIdx].Trim();
                var candidateUrl = rest[(openIdx + 1)..^1].Trim();
                if (!string.IsNullOrWhiteSpace(candidateUrl))
                {
                    title = string.IsNullOrWhiteSpace(candidateTitle) ? candidateUrl : candidateTitle;
                    url = candidateUrl;
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsSafeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();

        // Reject control characters anywhere in the URL so obfuscated schemes like `ht\ttps://`
        // or `java\tscript:` cannot slip past scheme inspection.
        foreach (var ch in trimmed)
        {
            if (ch < 0x20 || ch == 0x7F)
            {
                return false;
            }
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    private static ToolCallPresentationModel BuildAskModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning)
    {
        var questions = new List<ToolAskQuestionPreview>();

        if (args is { ValueKind: JsonValueKind.Object } root)
        {
            if (TryReadArray(root, AskQuestionsKeys, out var qArray))
            {
                var idx = 1;
                foreach (var item in qArray.EnumerateArray())
                {
                    var parsed = ParseAskQuestionElement(item, idx);
                    if (parsed != null)
                    {
                        questions.Add(parsed);
                        idx++;
                    }
                }
            }
            else
            {
                var single = ParseAskQuestionElement(root, 1);
                if (single != null)
                {
                    questions.Add(single);
                }
            }
        }

        var summary = questions.Count switch
        {
            0 when isError => "error",
            0 => "0 questions",
            1 => "1 question",
            _ => $"{questions.Count} questions"
        };

        var model = new ToolAskPreviewModel(
            questions,
            isError ? null : result,
            isError ? result : null);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.Ask,
            icon,
            summary,
            null,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.Ask,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            Ask: model);
    }

    private static ToolAskQuestionPreview? ParseAskQuestionElement(JsonElement element, int index)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString();
            return string.IsNullOrWhiteSpace(text)
                ? null
                : new ToolAskQuestionPreview(index, text, null, []);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var prompt = ReadString(element, AskPromptKeys);
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return null;
        }

        var rationale = ReadString(element, AskRationaleKeys);
        var options = ReadStringList(element, AskOptionsKeys);
        return new ToolAskQuestionPreview(index, prompt, string.IsNullOrWhiteSpace(rationale) ? null : rationale, options);
    }

    private static ToolCallPresentationModel BuildProposeTasksModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning)
    {
        var tasks = new List<ToolProposedTaskItem>();

        if (args is { ValueKind: JsonValueKind.Object } root)
        {
            // Flat single-task top-level arguments
            var topTitle = ReadString(root, ProposalTitleKeys);
            var topDesc = ReadString(root, ProposalDescriptionKeys);
            if (!string.IsNullOrWhiteSpace(topTitle) || !string.IsNullOrWhiteSpace(topDesc))
            {
                tasks.Add(ParseProposedTaskElement(root, fallbackDifficulty: null));
            }

            var topDifficulty = ReadString(root, ProposalDifficultyKeys);
            if (TryReadArrayOrJsonStringArray(root, ProposeTasksArrayKeys, out var tasksList))
            {
                foreach (var item in tasksList)
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        tasks.Add(ParseProposedTaskElement(item, topDifficulty));
                    }
                }
            }
        }

        // Enrich created task IDs and resolved prerequisites from JSON result when available
        if (!isError && !string.IsNullOrWhiteSpace(result))
        {
            EnrichProposedTasksWithResult(tasks, result);
        }

        var summary = tasks.Count switch
        {
            0 => string.Empty,
            1 => $"1 task: {ChatPresentationHelper.Truncate(tasks[0].Title, SingleTaskTitleMaxLength)}",
            _ => $"{tasks.Count} tasks"
        };

        var createdCount = tasks.Count(t => t.CreatedTaskId.HasValue);
        var secondaryBadge = createdCount > 0 && tasks.Count > 1
            ? $"{createdCount} created"
            : null;

        var model = new ToolProposeTasksPreviewModel(tasks, isError ? result : null);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.ProposeTasks,
            icon,
            summary,
            secondaryBadge,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: createdCount > 0 && createdCount == tasks.Count,
            ToolCallPreviewKind.ProposeTasks,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            ProposeTasks: model);
    }

    private static ToolProposedTaskItem ParseProposedTaskElement(JsonElement item, string? fallbackDifficulty)
    {
        var title = ReadString(item, ProposalTitleKeys) ?? "(untitled task)";
        var description = ReadString(item, ProposalDescriptionKeys);
        var priority = Math.Clamp(ReadInt(item, ProposalPriorityKeys) ?? TaskPriority.Normal, TaskPriority.Critical, TaskPriority.Trivial);
        var difficulty = ReadString(item, ProposalDifficultyKeys) ?? fallbackDifficulty;

        var depIds = new List<int>();
        var depTitles = ReadStringList(item, ProposalDependsOnTitlesKeys).ToList();

        if (TryReadArray(item, ProposalDependsOnIdsKeys, out var depsArray))
        {
            foreach (var dep in depsArray.EnumerateArray())
            {
                if (dep.ValueKind == JsonValueKind.Number && dep.TryGetInt32(out var id))
                {
                    depIds.Add(id);
                }
                else if (dep.ValueKind == JsonValueKind.String)
                {
                    var raw = dep.GetString()?.Trim();
                    if (int.TryParse(raw?.TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
                    {
                        depIds.Add(parsedId);
                    }
                    else if (!string.IsNullOrWhiteSpace(raw) && !depTitles.Contains(raw, StringComparer.OrdinalIgnoreCase))
                    {
                        depTitles.Add(raw);
                    }
                }
            }
        }

        var attachmentIds = ReadIntList(item, ProposalAttachmentIdsKeys);

        return new ToolProposedTaskItem(
            CreatedTaskId: ReadInt(item, ["id", "task_id", "taskId"]),
            Title: title.Trim(),
            Priority: priority,
            PriorityLabel: $"P{priority}",
            Difficulty: string.IsNullOrWhiteSpace(difficulty) ? null : difficulty.Trim(),
            DependsOnIds: depIds,
            DependsOnTitles: depTitles,
            AttachmentIds: attachmentIds,
            DescriptionMarkdown: string.IsNullOrWhiteSpace(description) ? null : description);
    }

    private static void EnrichProposedTasksWithResult(List<ToolProposedTaskItem> tasks, string result)
    {
        var jsonCandidate = result.Trim();
        if (!jsonCandidate.StartsWith('[') && !jsonCandidate.StartsWith('{'))
        {
            var arrayIdx = jsonCandidate.IndexOf('[');
            var objIdx = jsonCandidate.IndexOf('{');
            var startIdx = arrayIdx >= 0 && objIdx >= 0
                ? Math.Min(arrayIdx, objIdx)
                : Math.Max(arrayIdx, objIdx);
            if (startIdx < 0)
            {
                return;
            }

            jsonCandidate = jsonCandidate[startIdx..];
        }

        using var doc = TryParseJson(jsonCandidate, out _);
        if (doc == null)
        {
            return;
        }

        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            var createdId = ReadInt(root, ["id", "task_id", "taskId"]);
            var prereqs = ReadIntList(root, ["prerequisites", "depends_on_ids", "dependsOnIds"]);
            if (tasks.Count > 0)
            {
                tasks[0] = tasks[0] with
                {
                    CreatedTaskId = createdId ?? tasks[0].CreatedTaskId,
                    DependsOnIds = prereqs.Count > 0 ? prereqs : tasks[0].DependsOnIds
                };
            }
            else if (ReadString(root, ProposalTitleKeys) != null)
            {
                tasks.Add(ParseProposedTaskElement(root, fallbackDifficulty: null));
            }
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            var resultItems = root.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();
            if (tasks.Count == 0)
            {
                foreach (var entry in resultItems)
                {
                    tasks.Add(ParseProposedTaskElement(entry, fallbackDifficulty: null));
                }
            }
            else if (resultItems.Count == tasks.Count)
            {
                for (var i = 0; i < tasks.Count; i++)
                {
                    var entry = resultItems[i];
                    var createdId = ReadInt(entry, ["id", "task_id", "taskId"]);
                    var prereqs = ReadIntList(entry, ["prerequisites", "depends_on_ids", "dependsOnIds"]);
                    tasks[i] = tasks[i] with
                    {
                        CreatedTaskId = createdId ?? tasks[i].CreatedTaskId,
                        DependsOnIds = prereqs.Count > 0 ? prereqs : tasks[i].DependsOnIds
                    };
                }
            }
            else
            {
                // Result array length differs (e.g., cumulative PendingProposals snapshot); match strictly by title.
                var usedIndices = new HashSet<int>();
                for (var i = 0; i < tasks.Count; i++)
                {
                    var matchIndex = -1;
                    for (var j = 0; j < resultItems.Count; j++)
                    {
                        if (usedIndices.Contains(j))
                        {
                            continue;
                        }

                        var candidateTitle = ReadString(resultItems[j], ProposalTitleKeys);
                        if (!string.IsNullOrWhiteSpace(candidateTitle) &&
                            string.Equals(candidateTitle.Trim(), tasks[i].Title, StringComparison.OrdinalIgnoreCase))
                        {
                            matchIndex = j;
                            break;
                        }
                    }

                    if (matchIndex >= 0)
                    {
                        usedIndices.Add(matchIndex);
                        var entry = resultItems[matchIndex];
                        var createdId = ReadInt(entry, ["id", "task_id", "taskId"]);
                        var prereqs = ReadIntList(entry, ["prerequisites", "depends_on_ids", "dependsOnIds"]);
                        tasks[i] = tasks[i] with
                        {
                            CreatedTaskId = createdId ?? tasks[i].CreatedTaskId,
                            DependsOnIds = prereqs.Count > 0 ? prereqs : tasks[i].DependsOnIds
                        };
                    }
                }
            }
        }
    }

    private static ToolCallPresentationModel BuildRequestChangesModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning)
    {
        var reason = ReadString(args, RequestChangesReasonKeys);
        var feedback = ReadString(args, RequestChangesFeedbackKeys) ?? string.Empty;

        var summary = !string.IsNullOrWhiteSpace(reason)
            ? ChatPresentationHelper.Truncate(SingleLine(reason), DefaultSummaryMaxLength)
            : ChatPresentationHelper.Truncate(SingleLine(feedback), DefaultSummaryMaxLength);

        var model = new ToolRequestChangesPreviewModel(
            string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            feedback,
            isError ? result : null);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.RequestChanges,
            icon,
            summary,
            "changes requested",
            HeaderSecondaryBadgeIsError: true,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.RequestChanges,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            RequestChanges: model);
    }

    private static ToolCallPresentationModel BuildLoadSkillModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning)
    {
        var skillName = ReadString(args, SkillNameKeys) ?? string.Empty;
        var (frontmatter, body) = SplitYamlFrontmatter(isError ? string.Empty : result);

        var model = new ToolSkillMarkdownPreviewModel(
            Label: string.IsNullOrWhiteSpace(skillName) ? "skill" : skillName,
            FrontmatterText: frontmatter,
            BodyMarkdown: body,
            IsMarkdownBody: true,
            HighlightedCodeLines: [],
            ErrorMessage: isError ? result : null);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.LoadSkill,
            icon,
            skillName,
            null,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.SkillMarkdown,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            SkillMarkdown: model);
    }

    private static ToolCallPresentationModel BuildReadSkillResourceModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning,
        ISyntaxHighlightingService syntaxHighlighter)
    {
        var skillName = ReadString(args, SkillNameKeys);
        var resourcePath = ReadString(args, SkillResourcePathKeys) ?? string.Empty;
        var label = !string.IsNullOrWhiteSpace(skillName) && !string.IsNullOrWhiteSpace(resourcePath) && !string.Equals(skillName, resourcePath, StringComparison.OrdinalIgnoreCase)
            ? $"{skillName} / {resourcePath}"
            : (!string.IsNullOrWhiteSpace(resourcePath) ? resourcePath : (skillName ?? "resource"));

        var ext = Path.GetExtension(resourcePath);
        var isMarkdown = string.IsNullOrEmpty(ext) || FileViewerPresentationHelper.IsMarkdownFile(resourcePath);

        string? frontmatter = null;
        string body = isError ? string.Empty : (result ?? string.Empty);
        IReadOnlyList<string> highlighted = [];
        string? previewTruncationNote = null;

        if (isMarkdown && !isError)
        {
            (frontmatter, body) = SplitYamlFrontmatter(body);
        }
        else if (!isError && !string.IsNullOrEmpty(body))
        {
            var allLines = FileViewerPresentationHelper.SplitLines(body);
            if (allLines.Count > MaxHighlightedCodeLines)
            {
                previewTruncationNote = $"Preview showing first {MaxHighlightedCodeLines} of {allLines.Count} lines.";
            }

            highlighted = allLines
                .Take(MaxHighlightedCodeLines)
                .Select(line => syntaxHighlighter.HighlightLine(line, resourcePath))
                .ToList();
        }

        var model = new ToolSkillMarkdownPreviewModel(
            label,
            frontmatter,
            body,
            isMarkdown,
            highlighted,
            isError ? result : null,
            previewTruncationNote);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.ReadSkillResource,
            icon,
            label,
            null,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.SkillMarkdown,
            isError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            SkillMarkdown: model);
    }

    private static ToolCallPresentationModel BuildRunSkillScriptModel(
        string displayName,
        string icon,
        JsonElement? args,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning)
    {
        var skillName = ReadString(args, SkillNameKeys);
        var scriptName = ReadString(args, SkillScriptNameKeys);
        var explicitCommand = ReadString(args, SkillExplicitCommandKeys);
        var extraArgs = ReadString(args, SkillScriptArgsKeys);

        var command = !string.IsNullOrWhiteSpace(explicitCommand)
            ? explicitCommand
            : (!string.IsNullOrWhiteSpace(scriptName) && !string.IsNullOrWhiteSpace(extraArgs)
                ? $"{scriptName} {extraArgs}"
                : scriptName);

        var (exitCode, isTimeout, isReadOnlyViolation, stdout, stderr, _) = ParseBashResult(result);
        var effectiveError = isError || isTimeout || isReadOnlyViolation || (exitCode.HasValue && exitCode.Value != 0);

        string? badge = null;
        if (exitCode.HasValue)
        {
            badge = $"exit {exitCode.Value}";
        }
        else if (isTimeout)
        {
            badge = "timeout";
        }

        var model = new ToolSkillScriptPreviewModel(
            skillName,
            scriptName,
            command,
            stdout,
            stderr,
            exitCode,
            isTimeout,
            isReadOnlyViolation,
            effectiveError && string.IsNullOrEmpty(stdout) && string.IsNullOrEmpty(stderr) ? result : null);

        return new ToolCallPresentationModel(
            displayName,
            CanonicalToolNames.RunSkillScript,
            icon,
            scriptName ?? ChatPresentationHelper.Truncate(SingleLine(command), DefaultSummaryMaxLength),
            badge,
            HeaderSecondaryBadgeIsError: effectiveError && badge != null,
            HeaderSecondaryBadgeIsSuccess: exitCode == 0,
            ToolCallPreviewKind.SkillScript,
            effectiveError,
            isRunning,
            IsMalformedOrPartialArgs: false,
            rawArgs,
            result,
            SkillScript: model);
    }

    private static ToolCallPresentationModel BuildGenericJsonModel(
        string displayName,
        string? canonical,
        string icon,
        string? rawArgs,
        string? result,
        bool isError,
        bool isRunning,
        bool isMalformedOrPartialArgs)
    {
        var formattedArgs = PrettyPrintJsonIfValid(rawArgs);
        var formattedResult = PrettyPrintJsonIfValid(result);
        var summary = isMalformedOrPartialArgs
            ? ChatPresentationHelper.Truncate(SingleLine(rawArgs), DefaultSummaryMaxLength)
            : ChatPresentationHelper.GetToolSummary(rawArgs);

        return new ToolCallPresentationModel(
            displayName,
            canonical,
            icon,
            summary,
            null,
            HeaderSecondaryBadgeIsError: false,
            HeaderSecondaryBadgeIsSuccess: false,
            ToolCallPreviewKind.GenericJson,
            isError,
            isRunning,
            isMalformedOrPartialArgs,
            rawArgs,
            result,
            GenericJson: new ToolGenericJsonPreviewModel(formattedArgs, formattedResult));
    }

    private static string BuildCompactReadSummary(JsonElement? args, string? result)
    {
        var path = ReadString(args, PathKeys);
        if (!string.IsNullOrWhiteSpace(result))
        {
            var imgMatch = LoadedImageRegex().Match(result.Trim());
            if (imgMatch.Success)
            {
                var p = string.IsNullOrWhiteSpace(path) ? imgMatch.Groups[1].Value : path;
                return $"{ShortenDisplayPath(p)} ({imgMatch.Groups[2].Value}×{imgMatch.Groups[3].Value})";
            }
        }

        var offset = ReadInt(args, ReadOffsetKeys);
        var limit = ReadInt(args, ReadLimitKeys);
        var range = offset is > 0
            ? FormatLineRangeLabel(offset, limit is > 0 ? offset + limit - 1 : offset)
            : TryExtractLineRangeFromResult(result);
        if (string.IsNullOrWhiteSpace(path))
        {
            return range ?? string.Empty;
        }

        return range != null ? $"{ShortenDisplayPath(path)}:{range}" : ShortenDisplayPath(path);
    }

    private static string? TryExtractLineRangeFromResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            return null;
        }

        int? first = null;
        int? last = null;
        foreach (var rawLine in NormalizeNewlines(result).Split('\n'))
        {
            if (IsReadFooterLine(rawLine))
            {
                break;
            }

            var match = ReadLinePrefixRegex().Match(rawLine);
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNum))
            {
                first ??= lineNum;
                last = lineNum;
            }
        }

        return FormatLineRangeLabel(first, last);
    }

    private static string BuildCompactEditSummary(JsonElement? args)
    {
        var path = ReadString(args, PathKeys);
        return string.IsNullOrWhiteSpace(path) ? string.Empty : ShortenDisplayPath(path);
    }

    private static string BuildCompactWriteSummary(JsonElement? args)
    {
        var path = ReadString(args, PathKeys);
        var content = ReadString(args, WriteContentKeys);
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var lines = FileViewerPresentationHelper.SplitLines(content).Count;
        return lines > 0
            ? $"{ShortenDisplayPath(path)} ({FileViewerPresentationHelper.FormatLineCountLabel(lines)})"
            : ShortenDisplayPath(path);
    }

    private static string BuildCompactBashSummary(JsonElement? args, string? rawArgs)
    {
        var cmd = ReadString(args, BashCommandKeys);
        if (string.IsNullOrWhiteSpace(cmd) && !string.IsNullOrWhiteSpace(rawArgs) && !rawArgs.TrimStart().StartsWith('{'))
        {
            cmd = rawArgs;
        }

        return ChatPresentationHelper.Truncate(SingleLine(cmd), CompactTooltipMaxLength);
    }

    private static string BuildCompactWebSearchSummary(JsonElement? args, string? result)
    {
        var query = ReadString(args, WebSearchQueryKeys);
        if (string.IsNullOrWhiteSpace(query) && !string.IsNullOrWhiteSpace(result))
        {
            var m = WebSearchHeaderRegex().Match(result);
            if (m.Success)
            {
                query = m.Groups[1].Value;
            }
        }

        return string.IsNullOrWhiteSpace(query) ? string.Empty : $"\"{ChatPresentationHelper.Truncate(query, QuerySummaryMaxLength)}\"";
    }

    private static string BuildCompactAskSummary(JsonElement? args)
    {
        if (args is { ValueKind: JsonValueKind.Object } root && TryReadArray(root, AskQuestionsKeys, out var arr))
        {
            var count = arr.GetArrayLength();
            return count == 1 ? "1 question" : $"{count} questions";
        }

        return "1 question";
    }

    private static string BuildCompactProposeTasksSummary(JsonElement? args)
    {
        if (args is not { ValueKind: JsonValueKind.Object } root)
        {
            return string.Empty;
        }

        if (TryReadArrayOrJsonStringArray(root, ProposeTasksArrayKeys, out var list) && list.Count > 0)
        {
            return list.Count == 1 ? "1 task" : $"{list.Count} tasks";
        }

        var title = ReadString(root, ProposalTitleKeys);
        return string.IsNullOrWhiteSpace(title) ? string.Empty : ChatPresentationHelper.Truncate(title, QuerySummaryMaxLength);
    }

    private static string BuildCompactRequestChangesSummary(JsonElement? args)
    {
        var reason = ReadString(args, RequestChangesReasonKeys) ?? ReadString(args, RequestChangesFeedbackKeys);
        return ChatPresentationHelper.Truncate(SingleLine(reason), CompactTooltipMaxLength);
    }

    internal static (string? Frontmatter, string Body) SplitYamlFrontmatter(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return (null, string.Empty);
        }

        var normalized = NormalizeNewlines(markdown);
        if (!normalized.StartsWith(FrontmatterDelimiter + "\n", StringComparison.Ordinal))
        {
            return (null, markdown);
        }

        var endIdx = normalized.IndexOf("\n" + FrontmatterDelimiter, FrontmatterDelimiter.Length, StringComparison.Ordinal);
        if (endIdx < 0)
        {
            return (null, markdown);
        }

        var afterClosing = endIdx + 1 + FrontmatterDelimiter.Length;
        if (afterClosing < normalized.Length && normalized[afterClosing] == '\n')
        {
            afterClosing++;
        }
        else if (afterClosing < normalized.Length)
        {
            return (null, markdown);
        }

        var frontmatter = normalized[(FrontmatterDelimiter.Length + 1)..endIdx].Trim();
        var body = normalized[afterClosing..].TrimStart('\n');
        return (string.IsNullOrWhiteSpace(frontmatter) ? null : frontmatter, body);
    }

    private static string? PrettyPrintJsonIfValid(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var trimmed = text.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return text;
        }

        using var doc = TryParseJson(trimmed, out _);
        if (doc == null)
        {
            return text;
        }

        return JsonSerializer.Serialize(doc.RootElement, PrettyJsonOptions);
    }

    private static long? ParseByteCountFromResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            return null;
        }

        var match = WroteBytesRegex().Match(result);
        return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)
            ? bytes
            : null;
    }

    private static bool IsReadFooterLine(string line)
    {
        var trimmed = line.Trim();
        return trimmed.StartsWith("[Output truncated:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("[Truncated:", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "[Truncated]", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("[File has ", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FormatLineRangeLabel(int? startLine, int? endLine)
    {
        if (!startLine.HasValue)
        {
            return null;
        }

        var end = endLine ?? startLine.Value;
        return startLine.Value == end
            ? $"L{startLine.Value}"
            : $"L{startLine.Value}–L{end}";
    }

    private static string ShortenDisplayPath(string path)
    {
        var normalized = FileViewerPresentationHelper.NormalizeDisplayPath(path);
        return string.IsNullOrEmpty(normalized) ? path.Trim() : normalized;
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string SingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = NormalizeNewlines(value.Trim());
        var nl = normalized.IndexOf('\n');
        return nl >= 0 ? normalized[..nl].Trim() : normalized;
    }

    private static JsonDocument? TryParseJson(string? json, out bool malformedJson)
    {
        malformedJson = false;
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var trimmed = json.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(trimmed);
        }
        catch (JsonException)
        {
            // Expected during streaming of partial tool call arguments or malformed LLM output; caller degrades to raw text preview.
            malformedJson = true;
            return null;
        }
    }

    private static string? ReadString(JsonElement? element, string[] keys) =>
        element is { ValueKind: JsonValueKind.Object } obj ? ReadString(obj, keys) : null;

    private static string? ReadString(JsonElement element, string[] keys)
    {
        return TryReadStringProperty(element, keys, out var value) ? value : null;
    }

    private static bool TryReadStringProperty(JsonElement element, string[] keys, out string? value)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(element, key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String)
                {
                    value = prop.GetString();
                    return true;
                }

                if (prop.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    value = prop.ToString();
                    return true;
                }
            }
        }

        value = null;
        return false;
    }

    private static int? ReadInt(JsonElement? element, string[] keys) =>
        element is { ValueKind: JsonValueKind.Object } obj ? ReadInt(obj, keys) : null;

    private static int? ReadInt(JsonElement element, string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(element, key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num))
                {
                    return num;
                }

                if (prop.ValueKind == JsonValueKind.String &&
                    int.TryParse(prop.GetString()?.Trim().TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    private static bool? ReadBool(JsonElement? element, string[] keys) =>
        element is { ValueKind: JsonValueKind.Object } obj ? ReadBool(obj, keys) : null;

    private static bool? ReadBool(JsonElement element, string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(element, key, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.True) return true;
                if (prop.ValueKind == JsonValueKind.False) return false;
                if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out var parsed))
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    private static IReadOnlyList<string> ReadStringList(JsonElement element, string[] keys)
    {
        if (!TryReadArrayOrJsonStringArray(element, keys, out var items))
        {
            return [];
        }

        var result = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    result.Add(value.Trim());
                }
            }
            else if (item.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                result.Add(item.ToString());
            }
        }

        return result;
    }

    private static IReadOnlyList<int> ReadIntList(JsonElement element, string[] keys)
    {
        if (!TryReadArray(element, keys, out var arr))
        {
            return [];
        }

        var result = new List<int>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var id))
            {
                result.Add(id);
            }
            else if (item.ValueKind == JsonValueKind.String &&
                     int.TryParse(item.GetString()?.Trim().TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                result.Add(parsed);
            }
        }

        return result;
    }

    private static bool TryReadArray(JsonElement element, string[] keys, out JsonElement array)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(element, key, out var prop) && prop.ValueKind == JsonValueKind.Array)
            {
                array = prop;
                return true;
            }
        }

        array = default;
        return false;
    }

    private static bool TryReadArrayOrJsonStringArray(JsonElement element, string[] keys, out List<JsonElement> items)
    {
        items = [];
        foreach (var key in keys)
        {
            if (!TryGetPropertyIgnoreCase(element, key, out var prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.Array)
            {
                items.AddRange(prop.EnumerateArray().Select(e => e.Clone()));
                return true;
            }

            if (prop.ValueKind == JsonValueKind.String)
            {
                var raw = prop.GetString()?.Trim();
                if (!string.IsNullOrEmpty(raw) && raw.StartsWith('['))
                {
                    using var doc = TryParseJson(raw, out _);
                    if (doc?.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        items.AddRange(doc.RootElement.EnumerateArray().Select(e => e.Clone()));
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string key, out JsonElement value)
    {
        if (element.TryGetProperty(key, out value))
        {
            return true;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private sealed class ToolWebSearchResultItemBuilder
    {
        private readonly int _index;
        private readonly string _title;
        private readonly string _url;
        private readonly bool _isSafeLink;
        private readonly string? _fullContentNote;
        private readonly StringBuilder _snippet = new();

        public ToolWebSearchResultItemBuilder(int index, string title, string url, bool isSafeLink, string? fullContentNote)
        {
            _index = index;
            _title = title;
            _url = url;
            _isSafeLink = isSafeLink;
            _fullContentNote = fullContentNote;
        }

        public void AppendSnippet(string line)
        {
            if (_snippet.Length > 0)
            {
                _snippet.Append('\n');
            }

            _snippet.Append(line);
        }

        public ToolWebSearchResultItem Build() =>
            new(_index, _title, _url, _isSafeLink, _snippet.Length > 0 ? _snippet.ToString() : null, _fullContentNote);
    }

    [GeneratedRegex(@"^Loaded image '([^']+)' \((\d+)x(\d+),\s*([^,)]+)(?:,\s*~?(\d+)\s*vision tokens)?\)", RegexOptions.IgnoreCase)]
    private static partial Regex LoadedImageRegex();

    [GeneratedRegex(@"^\s*(\d+) \|(?: (.*))?$")]
    private static partial Regex ReadLinePrefixRegex();

    [GeneratedRegex(@"^Exit Code:\s*(-?\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExitCodePrefixRegex();

    [GeneratedRegex(@"wrote\s+(\d+)\s+bytes", RegexOptions.IgnoreCase)]
    private static partial Regex WroteBytesRegex();

    [GeneratedRegex(@"^Web search results for:\s*'(.*)'\s*\((\d+)\s+items?\):?$", RegexOptions.IgnoreCase)]
    private static partial Regex WebSearchHeaderRegex();

    [GeneratedRegex(@"^\[(\d+)\]\s+")]
    private static partial Regex WebSearchIndexPrefixRegex();

    [GeneratedRegex(@"\s+\[((?:full content:|[\d,]+\s*chars)[^\]]*)\]\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex WebSearchSuffixRegex();
}
