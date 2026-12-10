using Easydict.TranslationService;
using Easydict.WinUI.Views.Controls;
using Microsoft.UI.Xaml;

namespace Easydict.WinUI.Views;

public partial class MainPage
{
    internal FrameworkElement MountFixtureResults()
    {
        using var manager = new TranslationManager();
        InitializeServiceResults(reason: "Fixture", fixtureManager: manager);

        foreach (var control in _resultControls)
        {
            control.QueryRequested -= OnServiceQueryRequested;
            control.FoundryLocalStartRequested -= OnFoundryLocalStartRequested;
            control.FavoriteRequested -= OnFavoriteRequested;
            control.ThemeRoot = ResultsPanel;
            control.SetFavoriteState(isVisible: false, isFavorited: false);
        }

        QuickOutputCardContent.Children.Remove(ResultsPanel);
        return ResultsPanel;
    }

    internal IReadOnlyList<string?> CaptureFixtureResultIds() =>
        ResultsPanel.Items.OfType<IServiceResultView>()
            .Where(view => view.Element is { Visibility: Visibility.Visible, ActualHeight: > 0 })
            .Select(view => view.ServiceResult?.ServiceId)
            .ToArray();

    internal void ReleaseFixtureResults() => ReleaseServiceResultControls();
}
