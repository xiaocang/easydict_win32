using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;

namespace Easydict.WinUI.Services;

/// <summary>
/// Service to get selected text from any application using UI Automation API.
/// This avoids sending Ctrl+C which can trigger SIGINT in terminal applications.
/// </summary>
public static class TextSelectionService
{
    // PInvoke declarations
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    // INPUT struct must be 40 bytes on 64-bit Windows.
    // Internal visibility lets pure sequence tests inspect generated key events.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public InputUnion U;
    }

    // Union must be 32 bytes (size of MOUSEINPUT, the largest member).
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [Flags]
    internal enum HeldModifierKeys
    {
        None = 0,
        LeftControl = 1 << 0,
        RightControl = 1 << 1,
        LeftAlt = 1 << 2,
        RightAlt = 1 << 3,
        LeftShift = 1 << 4,
        RightShift = 1 << 5,
        LeftWin = 1 << 6,
        RightWin = 1 << 7,
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_C = 0x43;
    private const ushort VK_LSHIFT = 0xA0;
    private const ushort VK_RSHIFT = 0xA1;
    private const ushort VK_LCONTROL = 0xA2;
    private const ushort VK_RCONTROL = 0xA3;
    private const ushort VK_LMENU = 0xA4;
    private const ushort VK_RMENU = 0xA5;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_RWIN = 0x5C;

    // Known Electron app process names
    private static readonly HashSet<string> ElectronProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "code - insiders",  // VSCode
        "slack", "discord", "teams",
        "notion", "obsidian", "postman",
        "figma", "spotify", "whatsapp",
        "signal", "telegram desktop",
    };

    // Known terminal app process names - Ctrl+C sends SIGINT in these apps
    private static readonly HashSet<string> TerminalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal", "cmd", "powershell", "pwsh",  // Windows built-in
        "conhost",  // Console Host
        "mintty",  // Git Bash, Cygwin, MSYS2
        "alacritty", "wezterm", "hyper", "terminus",  // Third-party terminals
        "wsl", "wslhost",  // WSL
        // SSH clients & terminal multiplexers (GH issue #116)
        "mobaxterm", "mobaxterm_personal",  // MobaXterm
        "putty", "kitty", "solar_putty",  // PuTTY & forks
        "xshell", "xshell_rc",  // Xshell (NetSarang)
        "securecrt",  // SecureCRT (VanDyke)
        "tabby",  // Tabby Terminal
        "conemu", "conemu64", "cmder",  // ConEmu / Cmder
        "fluentterminal",  // Fluent Terminal
        "termius",  // Termius
        "bitvise", "bvssh",  // Bitvise SSH Client
        "mremoteng",  // mRemoteNG
        "rlogin",  // Rlogin
        "poderosa",  // Poderosa Terminal
        "teraterm", "ttermpro",  // Tera Term
        "smartty",  // SmarTTY
        "f_secure_ssh_client",  // F-Secure SSH
    };
    private static readonly Regex TrailingVersionSuffixRegex = new(
        @"(?:[._\-\s]+v?\d+(?:\.\d+)*)+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex TrailingNumericSuffixRegex = new(
        @"(?<=\D)\d+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Lazy<UIA3Automation> _automation = new(static () => new UIA3Automation());
    private static int _activeCaptureCount;
    /// <summary>True while Ctrl+C/clipboard restoration belongs to selection capture.</summary>
    internal static bool IsCapturingSelection => Volatile.Read(ref _activeCaptureCount) > 0;
    internal static event Action? SelectionCaptureCompleted;
    private static readonly SemaphoreSlim _automationSemaphore = new(1, 1);
#if WINUI_TEST
    internal static int TestCaptureDelayMs { get; set; }
#endif
    internal const int UiaSemaphoreTimeoutMs = 200;
    internal const int UiaExecutionTimeoutMs = 800;

    /// <summary>
    /// The process-wide UIA client, shared with hover word lookup so both features issue
    /// UIA calls through the same object.
    /// </summary>
    internal static UIA3Automation Automation => _automation.Value;

    /// <summary>
    /// Single-flight gate for UIA calls (Chromium providers can hang; callers race the call
    /// against <see cref="UiaExecutionTimeoutMs"/> and must never run two UIA calls at once).
    /// </summary>
    internal static SemaphoreSlim AutomationSemaphore => _automationSemaphore;
    private const int DispatcherOperationTimeoutMs = 500;

    // Adaptive per-process suppression: after repeated non-text clipboard payloads
    // (e.g. PotPlayer's Ctrl+C copies the current frame as CF_BITMAP), skip the
    // clipboard fallback entirely for a window so drags/double-clicks don't waste
    // 600 ms and steal focus from the playback window each time.
    internal enum ClipWaitResult
    {
        Timeout,
        Success,
        NonTextPayload,
    }

    private sealed class ProcessSelectionStats
    {
        public int ConsecutiveNonTextFailures;
        public long SuppressedUntilTicks;
    }

    private static readonly ConcurrentDictionary<string, ProcessSelectionStats> _processStats =
        new(StringComparer.OrdinalIgnoreCase);

    private const int NonTextFailureThreshold = 2;
    private const int SuppressionWindowMs = 5 * 60 * 1000;

    /// <summary>
    /// Runs a synchronous function on the dispatcher thread and awaits the result.
    /// Unlike TryEnqueue + Task.Delay, this guarantees the work completes before continuing.
    /// </summary>
    private static Task<T?> RunOnDispatcherAsync<T>(
        DispatcherQueue dispatcher,
        Func<T?> func,
        CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
        {
            try { tcs.TrySetResult(func()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("Failed to enqueue on dispatcher"));
        }
        return WaitForDispatcherOperationAsync(tcs.Task, cancellationToken);
    }

    /// <summary>
    /// Runs an async function on the dispatcher thread and awaits the result.
    /// This avoids blocking the UI thread with .GetAwaiter().GetResult() when
    /// calling WinRT async APIs (e.g., Clipboard.GetTextAsync) on the dispatcher.
    /// </summary>
    private static Task<T?> RunOnDispatcherAsync<T>(
        DispatcherQueue dispatcher,
        Func<Task<T?>> asyncFunc,
        CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try { tcs.TrySetResult(await asyncFunc()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }))
        {
            tcs.TrySetException(new InvalidOperationException("Failed to enqueue on dispatcher"));
        }
        return WaitForDispatcherOperationAsync(tcs.Task, cancellationToken);
    }

    /// <summary>
    /// Runs an action on the dispatcher thread and awaits completion.
    /// </summary>
    private static Task RunOnDispatcherAsync(
        DispatcherQueue dispatcher,
        Action action,
        CancellationToken cancellationToken = default)
        => SelectionCaptureSession.RunDispatchedAsync(
            callback => dispatcher.TryEnqueue(() => callback()), action,
            cancellationToken, DispatcherOperationTimeoutMs);

    private static async Task<T?> WaitForDispatcherOperationAsync<T>(
        Task<T?> task,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(DispatcherOperationTimeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token);

        try
        {
            return await task.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Dispatcher operation timed out.");
        }
    }

    /// <summary>
    /// Gets the currently selected text using UI Automation API.
    /// Strategy by app type:
    /// - Electron apps: Clipboard first (UIA doesn't support TextPattern)
    /// - Terminal apps: UIA only (never send Ctrl+C; skip clipboard fallback)
    /// - Modern UI apps: UIA first, clipboard fallback with ClipWait
    /// - Regular desktop apps: UIA first, clipboard fallback with ClipWait
    /// Clipboard fallback uses ClipWait (30ms polling + 450ms timeout) for reliability.
    /// Returns null if no text is selected or if all methods fail.
    /// </summary>
    public static async Task<string?> GetSelectedTextAsync(CancellationToken cancellationToken = default)
    {
        try { return await GetSelectedTextAsync(GetForegroundWindow(), cancellationToken); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Existing callers treat a lost selection source like an empty selection.
            return null;
        }
    }

    internal static Task<string?> GetSelectedTextAsync(nint sourceWindow, CancellationToken cancellationToken)
        => CaptureAsync(sourceWindow, cancellationToken, automaticMouse: false);

    internal static Task<string?> GetSelectedTextForMouseAsync(nint sourceWindow, CancellationToken cancellationToken, Func<bool> sourceStillValid)
        => CaptureAsync(sourceWindow, cancellationToken, automaticMouse: true, sourceStillValid);

    private static Task<string?> CaptureAsync(nint sourceWindow, CancellationToken cancellationToken, bool automaticMouse, Func<bool>? sourceStillValid = null)
    {
        var session = new SelectionCaptureSession(sourceWindow, GetForegroundWindow, cancellationToken, sourceStillValid);
        return SelectionCaptureGate.Shared.RunAsync(async () =>
        {
            Interlocked.Increment(ref _activeCaptureCount);
            try
            {
            session.ThrowIfInvalid();
#if WINUI_TEST
            // Deterministic desktop coverage of a slow source; absent from production builds.
            if (TestCaptureDelayMs is > 0 and <= 10000)
            {
                await Task.Delay(TestCaptureDelayMs, cancellationToken);
                session.ThrowIfInvalid();
            }
#endif
            var text = await GetSelectedTextCoreAsync(session, automaticMouse);
            session.ThrowIfInvalid();
            return text;
            }
            finally
            {
                Interlocked.Decrement(ref _activeCaptureCount);
                SelectionCaptureCompleted?.Invoke();
            }
        }, cancellationToken);
    }

    private static async Task<string?> GetSelectedTextCoreAsync(SelectionCaptureSession session, bool automaticMouse)
    {
        var cancellationToken = session.CancellationToken;
        // Identify the foreground process once to avoid redundant P/Invoke + Process.GetProcessById
        // calls. Previously, GetForegroundWindow was called 3+ times and Process.GetProcessById
        // 2-3 times per selection, each allocating process handles.
        string? processName = null;
        uint processId = 0;
        try
        {
            var hWnd = session.SourceWindow;
            if (hWnd != IntPtr.Zero && GetWindowThreadProcessId(hWnd, out processId) != 0)
            {
                using var process = Process.GetProcessById((int)processId);
                processName = process.ProcessName;
                Debug.WriteLine($"[TextSelectionService] Target app: {processName}");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TextSelectionService] Failed to get process name: {ex.Message}");
        }

        var isElectron = IsElectronApp(processName);
        var isTerminal = IsTerminalApp(processName);
        var normalizedProcessName = NormalizeProcessName(processName);
        Debug.WriteLine($"[TextSelectionService] App classification: raw='{processName}', normalized='{normalizedProcessName}', electron={isElectron}, terminal={isTerminal}");

        if (processId == Environment.ProcessId)
        {
            Debug.WriteLine("[TextSelectionService] Foreground target belongs to Easydict itself, skipping selection capture");
            return string.Empty;
        }

        if (IsProcessSuppressed(normalizedProcessName, isElectron, isTerminal))
        {
            Debug.WriteLine($"[TextSelectionService] Suppressed: '{processName}' previously produced non-text clipboard payloads; skipping UIA + clipboard");
            return null;
        }

        // Track if we already tried clipboard for Electron to avoid double Ctrl+C
        bool clipboardAlreadyAttempted = false;
        ClipWaitResult? capturedClipOutcome = null;

        // For Electron apps, use clipboard method first since UIA doesn't work reliably
        if (isElectron && !automaticMouse)
        {
            Debug.WriteLine("[TextSelectionService] Detected Electron app, using clipboard method");
            clipboardAlreadyAttempted = true;
            var (clipboardText, electronOutcome) = await GetSelectedTextViaClipboardAsync(session, isElectron);
            capturedClipOutcome = electronOutcome;
            if (!string.IsNullOrWhiteSpace(clipboardText))
            {
                Debug.WriteLine($"[TextSelectionService] Got {clipboardText.Length} chars via clipboard");
                RecordOutcome(normalizedProcessName, ClipWaitResult.Success);
                return clipboardText;
            }
        }

        // Use UIA for non-Electron apps (or as fallback if clipboard failed for Electron)
        // Use SemaphoreSlim + timeout to prevent UIA from hanging indefinitely on Chromium apps
        var uiaSelection = UiaSelectionResult.Unavailable;
        var uiaStarted = Stopwatch.GetTimestamp();
        var uiaOutcome = "unavailable";
        bool semaphoreAcquired = false;
        try
        {
            semaphoreAcquired = await _automationSemaphore.WaitAsync(UiaSemaphoreTimeoutMs, cancellationToken);
            if (!semaphoreAcquired)
            {
                uiaOutcome = "busy";
                Debug.WriteLine("[TextSelectionService] UIA busy, skipping to clipboard fallback");
            }
            else
            {
                try
                {
                    session.ThrowIfInvalid();
                    var uiaTask = Task.Run(() => GetSelectedTextViaUIA(session), cancellationToken);
                    _ = uiaTask.ContinueWith(task =>
                    {
                        _ = task.Exception; // Observe failures after the caller times out.
                        _automationSemaphore.Release();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    semaphoreAcquired = false;
                    if (await Task.WhenAny(uiaTask, Task.Delay(UiaExecutionTimeoutMs, cancellationToken)) == uiaTask)
                    {
                        uiaSelection = await uiaTask;
                        uiaOutcome = uiaSelection.IsConfirmedEmpty ? "empty"
                            : uiaSelection.Text != null ? "selected" : "unavailable";
                        if (!string.IsNullOrWhiteSpace(uiaSelection.Text))
                            Debug.WriteLine($"[TextSelectionService] Got {uiaSelection.Text.Length} chars via UIA");
                    }
                    else
                    {
                        uiaOutcome = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout";
                        Debug.WriteLine("[TextSelectionService] UIA timed out, skipping to clipboard fallback");
                    }
                }
                catch (OperationCanceledException)
                {
                    uiaOutcome = "cancelled";
                    throw;
                }
                catch (Exception ex)
                {
                    uiaOutcome = "failed";
                    Debug.WriteLine($"[TextSelectionService] UIA failed: {ex.Message}");
                }
            }
        }
        finally
        {
            if (semaphoreAcquired) _automationSemaphore.Release();
            if (!automaticMouse)
                CrashDiagnostics.Log($"[TextSelectionService] stage=UIA elapsedMs={Stopwatch.GetElapsedTime(uiaStarted).TotalMilliseconds:F1} outcome={uiaOutcome}");
        }

        // UIA may finish after cancellation or return no text for a stale source.
        // Observe cancellation here before accepting its result or sending Ctrl+C.
        session.ThrowIfInvalid();

        if (!string.IsNullOrWhiteSpace(uiaSelection.Text))
        {
            // UIA recovered the selection; rehabilitate any prior suppression.
            RecordOutcome(normalizedProcessName, ClipWaitResult.Success);
            return uiaSelection.Text;
        }

        // Unavailable UIA providers still need clipboard fallback (Ctrl+C).
        // A confirmed empty selection is resolved without clipboard work below.
        // BUT: Do NOT use clipboard method for terminal apps (Ctrl+C = SIGINT)
        // AND: Skip if we already tried clipboard for Electron (avoid double Ctrl+C in one call)
        if (isTerminal)
        {
            Debug.WriteLine("[TextSelectionService] Terminal app detected, skipping clipboard fallback to avoid SIGINT");
            return null;
        }

        if (automaticMouse && !CanUseAutomaticClipboard(processName))
            return null;

        if (clipboardAlreadyAttempted)
        {
            Debug.WriteLine("[TextSelectionService] Clipboard already attempted, skipping fallback to avoid double Ctrl+C");
            if (capturedClipOutcome.HasValue)
            {
                RecordOutcome(normalizedProcessName, capturedClipOutcome.Value);
            }
            return null;
        }

        return await session.ResolveAsync(uiaSelection, async () =>
        {
            Debug.WriteLine("[TextSelectionService] UIA returned no text, falling back to clipboard method");
            var (fallbackText, fallbackOutcome) = await GetSelectedTextViaClipboardAsync(session, automaticMouse && isElectron, automaticMouse ? processName : null, processId);
            if (!string.IsNullOrWhiteSpace(fallbackText))
            {
                Debug.WriteLine($"[TextSelectionService] Got {fallbackText.Length} chars via clipboard fallback");
                RecordOutcome(normalizedProcessName, ClipWaitResult.Success);
                return fallbackText;
            }

            RecordOutcome(normalizedProcessName, fallbackOutcome);
            return null;
        });
    }

    private static UiaSelectionResult GetSelectedTextViaUIA(SelectionCaptureSession session)
    {
        try
        {
            var focused = session.ReadIfValid(() => _automation.Value.FocusedElement());
            if (focused == null)
            {
                Debug.WriteLine("[TextSelectionService] No focused element");
                return UiaSelectionResult.Unavailable;
            }

            // Try to get text pattern from focused element
            return session.ReadIfValid(() => GetSelectionFromElement(focused))
                ?? UiaSelectionResult.Unavailable;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TextSelectionService] GetFocusedElement failed: {ex.Message}");
            return UiaSelectionResult.Unavailable;
        }
    }

    private static UiaSelectionResult GetSelectionFromElement(AutomationElement element)
    {
        return UiaSelectionResult.ReadProviders(new Func<UiaSelectionResult?>[]
        {
            () =>
            {
                if (!element.Patterns.Text.IsSupported) return null;
                var ranges = element.Patterns.Text.Pattern.GetSelection();
                return UiaSelectionResult.FromRanges(ranges?.Select(range => range.GetText(-1)));
            },
            () =>
            {
                if (!element.Patterns.Text2.IsSupported) return null;
                var ranges = element.Patterns.Text2.Pattern.GetSelection();
                return UiaSelectionResult.FromRanges(ranges?.Select(range => range.GetText(-1)));
            }
        }, ex => Debug.WriteLine($"[TextSelectionService] UIA text pattern failed: {ex.GetType().Name}"));
    }

    /// <summary>
    /// Checks if the given process name belongs to an Electron app.
    /// </summary>
    private static bool IsElectronApp(string? processName)
        => processName != null && ElectronProcessNames.Contains(processName);

    /// <summary>
    /// Checks if the given process name belongs to a terminal app.
    /// Ctrl+C sends SIGINT in terminal apps, so we should not use clipboard method.
    /// Supports versioned executable names such as MobaXterm_Personal_26.2.exe.
    /// </summary>
    private static bool IsTerminalApp(string? processName)
        => IsTerminalProcessName(processName);

    internal static bool IsTerminalProcessName(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        return !string.IsNullOrEmpty(normalized) && TerminalProcessNames.Contains(normalized);
    }

    internal static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        var normalized = processName.Trim().ToLowerInvariant()
            .Replace('-', '_')
            .Replace(' ', '_');

        normalized = TrailingVersionSuffixRegex.Replace(normalized, "");
        normalized = TrailingNumericSuffixRegex.Replace(normalized, "");

        return normalized.Trim('_', '.');
    }

    // Code hosts an integrated terminal in the same process, so opt-in alone is
    // insufficient to distinguish an editor from a terminal receiving Ctrl+C.
    internal static bool CanUseAutomaticClipboard(string? processName)
        => CanUseAutomaticClipboard(processName, SettingsService.Instance);

    internal static bool CanUseAutomaticClipboard(string? processName, SettingsService settings)
    {
        return !string.IsNullOrWhiteSpace(processName)
            && !IsTerminalProcessName(processName)
            && !string.Equals(processName, "code", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(processName, "code - insiders", StringComparison.OrdinalIgnoreCase)
            && !settings.IsMouseSelectionExcluded(processName)
            && settings.IsMouseCopyAllowed(processName);
    }

    /// <summary>Copy the selection and restore the clipboard after the bounded wait.</summary>
    private static async Task<(string? text, ClipWaitResult outcome)> GetSelectedTextViaClipboardAsync(
        SelectionCaptureSession session, bool isElectronApp = false, string? mouseProcessName = null, uint sourceProcessId = 0)
    {
        const int pollIntervalMs = 30;
        var timeoutMs = isElectronApp ? 1200 : 450;
        var cancellationToken = session.CancellationToken;
        session.ThrowIfInvalid();
        var clipboardStarted = Stopwatch.GetTimestamp();
        var clipboardOutcome = "unavailable";

        try
        {
            var dispatcherQueue = App.MainWindow?.DispatcherQueue;
            if (dispatcherQueue == null) return (null, ClipWaitResult.Timeout);
            var snapshot = await RunOnDispatcherAsync<ClipboardProbe?>(dispatcherQueue, async () =>
            {
                session.ThrowIfInvalid();
                var content = Clipboard.GetContent();
                var hasText = content.Contains(StandardDataFormats.Text);
                var text = hasText ? await content.GetTextAsync() : null;
                return new ClipboardProbe(hasText, text, content.AvailableFormats?.Count ?? 0);
            }, cancellationToken);
            if (snapshot == null) return (null, ClipWaitResult.Timeout);

            var baselineSequence = GetClipboardSequenceNumber();
            var ctrlCSent = false;
            uint? capturedClipboardSequence = null;
            string? selectedText = null;
            var outcome = await SelectionCaptureSession.WithCleanupAsync(async () =>
            {
                await WaitForModifierKeysReleasedAsync(cancellationToken);
                // The source is already foreground. Attaching input queues here can move
                // keyboard focus into the now-visible Easydict window and lose the selection.
                await RunOnDispatcherAsync(dispatcherQueue, () =>
                {
                    session.ThrowIfInvalid();
                    if (mouseProcessName != null &&
                        (!CanUseAutomaticClipboard(mouseProcessName) ||
                         GetWindowThreadProcessId(session.SourceWindow, out var currentProcessId) == 0 ||
                         currentProcessId != sourceProcessId))
                        throw new OperationCanceledException("Automatic copy is no longer allowed");
                    ctrlCSent = true;
                    SendCtrlC();
                }, cancellationToken);
                // Ctrl+C may be processed asynchronously by the source. Even after
                // dismissal, wait for its bounded outcome before restoring and letting
                // another capture use the clipboard; otherwise a late copy can leak.
                var waitResult = await WaitForClipboardTextAsync(
                    dispatcherQueue, timeoutMs, pollIntervalMs, baselineSequence);
                capturedClipboardSequence = waitResult.Sequence;
                selectedText = waitResult.Text;
                return waitResult.Outcome;
            }, async () =>
            {
                if (!ctrlCSent) return;
                // Cleanup must finish even if capture was cancelled by typing/hiding. Only
                // restore while the sequence returned with the captured Ctrl+C text is current.
                if (capturedClipboardSequence is not { } copiedSequence ||
                    GetClipboardSequenceNumber() != copiedSequence)
                {
                    return;
                }

                var clipboardChanged = copiedSequence != baselineSequence;
                var (restoreAction, textToRestore) = ResolveClipboardRestore(
                    snapshot.Text, snapshot.AvailableFormatCount == 0, clipboardChanged, selectedText);
                switch (restoreAction)
                {
                    case ClipboardRestoreAction.RestoreText:
                        await RunClipboardWriteWithRetryAsync(dispatcherQueue, copiedSequence, () =>
                        {
                            var dataPackage = new DataPackage();
                            dataPackage.SetText(textToRestore!);
                            Clipboard.SetContent(dataPackage);
                        }, "Clipboard restore");
                        break;
                    case ClipboardRestoreAction.ClearToEmpty:
                        await RunClipboardWriteWithRetryAsync(
                            dispatcherQueue, copiedSequence, Clipboard.Clear, "Clipboard clear-to-empty");
                        break;
                }
            });

            clipboardOutcome = outcome.ToString();
            session.ThrowIfInvalid();
            return outcome == ClipWaitResult.Success && !string.IsNullOrWhiteSpace(selectedText)
                ? (selectedText, ClipWaitResult.Success)
                : (null, outcome);
        }
        catch (OperationCanceledException)
        {
            clipboardOutcome = "cancelled";
            throw;
        }
        catch (Exception ex)
        {
            clipboardOutcome = "failed";
            Debug.WriteLine($"[TextSelectionService] Clipboard capture failed: {ex.GetType().Name}");
            return (null, ClipWaitResult.Timeout);
        }
        finally
        {
            if (mouseProcessName == null)
                CrashDiagnostics.Log($"[TextSelectionService] stage=clipboard elapsedMs={Stopwatch.GetElapsedTime(clipboardStarted).TotalMilliseconds:F1} outcome={clipboardOutcome}");
        }
    }

    /// <summary>
    /// How the clipboard should be restored after a Ctrl+C selection capture.
    /// </summary>
    internal enum ClipboardRestoreAction
    {
        /// <summary>Leave the clipboard as-is (e.g. a non-text payload we can't restore).</summary>
        None,
        /// <summary>Write the saved original text back to the clipboard.</summary>
        RestoreText,
        /// <summary>Clear the clipboard back to its original empty state.</summary>
        ClearToEmpty,
    }

    /// <summary>
    /// Decides how the clipboard should be restored after a Ctrl+C selection capture,
    /// given the original clipboard state, whether Ctrl+C actually changed the clipboard
    /// (<paramref name="clipboardChanged"/>, observed via the clipboard sequence number),
    /// and the text Ctrl+C placed on the clipboard (<paramref name="copiedText"/>).
    /// <list type="bullet">
    /// <item>Clipboard unchanged (e.g. an empty cell that copied nothing) → do nothing;
    /// the original is still intact.</item>
    /// <item>Original had text, but Ctrl+C produced the identical text → do nothing.
    /// Re-writing a plain-text <c>DataPackage</c> would needlessly strip any richer
    /// formats (HTML/RTF) that accompany the same text now on the clipboard.</item>
    /// <item>Original had text that differs from what was copied → restore it.</item>
    /// <item>Original was genuinely empty (zero formats) → clear back to empty.</item>
    /// <item>Original had a non-text payload (e.g. an image/RTF) → leave the clipboard as
    /// is. We only captured the text form of the original, so we cannot faithfully
    /// restore the payload; clearing it would still lose data and re-introduce the
    /// corruption reported in issue #168. This is a known limitation of clipboard-based
    /// selection capture: a non-text payload present at capture time is overwritten by
    /// Ctrl+C and cannot be recovered here.</item>
    /// </list>
    /// </summary>
    internal static (ClipboardRestoreAction Action, string? Text) ResolveClipboardRestore(
        string? originalText, bool originalWasEmpty, bool clipboardChanged, string? copiedText)
    {
        if (!clipboardChanged)
        {
            return (ClipboardRestoreAction.None, null);
        }

        if (originalText != null)
        {
            // Identical text already on the clipboard — skip the restore so we don't
            // strip richer formats by overwriting with a plain-text package.
            return originalText == copiedText
                ? (ClipboardRestoreAction.None, null)
                : (ClipboardRestoreAction.RestoreText, originalText);
        }

        if (originalWasEmpty)
        {
            return (ClipboardRestoreAction.ClearToEmpty, null);
        }

        return (ClipboardRestoreAction.None, null);
    }

    /// <summary>
    /// Runs a clipboard write (set or clear) on the UI thread, retrying a few times to
    /// ride out transient locks held by other apps (e.g. Office holding the clipboard
    /// open). Best-effort: never throws.
    /// </summary>
    private static async Task<uint?> RunClipboardWriteWithRetryAsync(
        DispatcherQueue dispatcherQueue, uint expectedSequence, Action clipboardOp, string opName)
    {
        const int maxAttempts = 3;
        const int retryDelayMs = 50;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var write = await RunOnDispatcherAsync<ClipboardWriteAttempt>(dispatcherQueue, () =>
                {
                    var didWrite = TryWriteClipboardIfSequenceUnchanged(
                        expectedSequence, GetClipboardSequenceNumber, clipboardOp, GetClipboardSequenceNumber,
                        out var resultingSequence);
                    return new ClipboardWriteAttempt(didWrite, resultingSequence);
                });
                if (write is null || !write.SequenceMatched) return null;
                return write.Sequence;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TextSelectionService] {opName} attempt {attempt}/{maxAttempts} failed: {ex.Message}");
            }

            if (attempt < maxAttempts)
            {
                await Task.Delay(retryDelayMs);
            }
        }

        Debug.WriteLine($"[TextSelectionService] {opName} gave up after retries");
        return null;
    }

    internal static bool TryWriteClipboardIfSequenceUnchanged(
        uint expectedSequence, Func<uint> getSequence, Action writeClipboard, Func<uint> getSequenceAfterWrite,
        out uint resultingSequence)
    {
        resultingSequence = 0;
        if (getSequence() != expectedSequence) return false;

        writeClipboard();
        resultingSequence = getSequenceAfterWrite();
        ClipboardService.MarkAppOwnedSequence(resultingSequence);
        return true;
    }

    private sealed record ClipboardWriteAttempt(bool SequenceMatched, uint Sequence);

    /// <summary>
    /// Polls the clipboard for text availability after Ctrl+C with timeout.
    /// Uses GetClipboardSequenceNumber to efficiently detect clipboard changes.
    /// Clipboard reads are marshalled to the UI thread via dispatcherQueue to
    /// ensure WinRT Clipboard APIs are called from the correct thread.
    ///
    /// Classifies the resulting payload:
    /// - Success: clipboard contains non-empty text
    /// - NonTextPayload: clipboard changed but only contains non-text formats
    ///   (e.g. CF_BITMAP from a video player). Requires two consecutive
    ///   observations to avoid racing apps that stage text after an image.
    /// - Timeout: timeout elapsed without a conclusive payload
    /// </summary>
    private static async Task<ClipboardTextWaitResult> WaitForClipboardTextAsync(DispatcherQueue dispatcherQueue, int timeoutMs, int pollIntervalMs, uint baselineSequence, CancellationToken cancellationToken = default)
    {
        var startTime = Environment.TickCount64;
        int consecutiveNonTextTicks = 0;
        var clipboardWaitTracker = new ClipboardWaitTracker();

        while (Environment.TickCount64 - startTime < timeoutMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentSequence = GetClipboardSequenceNumber();

            // Clipboard changed from baseline - check if it has text
            if (currentSequence != baselineSequence)
            {
                if (clipboardWaitTracker.IsSupersededBy(currentSequence))
                {
                    var stableSequence = clipboardWaitTracker.StableEmptyTextSequence!.Value;
                    Debug.WriteLine($"[TextSelectionService] ClipWait: Clipboard changed again from {stableSequence} to {currentSequence}; preserving the first stable copy for guarded cleanup");
                    return new ClipboardTextWaitResult(ClipWaitResult.Timeout, null, stableSequence);
                }

                Debug.WriteLine($"[TextSelectionService] ClipWait: Sequence changed from {baselineSequence} to {currentSequence}");
                try
                {
                    var probeResult = await RunOnDispatcherAsync<ClipboardProbeResult?>(dispatcherQueue, async () =>
                    {
                        var content = Clipboard.GetContent();
                        var formats = content.AvailableFormats;
                        var hasText = content.Contains(StandardDataFormats.Text);
                        string? text = null;
                        if (hasText)
                        {
                            text = await content.GetTextAsync();
                        }

                        var probe = new ClipboardProbe(hasText, text, formats?.Count ?? 0);
                        return new ClipboardProbeResult(probe, GetClipboardSequenceNumber());
                    }, cancellationToken);

                    if (probeResult is null)
                    {
                        // Couldn't read clipboard this tick; keep polling.
                        consecutiveNonTextTicks = 0;
                    }
                    else
                    {
                        var acceptedCapture = clipboardWaitTracker.ObserveProbe(
                            currentSequence, probeResult.ConfirmedSequence, probeResult.Probe);
                        if (acceptedCapture is not null)
                        {
                            Debug.WriteLine($"[TextSelectionService] ClipWait: Clipboard ready after {Environment.TickCount64 - startTime}ms with {acceptedCapture.Text!.Length} chars");
                            return acceptedCapture;
                        }

                        if (!probeResult.Probe.HasText && probeResult.Probe.AvailableFormatCount > 0)
                        {
                            consecutiveNonTextTicks++;
                            Debug.WriteLine($"[TextSelectionService] ClipWait: Non-text payload detected ({probeResult.Probe.AvailableFormatCount} formats, tick {consecutiveNonTextTicks}/{2})");
                            if (consecutiveNonTextTicks >= 2)
                            {
                                Debug.WriteLine($"[TextSelectionService] ClipWait: Fast-failing after {Environment.TickCount64 - startTime}ms — non-text clipboard payload confirmed");
                                return CreateNonTextPayloadWaitResult(currentSequence);
                            }
                        }
                        else
                        {
                            // Text format present but empty, or no formats at all — keep polling.
                            Debug.WriteLine("[TextSelectionService] ClipWait: Sequence changed but no usable text yet, continuing...");
                            consecutiveNonTextTicks = 0;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[TextSelectionService] ClipWait: Clipboard read failed: {ex.Message}");
                    consecutiveNonTextTicks = 0;
                    // Continue polling if clipboard access fails
                }
            }

            await Task.Delay(pollIntervalMs, cancellationToken);
        }

        Debug.WriteLine($"[TextSelectionService] ClipWait: Timed out after {timeoutMs}ms (final sequence: {GetClipboardSequenceNumber()}, baseline: {baselineSequence})");
        return new ClipboardTextWaitResult(
            ClipWaitResult.Timeout, null, clipboardWaitTracker.StableEmptyTextSequence);
    }

    internal static ClipboardTextWaitResult CreateNonTextPayloadWaitResult(uint sequence) =>
        new(ClipWaitResult.NonTextPayload, null, sequence);

    internal static ClipboardTextWaitResult? TryAcceptClipboardTextProbe(
        uint observedSequence, uint confirmedSequence, ClipboardProbe probe)
    {
        if (observedSequence != confirmedSequence || !probe.HasText || string.IsNullOrWhiteSpace(probe.Text))
            return null;

        ClipboardService.MarkAppOwnedSequence(observedSequence);
        return new ClipboardTextWaitResult(ClipWaitResult.Success, probe.Text, observedSequence);
    }

    internal sealed class ClipboardWaitTracker
    {
        public uint? StableEmptyTextSequence { get; private set; }

        public bool IsSupersededBy(uint sequence) =>
            StableEmptyTextSequence is { } stableSequence && sequence != stableSequence;

        public ClipboardTextWaitResult? ObserveProbe(
            uint observedSequence, uint confirmedSequence, ClipboardProbe probe)
        {
            var capture = TryAcceptClipboardTextProbe(observedSequence, confirmedSequence, probe);
            if (capture is null && StableEmptyTextSequence is null &&
                observedSequence == confirmedSequence && probe.HasText && string.IsNullOrWhiteSpace(probe.Text))
            {
                StableEmptyTextSequence = observedSequence;
            }

            return capture;
        }
    }

    internal sealed record ClipboardProbe(bool HasText, string? Text, int AvailableFormatCount);
    private sealed record ClipboardProbeResult(ClipboardProbe Probe, uint ConfirmedSequence);
    internal sealed record ClipboardTextWaitResult(ClipWaitResult Outcome, string? Text, uint? Sequence);

    /// <summary>
    /// Sends Ctrl+C keystrokes while preserving the physical state of every modifier side.
    /// </summary>
    private static void SendCtrlC()
    {
        Debug.WriteLine("[TextSelectionService] SendCtrlC() called");

        var inputArray = BuildCtrlCInputs(GetHeldModifierKeys());
        var inputSize = Marshal.SizeOf<INPUT>();
        uint result = SendInput((uint)inputArray.Length, inputArray, inputSize);

        Debug.WriteLine($"[TextSelectionService] SendInput sent {inputArray.Length} inputs, returned: {result}");

        if (result != inputArray.Length)
        {
            var error = Marshal.GetLastWin32Error();
            Debug.WriteLine($"[TextSelectionService] SendInput error code: {error}");
        }
    }

    private static HeldModifierKeys GetHeldModifierKeys()
    {
        var heldModifiers = HeldModifierKeys.None;

        if (GetAsyncKeyState(VK_LCONTROL) < 0) heldModifiers |= HeldModifierKeys.LeftControl;
        if (GetAsyncKeyState(VK_RCONTROL) < 0) heldModifiers |= HeldModifierKeys.RightControl;
        if (GetAsyncKeyState(VK_LMENU) < 0) heldModifiers |= HeldModifierKeys.LeftAlt;
        if (GetAsyncKeyState(VK_RMENU) < 0) heldModifiers |= HeldModifierKeys.RightAlt;
        if (GetAsyncKeyState(VK_LSHIFT) < 0) heldModifiers |= HeldModifierKeys.LeftShift;
        if (GetAsyncKeyState(VK_RSHIFT) < 0) heldModifiers |= HeldModifierKeys.RightShift;
        if (GetAsyncKeyState(VK_LWIN) < 0) heldModifiers |= HeldModifierKeys.LeftWin;
        if (GetAsyncKeyState(VK_RWIN) < 0) heldModifiers |= HeldModifierKeys.RightWin;

        return heldModifiers;
    }

    internal static async Task WaitForModifierKeysReleasedAsync(CancellationToken cancellationToken)
    {
        const int pollIntervalMs = 5;
        const int timeoutMs = 40;
        var elapsedMs = 0;
        while (GetHeldModifierKeys() != HeldModifierKeys.None && elapsedMs < timeoutMs)
        {
            await Task.Delay(pollIntervalMs, cancellationToken).ConfigureAwait(false);
            elapsedMs += pollIntervalMs;
        }
    }

    internal static INPUT[] BuildCtrlCInputs(HeldModifierKeys heldModifiers)
    {
        var inputs = new List<INPUT>(12);

        // Temporarily release only the held non-Ctrl modifiers so the target receives pure Ctrl+C.
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.LeftAlt, VK_LMENU, isKeyUp: true);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.RightAlt, VK_RMENU, isKeyUp: true);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.LeftShift, VK_LSHIFT, isKeyUp: true);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.RightShift, VK_RSHIFT, isKeyUp: true);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.LeftWin, VK_LWIN, isKeyUp: true);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.RightWin, VK_RWIN, isKeyUp: true);

        var isControlHeld = (heldModifiers &
            (HeldModifierKeys.LeftControl | HeldModifierKeys.RightControl)) != 0;
        if (!isControlHeld)
        {
            inputs.Add(CreateKeyboardInput(VK_CONTROL, isKeyUp: false));
        }

        inputs.Add(CreateKeyboardInput(VK_C, isKeyUp: false));
        inputs.Add(CreateKeyboardInput(VK_C, isKeyUp: true));

        if (!isControlHeld)
        {
            inputs.Add(CreateKeyboardInput(VK_CONTROL, isKeyUp: true));
        }

        // Restore each released side exactly; AltGr therefore restores Right Alt, not Left Alt.
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.LeftAlt, VK_LMENU, isKeyUp: false);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.RightAlt, VK_RMENU, isKeyUp: false);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.LeftShift, VK_LSHIFT, isKeyUp: false);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.RightShift, VK_RSHIFT, isKeyUp: false);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.LeftWin, VK_LWIN, isKeyUp: false);
        AddModifierInputIfHeld(inputs, heldModifiers, HeldModifierKeys.RightWin, VK_RWIN, isKeyUp: false);

        return inputs.ToArray();
    }

    private static void AddModifierInputIfHeld(
        List<INPUT> inputs,
        HeldModifierKeys heldModifiers,
        HeldModifierKeys modifier,
        ushort virtualKey,
        bool isKeyUp)
    {
        if ((heldModifiers & modifier) != 0)
        {
            inputs.Add(CreateKeyboardInput(virtualKey, isKeyUp));
        }
    }

    private static INPUT CreateKeyboardInput(ushort virtualKey, bool isKeyUp)
    {
        var flags = virtualKey is VK_RCONTROL or VK_RMENU ? KEYEVENTF_EXTENDEDKEY : 0;
        if (isKeyUp)
        {
            flags |= KEYEVENTF_KEYUP;
        }

        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = virtualKey,
                    dwFlags = flags,
                    dwExtraInfo = MouseHookService.EASYDICT_SYNTHETIC_KEY
                }
            }
        };
    }

    // ---- Adaptive suppression bookkeeping ----

    private static bool IsProcessSuppressed(string normalizedProcessName, bool isElectron, bool isTerminal)
        => IsProcessSuppressedCore(normalizedProcessName, isElectron, isTerminal, Environment.TickCount64);

    private static bool IsProcessSuppressedCore(string normalizedProcessName, bool isElectron, bool isTerminal, long nowTicks)
    {
        if (string.IsNullOrEmpty(normalizedProcessName)) return false;
        // Electron uses clipboard intentionally; terminals skip clipboard entirely.
        // Both have dedicated paths and should never be tripped by this heuristic.
        if (isElectron || isTerminal) return false;
        if (!_processStats.TryGetValue(normalizedProcessName, out var stats)) return false;
        return stats.SuppressedUntilTicks > nowTicks;
    }

    private static void RecordOutcome(string normalizedProcessName, ClipWaitResult outcome)
        => RecordOutcomeCore(normalizedProcessName, outcome, Environment.TickCount64);

    private static void RecordOutcomeCore(string normalizedProcessName, ClipWaitResult outcome, long nowTicks)
    {
        if (string.IsNullOrEmpty(normalizedProcessName)) return;
        switch (outcome)
        {
            case ClipWaitResult.Success:
                if (_processStats.TryGetValue(normalizedProcessName, out var existing))
                {
                    existing.ConsecutiveNonTextFailures = 0;
                    existing.SuppressedUntilTicks = 0;
                }
                break;
            case ClipWaitResult.NonTextPayload:
                var stats = _processStats.GetOrAdd(normalizedProcessName, _ => new ProcessSelectionStats());
                stats.ConsecutiveNonTextFailures++;
                if (stats.ConsecutiveNonTextFailures >= NonTextFailureThreshold)
                {
                    stats.SuppressedUntilTicks = nowTicks + SuppressionWindowMs;
                    Debug.WriteLine($"[TextSelectionService] Suppression engaged for '{normalizedProcessName}' for {SuppressionWindowMs / 1000}s after {stats.ConsecutiveNonTextFailures} non-text failures");
                }
                break;
            case ClipWaitResult.Timeout:
                // Leave stats unchanged — a plain timeout is weaker evidence than a confirmed non-text payload.
                break;
        }
    }

    // Test seams.
    internal static void RecordOutcomeForTest(string normalizedProcessName, ClipWaitResult outcome, long nowTicks)
        => RecordOutcomeCore(normalizedProcessName, outcome, nowTicks);

    internal static bool IsProcessSuppressedForTest(string normalizedProcessName, long nowTicks, bool isElectron = false, bool isTerminal = false)
        => IsProcessSuppressedCore(normalizedProcessName, isElectron, isTerminal, nowTicks);

    internal static void ResetSuppressionStats() => _processStats.Clear();
}
