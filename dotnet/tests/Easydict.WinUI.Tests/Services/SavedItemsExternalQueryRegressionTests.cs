using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Source-level regression checks for external queries arriving during Saved Items leave confirmation.
/// </summary>
[Trait("Category", "Regression")]
public class SavedItemsExternalQueryRegressionTests
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string AppPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "App.xaml.cs");
    private static readonly string SavedItemsStatePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SavedItemsPage.State.cs");
    private static readonly string SavedItemsInteractionPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SavedItemsPage.Interaction.cs");

    [Fact]
    public void PageMutations_DoNotSuppressUnrelatedStoreNotifications()
    {
        var page = File.ReadAllText(Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SavedItemsPage.xaml.cs"));
        var notificationStart = page.IndexOf("private void OnSavedItemsChanged", StringComparison.Ordinal);
        notificationStart.Should().BeGreaterOrEqualTo(0);
        var notificationEnd = page.IndexOf("\n    private ", notificationStart + 1, StringComparison.Ordinal);
        notificationEnd.Should().BeGreaterThan(notificationStart);
        var notification = page[notificationStart..notificationEnd];

        page.Should().NotContain("_selfMutationInProgress");
        notification.Should().Contain("DispatcherQueue.TryEnqueue");
        notification.Should().Contain("_isPageLoaded && !_savingFavoriteMetadata && !HasUnsavedFavoriteChanges");
        notification.Should().Contain("RestoreSectionAsync");
    }

    [Fact]
    public void ExternalQueryDuringSavedItemsPrompt_IsQueuedAndLatestArrivalReplacesIt()
    {
        var app = File.ReadAllText(AppPath);
        var savedItems = File.ReadAllText(SavedItemsInteractionPath);

        app.Should().Contain("QueueExternalQuery(text, sourceKind, focusedServiceId, profile, requestGeneration, fromSavedItems: true);")
            .And.Contain("if (frame.Content is Views.SavedItemsPage savedItemsPage && savedItemsPage.IsSavedItemsDialogOpen)")
            .And.Contain("savedItemsPage.RoutePendingExternalQueryAfterSavedItemsDialogAsync();")
            .And.Contain("_pendingExternalQuerySource = sourceKind;")
            .And.Contain("_pendingExternalQueryServiceId = focusedServiceId;");
        savedItems.Should().Contain("internal bool IsSavedItemsDialogOpen => _savedItemsDialogOpen;")
            .And.Contain("if (dialogCompletion is not null && !await dialogCompletion)");
    }

    [Fact]
    public void RemoveAndDeleteDialogs_DeferExternalQueriesUntilTheirActionsFinish()
    {
        var page = File.ReadAllText(Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SavedItemsPage.xaml.cs"));
        var interaction = File.ReadAllText(SavedItemsInteractionPath);
        var removeStart = page.IndexOf("private async void OnRemoveFavoriteClicked", StringComparison.Ordinal);
        var deleteStart = page.IndexOf("private async void OnDeleteHistoryClicked", removeStart, StringComparison.Ordinal);
        var confirmStart = page.IndexOf("private async Task<bool> ConfirmAsync", deleteStart, StringComparison.Ordinal);
        removeStart.Should().BeGreaterOrEqualTo(0);
        deleteStart.Should().BeGreaterThan(removeStart);
        confirmStart.Should().BeGreaterThan(deleteStart);
        var remove = page[removeStart..deleteStart];
        var delete = page[deleteStart..confirmStart];

        foreach (var handler in new[] { remove, delete })
        {
            handler.Should().Contain("var dialogCompletion = BeginSavedItemsDialog();")
                .And.Contain("finally")
                .And.Contain("CompleteSavedItemsDialog(dialogCompletion, canLeave: true);");
            handler.IndexOf("CompleteSavedItemsDialog(dialogCompletion, canLeave: true);", StringComparison.Ordinal)
                .Should().BeGreaterThan(handler.IndexOf("await LoadAsync();", StringComparison.Ordinal));
        }

        interaction.Should().Contain("private TaskCompletionSource<bool>? BeginSavedItemsDialog()")
            .And.Contain("private void CompleteSavedItemsDialog(TaskCompletionSource<bool> completion, bool canLeave)")
            .And.Contain("_savedItemsDialogOpen = false;")
            .And.Contain("completion.TrySetResult(canLeave);");
    }

    [Fact]
    public void SavedItemsQueuedQuery_RoutesBackToMainPageAfterAnyAcceptedDestination()
    {
        var app = File.ReadAllText(AppPath);

        app.Should().Contain("_pendingExternalQueryFromSavedItems && _pendingExternalQueryText is { Length: > 0 } && frame.Content is not MainPage")
            .And.Contain("frame.Navigate(typeof(MainPage));")
            .And.Contain("_pendingExternalQueryFromSavedItems = false;");
        app.Should().Contain("if (frame.Content is SettingsPage)")
            .And.Contain("QueueExternalQuery(text, sourceKind, focusedServiceId, profile, requestGeneration);");
    }

    [Fact]
    public void SavedItemsLeavePrompt_CancelDropsQueuedExternalQuery()
    {
        var state = File.ReadAllText(SavedItemsStatePath);
        var interaction = File.ReadAllText(SavedItemsInteractionPath);
        var app = File.ReadAllText(AppPath);

        state.Should().Contain("if (!await ConfirmLeaveFavoriteAsync())")
            .And.Contain("App.CancelPendingExternalQuery();");
        interaction.Should().Contain("App.CancelPendingExternalQuery();");
        app.Should().Contain("internal static void CancelPendingExternalQuery()")
            .And.Contain("app._pendingExternalQueryText = null;")
            .And.Contain("app._pendingExternalQueryServiceId = null;");
    }

    [Fact]
    public void ConcurrentExternalQueries_WaitForOppositeModeSwitchAndOnlyLatestWritesInput()
    {
        var mainPage = File.ReadAllText(Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MainPage.xaml.cs"));

        mainPage.Should().Contain("return _modeSwitchTarget == newMode && _modeSwitchCompletion is { } pendingSwitch")
            .And.Contain("completion.TrySetResult(_currentMode == newMode);")
            .And.Contain("_externalTranslationRequests.RunLatestAsync(")
            .And.Contain("EnsureTranslationModeForExternalQueryAsync(requestVersion)")
            .And.Contain("_externalTranslationRequests.IsCurrent(requestVersion)")
            .And.Contain("_pendingExternalTranslation = (text, sourceKind, focusedServiceId, version);");
    }

    [Fact]
    public void SavedItemsQueuedQuery_RejectsStaleDispatcherDeliveryByIngressGeneration()
    {
        var app = File.ReadAllText(AppPath);
        var showStart = app.IndexOf("public static void ShowMainWindowWithText(", StringComparison.Ordinal);
        var staticCoreStart = app.IndexOf("private static void ShowMainWindowWithTextCore(", showStart, StringComparison.Ordinal);
        var pendingQueryStart = app.IndexOf("internal static void CancelPendingExternalQuery(", staticCoreStart, StringComparison.Ordinal);
        var coreStart = app.IndexOf("private void ShowMainWindowWithTextCore(", pendingQueryStart, StringComparison.Ordinal);
        var navigationStart = app.IndexOf("private void OnRootFrameNavigated(", coreStart, StringComparison.Ordinal);
        showStart.Should().BeGreaterOrEqualTo(0);
        staticCoreStart.Should().BeGreaterThan(showStart);
        pendingQueryStart.Should().BeGreaterThan(staticCoreStart);
        coreStart.Should().BeGreaterThan(pendingQueryStart);
        navigationStart.Should().BeGreaterThan(coreStart);

        var ingress = app[showStart..pendingQueryStart];
        var core = app[coreStart..navigationStart];
        ingress.IndexOf("Interlocked.Increment(ref app._externalQueryRequestGeneration)", StringComparison.Ordinal)
            .Should().BeLessThan(ingress.IndexOf("TryEnqueue", StringComparison.Ordinal),
                "request order is assigned before dispatcher callbacks can run");
        core.Should().Contain("requestGeneration != Volatile.Read(ref _externalQueryRequestGeneration)");
        app.Should().Contain("_pendingExternalQueryGeneration = requestGeneration;")
            .And.Contain("if (requestGeneration != Volatile.Read(ref _externalQueryRequestGeneration))")
            .And.Contain("mainPage.SetTextAndTranslateWhenReady(queued, kind, service);");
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
