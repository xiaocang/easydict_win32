using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Static contract checks for loading the Settings "Services" tab on demand.
/// Both the XAML subtree (x:Load="False") and its data are deferred until the tab is
/// first selected or Save needs to fill every tab. These checks pin the properties
/// that make the deferral safe:
///  0. the Services subtree itself is x:Load-deferred and starts collapsed; its startup
///     initializers (icons, AI profile editor, password hints, theme chrome, handlers)
///     run only from EnsureTabContentLoaded(Services);
///  1. the tab is left out of the initial marking loop and the initial load is deferred;
///  2. selecting the tab re-marks it and fills only that tab;
///  3. saving inflates every lazy tab and fills it, then dirty tracking skips uninitialized tabs;
///  4. always-running code (localization, tab selection, teardown, password helpers) never
///     dereferences Services controls while the subtree is still null.
/// Runtime behaviour (values shown, values preserved on save, no false dirty flag)
/// is verified by manual acceptance, not by these source contracts.
/// </summary>
[Trait("Category", "Configuration")]
public class SettingsLazyServicesDataTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SettingsPagePath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs");
    private static readonly string SettingsPageXamlPath =
        Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml");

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

    [Fact]
    public void SettingsPage_ServicesTab_IsDeferredLoaded()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var tag = Regex.Match(xaml, @"<StackPanel\s+x:Name=""ServicesTabContent""[^>]*>");

        tag.Success.Should().BeTrue("the Services subtree should keep its named StackPanel root");
        tag.Value.Should().Contain("x:Load=\"False\"",
            "the Services controls must not be built during initial SettingsPage XAML load");
        tag.Value.Should().Contain("Visibility=\"Collapsed\"",
            "inflating Services in the background (for example from Save) must not overlay the selected tab");
    }

    [Fact]
    public void SettingsPage_ServicesInitializers_RunOnlyWhenTheSubtreeIsInflated()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ctor = SliceMethod(content, "internal SettingsPage(bool fixture)");
        var ensureTabContentLoaded = SliceMethod(content, "private void EnsureTabContentLoaded(");
        var servicesCaseIndex = ensureTabContentLoaded.IndexOf(
            "case SettingsTabId.Services when ServicesTabContent == null:", StringComparison.Ordinal);

        servicesCaseIndex.Should().BeGreaterOrEqualTo(0,
            "Services needs its own x:Load inflation branch");
        var servicesCase = ensureTabContentLoaded[servicesCaseIndex..];
        servicesCase.Should().Contain("FindName(nameof(ServicesTabContent));");
        servicesCase.Should().Contain("InitializeServiceConfigurationHeaderIcons();");
        servicesCase.Should().Contain("InitializeAiProfilesEditor();");
        servicesCase.Should().Contain("InitializePasswordTailHints();");
        servicesCase.Should().Contain("ApplyThemeChromeToSubtree(servicesContent);",
            "only the newly inflated subtree should receive theme chrome");
        servicesCase.Should().Contain("RegisterServicesChangeHandlers();",
            "event subscriptions skipped while the controls were null must be attached on inflation");
        ensureTabContentLoaded.Should().NotContain("ApplyThemeChrome();",
            "inflating Services must not run the full-page theme pass");

        ctor.Should().NotContain("InitializeServiceConfigurationHeaderIcons();",
            "the constructor must not walk the x:Load-deferred Services controls");
        ctor.IndexOf("FindName(nameof(ServicesTabContent));", StringComparison.Ordinal)
            .Should().BeGreaterOrEqualTo(0, "the fixture constructor still needs the editor controls");
        ctor.IndexOf("FindName(nameof(ServicesTabContent));", StringComparison.Ordinal)
            .Should().BeLessThan(ctor.IndexOf("InitializeAiProfilesEditor();", StringComparison.Ordinal),
                "the fixture branch must inflate Services before touching its controls");
    }

    [Fact]
    public void SettingsPage_AlwaysRunningPaths_GuardDeferredServicesControls()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var applyLocalization = SliceMethod(content, "private void ApplyLocalization()");
        var applySettingsTabSelection = SliceMethod(content, "private void ApplySettingsTabSelection(");
        var teardownOnUnload = SliceMethod(content, "private void TeardownOnUnload()");

        var guardCount = Regex.Matches(applyLocalization, @"if \(ServicesTabContent is not null\)").Count;
        guardCount.Should().BeGreaterOrEqualTo(4,
            "Services-specific localization segments must be skipped while the subtree is null");
        var firstGuard = applyLocalization.IndexOf("if (ServicesTabContent is not null)", StringComparison.Ordinal);
        applyLocalization.IndexOf("EnabledServicesHeaderText.Text =", StringComparison.Ordinal)
            .Should().BeGreaterThan(firstGuard);
        applyLocalization.IndexOf("OpenAIKeyHeaderText.Text =", StringComparison.Ordinal)
            .Should().BeGreaterThan(firstGuard);
        applyLocalization.IndexOf("ApplyAiProfileEditorLocalization();", StringComparison.Ordinal)
            .Should().BeGreaterThan(firstGuard);

        applySettingsTabSelection.Should().Contain("if (ServicesTabContent != null)");
        applySettingsTabSelection.IndexOf("if (ServicesTabContent != null)", StringComparison.Ordinal)
            .Should().BeLessThan(applySettingsTabSelection.IndexOf(
                "ServicesTabContent.Visibility = tabId == SettingsTabId.Services", StringComparison.Ordinal),
                "tab selection must not dereference the Services root before it is inflated");

        teardownOnUnload.Should().Contain("ImportedMdxConfigPanel?.Children.Clear();",
            "teardown can run before Services was ever opened");
    }

    [Fact]
    public void SettingsPage_PasswordRevealHelpers_TolerateDeferredControls()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var revealButtons = SliceMethod(content, "private IEnumerable<Button> GetPasswordRevealButtons()");
        var initializeHints = SliceMethod(content, "private void InitializePasswordTailHints()");
        var updateButtonState = SliceMethod(content, "private void UpdatePasswordRevealButtonState(");

        revealButtons.Should().Contain("if (button is null)");
        initializeHints.Should().Contain("button is null");
        updateButtonState.Should().Contain("button is null");
    }

    [Fact]
    public void SettingsPage_ServicesChangeHandlers_AttachAfterInflationAndDetachSymmetrically()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var register = SliceMethod(content, "private void RegisterChangeHandlers()");
        var registerServices = SliceMethod(content, "private void RegisterServicesChangeHandlers()");
        var unregisterServices = SliceMethod(content, "private void UnregisterServicesChangeHandlers()");

        register.Should().Contain("RegisterServicesChangeHandlers();");
        register.Should().NotContain("OpenAIModelCombo",
            "Services controls are null during the initial registration and must be skipped");
        register.Should().NotContain("DeepLKeyBox");
        register.Should().NotContain("ClaudeCodeEnabledToggle");
        register.Should().NotContain("DeepLFreeCheck");

        registerServices.Should().Contain("if (ServicesTabContent is null || _servicesChangeHandlersRegistered)");
        registerServices.Should().Contain("AttachSelectionChanged(OpenAIModelCombo, OnSettingChanged);");
        registerServices.Should().Contain("AttachPasswordChanged(DeepLKeyBox, OnSettingChanged);");
        registerServices.Should().Contain("ClaudeCodeModelCombo.LostFocus += OnSettingChanged;");
        registerServices.Should().Contain("DeepLFreeCheck.Checked += OnDeepLModeChanged;");
        registerServices.Should().Contain("_servicesChangeHandlersRegistered = true;");

        unregisterServices.Should().Contain("if (!_servicesChangeHandlersRegistered)");
        unregisterServices.Should().Contain("DetachSelectionChanged(OpenAIModelCombo, OnSettingChanged);");
        unregisterServices.Should().Contain("DetachPasswordChanged(DeepLKeyBox, OnSettingChanged);");
        unregisterServices.Should().Contain("ClaudeCodeModelCombo.LostFocus -= OnSettingChanged;");
        unregisterServices.Should().Contain("DeepLFreeCheck.Checked -= OnDeepLModeChanged;");
        unregisterServices.Should().Contain("_servicesChangeHandlersRegistered = false;");
    }

    [Fact]
    public void SavePath_InflatesServicesBeforeFillingItsData()
    {
        var content = File.ReadAllText(SettingsPagePath);
        var ensureInitialized = SliceMethod(content, "private void EnsureSettingsTabDataInitialized(");

        ensureInitialized.Should().Contain("if (tabId == SettingsTabId.Services && ServicesTabContent == null)");
        ensureInitialized.Should().Contain("EnsureTabContentLoaded(SettingsTabId.Services);");
        ensureInitialized.Should().Contain("if (tabId == SettingsTabId.Views && ViewsTabContent == null)");
        ensureInitialized.Should().Contain("EnsureTabContentLoaded(SettingsTabId.Views);");

        var addIndex = ensureInitialized.IndexOf("if (!_initializedSettingsTabData.Add(tabId))", StringComparison.Ordinal);
        var loadIndex = ensureInitialized.IndexOf("LoadSettingsForTab(tabId);", StringComparison.Ordinal);
        ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.Services);", StringComparison.Ordinal)
            .Should().BeLessThan(addIndex,
                "Services content must exist before it is marked initialized and filled");
        ensureInitialized.IndexOf("EnsureTabContentLoaded(SettingsTabId.Views);", StringComparison.Ordinal)
            .Should().BeLessThan(addIndex,
                "Views content must exist before it is marked initialized and filled");
        addIndex.Should().BeLessThan(loadIndex);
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
