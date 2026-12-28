using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Source-level regression checks for preserving Settings dialog drafts during empty-selection hotkey routing.
/// </summary>
[Trait("Category", "Regression")]
public class SettingsDialogHotkeyRegressionTests
{
    private static readonly string ProjectRoot = FindProjectRoot();

    [Fact]
    public void MiniAndFixedEmptySelectionHotkeys_UseGuardedInputRoute()
    {
        var app = File.ReadAllText(Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "App.xaml.cs"));
        var miniStart = app.IndexOf("private async void OnShowMiniWindowHotkey()", StringComparison.Ordinal);
        var fixedStart = app.IndexOf("private async void OnShowFixedWindowHotkey()", miniStart, StringComparison.Ordinal);
        var toggleStart = app.IndexOf("private void OnToggleMiniWindowHotkey()", fixedStart, StringComparison.Ordinal);
        miniStart.Should().BeGreaterOrEqualTo(0);
        fixedStart.Should().BeGreaterThan(miniStart);
        toggleStart.Should().BeGreaterThan(fixedStart);

        var mini = app[miniStart..fixedStart];
        var fixedWindow = app[fixedStart..toggleStart];
        mini.Should().Contain("ShowMainWindowForInput(MainPage.ServiceProfile.Mini);");
        fixedWindow.Should().Contain("ShowMainWindowForInput(MainPage.ServiceProfile.Fixed);");

        var routeStart = app.IndexOf("internal static void ShowMainWindowForInput(MainPage.ServiceProfile profile)", toggleStart, StringComparison.Ordinal);
        var routeEnd = app.IndexOf("/// <summary>Visibility-toggle shortcuts", routeStart, StringComparison.Ordinal);
        routeStart.Should().BeGreaterOrEqualTo(0);
        routeEnd.Should().BeGreaterThan(routeStart);
        var route = app[routeStart..routeEnd];
        route.Should().Contain("Content: SettingsPage { HasOpenDialog: true }")
            .And.Contain("return;")
            .And.Contain("app.ShowAndActivateWindow();");
        route.IndexOf("HasOpenDialog", StringComparison.Ordinal)
            .Should().BeLessThan(route.IndexOf("app.ShowAndActivateWindow();", StringComparison.Ordinal),
                "an open editor must block navigation before the main window is activated");
    }

    [Fact]
    public void SettingsDialogGuard_TracksDialogLifetimeSoRoutingResumesAfterClose()
    {
        var settings = File.ReadAllText(Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs"));
        var showStart = settings.IndexOf("private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)", StringComparison.Ordinal);
        var prepareStart = settings.IndexOf("private void PrepareDialogForDisplay(ContentDialog dialog)", showStart, StringComparison.Ordinal);
        showStart.Should().BeGreaterOrEqualTo(0);
        prepareStart.Should().BeGreaterThan(showStart);

        var lifecycle = settings[showStart..prepareStart];
        settings.Should().Contain("internal bool HasOpenDialog => _currentDialog is not null;");
        lifecycle.Should().Contain("_currentDialog = dialog;")
            .And.Contain("return await dialog.ShowAsync();")
            .And.Contain("if (_currentDialog == dialog)")
            .And.Contain("_currentDialog = null;");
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
