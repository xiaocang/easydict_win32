using FluentAssertions;
using Xunit;
using Easydict.WinUI.Services;

namespace Easydict.WinUI.Tests;

public sealed class MarkdownResultRendererTests
{
    [Theory]
    [InlineData("A normal translation without markup.", false)]
    [InlineData("Plain price: $5", false)]
    [InlineData("Use **bold** text", true)]
    [InlineData("Inline $E=mc^2$", true)]
    [InlineData("\\(x+y\\)", true)]
    [InlineData("\\[z^2\\]", true)]
    [InlineData("|a|b|\n|-|-|\n|1|2|", true)]
    [InlineData("1. first\n2. second", true)]
    public void DetectionIsConservative(string text, bool expected)
        => MarkdownResultRenderer.ContainsMarkdownOrMath(text).Should().Be(expected);

    [Fact]
    public void LatexDelimitersNormalizeToMarkdigDollarSyntax()
    {
        MarkdownResultRenderer.NormalizeLatexDelimiters("\\(x+y\\)")
            .Should().Be("$x+y$");
        MarkdownResultRenderer.NormalizeLatexDelimiters("\\[z^2\\]")
            .Should().Be("$$z^2$$");
    }

    [Fact]
    public void RawHtmlIsEscapedAndMarkdownIsRendered()
    {
        var html = MarkdownResultRenderer.ToHtmlFragment(
            "<script>alert('xss')</script>\n\n# Head\n\n**bold** and $x^2$");

        html.Should().Contain("&lt;script&gt;");
        html.Should().NotContain("<script>");
        html.Should().Contain("<h1>Head</h1>");
        html.Should().Contain("<strong>bold</strong>");
        html.Should().Contain("class=\"math\"");
    }

    [Fact]
    public void PipeTablesAndTaskListsRender()
    {
        var html = MarkdownResultRenderer.ToHtmlFragment(
            "| a | b |\n|---|---|\n| 1 | 2 |\n\n- [x] done\n- [ ] todo");

        html.Should().Contain("<table>");
        html.Should().Contain("contains-task-list");
        html.Should().Contain("checked=\"checked\"");
    }

    [Fact]
    public void DocumentIncludesCspAndNoNetworkDependencies()
    {
        var palette = new MarkdownRenderPalette("transparent", "#1F2229", "#5F6670", "#0078D4", "#0D000000", "#1F000000", "#FFFFFF", 13, false);
        var html = MarkdownResultRenderer.BuildDocumentHtml("# Hi\n\n$x^2$", palette);

        html.Should().Contain("Content-Security-Policy");
        html.Should().Contain("default-src 'none'");
        html.Should().Contain("md-size");
        html.Should().Contain("data:font/woff2;base64,");
        html.Should().NotContain("https://cdn");
        html.Should().NotContain("http://cdn");
    }
}
