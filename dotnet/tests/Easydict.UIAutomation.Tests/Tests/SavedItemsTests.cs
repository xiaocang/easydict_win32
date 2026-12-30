using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FluentAssertions;
using FlaUI.Core.Tools;
using System.Runtime.InteropServices;
using System.Text.Json;
using FlaUI.Core.WindowsAPI;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.UIAutomation.Tests.Tests;

[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public sealed class SavedItemsTests : IDisposable
{
    private readonly AppLauncher _launcher;
    private readonly ITestOutputHelper _output;
    private readonly string? _previousSettingsDirectory;

    public SavedItemsTests(ITestOutputHelper output)
    {
        _output = output;
        _previousSettingsDirectory = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR");
        var settingsDirectory = Path.Combine(Path.GetTempPath(), "Easydict.SavedItems.UIA", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(settingsDirectory);
        File.WriteAllText(Path.Combine(settingsDirectory, "settings.json"), JsonSerializer.Serialize(new
        {
            UILanguage = "en-US", AppTheme = "Light", QuickStartAutoShowPending = false,
            EnableShowMiniWindowHotkey = true, EnableShowFixedWindowHotkey = true,
            EnableShowWindowHotkey = false, EnableTranslateSelectionHotkey = false,
            EnableOcrTranslateHotkey = false, EnableSilentOcrHotkey = false,
            ClipboardMonitoring = false, MouseSelectionTranslate = false, HoverWordLookupEnabled = false
        }));
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", settingsDirectory);
        _launcher = new AppLauncher();
        _launcher.LaunchAuto(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void MainHistoryEntry_OpensHistorySection()
    {
        var window = _launcher.GetMainWindow();
        var transform = window.Patterns.Transform.PatternOrDefault;
        transform.Should().NotBeNull("the Main window must support wide-layout verification");
        transform!.Move(40, 40);
        transform.Resize(1000, 700);
        window.SetForeground();
        Thread.Sleep(500);
        var historyButton = Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "HistoryButton"),
            TimeSpan.FromSeconds(15)).Result;
        historyButton.Should().NotBeNull("the Main window exposes the History entry");
        UITestHelper.FindByAutomationIdOrName(window, "SavedItemsMoreButton")
            .Should().BeNull("wide Main uses direct History and Favorites buttons");
        if (historyButton!.Patterns.Invoke.PatternOrDefault is { } invoke)
            invoke.Invoke();
        else
            historyButton.Click();

        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "SavedItemsSearchBox"),
            TimeSpan.FromSeconds(15)).Result.Should().NotBeNull();
        var title = Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "SavedItemsPageTitle"),
            TimeSpan.FromSeconds(10)).Result;
        title!.Properties.HelpText.ValueOrDefault.Should().Be("SavedItemsSection:History");
        UITestHelper.FindByAutomationIdOrName(window, "SavedItemsFilterButton").Should().NotBeNull();
        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "SavedItemsEmptyStateText"),
            TimeSpan.FromSeconds(10)).Result.Should().NotBeNull("an empty database shows the native empty state");
        (UITestHelper.FindByAutomationIdOrName(window, "SavedItemsHistoryKindTabs") ??
         UITestHelper.FindByAutomationIdOrName(window, "SavedItemsHistoryKindCombo"))
            .Should().NotBeNull("categories remain reachable at the available list width in every language");
        UITestHelper.FindByAutomationIdOrName(window, "SavedItemsBackButton")
            .Should().NotBeNull("saved-items navigation exposes a deterministic Back action");
        var screenshot = ScreenshotHelper.CaptureWindow(window, "saved_items_history_empty_fluent2");
        File.Exists(screenshot).Should().BeTrue("the History surface should be capturable for visual review");
        _output.WriteLine($"History screenshot saved: {screenshot}");
    }

    [Fact]
    public void MainFavoritesEntry_OpensFavoritesSection()
    {
        var window = _launcher.GetMainWindow();
        var transform = window.Patterns.Transform.PatternOrDefault;
        transform.Should().NotBeNull("the Main window must support wide-layout verification");
        transform!.Move(40, 40);
        transform.Resize(1000, 700);
        window.SetForeground();
        Thread.Sleep(500);
        var favoritesButton = Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "FavoritesButton"),
            TimeSpan.FromSeconds(15)).Result;
        favoritesButton.Should().NotBeNull("the Main window exposes the Favorites entry");
        if (favoritesButton!.Patterns.Invoke.PatternOrDefault is { } invoke)
            invoke.Invoke();
        else
            favoritesButton.Click();

        var title = Retry.WhileNull(
            () =>
            {
                var candidate = UITestHelper.FindByAutomationIdOrName(window, "SavedItemsPageTitle");
                return candidate?.Properties.HelpText.ValueOrDefault == "SavedItemsSection:Favorites" ? candidate : null;
            },
            TimeSpan.FromSeconds(15)).Result;
        title.Should().NotBeNull("the Favorites entry opens the Favorites-specific saved-items section");
        _output.WriteLine("The Main Favorites entry opened the native Favorites section.");
        var savedItemsList = Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "SavedItemsList"),
            TimeSpan.FromSeconds(3)).Result;
        var firstItem = savedItemsList?.FindFirstDescendant(
            cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.ListItem));
        if (firstItem is not null)
        {
            firstItem.Click();
            Retry.WhileNull(
                () => UITestHelper.FindByAutomationIdOrName(window, "SavedItemsDetailSourceText"),
                TimeSpan.FromSeconds(10)).Result.Should().NotBeNull();
        }

        var screenshot = ScreenshotHelper.CaptureWindow(window, "saved_items_favorites_fluent2");
        File.Exists(screenshot).Should().BeTrue("the Favorites surface should be capturable for visual review");
        _output.WriteLine($"Favorites screenshot saved: {screenshot}");
    }

    [Fact]
    public void NarrowHistory_UsesCompactSelectorAndSinglePaneLayout()
    {
        var window = _launcher.GetMainWindow();
        var transform = window.Patterns.Transform.PatternOrDefault;
        transform.Should().NotBeNull("the Main window must support responsive resize verification");
        transform!.Move(40, 40);
        transform.Resize(400, 800);
        window.SetForeground();
        Thread.Sleep(500);

        UITestHelper.FindByAutomationIdOrName(window, "HistoryButton")
            .Should().BeNull("compact Main moves History into the More menu");
        UITestHelper.FindByAutomationIdOrName(window, "FavoritesButton")
            .Should().BeNull("compact Main moves Favorites into the More menu");
        var moreButton = Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "SavedItemsMoreButton"),
            TimeSpan.FromSeconds(10)).Result;
        moreButton.Should().NotBeNull("compact Main exposes the SavedItems More menu");
        if (moreButton!.Patterns.Invoke.PatternOrDefault is { } moreInvoke)
            moreInvoke.Invoke();
        else
            moreButton.Click();

        var compactHistoryItem = Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "CompactHistoryMenuItem"),
            TimeSpan.FromSeconds(5)).Result;
        var compactFavoritesItem = UITestHelper.FindByAutomationIdOrName(window, "CompactFavoritesMenuItem");
        compactHistoryItem.Should().NotBeNull();
        compactFavoritesItem.Should().NotBeNull("the compact menu exposes both SavedItems destinations");
        if (compactHistoryItem!.Patterns.Invoke.PatternOrDefault is { } historyInvoke)
            historyInvoke.Invoke();
        else
            compactHistoryItem.Click();

        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "SavedItemsHistoryKindCombo"),
            TimeSpan.FromSeconds(10)).Result.Should().NotBeNull("sub-720-DIP history uses the compact selector");
        UITestHelper.FindByAutomationIdOrName(window, "SavedItemsDetail")
            .Should().BeNull("the detail pane stays collapsed until a narrow-list item is opened");
        var screenshot = ScreenshotHelper.CaptureWindow(window, "saved_items_history_compact_fluent2");
        File.Exists(screenshot).Should().BeTrue("the compact History surface should be capturable for visual review");
        _output.WriteLine($"Compact History screenshot saved: {screenshot}");
        var returnButton = UITestHelper.FindByAutomationIdOrName(window, "SavedItemsReturnToTranslationButton");
        returnButton.Should().NotBeNull("the labeled return action remains visible when the navigation rail is hidden");
        if (returnButton!.Patterns.Invoke.PatternOrDefault is { } returnInvoke)
            returnInvoke.Invoke();
        else
            returnButton.Click();
        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "SavedItemsMoreButton"),
            TimeSpan.FromSeconds(10)).Result.Should().NotBeNull("returning restores the translation page");
    }

    [Fact]
    public void MiniAndFixedHotkeysUseSharedMainWindowForSavedItemsNavigation()
    {
        var mainWindow = _launcher.GetMainWindow();
        var mainHandle = mainWindow.Properties.NativeWindowHandle.Value;
        var transform = mainWindow.Patterns.Transform.PatternOrDefault;
        transform.Should().NotBeNull("the shared Main window must support wide-layout verification");
        transform!.Resize(1000, 700);
        ShowWindowAsync(mainHandle, 6).Should().BeTrue("the Mini shortcut must start from a minimized Main window");
        Retry.WhileFalse(() => IsIconic(mainHandle), TimeSpan.FromSeconds(5)).Result.Should().BeTrue();

        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_M);
        Retry.WhileFalse(() => !IsIconic(mainHandle), TimeSpan.FromSeconds(10)).Result
            .Should().BeTrue("Mini restores the shared Main window when it is minimized");
        var miniWindow = _launcher.GetMainWindow();
        miniWindow.Properties.NativeWindowHandle.Value.Should().Be(mainHandle,
            "Mini hotkeys use the shared Main HWND in single-window mode");
        miniWindow.SetForeground();
        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(miniWindow, "HistoryButton"),
            TimeSpan.FromSeconds(10)).Result.Should().NotBeNull(
                "shared Main exposes its direct History entry at wide width");
        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(miniWindow, "FavoritesButton"),
            TimeSpan.FromSeconds(10)).Result.Should().NotBeNull(
                "shared Main exposes its direct Favorites entry at wide width");
        UITestHelper.FindByAutomationIdOrName(miniWindow, "SavedItemsList").Should().BeNull();

        var historyButton = UITestHelper.FindByAutomationIdOrName(miniWindow, "HistoryButton");
        if (historyButton!.Patterns.Invoke.PatternOrDefault is { } historyInvoke)
            historyInvoke.Invoke();
        else
            historyButton.Click();
        Retry.WhileNull(
            () =>
            {
                var title = UITestHelper.FindByAutomationIdOrName(mainWindow, "SavedItemsPageTitle");
                return title?.Properties.HelpText.ValueOrDefault == "SavedItemsSection:History" ? title : null;
            },
            TimeSpan.FromSeconds(15)).Result.Should().NotBeNull(
                "the shared Main history entry opens the History section");

        var returnToTranslation = Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(mainWindow, "SavedItemsReturnToTranslationButton"),
            TimeSpan.FromSeconds(10)).Result;
        returnToTranslation.Should().NotBeNull("the Fixed restoration check starts from the Main translation page");
        if (returnToTranslation!.Patterns.Invoke.PatternOrDefault is { } returnInvoke)
            returnInvoke.Invoke();
        else
            returnToTranslation.Click();
        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(mainWindow, "InputTextBox"),
            TimeSpan.FromSeconds(15)).Result.Should().NotBeNull("returning restores Main translation controls");

        mainWindow.SetForeground();
        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_F);
        Retry.WhileTrue(() => IsWindowVisible(mainHandle), TimeSpan.FromSeconds(5)).Result
            .Should().BeTrue("Fixed toggles the visible shared Main window off");
        UITestHelper.SendHotkey(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_F);
        Retry.WhileFalse(() => IsWindowVisible(mainHandle) && !IsIconic(mainHandle), TimeSpan.FromSeconds(10)).Result
            .Should().BeTrue("the next Fixed shortcut restores the shared Main window");
        var fixedWindow = _launcher.GetMainWindow();
        fixedWindow.Properties.NativeWindowHandle.Value.Should().Be(mainHandle,
            "Fixed hotkeys use the same Main HWND in single-window mode");
        var pageAtRestore = UITestHelper.FindByAutomationIdOrName(fixedWindow, "SavedItemsPageTitle") is not null
            ? "SavedItems"
            : UITestHelper.FindByAutomationIdOrName(fixedWindow, "InputTextBox") is not null ? "Main" : "unknown";
        _output.WriteLine($"Fixed restore state: page={pageAtRestore}, foregroundHwnd=0x{GetForegroundWindow().ToInt64():X}, width={fixedWindow.BoundingRectangle.Width:F0}");
        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(fixedWindow, "InputTextBox"),
            TimeSpan.FromSeconds(15)).Result.Should().NotBeNull("Fixed restore returns to an interactive Main translation page");
        Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(fixedWindow, "HistoryButton"),
            TimeSpan.FromSeconds(15)).Result.Should().NotBeNull("the wide Main History entry appears after the page is interactive");
        UITestHelper.FindByAutomationIdOrName(fixedWindow, "FavoritesButton").Should().NotBeNull();
        UITestHelper.FindByAutomationIdOrName(fixedWindow, "SavedItemsList").Should().BeNull();
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(640)]
    public void HistorySettings_PersistImmediatelyAcrossRestart(int width)
    {
        using var dpiScope = new PerMonitorDpiScope();
        var controls = OpenHistorySettings(_launcher, width);
        var scrollViewer = controls.ScrollViewer;
        ScrollHelper.ScrollToFind(scrollViewer, 70, () =>
        {
            var clear = UITestHelper.FindByAutomationIdOrName(_launcher.GetMainWindow(), "ClearHistoryButton");
            return clear is { IsOffscreen: false } && clear.BoundingRectangle.Bottom < scrollViewer.BoundingRectangle.Bottom - 16
                ? clear : null;
        }, _output.WriteLine).Should().NotBeNull();
        _output.WriteLine(ScreenshotHelper.CaptureWindow(_launcher.GetMainWindow(), $"fluent2_history_privacy_settings_{width}"));
        var togglePattern = controls.Toggle.Patterns.Toggle.PatternOrDefault;
        togglePattern.Should().NotBeNull();
        var retentionPattern = controls.Retention.Patterns.RangeValue.PatternOrDefault;
        retentionPattern.Should().NotBeNull();
        var originalToggleState = togglePattern!.ToggleState.Value;
        var originalRetention = retentionPattern!.Value.Value;
        if (togglePattern!.ToggleState.Value == FlaUI.Core.Definitions.ToggleState.Off)
            togglePattern.Toggle();
        Retry.WhileFalse(() => controls.Retention.IsEnabled, TimeSpan.FromSeconds(5))
            .Result.Should().BeTrue("history must be enabled before editing retention");
        retentionPattern!.SetValue(7);
        Thread.Sleep(300);

        if (togglePattern!.ToggleState.Value == FlaUI.Core.Definitions.ToggleState.On)
            togglePattern.Toggle();

        Retry.WhileFalse(
            () => !controls.Retention.IsEnabled,
            TimeSpan.FromSeconds(5)).Result.Should().BeTrue("turning history off disables retention immediately");
        controls.Clear.IsEnabled.Should().BeTrue("Clear history remains available while recording is disabled");

        _launcher.Dispose();
        using var relaunched = new AppLauncher();
        relaunched.LaunchAuto(TimeSpan.FromSeconds(45));
        var reloaded = OpenHistorySettings(relaunched, width);
        var reloadedToggle = reloaded.Toggle.Patterns.Toggle.PatternOrDefault;
        var reloadedRetention = reloaded.Retention.Patterns.RangeValue.PatternOrDefault;

        reloadedToggle.Should().NotBeNull();
        reloadedToggle!.ToggleState.Value.Should().Be(FlaUI.Core.Definitions.ToggleState.Off);
        reloadedRetention.Should().NotBeNull();
        reloadedRetention!.Value.Value.Should().Be(7);
        reloaded.Retention.IsEnabled.Should().BeFalse();
        reloaded.Clear.IsEnabled.Should().BeTrue();

        reloadedToggle.Toggle();
        Retry.WhileFalse(() => reloaded.Retention.IsEnabled, TimeSpan.FromSeconds(5))
            .Result.Should().BeTrue();
        reloadedRetention.SetValue(originalRetention);
        if (originalToggleState == FlaUI.Core.Definitions.ToggleState.Off)
            reloadedToggle.Toggle();
    }

    private HistorySettingsControls OpenHistorySettings(AppLauncher launcher, int width)
    {
        var window = launcher.GetMainWindow();
        var scale = ScreenshotHelper.GetWindowDpiScale(window);
        ScreenshotHelper.TrySetWindowPhysicalBounds(window,
            new System.Drawing.Rectangle(0, 0, (int)(width * scale) + 16, (int)(700 * scale) + 40))
            .Should().BeTrue();
        window.SetForeground();
        var settingsButton = Retry.WhileNull(
            () => UITestHelper.FindByAutomationIdOrName(window, "SettingsButton"),
            TimeSpan.FromSeconds(15)).Result;
        settingsButton.Should().NotBeNull();
        if (settingsButton!.Patterns.Invoke.PatternOrDefault is { } invoke)
            invoke.Invoke();
        else
            settingsButton.Click();

        var generalTab = Retry.WhileNull(
            () => FindRendered(window, "SettingsTab_General"),
            TimeSpan.FromSeconds(15)).Result;
        generalTab.Should().NotBeNull();
        generalTab!.Click();
        Retry.WhileNull(
            () => FindRendered(window, "SettingsGeneralBehaviorHeader"),
            TimeSpan.FromSeconds(10)).Result.Should().NotBeNull("history settings are in General");

        var scrollViewer = Retry.WhileNull(
            () => new[] { "SettingsDetailsScrollViewer", "MainScrollViewer" }
                .Select(id => FindRendered(window, id))
                .FirstOrDefault(element => element?.Patterns.Scroll.PatternOrDefault?.VerticallyScrollable.Value == true),
            TimeSpan.FromSeconds(15)).Result;
        scrollViewer.Should().NotBeNull("wide Settings scrolls the detail pane; stacked Settings scrolls the outer page");
        var retention = ScrollHelper.ScrollToFind(
            scrollViewer!,
            65,
            () => UITestHelper.FindByAutomationIdOrName(window, "HistoryRetentionDaysBox"),
            _output.WriteLine);
        if (retention is null)
            _output.WriteLine(ScreenshotHelper.CaptureWindow(window, "history_settings_retention_missing"));
        retention.Should().NotBeNull();
        var toggle = UITestHelper.FindByAutomationIdOrName(window, "HistoryEnabledToggle");
        var clear = UITestHelper.FindByAutomationIdOrName(window, "ClearHistoryButton");
        toggle.Should().NotBeNull();
        clear.Should().NotBeNull();
        return new HistorySettingsControls(toggle!, retention!, clear!, scrollViewer!);
    }

    private static AutomationElement? FindRendered(Window window, string automationId)
    {
        var viewport = window.BoundingRectangle;
        // Both responsive navigation templates expose the same IDs. The hidden
        // template can appear first in the automation tree with empty bounds.
        return window.FindAllDescendants(cf => cf.ByAutomationId(automationId))
            .FirstOrDefault(element =>
            {
                var bounds = element.BoundingRectangle;
                return !element.IsOffscreen && bounds.Width > 1 && bounds.Height > 1 && bounds.IntersectsWith(viewport);
            });
    }

    private sealed record HistorySettingsControls(
        AutomationElement Toggle,
        AutomationElement Retention,
        AutomationElement Clear,
        AutomationElement ScrollViewer);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    public void Dispose()
    {
        _launcher.Dispose();
        Environment.SetEnvironmentVariable("EASYDICT_SETTINGS_DIR", _previousSettingsDirectory);
    }
}
