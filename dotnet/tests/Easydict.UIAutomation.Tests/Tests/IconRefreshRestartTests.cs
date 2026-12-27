using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.UIAutomation.Tests.Tests;

[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public sealed class IconRefreshRestartTests
{
    private readonly ITestOutputHelper _output;

    public IconRefreshRestartTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void TrayIconChange_AppliesWithoutRestartingOrLosingInputDraft()
    {
        using var settings = new SettingsFixture();
        using var launcher = new AppLauncher();
        launcher.LaunchAuto(TimeSpan.FromSeconds(45));
        var mainWindow = launcher.GetMainWindow();
        var processId = launcher.Application.ProcessId;
        const string draft = "Keep this draft while changing the tray icon";

        var input = WaitFor(mainWindow, "InputTextBox").AsTextBox();
        input.Patterns.Value.Pattern.SetValue(draft);
        mainWindow.SetForeground();
        Invoke(WaitFor(mainWindow, "SettingsButton"));
        Invoke(WaitFor(mainWindow, "SettingsTab_Labs"));

        var trayIconOption = WaitFor(mainWindow, "TrayIconOptionE");
        if (trayIconOption.Patterns.ScrollItem.IsSupported)
            trayIconOption.Patterns.ScrollItem.Pattern.ScrollIntoView();
        if (trayIconOption.Patterns.SelectionItem.IsSupported)
            trayIconOption.Patterns.SelectionItem.Pattern.Select();
        else
            Invoke(trayIconOption);
        Invoke(WaitFor(mainWindow, "SaveButton"));

        Retry.WhileFalse(
                () =>
                {
                    try
                    {
                        using var savedSettings = JsonDocument.Parse(File.ReadAllText(settings.SettingsPath));
                        return savedSettings.RootElement.TryGetProperty("TrayIconId", out var trayIconId) &&
                               string.Equals(trayIconId.GetString(), "e", StringComparison.Ordinal);
                    }
                    catch (IOException)
                    {
                        return false;
                    }
                    catch (JsonException)
                    {
                        return false;
                    }
                },
                TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(100))
            .Result.Should().BeTrue(
                "the asynchronous Save handler must persist TrayIconId before the test inspects the settings file");

        var saveConfirmationButton = Retry.WhileNull(
                () => mainWindow.FindFirstDescendant(cf => cf.ByName("OK")),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromMilliseconds(100))
            .Result;
        saveConfirmationButton.Should().NotBeNull("saving a tray-only change must show its confirmation dialog");
        Invoke(saveConfirmationButton!);
        Retry.WhileTrue(
                () => mainWindow.FindFirstDescendant(cf => cf.ByName("OK")) is not null,
                TimeSpan.FromSeconds(10),
                TimeSpan.FromMilliseconds(100))
            .Success.Should().BeTrue("the save confirmation must close before navigating behind it");

        Retry.WhileFalse(
                () => GetAppProcesses().Any(process => process.Id == processId),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromMilliseconds(100))
            .Result.Should().BeTrue("a tray-only icon change must leave the current process running");
        GetAppProcesses().Select(process => process.Id).Should().Contain(processId);
        Invoke(WaitFor(mainWindow, "BackButton"));
        WaitFor(mainWindow, "InputTextBox").AsTextBox().Text.Should().Be(draft,
            "saving a tray icon must preserve the unsent input draft");
    }

    [Fact]
    public void AppIconChange_ExitsOldProcessAfterHiddenFloatingWindows()
    {
        using var dpi = new PerMonitorDpiScope();
        using var settings = new SettingsFixture();
        var baselineProcessIds = GetAppProcesses().Select(process => process.Id).ToHashSet();
        using var launcher = new AppLauncher();
        launcher.LaunchAuto(TimeSpan.FromSeconds(45));
        var mainWindow = launcher.GetMainWindow();
        Thread.Sleep(2000);
        var oldProcessId = launcher.Application.ProcessId;
        var spawnedProcessIds = new HashSet<int>();

        try
        {
            mainWindow.SetForeground();
            ShowAndHideWindow("Mini", VirtualKeyShort.KEY_M);
            ShowAndHideWindow("Fixed", VirtualKeyShort.KEY_F);
            var mainWindowHandle = mainWindow.Properties.NativeWindowHandle.Value;
            GetWindowRect(mainWindowHandle, out var initialBounds).Should().BeTrue();
            GetMonitorWorkArea(mainWindowHandle, out var workArea).Should().BeTrue();
            var windowDpi = GetDpiForWindow(mainWindowHandle);
            var scaleFactor = windowDpi / 96d;
            var minimumWidth = (int)Math.Ceiling(400 * scaleFactor);
            var minimumHeight = (int)Math.Ceiling(500 * scaleFactor);
            var requestedWidth = SelectTargetDimension(
                workArea.Width, minimumWidth, 1100, 0.8, initialBounds.Width);
            var requestedHeight = SelectTargetDimension(
                workArea.Height, minimumHeight, 900, 0.8, initialBounds.Height);

            mainWindow.Patterns.Transform.IsSupported.Should().BeTrue("the main window should be resizable");
            mainWindow.Patterns.Transform.Pattern.CanResize.Value.Should().BeTrue();
            mainWindow.Patterns.Transform.Pattern.Resize(requestedWidth, requestedHeight);
            var resizeCompleted = Retry.WhileTrue(
                () => Math.Abs(mainWindow.BoundingRectangle.Width - requestedWidth) > 5 ||
                      Math.Abs(mainWindow.BoundingRectangle.Height - requestedHeight) > 5,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromMilliseconds(100));
            var expectedBounds = mainWindow.BoundingRectangle;
            var expectedBoundsAvailable = GetWindowRect(mainWindowHandle, out var resizedPhysicalBounds);
            var widthChanged = expectedBoundsAvailable && Math.Abs(resizedPhysicalBounds.Width - initialBounds.Width) >= 20;
            var heightChanged = expectedBoundsAvailable && Math.Abs(resizedPhysicalBounds.Height - initialBounds.Height) >= 20;
            _output.WriteLine(
                $"Resize diagnostics: workArea={workArea}, dpi={windowDpi}, dpiMinimum={minimumWidth}x{minimumHeight}, " +
                $"requestedTarget={requestedWidth}x{requestedHeight}, " +
                $"initialBounds={initialBounds}, measuredBounds={(expectedBoundsAvailable ? resizedPhysicalBounds.ToString() : "unavailable")}, " +
                $"uiAutomationBounds={expectedBounds}, dpi={windowDpi}, resizeSettled={resizeCompleted.Success}");
            resizeCompleted.Success.Should().BeTrue("the requested size should settle before restart");
            widthChanged.Should().BeTrue("the test must change the window width from its initial size before checking restoration");
            heightChanged.Should().BeTrue("the test must change the window height from its initial size before checking restoration");

            mainWindow.SetForeground();
            Invoke(WaitFor(mainWindow, "SettingsButton"));
            Invoke(WaitFor(mainWindow, "SettingsTab_General"));
            var closeToBackground = WaitFor(mainWindow, "CloseToBackgroundToggle");
            closeToBackground.Patterns.Toggle.Pattern.ToggleState.Value.Should().Be(FlaUI.Core.Definitions.ToggleState.Off);
            closeToBackground.Patterns.Toggle.Pattern.Toggle();
            WaitFor(mainWindow, "AppIconCombo").AsComboBox().Select(1);
            using var oldProcess = Process.GetProcessById(oldProcessId);
            Invoke(WaitFor(mainWindow, "SaveButton"));

            var oldProcessExited = Retry.WhileFalse(
                    () => oldProcess.HasExited,
                    TimeSpan.FromSeconds(45),
                    TimeSpan.FromMilliseconds(100))
                .Result;
            if (!oldProcessExited)
            {
                _output.WriteLine($"Restart log ({settings.LogPath}):");
                if (File.Exists(settings.LogPath)) _output.WriteLine(File.ReadAllText(settings.LogPath));
                foreach (var window in launcher.Application.GetAllTopLevelWindows(launcher.Automation))
                {
                    var hwnd = window.Properties.NativeWindowHandle.Value;
                    _output.WriteLine(
                        $"Window pid={window.Properties.ProcessId.Value} title='{window.Title}' hwnd=0x{hwnd:X} " +
                        $"exists={IsWindow(hwnd)} visible={IsWindowVisible(hwnd)}");
                }
            }
            oldProcessExited.Should().BeTrue("the restart helper must wait for full cleanup and the old PID must exit");

            Retry.WhileFalse(
                    () => GetAppProcesses().Any(process => process.Id != oldProcessId),
                    TimeSpan.FromSeconds(15),
                    TimeSpan.FromMilliseconds(100))
                .Result.Should().BeTrue("the saved icon change must start one replacement process");

            var activeProcesses = GetAppProcesses();
            spawnedProcessIds.UnionWith(activeProcesses.Select(process => process.Id).Where(id => !baselineProcessIds.Contains(id)));
            activeProcesses.Should().ContainSingle("only one Easydict process may remain after icon refresh");
            activeProcesses[0].Id.Should().NotBe(oldProcessId);
            using var replacementProcess = activeProcesses[0];
            var replacementWindowReady = Retry.WhileFalse(
                () =>
                {
                    replacementProcess.Refresh();
                    return replacementProcess.MainWindowHandle != IntPtr.Zero;
                },
                TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(100));
            replacementWindowReady.Success.Should().BeTrue("the replacement should restore its main window");
            replacementProcess.Refresh();
            var restoredBoundsAvailable = GetWindowRect(replacementProcess.MainWindowHandle, out var restoredBounds);
            _output.WriteLine(
                $"Window restore diagnostics: workArea={workArea}, requestedTarget={requestedWidth}x{requestedHeight}, " +
                $"expectedBounds={expectedBounds}, measuredBounds={(restoredBoundsAvailable ? restoredBounds.ToString() : "unavailable")}, dpi={windowDpi}");
            restoredBoundsAvailable.Should().BeTrue("the replacement window bounds should be measurable");
            Math.Abs(restoredBounds.Width - expectedBounds.Width).Should().BeLessThan(16,
                "the resized width must be saved before icon restart cleanup");
            Math.Abs(restoredBounds.Height - expectedBounds.Height).Should().BeLessThan(16,
                "the resized height must be saved before icon restart cleanup");
        }
        finally
        {
            spawnedProcessIds.UnionWith(GetAppProcesses().Select(process => process.Id).Where(id => !baselineProcessIds.Contains(id)));
            foreach (var processId in spawnedProcessIds)
            {
                try
                {
                    using var process = Process.GetProcessById(processId);
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (ArgumentException)
                {
                    // The replacement exited while the test was cleaning up.
                }
            }
        }

        void ShowAndHideWindow(string name, VirtualKeyShort key)
        {
            UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, key);
            var candidate = Retry.WhileNull(
                    () => UITestHelper.FindSecondaryWindow(
                        launcher.Application, launcher.Automation, name, _output),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromMilliseconds(100))
                .Result;
            candidate.Should().NotBeNull($"the {name} window should open through its registered hotkey");
            candidate!.SetForeground();
            Retry.WhileFalse(
                    () => IsWindowVisible(candidate.Properties.NativeWindowHandle.Value),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromMilliseconds(100))
                .Result.Should().BeTrue($"the {name} window should be visible before hiding it");

            UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, key);
            var hwnd = candidate.Properties.NativeWindowHandle.Value;
            Retry.WhileTrue(
                    () => IsWindowVisible(hwnd),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromMilliseconds(100))
                .Result.Should().BeTrue($"the {name} window should be hidden before restart");
            IsWindow(hwnd).Should().BeTrue($"the {name} window should remain created while hidden");
        }
    }

    [Fact]
    public void SelectTargetDimension_WhenInitialMatchesCap_ChoosesLegalDifferentSize()
    {
        SelectTargetDimension(1920, 400, 1100, 0.8, 1100).Should().Be(1080);
    }

    [Theory]
    [InlineData(720, 750, 900, 700)]
    [InlineData(1200, 1000, 900, 800)]
    public void SelectTargetDimension_WhenDpiMinimumHasNoLegalInterval_ReportsBounds(
        int workAreaDimension,
        int minimumPhysicalDimension,
        int cap,
        int initialDimension)
    {
        Action select = () => SelectTargetDimension(
            workAreaDimension, minimumPhysicalDimension, cap, 0.8, initialDimension);

        select.Should().Throw<InvalidOperationException>()
            .WithMessage($"*workArea={workAreaDimension}*minimum={minimumPhysicalDimension}*cap={cap}*");
    }

    private static int SelectTargetDimension(
        int workAreaDimension,
        int minimumPhysicalDimension,
        int cap,
        double workAreaRatio,
        int initialDimension)
    {
        var minimum = minimumPhysicalDimension;
        var maximum = Math.Min(workAreaDimension, cap);
        if (minimum > maximum)
        {
            throw new InvalidOperationException(
                $"Cannot select a resize target because the DPI minimum exceeds the capped work area. " +
                $"workArea={workAreaDimension}, minimum={minimum}, cap={cap}, maximum={maximum}, initial={initialDimension}.");
        }

        var preferred = Math.Clamp((int)Math.Floor(workAreaDimension * workAreaRatio), minimum, maximum);
        const int minimumChange = 20;
        if (Math.Abs(preferred - initialDimension) >= minimumChange)
            return preferred;

        var candidates = new List<int>(2);
        var leftMaximum = Math.Min(maximum, initialDimension - minimumChange);
        if (leftMaximum >= minimum)
            candidates.Add(Math.Clamp(preferred, minimum, leftMaximum));

        var rightMinimum = Math.Max(minimum, initialDimension + minimumChange);
        if (rightMinimum <= maximum)
            candidates.Add(Math.Clamp(preferred, rightMinimum, maximum));

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                $"Cannot select a legal resize target at least {minimumChange}px from the initial dimension. " +
                $"workArea={workAreaDimension}, minimum={minimum}, maximum={maximum}, " +
                $"initial={initialDimension}, preferred={preferred}.");
        }

        return candidates.MinBy(candidate => Math.Abs(candidate - preferred));
    }

    private static AutomationElement WaitFor(Window window, string automationId)
    {
        var result = Retry.WhileNull(
                () => window.FindFirstDescendant(cf => cf.ByAutomationId(automationId)),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromMilliseconds(100))
            .Result;
        result.Should().NotBeNull($"{automationId} should be available");
        return result!;
    }

    private static void Invoke(AutomationElement element)
    {
        if (element.Patterns.Invoke.IsSupported)
        {
            element.Patterns.Invoke.Pattern.Invoke();
        }
        else
        {
            element.Click();
        }
    }

    private static Process[] GetAppProcesses() => Process.GetProcessesByName("Easydict.WinUI");

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out WindowRect rect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private static bool GetMonitorWorkArea(nint hwnd, out WindowRect workArea)
    {
        var monitorInfo = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        var success = GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitorInfo);
        workArea = monitorInfo.WorkArea;
        return success;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public WindowRect MonitorArea;
        public WindowRect WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;

        public override string ToString() =>
            $"({Left},{Top})-({Right},{Bottom}) {Width}x{Height}";
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);

    private sealed class SettingsFixture : IDisposable
    {
        private readonly string? _previousSettingsDirectory = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        private readonly string? _previousExePath = Environment.GetEnvironmentVariable("EASYDICT_EXE_PATH");
        private readonly string? _previousInstanceId = Environment.GetEnvironmentVariable("EASYDICT_UIA_INSTANCE_ID");
        private readonly string? _previousFixtureLogDirectory = Environment.GetEnvironmentVariable("EASYDICT_FIXTURE_LOG_DIR");

        public string LogPath { get; private set; } = string.Empty;
        public string SettingsPath { get; private set; } = string.Empty;

        public SettingsFixture()
        {
            var exePath = _previousExePath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                var projectRoot = FindProjectRoot();
                exePath = Path.Combine(
                    projectRoot,
                    "src",
                    "Easydict.WinUI",
                    "bin",
                    "x64",
                    "Release",
                    "net10.0-windows10.0.22621.0",
                    "win-x64",
                    "Easydict.WinUI.exe");
            }
            File.Exists(exePath).Should().BeTrue($"the built app should exist at {exePath}");
            var directory = Path.Combine(Path.GetTempPath(), "Easydict.IconRestart.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            SettingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new
            {
                UILanguage = "en-US",
                AppTheme = "Light",
                AppIconId = "default",
                CloseToBackground = false,
                EnableShowWindowHotkey = false,
                EnableTranslateSelectionHotkey = false,
                EnableShowMiniWindowHotkey = true,
                ShowMiniWindowHotkey = "Ctrl+Alt+M",
                EnableShowFixedWindowHotkey = true,
                ShowFixedWindowHotkey = "Ctrl+Alt+F",
                EnableOcrTranslateHotkey = false,
                EnableSilentOcrHotkey = false,
                MouseSelectionTranslate = false,
            }));

            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", directory);
            Environment.SetEnvironmentVariable("EASYDICT_EXE_PATH", exePath);
            Environment.SetEnvironmentVariable("EASYDICT_UIA_INSTANCE_ID", Guid.NewGuid().ToString("N"));
            var logDirectory = Path.Combine(directory, "logs");
            LogPath = Path.Combine(logDirectory, "debug.log");
            Environment.SetEnvironmentVariable("EASYDICT_FIXTURE_LOG_DIR", logDirectory);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", _previousSettingsDirectory);
            Environment.SetEnvironmentVariable("EASYDICT_EXE_PATH", _previousExePath);
            Environment.SetEnvironmentVariable("EASYDICT_UIA_INSTANCE_ID", _previousInstanceId);
            Environment.SetEnvironmentVariable("EASYDICT_FIXTURE_LOG_DIR", _previousFixtureLogDirectory);
        }

        private static string FindProjectRoot()
        {
            var current = AppDomain.CurrentDomain.BaseDirectory;
            while (!string.IsNullOrEmpty(current))
            {
                if (File.Exists(Path.Combine(current, "Easydict.Win32.sln"))) return current;
                current = Path.GetDirectoryName(current);
            }

            throw new DirectoryNotFoundException("Could not locate Easydict.Win32.sln from the test directory.");
        }
    }
}
