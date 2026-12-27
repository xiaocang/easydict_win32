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
    public void ExternalQueryDuringSavedItemsPrompt_IsQueuedAndLatestArrivalReplacesIt()
    {
        var app = File.ReadAllText(AppPath);
        var savedItems = File.ReadAllText(SavedItemsInteractionPath);

        app.Should().Contain("QueueExternalQuery(text, sourceKind, focusedServiceId, fromSavedItems: true);")
            .And.Contain("if (frame.Content is Views.SavedItemsPage savedItemsPage && savedItemsPage.IsLeaveDialogOpen)")
            .And.Contain("savedItemsPage.RoutePendingExternalQueryAfterLeavePromptAsync();")
            .And.Contain("_pendingExternalQuerySource = sourceKind;")
            .And.Contain("_pendingExternalQueryServiceId = focusedServiceId;");
        savedItems.Should().Contain("internal bool IsLeaveDialogOpen => _leaveDialogOpen;")
            .And.Contain("if (leavePrompt is not null && !await leavePrompt)");
    }

    [Fact]
    public void SavedItemsQueuedQuery_RoutesBackToMainPageAfterAnyAcceptedDestination()
    {
        var app = File.ReadAllText(AppPath);

        app.Should().Contain("_pendingExternalQueryFromSavedItems && _pendingExternalQueryText is { Length: > 0 } && frame.Content is not MainPage")
            .And.Contain("frame.Navigate(typeof(MainPage));")
            .And.Contain("_pendingExternalQueryFromSavedItems = false;");
        app.Should().Contain("if (frame.Content is SettingsPage)")
            .And.Contain("QueueExternalQuery(text, sourceKind, focusedServiceId);");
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
