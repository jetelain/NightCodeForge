using System.IO;
using System.Net;
using System.Text;
using Markdig;
using Markdig.Extensions.GenericAttributes;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.TaskLists;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.AspNetCore.Components;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Thread-safe markdown to HTML conversion helper using Markdig with advanced extensions,
/// raw HTML disabled, generic attribute parsing removed, context-aware link rewriting, and unsafe URL schemes stripped.
/// </summary>
public static class MarkdownHelper
{
    private const string HttpScheme = "http";
    private const string HttpsScheme = "https";
    private const string MailtoScheme = "mailto";
    private const int MaxInlineAstDepth = 64;
    private const string InlineLineBreakHtml = "<br />";
    private const string InlineParagraphBreakHtml = "<br /><br />";

    private static readonly MarkdownPipeline ParsePipeline = BuildParsePipeline();

    /// <summary>
    /// Converts markdown text into rendered HTML without workspace link rewriting.
    /// </summary>
    public static string ToHtml(string? markdown) => ToHtml(markdown, context: null);

    /// <summary>
    /// Converts markdown text into rendered HTML using an optional <see cref="MarkdownLinkContext"/>
    /// to rewrite workspace, memory, task, and repository links.
    /// </summary>
    public static string ToHtml(string? markdown, MarkdownLinkContext? context)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var document = Markdown.Parse(markdown, ParsePipeline);
        ProcessDocumentLinks(document, context);

        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        ParsePipeline.Setup(renderer);
        renderer.Render(document);
        writer.Flush();
        return writer.ToString();
    }

    /// <summary>
    /// Converts markdown text into a Blazor MarkupString for safe HTML rendering in templates.
    /// </summary>
    public static MarkupString ToMarkupString(string? markdown) => new(ToHtml(markdown, context: null));

    /// <summary>
    /// Converts markdown text into a Blazor MarkupString using an optional <see cref="MarkdownLinkContext"/>.
    /// </summary>
    public static MarkupString ToMarkupString(string? markdown, MarkdownLinkContext? context) =>
        new(ToHtml(markdown, context));

    /// <summary>
    /// Converts markdown text into button-safe inline HTML (<c>code</c>, <c>strong</c>, <c>em</c>, <c>br</c>)
    /// while strictly forbidding block <c>&lt;p&gt;</c> wrappers and interactive <c>&lt;a&gt;</c>/<c>&lt;img&gt;</c> tags.
    /// </summary>
    public static string ToSafeInlineHtml(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var document = Markdown.Parse(markdown, ParsePipeline);
        var sb = new StringBuilder(markdown.Length + 16);
        WriteSafeInlineBlocks(document, sb, InlineParagraphBreakHtml, depth: 0);
        return sb.ToString();
    }

    /// <summary>
    /// Converts markdown text into a button-safe inline Blazor <see cref="MarkupString"/>.
    /// </summary>
    public static MarkupString ToSafeInlineMarkupString(string? markdown) => new(ToSafeInlineHtml(markdown));

    private static void WriteSafeInlineBlocks(ContainerBlock container, StringBuilder sb, string blockSeparator, int depth)
    {
        if (depth >= MaxInlineAstDepth)
        {
            return;
        }

        var wroteAny = false;
        foreach (var block in container)
        {
            var blockSb = new StringBuilder();
            WriteSafeInlineBlock(block, blockSb, depth + 1);
            if (blockSb.Length == 0)
            {
                continue;
            }

            if (wroteAny)
            {
                sb.Append(blockSeparator);
            }

            sb.Append(blockSb);
            wroteAny = true;
        }
    }

    private static void WriteSafeInlineBlock(Block block, StringBuilder sb, int depth)
    {
        if (depth >= MaxInlineAstDepth)
        {
            return;
        }

        switch (block)
        {
            case HeadingBlock heading:
                if (heading.Inline != null)
                {
                    sb.Append("<strong>");
                    WriteSafeInlines(heading.Inline, sb, depth + 1);
                    sb.Append("</strong>");
                }
                break;

            case ParagraphBlock paragraph:
                if (paragraph.Inline != null)
                {
                    WriteSafeInlines(paragraph.Inline, sb, depth + 1);
                }
                break;

            case CodeBlock codeBlock:
                var trimmedCode = codeBlock.Lines.ToString().TrimEnd('\r', '\n');
                if (!string.IsNullOrEmpty(trimmedCode))
                {
                    sb.Append("<code>");
                    AppendEncodedLinesWithBreaks(trimmedCode, sb);
                    sb.Append("</code>");
                }
                break;

            case HtmlBlock htmlBlock:
                var rawHtml = htmlBlock.Lines.ToString().TrimEnd('\r', '\n');
                if (!string.IsNullOrEmpty(rawHtml))
                {
                    AppendEncodedLinesWithBreaks(rawHtml, sb);
                }
                break;

            case ContainerBlock childContainer:
                WriteSafeInlineBlocks(childContainer, sb, InlineLineBreakHtml, depth + 1);
                break;

            case LeafBlock leaf:
                if (leaf.Inline != null)
                {
                    WriteSafeInlines(leaf.Inline, sb, depth + 1);
                }
                else
                {
                    var leafText = leaf.Lines.ToString().TrimEnd('\r', '\n');
                    if (!string.IsNullOrEmpty(leafText))
                    {
                        AppendEncodedLinesWithBreaks(leafText, sb);
                    }
                }
                break;
        }
    }

    private static void AppendEncodedLinesWithBreaks(string text, StringBuilder sb)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(InlineLineBreakHtml);
            }

            sb.Append(WebUtility.HtmlEncode(lines[i]));
        }
    }

    private static void WriteSafeInlines(ContainerInline container, StringBuilder sb, int depth)
    {
        if (depth >= MaxInlineAstDepth)
        {
            return;
        }

        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    sb.Append(WebUtility.HtmlEncode(literal.Content.ToString()));
                    break;

                case CodeInline code:
                    sb.Append("<code>");
                    sb.Append(WebUtility.HtmlEncode(code.Content));
                    sb.Append("</code>");
                    break;

                case LineBreakInline:
                    sb.Append(InlineLineBreakHtml);
                    break;

                case EmphasisInline emphasis:
                    WriteSafeEmphasis(emphasis, sb, depth + 1);
                    break;

                case LinkInline link:
                    // Never emit interactive <a> or <img> inside <button>; unwrap to child text.
                    WriteSafeInlines(link, sb, depth + 1);
                    break;

                case AutolinkInline autolink:
                    sb.Append(WebUtility.HtmlEncode(autolink.Url));
                    break;

                case HtmlInline htmlInline:
                    sb.Append(WebUtility.HtmlEncode(htmlInline.Tag));
                    break;

                case HtmlEntityInline entity:
                    sb.Append(WebUtility.HtmlEncode(entity.Transcoded.ToString()));
                    break;

                case TaskList taskList:
                    sb.Append(taskList.Checked ? "[x]" : "[ ]");
                    break;

                case MathInline math:
                    var mathDelim = new string('$', Math.Max(1, math.DelimiterCount));
                    sb.Append(mathDelim);
                    sb.Append(WebUtility.HtmlEncode(math.Content.ToString()));
                    sb.Append(mathDelim);
                    break;

                case ContainerInline childContainer:
                    WriteSafeInlines(childContainer, sb, depth + 1);
                    break;
            }
        }
    }

    private static void WriteSafeEmphasis(EmphasisInline emphasis, StringBuilder sb, int depth)
    {
        if (emphasis.DelimiterChar is '*' or '_')
        {
            if (emphasis.DelimiterCount == 3)
            {
                sb.Append("<strong><em>");
                WriteSafeInlines(emphasis, sb, depth);
                sb.Append("</em></strong>");
                return;
            }

            var tag = emphasis.DelimiterCount >= 2 ? "strong" : "em";
            sb.Append('<').Append(tag).Append('>');
            WriteSafeInlines(emphasis, sb, depth);
            sb.Append("</").Append(tag).Append('>');
            return;
        }

        if (emphasis.DelimiterChar == '~' && emphasis.DelimiterCount == 2)
        {
            sb.Append("<del>");
            WriteSafeInlines(emphasis, sb, depth);
            sb.Append("</del>");
            return;
        }

        var marker = WebUtility.HtmlEncode(new string(emphasis.DelimiterChar, Math.Max(1, emphasis.DelimiterCount)));
        sb.Append(marker);
        WriteSafeInlines(emphasis, sb, depth);
        sb.Append(marker);
    }

    private static MarkdownPipeline BuildParsePipeline()
    {
        var builder = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .UseSoftlineBreakAsHardlineBreak()
            .DisableHtml();

        // Prevent `{onclick=...}` / `{onerror=...}` generic attribute injection into rendered elements.
        builder.Extensions.TryRemove<GenericAttributesExtension>();
        return builder.Build();
    }

    private static void ProcessDocumentLinks(MarkdownDocument document, MarkdownLinkContext? context)
    {
        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case LinkInline link:
                    ProcessLinkInline(link, context);
                    break;

                case AutolinkInline autolink when !IsSafeUrl(autolink.Url, isImage: false):
                    autolink.Url = string.Empty;
                    break;
            }
        }
    }

    private static void ProcessLinkInline(LinkInline link, MarkdownLinkContext? context)
    {
        var rawUrl = link.GetDynamicUrl != null ? (link.GetDynamicUrl() ?? link.Url) : link.Url;

        if (link.IsImage || context == null)
        {
            if (!IsSafeUrl(rawUrl, link.IsImage))
            {
                link.Url = string.Empty;
                link.GetDynamicUrl = null;
            }

            return;
        }

        var resolution = MarkdownLinkBuilder.ResolveLink(rawUrl, context);
        switch (resolution.Kind)
        {
            case MarkdownLinkResolutionKind.Neutralized:
                link.Url = string.Empty;
                link.GetDynamicUrl = null;
                break;

            case MarkdownLinkResolutionKind.Rewritten:
                if (IsSafeUrl(resolution.TargetUrl, isImage: false))
                {
                    link.Url = resolution.TargetUrl;
                }
                else
                {
                    link.Url = string.Empty;
                }

                link.GetDynamicUrl = null;
                break;

            case MarkdownLinkResolutionKind.Unchanged:
            default:
                if (!IsSafeUrl(rawUrl, isImage: false))
                {
                    link.Url = string.Empty;
                    link.GetDynamicUrl = null;
                }

                break;
        }
    }

    internal static bool IsSafeUrl(string? url, bool isImage)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        // Decode residual HTML entities and strip control/whitespace characters to defeat `java\tscript:` obfuscation.
        var decoded = WebUtility.HtmlDecode(url);
        var sb = new StringBuilder(decoded.Length);
        foreach (var ch in decoded)
        {
            if (ch > 0x20 && ch != 0x7F)
            {
                sb.Append(ch);
            }
        }

        var candidate = sb.ToString();
        if (candidate.Length == 0)
        {
            return true;
        }

        var colonIndex = candidate.IndexOf(':');
        if (colonIndex < 0)
        {
            return true;
        }

        var slashIndex = candidate.IndexOf('/');
        var queryIndex = candidate.IndexOf('?');
        var fragmentIndex = candidate.IndexOf('#');
        if ((slashIndex >= 0 && slashIndex < colonIndex) ||
            (queryIndex >= 0 && queryIndex < colonIndex) ||
            (fragmentIndex >= 0 && fragmentIndex < colonIndex))
        {
            return true;
        }

        var scheme = candidate[..colonIndex];
        return string.Equals(scheme, HttpScheme, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(scheme, HttpsScheme, StringComparison.OrdinalIgnoreCase) ||
               (!isImage && string.Equals(scheme, MailtoScheme, StringComparison.OrdinalIgnoreCase));
    }
}
