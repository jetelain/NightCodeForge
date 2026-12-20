using Microsoft.AspNetCore.Components;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pure C# presentation helpers for interactive agent question cards and option chips.
/// </summary>
public static class QuestionPresentationHelper
{
    public const int CompactOptionMaxLength = 56;
    public const string LongOptionCssClass = "agent-option-chip-multiline";

    /// <summary>
    /// Returns <c>true</c> when an option exceeds <see cref="CompactOptionMaxLength"/> or contains a line break,
    /// signaling that it should render as a left-aligned wrapped card button rather than a compact pill.
    /// </summary>
    public static bool IsLongOrMultilineOption(string? optionText)
    {
        if (string.IsNullOrEmpty(optionText))
        {
            return false;
        }

        var trimmed = optionText.Trim();
        return trimmed.Length > CompactOptionMaxLength ||
               trimmed.Contains('\n', StringComparison.Ordinal) ||
               trimmed.Contains('\r', StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the CSS layout modifier class for an option button based on its text length and line breaks.
    /// </summary>
    public static string GetOptionLayoutCssClass(string? optionText) =>
        IsLongOrMultilineOption(optionText) ? LongOptionCssClass : string.Empty;

    /// <summary>
    /// Formats an option label as safe inline HTML (supporting <c>code</c>, <c>strong</c>, <c>em</c>, <c>br</c>)
    /// with zero nested <c>&lt;a&gt;</c> or <c>&lt;p&gt;</c> tags.
    /// </summary>
    public static string FormatOptionHtml(string? optionText) =>
        MarkdownHelper.ToSafeInlineHtml(optionText);

    /// <summary>
    /// Formats an option label as a safe inline Blazor <see cref="MarkupString"/> for rendering inside <c>&lt;button&gt;</c>.
    /// </summary>
    public static MarkupString FormatOptionMarkup(string? optionText) =>
        MarkdownHelper.ToSafeInlineMarkupString(optionText);

    /// <summary>
    /// Builds the Task Inspector link for a question card's external task context header,
    /// prefixing with <c>/w/{workspaceId}/</c> when a positive workspace ID is provided.
    /// </summary>
    public static string BuildTaskInspectorUrl(int? workspaceId, int taskId) =>
        WorkspaceUrlHelper.BuildPath(workspaceId, $"inspector/{taskId}");
}
