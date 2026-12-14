using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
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
    public bool MarkdownViewVisible => IsFormattedViewVisible;
    public bool RawTextVisible => ResultText.Visibility == Visibility.Visible
        || DemoInteractiveTranslationText.Visibility == Visibility.Visible;
    public bool MarkdownToggleBadgeVisible => MarkdownViewToggle.Visibility == Visibility.Visible;
    public bool CandidateFlyoutIsOpen => DemoCandidateFlyout.IsOpen;
    public bool DemoWordHighlightVisible => _demoWordHighlighter is { Ranges.Count: > 0 };
    public bool MarkdownHasUsableHeight => _markdownHost is { IsShown: true };
    public int MarkdownActiveRequestToken => _fixtureActiveRequestToken;
    public bool MarkdownFixtureSizingSuppressed => _fixtureTimeoutSuppressionActive;
    public bool MarkdownFixtureFallbackReached =>
        _fixtureActiveRequestToken != 0 && _fixtureFallbackRequestToken == _fixtureActiveRequestToken;

    private int _fixtureActiveRequestToken;
    private int _fixtureFallbackRequestToken;
    private bool _fixtureTimeoutSuppressionActive;

    public async Task WaitForMarkdownReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MarkdownHasUsableHeight)
                return;
            await Task.Delay(50, cancellationToken);
        }

        throw new TimeoutException("The Markdown fixture did not report a usable height.");
    }

    public async Task WaitForMarkdownFallbackAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var activeToken = _fixtureActiveRequestToken;
            if (activeToken != 0 && _fixtureFallbackRequestToken == activeToken)
                return;
            await Task.Delay(50, cancellationToken);
        }

        throw new TimeoutException("The Markdown fixture did not reach either a usable height or raw-text fallback.");
    }

    public void ApplyMarkdownFixtureTimeoutFallback()
    {
        FallBackToRawText(_markdownRenderVersion, "Fixture timeout-fallback");
    }

    public void BeginMarkdownFixtureTimeoutFallback()
    {
        _markdownPreferRaw = false;
        _markdownHost ??= CreateMarkdownHost();
        _fixtureTimeoutSuppressionActive = true;
        _markdownHost.BeginFixtureSizingSuppression();
        MarkdownRenderDiagnostics.Write("fixture timeout preset began");
    }

    public void EndMarkdownFixtureTimeoutFallback()
    {
        _fixtureTimeoutSuppressionActive = false;
        _markdownHost?.EndFixtureSizingSuppression();
        _markdownPreferRaw = false;
        MarkdownRenderDiagnostics.Write("fixture timeout preset ended");
    }

    public void ToggleMarkdownRawForFixture()
    {
        ApplyMarkdownRawPreference(preferRaw: true);
    }

    public Task ApplyMarkdownFixtureTimeoutFallbackAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        BeginMarkdownFixtureTimeoutFallback();
        _markdownPreferRaw = false;
        _markdownRenderedText = null;
        var text = _serviceResult?.Result?.TranslatedText;
        if (string.IsNullOrWhiteSpace(text))
        {
            text = _serviceResult?.AiRefinementDemo?.TranslationText;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            return Task.CompletedTask;
        }

        ShowMarkdownRendering(text, forceNewRequest: true, fixtureSuppressSizing: true);
        _fixtureActiveRequestToken = _markdownRenderVersion;
        _fixtureFallbackRequestToken = 0;
        return Task.CompletedTask;
    }

    /// <summary>How long a document may take to report its height before we give up.</summary>
    private static readonly TimeSpan MarkdownSizingTimeout = TimeSpan.FromSeconds(5);

    private MarkdownResultWebViewHost? _markdownHost;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _markdownReleaseTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _markdownSizingTimer;

    // Per-card, per-session: the user switched this one card back to raw text.
    private bool _markdownPreferRaw;

    // The exact text the current formatted view was built from, so a re-render can be
    // skipped when nothing changed (theme or result font size aside).
    private string? _markdownRenderedText;
    private bool _markdownRenderedDark;
    private double _markdownRenderedFontSize;

    // AI-service cards show their interactive rich text instead of ResultText. The formatted
    // view has to replace whichever of the two is on screen, or both end up stacked in the
    // same grid cell (real device, 2026-12-09).
    private bool _markdownReplacedDemoText;

    /// <summary>
    /// True while a formatted document is actually on screen in this card's result cell.
    /// The plain-text controls must stay collapsed for as long as this holds.
    /// </summary>
    private bool IsFormattedViewVisible => _markdownHost is { IsShown: true } && !_markdownPreferRaw;

    /// <summary>
    /// True when the AI rich text owns the result cell: it has blocks, and those blocks were
    /// built from the demo state the card still carries. On these cards Result.TranslatedText
    /// can be empty, so this - not that text - decides what "raw" means.
    /// </summary>
    private bool HasRenderedDemoText =>
        DemoInteractiveTranslationText.Blocks.Count > 0
        && _serviceResult?.AiRefinementDemo is { } demo
        && ReferenceEquals(_renderedDemoState, demo);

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
            // A card that was showing the formatted view over its AI rich text must get that
            // text back, or it would be left with an empty cell.
            if (_markdownReplacedDemoText)
            {
                RestorePlainText();
            }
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

    private void ShowMarkdownRendering(
        string translatedText,
        bool forceNewRequest = false,
        bool fixtureSuppressSizing = false)
    {
        var isDark = GetEffectiveIconTheme() == ElementTheme.Dark;
        var fontSize = EffectiveMarkdownFontSize();

        if (!forceNewRequest
            && _markdownHost is { IsShown: true }
            && string.Equals(_markdownRenderedText, translatedText, StringComparison.Ordinal)
            && _markdownRenderedDark == isDark
            && Math.Abs(_markdownRenderedFontSize - fontSize) < 0.001)
        {
            // Already showing exactly this; nothing to redraw.
            HidePlainTextForFormattedView();
            UpdateMarkdownToggleButton();
            return;
        }

        // The document may still be alive from before a hide; re-show it rather than
        // paying for another navigation.
        if (!forceNewRequest
            && _markdownHost is { } existing
            && string.Equals(_markdownRenderedText, translatedText, StringComparison.Ordinal)
            && _markdownRenderedDark == isDark
            && Math.Abs(_markdownRenderedFontSize - fontSize) < 0.001
            && existing.Reveal())
        {
            HidePlainTextForFormattedView();
            UpdateMarkdownToggleButton();
            return;
        }

        _markdownHost ??= CreateMarkdownHost();

        var palette = BuildMarkdownPalette(isDark, fontSize);
        var token = ++_markdownRenderVersion;

        var suppressSizing = fixtureSuppressSizing || _fixtureTimeoutSuppressionActive;
        if (suppressSizing)
        {
            _markdownHost.SuppressSizingResponse(token);
            _fixtureActiveRequestToken = token;
            _fixtureFallbackRequestToken = 0;
        }

        // Keep a readable text control on screen until this exact document reports a height.
        // This is what makes a failed or stalled navigation degrade to raw text instead
        // of an empty card.
        if (!HasRenderedDemoText)
        {
            ResultText.Visibility = Visibility.Visible;
        }

        _markdownRenderedText = translatedText;
        _markdownRenderedDark = isDark;
        _markdownRenderedFontSize = fontSize;
        UpdateMarkdownToggleButton();
        MarkdownRenderDiagnostics.Write($"card request token={token} dark={isDark} fontSize={fontSize.ToString(System.Globalization.CultureInfo.InvariantCulture)}");

        // The height timer is armed once the WebView is ready, not before: initialising a cold
        // WebView2 environment can take seconds, and that time must not count against the
        // document's budget. On a clean CI runner the old order burned all five seconds before
        // the page had even been navigated, so the first render always fell back to raw text.
        _ = _markdownHost.ShowAsync(translatedText, palette, token, () => StartMarkdownSizingTimer(token))!.ContinueWith(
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
            HidePlainTextForFormattedView();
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

        _fixtureFallbackRequestToken = token;

        Debug.WriteLine($"[ServiceResultItem] markdown fallback (token {token}): {reason}");
        MarkdownRenderDiagnostics.Write($"card fallback token={token} reason={reason}");

        StopMarkdownSizingTimer();
        _markdownPreferRaw = true;
        _markdownRenderVersion++;
        _markdownHost?.Hide();
        _markdownRenderedText = null;

        RestorePlainText();
        UpdateMarkdownToggleButton();
    }

    /// <summary>
    /// Hides whichever text control this card shows while no formatted view is up. Both are
    /// hidden explicitly: a stale visible one would peek out above or below the WebView.
    /// </summary>
    private void HidePlainTextForFormattedView()
    {
        ResultText.Visibility = Visibility.Collapsed;
        // The AI rich text and the formatted document share one grid cell, and the AI path
        // re-shows it after this class has already started, so decide here from what is
        // actually on screen rather than from a flag captured when rendering began.
        if (DemoInteractiveTranslationText.Visibility == Visibility.Visible)
        {
            _markdownReplacedDemoText = true;
            // Word refinement belongs to the raw view: a candidate popup or highlight must not
            // outlive the text it points at.
            CancelDemoWordSelection();
            DemoInteractiveTranslationText.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Puts the card back to its unformatted text, in the control it was using before.
    /// </summary>
    private void RestorePlainText()
    {
        if (HasRenderedDemoText)
        {
            _markdownReplacedDemoText = true;
            DemoInteractiveTranslationText.Visibility = Visibility.Visible;
            ResultText.Visibility = Visibility.Collapsed;
            return;
        }

        _markdownReplacedDemoText = false;
        var text = _serviceResult?.Result?.TranslatedText;
        if (string.IsNullOrEmpty(text))
        {
            // AI cards carry the translation in the demo state; while that rich text is
            // between renders its blocks are empty, and ResultText would be blank.
            text = _serviceResult?.AiRefinementDemo?.TranslationText;
        }

        ResultText.Text = text ?? string.Empty;
        ResultText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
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
        MarkdownRenderDiagnostics.Write($"card timer start token={token}");
    }

    private void StopMarkdownSizingTimer()
    {
        _markdownSizingTimer?.Stop();
        _pendingMarkdownToken = 0;
    }

    private int _pendingMarkdownToken;
#if WINUI_TEST
    /// <summary>
    /// Delivers the request token captured immediately before Grammar mode hid Markdown
    /// through the same size-message handler used by WebView2.
    /// </summary>
    internal MarkdownDiagnosticLateSizeResult InjectDiagnosticGrammarLateSize(double height)
    {
        if (_markdownHost is null)
        {
            return MarkdownDiagnosticLateSizeResult.NotDelivered;
        }

        return _markdownHost.InjectDiagnosticSize(height);
    }
#endif

    private void OnMarkdownSizingTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        var token = _pendingMarkdownToken;
        _pendingMarkdownToken = 0;

        if (token == 0 || token != _markdownRenderVersion)
        {
            return;
        }

        MarkdownRenderDiagnostics.Write($"card timer fired token={token}");

        // No height arrived for the current document: keep the text the user can read.
        FallBackToRawText(token, "no height reported");
    }

    private void HideMarkdownRendering(bool release)
    {
#if WINUI_TEST
        _markdownHost?.CaptureDiagnosticLateSizeToken();
#endif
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
        MarkdownWebViewHost.Height = double.NaN;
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

        ApplyMarkdownRawPreference(preferRaw: !_markdownPreferRaw);
    }

    private void ApplyMarkdownRawPreference(bool preferRaw)
    {
        if (_markdownPreferRaw == preferRaw)
        {
            if (preferRaw)
            {
                RestorePlainText();
                UpdateMarkdownToggleButton();
            }
            else
            {
                UpdateTranslationUI();
            }
            return;
        }

        _markdownPreferRaw = preferRaw;
        if (preferRaw)
        {
            HideMarkdownRendering(release: false);
            RestorePlainText();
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
                && _serviceResult is { IsGrammarMode: false, IsStreaming: false, Error: null }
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
        var description = showingFormatted
            ? loc.GetStringOrDefault("MarkdownViewToggleShowRaw", "Show raw text")
            : loc.GetStringOrDefault("MarkdownViewToggleShowFormatted", "Show formatted");
        ToolTipService.SetToolTip(MarkdownViewToggle, description);
        // The label only names the format; the action (and therefore which view is up) has to be
        // readable for assistive technology and for the UI automation that records the demos.
        AutomationProperties.SetHelpText(MarkdownViewToggle, description);
    }

    /// <summary>
    /// Colours are chosen from the effective theme rather than resolved from the shared
    /// theme dictionary: several of those keys still resolve to their Light value in Dark
    /// (issue #278), and the formatted view must not inherit that bug.
    /// Eight-digit values are CSS #RRGGBBAA - the alpha channel is LAST.
    /// </summary>
    private MarkdownRenderPalette BuildMarkdownPalette(bool isDark, double fontSize)
    {
        // The WebView2 keeps painting an opaque #F3F3F3 surface even though the document is
        // transparent (measured on a real device, 2026-12-09), so transparency alone leaves a
        // grey band across the card. Paint the page with the card's own colour instead of
        // relying on the surface: read the brush that is actually painted behind the result.
        var background = MarkdownCardBackground(isDark);

        return isDark
            ? new MarkdownRenderPalette(
                Background: background,
                Foreground: "#E2E4E9",
                MutedForeground: "#C8CED8",
                LinkForeground: "#4CC2FF",
                CodeBackground: "#FFFFFF14",
                RuleForeground: "#FFFFFF22",
                AccentForeground: "#12151C",
                FontSize: fontSize,
                IsDark: true)
            : new MarkdownRenderPalette(
                Background: background,
                Foreground: "#1F2229",
                MutedForeground: "#5F6670",
                LinkForeground: "#0078D4",
                CodeBackground: "#0000000D",
                RuleForeground: "#0000001F",
                AccentForeground: "#FFFFFF",
                FontSize: fontSize,
                IsDark: false);
    }

    /// <summary>
    /// The result font size is a user setting (Appearance → result font size, and the saved-item
    /// override). A formatted document rendered at a hardcoded size would bypass it, so the
    /// document is built from whatever the plain-text control is actually using.
    /// </summary>
    private double EffectiveMarkdownFontSize()
    {
        var size = ResultText.FontSize;
        return double.IsNaN(size) || size < 1 ? 14 : size;
    }

    /// <summary>
    /// Re-renders the document that is on screen after the appearance settings changed.
    /// Only the visible case needs work: a hidden host is rebuilt from the current settings
    /// the next time it is shown, and the reveal path also compares the font size.
    /// </summary>
    private void RefreshMarkdownAppearance()
    {
        if (_markdownPreferRaw || _markdownHost is not { IsShown: true })
        {
            return;
        }

        if (_markdownRenderedText is { } text)
        {
            ShowMarkdownRendering(text);
        }
    }

    /// <summary>
    /// The card colour the rendered block has to sit on, as an opaque <c>#RRGGBB</c>.
    /// Falls back to the two theme values when the brush is not a solid, opaque one.
    /// </summary>
    private string MarkdownCardBackground(bool isDark)
    {
        if (RootBorder?.Background is SolidColorBrush brush && brush.Color.A == byte.MaxValue)
        {
            var colour = brush.Color;
            return $"#{colour.R:X2}{colour.G:X2}{colour.B:X2}";
        }

        return isDark ? "#222731" : "#FFFFFF";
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
