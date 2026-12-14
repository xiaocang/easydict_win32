using Easydict.TranslationService.Models;
using Easydict.WinUI.Views.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Easydict.WinUI.Fixtures.Scenarios;

internal sealed class ThemeBrushesGalleryScenario : IFixtureScenario
{
    private sealed record Sample(
        string Name, ComboBox Service, Expander Options, CheckBox TwoPass, TextBox Input, Button Button);

    private readonly List<Sample> _samples = [];
    private Grid? _gallery;
    private FixtureContext? _context;

    public FixtureScenarioDescriptor Descriptor { get; } = new(
        "theme.brushes-gallery", "Theme brushes", "Theme", [], ["light", "dark"]);

    public FrameworkElement BuildContent(FixtureContext context)
    {
        _context = context;
        var gallery = new Grid { ColumnSpacing = 12, Padding = new Thickness(12) };
        _gallery = gallery;
        AddSample(gallery, "Resting", null);
        AddSample(gallery, "PointerOver", "PointerOver");
        AddSample(gallery, "Pressed", "Pressed");
        gallery.Loaded += (_, _) => gallery.DispatcherQueue.TryEnqueue(ApplyForcedStates);
        gallery.ActualThemeChanged += (_, _) => gallery.DispatcherQueue.TryEnqueue(ApplyForcedStates);
        return gallery;
    }

    private void AddSample(Grid gallery, string name, string? state)
    {
        var service = new ComboBox { Header = "Service" };
        service.Items.Add("Fixture service");
        service.SelectedIndex = 0;
        var options = new Expander
        {
            Header = "More options",
            Content = new TextBlock { Text = "Document options" },
        };
        var twoPass = new CheckBox { Content = "Two-pass translation", IsChecked = true };
        var input = new TextBox { PlaceholderText = "Enter text", IsReadOnly = true };
        var button = new Button { Content = "Translate" };
        var column = new StackPanel { Spacing = 8, IsHitTestVisible = state is null };
        column.Children.Add(new TextBlock { Text = state is null ? name : $"{name} (forced)" });
        column.Children.Add(service);
        column.Children.Add(options);
        column.Children.Add(twoPass);
        column.Children.Add(input);
        column.Children.Add(button);
        column.Children.Add(new ServiceResultItem
        {
            IsHitTestVisible = false,
            ServiceResult = new ServiceQueryResult
            {
                ServiceId = "bing",
                ServiceDisplayName = "Translation result",
                EnabledQuery = false,
                IsExpanded = false
            }
        });
        Grid.SetColumn(column, gallery.ColumnDefinitions.Count);
        gallery.ColumnDefinitions.Add(new ColumnDefinition());
        gallery.Children.Add(column);
        _samples.Add(new Sample(name, service, options, twoPass, input, button));
    }

    internal void ApplyForcedStates()
    {
        foreach (var sample in _samples.Where(sample => sample.Name != "Resting"))
        {
            sample.Options.ApplyTemplate();
            if (FindPart<ToggleButton>(sample.Options, "ExpanderHeader") is { } header)
            {
                header.ApplyTemplate();
                VisualStateManager.GoToState(header, sample.Name, false);
            }
            sample.TwoPass.ApplyTemplate();
            VisualStateManager.GoToState(sample.TwoPass, $"Checked{sample.Name}", false);
            VisualStateManager.GoToState(sample.Service, sample.Name, false);
            VisualStateManager.GoToState(sample.Button, sample.Name, false);
            if (sample.Name == "PointerOver")
                VisualStateManager.GoToState(sample.Input, sample.Name, false);
        }
    }

    public Task ApplyPresetAsync(string presetName, CancellationToken ct = default) =>
        throw new ArgumentException($"Unknown theme brush preset '{presetName}'.", nameof(presetName));

    public Task InvokeActionAsync(string actionName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var theme = actionName switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => throw new ArgumentException($"Unknown theme brush action '{actionName}'.", nameof(actionName)),
        };
        (_context ?? throw new InvalidOperationException("Build the gallery first.")).SetTheme(theme);
        return Task.CompletedTask;
    }

    public IReadOnlyDictionary<string, object?> CaptureState() => new Dictionary<string, object?>
    {
        ["actualTheme"] = _gallery?.ActualTheme.ToString(),
        ["samples"] = _samples.ToDictionary(sample => sample.Name, CaptureSample),
    };

    private static Dictionary<string, object?> CaptureSample(Sample sample)
    {
        var header = FindPart<ToggleButton>(sample.Options, "ExpanderHeader");
        return new Dictionary<string, object?>
        {
            ["forced"] = sample.Name != "Resting",
            ["expanderState"] = CurrentState(header, "CommonStates"),
            ["checkBoxState"] = CurrentState(sample.TwoPass, "CombinedStates"),
            ["serviceState"] = CurrentState(sample.Service, "CommonStates"),
            ["inputState"] = CurrentState(sample.Input, "CommonStates"),
            ["buttonState"] = CurrentState(sample.Button, "CommonStates"),
            ["serviceHeader"] = PresenterColor(sample.Service, "HeaderContentPresenter"),
            ["expanderHeader"] = header is null ? null : PresenterColor(header, "ContentPresenter"),
            ["expanderChevron"] = FixtureRegistry.BrushToHex(
                FindPart<AnimatedIcon>(sample.Options, "ExpandCollapseChevron")?.Foreground),
            ["checkedLabel"] = PresenterColor(sample.TwoPass, "ContentPresenter"),
            ["inputBackground"] = FindPart<FrameworkElement>(sample.Input, "BorderElement") switch
            {
                Border border => FixtureRegistry.BrushToHex(border.Background),
                Grid grid => FixtureRegistry.BrushToHex(grid.Background),
                _ => null
            },
            ["buttonForeground"] = PresenterColor(sample.Button, "ContentPresenter"),
        };
    }

    private static string? CurrentState(Control? control, string groupName) =>
        control is not null && VisualTreeHelper.GetChildrenCount(control) > 0
            && VisualTreeHelper.GetChild(control, 0) is FrameworkElement templateRoot
            ? VisualStateManager.GetVisualStateGroups(templateRoot)
                .FirstOrDefault(group => group.Name == groupName)?.CurrentState?.Name
            : null;

    private static string? PresenterColor(DependencyObject parent, string name) =>
        FixtureRegistry.BrushToHex(FindPart<ContentPresenter>(parent, name)?.Foreground);

    private static T? FindPart<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T part && part.Name == name)
                return part;

            if (FindPart<T>(child, name) is { } descendant)
                return descendant;
        }

        return null;
    }

    public void Dispose()
    {
        _samples.Clear();
        _gallery = null;
        _context = null;
    }
}
