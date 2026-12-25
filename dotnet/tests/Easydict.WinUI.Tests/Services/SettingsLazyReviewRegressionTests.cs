using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Regression contracts for the lazy-tab review findings. These pin the fixes in
/// SettingsPage so a future refactor cannot reintroduce null-control access,
/// order-dependent Views state, early success marking or ungated refreshes.
/// </summary>
[Trait("Category", "Configuration")]
public class SettingsLazyReviewRegressionTests
{
    private static readonly string Root = FindRoot();
    private static string Page => File.ReadAllText(Path.Combine(Root, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs"));
    private static string BobPage => File.ReadAllText(Path.Combine(Root, "src", "Easydict.WinUI", "Views", "SettingsPage.BobPlugins.cs"));

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "src", "Easydict.WinUI"))) return d.FullName;
        throw new DirectoryNotFoundException("WinUI project root not found");
    }

    [Fact]
    public void PluginAndDictionaryRefresh_UsesDeferredLoaderAtEveryCallSite()
    {
        Page.Should().NotContain("LoadSettings(MinimalThemeService.IsActive);");
        BobPage.Should().NotContain("LoadSettings(MinimalThemeService.IsActive);");
        Regex.Matches(Page + BobPage, @"LoadSettings\(deferLazyTabData: true\)").Count.Should().BeGreaterThanOrEqualTo(2);
    }

    /// <summary>
    /// The Owner's P1 on this review: an MDX or Bob import/removal must refresh only the
    /// regions it changed and leave every other tab's unsaved edits alone. LoadSettings
    /// re-reads each initialized tab from disk, so it must not appear on those four paths.
    /// </summary>
    [Fact]
    public void DictionaryAndPluginImportRemoval_DoNotReloadAllTabs()
    {
        var importMdx = Extract(Page, "private async void OnImportMdxDictionaryClicked");
        var deleteMdx = Extract(Page, "private async Task DeleteMdxDictionaryAsync");
        var importBob = Extract(BobPage, "private async void OnImportBobPluginClicked");
        var removeBob = Extract(BobPage, "private async Task RemoveBobPluginAsync");

        foreach (var method in new[] { importMdx, deleteMdx, importBob, removeBob })
        {
            method.Should().NotContain("LoadSettings(",
                "these paths must refresh only what they changed; a full LoadSettings reverts unsaved edits in other tabs");
            method.Should().Contain("RefreshAfterServiceListChange(");
        }

        importMdx.Should().Contain("dictionaries: true");
        deleteMdx.Should().Contain("dictionaries: true");
        importBob.Should().Contain("plugins: true");
        removeBob.Should().Contain("plugins: true");
    }

    [Fact]
    public void TargetedRefresh_LeavesUnopenedTabsAndSurroundingRowsAlone()
    {
        var refresh = Extract(Page, "private void RefreshAfterServiceListChange");
        refresh.Should().Contain("IsSettingsTabInitialized(SettingsTabId.Services)");
        refresh.Should().Contain("IsSettingsTabInitialized(SettingsTabId.Plugins)");
        refresh.Should().Contain("_isLoading = true;");
        refresh.Should().Contain("_isLoading = wasLoading;");

        var delta = Extract(Page, "private void ApplyServiceListDelta(");
        delta.Should().Contain("collection.Remove(existing);");
        delta.Should().Contain("collection.Insert(insertAt, item);");
        delta.Should().NotContain("collection.Clear()",
            "clearing the Views lists would drop unsaved checkbox edits on the other rows");

        var views = Extract(Page, "private void ApplyServiceListDeltaToViews");
        views.Should().Contain("IsSettingsTabInitialized(SettingsTabId.Views)");
    }

    [Fact]
    public void LocalDictionarySuggestions_RefreshTouchesOnlyItsOwnAffordance()
    {
        var method = Extract(Page, "private void RefreshLocalDictionarySuggestionState");
        method.Should().Contain("GetLocalDictionarySuggestionsToggleState(_settings.ImportedMdxDictionaries.Count)");
        method.Should().Contain("EnableLocalDictionarySuggestionsToggle.IsEnabled = state.IsEnabled;");
        method.Should().NotContain("CompactModeToggle");
    }

    [Fact]
    public void InternationalToggle_EnsuresViewsInitializedWithoutReloadingPendingEdits()
    {
        var page = Page;
        page.Should().Contain("private bool? _pendingEnableInternationalServices;");
        var toggle = Extract(page, "private void OnEnableInternationalServicesToggled");
        var pending = toggle.IndexOf("_pendingEnableInternationalServices = enabled;", StringComparison.Ordinal);
        var ensure = toggle.IndexOf("EnsureSettingsTabDataInitialized(SettingsTabId.Views);", StringComparison.Ordinal);
        var availability = toggle.IndexOf("UpdateServiceAvailability(_mainWindowServices, enabled);", StringComparison.Ordinal);
        pending.Should().BeGreaterThanOrEqualTo(0).And.BeLessThan(ensure);
        ensure.Should().BeLessThan(availability);
        toggle.Should().NotContain("LoadSettingsForTab(SettingsTabId.Views);",
            "reloading an initialized Views tab discards unsaved edits");
        toggle.Should().Contain("EnsureDefaultServiceEnabled(_mainWindowServices, mainServices);");
        Regex.Matches(page, @"PopulateServiceCollection\([^\n]+manager, _pendingEnableInternationalServices\)")
            .Count.Should().Be(3);
        page.Should().Contain("bool? internationalOverride = null)");
        page.Should().Contain("internationalOverride ?? settings.EnableInternationalServices");
        page.Should().Contain("IsChecked = isAvailable && enabledServices.Contains(serviceId),");
        var updateAvailability = Extract(page, "private static void UpdateServiceAvailability");
        updateAvailability.Should().Contain("if (!item.IsAvailable && item.IsChecked)");
        updateAvailability.Should().Contain("item.IsChecked = false;");
    }

    [Fact]
    public void BackNavigationFailure_ClearsTheInProgressGuard()
    {
        var method = Extract(Page, "private async void OnBackClick");
        method.Should().MatchRegex(
            @"catch \(Exception ex\)[\s\S]*?_isBackNavigationInProgress = false;[\s\S]*?HideNavigationLoadingOverlay\(\);");
        method.Should().MatchRegex(
            @"else\s*\{\s*_isBackNavigationInProgress = false;\s*HideNavigationLoadingOverlay\(\);\s*\}",
            "a false Navigate result must leave Settings usable for another Back attempt");
    }

    [Fact]
    public void SuccessfulHotkeyReload_ClearsAcknowledgedWarningsOnlyWhenServiceExists()
    {
        var method = Extract(Page, "private async Task<bool> SaveSettingsCoreAsync");
        method.Should().Contain("if (hotkeyFailures is { Count: 0 })");
        method.Should().Contain("HotkeyWarningPolicy.ResetIfNoFailures(hotkeyFailures);");
        method.Should().NotContain("ResetIfNoFailures(hotkeyFailures ??");
    }

    [Fact]
    public void LazyInitialization_IsGuardedAndMarkedOnlyAfterSuccessfulLoad()
    {
        var method = Extract(Page, "private void EnsureSettingsTabDataInitialized");
        var guard = method.IndexOf("if (_initializedSettingsTabData.Contains(tabId))", StringComparison.Ordinal);
        var inflate = method.IndexOf("EnsureTabContentLoaded(SettingsTabId.Services)", StringComparison.Ordinal);
        var load = method.IndexOf("LoadSettingsForTab(tabId)", StringComparison.Ordinal);
        var mark = method.LastIndexOf("_initializedSettingsTabData.Add(tabId);", StringComparison.Ordinal);
        var finallyIndex = method.LastIndexOf("finally", StringComparison.Ordinal);
        guard.Should().BeGreaterThanOrEqualTo(0).And.BeLessThan(inflate);
        method.IndexOf("_isLoading = true;", StringComparison.Ordinal).Should().BeLessThan(inflate);
        load.Should().BeLessThan(mark);
        mark.Should().BeLessThan(finallyIndex);
    }

    [Fact]
    public void NullDirtyTrackSender_FromDeferredControls_IsIgnored()
    {
        var method = Extract(Page, "private bool DoesChangedControlDifferFromSettings");
        var guard = method.IndexOf("if (sender is null) return false;", StringComparison.Ordinal);
        guard.Should().BeGreaterThanOrEqualTo(0);
        guard.Should().BeLessThan(method.IndexOf("ReferenceEquals(sender, LocalAIProviderCombo)", StringComparison.Ordinal));
    }

    [Fact]
    public void ServicesDataCreation_ReappliesChromeToDynamicRows()
    {
        var method = Extract(Page, "private void EnsureSettingsTabDataInitialized");
        var load = method.IndexOf("LoadSettingsForTab(tabId)", StringComparison.Ordinal);
        var chrome = method.IndexOf("ApplyThemeChromeToSubtree(servicesTab)", StringComparison.Ordinal);
        chrome.Should().BeGreaterThan(load);
        method.Should().Contain("tabId == SettingsTabId.Services && ServicesTabContent is { } servicesTab");
    }

    private static string Extract(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"expected method {signature}");
        var brace = source.IndexOf('{', start);
        var depth = 0;
        for (var i = brace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source[start..(i + 1)];
        }
        throw new InvalidOperationException($"Unclosed method {signature}");
    }
}
