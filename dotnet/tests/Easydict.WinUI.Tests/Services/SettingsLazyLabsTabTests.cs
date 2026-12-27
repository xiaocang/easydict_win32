using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Static contract checks for inflating the Settings "Labs" tab on demand.
/// Labs (Anki, hover word lookup, tray icon picker and the AI refinement preview)
/// is x:Load="False" like Services. Its controls, value reads, localization, event
/// subscriptions and theme refresh must all wait until the tab is first selected or
/// Save needs to fill every tab.
/// Runtime behaviour is verified by manual acceptance, not by these source contracts.
/// </summary>
[Trait("Category", "Configuration")]
public class SettingsLazyLabsTabTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SettingsPagePath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs");
    private static readonly string SettingsPageXamlPath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml");

    [Fact]
    public void SettingsPage_LabsTab_IsDeferredLoaded()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var tag = Regex.Match(xaml, @"<StackPanel\s+x:Name=""LabsTabContent""[^>]*>");

        tag.Success.Should().BeTrue("the Labs subtree should keep its named StackPanel root");
        tag.Value.Should().Contain("x:Load=\"False\"",
            "the Labs controls must not be built during initial SettingsPage XAML load");
        tag.Value.Should().Contain("Visibility=\"Collapsed\"",
            "inflating Labs in the background (for example from Save) must not overlay the selected tab");
    }

    [Fact]
    public void SettingsPage_LabsInitializers_RunOnlyWhenTheSubtreeIsInflated()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ctor = SliceMethod(content, "internal SettingsPage(bool fixture)");
        var ensureTabContentLoaded = SliceMethod(content, "private void EnsureTabContentLoaded(");
        var labsCaseIndex = ensureTabContentLoaded.IndexOf(
            "case SettingsTabId.Labs when LabsTabContent == null:", StringComparison.Ordinal);

        labsCaseIndex.Should().BeGreaterOrEqualTo(0,
            "Labs needs its own x:Load inflation branch");
        var labsCase = ensureTabContentLoaded[labsCaseIndex..];
        labsCase.Should().Contain("FindName(nameof(LabsTabContent));");
        labsCase.Should().Contain("InitializeAiRefinementDemoPreview();",
            "the AI-refinement preview selector reads Labs controls and must initialize on inflation");
        labsCase.Should().Contain("ApplyThemeChromeToSubtree(labsContent);",
            "only the newly inflated subtree should receive theme chrome");
        labsCase.Should().Contain("RegisterLabsChangeHandlers();",
            "event subscriptions skipped while the controls were null must be attached on inflation");
        ensureTabContentLoaded.Should().NotContain("ApplyThemeChrome();",
            "inflating Labs must not run the full-page theme pass");

        ctor.Should().NotContain("InitializeAiRefinementDemoPreview();",
            "the constructor must not read the x:Load-deferred Labs controls");
    }

    [Fact]
    public void SettingsPage_AlwaysRunningPaths_GuardDeferredLabsControls()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var applyLocalization = SliceMethod(content, "private void ApplyLocalization()");
        var applyBehaviorLocalization = SliceMethod(content, "private void ApplyBehaviorLocalization(");
        var applySettingsTabSelection = SliceMethod(content, "private void ApplySettingsTabSelection(");
        var actualThemeChanged = SliceMethod(content, "private void OnActualThemeChanged(");
        var refreshCombos = SliceMethod(content, "private void RefreshAiProfileDependentServiceCombos()");

        var localizationGuard = applyLocalization.IndexOf("if (LabsTabContent is not null)", StringComparison.Ordinal);
        localizationGuard.Should().BeGreaterOrEqualTo(0);
        applyLocalization.IndexOf("AiContextLabToggle.OnContent =", StringComparison.Ordinal)
            .Should().BeGreaterThan(localizationGuard);
        applyLocalization.IndexOf("HoverWordLookupToggle.OnContent =", StringComparison.Ordinal)
            .Should().BeGreaterThan(localizationGuard);

        Regex.Matches(applyBehaviorLocalization, @"if \(LabsTabContent is not null\)").Count
            .Should().BeGreaterOrEqualTo(2,
                "both the hover-word-lookup and Anki/tray/AI-refinement localization blocks are Labs-only");
        var behaviorGuard = applyBehaviorLocalization.IndexOf("if (LabsTabContent is not null)", StringComparison.Ordinal);
        applyBehaviorLocalization.IndexOf("HoverWordLookupToggle.Header =", StringComparison.Ordinal)
            .Should().BeGreaterThan(behaviorGuard);
        applyBehaviorLocalization.IndexOf("AnkiEnabledToggle.Header =", StringComparison.Ordinal)
            .Should().BeGreaterThan(behaviorGuard);
        applyBehaviorLocalization.IndexOf("TrayIconLabelText.Text =", StringComparison.Ordinal)
            .Should().BeGreaterThan(behaviorGuard);

        applySettingsTabSelection.Should().Contain("if (LabsTabContent != null)");
        applySettingsTabSelection.IndexOf("if (LabsTabContent != null)", StringComparison.Ordinal)
            .Should().BeLessThan(applySettingsTabSelection.IndexOf(
                "LabsTabContent.Visibility = tabId == SettingsTabId.Labs", StringComparison.Ordinal),
                "tab selection must not dereference the Labs root before it is inflated");

        actualThemeChanged.Should().Contain("LabsTabContent is not null");
        actualThemeChanged.IndexOf("LabsTabContent is not null", StringComparison.Ordinal)
            .Should().BeLessThan(actualThemeChanged.IndexOf("UpdateTrayIconOptions();", StringComparison.Ordinal),
                "theme changes may fire while the Labs tray picker is still null");

        refreshCombos.Should().Contain("if (HoverWordLookupServiceCombo is { } hoverWordLookupCombo)",
            "AI-profile saves may refresh dependent combos while Labs is still deferred");
        refreshCombos.IndexOf("if (HoverWordLookupServiceCombo is { } hoverWordLookupCombo)", StringComparison.Ordinal)
            .Should().BeLessThan(refreshCombos.IndexOf("RefreshVisionLayoutProfileChoices();", StringComparison.Ordinal));
        refreshCombos.Should().Contain("_aiProfileServiceIdsToRemoveFromUi.Clear();");

        var hoverEnabledChanged = SliceMethod(content, "private void OnHoverWordLookupEnabledChanged(");
        hoverEnabledChanged.Should().Contain("if (LabsTabContent is null)",
            "the SettingsService event can fire before the Labs subtree exists");

        var cancelPreview = SliceMethod(content, "private void CancelAiRefinementPreviewSession()");
        cancelPreview.Should().Contain("if (AiRefinementDemoResultCard is not null)",
            "teardown cancels the preview session before Labs was ever opened");
    }

    [Fact]
    public void SettingsPage_GeneralLabels_LocalizeBeforeLabsInflationInZhCn()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var applyLocalization = SliceMethod(content, "private void ApplyLocalization()");
        var applyBehaviorLocalization = SliceMethod(content, "private void ApplyBehaviorLocalization(");
        var resourcesPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Strings", "zh-CN", "Resources.resw");
        var resources = File.ReadAllText(resourcesPath);

        applyLocalization.Should().Contain("ApplyBehaviorLocalization(loc);");
        applyBehaviorLocalization.IndexOf("AppIconLabelText.Text = loc.GetString(\"AppIconLabel\");", StringComparison.Ordinal)
            .Should().BeLessThan(applyBehaviorLocalization.IndexOf("AnkiEnabledToggle.Header =", StringComparison.Ordinal),
                "General labels must be localized before the deferred Labs block on the first General load");
        applyBehaviorLocalization.Should().Contain("AppIconDescriptionText.Text = loc.GetString(\"AppIconDescription\");");
        applyBehaviorLocalization.Should().Contain("CloseToBackgroundLabelText.Text = loc.GetString(\"CloseToBackground\");");
        applyBehaviorLocalization.Should().Contain("AutomationProperties.SetName(AppIconCombo, AppIconLabelText.Text);");
        applyBehaviorLocalization.Should().Contain("AutomationProperties.SetName(CloseToBackgroundToggle, CloseToBackgroundLabelText.Text);");
        Regex.Matches(resources, "<data name=\"(?:AppIconLabel|AppIconDescription|CloseToBackground)\"")
            .Count.Should().Be(3, "zh-CN must provide all General labels used before Labs is loaded");
        resources.Should().Contain("主窗口与任务栏图标");
        resources.Should().Contain("选择主窗口和任务栏使用的图标；系统托盘图标在下方单独设置。");
        resources.Should().Contain("关闭窗口后继续在后台运行");
    }

    [Fact]
    public void SettingsPage_LabsChangeHandlers_AttachAfterInflationAndDetachSymmetrically()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var register = SliceMethod(content, "private void RegisterChangeHandlers()");
        var unregister = SliceMethod(content, "private void UnregisterChangeHandlers()");
        var registerLabs = SliceMethod(content, "private void RegisterLabsChangeHandlers()");
        var unregisterLabs = SliceMethod(content, "private void UnregisterLabsChangeHandlers()");

        register.Should().Contain("RegisterLabsChangeHandlers();");
        register.Should().NotContain("AiContextLabToggle",
            "Labs controls are null during initial registration and must be skipped");
        register.Should().NotContain("AnkiEnabledToggle");
        register.Should().NotContain("HoverWordLookupToggle");
        register.Should().NotContain("HoverWordLookupDelaySlider");
        register.Should().NotContain("HoverWordLookupEnabledChanged");
        unregister.Should().Contain("UnregisterLabsChangeHandlers();");
        unregister.Should().NotContain("AiContextLabToggle");
        unregister.Should().NotContain("AnkiEnabledToggle");
        unregister.Should().NotContain("HoverWordLookupToggle");
        unregister.Should().NotContain("HoverWordLookupDelaySlider");
        unregister.Should().NotContain("HoverWordLookupEnabledChanged");

        registerLabs.Should().Contain("if (LabsTabContent is null || _labsChangeHandlersRegistered)");
        registerLabs.Should().Contain("AttachToggled(AiContextLabToggle, OnSettingChanged);");
        registerLabs.Should().Contain("AttachToggled(AiContextLabToggle, OnAiRefinementLabFeatureToggled);");
        registerLabs.Should().Contain("AttachToggled(AnkiEnabledToggle, OnAnkiEnabledToggled);");
        registerLabs.Should().Contain("AttachSelectionChanged(HoverWordLookupModifierCombo, OnSettingChanged);");
        registerLabs.Should().Contain("_settings.HoverWordLookupEnabledChanged += OnHoverWordLookupEnabledChanged;");
        registerLabs.Should().Contain("HoverWordLookupDelaySlider.ValueChanged += OnHoverWordLookupDelayChanged;");
        registerLabs.Should().Contain("_labsChangeHandlersRegistered = true;");

        unregisterLabs.Should().Contain("if (!_labsChangeHandlersRegistered)");
        unregisterLabs.Should().Contain("DetachToggled(AiContextLabToggle, OnSettingChanged);");
        unregisterLabs.Should().Contain("DetachToggled(AiContextLabToggle, OnAiRefinementLabFeatureToggled);");
        unregisterLabs.Should().Contain("DetachToggled(AnkiEnabledToggle, OnAnkiEnabledToggled);");
        unregisterLabs.Should().Contain("DetachSelectionChanged(HoverWordLookupModifierCombo, OnSettingChanged);");
        unregisterLabs.Should().Contain("_settings.HoverWordLookupEnabledChanged -= OnHoverWordLookupEnabledChanged;");
        unregisterLabs.Should().Contain("HoverWordLookupDelaySlider.ValueChanged -= OnHoverWordLookupDelayChanged;");
        unregisterLabs.Should().Contain("_labsChangeHandlersRegistered = false;");
    }

    [Fact]
    public void SavePath_InflatesLabsBeforeFillingItsData()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ensureInitialized = SliceMethod(content, "private void EnsureSettingsTabDataInitialized(");
        var markingLoop = SliceMethod(content, "private void InitializeSettingsContent(");

        ensureInitialized.Should().Contain("if (tabId == SettingsTabId.Labs && LabsTabContent == null)");
        ensureInitialized.Should().Contain("EnsureTabContentLoaded(SettingsTabId.Labs);");
        var addIndex = ensureInitialized.IndexOf("if (!_initializedSettingsTabData.Add(tabId))", StringComparison.Ordinal);
        ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.Labs);", StringComparison.Ordinal)
            .Should().BeLessThan(addIndex,
                "Labs content must exist before it is marked initialized and filled");
        ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.Labs);", StringComparison.Ordinal)
            .Should().BeLessThan(ensureInitialized.IndexOf("LoadSettingsForTab(tabId);", StringComparison.Ordinal));

        markingLoop.Should().Contain("if (tabId == SettingsTabId.Labs)");
        markingLoop.IndexOf("if (tabId == SettingsTabId.Labs)", StringComparison.Ordinal)
            .Should().BeLessThan(markingLoop.IndexOf("_initializedSettingsTabData.Add(tabId);", StringComparison.Ordinal),
                "Labs must stay out of the initial data marking loop");
        markingLoop.Should().Contain("LoadSettings(deferLazyTabData: true);");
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
