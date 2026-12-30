using System.Globalization;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Entry pairing an original message content part index with its part instance.
/// </summary>
public readonly record struct IdeationTurnPartEntry(int PartIndex, ChatContentPart Part);

/// <summary>
/// Renderable segment inside an Ideation assistant message turn.
/// When <see cref="IsActivityGroup"/> is true, <see cref="Entries"/> holds consecutive
/// exploration reasoning traces and tool calls folded behind a single collapsible summary.
/// </summary>
public sealed record IdeationMessageSegment(
    bool IsActivityGroup,
    IReadOnlyList<IdeationTurnPartEntry> Entries,
    string SummaryText,
    int ToolCallCount,
    int ReasoningTraceCount,
    long TotalDurationMs,
    int ErrorCount);

/// <summary>
/// Renderable group of legacy tool calls on messages that do not carry structured <see cref="ChatMessage.Parts"/>.
/// </summary>
public sealed record IdeationLegacyToolGroup(
    bool IsActivityGroup,
    IReadOnlyList<IdeationToolCallViewModel> ToolCalls,
    string SummaryText,
    long TotalDurationMs,
    int ErrorCount);

/// <summary>
/// Pure helper that groups consecutive exploration reasoning traces and tool calls
/// inside completed Ideation assistant turns while preserving live turns, single-tool turns,
/// backlog mutation cards, and error-filter visibility.
/// </summary>
public static class IdeationActivityGroupHelper
{
    public const int MinGroupSize = 2;

    public static bool ShouldGroupBeExpanded(bool? bulkExpandedOverride) =>
        bulkExpandedOverride ?? false;

    public static IReadOnlyList<IdeationMessageSegment> GroupParts(
        IReadOnlyList<ChatContentPart> parts,
        ConversationStreamFilterState filterState,
        bool isLiveStreaming)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(filterState);

        var result = new List<IdeationMessageSegment>();
        var canFold = !isLiveStreaming && !filterState.ErrorsOnly;
        var run = new List<IdeationTurnPartEntry>();

        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (!ConversationStreamFilterHelper.ShouldShowIdeationPart(part, filterState))
            {
                continue;
            }

            if (canFold && IsFoldableExplorationPart(part))
            {
                run.Add(new IdeationTurnPartEntry(i, part));
                continue;
            }

            FlushRun(run, result);
            result.Add(CreateSingleEntrySegment(new IdeationTurnPartEntry(i, part)));
        }

        FlushRun(run, result);
        return result;
    }

    public static IReadOnlyList<IdeationLegacyToolGroup> GroupLegacyToolCalls(
        IReadOnlyList<IdeationToolCallViewModel> toolCalls,
        ConversationStreamFilterState filterState)
    {
        ArgumentNullException.ThrowIfNull(toolCalls);
        ArgumentNullException.ThrowIfNull(filterState);

        if (!filterState.ShowTools || toolCalls.Count == 0)
        {
            return Array.Empty<IdeationLegacyToolGroup>();
        }

        var visibleTools = filterState.ErrorsOnly
            ? toolCalls.Where(t => t.IsError).ToList()
            : toolCalls.ToList();

        if (visibleTools.Count == 0)
        {
            return Array.Empty<IdeationLegacyToolGroup>();
        }

        var result = new List<IdeationLegacyToolGroup>();
        if (filterState.ErrorsOnly)
        {
            foreach (var tool in visibleTools)
            {
                result.Add(new IdeationLegacyToolGroup(
                    IsActivityGroup: false,
                    ToolCalls: [tool],
                    SummaryText: string.Empty,
                    TotalDurationMs: Math.Max(0, tool.DurationMs),
                    ErrorCount: tool.IsError ? 1 : 0));
            }
            return result;
        }

        var run = new List<IdeationToolCallViewModel>();
        foreach (var tool in visibleTools)
        {
            if (!BacklogMutationCardParser.IsBacklogMutationTool(tool.ToolName))
            {
                run.Add(tool);
                continue;
            }

            FlushLegacyRun(run, result);
            result.Add(new IdeationLegacyToolGroup(
                IsActivityGroup: false,
                ToolCalls: [tool],
                SummaryText: string.Empty,
                TotalDurationMs: Math.Max(0, tool.DurationMs),
                ErrorCount: tool.IsError ? 1 : 0));
        }

        FlushLegacyRun(run, result);
        return result;
    }

    public static bool IsFoldableExplorationPart(ChatContentPart part)
    {
        ArgumentNullException.ThrowIfNull(part);

        return part switch
        {
            ThinkingContentPart tp => !string.IsNullOrWhiteSpace(tp.Thinking),
            ToolCallContentPart tcp => !BacklogMutationCardParser.IsBacklogMutationTool(tcp.ToolCall.ToolName),
            _ => false
        };
    }

    public static string FormatSummary(
        int toolCallCount,
        int reasoningTraceCount,
        long totalDurationMs,
        int errorCount)
    {
        var details = new List<string>(2);
        if (toolCallCount > 0)
        {
            details.Add(toolCallCount == 1 ? "1 tool call" : $"{toolCallCount} tool calls");
        }

        if (reasoningTraceCount > 0)
        {
            details.Add(reasoningTraceCount == 1 ? "1 reasoning trace" : $"{reasoningTraceCount} reasoning traces");
        }

        var summary = details.Count > 0
            ? $"Explored codebase — {string.Join(", ", details)}"
            : "Explored codebase";

        if (totalDurationMs > 0)
        {
            summary = $"{summary} ({FormatDuration(totalDurationMs)})";
        }

        if (errorCount > 0)
        {
            summary = $"{summary} · {errorCount} failed";
        }

        return summary;
    }

    public static string FormatDuration(long durationMs)
    {
        if (durationMs < 1000)
        {
            return $"{durationMs}ms";
        }

        if (durationMs < 60_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{durationMs / 1000.0:0.0}s");
        }

        var minutes = durationMs / 60_000;
        var seconds = (durationMs % 60_000) / 1000;
        return $"{minutes}m {seconds}s";
    }

    private static void FlushRun(List<IdeationTurnPartEntry> run, List<IdeationMessageSegment> result)
    {
        if (run.Count == 0)
        {
            return;
        }

        if (run.Count < MinGroupSize)
        {
            foreach (var entry in run)
            {
                result.Add(CreateSingleEntrySegment(entry));
            }
            run.Clear();
            return;
        }

        var toolCount = 0;
        var thinkCount = 0;
        long totalDurationMs = 0;
        var errorCount = 0;

        foreach (var entry in run)
        {
            switch (entry.Part)
            {
                case ThinkingContentPart:
                    thinkCount++;
                    break;
                case ToolCallContentPart tcp:
                    toolCount++;
                    totalDurationMs += Math.Max(0, tcp.ToolCall.DurationMs);
                    if (tcp.ToolCall.IsError)
                    {
                        errorCount++;
                    }
                    break;
            }
        }

        var snapshot = run.ToArray();
        run.Clear();
        result.Add(new IdeationMessageSegment(
            IsActivityGroup: true,
            Entries: snapshot,
            SummaryText: FormatSummary(toolCount, thinkCount, totalDurationMs, errorCount),
            ToolCallCount: toolCount,
            ReasoningTraceCount: thinkCount,
            TotalDurationMs: totalDurationMs,
            ErrorCount: errorCount));
    }

    private static void FlushLegacyRun(List<IdeationToolCallViewModel> run, List<IdeationLegacyToolGroup> result)
    {
        if (run.Count == 0)
        {
            return;
        }

        if (run.Count < MinGroupSize)
        {
            foreach (var tool in run)
            {
                result.Add(new IdeationLegacyToolGroup(
                    IsActivityGroup: false,
                    ToolCalls: [tool],
                    SummaryText: string.Empty,
                    TotalDurationMs: Math.Max(0, tool.DurationMs),
                    ErrorCount: tool.IsError ? 1 : 0));
            }
            run.Clear();
            return;
        }

        long totalDurationMs = 0;
        var errorCount = 0;
        foreach (var tool in run)
        {
            totalDurationMs += Math.Max(0, tool.DurationMs);
            if (tool.IsError)
            {
                errorCount++;
            }
        }

        var snapshot = run.ToArray();
        run.Clear();
        result.Add(new IdeationLegacyToolGroup(
            IsActivityGroup: true,
            ToolCalls: snapshot,
            SummaryText: FormatSummary(snapshot.Length, 0, totalDurationMs, errorCount),
            TotalDurationMs: totalDurationMs,
            ErrorCount: errorCount));
    }

    private static IdeationMessageSegment CreateSingleEntrySegment(IdeationTurnPartEntry entry)
    {
        var toolCount = entry.Part is ToolCallContentPart ? 1 : 0;
        var thinkCount = entry.Part is ThinkingContentPart ? 1 : 0;
        var duration = entry.Part is ToolCallContentPart tcp ? Math.Max(0, tcp.ToolCall.DurationMs) : 0;
        var errorCount = entry.Part is ToolCallContentPart errTcp && errTcp.ToolCall.IsError ? 1 : 0;

        return new IdeationMessageSegment(
            IsActivityGroup: false,
            Entries: [entry],
            SummaryText: string.Empty,
            ToolCallCount: toolCount,
            ReasoningTraceCount: thinkCount,
            TotalDurationMs: duration,
            ErrorCount: errorCount);
    }
}
