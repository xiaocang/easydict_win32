using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Microsoft.Web.WebView2.Core;
using Microsoft.UI.Xaml.Controls;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services.ScreenCapture;
using System.Runtime.InteropServices;

namespace Easydict.WinUI.Fixtures;

public static class FixtureAutomationBridge
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT rect);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint hWnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(nint hWnd, nint hdcBlt, uint nFlags);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleBitmap(nint hdc, int width, int height);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(nint hObject);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(nint hdc, nint hbmp, uint uStartScan, uint cScanLines, byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);
    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hdc);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
            return match;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var result = FindDescendant<T>(child);
            if (result is not null)
                return result;
        }
        return null;
    }

    public static async Task WaitForRenderIdleAsync(int frames = 2)
    {
        for (var i = 0; i < frames; i++)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<object>? handler = null;
            handler = (_, _) =>
            {
                CompositionTarget.Rendering -= handler;
                completion.TrySetResult();
            };
            CompositionTarget.Rendering += handler;
            await completion.Task;
        }
    }

    public static async Task DumpElementPngAsync(UIElement target, string outputPath)
    {
        await WaitForRenderIdleAsync();

        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(target);
        var pixels = await bitmap.GetPixelsAsync();

        var fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using var fileStream = File.Create(fullPath);
        using var stream = fileStream.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth,
            (uint)bitmap.PixelHeight,
            96,
            96,
            pixels.ToArray());
        await encoder.FlushAsync();
    }

    /// <summary>
    /// Captures the composited desktop rectangle for a window, rather than WinUI's
    /// RenderTargetBitmap. This includes WebView2 and flyout/popup windows that
    /// RenderTargetBitmap cannot compose.
    /// </summary>
    public static async Task DumpWindowPngAsync(nint windowHandle, string outputPath)
    {
        await WaitForRenderIdleAsync();
        if (!GetWindowRect(windowHandle, out var rect))
        {
            throw new InvalidOperationException("Could not read the fixture window rectangle.");
        }

        var width = Math.Max(1, rect.right - rect.left);
        var height = Math.Max(1, rect.bottom - rect.top);
        var screenDc = GetDC(nint.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, width, height);
        if (screenDc == nint.Zero || memDc == nint.Zero || bitmap == nint.Zero)
        {
            throw new InvalidOperationException("Could not create fixture window capture surfaces.");
        }

        nint previous = nint.Zero;
        try
        {
            previous = SelectObject(memDc, bitmap);
            // PW_RENDERFULLCONTENT asks the compositor for off-screen WinUI/WebView2
            // content. PrintWindow reads this window only, never another overlapping app.
            if (!PrintWindow(windowHandle, memDc, 2))
            {
                throw new InvalidOperationException("PrintWindow failed for the fixture window.");
            }

            if (previous != nint.Zero)
            {
                SelectObject(memDc, previous);
                previous = nint.Zero;
            }

            var pixels = new byte[width * height * 4];
            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            var copiedLines = GetDIBits(memDc, bitmap, 0, (uint)height, pixels, ref info, 0);
            if (copiedLines != height)
            {
                throw new InvalidOperationException(
                    $"Could not copy all fixture window pixels: copied {copiedLines} of {height} rows.");
            }

            var fullPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            using var fileStream = File.Create(fullPath);
            using var stream = fileStream.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                (uint)width,
                (uint)height,
                96,
                96,
                pixels);
            await encoder.FlushAsync();
        }
        finally
        {
            if (previous != nint.Zero)
                SelectObject(memDc, previous);
            DeleteObject(bitmap);
            DeleteDC(memDc);
            ReleaseDC(nint.Zero, screenDc);
        }
    }

    public static async Task DumpStateJsonAsync(IReadOnlyDictionary<string, object?> state, string outputPath)
    {
        var fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(fullPath, json);
    }
}
