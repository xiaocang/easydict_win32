using System.Diagnostics;
using H.NotifyIcon;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Easydict.WinUI.Services;

/// <summary>
/// Manages the system tray icon for the application.
/// Provides minimize to tray, context menu, and restore functionality.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Window _window;
    private readonly AppWindow? _appWindow;
    private TaskbarIcon? _taskbarIcon;
    private bool _isDisposed;
    private MenuFlyoutItem? _ocrItem;
    private MenuFlyoutItem? _miniWindowItem;
    private MenuFlyoutItem? _fixedWindowItem;
    private MenuFlyoutItem? _quickStartItem;
    private System.Drawing.Icon? _ownedIcon;
    private bool? _iconDark;
    private string? _appliedIconId;
    private string? _appliedIconPath;

    /// <summary>
    /// Event fired when "Translate Clipboard" is clicked.
    /// </summary>
    public event Action? OnTranslateClipboard;

    /// <summary>
    /// Event fired when "Settings" is clicked.
    /// </summary>
    public event Action? OnOpenSettings;

    /// <summary>
    /// Raised when the tray asks for the main window. When nobody handles it,
    /// <see cref="ShowWindow"/> falls back to showing and activating the window itself.
    /// </summary>
    public event Action? OnShowWindowRequested;

    /// <summary>
    /// Event fired when "OCR Translate" is clicked.
    /// </summary>
    public event Action? OnOcrTranslate;

    /// <summary>
    /// Event fired when a browser support install/uninstall action is triggered.
    /// Parameter: ("chrome"|"firefox"|"all", isInstall)
    /// </summary>
    public event Action<string, bool>? OnBrowserSupportAction;

    // Browser support menu items — stored for dynamic enable/disable updates
    private MenuFlyoutItem? _installChromeItem;
    private MenuFlyoutItem? _uninstallChromeItem;
    private MenuFlyoutItem? _installFirefoxItem;
    private MenuFlyoutItem? _uninstallFirefoxItem;
    private MenuFlyoutItem? _installAllItem;
    private MenuFlyoutItem? _uninstallAllItem;

    public TrayIconService(Window window, AppWindow? appWindow)
    {
        _window = window;
        _appWindow = appWindow;
    }

    /// <summary>
    /// Initialize and show the tray icon.
    /// </summary>
    public void Initialize()
    {
        if (_taskbarIcon != null) return;

        _taskbarIcon = new TaskbarIcon
        {
            ToolTipText = "Easydict - Dictionary & Translation",
            ContextMenuMode = ContextMenuMode.SecondWindow,
            // By default H.NotifyIcon holds a left click for the system double-click
            // time (~500 ms) in case a double click follows. The tray icon has no
            // double-click action, so that wait was pure latency on every click.
            NoLeftClickDelay = true
        };

        // Set up context menu
        // Building/assigning the SecondWindow menu creates a hidden WinUI window
        // and lays out all items (~75 ms on this machine). Defer it until the menu
        // is actually requested.
        // RightClickCommand runs before H.NotifyIcon's normal right-click menu
        // display below it, so the menu exists by the time the library checks it.
        _taskbarIcon.RightClickCommand = new RelayCommand(EnsureContextMenu);

        // Handle left click to show window
        _taskbarIcon.LeftClickCommand = new RelayCommand(ShowWindow);

        // A double click is delivered as WM_LBUTTONDBLCLK instead of a second left click,
        // so without its own command it would do nothing (only single/triple clicks worked).
        _taskbarIcon.DoubleClickCommand = new RelayCommand(ShowWindow);

        RefreshThemeIcon();

        // Force create the tray icon when created programmatically (not via XAML).
        // This is required by H.NotifyIcon for the icon to appear in the system tray.
        _taskbarIcon.ForceCreate();

        Debug.WriteLine($"[TrayIcon] Initialized. Icon property set: {_taskbarIcon.Icon != null}, IconSource set: {_taskbarIcon.IconSource != null}");
    }

    /// <summary>
    /// Refresh the icon against the shell palette, independently of the app theme.
    /// </summary>
    internal void RefreshThemeIcon()
    {
        if (_isDisposed || _taskbarIcon is null) return;
        var dark = ThemedIconService.IsTaskbarDark;
        var iconId = TrayIconCatalog.Normalize(SettingsService.Instance.TrayIconId);
        var iconPath = TrayIconCatalog.ResolveExistingPath(iconId, dark);
        if (_iconDark == dark
            && string.Equals(_appliedIconId, iconId, StringComparison.Ordinal)
            && string.Equals(_appliedIconPath, iconPath, StringComparison.OrdinalIgnoreCase)
            && _ownedIcon is not null)
        {
            return;
        }

        System.Drawing.Icon? next = null;
        try
        {
            next = TryLoadTrayIcon(iconPath);
            if (next is null)
            {
                var fallback = TrayIconCatalog.ResolveExistingPath(TrayIconCatalog.DefaultId, dark);
                if (!string.Equals(fallback, iconPath, StringComparison.OrdinalIgnoreCase))
                {
                    iconPath = fallback;
                    next = TryLoadTrayIcon(fallback);
                }
            }

            if (next is null && GetTrayIconPath() is { } legacyPath
                && !string.Equals(legacyPath, iconPath, StringComparison.OrdinalIgnoreCase))
            {
                iconPath = legacyPath;
                next = TryLoadTrayIcon(legacyPath);
            }

            if (next is null)
            {
                _taskbarIcon.IconSource = CreateTrayIconSource();
                return;
            }

            _taskbarIcon.Icon = next;
            var previous = _ownedIcon;
            _ownedIcon = next;
            next = null;
            previous?.Dispose();
            _iconDark = dark;
            _appliedIconId = iconId;
            _appliedIconPath = iconPath;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TrayIcon] Theme refresh failed: {ex.Message}");
            if (_ownedIcon is null) _taskbarIcon.IconSource = CreateTrayIconSource();
        }
        finally { next?.Dispose(); }
    }

    private static System.Drawing.Icon? TryLoadTrayIcon(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            return new System.Drawing.Icon(path);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TrayIcon] Failed to load '{path}': {ex.Message}");
            return null;
        }
    }

    private static string? GetTrayIconPath()
    {
        var baseDir = AppContext.BaseDirectory;
        Debug.WriteLine($"[TrayIcon] BaseDirectory: {baseDir}");

        // Primary: AppIcon.ico (most reliable for system tray)
        var icoPath = Path.Combine(baseDir, "AppIcon.ico");
        if (File.Exists(icoPath))
        {
            Debug.WriteLine($"[TrayIcon] Found AppIcon.ico at: {icoPath}");
            return icoPath;
        }

        Debug.WriteLine($"[TrayIcon] AppIcon.ico not found at: {icoPath}");
        return null;
    }

    private static ImageSource CreateTrayIconSource()
    {
        // Primary path: TrayIcon.png from application directory (unpackaged builds)
        // This file is generated at build time from the same source as AppIcon.ico
        const string trayIconFileName = "TrayIcon.png";
        var trayIconPath = Path.Combine(AppContext.BaseDirectory, trayIconFileName);

        if (File.Exists(trayIconPath))
        {
            try
            {
                var bitmap = new BitmapImage(new Uri(trayIconPath));
                Debug.WriteLine($"[TrayIcon] Loaded from primary: {trayIconPath}");
                return bitmap;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TrayIcon] Failed to load from primary: {ex.Message}");
            }
        }

        // Fallback 1: Try Assets folder with ms-appx URI (packaged builds)
        if (EasydictConditions.IsPackaged)
        {
            try
            {
                var uri = new Uri("ms-appx:///Assets/Square44x44Logo.targetsize-24_altform-unplated.png");
                var bitmap = new BitmapImage(uri);
                Debug.WriteLine("[TrayIcon] Loaded from packaged assets (ms-appx)");
                return bitmap;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TrayIcon] Failed to load from ms-appx: {ex.Message}");
            }
        }

        // Fallback 2: Try Assets folder with file path (unpackaged/F5 debug)
        const string relativeIconPath = "Assets\\Square44x44Logo.targetsize-24_altform-unplated.png";
        var fallbackPath = Path.Combine(AppContext.BaseDirectory, relativeIconPath);

        if (File.Exists(fallbackPath))
        {
            try
            {
                var bitmap = new BitmapImage(new Uri(fallbackPath));
                Debug.WriteLine($"[TrayIcon] Loaded from fallback: {fallbackPath}");
                return bitmap;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TrayIcon] Failed to load from fallback: {ex.Message}");
            }
        }

        // All loading attempts failed - return a placeholder or null
        Debug.WriteLine("[TrayIcon] All icon loading attempts failed, tray icon will use system default");

        // Return a simple bitmap to avoid null reference - it will show as a default icon
        return new BitmapImage();
    }

    internal void UpdateHotkeyMenuLabels()
    {
        if (_ocrItem is null || _miniWindowItem is null || _fixedWindowItem is null)
        {
            return;
        }

        var settings = SettingsService.Instance;
        _ocrItem.Text = FormatHotkeyLabel(
            "TrayOcrTranslate", settings.OcrTranslateHotkey, settings.EnableOcrTranslateHotkey);
        _miniWindowItem.Text = FormatHotkeyLabel(
            "TrayShowMini", settings.ShowMiniWindowHotkey, settings.EnableShowMiniWindowHotkey);
        _fixedWindowItem.Text = FormatHotkeyLabel(
            "TrayShowFixed", settings.ShowFixedWindowHotkey, settings.EnableShowFixedWindowHotkey);
        SetTip(_ocrItem);
        SetTip(_miniWindowItem);
        SetTip(_fixedWindowItem);
    }

    internal static string FormatHotkeyLabel(string labelKey, string hotkey, bool enabled)
    {
        var label = L(labelKey);
        return enabled
            ? $"{label} ({hotkey})"
            : $"{label} ({L("HotkeyDisabled")})";
    }

    private static string L(string key) => LocalizationService.Instance.GetStringOrDefault(
        key,
        key switch
        {
            "TrayQuickStart" => "Quick start",
            "HotkeyDisabled" => "disabled",
            _ => key
        });

    /// <summary>
    /// Set a tooltip on a MenuFlyoutItem so the full text is visible on hover.
    /// </summary>
    private static void SetTip(MenuFlyoutItem item)
    {
        item.HorizontalContentAlignment = HorizontalAlignment.Left;
        ToolTipService.SetToolTip(item, item.Text);
    }

    /// <summary>
    /// Set a tooltip on a MenuFlyoutSubItem so the full text is visible on hover.
    /// </summary>
    private static void SetTip(MenuFlyoutSubItem item)
    {
        item.HorizontalContentAlignment = HorizontalAlignment.Left;
        ToolTipService.SetToolTip(item, item.Text);
    }

    private MenuFlyout CreateContextMenu()
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => UpdateHotkeyMenuLabels();

        // Set MinWidth to fit the longest menu item text
        // This ensures proper width on first open (H.NotifyIcon SecondWindow mode quirk)
        var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 300d));
        menu.MenuFlyoutPresenterStyle = presenterStyle;
        PopulateContextMenu(menu);
        return menu;
    }

    private void EnsureContextMenu()
    {
        if (_taskbarIcon is null || _taskbarIcon.ContextFlyout is not null) return;
        _taskbarIcon.ContextFlyout = CreateContextMenu();
    }

    private void PopulateContextMenu(MenuFlyout menu)
    {
        var showItem = new MenuFlyoutItem { Text = L("TrayShow") };
        showItem.Click += (_, _) => ShowWindow();
        SetTip(showItem);
        menu.Items.Add(showItem);

        var translateItem = new MenuFlyoutItem { Text = L("TrayTranslateClipboard") };
        translateItem.Click += (_, _) => OnTranslateClipboard?.Invoke();
        SetTip(translateItem);
        menu.Items.Add(translateItem);

        _ocrItem = new MenuFlyoutItem();
        _ocrItem.Click += (_, _) => OnOcrTranslate?.Invoke();
        SetTip(_ocrItem);
        menu.Items.Add(_ocrItem);

        _miniWindowItem = new MenuFlyoutItem();
        _miniWindowItem.Click += (_, _) => MiniWindowService.Instance.Toggle();
        SetTip(_miniWindowItem);
        menu.Items.Add(_miniWindowItem);

        _fixedWindowItem = new MenuFlyoutItem();
        _fixedWindowItem.Click += (_, _) => FixedWindowService.Instance.Toggle();
        SetTip(_fixedWindowItem);
        menu.Items.Add(_fixedWindowItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        _quickStartItem = new MenuFlyoutItem { Text = L("TrayQuickStart") };
        _quickStartItem.Click += (_, _) => QuickStartService.Open(Easydict.WinUI.Models.QuickStartEntryPoint.Tray);
        SetTip(_quickStartItem);
        menu.Items.Add(_quickStartItem);
        UpdateHotkeyMenuLabels();

        menu.Items.Add(new MenuFlyoutSeparator());

        // Browser support submenu
        menu.Items.Add(CreateBrowserSupportSubmenu());
        UpdateBrowserSupportMenuStates();

        var settingsItem = new MenuFlyoutItem { Text = L("TraySettings") };
        settingsItem.Click += (_, _) => OnOpenSettings?.Invoke();
        SetTip(settingsItem);
        menu.Items.Add(settingsItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        var exitItem = new MenuFlyoutItem { Text = L("TrayExit") };
        exitItem.Click += async (_, _) => await ExitApplicationAsync();
        SetTip(exitItem);
        menu.Items.Add(exitItem);

    }

    private MenuFlyoutSubItem CreateBrowserSupportSubmenu()
    {
        var browserMenu = new MenuFlyoutSubItem { Text = L("TrayBrowserSupport") };
        SetTip(browserMenu);

        // Chrome
        var chromeGroup = new MenuFlyoutSubItem { Text = L("TrayBrowserChrome") };
        SetTip(chromeGroup);

        _installChromeItem = new MenuFlyoutItem { Text = L("TrayBrowserInstallChrome") };
        _installChromeItem.Click += (_, _) => OnBrowserSupportAction?.Invoke("chrome", true);
        SetTip(_installChromeItem);
        chromeGroup.Items.Add(_installChromeItem);

        _uninstallChromeItem = new MenuFlyoutItem { Text = L("TrayBrowserUninstallChrome") };
        _uninstallChromeItem.Click += (_, _) => OnBrowserSupportAction?.Invoke("chrome", false);
        SetTip(_uninstallChromeItem);
        chromeGroup.Items.Add(_uninstallChromeItem);

        var getChromeExtItem = new MenuFlyoutItem { Text = L("TrayBrowserGetChromeExtension") };
        getChromeExtItem.Click += (_, _) => BrowserSupportService.OpenChromeStorePage();
        SetTip(getChromeExtItem);
        chromeGroup.Items.Add(getChromeExtItem);

        browserMenu.Items.Add(chromeGroup);

        // Firefox
        var firefoxGroup = new MenuFlyoutSubItem { Text = L("TrayBrowserFirefox") };
        SetTip(firefoxGroup);

        _installFirefoxItem = new MenuFlyoutItem { Text = L("TrayBrowserInstallFirefox") };
        _installFirefoxItem.Click += (_, _) => OnBrowserSupportAction?.Invoke("firefox", true);
        SetTip(_installFirefoxItem);
        firefoxGroup.Items.Add(_installFirefoxItem);

        _uninstallFirefoxItem = new MenuFlyoutItem { Text = L("TrayBrowserUninstallFirefox") };
        _uninstallFirefoxItem.Click += (_, _) => OnBrowserSupportAction?.Invoke("firefox", false);
        SetTip(_uninstallFirefoxItem);
        firefoxGroup.Items.Add(_uninstallFirefoxItem);

        var getFirefoxExtItem = new MenuFlyoutItem { Text = L("TrayBrowserGetFirefoxExtension") };
        getFirefoxExtItem.Click += (_, _) => BrowserSupportService.OpenFirefoxStorePage();
        SetTip(getFirefoxExtItem);
        firefoxGroup.Items.Add(getFirefoxExtItem);

        browserMenu.Items.Add(firefoxGroup);

        browserMenu.Items.Add(new MenuFlyoutSeparator());

        _installAllItem = new MenuFlyoutItem { Text = L("TrayBrowserInstallAll") };
        _installAllItem.Click += (_, _) => OnBrowserSupportAction?.Invoke("all", true);
        SetTip(_installAllItem);
        browserMenu.Items.Add(_installAllItem);

        _uninstallAllItem = new MenuFlyoutItem { Text = L("TrayBrowserUninstallAll") };
        _uninstallAllItem.Click += (_, _) => OnBrowserSupportAction?.Invoke("all", false);
        SetTip(_uninstallAllItem);
        browserMenu.Items.Add(_uninstallAllItem);

        return browserMenu;
    }

    /// <summary>
    /// Refresh the enabled/disabled state of browser support menu items
    /// based on current installation status. Call after install/uninstall actions.
    /// </summary>
    public void UpdateBrowserSupportMenuStates()
    {
        var chromeInstalled = BrowserSupportService.IsChromeSupportInstalled;
        var firefoxInstalled = BrowserSupportService.IsFirefoxSupportInstalled;

        if (_installChromeItem != null)
            _installChromeItem.IsEnabled = !chromeInstalled;
        if (_uninstallChromeItem != null)
            _uninstallChromeItem.IsEnabled = chromeInstalled;

        if (_installFirefoxItem != null)
            _installFirefoxItem.IsEnabled = !firefoxInstalled;
        if (_uninstallFirefoxItem != null)
            _uninstallFirefoxItem.IsEnabled = firefoxInstalled;

        var anyNotInstalled = !chromeInstalled || !firefoxInstalled;
        var anyInstalled = chromeInstalled || firefoxInstalled;

        if (_installAllItem != null)
            _installAllItem.IsEnabled = anyNotInstalled;
        if (_uninstallAllItem != null)
            _uninstallAllItem.IsEnabled = anyInstalled;
    }

    /// <summary>
    /// Show and activate the main window.
    /// </summary>
    public void ShowWindow()
    {
        var showWindowRequested = OnShowWindowRequested;
        if (showWindowRequested is not null)
        {
            showWindowRequested();
            return;
        }

        // If the window was hidden via AppWindow.Hide(), Activate() alone won't restore it.
        _appWindow?.Show();
        _window.Activate();
    }

    /// <summary>
    /// Exit the application completely.
    /// </summary>
    public async Task ExitApplicationAsync()
    {
        CrashDiagnostics.Log($"[TrayExit] Exit requested. pid={Environment.ProcessId}");

        try
        {
            await App.CleanupServicesAsync().ConfigureAwait(true);
            CrashDiagnostics.Log($"[TrayExit] Cleanup completed. pid={Environment.ProcessId}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TrayExit] Cleanup failed: {ex}");
            CrashDiagnostics.Log($"[TrayExit] Cleanup failed. pid={Environment.ProcessId}, error={ex}");
        }
        finally
        {
            try
            {
                Application.Current.Exit();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TrayExit] Application.Current.Exit failed: {ex}");
                CrashDiagnostics.Log($"[TrayExit] Application.Current.Exit failed. pid={Environment.ProcessId}, error={ex}");
            }

            CrashDiagnostics.Log($"[TrayExit] Forcing process exit. pid={Environment.ProcessId}");
            Environment.Exit(0);
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _taskbarIcon?.Dispose();
        _taskbarIcon = null;
        _ownedIcon?.Dispose();
        _ownedIcon = null;
    }
}

/// <summary>
/// Simple relay command for TaskbarIcon commands.
/// </summary>
internal sealed class RelayCommand : System.Windows.Input.ICommand
{
    private readonly Action _execute;

    public RelayCommand(Action execute)
    {
        _execute = execute;
    }

#pragma warning disable CS0067
    public event EventHandler? CanExecuteChanged;
#pragma warning restore CS0067

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => _execute();
}
