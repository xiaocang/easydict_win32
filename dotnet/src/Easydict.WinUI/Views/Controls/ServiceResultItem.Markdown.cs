using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Easydict.WinUI.Services;

namespace Easydict.WinUI.Views.Controls;

/// <summary>
/// Markdown + LaTeX rendering for a service result (issue #277, task #62).
///
/// Kept in its own file because it is a self-contained concern: it decides whether a
/// result should be formatted, owns the lazily created WebView, and remembers the
/// per-card "show raw" choice.
///
/// The plain text control always stays visible until a rendered document has reported a
/// usable height, so a failed navigation, a dropped message or a stalled WebView can never
/// leave the card empty. Every switch also bumps a version number that invalidates replies
/// belonging to a document that is no longer on screen.
/// </summary>
public sealed partial class ServiceResultItem
{
    /// <summary>How long a document may take to report its height before we give up.</summary>
    private static readonly TimeSpan MarkdownSizingTimeout = TimeSpan.FromSeconds(5);

    private MarkdownResultWebViewHost? _markdownHost;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _markdownReleaseTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _markdownSizingTimer;

    // Per-card, per-session: the user switched this one card back to raw text.
    private bool _markdownPreferRaw;

    // The exact text the current formatted view was built from, so a re-render can be
    // skipped when nothing changed (theme switch aside).
    private string? _markdownRenderedText;
    private bool _markdownRenderedDark;

    // Identifies the document we are currently waiting on or showing. Any reply carrying
    // an older value belongs to content that has already been replaced.
    private int _markdownRenderVersion;

    /// <summary>
    /// Shows or hides the formatted view for a plain-text translation result.
    /// Returns true when the formatted view was requested (not necessarily shown yet).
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
        var token = ++_markdownRenderVersion;

        // Keep the plain text on screen until this exact document reports a height.
        // This is what makes a failed or stalled navigation degrade to raw text instead
        // of an empty card.
        ResultText.Visibility = Visibility.Visible;

        _markdownRenderedText = translatedText;
        _markdownRenderedDark = isDark;
        UpdateMarkdownToggleButton();
        StartMarkdownSizingTimer(token);

        _ = _markdownHost.ShowAsync(translatedText, palette, token)!.ContinueWith(
            task =>
            {
                if (task.Status == TaskStatus.RanToCompletion && task.Result)
                {
                    return;
                }

                // Could not even start: fall back immediately and stay on raw text.
                DispatcherQueue.TryEnqueue(() => FallBackToRawText(token, "ShowAsync failed"));
            },
            TaskScheduler.Default);
    }

    private MarkdownResultWebViewHost CreateMarkdownHost()
    {
        var host = new MarkdownResultWebViewHost(MarkdownWebViewHost);

        // The rendered document cannot scroll itself. Route its wheel through the same chain the
        // dictionary WebView uses, so a viewer with no range left hands the wheel to the next one.
        host.ScrollRequested = delta =>
            TryScrollViewerChain(ResultContentScrollViewer ?? FindAncestorScrollViewer(this), delta);

        host.SizingCompleted += (_, args) =>
        {
            // A reply for a replaced document must not drive the current card.
            if (args.Token != _markdownRenderVersion)
            {
                return;
            }

            StopMarkdownSizingTimer();
            ResultText.Visibility = Visibility.Collapsed;
            UpdateMarkdownToggleButton();
        };

        host.RenderingFailed += (_, args) =>
        {
            Debug.WriteLine($"[ServiceResultItem] markdown render failed (token {args.Token}): {args.Message}");
            // Bind the failure to the request that started it, not to whatever version is
            // current by the time the callback runs.
            FallBackToRawText(args.Token, args.Message);
        };

        return host;
    }

    /// <summary>
    /// Gives up on the formatted view for this token and returns the card to plain text.
    /// Ignored when the token is stale, so a late failure cannot undo a newer result.
    /// </summary>
    private void FallBackToRawText(int token, string reason)
    {
        if (token != _markdownRenderVersion)
        {
            return;
        }

        Debug.WriteLine($"[ServiceResultItem] markdown fallback (token {token}): {reason}");

        StopMarkdownSizingTimer();
        _markdownPreferRaw = true;
        _markdownRenderVersion++;
        _markdownHost?.Hide();
        _markdownRenderedText = null;

        var text = _serviceResult?.Result?.TranslatedText;
        ResultText.Text = text ?? string.Empty;
        ResultText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        UpdateMarkdownToggleButton();
    }

    private void StartMarkdownSizingTimer(int token)
    {
        _markdownSizingTimer ??= DispatcherQueue.CreateTimer();
        _markdownSizingTimer.Stop();
        _markdownSizingTimer.Interval = MarkdownSizingTimeout;
        _markdownSizingTimer.IsRepeating = false;
        _markdownSizingTimer.Tick -= OnMarkdownSizingTimerTick;
        _markdownSizingTimer.Tick += OnMarkdownSizingTimerTick;
        _markdownSizingTimer.Start();
        _pendingMarkdownToken = token;
    }

    private void StopMarkdownSizingTimer()
    {
        _markdownSizingTimer?.Stop();
        _pendingMarkdownToken = 0;
    }

    private int _pendingMarkdownToken;

    private void OnMarkdownSizingTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        var token = _pendingMarkdownToken;
        _pendingMarkdownToken = 0;

        if (token == 0 || token != _markdownRenderVersion)
        {
            return;
        }

        // No height arrived for the current document: keep the text the user can read.
        FallBackToRawText(token, "no height reported");
    }

    private void HideMarkdownRendering(bool release)
    {
        // Invalidate any reply still in flight for the document being hidden.
        _markdownRenderVersion++;
        StopMarkdownSizingTimer();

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
        _markdownRenderVersion++;
        StopMarkdownSizingTimer();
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
        var label = "Markdown";
        try
        {
            if (MarkdownRenderingEnabled()
                && _serviceResult is { IsStreaming: false, Error: null }
                && _serviceResult.Result is { } result
                && string.IsNullOrEmpty(result.RawHtml))
            {
                visible = MarkdownResultRenderer.ContainsMarkdownOrMath(result.TranslatedText);
                if (visible && MarkdownResultRenderer.ContainsMath(result.TranslatedText))
                {
                    label = "Markdown + LaTeX";
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ServiceResultItem] markdown toggle update failed: {ex.Message}");
        }

        MarkdownViewToggle.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            return;
        }

        MarkdownViewToggleLabel.Text = label;
        AutomationProperties.SetName(MarkdownViewToggle, label);

        // The label names the format, the tooltip names the action: while formatted the click
        // returns to raw text, while raw it switches to the formatted view.
        var showingFormatted = _markdownHost is { IsShown: true } && !_markdownPreferRaw;
        var loc = LocalizationService.Instance;
        ToolTipService.SetToolTip(
            MarkdownViewToggle,
            showingFormatted
                ? loc.GetStringOrDefault("MarkdownViewToggleShowRaw", "Show raw text")
                : loc.GetStringOrDefault("MarkdownViewToggleShowFormatted", "Show formatted"));
    }

    /// <summary>
    /// Colours are chosen from the effective theme rather than resolved from the shared
    /// theme dictionary: several of those keys still resolve to their Light value in Dark
    /// (issue #278), and the formatted view must not inherit that bug.
    /// Eight-digit values are CSS #RRGGBBAA - the alpha channel is LAST.
    /// </summary>
    private static MarkdownRenderPalette BuildMarkdownPalette(bool isDark)
    {
        return isDark
            ? new MarkdownRenderPalette(
                Background: "transparent",
                Foreground: "#E2E4E9",
                MutedForeground: "#C8CED8",
                LinkForeground: "#4CC2FF",
                CodeBackground: "#FFFFFF14",
                RuleForeground: "#FFFFFF22",
                AccentForeground: "#12151C",
                FontSize: 13,
                IsDark: true)
            : new MarkdownRenderPalette(
                Background: "transparent",
                Foreground: "#1F2229",
                MutedForeground: "#5F6670",
                LinkForeground: "#0078D4",
                CodeBackground: "#0000000D",
                RuleForeground: "#0000001F",
                AccentForeground: "#FFFFFF",
                FontSize: 13,
                IsDark: false);
    }

    private void DetachMarkdownRendering()
    {
        _markdownReleaseTimer?.Stop();
        _markdownReleaseTimer = null;
        _markdownSizingTimer?.Stop();
        _markdownSizingTimer = null;
        _pendingMarkdownToken = 0;
        ReleaseMarkdownRendering();
    }
}
