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

    /// <summary>
    /// Uses the Windows native snipping experience, then waits for its bitmap to
    /// arrive on the clipboard and converts it to the OCR pipeline's BGRA buffer.
    /// </summary>
    public async Task<ScreenCaptureResult?> CaptureRegionWithWindowsSnippingAsync(
        CancellationToken cancellationToken = default)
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

        // The snipping overlay is asynchronous: the clipboard changes only after
        // the user finishes selecting. Poll with a bounded lifetime.
        for (var attempt = 0; attempt < 600; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(100, cancellationToken);
            if (GetClipboardSequenceNumber() == before)
            {
                continue;
            }

            try
            {
                var content = Clipboard.GetContent();
                if (!content.Contains(StandardDataFormats.Bitmap))
                {
                    continue;
                }

                var bitmapRef = await content.GetBitmapAsync();
                using var stream = await bitmapRef.OpenReadAsync();
                var decoder = await BitmapDecoder.CreateAsync(stream);
                using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                var width = softwareBitmap.PixelWidth;
                var height = softwareBitmap.PixelHeight;
                if (width <= 0 || height <= 0)
                {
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
                Debug.WriteLine($"[ScreenCapture] Native snipping clipboard read failed: {ex.Message}");
            }
        }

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
