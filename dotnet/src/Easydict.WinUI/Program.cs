using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using Easydict.WinUI.Fixtures;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;
using Easydict.WinUI.Services;
#if !MICROSOFT_WINDOWSAPPSDK_SELFCONTAINED
using Microsoft.Windows.ApplicationModel.DynamicDependency;
#endif

namespace Easydict.WinUI;

/// <summary>
/// Custom entry point that handles:
///   1. --ocr-translate CLI arg (from Shell context menu) → signal running instance via named event
///   2. easydict://ocr-translate protocol activation (from browser extension) → same IPC signal
///   3. Normal WinUI 3 startup
///
/// When the app is already running, the second process signals it and exits immediately.
/// When the app is NOT running, it starts normally and queues OCR after initialization.
/// </summary>
public static class Program
{
    /// <summary>
    /// Named event used to signal the running instance to start OCR capture.
    /// AutoReset: once signaled, the event resets automatically after the waiter wakes.
    /// </summary>
    internal const string OcrTranslateEventName = @"Local\Easydict-OcrTranslate";

    /// <summary>
    /// Set to true when the app is cold-launched via protocol activation for OCR.
    /// Checked by App.xaml.cs after InitializeServices() to trigger OCR on first launch.
    /// </summary>
    internal static bool PendingOcrTranslate { get; private set; }
    private static AppActivationArguments? _initialActivationArguments;

    [STAThread]
    static void Main(string[] args)
    {
        CrashDiagnostics.RegisterGlobalHandlers();
        var fixtureOptions = FixtureLaunchOptions.Parse(args);
        Mutex? fixtureInstanceMutex = null;
        if (fixtureOptions.IsFixtureMode)
        {
            if (!TryConfigureFixtureEnvironment(fixtureOptions, out fixtureInstanceMutex, out var fixtureError))
            {
                Console.Error.WriteLine(fixtureError);
                Environment.ExitCode = 2;
                return;
            }
        }
#if LOCAL_DEBUG_LONGDOC_CLI
        if (LongDocumentCliCommand.IsCommand(args))
        {
            Environment.ExitCode = LongDocumentCliCommand.RunAsync(args).GetAwaiter().GetResult();
            return;
        }
#endif

        // Unpackaged (Inno/portable) installs rely on HKCU protocol registration.
        // Repair registration early so future easydict:// launches are reliable.
        if (!EasydictConditions.IsPackaged)
        {
#if WINUI_TEST
            var popButtonPreview = string.Equals(
                Environment.GetEnvironmentVariable("EASYDICT_UIA_POPBUTTON_TRANSPARENCY_PREVIEW"),
                "1",
                StringComparison.Ordinal);
            if (!popButtonPreview)
            {
#endif
            if (!fixtureOptions.IsFixtureMode)
            {
                ProtocolRegistrationService.EnsureRegistered();
            }
#if WINUI_TEST
            }
#endif

            // WinAppSDK has two mutually exclusive unpackaged deployment models:
            // self-contained portable builds load the local runtime DLLs through
            // the SDK's UndockedRegFreeWinRT module initializer, while
            // framework-dependent builds must bootstrap the installed runtime
            // package before any Microsoft.UI.Xaml type is touched. Calling
            // Bootstrap.TryInitialize in a self-contained build mixes those models
            // and can crash on launch when both local DLLs and a framework package
            // are present.
            //
            // For framework-dependent unpackaged builds, this explicit call is the
            // only Bootstrap surface. The csproj disables the SDK bootstrap
            // auto-initializer by default, and the hand-rolled Main suppresses the
            // SDK-generated entry point via DISABLE_XAML_GENERATED_MAIN.
#if !MICROSOFT_WINDOWSAPPSDK_SELFCONTAINED
            //
            // Major.Minor = 2.0 encoded in the high/low 16-bit halves.
            const uint windowsAppSdkVersion = 0x00020000;
            if (!Bootstrap.TryInitialize(windowsAppSdkVersion, out var bootstrapHresult))
            {
                Console.Error.WriteLine(
                    $"[Easydict] WinAppSDK Bootstrap.TryInitialize failed: 0x{bootstrapHresult:X8}. " +
                    "Install the Windows App SDK 2.0 runtime (Microsoft.WindowsAppRuntime.2).");
                Environment.ExitCode = bootstrapHresult != 0 ? bootstrapHresult : 1;
                return;
            }
#endif
        }

        _initialActivationArguments = TryGetInitialActivationArguments();

        // Determine if this launch should trigger OCR
        var shouldTriggerOcr = !fixtureOptions.IsFixtureMode &&
            (IsOcrTranslateCommandLine(args) || IsOcrProtocolActivation());

        if (shouldTriggerOcr)
        {
            // Try to signal the running instance
            try
            {
                using var evt = EventWaitHandle.OpenExisting(OcrTranslateEventName);
                evt.Set();
                return; // Running instance signaled — exit
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // App is not running — fall through to start normally.
                // Mark pending so App.xaml.cs triggers OCR after initialization.
                PendingOcrTranslate = true;
            }
        }

        // Enforce a single primary instance for normal window launches so the global hotkeys
        // and all UI share one process — and therefore one SettingsService state. Without this,
        // launching the app again (while an instance lingers in the tray / was started earlier)
        // spawns an independent process whose stale settings can drive the global hotkey, while
        // the newer window uses the current config. That desync is the root cause of issue #176
        // (Alt+S OCR uses Windows OCR while the in-app camera button uses the configured engine).
        //
        // The transient --ocr-translate signaler normally exits above after signaling the
        // running instance. If the primary is still starting and has not created the named
        // event yet, the activation is redirected and the primary replays the OCR intent.
#if WINUI_TEST
        var popButtonTransparencyPreview = fixtureOptions.IsFixtureMode || string.Equals(
            Environment.GetEnvironmentVariable("EASYDICT_UIA_POPBUTTON_TRANSPARENCY_PREVIEW"),
            "1",
            StringComparison.Ordinal);
        if (!popButtonTransparencyPreview && !TryClaimPrimaryInstance())
        {
            return; // This activation was redirected to the already-running instance.
        }
#else
        if (!fixtureOptions.IsFixtureMode && !TryClaimPrimaryInstance())
        {
            return; // This activation was redirected to the already-running instance.
        }
#endif

        // Replicates the auto-generated Main suppressed by DISABLE_XAML_GENERATED_MAIN.
        WinRT.ComWrappersSupport.InitializeComWrappers();
        try
        {
            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(
                    DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App(fixtureOptions);
            });
        }
        finally
        {
            // The fixture instance mutex must outlive the whole UI thread. Holding it in a local
            // that is not read again lets the GC collect and close it while the window is still
            // open, which would let a second process claim the same --instance-id.
            GC.KeepAlive(fixtureInstanceMutex);
            fixtureInstanceMutex?.Dispose();
        }
    }

    /// <summary>
    /// Key used to register the single primary application instance.
    /// </summary>
    private const string SingleInstanceKey = "Easydict-Main";

    /// <summary>
    /// Registers this process as the single primary instance, or, if one is already running,
    /// redirects this activation to it and reports that startup should abort.
    /// </summary>
    /// <returns>
    /// <c>true</c> when this process is the primary instance and should continue starting up;
    /// <c>false</c> when the activation was redirected to an existing instance and this process
    /// should exit.
    /// </returns>
    private static bool TryClaimPrimaryInstance()
    {
        try
        {
            var activationArgs = _initialActivationArguments;
            if (activationArgs is null)
                return true;

            var instanceKey = SingleInstanceKey;
#if WINUI_TEST
            // Each EXE launch in UI automation owns its process and window.
            // Reusing the desktop-wide key can redirect to an earlier test's
            // instance and leave the new process waiting without a main HWND.
            var popButtonPreview = string.Equals(
                Environment.GetEnvironmentVariable("EASYDICT_UIA_POPBUTTON_TRANSPARENCY_PREVIEW"),
                "1",
                StringComparison.Ordinal);
            if (popButtonPreview)
                instanceKey += "-POP-TRANSPARENCY-PREVIEW";
            else if (Guid.TryParse(Environment.GetEnvironmentVariable("EASYDICT_UIA_INSTANCE_ID"), out var testInstanceId))
                instanceKey += $"-UIA-{testInstanceId:N}";
#endif
            var primary = AppInstance.FindOrRegisterForKey(instanceKey);

            if (primary.IsCurrent)
            {
                // We own the primary instance; surface the window when future launches redirect here.
                primary.Activated += OnPrimaryActivated;
                return true;
            }

            RedirectActivationTo(activationArgs, primary);
            return false;
        }
        catch (Exception ex)
        {
            // If the AppLifecycle infrastructure is unavailable, fall back to the previous
            // (multi-instance) behavior rather than blocking launch entirely.
            Console.Error.WriteLine($"[Easydict] Single-instance registration failed: {ex.Message}");
            return true;
        }
    }

    private static void OnPrimaryActivated(object? sender, AppActivationArguments args)
    {
        // A second launch was redirected to us — bring the existing window to the foreground.
        // OCR intents normally arrive via the named event, but a startup race can redirect
        // the activation before the primary has created that event.
        App.HandleRedirectedActivation(args);
    }

    /// <summary>
    /// Redirects an activation to the primary instance without deadlocking the launching STA
    /// thread. <see cref="AppInstance.RedirectActivationToAsync"/> must not be awaited directly on
    /// the UI/STA thread, so it runs on a worker thread while this thread pumps COM messages via
    /// <c>CoWaitForMultipleObjects</c> until it completes. This is the pattern documented for
    /// single-instancing apps with a custom entry point.
    /// </summary>
    private static void RedirectActivationTo(AppActivationArguments args, AppInstance primary)
    {
        using var redirectCompleted = new EventWaitHandle(false, EventResetMode.ManualReset);
        ExceptionDispatchInfo? redirectException = null;

        _ = Task.Run(async () =>
        {
            try
            {
                await primary.RedirectActivationToAsync(args).AsTask().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                redirectException = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                try { redirectCompleted.Set(); } catch (ObjectDisposedException) { }
            }
        });

        var waitResult = CoWaitForMultipleObjects(
            CWMO_DEFAULT,
            INFINITE,
            1,
            new[] { redirectCompleted.SafeWaitHandle.DangerousGetHandle() },
            out _);
        if (waitResult != S_OK)
        {
            Marshal.ThrowExceptionForHR(unchecked((int)waitResult));
        }

        redirectException?.Throw();
    }

    private const uint CWMO_DEFAULT = 0;
    private const uint INFINITE = 0xFFFFFFFF;
    private const uint S_OK = 0;

    private static bool TryConfigureFixtureEnvironment(
        FixtureLaunchOptions options,
        out Mutex? instanceMutex,
        out string? error)
    {
        instanceMutex = null;
        error = null;

        var instanceId = string.IsNullOrWhiteSpace(options.InstanceId)
            ? "fixture"
            : SanitizeFixtureSegment(options.InstanceId).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            error = "[Easydict Fixture] Invalid --instance-id.";
            return false;
        }

        try
        {
            var mutex = new Mutex(
                initiallyOwned: true,
                name: @"Local\Easydict-Fixture-" + instanceId,
                createdNew: out var createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                error = $"[Easydict Fixture] Instance '{instanceId}' is already running.";
                return false;
            }
            instanceMutex = mutex;
        }
        catch (Exception ex)
        {
            error = $"[Easydict Fixture] Could not claim instance '{instanceId}': {ex.Message}";
            return false;
        }

        var root = Path.Combine(
            Path.GetTempPath(),
            "EasydictFixture",
            instanceId);
        var configDir = Path.Combine(root, "config");
        var logDir = Path.Combine(root, "logs");
        var webView2Dir = Path.Combine(root, "webview2");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(logDir);
        Directory.CreateDirectory(webView2Dir);

        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", configDir);
        Environment.SetEnvironmentVariable("EASYDICT_FIXTURE_LOG_DIR", logDir);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", webView2Dir);
        Environment.SetEnvironmentVariable("EASYDICT_DISABLE_LONGDOC_WORKER", "1");
        Environment.SetEnvironmentVariable("EASYDICT_DISABLE_LOCALAI_WORKER", "1");
        Environment.SetEnvironmentVariable("EASYDICT_DISABLE_OCR_WORKER", "1");

        if (!string.IsNullOrWhiteSpace(options.ConfigPath))
        {
            try
            {
                var configFullPath = Path.GetFullPath(
                    Environment.ExpandEnvironmentVariables(options.ConfigPath));
                if (!File.Exists(configFullPath))
                {
                    error = $"[Easydict Fixture] Config snapshot not found: {configFullPath}";
                    instanceMutex?.Dispose();
                    instanceMutex = null;
                    return false;
                }
                File.Copy(configFullPath, Path.Combine(configDir, "settings.json"), overwrite: true);
            }
            catch (Exception ex)
            {
                error = $"[Easydict Fixture] Could not load config snapshot: {ex.Message}";
                instanceMutex?.Dispose();
                instanceMutex = null;
                return false;
            }
        }
        return true;
    }

    private static string SanitizeFixtureSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(ch =>
            invalid.Contains(ch) || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|'
                ? '-'
                : ch).ToArray();
        var sanitized = new string(chars).Trim('.', '-', ' ');
        return sanitized.Length > 64 ? sanitized[..64] : sanitized;
    }

    [DllImport("ole32.dll")]
    private static extern uint CoWaitForMultipleObjects(
        uint dwFlags, uint dwMilliseconds, uint nHandles, IntPtr[] pHandles, out uint dwIndex);

    /// <summary>
    /// Checks whether this process was launched via easydict://ocr-translate protocol activation.
    /// Uses the Windows App SDK AppLifecycle API.
    /// </summary>
    private static bool IsOcrProtocolActivation()
    {
        // AppInstance.GetActivatedEventArgs throws when there is no activation context
        // (plain command-line launch or unpackaged). Unpackaged builds receive
        // easydict:// via argv, which Main handles directly.
        if (!EasydictConditions.IsPackaged)
            return false;

        try
        {
            return _initialActivationArguments is { } activationArgs &&
                IsOcrTranslateActivation(activationArgs);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // WinRT activation infrastructure not available.
        }
        return false;
    }

    private static AppActivationArguments? TryGetInitialActivationArguments()
    {
        try
        {
            return AppInstance.GetCurrent().GetActivatedEventArgs();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return null;
        }
        catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
        {
            Console.Error.WriteLine($"[Easydict] Initial activation lookup failed: {ex.Message}");
            return null;
        }
    }

    internal static bool IsStartupLaunch(
        string? launchArguments,
        Windows.ApplicationModel.Activation.ActivationKind? activationKind) =>
        launchArguments?.Contains(
            StartupService.StartupArgument,
            StringComparison.OrdinalIgnoreCase) == true ||
        activationKind == Windows.ApplicationModel.Activation.ActivationKind.StartupTask;

    internal static bool IsStartupLaunch(string? launchArguments) =>
        IsStartupLaunch(
            launchArguments,
            _initialActivationArguments?.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launchArgs
                ? launchArgs.Kind
                : null);

    internal static bool IsOcrTranslateActivation(AppActivationArguments activationArgs)
    {
        if (activationArgs.Kind == ExtendedActivationKind.Protocol &&
            activationArgs.Data is Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs protocolArgs)
        {
            return IsOcrTranslateUri(protocolArgs.Uri);
        }

        if (activationArgs.Kind == ExtendedActivationKind.Launch &&
            activationArgs.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launchArgs)
        {
            return IsOcrTranslateCommandLine(launchArgs.Arguments);
        }

        return false;
    }

    private static bool IsOcrTranslateCommandLine(IEnumerable<string> args) =>
        args.Any(arg =>
            string.Equals(arg, "--ocr-translate", StringComparison.OrdinalIgnoreCase) ||
            arg.StartsWith("easydict://ocr-translate", StringComparison.OrdinalIgnoreCase));

    private static bool IsOcrTranslateCommandLine(string? arguments) =>
        !string.IsNullOrWhiteSpace(arguments) &&
        (arguments.Contains("--ocr-translate", StringComparison.OrdinalIgnoreCase) ||
            arguments.Contains("easydict://ocr-translate", StringComparison.OrdinalIgnoreCase));

    private static bool IsOcrTranslateUri(Uri uri) =>
        string.Equals(uri.Host, "ocr-translate", StringComparison.OrdinalIgnoreCase);
}
