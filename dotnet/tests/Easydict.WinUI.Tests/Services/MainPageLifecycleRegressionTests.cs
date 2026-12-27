using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "Regression")]
public sealed class MainPageLifecycleRegressionTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string AppPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "App.xaml.cs");
    private static readonly string MainPagePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MainPage.xaml.cs");

    [Fact]
    public void CompletedStaleQueries_PersistResultsWithoutUpdatingCurrentQueryFavoriteUi()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var completionIndex = mainPage.IndexOf("var ownsCurrentQuery = _queryCallbackOwnership.TryComplete(currentCts);", StringComparison.Ordinal);
        var persistenceIndex = mainPage.IndexOf("if (snapshotDraft is { HasResults: true })", completionIndex, StringComparison.Ordinal);
        var recordIndex = mainPage.IndexOf("RecordSnapshotAsync(snapshotDraft, recordCts.Token)", persistenceIndex, StringComparison.Ordinal);
        var favoriteRefreshIndex = mainPage.IndexOf("if (ownsCurrentQuery && !_isClosing && IsCurrentQuery(currentCts))", recordIndex, StringComparison.Ordinal);

        completionIndex.Should().BeGreaterOrEqualTo(0);
        persistenceIndex.Should().BeGreaterThan(completionIndex);
        recordIndex.Should().BeGreaterThan(persistenceIndex);
        favoriteRefreshIndex.Should().BeGreaterThan(recordIndex,
            "persistence belongs to a completed query while favorite UI refresh still belongs to the active query");
    }

    [Fact]
    public void MemoryGateRootRelease_DropsCachedMainPageAndBusyClearRemainsSafe()
    {
        var app = File.ReadAllText(AppPath);
        var releaseStart = app.IndexOf("private void ReleaseMainWindowContentForMemoryGate()", StringComparison.Ordinal);
        var releaseEnd = app.IndexOf("private async void OnWindowClosing(", releaseStart, StringComparison.Ordinal);
        releaseStart.Should().BeGreaterOrEqualTo(0);
        releaseEnd.Should().BeGreaterThan(releaseStart);
        var release = app[releaseStart..releaseEnd];
        var cachedPageReleaseIndex = release.IndexOf("_cachedMainPage = null;", StringComparison.Ordinal);
        var contentReleaseIndex = release.IndexOf("frame.Content = null;", StringComparison.Ordinal);
        cachedPageReleaseIndex.Should().BeGreaterOrEqualTo(0);
        contentReleaseIndex.Should().BeGreaterThan(cachedPageReleaseIndex);

        app.Should().Contain("app._cachedMainPage?.ClearExternalBusy(statusText, operationToken)");
    }

    [Fact]
    public void MainPageResultRows_UseTheSelectedMainMiniOrFixedProfile()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var miniWindowService = File.ReadAllText(Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Services", "MiniWindowService.cs"));
        var fixedWindowService = File.ReadAllText(Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Services", "FixedWindowService.cs"));

        mainPage.Should().Contain("ServiceProfile.Mini => (_settings.MiniWindowEnabledServices, _settings.MiniWindowServiceEnabledQuery)");
        mainPage.Should().Contain("ServiceProfile.Fixed => (_settings.FixedWindowEnabledServices, _settings.FixedWindowServiceEnabledQuery)");
        mainPage.Should().Contain("_settings.MainWindowEnabledServices, _settings.MainWindowServiceEnabledQuery");
        miniWindowService.Should().Contain("App.ShowMainWindowWithTextForProfile(text, sourceKind, MainPage.ServiceProfile.Mini)");
        fixedWindowService.Should().Contain("App.ShowMainWindowWithTextForProfile(text, sourceKind, MainPage.ServiceProfile.Fixed)");
        mainPage.Should().Contain("_serviceProfile = ServiceProfile.Main;");
        mainPage.Should().Contain("_activeFocusedServiceId = focusedServiceId;");
        mainPage.Should().NotContain("configured.Add(focusedServiceId)",
            "a RunService/Bob row must remain transient without mutating persisted configuration");
    }

    [Fact]
    public void TargetedAndFloatingProfileState_SurvivesMainPageNavigationRoundTrips()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var app = File.ReadAllText(AppPath);

        mainPage.Should().Contain("if (!string.IsNullOrWhiteSpace(_activeFocusedServiceId))");
        mainPage.Should().Contain("ApplyFocusedServiceSelection(_activeFocusedServiceId);");
        mainPage.Should().Contain("enabledServices = configuredServices.Append(_activeFocusedServiceId);");
        mainPage.Should().Contain("internal void SetServiceProfileForRoutedInput(ServiceProfile profile)");

        app.Should().Contain("ShowMainWindowWithTextForProfile(text, QuerySourceKind.Selection, MainPage.ServiceProfile.Mini)");
        app.Should().Contain("ShowMainWindowWithTextForProfile(text, QuerySourceKind.Selection, MainPage.ServiceProfile.Fixed)");
        app.Should().Contain("_pendingExternalQueryProfile = profile;");
        app.Should().Contain("mainPage.SetServiceProfileForRoutedInput(profile);");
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
