using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Static contract checks for loading the Settings "Services" tab data on demand.
/// The tab's XAML controls are always created; only the value assignment is deferred,
/// so control instantiation counts must stay unchanged. These checks pin the three
/// properties that make the deferral safe:
///  1. the tab is left out of the initial marking loop and the initial load is deferred;
///  2. selecting the tab re-marks it and fills only that tab;
///  3. saving forces every tab in first, and dirty tracking skips uninitialized tabs.
/// Runtime behaviour (values shown, values preserved on save, no false dirty flag)
/// is verified by manual acceptance, not by these source contracts.
/// </summary>
[Trait("Category", "Configuration")]
public class SettingsLazyServicesDataTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SettingsPagePath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs");

    [Fact]
    public void SettingsPage_LeavesServicesOutOfTheInitialTabDataMarking()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var markingLoop = SliceMethod(content, "private void InitializeSettingsContent(");

        markingLoop.Should().Contain("foreach (var tabId in Enum.GetValues<SettingsTabId>())",
            "the tab data marking happens in one loop");
        markingLoop.Should().Contain("if (tabId == SettingsTabId.Services)",
            "Services must be explicitly skipped rather than silently dropped");
        markingLoop.Should().Contain("continue;",
            "the skip must happen before the tab is added to the initialized set");
        markingLoop.Should().Contain("_initializedSettingsTabData.Add(tabId);");

        var skipIndex = markingLoop.IndexOf("if (tabId == SettingsTabId.Services)", StringComparison.Ordinal);
        var addIndex = markingLoop.IndexOf("_initializedSettingsTabData.Add(tabId);", StringComparison.Ordinal);
        skipIndex.Should().BeLessThan(addIndex,
            "the Services guard has to come before the Add, otherwise it marks the tab as initialized");
    }

    [Fact]
    public void SettingsPage_InitialLoadDoesNotForceEveryTab()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var markingLoop = SliceMethod(content, "private void InitializeSettingsContent(");

        markingLoop.Should().Contain("LoadSettings(deferLazyTabData: true);",
            "the initial load fills only the tabs marked above, so skipping Services actually defers its data");
        content.Should().NotContain("LoadSettings(deferLazyTabData: false);",
            "nothing may force every tab during page load, or the deferral would be undone");
    }

    [Fact]
    public void SavePath_ForcesAllTabDataBeforeAnythingIsPersisted()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var saveCore = SliceMethod(content, "private async Task<bool> SaveSettingsCoreAsync(");

        saveCore.Should().Contain("EnsureAllSettingsTabDataInitialized();");

        var ensureIndex = saveCore.IndexOf("EnsureAllSettingsTabDataInitialized();", StringComparison.Ordinal);
        var validateIndex = saveCore.IndexOf("ValidateDeepLQualityApiKeyAsync", StringComparison.Ordinal);
        validateIndex.Should().BeGreaterThan(ensureIndex,
            "deferred tab data must be filled before validation reads the controls");
    }

    [Fact]
    public void DirtyTracking_SkipsTabsWhoseDataWasNeverLoaded()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var hasChanges = SliceMethod(content, "private bool HasAnyTrackedSettingChanges(");

        hasChanges.Should().Contain(
            "IsSettingsTabInitialized(SettingsTabId.Services) && ServicesTabSettingsDifferFromSettings()",
            "never-filled Services controls would otherwise report their defaults as user edits");
    }

    [Fact]
    public void SelectingServices_RemarksTheTabAndFillsOnlyThatTab()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ensureInitialized = SliceMethod(content, "private void EnsureSettingsTabDataInitialized(");
        var loadForTab = SliceMethod(content, "private void LoadSettingsForTab(");

        ensureInitialized.Should().Contain("if (!_initializedSettingsTabData.Add(tabId))",
            "opening the tab re-marks it; the Add also makes a second visit a no-op");
        ensureInitialized.Should().Contain("LoadSettingsForTab(tabId);");

        loadForTab.Should().Contain("_initializedSettingsTabData.Clear();");
        loadForTab.Should().Contain("_initializedSettingsTabData.Add(tabId);",
            "inside the narrowed set only the requested tab satisfies ShouldLoadSettingsTab");
        loadForTab.Should().Contain("LoadSettings(deferLazyTabData: true);");
        loadForTab.Should().Contain("foreach (var initializedTab in initializedTabs)",
            "the previously initialized tabs must be restored afterwards");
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
