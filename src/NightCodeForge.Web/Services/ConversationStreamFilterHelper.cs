using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Aggregate counts for filterable items in a conversation turn stream.
/// </summary>
public readonly record struct ConversationStreamCounts(int ThinkingCount, int ToolCount, int ErrorCount);

/// <summary>
/// Mutable UI filter and bulk expand/collapse state shared by conversation stream viewers.
/// </summary>
public sealed class ConversationStreamFilterState
{
    public bool ShowThinking { get; set; } = true;
    public bool ShowTools { get; set; } = true;
    public bool ErrorsOnly { get; set; }

    /// <summary>
    /// Bulk override applied to collapsible reasoning and tool cards.
    /// Null preserves natural defaults (historical thinking collapsed, live thinking expanded, errored/running tools expanded).
    /// </summary>
    public bool? BulkExpandedOverride { get; private set; }

    /// <summary>
    /// Monotonically incremented whenever Expand All or Collapse All is triggered so Blazor keys can
    /// reliably override manual browser &lt;details&gt; toggles.
    /// </summary>
    public int ExpandGeneration { get; private set; }

    public bool HasActiveFilter => !ShowThinking || !ShowTools || ErrorsOnly;

    public void ToggleThinking() => ShowThinking = !ShowThinking;

    public void ToggleTools() => ShowTools = !ShowTools;

    public void ToggleErrorsOnly()
    {
        ErrorsOnly = !ErrorsOnly;
        if (ErrorsOnly)
        {
            ShowTools = true;
        }
    }

    public void ExpandAll()
    {
        BulkExpandedOverride = true;
        ExpandGeneration++;
    }

    public void CollapseAll()
    {
        BulkExpandedOverride = false;
        ExpandGeneration++;
    }

    public void ResetFilters()
    {
        ShowThinking = true;
        ShowTools = true;
        ErrorsOnly = false;
    }

    /// <summary>
    /// Resolves whether a reasoning trace &lt;details&gt; element should render open.
    /// Historical reasoning traces default to collapsed; only actively live-streaming traces default to expanded.
    /// </summary>
    public bool ResolveThinkingExpanded(bool isLiveStreaming) =>
        BulkExpandedOverride ?? isLiveStreaming;
}

/// <summary>
/// Pure presentation helper for conversation stream visibility filtering, counters, jump targets,
/// and visual inspection image chip matching.
/// </summary>
public static class ConversationStreamFilterHelper
{
    private const int ShortShaLength = 12;

    public const string StageLiveMessageElementId = "scv-live-message";
    public const string IdeationLiveMessageElementId = "ideation-live-message";

    public static string GetStageTurnElementId(int turnId) => $"scv-turn-{turnId}";

    public static string GetIdeationMessageElementId(int messageIndex) => $"ideation-msg-{messageIndex}";

    public static ConversationStreamCounts CountStageTurns(
        IReadOnlyList<ConversationTurn> turns,
        IReadOnlyDictionary<int, ConversationTurn> mergedResults,
        IReadOnlySet<int> hiddenResults,
        bool hasLiveThinking = false,
        bool hasLiveRunningTool = false)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(mergedResults);
        ArgumentNullException.ThrowIfNull(hiddenResults);

        var thinkingCount = hasLiveThinking ? 1 : 0;
        var toolCount = 0;
        var errorCount = 0;
        var matchedLiveToolInTurns = false;

        foreach (var turn in turns)
        {
            if (hiddenResults.Contains(turn.Id))
            {
                continue;
            }

            switch (turn.Role)
            {
                case StageTurnRole.Thinking:
                    thinkingCount++;
                    break;

                case StageTurnRole.Assistant:
                    if (!string.IsNullOrWhiteSpace(turn.ThinkingTrace))
                    {
                        thinkingCount++;
                    }
                    break;

                case StageTurnRole.Tool:
                case StageTurnRole.ToolResult:
                    if (turn.Role == StageTurnRole.ToolResult &&
                        string.Equals(turn.ToolName, CanonicalToolNames.Ask, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    var pairedResult = mergedResults.TryGetValue(turn.Id, out var r) ? r : null;
                    var isAskError = StageConversationParser.IsAskError(turn, pairedResult);
                    var isAskCard = StageConversationParser.IsAskToolTurn(turn) && !isAskError;
                    if (isAskCard)
                    {
                        break;
                    }

                    toolCount++;
                    if (isAskError || turn.IsError || (pairedResult?.IsError ?? false))
                    {
                        errorCount++;
                    }

                    if (turn.Role == StageTurnRole.Tool && string.IsNullOrEmpty(turn.ToolResult))
                    {
                        matchedLiveToolInTurns = true;
                    }
                    break;
            }
        }

        if (hasLiveRunningTool && !matchedLiveToolInTurns)
        {
            toolCount++;
        }

        return new ConversationStreamCounts(thinkingCount, toolCount, errorCount);
    }

    public static bool ShouldShowStageTurn(
        ConversationTurn turn,
        ConversationTurn? pairedResult,
        bool isAskCard,
        bool isAskError,
        ConversationStreamFilterState state)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(state);

        if (state.ErrorsOnly)
        {
            if (turn.Role is StageTurnRole.Tool or StageTurnRole.ToolResult)
            {
                if (isAskCard)
                {
                    return false;
                }

                var isToolError = isAskError || turn.IsError || (pairedResult?.IsError ?? false);
                return state.ShowTools && isToolError;
            }

            return false;
        }

        return turn.Role switch
        {
            StageTurnRole.Thinking => state.ShowThinking,
            StageTurnRole.Tool or StageTurnRole.ToolResult => isAskCard || state.ShowTools,
            _ => true
        };
    }

    public static bool ShouldShowStageInlineThinking(bool hasThinkingTrace, ConversationStreamFilterState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return hasThinkingTrace && state.ShowThinking && !state.ErrorsOnly;
    }

    public static ConversationStreamCounts CountIdeationMessages(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ChatContentPart> liveParts,
        bool isGenerating)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(liveParts);

        var thinkingCount = 0;
        var toolCount = 0;
        var errorCount = 0;

        foreach (var msg in messages)
        {
            if (msg.Parts is { Count: > 0 })
            {
                AccumulatePartCounts(msg.Parts, ref thinkingCount, ref toolCount, ref errorCount);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(msg.ThinkingTrace))
                {
                    thinkingCount++;
                }

                if (msg.ToolCalls is { Count: > 0 })
                {
                    foreach (var tool in msg.ToolCalls)
                    {
                        toolCount++;
                        if (tool.IsError)
                        {
                            errorCount++;
                        }
                    }
                }
            }
        }

        if (isGenerating && liveParts.Count > 0)
        {
            AccumulatePartCounts(liveParts, ref thinkingCount, ref toolCount, ref errorCount);
        }

        return new ConversationStreamCounts(thinkingCount, toolCount, errorCount);
    }

    private static void AccumulatePartCounts(
        IReadOnlyList<ChatContentPart> parts,
        ref int thinkingCount,
        ref int toolCount,
        ref int errorCount)
    {
        foreach (var part in parts)
        {
            switch (part)
            {
                case ThinkingContentPart tp when !string.IsNullOrWhiteSpace(tp.Thinking):
                    thinkingCount++;
                    break;

                case ToolCallContentPart tcp:
                    toolCount++;
                    if (tcp.ToolCall.IsError)
                    {
                        errorCount++;
                    }
                    break;
            }
        }
    }

    public static bool ShouldShowIdeationPart(ChatContentPart part, ConversationStreamFilterState state)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(state);

        return part switch
        {
            ThinkingContentPart tp => !string.IsNullOrWhiteSpace(tp.Thinking) && state.ShowThinking && !state.ErrorsOnly,
            ToolCallContentPart tcp => state.ShowTools && (!state.ErrorsOnly || tcp.ToolCall.IsError),
            TextContentPart text => !string.IsNullOrWhiteSpace(text.Text) && !state.ErrorsOnly,
            _ => !state.ErrorsOnly
        };
    }

    public static bool ShouldShowIdeationMessage(ChatMessage msg, ConversationStreamFilterState state)
    {
        ArgumentNullException.ThrowIfNull(msg);
        ArgumentNullException.ThrowIfNull(state);

        if (msg.Parts is { Count: > 0 })
        {
            return msg.Parts.Any(p => ShouldShowIdeationPart(p, state)) ||
                   (!state.ErrorsOnly && msg.AttachmentChips is { Count: > 0 });
        }

        var hasThinking = !string.IsNullOrWhiteSpace(msg.ThinkingTrace) && state.ShowThinking && !state.ErrorsOnly;
        var hasTools = msg.ToolCalls is { Count: > 0 } &&
                       state.ShowTools &&
                       (!state.ErrorsOnly || msg.ToolCalls.Any(t => t.IsError));
        var hasContent = !string.IsNullOrEmpty(msg.Content) && !state.ErrorsOnly;
        var hasChips = msg.AttachmentChips is { Count: > 0 } && !state.ErrorsOnly;

        return hasThinking || hasTools || hasContent || hasChips;
    }

    public static string? FindLatestAssistantStageTurnElementId(
        IReadOnlyList<ConversationTurn> turns,
        IReadOnlyDictionary<int, ConversationTurn> mergedResults,
        IReadOnlySet<int> hiddenResults,
        ConversationStreamFilterState state,
        bool hasLiveMessage = false)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(mergedResults);
        ArgumentNullException.ThrowIfNull(hiddenResults);
        ArgumentNullException.ThrowIfNull(state);

        if (hasLiveMessage && !state.ErrorsOnly)
        {
            return StageLiveMessageElementId;
        }

        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var turn = turns[i];
            if (hiddenResults.Contains(turn.Id))
            {
                continue;
            }

            if (turn.Role == StageTurnRole.Assistant && !state.ErrorsOnly)
            {
                return GetStageTurnElementId(turn.Id);
            }

            if (state.ErrorsOnly && turn.Role is StageTurnRole.Tool or StageTurnRole.ToolResult)
            {
                var paired = mergedResults.TryGetValue(turn.Id, out var r) ? r : null;
                var isAskError = StageConversationParser.IsAskError(turn, paired);
                var isAskCard = StageConversationParser.IsAskToolTurn(turn) && !isAskError;
                if (ShouldShowStageTurn(turn, paired, isAskCard, isAskError, state))
                {
                    return GetStageTurnElementId(turn.Id);
                }
            }
        }

        return null;
    }

    public static string? FindLatestAssistantIdeationMessageElementId(
        IReadOnlyList<ChatMessage> messages,
        ConversationStreamFilterState state,
        bool isGenerating = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(state);

        if (isGenerating && !state.ErrorsOnly)
        {
            return IdeationLiveMessageElementId;
        }

        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var msg = messages[i];
            if (!ShouldShowIdeationMessage(msg, state))
            {
                continue;
            }

            if (state.ErrorsOnly || msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
            {
                return GetIdeationMessageElementId(i);
            }
        }

        return null;
    }

    /// <summary>
    /// Matches a serialized visual inspection image reference against workspace attachments by SHA-256
    /// or normalized source path (resolved virtual path, relative path, markdown path, or source ref).
    /// </summary>
    public static TaskAttachment? TryMatchAttachment(
        ConversationHistorySerializer.SerializedImageRef? imageRef,
        IReadOnlyList<TaskAttachment>? attachments)
    {
        if (imageRef == null || attachments is not { Count: > 0 })
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(imageRef.Sha256))
        {
            var refSha = imageRef.Sha256.Trim();
            var shaMatch = attachments.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.Sha256) &&
                string.Equals(a.Sha256.Trim(), refSha, StringComparison.OrdinalIgnoreCase));
            if (shaMatch != null)
            {
                return shaMatch;
            }
        }

        var normalizedSourcePath = NormalizePathForMatch(imageRef.SourcePath);
        if (string.IsNullOrEmpty(normalizedSourcePath))
        {
            return null;
        }

        foreach (var attachment in attachments)
        {
            var virtualPath = NormalizePathForMatch(AttachmentDigestFormatter.ResolveVirtualAttachmentPath(attachment));
            if (!string.IsNullOrEmpty(virtualPath) &&
                string.Equals(virtualPath, normalizedSourcePath, StringComparison.OrdinalIgnoreCase))
            {
                return attachment;
            }

            var relativePath = NormalizePathForMatch(attachment.RelativePath);
            if (!string.IsNullOrEmpty(relativePath))
            {
                if (string.Equals(relativePath, normalizedSourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    return attachment;
                }

                var prefixedRel = NormalizePathForMatch($"{AttachmentConstants.VirtualAttachmentsMountPath}/{relativePath}");
                if (string.Equals(prefixedRel, normalizedSourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    return attachment;
                }
            }

            var markdownPath = NormalizePathForMatch(attachment.MarkdownPath);
            if (!string.IsNullOrEmpty(markdownPath) &&
                string.Equals(markdownPath, normalizedSourcePath, StringComparison.OrdinalIgnoreCase))
            {
                return attachment;
            }

            var sourceRef = NormalizePathForMatch(attachment.SourceRef);
            if (!string.IsNullOrEmpty(sourceRef) &&
                string.Equals(sourceRef, normalizedSourcePath, StringComparison.OrdinalIgnoreCase))
            {
                return attachment;
            }
        }

        return null;
    }

    public static string FormatVisualChipLabel(ConversationHistorySerializer.SerializedImageRef imageRef)
    {
        ArgumentNullException.ThrowIfNull(imageRef);
        return string.IsNullOrWhiteSpace(imageRef.SourcePath) ? imageRef.MediaType : imageRef.SourcePath;
    }

    public static string FormatSha256Short(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return "Unavailable";
        }

        var trimmed = sha256.Trim();
        return trimmed.Length <= ShortShaLength ? trimmed : $"{trimmed[..ShortShaLength]}…";
    }

    private static string NormalizePathForMatch(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Trim().Replace('\\', '/').TrimEnd('/');
    }
}
