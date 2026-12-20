using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Easydict.WinUI.Views;

public sealed partial class MainPage
{
    private void OnLanguageComboDropDownOpened(object? sender, object e)
    {
        if (sender is not ComboBox combo) return;

        // WinUI centers this popup vertically around the ComboBox instead of
        // matching the AppThemeCombo in Settings. Wait until the popup has a
        // measured child, then shift it so its visible top aligns with the button.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            // The popup is measured after DropDownOpened returns.
            await Task.Delay(100);
            var popup = FindTemplatePopup(combo);
            if (popup?.Child is not FrameworkElement child || child.ActualHeight <= 0) return;
            // Measure the actual arranged positions; WinUI's initial vertical
            // placement varies with window height. Move by the exact difference.
            var popupTop = child.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var buttonTop = combo.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            popup.VerticalOffset += buttonTop - popupTop;
        });
    }

    private static Popup? FindTemplatePopup(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Popup popup) return popup;
            if (FindTemplatePopup(child) is { } nested) return nested;
        }
        return null;
    }
}
