using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Easydict.WinUI.Services;

/// <summary>
/// Colours and metrics the rendered document is drawn with. Values come from the app
/// theme, never from translated text.
/// </summary>
public sealed record MarkdownRenderPalette(
    string Background,
    string Foreground,
    string MutedForeground,
    string LinkForeground,
    string CodeBackground,
    string RuleForeground,
    string AccentForeground,
    double FontSize,
    bool IsDark);

/// <summary>
/// Turns service output that looks like Markdown into a self-contained HTML document
/// for a WebView2. Two properties matter more than looks:
///
///  * Raw HTML in the service output is never passed through. Markdig runs with
///    <c>DisableHtml()</c>, so <c>&lt;script&gt;</c> arrives escaped as text.
///  * The document references nothing outside itself. KaTeX, its fonts, and
///    highlight.js are embedded as <c>data:</c> URIs from the local Assets folder,
///    so the page issues no network request and needs no virtual-host mapping.
/// </summary>
public static partial class MarkdownResultRenderer
{
    /// <summary>Assets folder, relative to the application directory.</summary>
    internal const string AssetsRelativePath = @"Assets\Markdown";

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseMathematics()
        .UsePipeTables()
        .UseGridTables()
        .UseTaskLists()
        .UseAutoLinks()
        .UseEmphasisExtras()
        // Inline code spans only carry a source position when precise locations are tracked;
        // the delimiter normaliser needs them to leave code untouched.
        .UsePreciseSourceLocation()
        // Service output is untrusted input. Keep raw HTML escaped.
        .DisableHtml()
        .Build();

    // Fences, table separators, headings and list markers are unambiguous.
    // A table delimiter row needs one or more dashes per cell (`|-|-|` is a valid table for
    // Markdig), so it is anchored at the line start rather than requiring three dashes.
    [GeneratedRegex(@"```|\$\$|\\\(|\\\[|^\s{0,3}#{1,6}\s|^\s{0,3}>\s|^\s{0,3}[-*+]\s|^\s{0,3}\d+\.\s|^\s{0,3}\|?\s*:?-+:?\s*\|",
        RegexOptions.Multiline)]
    private static partial Regex BlockMarkdownRegex();

    // $...$ must not swallow a whole sentence, so keep the body short and free of newlines.
    [GeneratedRegex(@"(?<!\\)\$(?!\$)[^$\r\n]{1,200}(?<!\\)\$")]
    private static partial Regex InlineMathRegex();

    [GeneratedRegex(@"\*\*[^*\r\n]+\*\*|__[^_\r\n]+__|`[^`\r\n]+`")]
    private static partial Regex InlineMarkdownRegex();

    /// <summary>
    /// Conservative check: does this text contain something worth rendering?
    /// A plain sentence is left alone so the normal text control keeps its
    /// selectable text and its exact spacing.
    /// </summary>
    public static bool ContainsMarkdownOrMath(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (text.IndexOf("\\(", StringComparison.Ordinal) >= 0 ||
            text.IndexOf("\\[", StringComparison.Ordinal) >= 0 ||
            text.IndexOf("$$", StringComparison.Ordinal) >= 0)
        {
            return true;
        }

        return BlockMarkdownRegex().IsMatch(text) ||
               InlineMathRegex().IsMatch(text) ||
               InlineMarkdownRegex().IsMatch(text);
    }

    /// <summary>True when the text contains a LaTeX delimiter that the renderer will typeset.</summary>
    public static bool ContainsMath(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.IndexOf("$$", StringComparison.Ordinal) >= 0
               || text.IndexOf("\\(", StringComparison.Ordinal) >= 0
               || text.IndexOf("\\[", StringComparison.Ordinal) >= 0
               || InlineMathRegex().IsMatch(text);
    }

    /// <summary>
    /// Rewrites the LaTeX delimiter pairs that Markdig's mathematics extension does not
    /// recognise (<c>\( \)</c> and <c>\[ \]</c>) into the dollar forms it does.
    /// Without this, <c>\(x\)</c> renders as a bare <c>(x)</c>.
    ///
    /// Code is literal text the user may copy, so it must be left alone. Which regions are code
    /// is decided by Markdig itself - fenced blocks, indented blocks, blockquote and list
    /// containers, inline code spans - rather than by a line-start heuristic, because the same
    /// construct can be nested inside a quote or a list (real-device review, 2026-12-09).
    /// </summary>
    public static string NormalizeLatexDelimiters(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.IndexOf('\\') < 0)
        {
            return text;
        }

        var codeRanges = FindCodeRanges(text);

        var builder = new StringBuilder(text.Length + 16);
        var rangeIndex = 0;
        var i = 0;

        while (i < text.Length)
        {
            while (rangeIndex < codeRanges.Count && codeRanges[rangeIndex].End < i)
            {
                rangeIndex++;
            }

            if (rangeIndex < codeRanges.Count && i >= codeRanges[rangeIndex].Start)
            {
                var end = Math.Min(text.Length, codeRanges[rangeIndex].End + 1);
                builder.Append(text, i, end - i);
                i = end;
                continue;
            }

            if (text[i] == '\\' && i + 1 < text.Length)
            {
                var next = text[i + 1];

                // An escaped backslash is a literal backslash, so `\\(` is not a delimiter.
                if (next == '\\')
                {
                    builder.Append(text, i, 2);
                    i += 2;
                    continue;
                }

                switch (next)
                {
                    case '(':
                    case ')':
                        builder.Append('$');
                        i += 2;
                        continue;
                    case '[':
                    case ']':
                        builder.Append("$$");
                        i += 2;
                        continue;
                }
            }

            builder.Append(text[i]);
            i++;
        }

        return builder.ToString();
    }

    /// <summary>
    /// Character ranges Markdig parsed as code. Their contents are copied verbatim.
    ///
    /// <see cref="MarkdownObject.Span"/> covers a block together with its delimiters and any
    /// container prefixes (<c>&gt; </c>, list indentation), which is exactly the region that must
    /// not be rewritten. Getting this from the parser is why a fenced block inside a blockquote
    /// or a four-space indented block is protected without a line-start rule.
    /// </summary>
    internal static List<(int Start, int End)> FindCodeRanges(string text)
    {
        var ranges = new List<(int Start, int End)>();

        MarkdownDocument document;
        try
        {
            document = Markdown.Parse(text, Pipeline);
        }
        catch
        {
            // A document Markdig cannot parse renders as plain text anyway; rewriting the
            // delimiters is still better than dropping the content.
            return ranges;
        }

        CollectCodeRanges(document, ranges);
        ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
        return ranges;
    }

    private static void CollectCodeRanges(MarkdownObject node, List<(int Start, int End)> ranges)
    {
        switch (node)
        {
            case FencedCodeBlock or CodeBlock:
                // A closed block's span covers its delimiters and container prefixes. A block
                // that runs to the end of the document (an unclosed fence) keeps only the
                // opening line in Span, so the content lines have to be added too.
                ranges.Add((node.Span.Start, node.Span.End));
                if (node is LeafBlock leafBlock && leafBlock.Lines.Count > 0)
                {
                    ranges.Add((leafBlock.Lines.Lines[0].Slice.Start,
                        leafBlock.Lines.Lines[leafBlock.Lines.Count - 1].Slice.End));
                }

                return;

            case LeafBlock leaf:
                if (leaf.Inline is { } inline)
                {
                    CollectInlineCodeRanges(inline, ranges);
                }

                return;

            case ContainerBlock container:
                foreach (var child in container)
                {
                    CollectCodeRanges(child, ranges);
                }

                return;
        }
    }

    private static void CollectInlineCodeRanges(ContainerInline container, List<(int Start, int End)> ranges)
    {
        foreach (var inline in container)
        {
            if (inline is CodeInline code)
            {
                // The inline's own span covers the code span including its backtick delimiters.
                // Inline spans are only populated when the pipeline tracks precise locations.
                if (!code.Span.IsEmpty)
                {
                    ranges.Add((code.Span.Start, code.Span.End));
                }
            }
            else if (inline is ContainerInline nested)
            {
                CollectInlineCodeRanges(nested, ranges);
            }
        }
    }

    /// <summary>Markdown to an HTML fragment. Raw HTML in the input stays escaped.</summary>
    public static string ToHtmlFragment(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);

        var normalized = NormalizeLatexDelimiters(markdown);
        return Markdown.ToHtml(normalized, Pipeline);
    }

    /// <summary>
    /// Builds the complete document for <c>WebView2.NavigateToString</c>. Everything the
    /// page needs is inline, so the WebView can be told to block every request.
    /// </summary>
    /// <param name="token">
    /// Identifies this document. The page echoes it back with its height, so a late reply
    /// from a document that has already been replaced can be ignored instead of driving
    /// the card into a state that belongs to old content.
    /// </param>
    public static string BuildDocumentHtml(string markdown, MarkdownRenderPalette palette, int token)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentNullException.ThrowIfNull(palette);

        var body = ToHtmlFragment(markdown);
        var assets = MarkdownRenderAssets.Load();

        var style = new StringBuilder(assets.KatexCss.Length + 4096);
        style.Append(assets.KatexCss);
        style.Append(assets.HighlightCss(palette.IsDark));
        style.Append(BuildLayoutCss(palette));

        var html = new StringBuilder(body.Length + style.Length + assets.KatexJs.Length + 2048);
        html.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\">");
        // No remote origins, ever: images, fonts and scripts stay inline only.
        html.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"")
            .Append("default-src 'none'; style-src 'unsafe-inline'; font-src data:; ")
            .Append("img-src data:; script-src 'unsafe-inline'; base-uri 'none'; form-action 'none'")
            .Append("\">");
        html.Append("<style>").Append(style).Append("</style></head><body>");
        html.Append("<div class=\"ezt-md\">").Append(body).Append("</div>");
        html.Append("<script>window.__eztToken=").Append(token.ToString(CultureInfo.InvariantCulture)).Append(";</script>");
        html.Append("<script>").Append(assets.KatexJs).Append("</script>");
        html.Append("<script>").Append(assets.AutoRenderJs).Append("</script>");
        html.Append("<script>").Append(assets.HighlightJs).Append("</script>");
        html.Append("<script>").Append(PostRenderScript).Append("</script>");
        html.Append("</body></html>");
        return html.ToString();
    }

    /// <summary>
    /// Renders maths with KaTeX and highlights code. Delimiters are restricted to the
    /// pairs Markdig emits, so a literal <c>$</c> in prose is never treated as maths.
    /// </summary>
    internal const string PostRenderScript = """
        (function () {
          function report() {
            try {
              // Content height, never the viewport: documentElement grows to fill the WebView, so
              // measuring it makes a short result as tall as whatever the host last set.
              var h = Math.ceil(document.body.getBoundingClientRect().height);
              if (!h || h <= 0) { h = Math.ceil(document.body.scrollHeight); }
              if (h > 0 && window.chrome && window.chrome.webview) {
                window.chrome.webview.postMessage({
                  type: 'md-size',
                  height: h,
                  token: window.__eztToken
                });
              }
            } catch (e) { }
          }

          // A wide code block or a display equation keeps its own horizontal scrollbar. Only
          // intercept when no ancestor can still consume the horizontal part, or those regions
          // become unreachable by trackpad (Codex review, PR #281).
          function canScrollHorizontally(target, deltaX) {
            var element = target;
            while (element && element !== document.documentElement) {
              if (element.scrollWidth - element.clientWidth > 1) {
                var overflowX = window.getComputedStyle(element).overflowX;
                if (overflowX === 'auto' || overflowX === 'scroll') {
                  var remaining = element.scrollWidth - element.clientWidth;
                  if ((deltaX > 0 && element.scrollLeft < remaining - 1) ||
                      (deltaX < 0 && element.scrollLeft > 1)) {
                    return true;
                  }
                }
              }
              element = element.parentElement;
            }
            return false;
          }

          // The document never scrolls (it is sized to its content), so a vertical wheel over it
          // would be swallowed by the WebView instead of scrolling the results page.
          window.addEventListener('wheel', function (event) {
            try {
              var factor = event.deltaMode === 1 ? 16 : (event.deltaMode === 2 ? 400 : 1);
              var deltaX = event.deltaX * factor;
              var deltaY = event.deltaY * factor;

              // Leave a sideways gesture to the scrollable region under the pointer.
              if (Math.abs(deltaX) >= Math.abs(deltaY) && canScrollHorizontally(event.target, deltaX)) {
                return;
              }

              window.chrome.webview.postMessage({
                type: 'md-wheel',
                deltaY: deltaY,
                token: window.__eztToken
              });
              event.preventDefault();
            } catch (e) { }
          }, { passive: false });

          try {
            if (window.renderMathInElement) {
              renderMathInElement(document.body, {
                delimiters: [
                  { left: '\\(', right: '\\)', display: false },
                  { left: '\\[', right: '\\]', display: true }
                ],
                throwOnError: false,
                strict: false
              });
            }
          } catch (e) { }
          try {
            if (window.hljs) {
              document.querySelectorAll('pre code').forEach(function (block) {
                hljs.highlightElement(block);
              });
            }
          } catch (e) { }

          // KaTeX and highlight.js both change the height, so measure after layout,
          // and again once the web fonts have settled.
          requestAnimationFrame(function () { requestAnimationFrame(report); });
          if (document.fonts && document.fonts.ready) {
            document.fonts.ready.then(report).catch(function () { });
          }
          setTimeout(report, 120);

          // The result card can be resized after the document has loaded. A narrower window
          // reflows the text and changes the content height, so the host has to hear about it:
          // without this it keeps the height measured at load and clips the wrapped content
          // (Codex review, PR #281). Coalesce bursts of changes into one report per frame.
          if (window.ResizeObserver) {
            try {
              var queued = 0;
              new ResizeObserver(function () {
                if (queued) { return; }
                queued = requestAnimationFrame(function () {
                  queued = 0;
                  report();
                });
              }).observe(document.body);
            } catch (e) { }
          }
        })();
        """;

    private static string BuildLayoutCss(MarkdownRenderPalette palette)
    {
        var size = palette.FontSize.ToString("0.##", CultureInfo.InvariantCulture);
        return $$"""
            html,body{margin:0;padding:0;background:{{Css(palette.Background)}};}
            body{
              color:{{Css(palette.Foreground)}};
              font-family:"Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;
              font-size:{{size}}px;line-height:1.55;
              -webkit-font-smoothing:antialiased;
              overflow-wrap:anywhere;
            }
            .ezt-md{padding:0;}
            .ezt-md > :first-child{margin-top:0;}
            .ezt-md > :last-child{margin-bottom:0;}
            .ezt-md h1,.ezt-md h2,.ezt-md h3,.ezt-md h4,.ezt-md h5,.ezt-md h6{
              margin:0.7em 0 0.35em;line-height:1.3;font-weight:600;
            }
            .ezt-md h1{font-size:1.5em;} .ezt-md h2{font-size:1.3em;} .ezt-md h3{font-size:1.15em;}
            .ezt-md h4,.ezt-md h5,.ezt-md h6{font-size:1em;}
            .ezt-md p{margin:0.5em 0;}
            .ezt-md ul,.ezt-md ol{margin:0.5em 0;padding-left:1.4em;}
            .ezt-md li{margin:0.18em 0;}
            .ezt-md li.task-list-item{list-style:none;margin-left:-1.2em;}
            .ezt-md blockquote{
              margin:0.6em 0;padding:0.1em 0 0.1em 0.85em;
              border-left:3px solid {{Css(palette.RuleForeground)}};
              color:{{Css(palette.MutedForeground)}};
            }
            .ezt-md a{color:{{Css(palette.LinkForeground)}};text-decoration:none;}
            .ezt-md a:hover{text-decoration:underline;}
            .ezt-md code{
              font-family:"Cascadia Mono",Consolas,"Courier New",monospace;
              font-size:0.92em;
              background:{{Css(palette.CodeBackground)}};
              padding:0.1em 0.32em;border-radius:4px;
            }
            .ezt-md pre{
              margin:0.6em 0;padding:0.65em 0.8em;overflow-x:auto;
              background:{{Css(palette.CodeBackground)}};border-radius:6px;
            }
            .ezt-md pre code{background:transparent;padding:0;font-size:0.9em;line-height:1.45;}
            .ezt-md table{border-collapse:collapse;margin:0.6em 0;font-size:0.95em;}
            .ezt-md th,.ezt-md td{
              border:1px solid {{Css(palette.RuleForeground)}};
              padding:0.3em 0.6em;text-align:left;
            }
            .ezt-md th{font-weight:600;}
            .ezt-md hr{border:0;border-top:1px solid {{Css(palette.RuleForeground)}};margin:0.9em 0;}
            .ezt-md img{max-width:100%;}
            .ezt-md .math{font-size:1.02em;}
            .ezt-md .katex-display{overflow-x:auto;overflow-y:hidden;padding:0.2em 0;}
            """;
    }

    /// <summary>
    /// Assets are copied into the output folder; only a hex colour or <c>transparent</c> from
    /// the app theme reaches the stylesheet, so nothing user-controlled can break out of CSS.
    /// </summary>
    private static string Css(string colour) =>
        HexColourRegex().IsMatch(colour ?? string.Empty) ||
        string.Equals(colour, "transparent", StringComparison.OrdinalIgnoreCase)
            ? colour!
            : "currentColor";

    [GeneratedRegex(@"^(#[0-9a-fA-F]{3,8}|transparent)$", RegexOptions.IgnoreCase)]
    private static partial Regex HexColourRegex();
}
