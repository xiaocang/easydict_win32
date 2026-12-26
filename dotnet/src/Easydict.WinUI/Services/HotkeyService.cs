using System.Runtime.InteropServices;
using WinRT.Interop;

namespace Easydict.WinUI.Services;

/// <summary>
/// Describes a hotkey that failed to register (e.g. the combination is reserved
/// by Windows like Win+Space, or already in use by another application).
/// </summary>
/// <param name="NameKey">Localization key for the hotkey's friendly name.</param>
/// <param name="HotkeyString">The hotkey combination as configured, e.g. "Win+Space".</param>
/// <param name="ErrorCode">The Win32 error code from RegisterHotKey, or 0 when no
/// Win32 call was involved (e.g. a second slot requesting an already-bound Win+Space).</param>
public sealed record HotkeyRegistrationFailure(string NameKey, string HotkeyString, int ErrorCode);

/// <summary>
/// Manages global hotkeys for the application.
/// Uses Win32 window subclassing to intercept WM_HOTKEY messages.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID_SHOW = 1;
    private const int HOTKEY_ID_TRANSLATE_SELECTION = 2;
    private const int HOTKEY_ID_SHOW_MINI = 3;
    private const int HOTKEY_ID_SHOW_FIXED = 4;
    private const int HOTKEY_ID_TOGGLE_MINI = 5;
    private const int HOTKEY_ID_TOGGLE_FIXED = 6;
    private const int HOTKEY_ID_OCR_TRANSLATE = 7;
    private const int HOTKEY_ID_SILENT_OCR = 8;

    // Modifier keys
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private const uint VK_SPACE = 0x20;

    private readonly Window _window;
    private readonly nint _hwnd;
    private volatile bool _isDisposed;
    private volatile bool _isInitialized;

    // Low-level keyboard hook used only to capture Win+Space, which RegisterHotKey
    // cannot claim because Windows reserves it for the input-language switcher.
    // Lazily created when a hotkey is configured as Win+Space.
    private WinSpaceHotkeyHook? _winSpaceHook;

    // True once a hotkey slot has claimed Win+Space during the current registration pass.
    private bool _winSpaceBound;

    // Window subclass delegate - must keep reference to prevent GC
    private delegate nint SubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);
    private SubclassProc? _subclassProc;

    public event Action? OnShowWindow;
    public event Action? OnTranslateSelection;
    public event Action? OnShowMiniWindow;
    public event Action? OnShowFixedWindow;
    public event Action? OnToggleMiniWindow;
    public event Action? OnToggleFixedWindow;
    public event Action? OnOcrTranslate;
    public event Action? OnSilentOcr;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);

    // Hotkey settings the current registrations were made from; null when nothing is
    // registered yet or the last pass had a failure (so the next reload retries).
    private string? _registeredHotkeySignature;

    public HotkeyService(Window window)
    {
        CrashDiagnostics.Log("[Hotkey] Constructor entered");
        _window = window;
        _hwnd = WindowNative.GetWindowHandle(window);
        CrashDiagnostics.Log($"[Hotkey] HWND obtained: {_hwnd}");
        
        if (_hwnd == IntPtr.Zero)
        {
            CrashDiagnostics.Log("[Hotkey] CRITICAL: HWND is zero in constructor!");
        }
    }

    /// <summary>
    /// Initialize and register global hotkeys.
    /// Reads hotkey configurations from SettingsService.
    /// Toggle hotkeys are derived by adding Shift to the base hotkey.
    /// </summary>
    public IReadOnlyList<HotkeyRegistrationFailure> Initialize()
    {
        if (_isInitialized) return Array.Empty<HotkeyRegistrationFailure>();

        CrashDiagnostics.Log("[Hotkey] Initializing hotkey service...");

        if (_hwnd == IntPtr.Zero)
        {
            CrashDiagnostics.Log("[Hotkey] ABORTING: Cannot initialize with zero HWND");
            return Array.Empty<HotkeyRegistrationFailure>();
        }

        // Set up window subclass to intercept WM_HOTKEY messages
        _subclassProc = SubclassWndProc;
        var subclassResult = SetWindowSubclass(_hwnd, _subclassProc, 1, 0);
        CrashDiagnostics.Log($"[Hotkey] SetWindowSubclass: {subclassResult}");

        var failures = RegisterAllHotkeys();
        HotkeyWarningPolicy.ResetIfNoFailures(failures);
        _registeredHotkeySignature = failures.Count == 0
            ? BuildHotkeySignature(SettingsService.Instance)
            : null;

        _isInitialized = true;
        CrashDiagnostics.Log($"[Hotkey] Hotkey service initialized. {failures.Count} failure(s).");
        return failures;
    }

    /// <summary>
    /// Unregisters all current hotkeys and re-registers them from current settings.
    /// Call this when hotkey settings are changed in the UI.
    /// </summary>
    /// <returns>
    /// The list of hotkeys that could not be registered (e.g. reserved by Windows
    /// or already in use by another application). Empty when everything registered.
    /// </returns>
    public IReadOnlyList<HotkeyRegistrationFailure> ReloadHotkeys()
    {
        if (!_isInitialized || _hwnd == IntPtr.Zero)
        {
            CrashDiagnostics.Log("[Hotkey] Reload requested but service is not initialized or HWND is zero");
            return Array.Empty<HotkeyRegistrationFailure>();
        }

        // Settings calls this on every save. When the hotkey settings are the same ones
        // that last registered cleanly, re-registering would only churn RegisterHotKey
        // and the diagnostics log on the UI thread. A previous pass with failures is
        // always retried, since the conflicting app may have released its hotkey.
        var signature = BuildHotkeySignature(SettingsService.Instance);
        if (signature == _registeredHotkeySignature)
        {
            return Array.Empty<HotkeyRegistrationFailure>();
        }

        CrashDiagnostics.Log("[Hotkey] Reloading hotkeys...");

        // Unregister all current hotkeys
        UnregisterHotKey(_hwnd, HOTKEY_ID_SHOW);
        UnregisterHotKey(_hwnd, HOTKEY_ID_TRANSLATE_SELECTION);
        UnregisterHotKey(_hwnd, HOTKEY_ID_SHOW_MINI);
        UnregisterHotKey(_hwnd, HOTKEY_ID_SHOW_FIXED);
        UnregisterHotKey(_hwnd, HOTKEY_ID_TOGGLE_MINI);
        UnregisterHotKey(_hwnd, HOTKEY_ID_TOGGLE_FIXED);
        UnregisterHotKey(_hwnd, HOTKEY_ID_OCR_TRANSLATE);
        UnregisterHotKey(_hwnd, HOTKEY_ID_SILENT_OCR);

        // Re-register with current settings
        var failures = RegisterAllHotkeys();
        HotkeyWarningPolicy.ResetIfNoFailures(failures);
        _registeredHotkeySignature = failures.Count == 0 ? signature : null;

        CrashDiagnostics.Log($"[Hotkey] Hotkey reload complete. {failures.Count} failure(s).");
        return failures;
    }

    /// <summary>
    /// Identifies the hotkey configuration that <see cref="RegisterAllHotkeys"/> reads,
    /// so a reload can tell whether anything it registers would change.
    /// </summary>
    internal static string BuildHotkeySignature(SettingsService settings)
    {
        static string Slot(bool enabled, string? hotkey) => enabled ? hotkey ?? string.Empty : "\0";

        return string.Join(
            "\n",
            Slot(settings.EnableShowWindowHotkey, settings.ShowWindowHotkey),
            Slot(settings.EnableTranslateSelectionHotkey, settings.TranslateSelectionHotkey),
            Slot(settings.EnableShowMiniWindowHotkey, settings.ShowMiniWindowHotkey),
            Slot(settings.EnableShowFixedWindowHotkey, settings.ShowFixedWindowHotkey),
            Slot(settings.EnableOcrTranslateHotkey, settings.OcrTranslateHotkey),
            Slot(settings.EnableSilentOcrHotkey, settings.SilentOcrHotkey));
    }

    /// <summary>
    /// Register all hotkeys defined in settings.
    /// </summary>
    /// <returns>The list of hotkeys that failed to register.</returns>
    private List<HotkeyRegistrationFailure> RegisterAllHotkeys()
    {
        var settings = SettingsService.Instance;
        var failures = new List<HotkeyRegistrationFailure>();

        // Reset Win+Space hook binding for this pass; TryRegister re-binds it if a
        // slot is still configured as Win+Space.
        _winSpaceBound = false;
        _winSpaceHook?.SetHandler(null);

        // Register Show Window hotkey (default: Ctrl+Alt+T)
        if (settings.EnableShowWindowHotkey)
        {
            RegisterHotkeyFromSetting(HOTKEY_ID_SHOW, settings.ShowWindowHotkey, "SHOW", "ShowWindow", failures);
        }
        else
        {
            CrashDiagnostics.Log("[Hotkey] SHOW hotkey skipped (disabled in settings)");
        }

        // Register Translate Selection hotkey (default: Ctrl+Alt+D)
        if (settings.EnableTranslateSelectionHotkey)
        {
            RegisterHotkeyFromSetting(HOTKEY_ID_TRANSLATE_SELECTION, settings.TranslateSelectionHotkey, "TRANSLATE", "TranslateSelection", failures);
        }
        else
        {
            CrashDiagnostics.Log("[Hotkey] TRANSLATE hotkey skipped (disabled in settings)");
        }

        // Register Show Mini Window hotkey (default: Ctrl+Alt+M)
        if (settings.EnableShowMiniWindowHotkey)
        {
            var miniResult = HotkeyParser.Parse(settings.ShowMiniWindowHotkey);
            if (miniResult.IsValid)
            {
                var miniDisplay = HotkeyParser.FormatForDisplay(settings.ShowMiniWindowHotkey);
                TryRegister(HOTKEY_ID_SHOW_MINI, miniResult.Modifiers, miniResult.VirtualKey,
                    "MINI", "ShowMiniWindow", miniDisplay, failures);

                // Register Toggle Mini hotkey (base + Shift)
                var toggleMini = HotkeyParser.AddShiftModifier(miniResult);
                if (HotkeyParser.ExpandForRegistration(miniResult, includeShiftToggle: true).Count == 2)
                {
                    TryRegister(HOTKEY_ID_TOGGLE_MINI, toggleMini.Modifiers, toggleMini.VirtualKey,
                        "TOGGLE_MINI", "ShowMiniWindow", miniDisplay + "+Shift", failures);
                }
            }
            else
            {
                CrashDiagnostics.Log($"[Hotkey] Failed to parse ShowMiniWindowHotkey '{settings.ShowMiniWindowHotkey}': {miniResult.ErrorMessage}");
            }
        }
        else
        {
            CrashDiagnostics.Log("[Hotkey] MINI hotkey skipped (disabled in settings)");
        }

        // Register Show Fixed Window hotkey (default: Ctrl+Alt+F)
        if (settings.EnableShowFixedWindowHotkey)
        {
            var fixedResult = HotkeyParser.Parse(settings.ShowFixedWindowHotkey);
            if (fixedResult.IsValid)
            {
                var fixedDisplay = HotkeyParser.FormatForDisplay(settings.ShowFixedWindowHotkey);
                TryRegister(HOTKEY_ID_SHOW_FIXED, fixedResult.Modifiers, fixedResult.VirtualKey,
                    "FIXED", "ShowFixedWindow", fixedDisplay, failures);

                // Register Toggle Fixed hotkey (base + Shift)
                var toggleFixed = HotkeyParser.AddShiftModifier(fixedResult);
                if (HotkeyParser.ExpandForRegistration(fixedResult, includeShiftToggle: true).Count == 2)
                {
                    TryRegister(HOTKEY_ID_TOGGLE_FIXED, toggleFixed.Modifiers, toggleFixed.VirtualKey,
                        "TOGGLE_FIXED", "ShowFixedWindow", fixedDisplay + "+Shift", failures);
                }
            }
            else
            {
                CrashDiagnostics.Log($"[Hotkey] Failed to parse ShowFixedWindowHotkey '{settings.ShowFixedWindowHotkey}': {fixedResult.ErrorMessage}");
            }
        }
        else
        {
            CrashDiagnostics.Log("[Hotkey] FIXED hotkey skipped (disabled in settings)");
        }

        // Register OCR Translate hotkey (default: Ctrl+Alt+S)
        if (settings.EnableOcrTranslateHotkey)
        {
            RegisterHotkeyFromSetting(HOTKEY_ID_OCR_TRANSLATE, settings.OcrTranslateHotkey, "OCR_TRANSLATE", "OcrScreenshotTranslate", failures);
        }
        else
        {
            CrashDiagnostics.Log("[Hotkey] OCR_TRANSLATE hotkey skipped (disabled in settings)");
        }

        // Register Silent OCR hotkey (default: Ctrl+Alt+Shift+S)
        if (settings.EnableSilentOcrHotkey)
        {
            RegisterHotkeyFromSetting(HOTKEY_ID_SILENT_OCR, settings.SilentOcrHotkey, "SILENT_OCR", "SilentOcr", failures);
        }
        else
        {
            CrashDiagnostics.Log("[Hotkey] SILENT_OCR hotkey skipped (disabled in settings)");
        }

        // No slot uses Win+Space anymore — tear down the keyboard hook so we don't
        // keep a global hook running needlessly (restores normal Win+Space behavior).
        if (!_winSpaceBound)
        {
            _winSpaceHook?.Uninstall();
        }

        return failures;
    }

    /// <summary>
    /// Register a hotkey from a settings string, recording any failure.
    /// </summary>
    private void RegisterHotkeyFromSetting(int hotkeyId, string hotkeyString, string debugName, string nameKey, List<HotkeyRegistrationFailure> failures)
    {
        // An empty binding is an intentional "disabled" slot, not a parse failure.
        if (string.IsNullOrWhiteSpace(hotkeyString))
        {
            return;
        }

        var parseResult = HotkeyParser.Parse(hotkeyString);
        if (parseResult.IsValid)
        {
            // Display the layout character the user typed, not the stored OEM name,
            // so a warning dialog matches what the settings box shows.
            TryRegister(hotkeyId, parseResult.Modifiers, parseResult.VirtualKey, debugName, nameKey, HotkeyParser.FormatForDisplay(hotkeyString), failures);
        }
        else
        {
            CrashDiagnostics.Log($"[Hotkey] Failed to parse {debugName} hotkey '{hotkeyString}': {parseResult.ErrorMessage}");
        }
    }

    /// <summary>
    /// Calls RegisterHotKey and records a <see cref="HotkeyRegistrationFailure"/> when it fails.
    /// A failure typically means the combination is reserved by Windows (e.g. Win+Space)
    /// or already claimed by another application.
    /// </summary>
    private void TryRegister(int hotkeyId, uint modifiers, uint virtualKey, string debugName, string nameKey, string hotkeyString, List<HotkeyRegistrationFailure> failures)
    {
        // Win+Space cannot be claimed via RegisterHotKey (Windows reserves it for the
        // input-language switcher); route it through the low-level keyboard hook.
        if (modifiers == MOD_WIN && virtualKey == VK_SPACE)
        {
            if (_winSpaceBound)
            {
                // Another slot already owns Win+Space; only one owner is allowed.
                CrashDiagnostics.Log($"[Hotkey] Win+Space already bound; {debugName} ({hotkeyString}) ignored");
                failures.Add(new HotkeyRegistrationFailure(nameKey, hotkeyString, 0));
                return;
            }

            _winSpaceHook ??= new WinSpaceHotkeyHook();
            _winSpaceHook.SetHandler(() =>
            {
                // Mirror the WM_HOTKEY path so the target window can come to the foreground.
                ForegroundWindowHelper.AllowCurrentProcessToSetForeground("WinSpaceHook");
                ProcessHotkeyMessage(hotkeyId);
            });
            var installed = _winSpaceHook.Install();
            _winSpaceBound = installed;
            CrashDiagnostics.Log($"[Hotkey] {debugName} ({hotkeyString}) bound via low-level keyboard hook: installed={installed}");
            if (!installed)
            {
                failures.Add(new HotkeyRegistrationFailure(nameKey, hotkeyString, Marshal.GetLastWin32Error()));
            }
            return;
        }

        var result = RegisterHotKey(_hwnd, hotkeyId, modifiers | MOD_NOREPEAT, virtualKey);
        var error = Marshal.GetLastWin32Error();
        CrashDiagnostics.Log($"[Hotkey] RegisterHotKey {debugName} ({hotkeyString}): {result}, Error: {error}");
        if (!result)
        {
            failures.Add(new HotkeyRegistrationFailure(nameKey, hotkeyString, error));
        }
    }

    /// <summary>
    /// Window subclass procedure to intercept WM_HOTKEY messages.
    /// </summary>
    private nint SubclassWndProc(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        try
        {
            if (uMsg == WM_HOTKEY)
            {
                var hotkeyId = (int)wParam;
                CrashDiagnostics.Log($"[Hotkey] HOTKEY DETECTED: WM_HOTKEY received, id={hotkeyId}");
                ForegroundWindowHelper.AllowCurrentProcessToSetForeground("Hotkey");
                ProcessHotkeyMessage(hotkeyId);
                return 0;
            }
        }
        catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
        {
            CrashDiagnostics.LogException(
                "HotkeyService.SubclassWndProc",
                ex,
                isTerminating: false,
                isHandled: true);
            if (uMsg == WM_HOTKEY)
            {
                return 0;
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    /// <summary>
    /// Process hotkey message from window procedure.
    /// Call this from a subclassed window proc.
    /// </summary>
    public void ProcessHotkeyMessage(int hotkeyId)
    {
        switch (hotkeyId)
        {
            case HOTKEY_ID_SHOW:
                NativeCallbackGuard.Invoke("HotkeyService.OnShowWindow", OnShowWindow);
                break;
            case HOTKEY_ID_TRANSLATE_SELECTION:
                NativeCallbackGuard.Invoke("HotkeyService.OnTranslateSelection", OnTranslateSelection);
                break;
            case HOTKEY_ID_SHOW_MINI:
                NativeCallbackGuard.Invoke("HotkeyService.OnShowMiniWindow", OnShowMiniWindow);
                break;
            case HOTKEY_ID_SHOW_FIXED:
                NativeCallbackGuard.Invoke("HotkeyService.OnShowFixedWindow", OnShowFixedWindow);
                break;
            case HOTKEY_ID_TOGGLE_MINI:
                NativeCallbackGuard.Invoke("HotkeyService.OnToggleMiniWindow", OnToggleMiniWindow);
                break;
            case HOTKEY_ID_TOGGLE_FIXED:
                NativeCallbackGuard.Invoke("HotkeyService.OnToggleFixedWindow", OnToggleFixedWindow);
                break;
            case HOTKEY_ID_OCR_TRANSLATE:
                NativeCallbackGuard.Invoke("HotkeyService.OnOcrTranslate", OnOcrTranslate);
                break;
            case HOTKEY_ID_SILENT_OCR:
                NativeCallbackGuard.Invoke("HotkeyService.OnSilentOcr", OnSilentOcr);
                break;
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        System.Diagnostics.Debug.WriteLine("[Hotkey] Disposing hotkey service...");

        // Unregister hotkeys
        UnregisterHotKey(_hwnd, HOTKEY_ID_SHOW);
        UnregisterHotKey(_hwnd, HOTKEY_ID_TRANSLATE_SELECTION);
        UnregisterHotKey(_hwnd, HOTKEY_ID_SHOW_MINI);
        UnregisterHotKey(_hwnd, HOTKEY_ID_SHOW_FIXED);
        UnregisterHotKey(_hwnd, HOTKEY_ID_TOGGLE_MINI);
        UnregisterHotKey(_hwnd, HOTKEY_ID_TOGGLE_FIXED);
        UnregisterHotKey(_hwnd, HOTKEY_ID_OCR_TRANSLATE);
        UnregisterHotKey(_hwnd, HOTKEY_ID_SILENT_OCR);

        // Remove window subclass
        if (_subclassProc != null)
        {
            RemoveWindowSubclass(_hwnd, _subclassProc, 1);
            _subclassProc = null;
        }

        // Tear down the Win+Space keyboard hook, if any.
        _winSpaceHook?.Dispose();
        _winSpaceHook = null;

        System.Diagnostics.Debug.WriteLine("[Hotkey] Hotkey service disposed.");
    }
}
