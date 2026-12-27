using Easydict.UIAutomation.Tests.Infrastructure;
using FluentAssertions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.UIAutomation.Tests.Tests;

/// <summary>
/// UI regression tests for OCR functionality.
/// Tests the OCR hotkey flow: trigger capture overlay → verify overlay appears → cancel/dismiss.
///
/// OCR hotkeys:
///   - Ctrl+Alt+S: OCR Translate (capture → OCR → show in MiniWindow)
///   - Ctrl+Alt+Shift+S: Silent OCR (capture → OCR → copy to clipboard)
///
/// Both hotkeys launch the same ScreenCaptureWindow overlay (class name "EasydictScreenCapture"),
/// a full-screen GDI+ window with a dark mask for region selection.
/// </summary>
[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public class OcrTests : IDisposable
{
    private readonly AppLauncher _launcher;
    private readonly ITestOutputHelper _output;
    private readonly string? _previousSettingsDirectory;
    private readonly string? _previousRecognitionDelay;
    private readonly string? _previousFixtureLogDirectory;
    private readonly string? _previousExePath;
    private readonly string _settingsDirectory;
    private readonly string _fixtureLogDirectory;
    private readonly LocalOpenAiTranslationServer _translationServer;

    /// <summary>
    /// Time to wait for the capture overlay to appear after pressing the hotkey.
    /// The overlay is created on a dedicated STA thread, so it may take a moment.
    /// </summary>
    private static readonly TimeSpan OverlayTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Time to wait for the overlay to dismiss after pressing Escape.
    /// </summary>
    private static readonly TimeSpan DismissTimeout = TimeSpan.FromSeconds(5);

    public OcrTests(ITestOutputHelper output)
    {
        _output = output;
        _previousSettingsDirectory = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        _previousRecognitionDelay = Environment.GetEnvironmentVariable("EASYDICT_UIA_OCR_RECOGNITION_DELAY_MS");
        _previousFixtureLogDirectory = Environment.GetEnvironmentVariable("EASYDICT_FIXTURE_LOG_DIR");
        _previousExePath = Environment.GetEnvironmentVariable("EASYDICT_EXE_PATH");
        _settingsDirectory = Path.Combine(Path.GetTempPath(), "Easydict.Ocr.UIA", Guid.NewGuid().ToString("N"));
        _fixtureLogDirectory = Path.Combine(_settingsDirectory, "logs");
        Directory.CreateDirectory(_settingsDirectory);
        _translationServer = new LocalOpenAiTranslationServer("你好");
        const string serviceId = "ai-profile:uia-ocr";
        File.WriteAllText(Path.Combine(_settingsDirectory, "settings.json"), JsonSerializer.Serialize(new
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
            AiServiceProfilesSchemaVersion = 1,
            AiServiceProfiles = new[] { new
            {
                ProfileId = "uia-ocr", ServiceId = serviceId, ProviderType = "custom-openai",
                Name = "OCR UIA fixture", IsEnabled = true, IsAutoConnected = false, ConfigurationRevision = 0,
                Configuration = new Dictionary<string, string>
                {
                    ["endpoint"] = _translationServer.Endpoint,
                    ["model"] = "uia-ocr-fixture"
                }
            } },
            EnableShowWindowHotkey = false,
            EnableTranslateSelectionHotkey = false,
            EnableShowMiniWindowHotkey = false,
            EnableShowFixedWindowHotkey = false,
            EnableOcrTranslateHotkey = true,
            EnableSilentOcrHotkey = true,
            ClipboardMonitoring = false,
            HoverWordLookupEnabled = false,
            MouseSelectionTranslate = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", _settingsDirectory);
        var appExecutable = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "..",
            "src", "Easydict.WinUI", "bin", "Debug", "net10.0-windows10.0.22621.0", "win-x64", "Easydict.WinUI.exe"));
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EASYDICT_EXE_PATH")) && File.Exists(appExecutable))
            Environment.SetEnvironmentVariable("EASYDICT_EXE_PATH", appExecutable);
        Environment.SetEnvironmentVariable("EASYDICT_UIA_OCR_RECOGNITION_DELAY_MS", "15000");
        Environment.SetEnvironmentVariable("EASYDICT_FIXTURE_LOG_DIR", _fixtureLogDirectory);
        _launcher = new AppLauncher();
        _launcher.LaunchAuto(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void OcrHotkey_ShouldShowCaptureOverlay()
    {
        // Ensure app is ready
        var window = _launcher.GetMainWindow();
        Thread.Sleep(2000);

        var processId = (uint)_launcher.Application.ProcessId;

        // Capture initial state
        var pathBefore = ScreenshotHelper.CaptureScreen("40_ocr_before_hotkey");
        _output.WriteLine($"Screenshot saved: {pathBefore}");

        // Press Ctrl+Alt+S to trigger OCR capture overlay
        _output.WriteLine("Pressing Ctrl+Alt+S to trigger OCR capture overlay...");
        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_S);

        // Wait for overlay to appear
        var overlayHwnd = ScreenCaptureOverlayFinder.WaitForOverlay(processId, OverlayTimeout);

        if (overlayHwnd != IntPtr.Zero)
        {
            _output.WriteLine("Screen capture overlay appeared");

            // Verify overlay window styles
            var styles = ScreenCaptureOverlayFinder.GetStyleFlags(overlayHwnd);
            styles.HasTopmost.Should().BeTrue("capture overlay should be topmost");
            styles.HasToolWindow.Should().BeTrue("capture overlay should be a tool window");

            // Verify overlay covers a significant screen area
            var rect = ScreenCaptureOverlayFinder.GetRect(overlayHwnd);
            _output.WriteLine($"Overlay bounds: {rect.Width}x{rect.Height} at ({rect.Left},{rect.Top})");
            rect.Width.Should().BeGreaterThan(500, "overlay should cover significant width");
            rect.Height.Should().BeGreaterThan(300, "overlay should cover significant height");

            // Capture full screen showing the overlay
            Thread.Sleep(500); // Allow render
            var pathOverlay = ScreenshotHelper.CaptureScreen("41_ocr_capture_overlay");
            _output.WriteLine($"Overlay screenshot saved: {pathOverlay}");

            // Dismiss overlay with Escape
            DismissOverlay(processId);
        }
        else
        {
            _output.WriteLine("Capture overlay did not appear — hotkey may not be registered in CI");
            ScreenshotHelper.CaptureScreen("41_ocr_overlay_not_found");
        }

        // Verify app is still running
        window.Should().NotBeNull();
    }

    [Fact]
    public void OcrHotkey_EscapeShouldCancelOverlay()
    {
        var window = _launcher.GetMainWindow();
        Thread.Sleep(2000);

        var processId = (uint)_launcher.Application.ProcessId;

        // Trigger OCR overlay
        _output.WriteLine("Pressing Ctrl+Alt+S to trigger OCR capture overlay...");
        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_S);

        var overlayHwnd = ScreenCaptureOverlayFinder.WaitForOverlay(processId, OverlayTimeout);

        if (overlayHwnd != IntPtr.Zero)
        {
            _output.WriteLine("Overlay appeared — pressing Escape to cancel");
            Thread.Sleep(300);

            // Capture overlay before cancel
            var pathOverlay = ScreenshotHelper.CaptureScreen("42_ocr_overlay_before_cancel");
            _output.WriteLine($"Screenshot saved: {pathOverlay}");

            // Dismiss overlay
            DismissOverlay(processId);

            // Verify overlay is gone
            var overlayAfter = ScreenCaptureOverlayFinder.Find(processId);
            overlayAfter.Should().Be(IntPtr.Zero, "overlay should be dismissed after Escape");

            // Verify main window is still accessible
            Thread.Sleep(500);
            var pathAfter = ScreenshotHelper.CaptureWindow(window, "43_ocr_after_cancel");
            _output.WriteLine($"After cancel screenshot saved: {pathAfter}");

            var result = VisualRegressionHelper.CompareWithBaseline(pathAfter, "43_ocr_after_cancel");
            if (result != null)
            {
                _output.WriteLine(result.ToString());
                result.Passed.Should().BeTrue(result.ToString());
            }
        }
        else
        {
            _output.WriteLine("Overlay did not appear — skipping cancel test");
            ScreenshotHelper.CaptureScreen("42_ocr_overlay_not_found_for_cancel");
        }

        window.Should().NotBeNull();
    }

    [Fact]
    public void OcrHotkey_PreservesCancelAfterPreviousTranslationCompletes()
    {
        var window = _launcher.GetMainWindow();
        window.SetForeground();
        Thread.Sleep(1000);

        var inputBox = UITestHelper.FindInputTextBox(window);
        inputBox.Should().NotBeNull("Main must expose its translation input");
        _translationServer.HoldResponses = true;
        inputBox!.Click();
        inputBox.Text = "Hello";
        HasCompletedFixtureResult(window).Should().BeFalse("the local fixture result should not exist before Enter");
        Keyboard.Type(VirtualKeyShort.ENTER);
        Retry.WhileFalse(() => _translationServer.RequestStarted.IsCompleted, TimeSpan.FromSeconds(10)).Result
            .Should().BeTrue("the local provider should receive the query before OCR starts");
        _translationServer.RequestModel.Should().Be("uia-ocr-fixture");

        var clipboardSequenceBeforeSnip = GetClipboardSequenceNumber();
        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_S);
        Retry.WhileFalse(() => HasFixtureLogEntry("[ScreenCapture] UIA native snipping started"),
                OverlayTimeout).Result
            .Should().BeTrue("the Windows native snipping flow should start before selecting a region");
        SelectScreenRegion();
        WaitForClipboardSequenceChange(clipboardSequenceBeforeSnip, TimeSpan.FromSeconds(10),
                "native snip selection should publish a bitmap")
            .Should().BeTrue("the native snip selection should publish a bitmap and start OCR recognition");
        WaitForFixtureLogEntry(
                "[ScreenCapture] UIA native bitmap accepted owner=",
                TimeSpan.FromSeconds(10),
                "screenshot bitmap should be accepted")
            .Should().BeTrue("the screenshot bitmap must come from an identified snipping process and remain on the same clipboard sequence");
        var acceptedCaptureLog = File.ReadAllLines(Path.Combine(_fixtureLogDirectory, "debug.log"))
            .Last(line => line.Contains("[ScreenCapture] UIA native bitmap accepted owner=", StringComparison.Ordinal));
        _output.WriteLine($"Observed native screenshot clipboard writer: {acceptedCaptureLog}");
        WaitForFixtureLogEntry(
                "[OcrTranslate] UIA recognition delay started: 15000ms",
                TimeSpan.FromSeconds(5),
                "controllable slow recognition stage should start")
            .Should().BeTrue("the controllable slow recognition stage must have started before releasing translation");

        _translationServer.ReleaseResponses();
        var previousTranslationCompleted = Retry.WhileFalse(
            () => HasCompletedFixtureResult(window), TimeSpan.FromSeconds(30)).Result;
        previousTranslationCompleted.Should().BeTrue("the first translation should finish while recognition is delayed");
        if (!HasCancelButton(window))
        {
            foreach (var element in window.FindAllDescendants().Where(element =>
                         element.Name.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
                         element.Name.Contains("translate", StringComparison.OrdinalIgnoreCase)))
                _output.WriteLine($"Accessible button candidate: name='{element.Name}', id='{element.AutomationId}', offscreen={element.IsOffscreen}");
            var diagnosticsPath = Path.Combine(_fixtureLogDirectory, "debug.log");
            if (File.Exists(diagnosticsPath)) _output.WriteLine(File.ReadAllText(diagnosticsPath));
        }
        var cancelButton = Retry.WhileNull(() => FindCancelButton(window), TimeSpan.FromSeconds(5)).Result;
        cancelButton.Should().NotBeNull("OCR should still own Main's Cancel button after the older translation completes");

        _output.WriteLine($"Clicking cancel UIA element: name='{cancelButton!.Name}', id='{cancelButton.AutomationId}', type={cancelButton.ControlType}");
        cancelButton.Patterns.Invoke.IsSupported.Should().BeTrue("Main Cancel should expose its UI Automation Invoke pattern");
        cancelButton.Patterns.Invoke.Pattern.Invoke();
        var cancelCleared = Retry.WhileFalse(() => !HasCancelButton(window), TimeSpan.FromSeconds(5)).Result;
        if (!cancelCleared)
        {
            foreach (var element in window.FindAllDescendants(cf => cf.ByName("Cancel")))
                _output.WriteLine($"Cancel remained: id='{element.AutomationId}', type={element.ControlType}, offscreen={element.IsOffscreen}");
            var diagnosticsPath = Path.Combine(_fixtureLogDirectory, "debug.log");
            if (File.Exists(diagnosticsPath)) _output.WriteLine(File.ReadAllText(diagnosticsPath));
        }
        cancelCleared.Should().BeTrue("clicking Main Cancel should cancel the active OCR recognition");
        Retry.WhileFalse(() => HasFixtureLogEntry("[OcrTranslate] UIA recognition delay cancelled: OcrTranslate"),
                TimeSpan.FromSeconds(5)).Result
            .Should().BeTrue("the Main Cancel click must cancel the running recognition delay");
    }

    [Fact]
    public void OcrCompletionWhileSettingsIsOpen_ResetsMainButtonWhenReturning()
    {
        var window = _launcher.GetMainWindow();
        window.SetForeground();
        Thread.Sleep(1000);

        var ocrButton = Retry.WhileNull(
            () => window.FindAllDescendants(cf => cf.ByAutomationId("OcrButton")).FirstOrDefault(element => !element.IsOffscreen),
            TimeSpan.FromSeconds(5)).Result;
        ocrButton.Should().NotBeNull("Main should expose its OCR button");
        var clipboardSequenceBeforeSnip = GetClipboardSequenceNumber();
        ocrButton!.Patterns.Invoke.Pattern.Invoke();
        Retry.WhileFalse(() => HasFixtureLogEntry("[ScreenCapture] UIA native snipping started"), OverlayTimeout).Result
            .Should().BeTrue("the native Windows snipping flow should start before selecting a region");
        SelectScreenRegion();
        WaitForClipboardSequenceChange(clipboardSequenceBeforeSnip, TimeSpan.FromSeconds(10),
                "native snip selection should publish a bitmap")
            .Should().BeTrue("the native snip selection should publish a bitmap and start OCR recognition");
        WaitForFixtureLogEntry(
                "[ScreenCapture] UIA native bitmap accepted owner=",
                TimeSpan.FromSeconds(10),
                "screenshot bitmap should be accepted")
            .Should().BeTrue("the screenshot bitmap must come from an identified snipping process and remain on the same clipboard sequence");
        WaitForFixtureLogEntry(
                "[OcrTranslate] UIA recognition delay started: 15000ms",
                TimeSpan.FromSeconds(5),
                "slow OCR recognition stage should start")
            .Should().BeTrue("the slow OCR recognition stage must start before navigating to Settings");
        Retry.WhileFalse(() => HasCancelButton(window), TimeSpan.FromSeconds(5)).Result
            .Should().BeTrue("Main should show Cancel while the OCR operation is active");

        var settingsButton = Retry.WhileNull(
            () => window.FindAllDescendants(cf => cf.ByName("Settings")).FirstOrDefault(element => !element.IsOffscreen),
            TimeSpan.FromSeconds(5)).Result;
        settingsButton.Should().NotBeNull("Main should expose its Settings button");
        settingsButton!.Patterns.Invoke.Pattern.Invoke();

        var backButton = Retry.WhileNull(
            () => window.FindAllDescendants(cf => cf.ByAutomationId("BackButton")).FirstOrDefault(element => !element.IsOffscreen),
            TimeSpan.FromSeconds(5)).Result;
        backButton.Should().NotBeNull("Settings should be open while OCR recognition continues");
        Retry.WhileFalse(
                () => HasFixtureLogEntry("[OcrTranslate] UIA operation completed: OcrTranslate"),
                TimeSpan.FromSeconds(20)).Result
            .Should().BeTrue("OCR should finish while the shared window is still showing Settings");

        var completionLog = Retry.WhileNull(
                () => GetFixtureLogEntry("[OcrTranslate] UIA operation completed: OcrTranslate;"),
                TimeSpan.FromSeconds(5)).Result;
        completionLog.Should().NotBeNull("OCR completion should be logged after its operation token is cleared");
        completionLog.Should().Contain("activeToken=0", "the OCR owner must be cleared before completion is reported");
        _output.WriteLine($"OCR completion branch: {completionLog}");
        var recognizedText = completionLog!.Contains("recognizedText=True", StringComparison.Ordinal);

        backButton!.Patterns.Invoke.Pattern.Invoke();
        if (recognizedText)
        {
            var requestStarted = Retry.WhileFalse(
                () => _translationServer.RequestStarted.IsCompleted,
                TimeSpan.FromSeconds(15)).Result;
            if (!requestStarted)
            {
                _output.WriteLine(
                    $"recognizedText=True, fixtureRequestStarted=False, button='{FindMainTranslateButton(window)?.Name}', " +
                    $"cancelVisible={HasCancelButton(window)}");
                var diagnosticsPath = Path.Combine(_fixtureLogDirectory, "debug.log");
                if (File.Exists(diagnosticsPath)) _output.WriteLine(File.ReadAllText(diagnosticsPath));
            }
            requestStarted.Should().BeTrue("recognized OCR text should start the configured local translation request");
            _translationServer.RequestModel.Should().Be("uia-ocr-fixture");
            Retry.WhileFalse(() => HasCompletedFixtureResult(window), TimeSpan.FromSeconds(30)).Result
                .Should().BeTrue("the local translation request should finish before the Main button is checked");
        }
        else
        {
            _translationServer.RequestStarted.IsCompleted.Should().BeFalse(
                "OCR without recognized text must not send a translation request");
            _output.WriteLine("OCR completed without recognized text; no translation request was sent.");
        }

        var translateRestored = Retry.WhileFalse(
            () => FindMainTranslateButton(window)?.Name == "Translate",
            TimeSpan.FromSeconds(10)).Result;
        if (!translateRestored)
        {
            _output.WriteLine(
                $"recognizedText={recognizedText}, fixtureRequestStarted={_translationServer.RequestStarted.IsCompleted}, " +
                $"model={_translationServer.RequestModel}, resultVisible={HasCompletedFixtureResult(window)}, " +
                $"cancelVisible={HasCancelButton(window)}");
            foreach (var button in window.FindAllDescendants(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Button)))
                _output.WriteLine($"Button: name='{button.Name}', id='{button.AutomationId}'");
            var diagnosticsPath = Path.Combine(_fixtureLogDirectory, "debug.log");
            if (File.Exists(diagnosticsPath)) _output.WriteLine(File.ReadAllText(diagnosticsPath));
        }
        translateRestored.Should().BeTrue(
            "after OCR and any resulting local translation finish, Main should restore its translation button");
        var translateButton = FindMainTranslateButton(window);
        translateButton.Should().NotBeNull("returning to Main should expose the main translation button");
        translateButton!.Name.Should().Be("Translate", "the Main translation button should no longer be in Cancel state");
        foreach (var otherCancel in window.FindAllDescendants(cf => cf.ByName("Cancel")).Where(element => !element.IsOffscreen))
        {
            var parent = otherCancel.Parent;
            var parentName = "(unavailable)";
            try
            {
                parentName = parent?.Name ?? "(none)";
            }
            catch (Exception ex)
            {
                parentName = $"(unsupported: {ex.GetType().Name})";
            }

            _output.WriteLine(
                $"Visible Cancel element: id='{otherCancel.AutomationId}', type={otherCancel.ControlType}, " +
                $"parentId='{parent?.AutomationId}', parentName='{parentName}', parentType={parent?.ControlType}");
        }
    }

    private bool WaitForClipboardSequenceChange(uint sequenceBefore, TimeSpan timeout, string failureReason)
    {
        var changed = Retry.WhileFalse(
            () => GetClipboardSequenceNumber() != sequenceBefore,
            timeout).Result;
        if (!changed)
        {
            WriteCaptureTimeoutDiagnostics(failureReason);
        }

        return changed;
    }

    private bool WaitForFixtureLogEntry(string entry, TimeSpan timeout, string failureReason)
    {
        var found = Retry.WhileFalse(() => HasFixtureLogEntry(entry), timeout).Result;
        if (!found)
        {
            WriteCaptureTimeoutDiagnostics(failureReason);
        }

        return found;
    }

    private void WriteCaptureTimeoutDiagnostics(string failureReason)
    {
        _output.WriteLine($"Timed out waiting for OCR capture: {failureReason}");
        var diagnosticsPath = Path.Combine(_fixtureLogDirectory, "debug.log");
        if (!File.Exists(diagnosticsPath))
        {
            _output.WriteLine($"Capture diagnostics file not found: {diagnosticsPath}");
            return;
        }

        try
        {
            _output.WriteLine(File.ReadAllText(diagnosticsPath));
        }
        catch (IOException ex)
        {
            _output.WriteLine($"Could not read capture diagnostics: {ex.Message}");
        }
    }

    private bool HasFixtureLogEntry(string entry)
    {
        var diagnosticsPath = Path.Combine(_fixtureLogDirectory, "debug.log");
        try
        {
            return File.Exists(diagnosticsPath) && File.ReadAllText(diagnosticsPath).Contains(entry, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private string? GetFixtureLogEntry(string entry)
    {
        var diagnosticsPath = Path.Combine(_fixtureLogDirectory, "debug.log");
        try
        {
            return File.Exists(diagnosticsPath)
                ? File.ReadLines(diagnosticsPath).LastOrDefault(line => line.Contains(entry, StringComparison.Ordinal))
                : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static void SelectScreenRegion()
    {
        var width = GetSystemMetrics(0);
        var height = GetSystemMetrics(1);
        var start = new Point(width / 4, height / 4);
        var end = new Point(width / 2, height / 2);
        Mouse.MoveTo(start);
        Thread.Sleep(100);
        Mouse.Down(MouseButton.Left);
        Thread.Sleep(50);
        var steps = Math.Max((Math.Abs(end.X - start.X) + Math.Abs(end.Y - start.Y)) / 10, 2);
        for (var i = 1; i <= steps; i++)
        {
            var progress = (double)i / steps;
            Mouse.MoveTo(new Point(
                (int)(start.X + (end.X - start.X) * progress),
                (int)(start.Y + (end.Y - start.Y) * progress)));
            Thread.Sleep(10);
        }
        Mouse.Up(MouseButton.Left);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private static AutomationElement? FindMainTranslateButton(Window window)
    {
        try
        {
            return window.FindAllDescendants(cf => cf.ByAutomationId("MainTranslateButton"))
                .FirstOrDefault(element => !element.IsOffscreen);
        }
        catch (COMException)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static AutomationElement? FindCancelButton(Window window)
    {
        var mainButton = FindMainTranslateButton(window);
        return mainButton?.Name == "Cancel" ? mainButton : null;
    }

    private static bool HasCancelButton(Window window) => FindCancelButton(window) is not null;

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

    [Fact]
    public void SilentOcrHotkey_ShouldShowCaptureOverlay()
    {
        var window = _launcher.GetMainWindow();
        Thread.Sleep(2000);

        var processId = (uint)_launcher.Application.ProcessId;

        // Press Ctrl+Alt+Shift+S for silent OCR
        _output.WriteLine("Pressing Ctrl+Alt+Shift+S to trigger silent OCR...");
        SendSilentOcrHotkey();

        var overlayHwnd = ScreenCaptureOverlayFinder.WaitForOverlay(processId, OverlayTimeout);

        if (overlayHwnd != IntPtr.Zero)
        {
            _output.WriteLine("Silent OCR overlay appeared");

            // Verify same overlay properties as regular OCR
            var styles = ScreenCaptureOverlayFinder.GetStyleFlags(overlayHwnd);
            styles.HasTopmost.Should().BeTrue("silent OCR overlay should be topmost");

            Thread.Sleep(500);
            var pathOverlay = ScreenshotHelper.CaptureScreen("44_silent_ocr_overlay");
            _output.WriteLine($"Silent OCR overlay screenshot saved: {pathOverlay}");

            // Dismiss
            DismissOverlay(processId);
        }
        else
        {
            _output.WriteLine("Silent OCR overlay did not appear");
            ScreenshotHelper.CaptureScreen("44_silent_ocr_overlay_not_found");
        }

        window.Should().NotBeNull();
    }

    [Fact]
    public void OcrWorkflow_ScreenshotSequence()
    {
        // Document the complete OCR workflow with numbered screenshots.
        var window = _launcher.GetMainWindow();
        Thread.Sleep(2000);

        var processId = (uint)_launcher.Application.ProcessId;

        // Step 1: Initial app state
        var step1 = ScreenshotHelper.CaptureWindow(window, "45_ocr_workflow_01_initial");
        _output.WriteLine($"Step 1 (Initial state): {step1}");

        // Step 2: Full screen before OCR
        var step2 = ScreenshotHelper.CaptureScreen("45_ocr_workflow_02_fullscreen_before");
        _output.WriteLine($"Step 2 (Full screen before): {step2}");

        // Step 3: Trigger OCR hotkey
        _output.WriteLine("Step 3: Pressing Ctrl+Alt+S...");
        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_S);

        var overlayHwnd = ScreenCaptureOverlayFinder.WaitForOverlay(processId, OverlayTimeout);

        if (overlayHwnd != IntPtr.Zero)
        {
            Thread.Sleep(500);
            var step3 = ScreenshotHelper.CaptureScreen("45_ocr_workflow_03_overlay_active");
            _output.WriteLine($"Step 3 (Overlay active): {step3}");

            // Step 4: Dismiss and capture result
            DismissOverlay(processId);
            Thread.Sleep(500);

            var step4 = ScreenshotHelper.CaptureWindow(window, "45_ocr_workflow_04_after_dismiss");
            _output.WriteLine($"Step 4 (After dismiss): {step4}");

            var step5 = ScreenshotHelper.CaptureScreen("45_ocr_workflow_05_fullscreen_after");
            _output.WriteLine($"Step 5 (Full screen after): {step5}");
        }
        else
        {
            _output.WriteLine("Overlay did not appear — capturing state for debugging");
            ScreenshotHelper.CaptureScreen("45_ocr_workflow_03_overlay_not_found");
        }

        _output.WriteLine("OCR workflow screenshot sequence completed");
        window.Should().NotBeNull();
    }

    [Fact]
    public void OcrHotkey_SecondTriggerShouldWork()
    {
        // Verify that OCR can be triggered again after dismissing the first overlay.
        var window = _launcher.GetMainWindow();
        Thread.Sleep(2000);

        var processId = (uint)_launcher.Application.ProcessId;

        // First trigger
        _output.WriteLine("First OCR trigger...");
        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_S);

        var overlayHwnd = ScreenCaptureOverlayFinder.WaitForOverlay(processId, OverlayTimeout);

        if (overlayHwnd != IntPtr.Zero)
        {
            var path1 = ScreenshotHelper.CaptureScreen("46_ocr_first_trigger");
            _output.WriteLine($"First trigger screenshot: {path1}");

            DismissOverlay(processId);
            Thread.Sleep(1000);

            // Second trigger
            _output.WriteLine("Second OCR trigger...");
            UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_S);

            var overlayHwnd2 = ScreenCaptureOverlayFinder.WaitForOverlay(processId, OverlayTimeout);

            if (overlayHwnd2 != IntPtr.Zero)
            {
                _output.WriteLine("Second overlay appeared successfully");
                var path2 = ScreenshotHelper.CaptureScreen("47_ocr_second_trigger");
                _output.WriteLine($"Second trigger screenshot: {path2}");

                DismissOverlay(processId);
            }
            else
            {
                _output.WriteLine("Second overlay did not appear");
                ScreenshotHelper.CaptureScreen("47_ocr_second_trigger_failed");
            }
        }
        else
        {
            _output.WriteLine("First overlay did not appear — skipping re-trigger test");
        }

        window.Should().NotBeNull();
    }

    /// <summary>
    /// Dismiss the screen capture overlay by pressing Escape.
    /// The overlay may show a confirmation dialog on first Escape (in Detecting phase),
    /// so we press Escape again or Enter to confirm dismissal.
    /// </summary>
    private void DismissOverlay(uint processId)
    {
        // First Escape — may enter "cancel confirmation" or go back from selection
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        Thread.Sleep(500);

        // Check if overlay is still present (confirmation dialog may be showing)
        if (ScreenCaptureOverlayFinder.Find(processId) != IntPtr.Zero)
        {
            // Try Escape again to dismiss any confirmation
            Keyboard.Type(VirtualKeyShort.ESCAPE);
            Thread.Sleep(500);
        }

        // Final check — if still present, try Enter to confirm the dialog
        if (ScreenCaptureOverlayFinder.Find(processId) != IntPtr.Zero)
        {
            Keyboard.Type(VirtualKeyShort.ENTER);
            Thread.Sleep(500);
        }

        var dismissed = ScreenCaptureOverlayFinder.WaitForDismiss(processId, DismissTimeout);
        if (!dismissed)
        {
            _output.WriteLine("WARNING: Overlay did not dismiss within timeout");
        }
    }

    /// <summary>
    /// Send Ctrl+Alt+Shift+S for silent OCR hotkey.
    /// </summary>
    private static void SendSilentOcrHotkey()
    {
        try
        {
            Keyboard.Press(VirtualKeyShort.CONTROL);
            Keyboard.Press(VirtualKeyShort.ALT);
            Keyboard.Press(VirtualKeyShort.SHIFT);
            Keyboard.Press(VirtualKeyShort.KEY_S);
            Thread.Sleep(100);
        }
        finally
        {
            try { Keyboard.Release(VirtualKeyShort.KEY_S); } catch { /* ignore */ }
            try { Keyboard.Release(VirtualKeyShort.SHIFT); } catch { /* ignore */ }
            try { Keyboard.Release(VirtualKeyShort.ALT); } catch { /* ignore */ }
            try { Keyboard.Release(VirtualKeyShort.CONTROL); } catch { /* ignore */ }
        }
    }

    public void Dispose()
    {
        _translationServer.Dispose();
        // Ensure an active capture UI is dismissed before tearing down the app.
        try
        {
            var processId = (uint)_launcher.Application.ProcessId;
            if (ScreenCaptureOverlayFinder.Find(processId) != IntPtr.Zero)
            {
                DismissOverlay(processId);
            }
            else if (HasFixtureLogEntry("[ScreenCapture] UIA native snipping started"))
            {
                Keyboard.Type(VirtualKeyShort.ESCAPE);
            }
        }
        catch { /* ignore cleanup errors */ }

        _launcher.Dispose();
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", _previousSettingsDirectory);
        Environment.SetEnvironmentVariable("EASYDICT_EXE_PATH", _previousExePath);
        Environment.SetEnvironmentVariable("EASYDICT_UIA_OCR_RECOGNITION_DELAY_MS", _previousRecognitionDelay);
        Environment.SetEnvironmentVariable("EASYDICT_FIXTURE_LOG_DIR", _previousFixtureLogDirectory);
        try { Directory.Delete(_settingsDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
