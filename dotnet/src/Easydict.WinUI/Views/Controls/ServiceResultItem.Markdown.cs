using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Easydict.WinUI.Services;

namespace Easydict.WinUI.Views.Controls;

/// <summary>
/// Markdown + LaTeX rendering for a service result (issue #277, task #62).
///
/// Kept in its own file because it is a self-contained concern: it decides whether a
/// result should be formatted, owns the lazily created WebView, and remembers the
/// per-card "show raw" choice. The plain text control stays the default path and is only
/// replaced while the formatted view is actually on screen.
/// </summary>
public sealed partial class ServiceResultItem
{
    private MarkdownResultWebViewHost? _markdownHost;

    // Per-card, per-session: the user switched this one card back to raw text.
    private bool _markdownPreferRaw;

    // The exact text the current formatted view was built from, so a re-render can be
    // skipped when nothing changed (theme switch aside).
    private string? _markdownRenderedText;
    private bool _markdownRenderedDark;

    /// <summary>
    /// Shows or hides the formatted view for a plain-text translation result.
    /// Returns true when the formatted view took over the card.
    /// </summary>
    private bool TryShowMarkdownRendering(string? translatedText)
    {
        if (!MarkdownRenderingEnabled()
            || _markdownPreferRaw
            || !MarkdownResultRenderer.ContainsMarkdownOrMath(translatedText))
        {
            HideMarkdownRendering(release: true);
            return false;
        }

        ShowMarkdownRendering(translatedText!);
        return true;
    }

    private static bool MarkdownRenderingEnabled()
    {
        try
        {
            return SettingsService.Instance.MarkdownResultRenderingEnabled;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ServiceResultItem] markdown setting read failed: {ex.Message}");
            return false;
        }
    }

    private void ShowMarkdownRendering(string translatedText)
    {
        var isDark = GetEffectiveIconTheme() == ElementTheme.Dark;

        if (_markdownHost is { IsShown: true }
            && string.Equals(_markdownRenderedText, translatedText, StringComparison.Ordinal)
            && _markdownRenderedDark == isDark)
        {
            // Already showing exactly this; nothing to redraw.
            ResultText.Visibility = Visibility.Collapsed;
            UpdateMarkdownToggleButton();
            return;
        }

        // The document may still be alive from before a hide; re-show it rather than
        // paying for another navigation.
        if (_markdownHost is { } existing
            && string.Equals(_markdownRenderedText, translatedText, StringComparison.Ordinal)
            && _markdownRenderedDark == isDark
            && existing.Reveal())
        {
            ResultText.Visibility = Visibility.Collapsed;
            UpdateMarkdownToggleButton();
            return;
        }

        _markdownHost ??= CreateMarkdownHost();

        var palette = BuildMarkdownPalette(isDark);
        ResultText.Visibility = Visibility.Collapsed;

        // ShowAsync is safe to call without awaiting from a layout pass: the WebView
        // reveals itself only after it reports a content height, so the card does not
        // flicker through a zero-height state.
        _ = _markdownHost.ShowAsync(translatedText, palette)!.ContinueWith(
            task =>
            {
                if (task.Status != TaskStatus.RanToCompletion || !task.Result)
                {
                    // Fall back to the plain text the user can always select and copy.
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _markdownPreferRaw = true;
                        HideMarkdownRendering(release: false);
                        ResultText.Visibility = Visibility.Visible;
                        UpdateMarkdownToggleButton();
                    });
                }
            },
            TaskScheduler.Default);

        _markdownRenderedText = translatedText;
        _markdownRenderedDark = isDark;
        UpdateMarkdownToggleButton();
    }

    private MarkdownResultWebViewHost CreateMarkdownHost()
    {
        var host = new MarkdownResultWebViewHost(MarkdownWebViewHost);

        host.SizingCompleted += (_, _) =>
        {
            // The formatted document owns the text area once it has a height.
            ResultText.Visibility = Visibility.Collapsed;
            UpdateMarkdownToggleButton();
        };

        host.RenderingFailed += (_, message) =>
        {
            Debug.WriteLine($"[ServiceResultItem] markdown render failed: {message}");
            _markdownPreferRaw = true;
            HideMarkdownRendering(release: false);
            ResultText.Visibility = Visibility.Visible;
            UpdateMarkdownToggleButton();
        };

        return host;
    }

    private void HideMarkdownRendering(bool release)
    {
        if (_markdownHost is null)
        {
            MarkdownWebViewHost.Visibility = Visibility.Collapsed;
            UpdateMarkdownToggleButton();
            return;
        }

        _markdownHost.Hide();

        if (release)
        {
            _markdownRenderedText = null;
        }

        if (release && _markdownHost is { IsCreated: true })
        {
            // Same reasoning as the dictionary WebView: keep the browser process
            // around for a moment in case the card is re-shown, then let it go.
            ScheduleMarkdownWebViewRelease();
        }

        UpdateMarkdownToggleButton();
    }

    private void ReleaseMarkdownRendering()
    {
        _markdownHost?.Dispose();
        _markdownHost = null;
        _markdownRenderedText = null;
        MarkdownWebViewHost.Visibility = Visibility.Collapsed;
        MarkdownWebViewHost.Children.Clear();
        UpdateMarkdownToggleButton();
    }

    private void ScheduleMarkdownWebViewRelease()
    {
        _markdownReleaseTimer ??= DispatcherQueue.CreateTimer();
        _markdownReleaseTimer.Stop();
        _markdownReleaseTimer.Interval = TimeSpan.FromSeconds(20);
        _markdownReleaseTimer.IsRepeating = false;
        _markdownReleaseTimer.Tick -= OnMarkdownReleaseTimerTick;
        _markdownReleaseTimer.Tick += OnMarkdownReleaseTimerTick;
        _markdownReleaseTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _markdownReleaseTimer;

    private void OnMarkdownReleaseTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();

        // Only release when the card is not currently showing a formatted result.
        if (_markdownHost is { IsShown: false } or null)
        {
            ReleaseMarkdownRendering();
        }
    }

    private void OnMarkdownToggleClicked(object sender, RoutedEventArgs e)
    {
        if (_serviceResult?.Result is null)
        {
            return;
        }

        _markdownPreferRaw = !_markdownPreferRaw;

        if (_markdownPreferRaw)
        {
            HideMarkdownRendering(release: false);
            ResultText.Text = _serviceResult.Result.TranslatedText;
            ResultText.Visibility = Visibility.Visible;
            UpdateMarkdownToggleButton();
            return;
        }

        UpdateTranslationUI();
    }

    /// <summary>
    /// The toggle only makes sense where a formatted view is possible at all: the
    /// setting is on, this card has Markdown, and we are not in a dictionary or error state.
    /// </summary>
    private void UpdateMarkdownToggleButton()
    {
        var visible = false;
        try
        {
            if (MarkdownRenderingEnabled()
                && _serviceResult is { IsStreaming: false, Error: null }
                && _serviceResult.Result is { } result
                && string.IsNullOrEmpty(result.RawHtml))
            {
                visible = MarkdownResultRenderer.ContainsMarkdownOrMath(result.TranslatedText);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ServiceResultItem] markdown toggle update failed: {ex.Message}");
        }

        MarkdownToggleButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            return;
        }

        // While formatted, the button offers the raw text; while raw, it offers formatting.
        // One glyph for both states on purpose: the tooltip carries the meaning, and no
        // half-remembered icon code gets invented here.
        var showingFormatted = _markdownHost is { IsShown: true } && !_markdownPreferRaw;
        ToolTipService.SetToolTip(
            MarkdownToggleButton,
            showingFormatted ? "Show raw text" : "Show formatted");
    }

    /// <summary>
    /// Colours are chosen from the effective theme rather than resolved from the shared
    /// theme dictionary: several of those keys still resolve to their Light value in Dark
    /// (issue #278), and the formatted view must not inherit that bug.
    /// </summary>
    private static MarkdownRenderPalette BuildMarkdownPalette(bool isDark)
    {
        return isDark
            ? new MarkdownRenderPalette(
                Background: "transparent",
                Foreground: "#E2E4E9",
                MutedForeground: "#C8CED8",
                LinkForeground: "#4CC2FF",
                CodeBackground: "#14FFFFFF",
                RuleForeground: "#22FFFFFF",
                AccentForeground: "#12151C",
                FontSize: 13,
                IsDark: true)
            : new MarkdownRenderPalette(
                Background: "transparent",
                Foreground: "#1F2229",
                MutedForeground: "#5F6670",
                LinkForeground: "#0078D4",
                CodeBackground: "#0D000000",
                RuleForeground: "#1F000000",
                AccentForeground: "#FFFFFF",
                FontSize: 13,
                IsDark: false);
    }

    private void DetachMarkdownRendering()
    {
        _markdownReleaseTimer?.Stop();
        _markdownReleaseTimer = null;
        ReleaseMarkdownRendering();
    }
}
