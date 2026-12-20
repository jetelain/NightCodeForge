using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class QuestionPresentationHelperTests
{
    [Fact]
    public void FormatOptionHtml_EmptyOrWhitespace_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, QuestionPresentationHelper.FormatOptionHtml(null));
        Assert.Equal(string.Empty, QuestionPresentationHelper.FormatOptionHtml(string.Empty));
        Assert.Equal(string.Empty, QuestionPresentationHelper.FormatOptionHtml("   "));
    }

    [Fact]
    public void FormatOptionHtml_SupportsInlineCodeBoldItalicAndLineBreaks()
    {
        var input = "**Recommended**: Use `IMemoryCache` with *sliding* TTL\nFallback to ***disk*** _cache_";
        var html = QuestionPresentationHelper.FormatOptionHtml(input);

        Assert.Contains("<strong>Recommended</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<code>IMemoryCache</code>", html, StringComparison.Ordinal);
        Assert.Contains("<em>sliding</em>", html, StringComparison.Ordinal);
        Assert.Contains("<br />", html, StringComparison.Ordinal);
        Assert.Contains("<em><strong>disk</strong></em>", html, StringComparison.Ordinal);
        Assert.Contains("<em>cache</em>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<p>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</p>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<a ", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatOptionHtml_ParagraphBreaksBecomeBrWithoutParagraphWrappers()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml("First paragraph\n\nSecond paragraph");

        Assert.Contains("First paragraph<br /><br />Second paragraph", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<p>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</p>", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatOptionHtml_NeutralizesInteractiveLinksAndImagesInsideButtons()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml(
            "See [Docs](https://example.com) and https://autolink.example plus ![Logo](https://example.com/a.png)");

        Assert.DoesNotContain("<a", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</a>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Docs", html, StringComparison.Ordinal);
        Assert.Contains("https://autolink.example", html, StringComparison.Ordinal);
        Assert.Contains("Logo", html, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatOptionHtml_EscapesRawHtmlAndStripsGenericAttributesAndUnsafeSchemes()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml(
            "<script>alert(1)</script> [click](javascript:alert(2)) **safe**{onclick=alert(3)}");

        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<a", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick=\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("click", html, StringComparison.Ordinal);
        Assert.Contains("<strong>safe</strong>", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("PostgreSQL", false)]
    [InlineData("In-Memory Cache", false)]
    [InlineData("Option A\nSecond line", true)]
    [InlineData("Option A\r\nSecond line", true)]
    public void IsLongOrMultilineOption_ClassifiesCorrectly(string? optionText, bool expected)
    {
        Assert.Equal(expected, QuestionPresentationHelper.IsLongOrMultilineOption(optionText));
        Assert.Equal(
            expected ? QuestionPresentationHelper.LongOptionCssClass : string.Empty,
            QuestionPresentationHelper.GetOptionLayoutCssClass(optionText));
    }

    [Fact]
    public void IsLongOrMultilineOption_UsesCompactOptionMaxLengthBoundary()
    {
        var atBoundary = new string('a', QuestionPresentationHelper.CompactOptionMaxLength);
        var overBoundary = new string('a', QuestionPresentationHelper.CompactOptionMaxLength + 1);

        Assert.False(QuestionPresentationHelper.IsLongOrMultilineOption(atBoundary));
        Assert.True(QuestionPresentationHelper.IsLongOrMultilineOption(overBoundary));
        Assert.Equal(QuestionPresentationHelper.LongOptionCssClass, QuestionPresentationHelper.GetOptionLayoutCssClass(overBoundary));
    }

    [Fact]
    public void FormatOptionHtml_HeadingAndFencedCodeBlock_AvoidBlockElements()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml("# Heading\n```csharp\nvar x = 1;\n```");

        Assert.DoesNotContain("<h1", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<pre", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<p>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<strong>Heading</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<code>var x = 1;</code>", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(7, 12, "/w/7/inspector/12")]
    [InlineData(null, 12, "/inspector/12")]
    [InlineData(0, 12, "/inspector/12")]
    public void BuildTaskInspectorUrl_PrefixesWorkspaceWhenPositive(int? workspaceId, int taskId, string expected)
    {
        Assert.Equal(expected, QuestionPresentationHelper.BuildTaskInspectorUrl(workspaceId, taskId));
    }

    [Fact]
    public void FormatOptionHtml_HandlesStrikethroughAndPreservesUnsupportedEmphasisDelimiters()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml("~~Redis~~ Use SQLite for x^2^ and H~2~O");

        Assert.Contains("<del>Redis</del>", html, StringComparison.Ordinal);
        Assert.Contains("Use SQLite", html, StringComparison.Ordinal);
        Assert.Contains("x^2^", html, StringComparison.Ordinal);
        Assert.Contains("H~2~O", html, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatOptionHtml_EncodesHtmlInsideCodeSpansAndEntities()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml("Use `<script>alert(1)</script>` with &amp; and &lt;tag&gt;");

        Assert.Contains("<code>&lt;script&gt;alert(1)&lt;/script&gt;</code>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&amp;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;tag&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<tag>", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatOptionHtml_PreservesTaskListAndMathInlineContent()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml("- [x] Done\n- [ ] Pending\nCost $x + y$");

        Assert.Contains("[x] Done", html, StringComparison.Ordinal);
        Assert.Contains("[ ] Pending", html, StringComparison.Ordinal);
        Assert.Contains("$x + y$", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<input", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatOptionHtml_EmptyFencedCodeBlock_DoesNotEmitEmptyCodeTag()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml("Before\n```\n\n```\nAfter");

        Assert.DoesNotContain("<code></code>", html, StringComparison.Ordinal);
        Assert.Contains("Before", html, StringComparison.Ordinal);
        Assert.Contains("After", html, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatOptionHtml_MultilineHtmlBlock_EncodesTagsAndConvertsNewlinesToBr()
    {
        var html = QuestionPresentationHelper.FormatOptionHtml("<div>line1\nline2</div>");

        Assert.DoesNotContain("<div>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;div&gt;line1<br />line2&lt;/div&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatOptionHtml_DeeplyNestedMarkdown_DoesNotOverflow()
    {
        var deeplyNested = new string('>', 120) + " leaf text";
        var html = QuestionPresentationHelper.FormatOptionHtml(deeplyNested);

        Assert.DoesNotContain("<blockquote", html, StringComparison.OrdinalIgnoreCase);
    }
}
