using System.Text.Json;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using FluentAssertions;
using Xunit;
using static Easydict.UIAutomation.Tests.Tests.SavedItemsVisualTests;

namespace Easydict.UIAutomation.Tests.Tests;

/// <summary>
/// Demonstrates the user-visible contract of loading the Settings "Services" tab data on demand:
/// the tab shows the configured values on its first open, and closing Settings without ever
/// touching the tab leaves no unsaved-changes prompt behind. The recording handshake is the same
/// one the ui-demo workflow uses; without EASYDICT_DEMO_HANDSHAKE_DIR the test only asserts.
/// </summary>
[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public sealed class SettingsLazyServicesDemoTests
{
    private const string SeededEndpoint = "https://lazy-services.demo.invalid/v1";
    private const string UnsavedChangesTitle = "未保存的更改";

    [Fact]
    public void ServicesTab_LoadsOnFirstOpenAndClosesCleanWithoutTouchingIt()
    {
        var previousSettingsDir = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var directory = Path.Combine(Path.GetTempPath(), "Easydict.LazyServices.Demo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "zh-CN",
            AppTheme = "Light",
            EnableShowWindowHotkey = false,
            EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false,
            EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = false,
            EnableSilentOcrHotkey = false,
            MouseSelectionTranslate = false,
            OpenAIEndpoint = SeededEndpoint,
            EnableInternationalServices = true
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);

        try
        {
            using var dpi = new PerMonitorDpiScope();
            using var launcher = new AppLauncher();
            launcher.LaunchAuto(TimeSpan.FromSeconds(45));
            var window = launcher.GetMainWindow();

            Invoke(Wait(window, "SettingsButton"));
            Wait(window, "SettingsTab_General");

            // Recording starts here: the page under test is open and settled.
            SignalRecordingReadyAndWait(launcher, window);
            PauseForRecording(700);

            // 1) First open of the Services tab must show the configured values.
            Invoke(Wait(window, "SettingsTab_Services"));
            PauseForRecording(1200);

            // The international-services switch is the first data-bound control in the tab and its XAML
            // default is off, while the seeded setting is on. Off here means the tab's values were never
            // assigned when the tab was opened.
            var international = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("EnableInternationalServicesToggle")),
                TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(200)).Result
                ?? throw new InvalidOperationException("Services tab content was not found after opening the tab");
            international.Patterns.Toggle.Pattern.ToggleState.Value.Should().Be(ToggleState.On,
                "the tab has to show the configured value on first open, not the control default");
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR")))
            {
                ScreenshotHelper.CaptureWindow(window, "lazy-services-tab-opened");
            }

            // 2) Leave the tab untouched and leave Settings: no unsaved-changes prompt may appear.
            PauseForRecording(800);
            Invoke(Wait(window, "SettingsTab_General"));
            PauseForRecording(500);
            Invoke(Wait(window, "BackButton"));

            var prompt = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByName(UnsavedChangesTitle)),
                TimeSpan.FromSeconds(2)).Result;
            prompt.Should().BeNull(
                "never-filled Services controls must not report themselves as user edits");

            PauseForRecording(600);
            FinishRecordingBeforeClosingApp();
        }
        finally
        {
            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", previousSettingsDir);
        }
    }

    private static void PauseForRecording(int milliseconds)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EASYDICT_DEMO_HANDSHAKE_DIR")))
        {
            Thread.Sleep(milliseconds);
        }
    }

    private static void SignalRecordingReadyAndWait(AppLauncher app, Window window)
    {
        window.SetForeground();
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
