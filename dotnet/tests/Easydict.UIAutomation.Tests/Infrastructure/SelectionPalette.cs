using System.Drawing;

namespace Easydict.UIAutomation.Tests.Infrastructure;

/// <summary>
/// Reads the selected-word highlight's colours out of a screenshot.
///
/// The highlight is not exposed through UI Automation, so the only ground truth is the rendered
/// pixel. The light palette (#E3E8FB) also appears on navigation selection, so this looks for the
/// candidate palettes by exact colour and reports which one is actually on screen rather than
/// counting pixels of a single guessed colour.
/// </summary>
public static class SelectionPalette
{
    /// <summary>Light-theme selected-word background from Themes/Colors.xaml.</summary>
    public static readonly Color LightBackground = Color.FromArgb(0xE3, 0xE8, 0xFB);

    /// <summary>Dark-theme selected-word background from Themes/Colors.xaml.</summary>
    public static readonly Color DarkBackground = Color.FromArgb(0x2E, 0x35, 0x50);

    public sealed record Snapshot(Color Background, Color Text, int BackgroundPixels, int TextPixels);

    /// <summary>
    /// Samples <paramref name="screenshotPath"/> and returns the palette whose background colour has
    /// the most pixels. Returns null when neither palette is on screen.
    /// </summary>
    public static Snapshot? Sample(string screenshotPath)
    {
        if (string.IsNullOrEmpty(screenshotPath) || !File.Exists(screenshotPath)) return null;

        using var bitmap = new Bitmap(screenshotPath);
        var lightBackground = CountExact(bitmap, LightBackground);
        var darkBackground = CountExact(bitmap, DarkBackground);
        if (lightBackground == 0 && darkBackground == 0) return null;

        var useDark = darkBackground > lightBackground;
        var background = useDark ? DarkBackground : LightBackground;
        // Text is the matching foreground of whichever background won; the two are resolved from the
        // same theme dictionary, so a mismatch here means a half-applied theme.
        var text = useDark ? Color.FromArgb(0xC9, 0xD2, 0xF5) : Color.FromArgb(0x2A, 0x3A, 0x6B);
        return new Snapshot(
            background,
            text,
            useDark ? darkBackground : lightBackground,
            CountExact(bitmap, text));
    }

    private static int CountExact(Bitmap bitmap, Color color)
    {
        var count = 0;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).ToArgb() == color.ToArgb()) count++;
            }
        }

        return count;
    }
}
