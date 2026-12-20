namespace Easydict.WinUI.Views;

public sealed partial class MainPage
{
    private void OnLanguageComboDropDownOpened(object? sender, object e)
    {
        if (sender is not ComboBox combo) return;
        combo.ApplyTemplate();
        if (combo.FindName("Popup") is Microsoft.UI.Xaml.Controls.Primitives.Popup popup)
        {
            // WinUI normally puts the list below the selector (or flips it upward
            // in a short window). Offset it upward by the control height so the
            // list's top edge lines up with the selector's top edge.
            popup.VerticalOffset = -(combo.ActualHeight + 4);
        }
    }
}
