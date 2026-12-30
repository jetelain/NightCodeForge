namespace NightCodeForge.Web.Services;

/// <summary>
/// Shared constants for the embedded offline User Guide reader.
/// </summary>
public static class UserGuideConstants
{
    public const string ResourcePrefix = "NightCodeForge.Web.Guide.";
    public const string MarkdownExtension = ".md";
    public const string ReadmeFileName = "README.md";
    public const string OverviewSlug = "overview";
    public const string BaseRoute = "/guide";
    public const string RouteSegment = "guide";
    public const string SectionDisplayName = "User Guide";
    public const string GitHubRepoBlobBaseUrl = "https://github.com/jetelain/NightCodeForge/blob/main/";
    public const string GuideRepoRelativeDir = "docs/guide/";
    public const string ExternalLinkClass = "guide-external-link";
    public const string ExternalLinkRel = "noopener noreferrer";
    public const string ExternalLinkTarget = "_blank";
    public const string ExternalLinkTitle = "Opens in a new tab";
}

/// <summary>
/// Lightweight metadata describing an embedded User Guide chapter for navigation lists and prev/next links.
/// </summary>
public sealed record UserGuideChapterSummary(
    string Slug,
    string Title,
    int Order,
    string Route);

/// <summary>
/// An extracted <c>&lt;h2&gt;</c> Table-of-Contents entry matching the rendered heading anchor ID.
/// </summary>
public sealed record UserGuideTocEntry(
    string Id,
    string Text);

/// <summary>
/// Fully resolved User Guide chapter with pre-rendered HTML, Table of Contents, and neighbor navigation links.
/// </summary>
public sealed record UserGuideChapter(
    string Slug,
    string Title,
    int Order,
    string Route,
    string HtmlContent,
    IReadOnlyList<UserGuideTocEntry> TableOfContents,
    UserGuideChapterSummary? PreviousChapter,
    UserGuideChapterSummary? NextChapter);

/// <summary>
/// Provides offline, zero-database access to the embedded <c>docs/guide/*.md</c> user guide chapters.
/// </summary>
public interface IUserGuideService
{
    /// <summary>
    /// Returns all discovered guide chapters in canonical order (<c>overview</c> first, followed by ordinal filenames).
    /// </summary>
    IReadOnlyList<UserGuideChapterSummary> GetChapters();

    /// <summary>
    /// Resolves and returns the chapter for the specified slug (defaulting to <c>overview</c> when blank),
    /// or <c>null</c> when no embedded chapter matches.
    /// </summary>
    UserGuideChapter? GetChapter(string? slug);
}
