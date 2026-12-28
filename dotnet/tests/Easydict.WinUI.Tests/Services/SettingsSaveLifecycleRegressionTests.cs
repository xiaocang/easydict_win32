using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "Regression")]
public sealed class SettingsSaveLifecycleRegressionTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SettingsPagePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs");

    [Fact]
    public void SaveDisablesSettingsUntilSaveCompletes_AndReturnKeepsThemDisabledUntilNavigation()
    {
        var page = File.ReadAllText(SettingsPagePath);
        var saveStart = page.IndexOf("private async Task<bool> SaveSettingsAsync()", StringComparison.Ordinal);
        var saveEnd = page.IndexOf("private void SetSettingsInteractionEnabled(", saveStart, StringComparison.Ordinal);
        var returnStart = page.IndexOf("internal async Task<bool> ReturnToMainPageForHotkeyAsync()", StringComparison.Ordinal);
        var returnEnd = page.IndexOf("private async Task<bool> ReturnToMainPageCoreAsync()", returnStart, StringComparison.Ordinal);
        saveStart.Should().BeGreaterOrEqualTo(0);
        saveEnd.Should().BeGreaterThan(saveStart);
        returnStart.Should().BeGreaterOrEqualTo(0);
        returnEnd.Should().BeGreaterThan(returnStart);

        var save = page[saveStart..saveEnd];
        var returnToMain = page[returnStart..returnEnd];
        save.IndexOf("SetSettingsInteractionEnabled(false);", StringComparison.Ordinal)
            .Should().BeLessThan(save.IndexOf("return await SaveSettingsCoreAsync();", StringComparison.Ordinal));
        save.Should().Contain("if (!_isReturningToMainPage && !_isUnloaded)")
            .And.Contain("SetSettingsInteractionEnabled(true);");
        returnToMain.Should().Contain("if (!returnedToMainPage && !_isUnloaded)")
            .And.Contain("SetSettingsInteractionEnabled(true);");
        returnToMain.Should().NotContain("SetSettingsInteractionEnabled(true);\n            }\n        }");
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
