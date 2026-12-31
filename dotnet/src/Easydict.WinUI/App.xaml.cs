using System.Runtime.InteropServices;
using Easydict.WinUI.Fixtures;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Win32;
using WinRT.Interop;

namespace Easydict.WinUI
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SwRestore = 9;

        private const uint WM_QUERYENDSESSION = 0x0011;
        private const uint WM_ENDSESSION = 0x0016;
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint WM_THEMECHANGED = 0x031A;
        private const nuint AppWindowSubclassId = 2;

        private delegate nint SubclassProc(
            nint hWnd,
            uint uMsg,
            nint wParam,
            nint lParam,
            nuint uIdSubclass,
            nuint dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(
            nint hWnd,
            SubclassProc pfnSubclass,
            nuint uIdSubclass,
            nuint dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool RemoveWindowSubclass(
            nint hWnd,
            SubclassProc pfnSubclass,
            nuint uIdSubclass);

        [DllImport("comctl32.dll")]
        private static extern nint DefSubclassProc(
            nint hWnd,
            uint uMsg,
            nint wParam,
            nint lParam);

        private Window? _window;
        private MainPage? _cachedMainPage;
        private long _externalQueryRequestGeneration;
        private TrayIconService? _trayIconService;
        private HotkeyService? _hotkeyService;
        private ClipboardService? _clipboardService;
        private MouseHookService? _mouseHookService;
        private PopButtonService? _popButtonService;
        private HoverWordLookupService? _hoverWordLookupService;
        private OcrTranslateService? _ocrTranslateService;
        private AppWindow? _appWindow;
        private WeakReference<MainPage>? _mainPage;

        private bool? _lastSystemDark;
        private int _systemThemeRefreshQueued;
        private volatile bool _settingsReturnInProgress;
        private int _sessionEndQueryLogged;
        private nint _appWindowSubclassHwnd;
        private SubclassProc? _appWindowSubclassProc;
        private volatile bool _isSystemShutdownRequested;
        private int _iconRefreshRestartStarted;
        private bool _servicesInitialized;
        private Task? _shutdownCleanupTask;
        private bool _shutdownCleanupCompleted;
        private static int _pendingRedirectedOcrTranslate;
        private readonly FixtureLaunchOptions? _fixtureOptions;

        // IPC: named event for context menu --ocr-translate signaling
        private EventWaitHandle? _ocrSignalEvent;
        private Thread? _ocrSignalThread;

        private static App Instance => (App)Current;

        internal static bool IsSettingsReturnInProgress => Current is App app && app._settingsReturnInProgress;

        internal static void SetSettingsReturnInProgress(bool isInProgress)
        {
            if (Current is App app)
                app._settingsReturnInProgress = isInProgress;
        }

        private static bool IsDebugEnvFlagEnabled(string variableName)
        {
#if DEBUG
            var value = Environment.GetEnvironmentVariable(variableName);
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
#else
            return false;
#endif
        }

        private static bool IsMouseSelectionTranslateDisabledForDebug()
            => IsDebugEnvFlagEnabled("EASYDICT_DEBUG_DISABLE_MOUSE_SELECTION_TRANSLATE");

        private static bool IsMemoryAbVariantB()
        {
            var mode = Environment.GetEnvironmentVariable("EASYDICT_UIA_MEMORY_AB_MODE");
            return string.Equals(mode, "B", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Gets the main window instance.
        /// </summary>
        public static Window? MainWindow => Instance._window;
        private string? _pendingExternalQueryText;
        private QuerySourceKind _pendingExternalQuerySource;
        private string? _pendingExternalQueryServiceId;
        private MainPage.ServiceProfile _pendingExternalQueryProfile = MainPage.ServiceProfile.Main;
        private long _pendingExternalQueryGeneration;
        private bool _pendingExternalQueryFromSavedItems;
        private bool _hideMainWindowOnDeactivate;
        private long _mainWindowActivationGeneration;

        /// <summary>
        /// In-flight or completed read of whether Windows will launch the app.
        /// Null when the read could not be completed. The read does not change startup state.
        /// </summary>
        public static Task<bool?> LaunchAtStartupRead { get; private set; } = Task.FromResult<bool?>(null);

        /// <summary>
        /// Opens a saved-items section from any application window without rebuilding the
        /// main window or accumulating duplicate history entries.
        /// </summary>
        internal static void OpenSavedItems(SavedItemsSection section)
        {
            var app = Instance;
            var dispatcher = app._window?.DispatcherQueue;
            dispatcher?.TryEnqueue(async () =>
            {
                app.ShowAndActivateWindow();
                var frame = app.EnsureRootFrame();
                if (frame is null)
                {
                    return;
                }

                if (frame.Content is Views.SavedItemsPage savedItemsPage)
                {
                    await savedItemsPage.ShowSectionAsync(section);
                    return;
                }

                _ = frame.Navigate(typeof(Views.SavedItemsPage), new SavedItemsNavigationRequest(section));
            });
        }

        /// <summary>
        /// Gets the HotkeyService instance for dynamic reloading.
        /// </summary>
        internal static HotkeyService? HotkeyService => Instance._hotkeyService;

        /// <summary>
        /// Event fired when clipboard text is received (for auto-translate).
        /// </summary>
        public static event Action<string>? ClipboardTextReceived;

        public App()
            : this(null)
        {
        }

        public App(FixtureLaunchOptions? fixtureOptions)
        {
            _fixtureOptions = fixtureOptions;
            // Language is managed by LocalizationService. SettingsPage.ApplyLocalization()
            // explicitly assigns each user-visible string from LocalizationService at runtime,
            // so x:Uid is intentionally not used in this codebase for app strings.
            this.InitializeComponent();

            // Easydict.WindowsAI lives below the UI layer and cannot reach LocalizationService
            // directly. The hook lets it surface localized hints in exception messages without
            // taking a dependency on UI services. Tests and non-UI consumers leave it null and
            // receive English defaults.
            Easydict.WindowsAI.WindowsLanguageModelClient.HintLocalizer =
                key => LocalizationService.Instance.GetString(key);

            this.UnhandledException += OnUnhandledException;
        }

        private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            var message = e.Exception?.ToString() ?? "Unknown error";
            CrashDiagnostics.LogException(
                "App.OnUnhandledException",
                e.Exception,
                isTerminating: false,
                isHandled: false);
            System.Diagnostics.Debug.WriteLine($"[App] Unhandled exception: {message}");

            if (CrashDiagnostics.IsProcessFatal(e.Exception))
            {
                return;
            }

            e.Handled = true;
            ShowErrorDialog(message);
        }

        private async void ShowErrorDialog(string message)
        {
            try
            {
                if (_window?.Content is not FrameworkElement root || root.XamlRoot is null)
                    return;

                var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = "Unexpected Error",
                    Content = message,
                    CloseButtonText = "OK",
                    XamlRoot = root.XamlRoot
                };
                await dialog.ShowAsync();
            }
            catch
            {
                // Dialog display must not throw
            }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            if (_fixtureOptions?.IsFixtureMode == true)
            {
                var fixtureWindow = new FixtureHostWindow(_fixtureOptions);
                _window = fixtureWindow;
                fixtureWindow.Activate();
                return;
            }

            LaunchAtStartupRead = ReadLaunchAtStartupAsync();
            DomainGlossaryService.Install();
            CrashDiagnostics.Log($"[OnLaunched] Starting - Args: {e.Arguments}");
            if (EasydictConditions.IsPackaged)
            {
                try
                {
                    CrashDiagnostics.Log($"[OnLaunched] Package: {Windows.ApplicationModel.Package.Current.Id.FullName}");
                }
                catch (Exception ex)
                {
                    CrashDiagnostics.Log($"[OnLaunched] Package: (read failed: {ex.Message})");
                }
            }
            else
            {
                CrashDiagnostics.Log("[OnLaunched] Package: (unpackaged)");
            }

            _window = new Window();
            _window.Activated += OnMainWindowActivated;
            CrashDiagnostics.Log("[OnLaunched] Window created");

            // Set window title
            _window.Title = "Easydict ᵇᵉᵗᵃ";

            // Set window size and get AppWindow reference
            try
            {
                _appWindow = ConfigureWindow(_window);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] ConfigureWindow failed: {ex}");
                // Fallback: get AppWindow without custom configuration
                try
                {
                    var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
                    var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWnd);
                    _appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
                }
                catch (Exception ex2)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] Fallback AppWindow retrieval failed: {ex2.Message}");
                }
            }

#if WINUI_TEST
            // The preview needs the initialized AppWindow to size the checkerboard host.
            // Run it after ConfigureWindow, but before tray/hotkey/services are started.
            if (Easydict.WinUI.Views.PopButtonTransparencyPreview.TryLaunch(_window, _appWindow))
            {
                CrashDiagnostics.Log("[OnLaunched] Pop-button transparency preview started; normal services were not initialized.");
                return;
            }
#endif

            // Set window icon for unpackaged scenarios
            if (_appWindow != null)
            {
                try
                {
                    WindowIconService.SetWindowIcon(_appWindow);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] SetWindowIcon failed: {ex.Message}");
                }

                // Handle window close to minimize to tray instead
                _appWindow.Closing += OnWindowClosing;
            }

            var rootFrame = EnsureRootFrame();
            if (rootFrame is null)
            {
                return;
            }

            CrashDiagnostics.Log("[OnLaunched] Navigating to MainPage...");
            _ = rootFrame.Navigate(typeof(MainPage), e.Arguments);
            CrashDiagnostics.Log("[OnLaunched] Navigation complete");

            CrashDiagnostics.Log("[OnLaunched] Activating window...");
            _window.Activate();
            CrashDiagnostics.Log("[OnLaunched] Window activated");

            // Only first-frame appearance is critical here. Tray/hotkeys/clipboard
            // listeners/global mouse hooks are scheduled after the UI queue has had a
            // chance to render, instead of delaying the first frame by ~100 ms.
            var startupSettings = SettingsService.Instance;
            ApplyAlwaysOnTop(startupSettings.AlwaysOnTop);
            RegisterSystemMessageHandlers();
            ApplyTheme(startupSettings.AppTheme);
            _ = InitializeSavedItemsAsync();
            CrashDiagnostics.Log("[OnLaunched] Scheduling background services...");
            if (!_window.DispatcherQueue.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    CompleteDeferredStartupServices))
            {
                CompleteDeferredStartupServices();
            }
            CrashDiagnostics.Log("[OnLaunched] Launch complete!");

            // If "minimize to tray on startup" is enabled, hide the window immediately
            // after activation (window must be activated first for services to initialize properly)
            var launchedByStartup = Program.IsStartupLaunch();
            if (launchedByStartup && startupSettings.MinimizeToTrayOnStartup && startupSettings.MinimizeToTray)
            {
                CrashDiagnostics.Log("[OnLaunched] MinimizeToTrayOnStartup enabled, hiding window");
                HideWindow();
            }

            TriggerStartupOcrTranslateIfNeeded();
            TryShowFirstLaunchQuickStart(e.Arguments);

            // Run region detection asynchronously after startup completes.
            // On first launch this detects China region and switches defaults (Google → Bing).
            // For returning users with saved settings this is a no-op.
            _ = SettingsService.Instance.InitializeRegionDefaultsAsync();
        }

        private static async Task<bool?> ReadLaunchAtStartupAsync()
        {
            var effective = await StartupService.ReadEffectiveEnabledAsync();
            CrashDiagnostics.Log(effective is bool enabled
                ? $"[OnLaunched] LaunchAtStartup read from system: {enabled}"
                : "[OnLaunched] LaunchAtStartup read unavailable");
            return effective;
        }

        private void InitializeServices()
        {
            if (_window == null) return;

            var settings = SettingsService.Instance;

            // Initialize system tray icon
            try
            {
                _trayIconService = new TrayIconService(_window, _appWindow);
                _trayIconService.OnTranslateClipboard += OnTrayTranslateClipboard;
                _trayIconService.OnOcrTranslate += OnTrayOcrTranslate;
                _trayIconService.OnOpenSettings += OnTrayOpenSettings;
                // Same path as the show-window hotkey: restores page content released by
                // the memory gate and raises an already-visible background window.
                _trayIconService.OnShowWindowRequested += ShowAndActivateWindow;
                _trayIconService.OnBrowserSupportAction += OnBrowserSupportAction;
                _trayIconService.Initialize();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] TrayIconService initialization failed: {ex}");
            }

            // Initialize hotkey service
            try
            {
                CrashDiagnostics.Log($"[App] Starting HotkeyService initialization... HWND: {WindowNative.GetWindowHandle(_window)}");
                CrashDiagnostics.Log($"[App] Hotkey settings: Show={settings.EnableShowWindowHotkey}, Translate={settings.EnableTranslateSelectionHotkey}, Mini={settings.EnableShowMiniWindowHotkey}, Fixed={settings.EnableShowFixedWindowHotkey}, OCR={settings.EnableOcrTranslateHotkey}, Silent={settings.EnableSilentOcrHotkey}");
                
                _hotkeyService = new HotkeyService(_window);
                _hotkeyService.OnShowWindow += OnShowWindowHotkey;
                _hotkeyService.OnTranslateSelection += OnTranslateSelectionHotkey;
                _hotkeyService.OnShowMiniWindow += OnShowMiniWindowHotkey;
                _hotkeyService.OnShowFixedWindow += OnShowFixedWindowHotkey;
                _hotkeyService.OnToggleMiniWindow += OnToggleMiniWindowHotkey;
                _hotkeyService.OnToggleFixedWindow += OnToggleFixedWindowHotkey;
                _hotkeyService.OnOcrTranslate += OnOcrTranslateHotkey;
                _hotkeyService.OnSilentOcr += OnSilentOcrHotkey;
                var hotkeyFailures = _hotkeyService.Initialize();
                if (EasydictConditions.ShouldShowHotkeyRegistrationWarnings)
                    QueueHotkeyRegistrationWarning(hotkeyFailures);
                CrashDiagnostics.Log("[App] HotkeyService initialization call completed.");
            }
            catch (Exception ex)
            {
                CrashDiagnostics.Log($"[App] HotkeyService initialization CRITICAL FAILURE: {ex}");
                System.Diagnostics.Debug.WriteLine($"[App] HotkeyService initialization failed: {ex}");
            }

            // OCR translate service is created lazily on first hotkey/tray/signal trigger.
            // Skipping eager construction at startup avoids the OcrTranslateService +
            // ScreenCaptureService allocation when the user never uses OCR. First-trigger
            // latency is negligible (cheap ctors; the real OCR engine is created per-call
            // inside OcrServiceFactory.Create()).
            //
            // The named-event listener still starts eagerly because external processes
            // (shell context menu, browser extension native bridge) signal it at any
            // time. The signal handler ensures the service exists before invoking it.
            try
            {
                _ocrSignalEvent = new EventWaitHandle(false, EventResetMode.AutoReset,
                    Program.OcrTranslateEventName);

                _ocrSignalThread = new Thread(() =>
                {
                    try
                    {
                        while (_ocrSignalEvent.WaitOne())
                        {
                            System.Diagnostics.Debug.WriteLine("[App] OCR signal received from context menu");
                            _window.DispatcherQueue.TryEnqueue(async () =>
                            {
                                try
                                {
                                    var ocrService = EnsureOcrTranslateService();
                                    if (ocrService != null)
                                    {
                                        await ocrService.OcrTranslateAsync();
                                    }
                                }
                                catch (Exception ex)
                                {
                                    System.Diagnostics.Debug.WriteLine(
                                        $"[App] Context menu OCR error: {ex.Message}");
                                }
                            });
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        // Event disposed during shutdown — exit gracefully
                    }
                })
                {
                    IsBackground = true,
                    Name = "OcrSignalListener"
                };
                _ocrSignalThread.Start();
                System.Diagnostics.Debug.WriteLine("[App] OCR signal listener started");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] OCR signal listener failed: {ex.Message}");
            }

            // Register Shell context menu if enabled
            try
            {
                if (settings.ShellContextMenu)
                {
                    ContextMenuService.Register();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] Shell context menu registration failed: {ex.Message}");
            }

            // Initialize clipboard service
            try
            {
                _clipboardService = new ClipboardService();
                _clipboardService.ShouldSkipClipboardChange = () =>
                {
                    var processName = PopButtonService.GetForegroundProcessName();
                    return SettingsService.Instance.IsMouseSelectionExcluded(processName);
                };
                _clipboardService.ShouldDeferClipboardChange = () => TextSelectionService.IsCapturingSelection;
                TextSelectionService.SelectionCaptureCompleted += _clipboardService.FlushDeferredClipboardChanges;
                _clipboardService.OnClipboardTextChanged += OnClipboardTextChanged;
                _clipboardService.IsMonitoringEnabled = settings.ClipboardMonitoring;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] ClipboardService initialization failed: {ex}");
            }

            // Initialize mouse selection translate service
            if (IsMouseSelectionTranslateDisabledForDebug())
            {
                System.Diagnostics.Debug.WriteLine(
                    "[App] Mouse selection translate disabled by EASYDICT_DEBUG_DISABLE_MOUSE_SELECTION_TRANSLATE");
            }
            else
            {
                try
                {
                    _mouseHookService = new MouseHookService();
                    _popButtonService = new PopButtonService(_window.DispatcherQueue, _mouseHookService);

                    _mouseHookService.IsCurrentAppExcluded = () =>
                    {
                        var processName = PopButtonService.GetForegroundProcessName();
                        return SettingsService.Instance.IsMouseSelectionExcluded(processName);
                    };
                    // Read live so a changed pop delay applies without re-wiring the hook.
                    _mouseHookService.MultiClickWaitCapProvider =
                        () => SettingsService.Instance.MouseSelectionPopDelayMs;
                    _mouseHookService.OnSelectionGesture += _popButtonService.OnSelectionGesture;
                    _mouseHookService.OnMouseDown += () => _popButtonService.Dismiss("MouseDown");
                    _mouseHookService.OnMouseScroll += () => _popButtonService.Dismiss("MouseScroll");
                    _mouseHookService.OnRightMouseDown += () => _popButtonService.Dismiss("RightMouseDown");
                    _mouseHookService.OnKeyDown += () => _popButtonService.Dismiss("KeyDown");

                    // Hover word lookup shares the same global hooks.
                    _hoverWordLookupService = new HoverWordLookupService(
                        _window.DispatcherQueue,
                        _mouseHookService,
                        new WordUnderCursorService(new WindowsOcrService(), OcrTranslateService.GetPreferredOcrLanguage));
                    _mouseHookService.OnMouseMove += _hoverWordLookupService.OnMouseMove;
                    _mouseHookService.OnKeyboardEvent += _hoverWordLookupService.OnKeyboardEvent;
                    _mouseHookService.OnMouseDown += () => _hoverWordLookupService?.DismissForInput("MouseDown");
                    _mouseHookService.OnMouseScroll += () => _hoverWordLookupService?.DismissForInput("MouseScroll");
                    _mouseHookService.OnRightMouseDown += () => _hoverWordLookupService?.DismissForInput("RightMouseDown");

                    _popButtonService.IsEnabled = settings.MouseSelectionTranslate;
                    _hoverWordLookupService.ApplyOptions(HoverLookupOptions.FromSettings(settings));

                    // Install the hooks when either feature needs them.
                    UpdateMouseHookInstallation();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] MouseSelectionTranslate initialization failed: {ex}");
                }
            }

            // Pre-warm TTS service to avoid first-use delay, but only when the user
            // is likely to use it. If AutoPlayTranslation is off the user clicks Speak
            // explicitly — first-click latency is acceptable, and skipping warmup keeps
            // SpeechSynthesizer + voice list out of the working set.
            if (settings.AutoPlayTranslation)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        TextToSpeechService.Instance.WarmUp();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[App] TTS pre-warm failed: {ex.Message}");
                    }
                });
            }

        }

        private void CompleteDeferredStartupServices()
        {
            if (_servicesInitialized || _window is null) return;

            CrashDiagnostics.Log("[OnLaunched] Initializing background services...");
            InitializeServices();
            _servicesInitialized = true;
            CrashDiagnostics.Log("[OnLaunched] Background services ready!");
            DrainRedirectedOcrTranslateIfReady();
        }

        private void OnShowWindowHotkey()
        {
            TextInsertionService.CaptureSourceWindow();

            _window?.DispatcherQueue.TryEnqueue(() =>
            {
                // Toggle behavior (issue #123): if window is foreground, hide it.
                // If visible-but-background, raise it (#129). Else show it.
                if (IsMainWindowVisible && IsMainWindowForeground)
                {
                    HideWindow();
                }
                else
                {
                    ShowAndActivateWindow();
                    FocusMainWindowInputForTyping();
                }
            });
        }

        private async void OnTranslateSelectionHotkey()
        {
            try
            {
                // Wait briefly for the user to release physical keys and for the mouse drag selection to finalize in the OS.
                await Task.Delay(150);

                TextInsertionService.CaptureSourceWindow();

                var text = await TextSelectionService.GetSelectedTextAsync();

                _window?.DispatcherQueue.TryEnqueue(() =>
                {
                    ShowAndActivateWindow();

                    if (!string.IsNullOrWhiteSpace(text)
                        && _window?.Content is Frame frame && frame.Content is MainPage mainPage)
                    {
                        _hideMainWindowOnDeactivate = true;
                        mainPage.SetTextAndTranslate(text, QuerySourceKind.Selection);
                    }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Hotkey] OnTranslateSelectionHotkey error: {ex.Message}");
            }
        }

        private async void OnShowMiniWindowHotkey()
        {
            try
            {
                var service = MiniWindowService.Instance;
                if (IsSettingsReturnInProgress)
                    return;
                if (ShouldHideMainWindowForHotkey("Mini", service.ShowRequests.IsPending))
                {
                    HideSharedMainWindowForHotkey();
                    return;
                }

                FixedWindowService.Instance.ShowRequests.Invalidate();
                var sourceWindow = GetForegroundWindow();
                TextInsertionService.CaptureSourceWindow();
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                await service.ShowRequests.RunAsync(
                    service.ShowWithoutActivation,
                    async cancellationToken =>
                    {
                        // Reading UIA does not inject input. The clipboard fallback
                        // already waits before sending Ctrl+C when it is needed.
                        CrashDiagnostics.Log($"[WindowShow] Mini: capture started={stopwatch.ElapsedMilliseconds}ms");
                        var text = await TextSelectionService.GetSelectedTextAsync(sourceWindow, cancellationToken);
                        CrashDiagnostics.Log($"[WindowShow] Mini: capture complete={stopwatch.ElapsedMilliseconds}ms, hasText={!string.IsNullOrWhiteSpace(text)}");
                        return text;
                    },
                    text =>
                    {
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            service.ShowRequests.Invalidate();
                            ShowMainWindowWithTextForProfile(text, QuerySourceKind.Selection, MainPage.ServiceProfile.Mini);
                        }
                        else
                        {
                            service.ShowRequests.Invalidate();
                            ShowMainWindowForInput(MainPage.ServiceProfile.Mini);
                        }
                        CrashDiagnostics.Log($"[WindowShow] Mini: activation requested={stopwatch.ElapsedMilliseconds}ms");
                    },
                    () => GetForegroundWindow() == sourceWindow && !_isSystemShutdownRequested && !_shutdownCleanupCompleted && _shutdownCleanupTask == null);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Hotkey] OnShowMiniWindowHotkey error: {ex.Message}");
            }
        }

        private async void OnShowFixedWindowHotkey()
        {
            try
            {
                var service = FixedWindowService.Instance;
                if (IsSettingsReturnInProgress)
                    return;
                if (ShouldHideMainWindowForHotkey("Fixed", service.ShowRequests.IsPending))
                {
                    HideSharedMainWindowForHotkey();
                    return;
                }

                MiniWindowService.Instance.ShowRequests.Invalidate();
                var sourceWindow = GetForegroundWindow();
                TextInsertionService.CaptureSourceWindow();
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                await service.ShowRequests.RunAsync(
                    service.ShowWithoutActivation,
                    async cancellationToken =>
                    {
                        await Task.Delay(150, cancellationToken);
                        var text = await TextSelectionService.GetSelectedTextAsync(sourceWindow, cancellationToken);
                        CrashDiagnostics.Log($"[WindowShow] Fixed: capture complete={stopwatch.ElapsedMilliseconds}ms, hasText={!string.IsNullOrWhiteSpace(text)}");
                        return text;
                    },
                    text =>
                    {
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            service.ShowRequests.Invalidate();
                            ShowMainWindowWithTextForProfile(text, QuerySourceKind.Selection, MainPage.ServiceProfile.Fixed);
                        }
                        else
                        {
                            service.ShowRequests.Invalidate();
                            ShowMainWindowForInput(MainPage.ServiceProfile.Fixed);
                        }
                        CrashDiagnostics.Log($"[WindowShow] Fixed: activation requested={stopwatch.ElapsedMilliseconds}ms");
                    },
                    () => GetForegroundWindow() == sourceWindow && !_isSystemShutdownRequested && !_shutdownCleanupCompleted && _shutdownCleanupTask == null);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Hotkey] OnShowFixedWindowHotkey error: {ex.Message}");
            }
        }

        private void OnToggleMiniWindowHotkey()
        {
            _window?.DispatcherQueue.TryEnqueue(() =>
            {
                MiniWindowService.Instance.Toggle();
            });
        }

        private void OnToggleFixedWindowHotkey()
        {
            _window?.DispatcherQueue.TryEnqueue(() =>
            {
                FixedWindowService.Instance.Toggle();
            });
        }

        private async void OnOcrTranslateHotkey()
        {
            var ocrService = EnsureOcrTranslateService();
            if (ocrService is null)
            {
                System.Diagnostics.Debug.WriteLine("[Hotkey] OCR service not available");
                return;
            }

            try
            {
                // Wait briefly for the user to release physical keys and for the mouse drag selection to finalize in the OS.
                await Task.Delay(150);

                await ocrService.OcrTranslateAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Hotkey] OnOcrTranslateHotkey error: {ex.Message}");
            }
        }

        private async void OnSilentOcrHotkey()
        {
            var ocrService = EnsureOcrTranslateService();
            if (ocrService is null)
            {
                System.Diagnostics.Debug.WriteLine("[Hotkey] OCR service not available");
                return;
            }

            try
            {
                // Wait briefly for the user to release physical keys and for the mouse drag selection to finalize in the OS.
                await Task.Delay(150);

                await ocrService.SilentOcrAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Hotkey] OnSilentOcrHotkey error: {ex.Message}");
            }
        }

        private async void OnTrayTranslateClipboard()
        {
            var text = await ClipboardService.GetTextAsync();
            if (!string.IsNullOrWhiteSpace(text))
            {
                _window?.DispatcherQueue.TryEnqueue(() =>
                {
                    ShowAndActivateWindow();

                    if (_window?.Content is Frame frame && frame.Content is MainPage mainPage)
                    {
                        _hideMainWindowOnDeactivate = true;
                        mainPage.SetTextAndTranslate(text, QuerySourceKind.Clipboard);
                    }
                });
            }
        }

        private async void OnTrayOcrTranslate()
        {
            var ocrService = EnsureOcrTranslateService();
            if (ocrService is null)
            {
                System.Diagnostics.Debug.WriteLine("[Tray] OCR service not available");
                return;
            }

            try
            {
                await ocrService.OcrTranslateAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Tray] OnTrayOcrTranslate error: {ex.Message}");
            }
        }

        private void OnMainOcrOperationActiveChanged(int operationToken, bool active)
        {
            _window?.DispatcherQueue.TryEnqueue(() =>
            {
                var currentOperationToken = _ocrTranslateService?.ActiveMainOcrOperationToken ?? 0;
                var isMainCurrent = _window?.Content is Frame frame && frame.Content is MainPage;
#if WINUI_TEST
                CrashDiagnostics.Log(
                    $"[UIA] Main OCR notification applied: eventToken={operationToken}; active={active}; " +
                    $"currentToken={currentOperationToken}; mainCurrent={isMainCurrent}");
#endif
                if (_window?.Content is Frame mainFrame && mainFrame.Content is MainPage mainPage)
                {
                    // OCR can finish while Main is not the current page. An earlier active
                    // notification may then run after Main is shown again, so reconcile with the
                    // service's current owner instead of replaying the queued event's stale state.
                    mainPage.SyncOcrOperationState(currentOperationToken);
                }
            });
        }

        internal static void SyncMainOcrOperation(MainPage mainPage)
        {
            if (Current is not App app)
            {
                return;
            }

            var operationToken = app._ocrTranslateService?.ActiveMainOcrOperationToken ?? 0;
            mainPage.SyncOcrOperationState(operationToken);
        }

        // Lazily instantiate OcrTranslateService on first use. Must run on UI thread because
        // OcrTranslateService captures DispatcherQueue. Called from all OCR entry points
        // (hotkeys, tray menu, shell context menu signal, browser extension signal,
        // protocol activation).
        private OcrTranslateService? EnsureOcrTranslateService()
        {
            if (_ocrTranslateService != null) return _ocrTranslateService;
            if (_window == null) return null;
            try
            {
                _ocrTranslateService ??= new OcrTranslateService(
                    _window.DispatcherQueue,
                    ShowOcrFailureDialog);
                _ocrTranslateService.MainOcrOperationActiveChanged += OnMainOcrOperationActiveChanged;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] OcrTranslateService lazy init failed: {ex}");
            }
            return _ocrTranslateService;
        }

        internal static async Task ReleasePpOcrV6ModelAsync(string modelId)
        {
            var service = Instance._ocrTranslateService;
            if (service is not null)
            {
                await service.ReleasePpOcrV6ModelAsync(modelId).ConfigureAwait(false);
            }
        }

        private async void ShowOcrFailureDialog(OcrFailureReason reason)
        {
            try
            {
                ShowAndActivateWindow();

                if (_window?.Content is not FrameworkElement root || root.XamlRoot is null)
                {
                    return;
                }

                var loc = LocalizationService.Instance;
                var messageKey = reason switch
                {
                    OcrFailureReason.NoTextRecognized => "OcrNoTextRecognized",
                    OcrFailureReason.EngineUnavailable => "OcrEngineUnavailable",
                    _ => "OcrFailed"
                };
                var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = loc.GetString("OcrScreenshotTranslate"),
                    Content = loc.GetString(messageKey),
                    CloseButtonText = loc.GetString("OK"),
                    XamlRoot = root.XamlRoot
                };
                await dialog.ShowAsync();
            }
            catch (COMException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] OCR failure dialog failed: {ex.Message}");
            }
            catch (InvalidOperationException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] OCR failure dialog failed: {ex.Message}");
            }
        }

        private void QueueHotkeyRegistrationWarning(IReadOnlyList<HotkeyRegistrationFailure> failures)
        {
            if (failures.Count == 0)
            {
                return;
            }

            var dispatcher = _window?.DispatcherQueue;
            if (dispatcher == null)
            {
                return;
            }

            _ = dispatcher.TryEnqueue(async () =>
            {
                await Task.Delay(700);

                if (_window?.Content is not FrameworkElement root || root.XamlRoot is null)
                {
                    return;
                }

                if (!HotkeyWarningPolicy.ShouldShowOnce(failures))
                {
                    return;
                }

                var loc = LocalizationService.Instance;
                var lines = failures
                    .Select(f => $"{loc.GetString(f.NameKey)}: {f.HotkeyString}")
                    .Distinct()
                    .ToList();

                var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    Title = loc.GetString("HotkeyRegistrationFailedTitle"),
                    Content = loc.GetString("HotkeyRegistrationFailedMessage")
                        + "\n\n"
                        + string.Join("\n", lines),
                    CloseButtonText = loc.GetString("OK"),
                    XamlRoot = root.XamlRoot
                };

                try
                {
                    await dialog.ShowAsync();
                }
                catch (COMException ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] Hotkey warning dialog failed: {ex.Message}");
                }
            });
        }

        private void TriggerStartupOcrTranslateIfNeeded()
        {
            // If cold-launched via protocol activation (easydict://ocr-translate) or
            // --ocr-translate when app wasn't running, trigger OCR after initialization.
            if (Program.PendingOcrTranslate)
            {
                QueueOcrTranslate("PendingOcrTranslate", delayMs: 500);
            }

            DrainRedirectedOcrTranslateIfReady(delayMs: 500);
        }

        private void DrainRedirectedOcrTranslateIfReady(int delayMs = 0)
        {
            if (!_servicesInitialized)
            {
                return;
            }

            if (Interlocked.Exchange(ref _pendingRedirectedOcrTranslate, 0) != 0)
            {
                QueueOcrTranslate("RedirectedActivation", delayMs);
            }
        }

        private void QueueOcrTranslate(string source, int delayMs = 0)
        {
            var dispatcher = _window?.DispatcherQueue;
            if (dispatcher == null)
            {
                System.Diagnostics.Debug.WriteLine($"[App] {source}: dispatcher unavailable");
                return;
            }

            var enqueued = dispatcher.TryEnqueue(async () =>
            {
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs);
                }

                try
                {
                    var ocrService = EnsureOcrTranslateService();
                    if (ocrService != null)
                    {
                        await ocrService.OcrTranslateAsync();
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] {source} error: {ex.Message}");
                }
            });

            if (!enqueued)
            {
                System.Diagnostics.Debug.WriteLine($"[App] {source}: failed to enqueue OCR action");
            }
        }

        /// <summary>
        /// Public entry point for the OCR quick-action button in the translation windows.
        /// Runs the capture → OCR → translate flow on the UI thread (issue #172).
        /// </summary>
        public static async Task TriggerOcrTranslateAsync()
        {
            var app = Instance;
            var dispatcher = app._window?.DispatcherQueue;
            if (dispatcher == null)
            {
                return;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enqueued = dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    var ocrService = app.EnsureOcrTranslateService();
                    if (ocrService == null)
                    {
                        System.Diagnostics.Debug.WriteLine("[App] OCR service not available for button trigger");
                        return;
                    }

                    await ocrService.OcrTranslateAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[App] TriggerOcrTranslateAsync error: {ex.Message}");
                }
                finally
                {
                    completion.TrySetResult();
                }
            });

            if (!enqueued)
            {
                System.Diagnostics.Debug.WriteLine(
                    "[App] TriggerOcrTranslateAsync: failed to enqueue OCR action (dispatcher unavailable)");
                return;
            }

            await completion.Task;
        }

        internal static void CancelOcrTranslate()
        {
#if WINUI_TEST
            CrashDiagnostics.Log("[UIA] App.CancelOcrTranslate invoked");
#endif
            if (Current is App app)
                app._ocrTranslateService?.CancelCurrentOcrTranslate();
        }

        private async void OnBrowserSupportAction(string browser, bool isInstall)
        {
            try
            {
                if (isInstall)
                {
                    // Run bundled registrar to register native messaging host.
                    // This works for both MSIX and non-MSIX installs.
                    var success = await BrowserSupportService.InstallWithRegistrarAsync(browser);
                    if (success)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[Tray] Browser support installed via registrar for {browser}");
                    }
                    else
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[Tray] Registrar install failed for {browser}, falling back to local install");

                        // Fallback to local install (works for non-MSIX)
                        switch (browser)
                        {
                            case "chrome":
                                BrowserSupportService.InstallChrome();
                                break;
                            case "firefox":
                                BrowserSupportService.InstallFirefox();
                                break;
                            case "all":
                                BrowserSupportService.InstallAll();
                                break;
                        }
                    }
                }
                else
                {
                    await BrowserSupportService.UninstallWithRegistrarAsync(browser);
                }

                // Refresh menu states after action
                _trayIconService?.UpdateBrowserSupportMenuStates();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[Tray] BrowserSupportAction({browser}, install={isInstall}) error: {ex.Message}");

                // Last resort fallback
                try
                {
                    if (isInstall)
                    {
                        switch (browser)
                        {
                            case "chrome":
                                BrowserSupportService.InstallChrome();
                                break;
                            case "firefox":
                                BrowserSupportService.InstallFirefox();
                                break;
                            case "all":
                                BrowserSupportService.InstallAll();
                                break;
                        }
                    }
                    else
                    {
                        switch (browser)
                        {
                            case "chrome":
                                BrowserSupportService.UninstallChrome();
                                break;
                            case "firefox":
                                BrowserSupportService.UninstallFirefox();
                                break;
                            case "all":
                                BrowserSupportService.UninstallAll();
                                break;
                        }
                    }

                    _trayIconService?.UpdateBrowserSupportMenuStates();
                }
                catch (Exception fallbackEx)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[Tray] Fallback BrowserSupportAction also failed: {fallbackEx.Message}");
                }
            }
        }

        private void OnTrayOpenSettings()
        {
            _window?.DispatcherQueue.TryEnqueue(() =>
            {
                ShowAndActivateWindow();

                if (_window?.Content is Frame frame)
                {
                    frame.Navigate(typeof(SettingsPage));
                }
            });
        }

        private void OnClipboardTextChanged(string text)
        {
            var processName = PopButtonService.GetForegroundProcessName();
            if (SettingsService.Instance.IsMouseSelectionExcluded(processName))
            {
                System.Diagnostics.Debug.WriteLine($"[App] Clipboard from excluded app '{processName}', skipping");
                return;
            }

            ClipboardTextReceived?.Invoke(text);
        }

        /// <summary>
        /// Handles an activation that was redirected here from a second launch (single-instance).
        /// Marshals to the UI thread, surfaces the existing window, and replays OCR intents that
        /// arrived before the named-event listener was ready. Called from <see cref="Program"/>
        /// on the primary instance's <c>Activated</c> event, which fires on a background thread.
        /// </summary>
        internal static void HandleRedirectedActivation(AppActivationArguments activationArgs)
        {
            var shouldTriggerOcr = Program.IsOcrTranslateActivation(activationArgs);
            if (shouldTriggerOcr)
            {
                Interlocked.Exchange(ref _pendingRedirectedOcrTranslate, 1);
            }

            if (Current is not App app)
            {
                return;
            }

            var dispatcher = app._window?.DispatcherQueue;
            dispatcher?.TryEnqueue(() =>
            {
                app.ShowAndActivateWindow();
                app.DrainRedirectedOcrTranslateIfReady();
            });
        }

        private void ShowAndActivateWindow()
        {
            if (_window == null) return;

            EnsureMainPageContent();

            var mainHwnd = WindowNative.GetWindowHandle(_window);
            if (mainHwnd != IntPtr.Zero && IsIconic(mainHwnd))
            {
                ShowWindow(mainHwnd, SwRestore);
            }

            // Show the window
            _appWindow?.Show();

            // Try to bring window to front using multiple methods
            try
            {
                _appWindow?.MoveInZOrderAtTop();
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                System.Diagnostics.Debug.WriteLine($"App: MoveInZOrderAtTop failed: {ex.Message}");
            }

            // Use Win32 SetForegroundWindow to forcefully bring window to front
            // (Activate() alone does not raise an already-visible-but-background window)
            var foregroundSet = ForegroundWindowHelper.TryBringToFront(_window, "App");
            if (!foregroundSet)
            {
                System.Diagnostics.Debug.WriteLine("App: SetForegroundWindow failed; relying on Activate()");
            }

            _window.Activate();
        }

        public static void ShowMainWindow()
        {
            if (Current is App app)
            {
                app.ShowAndActivateWindow();
            }
        }

        internal static void ShowMainWindowWithoutActivation()
        {
            if (Current is not App app || app._window is null) return;
            app._window.DispatcherQueue.TryEnqueue(() =>
            {
                app.EnsureMainPageContent();
                app._appWindow?.Show(false);
            });
        }

        internal static void HideMainWindow()
        {
            if (Current is not App app || app._window is null) return;
            app._window.DispatcherQueue.TryEnqueue(app.HideWindow);
        }

        internal static void InvalidatePendingFloatingWindowCaptures() => InvalidateSharedMainWindowShowRequests();

        private static void InvalidateSharedMainWindowShowRequests()
        {
            MiniWindowService.Instance.ShowRequests.Invalidate();
            FixedWindowService.Instance.ShowRequests.Invalidate();
        }

        private static void HideSharedMainWindowForHotkey()
        {
            InvalidateSharedMainWindowShowRequests();
            HideMainWindow();
        }

        private bool ShouldHideMainWindowForHotkey(string hotkeyName, bool requestPending)
        {
            var mainHwnd = _window is null ? IntPtr.Zero : WindowNative.GetWindowHandle(_window);
            var foregroundHwnd = GetForegroundWindow();
            var appWindowVisible = IsMainWindowVisible;
            var mainWindowIsForeground = mainHwnd != IntPtr.Zero && foregroundHwnd == mainHwnd;
            var shouldHide = requestPending || (appWindowVisible && mainWindowIsForeground);
            CrashDiagnostics.Log(
                $"[Hotkey] {hotkeyName} shared-window decision: pending={requestPending}, " +
                $"appWindowVisible={appWindowVisible}, win32Visible={IsWindowVisible(mainHwnd)}, " +
                $"iconic={IsIconic(mainHwnd)}, mainHwnd=0x{mainHwnd.ToInt64():X}, " +
                $"foregroundHwnd=0x{foregroundHwnd.ToInt64():X}, mainForeground={mainWindowIsForeground}, " +
                $"action={(shouldHide ? "hide" : "show")}");
            return shouldHide;
        }

        public static void ShowMainWindowForInput() => ShowMainWindowForInput(MainPage.ServiceProfile.Main);

        internal static void ShowMainWindowForInput(MainPage.ServiceProfile profile)
        {
            if (Current is not App app || app._window is null) return;
            app._window.DispatcherQueue.TryEnqueue(async () =>
            {
                if (app._window.Content is Frame { Content: SettingsPage { HasOpenDialog: true } })
                {
                    CrashDiagnostics.Log("[Hotkey] Input navigation deferred while a Settings dialog is open.");
                    return;
                }

                app.ShowAndActivateWindow();
                if (app._window.Content is Frame { Content: SettingsPage settingsPage } &&
                    !await settingsPage.ReturnToMainPageForHotkeyAsync())
                {
                    return;
                }
                if (app._window.Content is Frame { Content: Views.SavedItemsPage savedItemsPage } &&
                    !await savedItemsPage.ReturnToMainPageForHotkeyAsync())
                {
                    return;
                }
                if (app._window.Content is Frame { Content: MainPage mainPage })
                {
                    mainPage.SetServiceProfileForRoutedInput(profile);
                    await mainPage.ReturnToQuickTranslationForHotkeyAsync();
                    return;
                }
                app._cachedMainPage?.SetServiceProfileForRoutedInput(profile);
                app.FocusMainWindowInputForTyping();
            });
        }

        internal static bool ShouldHideMainWindowForVisibilityToggle(bool isVisible, bool isMinimized) =>
            isVisible && !isMinimized;

        /// <summary>Visibility-toggle shortcuts: a normal visible window hides; hidden or minimized shows.</summary>
        public static void ToggleMainWindow()
        {
            if (Current is not App app || app._window is null)
            {
                return;
            }

            app._window.DispatcherQueue.TryEnqueue(() =>
            {
                var mainHwnd = WindowNative.GetWindowHandle(app._window);
                var isVisible = app._appWindow?.IsVisible == true;
                var isMinimized = mainHwnd != IntPtr.Zero && IsIconic(mainHwnd);
                if (ShouldHideMainWindowForVisibilityToggle(isVisible, isMinimized))
                {
                    InvalidateSharedMainWindowShowRequests();
                    TextToSpeechService.StopIfInitialized();
                    app._appWindow?.Hide();
                }
                else
                {
                    app.ShowAndActivateWindow();
                }
            });
        }

        internal static void RegisterMainPage(MainPage mainPage)
        {
            if (Current is App app)
            {
                app._cachedMainPage = mainPage;
            }
        }

        public static void ShowMainWindowBusy(string statusText, int operationToken = 0)
        {
            if (Current is not App app || app._window is null) return;
            app._window.DispatcherQueue.TryEnqueue(() =>
            {
                app.ShowAndActivateWindow();
                if (app._window.Content is Frame { Content: MainPage currentPage })
                {
                    app._cachedMainPage = currentPage;
                }

                app._cachedMainPage?.ShowExternalBusy(statusText, operationToken);
            });
        }

        public static void ClearMainWindowBusy(string? statusText, int operationToken = 0)
        {
            if (Current is not App app || app._window is null) return;
            app._window.DispatcherQueue.TryEnqueue(() =>
                app._cachedMainPage?.ClearExternalBusy(statusText, operationToken));
        }

        public static void NotifyTranslationStarted()
        {
            if (Current is App app)
            {
                app._hideMainWindowOnDeactivate = true;
            }
        }

        public static void CancelHideMainWindowOnDeactivate()
        {
            if (Current is App app)
            {
                app._hideMainWindowOnDeactivate = false;
            }
        }

        /// <summary>
        /// Single-window mode: OCR, selection, hover and tray queries all reuse MainPage.
        /// </summary>
        public static void ShowMainWindowWithText(
            string text,
            QuerySourceKind sourceKind = QuerySourceKind.Manual,
            string? focusedServiceId = null) =>
            ShowMainWindowWithTextCore(text, sourceKind, focusedServiceId, MainPage.ServiceProfile.Main);

        internal static void ShowMainWindowWithTextForProfile(
            string text,
            QuerySourceKind sourceKind,
            MainPage.ServiceProfile profile,
            string? focusedServiceId = null) =>
            ShowMainWindowWithTextCore(text, sourceKind, focusedServiceId, profile);

        private static void ShowMainWindowWithTextCore(
            string text,
            QuerySourceKind sourceKind,
            string? focusedServiceId,
            MainPage.ServiceProfile profile)
        {
            if (Current is not App app)
            {
                return;
            }

            var requestGeneration = Interlocked.Increment(ref app._externalQueryRequestGeneration);
            app._window?.DispatcherQueue.TryEnqueue(() =>
                app.ShowMainWindowWithTextCore(text, sourceKind, focusedServiceId, profile, requestGeneration));
        }

        internal static void CancelPendingExternalQuery()
        {
            if (Current is not App app) return;
            Interlocked.Increment(ref app._externalQueryRequestGeneration);
            app._pendingExternalQueryText = null;
            app._pendingExternalQueryServiceId = null;
            app._pendingExternalQueryProfile = MainPage.ServiceProfile.Main;
            app._pendingExternalQueryGeneration = 0;
            app._pendingExternalQueryFromSavedItems = false;
        }

        internal static bool HasPendingExternalQueryFromSavedItems =>
            Current is App app && app._pendingExternalQueryFromSavedItems &&
            app._pendingExternalQueryText is { Length: > 0 };

        private void QueueExternalQuery(
            string text,
            QuerySourceKind sourceKind,
            string? focusedServiceId,
            MainPage.ServiceProfile profile,
            long requestGeneration,
            bool fromSavedItems = false)
        {
            _pendingExternalQueryText = text;
            _pendingExternalQuerySource = sourceKind;
            _pendingExternalQueryServiceId = focusedServiceId;
            _pendingExternalQueryProfile = profile;
            _pendingExternalQueryFromSavedItems = fromSavedItems;
            _pendingExternalQueryGeneration = requestGeneration;
        }

        private void ShowMainWindowWithTextCore(
            string text,
            QuerySourceKind sourceKind,
            string? focusedServiceId,
            MainPage.ServiceProfile profile,
            long requestGeneration)
        {
            if (requestGeneration != Volatile.Read(ref _externalQueryRequestGeneration))
            {
                return;
            }

            ShowAndActivateWindow();
            var frame = EnsureRootFrame();
            if (frame is null)
            {
                return;
            }

            if (frame.Content is not MainPage)
            {
                if (frame.Content is SettingsPage)
                {
                    // Never discard unsaved Settings edits behind the user's back.
                    // Queue the external query until Settings saves/discards and leaves.
                    QueueExternalQuery(text, sourceKind, focusedServiceId, profile, requestGeneration);
                    return;
                }
                if (frame.Content is Views.SavedItemsPage savedItemsPage && savedItemsPage.IsSavedItemsDialogOpen)
                {
                    // Keep the newest external input until the active Saved Items dialog flow completes.
                    QueueExternalQuery(text, sourceKind, focusedServiceId, profile, requestGeneration, fromSavedItems: true);
                    _ = savedItemsPage.RoutePendingExternalQueryAfterSavedItemsDialogAsync();
                    return;
                }
                if (frame.Content is Views.SavedItemsPage)
                {
                    QueueExternalQuery(text, sourceKind, focusedServiceId, profile, requestGeneration, fromSavedItems: true);
                    frame.Navigate(typeof(MainPage));
                    return;
                }
                frame.Navigate(typeof(MainPage));
            }

            if (frame.Content is MainPage mainPage)
            {
                _hideMainWindowOnDeactivate = true;
                mainPage.SetServiceProfileForRoutedInput(profile);
                mainPage.SetTextAndTranslateWhenReady(text, sourceKind, focusedServiceId);
            }
        }

        private void OnMainWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            var activationGeneration = Interlocked.Increment(ref _mainWindowActivationGeneration);
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                InvalidateSharedMainWindowShowRequests();
                return;
            }

            if (!ShouldHideMainWindowOnDeactivate())
            {
                return;
            }

            // Result/OCR windows behave like a temporary translation panel:
            // clicking outside hides it, but MainPage and the last result stay
            // alive. A normal re-show restores them; a new query overwrites.
            _window?.DispatcherQueue.TryEnqueue(() =>
            {
                if (activationGeneration != Volatile.Read(ref _mainWindowActivationGeneration) ||
                    !ShouldHideMainWindowOnDeactivate())
                {
                    return;
                }

                _hideMainWindowOnDeactivate = false;
                TextToSpeechService.StopIfInitialized();
                _appWindow?.Hide();
            });
        }

        private bool ShouldHideMainWindowOnDeactivate()
        {
            return _hideMainWindowOnDeactivate &&
                _window?.Content is Frame { Content: MainPage } &&
                !SettingsService.Instance.AlwaysOnTop &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("EASYDICT_UIA_INSTANCE_ID"));
        }

        private void EnsureMainPageContent()
        {
            var frame = EnsureRootFrame();
            if (frame is null)
            {
                return;
            }

            if (frame.Content is null)
            {
                _ = frame.Navigate(typeof(MainPage));
            }
        }

        private Frame? EnsureRootFrame()
        {
            if (_window is null)
            {
                return null;
            }

            if (_window.Content is Frame frame)
            {
                return frame;
            }

            var rootFrame = new Frame();
            rootFrame.NavigationFailed += OnNavigationFailed;
            rootFrame.Navigated += OnRootFrameNavigated;
            _window.Content = rootFrame;
            return rootFrame;
        }

        private void FocusMainWindowInputForTyping()
        {
            if (_window?.Content is not Frame frame || frame.Content is not MainPage mainPage)
            {
                return;
            }

            mainPage.QueueInputFocusAndSelectAll();
        }

        /// <summary>
        /// Returns true if the main window is currently visible.
        /// </summary>
        private bool IsMainWindowVisible => _appWindow?.IsVisible ?? false;

        /// <summary>
        /// Returns true if the main window is currently the foreground window.
        /// </summary>
        private bool IsMainWindowForeground
        {
            get
            {
                if (_window == null) return false;
                var hWnd = WindowNative.GetWindowHandle(_window);
                return GetForegroundWindow() == hWnd;
            }
        }

        private void HideWindow()
        {
            InvalidateSharedMainWindowShowRequests();
            MiniWindowService.HideLegacyWindowIfInitialized();
            FixedWindowService.HideLegacyWindowIfInitialized();
            TextToSpeechService.StopIfInitialized();
            _appWindow?.Hide();
            ReleaseMainWindowContentForMemoryGate();
        }

        private void ReleaseMainWindowContentForMemoryGate()
        {
            if (!IsMemoryAbVariantB())
            {
                return;
            }

            _cachedMainPage = null;
            if (_window?.Content is not Frame frame)
            {
                CrashDiagnostics.Log($"[MemoryGate] Root frame release skipped: content={_window?.Content?.GetType().FullName ?? "<null>"}");
                return;
            }

            frame.NavigationFailed -= OnNavigationFailed;
            frame.Navigated -= OnRootFrameNavigated;
            frame.BackStack.Clear();
            frame.ForwardStack.Clear();
            frame.Content = null;
            _window.Content = null;
            CrashDiagnostics.Log("[MemoryGate] Root frame released after hiding main window");
        }

        private async void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (_shutdownCleanupCompleted)
            {
                args.Cancel = false;
                return;
            }

            try
            {
                SaveWindowDimensions();
            }
            catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
            {
                CrashDiagnostics.LogException(
                    "App.OnWindowClosing.SaveWindowDimensions",
                    ex,
                    isTerminating: false,
                    isHandled: true);
            }

            var minimizeToTray = false;
            try
            {
                minimizeToTray = SettingsService.Instance.CloseToBackground;
            }
            catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
            {
                CrashDiagnostics.LogException(
                    "App.OnWindowClosing.ReadMinimizeToTray",
                    ex,
                    isTerminating: false,
                    isHandled: true);
            }

            if (minimizeToTray && !_isSystemShutdownRequested)
            {
                CrashDiagnostics.Log($"[WindowClosing] MinimizeToTray=True, memoryAbB={IsMemoryAbVariantB()}");
                args.Cancel = true;

                try
                {
                    InvalidateSharedMainWindowShowRequests();
                    HideWindow();
                    return;
                }
                catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
                {
                    CrashDiagnostics.LogException(
                        "App.OnWindowClosing.HideWindow",
                        ex,
                        isTerminating: false,
                        isHandled: true);
                }
            }

            args.Cancel = true;
            CrashDiagnostics.Log(
                $"[WindowClosing] Closing, shutdownRequested={_isSystemShutdownRequested}, memoryAbB={IsMemoryAbVariantB()}");

            if (_shutdownCleanupTask is not null)
            {
                return;
            }

            try
            {
                _shutdownCleanupTask = CleanupServicesAsync();
                await _shutdownCleanupTask;
            }
            catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
            {
                CrashDiagnostics.LogException(
                    "App.OnWindowClosing.CleanupServices",
                    ex,
                    isTerminating: false,
                    isHandled: true);
            }
            finally
            {
                _shutdownCleanupCompleted = true;
                CrashDiagnostics.Log($"[WindowClosing] Cleanup completed, pid={Environment.ProcessId}, shutdownRequested={_isSystemShutdownRequested}");
            }

            try
            {
                _window?.Close();
            }
            catch (COMException ex)
            {
                CrashDiagnostics.LogException(
                    "App.OnWindowClosing.Close",
                    ex,
                    isTerminating: false,
                    isHandled: true);
            }
        }

        /// <summary>
        /// Saves the current window dimensions to settings in DIPs (Device-Independent Pixels).
        /// This ensures window size is restored correctly across different DPI monitors.
        /// </summary>
        private void SaveWindowDimensions()
        {
            if (_window == null || _appWindow == null) return;

            var settings = SettingsService.Instance;
            if (!settings.EnableDpiAwareness)
            {
                // Don't save dimensions when DPI awareness is disabled
                return;
            }

            // Don't save dimensions when the window is minimized — the size is meaningless
            if (_appWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Minimized)
            {
                return;
            }

            var hWnd = WindowNative.GetWindowHandle(_window);
            var scaleFactor = DpiHelper.GetScaleFactorForWindow(hWnd);

            // Convert physical pixels to DIPs for storage
            var currentSize = _appWindow.Size;
            var widthDips = DpiHelper.PhysicalPixelsToDips(currentSize.Width, scaleFactor);
            var heightDips = DpiHelper.PhysicalPixelsToDips(currentSize.Height, scaleFactor);

            // Don't save unreasonably small dimensions (e.g. hidden or partially collapsed window)
            const double minWidthDips = 400;
            const double minHeightDips = 500;
            if (widthDips < minWidthDips || heightDips < minHeightDips)
            {
                return;
            }

            settings.WindowWidthDips = widthDips;
            settings.WindowHeightDips = heightDips;
            settings.Save();
        }


        public static async Task CleanupServicesAsync()
        {
            var app = Instance;
            var ocrService = app.BeginCleanupServices();
            try
            {
                // Keep the dispatcher alive until cancelled selection captures restore the clipboard.
                await SelectionCaptureGate.Shared.DrainAsync();
                if (ocrService is not null)
                {
                    // Resume on the UI thread before disposing WinUI windows below.
                    await ocrService.DisposeAsync();
                }
                await Services.SavedItems.SavedItemsService.Instance.CleanupServicesAsync();
            }
            finally
            {
                app.FinishCleanupServices();
            }
        }

        private static void CleanupServicesSynchronously()
        {
            var app = Instance;
            var ocrService = app.BeginCleanupServices();
            try
            {
                // WM_ENDSESSION cannot pump asynchronous continuations. Force-stop
                // the OCR worker instead of blocking the UI thread on DisposeAsync().
                ocrService?.Dispose();
            }
            finally
            {
                app.FinishCleanupServices();
            }
        }

        private OcrTranslateService? BeginCleanupServices()
        {
            Services.SavedItems.SavedItemsService.Instance.BeginCleanupServices();
            MiniWindowService.Instance.ShowRequests.Invalidate();
            FixedWindowService.Instance.ShowRequests.Invalidate();
            // Dispose OCR signal event first — this unblocks the listener thread's WaitOne()
            // which throws ObjectDisposedException, causing the thread to exit gracefully.
            _ocrSignalEvent?.Dispose();
            _ocrSignalEvent = null;

            // Wait briefly for the signal thread to finish to avoid races during teardown
            if (_ocrSignalThread?.IsAlive == true)
            {
                _ocrSignalThread.Join(TimeSpan.FromSeconds(2));
            }
            _ocrSignalThread = null;

            _mouseHookService?.Dispose();
            _popButtonService?.Dispose();
            _hoverWordLookupService?.Dispose();
            _clipboardService?.Dispose();
            _hotkeyService?.Dispose();
            _trayIconService?.Dispose();

            return Interlocked.Exchange(ref _ocrTranslateService, null);
        }

        private static async Task InitializeSavedItemsAsync()
        {
            try
            {
                await Services.SavedItems.SavedItemsService.Instance.InitializeAsync();
            }
            catch (Exception exception)
            {
                CrashDiagnostics.LogException(
                    "App.InitializeSavedItems",
                    exception,
                    isTerminating: false,
                    isHandled: true);
            }
        }

        private void FinishCleanupServices()
        {
            FixedWindowService.Instance.Dispose();
            MiniWindowService.Instance.Dispose();
            TextToSpeechService.StopIfInitialized();
            UnregisterSystemMessageHandlers();
        }

        /// <summary>
        /// Apply always-on-top setting to the window.
        /// </summary>
        public static void ApplyAlwaysOnTop(bool alwaysOnTop)
        {
            var appWindow = Instance._appWindow;
            if (appWindow != null)
            {
                var presenter = appWindow.Presenter as OverlappedPresenter;
                if (presenter != null)
                {
                    presenter.IsAlwaysOnTop = alwaysOnTop;
                }
            }
        }

        /// <summary>
        /// Apply mouse selection translate setting.
        /// Installs or uninstalls the global mouse hook at runtime.
        /// </summary>
        public static void ApplyMouseSelectionTranslate(bool enabled)
        {
            var app = Instance;
            if (IsMouseSelectionTranslateDisabledForDebug())
            {
                System.Diagnostics.Debug.WriteLine(
                    "[App] ApplyMouseSelectionTranslate ignored due to EASYDICT_DEBUG_DISABLE_MOUSE_SELECTION_TRANSLATE");
                if (app._popButtonService != null)
                {
                    app._popButtonService.IsEnabled = false;
                }

                app._hoverWordLookupService?.ApplyOptions(HoverLookupOptions.Disabled);

                if (app._mouseHookService != null)
                {
                    app._mouseHookService.Uninstall();
                }

                return;
            }

            if (app._popButtonService != null)
            {
                app._popButtonService.IsEnabled = enabled;
            }

            app.UpdateMouseHookInstallation();
        }

        /// <summary>
        /// Apply the hover word lookup settings (enabled, trigger key, OCR fallback, service)
        /// and install or uninstall the global hooks accordingly.
        /// </summary>
        public static void ApplyHoverWordLookup()
        {
            var app = Instance;
            var settings = SettingsService.Instance;
            if (IsMouseSelectionTranslateDisabledForDebug())
            {
                app._hoverWordLookupService?.ApplyOptions(HoverLookupOptions.Disabled);
                return;
            }

            app._hoverWordLookupService?.ApplyOptions(HoverLookupOptions.FromSettings(settings));
            app.UpdateMouseHookInstallation();
        }

#if WINUI_TEST
        /// <summary>Test-only setting hook used by hover lookup UI automation.</summary>
        private void ApplyHoverWordLookupForTest(bool enabled)
        {
            var settings = SettingsService.Instance;
            settings.HoverWordLookupEnabled = enabled;
            settings.Save();
            ApplyHoverWordLookup();
        }
#endif

        /// <summary>
        /// Install the global mouse/keyboard hooks when mouse selection translate or hover word
        /// lookup is enabled; uninstall them when neither needs them.
        /// </summary>
        private void UpdateMouseHookInstallation()
        {
            if (_mouseHookService == null) return;

            var wanted = (_popButtonService?.IsEnabled ?? false)
                || (_hoverWordLookupService?.IsEnabled ?? false);

            if (wanted)
            {
                if (!_mouseHookService.Install())
                {
                    System.Diagnostics.Trace.WriteLine("[App] Mouse hook installation failed");
                }
            }
            else
            {
                _mouseHookService.Uninstall();
            }
        }

        /// <summary>
        /// Apply Shell context menu registration setting.
        /// Registers or unregisters the "OCR Translate" entry in Windows File Explorer.
        /// </summary>
        public static void ApplyShellContextMenu(bool enabled)
        {
            if (enabled)
                ContextMenuService.Register();
            else
                ContextMenuService.Unregister();
        }

        /// <summary>
        /// Apply clipboard monitoring setting.
        /// </summary>
        public static void ApplyClipboardMonitoring(bool enabled)
        {
            var clipboardService = Instance._clipboardService;
            if (clipboardService != null)
            {
                clipboardService.IsMonitoringEnabled = enabled;
            }
        }

        /// <summary>
        /// Apply the selected built-in system tray icon.
        /// </summary>
        public static void ApplyTrayIcon()
        {
            Instance._trayIconService?.RefreshThemeIcon();
            Instance._popButtonService?.RefreshTrayIcon();
        }

        /// <summary>
        /// Launch a fresh process after an icon choice changed, then exit this
        /// instance so the taskbar refreshes the running app's icon.
        /// </summary>
        public static void RestartForIconRefresh()
        {
            if (Current is not App app || app._window is null ||
                Interlocked.CompareExchange(ref app._iconRefreshRestartStarted, 1, 0) != 0)
            {
                return;
            }

            CrashDiagnostics.Log($"[IconRefreshRestart] Requested, pid={Environment.ProcessId}");
            System.Diagnostics.Process? helper = null;
            try
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                {
                    Interlocked.Exchange(ref app._iconRefreshRestartStarted, 0);
                    return;
                }

                var workDir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
                var script = BuildIconRefreshRestartScript(exe, workDir, Environment.ProcessId);
                var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
                helper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                });
                if (helper is null)
                {
                    Interlocked.Exchange(ref app._iconRefreshRestartStarted, 0);
                    CrashDiagnostics.Log("[App] Restart after icon change failed: restart helper did not start");
                    return;
                }

                CrashDiagnostics.Log($"[IconRefreshRestart] Helper started, pid={helper.Id}");
                app._isSystemShutdownRequested = true;
                if (!app._window.DispatcherQueue.TryEnqueue(async () =>
                    {
                        CrashDiagnostics.Log($"[IconRefreshRestart] Close callback running, pid={Environment.ProcessId}");
                        // Let SaveSettingsAsync return before tearing down services. Explicitly
                        // dispose hidden floating windows so the process can exit after the icon refresh.
                        await Task.Delay(200);
                        try
                        {
                            app.SaveWindowDimensions();
                        }
                        catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
                        {
                            CrashDiagnostics.LogException(
                                "App.IconRefreshRestart.SaveWindowDimensions",
                                ex,
                                isTerminating: false,
                                isHandled: true);
                        }

                        try
                        {
                            await CleanupServicesAsync();
                        }
                        catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
                        {
                            CrashDiagnostics.LogException(
                                "App.IconRefreshRestart.CleanupServices",
                                ex,
                                isTerminating: false,
                                isHandled: true);
                        }
                        finally
                        {
                            app._shutdownCleanupCompleted = true;
                            app._window?.Close();
                            app.Exit();
                            CrashDiagnostics.Log($"[IconRefreshRestart] Cleanup complete and app exit requested, pid={Environment.ProcessId}");
                        }
                    }))
                {
                    app._isSystemShutdownRequested = false;
                    Interlocked.Exchange(ref app._iconRefreshRestartStarted, 0);
                    try
                    {
                        helper.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
                    {
                        CrashDiagnostics.Log($"[App] Could not stop restart helper after close scheduling failed: {ex.Message}");
                    }

                    CrashDiagnostics.Log("[App] Restart after icon change failed: window close could not be scheduled");
                }
            }
            catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
            {
                app._isSystemShutdownRequested = false;
                Interlocked.Exchange(ref app._iconRefreshRestartStarted, 0);
                try
                {
                    if (helper is { HasExited: false })
                    {
                        helper.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception killException) when (!CrashDiagnostics.IsProcessFatal(killException))
                {
                    CrashDiagnostics.Log($"[App] Could not stop restart helper after restart setup failed: {killException.Message}");
                }

                CrashDiagnostics.Log($"[App] Restart after icon change failed: {ex.Message}");
            }
            finally
            {
                helper?.Dispose();
            }
        }

        internal static string BuildIconRefreshRestartScript(string exe, string workDir, int processId)
        {
            var quotedExe = exe.Replace("'", "''");
            var quotedWorkDir = workDir.Replace("'", "''");
            return
                $"Wait-Process -Id {processId} -Timeout 30 -ErrorAction SilentlyContinue; " +
                $"if (Get-Process -Id {processId} -ErrorAction SilentlyContinue) {{ exit 1 }}; " +
                $"Start-Process -FilePath '{quotedExe}' -WorkingDirectory '{quotedWorkDir}'";
        }

        public static bool IsIconRefreshRestartPending =>
            Current is App app && Volatile.Read(ref app._iconRefreshRestartStarted) != 0;

        public static bool HasActiveLongDocumentWork =>
            Current is App app &&
            app._mainPage?.TryGetTarget(out var page) == true &&
            page.HasActiveLongDocumentWork;

        /// <summary>
        /// Apply app theme setting to all windows.
        /// </summary>
        /// <param name="theme">Theme name: "System", "Light", "Dark", or "Minimal"</param>
        public static void ApplyTheme(string theme)
        {
            var isMinimal = MinimalThemeService.IsMinimal(theme);
            var wasMinimalResourcesApplied = MinimalThemeService.ResourcesApplied;
            MinimalThemeService.ApplyResources(isMinimal);
            var forceThemeResourceRefresh = wasMinimalResourcesApplied != isMinimal;
            if (IsSystemTheme(theme))
            {
                Instance._lastSystemDark = SystemThemeProbe.IsSystemDark();
            }

            var elementTheme = MinimalThemeService.ToElementTheme(theme);
            ApplyMainWindowTitleBarChrome(theme, elementTheme);
            WindowIconService.SetWindowIcon(Instance._appWindow);
            Instance._trayIconService?.RefreshThemeIcon();
            Instance._popButtonService?.RefreshTrayIcon();

            if (Instance._window?.Content is Frame frame)
            {
                ApplyFrameTheme(frame, theme, forceThemeResourceRefresh);
                if (frame.Content is SavedItemsPage savedPage) savedPage.RefreshSavedAppearance();
            }
            else if (Instance._window?.Content is FrameworkElement mainRoot)
            {
                MinimalThemeService.ApplyRequestedTheme(
                    mainRoot,
                    elementTheme,
                    forceThemeResourceRefresh);
            }

            MiniWindowService.Instance.ApplyTheme(elementTheme, forceThemeResourceRefresh);
            FixedWindowService.Instance.ApplyTheme(elementTheme, forceThemeResourceRefresh);
            Instance._popButtonService?.ApplyTheme(elementTheme, forceThemeResourceRefresh);
            Instance._hoverWordLookupService?.ApplyTheme(elementTheme, forceThemeResourceRefresh);

            System.Diagnostics.Debug.WriteLine($"[App] Applied theme: {theme} (ElementTheme.{elementTheme})");
        }

        /// <summary>
        /// Re-apply appearance settings (result font size) and quick-action button
        /// visibility to all windows. Mirrors the <see cref="ApplyTheme"/> fan-out (issue #172).
        /// </summary>
        public static void ApplyAppearance()
        {
            if (Instance._window?.Content is Frame frame && frame.Content is MainPage mainPage)
            {
                mainPage.ApplyAppearance();
            }
            if (Instance._window?.Content is Frame savedFrame && savedFrame.Content is SavedItemsPage savedPage)
                savedPage.RefreshSavedAppearance();

            MiniWindowService.Instance.ApplyAppearance();
            FixedWindowService.Instance.ApplyAppearance();
            Instance._hoverWordLookupService?.ApplyAppearance();
        }

        private static bool IsSystemTheme(string? theme) =>
            string.Equals(theme, "System", StringComparison.OrdinalIgnoreCase);

        private void RegisterSystemMessageHandlers()
        {
            SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
            SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
            _lastSystemDark = SystemThemeProbe.IsSystemDark();

            if (_appWindowSubclassProc is not null || _window is null)
            {
                return;
            }

            _appWindowSubclassHwnd = WindowNative.GetWindowHandle(_window);
            if (_appWindowSubclassHwnd == 0)
            {
                return;
            }

            _appWindowSubclassProc = AppWindowSubclassWndProc;
            if (!SetWindowSubclass(
                    _appWindowSubclassHwnd,
                    _appWindowSubclassProc,
                    AppWindowSubclassId,
                    0))
            {
                _appWindowSubclassProc = null;
                _appWindowSubclassHwnd = 0;
            }
        }

        private void UnregisterSystemMessageHandlers()
        {
            SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
            if (_appWindowSubclassProc is not null && _appWindowSubclassHwnd != 0)
            {
                RemoveWindowSubclass(
                    _appWindowSubclassHwnd,
                    _appWindowSubclassProc,
                    AppWindowSubclassId);
            }

            _appWindowSubclassProc = null;
            _appWindowSubclassHwnd = 0;
            _systemThemeRefreshQueued = 0;
        }

        private void OnSystemUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
            => QueueSystemThemeRefresh();

        private nint AppWindowSubclassWndProc(
            nint hWnd,
            uint uMsg,
            nint wParam,
            nint lParam,
            nuint uIdSubclass,
            nuint dwRefData)
        {
            try
            {
                switch (uMsg)
                {
#if WINUI_TEST
                    case 0x8000 + 205 when wParam is 0 or 1:
                        ApplyHoverWordLookupForTest(wParam == 1);
                        return 1;
                    case 0x8000 + 203 when wParam >= 0 && wParam <= 10 && _hoverWordLookupService is not null:
                        return HoverLookupLayoutTestHost.Show(_hoverWordLookupService.GetWindowForLayoutTest(), (int)wParam);
                    case 0x8000 + 204 when _hoverWordLookupService is not null:
                        _hoverWordLookupService.DismissForInput("MouseScroll");
                        return 1;
                    // Test-only control works with both EXE and MSIX activation.
                    case 0x8000 + 202 when wParam >= 0 && wParam <= 10000:
                        TextSelectionService.TestCaptureDelayMs = (int)wParam;
                        ApplyMouseSelectionTranslate(false);
                        ApplyClipboardMonitoring(false);
                        return 1;
#endif
                    case WM_QUERYENDSESSION:
                        if (Interlocked.Exchange(ref _sessionEndQueryLogged, 1) == 0)
                        {
                            CrashDiagnostics.Log("[AppWindow] WM_QUERYENDSESSION accepted");
                        }

                        return 1;

                    case WM_ENDSESSION when wParam == 0:
                        _isSystemShutdownRequested = false;
                        CrashDiagnostics.Log("[AppWindow] WM_ENDSESSION cancelled");
                        return 0;

                    case WM_ENDSESSION:
                        _isSystemShutdownRequested = true;
                        CrashDiagnostics.Log(
                            $"[AppWindow] WM_ENDSESSION confirmed, reasonFlags=0x{unchecked((nuint)lParam):X}");
                        CleanupServicesSynchronously();
                        Environment.Exit(0);

                        return 0;

                    case WM_SETTINGCHANGE:
                    case WM_THEMECHANGED:
                        QueueSystemThemeRefresh();
                        break;
                }
            }
            catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
            {
                CrashDiagnostics.LogException(
                    "AppWindowSubclassWndProc",
                    ex,
                    isTerminating: false,
                    isHandled: true);
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private void QueueSystemThemeRefresh()
        {
            if (Interlocked.Exchange(ref _systemThemeRefreshQueued, 1) == 1)
            {
                return;
            }

            var dispatcherQueue = _window?.DispatcherQueue;
            if (dispatcherQueue is null ||
                !dispatcherQueue.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    RefreshSystemThemeIfChanged))
            {
                _systemThemeRefreshQueued = 0;
            }
        }

        private void RefreshSystemThemeIfChanged()
        {
            _systemThemeRefreshQueued = 0;
            // Taskbar theme changes must apply even with an explicit app theme.
            _trayIconService?.RefreshThemeIcon();
            _popButtonService?.RefreshTrayIcon();

            if (!IsSystemTheme(SettingsService.Instance.AppTheme))
            {
                return;
            }

            var currentSystemDark = SystemThemeProbe.IsSystemDark();
            if (currentSystemDark == _lastSystemDark)
            {
                return;
            }

            _lastSystemDark = currentSystemDark;
            ApplyTheme(SettingsService.Instance.AppTheme);
        }

        private static void ApplyFrameTheme(
            Frame frame,
            string theme,
            bool forceThemeResourceRefresh,
            bool deferContentChrome = false)
        {
            var elementTheme = MinimalThemeService.ToElementTheme(theme);
            MinimalThemeService.ApplyRequestedTheme(
                frame,
                elementTheme,
                forceThemeResourceRefresh);

            if (deferContentChrome)
            {
                QueueFrameContentThemeRefresh(frame);
                return;
            }

            ApplyFrameContentTheme(frame, elementTheme, forceThemeResourceRefresh);
            RefreshFrameContentThemeChrome(frame);
            QueueFrameContentThemeRefresh(frame);
        }

        private static void QueueFrameContentThemeRefresh(Frame frame)
        {
            frame.DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () =>
                {
                    var currentTheme = SettingsService.Instance.AppTheme;
                    var currentElementTheme = MinimalThemeService.ToElementTheme(currentTheme);
                    ApplyFrameContentTheme(frame, currentElementTheme, forceThemeResourceRefresh: false);
                    RefreshFrameContentThemeChrome(frame);
                });
        }

        private static void ApplyFrameContentTheme(
            Frame frame,
            ElementTheme elementTheme,
            bool forceThemeResourceRefresh)
        {
            if (frame.Content is not FrameworkElement pageRoot)
            {
                return;
            }

            MinimalThemeService.ApplyRequestedTheme(
                pageRoot,
                elementTheme,
                forceThemeResourceRefresh);
        }

        private static void RefreshFrameContentThemeChrome(Frame frame)
        {
            switch (frame.Content)
            {
                case MainPage mainPage:
                    mainPage.ApplyThemeChrome();
                    break;
                case SettingsPage settingsPage:
                    settingsPage.ApplyThemeChrome();
                    break;
            }
        }

        private static void ApplyMainWindowTitleBarChrome(string theme, ElementTheme elementTheme)
        {
            if (Instance._appWindow is null)
            {
                return;
            }

            try
            {
                var titleBar = Instance._appWindow.TitleBar;

                // Defer to system colors when:
                //  - Minimal mode (we suppress custom title bar painting),
                //  - Element theme is Default (system theme — let WinUI track it),
                //  - High Contrast is active (must respect accessibility palette).
                if (MinimalThemeService.IsMinimal(theme) ||
                    elementTheme == ElementTheme.Default ||
                    ThemeResourceService.IsHighContrastActive())
                {
                    ResetTitleBarColors(titleBar);
                    return;
                }

                var themeName = elementTheme == ElementTheme.Dark ? "Dark" : "Light";
                var background = ResolveTitleBarColor(
                    "TitleBarBackgroundColor",
                    themeName,
                    "FloatingWindowBackgroundColor");
                var foreground = ResolveTitleBarColor(
                    "TitleBarForegroundColor",
                    themeName,
                    "QueryTextColor");
                var inactiveForeground = ResolveTitleBarColor(
                    "TitleBarInactiveForegroundColor",
                    themeName,
                    "ServiceResultHeaderSecondaryForegroundColor");
                var buttonHoverBackground = ResolveTitleBarColor(
                    "TitleBarButtonHoverBackgroundColor",
                    themeName,
                    "ServiceResultHeaderHoverBackgroundColor");
                var buttonPressedBackground = ResolveTitleBarColor(
                    "TitleBarButtonPressedBackgroundColor",
                    themeName,
                    "ServiceResultHeaderHoverBackgroundColor");

                titleBar.BackgroundColor = background;
                titleBar.ForegroundColor = foreground;
                titleBar.InactiveBackgroundColor = background;
                titleBar.InactiveForegroundColor = inactiveForeground;
                titleBar.ButtonBackgroundColor = background;
                titleBar.ButtonForegroundColor = foreground;
                titleBar.ButtonHoverBackgroundColor = buttonHoverBackground;
                titleBar.ButtonHoverForegroundColor = foreground;
                titleBar.ButtonPressedBackgroundColor = buttonPressedBackground;
                titleBar.ButtonPressedForegroundColor = foreground;
                titleBar.ButtonInactiveBackgroundColor = background;
                titleBar.ButtonInactiveForegroundColor = inactiveForeground;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[App] Apply title bar theme failed: {ex.Message}");
            }
        }

        private static Windows.UI.Color ResolveTitleBarColor(
            string key,
            string themeName,
            string fallbackKey)
        {
            if (ThemeResourceService.TryGetResource<Windows.UI.Color>(key, themeName, out var color))
            {
                return color;
            }

            if (ThemeResourceService.TryGetResource<Windows.UI.Color>(fallbackKey, themeName, out var fallbackColor))
            {
                return fallbackColor;
            }

            return default;
        }

        private static void ResetTitleBarColors(AppWindowTitleBar titleBar)
        {
            titleBar.BackgroundColor = null;
            titleBar.ForegroundColor = null;
            titleBar.InactiveBackgroundColor = null;
            titleBar.InactiveForegroundColor = null;
            titleBar.ButtonBackgroundColor = null;
            titleBar.ButtonForegroundColor = null;
            titleBar.ButtonHoverBackgroundColor = null;
            titleBar.ButtonHoverForegroundColor = null;
            titleBar.ButtonPressedBackgroundColor = null;
            titleBar.ButtonPressedForegroundColor = null;
            titleBar.ButtonInactiveBackgroundColor = null;
            titleBar.ButtonInactiveForegroundColor = null;
        }

        private static AppWindow ConfigureWindow(Window window)
        {
            var hWnd = WindowNative.GetWindowHandle(window);
            var windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);

            var settings = SettingsService.Instance;

            if (settings.EnableDpiAwareness)
            {
                ConfigureWindowDpiAware(window, hWnd, appWindow, windowId);
            }
            else
            {
                ConfigureWindowLegacy(appWindow, windowId);
            }

            // Subscribe to DPI changes via XamlRoot (after content is loaded)
            if (window.Content is Microsoft.UI.Xaml.FrameworkElement frameworkElement)
            {
                frameworkElement.Loaded += (s, e) =>
                {
                    if (frameworkElement.XamlRoot != null && settings.EnableDpiAwareness)
                    {
                        frameworkElement.XamlRoot.Changed += (xamlRoot, args) =>
                        {
                            OnDpiChanged(window, appWindow, xamlRoot);
                        };
                    }
                };
            }

            return appWindow;
        }

        /// <summary>
        /// Configures window with DPI-aware positioning and sizing.
        /// </summary>
        private static void ConfigureWindowDpiAware(Window window, IntPtr hWnd, AppWindow appWindow, WindowId windowId)
        {
            var scaleFactor = DpiHelper.GetScaleFactorForWindow(hWnd);

            // Minimum window dimensions in DIPs
            const int minWidthDips = 400;
            const int minHeightDips = 500;

            var settings = SettingsService.Instance;

            // Use saved window dimensions (DIPs are already DPI-independent), clamped to minimums
            var targetWidthDips = Math.Max(settings.WindowWidthDips, minWidthDips);
            var targetHeightDips = Math.Max(settings.WindowHeightDips, minHeightDips);

            // Convert DIPs to physical pixels for AppWindow APIs
            var widthPhysical = DpiHelper.DipsToPhysicalPixels(targetWidthDips, scaleFactor);
            var heightPhysical = DpiHelper.DipsToPhysicalPixels(targetHeightDips, scaleFactor);

            // Clamp to work area so the window fits on small screens
            var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest);
            if (displayArea is not null)
            {
                widthPhysical = Math.Min(widthPhysical, displayArea.WorkArea.Width);
                heightPhysical = Math.Min(heightPhysical, displayArea.WorkArea.Height);
            }

            // Set initial size
            appWindow.Resize(new Windows.Graphics.SizeInt32(widthPhysical, heightPhysical));

            // Enforce minimum window size with DPI awareness, clamped to work area
            var enforcingMinSize = false;
            appWindow.Changed += (_, args) =>
            {
                if (!args.DidSizeChange) return;
                if (enforcingMinSize) return;

                var currentScale = DpiHelper.GetScaleFactorForWindow(hWnd);
                var minWidthPhysical = DpiHelper.DipsToPhysicalPixels(minWidthDips, currentScale);
                var minHeightPhysical = DpiHelper.DipsToPhysicalPixels(minHeightDips, currentScale);

                // Clamp the minimum to the current work area so we never exceed it
                var currentDisplay = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest);
                if (currentDisplay is not null)
                {
                    minWidthPhysical = Math.Min(minWidthPhysical, currentDisplay.WorkArea.Width);
                    minHeightPhysical = Math.Min(minHeightPhysical, currentDisplay.WorkArea.Height);
                }

                var size = appWindow.Size;
                var targetWidth = Math.Max(size.Width, minWidthPhysical);
                var targetHeight = Math.Max(size.Height, minHeightPhysical);

                if (targetWidth == size.Width && targetHeight == size.Height) return;

                enforcingMinSize = true;
                try
                {
                    appWindow.Resize(new Windows.Graphics.SizeInt32(targetWidth, targetHeight));

                    // Reposition if the enforced size pushes the window out of the work area
                    if (currentDisplay is not null)
                    {
                        var pos = appWindow.Position;
                        var wa = currentDisplay.WorkArea;
                        var newX = Math.Max(wa.X, Math.Min(pos.X, wa.X + wa.Width - targetWidth));
                        var newY = Math.Max(wa.Y, Math.Min(pos.Y, wa.Y + wa.Height - targetHeight));
                        if (newX != pos.X || newY != pos.Y)
                        {
                            appWindow.Move(new Windows.Graphics.PointInt32(newX, newY));
                        }
                    }
                }
                finally
                {
                    enforcingMinSize = false;
                }
            };

            // Center on screen with DPI awareness, ensuring the window stays within the work area
            if (displayArea is not null)
            {
                // WorkArea is in physical pixels
                var centerX = (displayArea.WorkArea.Width - widthPhysical) / 2 + displayArea.WorkArea.X;
                var centerY = (displayArea.WorkArea.Height - heightPhysical) / 2 + displayArea.WorkArea.Y;

                // Clamp position so the window doesn't extend beyond the work area
                centerX = Math.Max(displayArea.WorkArea.X, Math.Min(centerX, displayArea.WorkArea.X + displayArea.WorkArea.Width - widthPhysical));
                centerY = Math.Max(displayArea.WorkArea.Y, Math.Min(centerY, displayArea.WorkArea.Y + displayArea.WorkArea.Height - heightPhysical));

                appWindow.Move(new Windows.Graphics.PointInt32(centerX, centerY));
            }
        }

        /// <summary>
        /// Configures window using legacy behavior (no DPI awareness).
        /// Fallback for compatibility or troubleshooting.
        /// </summary>
        private static void ConfigureWindowLegacy(AppWindow appWindow, WindowId windowId)
        {
            const int minWidth = 400;
            const int minHeight = 500;

            var settings = SettingsService.Instance;

            // Read window dimensions from settings, clamped to minimums
            var targetWidth = Math.Max((int)settings.WindowWidthDips, minWidth);
            var targetHeight = Math.Max((int)settings.WindowHeightDips, minHeight);

            // Clamp to work area so the window fits on small screens
            var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest);
            if (displayArea is not null)
            {
                targetWidth = Math.Min(targetWidth, displayArea.WorkArea.Width);
                targetHeight = Math.Min(targetHeight, displayArea.WorkArea.Height);
            }

            // Set initial size from settings
            appWindow.Resize(new Windows.Graphics.SizeInt32(targetWidth, targetHeight));

            // Enforce minimum window size, clamped to work area
            var enforcingMinSize = false;
            appWindow.Changed += (_, args) =>
            {
                if (!args.DidSizeChange) return;
                if (enforcingMinSize) return;

                var effectiveMinW = minWidth;
                var effectiveMinH = minHeight;

                // Clamp the minimum to the current work area so we never exceed it
                var currentDisplay = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest);
                if (currentDisplay is not null)
                {
                    effectiveMinW = Math.Min(effectiveMinW, currentDisplay.WorkArea.Width);
                    effectiveMinH = Math.Min(effectiveMinH, currentDisplay.WorkArea.Height);
                }

                var size = appWindow.Size;
                var targetW = Math.Max(size.Width, effectiveMinW);
                var targetH = Math.Max(size.Height, effectiveMinH);

                if (targetW == size.Width && targetH == size.Height) return;

                enforcingMinSize = true;
                try
                {
                    appWindow.Resize(new Windows.Graphics.SizeInt32(targetW, targetH));

                    // Reposition if the enforced size pushes the window out of the work area
                    if (currentDisplay is not null)
                    {
                        var pos = appWindow.Position;
                        var wa = currentDisplay.WorkArea;
                        var newX = Math.Max(wa.X, Math.Min(pos.X, wa.X + wa.Width - targetW));
                        var newY = Math.Max(wa.Y, Math.Min(pos.Y, wa.Y + wa.Height - targetH));
                        if (newX != pos.X || newY != pos.Y)
                        {
                            appWindow.Move(new Windows.Graphics.PointInt32(newX, newY));
                        }
                    }
                }
                finally
                {
                    enforcingMinSize = false;
                }
            };

            // Center on screen, ensuring the window stays within the work area
            if (displayArea is not null)
            {
                var centerX = (displayArea.WorkArea.Width - targetWidth) / 2 + displayArea.WorkArea.X;
                var centerY = (displayArea.WorkArea.Height - targetHeight) / 2 + displayArea.WorkArea.Y;

                // Clamp position so the window doesn't extend beyond the work area
                centerX = Math.Max(displayArea.WorkArea.X, Math.Min(centerX, displayArea.WorkArea.X + displayArea.WorkArea.Width - targetWidth));
                centerY = Math.Max(displayArea.WorkArea.Y, Math.Min(centerY, displayArea.WorkArea.Y + displayArea.WorkArea.Height - targetHeight));

                appWindow.Move(new Windows.Graphics.PointInt32(centerX, centerY));
            }
        }

        /// <summary>
        /// Handles DPI changes when window moves between monitors with different DPI settings.
        /// Adjusts window size to maintain optimal visual appearance across different DPI scales.
        /// </summary>
        private static void OnDpiChanged(Window window, AppWindow appWindow, Microsoft.UI.Xaml.XamlRoot xamlRoot)
        {
            var hWnd = WindowNative.GetWindowHandle(window);
            var newScaleFactor = DpiHelper.GetScaleFactorForWindow(hWnd);

            // Choose optimal window dimensions for the new DPI scale
            // High DPI (150%+): Use smaller DIPs to get ~580×700 physical pixels
            // Low DPI (100-125%): Use larger DIPs to get ~500×600 physical pixels
            var targetWidthDips = newScaleFactor >= 1.5 ? 290.0 : 500.0;
            var targetHeightDips = newScaleFactor >= 1.5 ? 350.0 : 600.0;

            var targetWidthPhysical = DpiHelper.DipsToPhysicalPixels(targetWidthDips, newScaleFactor);
            var targetHeightPhysical = DpiHelper.DipsToPhysicalPixels(targetHeightDips, newScaleFactor);

            // Clamp to work area so the window fits on small screens
            var windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
            var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest);
            if (displayArea is not null)
            {
                targetWidthPhysical = Math.Min(targetWidthPhysical, displayArea.WorkArea.Width);
                targetHeightPhysical = Math.Min(targetHeightPhysical, displayArea.WorkArea.Height);
            }

            // Resize window to optimal size for new DPI
            appWindow.Resize(new Windows.Graphics.SizeInt32(targetWidthPhysical, targetHeightPhysical));

            // Re-apply minimum size constraints with new DPI, clamped to work area
            const int minWidthDips = 400;
            const int minHeightDips = 500;
            var minWidthPhysical = DpiHelper.DipsToPhysicalPixels(minWidthDips, newScaleFactor);
            var minHeightPhysical = DpiHelper.DipsToPhysicalPixels(minHeightDips, newScaleFactor);

            if (displayArea is not null)
            {
                minWidthPhysical = Math.Min(minWidthPhysical, displayArea.WorkArea.Width);
                minHeightPhysical = Math.Min(minHeightPhysical, displayArea.WorkArea.Height);
            }

            var currentSize = appWindow.Size;
            if (currentSize.Width < minWidthPhysical || currentSize.Height < minHeightPhysical)
            {
                var targetWidth = Math.Max(currentSize.Width, minWidthPhysical);
                var targetHeight = Math.Max(currentSize.Height, minHeightPhysical);
                appWindow.Resize(new Windows.Graphics.SizeInt32(targetWidth, targetHeight));
            }

            // Reposition if the window extends beyond the work area
            if (displayArea is not null)
            {
                var pos = appWindow.Position;
                var size = appWindow.Size;
                var wa = displayArea.WorkArea;
                var newX = Math.Max(wa.X, Math.Min(pos.X, wa.X + wa.Width - size.Width));
                var newY = Math.Max(wa.Y, Math.Min(pos.Y, wa.Y + wa.Height - size.Height));
                if (newX != pos.X || newY != pos.Y)
                {
                    appWindow.Move(new Windows.Graphics.PointInt32(newX, newY));
                }
            }

            // Log DPI change for debugging
            System.Diagnostics.Debug.WriteLine($"[DPI] Scale changed to {newScaleFactor * 100:F0}%, resized to {targetWidthDips}×{targetHeightDips} DIPs");
        }

        void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }

        private void OnRootFrameNavigated(object sender, NavigationEventArgs e)
        {
            if (sender is Frame frame)
            {
                if (frame.Content is MainPage trackedPage)
                {
                    _mainPage = new WeakReference<MainPage>(trackedPage);
                }

                var deferContentChrome = e.NavigationMode == NavigationMode.Back && frame.Content is MainPage;
                ApplyFrameTheme(
                    frame,
                    SettingsService.Instance.AppTheme,
                    forceThemeResourceRefresh: false,
                    deferContentChrome);

                if (_pendingExternalQueryFromSavedItems && _pendingExternalQueryText is { Length: > 0 } && frame.Content is not MainPage)
                {
                    // A Saved Items leave prompt may have delayed navigation to any destination.
                    // Honor the external query by routing through MainPage after that navigation completes.
                    frame.Navigate(typeof(MainPage));
                    return;
                }

                if (frame.Content is MainPage mainPage && _pendingExternalQueryText is { Length: > 0 } queued)
                {
                    var kind = _pendingExternalQuerySource;
                    var service = _pendingExternalQueryServiceId;
                    var profile = _pendingExternalQueryProfile;
                    var requestGeneration = _pendingExternalQueryGeneration;
                    _pendingExternalQueryText = null;
                    _pendingExternalQueryServiceId = null;
                    _pendingExternalQueryProfile = MainPage.ServiceProfile.Main;
                    _pendingExternalQueryGeneration = 0;
                    _pendingExternalQueryFromSavedItems = false;
                    _window?.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (requestGeneration != Volatile.Read(ref _externalQueryRequestGeneration))
                        {
                            return;
                        }

                        _hideMainWindowOnDeactivate = true;
                        mainPage.SetServiceProfileForRoutedInput(profile);
                        mainPage.SetTextAndTranslateWhenReady(queued, kind, service);
                        mainPage.QueueInputFocusAndSelectAll();
                    });
                }
            }
        }
    }
}
