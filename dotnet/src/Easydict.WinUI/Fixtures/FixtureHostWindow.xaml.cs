using Easydict.WinUI.Fixtures.Scenarios;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;
using Easydict.WinUI.Services;

namespace Easydict.WinUI.Fixtures;

public sealed partial class FixtureHostWindow : Window
{
    private readonly FixtureLaunchOptions _options;
    private readonly FixtureContext _context;
    private IFixtureScenario? _scenario;

    public FixtureHostWindow(FixtureLaunchOptions options)
    {
        _options = options;
        MarkdownRenderDiagnostics.ConfigureInstance(options.InstanceId);
        InitializeComponent();
        Title = $"[Fixture:{options.InstanceId ?? "fixture"}] Easydict";

        var hWnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new Windows.Graphics.SizeInt32(options.Width, options.Height));

        var theme = options.Theme ?? ElementTheme.Light;
        var themeItem = ThemeCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, theme.ToString()));
        if (themeItem is not null) ThemeCombo.SelectedItem = themeItem;
        ThemeCombo.SelectionChanged += (_, _) => ApplySelectedTheme();
        foreach (var scenarioId in FixtureRegistry.Ids)
            ScenarioCombo.Items.Add(scenarioId);
        ScenarioCombo.SelectionChanged += (_, _) =>
        {
            if (ScenarioCombo.SelectedItem is string scenarioId)
                InitializeScenario(scenarioId);
        };

        _context = new FixtureContext
        {
            Options = options,
            SandboxConfigDir = Environment.GetEnvironmentVariable("EASYDICT_SETTINGS_DIR") ?? string.Empty,
            SetTheme = ApplyTheme,
            ResizeWindow = (width, height) => appWindow.Resize(new Windows.Graphics.SizeInt32(width, height))
        };

        ApplyPresetButton.Click += async (_, _) =>
        {
            if (_scenario is { } scenario && PresetCombo.SelectedItem is string preset)
                await scenario.ApplyPresetAsync(preset);
        };
        RunActionButton.Click += async (_, _) =>
        {
            if (_scenario is { } scenario && ActionCombo.SelectedItem is string action)
            {
                try
                {
                    await scenario.InvokeActionAsync(action);
                }
                catch (TimeoutException ex)
                {
                    Console.Error.WriteLine($"[Easydict Fixture] Action failed: {ex.Message}");
                }
            }
        };
        Closed += (_, _) => _scenario?.Dispose();

        ApplyTheme(theme);
        SettingsService.Instance.ResultFontScale = options.FontScale;
        if (string.IsNullOrWhiteSpace(options.ScenarioId))
        {
            ScenarioCombo.SelectedIndex = 0;
        }
        else
        {
            foreach (var item in ScenarioCombo.Items)
            {
                if (string.Equals(item?.ToString(), options.ScenarioId, StringComparison.OrdinalIgnoreCase))
                {
                    ScenarioCombo.SelectedItem = item;
                    break;
                }
            }
        }
        if (_scenario is null && !string.IsNullOrWhiteSpace(options.ScenarioId))
            throw new ArgumentException($"Unknown fixture scenario '{options.ScenarioId}'.");

        // The word card measures character rects, so it must load before automation touches it.
        if (_scenario is ThemeBrushesGalleryScenario or ThemeBrushRegressionScenario or LegacyCopilotConfigScenario or WordClickCardScenario)
            ((FrameworkElement)Content).Loaded += OnFixtureLoaded;
        else
            _ = RunInitialAutomationSafelyAsync();
    }

    private async void OnFixtureLoaded(object sender, RoutedEventArgs args)
    {
        ((FrameworkElement)sender).Loaded -= OnFixtureLoaded;
        await RunInitialAutomationSafelyAsync();
    }

    private async Task RunInitialAutomationSafelyAsync()
    {
        try
        {
            await RunInitialAutomationAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Easydict Fixture] Automation failed: {ex.Message}");
            Environment.ExitCode = 4;
            if (_options.ExitAfterDump)
                Close();
        }
    }

    private void InitializeScenario(string scenarioId)
    {
        if (string.IsNullOrWhiteSpace(scenarioId))
            return;

        Canvas.Child = null;
        _scenario?.Dispose();
        _scenario = FixtureRegistry.Create(scenarioId);
        PresetCombo.Items.Clear();
        ActionCombo.Items.Clear();
        foreach (var preset in _scenario.Descriptor.Presets)
            PresetCombo.Items.Add(preset);
        foreach (var action in _scenario.Descriptor.Actions)
            ActionCombo.Items.Add(action);
        if (PresetCombo.Items.Count > 0) PresetCombo.SelectedIndex = 0;
        if (ActionCombo.Items.Count > 0) ActionCombo.SelectedIndex = 0;

        Canvas.Child = _scenario.BuildContent(_context);
    }

    private void ApplyTheme(ElementTheme theme)
    {
        if (Content is FrameworkElement root)
            root.RequestedTheme = theme;
        Canvas.RequestedTheme = theme;
    }

    private void ApplySelectedTheme()
    {
        if (ThemeCombo.SelectedItem is ComboBoxItem item)
        {
            var theme = Equals(item.Tag, "Dark") ? ElementTheme.Dark : ElementTheme.Light;
            ApplyTheme(theme);
        }
    }

    private async Task RunInitialAutomationAsync()
    {
        if (_scenario is null)
            return;

        // A pointer scenario needs its target controls laid out before any action runs; waiting here
        // (rather than inside each action) also covers a preset that would otherwise touch them first.
        if (_options.Actions.Count > 0 && !await _scenario.WaitForActionReadyAsync(CancellationToken.None))
        {
            throw new TimeoutException("The fixture scenario did not become ready for its actions.");
        }
        if (!string.IsNullOrWhiteSpace(_options.Preset))
            await _scenario.ApplyPresetAsync(_options.Preset);
        if (_scenario is ThemeBrushRegressionScenario regression && _options.Actions.Count == 0)
            await regression.CaptureStepAsync();
        foreach (var action in _options.Actions)
            await _scenario.InvokeActionAsync(action);

        // An action can supersede the state the preset was waiting for. What matters is not whether
        // an action ran but whether the timeout preset's sizing suppression still governs the current
        // document: toggle-raw ends it (the request is invalidated, the action's state is terminal),
        // while font-scale-1.4 keeps it (the document still owes its fallback). Waiting on the action
        // count alone would export a still-suppressed document on its first visible raw text.
        // Do not export at a fixed delay: cold WebView startup varies between machines.
        if (_scenario is MarkdownLatexCardScenario markdownScenario)
        {
            try
            {
                if (markdownScenario.RequiresFallbackWait)
                {
                    await markdownScenario.WaitForTerminalStateAsync(
                        TimeSpan.FromSeconds(10),
                        CancellationToken.None);
                }
                else if (_options.Actions.Count > 0)
                {
                    await markdownScenario.WaitForActionTerminalStateAsync(
                        TimeSpan.FromSeconds(10),
                        CancellationToken.None);
                }
                else
                {
                    await markdownScenario.WaitForReadyStateAsync(
                        TimeSpan.FromSeconds(10),
                        CancellationToken.None);
                }
            }
            catch (TimeoutException ex)
            {
                Console.Error.WriteLine($"[Easydict Fixture] Markdown terminal state failed: {ex.Message}");
                Environment.ExitCode = 4;
                if (_options.ExitAfterDump)
                    Close();
                return;
            }
        }
        await FixtureAutomationBridge.WaitForRenderIdleAsync();
        if (_scenario is ThemeBrushesGalleryScenario gallery)
        {
            gallery.ApplyForcedStates();
            await FixtureAutomationBridge.WaitForRenderIdleAsync();
        }
        try
        {
            if (!string.IsNullOrWhiteSpace(_options.DumpStatePath))
                await FixtureAutomationBridge.DumpStateJsonAsync(_scenario.CaptureState(), _options.DumpStatePath);
            if (!string.IsNullOrWhiteSpace(_options.DumpPngPath))
            {
                var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                await FixtureAutomationBridge.DumpWindowPngAsync(hWnd, _options.DumpPngPath);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Easydict Fixture] Export failed: {ex.Message}");
            Environment.ExitCode = 3;
        }

        if (_options.ExitAfterDump)
            Close();
    }
}
