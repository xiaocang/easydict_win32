using System.Drawing;
using System.Text.Json;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FluentAssertions;
using Xunit;

namespace Easydict.UIAutomation.Tests.Tests;

[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public sealed class AiRefinementInteractionTests
{
    [Fact]
    public void ClickWord_ShowsAndAppliesAlternatives()
    {
        var previousSettings = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.Refinement.UIA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "en-US", AppTheme = "Light", QuickStartAutoShowPending = false,
            AiContextLabEnabled = true, AiWordRefinementLabEnabled = true,
            EnableShowWindowHotkey = false, EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false, EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false, EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false, HoverWordLookupEnabled = false, MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        using var launcher = new AppLauncher();
        Window? window = null;
        try
        {
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            window = launcher.GetMainWindow();
            MaximizeAndWait(window);
            Wait(window, "SettingsButton").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "SettingsTab_Labs").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "AiRefinementDemoOpenButton").Patterns.Invoke.Pattern.Invoke();
            var text = Wait(window, "AiRefinementDemoInteractiveTranslation");
            BringIntoView(text);
            var ready = Retry.WhileFalse(() =>
            {
                try { return !text.IsOffscreen && text.Patterns.Text.Pattern.DocumentRange.GetText(-1).Contains("安静的空间", StringComparison.Ordinal); }
                catch { return false; }
            }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
            ready.Success.Should().BeTrue("the offline demo must finish translating before selecting a word");
            // Real mouse input is essential: setting SelectedWordId directly bypasses pointer/capture bugs.
            window.Focus();
            var bounds = text.BoundingRectangle;
            Mouse.Click(new Point(bounds.Left + 8, bounds.Top + Math.Min(10, bounds.Height / 2)));
            var options = Retry.WhileNull(() => FindAlternatives(launcher),
                TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(100)).Result;
            options.Should().NotBeNull("clicking an interactive word must open its alternatives flyout");
            var choice = Retry.WhileNull(() => options!.FindFirstDescendant(cf => cf.ByName("宁静的工作环境")),
                TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100)).Result;
            choice.Should().NotBeNull("the clicked word must select the matching alternatives");
            // Only the screenshot waits for the native opening animation; assertions use UIA polling.
            Thread.Sleep(300);
            ScreenshotHelper.CaptureWindowWithPopup(window, "ai-refinement-word-alternatives", options!);
            choice!.Click();
            var applied = Retry.WhileFalse(() => text.Patterns.Text.Pattern.DocumentRange.GetText(-1)
                .Contains("宁静的工作环境", StringComparison.Ordinal), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
            applied.Success.Should().BeTrue("choosing an alternative must update the translation");
            ScreenshotHelper.CaptureWindow(window, "ai-refinement-word-applied");
            bounds = text.BoundingRectangle;
            Mouse.Click(new Point(bounds.Left + 8, bounds.Top + Math.Min(10, bounds.Height / 2)));
            Retry.WhileNull(() => FindAlternatives(launcher), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100))
                .Result.Should().NotBeNull("the same word must remain clickable after its translation changes");
        }
        catch
        {
            try { if (window is not null) ScreenshotHelper.CaptureWindow(window, "ai-refinement-click-failure"); }
            catch (Exception screenshotError) { Console.WriteLine($"Failure screenshot unavailable: {screenshotError.GetType().Name}"); }
            throw;
        }
        finally { Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettings); }
    }

    /// <summary>
    /// Regression for the "single click does nothing" report: with a word already selected and its
    /// alternatives flyout open, one click on a different word must switch the selection to that word.
    /// Previously the first click only dismissed the flyout, so the user had to click empty space first.
    /// </summary>
    [Fact]
    public void ClickingASecondWord_SwitchesTheSelectionInOneClick()
    {
        var previousSettings = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.Refinement.UIA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "en-US", AppTheme = "Light", QuickStartAutoShowPending = false,
            AiContextLabEnabled = true, AiWordRefinementLabEnabled = true,
            EnableShowWindowHotkey = false, EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false, EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false, EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false, HoverWordLookupEnabled = false, MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        using var launcher = new AppLauncher();
        Window? window = null;
        try
        {
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            window = launcher.GetMainWindow();
            MaximizeAndWait(window);
            Wait(window, "SettingsButton").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "SettingsTab_Labs").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "AiRefinementDemoOpenButton").Patterns.Invoke.Pattern.Invoke();
            var text = Wait(window, "AiRefinementDemoInteractiveTranslation");
            BringIntoView(text);
            var ready = Retry.WhileFalse(() =>
            {
                try { return !text.IsOffscreen && text.Patterns.Text.Pattern.DocumentRange.GetText(-1).Contains("安静的空间", StringComparison.Ordinal); }
                catch { return false; }
            }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
            ready.Success.Should().BeTrue("the offline demo must finish translating before selecting a word");

            window.Focus();
            var bounds = text.BoundingRectangle;

            // First word: "空间" belongs to the first interactive segment (安静的空间).
            var firstPoint = FindWordCenter(text, "空间");
            firstPoint.Should().NotBeNull("the first interactive word must expose a glyph position");
            Mouse.Click(firstPoint!.Value);
            var firstOptions = Retry.WhileNull(() => FindAlternatives(launcher),
                TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(100)).Result;
            firstOptions.Should().NotBeNull("clicking the first word must open its alternatives");
            // Second word, one single click, without touching empty space first.
            var secondPoint = FindWordCenter(text, "自由生长");
            secondPoint.Should().NotBeNull("the last interactive word must expose a glyph position");
            Mouse.Click(secondPoint!.Value);
            var switched = Retry.WhileFalse(() =>
            {
                var current = FindAlternatives(launcher);
                return current?.FindFirstDescendant(cf => cf.ByName("蓬勃发展")) is not null;
            }, TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(100));
            switched.Success.Should().BeTrue(
                "a single click on the second word must replace the selection without an empty-space click first");
        }
        catch
        {
            try { if (window is not null) ScreenshotHelper.CaptureWindow(window, "ai-refinement-second-word-failure"); }
            catch (Exception screenshotError) { Console.WriteLine($"Failure screenshot unavailable: {screenshotError.GetType().Name}"); }
            throw;
        }
        finally { Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettings); }
    }

    /// <summary>
    /// Widening the overlay passthrough target from the text block to the whole control is what fixed
    /// the second-word click, so pin its cost: a press on the card's empty area (not a word, not the
    /// flyout) must neither select a word nor open alternatives.
    /// </summary>
    [Fact]
    public void ClickingEmptySpaceInTheCard_DoesNotSelectAWord()
    {
        var previousSettings = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.Refinement.UIA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "en-US", AppTheme = "Light", QuickStartAutoShowPending = false,
            AiContextLabEnabled = true, AiWordRefinementLabEnabled = true,
            EnableShowWindowHotkey = false, EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false, EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false, EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false, HoverWordLookupEnabled = false, MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        using var launcher = new AppLauncher();
        Window? window = null;
        try
        {
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            window = launcher.GetMainWindow();
            MaximizeAndWait(window);
            Wait(window, "SettingsButton").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "SettingsTab_Labs").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "AiRefinementDemoOpenButton").Patterns.Invoke.Pattern.Invoke();
            var text = Wait(window, "AiRefinementDemoInteractiveTranslation");
            BringIntoView(text);
            var ready = Retry.WhileFalse(() =>
            {
                try { return !text.IsOffscreen && text.Patterns.Text.Pattern.DocumentRange.GetText(-1).Contains("安静的空间", StringComparison.Ordinal); }
                catch { return false; }
            }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
            ready.Success.Should().BeTrue("the offline demo must finish translating before clicking");

            window.Focus();
            var bounds = text.BoundingRectangle;
            // Empty space: far right of the text line, past the last glyph, inside the card.
            Mouse.Click(new Point(bounds.Right - 4, bounds.Top + bounds.Height / 2));
            var opened = Retry.WhileFalse(() => FindAlternatives(launcher) is not null,
                TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100));
            opened.Success.Should().BeFalse("a click on empty space must not open word alternatives");
        }
        catch
        {
            try { if (window is not null) ScreenshotHelper.CaptureWindow(window, "ai-refinement-empty-space-failure"); }
            catch (Exception screenshotError) { Console.WriteLine($"Failure screenshot unavailable: {screenshotError.GetType().Name}"); }
            throw;
        }
        finally { Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettings); }
    }
    /// <summary>
    /// A dark startup used to keep the light selection colours: the highlighter resolved its brushes
    /// once at creation, before the window theme had landed, and nothing re-resolved them afterwards.
    /// Dark resolves a different palette, so the two themes must not produce the same pixel colour.
    /// </summary>
    [Fact]
    public void SelectedWordHighlight_UsesTheDarkPaletteWhenStartedInDark()
    {
        var previousSettings = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.Refinement.UIA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "en-US", AppTheme = "Dark", QuickStartAutoShowPending = false,
            AiContextLabEnabled = true, AiWordRefinementLabEnabled = true,
            EnableShowWindowHotkey = false, EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false, EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false, EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false, HoverWordLookupEnabled = false, MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        using var launcher = new AppLauncher();
        Window? window = null;
        try
        {
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            window = launcher.GetMainWindow();
            MaximizeAndWait(window);
            Wait(window, "SettingsButton").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "SettingsTab_Labs").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "AiRefinementDemoOpenButton").Patterns.Invoke.Pattern.Invoke();
            var text = Wait(window, "AiRefinementDemoInteractiveTranslation");
            BringIntoView(text);
            var ready = Retry.WhileFalse(() =>
            {
                try { return !text.IsOffscreen && text.Patterns.Text.Pattern.DocumentRange.GetText(-1).Contains("安静的空间", StringComparison.Ordinal); }
                catch { return false; }
            }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
            ready.Success.Should().BeTrue("the offline demo must finish translating before selecting a word");

            window.Focus();
            var firstPoint = FindWordCenter(text, "空间");
            firstPoint.Should().NotBeNull("the first interactive word must expose a glyph position");
            Mouse.Click(firstPoint!.Value);
            Retry.WhileNull(() => FindAlternatives(launcher), TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(100))
                .Result.Should().NotBeNull("clicking a word must open its alternatives");
            Thread.Sleep(400);
            var shot = ScreenshotHelper.CaptureWindow(window, "ai-refinement-dark-selection");
            var palette = SelectionPalette.Sample(shot);
            palette.Should().NotBeNull("the selected-word highlight must be visible in the screenshot");
            // Light resolves #E3E8FB; dark resolves #2E3550. Getting the light value in a dark run is
            // the exact defect this pins.
            palette!.Background.Should().Be(
                System.Drawing.Color.FromArgb(0x2E, 0x35, 0x50),
                "a dark startup must resolve the dark selection palette");
        }
        catch
        {
            try { if (window is not null) ScreenshotHelper.CaptureWindow(window, "ai-refinement-dark-failure"); }
            catch (Exception screenshotError) { Console.WriteLine($"Failure screenshot unavailable: {screenshotError.GetType().Name}"); }
            throw;
        }
        finally { Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettings); }
    }
    /// <summary>
    /// After selecting a word, clicking empty space must close the flyout and clear the highlight.
    /// A guard that stays armed from the first press re-opens the flyout on that close instead, so
    /// the click appears to do nothing.
    /// </summary>
    [Fact]
    public void ClickingEmptySpaceAfterSelectingAWord_ClosesTheFlyout()
    {
        var previousSettings = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.Refinement.UIA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "en-US", AppTheme = "Light", QuickStartAutoShowPending = false,
            AiContextLabEnabled = true, AiWordRefinementLabEnabled = true,
            EnableShowWindowHotkey = false, EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false, EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false, EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false, HoverWordLookupEnabled = false, MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        using var launcher = new AppLauncher();
        Window? window = null;
        try
        {
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            window = launcher.GetMainWindow();
            MaximizeAndWait(window);
            Wait(window, "SettingsButton").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "SettingsTab_Labs").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "AiRefinementDemoOpenButton").Patterns.Invoke.Pattern.Invoke();
            var text = Wait(window, "AiRefinementDemoInteractiveTranslation");
            BringIntoView(text);
            var ready = Retry.WhileFalse(() =>
            {
                try { return !text.IsOffscreen && text.Patterns.Text.Pattern.DocumentRange.GetText(-1).Contains("安静的空间", StringComparison.Ordinal); }
                catch { return false; }
            }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
            ready.Success.Should().BeTrue("the offline demo must finish translating before selecting a word");

            window.Focus();
            var bounds = text.BoundingRectangle;

            // Select a word from a clean state: no selection existed when this press arrived.
            var wordPoint = FindWordCenter(text, "空间");
            wordPoint.Should().NotBeNull("the first interactive word must expose a glyph position");
            Mouse.Click(wordPoint!.Value);
            Retry.WhileNull(() => FindAlternatives(launcher), TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(100))
                .Result.Should().NotBeNull("clicking a word must open its alternatives");

            // Empty space *outside* the card, so the press is consumed by the flyout overlay and
            // never reaches the pointer handler: the close must still dismiss, not re-open.
            var card = text.Parent;
            var outside = new Point(bounds.Left + bounds.Width / 2, bounds.Bottom + 220);
            Mouse.Click(outside);
            var closed = Retry.WhileFalse(() => FindAlternatives(launcher) is null,
                TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(100));
            closed.Success.Should().BeTrue("clicking empty space must close the word alternatives");
            // Stays closed: a re-opened flyout would reappear shortly after the close.
            Thread.Sleep(700);
            FindAlternatives(launcher).Should().BeNull("the alternatives must not re-open after the click");
        }
        catch
        {
            try { if (window is not null) ScreenshotHelper.CaptureWindow(window, "ai-refinement-empty-close-failure"); }
            catch (Exception screenshotError) { Console.WriteLine($"Failure screenshot unavailable: {screenshotError.GetType().Name}"); }
            throw;
        }
        finally { Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettings); }
    }

    /// <summary>
    /// Regression for the five-step run on 2026-12-08: clicking empty space *inside* the card closed
    /// the alternatives flyout but left the selected word highlighted. Dismissal used to happen only
    /// in the flyout's Closed handler, which also serves re-targeting and can run while a newer flyout
    /// is already open. This position is end-of-line whitespace inside the text control, where
    /// GetPositionFromPoint returns null and the press used to bail out before dismissing.
    /// </summary>
    [Fact]
    public void ClickingEmptySpaceInsideTheCard_ClearsTheWordHighlight() =>
        AssertClickingPositionDismissesSelection(
            text => new Point(
                text.BoundingRectangle.Right - 4,
                text.BoundingRectangle.Top + text.BoundingRectangle.Height / 2),
            "line-end whitespace inside the translation control",
            "line-end");

    /// <summary>
    /// The card padding sits outside the translation control, so its press never enters the text
    /// handler; the card-level handler owns it. Covering it separately stops a fix in one branch from
    /// standing in for the other.
    /// </summary>
    [Fact]
    public void ClickingCardPadding_ClearsTheWordHighlight() =>
        AssertClickingPositionDismissesSelection(
            text => new Point(
                text.BoundingRectangle.Left - 5,
                text.BoundingRectangle.Top + text.BoundingRectangle.Height / 2),
            "the card padding left of the translation control",
            "card-padding");

    private static void AssertClickingPositionDismissesSelection(
        Func<AutomationElement, Point> clickPoint,
        string positionDescription,
        string slug)
    {
        var previousSettings = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.Refinement.UIA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "en-US", AppTheme = "Light", QuickStartAutoShowPending = false,
            AiContextLabEnabled = true, AiWordRefinementLabEnabled = true,
            EnableShowWindowHotkey = false, EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false, EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false, EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false, HoverWordLookupEnabled = false, MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        using var launcher = new AppLauncher();
        Window? window = null;
        try
        {
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            window = launcher.GetMainWindow();
            MaximizeAndWait(window);
            Wait(window, "SettingsButton").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "SettingsTab_Labs").Patterns.Invoke.Pattern.Invoke();
            Wait(window, "AiRefinementDemoOpenButton").Patterns.Invoke.Pattern.Invoke();
            var text = Wait(window, "AiRefinementDemoInteractiveTranslation");
            BringIntoView(text);
            var ready = Retry.WhileFalse(() =>
            {
                try { return !text.IsOffscreen && text.Patterns.Text.Pattern.DocumentRange.GetText(-1).Contains("安静的空间", StringComparison.Ordinal); }
                catch { return false; }
            }, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100));
            ready.Success.Should().BeTrue("the offline demo must finish translating before selecting a word");

            window.Focus();
            var wordPoint = FindWordCenter(text, "空间");
            wordPoint.Should().NotBeNull("the first interactive word must expose a glyph position");
            Mouse.Click(wordPoint!.Value);
            Retry.WhileNull(() => FindAlternatives(launcher), TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(100))
                .Result.Should().NotBeNull("clicking a word must open its alternatives");

            // The highlight is painted by a TextHighlighter, which UIA does not expose: the rendered
            // pixel is the only ground truth. The selected palette must be visible before the click.
            Thread.Sleep(300);
            var before = ScreenshotHelper.CaptureWindow(window, $"ai-refinement-{slug}-before-dismiss");
            var beforePixels = CountExactColour(before, SelectionPalette.LightBackground);
            beforePixels.Should().BeGreaterThan(100, "the selected word must be highlighted before the click");

            // The click that used to close the flyout without clearing the highlight.
            Mouse.Click(clickPoint(text));
            var closed = Retry.WhileFalse(() => FindAlternatives(launcher) is null,
                TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(100));
            closed.Success.Should().BeTrue(
                $"clicking empty space inside the card must close the alternatives; trace: {ReadItemStatus(text)}");

            Thread.Sleep(800);
            var after = ScreenshotHelper.CaptureWindow(window, $"ai-refinement-{slug}-after-dismiss");
            var afterPixels = CountExactColour(after, SelectionPalette.LightBackground);
            afterPixels.Should().BeLessThan(beforePixels / 4,
                $"clicking {positionDescription} must remove the word highlight, not just the flyout; trace: {ReadItemStatus(text)}");
            FindAlternatives(launcher).Should().BeNull("the alternatives must not re-open after the click");
        }
        catch
        {
            try { if (window is not null) ScreenshotHelper.CaptureWindow(window, $"ai-refinement-{slug}-failure"); }
            catch (Exception screenshotError) { Console.WriteLine($"Failure screenshot unavailable: {screenshotError.GetType().Name}"); }
            throw;
        }
        finally { Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettings); }
    }

    /// <summary>
    /// Maximizes the window and waits for the size to actually change. SetWindowVisualState returns
    /// before the resize lands; the Lab content then stays below a small viewport, and the later
    /// IsOffscreen check reads as "the demo never translated".
    /// </summary>
    private static void MaximizeAndWait(Window window)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                window.Patterns.Window.Pattern.SetWindowVisualState(
                    FlaUI.Core.Definitions.WindowVisualState.Maximized);
            }
            catch
            {
                // The pattern can be momentarily unavailable while the window is still opening.
            }

            var expanded = Retry.WhileFalse(() =>
            {
                try
                {
                    var size = window.BoundingRectangle;
                    return size.Width >= 900 && size.Height >= 600;
                }
                catch
                {
                    return false;
                }
            }, TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100));
            if (expanded.Success)
            {
                return;
            }
        }

        throw new InvalidOperationException(
            $"the window did not maximize; bounds were {window.BoundingRectangle}");
    }

    /// <summary>Scrolls an element of the settings page into the viewport before reading it.</summary>
    private static void BringIntoView(AutomationElement element)
    {
        try
        {
            if (element.Patterns.ScrollItem.IsSupported)
            {
                element.Patterns.ScrollItem.Pattern.ScrollIntoView();
            }
        }
        catch
        {
            // Discovery can trip on a stale element; the readiness wait reports the real state.
        }
    }

    private static AutomationElement Wait(Window window, string id) => Retry.WhileNull(
        () => window.FindFirstDescendant(cf => cf.ByAutomationId(id)), TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(100)).Result
        ?? throw new InvalidOperationException($"Element '{id}' was not found.");

    private static string ReadItemStatus(AutomationElement element)
    {
        try { return element.Properties.ItemStatus.Value ?? string.Empty; }
        catch { return string.Empty; }
    }

    /// <summary>Counts pixels of one exact colour in a captured window image.</summary>
    private static int CountExactColour(string screenshotPath, Color colour)
    {
        using var bitmap = new Bitmap(screenshotPath);
        var count = 0;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).ToArgb() == colour.ToArgb()) count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Returns the centre of the first character of <paramref name="target"/> inside the interactive
    /// translation. UIA does not split CJK text into words here, so the range is walked character by
    /// character; the accumulating bounding rectangle gives the per-character advance, which is turned
    /// into a real glyph position instead of a guessed pixel offset.
    /// </summary>
    private static Point? FindWordCenter(AutomationElement text, string target)
    {
        var document = text.Patterns.Text.Pattern.DocumentRange;
        var walker = document.Clone();
        walker.MoveEndpointByRange(
            FlaUI.Core.Definitions.TextPatternRangeEndpoint.End, document, FlaUI.Core.Definitions.TextPatternRangeEndpoint.Start);
        var accumulated = string.Empty;
        for (var index = 1; index <= 200; index++)
        {
            if (walker.MoveEndpointByUnit(
                    FlaUI.Core.Definitions.TextPatternRangeEndpoint.End,
                    FlaUI.Core.Definitions.TextUnit.Character,
                    1) == 0)
            {
                return null;
            }

            accumulated = walker.GetText(-1) ?? string.Empty;
            var start = accumulated.IndexOf(target, StringComparison.Ordinal);
            if (start < 0) continue;
            var rects = walker.GetBoundingRectangles();
            if (rects.Length == 0) return null;
            var rect = rects[0];
            var advance = rect.Width / index;
            if (advance <= 0) return null;
            return new Point(
                (int)(rect.Left + (start + 0.5) * advance),
                (int)(rect.Top + rect.Height / 2));
        }

        return null;
    }

    private static AutomationElement? FindAlternatives(AppLauncher launcher) => launcher.Automation.GetDesktop()
        .FindAllDescendants(cf => cf.ByAutomationId("AiRefinementAlternatives").And(cf.ByProcessId(launcher.Application.ProcessId)))
        .FirstOrDefault(element => !element.IsOffscreen);
}
