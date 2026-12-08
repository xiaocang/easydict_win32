using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Easydict.WinUI.Services;

/// <summary>
/// Reads the offline rendering assets once per process and prepares them for inlining.
///
/// The files live in <c>Assets\Markdown</c> next to the executable. Nothing is fetched at
/// runtime: the WebView is not allowed to reach the network at all, so any asset that is
/// missing must degrade to plain formatting rather than to a hanging page.
/// </summary>
internal sealed class MarkdownRenderAssets
{
    private const string FontToken = "fonts/";
    private const int MaxFontBytes = 4 * 1024 * 1024;

    private static readonly Lazy<MarkdownRenderAssets> LazyInstance =
        new(() => new MarkdownRenderAssets(), isThreadSafe: true);

    private readonly string _highlightCssLight;
    private readonly string _highlightCssDark;

    private MarkdownRenderAssets()
    {
        var root = Path.Combine(AppContext.BaseDirectory, MarkdownResultRenderer.AssetsRelativePath);

        KatexCss = InlineFonts(ReadText(root, "katex.min.css"), root);
        KatexJs = GuardScript(ReadText(root, "katex.min.js"));
        AutoRenderJs = GuardScript(ReadText(root, "auto-render.min.js"));
        HighlightJs = GuardScript(ReadText(root, "highlight.min.js"));
        _highlightCssLight = GuardStyle(ReadText(root, "highlight-light.min.css"));
        _highlightCssDark = GuardStyle(ReadText(root, "highlight-dark.min.css"));
    }

    public static MarkdownRenderAssets Load() => LazyInstance.Value;

    public string KatexCss { get; }

    public string KatexJs { get; }

    public string AutoRenderJs { get; }

    public string HighlightJs { get; }

    public string HighlightCss(bool isDark) => isDark ? _highlightCssDark : _highlightCssLight;

    private static string ReadText(string root, string fileName)
    {
        try
        {
            var path = Path.Combine(root, fileName);
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception)
        {
            // A missing or locked asset must not take the result card down.
            return string.Empty;
        }
    }

    /// <summary>
    /// Replaces every <c>url(fonts/*.woff2)</c> with an inline <c>data:</c> URI so the
    /// stylesheet has no external dependency. Any font that cannot be read is left
    /// referenced but will simply not load.
    /// </summary>
    private static string InlineFonts(string css, string root)
    {
        if (css.Length == 0 || css.IndexOf(FontToken, StringComparison.Ordinal) < 0)
        {
            return css;
        }

        var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var builder = new StringBuilder(css.Length * 2);
        var index = 0;

        while (index < css.Length)
        {
            var start = css.IndexOf(FontToken, index, StringComparison.Ordinal);
            if (start < 0)
            {
                builder.Append(css, index, css.Length - index);
                break;
            }

            builder.Append(css, index, start - index);

            var end = css.IndexOf(')', start);
            if (end < 0)
            {
                builder.Append(css, start, css.Length - start);
                break;
            }

            var relative = css.Substring(start, end - start);
            builder.Append(DataUriFor(relative, root, cache));
            index = end;
        }

        return builder.ToString();
    }

    private static string DataUriFor(string relative, string root, Dictionary<string, string> cache)
    {
        if (cache.TryGetValue(relative, out var cached))
        {
            return cached;
        }

        var value = relative;
        try
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.Length is > 0 and < MaxFontBytes)
                {
                    var mime = info.Extension.ToLowerInvariant() switch
                    {
                        ".woff2" => "font/woff2",
                        ".woff" => "font/woff",
                        ".ttf" => "font/ttf",
                        _ => "application/octet-stream"
                    };
                    value = $"data:{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(path))}";
                }
            }
        }
        catch (Exception)
        {
            value = relative;
        }

        cache[relative] = value;
        return value;
    }

    /// <summary>
    /// Inlined scripts run inside a <c>&lt;script&gt;</c> element, so a literal
    /// <c>&lt;/script&gt;</c> inside the text would end the element early.
    /// </summary>
    private static string GuardScript(string script) =>
        script.Length == 0 ? script : script.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);

    private static string GuardStyle(string css) =>
        css.Length == 0 ? css : css.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase);
}
