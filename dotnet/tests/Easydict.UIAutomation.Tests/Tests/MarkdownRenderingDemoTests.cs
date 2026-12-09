using System.Text.Json;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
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
            Retry.WhileFalse(() => HelpText(toggle) == ShowRaw, TimeSpan.FromSeconds(20))
                .Success.Should().BeTrue("the formatted document must report its height and take over");
            ScreenshotHelper.CaptureWindow(window, "markdown-formatted");
            PauseForRecording(1400);

            toggle.Patterns.Invoke.Pattern.Invoke();
            Retry.WhileFalse(() => HelpText(toggle) == ShowFormatted, TimeSpan.FromSeconds(10))
                .Success.Should().BeTrue("the badge must return the card to raw text");
            Retry.WhileNull(() => FindTextContaining(window, "870 GiB"), TimeSpan.FromSeconds(10))
                .Result.Should().NotBeNull("the raw Markdown source must be back on screen");
            ScreenshotHelper.CaptureWindow(window, "markdown-raw");
            PauseForRecording(1400);

            toggle.Patterns.Invoke.Pattern.Invoke();
            Retry.WhileFalse(() => HelpText(toggle) == ShowRaw, TimeSpan.FromSeconds(20))
                .Success.Should().BeTrue("the cached document must be revealed without re-rendering");
            PauseForRecording(1200);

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

    private static AutomationElement? FindTextContaining(Window window, string text) =>
        window.FindAllDescendants()
            .FirstOrDefault(element => element.Properties.Name.ValueOrDefault?.Contains(text, StringComparison.Ordinal) == true);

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
