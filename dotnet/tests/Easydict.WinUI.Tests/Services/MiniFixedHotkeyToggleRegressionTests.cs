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

        handler.Should().Contain("service.ShowRequests.IsPending || (IsMainWindowVisible && IsMainWindowForeground)")
            .And.Contain("service.Hide();");
        handler.Should().NotContain("service.IsVisible")
            .And.NotContain("service.IsForeground");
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
