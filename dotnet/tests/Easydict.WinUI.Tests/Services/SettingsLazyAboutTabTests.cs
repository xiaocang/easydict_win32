using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Static contract checks for inflating the Settings "About" tab on demand.
/// About is x:Load="False" like Services. Its header, version label, feedback links
/// and rating link must not be created or localized until the tab is first selected
/// or Save needs to fill every tab.
/// Runtime behaviour is verified by manual acceptance, not by these source contracts.
/// </summary>
[Trait("Category", "Configuration")]
public class SettingsLazyAboutTabTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SettingsPagePath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs");
    private static readonly string SettingsPageXamlPath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml");

    [Fact]
    public void SettingsPage_AboutTab_IsDeferredLoaded()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var tag = Regex.Match(xaml, @"<StackPanel\s+x:Name=""AboutTabContent""[^>]*>");

        tag.Success.Should().BeTrue("the About subtree should keep its named StackPanel root");
        tag.Value.Should().Contain("x:Load=\"False\"",
            "the About controls must not be built during initial SettingsPage XAML load");
        tag.Value.Should().Contain("Visibility=\"Collapsed\"",
            "inflating About in the background (for example from Save) must not overlay the selected tab");
    }

    [Fact]
    public void SettingsPage_AboutInflation_OnlyRunsFromEnsureTabContentLoaded()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ensureTabContentLoaded = SliceMethod(content, "private void EnsureTabContentLoaded(");
        var aboutCaseIndex = ensureTabContentLoaded.IndexOf(
            "case SettingsTabId.About when AboutTabContent == null:", StringComparison.Ordinal);

        aboutCaseIndex.Should().BeGreaterOrEqualTo(0,
            "About needs its own x:Load inflation branch");
        var aboutCase = ensureTabContentLoaded[aboutCaseIndex..];
        aboutCase.Should().Contain("FindName(nameof(AboutTabContent));");
        aboutCase.Should().Contain("ApplyThemeChromeToSubtree(aboutContent);",
            "only the newly inflated subtree should receive theme chrome");
        ensureTabContentLoaded.Should().NotContain("ApplyThemeChrome();",
            "inflating About must not run the full-page theme pass");
    }

    [Fact]
    public void SettingsPage_AlwaysRunningPaths_GuardDeferredAboutControls()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var applyLocalization = SliceMethod(content, "private void ApplyLocalization()");
        var applySettingsTabSelection = SliceMethod(content, "private void ApplySettingsTabSelection(");

        var guardIndex = applyLocalization.IndexOf("if (AboutTabContent is not null)", StringComparison.Ordinal);
        guardIndex.Should().BeGreaterOrEqualTo(0,
            "About strings must be skipped while the subtree is null");
        applyLocalization.IndexOf("AboutHeaderText.Text =", StringComparison.Ordinal)
            .Should().BeGreaterThan(guardIndex);
        applyLocalization.IndexOf("GitHubRepositoryLink.Content =", StringComparison.Ordinal)
            .Should().BeGreaterThan(guardIndex);
        applyLocalization.IndexOf("RateAppLink.Content =", StringComparison.Ordinal)
            .Should().BeGreaterThan(guardIndex);

        applySettingsTabSelection.Should().Contain("if (AboutTabContent != null)");
        applySettingsTabSelection.IndexOf("if (AboutTabContent != null)", StringComparison.Ordinal)
            .Should().BeLessThan(applySettingsTabSelection.IndexOf(
                "AboutTabContent.Visibility = tabId == SettingsTabId.About", StringComparison.Ordinal),
                "tab selection must not dereference the About root before it is inflated");
    }

    [Fact]
    public void SaveAndSelectionPaths_InflateAboutBeforeFillingItsData()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ensureInitialized = SliceMethod(content, "private void EnsureSettingsTabDataInitialized(");
        var markingLoop = SliceMethod(content, "private void InitializeSettingsContent(");
        var loadSettings = SliceMethod(content, "private void LoadSettings(bool deferLazyTabData = false)");

        ensureInitialized.Should().Contain("if (tabId == SettingsTabId.About && AboutTabContent == null)");
        ensureInitialized.Should().Contain("EnsureTabContentLoaded(SettingsTabId.About);");
        var addIndex = ensureInitialized.IndexOf("if (!_initializedSettingsTabData.Add(tabId))", StringComparison.Ordinal);
        ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.About);", StringComparison.Ordinal)
            .Should().BeLessThan(addIndex,
                "About content must exist before it is marked initialized and filled");
        ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.About);", StringComparison.Ordinal)
            .Should().BeLessThan(ensureInitialized.IndexOf("LoadSettingsForTab(tabId);", StringComparison.Ordinal));

        markingLoop.Should().Contain("if (tabId == SettingsTabId.About)");
        markingLoop.IndexOf("if (tabId == SettingsTabId.About)", StringComparison.Ordinal)
            .Should().BeLessThan(markingLoop.IndexOf("_initializedSettingsTabData.Add(tabId);", StringComparison.Ordinal),
                "About must stay out of the initial data marking loop");
        markingLoop.Should().NotContain("EnsureTabContentLoaded(SettingsTabId.About);",
            "initial loading must not inflate About");
        markingLoop.Should().Contain("LoadSettings(deferLazyTabData: true);");

        loadSettings.Should().Contain("if (ShouldLoadSettingsTab(SettingsTabId.About, deferLazyTabData))",
            "VersionText is only written when About data is initialized");
    }

    /// <summary>
    /// Returns the source from the given method signature up to the matching closing brace.
    /// </summary>
    private static string SliceMethod(string content, string signature)
    {
        var start = content.IndexOf(signature, StringComparison.Ordinal);
        start.Should().BeGreaterOrEqualTo(0, $"{signature} should exist");

        var braceStart = content.IndexOf('{', start);
        braceStart.Should().BeGreaterThan(start, $"{signature} should have a body");

        var depth = 0;
        for (var i = braceStart; i < content.Length; i++)
        {
            if (content[i] == '{')
            {
                depth++;
            }
            else if (content[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return content[start..(i + 1)];
                }
            }
        }

        throw new InvalidOperationException($"Unbalanced braces while reading {signature}");
    }

    private static string FindProjectRoot()
    {
        var current = AppDomain.CurrentDomain.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            var solutionPath = Path.Combine(current, "Easydict.Win32.sln");
            if (File.Exists(solutionPath))
            {
                return current;
            }

            current = Path.GetDirectoryName(current);
        }

        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..");
    }
}
