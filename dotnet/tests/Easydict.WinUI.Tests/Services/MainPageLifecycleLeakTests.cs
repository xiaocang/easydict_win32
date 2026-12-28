using Easydict.TranslationService.Models;
using Easydict.WinUI.Views;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Static regression checks for MainPage result-control lifecycle cleanup and debug instrumentation.
/// </summary>
[Trait("Category", "Configuration")]
public class MainPageLifecycleLeakTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string MainPageXamlPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MainPage.xaml");
    private static readonly string MainPagePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MainPage.xaml.cs");
    private static readonly string AppPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "App.xaml.cs");
    private static readonly string OcrTranslateServicePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Services", "OcrTranslateService.cs");
    private static readonly string PhiSilicaPromptServicePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Services", "PhiSilicaModelPreparationPromptService.cs");
    private static readonly string PhiSilicaPreparationCoordinatorPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Services", "PhiSilicaModelPreparationCoordinator.cs");
    private static readonly string ServiceResultViewHostPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "Controls", "ServiceResultViewHost.cs");
    private static readonly string ServiceResultStatusTextProviderPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "Controls", "ServiceResultStatusTextProvider.cs");
    private static readonly string ServiceResultItemXamlPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "Controls", "ServiceResultItem.xaml");
    private static readonly string ServiceResultItemPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "Controls", "ServiceResultItem.xaml.cs");
    private static readonly string MinimalServiceResultItemXamlPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "Controls", "MinimalServiceResultItem.xaml");
    private static readonly string MinimalServiceResultItemPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "Controls", "MinimalServiceResultItem.xaml.cs");

    [Fact]
    public void MainPage_ReleasesServiceResultControlsBeforeRebuild()
    {
        var content = File.ReadAllText(MainPagePath);
        content.Should().Contain("private void ReleaseServiceResultControls(",
            "MainPage should centralize result-control cleanup before rebuilding the panel");
        content.Should().Contain("ReleaseServiceResultControls();",
            "InitializeServiceResults and cleanup paths should release previous result controls");
        content.Should().Contain("ServiceResultViewHost.Release(",
            "ReleaseServiceResultControls should delegate to the ServiceResultViewHost helper");
    }

    [Fact]
    public void MainPage_UnsubscribesResultControlEventsDuringRelease()
    {
        var content = File.ReadAllText(ServiceResultViewHostPath);
        content.Should().Contain("control.CollapseToggled -= collapseToggled;",
            "old result controls should detach collapse event handlers before being discarded");
        content.Should().Contain("control.QueryRequested -= queryRequested;",
            "old result controls should detach query-request event handlers before being discarded");
        content.Should().Contain("control.Cleanup();",
            "ServiceResultViewHost.Release should delegate native and binding cleanup to each result control");
    }

    [Fact]
    public void MainPage_UsesDebugFlagToSkipResultRebuildOnReturn()
    {
        var content = File.ReadAllText(MainPagePath);
        content.Should().Contain("EASYDICT_DEBUG_DISABLE_MAINPAGE_RESULT_REBUILD",
            "profiling should be able to isolate MainPage result-panel rebuild costs");
        content.Should().Contain("InitializeServiceResults(skipRebuildWhenDebugFlagSet: true, reason: \"OnPageLoaded\");",
            "MainPage reload should explicitly opt into the debug rebuild-skip behavior");
    }

    [Fact]
    public void MainPage_ReusesCachedResultControlsWhenServicesAreUnchanged()
    {
        var content = File.ReadAllText(MainPagePath);

        content.Should().Contain("TryReuseServiceResultControls(descriptors, reason)",
            "cached MainPage navigation should avoid releasing and recreating result controls when settings still match");
        content.Should().Contain("InitializeServiceResults reused cached controls",
            "reuse decisions should be explicit in DEBUG output");
    }

    [Fact]
    public void MainPage_EntersTranslatingStateBeforeDetection()
    {
        var content = File.ReadAllText(MainPagePath);

        content.Should().Contain("var translatingStatus = loc.GetString(\"StatusTranslating\");",
            "SetLoading should use the localized translating status");
        content.Should().Contain("var busyStatus = activeOcrOperationToken != 0")
            .And.Contain(": translatingStatus;")
            .And.Contain("UpdateStatus(null, busyStatus);");
        content.Should().Contain("PrepareServiceResultsForQueryStart();",
            "service rows should also enter their loading state before language detection can block");
        content.Should().Contain("serviceResult.IsLoading = true;",
            "auto-query service rows should show their StatusText loading label immediately");

        var loadingIndex = content.IndexOf("SetLoading(true);", StringComparison.Ordinal);
        var rowLoadingIndex = content.IndexOf("PrepareServiceResultsForQueryStart();", StringComparison.Ordinal);
        var detectionIndex = content.IndexOf("DetectSourceLanguageForQueryAsync(inputText, detectionService, ct)", StringComparison.Ordinal);
        loadingIndex.Should().BeGreaterThanOrEqualTo(0);
        rowLoadingIndex.Should().BeGreaterThanOrEqualTo(0);
        detectionIndex.Should().BeGreaterThanOrEqualTo(0);
        loadingIndex.Should().BeLessThan(detectionIndex,
            "clicking Translate or pressing Enter should enter the querying UI before language detection can block");
        rowLoadingIndex.Should().BeLessThan(detectionIndex,
            "service rows should show Translating before language detection can block");
    }

    [Fact]
    public void MainPage_SupersededQueryCannotClearCurrentUiState()
    {
        var content = File.ReadAllText(MainPagePath);
        var startQuery = GetMethodBody(content, "StartQueryAsync");
        var finallyIndex = startQuery.LastIndexOf("finally", StringComparison.Ordinal);
        var ownershipCheck = startQuery.IndexOf(
            "var ownsCurrentQuery = _queryCallbackOwnership.TryComplete(currentCts)",
            finallyIndex,
            StringComparison.Ordinal);

        content.Should().Contain("private bool IsCurrentQuery(CancellationTokenSource queryCts)");
        content.Should().Contain("_queryCallbackOwnership.IsCurrent(queryCts)");
        startQuery.Should().Contain("_queryCallbackOwnership.Begin(currentCts)",
            "a replacement must invalidate queued callbacks from its predecessor before it starts work");
        startQuery.Should().Contain("!IsCurrentQuery(currentCts)",
            "queued result, error, and terminal callbacks from an older request must not mutate active UI state");
        finallyIndex.Should().BeGreaterOrEqualTo(0);
        ownershipCheck.Should().BeGreaterThan(finallyIndex);
        startQuery.IndexOf("if (ownsCurrentQuery && !_isClosing) SetLoading(false);", ownershipCheck, StringComparison.Ordinal)
            .Should().BeGreaterThan(ownershipCheck);
    }

    [Fact]
    public void MainQuickQueryHotkeyReturnsFromLongDocumentBeforeFocusingInput()
    {
        var app = File.ReadAllText(AppPath);
        var mainPage = File.ReadAllText(MainPagePath);
        var returnToQuickTranslation = app.IndexOf("ReturnToQuickTranslationForHotkeyAsync()", StringComparison.Ordinal);
        var focusInput = app.IndexOf("FocusMainWindowInputForTyping();", returnToQuickTranslation, StringComparison.Ordinal);

        returnToQuickTranslation.Should().BeGreaterOrEqualTo(0);
        focusInput.Should().BeGreaterThan(returnToQuickTranslation,
            "empty-selection hotkeys must leave Long Document mode before focusing the quick input");
        mainPage.Should().Contain("internal async Task<bool> ReturnToQuickTranslationForHotkeyAsync()")
            .And.Contain("await loaded.Task;")
            .And.Contain("QueueInputFocusAndSelectAll();");
    }

    [Fact]
    public void MainPage_DisablingFocusedProviderStopsTheExplicitQuery()
    {
        var content = File.ReadAllText(MainPagePath);
        var startQuery = GetMethodBody(content, "StartQueryAsync");
        var disabledIndex = startQuery.IndexOf(
            "if (phiSilicaPromptResult == PhiSilicaModelPreparationPromptResult.Disabled)",
            StringComparison.Ordinal);
        var focusedProviderGuardIndex = startQuery.IndexOf(
            "if (!string.IsNullOrWhiteSpace(focusedServiceId))",
            disabledIndex,
            StringComparison.Ordinal);
        var grammarFallbackIndex = startQuery.IndexOf(
            "if (resolution.EffectiveMode == QueryMode.GrammarCorrection &&",
            focusedProviderGuardIndex,
            StringComparison.Ordinal);

        disabledIndex.Should().BeGreaterOrEqualTo(0);
        focusedProviderGuardIndex.Should().BeGreaterThan(disabledIndex,
            "disabling the provider selected by RunService must stop that focused request after rows are rebuilt");
        startQuery.IndexOf("ResetAllServiceResultsLoadingState();", focusedProviderGuardIndex, StringComparison.Ordinal)
            .Should().BeGreaterThan(focusedProviderGuardIndex);
        startQuery.IndexOf("return;", focusedProviderGuardIndex, StringComparison.Ordinal)
            .Should().BeGreaterThan(focusedProviderGuardIndex);
        grammarFallbackIndex.Should().BeGreaterThan(focusedProviderGuardIndex,
            "the focused-provider stop must happen before any configured-provider fallback");
    }

    [Fact]
    public void MainPage_EnteringLongDocumentClearsQuickQueryAutoHide()
    {
        var content = File.ReadAllText(MainPagePath);
        var applyModeState = GetMethodBody(content, "ApplyModeState");
        var longDocIndex = applyModeState.IndexOf(
            "var isLongDoc = _currentMode == QueryMode.LongDocument;",
            StringComparison.Ordinal);
        var cancelAutoHideIndex = applyModeState.IndexOf("App.CancelHideMainWindowOnDeactivate();", StringComparison.Ordinal);

        longDocIndex.Should().BeGreaterOrEqualTo(0);
        cancelAutoHideIndex.Should().BeGreaterThan(longDocIndex,
            "the deactivation auto-hide flag from a quick query must be cleared when Long Document becomes active");
    }

    [Fact]
    public void MainPage_CancelButtonCancelsExternalOcrRecognition()
    {
        var content = File.ReadAllText(MainPagePath);
        var app = File.ReadAllText(AppPath);
        var ocrService = File.ReadAllText(OcrTranslateServicePath);
        var translateHandler = GetMethodBody(content, "OnTranslateClicked");
        var ocrOperationChanged = GetMethodBody(app, "OnMainOcrOperationActiveChanged");

        translateHandler.Should().Contain("CancelCurrentQuery();")
            .And.Contain("App.CancelOcrTranslate();");
        app.Should().Contain("app._ocrTranslateService?.CancelCurrentOcrTranslate();")
            .And.Contain("_ocrTranslateService.MainOcrOperationActiveChanged += OnMainOcrOperationActiveChanged;")
            .And.Contain("mainPage.SyncOcrOperationState(operationToken);");
        ocrOperationChanged.Should().Contain("var currentOperationToken = _ocrTranslateService?.ActiveMainOcrOperationToken ?? 0;")
            .And.Contain("mainPage.SyncOcrOperationState(currentOperationToken);")
            .And.NotContain("mainPage.SetOcrOperationActive(operationToken, active);");
        content.Should().Contain("var isLoading = IsLoadingState(")
            .And.Contain("internal void SyncOcrOperationState(int operationToken)")
            .And.Contain("Interlocked.Exchange(ref _activeOcrOperationToken, operationToken);")
            .And.Contain("internal void SetOcrOperationActive(int operationToken, bool active)")
            .And.Contain("Interlocked.CompareExchange(ref _activeOcrOperationToken, 0, operationToken)");
        ocrService.Should().Contain("\"OcrTranslate\", showBusyStatus: true, cancelFromMainButton: true")
            .And.Contain("RunOcrPipelineAsync(\"SilentOcr\")")
            .And.Contain("MainOcrOperationActiveChanged?.Invoke(busyToken, true);")
            .And.Contain("MainOcrOperationActiveChanged?.Invoke(busyToken, false);")
            .And.Contain("_translateCancellationTarget.Set(cts);")
            .And.Contain("_translateCancellationTarget.Clear(cts);")
            .And.Contain("recognizedText={recognizedText is not null}");
        var clearTargetIndex = ocrService.IndexOf("_translateCancellationTarget.Clear(cts);", StringComparison.Ordinal);
        var clearTokenIndex = ocrService.IndexOf("SetActiveMainOcrOperationToken(busyToken, active: false);", StringComparison.Ordinal);
        var notifyInactiveIndex = ocrService.IndexOf("MainOcrOperationActiveChanged?.Invoke(busyToken, false);", StringComparison.Ordinal);
        var completedLogIndex = ocrService.IndexOf("UIA operation completed: {label}", StringComparison.Ordinal);
        clearTargetIndex.Should().BeGreaterOrEqualTo(0);
        clearTokenIndex.Should().BeGreaterThan(clearTargetIndex);
        notifyInactiveIndex.Should().BeGreaterThan(clearTokenIndex);
        completedLogIndex.Should().BeGreaterThan(notifyInactiveIndex,
            "the test completion marker must not race ahead of token cleanup and UI notification");
    }

    [Fact]
    public void MainPage_ExternalBusyCleanupPreservesTranslationOwnership()
    {
        var content = File.ReadAllText(MainPagePath);
        var clearExternalBusy = GetMethodBody(content, "ClearExternalBusy");
        var externalQuery = GetMethodBody(content, "SetTextAndTranslateWhenReady");
        var syncOcrOperation = GetMethodBody(content, "SyncOcrOperationState");

        content.Should().Contain("private bool _isExternalOperationLoading;");
        syncOcrOperation.Should().Contain("Interlocked.Exchange(ref _activeOcrOperationToken, operationToken);")
            .And.NotContain("_isExternalOperationLoading =")
            .And.Contain("RefreshLoadingState();");
        content.Should().Contain("IsLoadingState(")
            .And.Contain("translationQueryLoading || externalOperationLoading || activeOcrOperationToken != 0;");
        clearExternalBusy.Should().Contain("SetExternalLoading(false);")
            .And.NotContain("SetLoading(false);");
        var clearExternal = externalQuery.IndexOf("SetExternalLoading(false);", StringComparison.Ordinal);
        var startQuery = externalQuery.IndexOf(
            "_ = SetTextAndTranslateAsync(text, sourceKind, focusedServiceId, version);",
            StringComparison.Ordinal);
        clearExternal.Should().BeGreaterOrEqualTo(0);
        startQuery.Should().BeGreaterThan(clearExternal,
            "the external OCR busy owner must hand off to the query without leaving Cancel stuck");
    }

    [Fact]
    public void MainPage_ReturningDuringNativeSelectionAndCancellingRestoresTranslate()
    {
        var content = File.ReadAllText(MainPagePath);
        var syncOcrOperation = GetMethodBody(content, "SyncOcrOperationState");
        var setOcrOperationActive = GetMethodBody(content, "SetOcrOperationActive");

        syncOcrOperation.Should().Contain("Interlocked.Exchange(ref _activeOcrOperationToken, operationToken);")
            .And.NotContain("_isExternalOperationLoading =");
        setOcrOperationActive.Should().Contain("Interlocked.CompareExchange(ref _activeOcrOperationToken, 0, operationToken)")
            .And.Contain("SetLoading(_isTranslationQueryLoading);");

        MainPage.IsLoadingState(translationQueryLoading: false, externalOperationLoading: false, activeOcrOperationToken: 41)
            .Should().BeTrue("the active native selection keeps Translate in Cancel after Main reloads");
        MainPage.IsLoadingState(translationQueryLoading: false, externalOperationLoading: false, activeOcrOperationToken: 0)
            .Should().BeFalse("canceling before recognition must clear the only OCR busy owner");
    }

    [Fact]
    public void MainPage_ClearsCachedOcrBusyAfterNavigationWithoutClearingNewerOcr()
    {
        var app = File.ReadAllText(AppPath);
        var mainPage = File.ReadAllText(MainPagePath);
        var clearBusy = GetMethodBody(app, "ClearMainWindowBusy");
        var clearExternalBusy = GetMethodBody(mainPage, "ClearExternalBusy");

        app.Should().Contain("private MainPage? _cachedMainPage;")
            .And.Contain("internal static void RegisterMainPage(MainPage mainPage)");
        mainPage.Should().Contain("App.RegisterMainPage(this);");
        clearBusy.Should().Contain("app._cachedMainPage?.ClearExternalBusy(statusText, operationToken)",
            "OCR can finish while Settings or Saved Items is current, so cleanup must target the cached Main page");
        clearExternalBusy.Should().Contain("TryClearExternalBusyOperation(ref _externalBusyOperationToken, operationToken)")
            .And.Contain("SetExternalLoading(false);");

        var activeToken = 82;
        MainPage.TryClearExternalBusyOperation(ref activeToken, operationToken: 81).Should().BeFalse(
            "a late completion from a previous OCR must not clear the next OCR busy state");
        activeToken.Should().Be(82);
        MainPage.TryClearExternalBusyOperation(ref activeToken, operationToken: 82).Should().BeTrue(
            "returning to cached Main should clear the busy state owned by the completed OCR");
        activeToken.Should().Be(0);
    }

    [Fact]
    public void OcrSuccess_ClearsItsBusyTokenBeforeQueuedQueryCanBeCancelled()
    {
        var ocrService = File.ReadAllText(OcrTranslateServicePath);
        var runPipeline = GetMethodBody(ocrService, "RunOcrPipelineAsync");
        var clearBusy = GetMethodBody(ocrService, "ClearBusyStatus");

        runPipeline.Should().Contain("ClearBusyStatus(busyToken, messageKey: null);")
            .And.NotContain("ReleaseBusyStatus(busyToken);",
                "a recognized result may be discarded while the Saved Items leave prompt is open");
        clearBusy.Should().Contain("Interlocked.CompareExchange(ref _busyStatusOwner, 0, busyToken) != busyToken")
            .And.Contain("MiniWindowService.Instance.ClearBusy(")
            .And.Contain("busyToken));");

        var activeToken = 82;
        MainPage.TryClearExternalBusyOperation(ref activeToken, operationToken: 81).Should().BeFalse(
            "late cleanup from an older OCR must not clear a newer OCR busy state");
        activeToken.Should().Be(82);
        MainPage.TryClearExternalBusyOperation(ref activeToken, operationToken: 82).Should().BeTrue();
        activeToken.Should().Be(0);
    }

    [Fact]
    public void App_ClosingToTrayInvalidatesPendingSharedWindowCaptures()
    {
        var app = File.ReadAllText(AppPath);
        var onWindowClosing = GetMethodBody(app, "OnWindowClosing");
        var minimizeToTrayBlock = onWindowClosing.IndexOf("if (minimizeToTray && !_isSystemShutdownRequested)", StringComparison.Ordinal);
        var invalidate = onWindowClosing.IndexOf("InvalidateSharedMainWindowShowRequests();", minimizeToTrayBlock, StringComparison.Ordinal);
        var hide = onWindowClosing.IndexOf("HideWindow();", minimizeToTrayBlock, StringComparison.Ordinal);

        minimizeToTrayBlock.Should().BeGreaterOrEqualTo(0);
        invalidate.Should().BeGreaterThan(minimizeToTrayBlock,
            "a pending mini or fixed selection must be invalidated when the user closes to tray");
        hide.Should().BeGreaterThan(invalidate,
            "the shared window should hide only after pending capture requests are invalidated");
        app.Should().Contain("MiniWindowService.Instance.ShowRequests.Invalidate();")
            .And.Contain("FixedWindowService.Instance.ShowRequests.Invalidate();");
    }

    [Fact]
    public void MainPage_TextActionsUseCurrentInputAndSuccessfulTranslation()
    {
        var xaml = File.ReadAllText(MainPageXamlPath);
        var content = File.ReadAllText(MainPagePath);

        xaml.Should().Contain("x:Name=\"TextActionsButton\"")
            .And.Contain("x:Name=\"TextActionsFlyout\" Opening=\"OnTextActionsFlyoutOpening\"");
        content.Should().Contain("TextActionFlyoutBuilder.Populate(TextActionsFlyout, BuildTextActionContext);")
            .And.Contain("var text = InputTextBox.Text?.Trim();")
            .And.Contain("string.Equals(serviceResult.Result?.OriginalText?.Trim(), text, StringComparison.Ordinal)")
            .And.Contain("CreateTextActionContext(")
            .And.Contain("result?.OriginalText, result?.TranslatedText, GetSourceLanguage(), GetTargetLanguage()");
    }

    [Fact]
    public void MainPage_TextActionContextUsesCurrentSourceAndTranslation()
    {
        var context = MainPage.CreateTextActionContext(
            "  current source text  ", "current source text", "current translation",
            Language.English, Language.SimplifiedChinese);
        var staleContext = MainPage.CreateTextActionContext(
            "current source text", "previous source text", "previous translation",
            Language.English, Language.SimplifiedChinese);

        context.Should().NotBeNull();
        context!.Text.Should().Be("current source text");
        context.Translation.Should().Be("current translation");
        context.From.Should().Be(Language.English);
        context.To.Should().Be(Language.SimplifiedChinese);
        staleContext!.Translation.Should().BeNull("an action must not pair edited input with a previous query's result");
    }

    [Fact]
    public void MainPage_ExternalQueryStopsWaitingWhenUnloaded()
    {
        var content = File.ReadAllText(MainPagePath);

        content.Should().Contain("while (_isLoaded && !_isClosing && _externalTranslationRequests.IsCurrent(requestVersion))")
            .And.Contain("if (!_isLoaded || _isClosing)");
    }

    [Fact]
    public void ServiceRowsUseLocalizedStatusTextProvider()
    {
        var richControl = File.ReadAllText(ServiceResultItemPath);
        var richXaml = File.ReadAllText(ServiceResultItemXamlPath);
        var minimalControl = File.ReadAllText(MinimalServiceResultItemPath);
        var minimalXaml = File.ReadAllText(MinimalServiceResultItemXamlPath);
        var provider = File.ReadAllText(ServiceResultStatusTextProviderPath);

        richControl.Should().Contain("StatusText.Text = ServiceResultStatusTextProvider.GetStatusText(_serviceResult);",
            "rich service rows should localize StatusText from the UI layer");
        minimalControl.Should().Contain("ServiceResultStatusTextProvider.GetStatusText(serviceResult)",
            "minimal service rows should share the same localized status mapping");
        provider.Should().Contain("StatusTranslating",
            "translation loading rows should reuse the existing localized translating status");
        provider.Should().Contain("ServiceResult_Checking",
            "grammar checking rows should have a resource-backed status");
        provider.Should().Contain("ServiceResult_WaitingForResponse",
            "streaming placeholders should be resource-backed");
        richControl.Should().NotContain("StatusText.Text = _serviceResult.StatusText;",
            "model-layer status text is English-only and should not be displayed directly");
        minimalControl.Should().NotContain("return serviceResult.StatusText;",
            "model-layer status text is English-only and should not be displayed directly");
        richControl.Should().NotContain("\"Click to query\"");
        minimalControl.Should().NotContain("\"Click to query\"");
        richControl.Should().NotContain("\"Waiting for response...\"");
        minimalControl.Should().NotContain("\"Waiting for response...\"");
        richXaml.Should().NotContain("Click header to query");
        minimalXaml.Should().NotContain("Click header to query");
        richControl.Should().NotContain("StatusText.Text = \"Loading\";",
            "loading rows should not replace Translating... with a generic label");
        minimalControl.Should().NotContain("return \"Loading\";",
            "minimal rows should not replace Translating... with a generic label");
    }

    [Fact]
    public void MainPage_AvoidsImplicitResultRebuildDuringInitialLocalization()
    {
        var content = File.ReadAllText(MainPagePath);
        content.Should().Contain("ApplyLocalization(reinitializeServiceResults: false);",
            "initial page load should not trigger a hidden result-panel rebuild inside localization");
        content.Should().Contain("private void ApplyModeState(",
            "mode-state application should explicitly control whether result controls are rebuilt");
        content.Should().Contain("bool initializeLongDocFeatures = true",
            "mode switches should be able to show the loading overlay before initializing long-document controls");
        content.Should().Contain("if (reinitializeServiceResults && !isLongDoc)",
            "ApplyModeState should only rebuild result controls for explicit mode transitions, not for initial localization");
    }

    [Fact]
    public void MainPage_DefersLongDocInitializationUntilLongDocMode()
    {
        var content = File.ReadAllText(MainPagePath);

        content.Should().Contain("private void PopulateLongDocLanguageCombos(",
            "hidden long-document language combo population should be centralized and callable on demand");
        content.Should().Contain("if (_longDocFeaturesInitialized || _currentMode == QueryMode.LongDocument)",
            "initial quick-translation localization should not populate hidden long-document combo items");
        content.Should().MatchRegex(@"case QueryMode\.LongDocument:[\s\S]*EnsureLongDocFeaturesInitialized\(\);",
            "long-document controls should still be initialized before that mode is shown");
        content.Should().NotContain("if (!MinimalThemeService.IsActive)\r\n            {\r\n                EnsureLongDocFeaturesInitialized();\r\n            }",
            "quick-translation startup should not eagerly initialize hidden long-document controls");
    }

    [Fact]
    public void MainPage_SkipsStaticUiRefreshWhenSettingsSignatureIsUnchanged()
    {
        var content = File.ReadAllText(MainPagePath);

        content.Should().Contain("private string? _staticUiSettingsSignature;",
            "cached navigation should remember whether language and theme settings actually changed");
        content.Should().Contain("BuildStaticUiSettingsSignature()",
            "the skip decision should be based on a stable settings signature");
        content.Should().Contain("skipped ApplyLocalization/ApplySettings",
            "debug sessions should make skipped static UI refreshes visible");
    }

    [Fact]
    public void MainPage_ShowsLoadingOverlayWhenSwitchingBetweenTranslationAndLongDoc()
    {
        var content = File.ReadAllText(MainPagePath);
        var xaml = File.ReadAllText(MainPageXamlPath);

        xaml.Should().Contain("x:Name=\"ModeSwitchLoadingOverlay\"",
            "translation and long-document switches replace the main workspace and should use a content-layer overlay");
        xaml.Should().Contain("x:Name=\"ModeSwitchLoadingRing\"",
            "the mode-switch overlay should expose a visible loading animation");
        content.Should().Contain("private async Task<bool> SwitchModeAsync(QueryMode newMode)",
            "mode switching should be asynchronous so the loading overlay can render before heavy UI initialization");
        content.Should().Contain("await ShowModeSwitchLoadingAsync();",
            "translation and long-document switches should display the loading overlay");
        content.Should().Contain("await ApplyModeStateForModeSwitchAsync(newMode);",
            "heavy mode-switch work should be split after the overlay has rendered");
        content.Should().Contain("await Task.Delay(ModeSwitchMinimumDurationMs);",
            "the loading animation should remain visible long enough to be perceived");
        content.Should().Contain("private async void OnModeMenuItemClick(",
            "mode menu clicks should use the asynchronous switch path");
    }

    [Fact]
    public void MainPage_SettingsNavigationUsesSlideTransitionWithoutSpinner()
    {
        var xaml = File.ReadAllText(MainPageXamlPath);
        var content = File.ReadAllText(MainPagePath);
        var onSettingsClicked = GetMethodBody(content, "OnSettingsClicked");
        var onNavigatedTo = GetMethodBody(content, "OnNavigatedTo");

        onSettingsClicked.Should().Contain("SlideNavigationTransitionInfo");
        onSettingsClicked.Should().Contain("SlideNavigationTransitionEffect.FromRight",
            "clicking Settings should slide the settings page in from the right");
        onSettingsClicked.Should().Contain("Frame.Navigate(typeof(SettingsPage), null, transition)");
        onSettingsClicked.Should().NotContain("ShowPageNavigationLoadingAsync");
        onSettingsClicked.Should().NotContain("await App.OpenSettingsWorkerAsync();");
        onSettingsClicked.Should().Contain("HidePageNavigationLoading();",
            "navigation failure should not leave the cached MainPage masked");
        onNavigatedTo.Should().Contain("HidePageNavigationLoading();",
            "returning from Settings should clear the cached page-level mask");
        onNavigatedTo.Should().Contain("Frame.ForwardStack.Clear();",
            "returning from Settings should not keep the SettingsPage in the navigation forward stack");
        onNavigatedTo.Should().Contain("ApplySettings();",
            "Settings changes should be applied when the main page becomes active again");
        content.Should().NotContain("PageNavigationRenderDelayMs");
    }

    [Fact]
    public void MainPage_ModeSwitchAvoidsHiddenResultListWork()
    {
        var content = File.ReadAllText(MainPagePath);

        content.Should().Contain("public void ApplyThemeChrome(bool refreshServiceResults = true)",
            "mode switching should be able to apply page chrome without walking hidden result controls");
        content.Should().Contain("if (refreshServiceResults)",
            "result-control theme refresh should be explicitly gated");
        content.Should().Contain("refreshServiceResultChrome: false",
            "mode switches should postpone result-list refresh until after visible state has changed");
        content.Should().Contain("ApplyThemeChrome(refreshServiceResults: false);",
            "long-document mode should refresh visible page chrome without rebuilding hidden result controls");
        content.Should().Contain("await YieldToDispatcherAsync",
            "mode switches should give the UI thread a render turn between visible-state changes and heavy work");
    }

    [Fact]
    public void MainPage_ReusesResultControlsDuringModeSwitch()
    {
        var content = File.ReadAllText(MainPagePath);

        content.Should().Contain("if (TryReuseServiceResultControls(descriptors, reason))",
            "returning from long-document mode should reuse existing result controls when service descriptors are unchanged");
        content.Should().NotContain("if (skipRebuildWhenDebugFlagSet && TryReuseServiceResultControls(descriptors, reason))",
            "result-control reuse should not be limited to debug navigation profiling");
    }

    [Fact]
    public void MainPage_UsesSingleLanguageSelectorsWithSuppressedProgrammaticChanges()
    {
        var content = File.ReadAllText(MainPagePath);
        var xaml = System.Xml.Linq.XDocument.Load(MainPageXamlPath);
        var combos = xaml.Descendants().Where(element => element.Name.LocalName == "ComboBox").ToList();

        foreach (var language in new[] { "Source", "Target" })
        {
            var handler = $"On{language}LanguageChanged";
            combos.Count(element => (string?)element.Attribute("SelectionChanged") == handler)
                .Should().Be(1, "responsive layouts share a single language bar instead of synchronizing duplicate selectors");
            GetMethodBody(content, handler).Should().Contain(
                $"if (!_isLoaded || _suppress{language}LanguageSelectionChanged)",
                "programmatic selection changes must not trigger a manual query");
        }
    }

    [Fact]
    public void MainPage_CancelsTransientQueriesWhenNavigatingAwayInCachedMode()
    {
        var content = File.ReadAllText(MainPagePath);

        content.Should().Contain("private void CancelTransientQueriesForNavigation()",
            "cached page navigation should stop in-flight translation work without disposing the page");
        content.Should().MatchRegex(@"CancelTransientQueriesForNavigation\(\);\s*#if DEBUG\s*MemoryDiagnostics\.LogSnapshot\(""MainPage\.OnPageUnloaded complete \(A cached\)""\)",
            "the cached unload path should cancel transient queries before the page is hidden");
        content.Should().Contain("var manualCts = Interlocked.Exchange(ref _manualQueryCts, null);",
            "manual per-service requests should be cancelled with the normal translation request");
    }

    [Fact]
    public void MainPage_LogsResultRebuildReason()
    {
        var content = File.ReadAllText(MainPagePath);
        content.Should().Contain("reason = \"Unspecified\"",
            "result-panel rebuild diagnostics should record why the rebuild happened");
        content.Should().Contain("reason={reason}",
            "debug output should distinguish OnPageLoaded rebuilds from mode-switch rebuilds");
    }

    [Fact]
    public void MainPage_LogsObjectStateAcrossLifecycle()
    {
        var content = File.ReadAllText(MainPagePath);
        content.Should().Contain("[MainPage][Objects]",
            "MainPage should emit object-count diagnostics during memory profiling");
        content.Should().Contain("MemoryDiagnostics.LogSnapshot(\"MainPage.OnPageLoaded complete\")",
            "load completion should be logged for correlation with Settings navigation");
        content.Should().Contain("MemoryDiagnostics.LogSnapshot(\"MainPage.OnPageUnloaded complete (A cached)\")",
            "cached unload should still emit diagnostics to distinguish retention from page reuse");
    }

    [Fact]
    public void MainPage_ShowsLocalModelPreparationProgressDuringPhiSilicaDownload()
    {
        var xaml = File.ReadAllText(MainPageXamlPath);
        var content = File.ReadAllText(MainPagePath);
        var promptService = File.ReadAllText(PhiSilicaPromptServicePath);
        var coordinator = File.ReadAllText(PhiSilicaPreparationCoordinatorPath);

        xaml.Should().Contain("x:Name=\"LocalModelPreparationProgressPanel\"");
        xaml.Should().Contain("x:Name=\"LocalModelPreparationStatusText\"");
        xaml.Should().Contain("x:Name=\"LocalModelPreparationProgressBar\"");
        xaml.Should().Contain("IsIndeterminate=\"True\"");

        content.Should().Contain("ShowLocalModelPreparationProgress");
        content.Should().Contain("PhiSilicaModelPreparationCoordinator.Instance.CreatePreparingSnapshot",
            "string-only progress callbacks should resume the shared coordinator snapshot after navigation");
        content.Should().Contain("HideLocalModelPreparationProgress");
        content.Should().Contain("PhiSilicaModelPreparationCoordinator.Instance.ProgressChanged += OnPhiSilicaPreparationProgressChanged");
        content.Should().Contain("SyncLocalModelPreparationProgressFromCoordinator");
        content.Should().MatchRegex(@"PromptAndPrepareIfNeededAsync\([\s\S]*ShowDialogAsync,\s*ct,\s*ShowLocalModelPreparationProgress");

        promptService.Should().Contain("Action<string>? reportPreparationProgress");
        promptService.Should().Contain("PhiSilicaModelPreparationCoordinator.Instance.EnsureReadyAsync");

        coordinator.Should().Contain("Get-DeliveryOptimizationStatus");
        coordinator.Should().Contain("DeliveryOptimizationPollInterval");
        coordinator.Should().Contain("CreateDeliveryOptimizationSnapshot");
        coordinator.Should().Contain("ProgressPercent");
        coordinator.Should().Contain("PhiSilicaResources.ProgressKeys.ReusingExisting");
        coordinator.Should().Contain("PhiSilicaResources.ProgressKeys.DeliveryOptimizationEstimate");
        coordinator.Should().Contain("CancellationToken.None",
            "navigation/query cancellation should not cancel the Windows-managed model preparation job");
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

    private static string GetMethodBody(string codeBehind, string methodName)
    {
        var prefixes = new[]
        {
            "private void",
            "public void",
            "internal void",
            "public static void",
            "internal static void",
            "private async void",
            "private async Task",
            "private async Task<string?>",
            "protected override void"
        };
        var start = prefixes
            .Select(prefix => codeBehind.IndexOf($"{prefix} {methodName}(", StringComparison.Ordinal))
            .Where(index => index >= 0)
            .DefaultIfEmpty(-1)
            .Min();
        start.Should().BeGreaterOrEqualTo(0, $"{methodName} should exist");

        var braceStart = codeBehind.IndexOf('{', start);
        braceStart.Should().BeGreaterThan(start, $"{methodName} should have a body");

        var depth = 0;
        for (var i = braceStart; i < codeBehind.Length; i++)
        {
            if (codeBehind[i] == '{')
            {
                depth++;
            }
            else if (codeBehind[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return codeBehind.Substring(braceStart, i - braceStart + 1);
                }
            }
        }

        throw new InvalidOperationException($"Could not parse {methodName} body.");
    }
}
