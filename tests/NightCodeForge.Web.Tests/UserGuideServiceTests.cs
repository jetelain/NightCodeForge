using System.Text.RegularExpressions;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed partial class UserGuideServiceTests
{
    [GeneratedRegex(@"<h2\b[^>]*\bid=""([^""]+)""")]
    private static partial Regex H2IdRegex();

    [Fact]
    public void GetChapters_DiscoversEmbeddedGuideFiles_WithOverviewFirstAndOrdinalChapters()
    {
        var service = new UserGuideService();
        var chapters = service.GetChapters();

        Assert.True(chapters.Count >= 6, $"Expected at least 6 embedded guide chapters, found {chapters.Count}.");
        Assert.Equal("overview", chapters[0].Slug);
        Assert.Equal("/guide", chapters[0].Route);
        Assert.Equal(0, chapters[0].Order);

        var rest = chapters.Skip(1).ToList();
        var sortedSlugs = rest.Select(c => c.Slug).OrderBy(s => s, StringComparer.Ordinal).ToList();
        Assert.Equal(sortedSlugs, rest.Select(c => c.Slug).ToList());
        Assert.Contains(rest, c => c.Slug == "01-install-and-setup" && c.Route == "/guide/01-install-and-setup");
        Assert.Contains(rest, c => c.Slug == "02-prepare-repository" && c.Route == "/guide/02-prepare-repository");
        Assert.Contains(rest, c => c.Slug == "05-troubleshooting-and-safety" && c.Route == "/guide/05-troubleshooting-and-safety");
    }

    [Fact]
    public void GetChapter_Overview_RewritesSiblingAndExternalRepoLinks()
    {
        var service = new UserGuideService();
        var overview = service.GetChapter(null);

        Assert.NotNull(overview);
        Assert.Equal("overview", overview.Slug);
        Assert.Null(overview.PreviousChapter);
        Assert.NotNull(overview.NextChapter);
        Assert.Equal("01-install-and-setup", overview.NextChapter.Slug);

        // Sibling chapter links -> /guide/{slug}
        Assert.Contains("href=\"/guide/01-install-and-setup\"", overview.HtmlContent);
        Assert.Contains("href=\"/guide/02-prepare-repository\"", overview.HtmlContent);

        // Outside docs/guide/ -> GitHub blob URL with external attributes & indicator class
        Assert.Contains("href=\"https://github.com/jetelain/NightCodeForge/blob/main/README.md\"", overview.HtmlContent);
        Assert.Contains("href=\"https://github.com/jetelain/NightCodeForge/blob/main/docs/ARCHITECTURE.md\"", overview.HtmlContent);
        Assert.Contains("target=\"_blank\"", overview.HtmlContent);
        Assert.Contains("rel=\"noopener noreferrer\"", overview.HtmlContent);
        Assert.Contains("guide-external-link", overview.HtmlContent);

        // No raw sibling .md links left unrewritten
        Assert.DoesNotContain("href=\"01-install-and-setup.md\"", overview.HtmlContent);
        Assert.DoesNotContain("href=\"../../README.md\"", overview.HtmlContent);
        Assert.DoesNotContain("href=\"../ARCHITECTURE.md\"", overview.HtmlContent);

        // Tables render cleanly
        Assert.Contains("<table>", overview.HtmlContent);
    }

    [Fact]
    public void GetChapter_AllEmbeddedChapters_TocIdsMatchRenderedH2Ids()
    {
        var service = new UserGuideService();
        foreach (var summary in service.GetChapters())
        {
            var chapter = service.GetChapter(summary.Slug);
            Assert.NotNull(chapter);
            Assert.NotEmpty(chapter.Title);

            var renderedIds = H2IdRegex()
                .Matches(chapter.HtmlContent)
                .Select(m => m.Groups[1].Value)
                .ToList();

            var tocIds = chapter.TableOfContents.Select(t => t.Id).ToList();
            Assert.Equal(renderedIds, tocIds);
        }
    }

    [Fact]
    public void GetChapter_InstallChapter_RewritesRelativeWebsiteLinkExternalHttpsAndAlerts()
    {
        var service = new UserGuideService();
        var chapter = service.GetChapter("01-install-and-setup");

        Assert.NotNull(chapter);
        Assert.Equal("overview", chapter.PreviousChapter?.Slug);
        Assert.Equal("02-prepare-repository", chapter.NextChapter?.Slug);

        // Relative link outside docs/guide/ with fragment
        Assert.Contains("href=\"https://github.com/jetelain/NightCodeForge/blob/main/docs/website/models.html#hardware\"", chapter.HtmlContent);

        // External https link preserved with target/rel/class
        Assert.Contains("href=\"https://github.com/jetelain/OllamaRouter\"", chapter.HtmlContent);

        // Alerts rendered cleanly
        Assert.Contains("markdown-alert-important", chapter.HtmlContent);
        Assert.Contains("markdown-alert-tip", chapter.HtmlContent);

        // Sibling README link rewritten to /guide
        Assert.Contains("href=\"/guide\"", chapter.HtmlContent);
        Assert.DoesNotContain("href=\"README.md\"", chapter.HtmlContent);
    }

    [Fact]
    public void GetChapter_UnknownSlug_ReturnsNull()
    {
        var service = new UserGuideService();

        Assert.Null(service.GetChapter("does-not-exist"));
        Assert.Null(service.GetChapter("99-missing-chapter"));
    }

    [Fact]
    public void GetChapter_CaseInsensitiveSlug_ResolvesChapter()
    {
        var service = new UserGuideService();

        var chapter = service.GetChapter("01-INSTALL-AND-SETUP");
        Assert.NotNull(chapter);
        Assert.Equal("01-install-and-setup", chapter.Slug);
    }

    [Fact]
    public void CreateFromSources_ExtractsTitleAndToc_SkippingHeadingsInsideFencedCodeBlocks_AndFallbackSlugTitle()
    {
        var service = UserGuideService.CreateFromSources(new Dictionary<string, string>
        {
            ["README.md"] = """
                # Custom Guide Title

                ```bash
                # Not a title or heading
                ## Also not a TOC entry
                ```

                ## Real Section One

                See [Setup](01-setup-step.md#install-steps) and [Home](README.md#top).

                ## Real Section Two

                [Repo File](../PLAN.md#roadmap)
                [Unsafe](javascript:alert(1))
                [Escape](../../../../etc/passwd)
                """,
            ["01-setup-step.md"] = """
                Plain intro without an H1 heading.

                ## Install Steps

                > [!NOTE]
                > Note body

                > [!TIP]
                > Tip body

                > [!IMPORTANT]
                > Important body

                > [!WARNING]
                > Warning body

                > [!CAUTION]
                > Caution body

                | Col A | Col B |
                | :--- | :--- |
                | 1 | 2 |
                """
        });

        var overview = service.GetChapter("overview");
        Assert.NotNull(overview);
        Assert.Equal("Custom Guide Title", overview.Title);
        Assert.Equal(["Real Section One", "Real Section Two"], overview.TableOfContents.Select(t => t.Text).ToList());
        Assert.Contains("href=\"/guide/01-setup-step#install-steps\"", overview.HtmlContent);
        Assert.Contains("href=\"/guide#top\"", overview.HtmlContent);
        Assert.Contains("href=\"https://github.com/jetelain/NightCodeForge/blob/main/docs/PLAN.md#roadmap\"", overview.HtmlContent);
        Assert.DoesNotContain("javascript:", overview.HtmlContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("etc/passwd", overview.HtmlContent, StringComparison.OrdinalIgnoreCase);

        var setup = service.GetChapter("01-setup-step");
        Assert.NotNull(setup);
        Assert.Equal("01 Setup Step", setup.Title);
        Assert.Contains("markdown-alert-note", setup.HtmlContent);
        Assert.Contains("markdown-alert-tip", setup.HtmlContent);
        Assert.Contains("markdown-alert-important", setup.HtmlContent);
        Assert.Contains("markdown-alert-warning", setup.HtmlContent);
        Assert.Contains("markdown-alert-caution", setup.HtmlContent);
        Assert.Contains("<table>", setup.HtmlContent);
    }
}
