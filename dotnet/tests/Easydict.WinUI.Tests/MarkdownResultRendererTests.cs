using FluentAssertions;
using Xunit;
using Easydict.WinUI.Services;

namespace Easydict.WinUI.Tests;

[Trait("Category", "WinUI")]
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
    public void LatexNormalisationLeavesInlineCodeAlone()
    {
        // A regex or a shell snippet the user may copy must keep its literal delimiters; only
        // the prose around it is math. Codex review, PR #281.
        MarkdownResultRenderer.NormalizeLatexDelimiters(
                "A regex `\\(\\d+\\)` and math \\(x+y\\).")
            .Should().Be("A regex `\\(\\d+\\)` and math $x+y$.");
    }

    [Fact]
    public void LatexNormalisationLeavesDoubleBacktickSpansAlone()
    {
        // A run of two backticks may contain single backticks, so the closing run must match
        // the opening one exactly.
        MarkdownResultRenderer.NormalizeLatexDelimiters("``a ` b \\(x\\)`` \\(y\\)")
            .Should().Be("``a ` b \\(x\\)`` $y$");
    }

    [Fact]
    public void LatexNormalisationLeavesFencedCodeBlocksAlone()
    {
        const string input = "```text\n\\[a\\]\n\\(b\\)\n```\n\n\\(c\\)";

        MarkdownResultRenderer.NormalizeLatexDelimiters(input)
            .Should().Be("```text\n\\[a\\]\n\\(b\\)\n```\n\n$c$");
    }

    [Fact]
    public void LatexNormalisationLeavesTildeFencesAndUnclosedFencesAlone()
    {
        MarkdownResultRenderer.NormalizeLatexDelimiters("~~~\n\\(a\\)\n~~~\n\\(b\\)")
            .Should().Be("~~~\n\\(a\\)\n~~~\n$b$");

        // No closing fence: the rest of the document is code, so nothing after it is rewritten.
        MarkdownResultRenderer.NormalizeLatexDelimiters("```\n\\(a\\)\n\\(b\\)")
            .Should().Be("```\n\\(a\\)\n\\(b\\)");
    }

    [Fact]
    public void LatexNormalisationLeavesFencedCodeInsideABlockquoteAlone()
    {
        // Real-device review: the fence is a code block even though its lines start with "> ".
        // A line-start rule missed this; the parser's own code regions catch it.
        const string input = "> ~~~\n> \\(a\\)\n> ~~~\n\n\\(b\\)";

        MarkdownResultRenderer.NormalizeLatexDelimiters(input)
            .Should().Be("> ~~~\n> \\(a\\)\n> ~~~\n\n$b$");
    }

    [Fact]
    public void LatexNormalisationLeavesIndentedCodeBlocksAlone()
    {
        // Four spaces is a code block, not a paragraph; the delimiters there are literal.
        const string input = "    \\(a\\)\n\n\\(b\\)";

        MarkdownResultRenderer.NormalizeLatexDelimiters(input)
            .Should().Be("    \\(a\\)\n\n$b$");
    }

    [Fact]
    public void IndentedCodeInsideABlockquoteIsLeftAlone()
    {
        const string input = ">     \\(a\\)\n\n\\(b\\)";

        MarkdownResultRenderer.NormalizeLatexDelimiters(input)
            .Should().Be(">     \\(a\\)\n\n$b$");
    }

    [Fact]
    public void CodeInsideAListItemIsLeftAlone()
    {
        // Six spaces: four for a code block plus the two-column list content indent.
        const string input = "- item\n\n      \\(a\\)\n\n\\(b\\)";

        MarkdownResultRenderer.NormalizeLatexDelimiters(input)
            .Should().Be("- item\n\n      \\(a\\)\n\n$b$");
    }

    [Fact]
    public void CodeSpanDelimitersSurviveRendering()
    {
        // End to end: Markdig must receive the code span unchanged, otherwise the formatted
        // result shows a `$` the service never sent.
        var html = MarkdownResultRenderer.ToHtmlFragment("`\\(x\\)`");

        html.Should().Contain("<code>\\(x\\)</code>");
    }

    [Fact]
    public void QuotedFenceDelimitersSurviveRendering()
    {
        var html = MarkdownResultRenderer.ToHtmlFragment("> ~~~\n> \\(x\\)\n> ~~~");

        html.Should().Contain("\\(x\\)");
        html.Should().NotContain("$x$");
    }

    [Theory]
    [InlineData("A normal translation.", false)]
    [InlineData("Inline $E=mc^2$", true)]
    [InlineData("\\[z^2\\]", true)]
    [InlineData("\\(x+y\\)", true)]
    public void ContainsMathOnlyMatchesLatexDelimiters(string text, bool expected)
        => MarkdownResultRenderer.ContainsMath(text).Should().Be(expected);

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
        var palette = new MarkdownRenderPalette("transparent", "#1F2229", "#5F6670", "#0078D4", "#0000000D", "#0000001F", "#FFFFFF", 13, false);
        var html = MarkdownResultRenderer.BuildDocumentHtml("# Hi\n\n$x^2$", palette, token: 7);

        html.Should().Contain("Content-Security-Policy");
        html.Should().Contain("default-src 'none'");
        html.Should().Contain("md-size");
        html.Should().Contain("https://easydict-markdown.invalid/katex.min.css");
        html.Should().Contain("https://easydict-markdown.invalid/katex.min.js");
        html.Should().NotContain("data:font/woff2;base64,",
            "fonts are served from the private virtual host instead of being inlined in every document");
        html.Should().NotContain("https://cdn");
        html.Should().NotContain("http://cdn");

        // The page echoes this token back with its height so that a late reply from a
        // replaced document can be ignored.
        html.Should().Contain("window.__eztToken=7");
        html.Should().Contain("token: window.__eztToken");

        // A wheel over the document must reach the results page, and the reported height must be
        // the content's, not the viewport's (documentElement grows to fill the WebView).
        html.Should().Contain("md-wheel");
        html.Should().Contain("document.body.getBoundingClientRect().height");
        html.Should().NotContain("documentElement.getBoundingClientRect().height");
    }

    [Fact]
    public void DocumentLoadsOnlyTheScriptsTheContentNeeds()
    {
        var palette = new MarkdownRenderPalette("transparent", "#1F2229", "#5F6670", "#0078D4", "#0000000D", "#0000001F", "#FFFFFF", 13, false);
        var plain = MarkdownResultRenderer.BuildDocumentHtml("**bold** text", palette, token: 1);
        var math = MarkdownResultRenderer.BuildDocumentHtml("# Hi\n\n$x^2$", palette, token: 2);
        var code = MarkdownResultRenderer.BuildDocumentHtml("```\ncode\n```", palette, token: 3);

        plain.Should().NotContain("katex.min.js");
        plain.Should().NotContain("auto-render.min.js");
        plain.Should().NotContain("highlight.min.js");
        plain.Should().NotContain("katex.min.css");

        math.Should().Contain("katex.min.js");
        math.Should().Contain("auto-render.min.js");
        math.Should().Contain("katex.min.css");
        math.Should().NotContain("highlight.min.js");

        code.Should().Contain("highlight.min.js");
        code.Should().Contain("highlight-light.min.css");
        code.Should().NotContain("katex.min.js");
    }

    [Fact]
    public void DocumentUsesTheConfiguredFontSizeAndReportsResize()
    {
        var palette = new MarkdownRenderPalette("transparent", "#1F2229", "#5F6670", "#0078D4", "#0000000D", "#0000001F", "#FFFFFF", 19, false);
        var html = MarkdownResultRenderer.BuildDocumentHtml("# Hi", palette, token: 3);

        // The result font size is a user setting: the document must not hardcode its own.
        html.Should().Contain("font-size:19px");

        // A window narrowed after load reflows the text; the host needs the new height or it
        // keeps clipping the wrapped content (Codex review, PR #281).
        html.Should().Contain("new ResizeObserver");
        html.Should().Contain(".observe(document.body)");
    }

    [Fact]
    public void EightDigitColoursAreWrittenAlphaLast()
    {
        // CSS is #RRGGBBAA. These were once written alpha-first, which produced an opaque
        // near-black background instead of a faint tint.
        var palette = new MarkdownRenderPalette("transparent", "#1F2229", "#5F6670", "#0078D4", "#0000000D", "#FFFFFF22", "#FFFFFF", 13, false);
        var html = MarkdownResultRenderer.BuildDocumentHtml("text", palette, token: 1);

        html.Should().Contain("#0000000D");
        html.Should().Contain("#FFFFFF22");
    }

    [Fact]
    public void HorizontalWheelReachesScrollableCodeAndEquations()
    {
        // A wide code block or display equation has its own horizontal scrollbar. The document
        // forwards the wheel to the host, so it must hand a sideways gesture back to that
        // region instead of cancelling it (Codex review, PR #281).
        var palette = new MarkdownRenderPalette("transparent", "#1F2229", "#5F6670", "#0078D4", "#0000000D", "#FFFFFF22", "#FFFFFF", 13, false);
        var html = MarkdownResultRenderer.BuildDocumentHtml("```\ncode\n```", palette, token: 4);

        html.Should().Contain("event.deltaX");
        html.Should().Contain("canScrollHorizontally");
        html.Should().Contain("overflowX === 'auto'");
    }

    [Fact]
    public void UnusualColourValuesFallBackInsteadOfBreakingCss()
    {
        var palette = new MarkdownRenderPalette("red; } body { display:none", "#1F2229", "#5F6670", "#0078D4", "#0000000D", "#0000001F", "#FFFFFF", 13, false);
        var html = MarkdownResultRenderer.BuildDocumentHtml("text", palette, token: 1);

        html.Should().NotContain("display:none");
        html.Should().Contain("currentColor");
    }
}
