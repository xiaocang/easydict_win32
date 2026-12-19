using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Static contract checks for inflating the Settings "Advanced" tab on demand.
/// Advanced (OCR, layout detection, HTTP proxy, translation cache, custom prompt,
/// CJK font and formula detection) is x:Load="False" like Services. Its controls,
/// value reads, localization, event subscriptions and deferred status I/O must all
/// wait until the tab is first selected or Save needs to fill every tab.
/// Runtime behaviour is verified by manual acceptance, not by these source contracts.
/// </summary>
[Trait("Category", "Configuration")]
public class SettingsLazyAdvancedTabTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SettingsPagePath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs");
    private static readonly string SettingsPageXamlPath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml");

    [Fact]
    public void SettingsPage_AdvancedTab_IsDeferredLoaded()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var tag = Regex.Match(xaml, @"<StackPanel\s+x:Name=""AdvancedTabContent""[^>]*>");

        tag.Success.Should().BeTrue("the Advanced subtree should keep its named StackPanel root");
        tag.Value.Should().Contain("x:Load=\"False\"",
            "the Advanced controls must not be built during initial SettingsPage XAML load");
        tag.Value.Should().Contain("Visibility=\"Collapsed\"",
            "inflating Advanced in the background (for example from Save) must not overlay the selected tab");
    }

    [Fact]
    public void SettingsPage_AdvancedInitializers_RunOnlyWhenTheSubtreeIsInflated()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ensureTabContentLoaded = SliceMethod(content, "private void EnsureTabContentLoaded(");
        var advancedCaseIndex = ensureTabContentLoaded.IndexOf(
            "case SettingsTabId.Advanced when AdvancedTabContent == null:", StringComparison.Ordinal);

        advancedCaseIndex.Should().BeGreaterOrEqualTo(0,
            "Advanced needs its own x:Load inflation branch");
        var advancedCase = ensureTabContentLoaded[advancedCaseIndex..];
        advancedCase.Should().Contain("FindName(nameof(AdvancedTabContent));");
        advancedCase.Should().Contain("InitializePasswordTailHints();",
            "the OCR password tail hint is added by the startup helper while the button is still null");
        advancedCase.Should().Contain("ApplyThemeChromeToSubtree(advancedContent);",
            "only the newly inflated subtree should receive theme chrome");
        advancedCase.Should().Contain("RegisterAdvancedChangeHandlers();",
            "event subscriptions skipped while the controls were null must be attached on inflation");
        ensureTabContentLoaded.Should().NotContain("ApplyThemeChrome();",
            "inflating Advanced must not run the full-page theme pass");
    }

    [Fact]
    public void SettingsPage_AlwaysRunningPaths_GuardDeferredAdvancedControls()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var applyLocalization = SliceMethod(content, "private void ApplyLocalization()");
        var applySettingsTabSelection = SliceMethod(content, "private void ApplySettingsTabSelection(");

        var guardCount = Regex.Matches(applyLocalization, @"if \(AdvancedTabContent is not null\)").Count;
        guardCount.Should().BeGreaterOrEqualTo(4,
            "Advanced-specific localization segments must be skipped while the subtree is null");
        var firstGuard = applyLocalization.IndexOf("if (AdvancedTabContent is not null)", StringComparison.Ordinal);
        foreach (var marker in new[]
                 {
                     "CjkFontHeaderText.Text =",
                     "ProxyEnabledToggle.OnContent =",
                     "OcrEnableThinkingToggle.OnContent =",
                     "ApplyOcrLocalization(loc);",
                     "ApplyLayoutDetectionLocalization(loc);"
                 })
        {
            applyLocalization.IndexOf(marker, StringComparison.Ordinal)
                .Should().BeGreaterThan(firstGuard, $"{marker} belongs to the deferred Advanced subtree");
        }

        applySettingsTabSelection.Should().Contain("if (AdvancedTabContent != null)");
        applySettingsTabSelection.IndexOf("if (AdvancedTabContent != null)", StringComparison.Ordinal)
            .Should().BeLessThan(applySettingsTabSelection.IndexOf(
                "AdvancedTabContent.Visibility = tabId == SettingsTabId.Advanced", StringComparison.Ordinal),
                "tab selection must not dereference the Advanced root before it is inflated");

        var refreshVisionChoices = SliceMethod(content, "private void RefreshVisionLayoutProfileChoices()");
        refreshVisionChoices.Should().Contain("if (VisionLayoutServiceCombo is null)",
            "AI-profile saves may refresh the choice lists while Advanced is still deferred");
        refreshVisionChoices.IndexOf("if (VisionLayoutServiceCombo is null)", StringComparison.Ordinal)
            .Should().BeLessThan(refreshVisionChoices.IndexOf("VisionLayoutServiceCombo.Items", StringComparison.Ordinal));
    }

    [Fact]
    public void SettingsPage_AdvancedChangeHandlers_AttachAfterInflationAndDetachSymmetrically()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var register = SliceMethod(content, "private void RegisterChangeHandlers()");
        var unregister = SliceMethod(content, "private void UnregisterChangeHandlers()");
        var registerAdvanced = SliceMethod(content, "private void RegisterAdvancedChangeHandlers()");
        var unregisterAdvanced = SliceMethod(content, "private void UnregisterAdvancedChangeHandlers()");

        register.Should().Contain("RegisterAdvancedChangeHandlers();");
        register.Should().NotContain("ProxyEnabledToggle",
            "Advanced controls are null during initial registration and must be skipped");
        register.Should().NotContain("OcrEngineCombo");
        register.Should().NotContain("LayoutDetectionModeCombo");
        register.Should().NotContain("VisionLayoutServiceCombo");
        unregister.Should().Contain("UnregisterAdvancedChangeHandlers();");
        unregister.Should().NotContain("ProxyEnabledToggle");
        unregister.Should().NotContain("OcrEngineCombo");
        unregister.Should().NotContain("LayoutDetectionModeCombo");
        unregister.Should().NotContain("VisionLayoutServiceCombo");

        registerAdvanced.Should().Contain("if (AdvancedTabContent is null || _advancedChangeHandlersRegistered)");
        registerAdvanced.Should().Contain("AttachToggled(ProxyEnabledToggle, OnSettingChanged);");
        registerAdvanced.Should().Contain("AttachTextChanged(ProxyUriBox, OnSettingChanged);");
        registerAdvanced.Should().Contain("AttachSelectionChanged(OcrEngineCombo, OnOcrEngineChanged);");
        registerAdvanced.Should().Contain("AttachSelectionChanged(LayoutDetectionModeCombo, OnLayoutDetectionModeChanged);");
        registerAdvanced.Should().Contain("AttachSelectionChanged(VisionLayoutServiceCombo, OnSettingChanged);");
        registerAdvanced.Should().Contain("_advancedChangeHandlersRegistered = true;");

        unregisterAdvanced.Should().Contain("if (!_advancedChangeHandlersRegistered)");
        unregisterAdvanced.Should().Contain("DetachToggled(ProxyEnabledToggle, OnSettingChanged);");
        unregisterAdvanced.Should().Contain("DetachTextChanged(ProxyUriBox, OnSettingChanged);");
        unregisterAdvanced.Should().Contain("DetachSelectionChanged(OcrEngineCombo, OnOcrEngineChanged);");
        unregisterAdvanced.Should().Contain("DetachSelectionChanged(LayoutDetectionModeCombo, OnLayoutDetectionModeChanged);");
        unregisterAdvanced.Should().Contain("DetachSelectionChanged(VisionLayoutServiceCombo, OnSettingChanged);");
        unregisterAdvanced.Should().Contain("_advancedChangeHandlersRegistered = false;");
    }

    [Fact]
    public void SavePath_InflatesAdvancedBeforeFillingItsData()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ensureInitialized = SliceMethod(content, "private void EnsureSettingsTabDataInitialized(");
        var markingLoop = SliceMethod(content, "private void InitializeSettingsContent(");

        ensureInitialized.Should().Contain("if (tabId == SettingsTabId.Advanced && AdvancedTabContent == null)");
        ensureInitialized.Should().Contain("EnsureTabContentLoaded(SettingsTabId.Advanced);");
        var addIndex = ensureInitialized.IndexOf("if (!_initializedSettingsTabData.Add(tabId))", StringComparison.Ordinal);
        ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.Advanced);", StringComparison.Ordinal)
            .Should().BeLessThan(addIndex,
                "Advanced content must exist before it is marked initialized and filled");
        ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.Advanced);", StringComparison.Ordinal)
            .Should().BeLessThan(ensureInitialized.IndexOf("LoadSettingsForTab(tabId);", StringComparison.Ordinal));

        markingLoop.Should().Contain("if (tabId == SettingsTabId.Advanced)");
        markingLoop.IndexOf("if (tabId == SettingsTabId.Advanced)", StringComparison.Ordinal)
            .Should().BeLessThan(markingLoop.IndexOf("_initializedSettingsTabData.Add(tabId);", StringComparison.Ordinal),
                "Advanced must stay out of the initial data marking loop");
        markingLoop.Should().Contain("LoadSettings(deferLazyTabData: true);");
    }

    [Fact]
    public void SettingsPage_DeferredStatusIo_WaitsForInflatedAdvancedTab()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var tryBegin = SliceMethod(content, "private bool TryBeginDeferredSettingsIo(");
        var ensureInitialized = SliceMethod(content, "private void EnsureSettingsTabDataInitialized(");

        tryBegin.Should().Contain("AdvancedTabContent is null",
            "ONNX and cache status I/O must not run while their Advanced controls are null");
        tryBegin.IndexOf("AdvancedTabContent is null", StringComparison.Ordinal)
            .Should().BeLessThan(tryBegin.IndexOf("_deferredSettingsIoStarted", StringComparison.Ordinal));
        tryBegin.Should().Contain("return false;");
        ensureInitialized.Should().Contain("QueueDeferredSettingsIo(_lifetimeCts.Token);",
            "opening or saving Advanced queues the deferred status I/O once its subtree exists");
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
