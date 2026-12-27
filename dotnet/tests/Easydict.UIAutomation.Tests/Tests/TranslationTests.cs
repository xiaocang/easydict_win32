using Easydict.UIAutomation.Tests.Infrastructure;
using FluentAssertions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using System.Runtime.InteropServices;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.UIAutomation.Tests.Tests;

/// <summary>
/// Tests that input text, trigger translation (Enter key), and capture
/// translation results in Main after the Mini and Fixed quick-query shortcuts.
/// </summary>
[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public class TranslationTests : IDisposable
{
    private readonly AppLauncher _launcher;
    private readonly ITestOutputHelper _output;
    private readonly string? _previousSettingsDirectory;
    private readonly string _settingsDirectory;
    private readonly LocalOpenAiTranslationServer _translationServer;

    private const string TestInputText = "Hello";
    private const string FixtureModel = "uia-shared-window-fixture";
    private const int TranslationWaitMs = 8000;

    public TranslationTests(ITestOutputHelper output)
    {
        _output = output;
        _previousSettingsDirectory = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        _settingsDirectory = Path.Combine(Path.GetTempPath(), "Easydict.Translation.UIA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_settingsDirectory);
        _translationServer = new LocalOpenAiTranslationServer("你好");
        const string serviceId = "ai-profile:uia-shared-window";
        File.WriteAllText(Path.Combine(_settingsDirectory, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            UILanguage = "en-US",
            EnableInternationalServices = true,
            SelectedLanguages = new[] { "en", "zh" },
            FirstLanguage = "en",
            SecondLanguage = "zh",
            MainWindowEnabledServices = new[] { serviceId },
            MainWindowServiceEnabledQuery = new Dictionary<string, bool> { [serviceId] = true },
            MiniWindowEnabledServices = new[] { serviceId },
            MiniWindowServiceEnabledQuery = new Dictionary<string, bool> { [serviceId] = true },
            FixedWindowEnabledServices = new[] { serviceId },
            FixedWindowServiceEnabledQuery = new Dictionary<string, bool> { [serviceId] = true },
            AiServiceProfilesSchemaVersion = 1,
            AiServiceProfiles = new[] { new
            {
                ProfileId = "uia-shared-window", ServiceId = serviceId, ProviderType = "custom-openai",
                Name = "Shared window UIA fixture", IsEnabled = true, IsAutoConnected = false, ConfigurationRevision = 0,
                Configuration = new Dictionary<string, string>
                {
                    ["endpoint"] = _translationServer.Endpoint,
                    ["model"] = FixtureModel
                }
            } },
            EnableShowWindowHotkey = false,
            EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = true,
            EnableShowFixedWindowHotkey = true,
            EnableOcrTranslateHotkey = false,
            EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false,
            HoverWordLookupEnabled = false,
            MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", _settingsDirectory);
        _launcher = new AppLauncher();
        _launcher.LaunchAuto(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void MainWindow_TranslateWithEnter()
    {
        var window = _launcher.GetMainWindow();
        Thread.Sleep(2000);

        // Find the input text box
        var inputBox = UITestHelper.FindInputTextBox(window);

        inputBox.Should().NotBeNull("InputTextBox must exist on main window");

        // Type text and press Enter to translate
        inputBox!.Click();
        Thread.Sleep(300);
        inputBox.Text = TestInputText;
        Thread.Sleep(500);

        var pathBeforeTranslate = ScreenshotHelper.CaptureWindow(window, "20_main_before_translate");
        _output.WriteLine($"Screenshot saved: {pathBeforeTranslate}");

        // Press Enter to trigger translation (Type = press + release, safe)
        Keyboard.Type(VirtualKeyShort.ENTER);

        // Wait for translation results
        _output.WriteLine($"Waiting {TranslationWaitMs}ms for translation results...");
        Thread.Sleep(TranslationWaitMs);

        var pathAfterTranslate = ScreenshotHelper.CaptureWindow(window, "21_main_after_translate");
        _output.WriteLine($"Screenshot saved: {pathAfterTranslate}");

        // Capture full screen to see overall state
        ScreenshotHelper.CaptureScreen("22_main_translate_fullscreen");
    }

    [Fact]
    public void SharedMain_MiniHotkey_TranslateWithEnter()
    {
        var mainWindow = ShowSharedMainFromMinimized(VirtualKeyShort.KEY_M);
        var inputBox = UITestHelper.FindInputTextBox(mainWindow);
        inputBox.Should().NotBeNull("InputTextBox must exist on shared Main after the Mini hotkey");
        inputBox!.Click();
        inputBox.Text = TestInputText;
        Keyboard.Type(VirtualKeyShort.ENTER);
        AssertFixtureRequestStarted();

        var completedResult = Retry.WhileFalse(
            () => HasCompletedFixtureResult(mainWindow), TimeSpan.FromSeconds(30)).Result;
        if (!completedResult)
            LogVisibleResultTexts(mainWindow);
        completedResult.Should().BeTrue("Enter should produce a completed result from the local translation fixture");
        var pathResult = ScreenshotHelper.CaptureWindow(mainWindow, "24_shared_main_mini_hotkey_after_translate");
        _output.WriteLine($"Screenshot saved: {pathResult}");
    }

    [Fact]
    public void SharedMain_FixedHotkey_TranslateWithEnter()
    {
        var mainWindow = ShowSharedMainFromMinimized(VirtualKeyShort.KEY_F);
        var inputBox = UITestHelper.FindInputTextBox(mainWindow);
        inputBox.Should().NotBeNull("InputTextBox must exist on shared Main after the Fixed hotkey");
        inputBox!.Click();
        inputBox.Text = TestInputText;
        Keyboard.Type(VirtualKeyShort.ENTER);
        AssertFixtureRequestStarted();

        var completedResult = Retry.WhileFalse(
            () => HasCompletedFixtureResult(mainWindow), TimeSpan.FromSeconds(30)).Result;
        if (!completedResult)
            LogVisibleResultTexts(mainWindow);
        completedResult.Should().BeTrue("Enter should produce a completed result from the local translation fixture");
        var pathResult = ScreenshotHelper.CaptureWindow(mainWindow, "26_shared_main_fixed_hotkey_after_translate");
        _output.WriteLine($"Screenshot saved: {pathResult}");
    }

    private void LogVisibleResultTexts(Window window)
    {
        foreach (var candidate in window.FindAllDescendants(cf => cf.ByAutomationId("ResultText")))
        {
            _output.WriteLine($"ResultText visible={!candidate.IsOffscreen}, name='{candidate.Name}'");
        }
    }

    private void AssertFixtureRequestStarted()
    {
        Retry.WhileFalse(() => _translationServer.RequestStarted.IsCompleted, TimeSpan.FromSeconds(10)).Result
            .Should().BeTrue("Enter should send the query to the local translation fixture");
        _translationServer.RequestModel.Should().Be(FixtureModel);
    }

    private static bool HasCompletedFixtureResult(Window window)
    {
        try
        {
            return window.FindAllDescendants(cf => cf.ByAutomationId("ResultText"))
                .Any(candidate => !candidate.IsOffscreen && candidate.Name.Trim() == "你好");
        }
        catch (COMException)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private Window ShowSharedMainFromMinimized(VirtualKeyShort hotkey)
    {
        var mainWindow = _launcher.GetMainWindow();
        var mainHandle = mainWindow.Properties.NativeWindowHandle.Value;
        ShowWindowAsync(mainHandle, 6).Should().BeTrue("the shortcut must start from a minimized Main window");
        Retry.WhileFalse(() => IsIconic(mainHandle), TimeSpan.FromSeconds(5)).Result.Should().BeTrue();
        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, hotkey);
        Retry.WhileFalse(() => !IsIconic(mainHandle), TimeSpan.FromSeconds(10)).Result
            .Should().BeTrue("the shortcut must restore the shared Main window");
        mainWindow.Properties.NativeWindowHandle.Value.Should().Be(mainHandle);
        mainWindow.SetForeground();
        Thread.Sleep(500);
        return mainWindow;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    public void Dispose()
    {
        try
        {
            _launcher.Dispose();
        }
        finally
        {
            _translationServer.Dispose();
            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", _previousSettingsDirectory);
            try { Directory.Delete(_settingsDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
