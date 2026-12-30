using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;
using Easydict.TranslationService.Scheduling;
using Easydict.WinUI.Services;
using TranslationLanguage = Easydict.TranslationService.Models.Language;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace Easydict.WinUI.Views.Controls;

/// <summary>
/// A collapsible result item for a single translation service.
/// Mirrors macOS EZResultView behavior with expand/collapse functionality.
/// </summary>
public sealed partial class ServiceResultItem : UserControl, IServiceResultView
{
    private ServiceQueryResult? _serviceResult;
    private bool _isHovering;
    private string? _cachedServiceId;
    private ElementTheme _cachedIconTheme;
    private BitmapImage? _cachedIcon;
    private bool _cachedIconMissing;
    private bool _iconLoadPending;
    private HashSet<string>? _alreadyShownPhonetics;
    private WebView2? _dictWebView;
    private DispatcherQueueTimer? _webViewReleaseTimer;
    private bool _webViewInitialized;
    private int _dictWebViewRenderVersion;
    private string? _foundryLocalDocsUrl;
    private MdxDictionaryTranslationService? _currentMdxService;
    private FrameworkElement? _themeRoot;
    private readonly LatestPlaybackTaskObserver _ttsPlaybackObserver = new();
    private bool _favoriteVisible;
    private bool _isFavorited;
    private bool _isSavedItemView;
    private AiRefinementDemoState? _observedAiRefinementDemo;
    private AiRefinementDemoState? _renderedDemoState;
    private IReadOnlyList<AiRefinementDemoWord>? _renderedDemoWords;
    private AiRefinementDemoState? _renderingDemoState;
    private IReadOnlyList<AiRefinementDemoWord>? _renderingDemoWords;
    private int _demoWordRenderVersion;
    private string? _renderedDemoText;
    private string? _renderedDemoCandidateKey;
    private string? _candidateFlyoutWordId;
    private bool _demoKeepSelectionWhenFlyoutCloses;
    private TextPointer? _demoSelectionAnchor;
    private List<(string WordId, int StartOffset, int EndOffset, int TextStartIndex, int TextLength, TextPointer Start, TextPointer End)> _demoWordSelectionRanges = new();
    private TextHighlighter? _demoWordHighlighter;
    private string? _demoSelectionWordId;
    private string? _demoActiveWordId;
    private int _demoKeyboardWordIndex = -1;
    private uint? _demoSelectionPointerId;
    private Windows.Foundation.Point _demoSelectionStartPoint;
    private bool _demoSelectionDragActive;
    private bool _demoSuppressHoverUntilPointerExit;
    private long _lastDemoHoverTick;
    private readonly WordRefinementClickGesture _demoClickGesture = new();

    /// <summary>
    /// Exposes the control instance for parent item hosting.
    /// </summary>
    public FrameworkElement Element => this;

    public FrameworkElement? ThemeRoot
    {
        get => _themeRoot;
        set
        {
            if (ReferenceEquals(_themeRoot, value))
            {
                return;
            }

            _themeRoot = value;
            InvalidateRenderedResultCaches();
        }
    }

    /// <summary>
    /// The full renderer includes icons, dictionary panels, actions, and optional WebView output.
    /// </summary>
    public bool IsMinimalRenderer => false;

    public bool IsSavedItemView
    {
        get => _isSavedItemView;
        set
        {
            if (_isSavedItemView == value)
                return;

            _isSavedItemView = value;
            QueueUpdateUI();
        }
    }

    /// <summary>
    /// Exposes the header panel for sticky calculation in MiniWindow.
    /// </summary>
    public FrameworkElement HeaderPanel => HeaderBar;

    /// <summary>
    /// Exposes the action buttons panel for sticky calculation in MiniWindow.
    /// </summary>
    public FrameworkElement ActionButtonsPanel => ActionButtons;


    /// <summary>
    /// Event raised when the expand/collapse state is toggled.
    /// </summary>
    public event EventHandler<ServiceQueryResult>? CollapseToggled;

    /// <summary>
    /// Event raised when user clicks to expand a manual-query service that hasn't been queried yet.
    /// The subscriber should trigger the actual translation query for this service.
    /// </summary>
    public event EventHandler<ServiceQueryResult>? QueryRequested;

    public event EventHandler<ServiceQueryResult>? FoundryLocalStartRequested;

    public event EventHandler<ServiceQueryResult>? FavoriteRequested;

    public event EventHandler? CopyCompleted;

    public ServiceResultItem()
    {
        this.InitializeComponent();
        DemoInteractiveTranslationText.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnDemoTranslationPointerPressed),
            handledEventsToo: true);
        DemoInteractiveTranslationText.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnDemoTranslationPointerMoved),
            handledEventsToo: true);
        DemoInteractiveTranslationText.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnDemoTranslationPointerReleased),
            handledEventsToo: true);
        DemoInteractiveTranslationText.AddHandler(
            UIElement.PointerEnteredEvent,
            new PointerEventHandler(OnDemoTranslationPointerEntered),
            handledEventsToo: true);
        DemoInteractiveTranslationText.AddHandler(
            UIElement.PointerExitedEvent,
            new PointerEventHandler(OnDemoTranslationPointerExited),
            handledEventsToo: true);
        ResultContentScrollViewer.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnResultContentPointerPressed),
            handledEventsToo: true);
        ResultContentScrollViewer.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnResultContentPointerMoved),
            handledEventsToo: true);
        ResultContentScrollViewer.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnResultContentPointerReleased),
            handledEventsToo: true);
        RootBorder.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnDemoCardBlankPointerPressed),
            handledEventsToo: true);
        RootBorder.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnCardPointerMoved),
            handledEventsToo: true);
        RootBorder.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnCardPointerReleased),
            handledEventsToo: true);
        DemoInteractiveTranslationText.KeyDown += OnDemoTranslationKeyDown;
        // The candidate flyout's light-dismiss overlay sits above the result text and consumes the
        // press before it reaches that text element, so a press on another word never arrives. Passing
        // input through to the control root (not to the text element the flyout is anchored to) is what
        // actually routes the press back into this control's pointer handlers.
        DemoCandidateFlyout.OverlayInputPassThroughElement = this;
        DemoInteractiveTranslationText.PointerCaptureLost += OnDemoTranslationPointerCaptureLost;
        DemoInteractiveTranslationText.PointerCanceled += OnDemoTranslationPointerCanceled;
        Loaded += OnLoaded;
        ActualThemeChanged += OnActualThemeChanged;
        var loc = LocalizationService.Instance;
        ToolTipService.SetToolTip(ReplaceButton, loc.GetString("InsertReplace"));
        ToolTipService.SetToolTip(ErrorIcon, ServiceResultStatusTextProvider.GetTranslationErrorTooltipText());
        ToolTipService.SetToolTip(RetryButton, ServiceResultStatusTextProvider.GetRetryText());
        PendingQueryText.Text = ServiceResultStatusTextProvider.GetPendingQueryHintText();
        FoundryLocalStartButton.Content = loc.GetString(FoundryLocalResources.UiKeys.StartButton);
        FoundryLocalDocsLink.Content = loc.GetString(FoundryLocalResources.UiKeys.DocsLinkText);
        FoundryLocalDocsLink.NavigateUri = new Uri(FoundryLocalResources.InstallDocumentationUrl);
    }

    /// <summary>
    /// Re-runs <see cref="UpdateUI"/> to pick up changes in the demotion state (e.g., when
    /// <see cref="SettingsService.HideEmptyServiceResults"/> is toggled at runtime).
    /// </summary>

    public (bool IsVisible, bool IsFavorited) FavoriteState => (_favoriteVisible, _isFavorited);

    public void SetFavoriteState(bool isVisible, bool isFavorited)
    {
        _favoriteVisible = isVisible;
        _isFavorited = isFavorited;
        UpdateFavoriteButton();
    }
    public void RefreshDemotionState() => QueueUpdateUI();

    public void ApplyAppearance(AppearanceSettings settings)
    {
        RootBorder.Margin = new Thickness(0, 0, 0, _isSavedItemView ? 0 : SettingsService.Instance.CompactMode ? 4 : 8);
        ServiceNameText.FontSize = settings.ServiceNameFontSize;
        StatusText.FontSize = settings.StatusFontSize;
        ResultText.FontSize = _isSavedItemView ? 14 * AppearanceService.FontScale : settings.ResultFontSize;
        DemoInteractiveTranslationText.FontSize = ResultText.FontSize;
        CorrectedText.FontSize = _isSavedItemView ? 14 * AppearanceService.FontScale : settings.ResultFontSize;
        ApplyPhoneticAppearance(settings.PhoneticFontSize);
        RefreshMarkdownAppearance();
        if (_dictWebView is not null && _dictWebViewRenderedFontScale != AppearanceService.FontScale) QueueUpdateUI();
    }

    /// <summary>
    /// Applies the phonetic badge size. The size is baked into every badge, so a change has to
    /// invalidate the render cache and rebuild the panel: without it, dragging the phonetic
    /// size slider would keep the old badges until the next query (issue #249).
    /// </summary>
    private void ApplyPhoneticAppearance(double phoneticFontSize)
    {
        if (Math.Abs(phoneticFontSize - _phoneticFontSize) < 0.001)
        {
            return;
        }

        _phoneticFontSize = phoneticFontSize;
        _phoneticsRenderValid = false;
        if (_serviceResult?.Result is { } result)
        {
            UpdatePhonetics(result);
        }
    }

    public void RefreshThemeChrome()
    {
        ApplyServiceChromeForCurrentTheme(force: true);
    }

    public ResultMessageView Feedback => ResultFeedback;
    public event EventHandler<ResultRenderingEventArgs>? RenderingStatusChanged;

    public void Cleanup()
    {
        _demoClickGesture.Cancel();
        DemoInteractiveTranslationText.ReleasePointerCaptures();
        ResultFeedback.Cleanup();
        _ttsPlaybackObserver.Invalidate();
        Debug.WriteLine(
            $"[ServiceResultItem] Cleanup serviceId={_cachedServiceId ?? _serviceResult?.ServiceId ?? "<none>"} webViewInitialized={_webViewInitialized}");

        Loaded -= OnLoaded;
        ActualThemeChanged -= OnActualThemeChanged;

        if (_serviceResult != null)
        {
            _serviceResult.PropertyChanged -= OnServiceResultPropertyChanged;
            if (_serviceResult.AiRefinementDemo?.IsLive == true) _serviceResult.AiRefinementDemo = null;
        }
        AttachAiRefinementDemoState(null);

        CancelDictionaryWebViewRelease();
        ReleaseDictionaryWebView();
        DetachMarkdownRendering();
        if (_webViewReleaseTimer is not null)
        {
            _webViewReleaseTimer.Tick -= OnDictionaryWebViewReleaseTimerTick;
            _webViewReleaseTimer = null;
        }

        _serviceResult = null;
        _currentMdxService = null;
        _themeRoot = null;
        _cachedServiceId = null;
        _cachedIconTheme = ElementTheme.Default;
        _cachedIcon = null;
        _cachedIconMissing = false;
        _iconLoadPending = false;
        _alreadyShownPhonetics = null;
        _updateUIPending = false;
        _updateUIRequestVersion = 0;
        _renderedUpdateUIVersion = 0;
        _streamingFastPathPending = false;
        InvalidateRenderedResultCaches();
        _webViewInitialized = false;
        _dictWebViewRenderVersion++;

        ServiceNameText.Text = string.Empty;
        ServiceIcon.Source = null;
        LoadingIndicator.IsActive = false;
        LoadingIndicator.Visibility = Visibility.Collapsed;
        ErrorIcon.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Collapsed;
        ReplaceButton.Visibility = Visibility.Collapsed;
        ResultText.Text = string.Empty;
        DemoInteractiveTranslationText.Blocks.Clear();
        _markdownReplacedDemoText = false;
        _demoWordHighlighter?.Ranges.Clear();
        _demoWordSelectionRanges.Clear();
        _demoSelectionAnchor = null;
        _demoSelectionWordId = null;
        _demoActiveWordId = null;
        _demoKeyboardWordIndex = -1;
        _demoSelectionPointerId = null;
        _demoSelectionDragActive = false;
        _demoSuppressHoverUntilPointerExit = false;
        DemoInteractiveTranslationText.Visibility = Visibility.Collapsed;
        DemoCandidateFlyout.Hide();
        DemoContextFlyout.Hide();
        DemoContextDisclosureButton.Visibility = Visibility.Collapsed;
        DemoCandidateOptionsList.ItemsSource = null;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ErrorText.Text = string.Empty;
        StatusText.Text = string.Empty;
        PhoneticPanel.Children.Clear();
        PhoneticPanel.Visibility = Visibility.Collapsed;
        DictionaryPanel.Children.Clear();
        DictionaryPanel.Visibility = Visibility.Collapsed;
        PendingQueryText.Visibility = Visibility.Collapsed;
        DictWebViewHost.Visibility = Visibility.Collapsed;
        ResultText.Visibility = Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;
        FoundryLocalRecoveryPanel.Visibility = Visibility.Collapsed;
        FoundryLocalStartButton.Visibility = Visibility.Collapsed;
        FoundryLocalDocsLink.Visibility = Visibility.Collapsed;
        ContentArea.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// The service query result to display.
    /// </summary>
    public ServiceQueryResult? ServiceResult
    {
        get => _serviceResult;
        set
        {
            if (_serviceResult != null)
            {
                _serviceResult.PropertyChanged -= OnServiceResultPropertyChanged;
            }
            AttachAiRefinementDemoState(null);

            _serviceResult = value;
            InvalidateRenderedResultCaches();

            if (_serviceResult != null)
            {
                _serviceResult.PropertyChanged += OnServiceResultPropertyChanged;
                AttachAiRefinementDemoState(_serviceResult.AiRefinementDemo);
            }

            UpdateUI();
        }
    }

    /// <summary>
    /// Set of phonetic keys (e.g., "US:/həˈloʊ/") that have already been shown
    /// by a previous service. These phonetics will be hidden to avoid duplication.
    /// </summary>
    public HashSet<string>? AlreadyShownPhonetics
    {
        get => _alreadyShownPhonetics;
        set
        {
            if (IsSamePhoneticDeduplication(_alreadyShownPhonetics, value))
            {
                return;
            }

            _alreadyShownPhonetics = value is { Count: > 0 }
                ? new HashSet<string>(value)
                : null;
            _phoneticsRenderValid = false;
            // Re-render phonetics when this changes
            if (_serviceResult?.Result != null)
            {
                UpdatePhonetics(_serviceResult.Result);
            }
        }
    }

    /// <summary>
    /// Returns the phonetic keys that this item is currently displaying.
    /// Used by parent views to track shown phonetics for deduplication.
    /// </summary>
    public IEnumerable<string> GetDisplayedPhoneticKeys()
    {
        if (_serviceResult?.Result == null) return Array.Empty<string>();

        return PhoneticDisplayHelper.GetDisplayPhonetics(_serviceResult.Result)
            .Select(p => $"{p.Accent}:{p.Text}");
    }

    /// <summary>
    /// Coalesce multiple PropertyChanged events into a single UpdateUI call.
    /// Setting StreamingText fires 3 PropertyChanged events (StreamingText, DisplayText,
    /// ContentVisibility) — without coalescing, each enqueues a redundant full UpdateUI().
    /// </summary>
    private bool _updateUIPending;
    private int _updateUIRequestVersion;
    private int _renderedUpdateUIVersion;

    private void OnServiceResultPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServiceQueryResult.AiRefinementDemo))
        {
            AttachAiRefinementDemoState(_serviceResult?.AiRefinementDemo);
            QueueUpdateUI();
            return;
        }

        // Streaming hot path: while IsStreaming, only StreamingText/DisplayText change
        // per chunk. Skip the heavy full UpdateUI (icon load, theme, error/grammar
        // branches, ~30 property writes) and just refresh the text TextBlock — the
        // rest of the state is already correct from the IsStreaming transition.
        // IsStreaming → false transitions arrive as separate PropertyChanged events
        // that fall through to the full UpdateUI below.
        if (_serviceResult?.IsStreaming == true
            && (e.PropertyName == nameof(ServiceQueryResult.StreamingText)
                || e.PropertyName == nameof(ServiceQueryResult.DisplayText)))
        {
            if (!_streamingFastPathPending)
            {
                _streamingFastPathPending = true;
                DispatcherQueue.TryEnqueue(() =>
                {
                    _streamingFastPathPending = false;
                    UpdateStreamingTextOnly();
                });
            }
            return;
        }

        QueueUpdateUI();
    }

    private void AttachAiRefinementDemoState(AiRefinementDemoState? state)
    {
        if (ReferenceEquals(_observedAiRefinementDemo, state)) return;
        if (_observedAiRefinementDemo is not null)
        {
            _observedAiRefinementDemo.PropertyChanged -= OnAiRefinementDemoStatePropertyChanged;
        }

        _observedAiRefinementDemo = state;
        _demoWordRenderVersion++;
        _renderingDemoState = null;
        _renderingDemoWords = null;
        _renderedDemoState = null;
        _renderedDemoText = null;
        _renderedDemoCandidateKey = null;
        if (state is not null)
        {
            state.PropertyChanged += OnAiRefinementDemoStatePropertyChanged;
        }
    }

    private void OnAiRefinementDemoStatePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnAiRefinementDemoStatePropertyChanged(sender, e));
            return;
        }

        var state = _observedAiRefinementDemo;
        if (state is null || !ReferenceEquals(sender, state) || _serviceResult is null) return;
        if (e.PropertyName == nameof(AiRefinementDemoState.Words)) _renderedDemoState = null;
        if (e.PropertyName == nameof(AiRefinementDemoState.TranslationText)
            && _serviceResult.Result is { } result
            && result.ResultKind == TranslationResultKind.Success
            && !string.Equals(result.TranslatedText, state.TranslationText, StringComparison.Ordinal))
        {
            _serviceResult.Result = result with { TranslatedText = state.TranslationText };
        }

        QueueUpdateUI();
    }

    private bool _streamingFastPathPending;
    private bool _phoneticsRenderValid;
    private TranslationResult? _phoneticsRenderedResult;
    private string? _phoneticsRenderedDeduplicationKey;
    private ElementTheme _phoneticsRenderedTheme;
    private double _phoneticsRenderedFontSize;

    /// <summary>Phonetic badge font size in DIPs, seeded from the current settings.</summary>
    private double _phoneticFontSize = AppearanceService.PhoneticFontSize;
    private bool _dictionaryRenderValid;
    private TranslationResult? _dictionaryRenderedResult;
    private ElementTheme _dictionaryRenderedTheme;
    private bool _dictionaryRenderedHasDefinitions;
    private string? _dictWebViewRenderedRawHtml;
    private string? _dictWebViewRenderedServiceId;
    private ElementTheme _dictWebViewRenderedTheme;
    private double _dictWebViewRenderedFontScale;
    private bool _dictWebViewRenderedHighContrast;
    private bool _dictWebViewRenderedHtmlReady;
    private bool _serviceChromeApplied;
    private ElementTheme _serviceChromeAppliedTheme;

    private void QueueUpdateUI()
    {
        unchecked
        {
            _updateUIRequestVersion++;
        }

        if (_updateUIPending)
        {
            return;
        }

        _updateUIPending = true;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                _updateUIPending = false;
                if (_renderedUpdateUIVersion == _updateUIRequestVersion)
                {
                    return;
                }

                UpdateUI();
            }))
        {
            _updateUIPending = false;
        }
    }

    private void InvalidateRenderedResultCaches()
    {
        _demoWordRenderVersion++;
        _renderingDemoState = null;
        _renderingDemoWords = null;
        _phoneticsRenderValid = false;
        _phoneticsRenderedResult = null;
        _phoneticsRenderedDeduplicationKey = null;
        _dictionaryRenderValid = false;
        _dictionaryRenderedResult = null;
        _dictionaryRenderedHasDefinitions = false;
        _dictWebViewRenderedRawHtml = null;
        _dictWebViewRenderedServiceId = null;
        _dictWebViewRenderedHtmlReady = false;
        _renderedDemoState = null;
        _renderedDemoText = null;
        _renderedDemoCandidateKey = null;
        _serviceChromeApplied = false;
    }

    private static bool IsSamePhoneticDeduplication(
        HashSet<string>? current,
        HashSet<string>? next)
    {
        var currentCount = current?.Count ?? 0;
        var nextCount = next?.Count ?? 0;
        if (currentCount != nextCount)
        {
            return false;
        }

        return currentCount == 0 || current!.SetEquals(next!);
    }

    private static string? CreatePhoneticDeduplicationKey(HashSet<string>? phonetics)
    {
        if (phonetics is null || phonetics.Count == 0)
        {
            return null;
        }

        return string.Join(
            "\u001F",
            phonetics.OrderBy(static key => key, StringComparer.Ordinal));
    }

    private void UpdateStreamingTextOnly()
    {
        using var hotspot = UiThreadHotspotDiagnostics.Measure("ServiceResultItem.UpdateStreamingTextOnly");

        if (_serviceResult == null || !_serviceResult.IsStreaming)
        {
            return;
        }

        var text = string.IsNullOrEmpty(_serviceResult.StreamingText)
            ? ServiceResultStatusTextProvider.GetWaitingForResponseText()
            : _serviceResult.StreamingText;

        var target = _serviceResult.IsGrammarMode ? CorrectedText : ResultText;
        target.Text = text;
    }

    private void UpdateUI()
    {
        using var hotspot = UiThreadHotspotDiagnostics.Measure("ServiceResultItem.UpdateUI");
        _renderedUpdateUIVersion = _updateUIRequestVersion;

        if (_serviceResult == null)
        {
            return;
        }

        // Demote no-result rows: keep them visible in the list but grayed out, force-collapsed,
        // and not expandable. MainPage additionally reorders demoted rows to the bottom.
        var hideEmpty = SettingsService.Instance.HideEmptyServiceResults
            && !_serviceResult.IsLoading
            && !_serviceResult.IsStreaming
            && !_serviceResult.HasError
            && _serviceResult.Result?.ResultKind == TranslationResultKind.NoResult;
        if (hideEmpty)
        {
            _serviceResult.IsExpanded = false;
        }
        RootBorder.Opacity = hideEmpty || _serviceResult.ShowPendingQueryHint ? 0.5 : 1.0;
        ArrowIcon.Visibility = hideEmpty ? Visibility.Collapsed : Visibility.Visible;
        var minimal = MinimalThemeService.IsActive;

        // Service info
        ServiceNameText.Text = _serviceResult.ServiceDisplayName;
        UpdateOriginChrome(minimal);
        var iconTheme = GetEffectiveIconTheme();

        // Load service icon only when ServiceId changes (avoid repeated allocations during streaming)
        if (minimal)
        {
            HideServiceIcon();
        }
        else
        {
            EnsureServiceIcon(_serviceResult.ServiceId, iconTheme);
        }

        // Loading state
        LoadingIndicator.IsActive = !minimal && _serviceResult.IsLoading;
        LoadingIndicator.Visibility = !minimal && _serviceResult.IsLoading ? Visibility.Visible : Visibility.Collapsed;

        // Error state
        var hasError = _serviceResult.HasError && !_serviceResult.IsLoading;
        ErrorIcon.Visibility = hasError ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.Visibility = hasError && !_serviceResult.IsStreaming
            ? Visibility.Visible : Visibility.Collapsed;

        StatusText.Text = ServiceResultStatusTextProvider.GetStatusText(_serviceResult);

        // Arrow direction
        ArrowIcon.Glyph = _serviceResult.ArrowGlyph;

        // Content visibility: show during streaming, when result available, or for pending query hint
        var showPendingHint = _serviceResult.IsExpanded && _serviceResult.ShowPendingQueryHint;
        var showContent = _serviceResult.IsExpanded &&
            (_serviceResult.HasResult || _serviceResult.IsStreaming || showPendingHint || _serviceResult.Diagnostics is not null);
        ContentArea.Visibility = showContent ? Visibility.Visible : Visibility.Collapsed;

        // Update header corner radius based on expand state
        HeaderBar.CornerRadius = minimal
            ? new CornerRadius(0)
            : showContent ? new CornerRadius(8, 8, 0, 0) : new CornerRadius(8);

        // Pending query hint visibility
        PendingQueryText.Visibility = showPendingHint ? Visibility.Visible : Visibility.Collapsed;

        // Branch based on mode
        if (_serviceResult.IsGrammarMode)
        {
            UpdateGrammarUI();
        }
        else
        {
            UpdateTranslationUI();
        }

        UpdateAiRefinementDemoUi();
        ApplyMinimalChrome();
        if (!minimal && !_isHovering)
        {
            ApplyServiceChromeForCurrentTheme();
        }
        else
        {
            ApplyHeaderForegroundForCurrentChrome();
        }
        UpdateFavoriteButton();
        ApplyResultActionState();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyServiceChromeForCurrentTheme(force: true);

        // ServiceResult can be assigned before this control is attached to the visual tree.
        // Defer WebView2 initialization until Loaded, then re-check the current result/state.
        if (_serviceResult is { IsExpanded: true, Result.RawHtml.Length: > 0 })
        {
            UpdateUI();
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        _cachedIcon = null;
        _cachedIconMissing = false;
        _iconLoadPending = false;
        InvalidateRenderedResultCaches();
        // A live theme switch has to repaint the card before the result is rebuilt. UpdateUI()
        // re-renders a formatted document while it lays the translation out, and that palette
        // reads the brush painted behind the result (MarkdownCardBackground). Applying the
        // chrome afterwards would hand the document the brush of the theme we just left, so
        // the block and the card would disagree until some later update ran.
        ApplyServiceChromeForCurrentTheme(force: true);
        RefreshDemoWordHighlighterTheme();
        UpdateUI();
    }

    private ElementTheme GetEffectiveIconTheme()
    {
        return ThemeRoot?.ActualTheme ?? ActualTheme;
    }

    /// <summary>
    /// Mark non-native services (plugins, imported dictionaries): badge next to the name, accent
    /// stripe at the left edge, corner mark on the icon and an explanatory tooltip on the header.
    /// </summary>
    private void UpdateOriginChrome(bool minimal)
    {
        if (_serviceResult is null)
        {
            return;
        }

        var origin = _serviceResult.Origin;
        var badge = origin.IsNative ? null : ServiceOriginHelper.BadgeText(origin);
        var show = !string.IsNullOrEmpty(badge);

        OriginBadgeText.Text = badge ?? string.Empty;
        OriginBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OriginAccentStripe.Visibility = show && !minimal ? Visibility.Visible : Visibility.Collapsed;
        UpdateOriginCornerIcon();

        var tooltip = show ? ServiceOriginHelper.Tooltip(origin) : null;
        ToolTipService.SetToolTip(HeaderBar, tooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(OriginBadge, tooltip ?? badge ?? string.Empty);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(
            OriginBadge, $"ServiceResultOriginBadge_{_serviceResult.ServiceId}");
    }

    private void UpdateOriginCornerIcon()
    {
        var show = _serviceResult is { IsPluginService: true }
            && !MinimalThemeService.IsActive
            && ServiceIcon.Visibility == Visibility.Visible;
        OriginCornerIcon.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideServiceIcon()
    {
        _cachedServiceId = null;
        _cachedIconTheme = ElementTheme.Default;
        _cachedIcon = null;
        _cachedIconMissing = false;
        _iconLoadPending = false;
        ServiceIcon.Source = null;
        ServiceIcon.Visibility = Visibility.Collapsed;
    }

    private void EnsureServiceIcon(string serviceId, ElementTheme iconTheme)
    {
        if (string.Equals(_cachedServiceId, serviceId, StringComparison.Ordinal) &&
            _cachedIconTheme == iconTheme)
        {
            ServiceIcon.Source = _cachedIcon;
            ServiceIcon.Visibility = _cachedIcon is not null
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (_cachedIcon is null && !_cachedIconMissing)
            {
                QueueServiceIconLoad();
            }

            return;
        }

        _cachedServiceId = serviceId;
        _cachedIconTheme = iconTheme;
        _cachedIcon = null;
        _cachedIconMissing = false;
        ServiceIcon.Source = null;
        ServiceIcon.Visibility = Visibility.Collapsed;
        QueueServiceIconLoad();
    }

    private void QueueServiceIconLoad()
    {
        if (_iconLoadPending || _cachedIconMissing)
        {
            return;
        }

        _iconLoadPending = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, LoadServiceIconIfCurrent))
        {
            _iconLoadPending = false;
        }
    }

    private void LoadServiceIconIfCurrent()
    {
        _iconLoadPending = false;

        var serviceId = _cachedServiceId;
        if (string.IsNullOrEmpty(serviceId) || _cachedIcon is not null || _cachedIconMissing)
        {
            return;
        }

        using var hotspot = UiThreadHotspotDiagnostics.Measure("ServiceResultItem.LoadServiceIcon");

        try
        {
            var iconTheme = _cachedIconTheme;
            var icon = new BitmapImage(ServiceIconAssetResolver.GetIconUri(serviceId, iconTheme));
            if (!string.Equals(_cachedServiceId, serviceId, StringComparison.Ordinal) ||
                _cachedIconTheme != iconTheme)
            {
                return;
            }

            _cachedIcon = icon;
            ServiceIcon.Source = icon;
            ServiceIcon.Visibility = Visibility.Visible;
            UpdateOriginCornerIcon();
        }
        catch
        {
            if (string.Equals(_cachedServiceId, serviceId, StringComparison.Ordinal))
            {
                _cachedIcon = null;
                _cachedIconMissing = true;
                ServiceIcon.Source = null;
                ServiceIcon.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplyMinimalChrome()
    {
        if (!MinimalThemeService.IsActive || _serviceResult is null)
        {
            return;
        }

        var hasActionableStatus =
            _serviceResult.IsLoading ||
            _serviceResult.ShowPendingQueryHint ||
            _serviceResult.HasError;
        StatusText.Visibility = hasActionableStatus ? Visibility.Visible : Visibility.Collapsed;
        ActionButtons.Visibility = Visibility.Collapsed;
        ReplaceButton.Visibility = Visibility.Collapsed;
        PlayButton.Visibility = Visibility.Collapsed;
        CopyButton.Visibility = Visibility.Collapsed;
        HeaderCopyButton.Visibility = Visibility.Collapsed;
    }

    private void UpdateTranslationUI()
    {
        GrammarResultPanel.Visibility = Visibility.Collapsed;
        var resultTextBrush = FindServiceChromeBrushFallback(
                "QueryTextBrush",
                "TextFillColorPrimaryBrush")
            ?? ResultText.Foreground;
        var infoTextBrush = FindServiceChromeBrushFallback(
                "TextFillColorSecondaryBrush",
                "ExampleTextBrush")
            ?? resultTextBrush;

        // Result text - handle streaming state
        // The formatted view never owns the card by default: every update starts from the
        // plain-text state, and only the plain-text branch below may take it back over.
        HideMarkdownRendering(release: false);
        if (_serviceResult!.IsStreaming)
        {
            // Show streaming text or placeholder while waiting for first chunk
            ResultText.Text = string.IsNullOrEmpty(_serviceResult.StreamingText)
                ? ServiceResultStatusTextProvider.GetWaitingForResponseText()
                : _serviceResult.StreamingText;
            ResultText.Foreground = resultTextBrush;
            ResultText.Visibility = Visibility.Visible;
            HideErrorPanel();
            PhoneticPanel.Visibility = Visibility.Collapsed;
            DictionaryPanel.Visibility = Visibility.Collapsed;
            HideDictionaryWebView(scheduleRelease: true);
            ActionButtons.Visibility = Visibility.Collapsed; // Don't show buttons during streaming
        }
        else if (_serviceResult.Result != null)
        {
            if (_serviceResult.Result.ResultKind == TranslationResultKind.NoResult)
            {
                ResultText.Text = _serviceResult.Result.InfoMessage ?? string.Empty;
                ResultText.Foreground = infoTextBrush;
                ResultText.Visibility = string.IsNullOrWhiteSpace(ResultText.Text)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                HideErrorPanel();
                PhoneticPanel.Visibility = Visibility.Collapsed;
                DictionaryPanel.Visibility = Visibility.Collapsed;
                HideDictionaryWebView(scheduleRelease: true);
                ActionButtons.Visibility = Visibility.Collapsed;
                ReplaceButton.Visibility = Visibility.Collapsed;
                PlayButton.Visibility = Visibility.Collapsed;
            }
            else if (!string.IsNullOrEmpty(_serviceResult.Result.RawHtml))
            {
                // Rich HTML from MDX dictionary with MDD resources — render in WebView2
                PhoneticPanel.Visibility = Visibility.Collapsed;
                DictionaryPanel.Visibility = Visibility.Collapsed;
                HideErrorPanel();
                if (IsCurrentDictionaryWebViewHtml(_serviceResult.Result.RawHtml, _serviceResult.ServiceId)
                    && _dictWebViewRenderedHtmlReady)
                {
                    ResultText.Visibility = Visibility.Collapsed;
                    DictWebViewHost.Visibility = Visibility.Visible;
                    if (_dictWebView is { } dictWebView)
                    {
                        dictWebView.Visibility = Visibility.Visible;
                    }
                }
                else if (IsCurrentDictionaryWebViewHtml(_serviceResult.Result.RawHtml, _serviceResult.ServiceId))
                {
                    ShowRawHtmlTextOnly(_serviceResult.Result, resultTextBrush);
                }
                else
                {
                    ShowRawHtmlPlainTextFallback(_serviceResult.Result, resultTextBrush, scheduleWebViewRelease: false);
                    if (_serviceResult.IsExpanded && IsLoaded)
                        _ = RenderHtmlDefinitionAsync(_serviceResult.Result.RawHtml, _serviceResult.ServiceId);
                }
                ActionButtons.Visibility = Visibility.Visible;
                ReplaceButton.Visibility = TextInsertionService.HasSourceWindow ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                // Hide WebView2 for non-HTML results
                HideDictionaryWebView(scheduleRelease: true);

                UpdatePhonetics(_serviceResult.Result);
                var hasDefinitions = UpdateDictionary(_serviceResult.Result);

                // Hide TranslatedText when definitions are shown and TranslatedText is
                // a flattened version of definitions (redundant). Youdao builds TranslatedText
                // from definitions; GoogleWeb has independent plain translation.
                if (hasDefinitions && DictionaryDisplayHelper.IsTranslatedTextRedundantWithDefinitions(_serviceResult.Result))
                {
                    ResultText.Visibility = Visibility.Collapsed;
                }
                else
                {
                    ResultText.Text = _serviceResult.Result.TranslatedText;
                    ResultText.Foreground = resultTextBrush;
                    ResultText.Visibility = Visibility.Visible;
                    // Markdown + LaTeX rendering (task #62). Takes over only when the setting
                    // is on and the text really contains Markdown; otherwise the plain text
                    // stays exactly as before.
                    TryShowMarkdownRendering(_serviceResult.Result.TranslatedText);
                }

                HideErrorPanel();
                ActionButtons.Visibility = Visibility.Visible;
                ReplaceButton.Visibility = TextInsertionService.HasSourceWindow ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        else if (_serviceResult.Error != null)
        {
            ErrorText.Text = GetErrorDisplayText(_serviceResult);
            ErrorPanel.Visibility = Visibility.Visible;
            ErrorText.Visibility = Visibility.Visible;
            UpdateFoundryLocalRecoveryUi(_serviceResult.Error);
            ResultText.Visibility = Visibility.Collapsed;
            PhoneticPanel.Visibility = Visibility.Collapsed;
            DictionaryPanel.Visibility = Visibility.Collapsed;
            HideDictionaryWebView(scheduleRelease: true);
            ActionButtons.Visibility = Visibility.Visible;
            ReplaceButton.Visibility = Visibility.Collapsed;
            PlayButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            ResultText.Text = "";
            ResultText.Visibility = Visibility.Collapsed;
            HideErrorPanel();
            PhoneticPanel.Visibility = Visibility.Collapsed;
            DictionaryPanel.Visibility = Visibility.Collapsed;
            HideDictionaryWebView(scheduleRelease: true);
            ActionButtons.Visibility = Visibility.Collapsed;
        }
    }

    public void RefreshAiRefinementDemoLocalization() => QueueUpdateUI();

    private void UpdateAiRefinementDemoUi()
    {
        EnsureLiveRefinementState();
        var state = _serviceResult?.AiRefinementDemo;
        var hasResult = _serviceResult is { IsGrammarMode: false, IsStreaming: false, IsLoading: false,
            Result: { ResultKind: TranslationResultKind.Success, RawHtml: null } };
        if (state is null || !hasResult)
        {
            DemoContextDisclosureButton.Visibility = Visibility.Collapsed;
            DemoRefinementProgress.IsActive = false;
            DemoRefinementProgress.Visibility = Visibility.Collapsed;
            DemoRefinementRetryButton.Visibility = Visibility.Collapsed;
            DemoInteractiveTranslationText.Visibility = Visibility.Collapsed;
            DemoCandidateFlyout.Hide();
            DemoContextFlyout.Hide();
            ClearDemoWordHighlight();
            _renderedDemoState = null;
            _renderedDemoCandidateKey = null;
            return;
        }
        var loc = LocalizationService.Instance;
        var showContext = state.CanShowContext;
        var showWords = state.CanShowWordRefinement;
        DemoContextDisclosureButton.Visibility = showContext ? Visibility.Visible : Visibility.Collapsed;
        var contextLabel = loc.GetStringOrDefault("AiRefinementDemoContextDisclosure", "Add context");
        AutomationProperties.SetName(DemoContextDisclosureButton, contextLabel);
        ToolTipService.SetToolTip(DemoContextDisclosureButton, state.HasAppliedContext
            ? string.Format(loc.GetStringOrDefault("AiContextLabButtonAppliedTooltip", "Edit translation context. Current context: {0}"), state.ContextSummary)
            : loc.GetStringOrDefault("AiContextLabButtonTooltip", "Add context or instructions to refine this translation."));
        DemoContextSummaryText.Visibility = state.HasAppliedContext ? Visibility.Visible : Visibility.Collapsed;
        DemoContextSummaryText.Text = state.ContextSummary;
        var contextConflict = state.ContextConflict;
        DemoContextConflictPanel.Visibility = showContext && contextConflict is not null
            ? Visibility.Visible : Visibility.Collapsed;
        DemoContextConflictText.Text = contextConflict is null
            ? string.Empty
            : string.Format(
                loc.GetStringOrDefault(
                    "AiRefinementDemoConflictMessage",
                    "The manual wording ‘{0}’ may not fit a formal tone. Keep it or use ‘{1}’ instead."),
                contextConflict.ConfirmedWording,
                contextConflict.SuggestedWording);
        DemoContextConflictKeepButton.Content = loc.GetStringOrDefault(
            "AiRefinementDemoConflictKeep",
            "Keep my wording");
        DemoContextConflictSuggestionButton.Content = loc.GetStringOrDefault(
            "AiRefinementDemoConflictUseSuggestion",
            "Use suggestion");
        DemoContextEditorPanel.Visibility = Visibility.Visible;
        DemoContextEditor.PlaceholderText = loc.GetStringOrDefault("AiRefinementDemoContextPlaceholder", "Add a short instruction for this translation.");
        DemoContextApplyButton.Content = loc.GetStringOrDefault("AiRefinementDemoApplyContext", "Apply");
        DemoContextCancelButton.Content = loc.GetStringOrDefault("AiRefinementDemoCancel", "Cancel");
        DemoContextApplyButton.IsEnabled = !state.IsRefining;
        // Background candidate prefetch is silent on purpose: only a user-triggered refinement spins.
        DemoRefinementProgress.IsActive = RefinementProgressPolicy.ShowsHeaderProgress(state.IsRefining);
        DemoRefinementProgress.Visibility = DemoRefinementProgress.IsActive ? Visibility.Visible : Visibility.Collapsed;
        DemoRefinementErrorText.Text = state.RefinementError ?? string.Empty;
        DemoRefinementErrorText.Visibility = string.IsNullOrEmpty(state.RefinementError) ? Visibility.Collapsed : Visibility.Visible;
        DemoRefinementRetryButton.Visibility = !string.IsNullOrEmpty(state.RefinementError) && !state.IsRefining
            ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(DemoRefinementRetryButton, state.RefinementError);
        AutomationProperties.SetName(DemoRefinementRetryButton, loc.GetStringOrDefault("ServiceResult_Retry", "Retry"));
        if (!showContext) DemoContextFlyout.Hide();
        else if (!state.IsContextEditorExpanded) DemoContextFlyout.Hide();
        if (!showWords)
        {
            DemoCandidateFlyout.Hide();
            DemoInteractiveTranslationText.Visibility = Visibility.Collapsed;
            ClearDemoWordHighlight();
            return;
        }
        RenderAiRefinementDemoTranslation(state);
        var wordsReady = ReferenceEquals(_renderedDemoState, state) && ReferenceEquals(_renderedDemoWords, state.Words);
        if (IsFormattedViewVisible)
        {
            // The formatted document owns the result cell. The height reply may reach the card
            // before this runs, so hiding the plain text there is not enough: whoever shows it
            // last has to keep it down while the formatted view is up.
            _markdownReplacedDemoText = wordsReady;
            ResultText.Visibility = Visibility.Collapsed;
            DemoInteractiveTranslationText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ResultText.Visibility = wordsReady ? Visibility.Collapsed : Visibility.Visible;
            DemoInteractiveTranslationText.Visibility = wordsReady ? Visibility.Visible : Visibility.Collapsed;
        }
        if (!wordsReady)
        {
            DemoCandidateFlyout.Hide();
            return;
        }
        if (!state.HasSelectedWord || state.IsRefining)
        {
            DemoCandidateFlyout.Hide();
            _renderedDemoCandidateKey = null;
            return;
        }
        DemoCandidateStatusText.Text = loc.GetStringOrDefault("AiRefinementDemoCandidatesPreparing", "Preparing word alternatives...");
        DemoCandidateStatusText.Visibility = RefinementProgressPolicy.ShowsCandidateStatus(state.HasSelectedWord, state.IsSelectedWordLoading)
            ? Visibility.Visible : Visibility.Collapsed;
        var key = state.SelectedWordId + "\u001F" + string.Join("\u001E", state.SelectedCandidates);
        if (_renderedDemoCandidateKey != key)
        {
            DemoCandidateOptionsList.ItemsSource = state.SelectedCandidates;
            DemoCandidateOptionsList.SelectedIndex = -1;
            _renderedDemoCandidateKey = key;
        }
        if (DemoInteractiveTranslationText.IsLoaded && FindDemoWordRange(state.SelectedWordId!) is { } range)
        {
            var rect = range.Start.GetCharacterRect(LogicalDirection.Forward);
            if (rect.Height > 0 && (!DemoCandidateFlyout.IsOpen || _candidateFlyoutWordId != state.SelectedWordId))
            {
                ShowDemoCandidateFlyout(state.SelectedWordId!, range);
            }
        }
    }

    private void ShowDemoCandidateFlyout(
        string wordId,
        (string WordId, int StartOffset, int EndOffset, int TextStartIndex, int TextLength, TextPointer Start, TextPointer End) range)
    {
        var rect = range.Start.GetCharacterRect(LogicalDirection.Forward);
        if (rect.Height <= 0) return;
        _candidateFlyoutWordId = wordId;
        DemoCandidateFlyout.ShowAt(DemoInteractiveTranslationText, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(rect.Left, rect.Bottom + 2),
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShowMode = FlyoutShowMode.Standard
        });
    }

    private async void OnCandidateItemClicked(object sender, ItemClickEventArgs e)
    {
        if (_serviceResult?.AiRefinementDemo is not { SelectedWordId: { } wordId } state || e.ClickedItem is not string candidate) return;
        // Start the operation before hiding; live state snapshots the selection synchronously.
        var operation = state.ApplyCandidateAsync(wordId, candidate);
        state.DismissSelectedWord();
        DemoCandidateFlyout.Hide();
        await operation;
    }

    private void OnCandidateFlyoutClosed(object sender, object e)
    {
        // Consume the re-target flag first: a close event that arrives after the next flyout already
        // opened returns below, and leaving the flag set would later swallow the dismiss on a
        // click-empty-space close, stranding the highlight.
        var reTargeting = _demoKeepSelectionWhenFlyoutCloses;
        _demoKeepSelectionWhenFlyoutCloses = false;
        TraceDemoStep($"fc:open={(DemoCandidateFlyout.IsOpen ? 1 : 0)},rt={(reTargeting ? 1 : 0)}");
        if (DemoCandidateFlyout.IsOpen) return;
        _candidateFlyoutWordId = null;
        // Closing to re-target the selection (one click on another word) must not undo the choice;
        // the release path owns the selection from here and will replace it.
        if (reTargeting)
        {
            // This close is the overlay reacting to the press that re-targeted the word, and it can
            // land after the new flyout was already requested (a show issued while a close is in
            // flight is dropped). Re-open for the current selection so the alternatives are on
            // screen without a second click.
            var selected = _serviceResult?.AiRefinementDemo?.SelectedWordId;
            if (selected is not null && FindDemoWordRange(selected) is { } selectedRange)
            {
                ShowDemoCandidateFlyout(selected, selectedRange);
            }
            return;
        }

        DismissDemoWordSelection();
    }

    /// <summary>
    /// Clears the selected word and its highlight together. Every dismissal path goes through here so
    /// a state that has been dismissed can never keep a highlight on screen.
    /// </summary>
    /// <remarks>
    /// The model selection can be empty while a highlight is still on screen (hover preview and the
    /// keyboard arrows clear the model but keep the visual), so callers must ask
    /// <see cref="HasDemoWordSelection"/> rather than the model alone.
    /// </remarks>
    private void DismissDemoWordSelection()
    {
        TraceDemoStep($"dm:r={_demoWordHighlighter?.Ranges.Count ?? -1}");
        _serviceResult?.AiRefinementDemo?.DismissSelectedWord();
        _demoActiveWordId = null;
        _demoKeyboardWordIndex = -1;
        ClearDemoWordHighlight();
    }

    private bool HasDemoWordSelection =>
        _demoActiveWordId is not null || _serviceResult?.AiRefinementDemo is { HasSelectedWord: true };

    /// <summary>
    /// A drag puts a native text selection on screen without giving the model a selected word, so the
    /// blank-click handler has to look at both: gating on the word state alone let a drag selection
    /// survive a click on the card padding.
    /// </summary>
    private bool HasDemoTextSelection =>
        HasDemoWordSelection || !string.IsNullOrEmpty(DemoInteractiveTranslationText.SelectedText);

    // Temporary diagnostic for the empty-space dismissal; the UI test reads it back as ItemStatus so
    // a CI failure says which step was reached instead of only the pixel count.
    private string _demoDismissTrace = string.Empty;

    private void TraceDemoStep(string step)
    {
        _demoDismissTrace = _demoDismissTrace.Length == 0 ? step : _demoDismissTrace + ";" + step;
        if (_demoDismissTrace.Length > 180)
        {
            _demoDismissTrace = _demoDismissTrace[^180..];
        }

        AutomationProperties.SetItemStatus(DemoInteractiveTranslationText, _demoDismissTrace);
    }

    private void OnContextFlyoutClosed(object sender, object e) =>
        _serviceResult?.AiRefinementDemo?.CloseContextEditor();

    private void RenderAiRefinementDemoTranslation(AiRefinementDemoState state)
    {
        var words = state.Words;
        if (ReferenceEquals(_renderedDemoState, state) && ReferenceEquals(_renderedDemoWords, words)) return;
        if (ReferenceEquals(_renderingDemoState, state) && ReferenceEquals(_renderingDemoWords, words)) return;
        _renderingDemoState = state;
        _renderingDemoWords = words;
        var version = ++_demoWordRenderVersion;
        _ = RenderDemoWordsAsync(state, words, state.TranslationText, version);
    }

    private bool IsCurrentWordRender(AiRefinementDemoState state, IReadOnlyList<AiRefinementDemoWord> words, int version) =>
        version == _demoWordRenderVersion && ReferenceEquals(_observedAiRefinementDemo, state) && ReferenceEquals(state.Words, words);

    private Task YieldWordRenderingAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => completion.TrySetResult()))
            completion.TrySetCanceled();
        return completion.Task;
    }

    private async Task RenderDemoWordsAsync(AiRefinementDemoState state, IReadOnlyList<AiRefinementDemoWord> words, string text, int version)
    {
        try
        {
            var paragraph = new Paragraph { Margin = new Thickness(0) };
            var runs = new List<(string WordId, Run Run, int TextStartIndex, int TextLength)>();
            var textIndex = 0;
            var completed = await CooperativeBatchProcessor.ProcessAsync(words, (word, index) =>
            {
                var run = new Run { Text = word.Text };
                if (word.IsInteractive) runs.Add((word.Id, run, textIndex, word.Text.Length));
                paragraph.Inlines.Add(run);
                textIndex += word.Text.Length;
            }, YieldWordRenderingAsync, () => IsCurrentWordRender(state, words, version));
            if (!completed) return;
            if (!IsCurrentWordRender(state, words, version)) return;
            using (UiThreadHotspotDiagnostics.Measure("AiRefinement.CommitWordParagraph"))
            {
                DemoInteractiveTranslationText.Blocks.Clear();
                DemoInteractiveTranslationText.Blocks.Add(paragraph);
#if WINUI_TEST
                AutomationProperties.SetName(DemoInteractiveTranslationText, text);
#endif
            }
            var ranges = new List<(string WordId, int StartOffset, int EndOffset, int TextStartIndex, int TextLength, TextPointer Start, TextPointer End)>();
            completed = await CooperativeBatchProcessor.ProcessAsync(runs, (item, index) =>
            {
                ranges.Add((item.WordId, item.Run.ContentStart.Offset, item.Run.ContentEnd.Offset,
                    item.TextStartIndex, item.TextLength, item.Run.ContentStart, item.Run.ContentEnd));
            }, YieldWordRenderingAsync, () => IsCurrentWordRender(state, words, version));
            if (!completed) return;
            if (!IsCurrentWordRender(state, words, version)) return;
            _demoWordSelectionRanges = ranges;
            _demoActiveWordId = state.SelectedWordId;
            _demoKeyboardWordIndex = ranges.FindIndex(range => range.WordId == _demoActiveWordId);
            if (_demoKeyboardWordIndex >= 0)
            {
                var selected = ranges[_demoKeyboardWordIndex];
                DemoInteractiveTranslationText.Select(selected.Start, selected.End);
                SetDemoWordHighlight(selected);
            }
            else ClearDemoWordHighlight();
            _renderedDemoState = state;
            _renderedDemoWords = words;
            _renderedDemoText = text;
            QueueUpdateUI();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine($"[AiRefinement] Word rendering failed: {ex.Message}");
        }
        finally
        {
            if (version == _demoWordRenderVersion)
            {
                _renderingDemoState = null;
                _renderingDemoWords = null;
            }
        }
    }

    private void SetDemoWordHighlight(
        (string WordId, int StartOffset, int EndOffset, int TextStartIndex, int TextLength, TextPointer Start, TextPointer End) wordRange)
    {
        EnsureDemoWordHighlighter();
        // Resolve the brushes at the moment of use. A TextHighlighter keeps whatever brushes it was
        // created with, and this control can be built while ActualTheme is still the default (a dark
        // startup reports Light until the window theme lands), with no ActualThemeChanged to correct it
        // afterwards. Asking for the theme here means the highlight is always the current theme's.
        RefreshDemoWordHighlighterTheme();
        _demoWordHighlighter!.Ranges.Clear();
        _demoWordHighlighter.Ranges.Add(new TextRange
        {
            StartIndex = wordRange.TextStartIndex,
            Length = wordRange.TextLength
        });
#if WINUI_TEST
        AutomationProperties.SetHelpText(DemoInteractiveTranslationText, "Demo word highlight active");
        AutomationProperties.SetHelpText(this, "Demo word highlight ranges=1");
#endif
    }

    /// <summary>
    /// Removes the highlighter object, not just its ranges. Emptying <c>Ranges</c> leaves the
    /// RichTextBlock's rendered text untouched (measured on CI: ranges 0, pixels unchanged), so the
    /// visual only clears when the highlighter itself leaves <c>TextHighlighters</c>. The next
    /// selection recreates it through <see cref="EnsureDemoWordHighlighter"/>.
    /// </summary>
    private void ClearDemoWordHighlight()
    {
        if (_demoWordHighlighter is null) return;
        _demoWordHighlighter.Ranges.Clear();
        DemoInteractiveTranslationText.TextHighlighters.Remove(_demoWordHighlighter);
        _demoWordHighlighter = null;
#if WINUI_TEST
        AutomationProperties.SetHelpText(DemoInteractiveTranslationText, "No demo word highlight");
        AutomationProperties.SetHelpText(this, "Demo word highlight ranges=0");
#endif
    }

    /// <summary>
    /// Drops an open word-refinement selection: the candidate popup, the highlight and the active
    /// word. Resetting the active id matters too - without it, clicking the same word after the
    /// formatted view goes away counts as "already active" and never reopens the popup.
    /// </summary>
    private void CancelDemoWordSelection()
    {
        _candidateFlyoutWordId = null;
        _demoActiveWordId = null;
        _demoKeyboardWordIndex = -1;
        DemoCandidateFlyout.Hide();
        _serviceResult?.AiRefinementDemo?.DismissSelectedWord();
        ClearDemoWordHighlight();
        DemoInteractiveTranslationText.Select(
            DemoInteractiveTranslationText.ContentStart,
            DemoInteractiveTranslationText.ContentStart);
    }

    private void HandleDemoBlankClick()
    {
        // This is the same state transition used by the real released-pointer path:
        // dismiss the candidate flyout, clear selected/highlight state, and repaint the card.
        CancelDemoWordSelection();
    }

    /// <summary>The highlighter holds resolved brushes, so a theme switch has to re-resolve them.</summary>
    private void RefreshDemoWordHighlighterTheme()
    {
        if (_demoWordHighlighter is null) return;
        // Same root the rest of this control resolves through, so a hosted item follows its host theme.
        var root = _themeRoot ?? this;
        _demoWordHighlighter.Background = ThemeResourceService.GetBrush("AiSelectionHighlightBrush", root);
        _demoWordHighlighter.Foreground = ThemeResourceService.GetBrush("AiSelectionTextBrush", root);
    }

    private void EnsureDemoWordHighlighter()
    {
        if (_demoWordHighlighter is not null) return;

        // Selected-word highlight uses the AI accent family, not the primary system accent, so a
        // selected word reads as a soft tint instead of a saturated block of system blue.
        // Brushes are resolved by RefreshDemoWordHighlighterTheme when a word is highlighted.
        _demoWordHighlighter = new TextHighlighter();
        DemoInteractiveTranslationText.TextHighlighters.Add(_demoWordHighlighter);
    }

    private void OnDemoTranslationPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var currentPoint = e.GetCurrentPoint(DemoInteractiveTranslationText);
        if (!currentPoint.Properties.IsLeftButtonPressed) return;
        var point = currentPoint.Position;
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer press original={e.OriginalSource?.GetType().Name ?? "null"} "
            + $"text=({point.X:F1},{point.Y:F1})");
        WriteFixturePointerRectDiagnostics(point, "press");
        BeginDemoPointerPress(e.Pointer.PointerId, e.Pointer, point,
            e.OriginalSource?.GetType().Name ?? "null");
        e.Handled = true;
    }

    /// <summary>
    /// The press half of a word gesture: resolve the pressed word, record the click guard and take
    /// pointer capture. Shared with the fixture seam so both run the same state transition.
    /// </summary>
    private void BeginDemoPointerPress(uint pointerId, Microsoft.UI.Xaml.Input.Pointer? pointer, Windows.Foundation.Point point, string source)
    {
        if (!TryGetTextPositionAtPoint(point, out var anchor) || anchor is null)
        {
            // Inside the text control but not over a glyph: end-of-line whitespace, or the empty
            // area to the right of a short last line. The flyout is anchored to this control, so the
            // press still means "dismiss".
            TraceDemoStep("tp:null");
            ClearDemoPointerPress();
            _demoClickGesture.Cancel();
            HandleDemoBlankClick();
            MarkdownRenderDiagnostics.Write(
                $"fixture.pointer press blank text=({point.X:F1},{point.Y:F1})");
            return;
        }

        // A click that dismisses the candidate flyout must also select the word under the pointer.
        // The flyout's overlay passes input through to this control (see
        // DemoCandidateFlyout.OverlayInputPassThroughElement), so close the flyout here instead of
        // letting the light-dismiss layer swallow the click and force a second one.
        //
        // The overlay usually dismisses the flyout *before* this handler runs, so IsOpen is already
        // false by the time we get here. Arm the guard from the word under the pointer rather than
        // from IsOpen, or the close that is still on its way arrives after the new selection is in
        // place and undoes it.
        //
        // Arm it only when a flyout was actually shown and has not finished closing
        // (_candidateFlyoutWordId is cleared when the close completes). Arming on every press leaves
        // the flag set from a press that started with no selection at all, and the next click on
        // empty space would then re-open the flyout it was meant to dismiss.
        var pressedWord = FindDemoWordRange(anchor.Offset)?.WordId
            ?? FindDemoWordRangeAtPoint(point)?.WordId;
        TraceDemoStep(pressedWord is null ? "tp:empty" : "tp:word");
        _demoKeepSelectionWhenFlyoutCloses = _candidateFlyoutWordId is not null
            && pressedWord is not null
            && !string.Equals(pressedWord, _serviceResult?.AiRefinementDemo?.SelectedWordId, StringComparison.Ordinal);
        if (DemoCandidateFlyout.IsOpen)
        {
            DemoCandidateFlyout.Hide();
        }

        // A press that is not on a word is a dismissal, and a dismissal must not depend on the
        // flyout's Closed event: that event also covers re-targeting and can arrive while IsOpen is
        // still true, in which case the closed handler keeps the selection on purpose. Clearing here
        // makes the outcome a property of the click rather than of the close ordering.
        if (pressedWord is null)
        {
            CancelDemoWordSelection();
            MarkdownRenderDiagnostics.Write(
                $"fixture.pointer press not-on-word text=({point.X:F1},{point.Y:F1})");
        }
        else
        {
            DemoInteractiveTranslationText.Select(
                DemoInteractiveTranslationText.ContentStart,
                DemoInteractiveTranslationText.ContentStart);
        }
        _demoSuppressHoverUntilPointerExit = false;
        _demoSelectionAnchor = anchor;
        _demoSelectionWordId = pressedWord;
        _demoClickGesture.Press(pointerId, _demoSelectionWordId, point.X, point.Y);
        _demoSelectionPointerId = pointerId;
        _demoSelectionStartPoint = point;
        _demoSelectionDragActive = false;
        DemoInteractiveTranslationText.Focus(FocusState.Pointer);
        // The fixture seam drives a gesture without a live pointer, so capture is skipped there.
        var capturedByText = pointer is not null
            && DemoInteractiveTranslationText.CapturePointer(pointer);
        if (!capturedByText && pointer is not null)
        {
            try
            {
                capturedByText = ResultContentScrollViewer.CapturePointer(pointer);
            }
            catch
            {
                capturedByText = false;
            }
        }
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer capture original={source} "
            + $"pointer={pointerId} anchor={anchor.Offset} "
            + $"captured={capturedByText}");
    }

    private void OnDemoTranslationPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var currentPoint = e.GetCurrentPoint(DemoInteractiveTranslationText);
        if (ProcessDemoPointerMove(
                e.Pointer.PointerId, currentPoint.Position, currentPoint.Properties.IsLeftButtonPressed))
            e.Handled = true;
    }

    /// <summary>
    /// One move frame of the word gesture: advance the click guard, cross the drag threshold and
    /// extend the selection. Shared by the text handler and the scroll-viewer/card handlers, which
    /// receive the move when capture fell back to them. Only a real left-button press may start a
    /// hover selection; the scroll viewer and the card also see pointer moves with no button down,
    /// and those must not select a word. Returns whether a live press owned this move, which lets
    /// the caller stop the same routed event from being handled again.
    /// </summary>
    private bool ProcessDemoPointerMove(
        uint pointerId, Windows.Foundation.Point point, bool isLeftButtonPressed,
        bool allowHoverSelection = true)
    {
        if (_demoSelectionAnchor is null)
        {
            _demoClickGesture.Move(pointerId, point.X, point.Y);
            if (allowHoverSelection && !_demoSuppressHoverUntilPointerExit && !isLeftButtonPressed)
            {
                SelectDemoWordAtPoint(point);
            }
            return false;
        }

        if (_demoSelectionPointerId != pointerId) return false;

        _demoClickGesture.Move(pointerId, point.X, point.Y);
        UpdateDemoPointerDrag(pointerId, point);
        return true;
    }

    /// <summary>
    /// The drag half of a word gesture: cross the movement threshold, drop the hover highlight and
    /// extend the text selection. Shared with the fixture seam.
    /// </summary>
    private bool UpdateDemoPointerDrag(uint pointerId, Windows.Foundation.Point point)
    {
        if (_demoSelectionPointerId != pointerId) return false;
        var deltaX = point.X - _demoSelectionStartPoint.X;
        var deltaY = point.Y - _demoSelectionStartPoint.Y;
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer move-check pointer={pointerId} "
            + $"text=({point.X:F1},{point.Y:F1}) delta=({deltaX:F1},{deltaY:F1}) "
            + $"drag={_demoSelectionDragActive}");
        if (!_demoSelectionDragActive && deltaX * deltaX + deltaY * deltaY < 16) return false;

        if (!_demoSelectionDragActive)
        {
            _demoActiveWordId = null;
            _demoKeyboardWordIndex = -1;
            ClearDemoWordHighlight();
        }
        _demoSelectionDragActive = true;
        if (TryGetTextPositionAtPoint(point, out _))
            UpdateDemoTranslationSelection(point);
        else
            DemoInteractiveTranslationText.Select(
                DemoInteractiveTranslationText.ContentStart,
                DemoInteractiveTranslationText.ContentStart);
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer move "
            + $"text=({point.X:F1},{point.Y:F1}) drag=true");
        return true;
    }

    private void OnResultContentPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(ResultContentScrollViewer).Properties.IsLeftButtonPressed)
            return;
        var textPoint = e.GetCurrentPoint(DemoInteractiveTranslationText).Position;
        if (!IsBlankAreaPress(e.OriginalSource, textPoint))
            return;
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer press original={e.OriginalSource?.GetType().Name ?? "null"} "
            + $"text=({textPoint.X:F1},{textPoint.Y:F1}) anchor=null");
        HandleDemoBlankClick();
        e.Handled = true;
    }

    /// <summary>
    /// Whether a press belongs to the card itself as a blank-area click. A press on a card button
    /// (copy, retry, context) bubbles here too because these handlers run with handledEventsToo;
    /// taking its pointer would cancel the button's own press, so interactive descendants and presses
    /// on the translation text are excluded first.
    /// </summary>
    private bool IsBlankAreaPress(object? originalSource, Windows.Foundation.Point textPoint)
    {
        if (IsInteractiveDescendant(originalSource))
            return false;
        if (TryGetTextPositionAtPoint(textPoint, out _))
            return false;
        return _serviceResult?.AiRefinementDemo?.CanShowWordRefinement == true;
    }

    private void OnResultContentPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        // The card handler bubbles up through here after it has already finished the release.
        if (e.Handled) return;
        var textPoint = e.GetCurrentPoint(DemoInteractiveTranslationText).Position;
        // Captured input is delivered to the capturing element rather than its text descendant, so
        // when capture fell back to this viewer the text handler never sees the release and the
        // press would outlive it. A press that is still pending here means the text handler did not
        // run (it clears the press before the event bubbles), so finish it.
        if (FinishCapturedDemoPointerRelease(e, textPoint))
        {
            e.Handled = true;
            return;
        }
        // A button already handled its own press and release; this handler runs with handledEventsToo
        // and must not turn that release into a blank-area click that clears the selection.
        if (IsInteractiveDescendant(e.OriginalSource))
            return;
        TryGetTextPositionAtPoint(textPoint, out var textPosition);
        if (textPosition is not null)
            return;
        if (_serviceResult?.AiRefinementDemo?.CanShowWordRefinement != true)
            return;
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer release original={e.OriginalSource?.GetType().Name ?? "null"} "
            + $"text=({textPoint.X:F1},{textPoint.Y:F1}) anchor=null");
        if (_demoSelectionDragActive)
            DemoInteractiveTranslationText.Select(
                DemoInteractiveTranslationText.ContentStart,
                DemoInteractiveTranslationText.ContentStart);
        HandleDemoBlankClick();
        try
        {
            ResultContentScrollViewer.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
            // Capture may already have been transferred to or lost from the result text.
        }
        e.Handled = true;
    }

    private void OnResultContentPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // The text handler already processed this routed move if it owned the press.
        if (e.Handled) return;
        // Only the pointer that owns the press may drive the gesture here. The scroll viewer also
        // receives moves with no button down, and those must not enter the text hover branch.
        if (_demoSelectionPointerId != e.Pointer.PointerId) return;
        var currentPoint = e.GetCurrentPoint(DemoInteractiveTranslationText);
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer move original={e.OriginalSource?.GetType().Name ?? "null"} "
            + $"pointer={e.Pointer.PointerId} text=({currentPoint.Position.X:F1},{currentPoint.Position.Y:F1}) "
            + $"drag={_demoSelectionDragActive}");
        if (ProcessDemoPointerMove(
                e.Pointer.PointerId, currentPoint.Position, currentPoint.Properties.IsLeftButtonPressed,
                allowHoverSelection: false))
            e.Handled = true;
    }

    private void OnDemoCardBlankPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!HasDemoTextSelection)
        {
            TraceDemoStep("cp:none");
            return;
        }

        var textPoint = e.GetCurrentPoint(DemoInteractiveTranslationText).Position;
        if (TryGetTextPositionAtPoint(textPoint, out _))
        {
            TraceDemoStep("cp:intxt");
            return;
        }

        if (!e.GetCurrentPoint(RootBorder).Properties.IsLeftButtonPressed)
            return;
        if (!IsBlankAreaPress(e.OriginalSource, textPoint))
            return;

        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer card press original={e.OriginalSource?.GetType().Name ?? "null"} "
            + $"card=({e.GetCurrentPoint(RootBorder).Position.X:F1},{e.GetCurrentPoint(RootBorder).Position.Y:F1}) "
            + $"text=({textPoint.X:F1},{textPoint.Y:F1})");
        TraceDemoStep("cp:out");
        HandleDemoBlankClick();
        try
        {
            RootBorder.CapturePointer(e.Pointer);
        }
        catch
        {
            // Capture is best-effort for card-level blank clicks.
        }
        e.Handled = true;
    }

    /// <summary>
    /// True when the pointer landed on a control that owns its own press gesture (a button,
    /// hyperlink, toggle or the line-edit itself). The blank-area handlers run with
    /// handledEventsToo, so they also see presses the control already handled; taking the pointer
    /// for a card-level blank click would cancel that control's own press.
    /// </summary>
    private bool IsInteractiveDescendant(object? originalSource)
    {
        for (var node = originalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or HyperlinkButton or ToggleButton or TextBox or RichEditBox)
                return true;
            if (ReferenceEquals(node, RootBorder))
                return false;
        }
        return false;
    }

    private void OnCardPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // The scroll viewer above this card already processed the event when it owned the press.
        if (e.Handled) return;
        // The card is the outermost target: a move that did not start on the text belongs to the
        // card, not to the word gesture, so it must not drive text selection or hover.
        if (_demoSelectionPointerId != e.Pointer.PointerId) return;
        var currentPoint = e.GetCurrentPoint(DemoInteractiveTranslationText);
        if (ProcessDemoPointerMove(
                e.Pointer.PointerId, currentPoint.Position, currentPoint.Properties.IsLeftButtonPressed,
                allowHoverSelection: false))
            e.Handled = true;
    }

    private void OnCardPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_serviceResult?.AiRefinementDemo?.CanShowWordRefinement != true)
            return;

        var textPoint = e.GetCurrentPoint(DemoInteractiveTranslationText).Position;
        if (FinishCapturedDemoPointerRelease(e, textPoint))
        {
            e.Handled = true;
            return;
        }
        // Same as the scroll viewer: leave a card button's release to the button.
        if (IsInteractiveDescendant(e.OriginalSource))
            return;
        if (TryGetTextPositionAtPoint(textPoint, out _))
            return;

        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer card release original={e.OriginalSource?.GetType().Name ?? "null"} "
            + $"card=({e.GetCurrentPoint(RootBorder).Position.X:F1},{e.GetCurrentPoint(RootBorder).Position.Y:F1}) "
            + $"text=({textPoint.X:F1},{textPoint.Y:F1})");
        DemoInteractiveTranslationText.Select(
            DemoInteractiveTranslationText.ContentStart,
            DemoInteractiveTranslationText.ContentStart);
        HandleDemoBlankClick();
        try
        {
            RootBorder.ReleasePointerCapture(e.Pointer);
        }
        catch
        {
            // Capture may already have been released.
        }
        e.Handled = true;
    }

    /// <summary>
    /// Completes a press whose captured input was delivered to the scroll viewer or the card. The
    /// text handler clears the press before the event bubbles, so a press still pending here belongs
    /// to a pointer whose release skipped the text. Returns true when this release consumed it.
    /// </summary>
    private bool FinishCapturedDemoPointerRelease(PointerRoutedEventArgs e, Windows.Foundation.Point textPoint)
    {
        var pointer = e.Pointer;
        var source = e.OriginalSource?.GetType().Name ?? "null";
        return CompleteCapturedDemoPointerRelease(
            pointer.PointerId, textPoint, pointer, source, () => e.Handled = true);
    }

    /// <summary>
    /// The single completion point for a captured release: finish the press through the shared
    /// release transition, then mark the owning event handled. The live handlers pass their event's
    /// handled setter and the fixture passes a stand-in, so both run the same code and the test can
    /// assert the event would be consumed.
    /// </summary>
    private bool CompleteCapturedDemoPointerRelease(
        uint pointerId,
        Windows.Foundation.Point textPoint,
        Microsoft.UI.Xaml.Input.Pointer? pointer,
        string source,
        Action markHandled)
    {
        if (_demoSelectionPointerId != pointerId || _demoSelectionAnchor is null)
            return false;
        if (!EndDemoPointerRelease(pointerId, textPoint, pointer, source))
            return false;
        markHandled();
        return true;
    }

    private void OnDemoTranslationPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(DemoInteractiveTranslationText).Position;
        if (EndDemoPointerRelease(e.Pointer.PointerId, point, e.Pointer, e.OriginalSource?.GetType().Name ?? "null"))
            e.Handled = true;
    }

    /// <summary>
    /// The release half of a word gesture: decide click versus drag, commit the selection, drop the
    /// press and release capture. Shared with the fixture seam. Returns whether this release consumed
    /// the event, which the live handler uses to stop further routing.
    /// </summary>
    private bool EndDemoPointerRelease(uint pointerId, Windows.Foundation.Point point, Microsoft.UI.Xaml.Input.Pointer? pointer, string source)
    {
        TryGetTextPositionAtPoint(point, out var position);
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer release original={source} "
            + $"text=({point.X:F1},{point.Y:F1}) anchor={position?.Offset.ToString() ?? "null"} "
            + $"drag={_demoSelectionDragActive}");
        var releasedWord = position is null
            ? null
            : FindDemoWordRange(position.Offset)?.WordId
                ?? FindDemoWordRangeAtPoint(point)?.WordId;
        var activatedWord = _demoSelectionDragActive
            ? null
            : _demoClickGesture.Release(pointerId, releasedWord, point.X, point.Y);
        if (_demoSelectionPointerId != pointerId)
        {
            if (activatedWord is { } activated && FindDemoWordRange(activated) is { } activeRange)
            {
                SelectDemoWord(activeRange);
                return true;
            }
            return false;
        }
        // Release capture before opening a flyout, which can otherwise retain mouse input.

        (TextPointer Start, TextPointer End)? selection = null;
        if (_demoSelectionDragActive)
        {
            selection = GetDemoTranslationSelectionRange(point);
            if (position is not null)
            {
                if (selection is { } selectedRange)
                {
                    DemoInteractiveTranslationText.Select(selectedRange.Start, selectedRange.End);
                }
            }
            else
            {
                selection = null;
                HandleDemoBlankClick();
            }
            _demoSuppressHoverUntilPointerExit = true;
            _demoActiveWordId = null;
            _demoKeyboardWordIndex = -1;
            ClearDemoWordHighlight();
        }
        if (selection is { } range)
        {
            var selectedState = _renderedDemoState;
            var selectedText = _renderedDemoText;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(_renderedDemoState, selectedState)
                    && string.Equals(_renderedDemoText, selectedText, StringComparison.Ordinal))
                {
                    DemoInteractiveTranslationText.Select(range.Start, range.End);
                }
            });
        }

        var wasSelectionDrag = _demoSelectionDragActive;
        ClearDemoPointerPress();
        if (pointer is not null)
            DemoInteractiveTranslationText.ReleasePointerCapture(pointer);
        if (activatedWord is { } clicked && FindDemoWordRange(clicked) is { } wordRange)
            SelectDemoWord(wordRange);
        else if (activatedWord is null && !wasSelectionDrag)
        {
            HandleDemoBlankClick();
        }
        return true;
    }

    private void OnDemoTranslationPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        HandleDemoPointerCaptureLost(e.Pointer.PointerId, e.OriginalSource?.GetType().Name ?? "null");
    }

    /// <summary>
    /// A capture transfer is not a cancellation: press and drag state stay live so the gesture can
    /// still finish as a drag. Shared with the fixture seam so both run the same no-op transition.
    /// </summary>
    private void HandleDemoPointerCaptureLost(uint pointerId, string source)
    {
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer capture-lost original={source} "
            + $"pointer={pointerId} drag={_demoSelectionDragActive}");
    }

    private void OnDemoTranslationPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        MarkdownRenderDiagnostics.Write(
            $"fixture.pointer cancel original={e.OriginalSource?.GetType().Name ?? "null"} "
            + $"pointer={e.Pointer.PointerId}");
        CancelDemoPointerGesture(e.Pointer.PointerId);
    }

    private void CancelDemoPointerGesture(uint pointerId)
    {
        // A canceled gesture is never followed by PointerReleased, so nothing else will clear this
        // press. Leaving the anchor set blocks hover selection (the entered/moved handlers require a
        // null anchor) and lets mouse movement keep extending a selection with no button pressed.
        if (_demoSelectionPointerId == pointerId)
        {
            // Only the pointer that owns the press may drop its pending click. Cancelling the click
            // guard for any other pointer would lose the owner's click when it finally releases.
            _demoClickGesture.Cancel();
            ClearDemoPointerPress();
        }
        // Capture loss is deliberately not a cancellation: a capture transfer can still finish as a
        // drag, so that handler keeps its state and must stay separate from this one.
    }

    /// <summary>
    /// Drops the in-flight press so the next hover or press starts from a clean slate. Drag state is
    /// part of the same gesture and has to go with it; whoever finishes a drag reads it first.
    /// </summary>
    private void ClearDemoPointerPress()
    {
        _demoSelectionAnchor = null;
        _demoSelectionWordId = null;
        _demoSelectionPointerId = null;
        _demoSelectionDragActive = false;
    }

    private void OnDemoTranslationPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_demoSelectionAnchor is null)
        {
            _demoSuppressHoverUntilPointerExit = false;
            var currentPoint = e.GetCurrentPoint(DemoInteractiveTranslationText);
            if (!currentPoint.Properties.IsLeftButtonPressed)
            {
                SelectDemoWordAtPoint(currentPoint.Position);
            }
        }
    }

    private void OnDemoTranslationPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_demoSelectionAnchor is null)
        {
            _demoSuppressHoverUntilPointerExit = false;
        }
    }

    private void SelectDemoWordAtPoint(Windows.Foundation.Point point)
    {
        if (DemoCandidateFlyout.IsOpen || _serviceResult?.AiRefinementDemo?.IsRefining == true) return;
        var tick = Environment.TickCount64;
        if (tick - _lastDemoHoverTick < 32) return;
        _lastDemoHoverTick = tick;
        if (!TryGetTextPositionAtPoint(point, out var position) || position is null) return;
        if ((FindDemoWordRange(position.Offset) ?? FindDemoWordRangeAtPoint(point)) is { } wordRange)
        {
            if (_demoActiveWordId == wordRange.WordId) return;
            _demoActiveWordId = wordRange.WordId;
            _demoKeyboardWordIndex = _demoWordSelectionRanges.FindIndex(range => range.WordId == wordRange.WordId);
            SetDemoWordHighlight(wordRange);
            return;
        }

        _demoActiveWordId = null;
        _demoKeyboardWordIndex = -1;
        ClearDemoWordHighlight();
    }

    private (string WordId, int StartOffset, int EndOffset, int TextStartIndex, int TextLength, TextPointer Start, TextPointer End)? FindDemoWordRange(int offset)
    {
        foreach (var range in _demoWordSelectionRanges)
        {
            if (offset >= range.StartOffset && offset < range.EndOffset)
            {
                return range;
            }
        }

        return null;
    }

    private (string WordId, int StartOffset, int EndOffset, int TextStartIndex, int TextLength, TextPointer Start, TextPointer End)? FindDemoWordRangeAtPoint(
        Windows.Foundation.Point point)
    {
        foreach (var range in _demoWordSelectionRanges)
        {
            try
            {
                var startRect = range.Start.GetCharacterRect(LogicalDirection.Forward);
                var endRect = range.End.GetCharacterRect(LogicalDirection.Backward);
                var left = Math.Min(startRect.Left, endRect.Left);
                var right = Math.Max(startRect.Right, endRect.Right);
                var top = Math.Min(startRect.Top, endRect.Top);
                var bottom = Math.Max(startRect.Bottom, endRect.Bottom);
                if (point.X >= left - 1 && point.X <= right + 1
                    && point.Y >= top - 1 && point.Y <= bottom + 1)
                {
                    return range;
                }
            }
            catch
            {
                // Continue with the next known demo word.
            }
        }

        return null;
    }

    private (string WordId, int StartOffset, int EndOffset, int TextStartIndex, int TextLength, TextPointer Start, TextPointer End)? FindDemoWordRange(string wordId)
    {
        foreach (var range in _demoWordSelectionRanges)
        {
            if (string.Equals(range.WordId, wordId, StringComparison.Ordinal))
            {
                return range;
            }
        }

        return null;
    }

    internal async Task SelectDemoWordForFixtureAsync(string wordId, CancellationToken cancellationToken)
    {
        var wait = Stopwatch.StartNew();
        var selectionRequested = false;
        while (wait.Elapsed < TimeSpan.FromSeconds(5))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DemoInteractiveTranslationText.IsLoaded
                && _serviceResult?.AiRefinementDemo is { } state
                && ReferenceEquals(_renderedDemoState, state)
                && ReferenceEquals(_renderedDemoWords, state.Words)
                && FindDemoWordRange(wordId) is { } range
                && range.Start.GetCharacterRect(LogicalDirection.Forward).Height > 0)
            {
                if (!selectionRequested)
                {
                    SelectDemoWord(range, showCandidates: true);
                    selectionRequested = true;
                }
                if (state.SelectedWordId == wordId && state.SelectedCandidates.Count > 0
                    && _candidateFlyoutWordId == wordId && DemoCandidateFlyout.IsOpen)
                {
                    return;
                }
            }
            await Task.Delay(25, cancellationToken);
        }
        throw new TimeoutException($"The candidate flyout for '{wordId}' did not become ready.");
    }

    public void ClickBlankForFixture()
    {
        _demoSelectionAnchor = null;
        _demoSelectionWordId = null;
        _demoSelectionPointerId = null;
        _demoSelectionDragActive = false;
        _demoClickGesture.Cancel();
        HandleDemoBlankClick();
    }

    /// <summary>
    /// Presses the header copy button and reports whether the card treated the press as its own
    /// blank-area gesture. A button keeps its pointer, so the card must not start a press for it.
    /// </summary>
    internal bool PressHeaderCopyButtonForFixture()
    {
        var originalSource = (object?)FindDescendant<Button>(this, "HeaderCopyButton")
            ?? throw new InvalidOperationException("The card has no header copy button.");
        var blankPoint = new Windows.Foundation.Point(4, 4);
        // The same predicate both live handlers run: a button press must not be a blank-area press.
        return !IsBlankAreaPress(originalSource, blankPoint);
    }

    private static T? FindDescendant<T>(DependencyObject root, string? name = null) where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match && (name is null || string.Equals(match.Name, name, StringComparison.Ordinal)))
                return match;
            if (FindDescendant<T>(child, name) is { } nested)
                return nested;
        }
        return null;
    }

    /// <summary>
    /// Waits until the rendered word ranges have real character rectangles. Pointer actions drive
    /// the gesture from a word's own rect, so running them before the text is laid out (for example
    /// straight from the window constructor, with no preset prefetch delay) finds empty rects and
    /// cannot establish a press.
    /// </summary>
    internal async Task<bool> WaitForDemoWordLayoutAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DemoInteractiveTranslationText.IsLoaded && _demoWordSelectionRanges.Count > 0)
            {
                try
                {
                    var rect = _demoWordSelectionRanges[0].Start.GetCharacterRect(LogicalDirection.Forward);
                    // Height is the signal the existing word-selection seam uses: a laid-out run has a
                    // real line height, while Width can legitimately be zero at a run boundary.
                    if (rect.Height > 0)
                        return true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    // A range from an older layout can briefly be invalid while the text re-renders.
                }
            }
            // A freshly rendered paragraph reports an empty rect until its first layout pass runs.
            // The fixture's dispatcher is busy awaiting this method, so force that pass here; the
            // whole tree is needed because the text's own UpdateLayout only sees an unarranged parent.
            var squashed = (Content as FrameworkElement) ?? this;
            squashed.InvalidateMeasure();
            squashed.UpdateLayout();
            await Task.Delay(25, cancellationToken);
        }
        return false;
    }

    /// <summary>
    /// Test seam for the pointer lifecycle that a headless runner cannot produce with real input.
    /// Each helper runs the same state transition its pointer handler runs.
    /// </summary>
    internal void BeginDemoWordPressForFixture(uint pointerId, int wordTextStart)
    {
        var range = _demoWordSelectionRanges.First(entry => entry.TextStartIndex == wordTextStart);
        var rect = range.Start.GetCharacterRect(LogicalDirection.Forward);
        var point = new Windows.Foundation.Point(rect.Left + 1, rect.Top + rect.Height / 2);
        BeginDemoPointerPress(pointerId, null!, point, "fixture");
    }

    /// <summary>
    /// Moves horizontally past the drag threshold from the press point through the shared move path,
    /// the same transition the text, scroll-viewer and card handlers run.
    /// </summary>
    internal void DragDemoWordForFixture(uint pointerId, double deltaX)
    {
        ProcessDemoPointerMove(
            pointerId,
            new Windows.Foundation.Point(_demoSelectionStartPoint.X + deltaX, _demoSelectionStartPoint.Y),
            isLeftButtonPressed: true);
    }

    /// <summary>
    /// Runs the real capture-lost transition for a pointer whose capture moved away, so the test
    /// exercises the production path rather than poking the state it is supposed to preserve.
    /// </summary>
    internal void TransferDemoPointerCaptureForFixture(uint pointerId) =>
        HandleDemoPointerCaptureLost(pointerId, "fixture");

    /// <summary>
    /// Releases a press whose captured input went to the scroll viewer or card instead of the text:
    /// the text handler never runs, so the recovery path on the outer handlers must finish it.
    /// Runs the same completion point the live handlers use and reports whether it would mark the
    /// event handled, which is what stops routing.
    /// </summary>
    internal bool ReleaseCapturedPointerOverWordForFixture(uint pointerId, string wordId)
    {
        var range = _demoWordSelectionRanges.First(entry => entry.WordId == wordId);
        var rect = range.Start.GetCharacterRect(LogicalDirection.Forward);
        var point = new Windows.Foundation.Point(rect.Left + 1, rect.Top + rect.Height / 2);
        var handled = false;
        CompleteCapturedDemoPointerRelease(pointerId, point, null!, "fixture", () => handled = true);
        return handled;
    }

    internal void CancelDemoPointerGestureForFixture(uint pointerId) =>
        CancelDemoPointerGesture(pointerId);

    /// <summary>
    /// Releases the press over the word's own character rect through the real release path, so a
    /// click is detected exactly as a live pointer release would detect it.
    /// </summary>
    internal void ReleaseDemoPointerForFixture(uint pointerId, string wordId)
    {
        var range = _demoWordSelectionRanges.First(entry => entry.WordId == wordId);
        var rect = range.Start.GetCharacterRect(LogicalDirection.Forward);
        var point = new Windows.Foundation.Point(rect.Left + 1, rect.Top + rect.Height / 2);
        EndDemoPointerRelease(pointerId, point, null!, "fixture");
    }

    /// <summary>
    /// Releases a drag at the word's end so the committed range spans the whole word, then reports
    /// the selected length. Releasing back on the press character would collapse the text range to
    /// zero, which hides a regression in the drag commit.
    /// </summary>
    internal int ReleaseDemoDragAtWordEndForFixture(uint pointerId, string wordId)
    {
        var range = _demoWordSelectionRanges.First(entry => entry.WordId == wordId);
        var rect = range.End.GetCharacterRect(LogicalDirection.Backward);
        var point = new Windows.Foundation.Point(rect.Right - 1, rect.Top + rect.Height / 2);
        EndDemoPointerRelease(pointerId, point, null!, "fixture");
        var start = DemoInteractiveTranslationText.SelectionStart.Offset;
        var end = DemoInteractiveTranslationText.SelectionEnd.Offset;
        return Math.Max(0, end - start);
    }

    /// <summary>
    /// Drives one hover frame through the real hit-test path at the word's own character rect, so
    /// the anchor guard and the point lookup both run as they do for a live pointer.
    /// </summary>
    internal bool HoverDemoWordForFixture(string wordId)
    {
        if (_demoSelectionAnchor is not null) return false;
        var range = _demoWordSelectionRanges.First(entry => entry.WordId == wordId);
        var rect = range.Start.GetCharacterRect(LogicalDirection.Forward);
        _lastDemoHoverTick = 0;
        SelectDemoWordAtPoint(new Windows.Foundation.Point(rect.Left + 1, rect.Top + rect.Height / 2));
        return string.Equals(_demoActiveWordId, wordId, StringComparison.Ordinal);
    }

    internal bool HasPendingDemoPress => _demoSelectionAnchor is not null;
    internal bool IsDemoSelectionDragActive => _demoSelectionDragActive;
    internal uint? PendingDemoPointerId => _demoSelectionPointerId;

    private void SelectDemoWord(
        (string WordId, int StartOffset, int EndOffset, int TextStartIndex, int TextLength, TextPointer Start, TextPointer End) wordRange,
        bool showCandidates = true)
    {
        var state = _serviceResult?.AiRefinementDemo;
        if (state is null || !state.CanShowWordRefinement) return;

        var activeWordChanged = !string.Equals(_demoActiveWordId, wordRange.WordId, StringComparison.Ordinal);
        var selectedStateChanged = !string.Equals(state.SelectedWordId, wordRange.WordId, StringComparison.Ordinal);
        // The state can still hold this word while the flyout is gone (a re-target press that was then
        // released as a drag leaves the selection without its flyout). Without this the early return
        // below makes clicking that word again look dead: no state change, so nothing re-opens it.
        var flyoutMissing = showCandidates && !selectedStateChanged && state.HasSelectedWord
            && (!DemoCandidateFlyout.IsOpen
                || !string.Equals(_candidateFlyoutWordId, wordRange.WordId, StringComparison.Ordinal));
        if (!activeWordChanged && !flyoutMissing && (!showCandidates || !selectedStateChanged)) return;

        _demoActiveWordId = wordRange.WordId;
        _demoKeyboardWordIndex = _demoWordSelectionRanges.FindIndex(range => range.WordId == wordRange.WordId);
        DemoInteractiveTranslationText.Select(wordRange.Start, wordRange.End);
        SetDemoWordHighlight(wordRange);
        if (flyoutMissing && FindDemoWordRange(wordRange.WordId) is { } existing)
        {
            ShowDemoCandidateFlyout(wordRange.WordId, existing);
            return;
        }
        if (showCandidates)
        {
            if (selectedStateChanged)
            {
                _ = state.SelectWordAsync(wordRange.WordId);
            }
        }
        else if (state.SelectedWordId is not null)
        {
            state.DismissSelectedWord();
        }
    }

    private void OnDemoTranslationKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_demoWordSelectionRanges.Count == 0
            || _serviceResult?.AiRefinementDemo is not { CanShowWordRefinement: true })
        {
            return;
        }

        if (e.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right)
        {
            var direction = e.Key == Windows.System.VirtualKey.Right ? 1 : -1;
            var currentIndex = _demoKeyboardWordIndex;
            var nextIndex = currentIndex < 0
                ? (direction > 0 ? 0 : _demoWordSelectionRanges.Count - 1)
                : Math.Clamp(currentIndex + direction, 0, _demoWordSelectionRanges.Count - 1);
            SelectDemoWord(_demoWordSelectionRanges[nextIndex], showCandidates: false);
            e.Handled = true;
            return;
        }

        if (e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
        {
            var selectedIndex = _demoKeyboardWordIndex < 0 ? 0 : _demoKeyboardWordIndex;
            SelectDemoWord(_demoWordSelectionRanges[selectedIndex], showCandidates: true);
            e.Handled = true;
        }
    }

    private bool TryCharacterRectContainsPoint(TextPointer pointer, Windows.Foundation.Point point)
    {
        foreach (var direction in new[] { LogicalDirection.Forward, LogicalDirection.Backward })
        {
            try
            {
                var rect = pointer.GetCharacterRect(direction);
                if (rect.Width <= 0 || rect.Height <= 0)
                    continue;
                if (point.X >= rect.Left - 1 && point.X <= rect.Right + 1
                    && point.Y >= rect.Top - 1 && point.Y <= rect.Bottom + 1)
                {
                    return true;
                }
            }
            catch
            {
                // Try the opposite logical direction.
            }
        }

        return false;
    }

    private bool IsPointOnRenderedTextLine(Windows.Foundation.Point point)
    {
        if (!DemoInteractiveTranslationText.IsLoaded || DemoInteractiveTranslationText.ContentEnd is null)
            return false;

        var endOffset = DemoInteractiveTranslationText.ContentEnd.Offset;

        for (var offset = 0; offset <= endOffset; offset++)
        {
            try
            {
                var pointer = DemoInteractiveTranslationText.ContentStart.GetPositionAtOffset(
                    offset, LogicalDirection.Forward);
                foreach (var direction in new[] { LogicalDirection.Forward, LogicalDirection.Backward })
                {
                    try
                    {
                        var rect = pointer.GetCharacterRect(direction);
                        if (rect.Height <= 0)
                            continue;
                        var insideX = point.X >= rect.Left - 1
                            && point.X <= rect.Right + 1;
                        var insideY = point.Y >= rect.Top - 1
                            && point.Y <= rect.Bottom + 1;
                        if (insideX && insideY)
                            return true;
                    }
                    catch
                    {
                        // Try another text position.
                    }
                }
            }
            catch
            {
                // Continue to the next offset.
            }
        }

        return false;
    }

    private bool TryGetRenderedLineBounds(
        Windows.Foundation.Point point,
        out double lineLeft,
        out double lineRight)
    {
        lineLeft = double.PositiveInfinity;
        lineRight = double.NegativeInfinity;
        var matchedTop = 0d;
        var matched = false;

        var endOffset = DemoInteractiveTranslationText.ContentEnd?.Offset ?? 0;
        for (var offset = 0; offset <= endOffset; offset++)
        {
            try
            {
                var pointer = DemoInteractiveTranslationText.ContentStart.GetPositionAtOffset(
                    offset, LogicalDirection.Forward);
                foreach (var direction in new[] { LogicalDirection.Forward, LogicalDirection.Backward })
                {
                    try
                    {
                        var rect = pointer.GetCharacterRect(direction);
                        if (rect.Height <= 0)
                            continue;
                        if (point.Y < rect.Top - 1 || point.Y > rect.Bottom + 1)
                            continue;

                        if (!matched)
                        {
                            matched = true;
                            matchedTop = rect.Top;
                        }

                        if (Math.Abs(rect.Top - matchedTop) <= 2)
                        {
                            lineLeft = Math.Min(lineLeft, rect.Left);
                            lineRight = Math.Max(lineRight, rect.Right);
                        }
                    }
                    catch
                    {
                        // Try the next character position.
                    }
                }
            }
            catch
            {
                // Continue to the next offset.
            }
        }

        if (!matched)
            return false;

        return lineRight >= lineLeft;
    }

    private void WriteFixturePointerRectDiagnostics(Windows.Foundation.Point point, string phase)
    {
        try
        {
            var native = DemoInteractiveTranslationText.GetPositionFromPoint(point);
            var nativeOffset = native?.Offset.ToString() ?? "null";
            string nativeRect = "null";
            if (native is not null)
            {
                try
                {
                    var forward = native.GetCharacterRect(LogicalDirection.Forward);
                    var backward = native.GetCharacterRect(LogicalDirection.Backward);
                    nativeRect = $"forward=[{forward.Left:F1},{forward.Top:F1},{forward.Right:F1},{forward.Bottom:F1}] "
                        + $"backward=[{backward.Left:F1},{backward.Top:F1},{backward.Right:F1},{backward.Bottom:F1}]";
                }
                catch
                {
                    nativeRect = "throw";
                }
            }

            var bounds = $"[{0:F1},{0:F1},{DemoInteractiveTranslationText.ActualWidth:F1},{DemoInteractiveTranslationText.ActualHeight:F1}]";
            MarkdownRenderDiagnostics.Write(
                $"fixture.pointer rect phase={phase} point=({point.X:F1},{point.Y:F1}) "
                + $"bounds={bounds} native={nativeOffset} nativeRect={nativeRect}");
        }
        catch
        {
            MarkdownRenderDiagnostics.Write(
                $"fixture.pointer rect phase={phase} point=({point.X:F1},{point.Y:F1}) native=throw");
        }
    }

    private bool TryGetTextPositionAtPoint(Windows.Foundation.Point point, out TextPointer? position)
    {
        position = null;
        if (!DemoInteractiveTranslationText.IsLoaded || DemoInteractiveTranslationText.Blocks.Count == 0)
            return false;

        var endOffset = DemoInteractiveTranslationText.ContentEnd.Offset;

        // GetPositionFromPoint is the primary WinUI hit-test API and has the most
        // accurate offsets for wrapped text. Preserve its native offset when the
        // point is on the rendered text line. A fallback character scan must not
        // replace offsets such as sentence-start native=2 with a later anchor.
        var nativePosition = DemoInteractiveTranslationText.GetPositionFromPoint(point);
        if (nativePosition is not null)
        {
            if (IsPointOnRenderedTextLine(point)
                && TryGetRenderedLineBounds(point, out var lineLeft, out var lineRight))
            {
                if (point.X >= lineLeft - 1 && point.X <= lineRight + 1)
                {
                    position = nativePosition;
                    return true;
                }
            }

            // Character rectangles can be zero-width at some line ends in WinUI.
            // Use the content-end rectangle to retain native hit-test without
            // accepting a point in the blank area to the right of the text.
            try
            {
                var endRect = DemoInteractiveTranslationText.ContentEnd.GetCharacterRect(
                    LogicalDirection.Backward);
                if (endRect.Height > 0
                    && point.Y >= endRect.Top - 1
                    && point.Y <= endRect.Bottom + 1
                    && point.X >= 0
                    && point.X <= endRect.Right + 1)
                {
                    position = nativePosition;
                    return true;
                }
            }
            catch
            {
                // Continue with the existing character scan.
            }

            var adjacentStart = Math.Max(0, nativePosition.Offset - 4);
            var adjacentEnd = Math.Min(endOffset, nativePosition.Offset + 4);
            for (var offset = adjacentStart; offset <= adjacentEnd; offset++)
            {
                try
                {
                    var adjacent = DemoInteractiveTranslationText.ContentStart.GetPositionAtOffset(
                        offset, LogicalDirection.Forward);
                    if (TryCharacterRectContainsPoint(adjacent, point))
                    {
                        position = adjacent;
                        return true;
                    }
                }
                catch
                {
                    // Continue with the next adjacent text position.
                }
            }
        }

        // The demo word ranges already contain exact start/end TextPointers.
        // Their character rectangles are useful for a second hit-test path when
        // WinUI does not return a position from a dense or wrapped run.
        foreach (var range in _demoWordSelectionRanges)
        {
            try
            {
                var startRect = range.Start.GetCharacterRect(LogicalDirection.Forward);
                var endRect = range.End.GetCharacterRect(LogicalDirection.Backward);
                var left = Math.Min(startRect.Left, endRect.Left);
                var right = Math.Max(startRect.Right, endRect.Right);
                var top = Math.Min(startRect.Top, endRect.Top);
                var bottom = Math.Max(startRect.Bottom, endRect.Bottom);
                if (point.X >= left - 1 && point.X <= right + 1
                    && point.Y >= top - 1 && point.Y <= bottom + 1)
                {
                    position = point.X >= startRect.Left + startRect.Width * 0.5
                        ? range.End
                        : range.Start;
                    return true;
                }
            }
            catch
            {
                // Continue with the next known word range.
            }
        }

        for (var offset = 0; offset <= endOffset; offset++)
        {
            TextPointer pointer;
            try
            {
                pointer = DemoInteractiveTranslationText.ContentStart.GetPositionAtOffset(
                    offset, LogicalDirection.Forward);
            }
            catch
            {
                continue;
            }

            Windows.Foundation.Rect rect;
            try
            {
                rect = pointer.GetCharacterRect(LogicalDirection.Forward);
            }
            catch
            {
                continue;
            }

            if (rect.Width <= 0 || rect.Height <= 0)
                continue;

            var insideX = point.X >= rect.Left - 1 && point.X <= rect.Right + 1;
            var insideY = point.Y >= rect.Top - 1 && point.Y <= rect.Bottom + 1;
            if (insideX && insideY)
            {
                var side = point.X >= rect.Left + rect.Width * 0.5
                    ? LogicalDirection.Forward
                    : LogicalDirection.Backward;
                try
                {
                    position = DemoInteractiveTranslationText.ContentStart.GetPositionAtOffset(
                        side == LogicalDirection.Forward
                            ? Math.Min(offset + 1, endOffset)
                            : offset,
                        LogicalDirection.Forward);
                    return position is not null;
                }
                catch
                {
                    position = pointer;
                    return true;
                }
            }
        }

        position = null;
        return false;
    }

    private (TextPointer Start, TextPointer End)? GetDemoTranslationSelectionRange(
        Windows.Foundation.Point point)
    {
        var anchor = _demoSelectionAnchor;
        TryGetTextPositionAtPoint(point, out var end);
        if (anchor is null) return null;
        if (end is null) return null;

        return anchor.Offset <= end.Offset ? (anchor, end) : (end, anchor);
    }

    private void UpdateDemoTranslationSelection(Windows.Foundation.Point point)
    {
        if (GetDemoTranslationSelectionRange(point) is { } range)
        {
            DemoInteractiveTranslationText.Select(range.Start, range.End);
        }
    }

    private void OnDemoContextDisclosureClicked(object sender, RoutedEventArgs e)
    {
        var state = _serviceResult?.AiRefinementDemo;
        if (state is null || !state.CanShowContext) return;

        if (state.IsContextEditorExpanded)
        {
            state.CloseContextEditor();
            DemoContextFlyout.Hide();
        }
        else
        {
            state.OpenContextEditor();
            DemoContextEditor.Text = state.DraftContext;
            DemoContextFlyout.ShowAt(DemoContextDisclosureButton);
            DispatcherQueue.TryEnqueue(() => DemoContextEditor.Focus(FocusState.Programmatic));
        }
    }

    private void OnDemoContextCancelClicked(object sender, RoutedEventArgs e) =>
        _serviceResult?.AiRefinementDemo?.CloseContextEditor();

    private async void OnRetryRefinementClicked(object sender, RoutedEventArgs e)
    {
        if (_serviceResult?.AiRefinementDemo is not { } state) return;
        if (state.CanShowWordRefinement) await state.PrefetchCandidatesAsync();
        else if (state.CanShowContext) OnDemoContextDisclosureClicked(sender, e);
    }

    private async void OnDemoContextApplyClicked(object sender, RoutedEventArgs e)
    {
        var state = _serviceResult?.AiRefinementDemo;
        if (state is null || !state.CanShowContext) return;

        await state.ApplyContextAsync(DemoContextEditor.Text);
        if (!state.IsLive && state.CanShowWordRefinement && _serviceResult?.HasSuccessfulResult == true)
        {
            _ = state.PrefetchCandidatesAsync();
        }
    }

    private void EnsureLiveRefinementState()
    {
        var row = _serviceResult;
        if (row is null || row.AiRefinementDemo is { IsLive: false }) return;
        if (row.IsLoading || row.IsStreaming || row.IsGrammarMode || row.HasError || row.Result is not { ResultKind: TranslationResultKind.Success, RawHtml: null } result)
        {
            if (row.AiRefinementDemo?.IsLive == true) row.AiRefinementDemo = null;
            return;
        }
        var settings = SettingsService.Instance;
        if (row.AiRefinementDemo is { } existing)
        {
            existing.ContextFeatureEnabled = settings.AiContextLabEnabled;
            existing.WordRefinementEnabled = settings.AiWordRefinementLabEnabled;
            return;
        }
        if (!settings.AiContextLabEnabled && !settings.AiWordRefinementLabEnabled) return;
        if (!TranslationManagerService.Instance.Manager.Services.TryGetValue(row.ServiceId, out var service) || !service.IsConfigured) return;
        var state = AiRefinementDemoState.CreateLive(service, result, settings.AiContextLabEnabled, settings.AiWordRefinementLabEnabled);
        if (state is null) return;
        row.AiRefinementDemo = state;
        if (state.CanShowWordRefinement) _ = state.PrefetchCandidatesAsync();
    }

    private void OnDemoContextConflictKeepClicked(object sender, RoutedEventArgs e) =>
        _serviceResult?.AiRefinementDemo?.ResolveContextConflict(useSuggestedWording: false);

    private void OnDemoContextConflictSuggestionClicked(object sender, RoutedEventArgs e) =>
        _serviceResult?.AiRefinementDemo?.ResolveContextConflict(useSuggestedWording: true);

    private void OnDemoKeepOriginalClicked(object sender, RoutedEventArgs e)
    {
        var state = _serviceResult?.AiRefinementDemo;
        if (state is null) return;
        state.KeepOriginalWord();
        state.DismissSelectedWord();
    }

    private void ShowRawHtmlPlainTextFallback(
        TranslationResult result,
        Brush? foreground = null,
        bool scheduleWebViewRelease = true)
    {
        HideDictionaryWebView(scheduleWebViewRelease);
        ShowRawHtmlTextOnly(result, foreground);
    }

    private void ShowRawHtmlTextOnly(TranslationResult result, Brush? foreground = null)
    {
        ResultText.Text = result.TranslatedText;
        if (foreground != null)
        {
            ResultText.Foreground = foreground;
        }

        ResultText.Visibility = string.IsNullOrWhiteSpace(ResultText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private bool IsCurrentDictionaryWebViewHtml(string rawHtml, string serviceId)
    {
        return _dictWebView is not null
            && string.Equals(_dictWebViewRenderedRawHtml, rawHtml, StringComparison.Ordinal)
            && string.Equals(_dictWebViewRenderedServiceId, serviceId, StringComparison.Ordinal)
            && _dictWebViewRenderedTheme == GetEffectiveIconTheme()
            && _dictWebViewRenderedFontScale == AppearanceService.FontScale
            && _dictWebViewRenderedHighContrast == new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
    }

    private WebView2 EnsureDictionaryWebView()
    {
        CancelDictionaryWebViewRelease();

        if (_dictWebView is not null)
        {
            return _dictWebView;
        }

        var webView = new WebView2
        {
            DefaultBackgroundColor = Microsoft.UI.Colors.Transparent,
            Visibility = Visibility.Collapsed,
            Height = 0,
        };
        AutomationProperties.SetAutomationId(webView, "DictWebView");

        DictWebViewHost.Children.Clear();
        DictWebViewHost.Children.Add(webView);
        _dictWebView = webView;
        return webView;
    }

    private void HideDictionaryWebView(bool scheduleRelease)
    {
        DictWebViewHost.Visibility = Visibility.Collapsed;
        _currentMdxService = null;

        if (_dictWebView is { } webView)
        {
            webView.Visibility = Visibility.Collapsed;
            webView.Height = 0;
        }

        if (scheduleRelease)
        {
            _dictWebViewRenderedRawHtml = null;
            _dictWebViewRenderedServiceId = null;
            _dictWebViewRenderedHtmlReady = false;
            ScheduleDictionaryWebViewRelease();
        }
    }

    private void ScheduleDictionaryWebViewRelease()
    {
        if (_dictWebView is null)
        {
            return;
        }

        _webViewReleaseTimer ??= DispatcherQueue.CreateTimer();
        _webViewReleaseTimer.Stop();
        _webViewReleaseTimer.Interval = TimeSpan.FromSeconds(20);
        _webViewReleaseTimer.IsRepeating = false;
        _webViewReleaseTimer.Tick -= OnDictionaryWebViewReleaseTimerTick;
        _webViewReleaseTimer.Tick += OnDictionaryWebViewReleaseTimerTick;
        _webViewReleaseTimer.Start();
    }

    private void CancelDictionaryWebViewRelease()
    {
        _webViewReleaseTimer?.Stop();
    }

    private void OnDictionaryWebViewReleaseTimerTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        ReleaseDictionaryWebView();
    }

    private void ReleaseDictionaryWebView()
    {
        if (_dictWebView is not { } webView)
        {
            return;
        }

        _dictWebViewRenderVersion++;

        try
        {
            if (_webViewInitialized && webView.CoreWebView2 != null)
            {
                webView.CoreWebView2.WebResourceRequested -= OnWebResourceRequested;
                webView.CoreWebView2.WebMessageReceived -= OnDictWebViewWebMessageReceived;

                try
                {
                    webView.NavigateToString("<html><body></body></html>");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ServiceResultItem] WebView2 navigate reset failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ServiceResultItem] WebView2 event detach failed: {ex.Message}");
        }

        try
        {
            webView.Close();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ServiceResultItem] WebView2 close failed: {ex.Message}");
        }

        DictWebViewHost.Children.Clear();
        DictWebViewHost.Visibility = Visibility.Collapsed;
        _dictWebView = null;
        _webViewInitialized = false;
        _currentMdxService = null;
        _dictWebViewRenderedRawHtml = null;
        _dictWebViewRenderedServiceId = null;
        _dictWebViewRenderedHtmlReady = false;
    }

    private void HideErrorPanel()
    {
        ErrorPanel.Visibility = Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Collapsed;
        FoundryLocalRecoveryPanel.Visibility = Visibility.Collapsed;
        FoundryLocalStartButton.Visibility = Visibility.Collapsed;
        FoundryLocalDocsLink.Visibility = Visibility.Collapsed;
    }

    private void UpdateFoundryLocalRecoveryUi(TranslationException error)
    {
        var action = error.RecoveryAction;
        var showStart = string.Equals(
            action,
            FoundryLocalResources.StartRecoveryAction,
            StringComparison.Ordinal)
            && FoundryLocalStartRequested is not null;
        var showDocs = showStart
            || string.Equals(action, FoundryLocalResources.InstallRecoveryAction, StringComparison.Ordinal);

        FoundryLocalRecoveryPanel.Visibility = showStart || showDocs
            ? Visibility.Visible
            : Visibility.Collapsed;
        FoundryLocalStartButton.Visibility = showStart ? Visibility.Visible : Visibility.Collapsed;
        FoundryLocalDocsLink.Visibility = showDocs ? Visibility.Visible : Visibility.Collapsed;
        var docsUrl = string.IsNullOrWhiteSpace(error.DocumentationUrl)
            ? FoundryLocalResources.InstallDocumentationUrl
            : error.DocumentationUrl;
        if (!string.Equals(_foundryLocalDocsUrl, docsUrl, StringComparison.Ordinal))
        {
            _foundryLocalDocsUrl = docsUrl;
            FoundryLocalDocsLink.NavigateUri = new Uri(docsUrl);
        }
    }

    private void UpdateGrammarUI()
    {
        HideMarkdownRendering(release: true);

        // Hide translation-specific elements
        ResultText.Visibility = Visibility.Collapsed;
        PhoneticPanel.Visibility = Visibility.Collapsed;
        DictionaryPanel.Visibility = Visibility.Collapsed;
        HideDictionaryWebView(scheduleRelease: true);

        // Localize labels
        var loc = LocalizationService.Instance;
        OriginalLabel.Text = loc.GetString("GrammarResult_Original") ?? "Original:";
        ChangesLabel.Text = loc.GetString("GrammarResult_Changes") ?? "Changes:";
        NoCorrectionsText.Text = loc.GetString("GrammarResult_NoIssues") ?? "No grammar issues found.";

        if (_serviceResult!.IsStreaming)
        {
            GrammarResultPanel.Visibility = Visibility.Visible;
            HideErrorPanel();
            CorrectedText.Text = string.IsNullOrEmpty(_serviceResult.StreamingText)
                ? ServiceResultStatusTextProvider.GetWaitingForResponseText() : _serviceResult.StreamingText;
            OriginalText.Text = "";
            ExplanationPanel.Visibility = Visibility.Collapsed;
            NoCorrectionsText.Visibility = Visibility.Collapsed;
            ActionButtons.Visibility = Visibility.Collapsed;
        }
        else if (_serviceResult.GrammarResult != null)
        {
            var gr = _serviceResult.GrammarResult;
            GrammarResultPanel.Visibility = Visibility.Visible;
            HideErrorPanel();
            CorrectedText.Text = gr.CorrectedText;
            OriginalText.Text = gr.OriginalText;

            if (gr.HasCorrections)
            {
                NoCorrectionsText.Visibility = Visibility.Collapsed;
                if (!string.IsNullOrEmpty(gr.Explanation))
                {
                    ExplanationPanel.Visibility = Visibility.Visible;
                    ExplanationText.Text = gr.Explanation;
                }
                else
                {
                    ExplanationPanel.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                NoCorrectionsText.Visibility = Visibility.Visible;
                ExplanationPanel.Visibility = Visibility.Collapsed;
            }

            ActionButtons.Visibility = Visibility.Visible;
            ReplaceButton.Visibility = TextInsertionService.HasSourceWindow
                ? Visibility.Visible : Visibility.Collapsed;
        }
        else if (_serviceResult.Error != null)
        {
            GrammarResultPanel.Visibility = Visibility.Collapsed;
            ErrorText.Text = GetErrorDisplayText(_serviceResult);
            ErrorPanel.Visibility = Visibility.Visible;
            ErrorText.Visibility = Visibility.Visible;
            UpdateFoundryLocalRecoveryUi(_serviceResult.Error);
            ActionButtons.Visibility = Visibility.Visible;
            ReplaceButton.Visibility = Visibility.Collapsed;
            PlayButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            GrammarResultPanel.Visibility = Visibility.Collapsed;
            HideErrorPanel();
            ActionButtons.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Populates the phonetic badges panel from WordResult phonetics data.
    /// Each badge shows: [accent label] [phonetic text] [speaker icon].
    /// Displays phonetics for word lookups in either translation direction.
    /// Filters out phonetics that have already been shown by a previous service.
    /// </summary>
    private void UpdatePhonetics(TranslationResult result)
    {
        using var hotspot = UiThreadHotspotDiagnostics.Measure("ServiceResultItem.UpdatePhonetics");

        var theme = GetEffectiveIconTheme();
        var deduplicationKey = CreatePhoneticDeduplicationKey(_alreadyShownPhonetics);
        if (_phoneticsRenderValid
            && ReferenceEquals(_phoneticsRenderedResult, result)
            && string.Equals(_phoneticsRenderedDeduplicationKey, deduplicationKey, StringComparison.Ordinal)
            && _phoneticsRenderedTheme == theme
            && Math.Abs(_phoneticsRenderedFontSize - _phoneticFontSize) < 0.001)
        {
            PhoneticPanel.Visibility = PhoneticPanel.Children.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            return;
        }

        _phoneticsRenderValid = true;
        _phoneticsRenderedResult = result;
        _phoneticsRenderedDeduplicationKey = deduplicationKey;
        _phoneticsRenderedTheme = theme;
        _phoneticsRenderedFontSize = _phoneticFontSize;

        PhoneticPanel.Children.Clear();

        // Phonetics belong to the word being looked up, not to a direction, so they show for
        // word queries either way: US/UK pronunciation whenever one side is English, plus any
        // romanization ("原"/"译", e.g. Google's pinyin).
        // Filter out phonetics that have already been shown by a previous service.
        var displayablePhonetics = PhoneticDisplayHelper.GetDisplayPhonetics(result)
            .Where(p => _alreadyShownPhonetics == null || !_alreadyShownPhonetics.Contains($"{p.Accent}:{p.Text}"))
            .ToList();

        foreach (var phonetic in displayablePhonetics)
        {
            PhoneticPanel.Children.Add(CreatePhoneticBadge(phonetic, result));
        }

        PhoneticPanel.Visibility = PhoneticPanel.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// Populates the dictionary panel from WordResult definitions and examples.
    /// Each definition shows a POS tag followed by meanings. Examples are shown below.
    /// Returns true if definitions were rendered.
    /// </summary>
    private bool UpdateDictionary(TranslationResult result)
    {
        using var hotspot = UiThreadHotspotDiagnostics.Measure("ServiceResultItem.UpdateDictionary");

        var theme = GetEffectiveIconTheme();
        if (_dictionaryRenderValid
            && ReferenceEquals(_dictionaryRenderedResult, result)
            && _dictionaryRenderedTheme == theme)
        {
            DictionaryPanel.Visibility = DictionaryPanel.Children.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            return _dictionaryRenderedHasDefinitions;
        }

        _dictionaryRenderValid = true;
        _dictionaryRenderedResult = result;
        _dictionaryRenderedTheme = theme;

        var definitions = result.WordResult?.Definitions;
        var examples = result.WordResult?.Examples;
        var wordForms = result.WordResult?.WordForms;
        var synonyms = result.WordResult?.Synonyms;

        var hasDefinitions = definitions != null && definitions.Count > 0;
        var hasExamples = examples != null && examples.Count > 0;
        var hasWordForms = wordForms != null && wordForms.Count > 0;
        var hasSynonyms = synonyms != null && synonyms.Count > 0;

        if (!hasDefinitions && !hasExamples && !hasWordForms && !hasSynonyms)
        {
            DictionaryPanel.Children.Clear();
            DictionaryPanel.Visibility = Visibility.Collapsed;
            _dictionaryRenderedHasDefinitions = false;
            return false;
        }

        DictionaryPanel.Children.Clear();

        // Render definitions grouped by part of speech
        if (hasDefinitions)
        {
            foreach (var definition in definitions!)
            {
                DictionaryPanel.Children.Add(CreateDefinitionRow(definition));
            }
        }

        // Render word forms (e.g., "过去式 ran · 复数 runs · 现在分词 running")
        if (hasWordForms)
        {
            DictionaryPanel.Children.Add(CreateWordFormsRow(wordForms!));
        }

        // Render synonyms (one row per POS group)
        if (hasSynonyms)
        {
            foreach (var synonym in synonyms!)
            {
                DictionaryPanel.Children.Add(CreateSynonymRow(synonym));
            }
        }

        // Render example sentences (limit to 3 for compactness)
        if (hasExamples)
        {
            foreach (var example in examples!.Take(3))
            {
                DictionaryPanel.Children.Add(new TextBlock
                {
                    Text = $"\u201C{example}\u201D",
                    FontSize = 13,
                    FontStyle = Windows.UI.Text.FontStyle.Italic,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = FindServiceChromeBrushFallback(
                        "ExampleTextBrush",
                        "TextFillColorSecondaryBrush"),
                    IsTextSelectionEnabled = true,
                    Margin = new Thickness(0, 1, 0, 1)
                });
            }
        }

        DictionaryPanel.Visibility = Visibility.Visible;
        _dictionaryRenderedHasDefinitions = hasDefinitions;
        return hasDefinitions;
    }

    /// <summary>
    /// Creates a compact word forms row: "过去式 ran · 复数 runs · 现在分词 running"
    /// </summary>
    private TextBlock CreateWordFormsRow(IReadOnlyList<WordForm> wordForms)
    {
        var mutedBrush = FindServiceChromeBrushFallback(
            "ExampleTextBrush",
            "TextFillColorSecondaryBrush");
        var normalBrush = FindServiceChromeBrushFallback(
            "QueryTextBrush",
            "TextFillColorPrimaryBrush");

        var block = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Margin = new Thickness(0, 2, 0, 0)
        };

        for (int i = 0; i < wordForms.Count; i++)
        {
            var wf = wordForms[i];
            if (string.IsNullOrEmpty(wf.Value)) continue;

            if (block.Inlines.Count > 0)
            {
                block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = " · ",
                    Foreground = mutedBrush
                });
            }

            if (!string.IsNullOrEmpty(wf.Name))
            {
                block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = wf.Name + " ",
                    Foreground = mutedBrush
                });
            }

            block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = wf.Value,
                Foreground = normalBrush
            });
        }

        return block;
    }

    /// <summary>
    /// Creates a synonym row: "同义词 [n.] 问候: greeting, salutation"
    /// </summary>
    private Grid CreateSynonymRow(Synonym synonym)
    {
        var mutedBrush = FindServiceChromeBrushFallback(
            "ExampleTextBrush",
            "TextFillColorSecondaryBrush");
        var normalBrush = FindServiceChromeBrushFallback(
            "QueryTextBrush",
            "TextFillColorPrimaryBrush");

        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Label: "同义词"
        var label = new TextBlock
        {
            Text = "同义词",
            FontSize = 12,
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(label, 0);
        row.Children.Add(label);

        // Content: "[n.] 问候: greeting, salutation"
        var contentBlock = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (!string.IsNullOrEmpty(synonym.PartOfSpeech))
        {
            contentBlock.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = $"[{synonym.PartOfSpeech}] ",
                Foreground = mutedBrush
            });
        }

        if (!string.IsNullOrEmpty(synonym.Meaning))
        {
            contentBlock.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = synonym.Meaning + ": ",
                Foreground = mutedBrush
            });
        }

        if (synonym.Words?.Count > 0)
        {
            contentBlock.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = string.Join(", ", synonym.Words),
                Foreground = normalBrush
            });
        }

        Grid.SetColumn(contentBlock, 1);
        row.Children.Add(contentBlock);

        return row;
    }

    /// <summary>
    /// Creates a single definition row: [POS tag] meaning1; meaning2
    /// Uses Grid layout (Auto + Star columns) so meanings text wraps correctly.
    /// </summary>
    private Grid CreateDefinitionRow(Definition definition)
    {
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int column = 0;

        // POS tag (e.g., "n.", "v.", "interjection")
        if (!string.IsNullOrEmpty(definition.PartOfSpeech))
        {
            var posTag = new Border
            {
                Background = FindServiceChromeBrushFallback(
                    "PosTagBackgroundBrush",
                    "ControlFillColorSecondaryBrush"),
                CornerRadius = MinimalThemeService.IsActive ? new CornerRadius(0) : new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center
            };

            posTag.Child = new TextBlock
            {
                Text = definition.PartOfSpeech,
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = FindServiceChromeBrushFallback(
                    "PosTagTextBrush",
                    "BlueAccentBrush",
                    "QueryTextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };

            Grid.SetColumn(posTag, 0);
            row.Children.Add(posTag);
            column = 1;
        }

        // Meanings text
        var meanings = definition.Meanings;
        if (meanings != null && meanings.Count > 0)
        {
            var meaningsBlock = new TextBlock
            {
                Text = string.Join("; ", meanings),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = FindServiceChromeBrushFallback(
                    "QueryTextBrush",
                    "TextFillColorPrimaryBrush"),
                IsTextSelectionEnabled = true,
                VerticalAlignment = VerticalAlignment.Center
            };

            Grid.SetColumn(meaningsBlock, column);
            row.Children.Add(meaningsBlock);
        }

        return row;
    }

    /// <summary>
    /// Creates a single phonetic badge with accent label, phonetic text, and TTS button.
    /// Includes accessibility properties for screen readers.
    /// </summary>
    private Border CreatePhoneticBadge(Phonetic phonetic, TranslationResult result)
    {
        // Build accessibility description
        var accentLabel = GetAccentDisplayLabel(phonetic.Accent);
        var accentDescription = phonetic.Accent switch
        {
            "US" => "American pronunciation",
            "UK" => "British pronunciation",
            "dest" => "Target language pronunciation",
            "src" => "Source language pronunciation",
            _ => "Pronunciation"
        };
        var accessibleName = $"{accentDescription}: {phonetic.Text}";

        // One user-adjustable size drives all three parts of the badge. They all shipped at
        // 10 DIP before issue #249, so scaling them together keeps the design's proportions.
        var phoneticFontSize = _phoneticFontSize;

        var badge = new Border
        {
            Background = FindServiceChromeBrushFallback(
                "PhoneticBadgeBackgroundBrush",
                "ControlFillColorSecondaryBrush"),
            CornerRadius = MinimalThemeService.IsActive ? new CornerRadius(0) : new CornerRadius(4),
            Padding = new Thickness(6, 2, 4, 2)
        };

        // Set accessibility properties on the badge
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(badge, accessibleName);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(badge,
            "Click the speaker button to hear pronunciation");

        // A grid rather than a horizontal stack: the badge must be able to shrink to the
        // available width and wrap its transcription, otherwise a long phonetic at the
        // largest size would still push the speaker button out of a narrow result column.
        var panel = new Grid();
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Accent label (e.g., "美", "英", "src", "dest")
        if (!string.IsNullOrEmpty(accentLabel))
        {
            var accentText = new TextBlock
            {
                Text = accentLabel,
                FontSize = phoneticFontSize,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = FindServiceChromeBrushFallback(
                    "PhoneticBadgeTextBrush",
                    "QueryTextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 2, 0)
            };
            Grid.SetColumn(accentText, 0);
            panel.Children.Add(accentText);
        }

        // Phonetic text
        var phoneticText = new TextBlock
        {
            Text = PhoneticDisplayHelper.FormatPhoneticText(phonetic.Text!),
            FontSize = phoneticFontSize,
            Foreground = FindServiceChromeBrushFallback(
                "PhoneticBadgeTextBrush",
                "QueryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(phoneticText, 1);
        panel.Children.Add(phoneticText);

        // TTS speaker button. The tap target grows with the glyph so it never clips.
        var speakerExtent = Math.Max(22.0, Math.Ceiling(phoneticFontSize) + 10.0);
        var speakerButton = new Button
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Width = speakerExtent,
            Height = speakerExtent,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var speakerIcon = new FontIcon
        {
            Glyph = "\uE767", // Volume icon
            FontSize = phoneticFontSize,
            Foreground = FindServiceChromeBrushFallback(
                "PhoneticBadgeTextBrush",
                "QueryTextBrush")
        };
        speakerButton.Content = speakerIcon;

        // Determine which language to use for TTS based on accent
        // Use alias to avoid conflict with FrameworkElement.Language (string)
        TranslationLanguage ttsLanguage;
        string ttsText;

        if (phonetic.Accent == "dest")
        {
            // Destination accent: use translated text in target language
            ttsLanguage = result.TargetLanguage;
            ttsText = result.TranslatedText;
        }
        else if (phonetic.Accent == "US" || phonetic.Accent == "UK")
        {
            // English accents ("US"/"UK") describe the English side of the result, which is the
            // translation when translating into English and the original text when out of it.
            ttsLanguage = TranslationLanguage.English;
            ttsText = PhoneticDisplayHelper.GetEnglishPhoneticSubject(result) ?? result.TranslatedText;
        }
        else
        {
            // Fallback: use original text with detected language
            ttsLanguage = result.DetectedLanguage != TranslationLanguage.Auto
                ? result.DetectedLanguage
                : TranslationLanguage.English;
            ttsText = result.OriginalText;
        }

        var playbackObserver = new LatestPlaybackTaskObserver();
        speakerButton.Click += (s, e) =>
        {
            var tts = TextToSpeechService.Instance;

            if (speakerIcon.Glyph == "\uE71A")
            {
                playbackObserver.Invalidate();
                tts.Stop();
                speakerIcon.Glyph = "\uE767";
                return;
            }

            speakerIcon.Glyph = "\uE71A";
            var playbackTask = tts.SpeakAsync(ttsText, ttsLanguage);
            _ = playbackObserver.ObserveAsync(
                playbackTask,
                (generation, error) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!playbackObserver.IsCurrent(generation))
                    {
                        return;
                    }

                    speakerIcon.Glyph = "\uE767";
                    if (error != null)
                    {
                        Debug.WriteLine($"[TTS Error]: {error.Message}");
                    }
                }));
        };

        Grid.SetColumn(speakerButton, 2);
        panel.Children.Add(speakerButton);
        badge.Child = panel;
        return badge;
    }

    /// <summary>
    /// Maps phonetic accent codes to display labels.
    /// Delegates to PhoneticDisplayHelper for testability.
    /// </summary>
    private static string? GetAccentDisplayLabel(string? accent)
    {
        return PhoneticDisplayHelper.GetAccentDisplayLabel(accent);
    }

    private void OnHeaderPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_serviceResult == null || _serviceResult.IsLoading)
        {
            return;
        }

        // Demoted (no-result + hide-empty) rows are not expandable.
        if (ServiceResultDemotionHelper.IsDemoted(_serviceResult))
        {
            e.Handled = true;
            return;
        }

        // Only handle left click
        var point = e.GetCurrentPoint(HeaderBar);
        if (point.Properties.IsLeftButtonPressed)
        {
            ToggleCollapse();
            e.Handled = true;
        }
    }

    private void ToggleCollapse()
    {
        if (_serviceResult == null) return;

        // Check if this is a manual-query service that needs to be queried
        var wasCollapsed = !_serviceResult.IsExpanded;
        var needsQuery = !_serviceResult.EnabledQuery && !_serviceResult.HasQueried && wasCollapsed;

        _serviceResult.ToggleExpanded();
        UpdateUI();
        CollapseToggled?.Invoke(this, _serviceResult);

        // If expanding a manual-query service that hasn't been queried, request query
        if (needsQuery && _serviceResult.IsExpanded)
        {
            QueryRequested?.Invoke(this, _serviceResult);
        }
    }


    private void OnRetryClicked(object sender, RoutedEventArgs e)
    {
        if (_serviceResult == null || _serviceResult.IsLoading)
            return;

        _serviceResult.Error = null;
        _serviceResult.ClearQueried();
        QueryRequested?.Invoke(this, _serviceResult);
    }

    private void OnFoundryLocalStartClicked(object sender, RoutedEventArgs e)
    {
        if (_serviceResult == null || _serviceResult.IsLoading)
        {
            return;
        }

        FoundryLocalStartRequested?.Invoke(this, _serviceResult);
    }

    private void OnControlPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (MinimalThemeService.IsActive)
        {
            return;
        }

        _isHovering = true;
        ApplyResultActionState();
    }

    private void OnControlPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isHovering = false;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
        ApplyResultActionState();
    }

    private void OnHeaderBarPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (MinimalThemeService.IsActive)
        {
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
            return;
        }

        Brush? background = FindServiceChromeColorOrBrush(
            "ServiceResultHeaderHoverBackgroundColor",
            "ServiceResultHeaderHoverBackgroundBrush",
            "ButtonHoverBrush");
        if (background is not null)
        {
            HeaderBar.Background = background;
        }

        ApplyHeaderForegroundForCurrentChrome();

        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
    }

    private Brush? FindThemeBrush(string key)
    {
        return ThemeResourceService.GetBrush(key, _themeRoot ?? this);
    }

    private Windows.UI.Color? FindThemeColor(string key)
    {
        return ThemeResourceService.GetColor(key, _themeRoot ?? this);
    }

    private Brush? FindServiceChromeBrush(string key)
    {
        return FindThemeBrush(key);
    }

    private Brush? FindServiceChromeColorBrush(string key)
    {
        return FindServiceChromeColor(key) is Windows.UI.Color color
            ? new SolidColorBrush(color)
            : null;
    }

    private Brush? FindServiceChromeColorOrBrush(string colorKey, params string[] brushKeys)
    {
        if (_isSavedItemView && ThemeResourceService.IsHighContrastActive())
        {
            foreach (var key in brushKeys)
                if (FindThemeBrush(key) is { } systemBrush) return systemBrush;
        }
        return FindServiceChromeColorBrush(colorKey) ?? FindServiceChromeBrushFallback(brushKeys);
    }

    private Brush? FindServiceChromeBrushFallback(params string[] keys)
    {
        foreach (var key in keys)
        {
            if (FindServiceChromeBrush(key) is Brush brush)
            {
                return brush;
            }
        }

        return null;
    }

    private Windows.UI.Color? FindServiceChromeColor(string key)
    {
        return FindThemeColor(key);
    }

    private void ApplyServiceChromeForCurrentTheme(bool force = false)
    {
        var theme = GetEffectiveIconTheme();
        if (!force && _serviceChromeApplied && _serviceChromeAppliedTheme == theme)
        {
            return;
        }

        using var hotspot = UiThreadHotspotDiagnostics.Measure("ServiceResultItem.ApplyServiceChromeForCurrentTheme");

        if (FindServiceChromeColorOrBrush(
                "ResultViewBackgroundColor",
                "ResultViewBackgroundBrush") is Brush rootBackground)
        {
            RootBorder.Background = rootBackground;
        }

        if (FindServiceChromeColorOrBrush(
                "EasydictCardBorderColor",
                "CardStrokeColorDefaultBrush",
                "MainBorderBrush") is Brush borderBrush)
        {
            RootBorder.BorderBrush = borderBrush;
            HeaderBar.BorderBrush = borderBrush;
        }

        if (FindServiceChromeColorOrBrush(
                "ServiceResultHeaderBackgroundColor",
                "ServiceResultHeaderBackgroundBrush") is Brush brush)
        {
            HeaderBar.Background = brush;
        }

        ApplyHeaderForegroundForCurrentChrome();
        _serviceChromeApplied = true;
        _serviceChromeAppliedTheme = theme;
    }

    private void ApplyHeaderForegroundForCurrentChrome()
    {
        using var hotspot = UiThreadHotspotDiagnostics.Measure("ServiceResultItem.ApplyHeaderForegroundForCurrentChrome");

        var primaryBrush = FindServiceChromeColorOrBrush(
            "ServiceResultHeaderForegroundColor",
            "ServiceResultHeaderForegroundBrush",
            "TextFillColorPrimaryBrush");
        var secondaryBrush = FindServiceChromeColorOrBrush(
            "ServiceResultHeaderSecondaryForegroundColor",
            "ServiceResultHeaderSecondaryForegroundBrush",
            "TextFillColorSecondaryBrush");

        if (primaryBrush is not null)
        {
            ServiceNameText.Foreground = primaryBrush;
        }

        if (secondaryBrush is not null)
        {
            StatusText.Foreground = secondaryBrush;
            ArrowIcon.Foreground = secondaryBrush;
        }
    }

    private string ResolveServiceChromeCssColor(params string[] keys)
    {
        foreach (var key in keys)
        {
            if (FindServiceChromeColor(key) is Windows.UI.Color color)
            {
                return ToCssColor(color);
            }
        }

        return "transparent";
    }

    private static string ToCssColor(Windows.UI.Color color)
    {
        if (color.A == 255)
        {
            return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }

        return FormattableString.Invariant(
            $"rgba({color.R}, {color.G}, {color.B}, {color.A / 255d:0.###})");
    }

    private void OnHeaderBarPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (MinimalThemeService.IsActive)
        {
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
            return;
        }

        // Restore opaque background instead of clearing it to maintain sticky header visibility.
        ApplyServiceChromeForCurrentTheme(force: true);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    }

    private async void OnReplaceClicked(object sender, RoutedEventArgs e)
    {
        var text = _serviceResult?.IsGrammarMode == true
            ? _serviceResult.GrammarResult?.CorrectedText
            : _serviceResult?.Result?.TranslatedText;
        if (string.IsNullOrEmpty(text))
            return;

        var success = await TextInsertionService.InsertTextAsync(text);

        // Visual feedback
        ReplaceIcon.Glyph = success ? "\uE8FB" : "\uE783"; // Checkmark or error
        DispatcherQueue.TryEnqueue(async () =>
        {
            await Task.Delay(1500);
            ReplaceIcon.Glyph = "\uE8AC"; // Reset to replace icon
        });
    }

    private void OnPlayClicked(object sender, RoutedEventArgs e)
    {
        var tts = TextToSpeechService.Instance;

        if (PlayIcon.Glyph == "\uE71A")
        {
            _ttsPlaybackObserver.Invalidate();
            tts.Stop();
            PlayIcon.Glyph = "\uE768";
            return;
        }

        var result = _serviceResult?.Result;
        if (result == null || string.IsNullOrEmpty(result.TranslatedText))
            return;

        var playbackTask = tts.SpeakAsync(result.TranslatedText, result.TargetLanguage);
        NotifyTtsPlaying(playbackTask);
    }

    internal void NotifyTtsPlaying(Task playbackTask)
    {
        PlayIcon.Glyph = "\uE71A";
        _ = _ttsPlaybackObserver.ObserveAsync(
            playbackTask,
            (generation, error) => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_ttsPlaybackObserver.IsCurrent(generation))
                {
                    return;
                }

                PlayIcon.Glyph = "\uE768";
                if (error != null)
                {
                    Debug.WriteLine($"[TTS Error]: {error.Message}");
                }
            }));
    }

    /// <summary>
    /// Returns the error message to display, with a region-aware hint appended
    /// when an international-only service fails with a network error or timeout.
    /// </summary>
    private static string GetErrorDisplayText(ServiceQueryResult serviceResult)
    {
        var error = serviceResult.Error;
        if (error == null)
        {
            return string.Empty;
        }

        var message = ServiceResultStatusTextProvider.GetErrorText(error);

        // Append region hint for international services that fail with network errors.
        // Also notify SettingsService so it can lazily migrate defaults (timezone + failure = China network).
        var serviceId = serviceResult.ServiceId;
        if (!string.IsNullOrEmpty(serviceId) &&
            SettingsService.IsInternationalOnlyService(serviceId) &&
            error.ErrorCode is TranslationErrorCode.NetworkError or TranslationErrorCode.Timeout)
        {
            SettingsService.Instance.NotifyInternationalServiceFailed(serviceId, error.ErrorCode);

            var loc = LocalizationService.Instance;
            var hint = loc.GetString("InternationalServiceUnavailableHint");
            if (!string.IsNullOrEmpty(hint))
            {
                message = $"{message}\n{hint}";
            }
            else
            {
                System.Diagnostics.Debug.WriteLine(
                    "[ServiceResultItem] InternationalServiceUnavailableHint localization string is missing");
            }
        }

        return message;
    }

    private void OnFavoriteClicked(object sender, RoutedEventArgs e)
    {
        System.Diagnostics.Debug.WriteLine($"[ServiceResultItem] Favorite click: provider={_serviceResult?.ServiceId}, enabled={FavoriteButton.IsEnabled}, subscribed={FavoriteRequested is not null}");
        if (_serviceResult is null || !HasFavoriteAction())
        {
            return;
        }

        FavoriteRequested?.Invoke(this, _serviceResult);
    }

    private void UpdateFavoriteButton() => ApplySaveActionLayout();

    private bool HasFavoriteAction()
    {
        var hasSuccessfulText = _serviceResult?.IsGrammarMode == true
            ? !string.IsNullOrWhiteSpace(_serviceResult.GrammarResult?.CorrectedText)
            : _serviceResult?.Result is { ResultKind: TranslationResultKind.Success, TranslatedText.Length: > 0 };
        return _favoriteVisible && hasSuccessfulText;
    }

    private bool HasAnkiAction() =>
        SettingsService.Instance.AnkiEnabled && _serviceResult?.Result is { ResultKind: TranslationResultKind.Success };

    private void ApplySaveActionLayout()
    {
        var layout = ResultSaveActionLayout.Resolve(
            SettingsService.Instance.PreferAnkiButton, HasAnkiAction(), HasFavoriteAction());
        AnkiButton.Visibility = layout.AnkiButton ? Visibility.Visible : Visibility.Collapsed;
        AnkiButton.IsEnabled = layout.AnkiButton && !_ankiBusy;
        FavoriteButton.Visibility = layout.FavoriteButton ? Visibility.Visible : Visibility.Collapsed;
        FavoriteButton.IsEnabled = layout.FavoriteButton;
        AnkiMenuItem.Visibility = layout.AnkiMenu ? Visibility.Visible : Visibility.Collapsed;
        AnkiMenuItem.IsEnabled = layout.AnkiMenu && !_ankiBusy;
        FavoriteMenuItem.Visibility = layout.FavoriteMenu ? Visibility.Visible : Visibility.Collapsed;
        FavoriteMenuItem.IsEnabled = layout.FavoriteMenu;
        FavoriteIcon.Glyph = _isFavorited ? "\uE735" : "\uE734";
        var localization = LocalizationService.Instance;
        var favoriteText = _isFavorited
            ? localization.GetStringOrDefault("SavedItemsRemoveResultFavorite", "Remove result favorite")
            : localization.GetStringOrDefault("SavedItemsAddResultFavorite", "Add result favorite");
        var ankiText = localization.GetStringOrDefault("AnkiAdd", "Add to Anki");
        ToolTipService.SetToolTip(FavoriteButton, favoriteText);
        AutomationProperties.SetName(FavoriteButton, favoriteText);
        FavoriteMenuItem.Text = favoriteText;
        ToolTipService.SetToolTip(AnkiButton, ankiText);
        AutomationProperties.SetName(AnkiButton, ankiText);
        AnkiMenuItem.Text = ankiText;
    }

    private void ApplyResultActionState()
    {
        if (_isSavedItemView) RetryButton.Visibility = Visibility.Collapsed;
        ReplaceButton.Visibility = !_isSavedItemView && _serviceResult?.HasSuccessfulResult == true && TextInsertionService.HasSourceWindow ? Visibility.Visible : Visibility.Collapsed;
        var hasResult = _serviceResult?.HasSuccessfulResult == true;
        ActionButtons.Visibility = hasResult || _serviceResult?.Diagnostics is not null ? Visibility.Visible : Visibility.Collapsed;
        HeaderRow.Height = new GridLength(40);
        ContentArea.Padding = new Thickness(SettingsService.Instance.CompactMode ? 8 : 12);
        Grid.SetRow(ActionButtons, 1);
        ActionButtons.Margin = new Thickness(0, 12, 0, 0);
        ActionButtons.Height = 32;
        ActionButtons.Spacing = 8;
        CopyButton.Visibility = Visibility.Collapsed;
        HeaderCopyButton.Width = HeaderCopyButton.Height = 32;
        RetryButton.Width = RetryButton.Height = ReplaceButton.Width = ReplaceButton.Height = 32;
        PlayButton.Width = PlayButton.Height = 32;
        FavoriteButton.Width = FavoriteButton.Height = 32;
        AnkiButton.Width = AnkiButton.Height = 32;
        SavedMoreButton.Visibility = hasResult || _serviceResult?.Diagnostics is not null ? Visibility.Visible : Visibility.Collapsed;
        var loc = LocalizationService.Instance;
        ViewDiagnosticsMenuItem.Text = loc.GetString("ViewQueryDiagnostics");
        ViewDiagnosticsMenuItem.Visibility = _serviceResult?.Diagnostics is not null ? Visibility.Visible : Visibility.Collapsed;
        TimeoutDiagnosticsButton.Content = loc.GetString("ViewQueryDiagnostics");
        TimeoutDiagnosticsButton.Visibility = _serviceResult?.Diagnostics is not null
            && _serviceResult.Error?.ErrorCode == Easydict.TranslationService.TranslationErrorCode.Timeout
                ? Visibility.Visible : Visibility.Collapsed;
        SavedCopySourceMenuItem.Visibility = SavedCollapseMenuItem.Visibility = hasResult ? Visibility.Visible : Visibility.Collapsed;
        SavedCopySourceMenuItem.Text = loc.GetStringOrDefault("SavedItemsCopySource", "Copy source");
        SavedCollapseMenuItem.Text = loc.GetStringOrDefault("SavedItemsCollapseResult", "Collapse result");
        ToolTipService.SetToolTip(HeaderCopyButton, loc.GetStringOrDefault("Copy", "Copy"));
        ToolTipService.SetToolTip(SavedMoreButton, loc.GetStringOrDefault("SavedItemsMore", "More"));
        HeaderCopyButton.Visibility = hasResult ? Visibility.Visible : Visibility.Collapsed;
        ApplySaveActionLayout();
        PlayButton.Visibility = hasResult && _serviceResult?.Result?.ResultKind == TranslationResultKind.Success
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private bool _ankiBusy;

    private void OnSavedMenuOpening(object sender, object e) => ApplySaveActionLayout();

    private async void OnAddToAnki(object sender, RoutedEventArgs e)
    {
        if (_ankiBusy || !HasAnkiAction() || _serviceResult?.Result is not { ResultKind: TranslationResultKind.Success } result || XamlRoot is null)
            return;
        _ankiBusy = true;
        ApplySaveActionLayout();
        try { await AnkiConnectDialog.ShowAsync(XamlRoot, result); }
        finally { _ankiBusy = false; ApplySaveActionLayout(); }
    }

    private async void OnViewDiagnostics(object sender, RoutedEventArgs e)
    {
        await TranslationDiagnosticsPresenter.ShowAsync(this, _serviceResult);
    }

    private void OnCopySavedSource(object sender, RoutedEventArgs e)
    {
        var text = _serviceResult?.IsGrammarMode == true
            ? _serviceResult.GrammarResult?.OriginalText : _serviceResult?.Result?.OriginalText;
        if (string.IsNullOrEmpty(text)) return;
        try { ClipboardService.SetText(text); CopyCompleted?.Invoke(this, new ResultCopyEventArgs()); }
        catch (Exception exception) { CopyCompleted?.Invoke(this, new ResultCopyEventArgs(exception)); }
    }

    private void OnSavedCollapseClicked(object sender, RoutedEventArgs e) => ToggleCollapse();

    private void OnCopyClicked(object sender, RoutedEventArgs e)
    {
        var text = _serviceResult?.IsGrammarMode == true
            ? _serviceResult.GrammarResult?.CorrectedText ?? _serviceResult?.Error?.Message
            : _serviceResult?.Result?.TranslatedText ?? _serviceResult?.Error?.Message;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        try
        {
            ClipboardService.SetText(text);
            CopyCompleted?.Invoke(this, new ResultCopyEventArgs());
        }
        catch (Exception exception)
        {
            CopyCompleted?.Invoke(this, new ResultCopyEventArgs(exception));
            return;
        }
        if (_isSavedItemView) return;

        // Visual feedback
        CopyIcon.Glyph = "\uE8FB"; // Checkmark
        DispatcherQueue.TryEnqueue(async () =>
        {
            await Task.Delay(1500);
            CopyIcon.Glyph = "\uE8C8"; // Copy icon
        });
    }

    /// <summary>
    /// Renders raw HTML dictionary definition in the WebView2 control.
    /// Sets up virtual host mapping for loose files and MDD resource interception.
    /// </summary>
    private async Task RenderHtmlDefinitionAsync(string rawHtml, string serviceId)
    {
        var renderVersion = ++_dictWebViewRenderVersion;
        try
        {
            var hotspot = UiThreadHotspotDiagnostics.Measure("ServiceResultItem.RenderHtmlDefinitionAsync.Start");

            var dictWebView = EnsureDictionaryWebView();
            _dictWebViewRenderedRawHtml = rawHtml;
            _dictWebViewRenderedServiceId = serviceId;
            _dictWebViewRenderedTheme = GetEffectiveIconTheme();
            _dictWebViewRenderedFontScale = AppearanceService.FontScale;
            _dictWebViewRenderedHighContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
            _dictWebViewRenderedHtmlReady = false;
            dictWebView.Height = 1;
            dictWebView.Visibility = Visibility.Visible;
            DictWebViewHost.Visibility = Visibility.Visible;
            hotspot.Dispose();

            if (!_webViewInitialized)
            {
                await dictWebView.EnsureCoreWebView2Async();
                if (renderVersion != _dictWebViewRenderVersion || !ReferenceEquals(dictWebView, _dictWebView)) return;
                _webViewInitialized = true;

                dictWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                dictWebView.CoreWebView2.Settings.IsScriptEnabled = true;
                dictWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                dictWebView.CoreWebView2.Settings.IsWebMessageEnabled = true;

                // Register resource request filter for MDD resources
                dictWebView.CoreWebView2.AddWebResourceRequestedFilter("https://dictassets/*", CoreWebView2WebResourceContext.All);
                dictWebView.CoreWebView2.WebResourceRequested += OnWebResourceRequested;
                dictWebView.CoreWebView2.WebMessageReceived += OnDictWebViewWebMessageReceived;

                ConfigureWebViewContentDrag();
            }

            // Resolve the MDX service for resource lookups
            _currentMdxService = null;
            try
            {
                using var handle = TranslationManagerService.Instance.AcquireHandle();
                if (handle.Manager.Services.TryGetValue(serviceId, out var svc)
                    && svc is MdxDictionaryTranslationService mdxSvc)
                {
                    _currentMdxService = mdxSvc;

                    // Map dictionary directory for loose file access (images, CSS on disk)
                    if (!string.IsNullOrEmpty(mdxSvc.DictionaryDirectory) && Directory.Exists(mdxSvc.DictionaryDirectory))
                    {
                        dictWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                            "dictassets", mdxSvc.DictionaryDirectory,
                            CoreWebView2HostResourceAccessKind.Allow);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ServiceResultItem] Failed to resolve MDX service: {ex.Message}");
            }

            var bgColor = ResolveServiceChromeCssColor(
                "DictionaryHtmlBackgroundColor",
                "ResultViewBackgroundColor");
            var textColor = ResolveServiceChromeCssColor(
                "DictionaryHtmlTextColor",
                "QueryTextColor");
            var linkColor = ResolveServiceChromeCssColor(
                "DictionaryHtmlLinkColor",
                "BlueAccentColor");

            if (_dictWebViewRenderedHighContrast)
            {
                var colors = new Windows.UI.ViewManagement.UISettings();
                var background = colors.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
                var foreground = colors.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground);
                bgColor = $"#{background.R:X2}{background.G:X2}{background.B:X2}";
                textColor = linkColor = $"#{foreground.R:X2}{foreground.G:X2}{foreground.B:X2}";
            }
            // Rewrite relative resource paths to use virtual host
            var processedHtml = RewriteResourcePaths(rawHtml);

            var html = $$"""
                <!DOCTYPE html>
                <html>
                <head>
                <meta charset="utf-8">
                <style>
                    html {
                        margin: 0;
                        padding: 0;
                        max-width: 100%;
                        overflow-x: hidden;
                        overflow-y: hidden;
                        height: auto;
                    }
                    body {
                        margin: 4px 0;
                        padding: 0 8px 12px;
                        font-family: -apple-system, 'Segoe UI', sans-serif;
                        font-size: {{(14 * AppearanceService.FontScale).ToString(System.Globalization.CultureInfo.InvariantCulture)}}px;
                        line-height: 1.45;
                        color: {{textColor}};
                        background-color: {{bgColor}};
                        word-wrap: break-word;
                        overflow-wrap: break-word;
                        -webkit-font-smoothing: antialiased;
                        text-rendering: optimizeLegibility;
                        max-width: 100%;
                        overflow-x: hidden;
                        overflow-y: hidden;
                        max-height: none;
                        height: auto;
                    }
                    h1, h2, h3, h4, h5, h6 {
                        margin: 0 0 10px;
                        line-height: 1.2;
                    }
                    ol, ul {
                        margin: 8px 0 12px;
                        padding-left: 1.35em;
                    }
                    li {
                        margin: 4px 0;
                    }
                    [class*="phon"], [class*="pron"], [class*="ipa"] {
                        letter-spacing: 0.01em;
                        line-height: 1.35;
                    }
                    [class*="meaning"], [class*="def"], [class*="sense"], [class*="gloss"] {
                        line-height: 1.55;
                    }
                    img, svg, table { max-width: 100% !important; height: auto; }
                    pre { white-space: pre-wrap; overflow-wrap: anywhere; }
                    a { color: {{linkColor}}; }
                    [style*="overflow-y"],
                    [style*="overflow:"],
                    [style*="max-height"],
                    [class*="scroll"],
                    [class*="Scroll"],
                    [id*="scroll"],
                    [id*="Scroll"] {
                        overflow-y: visible !important;
                        max-height: none !important;
                        height: auto !important;
                    }
                </style>
                <script>
                    (() => {
                        let scheduled = false;
                        const reportSize = () => {
                            if (scheduled) return;
                            scheduled = true;
                            requestAnimationFrame(() => {
                                scheduled = false;
                                const body = document.body;
                                if (!body) return;
                                const height = Math.ceil(body.getBoundingClientRect().height + 8);
                                window.chrome?.webview?.postMessage({ type: 'dict-size', generation: {{renderVersion}}, height });
                            });
                        };
                        document.addEventListener('DOMContentLoaded', () => {
                            new ResizeObserver(reportSize).observe(document.body);
                            reportSize();
                            document.fonts?.ready.then(reportSize);
                        });
                        window.addEventListener('load', reportSize, true);
                        const findScrollableContainer = (start) => {
                            let node = start instanceof Element ? start : null;
                            while (node && node !== document.body) {
                                const style = window.getComputedStyle(node);
                                const overflowY = style.overflowY || style.overflow;
                                const canScroll =
                                    (overflowY === 'auto' || overflowY === 'scroll')
                                    && node.scrollHeight > node.clientHeight + 1;
                                if (canScroll) {
                                    return node;
                                }

                                node = node.parentElement;
                            }

                            return null;
                        };

                        window.addEventListener('wheel', event => {
                            const scrollable = findScrollableContainer(event.target);
                            if (!scrollable) {
                                window.chrome?.webview?.postMessage({
                                    type: 'dict-wheel-passthrough', generation: {{renderVersion}},
                                    deltaY: event.deltaY
                                });
                                event.preventDefault();
                                return;
                            }

                            const atTop = scrollable.scrollTop <= 0;
                            const atBottom = scrollable.scrollTop + scrollable.clientHeight >= scrollable.scrollHeight - 1;
                            if ((event.deltaY < 0 && atTop) || (event.deltaY > 0 && atBottom)) {
                                window.chrome?.webview?.postMessage({
                                    type: 'dict-wheel-boundary', generation: {{renderVersion}},
                                    deltaY: event.deltaY
                                });
                                event.preventDefault();
                            }
                        }, { passive: false, capture: true });
                    })();
                </script>
                </head>
                <body>{{processedHtml}}</body>
                </html>
                """;

            if (renderVersion != _dictWebViewRenderVersion || !ReferenceEquals(dictWebView, _dictWebView)) return;
            dictWebView.NavigateToString(html);
            _ = ResizeDictionaryWebViewAfterNavigationAsync(dictWebView, renderVersion);
        }
        catch (Exception ex)
        {
            if (renderVersion != _dictWebViewRenderVersion) return;
            RenderingStatusChanged?.Invoke(this, new ResultRenderingEventArgs(true));
            _dictWebViewRenderedRawHtml = null;
            _dictWebViewRenderedServiceId = null;
            _dictWebViewRenderedHtmlReady = false;
            Debug.WriteLine($"[ServiceResultItem] WebView2 rendering failed: {ex.Message}");
            if (_serviceResult?.Result != null)
            {
                ShowRawHtmlPlainTextFallback(_serviceResult.Result);
            }
        }
    }

    /// <summary>
    /// Rewrites relative resource paths in HTML to use the dictassets virtual host.
    /// Handles src="...", href="...", and url(...) patterns.
    /// </summary>
    private static string RewriteResourcePaths(string html)
    {
        // Rewrite src="..." and href="..." (skip absolute URLs and data: URIs)
        html = Regex.Replace(html, """((?:src|href)\s*=\s*["'])(?!https?://|data:|javascript:)([^"']+)(["'])""",
            "$1https://dictassets/$2$3", RegexOptions.IgnoreCase);

        // Rewrite url(...) in CSS (skip absolute URLs and data: URIs)
        html = Regex.Replace(html, """url\(\s*["']?(?!https?://|data:)([^"')]+)["']?\s*\)""",
            "url('https://dictassets/$1')", RegexOptions.IgnoreCase);

        return html;
    }

    /// <summary>
    /// Enable drag-from-WebView2 if the user opted in and the host runtime supports it.
    /// Falls back silently when either condition fails — copy buttons / context menu still work.
    /// </summary>
    private void ConfigureWebViewContentDrag()
    {
        try
        {
            if (!Services.SettingsService.Instance.WebView2DragEnabled)
            {
                System.Diagnostics.Debug.WriteLine("[ServiceResultItem] WebView2 drag disabled by user setting.");
                return;
            }
            if (!Services.WebView2RuntimeService.SupportsContentDrag)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[ServiceResultItem] WebView2 runtime {Services.WebView2RuntimeService.RuntimeVersion} " +
                    $"below drag minimum {Services.WebView2RuntimeService.DragSupportMinimumVersion}");
                return;
            }

            // Drag from WebView2 content is enabled by default in recent runtimes; the WinAppSDK
            // 2.x XAML control wires the OS drag through automatically.
            //
            // TODO(WinAppSDK 2.0.1): if a future SDK release exposes an explicit toggle (e.g.
            // CoreWebView2Settings.IsContentDragEnabled or a CoreWebView2.OnContentDragStarting
            // event), call it here and attach an Easydict source descriptor (From, SourceLanguage,
            // TargetLanguage, ServiceId) to the drag payload so downstream tools can identify the
            // origin.
            System.Diagnostics.Debug.WriteLine("[ServiceResultItem] WebView2 content drag enabled.");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ServiceResultItem] ConfigureWebViewContentDrag failed: {ex.Message}");
        }
    }

    private async void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var mdxService = _currentMdxService;
        if (mdxService == null)
            return;

        using var deferral = args.GetDeferral();
        try
        {
            var uri = new Uri(args.Request.Uri);
            var resourceKey = Uri.UnescapeDataString(uri.AbsolutePath);

            // MDD file opening, lookup and base64 decoding can be expensive. Keep it
            // off the WebView event thread while the deferral holds the request open.
            var bytes = await Task.Run(() => mdxService.LookupResource(resourceKey));
            if (bytes == null)
                return;

            var mimeType = GetMimeType(resourceKey);
            var stream = new InMemoryRandomAccessStream();
            using var writer = new DataWriter(stream);
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            writer.DetachStream();
            stream.Seek(0);

            args.Response = sender.Environment.CreateWebResourceResponse(
                stream, 200, "OK", $"Content-Type: {mimeType}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ServiceResultItem] MDD resource request failed: {ex.Message}");
        }
    }

    private async Task ResizeDictionaryWebViewAfterNavigationAsync(WebView2 sender, int renderVersion)
    {
        try
        {
            // Let the browser settle the CSS-first overflow normalization before
            // measuring content height for the host ScrollViewer.
            await Task.Delay(2000);
            if (_dictWebViewRenderedHtmlReady) return;

            if (renderVersion != _dictWebViewRenderVersion || !ReferenceEquals(sender, _dictWebView))
            {
                return;
            }

            var heightStr = await MeasureDictionaryHeightAsync(sender);
            if (renderVersion != _dictWebViewRenderVersion || !ReferenceEquals(sender, _dictWebView))
            {
                return;
            }

            if (int.TryParse(heightStr.Trim('"'), out var height) && height > 0)
            {
                var targetHeight = height + 8;
                if (Math.Abs(sender.Height - targetHeight) > 1)
                {
                    sender.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (renderVersion != _dictWebViewRenderVersion || !ReferenceEquals(sender, _dictWebView))
                        {
                            return;
                        }

                        ResultText.Visibility = Visibility.Collapsed;
                        sender.Visibility = Visibility.Visible;
                        _dictWebViewRenderedHtmlReady = true;
                        if (Math.Abs(sender.Height - targetHeight) > 1)
                        {
                            sender.Height = targetHeight;
                        }
                    });
                }

                return;
            }

            RenderingStatusChanged?.Invoke(this, new ResultRenderingEventArgs(true));
            Debug.WriteLine("[ServiceResultItem] WebView2 measured zero height; falling back to plain text");
            _dictWebViewRenderedHtmlReady = false;
            if (_serviceResult?.Result != null)
            {
                ShowRawHtmlPlainTextFallback(_serviceResult.Result);
            }
        }
        catch (Exception ex)
        {
            if (renderVersion != _dictWebViewRenderVersion || !ReferenceEquals(sender, _dictWebView)) return;
            RenderingStatusChanged?.Invoke(this, new ResultRenderingEventArgs(true));
            Debug.WriteLine($"[ServiceResultItem] Failed to size WebView2 after navigation: {ex.Message}");
            _dictWebViewRenderedHtmlReady = false;
            if (_serviceResult?.Result != null)
            {
                ShowRawHtmlPlainTextFallback(_serviceResult.Result);
            }
        }
    }

    private void OnDictWebViewWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var root = document.RootElement;
            if (_dictWebView is null
                || !root.TryGetProperty("generation", out var generation)
                || !generation.TryGetInt32(out var version) || version != _dictWebViewRenderVersion) return;
            if (root.TryGetProperty("type", out var messageType) && messageType.GetString() == "dict-size")
            {
                if (!root.TryGetProperty("height", out var size) || !size.TryGetDouble(out var height)
                    || !double.IsFinite(height) || height <= 0 || height > 1000000) return;
                if (Math.Abs(_dictWebView.Height - height) > 1) _dictWebView.Height = height;
                _dictWebView.Visibility = Visibility.Visible;
                DictWebViewHost.Visibility = Visibility.Visible;
                ResultText.Visibility = Visibility.Collapsed;
                var wasReady = _dictWebViewRenderedHtmlReady;
                _dictWebViewRenderedHtmlReady = true;
                if (!wasReady) RenderingStatusChanged?.Invoke(this, new ResultRenderingEventArgs(false));
                return;
            }
            if (!root.TryGetProperty("type", out var typeElement) ||
                (typeElement.GetString() is not "dict-wheel-boundary" and not "dict-wheel-passthrough") ||
                !root.TryGetProperty("deltaY", out var deltaElement))
            {
                return;
            }

            var deltaY = deltaElement.ValueKind switch
            {
                JsonValueKind.Number when deltaElement.TryGetDouble(out var value) => value,
                _ => 0
            };
            if (Math.Abs(deltaY) < double.Epsilon)
            {
                return;
            }

            var scrollStart = _dictWebView is not null
                ? (DependencyObject)_dictWebView
                : DictWebViewHost;
            var hostScrollViewer = ResultContentScrollViewer ?? FindAncestorScrollViewer(scrollStart);
            TryScrollViewerChain(hostScrollViewer, deltaY);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ServiceResultItem] Failed to relay WebView wheel boundary: {ex.Message}");
        }
    }

    private void OnResultContentScrollViewerPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer innerScrollViewer)
        {
            return;
        }

        var delta = e.GetCurrentPoint(innerScrollViewer).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        var atTop = innerScrollViewer.VerticalOffset <= 0;
        var atBottom = innerScrollViewer.VerticalOffset >= innerScrollViewer.ScrollableHeight;
        var shouldBubbleToOuter = (delta > 0 && atTop) || (delta < 0 && atBottom);
        if (!shouldBubbleToOuter)
        {
            return;
        }

        var offsetDelta = -delta;
        e.Handled = TryScrollViewerChain(FindAncestorScrollViewer(innerScrollViewer), offsetDelta);
    }

    private static async Task<string> MeasureDictionaryHeightAsync(WebView2 sender)
    {
        return await sender.CoreWebView2.ExecuteScriptAsync(
            """
            (() => {
                const root = document.documentElement;
                const body = document.body;
                if (!root || !body) {
                    return "0";
                }

                return Math.max(
                    body.scrollHeight,
                    body.offsetHeight,
                    root.scrollHeight,
                    root.offsetHeight
                ).toString();
            })()
            """);
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject? start)
    {
        var current = VisualTreeHelper.GetParent(start);
        while (current != null)
        {
            if (current is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private static bool TryScrollViewerChain(ScrollViewer? startScrollViewer, double offsetDelta)
    {
        if (startScrollViewer == null || Math.Abs(offsetDelta) < double.Epsilon)
        {
            return false;
        }

        var currentScrollViewer = startScrollViewer;
        while (currentScrollViewer != null)
        {
            var targetOffset = Math.Clamp(
                currentScrollViewer.VerticalOffset + offsetDelta,
                0,
                currentScrollViewer.ScrollableHeight);

            if (Math.Abs(targetOffset - currentScrollViewer.VerticalOffset) > 0.5)
            {
                currentScrollViewer.ChangeView(null, targetOffset, null, disableAnimation: true);
                return true;
            }

            currentScrollViewer = FindAncestorScrollViewer(currentScrollViewer);
        }

        return false;
    }

    private static string GetMimeType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".css" => "text/css",
            ".js" => "application/javascript",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".eot" => "application/vnd.ms-fontobject",
            ".htm" or ".html" => "text/html",
            _ => "application/octet-stream"
        };
    }
}
