using Easydict.WinUI;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "Regression")]
public class MiniFixedHotkeyToggleRegressionTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string AppPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "App.xaml.cs");

    [Theory]
    [InlineData("private async void OnShowMiniWindowHotkey()", "private async void OnShowFixedWindowHotkey()")]
    [InlineData("private async void OnShowFixedWindowHotkey()", "private void OnToggleMiniWindowHotkey()")]
    public void RepeatedShowHotkey_UsesSharedMainWindowStateAndKeepsHideBehavior(string start, string end)
    {
        var app = File.ReadAllText(AppPath);
        var startIndex = app.IndexOf(start, StringComparison.Ordinal);
        var endIndex = app.IndexOf(end, startIndex + start.Length, StringComparison.Ordinal);

        startIndex.Should().BeGreaterOrEqualTo(0);
        endIndex.Should().BeGreaterThan(startIndex);
        var handler = app[startIndex..endIndex];

        var settingsGuardIndex = handler.IndexOf("if (IsSettingsReturnInProgress)", StringComparison.Ordinal);
        var repeatedShowIndex = handler.IndexOf("if (ShouldHideMainWindowForHotkey(", StringComparison.Ordinal);
        settingsGuardIndex.Should().BeGreaterOrEqualTo(0);
        repeatedShowIndex.Should().BeGreaterThan(settingsGuardIndex,
            "the Settings dialog guard must run before the shared-window hide branch");
        var hideIndex = handler.IndexOf("HideSharedMainWindowForHotkey();", StringComparison.Ordinal);
        hideIndex.Should().BeGreaterThan(repeatedShowIndex,
            "the ordinary shared-window visibility toggle must keep its hide action");
        handler.Should().NotContain("service.Hide();")
            .And.NotContain("service.IsVisible")
            .And.NotContain("service.IsForeground");
        app.Should().Contain("MiniWindowService.Instance.ShowRequests.Invalidate();")
            .And.Contain("FixedWindowService.Instance.ShowRequests.Invalidate();")
            .And.Contain("HideMainWindow();")
            .And.Contain("win32Visible={IsWindowVisible(mainHwnd)}")
            .And.Contain("iconic={IsIconic(mainHwnd)}");
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void VisibilityToggle_HidesOnlyWhenVisibleAndNotMinimized(bool isVisible, bool isMinimized, bool shouldHide)
    {
        App.ShouldHideMainWindowForVisibilityToggle(isVisible, isMinimized).Should().Be(shouldHide);
    }

    [Fact]
    public void ShiftToggleHide_InvalidatesBothPendingRequestsBeforeHidingMain()
    {
        var app = File.ReadAllText(AppPath);
        var toggleStart = app.IndexOf("public static void ToggleMainWindow()", StringComparison.Ordinal);
        var toggleEnd = app.IndexOf("public static void ShowMainWindowBusy(", toggleStart, StringComparison.Ordinal);
        toggleStart.Should().BeGreaterOrEqualTo(0);
        toggleEnd.Should().BeGreaterThan(toggleStart);
        var toggle = app[toggleStart..toggleEnd];

        var minimizedCheckIndex = toggle.IndexOf("var isMinimized = mainHwnd != IntPtr.Zero && IsIconic(mainHwnd);", StringComparison.Ordinal);
        var visibilityDecisionIndex = toggle.IndexOf("ShouldHideMainWindowForVisibilityToggle(isVisible, isMinimized)", StringComparison.Ordinal);
        var invalidateIndex = toggle.IndexOf("InvalidateSharedMainWindowShowRequests();", StringComparison.Ordinal);
        var hideIndex = toggle.IndexOf("app._appWindow?.Hide();", StringComparison.Ordinal);
        minimizedCheckIndex.Should().BeGreaterOrEqualTo(0);
        visibilityDecisionIndex.Should().BeGreaterThan(minimizedCheckIndex);
        invalidateIndex.Should().BeGreaterThan(visibilityDecisionIndex);
        hideIndex.Should().BeGreaterThan(invalidateIndex);

        var restoreIndex = app.IndexOf("ShowWindow(mainHwnd, SwRestore);", StringComparison.Ordinal);
        restoreIndex.Should().BeGreaterOrEqualTo(0,
            "the show path must restore a minimized HWND before activating it");

        var helperStart = app.IndexOf("private static void InvalidateSharedMainWindowShowRequests()", StringComparison.Ordinal);
        var helperEnd = app.IndexOf("private static void HideSharedMainWindowForHotkey()", helperStart, StringComparison.Ordinal);
        helperStart.Should().BeGreaterOrEqualTo(0);
        helperEnd.Should().BeGreaterThan(helperStart);
        var helper = app[helperStart..helperEnd];
        var miniInvalidateIndex = helper.IndexOf("MiniWindowService.Instance.ShowRequests.Invalidate();", StringComparison.Ordinal);
        var fixedInvalidateIndex = helper.IndexOf("FixedWindowService.Instance.ShowRequests.Invalidate();", StringComparison.Ordinal);
        miniInvalidateIndex.Should().BeGreaterOrEqualTo(0);
        fixedInvalidateIndex.Should().BeGreaterThan(miniInvalidateIndex);
    }

    [Fact]
    public void OrdinaryHide_InvalidatesPendingCapturesAndHidesLegacyWindows()
    {
        var app = File.ReadAllText(AppPath);
        var hideStart = app.IndexOf("private void HideWindow()", StringComparison.Ordinal);
        var hideEnd = app.IndexOf("private void ReleaseMainWindowContentForMemoryGate()", hideStart, StringComparison.Ordinal);
        hideStart.Should().BeGreaterOrEqualTo(0);
        hideEnd.Should().BeGreaterThan(hideStart);
        var hide = app[hideStart..hideEnd];

        var invalidateIndex = hide.IndexOf("InvalidateSharedMainWindowShowRequests();", StringComparison.Ordinal);
        var miniIndex = hide.IndexOf("MiniWindowService.HideLegacyWindowIfInitialized();", StringComparison.Ordinal);
        var fixedIndex = hide.IndexOf("FixedWindowService.HideLegacyWindowIfInitialized();", StringComparison.Ordinal);
        var windowHideIndex = hide.IndexOf("_appWindow?.Hide();", StringComparison.Ordinal);
        invalidateIndex.Should().BeGreaterOrEqualTo(0);
        miniIndex.Should().BeGreaterThan(invalidateIndex);
        fixedIndex.Should().BeGreaterThan(miniIndex);
        windowHideIndex.Should().BeGreaterThan(fixedIndex,
            "ordinary close and hotkey hides must cancel pending captures and hide any legacy practice window first");
    }

    [Fact]
    public void MainActivationAndInputFocus_InvalidatePendingFloatingCaptures()
    {
        var app = File.ReadAllText(AppPath);
        var mainPagePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MainPage.xaml.cs");
        var mainPage = File.ReadAllText(mainPagePath);

        var activationStart = app.IndexOf("private void OnMainWindowActivated(", StringComparison.Ordinal);
        var activationEnd = app.IndexOf("private bool ShouldHideMainWindowOnDeactivate(", activationStart, StringComparison.Ordinal);
        activationStart.Should().BeGreaterOrEqualTo(0);
        activationEnd.Should().BeGreaterThan(activationStart);
        app[activationStart..activationEnd].Should().Contain("InvalidateSharedMainWindowShowRequests();");

        mainPage.Should().Contain("InputTextBox.GotFocus += OnInputTextBoxGotFocus;")
            .And.Contain("App.InvalidatePendingFloatingWindowCaptures();");
    }

    [Fact]
    public void StaleDeactivationCallback_CannotHideMainAfterReactivation()
    {
        var app = File.ReadAllText(AppPath);
        var start = app.IndexOf("private void OnMainWindowActivated(", StringComparison.Ordinal);
        var end = app.IndexOf("private bool ShouldHideMainWindowOnDeactivate(", start, StringComparison.Ordinal);
        start.Should().BeGreaterOrEqualTo(0);
        end.Should().BeGreaterThan(start);
        var handler = app[start..end];

        handler.Should().Contain("var activationGeneration = Interlocked.Increment(ref _mainWindowActivationGeneration);");
        var enqueueIndex = handler.IndexOf("TryEnqueue(() =>", StringComparison.Ordinal);
        var staleCheckIndex = handler.IndexOf("activationGeneration != Volatile.Read(ref _mainWindowActivationGeneration)", StringComparison.Ordinal);
        var hideIndex = handler.IndexOf("_appWindow?.Hide();", StringComparison.Ordinal);
        enqueueIndex.Should().BeGreaterOrEqualTo(0);
        staleCheckIndex.Should().BeGreaterThan(enqueueIndex);
        hideIndex.Should().BeGreaterThan(staleCheckIndex,
            "a queued deactivation must still belong to the latest activation event before it can hide Main");
    }

    private static string FindProjectRoot()
    {
        var current = AppDomain.CurrentDomain.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "Easydict.Win32.sln"))) return current;
            current = Path.GetDirectoryName(current);
        }

        return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", ".."));
    }
}
