using System.Runtime.InteropServices;
using System.Text.Json;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Exceptions;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FluentAssertions;
using Xunit;

namespace Easydict.UIAutomation.Tests.Tests;

/// <summary>
/// Drives the real window with a fixed, credential-free sample: one Markdown + LaTeX result on a
/// normal service card, then the corner badge back to raw text and to the formatted view again.
/// The fixture is injected by the app's test-only diagnostics (EASYDICT_MARKDOWN_DIAGNOSTICS), so
/// no provider account or network call is involved. With the demo handshake set it is the clip
/// the ui-demo workflow records; without it the test only asserts.
/// </summary>
[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public sealed class MarkdownRenderingDemoTests
{
    private const string ShowFormatted = "Show formatted";
    private const string ShowRaw = "Show raw text";
    private const string ResultCard = "ServiceResultItem_bing";

    [Fact]
    public void MarkdownAndLatex_RenderThenToggleBackToRaw()
    {
        var previousSettings = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var previousDiagnostics = Environment.GetEnvironmentVariable("EASYDICT_MARKDOWN_DIAGNOSTICS");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.MarkdownDemo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            // The other recorded demos use the Chinese UI; the two badge strings happen to be
            // untranslated, so the assertions below stay valid for this language too.
            UILanguage = "zh-CN",
            AppTheme = "Light",
            MarkdownResultRenderingEnabled = true,
            MainWindowEnabledServices = JsonSerializer.Serialize(new[] { "bing" }),
            EnableInternationalServices = true,
            QuickStartAutoShowPending = false,
            EnableShowWindowHotkey = false,
            EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false,
            EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false,
            EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false,
            MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
        Environment.SetEnvironmentVariable("EASYDICT_MARKDOWN_DIAGNOSTICS", "1");
        var diagnosticsPath = Path.Combine(Path.GetTempPath(), "easydict-markdown-diag.log");
        try
        {
            File.Delete(diagnosticsPath);
        }
        catch
        {
        }

        using var launcher = new AppLauncher();
        try
        {
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            var window = launcher.GetMainWindow();
            window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Maximized);
            window.SetForeground();

            var input = Wait(window, "InputTextBox");
            input.Focus();
            Retry.WhileFalse(() => input.Properties.HasKeyboardFocus.ValueOrDefault,
                TimeSpan.FromSeconds(5)).Result.Should().BeTrue();

            SignalRecordingReadyAndWait(launcher, window);

            UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.F9);
            var toggle = Wait(window, "MarkdownViewToggle");

            // Enabling the feature renders a Markdown result on its own; the badge is the way back.
            // Generous on purpose: a cold WebView2 environment on a CI runner can take a while
            // to initialise, and the product's own five-second budget now starts only after that.
            if (!WaitForBadge(window, ShowRaw, TimeSpan.FromSeconds(40)))
            {
                // The steps up to the failure are the whole point of the diagnostics: did the
                // WebView initialise, did the page report a height, and did something fall back?
                throw new InvalidOperationException(
                    "the formatted document did not take over. Timeline:" + Environment.NewLine +
                    ReadDiagnostics(diagnosticsPath));
            }
            ScreenshotHelper.CaptureWindow(window, "markdown-formatted");
            PauseForRecording(1400);

            // Every step re-locates the badge and the card: swapping the two views rebuilds parts
            // of the card, and a cached UIA element starts answering 0x80040201 once that happens.
            ToggleBadge(window, ShowFormatted, TimeSpan.FromSeconds(20));
            WaitForBadge(window, ShowFormatted, TimeSpan.FromSeconds(20))
                .Should().BeTrue("the badge must return the card to raw text");
            var rawText = Retry.WhileNull(() => ReadRawText(window), TimeSpan.FromSeconds(10)).Result;
            rawText.Should().NotBeNull("the raw Markdown source must be back on screen");
            rawText!.Should().Contain("870 GiB");
            ScreenshotHelper.CaptureWindow(window, "markdown-raw");
            PauseForRecording(1400);

            ToggleBadge(window, ShowRaw, TimeSpan.FromSeconds(30));
            WaitForBadge(window, ShowRaw, TimeSpan.FromSeconds(30))
                .Should().BeTrue("the cached document must be revealed without re-rendering");
            PauseForRecording(1200);

            Console.WriteLine("Markdown render timeline:" + Environment.NewLine + ReadDiagnostics(diagnosticsPath));
            FinishRecordingBeforeClosingApp();
        }
        finally
        {
            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettings);
            Environment.SetEnvironmentVariable("EASYDICT_MARKDOWN_DIAGNOSTICS", previousDiagnostics);
        }
    }

    private static string HelpText(AutomationElement element) =>
        element.Properties.HelpText.ValueOrDefault ?? string.Empty;

    /// <summary>
    /// The raw text of this fixture lives in the result card only. Locating it there (instead of
    /// walking every descendant of the window) keeps a rebuild of an unrelated element from
    /// aborting the read, and re-finding it each attempt survives the swap itself.
    /// </summary>
    private static string? ReadRawText(Window window) => Attempt(() =>
    {
        var card = window.FindFirstDescendant(cf => cf.ByAutomationId(ResultCard));
        var text = card?.FindFirstDescendant(cf => cf.ByAutomationId("ResultText"));
        if (text is null || text.IsOffscreen) return null;
        var value = text.Properties.Name.ValueOrDefault;
        return value?.Contains("870 GiB", StringComparison.Ordinal) == true ? value : null;
    });

    private static bool WaitForBadge(Window window, string expectedHelpText, TimeSpan timeout) =>
        Retry.WhileFalse(
            () => Attempt(() => HelpText(Wait(window, "MarkdownViewToggle")) == expectedHelpText) == true,
            timeout, TimeSpan.FromMilliseconds(100)).Success;

    private static void ToggleBadge(Window window, string expectedHelpText, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var invokeAttempted = false;
        while (DateTime.UtcNow < deadline)
        {
            var badge = Attempt(() => Wait(window, "MarkdownViewToggle"));
            if (badge is null)
            {
                Thread.Sleep(100);
                continue;
            }

            if (Attempt(() => HelpText(badge) == expectedHelpText) == true)
            {
                return;
            }

            if (invokeAttempted)
            {
                Thread.Sleep(100);
                continue;
            }

            var invokeProvider = Attempt(() => badge.Patterns.Invoke.Pattern);
            if (invokeProvider is null)
            {
                Thread.Sleep(100);
                continue;
            }

            try
            {
                invokeProvider.Invoke();
                invokeAttempted = true;
            }
            catch (COMException)
            {
                // The invoke may have crossed the view swap before it reported the exception.
                invokeAttempted = true;
            }
            catch (ElementNotAvailableException)
            {
                // The element may disappear exactly when the invoke reaches the view swap.
                invokeAttempted = true;
            }
            catch (InvalidOperationException)
            {
                // It may be a transient stale interface after the click was delivered.
                invokeAttempted = true;
            }

            if (invokeAttempted)
            {
                // A successful Invoke can leave the badge at the old help text while the formatted
                // view is still initializing. Do not invoke again in that window: wait for the
                // target state, at most for this call's existing timeout.
                Thread.Sleep(500);
                continue;
            }

            // An exception is ambiguous. Let the UIA element settle before deciding whether to
            // retry, so a delivered click is not followed immediately by a second click.
            Thread.Sleep(100);
        }

        throw new InvalidOperationException(
            $"the Markdown view toggle did not reach help text '{expectedHelpText}' within {timeout.TotalSeconds:0} seconds.");
    }

    /// <summary>
    /// A control that is being replaced under UIA answers with a transient HRESULT rather than
    /// simply disappearing; treat that as "not there yet" and let the caller retry.
    /// </summary>
    private static T? Attempt<T>(Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (COMException)
        {
            return default;
        }
        catch (ElementNotAvailableException)
        {
            return default;
        }
        catch (InvalidOperationException)
        {
            return default;
        }
    }

    private static string ReadDiagnostics(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : "<no diagnostics file>";
        }
        catch (Exception ex)
        {
            return $"<diagnostics unreadable: {ex.Message}>";
        }
    }

    private static AutomationElement Wait(Window window, string id) => Retry.WhileNull(
        () => window.FindFirstDescendant(cf => cf.ByAutomationId(id)),
        TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(100)).Result
        ?? throw new InvalidOperationException($"Element '{id}' was not found.");

    private static void PauseForRecording(int milliseconds)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR")))
        {
            Thread.Sleep(milliseconds);
        }
    }

    private static void SignalRecordingReadyAndWait(AppLauncher app, Window window)
    {
        var handshakeDirectory = Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR");
        if (string.IsNullOrWhiteSpace(handshakeDirectory))
        {
            return;
        }

        using var process = System.Diagnostics.Process.GetProcessById(app.Application.ProcessId);
        Directory.CreateDirectory(handshakeDirectory);
        File.WriteAllText(Path.Combine(handshakeDirectory, "ready.json"), JsonSerializer.Serialize(new
        {
            pid = app.Application.ProcessId,
            hwnd = window.Properties.NativeWindowHandle.Value.ToInt64(),
            exePath = process.MainModule!.FileName,
            windowTitle = window.Title
        }));
        Retry.WhileFalse(() => File.Exists(Path.Combine(handshakeDirectory, "continue")),
            TimeSpan.FromSeconds(90), TimeSpan.FromMilliseconds(100), throwOnTimeout: true)
            .Success.Should().BeTrue();
    }

    private static void FinishRecordingBeforeClosingApp()
    {
        var handshakeDirectory = Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR");
        if (string.IsNullOrWhiteSpace(handshakeDirectory))
        {
            return;
        }

        File.WriteAllText(Path.Combine(handshakeDirectory, "finished"), DateTime.UtcNow.ToString("O"));
        Retry.WhileFalse(() => File.Exists(Path.Combine(handshakeDirectory, "capture-stopped")),
            TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), throwOnTimeout: true)
            .Success.Should().BeTrue();
    }
}
