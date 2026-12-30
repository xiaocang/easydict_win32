using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Easydict.TranslationService;
using Easydict.TranslationService.LocalModels;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.TextActions;
using Easydict.TranslationService.Services;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Services.TextActions;
using Easydict.WinUI.Services.SavedItems;
using Easydict.WinUI.Views.Controls;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;
using TranslationLanguage = Easydict.TranslationService.Models.Language;

namespace Easydict.WinUI.Views;

/// <summary>
/// Compact mini window for quick translations.
/// Features: always-on-top when pinned, auto-close on focus loss, compact UI.
/// </summary>
public sealed partial class MiniWindow : Window
{
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private LanguageDetectionService? _detectionService;
    private LanguageDetectionWarningPresenter? _detectionWarning;
    private LanguageDetectionWarningPresenter DetectionWarning =>
        _detectionWarning ??= new(LanguageDetectionWarningBar, RequestResize);
    // Owned by StartQueryAsync() - only that method creates and disposes via its finally block.
    // Other code may Cancel() but must NOT Dispose().
    private CancellationTokenSource? _currentQueryCts;
    // Owned by OnServiceQueryRequested() - only that method creates and disposes via its finally block.
    // Other code may Cancel() but must NOT Dispose().
    private CancellationTokenSource? _manualQueryCts;
    private Task? _currentQueryTask;
    private readonly SettingsService _settings = SettingsService.Instance;
    private readonly List<ServiceQueryResult> _serviceResults = new();
    private readonly List<IServiceResultView> _resultControls = new();
    private readonly TargetLanguageSelector _targetLanguageSelector;
    private TranslationLanguage _lastDetectedLanguage = TranslationLanguage.Auto;
    private readonly LatestPlaybackTaskObserver _sourcePlaybackObserver = new();
    private AppWindow? _appWindow;
    private OverlappedPresenter? _presenter;
    private bool _isPinned;
    private volatile bool _isClosing;
    private bool _isLoaded;
    private bool _isQuerying;
    private bool _suppressTargetLanguageSelectionChanged;
    private bool _suppressSourceLanguageSelectionChanged;
    private QueryMode _currentMode = QueryMode.Translation;
    private QuickQueryLanguageResolution? _lastQuickQueryResolution;
    private bool _showingGrammarFallbackNotice;
    private TitleBarDragRegionHelper? _titleBarHelper;
    private CompactWindowControlsView? _compactWindowControls;
    private WindowDragSession? _compactWindowDragSession;
    private bool _hasAutoPlayedCurrentQuery = false;
    private DateTime _lastShowTime = DateTime.MinValue;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _resizeThrottleTimer;
    private bool _resizePending;      // resize requested but not yet executed
    private bool _resizeThrottling;   // inside cooldown window
    private bool _isSourceTextExpanded = false;
    private int _inputFocusGeneration;
    private bool _inputFocusPending;
    private bool _inputFocusRetryQueued;
    private Stopwatch? _showStopwatch;
    private bool _awaitingShowActivation;
    private bool _hasLoggedInputFocus;
    private bool _isSavedItemsMenuOpen;

    // Frame-rate-coalesced streaming text applicator. See StreamingTextCoalescer for
    // the rationale; nutshell: multiple services pushing StreamingText updates every
    // 50ms saturate the dispatcher with measure-invalidating callbacks, stuttering
    // the mouse cursor on the window. Coalescing collapses N services into ≤1 UI
    // callback per frame.
    private StreamingTextCoalescer? _streamingCoalescer;

    private const int ResizeThrottleMs = 150;
    private const int InputFocusRetryDelayMs = 50;
    private const int InputFocusMaxAttempts = 10;
    private const double CompactWindowControlsIdleOpacity = 0.52;

    /// <summary>
    /// Maximum time to wait for in-flight query to complete during cleanup.
    /// </summary>
    private const int QueryShutdownTimeoutSeconds = 2;

    private bool _isSelectionCapturePending;
    private int _autoCloseGeneration;
    private readonly bool _isOnboardingPreview;
    private string? _onboardingPreviewSourceText;
    private string? _onboardingPreviewTranslatedText;
    internal event Action? SelectionCaptureInterrupted;

    internal void SetSelectionCapturePending(bool pending)
    {
        _isSelectionCapturePending = pending;
        _autoCloseGeneration++;
        SetBusyStatus(pending
            ? LocalizationService.Instance.GetString("StatusCapturingSelection")
            : null);
        if (!pending)
            ScheduleDelayedAutoClose();
    }

    /// <summary>
    /// Show a busy indicator for a step that runs before the query itself — capturing the
    /// selection, or recognizing text from a screenshot. Those steps used to run silently,
    /// so the window either was not there yet or sat blank while they worked (issue #216).
    /// Pass null to clear, or showSpinner: false to leave a message without the spinner.
    /// </summary>
    internal void SetBusyStatus(string? statusText, bool showSpinner = true)
    {
        if (_isClosing) return;

        StatusText.Text = statusText ?? string.Empty;

        var spinning = showSpinner && !string.IsNullOrEmpty(statusText);
        LoadingRing.IsActive = spinning;
        LoadingRing.Visibility = spinning ? Visibility.Visible : Visibility.Collapsed;
        TranslateIcon.Visibility = spinning ? Visibility.Collapsed : Visibility.Visible;
        MinimalThemeService.ApplyAccentIconForeground(TranslateIcon, LoadingRing);
    }

    private void InterruptSelectionCapture([System.Runtime.CompilerServices.CallerMemberName] string reason = "")
    {
        if (_isSelectionCapturePending)
        {
            CrashDiagnostics.Log($"[WindowShow] Mini: capture interrupted by {reason}");
            SelectionCaptureInterrupted?.Invoke();
        }
    }

    public MiniWindow() : this(isOnboardingPreview: false)
    {
    }

    internal MiniWindow(bool isOnboardingPreview)
    {
        _isOnboardingPreview = isOnboardingPreview;
        _targetLanguageSelector = new TargetLanguageSelector(_settings);
        this.InitializeComponent();
        if (_isOnboardingPreview)
        {
            if (Content is FrameworkElement previewRoot)
            {
                AutomationProperties.SetAutomationId(previewRoot, "OnboardingMiniPreview");
            }
            AutomationProperties.SetAutomationId(CloseButton, "OnboardingMiniPreviewClose");
            AutomationProperties.SetAutomationId(SourceTextCollapsed, "OnboardingMiniPreviewSource");
        }
        SavedItemsMoreButton.Flyout = CreateSavedItemsMenu();
        InitializeCompactWindowControls();

        // Construct the streaming coalescer on the UI dispatcher — its timer is
        // thread-affine. Built here (not lazily in the streaming loop) so the
        // background streaming tasks never touch DispatcherQueueTimer themselves.
        _streamingCoalescer = new StreamingTextCoalescer(DispatcherQueue);

        // Get AppWindow for window management
        var hWnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        // Mica gives the small floating window a Fluent-native look. Falls through
        // gracefully on hosts that don't support it (Win10 with no Mica, etc.).
        TryApplyMicaBackdrop();

        // Configure window appearance
        ConfigureWindow();

        // Initialize translation services
        if (!_isOnboardingPreview)
        {
            InitializeTranslationServices();
        }

        // Handle window events
        this.Activated += OnWindowActivated;
        this.Closed += OnWindowClosed;

        if (!_isOnboardingPreview)
        {
            SettingsService.Instance.HideEmptyServiceResultsChanged += OnHideEmptyServiceResultsChanged;
        }

        // Initialize service result controls
        if (!_isOnboardingPreview)
        {
            InitializeServiceResults();
        }

        // Subscribe to text changes for auto-resize
        // TextChanging is synchronous. A delayed TextChanged from programmatic
        // selection text must not cancel the next ShowAndActivate request.
        InputTextBox.TextChanging += (_, _) => CancelPendingInputFocus();
        InputTextBox.TextChanged += OnTextChanged;
        InputTextBox.GotFocus += (_, _) => LogInputFocusConfirmed();

        // Track when content is loaded for safe UI operations
        if (this.Content is FrameworkElement content)
        {
            if (!_isOnboardingPreview)
            {
                content.AddHandler(UIElement.PointerPressedEvent,
                    new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) =>
                    {
                        CancelPendingInputFocus();
                        InterruptSelectionCapture("PointerPressed");
                    }), true);
            }
            content.ActualThemeChanged += OnContentActualThemeChanged;
            content.Loaded += (s, e) =>
            {
                _isLoaded = true;
                // Apply localization first (populates combos), then settings (selects saved language)
                ApplyLocalization();
                ApplySettings();
                if (_isOnboardingPreview)
                {
                    ApplyOnboardingPreviewLanguageDirection();
                    ApplyOnboardingPreviewResult();
                    ApplyOnboardingPreviewInteractionPolicy();
                    ApplyOnboardingPreviewResultReadOnlyPolicy();
                    RequestResize();
                }
            };
        }

        // Set up title bar drag regions for unpackaged WinUI 3 apps
        if (_appWindow != null)
        {
            _titleBarHelper = new TitleBarDragRegionHelper(
                this,
                _appWindow,
                TitleBarRegion,
                new FrameworkElement[] { PinButton, OcrButton, TextActionsButton, SavedItemsMoreButton, CloseButton },
                "MiniWindow");
            _titleBarHelper.Initialize();
        }
    }

    private void OnContentActualThemeChanged(FrameworkElement sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
            ApplyTheme(MinimalThemeService.ToElementTheme(SettingsService.Instance.AppTheme), forceResourceRefresh: false));
    }

    /// <summary>
    /// Apply localization to all UI elements using LocalizationService.
    /// </summary>
    private void ApplyLocalization()
    {
        var loc = LocalizationService.Instance;

        // Window title - keep "Easydict" brand name, only localize "Mini"
        this.Title = $"Easydict ᵇᵉᵗᵃ {loc.GetString("QuickTranslate")}";

        // Populate language combos dynamically from user's selected languages
        _suppressSourceLanguageSelectionChanged = true;
        _suppressTargetLanguageSelectionChanged = true;
        try
        {
            LanguageComboHelper.PopulateSourceCombo(SourceLangCombo, loc);
            LanguageComboHelper.PopulateTargetCombo(TargetLangCombo, loc);
        }
        finally
        {
            _suppressSourceLanguageSelectionChanged = false;
            _suppressTargetLanguageSelectionChanged = false;
        }

        // Placeholders
        InputTextBox.PlaceholderText = loc.GetString("InputPlaceholder");

        // Tooltips
        ToolTipService.SetToolTip(PinButton, loc.GetString("PinWindowTooltip"));
        ToolTipService.SetToolTip(OcrButton, loc.GetString("OcrButtonTooltip"));
        ToolTipService.SetToolTip(TextActionsButton, loc.GetStringOrDefault("TextActionsButtonTooltip", "Text actions"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TextActionsButton, loc.GetStringOrDefault("TextActionsButtonTooltip", "Text actions"));
        ToolTipService.SetToolTip(CloseButton, loc.GetString("Close"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PinButton, loc.GetString("PinWindowTooltip"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(OcrButton, loc.GetString("OcrButtonTooltip"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloseButton, loc.GetString("Close"));
        if (_compactWindowControls is { } compactControls)
        {
            ToolTipService.SetToolTip(compactControls.CloseButton, loc.GetString("Close"));
            ToolTipService.SetToolTip(compactControls.DragIsland, loc.GetStringOrDefault("DragWindowTooltip", "Drag window"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(compactControls.CloseButton, loc.GetString("Close"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                compactControls.DragIsland,
                loc.GetStringOrDefault("DragWindowTooltip", "Drag window"));
        }
        ToolTipService.SetToolTip(SourceLangCombo, loc.GetString("SourceLanguageTooltip"));
        ToolTipService.SetToolTip(SwapButton, loc.GetString("SwapLanguagesTooltip"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SwapButton, loc.GetString("SwapLanguagesTooltip"));
        var sourcePlayTooltip = loc.GetString("PlaySourceTextTooltip");
        ToolTipService.SetToolTip(SourcePlayButton, sourcePlayTooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            SourcePlayButton,
            sourcePlayTooltip);
        ToolTipService.SetToolTip(TargetLangCombo, loc.GetString("TargetLanguageTooltip"));
        ToolTipService.SetToolTip(TranslateButton, loc.GetString("TranslateTooltip"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TranslateButton, loc.GetString("TranslateTooltip"));
    }

    private void InitializeCompactWindowControls()
    {
        if (WindowSurface.Child is not Grid surfaceGrid)
        {
            return;
        }

        _compactWindowControls = new CompactWindowControlsView(showMore: true);
        surfaceGrid.Children.Add(_compactWindowControls.Root);
        _compactWindowControls.Root.PointerEntered += OnCompactWindowControlsPointerEntered;
        _compactWindowControls.Root.PointerExited += OnCompactWindowControlsPointerExited;
        _compactWindowControls.DragIsland.PointerPressed += OnCompactDragIslandPointerPressed;
        _compactWindowControls.DragIsland.PointerMoved += OnCompactDragIslandPointerMoved;
        _compactWindowControls.DragIsland.PointerReleased += OnCompactDragIslandPointerReleased;
        _compactWindowControls.DragIsland.PointerCanceled += OnCompactDragIslandPointerCanceled;
        _compactWindowControls.DragIsland.PointerCaptureLost += OnCompactDragIslandPointerCaptureLost;
        _compactWindowControls.CloseButton.Click += OnCompactCloseClicked;
        _compactWindowControls.MoreButton.Flyout = CreateSavedItemsMenu();
        _compactWindowControls.RefreshTheme(Content as FrameworkElement);
    }

    /// <summary>
    /// Apply a Mica system backdrop. Mica respects ElementTheme automatically and is
    /// supported on Windows 11 (Win10 and unsupported configurations silently keep
    /// the solid theme background).
    /// </summary>
    private void TryApplyMicaBackdrop()
    {
        try
        {
            this.SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        }
        catch (System.Exception ex)
        {
            Debug.WriteLine($"[MiniWindow] Mica backdrop unavailable: {ex.Message}");
        }
    }

    /// <summary>
    /// Configure window to be compact with no title bar buttons.
    /// </summary>
    private void ConfigureWindow()
    {
        if (_appWindow == null) return;

        // Set window icon
        WindowIconService.SetWindowIcon(_appWindow);

        // Get presenter for window behavior control
        _presenter = _appWindow.Presenter as OverlappedPresenter;
        if (_presenter != null)
        {
            _presenter.IsMinimizable = false;
            _presenter.IsMaximizable = false;
            _presenter.IsResizable = true;  // Allow resize for auto-height
            _presenter.SetBorderAndTitleBar(true, false); // Border yes, title bar no
        }

        // Extend content into title bar for custom drag area
        _appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;

        // Note: SetTitleBar() doesn't work reliably in unpackaged WinUI 3 apps.
        // We use InputNonClientPointerSource.SetRegionRects() instead to define
        // passthrough regions for interactive controls. The rest becomes draggable.

        // Set window size
        var scale = DpiHelper.GetScaleFactorForWindow(WindowNative.GetWindowHandle(this));
        var widthPx = DpiHelper.DipsToPhysicalPixels(_settings.MiniWindowWidthDips, scale);
        var heightPx = DpiHelper.DipsToPhysicalPixels(_settings.MiniWindowHeightDips, scale);
        _appWindow.Resize(new SizeInt32((int)widthPx, (int)heightPx));

        // Position window
        PositionWindow();

        // Apply pinned state
        _isPinned = _settings.MiniWindowIsPinned;
        UpdatePinState();

        // Apply quick-action button visibility from settings
        ApplyButtonVisibility();
        ApplyCompactChromeLayout();
    }

    /// <summary>
    /// Position window based on saved position or top-right corner of current screen.
    /// </summary>
    private void PositionWindow()
    {
        if (_appWindow == null) return;

        var hWnd = WindowNative.GetWindowHandle(this);
        var scale = DpiHelper.GetScaleFactorForWindow(hWnd);

        // Try saved position first; fall through to the default if it's off-screen
        // (e.g. saved on a now-disconnected external monitor — issue #148).
        // Use the explicit "saved" flag rather than `> 0` so monitors with negative
        // virtual-screen coordinates (placed left/above primary) still restore.
        if (_settings.MiniWindowPositionSaved)
        {
            var savedX = (int)DpiHelper.DipsToPhysicalPixels(_settings.MiniWindowXDips, scale);
            var savedY = (int)DpiHelper.DipsToPhysicalPixels(_settings.MiniWindowYDips, scale);
            if (WindowPositionHelper.TryGetVisiblePosition(
                    new PointInt32(savedX, savedY), _appWindow.Size, out var safe))
            {
                _appWindow.Move(safe);
                return;
            }
        }

        // Default: top-right corner of the display where the cursor lives
        var gotCursorPos = GetCursorPos(out var cursorPos);

        // Use cursor position when available; otherwise fall back to display containing current window
        var displayArea = gotCursorPos
            ? DisplayArea.GetFromPoint(
                new PointInt32(cursorPos.X, cursorPos.Y),
                DisplayAreaFallback.Primary)
            : DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);

        if (displayArea != null)
        {
            var workArea = displayArea.WorkArea;
            var windowSize = _appWindow.Size;

            // Use DIP-aware margin (20 DIPs) for consistent appearance across DPI settings
            const int marginDips = 20;
            var margin = (int)DpiHelper.DipsToPhysicalPixels(marginDips, scale);

            var x = workArea.X + workArea.Width - windowSize.Width - margin;
            var y = workArea.Y + margin;

            // Clamp to keep window within display work area
            x = Math.Max(workArea.X, Math.Min(x, workArea.X + workArea.Width - windowSize.Width));
            y = Math.Max(workArea.Y, Math.Min(y, workArea.Y + workArea.Height - windowSize.Height));

            _appWindow.Move(new PointInt32(x, y));
        }
    }

    /// <summary>
    /// Save current window position to settings.
    /// </summary>
    private void SaveWindowPosition()
    {
        if (_isOnboardingPreview || _appWindow == null) return;

        var hWnd = WindowNative.GetWindowHandle(this);
        var scale = DpiHelper.GetScaleFactorForWindow(hWnd);
        var position = _appWindow.Position;

        _settings.MiniWindowXDips = DpiHelper.PhysicalPixelsToDips(position.X, scale);
        _settings.MiniWindowYDips = DpiHelper.PhysicalPixelsToDips(position.Y, scale);
        _settings.MiniWindowPositionSaved = true;
        _settings.MiniWindowIsPinned = _isPinned;
        _settings.Save();
    }

    private void ApplySettings()
    {
        // Apply target language from settings (using FirstLanguage)
        var targetLang = LanguageExtensions.FromCode(_settings.FirstLanguage);

        _suppressTargetLanguageSelectionChanged = true;
        try
        {
            var targetIndex = LanguageComboHelper.FindLanguageIndex(TargetLangCombo, targetLang);
            if (targetIndex >= 0)
            {
                TargetLangCombo.SelectedIndex = targetIndex;
            }
            _targetLanguageSelector.Reset();
        }
        finally
        {
            _suppressTargetLanguageSelectionChanged = false;
        }
    }

    private void InitializeTranslationServices()
    {
        try
        {
            _detectionService = new LanguageDetectionService(_settings);
            StatusText.Text = LocalizationService.Instance.GetString("StatusReady");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MiniWindow] Init error: {ex.Message}");
            StatusText.Text = LocalizationService.Instance.GetString("StatusError");
        }
    }

    /// <summary>
    /// Initialize service result controls based on enabled services.
    /// </summary>
    private void InitializeServiceResults()
    {
        ReleaseServiceResultControls();

        // Get enabled services and EnabledQuery settings from settings
        var enabledServices = _settings.MiniWindowEnabledServices;
        var enabledQuerySettings = _settings.MiniWindowServiceEnabledQuery;

        // Get display names from TranslationManager (single source of truth)
        var manager = TranslationManagerService.Instance.Manager;
        var grammarSourceLanguage = _lastQuickQueryResolution?.EffectiveSourceLanguage
            ?? TranslationLanguage.Auto;

        foreach (var serviceId in enabledServices)
        {
            if (!ServiceResultAvailability.IsAvailableInBuild(serviceId, _settings.AiServiceProfiles))
            {
                continue;
            }

            // Use service-provided DisplayName, fallback to serviceId if not found
            var displayName = manager.Services.TryGetValue(serviceId, out var service)
                ? service.DisplayName
                : serviceId;

            var isGrammarCapable = service is not null
                && GrammarCorrectionServiceAvailability.IsAvailable(service, grammarSourceLanguage);

            // Get EnabledQuery setting (default true if not found)
            var enabledQuery = ServiceQuerySelection.IsEnabled(
                serviceId, ServiceOriginHelper.Resolve(service, serviceId), enabledQuerySettings);

            var result = new ServiceQueryResult
            {
                ServiceId = serviceId,
                ServiceDisplayName = displayName,
                EnabledQuery = enabledQuery,
                IsExpanded = enabledQuery, // Manual-query services start collapsed
                CurrentMode = _currentMode,
                IsGrammarCapable = isGrammarCapable,
                Origin = ServiceOriginHelper.Resolve(service, serviceId),
            };

            _serviceResults.Add(result);
            ServiceResultViewHost.Add(
                result,
                _resultControls,
                ResultsPanel,
                OnServiceCollapseToggled,
                OnServiceQueryRequested,
                Content as FrameworkElement,
                OnFoundryLocalStartRequested);
        }

        ReorderResultsPanel();
    }

    internal void ShowOnboardingPreview(string sourceText, string translatedText)
    {
        if (!_isOnboardingPreview)
        {
            throw new InvalidOperationException("This MiniWindow was not created for onboarding preview.");
        }

        _onboardingPreviewSourceText = sourceText ?? string.Empty;
        _onboardingPreviewTranslatedText = translatedText ?? string.Empty;
        if (_isLoaded)
        {
            ApplyOnboardingPreviewLanguageDirection();
            ApplyOnboardingPreviewResult();
        }

        InterruptSelectionCapture();
        _autoCloseGeneration++;
        _isClosing = false;
        _lastShowTime = DateTime.UtcNow;
        _appWindow?.Show(false);
        SetSourceTextState(expanded: false, focusInput: false);
        ApplyOnboardingPreviewInteractionPolicy();
        ApplyOnboardingPreviewResultReadOnlyPolicy();
        if (_isLoaded)
        {
            RequestResize();
        }
    }

    private void ApplyOnboardingPreviewResult()
    {
        if (!_isOnboardingPreview || _onboardingPreviewSourceText is null || _onboardingPreviewTranslatedText is null)
        {
            return;
        }

        InputTextBox.Text = _onboardingPreviewSourceText;
        StatusText.Text = string.Empty;
        ReleaseServiceResultControls();

        var displayName = LocalizationService.Instance.GetStringOrDefault(
            "OnboardingDemoOfflineLabel",
            "Offline example");
        var result = new ServiceQueryResult
        {
            ServiceId = "onboarding-preview",
            ServiceDisplayName = displayName,
            EnabledQuery = true,
            IsExpanded = true,
            CurrentMode = QueryMode.Translation,
            Result = new TranslationResult
            {
                OriginalText = _onboardingPreviewSourceText,
                TranslatedText = _onboardingPreviewTranslatedText,
                DetectedLanguage = TranslationLanguage.English,
                TargetLanguage = TranslationLanguage.SimplifiedChinese,
                ServiceName = displayName,
            },
        };

        _serviceResults.Add(result);
        ServiceResultViewHost.Add(
            result,
            _resultControls,
            ResultsPanel,
            OnServiceCollapseToggled,
            OnServiceQueryRequested,
            Content as FrameworkElement,
            OnFoundryLocalStartRequested);
        ApplyOnboardingPreviewResultReadOnlyPolicy();
    }

    private void ApplyOnboardingPreviewLanguageDirection()
    {
        if (!_isOnboardingPreview || !_isLoaded)
        {
            return;
        }

        EnsureOnboardingPreviewLanguageItem(SourceLangCombo, TranslationLanguage.English);
        EnsureOnboardingPreviewLanguageItem(TargetLangCombo, TranslationLanguage.SimplifiedChinese);

        var sourceIndex = LanguageComboHelper.FindLanguageIndex(SourceLangCombo, TranslationLanguage.English);
        var targetIndex = LanguageComboHelper.FindLanguageIndex(TargetLangCombo, TranslationLanguage.SimplifiedChinese);
        if (sourceIndex < 0 || targetIndex < 0)
        {
            return;
        }

        _suppressSourceLanguageSelectionChanged = true;
        _suppressTargetLanguageSelectionChanged = true;
        try
        {
            SourceLangCombo.SelectedIndex = sourceIndex;
            TargetLangCombo.SelectedIndex = targetIndex;
        }
        finally
        {
            _suppressSourceLanguageSelectionChanged = false;
            _suppressTargetLanguageSelectionChanged = false;
        }
    }

    private static void EnsureOnboardingPreviewLanguageItem(
        ComboBox combo,
        TranslationLanguage language)
    {
        if (LanguageComboHelper.FindLanguageIndex(combo, language) >= 0)
        {
            return;
        }

        var languageInfo = LanguageComboHelper.AllLanguages.First(entry => entry.Language == language);
        combo.Items.Add(new ComboBoxItem
        {
            Content = LocalizationService.Instance.GetString(languageInfo.LocalizationKey),
            Tag = languageInfo.Tag,
        });
    }

    private void ApplyOnboardingPreviewInteractionPolicy()
    {
        if (!_isOnboardingPreview)
        {
            return;
        }

        InputTextBox.IsReadOnly = true;
        InputTextBox.IsTabStop = false;
        InputTextBox.IsHitTestVisible = false;
        SourceTextContainer.IsHitTestVisible = false;
        SourceLangCombo.IsEnabled = false;
        TargetLangCombo.IsEnabled = false;
        SwapButton.IsEnabled = false;
        TranslateButton.IsEnabled = false;
        OcrButton.IsEnabled = false;
        PinButton.IsEnabled = false;
        TextActionsButton.IsEnabled = false;
        SavedItemsMoreButton.IsEnabled = false;
        SourcePlayButton.IsEnabled = false;
        if (_compactWindowControls is not null)
        {
            _compactWindowControls.MoreButton.IsEnabled = false;
        }
    }

    private void ApplyOnboardingPreviewResultReadOnlyPolicy()
    {
        if (!_isOnboardingPreview)
        {
            return;
        }

        foreach (var resultControl in _resultControls)
        {
            resultControl.Element.IsHitTestVisible = false;
            if (_isLoaded)
            {
                DisableTabStops(resultControl.Element);
            }
        }
    }

    private static void DisableTabStops(DependencyObject element)
    {
        if (element is Microsoft.UI.Xaml.Controls.Control control)
        {
            control.IsTabStop = false;
        }

        var childCount = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element);
        for (var i = 0; i < childCount; i++)
        {
            DisableTabStops(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, i));
        }
    }

    private bool HasEnabledGrammarCorrectionService(TranslationLanguage sourceLanguage, string? focusedServiceId = null)
    {
        var manager = TranslationManagerService.Instance.Manager;
        if (focusedServiceId is not null)
        {
            return manager.Services.TryGetValue(focusedServiceId, out var focusedService)
                && GrammarCorrectionServiceAvailability.IsAvailable(focusedService, sourceLanguage);
        }

        return _settings.MiniWindowEnabledServices.Any(serviceId =>
            manager.Services.TryGetValue(serviceId, out var service)
            && GrammarCorrectionServiceAvailability.IsAvailable(service, sourceLanguage));
    }

    private AutomaticTranslationRouter? CreateAutomaticTranslationRouter(
        string text, LanguageDetectionService detectionService, CancellationToken ct)
    {
        if (GetSourceLanguage() != TranslationLanguage.Auto || GetTargetLanguage() != TranslationLanguage.Auto
            || detectionService.TryDetectLocally(text) is not null)
            return null;

        return new AutomaticTranslationRouter(
            new AutomaticLanguageDirection(
                LanguageExtensions.FromCode(_settings.FirstLanguage),
                LanguageExtensions.FromCode(_settings.SecondLanguage)),
            async () =>
            {
                var detected = await DetectionWarning.DetectAsync(detectionService, text, ct);
                ct.ThrowIfCancellationRequested();
                if (!_isClosing)
                {
                    _lastDetectedLanguage = detected;
                    UpdateDetectedLanguageDisplay(detected);
                }
                return detected;
            },
            _targetLanguageSelector.ResolveAutoTargetLanguage);
    }

    private QuickQueryLanguageResolution ResolveQuickQueryLanguage(
        TranslationLanguage effectiveSource,
        bool grammarCorrectionAvailable)
    {
        return _targetLanguageSelector.ResolveQueryLanguage(
            GetSourceLanguage(),
            GetTargetLanguage(),
            effectiveSource,
            grammarCorrectionAvailable);
    }

    private void ApplyQuickQueryResolution(
        QuickQueryLanguageResolution resolution,
        bool reinitializeServiceResults)
    {
        var previousMode = _currentMode;
        _lastQuickQueryResolution = resolution;
        _currentMode = resolution.EffectiveMode;
        _showingGrammarFallbackNotice = resolution.GrammarCorrectionFallback;

        var loc = LocalizationService.Instance;
        InputTextBox.PlaceholderText = _currentMode == QueryMode.GrammarCorrection
            ? loc.GetString("InputPlaceholder_Grammar")
            : loc.GetString("InputPlaceholder");
        var translateTooltip = _currentMode == QueryMode.GrammarCorrection
            ? loc.GetString("TranslateButton_Grammar_Tooltip")
            : loc.GetString("TranslateTooltip");
        ToolTipService.SetToolTip(TranslateButton, translateTooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TranslateButton, translateTooltip);

        if (reinitializeServiceResults && previousMode != _currentMode)
        {
            InitializeServiceResults();
        }
        else
        {
            foreach (var serviceResult in _serviceResults)
            {
                serviceResult.CurrentMode = _currentMode;
            }
        }

        UpdateQuickQueryModeStatus(resolution);
    }

    private void UpdateQuickQueryModeStatus(QuickQueryLanguageResolution resolution)
    {
        if (!_isLoaded || MinimalThemeService.IsActive)
        {
            DetectedLangText.Text = "";
            DetectedLangText.Visibility = Visibility.Collapsed;
            return;
        }

        var loc = LocalizationService.Instance;
        if (resolution.GrammarCorrectionFallback)
        {
            DetectedLangText.Text = loc.GetStringOrDefault(
                "GrammarCorrectionFallbackNotice",
                "No grammar-capable AI service is enabled, so this query fell back to translation. Enable an AI service that supports grammar correction to show correction details when source and target are the same.");
            DetectedLangText.Visibility = Visibility.Visible;
            RequestResize();
            return;
        }

        if (resolution.EffectiveMode == QueryMode.GrammarCorrection)
        {
            DetectedLangText.Text = loc.GetStringOrDefault(
                "GrammarCorrectionActiveNotice",
                "Grammar check mode: AI correction services will run. Choose a different target language to translate.");
            DetectedLangText.Visibility = Visibility.Visible;
            RequestResize();
            return;
        }

        _showingGrammarFallbackNotice = false;
        UpdateDetectedLanguageDisplay(resolution.EffectiveSourceLanguage);
    }

    private void RefreshQuickQueryModePreview()
    {
        var selectedSource = GetSourceLanguage();
        var effectiveSource = selectedSource != TranslationLanguage.Auto
            ? selectedSource
            : _lastDetectedLanguage;

        if (effectiveSource == TranslationLanguage.Auto)
        {
            if (!_showingGrammarFallbackNotice)
            {
                UpdateDetectedLanguageDisplay(effectiveSource);
            }
            return;
        }

        var resolution = ResolveQuickQueryLanguage(
            effectiveSource,
            HasEnabledGrammarCorrectionService(effectiveSource));
        ApplyQuickQueryResolution(resolution, reinitializeServiceResults: true);
    }

    private void RebuildServiceResultControlsForCurrentTheme()
    {
        if (_serviceResults.Count == 0)
        {
            return;
        }

        ServiceResultViewHost.RebuildForCurrentTheme(
            _serviceResults,
            _resultControls,
            ResultsPanel,
            OnServiceCollapseToggled,
            OnServiceQueryRequested,
            Content as FrameworkElement,
            OnFoundryLocalStartRequested);

        ApplyOnboardingPreviewResultReadOnlyPolicy();
        ReorderResultsPanel();
        RequestResize();
    }

    private void ReleaseServiceResultControls(bool clearResults = true)
    {
        ServiceResultViewHost.Release(
            _resultControls,
            ResultsPanel,
            OnServiceCollapseToggled,
            OnServiceQueryRequested,
            OnFoundryLocalStartRequested);

        if (clearResults)
        {
            _serviceResults.Clear();
        }
    }

    /// <summary>
    /// Handle collapse/expand toggle from a service result item.
    /// </summary>
    private void OnServiceCollapseToggled(object? sender, ServiceQueryResult result)
    {
        // Trigger window resize when collapse state changes
        RequestResize();
    }

    /// <summary>
    /// Handle query request from a manual-query service that user clicked to expand.
    /// </summary>
    private async void OnServiceQueryRequested(object? sender, ServiceQueryResult serviceResult)
    {
        await OnServiceQueryRequestedAsync(sender, serviceResult);
    }

    private async Task OnServiceQueryRequestedAsync(object? sender, ServiceQueryResult serviceResult)
    {
        if (_isOnboardingPreview || _isClosing || _detectionService is null)
        {
            return;
        }

        var inputText = InputTextBox.Text?.Trim();
        if (string.IsNullOrEmpty(inputText))
        {
            return;
        }

        // Create new CTS, cancel any previous manual query
        // Don't dispose oldCts - let the owning invocation's finally block dispose it
        var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _manualQueryCts, cts);
        try { oldCts?.Cancel(); } catch (ObjectDisposedException) { }

        try
        {
            var ct = cts.Token;

            var phiSilicaPromptResult = await PhiSilicaModelPreparationPromptService.PromptAndPrepareIfNeededAsync(
                [serviceResult],
                _settings,
                (Content as FrameworkElement)?.XamlRoot,
                async dialog => await dialog.ShowAsync(),
                ct);
            ct.ThrowIfCancellationRequested();
            if (phiSilicaPromptResult == PhiSilicaModelPreparationPromptResult.Disabled)
            {
                InitializeServiceResults();
                return;
            }

            if (PhiSilicaModelPreparationPromptService.ShouldSkipServiceForCurrentQuery(serviceResult, phiSilicaPromptResult))
            {
                return;
            }

            // Mark as loading and queried
            serviceResult.IsLoading = true;
            serviceResult.MarkQueried();

            // Detect language (use cached if available from recent query)
            // Run detection on thread pool to avoid blocking UI thread
            var queryDiagnostics = new TranslationDiagnostics();
            using var queryDiagnosticCancellation = ct.Register(() => queryDiagnostics.Complete(TranslationDiagnosticStatus.Cancelled));
            using var queryPreparation = queryDiagnostics.Measure(TranslationDiagnosticStage.QueryPreparation);
            if (TranslationManagerService.Instance.Manager.IsStreamingService(serviceResult.ServiceId))
                serviceResult.Diagnostics = queryDiagnostics;
            var automaticRouter = CreateAutomaticTranslationRouter(inputText, _detectionService, ct);
            queryPreparation.Dispose();
            TranslationLanguage detectedLanguage;
            using (queryDiagnostics.Measure(TranslationDiagnosticStage.LanguageDetection))
            {
                detectedLanguage = _lastDetectedLanguage != TranslationLanguage.Auto
                    ? _lastDetectedLanguage
                    : GetSourceLanguage() != TranslationLanguage.Auto ? GetSourceLanguage()
                    : GetTargetLanguage() == TranslationLanguage.Auto
                        ? _detectionService.TryDetectLocally(inputText) ?? TranslationLanguage.Auto
                        : await DetectionWarning.DetectAsync(_detectionService, inputText, ct);
            }
            _lastDetectedLanguage = detectedLanguage;
            QuickQueryLanguageResolution resolution;
            using (queryDiagnostics.Measure(TranslationDiagnosticStage.UiPreparation))
            {
                resolution = ResolveQuickQueryLanguage(
                    detectedLanguage,
                    HasEnabledGrammarCorrectionService(detectedLanguage));
                serviceResult.CurrentMode = resolution.EffectiveMode;
            }

            // Grammar mode: route to grammar correction for capable services only.
            // Non-grammar-capable services fall through to normal translation below.
            if (resolution.EffectiveMode == QueryMode.GrammarCorrection
                && serviceResult.IsGrammarCapable)
            {
                queryPreparation.Dispose();
                var grammarRequest = new GrammarCorrectionRequest
                {
                    Text = inputText,
                    Language = detectedLanguage,
                    IncludeExplanations = _settings.GrammarIncludeExplanations,
                };
                await ExecuteGrammarCorrectionForServiceAsync(serviceResult, grammarRequest, ct);
                return;
            }

            // Get target language
            var targetLanguage = resolution.EffectiveTargetLanguage;
            if (targetLanguage == TranslationLanguage.Auto)
            {
                serviceResult.IsLoading = false;
                serviceResult.ClearQueried();
                return;
            }

            // Create request
            queryPreparation.Dispose();
            var request = new TranslationRequest
            {
                Text = inputText,
                FromLanguage = detectedLanguage,
                ToLanguage = targetLanguage,
                Diagnostics = queryDiagnostics
            };

            // Execute translation
            using var handle = TranslationManagerService.Instance.AcquireHandle();
            var manager = handle.Manager;
            if (automaticRouter is not null)
            {
                request = await automaticRouter.CreateRequestAsync(manager.Services[serviceResult.ServiceId], request, ct);
                detectedLanguage = request.FromLanguage;
                targetLanguage = request.ToLanguage;
            }

            if (manager.IsStreamingService(serviceResult.ServiceId))
            {
                await ExecuteStreamingTranslationForServiceAsync(
                    manager, serviceResult, request, detectedLanguage, targetLanguage, ct);
            }
            else
            {
                // Run on thread pool to avoid blocking UI thread
                var result = await Task.Run(
                    () => manager.TranslateAsync(request, ct, serviceResult.ServiceId));
                serviceResult.Result = result;
                serviceResult.IsLoading = false;
                serviceResult.ApplyAutoCollapseLogic();
                UpdatePhoneticDeduplication();
                ReorderResultsPanel();
                RequestResize();
            }
        }
        catch (OperationCanceledException)
        {
            serviceResult.IsLoading = false;
            serviceResult.IsStreaming = false;
            serviceResult.ClearQueried(); // Allow retry after cancellation
        }
        catch (TranslationException ex)
        {
            serviceResult.Error = ex;
            serviceResult.IsLoading = false;
            serviceResult.IsStreaming = false;
            serviceResult.ApplyAutoCollapseLogic();
            RequestResize();
        }
        catch (Exception ex)
        {
            serviceResult.Error = new TranslationException(ex.Message)
            {
                ErrorCode = TranslationErrorCode.Unknown,
                ServiceId = serviceResult.ServiceId
            };
            serviceResult.IsLoading = false;
            serviceResult.IsStreaming = false;
            serviceResult.ApplyAutoCollapseLogic();
            RequestResize();
        }
        finally
        {
            Interlocked.CompareExchange(ref _manualQueryCts, null, cts);
            cts.Dispose();
        }
    }

    private async void OnFoundryLocalStartRequested(object? sender, ServiceQueryResult serviceResult)
    {
        await FoundryLocalRecoveryCoordinator.StartAndRetryAsync(
            serviceResult,
            ct => TranslationManagerService.Instance.PrepareFoundryLocalAsync(ct),
            (_, ct) => OnServiceQueryRequestedAsync(sender, serviceResult),
            _ => RequestResize(),
            isAborted: () => _isClosing);
    }

    /// <summary>
    /// Handle window activation changes for auto-close behavior.
    /// </summary>
    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            InterruptSelectionCapture();
            _awaitingShowActivation = false;
            if (_showStopwatch is not null)
                CrashDiagnostics.Log($"[WindowShow] Mini: activation event={_showStopwatch.ElapsedMilliseconds}ms, state={args.WindowActivationState}");
            Debug.WriteLine($"[MiniWindow] Activated: state={args.WindowActivationState}, loaded={_isLoaded}");
            if (!_isOnboardingPreview)
            {
                QueueInputFocusAndSelectAll();
            }
            return;
        }

        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            if (_isOnboardingPreview) return;
            if (_isSelectionCapturePending) return;
            // Grace period: don't auto-close within 500ms of showing
            // This prevents a race condition where the window is hidden immediately
            // after being shown due to Windows returning focus to the previous app
            var timeSinceShow = DateTime.UtcNow - _lastShowTime;
            if (timeSinceShow.TotalMilliseconds < 500)
            {
                // Schedule a delayed check to handle the case where focus doesn't return
                ScheduleDelayedAutoClose();
                return;
            }

            CancelPendingInputFocus();
            // Window lost focus
            if (!_isPinned && _settings.MiniWindowAutoClose && !_isClosing)
            {
                // Auto-close when not pinned
                HideWindow();
            }
        }
    }

    /// <summary>
    /// Schedule a delayed auto-close check for when the grace period expires.
    /// </summary>
    private void ScheduleDelayedAutoClose()
    {
        var generation = _autoCloseGeneration;
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                // Wait for the remainder of the grace period
                var timeSinceShow = DateTime.UtcNow - _lastShowTime;
                var remainingMs = 500 - timeSinceShow.TotalMilliseconds;
                if (remainingMs > 0)
                {
                    await Task.Delay((int)remainingMs);
                }

                if (generation != _autoCloseGeneration) return;

                // Check if window is still deactivated and should auto-close
                if (!_isSelectionCapturePending && !_isPinned && _settings.MiniWindowAutoClose && !_isClosing && _appWindow?.IsVisible == true)
                {
                    // Only hide if we're still not the foreground window
                    var hWnd = WindowNative.GetWindowHandle(this);
                    if (GetForegroundWindow() != hWnd)
                    {
                        HideWindow();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MiniWindow: ScheduleDelayedAutoClose error: {ex.Message}");
            }
        });
    }

    private async void OnWindowClosed(object sender, WindowEventArgs args)
    {
        CancelPendingInputFocus();
        InterruptSelectionCapture();
        try
        {
            SettingsService.Instance.HideEmptyServiceResultsChanged -= OnHideEmptyServiceResultsChanged;
            if (Content is FrameworkElement content)
            {
                content.ActualThemeChanged -= OnContentActualThemeChanged;
            }

            _isClosing = true;

            // A preview must not stop audio owned by another window.
            if (!_isOnboardingPreview)
            {
                TextToSpeechService.StopIfInitialized();
            }

            SaveWindowPosition();
            await CleanupResourcesAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MiniWindow] OnWindowClosed error: {ex}");
        }
    }

    /// <summary>
    /// Handle text changes to auto-resize window.
    /// </summary>
    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoaded) InterruptSelectionCapture();
        // Delay to allow layout to complete
        RequestResize();
    }

    private void OnMainScrollViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        ServiceResultViewHost.UpdateStickyHeaders(_resultControls, MainScrollViewer);
    }


    /// <summary>
    /// Resize window to fit content with min/max height constraints.
    /// </summary>
    private void ResizeWindowToContent()
    {
        if (!_isLoaded || _appWindow == null || this.Content is not FrameworkElement content) return;

        try
        {
            // Get DPI scale
            var hWnd = WindowNative.GetWindowHandle(this);
            var scale = DpiHelper.GetScaleFactorForWindow(hWnd);

            // Get display area for the window to calculate dynamic height limit (80% of work area)
            var displayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
            var workAreaHeightPx = displayArea?.WorkArea.Height ?? (int)DpiHelper.DipsToPhysicalPixels(1000, scale);
            var maxHeightPx = workAreaHeightPx * 0.8;

            // Get current window width in DIPs for proper measurement
            var currentSize = _appWindow.Size;
            var currentWidthDips = DpiHelper.PhysicalPixelsToDips(currentSize.Width, scale);

            // Measure desired size with actual width constraint (critical for text wrapping)
            content.Measure(new Windows.Foundation.Size(currentWidthDips, double.PositiveInfinity));
            var desiredHeightDips = content.DesiredSize.Height;

            // Calculate new height with limits
            var minHeightPx = DpiHelper.DipsToPhysicalPixels(AppearanceService.MinFloatingWindowHeightDips, scale);
            var desiredHeightPx = DpiHelper.DipsToPhysicalPixels(desiredHeightDips + 16, scale); // +16 for padding
            
            var newHeightPx = Math.Clamp(desiredHeightPx, minHeightPx, maxHeightPx);

            // Resize window (avoid micro-resizes)
            if (Math.Abs(currentSize.Height - newHeightPx) > 5)
            {
                _appWindow.Resize(new SizeInt32(currentSize.Width, (int)newHeightPx));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MiniWindow] ResizeWindowToContent error: {ex.Message}");
        }
    }

    /// <summary>
    /// Request a throttled resize. Leading edge fires on next dispatcher tick;
    /// subsequent calls within <see cref="ResizeThrottleMs"/> are absorbed,
    /// with a trailing-edge resize when the cooldown expires.
    /// </summary>
    private void RequestResize()
    {
        if (_isClosing) return;
        _resizePending = true;
        if (!_resizeThrottling)
        {
            _resizeThrottling = true;
            DispatcherQueue.TryEnqueue(ExecutePendingResize);
        }
    }

    private void ExecutePendingResize()
    {
        if (_isClosing) return;
        _resizePending = false;
        ResizeWindowToContent();
        EnsureResizeTimer();
        _resizeThrottleTimer!.Start();
    }

    private void EnsureResizeTimer()
    {
        if (_resizeThrottleTimer != null) return;
        _resizeThrottleTimer = DispatcherQueue.CreateTimer();
        _resizeThrottleTimer.Interval = TimeSpan.FromMilliseconds(ResizeThrottleMs);
        _resizeThrottleTimer.IsRepeating = false;
        _resizeThrottleTimer.Tick += OnResizeThrottleTimerTick;
    }

    private void OnResizeThrottleTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        _resizeThrottling = false;
        if (_resizePending && !_isClosing)
        {
            RequestResize();
        }
    }

    private async Task CleanupResourcesAsync()
    {
        // Clean up resize throttle timer
        if (_resizeThrottleTimer != null)
        {
            _resizeThrottleTimer.Stop();
            _resizeThrottleTimer.Tick -= OnResizeThrottleTimerTick;
            _resizeThrottleTimer = null;
        }

        // Tear down the streaming coalescer (stops its frame-rate timer). Late
        // streaming snapshots arriving from in-flight Task.Run loops after this
        // point are dropped by the coalescer's _disposed guard.
        _streamingCoalescer?.Dispose();
        _streamingCoalescer = null;

        // Clean up title bar drag region helper
        _titleBarHelper?.Dispose();
        _titleBarHelper = null;

        CancelCurrentQuery();

        // Cancel any in-flight manual queries
        // Don't dispose - let the owning OnServiceQueryRequested's finally block dispose it
        var manualCts = Interlocked.Exchange(ref _manualQueryCts, null);
        try { manualCts?.Cancel(); } catch (ObjectDisposedException) { }

        var task = _currentQueryTask;
        var detectionService = _detectionService;  // Capture before nulling

        _currentQueryTask = null;
        _detectionService = null;  // Clear immediately to prevent re-use
        ReleaseServiceResultControls();

        if (task == null || task.IsCompleted)
        {
            detectionService?.Dispose();
            return;
        }

        bool waitSucceeded = true;
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(QueryShutdownTimeoutSeconds));
        }
        catch (OperationCanceledException)
        {
            // Expected - task completed via cancellation
        }
        catch (TimeoutException)
        {
            waitSucceeded = false;
        }
        catch (Exception)
        {
            // Task faulted - treat as completed
        }

        if (waitSucceeded)
        {
            detectionService?.Dispose();
        }
        else
        {
            // Schedule deferred disposal when task eventually completes
            _ = task.ContinueWith(
                _ => detectionService?.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        // Do NOT dispose shared TranslationManager - it's managed by TranslationManagerService
    }

    /// <summary>
    /// Update pin button and always-on-top state.
    /// </summary>
    private void UpdatePinState()
    {
        if (_presenter != null)
        {
            _presenter.IsAlwaysOnTop = _isPinned;
        }

        PinButton.IsChecked = _isPinned;
        PinIcon.Glyph = _isPinned ? "\uE840" : "\uE718"; // Pinned vs Unpinned icon
    }

    private void SetLoading(bool loading)
    {
        if (_isClosing) return;

        _isQuerying = loading;

        var loc = LocalizationService.Instance;
        var translateTooltip = loading ? loc.GetString("Cancel") : loc.GetString("TranslateTooltip");
        ToolTipService.SetToolTip(TranslateButton, translateTooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TranslateButton, translateTooltip);

        // Swap icon: show cancel (X) glyph during query, translate glyph otherwise
        TranslateIcon.Glyph = loading ? "\uE711" : "\uE8C1";
        MinimalThemeService.ApplyAccentIconForeground(TranslateIcon, LoadingRing);

        // Hide progress ring (cancel icon replaces it)
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        TranslateIcon.Visibility = Visibility.Visible;
    }

    private async Task StartQueryAsync(
        QuerySourceKind sourceKind = QuerySourceKind.Manual,
        string? focusedServiceId = null,
        CancellationToken operationCancellationToken = default,
        Action<string>? onTranslationCompleted = null)
    {
        if (_isOnboardingPreview || _isClosing)
        {
            return;
        }

        if (_detectionService is null)
        {
            StatusText.Text = LocalizationService.Instance.GetString("ServiceNotInitialized");
            InitializeTranslationServices();
            return;
        }

        // Capture service locally to avoid races if cleanup nulls the field
        var detectionService = _detectionService;

        var inputText = InputTextBox.Text?.Trim();
        if (string.IsNullOrEmpty(inputText))
        {
            return;
        }

        using var currentCts = operationCancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(operationCancellationToken)
            : new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _currentQueryCts, currentCts);

        if (previousCts != null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch
            {
                // Ignore cancellation exceptions during cleanup
            }
            // Don't dispose - let the query's finally block dispose it
        }

        // Cancel any in-flight manual queries (stale text)
        // Don't dispose - let the owning OnServiceQueryRequested's finally block dispose it
        var oldManualCts = Interlocked.Exchange(ref _manualQueryCts, null);
        try { oldManualCts?.Cancel(); } catch (ObjectDisposedException) { }

        QuerySnapshotDraft? snapshotDraft = null;
        var ct = currentCts.Token;

        try
        {
            // Enter the querying state before language detection. Detection is a network
            // round-trip that can take seconds on a slow or unreachable connection (or a
            // misconfigured proxy), and until it returned the window showed nothing at all,
            // which read as "frozen" or "auto-translate is broken".
            SetLoading(true);
            PrepareServiceResultsForQueryStart();

            var queryDiagnostics = new TranslationDiagnostics();
            using var queryDiagnosticCancellation = ct.Register(() => queryDiagnostics.Complete(TranslationDiagnosticStatus.Cancelled));
            using var queryPreparation = queryDiagnostics.Measure(TranslationDiagnosticStage.QueryPreparation);
            var automaticRouter = CreateAutomaticTranslationRouter(inputText, detectionService, ct);
            queryPreparation.Dispose();
            var sourceLanguage = GetSourceLanguage();
            TranslationLanguage detectedLanguage;
            using (queryDiagnostics.Measure(TranslationDiagnosticStage.LanguageDetection))
            {
                if (sourceLanguage == TranslationLanguage.Auto)
                {
                    _detectionWarning?.Reset();
                    detectedLanguage = GetTargetLanguage() == TranslationLanguage.Auto
                        ? detectionService.TryDetectLocally(inputText) ?? TranslationLanguage.Auto
                        : await DetectionWarning.DetectAsync(detectionService, inputText, ct);
                    UpdateDetectedLanguageDisplay(detectedLanguage);
                }
                else
                {
                    _detectionWarning?.Reset();
                    detectedLanguage = sourceLanguage;
                    DetectedLangText.Text = "";
                    DetectedLangText.Visibility = Visibility.Collapsed;
                }
            }
            ct.ThrowIfCancellationRequested();
            _lastDetectedLanguage = detectedLanguage;

            QuickQueryLanguageResolution resolution;
            using (queryDiagnostics.Measure(TranslationDiagnosticStage.UiPreparation))
            {
                resolution = ResolveQuickQueryLanguage(
                    detectedLanguage,
                    HasEnabledGrammarCorrectionService(detectedLanguage, focusedServiceId));
                var preparedTarget = resolution.EffectiveTargetLanguage;
                ApplyQuickQueryResolution(resolution, reinitializeServiceResults: true);
                ApplyQueryServiceSelection(focusedServiceId);

                if (resolution.GrammarCorrectionFallback && preparedTarget != TranslationLanguage.Auto)
                {
                    UpdateTargetLanguageSelector(preparedTarget);
                    StatusText.Text = LocalizationService.Instance.GetString("GrammarCorrectionFallbackNotice");
                }
            }

            var targetLanguage = resolution.EffectiveTargetLanguage;

            if (_serviceResults.Count == 0)
            {
                StatusText.Text = LocalizationService.Instance.GetString("NoServicesEnabled");
                return;
            }

            if (resolution.EffectiveMode == QueryMode.Translation &&
                targetLanguage == TranslationLanguage.Auto)
            {
                StatusText.Text = LocalizationService.Instance.GetString("NoAvailableTargetLanguage");
                ResetAllServiceResultsLoadingState();
                return;
            }

            var phiSilicaPromptResult = await PhiSilicaModelPreparationPromptService.PromptAndPrepareIfNeededAsync(
                _serviceResults.Where(result => result.EnabledQuery),
                _settings,
                (Content as FrameworkElement)?.XamlRoot,
                async dialog => await dialog.ShowAsync(),
                ct);
            ct.ThrowIfCancellationRequested();
            if (phiSilicaPromptResult == PhiSilicaModelPreparationPromptResult.Disabled)
            {
                InitializeServiceResults();
                if (resolution.EffectiveMode == QueryMode.GrammarCorrection &&
                    !HasEnabledGrammarCorrectionService(detectedLanguage, focusedServiceId))
                {
                    resolution = ResolveQuickQueryLanguage(
                        detectedLanguage,
                        grammarCorrectionAvailable: false);
                    ApplyQuickQueryResolution(resolution, reinitializeServiceResults: true);
                    targetLanguage = resolution.EffectiveTargetLanguage;
                    if (targetLanguage != TranslationLanguage.Auto)
                    {
                        UpdateTargetLanguageSelector(targetLanguage);
                    }
                    StatusText.Text = LocalizationService.Instance.GetStringOrDefault(
                        "GrammarCorrectionFallbackNotice",
                        "No grammar-capable AI service is enabled, so this query fell back to translation. Enable an AI service that supports grammar correction to show correction details when source and target are the same.");
                }

                if (resolution.EffectiveMode == QueryMode.Translation &&
                    targetLanguage == TranslationLanguage.Auto)
                {
                    StatusText.Text = LocalizationService.Instance.GetStringOrDefault(
                        "NoAvailableTargetLanguage",
                        "No available target language for translation.");
                    ResetAllServiceResultsLoadingState();
                    return;
                }

                ApplyQueryServiceSelection(focusedServiceId);
                if (!_serviceResults.Any(result => result.EnabledQuery))
                {
                    ResetAllServiceResultsLoadingState();
                    return;
                }
            }

            // The preparation prompt can disable the last grammar service and
            // change both the query mode and target language.
            snapshotDraft = _settings.HistoryEnabled ? new QuerySnapshotDraft(
                inputText,
                detectedLanguage.ToIso639(),
                (automaticRouter is null ? targetLanguage : TranslationLanguage.Auto).ToIso639(),
                SavedQueryClassifier.Classify(resolution.EffectiveMode, sourceKind),
                sourceKind,
                historyEnabled: true) : null;

            SetLoading(true);
            _hasAutoPlayedCurrentQuery = false;

            // Reset all service results
            foreach (var result in _serviceResults)
            {
                result.Reset();
                // Only set loading for auto-query services
                if (PhiSilicaModelPreparationPromptService.ShouldQueryServiceForCurrentQuery(result, phiSilicaPromptResult))
                {
                    result.IsLoading = true;
                }
            }

            // Route based on effective quick-query mode
            if (resolution.EffectiveMode == QueryMode.GrammarCorrection)
            {
                queryPreparation.Dispose();
                foreach (var row in _serviceResults.Where(row => row.EnabledQuery && row.IsGrammarCapable))
                    row.Diagnostics = queryDiagnostics.Fork();
                await StartGrammarCorrectionInternalAsync(
                    inputText, detectedLanguage, targetLanguage, ct, snapshotDraft);
                return;
            }

            // Create translation request
            queryPreparation.Dispose();
            var defaultRequest = new TranslationRequest
            {
                Text = inputText,
                FromLanguage = detectedLanguage,
                ToLanguage = targetLanguage,
                Diagnostics = queryDiagnostics
            };

            // Execute translation for each enabled service in parallel
            // Only auto-query services with EnabledQuery=true
            var tasks = _serviceResults.Select(async serviceResult =>
            {
                // Skip manual-query services (EnabledQuery=false)
                if (!PhiSilicaModelPreparationPromptService.ShouldQueryServiceForCurrentQuery(serviceResult, phiSilicaPromptResult))
                {
                    return QueryExecutionOutcome.Cancelled;
                }

                // Mark as queried for auto-query services
                serviceResult.MarkQueried();

                try
                {
                    // Acquire handle once per service to ensure consistent manager instance
                    using var handle = TranslationManagerService.Instance.AcquireHandle();
                    var manager = handle.Manager;
                    var request = defaultRequest.WithDiagnostics(queryDiagnostics.Fork());
                    if (manager.IsStreamingService(serviceResult.ServiceId))
                        serviceResult.Diagnostics = request.Diagnostics;
                    if (automaticRouter is not null)
                        request = await automaticRouter.CreateRequestAsync(manager.Services[serviceResult.ServiceId], request, ct);
                    QueryExecutionOutcome outcome;

                    // Check if service supports streaming
                    if (manager.IsStreamingService(serviceResult.ServiceId))
                    {
                        // Streaming path for LLM services (pass manager to avoid re-acquiring)
                        var streamedResult = await ExecuteStreamingTranslationForServiceAsync(
                            manager, serviceResult, request, request.FromLanguage, request.ToLanguage, ct, snapshotDraft, _serviceResults.IndexOf(serviceResult));
                        if (!_isClosing && !ct.IsCancellationRequested && OwnsCurrentQuery(currentCts)
                            && streamedResult.ResultKind == TranslationResultKind.Success
                            && !string.IsNullOrWhiteSpace(streamedResult.TranslatedText))
                        {
                            onTranslationCompleted?.Invoke(streamedResult.TranslatedText);
                        }
                        outcome = streamedResult.ResultKind == TranslationResultKind.Success
                            ? QueryExecutionOutcome.Success
                            : QueryExecutionOutcome.Neutral;
                    }
                    else
                    {
                        // Non-streaming path for traditional services
                        // Run on thread pool to avoid blocking UI thread with
                        // HTTP response processing, JSON parsing, and retry logic
                        var result = await Task.Run(
                            () => manager.TranslateAsync(request, ct, serviceResult.ServiceId,
                                onTranslationReady: preliminary => DispatcherQueue.TryEnqueue(() =>
                                {
                                    if (_isClosing || ct.IsCancellationRequested) return;
                                    serviceResult.Result = preliminary;
                                    serviceResult.IsLoading = false;
                                    serviceResult.ApplyAutoCollapseLogic();
                                    UpdatePhoneticDeduplication();
                                    ReorderResultsPanel();
                                    RequestResize();
                                })));
                        snapshotDraft?.TryAddTranslation(
                            serviceResult.ServiceId,
                            serviceResult.ServiceDisplayName,
                            _serviceResults.IndexOf(serviceResult),
                            result);

                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_isClosing || ct.IsCancellationRequested) return;
                            serviceResult.Result = result;
                            serviceResult.IsLoading = false;
                            serviceResult.ApplyAutoCollapseLogic();
                            UpdatePhoneticDeduplication();
                            ReorderResultsPanel();

                            if (result.ResultKind == TranslationResultKind.Success &&
                                !_hasAutoPlayedCurrentQuery && SettingsService.Instance.AutoPlayTranslation)
                            {
                                var targetText = result.TranslatedText;
                                if (!string.IsNullOrEmpty(targetText))
                                {
                                    _hasAutoPlayedCurrentQuery = true;
                                    var playbackTask = TextToSpeechService.Instance.SpeakAsync(targetText, result.TargetLanguage);
                                    NotifyAutoPlayTts(serviceResult, playbackTask);
                                }
                            }

                            // Coalesced resize so ServiceResultItem.UpdateUI() completes first
                            RequestResize();
                        });

                        if (!_isClosing && !ct.IsCancellationRequested && OwnsCurrentQuery(currentCts)
                            && result.ResultKind == TranslationResultKind.Success
                            && !string.IsNullOrWhiteSpace(result.TranslatedText))
                        {
                            onTranslationCompleted?.Invoke(result.TranslatedText);
                        }
                        outcome = result.ResultKind == TranslationResultKind.Success
                            ? QueryExecutionOutcome.Success
                            : QueryExecutionOutcome.Neutral;
                    }

                    return outcome;
                }
                catch (OperationCanceledException)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;
                        serviceResult.IsLoading = false;
                        serviceResult.IsStreaming = false;
                        serviceResult.ClearQueried();
                    });
                    return QueryExecutionOutcome.Cancelled;
                }
                catch (TranslationException ex)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;
                        serviceResult.Error = ex;
                        serviceResult.IsLoading = false;
                        serviceResult.IsStreaming = false;
                        serviceResult.ApplyAutoCollapseLogic();
                        RequestResize();
                    });
                    SettingsService.Instance.ClearServiceTestStatus(serviceResult.ServiceId);
                    return QueryExecutionOutcome.Error;
                }
                catch (Exception ex)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;
                        serviceResult.Error = new TranslationException(ex.Message)
                        {
                            ErrorCode = TranslationErrorCode.Unknown,
                            ServiceId = serviceResult.ServiceId
                        };
                        serviceResult.IsLoading = false;
                        serviceResult.IsStreaming = false;
                        serviceResult.ApplyAutoCollapseLogic();
                        RequestResize();
                    });
                    SettingsService.Instance.ClearServiceTestStatus(serviceResult.ServiceId);
                    return QueryExecutionOutcome.Error;
                }
            });

            var taskResults = await Task.WhenAll(tasks);
            var summary = QueryOutcomeSummary.From(taskResults);

            // Update status with completed count — but not over a query that replaced this one
            // (cancelled service tasks complete normally, so this line is still reached).
            if (OwnsCurrentQuery(currentCts))
            {
                var loc = LocalizationService.Instance;
                StatusText.Text = summary.SuccessCount > 0
                    ? string.Format(loc.GetString("ServiceResultsComplete"), summary.SuccessCount)
                    : summary.ErrorCount > 0 ? loc.GetString("TranslationFailed") : "";
            }
        }
        catch (OperationCanceledException)
        {
            // Query was cancelled - reset all service results that may be stuck in loading state,
            // unless a newer query has already taken the UI over.
            if (OwnsCurrentQuery(currentCts)) ResetAllServiceResultsLoadingState();
        }
        catch (Exception ex)
        {
            if (OwnsCurrentQuery(currentCts))
            {
                StatusText.Text = $"{LocalizationService.Instance.GetString("StatusError")}: {ex.Message}";
                ResetAllServiceResultsLoadingState();
            }
        }
        finally
        {
            // Check ownership before releasing it below: a superseded query must leave the
            // replacement's loading state alone.
            if (!_isClosing && OwnsCurrentQuery(currentCts)) SetLoading(false);
            Interlocked.CompareExchange(ref _currentQueryCts, null, currentCts);
            if (snapshotDraft is not null)
            {
                using var recordCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await SavedItemsService.Instance.RecordSnapshotAsync(snapshotDraft, recordCts.Token);
            }
        }
    }

    /// <summary>
    /// Wrapper that always tracks the query task before returning.
    /// Avoids "downgrading" from a running real task to a no-op completed task.
    /// </summary>
    private Task StartQueryTrackedAsync(QuerySourceKind sourceKind = QuerySourceKind.Manual, string? focusedServiceId = null)
    {
        var oldTask = _currentQueryTask;
        var newTask = StartQueryAsync(sourceKind, focusedServiceId);
        Task trackedTask;

        // Only update _currentQueryTask if:
        // - newTask is still running (it's a real query), OR
        // - oldTask is null or already completed (nothing valuable to preserve)
        if (!newTask.IsCompleted || oldTask == null || oldTask.IsCompleted)
        {
            _currentQueryTask = newTask;
            trackedTask = newTask;
        }
        else
        {
            trackedTask = oldTask;
        }

        return trackedTask;
    }

    /// <summary>
    /// Put every auto-query service result into the loading state right away so the user
    /// sees "translating" while the query is still resolving its languages.
    /// </summary>
    private void PrepareServiceResultsForQueryStart()
    {
        foreach (var serviceResult in _serviceResults)
        {
            serviceResult.Reset();
            if (serviceResult.EnabledQuery)
            {
                serviceResult.IsLoading = true;
            }
        }
    }

    /// <summary>
    /// True while <paramref name="queryCts"/> is still the window's current query. A superseded
    /// query keeps running until its awaits observe cancellation, and its replacement has already
    /// put the UI into the querying state by then, so the loser must not reset what the winner set.
    /// </summary>
    private bool OwnsCurrentQuery(CancellationTokenSource queryCts)
        => ReferenceEquals(Volatile.Read(ref _currentQueryCts), queryCts);

    /// <summary>
    /// Reset all service results to clear loading/streaming state.
    /// Called when an exception occurs before per-service tasks can handle cleanup.
    /// </summary>
    private void ResetAllServiceResultsLoadingState()
    {
        foreach (var serviceResult in _serviceResults)
        {
            serviceResult.IsLoading = false;
            serviceResult.IsStreaming = false;
            serviceResult.StreamingText = "";
        }
    }

    /// <summary>
    /// Execute the correction-mode query in parallel. Grammar-capable services
    /// run grammar correction; remaining services fall back to normal translation
    /// using the user-selected target language.
    /// </summary>
    private async Task StartGrammarCorrectionInternalAsync(
        string inputText,
        TranslationLanguage detectedLang,
        TranslationLanguage targetLanguage,
        CancellationToken ct,
        QuerySnapshotDraft? snapshotDraft = null)
    {
        var grammarRequest = new GrammarCorrectionRequest
        {
            Text = inputText,
            Language = detectedLang,
            IncludeExplanations = _settings.GrammarIncludeExplanations,
        };

        var translationRequest = new TranslationRequest
        {
            Text = inputText,
            FromLanguage = detectedLang,
            ToLanguage = targetLanguage,
        };

        var tasks = _serviceResults
            .Where(sr => sr.EnabledQuery)
            .Select(sr => sr.IsGrammarCapable
                ? ExecuteGrammarCorrectionForServiceAsync(sr, grammarRequest, ct, snapshotDraft, _serviceResults.IndexOf(sr))
                : ExecuteTranslationForServiceAsync(sr, translationRequest, detectedLang, targetLanguage, ct, snapshotDraft, _serviceResults.IndexOf(sr)))
            .ToArray();

        var taskResults = await Task.WhenAll(tasks);

        var successCount = taskResults.Count(r => r == true);
        var errorCount = taskResults.Count(r => r == false);

        var loc = LocalizationService.Instance;
        StatusText.Text = successCount > 0
            ? string.Format(loc.GetString("ServiceResultsComplete") ?? "{0} service(s) completed", successCount)
            : errorCount > 0 ? (loc.GetString("TranslationFailed") ?? "Check failed") : "";
    }

    /// <summary>
    /// Execute regular translation for a single service inside the mixed
    /// correction-mode flow. Mirrors <see cref="ExecuteGrammarCorrectionForServiceAsync"/>'s
    /// return contract: true on success, false on error, null on cancelled/skipped.
    /// </summary>
    private async Task<bool?> ExecuteTranslationForServiceAsync(
        ServiceQueryResult serviceResult,
        TranslationRequest request,
        TranslationLanguage detectedLanguage,
        TranslationLanguage targetLanguage,
        CancellationToken ct,
        QuerySnapshotDraft? snapshotDraft = null,
        int displayOrder = 0)
    {
        serviceResult.MarkQueried();

        try
        {
            using var handle = TranslationManagerService.Instance.AcquireHandle();
            var manager = handle.Manager;

            if (manager.IsStreamingService(serviceResult.ServiceId))
            {
                await ExecuteStreamingTranslationForServiceAsync(
                    manager, serviceResult, request, detectedLanguage, targetLanguage, ct, snapshotDraft, displayOrder);
                return true;
            }

            var result = await Task.Run(
                () => manager.TranslateAsync(request, ct, serviceResult.ServiceId), ct);

            snapshotDraft?.TryAddTranslation(
                serviceResult.ServiceId,
                serviceResult.ServiceDisplayName,
                displayOrder,
                result);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                serviceResult.Result = result;
                serviceResult.IsLoading = false;
                serviceResult.ApplyAutoCollapseLogic();
                UpdatePhoneticDeduplication();
                ReorderResultsPanel();
                RequestResize();
            });

            return result.ResultKind == TranslationResultKind.Success;
        }
        catch (OperationCanceledException)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.ClearQueried();
            });
            return null;
        }
        catch (TranslationException ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                serviceResult.Error = ex;
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.ApplyAutoCollapseLogic();
                RequestResize();
            });
            SettingsService.Instance.ClearServiceTestStatus(serviceResult.ServiceId);
            return false;
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                serviceResult.Error = new TranslationException(ex.Message, ex)
                {
                    ErrorCode = TranslationErrorCode.Unknown,
                    ServiceId = serviceResult.ServiceId,
                };
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.ApplyAutoCollapseLogic();
                RequestResize();
            });
            SettingsService.Instance.ClearServiceTestStatus(serviceResult.ServiceId);
            return false;
        }
    }

    /// <summary>
    /// Execute grammar correction for a single service with streaming.
    /// Returns true on success, false on error, null on cancelled/skipped.
    /// </summary>
    private async Task<bool?> ExecuteGrammarCorrectionForServiceAsync(
        ServiceQueryResult serviceResult,
        GrammarCorrectionRequest request,
        CancellationToken ct,
        QuerySnapshotDraft? snapshotDraft = null,
        int displayOrder = 0)
    {
        serviceResult.MarkQueried();

        try
        {
            using var handle = TranslationManagerService.Instance.AcquireHandle();
            if (!handle.Manager.Services.TryGetValue(serviceResult.ServiceId, out var service)
                || service is not IGrammarCorrectionService grammarService)
                return null;

            var diagnostics = serviceResult.Diagnostics ?? new TranslationDiagnostics();
            using var diagnosticCancellation = ct.Register(() => diagnostics.Complete(TranslationDiagnosticStatus.Cancelled));
            serviceResult.Diagnostics = diagnostics;
            request = request.WithDiagnostics(diagnostics);
            var stopwatch = Stopwatch.StartNew();
            var sb = new StringBuilder();
            var lastUpdateTime = DateTime.UtcNow;
            const int throttleMs = 50;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = true;
                serviceResult.StreamingText = "";
            });

            // See ExecuteStreamingTranslationForServiceAsync above for the rationale —
            // grammar correction shares the same streaming/measure cost profile.
            await foreach (var chunk in diagnostics.ObserveTextAsync(grammarService
                .CorrectGrammarStreamAsync(request, ct), ct).ConfigureAwait(false))
            {
                sb.Append(chunk);

                var now = DateTime.UtcNow;
                if ((now - lastUpdateTime).TotalMilliseconds >= throttleMs)
                {
                    _streamingCoalescer?.Update(serviceResult, sb.ToString());
                    lastUpdateTime = now;
                }
            }

            stopwatch.Stop();
            using var postProcessing = diagnostics.Measure(TranslationDiagnosticStage.PostProcessing);
            var rawOutput = sb.ToString();
            var grammarResult = GrammarCorrectionParser.Parse(
                rawOutput, request.Text, serviceResult.ServiceDisplayName,
                stopwatch.ElapsedMilliseconds);

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                _streamingCoalescer?.Forget(serviceResult);
                serviceResult.IsStreaming = false;
                serviceResult.StreamingText = "";
                serviceResult.GrammarResult = grammarResult;
                RequestResize();
            });
            snapshotDraft?.TryAddGrammar(
                serviceResult.ServiceId,
                serviceResult.ServiceDisplayName,
                displayOrder,
                grammarResult);

            return true;
        }
        catch (OperationCanceledException)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.StreamingText = "";
                serviceResult.ClearQueried();
            });
            return null;
        }
        catch (TranslationException ex)
        {
            // Keep the error code the service chose. Without this clause every grammar failure -
            // bad key, rate limit, dead proxy - arrived as Unknown.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                serviceResult.Error = ex;
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.StreamingText = "";
                RequestResize();
            });
            return false;
        }
        catch (Exception ex)
        {
            // The grammar stream is enumerated straight off the service, so nothing has had a
            // chance to name the proxy yet.
            var error = TranslationManager.DescribeProxyFailure(ex, serviceResult.ServiceId)
                ?? new TranslationException(ex.Message, ex)
                {
                    ErrorCode = TranslationErrorCode.Unknown,
                    ServiceId = serviceResult.ServiceId
                };
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing) return;
                serviceResult.Error = error;
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.StreamingText = "";
                RequestResize();
            });
            return false;
        }
    }

    /// <summary>
    /// Execute streaming translation for a single service.
    /// Updates the ServiceQueryResult's StreamingText as chunks arrive.
    /// Manager is passed from caller who already acquired a handle to ensure consistent instance.
    /// </summary>
    private async Task<TranslationResult> ExecuteStreamingTranslationForServiceAsync(
        TranslationManager manager,
        ServiceQueryResult serviceResult,
        TranslationRequest request,
        TranslationLanguage detectedLanguage,
        TranslationLanguage targetLanguage,
        CancellationToken ct,
        QuerySnapshotDraft? snapshotDraft = null,
        int displayOrder = 0)
    {
        var diagnostics = request.Diagnostics ?? new TranslationDiagnostics();
        using var diagnosticCancellation = ct.Register(() => diagnostics.Complete(TranslationDiagnosticStatus.Cancelled));
        request = request.WithDiagnostics(diagnostics);
        serviceResult.Diagnostics = diagnostics;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var sb = new StringBuilder();
        var lastUpdateTime = DateTime.UtcNow;
        const int throttleMs = 50;

        // Mark as streaming
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosing) return;
            serviceResult.IsLoading = false;
            serviceResult.IsStreaming = true;
            serviceResult.StreamingText = "";
        });

        // Use ConfigureAwait(false) to avoid resuming on UI thread for each chunk.
        // Snapshots are handed to the coalescer instead of dispatcher-enqueueing per
        // chunk: with N services streaming in parallel the dispatcher would otherwise
        // get N×20 callbacks/sec, each invalidating a wrapped TextBlock's O(text)
        // measure pass. The coalescer caps UI work at one callback per frame.
        //
        // No per-chunk RequestResize either — ResizeWindowToContent runs a full
        // content.Measure() that compounds the measure cost across all visible
        // service result panels. The final-state lambda below still calls
        // RequestResize() once the result is committed, so the window fits the
        // finished content; during streaming the existing ScrollViewer handles
        // overflow.
        TranslationResult? completed = null;
        await foreach (var update in diagnostics.ObserveStreamAsync(manager.TranslateStreamUpdatesAsync(
            request, ct, serviceResult.ServiceId), ct).ConfigureAwait(false))
        {
            switch (update)
            {
                case TranslationStreamUpdate.TextDelta delta:
                    sb.Append(delta.Text);
                    break;
                case TranslationStreamUpdate.TextSnapshot snapshot:
                    sb.Clear().Append(snapshot.Text);
                    break;
                case TranslationStreamUpdate.Completed done:
                    // Authoritative structured result delivered in-band (e.g. a plugin returning
                    // dictionary data). It supersedes the accumulated text; no second request needed.
                    completed = done.Result;
                    continue;
            }

            // Per-stream snapshot rate — bounds sb.ToString() allocations on the
            // background thread. UI-side smoothing is handled by the coalescer's
            // frame-rate timer.
            var now = DateTime.UtcNow;
            if ((now - lastUpdateTime).TotalMilliseconds >= throttleMs)
            {
                _streamingCoalescer?.Update(serviceResult, sb.ToString());
                lastUpdateTime = now;
            }
        }

        stopwatch.Stop();

        TranslationResult result;
        using (diagnostics.Measure(TranslationDiagnosticStage.PostProcessing))
        {
            if (completed is not null)
            {
                // Rich-streaming services deliver the final result themselves. An empty text is
                // legitimate here (e.g. a NoResult outcome), so the empty-response check must not run.
                result = completed with
                {
                    ServiceName = string.IsNullOrEmpty(completed.ServiceName)
                        ? serviceResult.ServiceDisplayName
                        : completed.ServiceName,
                    TimingMs = completed.TimingMs > 0 ? completed.TimingMs : stopwatch.ElapsedMilliseconds
                };
            }
            else
            {
                // Final update with complete result
                var finalText = TranslationTextCleanup.Normalize(sb.ToString());
                if (string.IsNullOrWhiteSpace(finalText))
                {
                    throw new TranslationException("Streaming service returned an empty response")
                    {
                        ErrorCode = TranslationErrorCode.InvalidResponse,
                        ServiceId = serviceResult.ServiceId
                    };
                }

                // Create initial result
                result = new TranslationResult
                {
                    TranslatedText = finalText,
                    OriginalText = request.Text,
                    DetectedLanguage = detectedLanguage,
                    TargetLanguage = targetLanguage,
                    ServiceName = serviceResult.ServiceDisplayName,
                    TimingMs = stopwatch.ElapsedMilliseconds
                };
            }

            // Automatic-direction routing leaves ToLanguage as Auto; resolve the language actually
            // produced so text-to-speech receives a real language instead of a default voice.
            result = result.ResolveTargetLanguage(request);
        }

        // Publish the completed translation before optional phonetic enrichment.
        // Keep this captured value stable while enrichment runs in the background.
        var initialResult = result;
        snapshotDraft?.TryAddTranslation(
            serviceResult.ServiceId,
            serviceResult.ServiceDisplayName,
            displayOrder,
            initialResult);

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosing || ct.IsCancellationRequested) return;
            // Drop any pending streaming snapshot before flipping IsStreaming →
            // false; otherwise a coalescer tick scheduled after this lambda could
            // overwrite the committed result with stale streaming text.
            _streamingCoalescer?.Forget(serviceResult);
            serviceResult.IsLoading = false;
            serviceResult.IsStreaming = false;
            serviceResult.StreamingText = "";
            serviceResult.Result = initialResult;
            serviceResult.ApplyAutoCollapseLogic();
            UpdatePhoneticDeduplication();
            ReorderResultsPanel();

            if (initialResult.ResultKind == TranslationResultKind.Success &&
                !_hasAutoPlayedCurrentQuery && SettingsService.Instance.AutoPlayTranslation)
            {
                var targetText = initialResult.TranslatedText;
                if (!string.IsNullOrEmpty(targetText))
                {
                    _hasAutoPlayedCurrentQuery = true;
                    var playbackTask = TextToSpeechService.Instance.SpeakAsync(targetText, initialResult.TargetLanguage);
                    NotifyAutoPlayTts(serviceResult, playbackTask);
                }
            }

            // RequestResize() enqueues to next tick so ServiceResultItem.UpdateUI() completes first
            RequestResize();
        });

        // Enrichment is best-effort and must never hide or delay the translation.
        try
        {
            using var enrichment = diagnostics.MeasureAfterCompletion(TranslationDiagnosticStage.PhoneticEnrichment);
            var enriched = await Task.Run(() => manager.EnrichPhoneticsIfMissingAsync(initialResult, request, ct, serviceResult.ServiceId));
            if (!ct.IsCancellationRequested && !ReferenceEquals(enriched, initialResult))
            {
                snapshotDraft?.TryAddTranslation(serviceResult.ServiceId, serviceResult.ServiceDisplayName, displayOrder, enriched);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || ct.IsCancellationRequested || !ReferenceEquals(serviceResult.Result, initialResult)) return;
                    serviceResult.Result = enriched;
                    UpdatePhoneticDeduplication();
                    RequestResize();
                });
                result = enriched;
            }
        }
        catch
        {
            // Keep the already displayed translation when enrichment fails.
        }

        return result;
    }

    /// <summary>
    /// Rebuild the Actions menu with the current text each time it opens.
    /// </summary>
    private void OnTextActionsFlyoutOpening(object? sender, object e)
    {
        TextActionFlyoutBuilder.Populate(TextActionsFlyout, BuildTextActionContext);
    }

    private TextActionContext? BuildTextActionContext()
    {
        var text = InputTextBox.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var translation = _serviceResults.FirstOrDefault(r => r.HasSuccessfulResult)?.Result?.TranslatedText;
        return new TextActionContext(text, translation, GetSourceLanguage(), GetTargetLanguage());
    }

    /// <summary>
    /// Set text and query only one specific service, even when it is configured as
    /// manual-query. Called from a text action (for example a plugin button on the selection pop-up).
    /// Other services remain visible but inactive until another query is requested.
    /// </summary>
    public void SetTextAndQueryService(string text, string serviceId, QuerySourceKind sourceKind)
    {
        _targetLanguageSelector.Reset();

        foreach (var result in _serviceResults)
        {
            result.Reset();
        }

        InputTextBox.Text = text;
        _ = StartQueryTrackedAsync(sourceKind, serviceId);
    }

    /// <summary>
    /// Apply this query's selection without changing saved settings. A missing action target
    /// leaves every row inactive instead of falling back to unrelated services.
    /// </summary>
    private void ApplyQueryServiceSelection(string? serviceId)
    {
        if (serviceId is not null && !_serviceResults.Any(r => string.Equals(r.ServiceId, serviceId, StringComparison.Ordinal)))
        {
            TryAddTransientServiceResult(serviceId);
        }

        foreach (var result in _serviceResults)
        {
            result.EnabledQuery = ServiceQuerySelection.IsEnabled(
                result.ServiceId, result.Origin, _settings.MiniWindowServiceEnabledQuery, serviceId)
                && (serviceId is not null || _settings.MiniWindowEnabledServices.Contains(result.ServiceId));
            result.Reset();
        }
    }

    /// <summary>
    /// Add a row for a registered service that is not in this window's enabled list. The row is not
    /// persisted and disappears the next time the rows are rebuilt from settings.
    /// </summary>
    private ServiceQueryResult? TryAddTransientServiceResult(string serviceId)
    {
        var manager = TranslationManagerService.Instance.Manager;
        if (!manager.Services.TryGetValue(serviceId, out var service))
        {
            return null;
        }

        var result = new ServiceQueryResult
        {
            ServiceId = serviceId,
            ServiceDisplayName = service.DisplayName,
            EnabledQuery = false,
            IsExpanded = true,
            CurrentMode = _currentMode,
            IsGrammarCapable = GrammarCorrectionServiceAvailability.IsAvailable(
                service, _lastQuickQueryResolution?.EffectiveSourceLanguage ?? TranslationLanguage.Auto),
            Origin = ServiceOriginHelper.Resolve(service, serviceId),
        };

        _serviceResults.Add(result);
        ServiceResultViewHost.Add(
            result,
            _resultControls,
            ResultsPanel,
            OnServiceCollapseToggled,
            OnServiceQueryRequested,
            Content as FrameworkElement,
            OnFoundryLocalStartRequested);
        return result;
    }

    private TranslationLanguage GetSourceLanguage()
    {
        return LanguageComboHelper.GetSelectedLanguage(SourceLangCombo);
    }

    private TranslationLanguage GetTargetLanguage()
    {
        return LanguageComboHelper.GetSelectedLanguage(TargetLangCombo);
    }

    private void UpdateDetectedLanguageDisplay(TranslationLanguage detected)
    {
        if (!_isLoaded) return;

        if (MinimalThemeService.IsActive)
        {
            DetectedLangText.Text = "";
            DetectedLangText.Visibility = Visibility.Collapsed;
            return;
        }

        if (detected != TranslationLanguage.Auto)
        {
            var displayName = detected.GetDisplayName();
            DetectedLangText.Text = string.Format(
                LocalizationService.Instance.GetString("DetectedLanguage"),
                displayName);
            DetectedLangText.Visibility = Visibility.Visible;
        }
        else
        {
            DetectedLangText.Text = "";
            DetectedLangText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateTargetLanguageSelector(TranslationLanguage targetLang)
    {
        if (!_isLoaded) return;

        _suppressTargetLanguageSelectionChanged = true;
        try
        {
            var targetIndex = LanguageComboHelper.FindLanguageIndex(TargetLangCombo, targetLang);
            if (targetIndex >= 0)
            {
                TargetLangCombo.SelectedIndex = targetIndex;
            }
        }
        finally
        {
            _suppressTargetLanguageSelectionChanged = false;
        }
    }

    // Event handlers

    private void OnPinClicked(object sender, RoutedEventArgs e)
    {
        if (_isOnboardingPreview) return;
        _isPinned = !_isPinned;
        UpdatePinState();
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        HideWindow();
    }

    private void OnOcrClicked(object sender, RoutedEventArgs e)
    {
        if (_isOnboardingPreview) return;
        _ = App.TriggerOcrTranslateAsync();
    }

    private MenuFlyout CreateSavedItemsMenu()
    {
        var history = new MenuFlyoutItem
        {
            Text = LocalizationService.Instance.GetStringOrDefault("SavedItemsHistory", "History")
        };
        AutomationProperties.SetAutomationId(history, "MiniHistoryMenuItem");
        history.Click += (_, _) => App.OpenSavedItems(SavedItemsSection.History);
        var favorites = new MenuFlyoutItem
        {
            Text = LocalizationService.Instance.GetStringOrDefault("SavedItemsFavorites", "Favorites")
        };
        AutomationProperties.SetAutomationId(favorites, "MiniFavoritesMenuItem");
        favorites.Click += (_, _) => App.OpenSavedItems(SavedItemsSection.Favorites);

        var menu = new MenuFlyout();
        menu.Items.Add(history);
        menu.Items.Add(favorites);
        menu.Opening += (_, _) =>
        {
            // The button owns the flyout's lifetime and activation. Cancel pending
            // input focus and keep activation callbacks from stealing menu focus.
            CancelPendingInputFocus();
            _isSavedItemsMenuOpen = true;
            history.Text = LocalizationService.Instance.GetStringOrDefault("SavedItemsHistory", "History");
            favorites.Text = LocalizationService.Instance.GetStringOrDefault("SavedItemsFavorites", "Favorites");
        };
        menu.Closed += (_, _) => _isSavedItemsMenuOpen = false;
        return menu;
    }

    private async void OnTranslateClicked(object sender, RoutedEventArgs e)
    {
        if (_isOnboardingPreview) return;
        if (_isQuerying)
        {
            CancelCurrentQuery();
            return;
        }

        await StartQueryTrackedAsync();
    }

    private async void OnInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isOnboardingPreview) return;
        CancelPendingInputFocus();

        // PageUp/PageDown/Up/Down scroll the results (issue #137) while the
        // input TextBox keeps keyboard focus so typing continues uninterrupted.
        if (TryScrollResults(e.Key))
        {
            e.Handled = true;
            return;
        }

        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        // Check if Shift or Ctrl is held — allow newline insertion
        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);

        if (shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
            ctrlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            return; // Let the TextBox handle it normally (insert newline)
        }

        // Plain Enter: trigger translation
        e.Handled = true;
        await StartQueryTrackedAsync();
    }

    /// <summary>
    /// Play the source text using text-to-speech with the detected language voice.
    /// If this button is already playing, stop it instead.
    /// </summary>
    private void OnSourcePlayClicked(object sender, RoutedEventArgs e)
    {
        if (_isOnboardingPreview) return;
        var tts = TextToSpeechService.Instance;

        if (SourcePlayIcon.Glyph == "\uE71A")
        {
            _sourcePlaybackObserver.Invalidate();
            tts.Stop();
            SourcePlayIcon.Glyph = "\uE768";
            return;
        }

        var text = InputTextBox.Text;
        if (string.IsNullOrWhiteSpace(text))
            return;

        var language = _lastDetectedLanguage != TranslationLanguage.Auto
            ? _lastDetectedLanguage
            : TranslationLanguage.English;

        SourcePlayIcon.Glyph = "\uE71A";
        var playbackTask = tts.SpeakAsync(text, language);
        _ = _sourcePlaybackObserver.ObserveAsync(
            playbackTask,
            (generation, error) => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_sourcePlaybackObserver.IsCurrent(generation))
                {
                    return;
                }

                SourcePlayIcon.Glyph = "\uE768";
                if (error != null)
                {
                    Debug.WriteLine($"[TTS Error]: {error.Message}");
                }
            }));
    }

    private void NotifyAutoPlayTts(
        ServiceQueryResult serviceResult,
        Task playbackTask)
    {
        foreach (var control in _resultControls)
            if (ReferenceEquals(control.ServiceResult, serviceResult) && control is ServiceResultItem sri)
            { sri.NotifyTtsPlaying(playbackTask); break; }
    }

    private void SetSourceTextState(bool expanded, bool focusInput = true)
    {
        if (SourceTextCollapsed == null || InputTextBox == null || SourceTextContainer == null) return;
        _isSourceTextExpanded = expanded;
        
        if (expanded)
        {
            SourceTextCollapsed.Visibility = Visibility.Collapsed;
            InputTextBox.Visibility = Visibility.Visible;
            if (focusInput) InputTextBox.Focus(FocusState.Programmatic);
            ProtectedCursorHelper.Set(SourceTextContainer, null);
            SourceTextContainer.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
        }
        else
        {
            SourceTextCollapsed.Visibility = Visibility.Visible;
            InputTextBox.Visibility = Visibility.Collapsed;
            SourceTextContainer.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
        }
    }

    private void OnSourceTextContainerTapped(object sender, TappedRoutedEventArgs e)
    {
        if (!_isSourceTextExpanded)
        {
            SetSourceTextState(true);
        }
    }

    private void OnSourceTextContainerPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_isSourceTextExpanded)
        {
            ProtectedCursorHelper.Set(SourceTextContainer, InputSystemCursor.Create(InputSystemCursorShape.Hand));
            var themeRoot = Content as FrameworkElement;
            SourceTextContainer.BorderBrush = ThemeResourceService.GetBrush("AccentTextFillColorPrimaryBrush", themeRoot)
                ?? ThemeResourceService.GetBrush("AccentBrush", themeRoot);
            SourceTextContainer.BorderThickness = new Microsoft.UI.Xaml.Thickness(1);
        }
    }

    private void OnSourceTextContainerPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isSourceTextExpanded)
        {
            ProtectedCursorHelper.Set(SourceTextContainer, null);
            SourceTextContainer.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
        }
    }

    private void OnInputTextBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(InputTextBox.Text))
        {
            SetSourceTextState(false);
        }
    }

    private void OnSwapClicked(object sender, RoutedEventArgs e)
    {
        if (_isOnboardingPreview) return;
        var sourceLanguage = GetSourceLanguage();
        var currentTarget = GetTargetLanguage();

        if (sourceLanguage == currentTarget)
        {
            return;
        }

        var newSource = currentTarget;
        var newTarget = sourceLanguage;

        _suppressSourceLanguageSelectionChanged = true;
        try
        {
            var srcIdx = LanguageComboHelper.FindLanguageIndex(SourceLangCombo, newSource);
            if (srcIdx >= 0) SourceLangCombo.SelectedIndex = srcIdx;
        }
        finally
        {
            _suppressSourceLanguageSelectionChanged = false;
        }

        RebuildTargetCombo(newTarget);
        _targetLanguageSelector.MarkManualSelection();
        RefreshQuickQueryModePreview();

        if (!string.IsNullOrWhiteSpace(InputTextBox.Text))
        {
            _ = StartQueryTrackedAsync();
        }
    }

    /// <summary>
    /// Handle source language selection change.
    /// </summary>
    private void OnSourceLangChanged(object sender, SelectionChangedEventArgs e)
    {
        _detectionWarning?.Reset();
        if (_isOnboardingPreview || !_isLoaded || _suppressSourceLanguageSelectionChanged)
            return;

        var currentTarget = GetTargetLanguage();
        RebuildTargetCombo(currentTarget);
        RefreshQuickQueryModePreview();

        if (!string.IsNullOrWhiteSpace(InputTextBox.Text))
        {
            _ = StartQueryTrackedAsync();
        }
    }

    private void RebuildTargetCombo(TranslationLanguage currentTarget)
    {
        var loc = LocalizationService.Instance;
        _suppressTargetLanguageSelectionChanged = true;
        try
        {
            LanguageComboHelper.RebuildTargetCombo(
                TargetLangCombo, currentTarget, loc, out var newTarget);
            if (newTarget != currentTarget)
            {
                _targetLanguageSelector.MarkManualSelection();
            }
        }
        finally
        {
            _suppressTargetLanguageSelectionChanged = false;
        }
    }

    private void OnTargetLangChanged(object sender, SelectionChangedEventArgs e)
    {
        // User manually changed target language - respect their choice
        if (_isOnboardingPreview || _suppressTargetLanguageSelectionChanged)
        {
            return;
        }

        _targetLanguageSelector.MarkManualSelection();
        RefreshQuickQueryModePreview();
        if (!string.IsNullOrWhiteSpace(InputTextBox.Text))
        {
            _ = StartQueryTrackedAsync();
        }
    }

    /// <summary>
    /// Set text and start translation (called from external sources).
    /// </summary>
    /// <summary>
    /// Runs this practice selection through the normal Mini query. Only a nonempty successful result from this
    /// request can complete practice; a replacement query, cancellation, demo animation or prior result cannot.
    /// </summary>
    internal async Task<OnboardingPracticeResult> TranslatePracticeSelectionAsync(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _targetLanguageSelector.Reset();
        foreach (var result in _serviceResults) result.Reset();
        InputTextBox.Text = text;

        var firstTranslation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = cancellationToken.Register(() => firstTranslation.TrySetCanceled(cancellationToken));
        var queryTask = StartQueryAsync(QuerySourceKind.Selection,
            operationCancellationToken: cancellationToken,
            onTranslationCompleted: translated => firstTranslation.TrySetResult(translated));
        _currentQueryTask = queryTask;
        await Task.WhenAny(firstTranslation.Task, queryTask);
        cancellationToken.ThrowIfCancellationRequested();

        if (ReferenceEquals(_currentQueryTask, queryTask) && !_isClosing
            && firstTranslation.Task.IsCompletedSuccessfully)
        {
            return new OnboardingPracticeResult(true, await firstTranslation.Task);
        }

        return new OnboardingPracticeResult(false, ErrorMessage: LocalizationService.Instance.GetStringOrDefault(
            "OnboardingPracticeFailed", "We couldn't get a translation. Try again or check your translation services."));
    }

    public void SetTextAndTranslate(string text, QuerySourceKind sourceKind)
    {
        _targetLanguageSelector.Reset();

        // Clear all cached results IMMEDIATELY to prevent showing old data
        foreach (var result in _serviceResults)
        {
            result.Reset();
        }

        InputTextBox.Text = text;
        _ = StartQueryTrackedAsync(sourceKind);
    }

    /// <summary>
    /// Show while preserving focus in the selection source.
    /// </summary>
    internal void ShowWithoutActivation()
    {
        _showStopwatch = Stopwatch.StartNew();
        _hasLoggedInputFocus = false;
        _awaitingShowActivation = true;
        BeginInputFocusRequest();
        _isClosing = false;
        SetSourceTextState(true, focusInput: false);
        _appWindow?.Show(false);
        CrashDiagnostics.Log($"[WindowShow] Mini: visible without activation={_showStopwatch.ElapsedMilliseconds}ms");
        RequestResize();
    }

    public void ShowAndActivate()
    {
        if (!_awaitingShowActivation || _showStopwatch is null)
        {
            _showStopwatch = Stopwatch.StartNew();
            _hasLoggedInputFocus = false;
        }
        _awaitingShowActivation = false;
        InterruptSelectionCapture();
        _autoCloseGeneration++;
        _isClosing = false;
        _lastShowTime = DateTime.UtcNow;
        // Make the input focusable before activation. Activation and the explicit
        // show share one request, so a later Activated event cannot select new text.
        SetSourceTextState(true, focusInput: false);
        BeginInputFocusRequest();
        CrashDiagnostics.Log($"[WindowShow] Mini: view activation requested={_showStopwatch.ElapsedMilliseconds}ms");
        _appWindow?.Show();

        // Try to bring window to front using multiple methods
        try
        {
            _appWindow?.MoveInZOrderAtTop();
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            System.Diagnostics.Debug.WriteLine($"MiniWindow: MoveInZOrderAtTop failed: {ex.Message}");
        }

        // Ask Windows to bring the window to the foreground.
        var foregroundSet = ForegroundWindowHelper.TryBringToFront(this, "MiniWindow");
        CrashDiagnostics.Log($"[WindowShow] Mini: foreground result={foregroundSet}, foreground={IsForeground}, elapsed={_showStopwatch.ElapsedMilliseconds}ms");
        if (!foregroundSet)
        {
            System.Diagnostics.Debug.WriteLine("MiniWindow: SetForegroundWindow failed; relying on Activate()");
        }

        this.Activate();
        QueueInputFocusAndSelectAll();

        // Resize window to fit existing content (delayed to allow layout to complete)
        RequestResize();
    }

    /// <summary>
    /// Scroll the results ScrollViewer programmatically. Lets the user press
    /// PageUp/PageDown/Up/Down on the input TextBox to navigate results (issue
    /// #137) without losing the ability to keep typing into the same TextBox.
    /// Returns true when the key was consumed for scrolling.
    /// </summary>
    private bool TryScrollResults(VirtualKey key)
    {
        if (!ResultsInputRouter.IsScrollNavigationKey(key)) return false;
        if (MainScrollViewer?.XamlRoot is null) return false;

        var viewport = MainScrollViewer.ViewportHeight;
        const double lineHeight = 48;

        double delta = key switch
        {
            VirtualKey.PageDown => viewport,
            VirtualKey.PageUp => -viewport,
            VirtualKey.Down => lineHeight,
            VirtualKey.Up => -lineHeight,
            _ => 0
        };
        if (delta == 0) return false;

        var newOffset = Math.Clamp(
            MainScrollViewer.VerticalOffset + delta,
            0,
            MainScrollViewer.ScrollableHeight);
        MainScrollViewer.ChangeView(null, newOffset, null);
        return true;
    }

    private void BeginInputFocusRequest()
    {
        CancelPendingInputFocus();
        _inputFocusPending = true;
    }

    private void CancelPendingInputFocus()
    {
        ++_inputFocusGeneration;
        _inputFocusPending = false;
        _inputFocusRetryQueued = false;
    }

    private void LogInputFocusConfirmed()
    {
        if (_showStopwatch is null || _hasLoggedInputFocus || !IsForeground
            || InputTextBox.XamlRoot is null
            || !ReferenceEquals(FocusManager.GetFocusedElement(InputTextBox.XamlRoot), InputTextBox))
            return;

        _hasLoggedInputFocus = true;
        CrashDiagnostics.Log($"[WindowShow] Mini: input focus confirmed={_showStopwatch.ElapsedMilliseconds}ms");
    }

    private void QueueInputFocusAndSelectAll(int attemptsRemaining = InputFocusMaxAttempts, int? generation = null)
    {
        var focusGeneration = generation ?? _inputFocusGeneration;
        if (!_inputFocusPending || focusGeneration != _inputFocusGeneration)
            return;

        if (InputTextBox == null || _isSavedItemsMenuOpen || _isClosing || !IsVisible)
        {
            CancelPendingInputFocus();
            return;
        }

        var attempt = InputFocusMaxAttempts - attemptsRemaining + 1;
        // The first attempt runs inline on the UI thread. Only incomplete load or
        // activation needs a retry; successful shows do not wait for a dispatcher turn.
        if (_isLoaded && InputTextBox.XamlRoot is not null && InputTextBox.IsEnabled
            && InputTextBox.Visibility == Visibility.Visible && IsForeground)
        {
            var focusResult = InputTextBox.Focus(FocusState.Programmatic);
            var focusedElement = FocusManager.GetFocusedElement(InputTextBox.XamlRoot);
            var hasInputFocus = ReferenceEquals(focusedElement, InputTextBox);
            Debug.WriteLine(
                $"[MiniWindow] QueueInputFocusAndSelectAll attempt {attempt}/{InputFocusMaxAttempts}: " +
                $"focusResult={focusResult}, hasInputFocus={hasInputFocus}, focusedElement={focusedElement?.GetType().Name ?? "<null>"}");

            // Focus callbacks may have invalidated the request through user input.
            if (focusGeneration != _inputFocusGeneration || !_inputFocusPending) return;
            if (hasInputFocus && IsForeground)
            {
                CancelPendingInputFocus();
                InputTextBox.SelectAll();
                LogInputFocusConfirmed();
                return;
            }
        }
        else
        {
            Debug.WriteLine(
                $"[MiniWindow] QueueInputFocusAndSelectAll attempt {attempt}/{InputFocusMaxAttempts}: " +
                $"loaded={_isLoaded}, xamlRootReady={InputTextBox.XamlRoot is not null}, enabled={InputTextBox.IsEnabled}, foreground={IsForeground}");
        }

        // An activation event can make the inline attempt ready before the
        // queued retry runs. Keep just one delayed retry if it is still needed.
        if (_inputFocusRetryQueued) return;

        if (attemptsRemaining <= 1)
        {
            CancelPendingInputFocus();
            CrashDiagnostics.Log($"[WindowShow] Mini: input focus attempts exhausted={_showStopwatch?.ElapsedMilliseconds}ms");
            return;
        }

        _inputFocusRetryQueued = true;
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            await Task.Delay(InputFocusRetryDelayMs);
            if (focusGeneration != _inputFocusGeneration || !_inputFocusPending) return;
            _inputFocusRetryQueued = false;
            QueueInputFocusAndSelectAll(attemptsRemaining - 1, focusGeneration);
        }))
        {
            if (focusGeneration == _inputFocusGeneration)
            {
                CancelPendingInputFocus();
                CrashDiagnostics.Log("[WindowShow] Mini: input focus dispatcher unavailable");
            }
        }
    }

    /// <summary>
    /// Hide the window.
    /// </summary>
    public void HideWindow()
    {
        CancelPendingInputFocus();
        _awaitingShowActivation = false;
        InterruptSelectionCapture();
        _autoCloseGeneration++;
        // A preview must not stop audio owned by another window.
        if (!_isOnboardingPreview)
        {
            TextToSpeechService.StopIfInitialized();
        }
        
        SaveWindowPosition();
        _appWindow?.Hide();
    }

    /// <summary>
    /// Check if window is currently visible.
    /// </summary>
    public bool IsVisible => _appWindow?.IsVisible ?? false;

    /// <summary>
    /// Check if this window is currently the foreground window.
    /// </summary>
    public bool IsForeground
    {
        get
        {
            try
            {
                var hWnd = WindowNative.GetWindowHandle(this);
                return GetForegroundWindow() == hWnd;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Refresh service result controls when settings change.
    /// </summary>
    public void RefreshServiceResults()
    {
        // Settings calls this on every save. Rebuilding tears down every result control
        // (and any translation on screen), so only do it when a row would change.
        if (ServiceResultsMatchSettings())
        {
            return;
        }

        InitializeServiceResults();
    }

    /// <summary>
    /// True when the rows on screen are exactly what <see cref="InitializeServiceResults"/>
    /// would build from the current settings.
    /// </summary>
    private bool ServiceResultsMatchSettings()
    {
        var enabledServices = _settings.MiniWindowEnabledServices
            .Where(serviceId => ServiceResultAvailability.IsAvailableInBuild(serviceId, _settings.AiServiceProfiles))
            .ToList();
        if (_serviceResults.Count != enabledServices.Count)
        {
            return false;
        }

        var enabledQuerySettings = _settings.MiniWindowServiceEnabledQuery;
        var manager = TranslationManagerService.Instance.Manager;
        var grammarSourceLanguage = _lastQuickQueryResolution?.EffectiveSourceLanguage
            ?? TranslationLanguage.Auto;

        for (var i = 0; i < enabledServices.Count; i++)
        {
            var serviceId = enabledServices[i];
            var existing = _serviceResults[i];
            manager.Services.TryGetValue(serviceId, out var service);
            var origin = ServiceOriginHelper.Resolve(service, serviceId);
            var isGrammarCapable = service is not null
                && GrammarCorrectionServiceAvailability.IsAvailable(service, grammarSourceLanguage);

            if (!string.Equals(existing.ServiceId, serviceId, StringComparison.Ordinal)
                || !string.Equals(existing.ServiceDisplayName, service?.DisplayName ?? serviceId, StringComparison.Ordinal)
                || existing.Origin != origin
                || existing.EnabledQuery != ServiceQuerySelection.IsEnabled(serviceId, origin, enabledQuerySettings)
                || existing.IsGrammarCapable != isGrammarCapable
                || existing.CurrentMode != _currentMode)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Refresh language combo boxes when SelectedLanguages changes in settings.
    /// Repopulates combos and restores the saved target language selection.
    /// </summary>
    public void RefreshLanguageCombos()
    {
        if (!_isLoaded) return;
        ApplyLocalization();
        ApplySettings();
    }

    /// <summary>
    /// Cancel the current query's CTS without disposing it; disposal happens in StartQueryAsync's finally.
    /// </summary>
    private void CancelCurrentQuery()
    {
        var cts = Interlocked.Exchange(ref _currentQueryCts, null);
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
            // Ignore cancellation exceptions during cleanup
        }
        // Don't dispose - let the query's finally block dispose it
    }

    /// <summary>
    /// Apply theme to the window content.
    /// </summary>
    public void ApplyTheme(ElementTheme theme, bool forceResourceRefresh = false)
    {
        WindowIconService.SetWindowIcon(_appWindow);
        if (this.Content is FrameworkElement root)
        {
            MinimalThemeService.ApplyRequestedTheme(root, theme, forceResourceRefresh);
            MinimalThemeService.ApplyFloatingWindowRootBackground(root);
        }

        var minimal = MinimalThemeService.IsActive;
        MinimalThemeService.ApplyFloatingChrome(
            Content as Grid,
            WindowSurface,
            SourceTextContainer,
            minimal,
            Content as FrameworkElement);
        ApplyButtonVisibility();
        ApplyCompactChromeLayout();
        var themeRoot = Content as FrameworkElement;
        MinimalThemeService.ApplyAccentIconForeground(TranslateIcon, LoadingRing, themeRoot);

        if (ServiceResultViewHost.NeedsThemeRebuild(_resultControls, minimal))
        {
            RebuildServiceResultControlsForCurrentTheme();
        }
        else
        {
            ServiceResultViewHost.RefreshThemeChrome(_resultControls, themeRoot);
        }

        if (minimal)
        {
            MinimalThemeService.ApplyWindowBackdrop(this);
        }
        else
        {
            TryApplyMicaBackdrop();
        }
    }

    /// <summary>
    /// Re-apply appearance settings (result font size + quick-action button visibility)
    /// to the mini window. Called from the app-wide appearance broadcast (issue #172).
    /// </summary>
    public void ApplyAppearance()
    {
        ApplyButtonVisibility();
        ApplyCompactChromeLayout();
        ServiceResultViewHost.RefreshAppearance(_resultControls);
        RequestResize();
    }

    private bool IsCompactChrome => MinimalThemeService.IsActive || SettingsService.Instance.CompactMode;

    private bool ShouldShowCompactWindowControls => SettingsService.Instance.CompactMode;

    private void ApplyCompactChromeLayout()
    {
        var compact = IsCompactChrome;
        var showCompactControls = ShouldShowCompactWindowControls;
        TitleBarRegion.Visibility = showCompactControls ? Visibility.Collapsed : Visibility.Visible;
        TitleBarRegion.Margin = showCompactControls ? new Thickness(0) : new Thickness(0, 0, 0, 4);
        if (_compactWindowControls is { } compactControls)
        {
            compactControls.Root.Visibility = showCompactControls ? Visibility.Visible : Visibility.Collapsed;
            compactControls.Root.Opacity = showCompactControls ? CompactWindowControlsIdleOpacity : 0;
            compactControls.RefreshTheme(Content as FrameworkElement);
        }
        TitleText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        if (compact)
        {
            DetectedLangText.Visibility = Visibility.Collapsed;
        }
        else
        {
            RefreshDetectedLanguageChrome();
        }
        StatusText.Visibility = Visibility.Visible;
        WindowSurface.Padding = new Thickness(compact ? 8 : 12);
        RefreshDetectedLanguageChrome();
        DispatcherQueue.TryEnqueue(() => _titleBarHelper?.UpdateDragRegions());
    }

    private void RefreshDetectedLanguageChrome()
    {
        if (_lastQuickQueryResolution is { } resolution)
        {
            UpdateQuickQueryModeStatus(resolution);
            return;
        }

        UpdateDetectedLanguageDisplay(_lastDetectedLanguage);
    }

    private void OnCompactWindowControlsPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (ShouldShowCompactWindowControls)
        {
            if (_compactWindowControls is { } compactControls)
            {
                compactControls.Root.Opacity = 1;
            }
        }
    }

    private void OnCompactWindowControlsPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ShouldShowCompactWindowControls)
        {
            if (_compactWindowControls is { } compactControls)
            {
                compactControls.Root.Opacity = CompactWindowControlsIdleOpacity;
            }
        }
    }

    private void OnCompactDragIslandPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!ShouldShowCompactWindowControls
            || _compactWindowDragSession is not null
            || sender is not UIElement dragElement
            || !WindowDragHelper.TryBeginLeftButtonDrag(this, dragElement, e, out var session))
        {
            return;
        }

        _compactWindowDragSession = session;
        e.Handled = true;
    }

    private void OnCompactDragIslandPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_compactWindowDragSession is not { } session
            || sender is not UIElement dragElement
            || !WindowDragHelper.IsSessionPointer(session, e))
        {
            return;
        }

        if (WindowDragHelper.TryUpdateLeftButtonDrag(session, dragElement, e))
        {
            e.Handled = true;
            return;
        }

        EndCompactWindowDrag(dragElement, e, releaseCapture: true);
    }

    private void OnCompactDragIslandPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement dragElement)
        {
            EndCompactWindowDrag(dragElement, e, releaseCapture: true);
        }
    }

    private void OnCompactDragIslandPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement dragElement)
        {
            EndCompactWindowDrag(dragElement, e, releaseCapture: true);
        }
    }

    private void OnCompactDragIslandPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement dragElement)
        {
            EndCompactWindowDrag(dragElement, e, releaseCapture: false);
        }
    }

    private void EndCompactWindowDrag(UIElement dragElement, PointerRoutedEventArgs e, bool releaseCapture)
    {
        if (_compactWindowDragSession is not { } session
            || !WindowDragHelper.IsSessionPointer(session, e))
        {
            return;
        }

        _compactWindowDragSession = null;
        if (releaseCapture)
        {
            dragElement.ReleasePointerCapture(e.Pointer);
        }

        e.Handled = true;
    }

    private void OnCompactCloseClicked(object sender, RoutedEventArgs e)
    {
        HideWindow();
    }

    /// <summary>
    /// Show/hide quick-action buttons per user settings. Helper actions are hidden in compact chrome.
    /// </summary>
    private void ApplyButtonVisibility()
    {
        var settings = SettingsService.Instance;
        var compact = IsCompactChrome;

        PinButton.Visibility = !compact && settings.ShowPinButton ? Visibility.Visible : Visibility.Collapsed;
        OcrButton.Visibility = !compact && settings.ShowOcrButton ? Visibility.Visible : Visibility.Collapsed;
        SavedItemsMoreButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SwapButton.Visibility = !compact && settings.ShowSwapButton ? Visibility.Visible : Visibility.Collapsed;
        SourcePlayButton.Visibility = (!compact && settings.ShowSourcePlayButton)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// Reorder <see cref="ResultsPanel"/> so that rows demoted by
    /// <see cref="ServiceResultDemotionHelper.IsDemoted"/> (no-result + hide-empty setting)
    /// appear at the bottom of the list while preserving the configured order within each
    /// bucket. Idempotent: safe to call on every result completion.
    /// </summary>
    private void ReorderResultsPanel()
    {
        ServiceResultViewHost.Reorder(
            _serviceResults,
            _resultControls,
            ResultsPanel,
            SettingsService.Instance.HideEmptyServiceResults,
            pinGrammarCapable: _currentMode == QueryMode.GrammarCorrection);
    }

    private void OnHideEmptyServiceResultsChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosing) return;
            foreach (var control in _resultControls)
            {
                control.RefreshDemotionState();
            }
            ReorderResultsPanel();
            RequestResize();
        });
    }

    /// <summary>
    /// Updates phonetic deduplication across all service result controls.
    /// The first service showing a phonetic displays it; subsequent services with
    /// the same phonetic will have it hidden to avoid duplication.
    /// </summary>
    private void UpdatePhoneticDeduplication()
    {
        ServiceResultViewHost.UpdatePhoneticDeduplication(_resultControls);
    }
}
