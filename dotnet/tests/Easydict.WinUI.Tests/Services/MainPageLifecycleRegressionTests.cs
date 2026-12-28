using Easydict.TranslationService.Models;
using Easydict.WinUI.Views;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "Regression")]
public sealed class MainPageLifecycleRegressionTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string AppPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "App.xaml.cs");
    private static readonly string MainPagePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MainPage.xaml.cs");
    private static readonly string MainPageXamlPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MainPage.xaml");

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
    public void CachedPageLoad_RestoresFocusedSelectionWithoutResettingCompletedResults()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        mainPage.Should().Contain(
            "ApplyFocusedServiceSelection(_activeFocusedServiceId, prepareResultsForQueryStart: false)",
            "cached navigation restores focused service selection without starting a query");
        var conditionalReset = mainPage.IndexOf("if (prepareResultsForQueryStart)", StringComparison.Ordinal);
        var resetCall = mainPage.IndexOf("PrepareServiceResultsForQueryStart();", conditionalReset, StringComparison.Ordinal);
        conditionalReset.Should().BeGreaterOrEqualTo(0);
        resetCall.Should().BeGreaterThan(conditionalReset,
            "only a real query start may reset completed results and set loading state");
    }

    [Fact]
    public void SharedQuery_PublishesCompletedTranslationBeforeOptionalEnrichmentReturns()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var translateCall = mainPage.IndexOf("manager.TranslateAsync(request, ct, serviceResult.ServiceId,", StringComparison.Ordinal);
        var publishCallback = mainPage.IndexOf("onTranslationReady: preliminary => DispatcherQueue.TryEnqueue", translateCall, StringComparison.Ordinal);
        var preliminaryRegistration = mainPage.IndexOf("snapshotDraft.TryAddTranslation(", publishCallback, StringComparison.Ordinal);
        var completedResult = mainPage.IndexOf("serviceResult.Result = preliminary;", preliminaryRegistration, StringComparison.Ordinal);
        var finalCompletion = mainPage.IndexOf("snapshotDraft.TryAddTranslation(", completedResult, StringComparison.Ordinal);

        translateCall.Should().BeGreaterOrEqualTo(0);
        publishCallback.Should().BeGreaterThan(translateCall);
        preliminaryRegistration.Should().BeGreaterThan(publishCallback,
            "the favorite result must exist before its action becomes available");
        completedResult.Should().BeGreaterThan(preliminaryRegistration);
        finalCompletion.Should().BeGreaterThan(completedResult,
            "the final enriched result replaces the preliminary snapshot without blocking its display");
    }

    [Fact]
    public void ActiveOcr_ReportsRecognitionAndCancelDoesNotStopAnotherQuery()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var refreshStart = mainPage.IndexOf("private void RefreshLoadingState()", StringComparison.Ordinal);
        var refreshEnd = mainPage.IndexOf("internal void SyncOcrOperationState", refreshStart, StringComparison.Ordinal);
        refreshStart.Should().BeGreaterOrEqualTo(0);
        refreshEnd.Should().BeGreaterThan(refreshStart);
        var refresh = mainPage[refreshStart..refreshEnd];
        refresh.Should().Contain("activeOcrOperationToken != 0")
            .And.Contain("loc.GetString(\"StatusRecognizingText\")")
            .And.Contain("UpdateStatus(null, busyStatus);");

        var cancelStart = mainPage.IndexOf("private async void OnTranslateClicked", refreshEnd, StringComparison.Ordinal);
        var cancelEnd = mainPage.IndexOf("private void OnSourcePlayClicked", cancelStart, StringComparison.Ordinal);
        cancelStart.Should().BeGreaterOrEqualTo(0);
        cancelEnd.Should().BeGreaterThan(cancelStart);
        var cancel = mainPage[cancelStart..cancelEnd];
        var ocrBranch = cancel.IndexOf("if (activeOcrOperationToken != 0)", StringComparison.Ordinal);
        var cancelOcr = cancel.IndexOf("App.CancelOcrTranslate();", ocrBranch, StringComparison.Ordinal);
        var cancelQuery = cancel.IndexOf("CancelCurrentQuery();", ocrBranch, StringComparison.Ordinal);
        ocrBranch.Should().BeGreaterOrEqualTo(0);
        cancelOcr.Should().BeGreaterThan(ocrBranch);
        cancelQuery.Should().BeGreaterThan(cancelOcr);
        cancel[..cancelQuery].Should().NotContain("CancelCurrentQuery();",
            "Main Cancel should stop OCR only while OCR owns the button");
    }

    [Fact]
    public void LongDocumentMode_ExposesIndependentOcrProgressAndCancel()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var xaml = File.ReadAllText(MainPageXamlPath);
        xaml.Should().Contain("x:Name=\"LongDocOcrProgressPanel\"")
            .And.Contain("x:Name=\"LongDocOcrStatusText\"")
            .And.Contain("x:Name=\"LongDocOcrCancelButton\"")
            .And.Contain("Click=\"OnLongDocOcrCancelClicked\"");

        mainPage.Should().Contain("var isVisible = _currentMode == QueryMode.LongDocument && operationToken != 0;")
            .And.Contain("LongDocOcrProgressPanel.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;")
            .And.Contain("LongDocOcrStatusText.Text = loc.GetString(\"StatusRecognizingText\");");

        var cancelStart = mainPage.IndexOf("private void OnLongDocOcrCancelClicked", StringComparison.Ordinal);
        var cancelEnd = mainPage.IndexOf("private async void OnLongDocTranslateClicked", cancelStart, StringComparison.Ordinal);
        cancelStart.Should().BeGreaterOrEqualTo(0);
        cancelEnd.Should().BeGreaterThan(cancelStart);
        var cancel = mainPage[cancelStart..cancelEnd];
        cancel.Should().Contain("App.CancelOcrTranslate();")
            .And.NotContain("_longDocSingleTaskCts")
            .And.NotContain("_longDocQueueCts");
    }

    [Fact]
    public void ClipboardWinner_ResetsPendingRoutedProfileToMainBeforeQueryStarts()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var handlerStart = mainPage.IndexOf("private void OnClipboardTextReceived(string text)", StringComparison.Ordinal);
        var handlerEnd = mainPage.IndexOf("private void InitializeTranslationServices()", handlerStart, StringComparison.Ordinal);
        handlerStart.Should().BeGreaterOrEqualTo(0);
        handlerEnd.Should().BeGreaterThan(handlerStart);
        var handler = mainPage[handlerStart..handlerEnd];

        var latestRequestIndex = handler.IndexOf("RunLatestAsync(", StringComparison.Ordinal);
        var resetProfileIndex = handler.IndexOf("ResetServiceProfileForExternalQuery();", StringComparison.Ordinal);
        var textSetIndex = handler.IndexOf("InputTextBox.Text = text;", StringComparison.Ordinal);
        var queryStartIndex = handler.IndexOf("StartQueryTrackedAsync(QuerySourceKind.Clipboard)", StringComparison.Ordinal);
        latestRequestIndex.Should().BeGreaterOrEqualTo(0);
        resetProfileIndex.Should().BeGreaterThan(latestRequestIndex,
            "only the still-winning clipboard request may replace a pending Mini/Fixed profile");
        textSetIndex.Should().BeGreaterThan(resetProfileIndex);
        queryStartIndex.Should().BeGreaterThan(textSetIndex);

        var resetStart = mainPage.IndexOf("private void ResetServiceProfileForExternalQuery()", StringComparison.Ordinal);
        var resetEnd = mainPage.IndexOf("private void QueueApplyThemeChrome", resetStart, StringComparison.Ordinal);
        resetStart.Should().BeGreaterOrEqualTo(0);
        resetEnd.Should().BeGreaterThan(resetStart);
        var reset = mainPage[resetStart..resetEnd];
        reset.Should().Contain("_serviceProfile = ServiceProfile.Main;")
            .And.Contain("_preserveServiceProfileForNextQuery = false;");

        var selected = MainPageServiceRoutingPolicy.Select(
            MainPage.ServiceProfile.Main,
            ["main-auto", "main-manual"], new Dictionary<string, bool> { ["main-auto"] = true, ["main-manual"] = false },
            ["mini-auto", "mini-manual"], new Dictionary<string, bool> { ["mini-auto"] = true, ["mini-manual"] = false },
            ["fixed-auto", "fixed-manual"], new Dictionary<string, bool> { ["fixed-auto"] = true, ["fixed-manual"] = false });
        selected.EnabledServices.Should().Contain("main-auto").And.NotContain("mini-auto").And.NotContain("fixed-auto");
        ServiceQuerySelection.IsEnabled("main-auto", ServiceOrigin.BuiltIn, selected.EnabledQuerySettings).Should().BeTrue();

        var app = File.ReadAllText(AppPath);
        app.Should().Contain("ShowMainWindowWithTextForProfile(text, QuerySourceKind.Selection, MainPage.ServiceProfile.Mini);")
            .And.Contain("ShowMainWindowWithTextForProfile(text, QuerySourceKind.Selection, MainPage.ServiceProfile.Fixed);");
    }

    [Fact]
    public void DirectExternalQueries_ResetToMainWhileRoutedManualQueriesKeepMiniAndFixed()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var externalStart = mainPage.IndexOf("public void SetTextAndTranslate(string text", StringComparison.Ordinal);
        var externalEnd = mainPage.IndexOf("public void SetTextAndTranslateWhenReady", externalStart, StringComparison.Ordinal);
        externalStart.Should().BeGreaterOrEqualTo(0);
        externalEnd.Should().BeGreaterThan(externalStart);
        var externalQuery = mainPage[externalStart..externalEnd];
        externalQuery.IndexOf("ResetServiceProfileForExternalQuery();", StringComparison.Ordinal)
            .Should().BeLessThan(externalQuery.IndexOf("_externalTranslationRequests.Begin();", StringComparison.Ordinal),
                "tray clipboard and global selection enter through this direct Main query path");

        var app = File.ReadAllText(AppPath);
        app.Should().Contain("mainPage.SetTextAndTranslate(text, QuerySourceKind.Selection);")
            .And.Contain("mainPage.SetTextAndTranslate(text, QuerySourceKind.Clipboard);");

        var routeStart = mainPage.IndexOf("internal void SetServiceProfileForRoutedInput(ServiceProfile profile)", StringComparison.Ordinal);
        var routeEnd = mainPage.IndexOf("private void ResetServiceProfileForExternalQuery()", routeStart, StringComparison.Ordinal);
        var route = mainPage[routeStart..routeEnd];
        route.Should().Contain("_serviceProfile = profile;")
            .And.Contain("_preserveServiceProfileForNextQuery = true;");

        var queryStart = mainPage.IndexOf("private async Task StartQueryAsync(", StringComparison.Ordinal);
        var preserveIndex = mainPage.IndexOf("if (_preserveServiceProfileForNextQuery)", queryStart, StringComparison.Ordinal);
        var mainFallbackIndex = mainPage.IndexOf("_serviceProfile = ServiceProfile.Main;", preserveIndex, StringComparison.Ordinal);
        preserveIndex.Should().BeGreaterThan(queryStart);
        mainFallbackIndex.Should().BeGreaterThan(preserveIndex,
            "the first manual Mini/Fixed submission consumes the preserved routed profile; later queries default to Main");
    }

    [Fact]
    public void RoutedEmptySelection_PreservesCompletedRowsUntilNextQueryStarts()
    {
        var mainPage = File.ReadAllText(MainPagePath);
        var routeStart = mainPage.IndexOf("internal void SetServiceProfileForRoutedInput(ServiceProfile profile)", StringComparison.Ordinal);
        var routeEnd = mainPage.IndexOf("private void QueueApplyThemeChrome", routeStart, StringComparison.Ordinal);
        routeStart.Should().BeGreaterOrEqualTo(0);
        routeEnd.Should().BeGreaterThan(routeStart);
        var route = mainPage[routeStart..routeEnd];
        route.Should().Contain("_serviceProfile = profile;")
            .And.Contain("_preserveServiceProfileForNextQuery = true;")
            .And.NotContain("InitializeServiceResults(");

        var queryStart = mainPage.IndexOf("private async Task StartQueryAsync(", StringComparison.Ordinal);
        var prepareStart = mainPage.IndexOf("PrepareServiceResultsForQueryStart();", queryStart, StringComparison.Ordinal);
        var restoreConfiguredServices = mainPage.IndexOf("InitializeServiceResults(reason: \"StartQueryRestoreConfiguredServices\")", prepareStart, StringComparison.Ordinal);
        queryStart.Should().BeGreaterOrEqualTo(0);
        prepareStart.Should().BeGreaterThan(queryStart);
        restoreConfiguredServices.Should().BeGreaterThan(prepareStart,
            "the routed Mini/Fixed profile should rebuild service rows only when the next query is submitted");

        var modeSwitchStart = mainPage.IndexOf("private async Task ApplyModeStateForModeSwitchAsync", StringComparison.Ordinal);
        var modeSwitchEnd = mainPage.IndexOf("private Task YieldToDispatcherAsync", modeSwitchStart, StringComparison.Ordinal);
        modeSwitchStart.Should().BeGreaterOrEqualTo(0);
        modeSwitchEnd.Should().BeGreaterThan(modeSwitchStart);
        var modeSwitch = mainPage[modeSwitchStart..modeSwitchEnd];
        modeSwitch.Should().Contain("if (!_preserveServiceProfileForNextQuery)")
            .And.Contain("InitializeServiceResults(reason: \"ApplyModeState\");");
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

    [Theory]
    [InlineData(0, "main-auto", true, "main-manual", false)]
    [InlineData(1, "mini-auto", true, "mini-manual", false)]
    [InlineData(2, "fixed-auto", true, "fixed-manual", false)]
    public void RoutedQuery_UsesTheSelectedProfilesServicesAndAutoManualSettings(
        int profileValue,
        string autoService,
        bool expectedAuto,
        string manualService,
        bool expectedManual)
    {
        var profile = (MainPage.ServiceProfile)profileValue;
        var mainServices = new[] { "main-auto", "main-manual" };
        var miniServices = new[] { "mini-auto", "mini-manual" };
        var fixedServices = new[] { "fixed-auto", "fixed-manual" };
        var mainQuery = new Dictionary<string, bool> { ["main-auto"] = true, ["main-manual"] = false };
        var miniQuery = new Dictionary<string, bool> { ["mini-auto"] = true, ["mini-manual"] = false };
        var fixedQuery = new Dictionary<string, bool> { ["fixed-auto"] = true, ["fixed-manual"] = false };

        var selected = MainPageServiceRoutingPolicy.Select(
            profile, mainServices, mainQuery, miniServices, miniQuery, fixedServices, fixedQuery);

        selected.EnabledServices.Should().Contain(autoService).And.Contain(manualService);
        ServiceQuerySelection.IsEnabled(autoService, ServiceOrigin.BuiltIn, selected.EnabledQuerySettings)
            .Should().Be(expectedAuto);
        ServiceQuerySelection.IsEnabled(manualService, ServiceOrigin.BuiltIn, selected.EnabledQuerySettings)
            .Should().Be(expectedManual);

        var otherProfileService = profile switch
        {
            MainPage.ServiceProfile.Main => "mini-auto",
            MainPage.ServiceProfile.Mini => "fixed-auto",
            _ => "main-auto",
        };
        selected.EnabledServices.Should().NotContain(otherProfileService);
    }

    [Theory]
    [InlineData(true, false, 0, true)]
    [InlineData(true, false, 1, false)]
    [InlineData(false, true, 0, false)]
    [InlineData(false, true, 1, true)]
    public void GrammarCapability_UsesTheSameSelectedProfileAsServiceResults(
        bool mainServiceAvailable,
        bool miniServiceAvailable,
        int profileValue,
        bool expectedAvailable)
    {
        var profile = (MainPage.ServiceProfile)profileValue;
        var mainServices = new[] { "grammar-service" };
        var miniServices = new[] { "grammar-service" };
        var selected = MainPageServiceRoutingPolicy.Select(
            profile,
            mainServices, new Dictionary<string, bool>(),
            miniServices, new Dictionary<string, bool>(),
            Array.Empty<string>(), new Dictionary<string, bool>());
        var capabilities = new Dictionary<MainPage.ServiceProfile, bool>
        {
            [MainPage.ServiceProfile.Main] = mainServiceAvailable,
            [MainPage.ServiceProfile.Mini] = miniServiceAvailable,
        };

        MainPageServiceRoutingPolicy.HasAvailableGrammarCorrectionService(
                selected, focusedServiceId: null, isAvailable: _ => capabilities[profile])
            .Should().Be(expectedAvailable);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public void GrammarCapability_FocusedRequestUsesOnlyTheTargetedService(
        bool serviceAAvailable,
        bool serviceBAvailable,
        bool expectedAvailable)
    {
        var selected = MainPageServiceRoutingPolicy.Select(
            MainPage.ServiceProfile.Mini,
            Array.Empty<string>(), new Dictionary<string, bool>(),
            new[] { "service-a", "service-b" }, new Dictionary<string, bool>(),
            Array.Empty<string>(), new Dictionary<string, bool>());
        var capabilities = new Dictionary<string, bool>
        {
            ["service-a"] = serviceAAvailable,
            ["service-b"] = serviceBAvailable,
        };

        MainPageServiceRoutingPolicy.HasAvailableGrammarCorrectionService(
                selected, "service-a", serviceId => capabilities[serviceId])
            .Should().Be(expectedAvailable);
    }

    // This covers the production routing policy and query selection. The current UIA
    // harness has no deterministic service catalog/RunService fixture, so actual focused
    // result persistence across Settings and Saved Items navigation remains unverified.
    [Fact]
    public void OrdinaryMainQuery_RestoresMainProfileAndFocusedRunServiceIsTransientAndSelected()
    {
        var mainServices = new[] { "main-auto", "main-manual" };
        var mainQuery = new Dictionary<string, bool> { ["main-auto"] = true, ["main-manual"] = false };
        var miniServices = new[] { "mini-auto" };
        var miniQuery = new Dictionary<string, bool> { ["mini-auto"] = false };
        var fixedServices = new[] { "fixed-auto" };
        var fixedQuery = new Dictionary<string, bool> { ["fixed-auto"] = false };

        var routed = MainPageServiceRoutingPolicy.Select(
            MainPage.ServiceProfile.Mini,
            mainServices, mainQuery, miniServices, miniQuery, fixedServices, fixedQuery,
            focusedServiceId: "run-service");
        routed.EnabledServices.Should().Contain("run-service");
        ServiceQuerySelection.IsEnabled("run-service", ServiceOrigin.BuiltIn, routed.EnabledQuerySettings, "run-service")
            .Should().BeTrue();
        ServiceQuerySelection.IsEnabled("mini-auto", ServiceOrigin.BuiltIn, routed.EnabledQuerySettings, "run-service")
            .Should().BeFalse();
        miniServices.Should().NotContain("run-service", "the focused row must not mutate persisted profile configuration");

        var ordinaryMain = MainPageServiceRoutingPolicy.Select(
            MainPage.ServiceProfile.Main,
            mainServices, mainQuery, miniServices, miniQuery, fixedServices, fixedQuery);
        ordinaryMain.EnabledServices.Should().Equal(mainServices);
        ordinaryMain.EnabledQuerySettings.Should().BeSameAs(mainQuery);
        ServiceQuerySelection.IsEnabled("main-auto", ServiceOrigin.BuiltIn, ordinaryMain.EnabledQuerySettings).Should().BeTrue();
        ServiceQuerySelection.IsEnabled("main-manual", ServiceOrigin.BuiltIn, ordinaryMain.EnabledQuerySettings).Should().BeFalse();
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
