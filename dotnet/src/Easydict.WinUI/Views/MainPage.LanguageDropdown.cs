using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Easydict.WinUI.Views;

public sealed partial class MainPage
{
    private void OnLanguageComboDropDownOpened(object? sender, object e)
    {
        if (sender is not ComboBox combo) return;

        // WinUI centers this popup vertically around the ComboBox instead of
        // matching the AppThemeCombo in Settings. Hide its child before the first
        // frame, wait for layout, move it, then reveal it at the final position.
        // This prevents the visible "jump up then drop back" placement flicker.
        var popup = FindTemplatePopup(combo);
        if (popup?.Child is not FrameworkElement child) return;
        child.Opacity = 0;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                // The child is invisible but still arranged; give WinUI one frame
                // to finish its natural placement before measuring coordinates.
                await Task.Delay(32);
                if (child.ActualHeight <= 0) return;
                var popupTop = child.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                var buttonTop = combo.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                popup.VerticalOffset += buttonTop - popupTop;
            }
            finally
            {
                child.Opacity = 1;
            }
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
