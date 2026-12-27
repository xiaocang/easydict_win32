using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Static contract checks for inflating the Settings "Language" tab on demand.
/// Language is x:Load="False" like Services. Its preference combos, available-language
/// checkbox grid and UI-language combo must not be created, populated or localized
/// until the tab is first selected or Save needs to fill every tab.
/// Runtime behaviour is verified by manual acceptance, not by these source contracts.
/// </summary>
[Trait("Category", "Configuration")]
public class SettingsLazyLanguageTabTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SettingsPagePath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs");
    private static readonly string SettingsPageXamlPath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml");

    [Fact]
    public void SettingsPage_LanguageTab_IsDeferredLoaded()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var tag = Regex.Match(xaml, @"<StackPanel\s+x:Name=""LanguageTabContent""[^>]*>");

        tag.Success.Should().BeTrue("the Language subtree should keep its named StackPanel root");
        tag.Value.Should().Contain("x:Load=\"False\"",
            "the Language controls must not be built during initial SettingsPage XAML load");
        tag.Value.Should().Contain("Visibility=\"Collapsed\"",
            "inflating Language in the background (for example from Save) must not overlay the selected tab");
    }

    [Fact]
    public void SettingsPage_LanguageInflation_AndPopulation_RunOnDemand()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var initializeSettingsContent = SliceMethod(content, "private void InitializeSettingsContent(");
        var ensureInitialized = SliceMethod(content, "private void EnsureSettingsTabDataInitialized(");
        var ensureTabContentLoaded = SliceMethod(content, "private void EnsureTabContentLoaded(");
        var languageCaseIndex = ensureTabContentLoaded.IndexOf(
            "case SettingsTabId.Language when LanguageTabContent == null:", StringComparison.Ordinal);

        languageCaseIndex.Should().BeGreaterOrEqualTo(0,
            "Language needs its own x:Load inflation branch");
        var languageCase = ensureTabContentLoaded[languageCaseIndex..];
        languageCase.Should().Contain("FindName(nameof(LanguageTabContent));");
        languageCase.Should().Contain("ApplyThemeChromeToSubtree(languageContent);",
            "only the newly inflated subtree should receive theme chrome");
        languageCase.Should().Contain("RegisterLanguageChangeHandlers();",
            "event subscriptions skipped while the controls were null must be attached on inflation");
        ensureTabContentLoaded.Should().NotContain("ApplyThemeChrome();",
            "inflating Language must not run the full-page theme pass");

        initializeSettingsContent.Should().NotContain("PopulateLanguageCheckboxGrid();",
            "the available-language items and grid template must wait for the Language tab");
        initializeSettingsContent.Should().NotContain("PopulateSettingsLanguageCombo(",
            "the First/Second language combo contents must wait for the Language tab");
        initializeSettingsContent.Should().NotContain("EnsureTabContentLoaded(SettingsTabId.Language);",
            "initial loading must not inflate Language");

        ensureInitialized.Should().Contain("if (tabId == SettingsTabId.Language && LanguageTabContent == null)");
        ensureInitialized.Should().Contain("EnsureTabContentLoaded(SettingsTabId.Language);");
        ensureInitialized.Should().Contain("PopulateLanguageCheckboxGrid();");
        ensureInitialized.Should().Contain("PopulateSettingsLanguageCombo(FirstLanguageCombo, loc);");
        ensureInitialized.Should().Contain("PopulateSettingsLanguageCombo(SecondLanguageCombo, loc);");
        var inflateIndex = ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.Language);", StringComparison.Ordinal);
        var addIndex = ensureInitialized.IndexOf("if (!_initializedSettingsTabData.Add(tabId))", StringComparison.Ordinal);
        var populateIndex = ensureInitialized.IndexOf("PopulateLanguageCheckboxGrid();", StringComparison.Ordinal);
        var loadIndex = ensureInitialized.IndexOf("LoadSettingsForTab(tabId);", StringComparison.Ordinal);
        inflateIndex.Should().BeLessThan(addIndex,
            "Language controls must exist before the tab is marked initialized");
        addIndex.Should().BeLessThan(populateIndex,
            "the language grid and combos are populated by the Language-specific block after marking");
        populateIndex.Should().BeLessThan(loadIndex,
            "the combos must be populated before LoadSettings selects saved languages");
    }

    [Fact]
    public void SettingsPage_AlwaysRunningPaths_GuardDeferredLanguageControls()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var applyLocalization = SliceMethod(content, "private void ApplyLocalization()");
        var applySettingsTabSelection = SliceMethod(content, "private void ApplySettingsTabSelection(");
        var teardownOnUnload = SliceMethod(content, "private void TeardownOnUnload()");

        var guardCount = Regex.Matches(applyLocalization, @"if \(LanguageTabContent is not null\)").Count;
        guardCount.Should().BeGreaterOrEqualTo(3,
            "Language headers, toggle content and the UI-language helper must be skipped while the subtree is null");
        var firstGuard = applyLocalization.IndexOf("if (LanguageTabContent is not null)", StringComparison.Ordinal);
        foreach (var marker in new[]
                 {
                     "LanguagePreferencesHeaderText.Text =",
                     "FirstLanguageCombo.Header =",
                     "AvailableLanguagesHeaderText.Text =",
                     "AutoSelectTargetToggle.OnContent =",
                     "ApplyUILanguageLocalization(loc);"
                 })
        {
            applyLocalization.IndexOf(marker, StringComparison.Ordinal)
                .Should().BeGreaterThan(firstGuard, $"{marker} belongs to the deferred Language subtree");
        }

        applySettingsTabSelection.Should().Contain("if (LanguageTabContent != null)");
        applySettingsTabSelection.IndexOf("if (LanguageTabContent != null)", StringComparison.Ordinal)
            .Should().BeLessThan(applySettingsTabSelection.IndexOf(
                "LanguageTabContent.Visibility = tabId == SettingsTabId.Language", StringComparison.Ordinal),
                "tab selection must not dereference the Language root before it is inflated");

        teardownOnUnload.Should().Contain("if (LanguageCheckboxGrid != null)");
        teardownOnUnload.IndexOf("if (LanguageCheckboxGrid != null)", StringComparison.Ordinal)
            .Should().BeLessThan(teardownOnUnload.IndexOf("LanguageCheckboxGrid.ItemsSource = null;", StringComparison.Ordinal),
                "teardown can run before Language was ever opened");
    }

    [Fact]
    public void SettingsPage_LanguageChangeHandlers_AttachAfterInflationAndDetachSymmetrically()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var register = SliceMethod(content, "private void RegisterChangeHandlers()");
        var unregister = SliceMethod(content, "private void UnregisterChangeHandlers()");
        var registerLanguage = SliceMethod(content, "private void RegisterLanguageChangeHandlers()");
        var unregisterLanguage = SliceMethod(content, "private void UnregisterLanguageChangeHandlers()");

        register.Should().Contain("RegisterLanguageChangeHandlers();");
        register.Should().NotContain("FirstLanguageCombo",
            "Language controls are null during initial registration and must be skipped");
        register.Should().NotContain("SecondLanguageCombo");
        register.Should().NotContain("AutoSelectTargetToggle");
        unregister.Should().Contain("UnregisterLanguageChangeHandlers();");
        unregister.Should().NotContain("FirstLanguageCombo");
        unregister.Should().NotContain("SecondLanguageCombo");
        unregister.Should().NotContain("AutoSelectTargetToggle");

        registerLanguage.Should().Contain("if (LanguageTabContent is null || _languageChangeHandlersRegistered)");
        registerLanguage.Should().Contain("AttachSelectionChanged(FirstLanguageCombo, OnSettingChanged);");
        registerLanguage.Should().Contain("AttachSelectionChanged(SecondLanguageCombo, OnSettingChanged);");
        registerLanguage.Should().Contain("AttachToggled(AutoSelectTargetToggle, OnSettingChanged);");
        registerLanguage.Should().Contain("_languageChangeHandlersRegistered = true;");

        unregisterLanguage.Should().Contain("if (!_languageChangeHandlersRegistered)");
        unregisterLanguage.Should().Contain("DetachSelectionChanged(FirstLanguageCombo, OnSettingChanged);");
        unregisterLanguage.Should().Contain("DetachSelectionChanged(SecondLanguageCombo, OnSettingChanged);");
        unregisterLanguage.Should().Contain("DetachToggled(AutoSelectTargetToggle, OnSettingChanged);");
        unregisterLanguage.Should().Contain("_languageChangeHandlersRegistered = false;");
    }

    [Fact]
    public void SavePath_InitializesLanguageDataBeforeReadingIt()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var markingLoop = SliceMethod(content, "private void InitializeSettingsContent(");
        var saveCore = SliceMethod(content, "private async Task<bool> SaveSettingsCoreAsync()");

        markingLoop.Should().Contain("if (tabId == SettingsTabId.Language)");
        markingLoop.IndexOf("if (tabId == SettingsTabId.Language)", StringComparison.Ordinal)
            .Should().BeLessThan(markingLoop.IndexOf("_initializedSettingsTabData.Add(tabId);", StringComparison.Ordinal),
                "Language must stay out of the initial data marking loop");
        markingLoop.Should().Contain("LoadSettings(deferLazyTabData: true);");

        var ensureAllIndex = saveCore.IndexOf("EnsureAllSettingsTabDataInitialized();", StringComparison.Ordinal);
        ensureAllIndex.Should().BeGreaterOrEqualTo(0);
        saveCore.IndexOf("GetSelectedTag(FirstLanguageCombo)", StringComparison.Ordinal)
            .Should().BeGreaterThan(ensureAllIndex,
                "language validation must only read Language controls after every lazy tab has been inflated");
        saveCore.IndexOf("_settings.SelectedLanguages = _languageItems", StringComparison.Ordinal)
            .Should().BeGreaterThan(ensureAllIndex,
                "saving must not persist an empty _languageItems list when Language was never opened");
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
