using System;
using System.Globalization;
using System.IO;

namespace Easydict.WinUI.Services;

/// <summary>
/// Timeline for one Markdown render, used to tell "the document never reported a height"
/// apart from "the WebView never initialised" when the formatted view does not appear.
///
/// Inert unless <c>EASYDICT_MARKDOWN_DIAGNOSTICS=1</c> is set, which is also what enables the
/// test-only fixture. Nothing here changes behaviour; it only appends one line per step to
/// <c>%TEMP%\easydict-markdown-diag.log</c> so the UI automation test can print it when a
/// render does not take over.
/// </summary>
internal static class MarkdownRenderDiagnostics
{
    private static readonly bool IsEnabled =
        Environment.GetEnvironmentVariable("EASYDICT_MARKDOWN_DIAGNOSTICS") == "1";

    private static readonly object Gate = new();

    private static readonly string LogPath =
        Path.Combine(Path.GetTempPath(), "easydict-markdown-diag.log");

    public static void Write(string message)
    {
        if (!IsEnabled)
        {
            return;
        }

        var line = string.Format(
            CultureInfo.InvariantCulture,
            "{0:O} {1}{2}",
            DateTime.UtcNow,
            message,
            Environment.NewLine);

        try
        {
            lock (Gate)
            {
                File.AppendAllText(LogPath, line);
            }
        }
        catch
        {
            // Diagnostics must never take the feature down.
        }
    }

}
