using System.Diagnostics;
using System.Runtime.InteropServices;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services.ScreenCapture;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;

namespace Easydict.WinUI.Services;

/// <summary>
/// Orchestrates the screen capture flow: creates a Snipaste-style overlay window,
/// waits for user selection, and returns the captured region.
/// The capture runs on a dedicated STA thread so the main UI thread is never blocked.
/// Serializes captures via a semaphore: only one overlay can be open at a time;
/// waiting callers block until the foreground capture finishes or is cancelled.
/// </summary>
public sealed class ScreenCaptureService
{
    private static int _activeCaptureCount;

    private readonly SemaphoreSlim _captureSemaphore = new(1, 1);
    private readonly Func<ScreenCaptureWindow>? _captureWindowFactory;
    private ScreenCaptureWindow? _currentCaptureWindow;

    /// <summary>
    /// Gets whether an acquired screen capture is still active, including overlay teardown.
    /// OCR recognition after the overlay closes is not included.
    /// </summary>
    internal static bool IsCaptureInProgress => Volatile.Read(ref _activeCaptureCount) > 0;

    public ScreenCaptureService()
    {
    }

    internal ScreenCaptureService(Func<ScreenCaptureWindow> captureWindowFactory)
    {
        _captureWindowFactory = captureWindowFactory
            ?? throw new ArgumentNullException(nameof(captureWindowFactory));
    }

    /// <summary>
    /// Starts the screenshot capture flow. Returns the captured region,
    /// or null if the user cancels (Esc / right-click).
    /// When <paramref name="cancellationToken"/> fires, this method returns null
    /// only after the overlay and its GDI resources have been torn down. This method
    /// is safe to call from the UI thread — the capture overlay runs on a separate STA thread.
    /// </summary>
    public async Task<ScreenCaptureResult?> CaptureRegionAsync(CancellationToken cancellationToken = default)
    {
        await _captureSemaphore.WaitAsync(cancellationToken);
        Interlocked.Increment(ref _activeCaptureCount);
        try
        {
            Debug.WriteLine("[ScreenCapture] Starting capture...");

            using var captureWindow = _captureWindowFactory?.Invoke() ?? new ScreenCaptureWindow();
            Volatile.Write(ref _currentCaptureWindow, captureWindow);
            var result = await captureWindow.CaptureAsync(cancellationToken);

            if (result is not null)
            {
                Debug.WriteLine($"[ScreenCapture] Region captured: {result.PixelWidth}×{result.PixelHeight}");
            }
            else
            {
                Debug.WriteLine("[ScreenCapture] Capture cancelled by user");
            }

            return result;
        }
        finally
        {
            Volatile.Write(ref _currentCaptureWindow, null);
            Interlocked.Decrement(ref _activeCaptureCount);
            _captureSemaphore.Release();
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private const int VkEscape = 0x1B;
    private const int VkRightButton = 0x02;
    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private static int GetForegroundProcessId()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero)
        {
            return 0;
        }

        _ = GetWindowThreadProcessId(window, out var processId);
        return processId <= int.MaxValue ? (int)processId : 0;
    }

    private static string? GetProcessName(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static bool IsNativeSnippingProcess(int processId) =>
        IsNativeSnippingProcessName(GetProcessName(processId));

    private static bool IsNativeSnippingProcessName(string? processName) =>
        string.Equals(processName, "ScreenClippingHost", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(processName, "SnippingTool", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(processName, "ScreenSketch", StringComparison.OrdinalIgnoreCase);

    // Windows can surface a native snip with a system-host clipboard owner. The
    // session tracker still requires the sequence change during this snipping UI session.
    private static bool IsSystemClipboardProxyProcessName(string? processName) =>
        string.Equals(processName, "svchost", StringComparison.OrdinalIgnoreCase);

    private static int GetClipboardOwnerProcessId()
    {
        var owner = GetClipboardOwner();
        if (owner == IntPtr.Zero)
        {
            return 0;
        }

        _ = GetWindowThreadProcessId(owner, out var processId);
        return processId <= int.MaxValue ? (int)processId : 0;
    }

    /// <summary>
    /// Uses the Windows native snipping experience, then waits for its bitmap to
    /// arrive on the clipboard and converts it to the OCR pipeline's BGRA buffer.
    /// </summary>
    public Task<ScreenCaptureResult?> CaptureRegionWithWindowsSnippingAsync(
        CancellationToken cancellationToken = default)
    {
        return TrackCaptureLifecycleAsync(() => CaptureRegionWithWindowsSnippingCoreAsync(cancellationToken));
    }

    internal static async Task<T> TrackCaptureLifecycleAsync<T>(Func<Task<T>> capture)
    {
        ArgumentNullException.ThrowIfNull(capture);

        Interlocked.Increment(ref _activeCaptureCount);
        try
        {
            return await capture();
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureCount);
        }
    }

    private async Task<ScreenCaptureResult?> CaptureRegionWithWindowsSnippingCoreAsync(
        CancellationToken cancellationToken)
    {
        var before = GetClipboardSequenceNumber();
        var launched = await Launcher.LaunchUriAsync(new Uri("ms-screenclip:"));
        if (!launched)
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true });
            }
            catch
            {
                return null;
            }
        }

#if WINUI_TEST
        CrashDiagnostics.Log("[ScreenCapture] UIA native snipping started");
#endif

        // Track Esc/right-click cancellation explicitly. Also watch the foreground
        // process so dismissing the toolbar ends the session even without a key event.
        var escapeWasDown = IsKeyDown(VkEscape);
        var rightButtonWasDown = IsKeyDown(VkRightButton);
        var sessionTracker = new NativeSnippingSessionTracker();
        sessionTracker.ObserveClipboardSequence(before);
        var pollsAfterSessionClosed = 0;
#if WINUI_TEST
        var lastLoggedSnippingProcessId = 0;
        var lastLoggedClipboardSequence = before;
        var lastReadSequenceBefore = (uint?)null;
        var lastReadSequenceAfter = (uint?)null;
        var lastRejectionReason = "waiting for clipboard sequence change";

        void LogDiagnosticSnapshot(
            int foregroundProcessId,
            string? foregroundProcessName,
            uint sequence,
            string reason)
        {
            var ownerProcessId = GetClipboardOwnerProcessId();
            var ownerProcessName = GetProcessName(ownerProcessId) ?? "unknown";
            var bitmapFormats = "unavailable";
            try
            {
                bitmapFormats = string.Join(",", Clipboard.GetContent().AvailableFormats);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                bitmapFormats = $"read-error:{ex.GetType().Name}";
            }

            CrashDiagnostics.Log(
                $"[ScreenCapture] UIA capture snapshot reason={reason} foreground={foregroundProcessId}:{foregroundProcessName ?? "unknown"} " +
                $"clipboardOwner={ownerProcessId}:{ownerProcessName} sequence={sequence} baseline={before} " +
                $"bitmapFormats=[{bitmapFormats}] readSequence={lastReadSequenceBefore?.ToString() ?? "n/a"}->{lastReadSequenceAfter?.ToString() ?? "n/a"}");
        }
#endif

        // The snipping overlay is asynchronous: the clipboard changes only after
        // the user finishes selecting. Poll with a bounded lifetime.
        for (var attempt = 0; attempt < 1200; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(50, cancellationToken);
            var foregroundProcessId = GetForegroundProcessId();
            var foregroundProcessName = GetProcessName(foregroundProcessId);
            var isSnippingForeground = IsNativeSnippingProcessName(foregroundProcessName);
            sessionTracker.ObserveForegroundProcess(foregroundProcessId, isSnippingForeground);
#if WINUI_TEST
            if (isSnippingForeground && foregroundProcessId != lastLoggedSnippingProcessId)
            {
                CrashDiagnostics.Log($"[ScreenCapture] UIA snipping foreground owner={foregroundProcessId}:{foregroundProcessName}");
                lastLoggedSnippingProcessId = foregroundProcessId;
            }
#endif

            var escapeIsDown = IsKeyDown(VkEscape);
            var rightButtonIsDown = IsKeyDown(VkRightButton);
            if ((escapeIsDown && !escapeWasDown) || (rightButtonIsDown && !rightButtonWasDown))
            {
                Debug.WriteLine("[ScreenCapture] Native snipping canceled by user");
                return null;
            }
            escapeWasDown = escapeIsDown;
            rightButtonWasDown = rightButtonIsDown;

            var clipboardSequence = GetClipboardSequenceNumber();
            var sequenceChangedThisPoll = sessionTracker.ObserveClipboardSequence(
                clipboardSequence,
                isSnippingForeground);
            var sequenceChanged = clipboardSequence != before;
#if WINUI_TEST
            if (attempt % 20 == 0)
            {
                LogDiagnosticSnapshot(
                    foregroundProcessId,
                    foregroundProcessName,
                    clipboardSequence,
                    lastRejectionReason);
            }
#endif
            if (sequenceChanged)
            {
                var sequenceBeforeRead = GetClipboardSequenceNumber();
                var ownerProcessId = GetClipboardOwnerProcessId();
                var ownerProcessName = GetProcessName(ownerProcessId);
                var isSnippingClipboardOwner = IsNativeSnippingProcessName(ownerProcessName);
                var isSystemClipboardProxy = IsSystemClipboardProxyProcessName(ownerProcessName);
                sessionTracker.ObserveClipboardOwner(ownerProcessId, isSnippingClipboardOwner);
#if WINUI_TEST
                if (sequenceBeforeRead != lastLoggedClipboardSequence)
                {
                    CrashDiagnostics.Log($"[ScreenCapture] UIA clipboard owner={ownerProcessId}:{ownerProcessName ?? "unknown"} snipping={isSnippingClipboardOwner} sequence={sequenceBeforeRead}");
                    lastLoggedClipboardSequence = sequenceBeforeRead;
                }
#endif
                if (sessionTracker.ShouldCancelForClipboardChange(
                        sequenceChangedThisPoll,
                        ownerProcessId,
                        isSystemClipboardProxy))
                {
#if WINUI_TEST
                    lastRejectionReason = "cancelled: closed session followed by a new non-snipping clipboard sequence";
                    LogDiagnosticSnapshot(foregroundProcessId, foregroundProcessName, clipboardSequence, lastRejectionReason);
#endif
                    Debug.WriteLine("[ScreenCapture] Native snipping closed before clipboard image arrived");
                    return null;
                }

                if (sessionTracker.CanReadBitmapFromOwner(
                        ownerProcessId,
                        isSystemClipboardProxy,
                        sequenceBeforeRead))
                {
#if WINUI_TEST
                    lastRejectionReason = isSnippingClipboardOwner
                        ? "recognized snipping owner; checking bitmap format"
                        : "system clipboard proxy tied to a sequence change during the snipping foreground session; checking bitmap format";
#endif
                    try
                    {
                        var content = Clipboard.GetContent();
#if WINUI_TEST
                        var bitmapFormats = string.Join(",", content.AvailableFormats);
#endif
                        if (!content.Contains(StandardDataFormats.Bitmap))
                        {
#if WINUI_TEST
                            lastRejectionReason = $"rejected: clipboard formats [{bitmapFormats}] do not include Bitmap";
#endif
                            if (sessionTracker.IsClosed && ++pollsAfterSessionClosed >= 40)
                            {
#if WINUI_TEST
                                LogDiagnosticSnapshot(foregroundProcessId, foregroundProcessName, clipboardSequence, "timeout: closed session had no Bitmap format");
#endif
                                return null;
                            }

                            continue;
                        }

#if WINUI_TEST
                        lastRejectionReason = $"Bitmap format available [{bitmapFormats}]; decoding";
                        lastReadSequenceBefore = sequenceBeforeRead;
#endif
                        var bitmapRef = await content.GetBitmapAsync();
                        using var stream = await bitmapRef.OpenReadAsync();
                        var decoder = await BitmapDecoder.CreateAsync(stream);
                        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                        var width = softwareBitmap.PixelWidth;
                        var height = softwareBitmap.PixelHeight;
                        if (width <= 0 || height <= 0)
                        {
#if WINUI_TEST
                            lastRejectionReason = $"rejected: invalid bitmap dimensions {width}x{height}";
                            LogDiagnosticSnapshot(foregroundProcessId, foregroundProcessName, clipboardSequence, lastRejectionReason);
#endif
                            return null;
                        }

                        var length = checked(width * height * 4);
                        var buffer = OwnedPixelBuffer.Rent(length);
                        var writer = new DataWriter();
                        writer.WriteBytes(new byte[length]);
                        var nativeBuffer = writer.DetachBuffer();
                        softwareBitmap.CopyToBuffer(nativeBuffer);
                        using var reader = DataReader.FromBuffer(nativeBuffer);
                        var bytes = new byte[length];
                        reader.ReadBytes(bytes);
                        bytes.AsSpan().CopyTo(buffer.Memory.Span);
                        var sequenceAfterRead = GetClipboardSequenceNumber();
#if WINUI_TEST
                        lastReadSequenceAfter = sequenceAfterRead;
#endif
                        if (!sessionTracker.CanAcceptBitmap(
                                ownerProcessId,
                                sequenceBeforeRead,
                                sequenceAfterRead,
                                isSystemClipboardProxy))
                        {
                            buffer.Dispose();
#if WINUI_TEST
                            lastRejectionReason = $"rejected: clipboard sequence changed during bitmap decode {sequenceBeforeRead}->{sequenceAfterRead}";
                            LogDiagnosticSnapshot(foregroundProcessId, foregroundProcessName, sequenceAfterRead, lastRejectionReason);
                            CrashDiagnostics.Log($"[ScreenCapture] UIA bitmap discarded after clipboard changed: {sequenceBeforeRead}->{sequenceAfterRead}");
#endif
                            continue;
                        }
#if WINUI_TEST
                        lastRejectionReason = "accepted: recognized snipping owner and stable clipboard sequence";
                        CrashDiagnostics.Log($"[ScreenCapture] UIA native bitmap accepted owner={ownerProcessId}:{ownerProcessName ?? "unknown"} sequence={sequenceBeforeRead}");
#endif

                        return new ScreenCaptureResult
                        {
                            PixelBuffer = buffer,
                            PixelWidth = width,
                            PixelHeight = height,
                            ScreenRect = new OcrRect(0, 0, width, height)
                        };
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
#if WINUI_TEST
                        lastRejectionReason = $"rejected: bitmap read failed with {ex.GetType().Name}";
                        LogDiagnosticSnapshot(foregroundProcessId, foregroundProcessName, clipboardSequence, lastRejectionReason);
#endif
                        Debug.WriteLine($"[ScreenCapture] Native snipping clipboard read failed: {ex.Message}");
                    }
                }
#if WINUI_TEST
                else
                {
                    lastRejectionReason = isSystemClipboardProxy
                        ? $"rejected: system clipboard proxy {ownerProcessId}:{ownerProcessName} had no clipboard sequence change observed during the active snipping foreground session"
                        : $"rejected: clipboard owner {ownerProcessId}:{ownerProcessName ?? "unknown"} is not a recognized snipping process";
                }
#endif
            }

            if (sessionTracker.IsClosed && ++pollsAfterSessionClosed >= 40)
            {
#if WINUI_TEST
                LogDiagnosticSnapshot(foregroundProcessId, foregroundProcessName, clipboardSequence, "timeout: session closed without an acceptable snipping bitmap");
#endif
                return null;
            }
        }

#if WINUI_TEST
        var finalForegroundProcessId = GetForegroundProcessId();
        LogDiagnosticSnapshot(
            finalForegroundProcessId,
            GetProcessName(finalForegroundProcessId),
            GetClipboardSequenceNumber(),
            "timeout: native snipping poll deadline expired");
#endif
        return null;
    }

    /// <summary>
    /// Cancels the currently showing capture overlay, if any.
    /// Safe to call from any thread; does nothing when no capture is in progress.
    /// </summary>
    public void CancelCurrentCapture()
    {
        var captureWindow = Volatile.Read(ref _currentCaptureWindow);
        captureWindow?.Cancel();
    }
}
