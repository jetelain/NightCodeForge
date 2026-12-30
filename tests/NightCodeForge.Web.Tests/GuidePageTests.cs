using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class GuidePageTests : BunitContext
{
    public GuidePageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<IUserGuideService, UserGuideService>();
    }

    [Fact]
    public void GuidePage_DefaultRoute_RendersOverviewWithActiveNavAndNextLink()
    {
        var cut = Render<Guide>();

        Assert.NotNull(cut.Find("#guide-offline-badge"));
        var activeLink = cut.Find("a.guide-chapter-link.active");
        Assert.Equal("overview", activeLink.GetAttribute("data-guide-slug"));
        Assert.Equal("page", activeLink.GetAttribute("aria-current"));

        Assert.Empty(cut.FindAll("#guide-prev-chapter"));
        var nextLink = cut.Find("#guide-next-chapter");
        Assert.Equal("/guide/01-install-and-setup", nextLink.GetAttribute("href"));

        Assert.NotNull(cut.Find("#guide-toc"));
        Assert.Contains("forge-markdown", cut.Find(".guide-article-card").InnerHtml);
    }

    [Fact]
    public void GuidePage_NavigatingToChapter_UpdatesActiveStateAndPrevNextLinks()
    {
        var cut = Render<Guide>(p => p.Add(x => x.Slug, "01-install-and-setup"));

        var activeLink = cut.Find("a.guide-chapter-link.active");
        Assert.Equal("01-install-and-setup", activeLink.GetAttribute("data-guide-slug"));

        var prevLink = cut.Find("#guide-prev-chapter");
        Assert.Equal("/guide", prevLink.GetAttribute("href"));

        var nextLink = cut.Find("#guide-next-chapter");
        Assert.Equal("/guide/02-prepare-repository", nextLink.GetAttribute("href"));

        Assert.Contains("markdown-alert-important", cut.Markup);
        Assert.Contains("markdown-alert-tip", cut.Markup);
    }

    [Fact]
    public void GuidePage_InvalidSlug_RendersNotFoundViewWithLinkBackToOverview()
    {
        var cut = Render<Guide>(p => p.Add(x => x.Slug, "no-such-chapter"));

        var notFound = cut.Find("#guide-not-found");
        Assert.Contains("Chapter Not Found", notFound.TextContent);
        Assert.Contains("no-such-chapter", notFound.TextContent);

        var backLink = cut.Find("#guide-back-overview-link");
        Assert.Equal("/guide", backLink.GetAttribute("href"));

        Assert.Empty(cut.FindAll("#guide-toc"));
        Assert.Empty(cut.FindAll("a.guide-chapter-link.active"));
    }
}
