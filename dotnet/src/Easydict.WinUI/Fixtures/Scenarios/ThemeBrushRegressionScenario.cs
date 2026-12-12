using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;

namespace Easydict.WinUI.Fixtures.Scenarios;

// Frozen inventory from master for issue #278. Keep keys already fixed by #283.
internal sealed class ThemeBrushRegressionScenario : IFixtureScenario
{
    private static readonly (string Key, bool Secondary)[] Keys =
    [
        ("TextFillColorDisabledBrush", true),
        ("ComboBoxHeaderForegroundDisabled", true),
        ("ComboBoxHeaderForegroundThemeBrush", false),
        ("TextControlHeaderForeground", false),
        ("TextControlHeaderForegroundDisabled", true),
        ("TextControlHeaderForegroundThemeBrush", false),
        ("SliderHeaderForeground", false),
        ("SliderHeaderForegroundDisabled", true),
        ("SliderHeaderForegroundThemeBrush", false),
        ("RadioButtonsHeaderForeground", false),
        ("RadioButtonsHeaderForegroundDisabled", true),
        ("ToggleSwitchContentForeground", false),
        ("ToggleSwitchContentForegroundDisabled", true),
        ("ToggleSwitchHeaderForeground", false),
        ("ToggleSwitchHeaderForegroundDisabled", true),
        ("ToggleSwitchForegroundThemeBrush", false),
        ("ToggleSwitchDisabledForegroundThemeBrush", true),
        ("ToggleSwitchHeaderForegroundThemeBrush", false),
        ("ToggleSwitchHeaderDisabledForegroundThemeBrush", true),
        ("ExpanderForeground", false),
        ("ExpanderForegroundPointerOver", false),
        ("ExpanderForegroundPressed", false),
        ("ExpanderDisabledForeground", true),
        ("ExpanderHeaderForegroundPointerOver", false),
        ("ExpanderHeaderForegroundPressed", false),
        ("ExpanderHeaderDisabledForeground", true),
        ("ExpanderChevronPointerOverForeground", false),
        ("ExpanderChevronPressedForeground", false),
        ("CheckBoxForegroundUnchecked", false),
        ("CheckBoxForegroundUncheckedPointerOver", false),
        ("CheckBoxForegroundUncheckedPressed", false),
        ("CheckBoxForegroundUncheckedDisabled", true),
        ("CheckBoxForegroundCheckedPointerOver", false),
        ("CheckBoxForegroundCheckedPressed", false),
        ("CheckBoxForegroundCheckedDisabled", true),
        ("CheckBoxForegroundIndeterminate", false),
        ("CheckBoxForegroundIndeterminatePointerOver", false),
        ("CheckBoxForegroundIndeterminatePressed", false),
        ("CheckBoxForegroundIndeterminateDisabled", true),
    ];

    private StackPanel? _root;
    private StackPanel? _surface;
    private FixtureContext? _context;
    private string _scope = "global";
    private readonly List<Dictionary<string, object?>> _steps = [];
    private readonly Dictionary<string, Border> _swatches = [];
    private readonly List<(CheckBox Control, string Prefix, string State, string Key)> _checks = [];
    private readonly List<(Expander Control, string State, string Key)> _expanders = [];
    private readonly List<(Control Control, string Part, string Key)> _headers = [];

    public FixtureScenarioDescriptor Descriptor { get; } = new(
        "theme.brushes-regression", "Theme brush regression", "Theme",
        ["global", "settings", "minimal", "saved-items"], ["light", "dark", "capture"]);

    public FrameworkElement BuildContent(FixtureContext context)
    {
        _context = context;
        _root = new StackPanel();
        BuildScope("global");
        return _root;
    }

    private void BuildScope(string scope)
    {
        _scope = scope;
        _root!.Children.Clear();
        _steps.Clear();
        _swatches.Clear();
        _checks.Clear();
        _expanders.Clear();
        _headers.Clear();

        // Use real ThemeResource bindings on elements, not dictionary indexers
        // (which do not necessarily use the element's effective theme).
        var dictionary = scope switch
        {
            "global" => "",
            "settings" => "<ResourceDictionary Source=\"ms-appx:///Themes/SettingsPageResources.xaml\"/>",
            "minimal" => "<ResourceDictionary Source=\"ms-appx:///Themes/MinimalResources.xaml\"/>",
            "saved-items" => "<ResourceDictionary Source=\"ms-appx:///Themes/SavedItems.xaml\"/>",
            _ => throw new ArgumentException($"Unknown scope {scope}")
        };
        var resources = dictionary.Length == 0 ? "" :
            $"<StackPanel.Resources><ResourceDictionary><ResourceDictionary.MergedDictionaries>{dictionary}</ResourceDictionary.MergedDictionaries></ResourceDictionary></StackPanel.Resources>";
        var rows = Keys.Chunk(3).Select(row =>
            "<StackPanel Orientation=\"Horizontal\" Spacing=\"4\">" +
            string.Concat(row.Select(k => $"<Border Width=\"24\" Height=\"24\" Background=\"{{ThemeResource {k.Key}}}\"/>")) +
            "</StackPanel>");
        _surface = (StackPanel)XamlReader.Load(
            "<StackPanel xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Spacing=\"4\">" +
            resources + string.Concat(rows) + "</StackPanel>");
        _root.Children.Add(_surface);
        var index = 0;
        foreach (var row in _surface.Children.OfType<StackPanel>())
            foreach (var border in row.Children.OfType<Border>())
                _swatches.Add(Keys[index++].Key, border);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        _surface.Children.Add(controls);
        foreach (var (prefix, value) in new (string, bool?)[] { ("Unchecked", false), ("Checked", true), ("Indeterminate", null) })
        {
            var column = new StackPanel { Spacing = 2 };
            controls.Children.Add(column);
            foreach (var state in new[] { "Normal", "PointerOver", "Pressed", "Disabled" })
            {
                var check = new CheckBox { Content = prefix + " " + state, IsThreeState = true, IsChecked = value,
                    IsEnabled = state != "Disabled", IsHitTestVisible = false };
                column.Children.Add(check);
                _checks.Add((check, prefix, state, "CheckBoxForeground" + prefix + (state == "Normal" ? "" : state)));
            }
        }
        var extra = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        _surface.Children.Add(extra);
        foreach (var state in new[] { "Normal", "PointerOver", "Pressed", "Disabled" })
        {
            var expander = new Expander { Header = state, Content = new TextBlock { Text = "Options" },
                IsExpanded = true, IsEnabled = state != "Disabled", IsHitTestVisible = false };
            extra.Children.Add(expander);
            var key = state switch { "Normal" => "ExpanderHeaderForeground",
                "Disabled" => "ExpanderHeaderDisabledForeground", _ => "ExpanderHeaderForeground" + state };
            _expanders.Add((expander, state, key));
        }
        var headers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        _surface.Children.Add(headers);
        foreach (var enabled in new[] { true, false })
        {
            var suffix = enabled ? "" : "Disabled";
            var combo = new ComboBox { Header = "Service", IsEnabled = enabled };
            combo.Items.Add("Fixture");
            combo.SelectedIndex = 0;
            var input = new TextBox { Header = "Text", Text = "Fixture", IsEnabled = enabled };
            var slider = new Slider { Header = "Slider", Width = 100, IsEnabled = enabled };
            var radio = new RadioButtons { Header = "Radio", IsEnabled = enabled };
            radio.Items.Add("Fixture");
            var toggle = new ToggleSwitch { Header = "Toggle", IsEnabled = enabled, IsOn = enabled };
            foreach (var item in new Control[] { combo, input, slider, radio, toggle })
                headers.Children.Add(item);
            _headers.Add((combo, "HeaderContentPresenter", "ComboBoxHeaderForeground" + suffix));
            _headers.Add((input, "HeaderContentPresenter", "TextControlHeaderForeground" + suffix));
            _headers.Add((slider, "HeaderContentPresenter", "SliderHeaderForeground" + suffix));
            _headers.Add((radio, "HeaderContentPresenter", "RadioButtonsHeaderForeground" + suffix));
            _headers.Add((toggle, "HeaderContentPresenter", "ToggleSwitchHeaderForeground" + suffix));
        }
    }

    public Task ApplyPresetAsync(string presetName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        BuildScope(presetName);
        return Task.CompletedTask;
    }

    public async Task InvokeActionAsync(string actionName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (actionName != "capture")
            _context!.SetTheme(actionName switch
            {
                "light" => ElementTheme.Light, "dark" => ElementTheme.Dark,
                _ => throw new ArgumentException($"Unknown action {actionName}")
            });
        await CaptureStepAsync(ct);
    }

    private static T? FindPart<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T part && part.Name == name) return part;
            if (FindPart<T>(child, name) is { } found) return found;
        }
        return null;
    }

    private static string? CurrentState(Control control, string group) =>
        VisualTreeHelper.GetChildrenCount(control) > 0 &&
        VisualTreeHelper.GetChild(control, 0) is FrameworkElement template
            ? VisualStateManager.GetVisualStateGroups(template)
                .FirstOrDefault(g => g.Name == group)?.CurrentState?.Name : null;

    internal async Task CaptureStepAsync(CancellationToken ct = default)
    {
        await FixtureAutomationBridge.WaitForRenderIdleAsync();
        var entered = new Dictionary<string, bool>();
        foreach (var (control, prefix, state, key) in _checks)
        {
            control.ApplyTemplate();
            if (state is "PointerOver" or "Pressed")
                entered[key] = VisualStateManager.GoToState(control, prefix + state, false);
        }
        foreach (var (control, state, key) in _expanders)
        {
            control.ApplyTemplate();
            if (FindPart<ToggleButton>(control, "ExpanderHeader") is { } header)
            {
                header.ApplyTemplate();
                if (state is "PointerOver" or "Pressed")
                    entered[key] = VisualStateManager.GoToState(header, state, false);
            }
        }
        await FixtureAutomationBridge.WaitForRenderIdleAsync();
        var resources = new Dictionary<string, object?>();
        // The swatches are opaque and solid, so a center pixel has no glyph AA.
        foreach (var (key, border) in _swatches)
        {
            ct.ThrowIfCancellationRequested();
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(border);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();
            var offset = ((bitmap.PixelHeight / 2) * bitmap.PixelWidth + bitmap.PixelWidth / 2) * 4;
            var pixel = pixels.Length >= offset + 4 && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0
                ? $"#{pixels[offset + 3]:X2}{pixels[offset + 2]:X2}{pixels[offset + 1]:X2}{pixels[offset]:X2}" : null;
            resources[key] = new { brush = FixtureRegistry.BrushToHex(border.Background), pixel };
        }
        var controls = new List<object>();
        foreach (var (control, prefix, state, key) in _checks)
            controls.Add(new { key, kind = "checkbox", requested = prefix + state,
                actual = CurrentState(control, "CombinedStates"),
                forced = entered.TryGetValue(key, out var ok) ? (bool?)ok : null,
                color = FixtureRegistry.BrushToHex(FindPart<ContentPresenter>(control, "ContentPresenter")?.Foreground) });
        foreach (var (control, state, key) in _expanders)
        {
            var header = FindPart<ToggleButton>(control, "ExpanderHeader");
            controls.Add(new { key, kind = "expander", requested = state,
                actual = header is null ? null : CurrentState(header, "CommonStates"),
                forced = entered.TryGetValue(key, out var ok) ? (bool?)ok : null,
                color = FixtureRegistry.BrushToHex(header is null ? null : FindPart<ContentPresenter>(header, "ContentPresenter")?.Foreground),
                chevron = FixtureRegistry.BrushToHex(FindPart<AnimatedIcon>(control, "ExpandCollapseChevron")?.Foreground) });
        }
        foreach (var (control, part, key) in _headers)
            controls.Add(new { key, kind = "header", enabled = control.IsEnabled,
                color = FixtureRegistry.BrushToHex(FindPart<ContentPresenter>(control, part)?.Foreground) });
        var step = new Dictionary<string, object?>
        {
            ["theme"] = _surface!.ActualTheme.ToString(), ["resources"] = resources, ["controls"] = controls
        };
        _steps.Add(step);
        if (_context!.Options.DumpStatePath is { Length: > 0 } path)
        {
            var stem = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileNameWithoutExtension(path));
            await FixtureAutomationBridge.DumpStateJsonAsync(step, $"{stem}-step-{_steps.Count:D2}.json");
            await FixtureAutomationBridge.DumpElementPngAsync(_surface, $"{stem}-step-{_steps.Count:D2}.png");
        }
    }

    public IReadOnlyDictionary<string, object?> CaptureState() => new Dictionary<string, object?>
    {
        ["actualTheme"] = _surface?.ActualTheme.ToString(), ["scope"] = _scope, ["steps"] = _steps
    };

    public void Dispose()
    {
        _root = null;
        _surface = null;
        _context = null;
        _steps.Clear();
        _swatches.Clear();
        _checks.Clear();
        _expanders.Clear();
        _headers.Clear();
    }
}
