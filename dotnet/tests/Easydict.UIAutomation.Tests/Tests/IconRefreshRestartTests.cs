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
    public void AppIconChange_ExitsOldProcessAfterHiddenFloatingWindows()
    {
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
            ResizeMainWindow(mainWindow, 1100, 900);
            var expectedBounds = mainWindow.BoundingRectangle;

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
            GetWindowRect(replacementProcess.MainWindowHandle, out var restoredBounds).Should().BeTrue();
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

    private static void ResizeMainWindow(Window window, double width, double height)
    {
        window.Patterns.Transform.IsSupported.Should().BeTrue("the main window should be resizable");
        window.Patterns.Transform.Pattern.CanResize.Value.Should().BeTrue();
        window.Patterns.Transform.Pattern.Resize(width, height);
        var resizeCompleted = Retry.WhileTrue(
            () => Math.Abs(window.BoundingRectangle.Width - width) > 5 ||
                  Math.Abs(window.BoundingRectangle.Height - height) > 5,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(100));
        resizeCompleted.Success.Should().BeTrue("the requested size should settle before restart");
    }

    private static Process[] GetAppProcesses() => Process.GetProcessesByName("Easydict.WinUI");

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out WindowRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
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
            File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new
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
