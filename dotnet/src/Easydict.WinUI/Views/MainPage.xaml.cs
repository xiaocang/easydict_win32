using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Easydict.TranslationService;
using Easydict.TranslationService.LongDocument;
using Easydict.TranslationService.LocalModels;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;
using Easydict.TranslationService.TextActions;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Services.SavedItems;
using Easydict.WinUI.Services.TextActions;
using Easydict.WinUI.Services.DocumentExport;
using Easydict.WinUI.Views.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using TranslationLanguage = Easydict.TranslationService.Models.Language;

namespace Easydict.WinUI.Views
{
    /// <summary>
    /// Main translation page with Fluent Design.
    /// Follows macOS Easydict's user interaction patterns.
    /// Supports multiple translation services displayed simultaneously.
    /// </summary>
    public partial class MainPage : Page
    {
        internal enum ServiceProfile
        {
            Main,
            Mini,
            Fixed,
        }

        private const double SavedItemsHeaderBreakpoint = 600;

        /// <summary>
        /// Below this width the decorative status pill gives up its column. The action buttons
        /// keep theirs: they are the only header content the user cannot reach another way.
        /// </summary>
        private const double StatusIndicatorBreakpoint = 560;

        /// <summary>
        /// Whether the theme/connection chrome wants the status pill shown. The width gate can
        /// still hide it, so the two decisions are kept apart rather than fighting over
        /// <see cref="StatusIndicator"/>.Visibility.
        /// </summary>
        private bool _statusChromeWantsIndicator = true;
        private LanguageDetectionService? _detectionService;
        private LanguageDetectionWarningPresenter? _detectionWarning;
        private LanguageDetectionWarningPresenter DetectionWarning =>
            _detectionWarning ??= new(LanguageDetectionWarningBar);
        private readonly QueryCallbackOwnership _queryCallbackOwnership = new();
        // Owned by OnServiceQueryRequested() - only that method creates and disposes via its finally block.
        // Other code may Cancel() but must NOT Dispose().
        private CancellationTokenSource? _manualQueryCts;
        private Task? _currentQueryTask;
        private readonly SettingsService _settings = SettingsService.Instance;
        private readonly List<ServiceQueryResult> _serviceResults = new();
        private QuerySnapshotDraft? _currentSnapshotDraft;
    private SavedQueryRerunRequest? _pendingSavedQueryRerun;
        private (string Text, QuerySourceKind Kind, string? ServiceId, long Version)? _pendingExternalTranslation;
        private readonly List<IServiceResultView> _resultControls = new();
        private string? _staticUiSettingsSignature;
        private readonly TargetLanguageSelector _targetLanguageSelector;
        private TranslationLanguage _lastDetectedLanguage = TranslationLanguage.Auto;
        private readonly LatestPlaybackTaskObserver _sourcePlaybackObserver = new();
        private bool _isLoaded;
        private bool _isQuerying;
        private bool _isTranslationQueryLoading;
        private bool _isExternalOperationLoading;
        private int _activeOcrOperationToken;
        private int _externalBusyOperationToken;
        private volatile bool _isClosing;
        private bool _suppressTargetLanguageSelectionChanged;
        private bool _suppressSourceLanguageSelectionChanged;
        private QueryMode _currentMode = QueryMode.Translation;
        private QueryMode _currentQuickQueryMode = QueryMode.Translation;
        private QuickQueryLanguageResolution? _lastQuickQueryResolution;
        private bool _showingGrammarFallbackNotice;
        private Services.LongDocumentTranslationService? _longDocumentService;
        private LongDocumentDeduplicationService? _longDocDedupService;
        private bool _longDocFeaturesInitialized;
        private bool _isModeSwitching;
        private QueryMode? _modeSwitchTarget;
        private TaskCompletionSource<bool>? _modeSwitchCompletion;
        private readonly LatestExternalRequestCoordinator _externalTranslationRequests = new();
        private LongDocumentTranslationCheckpoint? _longDocCheckpoint;
        private TranslationLanguage _longDocLastFrom = TranslationLanguage.Auto;
        private TranslationLanguage _longDocLastTo = TranslationLanguage.English;
        private string _longDocLastServiceId = string.Empty;
        private string _longDocLastDedupKey = string.Empty;
        private CancellationTokenSource? _longDocSingleTaskCts;
        private CancellationTokenSource? _longDocQueueCts;
        private Task? _longDocQueueTask;
        private readonly ObservableCollection<LongDocFileItem> _longDocFileItems = new();
        private readonly ObservableCollection<LongDocHistoryItem> _longDocHistoryItems = new();
        private readonly ObservableCollection<SuggestionItem> _suggestionItems = new();
        private string _longDocOutputFolder = "";
        private bool _isLongDocTranslating;
        private bool _hasAutoPlayedCurrentQuery = false;
        private ContentDialog? _currentDialog;
        private readonly bool _useMemoryAbVariantB;
        private ServiceProfile _serviceProfile = ServiceProfile.Main;
        private string? _activeFocusedServiceId;
        private bool _preserveServiceProfileForNextQuery;
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _suggestionDebounceTimer;

        // Frame-rate streaming text applicator — see StreamingTextCoalescer.
        // Created on first translation since DispatcherQueue.GetForCurrentThread is
        // only valid after the page is loaded onto a dispatcher.
        private StreamingTextCoalescer? _streamingCoalescer;
        private object? _translateButtonDefaultContent;
        private object? _longDocTranslateButtonDefaultContent;
        private bool? _lastStatusConnected;
        private string _lastStatusText = "Disconnected";
        private string _lastStatusSummaryText = string.Empty;
        private bool _lastStatusSummaryIsImportant;
        private double? _localModelPreparationLastProgressPercent;
        private bool _suppressSuggestionTextChanged;
        private int _suggestionRequestId;
        private bool _isSuggestionNavigationActive;
        private bool _themeChromeRefreshQueued;
        private bool _deferLoadedThemeChrome;
        private SuggestionTokenContext? _activeSuggestionToken;
        private (int StartIndex, string Replacement)? _lastAcceptedSuggestion;

        /// <summary>
        /// Maximum history items to keep.
        /// </summary>
        private const int MaxHistoryItems = 50;
        private const int QueryShutdownTimeoutSeconds = 2;
        private const int InputFocusRetryDelayMs = 50;
        private const int InputFocusMaxAttempts = 10;
        private const int ModeSwitchRenderDelayMs = 50;
        private const int ModeSwitchMinimumDurationMs = 180;
        private static readonly TimeSpan MinimalLanguageDetectionTimeout = TimeSpan.FromMilliseconds(800);

        private Services.LongDocumentTranslationService LongDocumentService =>
            _longDocumentService ??= new Services.LongDocumentTranslationService();

        private LongDocumentDeduplicationService LongDocDedupService =>
            _longDocDedupService ??= new LongDocumentDeduplicationService();

        internal readonly record struct SuggestionTokenContext(string QueryText, int StartIndex, int Length);

        private readonly record struct ServiceResultDescriptor(
            string ServiceId,
            string DisplayName,
            bool EnabledQuery);

        internal enum SuggestionNavigationCommand
        {
            None,
            EnterNavigation,
            ExitNavigation,
            MoveNext,
            MovePrevious,
            ApplySelection,
            HidePopup
        }

        public MainPage() : this(fixture: false)
        {
        }

        internal MainPage(bool fixture)
        {
            _targetLanguageSelector = new TargetLanguageSelector(_settings);
            _useMemoryAbVariantB = IsMemoryAbVariantB();

            try
            {
                System.Diagnostics.Debug.WriteLine("[MainPage] Constructor starting...");
                this.InitializeComponent();
#if PORTABLE_UPDATE_CHECK
                if (!fixture)
                    InitializePortableUpdateBanner();
#endif
                System.Diagnostics.Debug.WriteLine("[MainPage] InitializeComponent completed");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainPage] InitializeComponent FAILED: {ex}");
                throw;
            }

            _suggestionDebounceTimer = DispatcherQueue.CreateTimer();
            if (fixture)
                return;

            if (_useMemoryAbVariantB)
            {
                NavigationCacheMode = NavigationCacheMode.Disabled;
                System.Diagnostics.Debug.WriteLine("[MainPage] Memory A/B mode = B (cache disabled, unload cleanup enabled)");
            }
            else
            {
                System.Diagnostics.Debug.WriteLine("[MainPage] Memory A/B mode = A (cached MainPage lifecycle)");
            }

            InitializeFluentLayout();
#if WINUI_TEST
            InitializeSavedQueryDiagnostics();
            InitializeMarkdownDiagnostics();
#endif
            this.Loaded += OnPageLoaded;
            this.Unloaded += OnPageUnloaded;
            this.ActualThemeChanged += OnActualThemeChanged;
            PhiSilicaModelPreparationCoordinator.Instance.ProgressChanged += OnPhiSilicaPreparationProgressChanged;

            // One language bar is retained across responsive layouts.
            // Subscribe to clipboard events from App
            App.ClipboardTextReceived += OnClipboardTextReceived;

            _suggestionDebounceTimer.IsRepeating = false;
            _suggestionDebounceTimer.Interval = TimeSpan.FromMilliseconds(150);
            _suggestionDebounceTimer.Tick += OnSuggestionDebounceTick;

            InputTextBox.TextChanged += OnInputTextChanged;
            InputTextBox.GotFocus += OnInputTextBoxGotFocus;
            InputTextBox.SizeChanged += OnInputTextBoxSizeChanged;
            RootGrid.SizeChanged += OnRootGridSizeChanged;
            SuggestionPopup.Opened += OnSuggestionPopupOpened;
            SuggestionPopup.Closed += OnSuggestionPopupClosed;
            SuggestionListView.GettingFocus += OnSuggestionListViewGettingFocus;
            SuggestionListView.ItemsSource = _suggestionItems;
        }

        private static bool IsDebugEnvFlagEnabled(string name)
        {
#if DEBUG
            var value = Environment.GetEnvironmentVariable(name);
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
#else
            return false;
#endif
        }

        private static bool IsMainPageResultRebuildDisabledForDebug()
            => IsDebugEnvFlagEnabled("EASYDICT_DEBUG_DISABLE_MAINPAGE_RESULT_REBUILD");

        private static bool ShouldForceFullGcAfterSettingsReturn()
            => IsDebugEnvFlagEnabled("EASYDICT_DEBUG_FORCE_GC_ON_SETTINGS_RETURN");

#if DEBUG
        [Conditional("DEBUG")]
        private void LogObjectState(string label)
        {
            var resultsPanelCount = ResultsPanel?.Items.Count ?? -1;
            var longDocComboCount = LongDocServiceCombo?.Items.Count ?? -1;
            var historyListSourceBound = LongDocHistoryListView?.ItemsSource != null;
            Debug.WriteLine(
                $"[MainPage][Objects] {label} | serviceResults={_serviceResults.Count} | resultControls={_resultControls.Count} | resultsPanel={resultsPanelCount} | longDocCombo={longDocComboCount} | longDocFiles={_longDocFileItems.Count} | longDocHistory={_longDocHistoryItems.Count} | mode={_currentMode} | abMode={(_useMemoryAbVariantB ? "B" : "A")} | cacheMode={NavigationCacheMode} | resultRebuildDisabled={IsMainPageResultRebuildDisabledForDebug()} | historyBound={historyListSourceBound}");
        }
#endif

        private static void SyncComboSelection(ComboBox source, ComboBox target)
        {
            if (target.SelectedIndex != source.SelectedIndex)
            {
                target.SelectedIndex = source.SelectedIndex;
            }
        }

        private void OnPageLoaded(object sender, RoutedEventArgs e)
        {
#if DEBUG
            var loadBaseline = MemoryDiagnostics.GetTotalMemoryForDiagnostics();
            MemoryDiagnostics.LogSnapshot("MainPage.OnPageLoaded");
            LogObjectState("OnPageLoaded begin");
#endif
            _isClosing = false;
            _isLoaded = true;
            App.RegisterMainPage(this);
            InitializeTranslationServices();
            if (_detectionService is null)
            {
                _detectionService = new LanguageDetectionService(_settings);
            }
            // Build the streaming coalescer on the page's dispatcher. Disposed in
            // CleanupResourcesAsync. Idempotent across cached-navigation re-loads.
            _streamingCoalescer ??= new StreamingTextCoalescer(DispatcherQueue);
            SetLoading(false);
            App.SyncMainOcrOperation(this);

            // Apply localization first (populates combos), then settings (selects saved language).
            // Cached navigation back from Settings should not rebuild static combo/tool-tip state
            // unless language/theme settings changed.
            var staticUiSettingsSignature = BuildStaticUiSettingsSignature();
            if (!string.Equals(_staticUiSettingsSignature, staticUiSettingsSignature, StringComparison.Ordinal))
            {
                ApplyLocalization(reinitializeServiceResults: false);
                ApplySettings();
                _staticUiSettingsSignature = staticUiSettingsSignature;
            }
#if DEBUG
            else
            {
                Debug.WriteLine("[MainPage] Static UI settings unchanged; skipped ApplyLocalization/ApplySettings");
            }
#endif

            // Apply quick-action button visibility + pin state from settings (issue #172)
            ApplyButtonVisibility();
            UpdatePinState();

            // Initialize service result controls from the active window profile. Explicit
            // focused-service results survive cached navigation to Settings and Saved Items.
            InitializeServiceResults(skipRebuildWhenDebugFlagSet: true, reason: "OnPageLoaded");
            if (!string.IsNullOrWhiteSpace(_activeFocusedServiceId))
            {
                ApplyFocusedServiceSelection(_activeFocusedServiceId, prepareResultsForQueryStart: false);
            }

            // Re-apply result font size to any reused result controls (issue #172)
            ServiceResultViewHost.RefreshAppearance(_resultControls);

            SettingsService.Instance.HideEmptyServiceResultsChanged += OnHideEmptyServiceResultsChanged;
            if (_deferLoadedThemeChrome)
            {
                _deferLoadedThemeChrome = false;
                QueueApplyThemeChrome(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
            }
            else
            {
                ApplyThemeChrome();
            }
            SyncLocalModelPreparationProgressFromCoordinator();
        if (Interlocked.Exchange(ref _pendingSavedQueryRerun, null) is { } pendingRerun)
        {
            _ = RerunSavedQueryAsync(pendingRerun);
        }
        if (_pendingExternalTranslation is { } pendingExternal)
        {
            _pendingExternalTranslation = null;
            _ = SetTextAndTranslateAsync(pendingExternal.Text, pendingExternal.Kind, pendingExternal.ServiceId, pendingExternal.Version);
        }
#if PORTABLE_UPDATE_CHECK
            StartPortableUpdateCheck();
#endif
#if DEBUG
            MemoryDiagnostics.LogDelta("MainPage.OnPageLoaded retained after init", loadBaseline);
            MemoryDiagnostics.LogSnapshot("MainPage.OnPageLoaded complete");
            LogObjectState("OnPageLoaded complete");
#endif
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args)
        {
#if PORTABLE_UPDATE_CHECK
            RefreshPortableUpdateBannerTheme();
#endif
            QueueApplyThemeChrome();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            HidePageNavigationLoading();
            if (e.NavigationMode == NavigationMode.Back)
            {
                Frame.ForwardStack.Clear();
                ApplySettings();
                ApplyAppearance();
                _deferLoadedThemeChrome = true;
                QueueApplyThemeChrome(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
                if (ShouldForceFullGcAfterSettingsReturn())
                {
                    DispatcherQueue.TryEnqueue(
                        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                        static () =>
                        {
                            GC.Collect();
                            GC.WaitForPendingFinalizers();
                            GC.Collect();
                        });
                }
                return;
            }

            App.ApplyTheme(SettingsService.Instance.AppTheme);
            DispatcherQueue.TryEnqueue(() =>
            {
                App.ApplyTheme(SettingsService.Instance.AppTheme);
                ApplyThemeChrome();
                ServiceResultViewHost.RefreshThemeChrome(_resultControls, this);
            });
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            App.CancelHideMainWindowOnDeactivate();
            base.OnNavigatedFrom(e);
        }

        internal void SetServiceProfileForRoutedInput(ServiceProfile profile)
        {
            _serviceProfile = profile;
            _activeFocusedServiceId = null;
            _preserveServiceProfileForNextQuery = true;
            // Keep completed Main results visible while the routed window is merely
            // opening the input. StartQueryAsync rebuilds rows when the user submits.
        }

        private void ResetServiceProfileForExternalQuery()
        {
            _serviceProfile = ServiceProfile.Main;
            _activeFocusedServiceId = null;
            _preserveServiceProfileForNextQuery = false;
        }

        private void QueueApplyThemeChrome(
            Microsoft.UI.Dispatching.DispatcherQueuePriority priority =
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal)
        {
            if (_themeChromeRefreshQueued)
            {
                return;
            }

            _themeChromeRefreshQueued = true;
            if (!DispatcherQueue.TryEnqueue(
                    priority,
                    () =>
                    {
                        _themeChromeRefreshQueued = false;
                        ApplyThemeChrome();
                    }))
            {
                _themeChromeRefreshQueued = false;
            }
        }

        private void EnsureLongDocFeaturesInitialized()
        {
            if (_longDocFeaturesInitialized)
            {
                return;
            }

            PopulateLongDocLanguageCombos(LocalizationService.Instance);
            InitializeLongDocServices();
            InitializeLongDocOutputDefaults();
            OnLongDocInputModeChanged(LongDocInputModeCombo, null!);
            _longDocFeaturesInitialized = true;
        }

        public void ApplyThemeChrome(bool refreshServiceResults = true)
        {
            if (!_isLoaded && XamlRoot is null)
            {
                return;
            }

            var minimal = MinimalThemeService.IsActive;
            var compact = IsCompactChrome;
            ModeEmojiIcon.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            ModeSelectorButton.Visibility = Visibility.Visible;
            ModeSubtitle.Visibility = compact || _currentMode != QueryMode.LongDocument
                ? Visibility.Collapsed
                : Visibility.Visible;
            InputHelpIcon.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            SourcePlayButton.Visibility = SettingsService.Instance.ShowSourcePlayButton
                ? Visibility.Visible : Visibility.Collapsed;
            ResultsTitleText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            RefreshDetectedLanguageChrome();
            LangHelpIcon.Visibility = compact || _currentMode != QueryMode.Translation
                ? Visibility.Collapsed
                : Visibility.Visible;
            QuickInputHeaderGrid.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

            if (refreshServiceResults)
            {
                if (ServiceResultViewHost.NeedsThemeRebuild(_resultControls, minimal))
                {
                    RebuildServiceResultControlsForCurrentTheme();
                }
                else
                {
                    ServiceResultViewHost.RefreshThemeChrome(_resultControls, this);
                }
            }

            ApplyMainWindowBorderChrome(minimal);
            ApplyMainLayoutChrome(minimal, compact);
            UpdateFluentLayout();
            ApplyStatusChrome();
            ApplyStatusSummaryChrome();
            ApplyTranslateButtonsChrome();
            ApplyButtonVisibility();
            RefreshMainControlChrome();

            if (!refreshServiceResults)
            {
                return;
            }

            foreach (var control in _resultControls)
            {
                control.RefreshDemotionState();
            }
        }

        private bool IsCompactChrome => MinimalThemeService.IsActive || SettingsService.Instance.CompactMode;

        private void ApplyMainLayoutChrome(bool minimal, bool compact)
        {
            _fluentLayoutApplied = false;
            if (minimal)
            {
                MainHeader.Margin = new Thickness(8, 4, 8, 4);
                QuickContentGrid.Padding = new Thickness(4);
                LongDocContentGrid.Padding = new Thickness(4);
                ActionBarWide.Margin = new Thickness(0, 4, 0, 4);

                QuickInputCard.Margin = new Thickness(0, 0, 0, 2);
                QuickOutputCard.Margin = new Thickness(0, 2, 0, 0);
                QuickInputCardContent.Margin = new Thickness(4);
                QuickOutputCardContent.Margin = new Thickness(4);
                QuickInputHeaderRow.Height = compact ? new GridLength(0) : new GridLength(15);

                LongDocInputCard.Margin = new Thickness(0, 0, 0, 2);
                LongDocControlBar.Margin = new Thickness(0, 4, 0, 4);
                LongDocControlBar.RowSpacing = 4;
                LongDocInputCardContent.Margin = new Thickness(4);
                LongDocOutputCard.Margin = new Thickness(0, 2, 0, 0);
                LongDocOutputCardContent.Margin = new Thickness(4);
                LongDocHistoryExpander.Margin = new Thickness(0, 8, 0, 0);

                PinButton.Width = 32;
                PinButton.Height = 32;
                OcrButton.Width = 32;
                OcrButton.Height = 32;
                // Never compact-shrink: it would leave the gear inset next to its 32px neighbours.
                SettingsButton.Width = 32;
                SettingsButton.Height = 32;
                SwapLanguageButton.Width = 32;
                SwapLanguageButton.Height = 32;
                SourcePlayButton.Width = 24;
                SourcePlayButton.Height = 24;
                SourcePlayIcon.FontSize = 12;
                TranslateButton.Margin = new Thickness(0);
                LongDocTranslateButton.Margin = new Thickness(0);
                return;
            }

            MainHeader.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 0, 6);
            QuickContentGrid.Padding = new Thickness(0);
            LongDocContentGrid.Padding = new Thickness(0);
            ActionBarWide.Margin = compact ? new Thickness(0) : new Thickness(0, 4, 0, 4);

            QuickInputCard.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 0, 4);
            QuickOutputCard.Margin = new Thickness(0);
            QuickInputCardContent.Margin = new Thickness(0);
            QuickOutputCardContent.Margin = new Thickness(0);
            QuickInputHeaderRow.Height = compact ? new GridLength(0) : GridLength.Auto;

            LongDocInputCard.Margin = new Thickness(0, 0, 0, 4);
            LongDocControlBar.Margin = new Thickness(0, 4, 0, 4);
            LongDocControlBar.RowSpacing = 4;
            LongDocInputCardContent.Margin = new Thickness(0);
            LongDocOutputCard.Margin = new Thickness(0);
            LongDocOutputCardContent.Margin = new Thickness(0);
            LongDocHistoryExpander.Margin = new Thickness(0, 8, 0, 0);

            PinButton.Width = 32;
            PinButton.Height = 32;
            OcrButton.Width = 32;
            OcrButton.Height = 32;
            // Never compact-shrink: it would leave the gear inset next to its 32px neighbours.
            SettingsButton.Width = 32;
            SettingsButton.Height = 32;
            SwapLanguageButton.Width = 32;
            SwapLanguageButton.Height = 32;
            SourcePlayButton.Width = 24;
            SourcePlayButton.Height = 24;
            SourcePlayIcon.FontSize = 12;
            TranslateButton.Margin = new Thickness(4, 0, 0, 0);
            LongDocTranslateButton.Margin = new Thickness(0);
        }

        private void ApplyMainWindowBorderChrome(bool minimal)
        {
            if (minimal)
            {
                Background = ThemeResourceService.GetBrush("ApplicationPageBackgroundThemeBrush")
                    ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                MainWindowBorder.Background = null;
                MainWindowBorder.BorderBrush = null;
                MainWindowBorder.BorderThickness = new Thickness(0);
                MainWindowBorder.CornerRadius = new CornerRadius(0);
                MainWindowBorder.Padding = new Thickness(0);
                ApplyMainInputChrome(minimal, IsCompactChrome);
                return;
            }

            Background = CreateThemeBrush("FloatingWindowBackgroundColor")
                ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            MainWindowBorder.Background = CreateThemeBrush("FloatingWindowBackgroundColor");
            MainWindowBorder.BorderBrush = CreateThemeBrush("MainBorderColor");
            MainWindowBorder.BorderThickness = new Thickness(0);
            MainWindowBorder.CornerRadius = new CornerRadius(0);
            MainWindowBorder.Padding = ThemeResourceService.GetResourceOrDefault(
                "FloatingWindowContentPadding",
                this,
                new Thickness(8));
            ApplyMainInputChrome(minimal, IsCompactChrome);
        }

        private void ApplyMainInputChrome(bool minimal, bool compact)
        {
            // The template animates ContentElement.Foreground for hover/focus,
            // overriding TextBox.Foreground. Refresh their shared local brush in
            // place so cached visual states cannot retain a different palette.
            if (ThemeResourceService.GetColor("QueryTextColor", this) is { } textColor &&
                InputTextBox.Resources["TextControlForeground"] is SolidColorBrush textForeground)
            {
                textForeground.Color = textColor;
                InputTextBox.Foreground = textForeground;
            }

            if (minimal)
            {
                var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                InputTextContainer.Background = transparent;
                InputTextContainer.BorderBrush = transparent;
                InputTextContainer.BorderThickness = new Thickness(0);
                InputTextContainer.CornerRadius = new CornerRadius(0);
                InputTextContainer.Padding = new Thickness(0);
                InputTextContainer.Margin = compact ? new Thickness(0) : new Thickness(0, 4, 0, 0);
                InputTextBox.Background = transparent;
                InputTextBox.BorderBrush = transparent;
                InputTextBox.BorderThickness = new Thickness(0);
                InputTextBox.CornerRadius = new CornerRadius(0);
                InputTextBox.Padding = new Thickness(8);
                SetTextBoxChromeResources(InputTextBox, transparent, transparent);
                return;
            }

            var textBackground = CreateThemeBrush("FloatingInputBackgroundColor")
                ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var textBorder = CreateThemeBrush("FloatingInputBorderColor")
                ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var placeholderForeground = ThemeResourceService.GetBrush("TextControlPlaceholderForeground", this)
                ?? ThemeResourceService.GetBrush("TextFillColorTertiaryBrush", this);
            var transparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            InputTextContainer.Background = textBackground;
            InputTextContainer.BorderBrush = textBorder;
            InputTextContainer.BorderThickness = new Thickness(1);
            InputTextContainer.CornerRadius = ThemeResourceService.GetResourceOrDefault(
                "FloatingInputCornerRadius",
                this,
                new CornerRadius(18));
            InputTextContainer.Padding = ThemeResourceService.GetResourceOrDefault(
                "FloatingInputPadding",
                this,
                new Thickness(6, 4, 6, 4));
            InputTextContainer.Margin = compact ? new Thickness(0) : new Thickness(0, 3, 0, 0);

            InputTextBox.Background = textBackground;
            InputTextBox.BorderBrush = transparentBrush;
            InputTextBox.BorderThickness = new Thickness(0);
            InputTextBox.CornerRadius = new CornerRadius(0);
            InputTextBox.Padding = new Thickness(0);
            if (placeholderForeground is not null)
            {
                InputTextBox.PlaceholderForeground = placeholderForeground;
            }

            SetTextBoxChromeResources(InputTextBox, textBackground, transparentBrush);
        }

        private void RefreshMainControlChrome()
        {
            if (MinimalThemeService.IsActive)
            {
                ClearMainControlChromeOverrides();
                return;
            }

            var pageBackground = CreateThemeBrush("FloatingWindowBackgroundColor")
                ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var pageBorder = CreateThemeBrush("MainBorderColor");
            var cardBackground = CreateThemeBrush("EasydictCardBackgroundColor");
            var cardBorder = CreateThemeBrush("EasydictCardBorderColor");
            var comboBackground = CreateThemeBrush("EasydictCardBackgroundColor");
            var comboHoverBackground = CreateThemeBrush("FloatingInputBackgroundColor");
            var comboForeground = CreateThemeBrush("QueryTextColor");
            var comboBorder = CreateThemeBrush("FloatingInputBorderColor");
            var foreground = CreateThemeBrush("QueryTextColor");
            var secondaryForeground = CreateThemeBrush("ServiceResultHeaderSecondaryForegroundColor");
            var iconForeground = CreateThemeBrush("FloatingIconForegroundColor");

            Background = pageBackground;
            MainWindowBorder.Background = pageBackground;
            MainWindowBorder.BorderBrush = pageBorder;

            ApplyHeaderChrome(foreground, secondaryForeground ?? iconForeground);
            ApplyCardChrome(QuickInputCard, cardBackground, cardBorder);
            ApplyCardChrome(QuickOutputCard, cardBackground, cardBorder);
            ApplyCardChrome(LongDocInputCard, cardBackground, cardBorder);
            ApplyCardChrome(LongDocOutputCard, cardBackground, cardBorder);

            ApplyComboBoxChrome(SourceLangCombo, comboBackground, comboHoverBackground, comboForeground, comboBorder);
            ApplyComboBoxChrome(TargetLangCombo, comboBackground, comboHoverBackground, comboForeground, comboBorder);
            ApplyComboBoxChrome(LongDocSourceLangCombo, comboBackground, comboHoverBackground, comboForeground, comboBorder);
            ApplyComboBoxChrome(LongDocTargetLangCombo, comboBackground, comboHoverBackground, comboForeground, comboBorder);
            ApplyComboBoxChrome(LongDocServiceCombo, comboBackground, comboHoverBackground, comboForeground, comboBorder);
            ApplyComboBoxChrome(LongDocInputModeCombo, comboBackground, comboHoverBackground, comboForeground, comboBorder);
            ApplyComboBoxChrome(LongDocOutputModeCombo, comboBackground, comboHoverBackground, comboForeground, comboBorder);
            RefreshLongDocServiceItemChrome();
        }

        private void ClearMainControlChromeOverrides()
        {
            ClearCardChrome(QuickInputCard);
            ClearCardChrome(QuickOutputCard);
            ClearCardChrome(LongDocInputCard);
            ClearCardChrome(LongDocOutputCard);

            ClearComboBoxChrome(SourceLangCombo);
            ClearComboBoxChrome(TargetLangCombo);
            ClearComboBoxChrome(LongDocSourceLangCombo);
            ClearComboBoxChrome(LongDocTargetLangCombo);
            ClearComboBoxChrome(LongDocServiceCombo);
            ClearComboBoxChrome(LongDocInputModeCombo);
            ClearComboBoxChrome(LongDocOutputModeCombo);
            RefreshLongDocServiceItemChrome();

            ModeSelectorButton.ClearValue(Control.ForegroundProperty);
            ModeTitleText.ClearValue(TextBlock.ForegroundProperty);
            ModeChevronIcon.ClearValue(FontIcon.ForegroundProperty);
            ModeSubtitle.ClearValue(TextBlock.ForegroundProperty);
            LangHelpIcon.ClearValue(FontIcon.ForegroundProperty);
            InputHelpIcon.ClearValue(FontIcon.ForegroundProperty);
        }

        private void ApplyHeaderChrome(Brush? foreground, Brush? secondaryForeground)
        {
            if (foreground is not null)
            {
                ModeSelectorButton.Foreground = foreground;
                ModeTitleText.Foreground = foreground;
            }

            if (secondaryForeground is not null)
            {
                ModeChevronIcon.Foreground = secondaryForeground;
                ModeSubtitle.Foreground = secondaryForeground;
                LangHelpIcon.Foreground = secondaryForeground;
                InputHelpIcon.Foreground = secondaryForeground;
            }
        }

        private Brush? CreateThemeBrush(string colorKey)
        {
            return ThemeResourceService.GetColor(colorKey, this) is { } color
                ? new SolidColorBrush(color)
                : null;
        }

        private static void ApplyCardChrome(Border card, Brush? background, Brush? border)
        {
            if (background is not null)
            {
                card.Background = background;
            }

            if (border is not null)
            {
                card.BorderBrush = border;
            }
        }

        private static void ClearCardChrome(Border card)
        {
            card.ClearValue(Border.BackgroundProperty);
            card.ClearValue(Border.BorderBrushProperty);
        }

        private static void ApplyComboBoxChrome(
            ComboBox comboBox,
            Brush? background,
            Brush? hoverBackground,
            Brush? foreground,
            Brush? border)
        {
            if (background is not null)
            {
                comboBox.Background = background;
            }

            if (foreground is not null)
            {
                comboBox.Foreground = foreground;
            }

            if (border is not null)
            {
                comboBox.BorderBrush = border;
            }

            SetResourceIfNotNull(comboBox.Resources, "ComboBoxBackground", background);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxBackgroundPointerOver", hoverBackground ?? background);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxBackgroundFocused", background);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxForeground", foreground);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxForegroundPointerOver", foreground);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxForegroundFocused", foreground);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxBorderBrush", border);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxBorderBrushPointerOver", border);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxBorderBrushFocused", border);

            SetResourceIfNotNull(comboBox.Resources, "ComboBoxItemForeground", foreground);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxItemForegroundPointerOver", foreground);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxItemForegroundPressed", foreground);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxItemForegroundSelected", foreground);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxItemForegroundSelectedPointerOver", foreground);
            SetResourceIfNotNull(comboBox.Resources, "ComboBoxItemForegroundSelectedPressed", foreground);
        }

        private static void SetResourceIfNotNull(ResourceDictionary resources, string key, object? value)
        {
            if (value is not null)
            {
                resources[key] = value;
            }
        }

        private static void ClearComboBoxChrome(ComboBox comboBox)
        {
            comboBox.ClearValue(Control.BackgroundProperty);
            comboBox.ClearValue(Control.ForegroundProperty);
            comboBox.ClearValue(Control.BorderBrushProperty);

            RemoveResource(comboBox.Resources, "ComboBoxBackground");
            RemoveResource(comboBox.Resources, "ComboBoxBackgroundPointerOver");
            RemoveResource(comboBox.Resources, "ComboBoxBackgroundFocused");
            RemoveResource(comboBox.Resources, "ComboBoxForeground");
            RemoveResource(comboBox.Resources, "ComboBoxForegroundPointerOver");
            RemoveResource(comboBox.Resources, "ComboBoxForegroundFocused");
            RemoveResource(comboBox.Resources, "ComboBoxBorderBrush");
            RemoveResource(comboBox.Resources, "ComboBoxBorderBrushPointerOver");
            RemoveResource(comboBox.Resources, "ComboBoxBorderBrushFocused");

            RemoveResource(comboBox.Resources, "ComboBoxItemForeground");
            RemoveResource(comboBox.Resources, "ComboBoxItemForegroundPointerOver");
            RemoveResource(comboBox.Resources, "ComboBoxItemForegroundPressed");
            RemoveResource(comboBox.Resources, "ComboBoxItemForegroundSelected");
            RemoveResource(comboBox.Resources, "ComboBoxItemForegroundSelectedPointerOver");
            RemoveResource(comboBox.Resources, "ComboBoxItemForegroundSelectedPressed");
        }

        private static void RemoveResource(ResourceDictionary resources, string key)
        {
            if (resources.ContainsKey(key))
            {
                resources.Remove(key);
            }
        }

        private static void SetTextBoxChromeResources(TextBox textBox, Brush background, Brush border)
        {
            textBox.Resources["TextControlBackground"] = background;
            textBox.Resources["TextControlBackgroundPointerOver"] = background;
            textBox.Resources["TextControlBackgroundFocused"] = background;
            textBox.Resources["TextControlBorderBrush"] = border;
            textBox.Resources["TextControlBorderBrushPointerOver"] = border;
            textBox.Resources["TextControlBorderBrushFocused"] = border;
        }

        private void ApplyStatusChrome()
        {
            StatusText.Text = MinimalThemeService.IsActive
                ? _lastStatusText.ToUpperInvariant()
                : _lastStatusText;

            if (SettingsService.Instance.CompactMode && !MinimalThemeService.IsActive)
            {
                SetStatusIndicatorWanted(_lastStatusConnected == false);
                if (_lastStatusConnected != false)
                {
                    return;
                }
            }

            if (MinimalThemeService.IsActive)
            {
                SetStatusIndicatorWanted(_lastStatusConnected == false);
                StatusDot.Visibility = Visibility.Collapsed;
                StatusText.Foreground = ThemeResourceService.GetBrush("TextFillColorPrimaryBrush")
                    ?? ThemeResourceService.GetBrush("ButtonForeground");
                StatusIndicator.Background = ThemeResourceService.GetBrush("CardBackgroundFillColorDefaultBrush")
                    ?? ThemeResourceService.GetBrush("ApplicationPageBackgroundThemeBrush");
                StatusIndicator.BorderBrush = ThemeResourceService.GetBrush("ControlStrokeColorDefaultBrush")
                    ?? ThemeResourceService.GetBrush("MainBorderBrush");
                StatusIndicator.BorderThickness = new Thickness(1);
                return;
            }

            SetStatusIndicatorWanted(true);
            StatusDot.Visibility = Visibility.Visible;
            var statusForeground = ThemeResourceService.GetBrush("StatusIndicatorForegroundBrush", this)
                ?? ThemeResourceService.GetBrush("AccentTextFillColorPrimaryBrush", this)
                ?? ThemeResourceService.GetBrush("AccentForegroundBrush", this)
                ?? ThemeResourceService.GetBrush("ButtonForeground", this);
            if (statusForeground is not null)
            {
                StatusText.Foreground = statusForeground;
                StatusDot.Fill = statusForeground;
            }
            StatusIndicator.BorderBrush = ThemeResourceService.GetBrush("ControlStrokeColorDefaultBrush", this);
            StatusIndicator.BorderThickness = ThemeResourceService.GetResourceOrDefault(
                "EasydictIconButtonBorderThickness",
                this,
                new Thickness(0));

            if (_lastStatusConnected == true)
            {
                StatusIndicator.Background = ThemeResourceService.GetBrush("StatusConnectedBrush", this);
            }
            else if (_lastStatusConnected == false)
            {
                StatusIndicator.Background = ThemeResourceService.GetBrush("StatusErrorBrush", this);
            }
            else
            {
                StatusIndicator.Background = ThemeResourceService.GetBrush("StatusDisconnectedBrush", this);
            }
        }

        private void SetStatusSummary(string text, bool important = false)
        {
            _lastStatusSummaryText = text;
            _lastStatusSummaryIsImportant = important;
            ApplyStatusSummaryChrome();
        }

        private void ApplyStatusSummaryChrome()
        {
            StatusSummaryText.Text = _lastStatusSummaryText;
            StatusSummaryText.Visibility = string.IsNullOrEmpty(_lastStatusSummaryText) ? Visibility.Collapsed : Visibility.Visible;
            ApplyQuickFooterChrome(IsCompactChrome);
        }

        private void ApplyQuickFooterChrome(bool compact)
        {
            if (!compact)
            {
                QuickFooterGrid.Visibility = Visibility.Visible;
                QuickFooterGrid.Margin = new Thickness(0, 4, 0, 0);
                return;
            }

            var showFooter = !string.IsNullOrEmpty(_lastStatusSummaryText)
                || LocalModelPreparationProgressPanel.Visibility == Visibility.Visible;
            QuickFooterGrid.Visibility = showFooter ? Visibility.Visible : Visibility.Collapsed;
            QuickFooterGrid.Margin = showFooter ? new Thickness(0, 2, 0, 0) : new Thickness(0);
        }

        private void ShowLocalModelPreparationProgress(string resourceKey)
        {
            ShowLocalModelPreparationProgress(
                PhiSilicaModelPreparationCoordinator.Instance.CreatePreparingSnapshot(resourceKey));
        }

        private void ShowLocalModelPreparationProgress(PhiSilicaModelPreparationSnapshot snapshot)
        {
            LocalModelPreparationStatusText.Text = PhiSilicaModelPreparationProgressFormatter.FormatText(snapshot);
            _localModelPreparationLastProgressPercent = PhiSilicaModelPreparationProgressFormatter.MergeProgressPercent(
                _localModelPreparationLastProgressPercent,
                snapshot.ProgressPercent);
            if (_localModelPreparationLastProgressPercent is { } percent)
            {
                LocalModelPreparationProgressBar.IsIndeterminate = false;
                LocalModelPreparationProgressBar.Value = percent;
            }
            else
            {
                LocalModelPreparationProgressBar.IsIndeterminate = true;
            }
            LocalModelPreparationProgressPanel.Visibility = Visibility.Visible;
            ApplyQuickFooterChrome(IsCompactChrome);
        }

        private void HideLocalModelPreparationProgress()
        {
            LocalModelPreparationProgressPanel.Visibility = Visibility.Collapsed;
            LocalModelPreparationStatusText.Text = string.Empty;
            _localModelPreparationLastProgressPercent = null;
            ApplyQuickFooterChrome(IsCompactChrome);
        }

        private void SyncLocalModelPreparationProgressFromCoordinator()
        {
            var snapshot = PhiSilicaModelPreparationCoordinator.Instance.CurrentSnapshot;
            if (snapshot.IsPreparing)
            {
                ShowLocalModelPreparationProgress(snapshot);
                return;
            }

            HideLocalModelPreparationProgress();
        }

        private void OnPhiSilicaPreparationProgressChanged(
            object? sender,
            PhiSilicaModelPreparationSnapshot snapshot)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing || !_isLoaded)
                {
                    return;
                }

                if (snapshot.IsPreparing)
                {
                    ShowLocalModelPreparationProgress(snapshot);
                }
                else
                {
                    HideLocalModelPreparationProgress();
                }
            });
        }

        private void ApplyTranslateButtonsChrome()
        {
            _translateButtonDefaultContent ??= TranslateButton.Content;
            _longDocTranslateButtonDefaultContent ??= LongDocTranslateButton.Content;

            var minimal = MinimalThemeService.IsActive;
            var text = _isQuerying
                ? LocalizationService.Instance.GetString("Cancel")
                : LocalizationService.Instance.GetString("TranslateTooltip");
            if (string.IsNullOrWhiteSpace(text) || text == "TranslateTooltip")
            {
                text = _isQuerying ? "Cancel" : "Translate";
            }

            ApplyTranslateButtonChrome(
                TranslateButton,
                _translateButtonDefaultContent,
                minimal,
                text,
                normalWidth: 40,
                normalHeight: 40);
            ApplyTranslateButtonChrome(
                LongDocTranslateButton,
                _longDocTranslateButtonDefaultContent,
                minimal,
                _isLongDocTranslating ? "Cancel" : "Translate",
                normalWidth: 40,
                normalHeight: 40);
        }

        private static void ApplyTranslateButtonChrome(
            Button button,
            object? normalContent,
            bool minimal,
            string text,
            double normalWidth,
            double normalHeight)
        {
            AutomationProperties.SetName(button, text);
            if (minimal)
            {
                button.Content = text;
                button.Width = double.NaN;
                button.Height = 32;
                button.MinWidth = 72;
                button.Padding = new Thickness(10, 4, 10, 4);
                button.Background = ThemeResourceService.GetBrush("ButtonBackground")
                    ?? ThemeResourceService.GetBrush("CardBackgroundFillColorDefaultBrush");
                button.BorderBrush = ThemeResourceService.GetBrush("ButtonBorderBrush")
                    ?? ThemeResourceService.GetBrush("ControlStrokeColorDefaultBrush");
                button.BorderThickness = new Thickness(1);
                button.Foreground = ThemeResourceService.GetBrush("ButtonForeground")
                    ?? ThemeResourceService.GetBrush("TextFillColorPrimaryBrush");
                return;
            }

            button.Content = normalContent;
            button.Width = normalWidth;
            button.Height = normalHeight;
            button.MinWidth = 0;
            button.Padding = new Thickness(0);
            button.Background = ThemeResourceService.TryGetResource<Brush>(
                "AccentBrush",
                button,
                out var accentBrush)
                ? accentBrush
                : null;
            button.BorderBrush = null;
            button.BorderThickness = new Thickness(0);
            button.Foreground = null;
        }

        private async void OnPageUnloaded(object sender, RoutedEventArgs e)
        {
#if DEBUG
            MemoryDiagnostics.LogSnapshot("MainPage.OnPageUnloaded begin");
            LogObjectState("OnPageUnloaded begin");
#endif
            _isLoaded = false;
            HideSuggestionPopup();
            _suggestionDebounceTimer.Stop();
#if PORTABLE_UPDATE_CHECK
            StopPortableUpdateCheck();
#endif

            SettingsService.Instance.HideEmptyServiceResultsChanged -= OnHideEmptyServiceResultsChanged;

            if (_useMemoryAbVariantB)
            {
                try
                {
                    _isClosing = true;
                    this.ActualThemeChanged -= OnActualThemeChanged;
                    PhiSilicaModelPreparationCoordinator.Instance.ProgressChanged -= OnPhiSilicaPreparationProgressChanged;
                    App.ClipboardTextReceived -= OnClipboardTextReceived;
                    await CleanupResourcesAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[MainPage] OnPageUnloaded cleanup error: {ex}");
                }
#if DEBUG
                finally
                {
                    MemoryDiagnostics.LogSnapshot("MainPage.OnPageUnloaded complete (B)");
                    LogObjectState("OnPageUnloaded complete (B)");
                }
#endif
                return;
            }

            // With NavigationCacheMode="Enabled", this page instance persists and
            // is reused on GoBack. Don't dispose resources or unsubscribe events —
            // the constructor only runs once.
            CancelTransientQueriesForNavigation();
#if DEBUG
            MemoryDiagnostics.LogSnapshot("MainPage.OnPageUnloaded complete (A cached)");
            LogObjectState("OnPageUnloaded complete (A cached)");
#endif
        }

        private static bool IsMemoryAbVariantB()
        {
            var mode = Environment.GetEnvironmentVariable("EASYDICT_UIA_MEMORY_AB_MODE");
            return string.Equals(mode, "B", StringComparison.OrdinalIgnoreCase);
        }

        private async Task CleanupResourcesAsync()
        {
#if DEBUG
            MemoryDiagnostics.LogSnapshot("MainPage.CleanupResourcesAsync begin");
            LogObjectState("CleanupResourcesAsync begin");
#endif
            CancelTransientQueriesForNavigation();
            ReleaseServiceResultControls();
            _streamingCoalescer?.Dispose();
            _streamingCoalescer = null;
            _longDocumentService?.Dispose();
            _longDocumentService = null;
            _longDocDedupService = null;
            _longDocFeaturesInitialized = false;

            var singleTaskCts = Interlocked.Exchange(ref _longDocSingleTaskCts, null);
            try { singleTaskCts?.Cancel(); } catch (ObjectDisposedException) { }
            singleTaskCts?.Dispose();

            var queueCts = Interlocked.Exchange(ref _longDocQueueCts, null);
            try { queueCts?.Cancel(); } catch (ObjectDisposedException) { }
            queueCts?.Dispose();

            var task = _currentQueryTask;
            var detectionService = _detectionService;

            _currentQueryTask = null;
            _detectionService = null;

            if (task == null || task.IsCompleted)
            {
                detectionService?.Dispose();
#if DEBUG
                MemoryDiagnostics.LogSnapshot("MainPage.CleanupResourcesAsync complete");
                LogObjectState("CleanupResourcesAsync complete");
#endif
                return;
            }

            var waitSucceeded = true;
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(QueryShutdownTimeoutSeconds));
            }
            catch (OperationCanceledException)
            {
                // Expected when query is cancelled.
            }
            catch (TimeoutException)
            {
                waitSucceeded = false;
            }
            catch
            {
                // Faulted query should not block disposal path.
            }

            if (waitSucceeded)
            {
                detectionService?.Dispose();
            }
            else
            {
                _ = task.ContinueWith(
                    _ => detectionService?.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

#if DEBUG
            MemoryDiagnostics.LogSnapshot("MainPage.CleanupResourcesAsync complete");
            LogObjectState("CleanupResourcesAsync complete");
#endif
        }

        private void ApplySettings()
        {
#if DEBUG
            var applySettingsBaseline = MemoryDiagnostics.GetTotalMemoryForDiagnostics();
            MemoryDiagnostics.LogSnapshot("MainPage.ApplySettings begin");
            LogObjectState("ApplySettings begin");
#endif
            _suppressTargetLanguageSelectionChanged = true;
            try
            {
                var targetIndex = LanguageComboHelper.FindLanguageIndex(TargetLangCombo, TranslationLanguage.Auto);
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

#if DEBUG
            MemoryDiagnostics.LogDelta("MainPage.ApplySettings retained after apply", applySettingsBaseline);
            MemoryDiagnostics.LogSnapshot("MainPage.ApplySettings complete");
            LogObjectState("ApplySettings complete");
#endif
        }

        private string BuildStaticUiSettingsSignature()
        {
            var sb = new StringBuilder();
            sb.Append("ui=").Append(LocalizationService.Instance.CurrentLanguage)
                .Append("|minimal=").Append(MinimalThemeService.IsActive ? "1" : "0")
                .Append("|first=").Append(_settings.FirstLanguage)
                .Append("|second=").Append(_settings.SecondLanguage)
                .Append("|selected=");

            foreach (var language in _settings.SelectedLanguages)
            {
                sb.Append(language).Append(',');
            }

            return sb.ToString();
        }

        /// <summary>
        /// Apply localization to all UI elements using LocalizationService.
        /// Also dynamically populates language combo boxes from user's selected languages.
        /// </summary>
        private void ApplyLocalization(bool reinitializeServiceResults = true)
        {
            var loc = LocalizationService.Instance;

            // Populate language combos dynamically from user's selected languages
            _suppressSourceLanguageSelectionChanged = true;
            _suppressTargetLanguageSelectionChanged = true;
            try
            {
                LanguageComboHelper.PopulateSourceCombo(SourceLangCombo, loc);
                LanguageComboHelper.PopulateTargetCombo(TargetLangCombo, loc);

                if (_longDocFeaturesInitialized || _currentMode == QueryMode.LongDocument)
                {
                    PopulateLongDocLanguageCombos(loc);
                }
            }
            finally
            {
                _suppressSourceLanguageSelectionChanged = false;
                _suppressTargetLanguageSelectionChanged = false;
            }

            // Apply mode state (emoji, subtitle, menu item texts)
            ApplyModeState(reinitializeServiceResults: reinitializeServiceResults);

            // Input placeholder
            InputTextBox.PlaceholderText = loc.GetString("InputPlaceholder");

            // Output placeholder
            PlaceholderText.Text = loc.GetString("TranslationPlaceholder");

            SyncLocalModelPreparationProgressFromCoordinator();

            // Tooltips
            var textActionsTooltip = loc.GetStringOrDefault("TextActionsButtonTooltip", "Text actions");
            ToolTipService.SetToolTip(PinButton, loc.GetString("PinWindowTooltip"));
            ToolTipService.SetToolTip(OcrButton, loc.GetString("OcrButtonTooltip"));
            ToolTipService.SetToolTip(TextActionsButton, textActionsTooltip);
            ToolTipService.SetToolTip(SettingsButton, loc.GetString("SettingsTooltip"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PinButton, loc.GetString("PinWindowTooltip"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(OcrButton, loc.GetString("OcrButtonTooltip"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TextActionsButton, textActionsTooltip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SettingsButton, loc.GetString("SettingsTooltip"));
            var historyText = loc.GetString("SavedItemsHistory");
            var favoritesText = loc.GetString("SavedItemsFavorites");
            var savedItemsMoreText = loc.GetString("SavedItemsMore");
            HistoryButtonText.Text = historyText;
            FavoritesButtonText.Text = favoritesText;
            ToolTipService.SetToolTip(HistoryButton, historyText);
            ToolTipService.SetToolTip(FavoritesButton, favoritesText);
            ToolTipService.SetToolTip(SavedItemsMoreButton, savedItemsMoreText);
            AutomationProperties.SetName(HistoryButton, historyText);
            AutomationProperties.SetName(FavoritesButton, favoritesText);
            AutomationProperties.SetName(SavedItemsMoreButton, savedItemsMoreText);
            CompactHistoryMenuItem.Text = historyText;
            CompactFavoritesMenuItem.Text = favoritesText;
            AutomationProperties.SetName(CompactHistoryMenuItem, historyText);
            AutomationProperties.SetName(CompactFavoritesMenuItem, favoritesText);
            ToolTipService.SetToolTip(SwapLanguageButton, loc.GetString("SwapLanguagesTooltip"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SwapLanguageButton, loc.GetString("SwapLanguagesTooltip"));
            var sourcePlayTooltip = loc.GetString("PlaySourceTextTooltip");
            ToolTipService.SetToolTip(SourcePlayButton, sourcePlayTooltip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                SourcePlayButton,
                sourcePlayTooltip);
            ToolTipService.SetToolTip(TranslateButton, loc.GetString("TranslateTooltip"));
            ToolTipService.SetToolTip(SourceLangCombo, loc.GetString("SourceLanguageTooltip"));
            ToolTipService.SetToolTip(TargetLangCombo, loc.GetString("TargetLanguageTooltip"));

            // Help icon tooltips
            ToolTipService.SetToolTip(LangHelpIcon, loc.GetString("LanguagePickerHelpTip"));
            ToolTipService.SetToolTip(InputHelpIcon, loc.GetString("InputHelpTip"));

            // Long doc language combo tooltips
            ToolTipService.SetToolTip(LongDocSourceLangCombo, loc.GetString("SourceLanguageTooltip"));
            ToolTipService.SetToolTip(LongDocTargetLangCombo, loc.GetString("TargetLanguageTooltip"));

            // Long doc service hint (shown as tooltip on 🤖? icon next to service combo)
            ToolTipService.SetToolTip(LongDocServiceHint, loc.GetString("LongDoc_ServiceHint"));

            // Long doc control help icons
            ToolTipService.SetToolTip(LongDocInputModeHint, loc.GetString("LongDoc_InputModeHelpTip"));
            ToolTipService.SetToolTip(LongDocOutputModeHint, loc.GetString("LongDoc_OutputModeHelpTip"));
            ToolTipService.SetToolTip(LongDocConcurrencyHint, loc.GetString("LongDoc_ConcurrencyHelpTip"));
            ToolTipService.SetToolTip(LongDocPageRangeHint, loc.GetString("LongDoc_PageRangeHelpTip"));
        }

        private void PopulateLongDocLanguageCombos(LocalizationService loc)
        {
            // Long Doc language combos default source to Auto and target to user's FirstLanguage.
            LanguageComboHelper.PopulateSourceCombo(LongDocSourceLangCombo, loc);
            LanguageComboHelper.PopulateTargetCombo(
                LongDocTargetLangCombo,
                loc,
                _settings.FirstLanguage,
                includeAuto: false);
        }

        /// <summary>
        /// Apply all UI state for the current mode (emoji, subtitle, content visibility, grammar-specific controls).
        /// </summary>
        private void ApplyModeState(
            bool reinitializeServiceResults = true,
            bool initializeLongDocFeatures = true,
            bool refreshServiceResultChrome = true)
        {
            var loc = LocalizationService.Instance;
            HideSuggestionPopup();

            // Update header emoji
            ModeEmojiIcon.Text = _currentMode switch
            {
                QueryMode.LongDocument => "📄",
                _ => "🌐"
            };

            // Update subtitle
            var compactChrome = IsCompactChrome;
            switch (_currentMode)
            {
                case QueryMode.LongDocument:
                    ModeSubtitle.Text = loc.GetString("Mode_LongDocument") ?? "Long Document";
                    ModeSubtitle.Visibility = compactChrome ? Visibility.Collapsed : Visibility.Visible;
                    break;
                default:
                    ModeSubtitle.Visibility = Visibility.Collapsed;
                    break;
            }

            // Toggle main content areas
            var isLongDoc = _currentMode == QueryMode.LongDocument;
            UpdateLongDocOcrProgressChrome(Volatile.Read(ref _activeOcrOperationToken));
            if (isLongDoc)
            {
                App.CancelHideMainWindowOnDeactivate();
            }

            if (isLongDoc && initializeLongDocFeatures)
            {
                EnsureLongDocFeaturesInitialized();
            }

            AutomationProperties.SetName(
                ModeSelectorButton,
                isLongDoc ? "Mode: Long Document" : "Mode: Translation");
            QuickTranslateContent.Visibility = isLongDoc ? Visibility.Collapsed : Visibility.Visible;
            LongDocContent.Visibility = isLongDoc ? Visibility.Visible : Visibility.Collapsed;

            if (_currentMode == QueryMode.Translation)
            {
                var compact = IsCompactChrome;
                var showSwap = !compact && SettingsService.Instance.ShowSwapButton;
                TargetLangCombo.Visibility = Visibility.Visible;
                SwapLanguageButton.Visibility = showSwap ? Visibility.Visible : Visibility.Collapsed;
                LangHelpIcon.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

                InputTextBox.PlaceholderText = loc.GetString("InputPlaceholder");
                ResultsTitleText.Text = loc.GetString("TranslationResults")
                    ?? "Translation Results";
                PlaceholderText.Text = loc.GetString("TranslationPlaceholder");
                ToolTipService.SetToolTip(TranslateButton, loc.GetString("TranslateTooltip"));
            }

            // Localize menu item texts. Minimal mode avoids emoji decoration.
            var translationText = loc.GetString("QueryMode_Translation") ?? "Quick Translation";
            var longDocText = loc.GetString("Mode_LongDocument") ?? "Long Document";
            if (MinimalThemeService.IsActive)
            {
                ModeTranslationItem.Text = translationText;
                ModeLongDocItem.Text = longDocText;
            }
            else
            {
                ModeTranslationItem.Text = "🌐  " + translationText;
                ModeLongDocItem.Text = "📄  " + longDocText;
            }

            // Re-initialize service results only for explicit mode-state transitions.
            if (reinitializeServiceResults && !isLongDoc)
            {
                InitializeServiceResults(reason: "ApplyModeState");
            }

            ApplyThemeChrome(refreshServiceResults: refreshServiceResultChrome);
        }

        internal async Task<bool> ReturnToQuickTranslationForHotkeyAsync()
        {
            if (!_isLoaded)
            {
                var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                RoutedEventHandler? loadedHandler = null;
                loadedHandler = (_, _) =>
                {
                    Loaded -= loadedHandler;
                    loaded.TrySetResult(true);
                };
                Loaded += loadedHandler;
                if (_isClosing)
                {
                    Loaded -= loadedHandler;
                    return false;
                }
                await loaded.Task;
            }

            var switched = await SwitchModeAsync(QueryMode.Translation);
            if (switched)
            {
                QueueInputFocusAndSelectAll();
            }
            return switched;
        }

        private async Task<bool> SwitchModeAsync(QueryMode newMode)
        {
            if (!_isLoaded || _isClosing)
            {
                return false;
            }

            if (newMode == _currentMode && !_isModeSwitching)
            {
                SyncModeMenuSelection();
                return true;
            }

            if (_isModeSwitching)
            {
                SyncModeMenuSelection();
                return _modeSwitchTarget == newMode && _modeSwitchCompletion is { } pendingSwitch
                    ? await pendingSwitch.Task
                    : false;
            }

            var showLoading = IsTranslationLongDocSwitch(_currentMode, newMode);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _modeSwitchCompletion = completion;
            _modeSwitchTarget = newMode;
            _isModeSwitching = true;
            SetModeSwitchCommandsEnabled(false);

            try
            {
                if (showLoading)
                {
                    await ShowModeSwitchLoadingAsync();
                }

                _currentMode = newMode;
                SyncModeMenuSelection();

                if (showLoading)
                {
                    await ApplyModeStateForModeSwitchAsync(newMode);
                }
                else
                {
                    ApplyModeState();
                }

                if (showLoading)
                {
                    await Task.Delay(ModeSwitchMinimumDurationMs);
                }

                return _currentMode == newMode;
            }
            finally
            {
                if (showLoading)
                {
                    HideModeSwitchLoading();
                }

                SetModeSwitchCommandsEnabled(true);
                _isModeSwitching = false;
                _modeSwitchTarget = null;
                _modeSwitchCompletion = null;
                completion.TrySetResult(_currentMode == newMode);
            }
        }

        private async Task ApplyModeStateForModeSwitchAsync(QueryMode expectedMode)
        {
            var isLongDoc = expectedMode == QueryMode.LongDocument;

            ApplyModeState(
                reinitializeServiceResults: false,
                initializeLongDocFeatures: false,
                refreshServiceResultChrome: false);

            await YieldToDispatcherAsync(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal);
            if (_isClosing || _currentMode != expectedMode)
            {
                return;
            }

            if (isLongDoc)
            {
                EnsureLongDocFeaturesInitialized();

                await YieldToDispatcherAsync(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
                if (_isClosing || _currentMode != expectedMode)
                {
                    return;
                }

                ApplyThemeChrome(refreshServiceResults: false);
                return;
            }

            if (!_preserveServiceProfileForNextQuery)
            {
                InitializeServiceResults(reason: "ApplyModeState");
            }

            await YieldToDispatcherAsync(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
            if (_isClosing || _currentMode != expectedMode)
            {
                return;
            }

            ApplyThemeChrome(refreshServiceResults: true);
        }

        private Task YieldToDispatcherAsync(
            Microsoft.UI.Dispatching.DispatcherQueuePriority priority =
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(priority, () => tcs.TrySetResult()))
            {
                tcs.TrySetResult();
            }

            return tcs.Task;
        }

        private static bool IsTranslationLongDocSwitch(QueryMode currentMode, QueryMode newMode)
        {
            return currentMode != newMode &&
                (currentMode == QueryMode.Translation || currentMode == QueryMode.LongDocument) &&
                (newMode == QueryMode.Translation || newMode == QueryMode.LongDocument);
        }

        private async Task ShowModeSwitchLoadingAsync()
        {
            ModeSwitchLoadingText.Text = LocalizationService.Instance.GetString("StatusInitializing") ?? "Loading...";
            ModeSwitchLoadingOverlay.Opacity = 1;
            ModeSwitchLoadingOverlay.Visibility = Visibility.Visible;
            ModeSwitchLoadingRing.IsActive = true;

            await Task.Delay(ModeSwitchRenderDelayMs);
        }

        private void HideModeSwitchLoading()
        {
            ModeSwitchLoadingRing.IsActive = false;
            ModeSwitchLoadingOverlay.Opacity = 0;
            ModeSwitchLoadingOverlay.Visibility = Visibility.Collapsed;
        }

        private void SetModeSwitchCommandsEnabled(bool isEnabled)
        {
            ModeTranslationItem.IsEnabled = isEnabled;
            ModeLongDocItem.IsEnabled = isEnabled;
        }

        private void SyncModeMenuSelection()
        {
            ModeTranslationItem.IsChecked = _currentMode == QueryMode.Translation;
            ModeLongDocItem.IsChecked = _currentMode == QueryMode.LongDocument;
        }

        private void OnClipboardTextReceived(string text)
        {
            if (_isClosing)
            {
                return;
            }

            // Skip clipboard auto-translate if specialized windows (Mini or Fixed) are currently active.
            // This prevents the Main Window from stealing focus or interfering when the user 
            // uses a hotkey that simulates Ctrl+C to trigger the specialized windows.
            if (MiniWindowService.Instance.IsVisible || FixedWindowService.Instance.IsVisible)
            {
                Debug.WriteLine("[MainPage] Specialized window is visible, skipping clipboard auto-translate in Main Window");
                return;
            }

            // Advance the request version as soon as clipboard input arrives so it invalidates
            // external queries already waiting for a mode transition, even before this callback
            // reaches the UI dispatcher.
            var requestVersion = _externalTranslationRequests.Begin();
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (_isClosing || !_externalTranslationRequests.IsCurrent(requestVersion))
                {
                    return;
                }

                SetExternalLoading(false);
                await _externalTranslationRequests.RunLatestAsync(
                    requestVersion,
                    () => EnsureTranslationModeForExternalQueryAsync(requestVersion),
                    () =>
                    {
                        if (!_isLoaded || _isClosing)
                        {
                            return;
                        }

                        ResetServiceProfileForExternalQuery();
                        InputTextBox.Text = text;
                        _ = StartQueryTrackedAsync(QuerySourceKind.Clipboard);
                    });
            });
        }

        private void InitializeTranslationServices()
        {
            try
            {
                UpdateStatus(null, LocalizationService.Instance.GetString("StatusInitializing"));

                var manager = TranslationManagerService.Instance.Manager;

                // DefaultServiceId is now managed centrally by TranslationManagerService
                UpdateStatus(true, LocalizationService.Instance.GetString("StatusReady"));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MainPage] Init error: {ex.Message}");
                UpdateStatus(false, LocalizationService.Instance.GetString("StatusError"));
            }
        }

        /// <summary>
        /// Initialize service result controls based on enabled services.
        /// </summary>
        private void InitializeServiceResults(
            bool skipRebuildWhenDebugFlagSet = false,
            string reason = "Unspecified",
            TranslationManager? fixtureManager = null)
        {
#if DEBUG
            var initializeResultsBaseline = MemoryDiagnostics.GetTotalMemoryForDiagnostics();
            MemoryDiagnostics.LogSnapshot("MainPage.InitializeServiceResults begin");
            LogObjectState($"InitializeServiceResults begin (reason={reason}, allowSkip={skipRebuildWhenDebugFlagSet})");
#endif

            if (skipRebuildWhenDebugFlagSet &&
                IsMainPageResultRebuildDisabledForDebug() &&
                _resultControls.Count > 0 &&
                ResultsPanel.Items.Count > 0)
            {
#if DEBUG
                Debug.WriteLine($"[MainPage] InitializeServiceResults skipped due to EASYDICT_DEBUG_DISABLE_MAINPAGE_RESULT_REBUILD (reason={reason})");
                MemoryDiagnostics.LogSnapshot("MainPage.InitializeServiceResults skipped");
                LogObjectState($"InitializeServiceResults skipped (reason={reason})");
#endif
                return;
            }

            var profileSelection = SelectServiceProfile(_activeFocusedServiceId);
            IEnumerable<string> enabledServices = profileSelection.EnabledServices;
            var enabledQuerySettings = profileSelection.EnabledQuerySettings;

            var manager = fixtureManager ?? TranslationManagerService.Instance.Manager;
            var grammarSourceLanguage = _lastQuickQueryResolution?.EffectiveSourceLanguage
                ?? TranslationLanguage.Auto;
            var descriptors = GetMainWindowServiceResultDescriptors(
                enabledServices,
                enabledQuerySettings,
                manager,
                grammarSourceLanguage);

            if (TryReuseServiceResultControls(descriptors, reason))
            {
#if DEBUG
                MemoryDiagnostics.LogDelta("MainPage.InitializeServiceResults retained after reuse", initializeResultsBaseline);
                MemoryDiagnostics.LogSnapshot("MainPage.InitializeServiceResults reused");
                LogObjectState($"InitializeServiceResults reused (reason={reason})");
#endif
                return;
            }

            ReleaseServiceResultControls();

            // If no result descriptors are available, show mode-specific guidance.
            if (descriptors.Count == 0)
            {
                PlaceholderText.Text = GetEmptyServiceResultsMessage();
                PlaceholderText.Visibility = Visibility.Visible;
#if DEBUG
                MemoryDiagnostics.LogDelta("MainPage.InitializeServiceResults retained after empty rebuild", initializeResultsBaseline);
                MemoryDiagnostics.LogSnapshot("MainPage.InitializeServiceResults complete (empty)");
                LogObjectState($"InitializeServiceResults complete (empty, reason={reason})");
#endif
                return;
            }

            foreach (var descriptor in descriptors)
            {
                var isGrammarCapable = manager.Services.TryGetValue(descriptor.ServiceId, out var service)
                    && GrammarCorrectionServiceAvailability.IsAvailable(service, grammarSourceLanguage);

                var result = new ServiceQueryResult
                {
                    ServiceId = descriptor.ServiceId,
                    ServiceDisplayName = descriptor.DisplayName,
                    EnabledQuery = descriptor.EnabledQuery,
                    IsExpanded = descriptor.EnabledQuery, // Manual-query services start collapsed
                    CurrentMode = _currentQuickQueryMode,
                    IsGrammarCapable = isGrammarCapable,
                    Origin = ServiceOriginHelper.Resolve(service, descriptor.ServiceId),
                };

                _serviceResults.Add(result);
                ServiceResultViewHost.Add(
                    result,
                    _resultControls,
                    ResultsPanel,
                    OnServiceCollapseToggled,
                    OnServiceQueryRequested,
                    this,
                    OnFoundryLocalStartRequested,
                    OnFavoriteRequested);
            }

            ReorderResultsPanel();

            // Hide placeholder since we have services
            PlaceholderText.Text = _currentQuickQueryMode == QueryMode.GrammarCorrection
                ? LocalizationService.Instance.GetString("GrammarPlaceholder")
                : LocalizationService.Instance.GetString("TranslationPlaceholder");
            PlaceholderText.Visibility = Visibility.Collapsed;

#if DEBUG
            MemoryDiagnostics.LogDelta("MainPage.InitializeServiceResults retained after rebuild", initializeResultsBaseline);
            MemoryDiagnostics.LogSnapshot("MainPage.InitializeServiceResults complete");
            LogObjectState($"InitializeServiceResults complete (reason={reason})");
#endif
        }

        private string GetEmptyServiceResultsMessage()
        {
            return _currentQuickQueryMode == QueryMode.GrammarCorrection
                ? LocalizationService.Instance.GetString("GrammarPlaceholder")
                : LocalizationService.Instance.GetString("NoServicesEnabled");
        }

        private List<ServiceResultDescriptor> GetMainWindowServiceResultDescriptors(
            IEnumerable<string> enabledServices,
            IReadOnlyDictionary<string, bool> enabledQuerySettings,
            TranslationManager manager,
            TranslationLanguage grammarSourceLanguage)
        {
            var descriptors = new List<ServiceResultDescriptor>();

            foreach (var serviceId in enabledServices)
            {
                if (!ServiceResultAvailability.IsAvailableInBuild(serviceId, _settings.AiServiceProfiles))
                {
                    continue;
                }

                var displayName = serviceId;
                if (manager.Services.TryGetValue(serviceId, out var service))
                {
                    displayName = service.DisplayName;

                    // In grammar correction, only show services that can correct grammar.
                    if (_currentQuickQueryMode == QueryMode.GrammarCorrection &&
                        !GrammarCorrectionServiceAvailability.IsAvailable(service, grammarSourceLanguage))
                    {
                        continue;
                    }
                }
                else if (_currentQuickQueryMode == QueryMode.GrammarCorrection)
                {
                    continue;
                }

                // Get EnabledQuery setting (default true if not found)
                var enabledQuery = ServiceQuerySelection.IsEnabled(
                    serviceId, ServiceOriginHelper.Resolve(service, serviceId), enabledQuerySettings);
                descriptors.Add(new ServiceResultDescriptor(serviceId, displayName, enabledQuery));
            }

            return descriptors;
        }

        private bool TryReuseServiceResultControls(
            IReadOnlyList<ServiceResultDescriptor> descriptors,
            string reason)
        {
            if (_useMemoryAbVariantB ||
                descriptors.Count == 0 ||
                _serviceResults.Count != descriptors.Count ||
                _resultControls.Count != descriptors.Count ||
                ResultsPanel.Items.Count != descriptors.Count)
            {
                return false;
            }

            for (var i = 0; i < descriptors.Count; i++)
            {
                var descriptor = descriptors[i];
                var current = _serviceResults[i];
                if (!string.Equals(current.ServiceId, descriptor.ServiceId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(current.ServiceDisplayName, descriptor.DisplayName, StringComparison.Ordinal) ||
                    current.EnabledQuery != descriptor.EnabledQuery)
                {
                    return false;
                }
            }

            foreach (var serviceResult in _serviceResults)
            {
                serviceResult.CurrentMode = _currentQuickQueryMode;
                RefreshServiceResultView(serviceResult);
            }

            ReorderResultsPanel();

            PlaceholderText.Text = _currentQuickQueryMode == QueryMode.GrammarCorrection
                ? LocalizationService.Instance.GetString("GrammarPlaceholder")
                : LocalizationService.Instance.GetString("TranslationPlaceholder");
            PlaceholderText.Visibility = Visibility.Collapsed;

#if DEBUG
            Debug.WriteLine($"[MainPage] InitializeServiceResults reused cached controls (reason={reason})");
#endif
            return true;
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
                this,
                OnFoundryLocalStartRequested,
                OnFavoriteRequested);

            ReorderResultsPanel();
        }

        private void ReleaseServiceResultControls(bool clearResults = true)
        {
#if DEBUG
            MemoryDiagnostics.LogSnapshot("MainPage.ReleaseServiceResultControls begin");
            LogObjectState("ReleaseServiceResultControls begin");
#endif

            ServiceResultViewHost.Release(
                _resultControls,
                ResultsPanel,
                OnServiceCollapseToggled,
                OnServiceQueryRequested,
                OnFoundryLocalStartRequested,
                OnFavoriteRequested);

            if (clearResults)
            {
                _serviceResults.Clear();
            }

#if DEBUG
            MemoryDiagnostics.LogSnapshot("MainPage.ReleaseServiceResultControls complete");
            LogObjectState("ReleaseServiceResultControls complete");
#endif
        }

        private void OnQuickTranslateContentViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            if (SuggestionPopup.IsOpen)
            {
                HideSuggestionPopup();
            }

            // Skip intermediate frames from inertia / streaming-driven layout passes.
            // Sticky header repositioning needs TransformToVisual per result control,
            // and during streaming the ScrollViewer fires ViewChanged at every layout
            // invalidation — collapsing those into final-frame-only avoids saturating
            // the UI thread.
            if (e.IsIntermediate)
            {
                return;
            }

            ServiceResultViewHost.UpdateStickyHeaders(_resultControls, _quickWideLayout ? QuickResultsScrollViewer : QuickTranslateContent);
        }

        /// <summary>
        /// Handle collapse/expand toggle from a service result item.
        /// </summary>
        private void OnServiceCollapseToggled(object? sender, ServiceQueryResult result)
        {
            // Optional: could trigger layout update if needed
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
                pinGrammarCapable: _currentQuickQueryMode == QueryMode.GrammarCorrection);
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
            });
        }

        private void RefreshServiceResultView(ServiceQueryResult serviceResult)
        {
            ServiceResultViewHost.Refresh(_resultControls, serviceResult);
        }

        private async Task<TranslationLanguage> DetectSourceLanguageForQueryAsync(
            string inputText,
            LanguageDetectionService detectionService,
            CancellationToken ct)
        {
            var sourceLanguage = GetSourceLanguage();
            if (sourceLanguage != TranslationLanguage.Auto)
            {
                _detectionWarning?.Reset();
                DetectedLanguageText.Visibility = Visibility.Collapsed;
                return sourceLanguage;
            }

            if (GetTargetLanguage() == TranslationLanguage.Auto)
            {
                _detectionWarning?.Reset();
                var local = detectionService.TryDetectLocally(inputText) ?? TranslationLanguage.Auto;
                UpdateDetectedLanguageDisplay(local);
                return local;
            }

            var requiresReliableDetection = GetTargetLanguage() != TranslationLanguage.Auto;
            var detectedLanguage = await DetectAutoSourceLanguageAsync(
                inputText,
                detectionService,
                ct,
                allowMinimalTimeout: !requiresReliableDetection);
            UpdateDetectedLanguageDisplay(detectedLanguage);
            return detectedLanguage;
        }

        private Task<TranslationLanguage> DetectAutoSourceLanguageAsync(
            string inputText,
            LanguageDetectionService detectionService,
            CancellationToken ct,
            bool allowMinimalTimeout = true)
        {
            return DetectionWarning.DetectAsync(detectionService, inputText, ct,
                MinimalThemeService.IsActive && allowMinimalTimeout ? MinimalLanguageDetectionTimeout : null);
        }

        private MainPageServiceRoutingPolicy.Selection SelectServiceProfile(string? focusedServiceId = null) =>
            MainPageServiceRoutingPolicy.Select(
                _serviceProfile,
                _settings.MainWindowEnabledServices,
                _settings.MainWindowServiceEnabledQuery,
                _settings.MiniWindowEnabledServices,
                _settings.MiniWindowServiceEnabledQuery,
                _settings.FixedWindowEnabledServices,
                _settings.FixedWindowServiceEnabledQuery,
                focusedServiceId);

        private bool HasEnabledGrammarCorrectionService(
            TranslationLanguage sourceLanguage,
            string? focusedServiceId = null)
        {
            var manager = TranslationManagerService.Instance.Manager;
            var profileSelection = SelectServiceProfile(focusedServiceId);
            return MainPageServiceRoutingPolicy.HasAvailableGrammarCorrectionService(
                profileSelection,
                focusedServiceId,
                serviceId => manager.Services.TryGetValue(serviceId, out var service)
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
            bool reinitializeServiceResults,
            string reason)
        {
            var previousMode = _currentQuickQueryMode;
            _lastQuickQueryResolution = resolution;
            _currentQuickQueryMode = resolution.EffectiveMode;
            _showingGrammarFallbackNotice = resolution.GrammarCorrectionFallback;

            var loc = LocalizationService.Instance;
            ResultsTitleText.Text = _currentQuickQueryMode == QueryMode.GrammarCorrection
                ? loc.GetString("ResultsTitle_Grammar")
                : loc.GetString("TranslationResults");
            PlaceholderText.Text = _currentQuickQueryMode == QueryMode.GrammarCorrection
                ? loc.GetString("GrammarPlaceholder")
                : loc.GetString("TranslationPlaceholder");

            var translateTooltip = _currentQuickQueryMode == QueryMode.GrammarCorrection
                ? loc.GetString("TranslateButton_Grammar_Tooltip")
                : loc.GetString("TranslateTooltip");
            ToolTipService.SetToolTip(TranslateButton, translateTooltip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TranslateButton, translateTooltip);

            if (reinitializeServiceResults && previousMode != _currentQuickQueryMode)
            {
                InitializeServiceResults(reason: reason);
            }
            else
            {
                foreach (var serviceResult in _serviceResults)
                {
                    serviceResult.CurrentMode = _currentQuickQueryMode;
                }
            }

            UpdateQuickQueryModeStatus(resolution);
        }

        private void UpdateQuickQueryModeStatus(QuickQueryLanguageResolution resolution)
        {
            if (!_isLoaded || MinimalThemeService.IsActive)
            {
                DetectedLanguageText.Visibility = Visibility.Collapsed;
                return;
            }

            var loc = LocalizationService.Instance;
            if (resolution.GrammarCorrectionFallback)
            {
                DetectedLanguageText.Text = loc.GetStringOrDefault(
                    "GrammarCorrectionFallbackNotice",
                    "No grammar-capable AI service is enabled, so this query fell back to translation. Enable an AI service that supports grammar correction to show correction details when source and target are the same.");
                DetectedLanguageText.Visibility = Visibility.Visible;
                return;
            }

            if (resolution.EffectiveMode == QueryMode.GrammarCorrection)
            {
                DetectedLanguageText.Text = loc.GetStringOrDefault(
                    "GrammarCorrectionActiveNotice",
                    "Grammar check mode: AI correction services will run. Choose a different target language to translate.");
                DetectedLanguageText.Visibility = Visibility.Visible;
                return;
            }

            _showingGrammarFallbackNotice = false;
            UpdateDetectedLanguageDisplay(resolution.EffectiveSourceLanguage);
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

        private void RefreshQuickQueryModePreview()
        {
            if (_currentMode != QueryMode.Translation)
            {
                return;
            }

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
            ApplyQuickQueryResolution(
                resolution,
                reinitializeServiceResults: true,
                reason: "QuickQueryModePreview");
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
            if (_isClosing || _detectionService is null)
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
            var snapshotDraft = _currentSnapshotDraft;

            try
            {
                var ct = cts.Token;

                PhiSilicaModelPreparationPromptResult phiSilicaPromptResult;
                try
                {
                    phiSilicaPromptResult = await PhiSilicaModelPreparationPromptService.PromptAndPrepareIfNeededAsync(
                        [serviceResult],
                        _settings,
                        XamlRoot,
                        ShowDialogAsync,
                        ct,
                        ShowLocalModelPreparationProgress);
                }
                finally
                {
                    SyncLocalModelPreparationProgressFromCoordinator();
                }
                if (phiSilicaPromptResult == PhiSilicaModelPreparationPromptResult.Disabled)
                {
                    InitializeServiceResults(reason: "PhiSilicaDisabled");
                    return;
                }

                if (PhiSilicaModelPreparationPromptService.ShouldSkipServiceForCurrentQuery(serviceResult, phiSilicaPromptResult))
                {
                    return;
                }

                // Mark as loading and queried
                serviceResult.IsLoading = true;
                serviceResult.MarkQueried();
                // Preserve the draft captured when this manual provider request began.

                // Detect language (use cached if available from recent query)
                var queryDiagnostics = new TranslationDiagnostics();
                using var queryDiagnosticCancellation = ct.Register(() => queryDiagnostics.Complete(TranslationDiagnosticStatus.Cancelled));
                using var queryPreparation = queryDiagnostics.Measure(TranslationDiagnosticStage.QueryPreparation);
                if (TranslationManagerService.Instance.Manager.IsStreamingService(serviceResult.ServiceId))
                    serviceResult.Diagnostics = queryDiagnostics;
                var automaticRouter = CreateAutomaticTranslationRouter(inputText, _detectionService, ct);
                TranslationLanguage detectedLanguage;
                using (queryDiagnostics.Measure(TranslationDiagnosticStage.LanguageDetection))
                {
                    detectedLanguage = _lastDetectedLanguage != TranslationLanguage.Auto
                        ? _lastDetectedLanguage
                        : await DetectSourceLanguageForQueryAsync(inputText, _detectionService, ct);
                }
                _lastDetectedLanguage = detectedLanguage;
                QuickQueryLanguageResolution resolution;
                using (queryDiagnostics.Measure(TranslationDiagnosticStage.UiPreparation))
                {
                    resolution = ResolveQuickQueryLanguage(
                        detectedLanguage,
                        HasEnabledGrammarCorrectionService(detectedLanguage, serviceResult.ServiceId));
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
                    await ExecuteGrammarCorrectionForServiceAsync(
                        serviceResult,
                        grammarRequest,
                        snapshotDraft,
                        _serviceResults.IndexOf(serviceResult),
                        ct);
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
                        manager,
                        serviceResult,
                        request,
                        detectedLanguage,
                        targetLanguage,
                        ct,
                        snapshotDraft,
                        _serviceResults.IndexOf(serviceResult));
                }
                else
                {
                    // Run on thread pool to avoid blocking UI thread
                    var result = await Task.Run(
                        () => manager.TranslateAsync(request, ct, serviceResult.ServiceId));
                    snapshotDraft?.TryAddTranslation(
                        serviceResult.ServiceId,
                        serviceResult.ServiceDisplayName,
                        _serviceResults.IndexOf(serviceResult),
                        result);
                    serviceResult.Result = result;
                    serviceResult.IsLoading = false;
                    serviceResult.ApplyAutoCollapseLogic();
                    UpdatePhoneticDeduplication();
                    ReorderResultsPanel();
                    RefreshServiceResultView(serviceResult);
                }
            }
            catch (OperationCanceledException)
            {
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.ClearQueried(); // Allow retry after cancellation
                RefreshServiceResultView(serviceResult);
            }
            catch (TranslationException ex)
            {
                serviceResult.Error = ex;
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.ApplyAutoCollapseLogic();
                RefreshServiceResultView(serviceResult);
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
                RefreshServiceResultView(serviceResult);
            }
            finally
            {
                Interlocked.CompareExchange(ref _manualQueryCts, null, cts);
                cts.Dispose();
                if (snapshotDraft is { HasResults: true })
                {
                    using var recordCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await SavedItemsService.Instance.RecordSnapshotAsync(snapshotDraft, recordCts.Token);
                    await RefreshCurrentQueryFavoriteAsync(snapshotDraft);
                }
            }
        }

        private async void OnFavoriteRequested(object? sender, ServiceQueryResult serviceResult)
        {
            var draft = _currentSnapshotDraft;
            if (draft is null)
            {
                return;
            }

            if (draft.GetResultId(serviceResult.ServiceId) is not { } resultId)
            {
                return;
            }

            try
            {
                var toggle = await SavedItemsService.Instance.ToggleResultFavoriteAsync(draft, resultId);
                foreach (var control in _resultControls.Where(control => ReferenceEquals(control.ServiceResult, serviceResult)))
                {
                    control.SetFavoriteState(isVisible: true, toggle.IsFavorited);
                }
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"[MainPage] Failed to toggle saved result: {exception.Message}");
                SetStatusSummary(
                    $"{LocalizationService.Instance.GetString("StatusError")}: {exception.Message}",
                    important: true);
            }
        }

        private async void OnCurrentQueryFavoriteClicked(object sender, RoutedEventArgs e)
        {
            var draft = _currentSnapshotDraft;
            if (draft is null || !draft.HasResults)
                return;

            CurrentQueryFavoriteButton.IsEnabled = false;
            try
            {
                var toggle = await SavedItemsService.Instance.ToggleQueryFavoriteAsync(draft);
                CurrentQueryFavoriteIcon.Glyph = toggle.IsFavorited ? "\uE735" : "\uE734";
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"[MainPage] Failed to toggle saved query: {exception.Message}");
                SetStatusSummary(
                    $"{LocalizationService.Instance.GetString("StatusError")}: {exception.Message}",
                    important: true);
            }
            finally
            {
                CurrentQueryFavoriteButton.IsEnabled = true;
            }
        }

        private async Task RefreshCurrentQueryFavoriteAsync(QuerySnapshotDraft draft)
        {
            if (_isClosing || !ReferenceEquals(draft, _currentSnapshotDraft))
                return;

            SetCurrentQueryFavoriteAvailable(draft.HasResults && _currentQuickQueryMode != QueryMode.LongDocument);
            if (!draft.HasResults)
                return;

            var states = await SavedItemsService.Instance.TryGetFavoriteStatesAsync(draft.Id);
            if (_isClosing || !ReferenceEquals(draft, _currentSnapshotDraft))
                return;
            if (states is null)
            {
                CurrentQueryFavoriteButton.Visibility = Visibility.Collapsed;
                return;
            }
            CurrentQueryFavoriteIcon.Glyph = states.IsQueryFavorited ? "\uE735" : "\uE734";
        }

        // Keep the favorite button in the layout while it is unavailable so the results
        // title row keeps a stable height. Collapsing it changes the Auto row height and
        // shifts the whole result card up and down as results arrive.
        private void SetCurrentQueryFavoriteAvailable(bool available)
        {
            CurrentQueryFavoriteButton.Visibility = Visibility.Visible;
            CurrentQueryFavoriteButton.Opacity = available ? 1 : 0;
            CurrentQueryFavoriteButton.IsHitTestVisible = available;
            CurrentQueryFavoriteButton.IsTabStop = available;
        }

        private async void OnFoundryLocalStartRequested(object? sender, ServiceQueryResult serviceResult)
        {
            await FoundryLocalRecoveryCoordinator.StartAndRetryAsync(
                serviceResult,
                ct => TranslationManagerService.Instance.PrepareFoundryLocalAsync(ct),
                (_, ct) => OnServiceQueryRequestedAsync(sender, serviceResult),
                RefreshServiceResultView,
                isAborted: () => _isClosing);
        }

        private void UpdateStatus(bool? connected, string text)
        {
            _lastStatusConnected = connected;
            _lastStatusText = text;
            ApplyStatusChrome();
        }

        private void SetLoading(bool loading)
        {
            _isTranslationQueryLoading = loading;
            RefreshLoadingState();
        }

        private void SetExternalLoading(bool loading)
        {
            _isExternalOperationLoading = loading;
            RefreshLoadingState();
        }

        internal static bool IsLoadingState(bool translationQueryLoading, bool externalOperationLoading, int activeOcrOperationToken) =>
            translationQueryLoading || externalOperationLoading || activeOcrOperationToken != 0;

        internal static bool TryClearExternalBusyOperation(ref int activeOperationToken, int operationToken)
        {
            if (operationToken == 0)
            {
                Interlocked.Exchange(ref activeOperationToken, 0);
                return true;
            }

            return Interlocked.CompareExchange(ref activeOperationToken, 0, operationToken) == operationToken;
        }

        private void RefreshLoadingState()
        {
            if (_isClosing) return;

            var activeOcrOperationToken = Volatile.Read(ref _activeOcrOperationToken);
            UpdateLongDocOcrProgressChrome(activeOcrOperationToken);
            var isLoading = IsLoadingState(
                _isTranslationQueryLoading,
                _isExternalOperationLoading,
                activeOcrOperationToken);
#if WINUI_TEST
            CrashDiagnostics.Log(
                $"[UIA] Main button loading state: isLoading={isLoading}; " +
                $"translationQuery={_isTranslationQueryLoading}; externalOperation={_isExternalOperationLoading}; " +
                $"ocrToken={activeOcrOperationToken}");
#endif
            _isQuerying = isLoading;

            var loc = LocalizationService.Instance;
            var translatingStatus = loc.GetString("StatusTranslating");
            var busyStatus = activeOcrOperationToken != 0
                ? loc.GetString("StatusRecognizingText")
                : translatingStatus;
            if (isLoading)
            {
                UpdateStatus(null, busyStatus);
            }
            else if (string.Equals(_lastStatusText, translatingStatus, StringComparison.Ordinal) ||
                     string.Equals(_lastStatusText, loc.GetString("StatusRecognizingText"), StringComparison.Ordinal))
            {
                UpdateStatus(true, loc.GetString("StatusReady"));
            }

            var tooltip = isLoading ? loc.GetString("Cancel") : loc.GetString("TranslateTooltip");
            ToolTipService.SetToolTip(TranslateButton, tooltip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TranslateButton, tooltip);

            // Swap icon: show cancel (X) glyph during query, translate glyph otherwise
            var glyph = isLoading ? "\uE711" : "\uE8C1";
            TranslateIcon.Glyph = glyph;

            // Hide progress rings (cancel icon replaces them)
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;

            ApplyTranslateButtonsChrome();
        }

        private void UpdateLongDocOcrProgressChrome(int operationToken)
        {
            var isVisible = _currentMode == QueryMode.LongDocument && operationToken != 0;
            LongDocOcrProgressPanel.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
            if (!isVisible) return;

            var loc = LocalizationService.Instance;
            LongDocOcrStatusText.Text = loc.GetString("StatusRecognizingText");
            var cancelText = loc.GetString("Cancel");
            LongDocOcrCancelButton.Content = cancelText;
            AutomationProperties.SetName(LongDocOcrCancelButton, $"{cancelText} OCR");
        }

        internal void SyncOcrOperationState(int operationToken)
        {
            Interlocked.Exchange(ref _activeOcrOperationToken, operationToken);
            RefreshLoadingState();
        }

        internal void SetOcrOperationActive(int operationToken, bool active)
        {
            if (active)
            {
                while (true)
                {
                    var current = Volatile.Read(ref _activeOcrOperationToken);
                    if (operationToken <= current) return;
                    if (Interlocked.CompareExchange(ref _activeOcrOperationToken, operationToken, current) == current) break;
                }
            }
            else if (Interlocked.CompareExchange(ref _activeOcrOperationToken, 0, operationToken) != operationToken)
            {
                return;
            }

            SetLoading(_isTranslationQueryLoading);
        }

        /// <summary>
        /// Handle translate button click:
        /// - If a query is in progress, cancel it.
        /// - Otherwise, start a new translation query.
        /// </summary>
        private async void OnTranslateClicked(object sender, RoutedEventArgs e)
        {
            if (_isQuerying)
            {
                var activeOcrOperationToken = Volatile.Read(ref _activeOcrOperationToken);
#if WINUI_TEST
                CrashDiagnostics.Log($"[UIA] Main Cancel clicked; ocrToken={activeOcrOperationToken}");
#endif
                if (activeOcrOperationToken != 0)
                {
                    // OCR owns this Cancel action while recognition is active. Do not also
                    // cancel a separate translation/long-document operation.
                    App.CancelOcrTranslate();
                }
                else
                {
                    CancelCurrentQuery();
                }
                return;
            }

            await StartQueryTrackedAsync();
        }

        /// <summary>
        /// Play the source text using text-to-speech with the detected language voice.
        /// If this button is already playing, stop it instead.
        /// </summary>
        private void OnSourcePlayClicked(object sender, RoutedEventArgs e)
        {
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

        private async void OnInputTextBoxKeyDown(object sender, KeyRoutedEventArgs e)
        {
            var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            var altState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu);
            var isShiftDown = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var isCtrlDown = ctrlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var isAltDown = altState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            if (!isShiftDown && !isCtrlDown && !isAltDown && TryScrollQuickResults(e.Key))
            {
                e.Handled = true;
                return;
            }

            var suggestionCommand = ResolveSuggestionNavigationCommand(
                e.Key,
                SuggestionPopup.IsOpen,
                _isSuggestionNavigationActive,
                _suggestionItems.Count > 0,
                SuggestionListView.SelectedItem is SuggestionItem,
                isShiftDown);

            switch (suggestionCommand)
            {
                case SuggestionNavigationCommand.EnterNavigation:
                    EnterSuggestionNavigationMode();
                    e.Handled = true;
                    return;
                case SuggestionNavigationCommand.ExitNavigation:
                    ExitSuggestionNavigationMode();
                    e.Handled = true;
                    return;
                case SuggestionNavigationCommand.MoveNext:
                    MoveSuggestionSelection(1);
                    e.Handled = true;
                    return;
                case SuggestionNavigationCommand.MovePrevious:
                    MoveSuggestionSelection(-1);
                    e.Handled = true;
                    return;
                case SuggestionNavigationCommand.ApplySelection:
                    e.Handled = true;
                    await ApplySuggestionAsync((SuggestionItem)SuggestionListView.SelectedItem!);
                    return;
                case SuggestionNavigationCommand.HidePopup:
                    HideSuggestionPopup();
                    e.Handled = true;
                    return;
            }

            if (e.Key != VirtualKey.Enter)
            {
                return;
            }

            // Check if Shift or Ctrl is held — allow newline insertion
            if (isShiftDown || isCtrlDown)
            {
                return; // Let the TextBox handle it normally (insert newline)
            }

            // Plain Enter: trigger translation
            e.Handled = true;

            var inputText = InputTextBox.Text;
            var caretIndex = InputTextBox.SelectionStart;
            if (!string.IsNullOrWhiteSpace(inputText) && TryGetWildcardSuggestionToken(inputText, caretIndex, out _))
            {
                _suggestionRequestId++;
                _suggestionDebounceTimer.Stop();
                await ShowWildcardSuggestionsAsync(inputText, caretIndex);
                return;
            }

            HideSuggestionPopup();
            await StartQueryTrackedAsync();
        }

        /// <summary>
        /// Start a new translation query for all enabled services.
        /// Executes translations in parallel for multiple services.
        /// </summary>
        private async Task StartQueryAsync(QuerySourceKind sourceKind = QuerySourceKind.Manual, string? focusedServiceId = null)
        {
            if (_isClosing)
            {
                return;
            }

            if (_preserveServiceProfileForNextQuery)
            {
                _preserveServiceProfileForNextQuery = false;
            }
            else
            {
                _serviceProfile = ServiceProfile.Main;
            }
            _activeFocusedServiceId = focusedServiceId;

            HideSuggestionPopup();

            if (_detectionService is null)
            {
                SetStatusSummary(LocalizationService.Instance.GetString("ServiceNotInitialized"), important: true);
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

            App.NotifyTranslationStarted();

            using var currentCts = new CancellationTokenSource();
            var previousCts = _queryCallbackOwnership.Begin(currentCts);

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
                if (_isClosing) return;

                if (!IsCurrentQuery(currentCts)) return;
                SetLoading(true);
                PrepareServiceResultsForQueryStart();

                // Resolve the effective quick-query mode before prompting services so
                // grammar mode only prepares/runs grammar-capable services.
                var queryDiagnostics = new TranslationDiagnostics();
                using var queryDiagnosticCancellation = ct.Register(() => queryDiagnostics.Complete(TranslationDiagnosticStatus.Cancelled));
                using var queryPreparation = queryDiagnostics.Measure(TranslationDiagnosticStage.QueryPreparation);
                var automaticRouter = CreateAutomaticTranslationRouter(inputText, detectionService, ct);
                queryPreparation.Dispose();
                TranslationLanguage detectedLanguage;
                using (queryDiagnostics.Measure(TranslationDiagnosticStage.LanguageDetection))
                {
                    detectedLanguage = await DetectSourceLanguageForQueryAsync(inputText, detectionService, ct);
                }
                ct.ThrowIfCancellationRequested();
                _lastDetectedLanguage = detectedLanguage;

                var resolution = ResolveQuickQueryLanguage(
                    detectedLanguage,
                    HasEnabledGrammarCorrectionService(detectedLanguage, focusedServiceId));
                using (queryDiagnostics.Measure(TranslationDiagnosticStage.UiPreparation))
                {
                    // Coarse on purpose: mode resolution rebuilds every service row, and the gap
                    // between detection and the network call is otherwise invisible.
                    ApplyQuickQueryResolution(
                        resolution,
                        reinitializeServiceResults: true,
                        reason: "StartQueryModeResolved");

                    // A prior explicit RunService/Bob request may have narrowed the live
                    // rows. Restore the configured Main-window selection before this
                    // ordinary query, even when its mode did not change.
                    InitializeServiceResults(reason: "StartQueryRestoreConfiguredServices");
                    PrepareServiceResultsForQueryStart();

                    var preparedTarget = resolution.EffectiveTargetLanguage;
                    _currentSnapshotDraft = null;
                    SetCurrentQueryFavoriteAvailable(false);
                    CurrentQueryFavoriteIcon.Glyph = "\uE734";
                    if (resolution.GrammarCorrectionFallback && preparedTarget != TranslationLanguage.Auto)
                    {
                        UpdateTargetLanguageSelector(preparedTarget);
                        SetStatusSummary(
                            LocalizationService.Instance.GetString("GrammarCorrectionFallbackNotice"),
                            important: true);
                    }
                }

                ApplyFocusedServiceSelection(focusedServiceId);

                var targetLanguage = resolution.EffectiveTargetLanguage;

                if (_serviceResults.Count == 0)
                {
                    SetStatusSummary(GetEmptyServiceResultsMessage(), important: true);
                    return;
                }

                if (resolution.EffectiveMode == QueryMode.Translation &&
                    targetLanguage == TranslationLanguage.Auto)
                {
                    SetStatusSummary(
                        LocalizationService.Instance.GetString("NoAvailableTargetLanguage"),
                        important: true);
                    ResetAllServiceResultsLoadingState();
                    return;
                }

                PhiSilicaModelPreparationPromptResult phiSilicaPromptResult;
                using (queryDiagnostics.Measure(TranslationDiagnosticStage.UiPreparation))
                {
                    try
                    {
                        phiSilicaPromptResult = await PhiSilicaModelPreparationPromptService.PromptAndPrepareIfNeededAsync(
                            _serviceResults.Where(result => result.EnabledQuery),
                            _settings,
                            XamlRoot,
                            ShowDialogAsync,
                            ct,
                            ShowLocalModelPreparationProgress);
                    }
                    finally
                    {
                        SyncLocalModelPreparationProgressFromCoordinator();
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (phiSilicaPromptResult == PhiSilicaModelPreparationPromptResult.Disabled)
                {
                    InitializeServiceResults(reason: "PhiSilicaDisabled");
                    if (!string.IsNullOrWhiteSpace(focusedServiceId))
                    {
                        ResetAllServiceResultsLoadingState();
                        return;
                    }

                    if (resolution.EffectiveMode == QueryMode.GrammarCorrection &&
                        !HasEnabledGrammarCorrectionService(detectedLanguage, focusedServiceId))
                    {
                        resolution = ResolveQuickQueryLanguage(
                            detectedLanguage,
                            grammarCorrectionAvailable: false);
                        ApplyQuickQueryResolution(
                            resolution,
                            reinitializeServiceResults: true,
                            reason: "GrammarServiceDisabledFallback");
                        ApplyFocusedServiceSelection(focusedServiceId);
                        targetLanguage = resolution.EffectiveTargetLanguage;
                        if (targetLanguage != TranslationLanguage.Auto)
                        {
                            UpdateTargetLanguageSelector(targetLanguage);
                        }
                        SetStatusSummary(
                            LocalizationService.Instance.GetString("GrammarCorrectionFallbackNotice"),
                            important: true);
                    }

                    if (resolution.EffectiveMode == QueryMode.Translation &&
                        targetLanguage == TranslationLanguage.Auto)
                    {
                        SetStatusSummary(
                            LocalizationService.Instance.GetString("NoAvailableTargetLanguage"),
                            important: true);
                        ResetAllServiceResultsLoadingState();
                        return;
                    }

                    if (!_serviceResults.Any(result => result.EnabledQuery))
                    {
                        ResetAllServiceResultsLoadingState();
                        return;
                    }
                }

                using (queryDiagnostics.Measure(TranslationDiagnosticStage.UiPreparation))
                {
                    // The preparation prompt can disable the last grammar service and
                    // change both the query mode and target language.
                    snapshotDraft = new QuerySnapshotDraft(
                        inputText,
                        detectedLanguage.ToIso639(),
                        (automaticRouter is null ? targetLanguage : TranslationLanguage.Auto).ToIso639(),
                        SavedQueryClassifier.Classify(resolution.EffectiveMode, sourceKind),
                        sourceKind,
                        _settings.HistoryEnabled);
                    _currentSnapshotDraft = snapshotDraft;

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

                    // Hide placeholder
                    PlaceholderText.Visibility = Visibility.Collapsed;
                }

                // Route based on effective quick-query mode
                if (resolution.EffectiveMode == QueryMode.GrammarCorrection)
                {
                    queryPreparation.Dispose();
                    foreach (var row in _serviceResults.Where(row => row.EnabledQuery && row.IsGrammarCapable))
                        row.Diagnostics = queryDiagnostics.Fork();
                    await StartGrammarCorrectionInternalAsync(
                        inputText, detectedLanguage, targetLanguage, snapshotDraft, ct,
                        () => IsCurrentQuery(currentCts));
                    return;
                }

                // Execute translation for each enabled service in parallel
                queryPreparation.Dispose();
                var defaultRequest = new TranslationRequest
                {
                    Text = inputText,
                    FromLanguage = detectedLanguage,
                    ToLanguage = targetLanguage,
                    Diagnostics = queryDiagnostics
                };

                // Task returns an execution outcome so neutral info results (for example MDX misses)
                // do not count as failures or successful translations.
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
                            // Streaming path for LLM services
                            var streamedResult = await ExecuteStreamingTranslationForServiceAsync(
                                manager, serviceResult, request, request.FromLanguage, request.ToLanguage, ct, snapshotDraft,
                                _serviceResults.IndexOf(serviceResult), () => IsCurrentQuery(currentCts));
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
                                        if (_isClosing || !IsCurrentQuery(currentCts)) return;
                                        snapshotDraft.TryAddTranslation(
                                            serviceResult.ServiceId,
                                            serviceResult.ServiceDisplayName,
                                            _serviceResults.IndexOf(serviceResult),
                                            preliminary);
                                        serviceResult.Result = preliminary;
                                        serviceResult.IsLoading = false;
                                        serviceResult.ApplyAutoCollapseLogic();
                                        UpdatePhoneticDeduplication();
                                        ReorderResultsPanel();
                                        RefreshServiceResultView(serviceResult);
                                    })));
                            snapshotDraft.TryAddTranslation(
                                serviceResult.ServiceId,
                                serviceResult.ServiceDisplayName,
                                _serviceResults.IndexOf(serviceResult),
                                result);

                            DispatcherQueue.TryEnqueue(() =>
                            {
                                if (_isClosing || !IsCurrentQuery(currentCts)) return;
                                serviceResult.Result = result;
                                serviceResult.IsLoading = false;
                                serviceResult.ApplyAutoCollapseLogic();
                                UpdatePhoneticDeduplication();
                                ReorderResultsPanel();
                                RefreshServiceResultView(serviceResult);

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
                            });

                            outcome = result.ResultKind == TranslationResultKind.Success
                                ? QueryExecutionOutcome.Success
                                : QueryExecutionOutcome.Neutral;
                        }

                        return outcome;
                    }
                    catch (OperationCanceledException)
                    {
                        // Ensure UI state is reset when the operation is cancelled
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_isClosing || !IsCurrentQuery(currentCts)) return;
                            serviceResult.IsLoading = false;
                            serviceResult.IsStreaming = false;
                            serviceResult.ClearQueried();
                            RefreshServiceResultView(serviceResult);
                        });
                        return QueryExecutionOutcome.Cancelled;
                    }
                    catch (TranslationException ex)
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_isClosing || !IsCurrentQuery(currentCts)) return;
                            serviceResult.Error = ex;
                            serviceResult.IsLoading = false;
                            serviceResult.IsStreaming = false;
                            serviceResult.ApplyAutoCollapseLogic();
                            RefreshServiceResultView(serviceResult);
                        });
                        SettingsService.Instance.ClearServiceTestStatus(serviceResult.ServiceId);
                        return QueryExecutionOutcome.Error;
                    }
                    catch (Exception ex)
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_isClosing || !IsCurrentQuery(currentCts)) return;
                            serviceResult.Error = new TranslationException(ex.Message)
                            {
                                ErrorCode = TranslationErrorCode.Unknown,
                                ServiceId = serviceResult.ServiceId
                            };
                            serviceResult.IsLoading = false;
                            serviceResult.IsStreaming = false;
                            serviceResult.ApplyAutoCollapseLogic();
                            RefreshServiceResultView(serviceResult);
                        });
                        SettingsService.Instance.ClearServiceTestStatus(serviceResult.ServiceId);
                        return QueryExecutionOutcome.Error;
                    }
                });

                var taskResults = await Task.WhenAll(tasks);
                var summary = QueryOutcomeSummary.From(taskResults);

                // Update status on UI thread
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || !IsCurrentQuery(currentCts)) return;

                    var loc = LocalizationService.Instance;
                    // Set status based on aggregated outcomes
                    if (summary.SuccessCount > 0)
                    {
                        SetStatusSummary(string.Format(loc.GetString("ServiceResultsComplete"), summary.SuccessCount));
                        UpdateStatus(true, loc.GetString("StatusReady"));
                    }
                    else if (summary.ErrorCount > 0)
                    {
                        SetStatusSummary(loc.GetString("TranslationFailed"), important: true);
                        UpdateStatus(false, loc.GetString("StatusError"));
                    }
                    else
                    {
                        SetStatusSummary(string.Empty);
                        UpdateStatus(true, loc.GetString("StatusReady"));
                    }
                });
            }
            catch (OperationCanceledException)
            {
                if (IsCurrentQuery(currentCts))
                {
                    // Query was cancelled - reset all service results that may be stuck in loading state
                    ResetAllServiceResultsLoadingState();
                }
            }
            catch (Exception ex)
            {
                if (!_isClosing && IsCurrentQuery(currentCts))
                {
                    SetStatusSummary($"Error: {ex.Message}", important: true);
                    UpdateStatus(false, LocalizationService.Instance.GetString("StatusError"));

                    // Reset all service results that may be stuck in loading state
                    ResetAllServiceResultsLoadingState();
                }
            }
            finally
            {
                var ownsCurrentQuery = _queryCallbackOwnership.TryComplete(currentCts);
                if (ownsCurrentQuery && !_isClosing) SetLoading(false);
                if (snapshotDraft is { HasResults: true })
                {
                    using var recordCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await SavedItemsService.Instance.RecordSnapshotAsync(snapshotDraft, recordCts.Token);
                    if (ownsCurrentQuery && !_isClosing && IsCurrentQuery(currentCts))
                        await RefreshCurrentQueryFavoriteAsync(snapshotDraft);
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

        private void PrepareServiceResultsForQueryStart()
        {
            if (_serviceResults.Count == 0)
            {
                return;
            }

            foreach (var serviceResult in _serviceResults)
            {
                _streamingCoalescer?.Forget(serviceResult);
                serviceResult.Reset();
                if (serviceResult.EnabledQuery)
                {
                    serviceResult.IsLoading = true;
                }

                RefreshServiceResultView(serviceResult);
            }

            PlaceholderText.Visibility = Visibility.Collapsed;
            ReorderResultsPanel();
        }

        /// <summary>
        /// Explicit RunService/Bob actions may target a provider absent from the
        /// Main window's configured rows. Build that row transiently, then enforce
        /// single-service selection after any mode-driven rebuild.
        /// </summary>
        private void ApplyFocusedServiceSelection(string? focusedServiceId, bool prepareResultsForQueryStart = true)
        {
            if (string.IsNullOrWhiteSpace(focusedServiceId))
            {
                return;
            }

            if (!_serviceResults.Any(row => string.Equals(row.ServiceId, focusedServiceId, StringComparison.OrdinalIgnoreCase)) &&
                TranslationManagerService.Instance.Manager.Services.ContainsKey(focusedServiceId))
            {
                _activeFocusedServiceId = focusedServiceId;
                InitializeServiceResults(reason: "FocusedTransientService");
            }

            foreach (var row in _serviceResults)
            {
                row.EnabledQuery = string.Equals(row.ServiceId, focusedServiceId, StringComparison.OrdinalIgnoreCase);
                row.IsExpanded = row.EnabledQuery;
            }

            // Only a newly starting query should reset results and show loading. Cached
            // navigation restores the focused row selection while preserving its completed result.
            if (prepareResultsForQueryStart)
            {
                PrepareServiceResultsForQueryStart();
            }
        }

        private bool IsCurrentQuery(CancellationTokenSource queryCts) =>
            _queryCallbackOwnership.IsCurrent(queryCts);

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
                RefreshServiceResultView(serviceResult);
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
            QuerySnapshotDraft snapshotDraft,
            CancellationToken ct,
            Func<bool> isCurrentQuery)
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
                    ? ExecuteGrammarCorrectionForServiceAsync(sr, grammarRequest, snapshotDraft, _serviceResults.IndexOf(sr), ct, isCurrentQuery)
                    : ExecuteTranslationForServiceAsync(sr, translationRequest, detectedLang, targetLanguage, snapshotDraft, _serviceResults.IndexOf(sr), ct, isCurrentQuery))
                .ToArray();

            var taskResults = await Task.WhenAll(tasks);

            // Update status
            var successCount = taskResults.Count(r => r == true);
            var errorCount = taskResults.Count(r => r == false);

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing || isCurrentQuery?.Invoke() == false) return;

                var loc = LocalizationService.Instance;
                if (successCount > 0)
                {
                    SetStatusSummary(string.Format(
                        loc.GetString("ServiceResultsComplete") ?? "{0} service(s) completed",
                        successCount));
                    UpdateStatus(true, loc.GetString("StatusReady"));
                }
                else if (errorCount > 0)
                {
                    SetStatusSummary(loc.GetString("TranslationFailed") ?? "Check failed", important: true);
                    UpdateStatus(false, loc.GetString("StatusError"));
                }
                else
                {
                    SetStatusSummary(string.Empty);
                    UpdateStatus(true, loc.GetString("StatusReady"));
                }
            });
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
            QuerySnapshotDraft? snapshotDraft,
            int displayOrder,
            CancellationToken ct,
            Func<bool>? isCurrentQuery = null)
        {
            serviceResult.MarkQueried();

            try
            {
                using var handle = TranslationManagerService.Instance.AcquireHandle();
                var manager = handle.Manager;

                if (manager.IsStreamingService(serviceResult.ServiceId))
                {
                    await ExecuteStreamingTranslationForServiceAsync(
                        manager, serviceResult, request, detectedLanguage, targetLanguage, ct, snapshotDraft,
                        displayOrder, isCurrentQuery);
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
                    if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                    serviceResult.Result = result;
                    serviceResult.IsLoading = false;
                    serviceResult.ApplyAutoCollapseLogic();
                    UpdatePhoneticDeduplication();
                    ReorderResultsPanel();
                    RefreshServiceResultView(serviceResult);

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
                });

                return result.ResultKind == TranslationResultKind.Success;
            }
            catch (OperationCanceledException)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                    serviceResult.IsLoading = false;
                    serviceResult.IsStreaming = false;
                    serviceResult.ClearQueried();
                    RefreshServiceResultView(serviceResult);
                });
                return null;
            }
            catch (TranslationException ex)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                    serviceResult.Error = ex;
                    serviceResult.IsLoading = false;
                    serviceResult.IsStreaming = false;
                    serviceResult.ApplyAutoCollapseLogic();
                    RefreshServiceResultView(serviceResult);
                });
                SettingsService.Instance.ClearServiceTestStatus(serviceResult.ServiceId);
                return false;
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                    serviceResult.Error = new TranslationException(ex.Message, ex)
                    {
                        ErrorCode = TranslationErrorCode.Unknown,
                        ServiceId = serviceResult.ServiceId,
                    };
                    serviceResult.IsLoading = false;
                    serviceResult.IsStreaming = false;
                    serviceResult.ApplyAutoCollapseLogic();
                    RefreshServiceResultView(serviceResult);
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
            QuerySnapshotDraft? snapshotDraft,
            int displayOrder,
            CancellationToken ct,
            Func<bool>? isCurrentQuery = null)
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

                // Mark as streaming
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                    serviceResult.IsLoading = false;
                    serviceResult.IsStreaming = true;
                    serviceResult.StreamingText = "";
                    RefreshServiceResultView(serviceResult);
                });

                // See ExecuteStreamingTranslationForServiceAsync for the rationale.
                await foreach (var chunk in diagnostics.ObserveTextAsync(grammarService
                    .CorrectGrammarStreamAsync(request, ct), ct).ConfigureAwait(false))
                {
                    sb.Append(chunk);

                    var throttleMs = sb.Length switch
                    {
                        < 512 => 50,
                        < 2048 => 100,
                        _ => 200,
                    };

                    var now = DateTime.UtcNow;
                    if ((now - lastUpdateTime).TotalMilliseconds >= throttleMs)
                    {
                        if (isCurrentQuery?.Invoke() != false)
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
                snapshotDraft?.TryAddGrammar(
                    serviceResult.ServiceId,
                    serviceResult.ServiceDisplayName,
                    displayOrder,
                    grammarResult);

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                    _streamingCoalescer?.Forget(serviceResult);
                    serviceResult.IsStreaming = false;
                    serviceResult.StreamingText = "";
                    serviceResult.GrammarResult = grammarResult;
                    RefreshServiceResultView(serviceResult);
                });

                return true;
            }
            catch (OperationCanceledException)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                    serviceResult.IsLoading = false;
                    serviceResult.IsStreaming = false;
                    serviceResult.StreamingText = "";
                    serviceResult.ClearQueried();
                    RefreshServiceResultView(serviceResult);
                });
                return null;
            }
            catch (TranslationException ex)
            {
                // Keep the error code the service chose. Without this clause every grammar
                // failure - bad key, rate limit, dead proxy - arrived as Unknown.
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                    serviceResult.Error = ex;
                    serviceResult.IsLoading = false;
                    serviceResult.IsStreaming = false;
                    serviceResult.StreamingText = "";
                    RefreshServiceResultView(serviceResult);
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
                    RefreshServiceResultView(serviceResult);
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
            int displayOrder = 0,
            Func<bool>? isCurrentQuery = null)
        {
            var diagnostics = request.Diagnostics ?? new TranslationDiagnostics();
            using var diagnosticCancellation = ct.Register(() => diagnostics.Complete(TranslationDiagnosticStatus.Cancelled));
            request = request.WithDiagnostics(diagnostics);
            serviceResult.Diagnostics = diagnostics;
            var stopwatch = Stopwatch.StartNew();
            var sb = new StringBuilder();
            var lastUpdateTime = DateTime.UtcNow;

            // Mark as streaming
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = true;
                serviceResult.StreamingText = "";
                RefreshServiceResultView(serviceResult);
            });

            // Snapshots flow through the coalescer instead of dispatcher.TryEnqueue
            // per chunk. With N services translating in parallel the dispatcher
            // would otherwise see N × 1/throttleMs callbacks per second, each
            // invalidating a wrapped-TextBlock measure pass. The coalescer collapses
            // all N services into ≤1 UI callback per frame (~16ms).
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

                // Per-stream snapshot rate caps sb.ToString() allocations on the
                // background thread; scaling with text length stays from the original
                // design since Measure cost ~ O(chars).
                var throttleMs = sb.Length switch
                {
                    < 512 => 50,
                    < 2048 => 100,
                    _ => 200,
                };

                var now = DateTime.UtcNow;
                if ((now - lastUpdateTime).TotalMilliseconds >= throttleMs)
                {
                    if (isCurrentQuery?.Invoke() != false)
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
                    // Rich-streaming services deliver the final result themselves. The manager
                    // already applies ResultPostProcessor to Completed updates. An empty text is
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
                    // Final update with complete result (apply same cleanup as non-streaming path)
                    var finalText = CleanupStreamingResult(sb.ToString());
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
                    result = result.ResolveTargetLanguage(request);
                    result = TranslationManager.ResultPostProcessor?.Invoke(request, result) ?? result;
                }

                // Automatic-direction routing leaves ToLanguage as Auto; resolve the language actually
                // produced so text-to-speech receives a real language instead of a default voice.
                result = result.ResolveTargetLanguage(request);
            }

            var initialResult = result;
            snapshotDraft?.TryAddTranslation(
                serviceResult.ServiceId,
                serviceResult.ServiceDisplayName,
                displayOrder,
                initialResult);

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing || isCurrentQuery?.Invoke() == false) return;
                _streamingCoalescer?.Forget(serviceResult);
                serviceResult.IsLoading = false;
                serviceResult.IsStreaming = false;
                serviceResult.StreamingText = "";
                serviceResult.Result = initialResult;
                serviceResult.ApplyAutoCollapseLogic();
                UpdatePhoneticDeduplication();
                ReorderResultsPanel();
                RefreshServiceResultView(serviceResult);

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
            });

            // Optional phonetics must not hold the completed translation behind the spinner.
            try
            {
                using var enrichment = diagnostics.Measure(TranslationDiagnosticStage.PhoneticEnrichment);
                result = await Task.Run(() => manager.EnrichPhoneticsIfMissingAsync(initialResult, request, ct, serviceResult.ServiceId));
            }
            catch
            {
                result = initialResult;
            }

            if (!ReferenceEquals(result, initialResult))
            {
                snapshotDraft?.TryAddTranslation(
                    serviceResult.ServiceId,
                    serviceResult.ServiceDisplayName,
                    displayOrder,
                    result);

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isClosing || ct.IsCancellationRequested || isCurrentQuery?.Invoke() == false ||
                        !ReferenceEquals(serviceResult.Result, initialResult)) return;
                    serviceResult.Result = result;
                    UpdatePhoneticDeduplication();
                    RefreshServiceResultView(serviceResult);
                });
            }

            return result;
        }

        /// <summary>
        /// Clean up streaming result text, applying the same normalization as non-streaming translations.
        /// Removes common artifacts like surrounding quotes and extra whitespace.
        /// </summary>
        private static string CleanupStreamingResult(string text)
        {
            var result = text.Trim();

            // Remove surrounding quotes if present (LLMs sometimes wrap translations in quotes)
            if (result.Length >= 2 &&
                result.StartsWith('"') && result.EndsWith('"'))
            {
                result = result[1..^1].Trim();
            }

            return result;
        }

        /// <summary>Rebuild the Actions menu with the current text each time it opens.</summary>
        private void OnTextActionsFlyoutOpening(object? sender, object e)
        {
            TextActionFlyoutBuilder.Populate(TextActionsFlyout, BuildTextActionContext);
        }

        private TextActionContext? BuildTextActionContext()
        {
            var text = InputTextBox.Text?.Trim();
            var result = _serviceResults.FirstOrDefault(serviceResult =>
                serviceResult.HasSuccessfulResult &&
                string.Equals(serviceResult.Result?.OriginalText?.Trim(), text, StringComparison.Ordinal))?.Result;
            return CreateTextActionContext(
                text, result?.OriginalText, result?.TranslatedText, GetSourceLanguage(), GetTargetLanguage());
        }

        internal static TextActionContext? CreateTextActionContext(
            string? text,
            string? translationSourceText,
            string? translation,
            TranslationLanguage sourceLanguage,
            TranslationLanguage targetLanguage)
        {
            var trimmedText = text?.Trim();
            if (string.IsNullOrEmpty(trimmedText))
            {
                return null;
            }

            var currentTranslation = string.Equals(
                trimmedText, translationSourceText?.Trim(), StringComparison.Ordinal)
                ? translation
                : null;
            return new TextActionContext(trimmedText, currentTranslation, sourceLanguage, targetLanguage);
        }

        private TranslationLanguage GetSourceLanguage()
        {
            return LanguageComboHelper.GetSelectedLanguage(SourceLangCombo);
        }

        private TranslationLanguage GetTargetLanguage()
        {
            return LanguageComboHelper.GetSelectedLanguage(TargetLangCombo);
        }

        private TranslationLanguage GetLongDocSourceLanguage()
        {
            return LanguageComboHelper.GetSelectedLanguage(LongDocSourceLangCombo);
        }

        private TranslationLanguage GetLongDocTargetLanguage()
        {
            return LanguageComboHelper.GetSelectedLanguage(LongDocTargetLangCombo);
        }

        /// <summary>
        /// Update detected language display label.
        /// </summary>
        private void UpdateDetectedLanguageDisplay(TranslationLanguage detected)
        {
            if (!_isLoaded)
            {
                return;
            }

            if (MinimalThemeService.IsActive)
            {
                DetectedLanguageText.Visibility = Visibility.Collapsed;
                return;
            }

            if (detected != TranslationLanguage.Auto)
            {
                var displayName = detected.GetDisplayName();
                DetectedLanguageText.Text = string.Format(
                    LocalizationService.Instance.GetString("DetectedLanguage"),
                    displayName);
                DetectedLanguageText.Visibility = Visibility.Visible;
            }
            else
            {
                DetectedLanguageText.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// Update target language selector based on detected source.
        /// </summary>
        private void UpdateTargetLanguageSelector(TranslationLanguage targetLang)
        {
            if (!_isLoaded)
            {
                return;
            }

            // Update both Wide and Narrow layout ComboBoxes without triggering SelectionChanged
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

        /// <summary>
        /// Handle target language manual selection.
        /// </summary>
        private void OnTargetLanguageChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded || _suppressTargetLanguageSelectionChanged)
            {
                return;
            }

            // User manually changed target language
            _targetLanguageSelector.MarkManualSelection();
            RefreshQuickQueryModePreview();

            // Re-translate if there's text in the input
            if (!string.IsNullOrWhiteSpace(InputTextBox.Text))
            {
                _ = StartQueryTrackedAsync();
            }
        }

        /// <summary>
        /// Handle language swap button click (similar to macOS's ⌘+T).
        /// </summary>
        private void OnSwapLanguagesClicked(object sender, RoutedEventArgs e)
        {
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

            RebuildTargetCombos(newTarget);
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
        private void OnSourceLanguageChanged(object sender, SelectionChangedEventArgs e)
        {
            _detectionWarning?.Reset();
            if (!_isLoaded || _suppressSourceLanguageSelectionChanged)
            {
                return;
            }

            var currentTarget = GetTargetLanguage();

            RebuildTargetCombos(currentTarget);
            RefreshQuickQueryModePreview();

            // Re-translate if text exists
            if (!string.IsNullOrWhiteSpace(InputTextBox.Text))
            {
                _ = StartQueryTrackedAsync();
            }
        }

        private void RebuildTargetCombos(TranslationLanguage currentTarget)
        {
            var loc = LocalizationService.Instance;

            _suppressTargetLanguageSelectionChanged = true;
            try
            {
                LanguageComboHelper.RebuildTargetCombo(
                    TargetLangCombo, currentTarget, loc, out var newTarget);

                // If target changed due to reversal, mark manual selection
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


        private void InitializeLongDocServices()
        {
#if DEBUG
            var initializeLongDocBaseline = MemoryDiagnostics.GetTotalMemoryForDiagnostics();
            MemoryDiagnostics.LogSnapshot("MainPage.InitializeLongDocServices begin");
            LogObjectState("InitializeLongDocServices begin");
#endif
            LongDocServiceCombo.Items.Clear();

            var manager = TranslationManagerService.Instance.Manager;
            foreach (var service in manager.Services.Values.Where(IsLongDocSupportedService).OrderBy(s => s.DisplayName))
            {
                var isReady = LongDocumentServiceSupport.IsReadyForSelection(
                    service,
                    _settings.ServiceTestStatus);

                var item = new ComboBoxItem
                {
                    Content = service.DisplayName,
                    Tag = service.ServiceId,
                    FontStyle = isReady ? Windows.UI.Text.FontStyle.Normal : Windows.UI.Text.FontStyle.Italic,
                };
                if (!isReady)
                {
                    item.Foreground = CreateLongDocUnavailableServiceForeground();
                }
                LongDocServiceCombo.Items.Add(item);
            }

            // Prefer first ready (configured + tested) service
            var firstReady = LongDocServiceCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => i.FontStyle == Windows.UI.Text.FontStyle.Normal);
            LongDocServiceCombo.SelectedItem = firstReady ?? LongDocServiceCombo.Items.FirstOrDefault();

            LongDocHistoryListView.ItemsSource = _longDocHistoryItems;
#if DEBUG
            MemoryDiagnostics.LogDelta("MainPage.InitializeLongDocServices retained after init", initializeLongDocBaseline);
            MemoryDiagnostics.LogSnapshot("MainPage.InitializeLongDocServices complete");
            LogObjectState("InitializeLongDocServices complete");
#endif
        }

        private bool IsLongDocSupportedService(ITranslationService service)
        {
            return LongDocumentServiceSupport.IsSupported(service, _settings.AiServiceProfiles);
        }

        private bool TryGetSelectedLongDocServiceId(out string serviceId)
        {
            serviceId = (LongDocServiceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(serviceId);
        }

        private void RefreshLongDocServiceItemChrome()
        {
            var unavailableForeground = CreateLongDocUnavailableServiceForeground();
            foreach (var item in LongDocServiceCombo.Items.OfType<ComboBoxItem>())
            {
                if (item.FontStyle == Windows.UI.Text.FontStyle.Italic)
                {
                    item.Foreground = unavailableForeground;
                }
                else
                {
                    item.ClearValue(Control.ForegroundProperty);
                }
            }
        }

        private Brush? CreateLongDocUnavailableServiceForeground()
        {
            return CreateThemeBrush("QueryTextColor")
                ?? CreateThemeBrush("ServiceResultHeaderSecondaryForegroundColor")
                ?? ThemeResourceService.GetBrush("ComboBoxForeground", this)
                ?? ThemeResourceService.GetBrush("TextFillColorPrimaryBrush", this);
        }

        private void InitializeLongDocOutputDefaults()
        {
            // Initialize output folder
            if (string.IsNullOrWhiteSpace(_longDocOutputFolder))
            {
                _longDocOutputFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Easydict",
                    "LongDocOutputs");
                LongDocOutputFolderDisplay.Text = _longDocOutputFolder;
            }

            // Initialize settings controls from SettingsService
            InitializeLongDocSettingsControls();
        }

        private void InitializeLongDocSettingsControls()
        {
            // Initialize Output Mode combo
            var outputMode = _settings.DocumentOutputMode ?? "Monolingual";
            SelectComboByTag(LongDocOutputModeCombo, outputMode);

            // Initialize Concurrency NumberBox
            LongDocConcurrencyBox.Value = Math.Clamp(_settings.LongDocMaxConcurrency, 1, 16);

            // Initialize Page Range TextBox
            LongDocPageRangeBox.Text = _settings.LongDocPageRange ?? "";

            // Initialize Two-Pass Translation CheckBox
            LongDocDocumentContextPassCheckBox.IsChecked = _settings.LongDocEnableDocumentContextPass;
        }

        private static void SelectComboByTag(ComboBox combo, string? tag)
        {
            if (combo is null) return;
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem item && item.Tag?.ToString() == tag)
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
            // Default to first item if not found
            if (combo.Items.Count > 0)
            {
                combo.SelectedIndex = 0;
            }
        }

        private bool TryValidateLongDocOutputFolder(out string errorMessage)
        {
            errorMessage = string.Empty;

            if (string.IsNullOrWhiteSpace(_longDocOutputFolder))
            {
                errorMessage = "Output folder is required. Click Browse to select a folder.";
                return false;
            }

            try
            {
                Directory.CreateDirectory(_longDocOutputFolder);
            }
            catch (Exception ex)
            {
                errorMessage = $"Cannot create output folder: {ex.Message}";
                return false;
            }

            return true;
        }

        private string BuildOutputPath(string sourceFilePath)
        {
            var folder = !string.IsNullOrWhiteSpace(_longDocOutputFolder)
                ? _longDocOutputFolder
                : Path.GetDirectoryName(sourceFilePath)
                  ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var name = Path.GetFileNameWithoutExtension(sourceFilePath);
            if (string.IsNullOrWhiteSpace(name)) name = "translated";
            var ext = GetOutputExtension();
            return Path.Combine(folder, $"{name}_translated{ext}");
        }

        private string GetOutputExtension()
        {
            var modeTag = (LongDocInputModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pdf";
            return modeTag switch
            {
                "plaintext" => ".txt",
                "markdown" => ".md",
                _ => ".pdf"
            };
        }

        private static DocumentOutputMode GetDocumentOutputModeFromSettings()
        {
            var setting = SettingsService.Instance.DocumentOutputMode;
            return setting switch
            {
                "Bilingual" => DocumentOutputMode.Bilingual,
                "Both" => DocumentOutputMode.Both,
                _ => DocumentOutputMode.Monolingual
            };
        }

        private List<string> GetSelectedFilesList()
        {
            return _longDocFileItems
                .Select(item => item.FilePath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private bool IsLongDocTaskRunning()
        {
            return _longDocSingleTaskCts is not null
                   || _longDocQueueCts is not null
                   || _longDocQueueTask is { IsCompleted: false };
        }

        public bool HasActiveLongDocumentWork => IsLongDocTaskRunning();

        private CancellationToken PrepareLongDocSingleTaskCancellationToken()
        {
            var previous = Interlocked.Exchange(ref _longDocSingleTaskCts, null);
            try { previous?.Cancel(); } catch (ObjectDisposedException) { }
            previous?.Dispose();

            _longDocSingleTaskCts = new CancellationTokenSource();
            return _longDocSingleTaskCts.Token;
        }

        private void CompleteLongDocSingleTask()
        {
            _longDocSingleTaskCts?.Dispose();
            _longDocSingleTaskCts = null;
        }

        private void SetLongDocTaskUiState(bool running)
        {
            LongDocTranslateButton.IsEnabled = !running || _isLongDocTranslating; // Allow if in cancel mode
            LongDocSourceLangCombo.IsEnabled = !running;
            LongDocTargetLangCombo.IsEnabled = !running;
            LongDocServiceCombo.IsEnabled = !running;
            LongDocInputModeCombo.IsEnabled = !running;
            LongDocBrowseButton.IsEnabled = !running;
            LongDocOutputBrowseButton.IsEnabled = !running;
            LongDocRetryButton.IsEnabled = !running;

            if (running)
            {
                LongDocStatusText.Text = "Task running, settings are locked. Changes will apply to the next task.";
            }
            // When !running, the caller has already set the appropriate status
            // (Completed/Partial success/Failed/Canceled), so don't overwrite it.
        }

        private string BuildQueueOutputPath(string outputFolder, string sourceFilePath, int queueIndex)
        {
            var safeName = Path.GetFileNameWithoutExtension(sourceFilePath);
            if (string.IsNullOrWhiteSpace(safeName))
            {
                safeName = $"file-{queueIndex:000}";
            }

            var ext = GetOutputExtension();
            var outputName = $"{safeName}_translated{ext}";
            return Path.Combine(outputFolder, outputName);
        }

        private async Task ProcessLongDocQueueAsync(List<string> filePaths, string serviceId, string outputFolder, LongDocumentInputMode mode, LayoutDetectionMode layoutDetection, CancellationToken cancellationToken)
        {
            var from = GetLongDocSourceLanguage();
            var to = GetLongDocTargetLanguage();

            var completed = 0;
            var skipped = 0;
            var failed = 0;

            for (var i = 0; i < filePaths.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var filePath = filePaths[i];
                if (!File.Exists(filePath))
                {
                    failed++;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        LongDocStatusText.Text = $"Queue {i + 1}/{filePaths.Count} failed (file not found): {filePath}";
                    });
                    continue;
                }

                var dedupKey = await LongDocDedupService.CreateDedupKeyAsync(
                    mode,
                    filePath,
                    serviceId,
                    from,
                    to,
                    cancellationToken);

                var existingPath = await LongDocDedupService.TryGetExistingOutputPathAsync(dedupKey, cancellationToken);
                if (!string.IsNullOrWhiteSpace(existingPath))
                {
                    skipped++;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        LongDocStatusText.Text = $"Queue {i + 1}/{filePaths.Count} skipped duplicate: {existingPath}";
                    });
                    continue;
                }

                var outputPath = BuildQueueOutputPath(outputFolder, filePath, i + 1);

                var queueOutputMode = GetDocumentOutputModeFromSettings();
                var result = await LongDocumentService.TranslateToPdfAsync(
                    mode,
                    filePath,
                    from,
                    to,
                    outputPath,
                    serviceId,
                    progress => DispatcherQueue.TryEnqueue(() =>
                    {
                        LongDocStatusText.Text = $"Queue {i + 1}/{filePaths.Count}: {progress}";
                    }),
                    cancellationToken,
                    layoutDetection: layoutDetection,
                    outputMode: queueOutputMode);

                if (result.State == LongDocumentJobState.Completed)
                {
                    await LongDocDedupService.RegisterOutputAsync(dedupKey, result.OutputPath, cancellationToken);
                    completed++;

                    var fileItem = new LongDocFileItem { FilePath = filePath };
                    fileItem.MarkCompleted(result.OutputPath);
                    var svcName = (LongDocServiceCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? serviceId;
                    var tgtName = (LongDocTargetLangCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Unknown";
                    DispatcherQueue.TryEnqueue(() => AddToHistory(fileItem, svcName, tgtName));
                }
                else
                {
                    failed++;
                }
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                LongDocStatusText.Text = $"Queue finished. Completed: {completed}, Skipped: {skipped}, Failed/Partial: {failed}.";
            });
        }

        private async void OnLongDocStartQueueClicked(object sender, RoutedEventArgs e)
        {
            if (IsLongDocTaskRunning())
            {
                LongDocStatusText.Text = "A task is already running. Please wait or cancel current task.";
                return;
            }

            if (!TryGetSelectedLongDocServiceId(out var serviceId))
            {
                LongDocStatusText.Text = "Please select one translation service.";
                return;
            }

            if (!TryValidateLongDocOutputFolder(out var outputError))
            {
                LongDocStatusText.Text = outputError;
                return;
            }

            var outputFolder = _longDocOutputFolder;
            var queueItems = GetSelectedFilesList();
            if (queueItems.Count == 0)
            {
                LongDocStatusText.Text = "No files selected. Click Browse to select files.";
                return;
            }

            var modeTag = (LongDocInputModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pdf";
            var mode = modeTag switch
            {
                "plaintext" => LongDocumentInputMode.PlainText,
                "markdown" => LongDocumentInputMode.Markdown,
                _ => LongDocumentInputMode.Pdf
            };

            _longDocQueueCts?.Cancel();
            _longDocQueueCts?.Dispose();
            _longDocQueueCts = new CancellationTokenSource();

            SetLongDocTaskUiState(true);

            var targetLang = GetTargetLanguage();

            LayoutDetectionMode layoutMode;
            try
            {
                // Check ONNX layout model availability (once before starting queue)
                layoutMode = await EnsureOnnxReadyAsync(mode, _longDocQueueCts.Token);

                // Check CJK font availability for PDF output (once before starting queue)
                if (mode == LongDocumentInputMode.Pdf)
                    await EnsureCjkFontReadyAsync(targetLang, _longDocQueueCts.Token);
            }
            catch (OperationCanceledException)
            {
                LongDocStatusText.Text = "Queue canceled.";
                SetLongDocButtonState(false);
                SetLongDocTaskUiState(false);
                _longDocQueueCts?.Dispose();
                _longDocQueueCts = null;
                return;
            }

            LongDocStatusText.Text = $"Queue started: {queueItems.Count} file(s).";

            _longDocQueueTask = ProcessLongDocQueueAsync(queueItems, serviceId, outputFolder, mode, layoutMode, _longDocQueueCts.Token);

            // Always run queue in background with continuation
            _ = _longDocQueueTask.ContinueWith(task =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (task.IsCanceled)
                    {
                        LongDocStatusText.Text = "Queue canceled.";
                    }
                    else if (task.IsFaulted)
                    {
                        Debug.WriteLine($"[LongDoc] Queue failed: {task.Exception}");
                        LongDocStatusText.Text = $"Queue failed: {task.Exception?.GetBaseException().Message}";
                    }

                    SetLongDocButtonState(false);
                    SetLongDocTaskUiState(false);
                    _longDocQueueTask = null;
                    _longDocQueueCts?.Dispose();
                    _longDocQueueCts = null;
                });
            }, TaskScheduler.Default);
        }

        private void OnLongDocCancelQueueClicked(object sender, RoutedEventArgs e)
        {
            _longDocSingleTaskCts?.Cancel();
            _longDocQueueCts?.Cancel();
            LongDocStatusText.Text = "Canceling current task...";
        }

        private void OnLongDocCancelClicked(object sender, RoutedEventArgs e)
        {
            _longDocSingleTaskCts?.Cancel();
            LongDocStatusText.Text = "Canceling translation...";
        }

        private void OnLongDocInputModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LongDocFilePanel is null || LongDocOutputTitle is null) return; // Fired during InitializeComponent before controls exist

            var selected = (LongDocInputModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();

            // Title updates
            LongDocInputTitle.Text = selected switch
            {
                "plaintext" => "Text Input",
                "markdown" => "Markdown Input",
                _ => "PDF Input"
            };
            LongDocOutputTitle.Text = "Translation Output";

            // Clear file selection when mode changes
            _longDocFileItems.Clear();
            UpdateLongDocFileDisplay();

            // Update output naming hint
            var ext = GetOutputExtension();
            LongDocOutputNamingHint.Text = $"Output: {{filename}}_translated{ext}";
        }

        private void OnLongDocOutputModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LongDocOutputModeCombo is null) return;

            var selectedTag = (LongDocOutputModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (selectedTag != null)
            {
                _settings.DocumentOutputMode = selectedTag;
            }
        }

        private void OnLongDocConcurrencyChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (double.IsNaN(args.NewValue))
            {
                sender.Value = 4; // Reset to default if cleared
            }
            _settings.LongDocMaxConcurrency = (int)Math.Clamp(sender.Value, 1, 16);
        }

        private void OnLongDocPageRangeChanged(object sender, TextChangedEventArgs e)
        {
            if (LongDocPageRangeBox is null) return;
            _settings.LongDocPageRange = LongDocPageRangeBox.Text?.Trim() ?? "";
        }

        private void OnLongDocDocumentContextPassChanged(object sender, RoutedEventArgs e)
        {
            if (LongDocDocumentContextPassCheckBox is null) return;
            _settings.LongDocEnableDocumentContextPass = LongDocDocumentContextPassCheckBox.IsChecked == true;
        }

        private void OnLongDocClearHistoryClicked(object sender, RoutedEventArgs e)
        {
            _longDocHistoryItems.Clear();
        }

        private void SetLongDocButtonState(bool isTranslating)
        {
            _isLongDocTranslating = isTranslating;
            var glyph = isTranslating ? "\uE711" : "\uE8C1"; // X or document
            LongDocTranslateIcon.Glyph = glyph;
            ToolTipService.SetToolTip(LongDocTranslateButton, isTranslating ? "Cancel" : "Translate");
        }

        private void AddToHistory(LongDocFileItem fileItem, string serviceName, string targetLanguage)
        {
            var historyItem = LongDocHistoryItem.FromFileItem(fileItem, serviceName, targetLanguage);
            _longDocHistoryItems.Insert(0, historyItem);

            // Enforce max history size (FIFO)
            while (_longDocHistoryItems.Count > MaxHistoryItems)
            {
                _longDocHistoryItems.RemoveAt(_longDocHistoryItems.Count - 1);
            }
        }

        private async void OnLongDocBrowseClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                var modeTag = (LongDocInputModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pdf";
                var filter = modeTag switch
                {
                    "plaintext" => new[] { ".txt" },
                    "markdown" => new[] { ".md" },
                    _ => new[] { ".pdf" },
                };

                var mainWindow = App.MainWindow;
                if (mainWindow is null) return;

                var paths = await Services.Storage.PickerFactory.PickMultipleFilesAsync(
                    mainWindow,
                    Services.Storage.PickerFactory.SettingsIdentifiers.LongDocImport,
                    filter);

                if (paths == null || paths.Count == 0) return;

                _longDocFileItems.Clear();
                foreach (var path in paths)
                {
                    _longDocFileItems.Add(new LongDocFileItem
                    {
                        FilePath = path,
                        Status = LongDocItemStatus.Pending
                    });
                }

                UpdateLongDocFileDisplay();
                UpdateLongDocOutputFolder();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainPage] File picker error: {ex.Message}");
            }
        }

        private void UpdateLongDocFileDisplay()
        {
            if (_longDocFileItems.Count == 0)
            {
                LongDocFilePathDisplay.Text = "No file selected";
            }
            else if (_longDocFileItems.Count == 1)
            {
                LongDocFilePathDisplay.Text = _longDocFileItems[0].FileName;
            }
            else
            {
                LongDocFilePathDisplay.Text = $"{_longDocFileItems.Count} files selected";
            }

            LongDocFileItemsControl.ItemsSource = _longDocFileItems;
            LongDocFileItemsControl.Visibility = _longDocFileItems.Count >= 2
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void UpdateLongDocOutputFolder()
        {
            if (_longDocFileItems.Count > 0)
            {
                var dir = Path.GetDirectoryName(_longDocFileItems[0].FilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    _longDocOutputFolder = dir;
                    LongDocOutputFolderDisplay.Text = dir;
                }
            }
        }

        private void OnLongDocRemoveFileClicked(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is LongDocFileItem item)
            {
                _longDocFileItems.Remove(item);
                UpdateLongDocFileDisplay();
            }
        }

        private async void OnLongDocOutputBrowseClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                var mainWindow = App.MainWindow;
                if (mainWindow is null) return;

                var path = await Services.Storage.PickerFactory.PickFolderAsync(
                    mainWindow,
                    Services.Storage.PickerFactory.SettingsIdentifiers.LongDocOutput);
                if (string.IsNullOrEmpty(path)) return;

                _longDocOutputFolder = path;
                LongDocOutputFolderDisplay.Text = path;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainPage] Folder picker error: {ex.Message}");
            }
        }

        private void OnLongDocOcrCancelClicked(object sender, RoutedEventArgs e)
        {
            if (_currentMode == QueryMode.LongDocument &&
                Volatile.Read(ref _activeOcrOperationToken) != 0)
            {
                App.CancelOcrTranslate();
            }
        }

        private async void OnLongDocTranslateClicked(object sender, RoutedEventArgs e)
        {
            // Handle toggle button behavior
            if (_isLongDocTranslating)
            {
                // Cancel operation
                _longDocSingleTaskCts?.Cancel();
                _longDocQueueCts?.Cancel();
                LongDocStatusText.Text = "Canceling translation...";
                SetLongDocButtonState(false);
                return;
            }

            if (_longDocFileItems.Count == 0)
            {
                LongDocStatusText.Text = "No file selected. Click Browse to select files.";
                return;
            }

            SetLongDocButtonState(true);

            // Multiple files: auto-redirect to queue processing
            if (_longDocFileItems.Count > 1)
            {
                OnLongDocStartQueueClicked(sender, e);
                return;
            }

            var cancellationToken = PrepareLongDocSingleTaskCancellationToken();

            // Create progress tracker with throttled UI updates (max 4 per second, 1% increments)
            var lastUpdateTime = DateTime.MinValue;
            var lastReportedPercentage = -1.0;
            var progress = new Progress<LongDocumentTranslationProgress>(p =>
            {
                var now = DateTime.UtcNow;
                var timeElapsed = (now - lastUpdateTime).TotalMilliseconds;

                // Only update if at least 250ms elapsed OR percentage changed by at least 1%
                var percentageChanged = Math.Abs(p.Percentage - lastReportedPercentage) >= 1.0;
                if (timeElapsed >= 250 || percentageChanged)
                {
                    lastUpdateTime = now;
                    lastReportedPercentage = p.Percentage;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;

                        // Update status text with progress
                        var stageText = p.GetStageDisplayName();
                        var detailText = p.TotalBlocks > 0
                            ? $"{stageText}: {p.CurrentBlock}/{p.TotalBlocks} blocks (page {p.CurrentPage}/{p.TotalPages})"
                            : stageText;
                        LongDocStatusText.Text = detailText;

                        // Update file item progress if we have a single file
                        if (_longDocFileItems.Count == 1)
                        {
                            var fileItem = _longDocFileItems[0];
                            fileItem.UpdateProgress((int)p.Percentage, detailText);
                        }
                    });
                }
            });

            try
            {
                SetLongDocTaskUiState(true);
                LongDocStatusText.Text = "Preparing...";

                if (!TryGetSelectedLongDocServiceId(out var serviceId))
                {
                    LongDocStatusText.Text = "Please select one translation service.";
                    return;
                }

                var modeTag = (LongDocInputModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pdf";
                var mode = modeTag switch
                {
                    "plaintext" => LongDocumentInputMode.PlainText,
                    "markdown" => LongDocumentInputMode.Markdown,
                    _ => LongDocumentInputMode.Pdf
                };

                var input = _longDocFileItems[0].FilePath;

                if (!TryValidateLongDocOutputFolder(out var outputError))
                {
                    LongDocStatusText.Text = outputError;
                    return;
                }

                var outputPath = BuildOutputPath(input);

                _longDocLastFrom = GetLongDocSourceLanguage();
                _longDocLastTo = GetLongDocTargetLanguage();
                _longDocLastServiceId = serviceId;
                _longDocLastDedupKey = await LongDocDedupService.CreateDedupKeyAsync(
                    mode,
                    input,
                    serviceId,
                    _longDocLastFrom,
                    _longDocLastTo,
                    cancellationToken);

                var existingOutputPath = await LongDocDedupService.TryGetExistingOutputPathAsync(_longDocLastDedupKey, cancellationToken);
                if (!string.IsNullOrWhiteSpace(existingOutputPath))
                {
                    LongDocStatusText.Text = $"Skipped duplicate file. Existing translation: {existingOutputPath}";
                    return;
                }

                // Check ONNX layout model availability (prompt download if needed)
                var layoutMode = await EnsureOnnxReadyAsync(mode, cancellationToken);

                // Check CJK font availability for PDF output
                var outputMode = GetDocumentOutputModeFromSettings();
                if (mode == LongDocumentInputMode.Pdf)
                {
                    await EnsureCjkFontReadyAsync(_longDocLastTo, cancellationToken);
                }

                LongDocStatusText.Text = "Preparing...";
                var result = await LongDocumentService.TranslateToPdfAsync(
                    mode,
                    input,
                    _longDocLastFrom,
                    _longDocLastTo,
                    outputPath,
                    serviceId,
                    progressMsg => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;
                        LongDocStatusText.Text = progressMsg;
                    }),
                    cancellationToken,
                    layoutDetection: layoutMode,
                    outputMode: outputMode,
                    progress: progress);

                _longDocCheckpoint = result.Checkpoint;
                LongDocRetryButton.IsEnabled = result.State == LongDocumentJobState.PartialSuccess && result.Checkpoint is not null;
                LongDocStatusText.Text = result.State == LongDocumentJobState.Completed
                    ? $"Completed: {result.OutputPath}"
                    : $"Partial success: {result.SucceededChunks}/{result.TotalChunks} chunks succeeded, failed chunks: {string.Join(",", result.FailedChunkIndexes.Select(i => i + 1))}.";

                if (result.State == LongDocumentJobState.Completed)
                {
                    await LongDocDedupService.RegisterOutputAsync(_longDocLastDedupKey, result.OutputPath, cancellationToken);

                    if (_longDocFileItems.Count > 0)
                    {
                        _longDocFileItems[0].MarkCompleted(result.OutputPath);
                        var serviceName = (LongDocServiceCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? serviceId;
                        var targetName = (LongDocTargetLangCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Unknown";
                        AddToHistory(_longDocFileItems[0], serviceName, targetName);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                LongDocStatusText.Text = "Task canceled.";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LongDoc] Translation failed: {ex}");
                LongDocStatusText.Text = $"Failed: {ex.Message}";
            }
            finally
            {
                CompleteLongDocSingleTask();
                SetLongDocButtonState(false);
                SetLongDocTaskUiState(false);
            }
        }

        private async void OnLongDocRetryClicked(object sender, RoutedEventArgs e)
        {
            if (_longDocCheckpoint is null)
            {
                LongDocStatusText.Text = "No partial task to retry.";
                return;
            }

            if (IsLongDocTaskRunning())
            {
                LongDocStatusText.Text = "A task is already running. Please wait or cancel current task.";
                return;
            }

            var cancellationToken = PrepareLongDocSingleTaskCancellationToken();

            // Create progress tracker with throttled UI updates (max 4 per second, 1% increments)
            var lastUpdateTime = DateTime.MinValue;
            var lastReportedPercentage = -1.0;
            var progress = new Progress<LongDocumentTranslationProgress>(p =>
            {
                var now = DateTime.UtcNow;
                var timeElapsed = (now - lastUpdateTime).TotalMilliseconds;

                // Only update if at least 250ms elapsed OR percentage changed by at least 1%
                var percentageChanged = Math.Abs(p.Percentage - lastReportedPercentage) >= 1.0;
                if (timeElapsed >= 250 || percentageChanged)
                {
                    lastUpdateTime = now;
                    lastReportedPercentage = p.Percentage;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;

                        // Update status text with progress
                        var stageText = p.GetStageDisplayName();
                        var detailText = p.TotalBlocks > 0
                            ? $"{stageText}: {p.CurrentBlock}/{p.TotalBlocks} blocks (page {p.CurrentPage}/{p.TotalPages})"
                            : stageText;
                        LongDocStatusText.Text = detailText;

                        // Update file item progress if we have a single file
                        if (_longDocFileItems.Count == 1)
                        {
                            var fileItem = _longDocFileItems[0];
                            fileItem.UpdateProgress((int)p.Percentage, detailText);
                        }
                    });
                }
            });

            try
            {
                SetLongDocTaskUiState(true);
                LongDocRetryButton.IsEnabled = false;

                if (!TryValidateLongDocOutputFolder(out var outputError))
                {
                    LongDocStatusText.Text = outputError;
                    return;
                }

                var retrySourcePath = _longDocCheckpoint.SourceFilePath ?? "retry";
                var outputPath = BuildOutputPath(retrySourcePath);

                var retryOutputMode = GetDocumentOutputModeFromSettings();
                var result = await LongDocumentService.RetryFailedChunksAsync(
                    _longDocCheckpoint,
                    _longDocLastFrom,
                    _longDocLastTo,
                    outputPath,
                    _longDocLastServiceId,
                    progressMsg => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;
                        LongDocStatusText.Text = progressMsg;
                    }),
                    cancellationToken,
                    outputMode: retryOutputMode,
                    progress: progress);

                _longDocCheckpoint = result.Checkpoint;
                LongDocRetryButton.IsEnabled = result.State == LongDocumentJobState.PartialSuccess && result.Checkpoint is not null;
                LongDocStatusText.Text = result.State == LongDocumentJobState.Completed
                    ? $"Retry completed: {result.OutputPath}"
                    : $"Still partial: {result.SucceededChunks}/{result.TotalChunks} chunks succeeded, remaining failed chunks: {string.Join(",", result.FailedChunkIndexes.Select(i => i + 1))}.";

                if (result.State == LongDocumentJobState.Completed && !string.IsNullOrWhiteSpace(_longDocLastDedupKey))
                {
                    await LongDocDedupService.RegisterOutputAsync(_longDocLastDedupKey, result.OutputPath, cancellationToken);
                }

                if (result.State == LongDocumentJobState.Completed && _longDocFileItems.Count > 0)
                {
                    _longDocFileItems[0].MarkCompleted(result.OutputPath);
                    var serviceName = (LongDocServiceCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? _longDocLastServiceId;
                    var targetName = (LongDocTargetLangCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Unknown";
                    AddToHistory(_longDocFileItems[0], serviceName, targetName);
                }

            }
            catch (OperationCanceledException)
            {
                LongDocStatusText.Text = "Task canceled.";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LongDoc] Retry failed: {ex}");
                LongDocStatusText.Text = $"Retry failed: {ex.Message}";
            }
            finally
            {
                CompleteLongDocSingleTask();
                SetLongDocButtonState(false);
                SetLongDocTaskUiState(false);
            }
        }

        private async void OnModeMenuItemClick(object sender, RoutedEventArgs e)
        {
            await SwitchModeFromMenuItemAsync(sender);
        }

        private async void OnModeMenuItemTapped(object sender, TappedRoutedEventArgs e)
        {
            await SwitchModeFromMenuItemAsync(sender);
        }

        private async Task SwitchModeFromMenuItemAsync(object sender)
        {
            if (!_isLoaded) return;

            var senderName = sender is FrameworkElement element ? element.Name : string.Empty;
            QueryMode newMode;
            if (ReferenceEquals(sender, ModeTranslationItem) ||
                string.Equals(senderName, nameof(ModeTranslationItem), StringComparison.Ordinal))
            {
                newMode = QueryMode.Translation;
            }
            else if (ReferenceEquals(sender, ModeLongDocItem) ||
                     string.Equals(senderName, nameof(ModeLongDocItem), StringComparison.Ordinal))
            {
                newMode = QueryMode.LongDocument;
            }
            else
            {
                return;
            }

            if (newMode == _currentMode)
            {
                return;
            }

            await SwitchModeAsync(newMode);
        }

        private void OnOcrClicked(object sender, RoutedEventArgs e)
        {
            _ = App.TriggerOcrTranslateAsync();
        }

        private void OnPinClicked(object sender, RoutedEventArgs e)
        {
            var pinned = !SettingsService.Instance.AlwaysOnTop;
            SettingsService.Instance.AlwaysOnTop = pinned;
            SettingsService.Instance.Save();
            App.ApplyAlwaysOnTop(pinned);
            UpdatePinState();
        }

        private void UpdatePinState()
        {
            var pinned = SettingsService.Instance.AlwaysOnTop;
            PinButton.IsChecked = pinned;
            PinIcon.Glyph = pinned ? "\uE840" : "\uE718"; // Pinned vs Unpinned icon
        }

        /// <summary>
        /// Re-apply appearance settings (result font size + quick-action button visibility)
        /// to the main page. Called from the app-wide appearance broadcast (issue #172).
        /// </summary>
        public void ApplyAppearance()
        {
            ApplyThemeChrome(refreshServiceResults: false);
            UpdatePinState();
            ServiceResultViewHost.RefreshAppearance(_resultControls);
        }

        /// <summary>
        /// Show/hide quick-action buttons per user settings. Source-play and swap are hidden
        /// in compact chrome, and swap only shows in Translation mode — matching the gating
        /// applied by ApplyThemeChrome and the mode-switch logic.
        /// </summary>
        private void ApplyButtonVisibility()
        {
            var settings = SettingsService.Instance;
            var compact = IsCompactChrome;
            PinButton.Visibility = !compact && settings.ShowPinButton ? Visibility.Visible : Visibility.Collapsed;
            OcrButton.Visibility = !compact && settings.ShowOcrButton ? Visibility.Visible : Visibility.Collapsed;
            ApplySavedItemsHeaderVisibility();

            SourcePlayButton.Visibility = (!compact && settings.ShowSourcePlayButton)
                ? Visibility.Visible : Visibility.Collapsed;

            var showSwap = !compact && settings.ShowSwapButton && _currentMode == QueryMode.Translation;
            SwapLanguageButton.Visibility = showSwap ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// Folds History and Favorites into the "..." overflow when the header is short of room.
        /// </summary>
        /// <remarks>
        /// Settings is deliberately not part of this, and must never be added to it: it is the
        /// only way into the settings page, so it stays a directly visible button at every width.
        /// Everything else in the header may fold, shrink or hide.
        /// </remarks>
        private void ApplySavedItemsHeaderVisibility()
        {
            var useMoreMenu = IsCompactChrome || RootGrid.ActualWidth < SavedItemsHeaderBreakpoint;
            HistoryButton.Visibility = useMoreMenu ? Visibility.Collapsed : Visibility.Visible;
            FavoritesButton.Visibility = useMoreMenu ? Visibility.Collapsed : Visibility.Visible;
            SavedItemsMoreButton.Visibility = useMoreMenu ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// Records whether the theme/connection chrome wants the status pill, then lets the width
        /// gate have the final say.
        /// </summary>
        private void SetStatusIndicatorWanted(bool wanted)
        {
            _statusChromeWantsIndicator = wanted;
            ApplyStatusIndicatorVisibility();
        }

        /// <summary>
        /// Hides the status pill while the header is too narrow to carry it. Its column is Auto,
        /// so the room it takes comes out of the title; leaving it up would push the title under
        /// the pill, since a Grid does not clip a child to its cell.
        /// </summary>
        private void ApplyStatusIndicatorVisibility()
        {
            // Width 0 means the header has not been measured yet; do not hide on that.
            var wideEnough = RootGrid.ActualWidth <= 0
                || RootGrid.ActualWidth >= StatusIndicatorBreakpoint;

            StatusIndicator.Visibility = _statusChromeWantsIndicator && wideEnough
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void OnHistoryClicked(object sender, RoutedEventArgs e)
        {
            App.OpenSavedItems(SavedItemsSection.History);
        }

        private void OnFavoritesClicked(object sender, RoutedEventArgs e)
        {
            App.OpenSavedItems(SavedItemsSection.Favorites);
        }

        private void OnSettingsClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                var transition = new Microsoft.UI.Xaml.Media.Animation.SlideNavigationTransitionInfo
                {
                    Effect = Microsoft.UI.Xaml.Media.Animation.SlideNavigationTransitionEffect.FromRight
                };
                if (!Frame.Navigate(typeof(SettingsPage), null, transition))
                {
                    HidePageNavigationLoading();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainPage] Failed to navigate to settings: {ex.Message}");
                CrashDiagnostics.LogException("MainPage.NavigateSettings", ex, isTerminating: false, isHandled: true);
                HidePageNavigationLoading();
            }
        }

        private void HidePageNavigationLoading()
        {
            if (PageNavigationLoadingOverlay is null || PageNavigationLoadingRing is null)
            {
                return;
            }

            PageNavigationLoadingRing.IsActive = false;
            PageNavigationLoadingOverlay.Visibility = Visibility.Collapsed;
            SettingsButton.IsEnabled = true;
        }

        /// <summary>
        /// Restores a saved query into the quick-translation surface and runs it again.
        /// </summary>
        public void RerunSavedQuery(SavedQueryRerunRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!_isLoaded)
            {
                Interlocked.Exchange(ref _pendingSavedQueryRerun, request);
                return;
            }

            _ = RerunSavedQueryAsync(request);
        }
        private async Task RerunSavedQueryAsync(SavedQueryRerunRequest request)
        {
            if (!await SwitchModeAsync(QueryMode.Translation))
            {
                return;
            }

            var sourceLanguage = LanguageCodes.FromIso639(request.SourceLanguage);
            var targetLanguage = LanguageCodes.FromIso639(request.TargetLanguage);
            _suppressSourceLanguageSelectionChanged = true;
            try
            {
                var sourceIndex = LanguageComboHelper.FindLanguageIndex(SourceLangCombo, sourceLanguage);
                if (sourceIndex >= 0)
                {
                    SourceLangCombo.SelectedIndex = sourceIndex;
                }

            }
            finally
            {
                _suppressSourceLanguageSelectionChanged = false;
            }

            RebuildTargetCombos(targetLanguage);
            _targetLanguageSelector.MarkManualSelection();
            RefreshQuickQueryModePreview();
            HideSuggestionPopup();
            InputTextBox.Text = request.SourceText;
            await StartQueryTrackedAsync(QuerySourceKind.HistoryRerun);
        }

        /// <summary>
        /// Set text to translate (called from external sources like hotkey).
        /// </summary>
        public void SetTextAndTranslate(string text, QuerySourceKind sourceKind = QuerySourceKind.Manual, string? focusedServiceId = null)
        {
            ResetServiceProfileForExternalQuery();
            var version = _externalTranslationRequests.Begin();
            SetExternalLoading(false);
            _ = SetTextAndTranslateAsync(text, sourceKind, focusedServiceId, version);
        }

        /// <summary>Queue an external OCR/selection query if this page is still loading.</summary>
        public void SetTextAndTranslateWhenReady(string text, QuerySourceKind sourceKind = QuerySourceKind.Manual, string? focusedServiceId = null)
        {
            var version = _externalTranslationRequests.Begin();
            SetExternalLoading(false);
            if (!_isLoaded || _detectionService is null)
            {
                _pendingExternalTranslation = (text, sourceKind, focusedServiceId, version);
                return;
            }
            _ = SetTextAndTranslateAsync(text, sourceKind, focusedServiceId, version);
        }

        public void ShowExternalBusy(string statusText, int operationToken = 0)
        {
            if (operationToken != 0)
            {
                while (true)
                {
                    var current = Volatile.Read(ref _externalBusyOperationToken);
                    if (operationToken <= current) return;
                    if (Interlocked.CompareExchange(ref _externalBusyOperationToken, operationToken, current) == current) break;
                }
            }

            SetStatusSummary(statusText, important: false);
            SetExternalLoading(true);
        }

        public void ClearExternalBusy(string? statusText, int operationToken = 0)
        {
            if (!TryClearExternalBusyOperation(ref _externalBusyOperationToken, operationToken))
            {
                return;
            }

            SetExternalLoading(false);
            SetStatusSummary(statusText ?? "", important: !string.IsNullOrWhiteSpace(statusText));
        }

        private async Task SetTextAndTranslateAsync(
            string text,
            QuerySourceKind sourceKind,
            string? focusedServiceId,
            long requestVersion)
        {
            await _externalTranslationRequests.RunLatestAsync(
                requestVersion,
                () => EnsureTranslationModeForExternalQueryAsync(requestVersion),
                () =>
                {
                    if (!_isLoaded || _isClosing)
                    {
                        return;
                    }

                    _targetLanguageSelector.Reset();
                    HideSuggestionPopup();
                    InputTextBox.Text = text;
                    QueueInputFocusAndSelectAll();
                    _ = StartQueryTrackedAsync(sourceKind, focusedServiceId);
                });
        }

        private async Task<bool> EnsureTranslationModeForExternalQueryAsync(long requestVersion)
        {
            while (_isLoaded && !_isClosing && _externalTranslationRequests.IsCurrent(requestVersion))
            {
                if (_isModeSwitching)
                {
                    var pendingSwitch = _modeSwitchCompletion?.Task;
                    if (pendingSwitch is null)
                    {
                        return false;
                    }

                    await pendingSwitch;
                    continue;
                }

                if (_currentMode == QueryMode.Translation)
                {
                    return true;
                }

                if (await SwitchModeAsync(QueryMode.Translation))
                {
                    return true;
                }
            }

            return false;
        }

        public void QueueInputFocusAndSelectAll()
        {
            QueueInputFocusAndSelectAllCore(InputFocusMaxAttempts);
        }

        private void QueueInputFocusAndSelectAllCore(int attemptsRemaining)
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                var attempt = InputFocusMaxAttempts - attemptsRemaining + 1;

                if (_isClosing)
                {
                    Debug.WriteLine($"[MainPage] QueueInputFocusAndSelectAll attempt {attempt}/{InputFocusMaxAttempts}: aborted because page is closing");
                    return;
                }

                if (!_isLoaded || InputTextBox.XamlRoot is null || !InputTextBox.IsEnabled)
                {
                    Debug.WriteLine(
                        $"[MainPage] QueueInputFocusAndSelectAll attempt {attempt}/{InputFocusMaxAttempts}: " +
                        $"loaded={_isLoaded}, xamlRootReady={InputTextBox.XamlRoot is not null}, enabled={InputTextBox.IsEnabled}");
                    if (attemptsRemaining > 1)
                    {
                        await Task.Delay(InputFocusRetryDelayMs);
                        QueueInputFocusAndSelectAllCore(attemptsRemaining - 1);
                    }
                    return;
                }

                var focusResult = InputTextBox.Focus(FocusState.Programmatic);
                if (focusResult)
                {
                    InputTextBox.SelectAll();
                }

                var focusedElement = FocusManager.GetFocusedElement(InputTextBox.XamlRoot);
                var hasInputFocus = ReferenceEquals(focusedElement, InputTextBox);
                Debug.WriteLine(
                    $"[MainPage] QueueInputFocusAndSelectAll attempt {attempt}/{InputFocusMaxAttempts}: " +
                    $"focusResult={focusResult}, hasInputFocus={hasInputFocus}, focusedElement={focusedElement?.GetType().Name ?? "<null>"}");

                if (hasInputFocus)
                {
                    return;
                }

                if (attemptsRemaining > 1)
                {
                    await Task.Delay(InputFocusRetryDelayMs);
                    QueueInputFocusAndSelectAllCore(attemptsRemaining - 1);
                }
            });
        }

        /// <summary>
        /// Cancel the current query's CTS without disposing it; disposal happens in StartQueryAsync's finally.
        /// </summary>
        private void CancelCurrentQuery()
        {
            var cts = _queryCallbackOwnership.CurrentForCancellation;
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

        private void CancelTransientQueriesForNavigation()
        {
            CancelCurrentQuery();

            // Disposal is still owned by OnServiceQueryRequested finally.
            var manualCts = Interlocked.Exchange(ref _manualQueryCts, null);
            try { manualCts?.Cancel(); } catch (ObjectDisposedException) { }

            _suggestionDebounceTimer.Stop();
            HideSuggestionPopup();
        }

        private void OnInputTextBoxGotFocus(object sender, RoutedEventArgs e)
        {
            App.InvalidatePendingFloatingWindowCaptures();
        }

        private void OnInputTextChanged(object sender, TextChangedEventArgs e)
        {
            App.InvalidatePendingFloatingWindowCaptures();
            if (_suppressSuggestionTextChanged)
            {
                return;
            }

            ExitSuggestionNavigationMode();
            _suggestionRequestId++;

            if (IsCurrentWordJustAccepted())
            {
                _suggestionDebounceTimer.Stop();
                HideSuggestionPopup();
                return;
            }

            if (!ShouldShowSuggestions(InputTextBox.Text) ||
                GetActiveLocalDictionaryServiceIds().Count == 0 ||
                !TryGetActiveSuggestionToken(InputTextBox.Text, InputTextBox.SelectionStart, out _))
            {
                _suggestionDebounceTimer.Stop();
                HideSuggestionPopup();
                return;
            }

            _suggestionDebounceTimer.Stop();
            _suggestionDebounceTimer.Start();
        }

        private bool IsCurrentWordJustAccepted()
        {
            if (_lastAcceptedSuggestion is not (int acceptedStart, string acceptedText))
            {
                return false;
            }

            var text = InputTextBox.Text ?? string.Empty;
            if (text.Length < acceptedStart + acceptedText.Length ||
                !text.AsSpan(acceptedStart, acceptedText.Length).SequenceEqual(acceptedText))
            {
                _lastAcceptedSuggestion = null;
                return false;
            }

            if (!TryGetActiveSuggestionToken(text, InputTextBox.SelectionStart, out var currentToken) ||
                currentToken.StartIndex != acceptedStart)
            {
                _lastAcceptedSuggestion = null;
                return false;
            }

            return true;
        }

        private async void OnSuggestionDebounceTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            if (!TryGetActiveSuggestionToken(InputTextBox.Text, InputTextBox.SelectionStart, out var token))
            {
                HideSuggestionPopup();
                return;
            }

            await RunSuggestionQueryAsync(
                token,
                useWildcard: false,
                limit: 5,
                requestIdSnapshot: _suggestionRequestId);
        }

        private Task ShowWildcardSuggestionsAsync(string inputText, int selectionStart)
        {
            if (!TryGetWildcardSuggestionToken(inputText, selectionStart, out var token))
            {
                HideSuggestionPopup();
                return Task.CompletedTask;
            }

            return RunSuggestionQueryAsync(token, useWildcard: true, limit: 10, requestIdSnapshot: _suggestionRequestId);
        }

        private async Task RunSuggestionQueryAsync(
            SuggestionTokenContext token,
            bool useWildcard,
            int limit,
            int requestIdSnapshot)
        {
            if (!ShouldShowSuggestions(InputTextBox.Text))
            {
                HideSuggestionPopup();
                return;
            }

            var serviceIds = GetActiveLocalDictionaryServiceIds();
            if (serviceIds.Count == 0)
            {
                HideSuggestionPopup();
                return;
            }

            try
            {
                var service = LocalDictionaryIndexService.Instance;
                var suggestions = useWildcard
                    ? await service.MatchAsync(token.QueryText, serviceIds, limit).ConfigureAwait(true)
                    : await service.CompleteAsync(token.QueryText, serviceIds, limit).ConfigureAwait(true);

                if (requestIdSnapshot != _suggestionRequestId)
                {
                    return;
                }

                var currentTokenIsValid = useWildcard
                    ? TryGetWildcardSuggestionToken(InputTextBox.Text, InputTextBox.SelectionStart, out var currentWildcardToken) && currentWildcardToken == token
                    : TryGetActiveSuggestionToken(InputTextBox.Text, InputTextBox.SelectionStart, out var currentPrefixToken) && currentPrefixToken == token;

                if (!currentTokenIsValid || !ShouldShowSuggestions(InputTextBox.Text))
                {
                    HideSuggestionPopup();
                    return;
                }

                ShowSuggestions(suggestions, token);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainPage] Suggestion query failed (wildcard={useWildcard}): {ex.Message}");
                HideSuggestionPopup();
            }
        }

        private Task ApplySuggestionAsync(SuggestionItem suggestion)
        {
            var token = _activeSuggestionToken;
            _suggestionRequestId++;
            _suggestionDebounceTimer.Stop();
            HideSuggestionPopup();
            _suppressSuggestionTextChanged = true;
            try
            {
                if (token is SuggestionTokenContext activeToken)
                {
                    InputTextBox.Text = ReplaceSuggestionToken(InputTextBox.Text, activeToken, suggestion.Key, out var caretIndex);
                    InputTextBox.SelectionStart = caretIndex;
                    InputTextBox.SelectionLength = 0;
                    _lastAcceptedSuggestion = (activeToken.StartIndex, suggestion.Key);
                }
                else
                {
                    InputTextBox.Text = suggestion.Key;
                    InputTextBox.SelectionStart = suggestion.Key.Length;
                    InputTextBox.SelectionLength = 0;
                    _lastAcceptedSuggestion = (0, suggestion.Key);
                }
            }
            finally
            {
                _suppressSuggestionTextChanged = false;
            }

            QueueRestoreInputFocusFromSuggestionPopup();
            return Task.CompletedTask;
        }

        private void ShowSuggestions(IReadOnlyList<SuggestionItem> suggestions, SuggestionTokenContext token)
        {
            if (!IsInputTextBoxFocused())
            {
                HideSuggestionPopup();
                return;
            }

            _suggestionItems.Clear();
            foreach (var suggestion in suggestions)
            {
                _suggestionItems.Add(suggestion);
            }

            if (_suggestionItems.Count == 0)
            {
                HideSuggestionPopup();
                return;
            }

            _activeSuggestionToken = token;
            ExitSuggestionNavigationMode();
            UpdateSuggestionPopupPlacement();
            SuggestionPopup.IsOpen = true;
        }

        private void HideSuggestionPopup()
        {
            if (SuggestionPopup.IsOpen)
            {
                SuggestionPopup.IsOpen = false;
            }

            _activeSuggestionToken = null;
            ExitSuggestionNavigationMode();
            _suggestionItems.Clear();
        }

        private void MoveSuggestionSelection(int delta)
        {
            if (_suggestionItems.Count == 0)
            {
                return;
            }

            var selectedIndex = SuggestionListView.SelectedIndex;
            if (selectedIndex < 0)
            {
                selectedIndex = delta > 0 ? 0 : _suggestionItems.Count - 1;
            }
            else
            {
                selectedIndex = Math.Clamp(selectedIndex + delta, 0, _suggestionItems.Count - 1);
            }

            SuggestionListView.SelectedIndex = selectedIndex;
            SuggestionListView.ScrollIntoView(SuggestionListView.SelectedItem);
        }

        private void UpdateSuggestionPopupPlacement()
        {
            if (_suggestionItems.Count == 0)
            {
                return;
            }

            try
            {
                var transform = InputTextBox.TransformToVisual(RootGrid);
                var topLeft = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                var popupWidth = Math.Clamp(Math.Max(220d, InputTextBox.ActualWidth * 0.4d), 220d, 320d);
                var anchorRectAvailable = TryGetSuggestionAnchorRect(out var anchorRect);
                var anchorX = anchorRectAvailable ? topLeft.X + anchorRect.X : topLeft.X;
                var anchorY = anchorRectAvailable
                    ? topLeft.Y + anchorRect.Y + Math.Max(anchorRect.Height, 18d) + 4d
                    : topLeft.Y + InputTextBox.ActualHeight + 4d;
                var maxHorizontalOffset = Math.Max(0d, RootGrid.ActualWidth - popupWidth - 8d);

                SuggestionPopup.HorizontalOffset = Math.Clamp(anchorX, 0d, maxHorizontalOffset);
                SuggestionPopup.VerticalOffset = Math.Max(0d, anchorY);
                SuggestionPopupBorder.Width = popupWidth;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainPage] Failed to update suggestion popup placement: {ex.Message}");
            }
        }

        private void OnInputTextBoxSizeChanged(object sender, SizeChangedEventArgs e)
            => UpdateSuggestionPopupPlacement();

        private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateSuggestionPopupPlacement();
            ApplySavedItemsHeaderVisibility();
            ApplyStatusIndicatorVisibility();
        }

        private void OnSuggestionPopupOpened(object? sender, object e)
            => QueueRestoreInputFocusFromSuggestionPopup();

        private void OnSuggestionPopupClosed(object? sender, object e)
        {
            _activeSuggestionToken = null;
            ExitSuggestionNavigationMode();
            _suggestionItems.Clear();
        }

        private void OnSuggestionListViewGettingFocus(UIElement sender, GettingFocusEventArgs args)
        {
            args.Cancel = true;
            QueueRestoreInputFocusFromSuggestionPopup();
        }

        private async void OnSuggestionItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is SuggestionItem suggestion)
            {
                await ApplySuggestionAsync(suggestion);
            }
        }

        private bool ShouldShowSuggestions(string? text)
        {
            if (!_isLoaded ||
                _isClosing ||
                !_settings.EnableLocalDictionarySuggestions ||
                _currentMode != QueryMode.Translation ||
                string.IsNullOrWhiteSpace(text) ||
                text.Length > 120 ||
                text.Contains('\n') ||
                text.Contains('\r'))
            {
                return false;
            }

            return true;
        }

        private List<string> GetActiveLocalDictionaryServiceIds()
        {
            if (_serviceResults.Count == 0)
            {
                return [];
            }

            using var handle = TranslationManagerService.Instance.AcquireHandle();
            var manager = handle.Manager;
            var serviceIds = new List<string>();

            foreach (var result in _serviceResults)
            {
                if (!manager.Services.TryGetValue(result.ServiceId, out var service) ||
                    service is not MdxDictionaryTranslationService mdxService ||
                    !mdxService.IsConfigured)
                {
                    continue;
                }

                serviceIds.Add(result.ServiceId);
            }

            return serviceIds;
        }

        private void EnterSuggestionNavigationMode()
        {
            if (!SuggestionPopup.IsOpen || _suggestionItems.Count == 0)
            {
                return;
            }

            _isSuggestionNavigationActive = true;
            SuggestionListView.SelectedIndex = 0;
            SuggestionListView.ScrollIntoView(SuggestionListView.SelectedItem);
        }

        private void ExitSuggestionNavigationMode()
        {
            _isSuggestionNavigationActive = false;
            SuggestionListView.SelectedItem = null;
        }

        private bool IsInputTextBoxFocused()
        {
            if (InputTextBox.XamlRoot is null)
            {
                return false;
            }

            return ReferenceEquals(FocusManager.GetFocusedElement(InputTextBox.XamlRoot), InputTextBox);
        }

        private void QueueRestoreInputFocusFromSuggestionPopup()
        {
            if (_isClosing || !_isLoaded || InputTextBox.XamlRoot is null)
            {
                return;
            }

            var textLength = InputTextBox.Text?.Length ?? 0;
            var selectionStart = Math.Clamp(InputTextBox.SelectionStart, 0, textLength);
            var selectionLength = Math.Clamp(InputTextBox.SelectionLength, 0, textLength - selectionStart);

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosing || !_isLoaded || InputTextBox.XamlRoot is null)
                {
                    return;
                }

                if (ReferenceEquals(FocusManager.GetFocusedElement(InputTextBox.XamlRoot), InputTextBox))
                {
                    return;
                }

                if (!InputTextBox.Focus(FocusState.Programmatic))
                {
                    return;
                }

                var currentTextLength = InputTextBox.Text?.Length ?? 0;
                var safeSelectionStart = Math.Clamp(selectionStart, 0, currentTextLength);
                var safeSelectionLength = Math.Clamp(selectionLength, 0, currentTextLength - safeSelectionStart);
                InputTextBox.SelectionStart = safeSelectionStart;
                InputTextBox.SelectionLength = safeSelectionLength;
            });
        }

        private bool TryGetSuggestionAnchorRect(out Windows.Foundation.Rect anchorRect)
        {
            anchorRect = default;
            var text = InputTextBox.Text;
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            var selectionStart = Math.Clamp(InputTextBox.SelectionStart, 0, text.Length);
            var characterIndex = selectionStart == 0 ? 0 : Math.Min(selectionStart - 1, text.Length - 1);
            var trailingEdge = selectionStart != 0;

            try
            {
                anchorRect = InputTextBox.GetRectFromCharacterIndex(characterIndex, trailingEdge);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MainPage] Failed to resolve suggestion anchor rect: {ex.Message}");
                return false;
            }
        }

        internal static SuggestionNavigationCommand ResolveSuggestionNavigationCommand(
            VirtualKey key,
            bool popupOpen,
            bool navigationActive,
            bool hasSuggestions,
            bool hasSelectedSuggestion,
            bool isShiftDown)
        {
            if (!popupOpen)
            {
                return SuggestionNavigationCommand.None;
            }

            if (key == VirtualKey.Escape)
            {
                return SuggestionNavigationCommand.HidePopup;
            }

            if (key == VirtualKey.Tab)
            {
                if (navigationActive)
                {
                    return SuggestionNavigationCommand.ExitNavigation;
                }

                return hasSuggestions && !isShiftDown
                    ? SuggestionNavigationCommand.EnterNavigation
                    : SuggestionNavigationCommand.None;
            }

            if (key == VirtualKey.Down && hasSuggestions)
            {
                return navigationActive
                    ? SuggestionNavigationCommand.MoveNext
                    : SuggestionNavigationCommand.EnterNavigation;
            }

            if (!navigationActive)
            {
                return SuggestionNavigationCommand.None;
            }

            return key switch
            {
                VirtualKey.Up when hasSuggestions => SuggestionNavigationCommand.MovePrevious,
                VirtualKey.Enter when hasSelectedSuggestion => SuggestionNavigationCommand.ApplySelection,
                _ => SuggestionNavigationCommand.None
            };
        }

        internal static bool TryGetActiveSuggestionToken(
            string? text,
            int selectionStart,
            out SuggestionTokenContext token)
        {
            token = default;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            selectionStart = Math.Clamp(selectionStart, 0, text.Length);
            int probeIndex;
            if (selectionStart == text.Length)
            {
                probeIndex = text.Length - 1;
            }
            else if (!IsSuggestionWordChar(text[selectionStart]) && selectionStart > 0)
            {
                probeIndex = selectionStart - 1;
            }
            else
            {
                probeIndex = selectionStart;
            }

            while (probeIndex >= 0 &&
                   !char.IsWhiteSpace(text[probeIndex]) &&
                   !IsSuggestionWordChar(text[probeIndex]))
            {
                probeIndex--;
            }

            if (probeIndex < 0 || char.IsWhiteSpace(text[probeIndex]))
            {
                return false;
            }

            var rawStart = probeIndex;
            while (rawStart > 0 && !char.IsWhiteSpace(text[rawStart - 1]))
            {
                rawStart--;
            }

            var rawEnd = probeIndex + 1;
            while (rawEnd < text.Length && !char.IsWhiteSpace(text[rawEnd]))
            {
                rawEnd++;
            }

            for (var i = rawStart; i < rawEnd; i++)
            {
                if (text[i] is '*' or '?')
                {
                    return false;
                }
            }

            var start = rawStart;
            while (start < rawEnd && !IsSuggestionWordChar(text[start]))
            {
                start++;
            }

            var end = rawEnd;
            while (end > start && !IsSuggestionWordChar(text[end - 1]))
            {
                end--;
            }

            if (start >= end)
            {
                return false;
            }

            for (var i = start; i < end; i++)
            {
                if (!IsSuggestionWordChar(text[i]))
                {
                    return false;
                }
            }

            token = new SuggestionTokenContext(text[start..end], start, end - start);
            return true;
        }

        internal static bool TryGetWildcardSuggestionToken(
            string? text,
            int selectionStart,
            out SuggestionTokenContext token)
        {
            token = default;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            selectionStart = Math.Clamp(selectionStart, 0, text.Length);
            int probeIndex;
            if (selectionStart == text.Length)
            {
                probeIndex = text.Length - 1;
            }
            else if (!IsWildcardTokenChar(text[selectionStart]) && selectionStart > 0)
            {
                probeIndex = selectionStart - 1;
            }
            else
            {
                probeIndex = selectionStart;
            }

            while (probeIndex >= 0 &&
                   !char.IsWhiteSpace(text[probeIndex]) &&
                   !IsWildcardTokenChar(text[probeIndex]))
            {
                probeIndex--;
            }

            if (probeIndex < 0 || char.IsWhiteSpace(text[probeIndex]))
            {
                return false;
            }

            var rawStart = probeIndex;
            while (rawStart > 0 && !char.IsWhiteSpace(text[rawStart - 1]))
            {
                rawStart--;
            }

            var rawEnd = probeIndex + 1;
            while (rawEnd < text.Length && !char.IsWhiteSpace(text[rawEnd]))
            {
                rawEnd++;
            }

            var start = rawStart;
            while (start < rawEnd && !IsWildcardTokenChar(text[start]))
            {
                start++;
            }

            var end = rawEnd;
            while (end > start && !IsWildcardTokenChar(text[end - 1]))
            {
                end--;
            }

            if (start >= end)
            {
                return false;
            }

            var hasWildcard = false;
            var hasLiteral = false;
            for (var i = start; i < end; i++)
            {
                var c = text[i];
                if (!IsWildcardTokenChar(c))
                {
                    return false;
                }
                if (c is '*' or '?')
                {
                    hasWildcard = true;
                }
                else
                {
                    hasLiteral = true;
                }
            }

            if (!hasWildcard || !hasLiteral)
            {
                return false;
            }

            token = new SuggestionTokenContext(text[start..end], start, end - start);
            return true;
        }

        internal static bool IsWildcardTokenChar(char value)
            => IsSuggestionWordChar(value) || value is '*' or '?';

        internal static string ReplaceSuggestionToken(
            string? text,
            SuggestionTokenContext token,
            string replacement,
            out int caretIndex)
        {
            var source = text ?? string.Empty;
            var start = Math.Clamp(token.StartIndex, 0, source.Length);
            var length = Math.Clamp(token.Length, 0, source.Length - start);
            caretIndex = start + replacement.Length;
            return source[..start] + replacement + source[(start + length)..];
        }

        internal static bool IsSuggestionWordChar(char value)
            => char.IsLetterOrDigit(value) || value is '\'' or '-';

        /// <summary>
        /// Updates phonetic deduplication across all service result controls.
        /// The first service showing a phonetic displays it; subsequent services with
        /// the same phonetic will have it hidden to avoid duplication.
        /// </summary>
        private void UpdatePhoneticDeduplication()
        {
            ServiceResultViewHost.UpdatePhoneticDeduplication(_resultControls);
        }

        // ═══════════════════════════════════════════════
        //  ContentDialog helpers
        // ═══════════════════════════════════════════════

        /// <summary>
        /// Shows a ContentDialog, hiding any currently-open dialog first.
        /// WinUI 3 allows only one ContentDialog open at a time per XamlRoot.
        /// </summary>
        private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
        {
            try { _currentDialog?.Hide(); } catch (COMException) { }
            _currentDialog = dialog;

            try
            {
                return await dialog.ShowAsync();
            }
            finally
            {
                if (_currentDialog == dialog)
                {
                    _currentDialog = null;
                }
            }
        }

        /// <summary>
        /// Checks whether the ONNX layout model is downloaded. If not, prompts the user
        /// to download it. Returns the layout detection mode to use.
        /// Only prompts for PDF mode; non-PDF modes always use heuristic.
        /// If download fails, falls back to heuristic instead of failing the translation.
        /// </summary>
        private async Task<LayoutDetectionMode> EnsureOnnxReadyAsync(
            LongDocumentInputMode inputMode, CancellationToken ct)
        {
            // ONNX layout detection only applies to PDF input
            if (inputMode is not LongDocumentInputMode.Pdf)
                return LayoutDetectionMode.Heuristic;

            var downloadService = LongDocumentService.GetLayoutModelDownloadService();
            if (downloadService.IsReady)
                return LayoutDetectionMode.OnnxLocal;

            var loc = LocalizationService.Instance;
            var dialog = new ContentDialog
            {
                Title = loc.GetString("LongDoc_OnnxDownloadTitle"),
                Content = loc.GetString("LongDoc_OnnxDownloadMessage"),
                PrimaryButtonText = loc.GetString("LongDoc_Download"),
                CloseButtonText = loc.GetString("LongDoc_Skip"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            var result = await ShowDialogAsync(dialog);
            if (result == ContentDialogResult.Primary)
            {
                LongDocStatusText.Text = loc.GetString("LongDoc_OnnxDownloadTitle") + "...";
                var progress = new Progress<ModelDownloadProgress>(p =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;
                        var pct = p.TotalBytes > 0 ? (int)(p.BytesDownloaded * 100 / p.TotalBytes) : 0;
                        LongDocStatusText.Text = $"{loc.GetString("LongDoc_OnnxDownloadTitle")}: {pct}%";
                    });
                });

                try
                {
                    await downloadService.EnsureAvailableAsync(progress, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw; // User cancellation should abort the entire operation
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[MainPage] ONNX download failed, falling back to heuristic: {ex.Message}");
                    LongDocStatusText.Text = loc.GetString("LongDoc_OnnxDownloadFailed_Fallback");
                }
            }

            return downloadService.IsReady ? LayoutDetectionMode.OnnxLocal : LayoutDetectionMode.Heuristic;
        }

        /// <summary>
        /// Checks whether a CJK font is needed for the target language and output is PDF.
        /// If the font is not downloaded, prompts the user to download it.
        /// </summary>
        private async Task EnsureCjkFontReadyAsync(TranslationLanguage targetLang, CancellationToken ct)
        {
            if (!FontDownloadService.RequiresCjkFont(targetLang))
                return;

            using var fontService = new FontDownloadService();
            if (fontService.IsFontDownloaded(targetLang))
                return;

            var loc = LocalizationService.Instance;
            var langEntry = LanguageComboHelper.AllLanguages.FirstOrDefault(l => l.Language == targetLang);
            var langName = langEntry.LocalizationKey != null ? loc.GetString(langEntry.LocalizationKey) : targetLang.ToString();
            var dialog = new ContentDialog
            {
                Title = loc.GetString("LongDoc_CjkFontTitle"),
                Content = string.Format(loc.GetString("LongDoc_CjkFontMessage"), langName),
                PrimaryButtonText = loc.GetString("LongDoc_Download"),
                CloseButtonText = loc.GetString("LongDoc_Skip"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            var result = await ShowDialogAsync(dialog);
            if (result == ContentDialogResult.Primary)
            {
                LongDocStatusText.Text = loc.GetString("LongDoc_CjkFontTitle") + "...";
                var progress = new Progress<ModelDownloadProgress>(p =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isClosing) return;
                        var pct = p.TotalBytes > 0 ? (int)(p.BytesDownloaded * 100 / p.TotalBytes) : 0;
                        LongDocStatusText.Text = $"{loc.GetString("LongDoc_CjkFontTitle")}: {pct}%";
                    });
                });
                await fontService.EnsureFontAsync(targetLang, progress, ct);
            }
        }
    }
}
