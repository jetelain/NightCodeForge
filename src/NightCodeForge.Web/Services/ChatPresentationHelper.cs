using System.Text.Json;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Presentation service extracting tool icon mapping, payload previews, and role metadata
/// to standardize conversational chat bubble styling across Ideation, Task Inspector, and Transcripts.
/// </summary>
public static class ChatPresentationHelper
{
    // Canonical element IDs
    public const string ChatMessagesContainerId = "chatMessagesContainer";
    public const string ChatScrollToBottomBtnId = "chatScrollToBottomBtn";
    public const string StageConversationContainerId = "stageConversationContainer";
    public const string StageConversationScrollBtnId = "stageConversationScrollBottomBtn";

    // Viewport selectors
    public const string MainContentScrollSelector = ".forge-main-content";

    // Follow-trail accessibility & tooltip text
    public const string FollowTrailTooltip = "Scroll to latest turns and reasoning";
    public const string FollowTrailAriaLabel = "Scroll to latest messages";
    public const string FollowTrailButtonText = "↓";

    public static string GetToolIcon(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return "⚙️";

        var canonical = ToolCallPresentationParser.ResolveCanonicalToolName(toolName);
        if (canonical != null)
        {
            return canonical switch
            {
                Core.Domain.CanonicalToolNames.Bash => "⚡",
                Core.Domain.CanonicalToolNames.Read => "📄",
                Core.Domain.CanonicalToolNames.Write => "📝",
                Core.Domain.CanonicalToolNames.Edit => "✏️",
                Core.Domain.CanonicalToolNames.WebSearch => "🌐",
                Core.Domain.CanonicalToolNames.ProposeTasks => "📋",
                Core.Domain.CanonicalToolNames.Ask => "❓",
                Core.Domain.CanonicalToolNames.RequestChanges => "📝",
                Core.Domain.CanonicalToolNames.LoadSkill => "📚",
                Core.Domain.CanonicalToolNames.ReadSkillResource => "📖",
                Core.Domain.CanonicalToolNames.RunSkillScript => "⚡",
                Core.Domain.CanonicalToolNames.GetTask => "📖",
                Core.Domain.CanonicalToolNames.EditTask => "📝",
                Core.Domain.CanonicalToolNames.SetTaskPriority => "🏷️",
                Core.Domain.CanonicalToolNames.ReworkPriorities => "🏷️",
                Core.Domain.CanonicalToolNames.RemoveTask => "🗑️",
                _ => "⚙️"
            };
        }

        var normalized = StripToolPrefix(toolName).ToLowerInvariant();
        return normalized switch
        {
            "grep_search" or "find_files" or "find" or "search" => "🔍",
            "list_dir" or "ls" or "list_directory" => "📁",
            "read_url_content" => "🌐",
            _ when normalized.Contains("git") => "🌿",
            _ => "⚙️"
        };
    }

    internal static string StripToolPrefix(string toolName)
    {
        var clean = toolName.Trim();
        var colonIdx = clean.LastIndexOf(':');
        if (colonIdx >= 0 && colonIdx + 1 < clean.Length)
        {
            clean = clean[(colonIdx + 1)..];
        }

        var dotIdx = clean.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < clean.Length)
        {
            clean = clean[(dotIdx + 1)..];
        }

        return clean;
    }

    public static string GetToolSummary(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return string.Empty;
        var trimmed = argumentsJson.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return $"({Truncate(trimmed, 45)})";
        }
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("command", out var cmd)) return $"({Truncate(cmd.GetString(), 45)})";
                if (root.TryGetProperty("CommandLine", out var cl)) return $"({Truncate(cl.GetString(), 45)})";
                if (root.TryGetProperty("path", out var path)) return $"({Truncate(path.GetString(), 45)})";
                if (root.TryGetProperty("AbsolutePath", out var ap)) return $"({Truncate(ap.GetString(), 45)})";
                if (root.TryGetProperty("TargetFile", out var tf)) return $"({Truncate(tf.GetString(), 45)})";
                if (root.TryGetProperty("query", out var query)) return $"(\"{Truncate(query.GetString(), 35)}\")";
                if (root.TryGetProperty("Query", out var q)) return $"(\"{Truncate(q.GetString(), 35)}\")";
                if (root.TryGetProperty("prompt", out var prompt)) return $"(\"{Truncate(prompt.GetString(), 35)}\")";
                if (root.TryGetProperty("Prompt", out var pr)) return $"(\"{Truncate(pr.GetString(), 35)}\")";
            }
        }
        catch (JsonException)
        {
            // If tool call arguments are incomplete or malformed JSON during streaming, return empty preview
        }
        return string.Empty;
    }

    public static string GetRoleIcon(string? role)
    {
        if (string.IsNullOrWhiteSpace(role)) return "💬";
        return role.ToLowerInvariant() switch
        {
            "user" => "👤",
            "assistant" => "🤖",
            "system" => "⚙️",
            "thinking" => "🧠",
            "tool" or "tool_call" => "⚙️",
            "tool_result" => "↳",
            "tool_error" => "❌",
            "optimization" or "compaction" => "⚡",
            "ask" => "❓",
            _ => "💬"
        };
    }

    public static string GetRoleAuthor(string? role)
    {
        if (string.IsNullOrWhiteSpace(role)) return "System";
        return role.ToLowerInvariant() switch
        {
            "user" => "User",
            "assistant" => "Agent",
            "system" => "System Directive",
            "thinking" => "Reasoning",
            "tool" or "tool_call" => "Tool Call",
            "tool_result" => "Tool Output",
            "tool_error" => "Tool Error",
            "optimization" or "compaction" => "Optimization",
            "ask" => "Agent Question",
            _ => role
        };
    }

    public static string GetRoleBubbleClass(string? role)
    {
        if (string.IsNullOrWhiteSpace(role)) return "system";
        return role.ToLowerInvariant() switch
        {
            "user" => "user",
            "assistant" => "assistant",
            "system" => "system",
            "thinking" => "assistant turn-thinking",
            "tool" or "tool_call" or "tool_result" => "assistant turn-tool",
            "tool_error" => "assistant turn-tool error",
            "optimization" or "compaction" => "assistant turn-optimization",
            _ => "assistant"
        };
    }

    public static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= maxLen ? value : value[..maxLen] + "...";
    }
}
