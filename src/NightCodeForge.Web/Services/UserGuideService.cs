using System.Net;
using System.Reflection;
using System.Text;
using Markdig;
using Markdig.Extensions.GenericAttributes;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Thread-safe singleton service that discovers, orders, parses, and renders embedded
/// <c>docs/guide/*.md</c> user guide chapters with zero database or workspace dependency.
/// </summary>
public sealed class UserGuideService : IUserGuideService
{
    private static readonly string[] GuideDirectorySegments = ["docs", "guide"];
    private static readonly MarkdownPipeline Pipeline = BuildPipeline();

    private readonly IReadOnlyList<UserGuideChapterSummary> _chapterSummaries;
    private readonly Dictionary<string, UserGuideChapter> _chaptersBySlug;

    /// <summary>
    /// Initializes the guide service by discovering embedded Markdown resources from the web assembly.
    /// </summary>
    public UserGuideService()
        : this(LoadEmbeddedGuideSources(typeof(UserGuideService).Assembly, UserGuideConstants.ResourcePrefix))
    {
    }

    private UserGuideService(IReadOnlyDictionary<string, string> markdownFiles)
    {
        ArgumentNullException.ThrowIfNull(markdownFiles);

        var orderedEntries = markdownFiles
            .OrderBy(kvp => IsReadmeFile(kvp.Key) ? 0 : 1)
            .ThenBy(kvp => kvp.Key, StringComparer.Ordinal)
            .ToList();

        var parsed = new List<(UserGuideChapterSummary Summary, string HtmlContent, IReadOnlyList<UserGuideTocEntry> Toc)>(orderedEntries.Count);

        for (var i = 0; i < orderedEntries.Count; i++)
        {
            var (fileName, markdown) = orderedEntries[i];
            var slug = DeriveSlug(fileName);
            var route = BuildChapterRoute(slug);

            var document = Markdown.Parse(markdown, Pipeline);
            var title = ExtractTitle(document, slug);
            var toc = ExtractTableOfContents(document);
            RewriteDocumentLinks(document);
            var html = RenderDocumentHtml(document);

            var summary = new UserGuideChapterSummary(slug, title, i, route);
            parsed.Add((summary, html, toc));
        }

        _chapterSummaries = parsed.Select(p => p.Summary).ToList();
        _chaptersBySlug = new Dictionary<string, UserGuideChapter>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < parsed.Count; i++)
        {
            var current = parsed[i];
            var prev = i > 0 ? parsed[i - 1].Summary : null;
            var next = i < parsed.Count - 1 ? parsed[i + 1].Summary : null;

            _chaptersBySlug[current.Summary.Slug] = new UserGuideChapter(
                current.Summary.Slug,
                current.Summary.Title,
                current.Summary.Order,
                current.Summary.Route,
                current.HtmlContent,
                current.Toc,
                prev,
                next);
        }
    }

    internal static UserGuideService CreateFromSources(IReadOnlyDictionary<string, string> markdownFiles) =>
        new(markdownFiles);

    public IReadOnlyList<UserGuideChapterSummary> GetChapters() => _chapterSummaries;

    public UserGuideChapter? GetChapter(string? slug)
    {
        var key = string.IsNullOrWhiteSpace(slug)
            ? UserGuideConstants.OverviewSlug
            : slug.Trim();

        return _chaptersBySlug.TryGetValue(key, out var chapter) ? chapter : null;
    }

    private static IReadOnlyDictionary<string, string> LoadEmbeddedGuideSources(Assembly assembly, string resourcePrefix)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        var resourceNames = assembly.GetManifestResourceNames()
            .Where(name =>
                name.StartsWith(resourcePrefix, StringComparison.Ordinal) &&
                name.EndsWith(UserGuideConstants.MarkdownExtension, StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal);

        foreach (var resourceName in resourceNames)
        {
            var fileName = resourceName[resourcePrefix.Length..];
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Embedded user guide resource '{resourceName}' could not be opened.");
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            sources[fileName] = reader.ReadToEnd();
        }

        return sources;
    }

    private static bool IsReadmeFile(string fileName) =>
        string.Equals(fileName, UserGuideConstants.ReadmeFileName, StringComparison.OrdinalIgnoreCase);

    private static string DeriveSlug(string fileName) =>
        IsReadmeFile(fileName)
            ? UserGuideConstants.OverviewSlug
            : Path.GetFileNameWithoutExtension(fileName);

    private static string BuildChapterRoute(string slug) =>
        string.Equals(slug, UserGuideConstants.OverviewSlug, StringComparison.OrdinalIgnoreCase)
            ? UserGuideConstants.BaseRoute
            : $"{UserGuideConstants.BaseRoute}/{slug}";

    private static MarkdownPipeline BuildPipeline()
    {
        var builder = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .UseSoftlineBreakAsHardlineBreak()
            .DisableHtml();

        // Match MarkdownHelper security hardening: disallow arbitrary attribute injection.
        builder.Extensions.TryRemove<GenericAttributesExtension>();
        return builder.Build();
    }

    private static string RenderDocumentHtml(MarkdownDocument document)
    {
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.Render(document);
        writer.Flush();
        return writer.ToString();
    }

    private static string ExtractTitle(MarkdownDocument document, string slug)
    {
        var h1 = document.Descendants<HeadingBlock>().FirstOrDefault(h => h.Level == 1);
        if (h1 != null)
        {
            var text = ExtractPlainText(h1.Inline).Trim();
            if (!string.IsNullOrEmpty(text))
            {
                return text;
            }
        }

        return FormatSlugAsTitle(slug);
    }

    private static IReadOnlyList<UserGuideTocEntry> ExtractTableOfContents(MarkdownDocument document)
    {
        var entries = new List<UserGuideTocEntry>();
        foreach (var heading in document.Descendants<HeadingBlock>())
        {
            if (heading.Level != 2)
            {
                continue;
            }

            var id = heading.GetAttributes().Id;
            var text = ExtractPlainText(heading.Inline).Trim();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            entries.Add(new UserGuideTocEntry(id, text));
        }

        return entries;
    }

    private static string ExtractPlainText(ContainerInline? container)
    {
        if (container == null)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        AppendPlainText(container, sb);
        return sb.ToString();
    }

    private static void AppendPlainText(ContainerInline container, StringBuilder sb)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    sb.Append(literal.Content.ToString());
                    break;
                case CodeInline code:
                    sb.Append(code.Content);
                    break;
                case HtmlEntityInline entity:
                    sb.Append(entity.Transcoded.ToString());
                    break;
                case LineBreakInline:
                    sb.Append(' ');
                    break;
                case ContainerInline nested:
                    AppendPlainText(nested, sb);
                    break;
            }
        }
    }

    private static string FormatSlugAsTitle(string slug)
    {
        var parts = slug.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length > 0 && char.IsLetter(part[0]))
            {
                parts[i] = char.ToUpperInvariant(part[0]) + part[1..];
            }
        }

        return string.Join(' ', parts);
    }

    private static void RewriteDocumentLinks(MarkdownDocument document)
    {
        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case LinkInline link:
                    ProcessLinkInline(link);
                    break;

                case AutolinkInline autolink:
                    if (!MarkdownHelper.IsSafeUrl(autolink.Url, isImage: false))
                    {
                        autolink.Url = string.Empty;
                    }
                    else if (IsAbsoluteHttpUrl(autolink.Url))
                    {
                        ApplyExternalLinkAttributes(autolink.GetAttributes());
                    }
                    break;
            }
        }
    }

    private static void ProcessLinkInline(LinkInline link)
    {
        var rawUrl = link.GetDynamicUrl != null ? (link.GetDynamicUrl() ?? link.Url) : link.Url;

        if (link.IsImage)
        {
            if (!MarkdownHelper.IsSafeUrl(rawUrl, isImage: true))
            {
                link.Url = string.Empty;
                link.GetDynamicUrl = null;
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return;
        }

        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith('#'))
        {
            return;
        }

        if (!MarkdownHelper.IsSafeUrl(trimmed, isImage: false))
        {
            link.Url = string.Empty;
            link.GetDynamicUrl = null;
            return;
        }

        if (IsAbsoluteHttpUrl(trimmed))
        {
            link.Url = trimmed;
            link.GetDynamicUrl = null;
            ApplyExternalLinkAttributes(link.GetAttributes());
            return;
        }

        if (HasExplicitUriScheme(trimmed))
        {
            // Non-http(s) safe scheme such as mailto:
            return;
        }

        var (rewrittenUrl, isExternal) = RewriteRelativeGuideLink(trimmed);
        link.Url = rewrittenUrl;
        link.GetDynamicUrl = null;
        if (isExternal)
        {
            ApplyExternalLinkAttributes(link.GetAttributes());
        }
    }

    private static (string TargetUrl, bool IsExternal) RewriteRelativeGuideLink(string rawRelativeUrl)
    {
        var suffixStart = rawRelativeUrl.IndexOfAny(['?', '#']);
        var pathPart = suffixStart >= 0 ? rawRelativeUrl[..suffixStart] : rawRelativeUrl;
        var suffix = suffixStart >= 0 ? rawRelativeUrl[suffixStart..] : string.Empty;

        var resolved = new List<string>(GuideDirectorySegments);
        var rawSegments = pathPart.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in rawSegments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (resolved.Count == 0)
                {
                    // Escapes repository root; neutralize rather than emitting a broken link.
                    return (string.Empty, false);
                }

                resolved.RemoveAt(resolved.Count - 1);
                continue;
            }

            resolved.Add(segment);
        }

        if (resolved.Count == 3 &&
            string.Equals(resolved[0], GuideDirectorySegments[0], StringComparison.OrdinalIgnoreCase) &&
            string.Equals(resolved[1], GuideDirectorySegments[1], StringComparison.OrdinalIgnoreCase) &&
            resolved[2].EndsWith(UserGuideConstants.MarkdownExtension, StringComparison.OrdinalIgnoreCase))
        {
            var slug = DeriveSlug(resolved[2]);
            var route = BuildChapterRoute(slug);
            return ($"{route}{suffix}", false);
        }

        if (resolved.Count == 0)
        {
            return (string.Empty, false);
        }

        var repoRelativePath = string.Join('/', resolved);
        return ($"{UserGuideConstants.GitHubRepoBlobBaseUrl}{repoRelativePath}{suffix}", true);
    }

    private static void ApplyExternalLinkAttributes(HtmlAttributes attributes)
    {
        attributes.AddProperty("target", UserGuideConstants.ExternalLinkTarget);
        attributes.AddProperty("rel", UserGuideConstants.ExternalLinkRel);
        attributes.AddProperty("title", UserGuideConstants.ExternalLinkTitle);
        attributes.AddClass(UserGuideConstants.ExternalLinkClass);
    }

    private static bool IsAbsoluteHttpUrl(string url) =>
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static bool HasExplicitUriScheme(string url)
    {
        var decoded = WebUtility.HtmlDecode(url);
        var colonIndex = decoded.IndexOf(':');
        if (colonIndex <= 0)
        {
            return false;
        }

        var slashIndex = decoded.IndexOf('/');
        var queryIndex = decoded.IndexOf('?');
        var fragmentIndex = decoded.IndexOf('#');
        return (slashIndex < 0 || colonIndex < slashIndex) &&
               (queryIndex < 0 || colonIndex < queryIndex) &&
               (fragmentIndex < 0 || colonIndex < fragmentIndex);
    }
}
