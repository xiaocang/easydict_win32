using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Easydict.WinUI.Fixtures.Scenarios;

internal sealed class LegacyCopilotConfigScenario : IFixtureScenario
{
    private const string RenamedProfile = "Fixture legacy Copilot (renamed)";
    private MainPage? _mainPage;
    private SettingsPage? _settingsPage;
    private StackPanel? _root;
    private IReadOnlyList<string> _configuredServiceIds = [];

    public FixtureScenarioDescriptor Descriptor { get; } = new(
        "config.legacy-copilot", "Legacy Copilot configuration", "Settings", [], ["rename-and-save"]);

    public FrameworkElement BuildContent(FixtureContext context)
    {
        var settings = SettingsService.Instance;
        var profile = settings.AiServiceProfiles.SingleOrDefault(candidate => candidate.ProviderType == "copilot");
        var root = new StackPanel { Spacing = 12 };
        _root = root;
        if (AiProviderCatalog.IsAvailable("copilot") || profile is null || settings.AiServiceProfiles.Count != 1
            || profile.Configuration.Count != 0 || string.IsNullOrEmpty(context.SandboxConfigDir))
        {
            root.Children.Add(new TextBlock
            {
                Text = "Use the legacy Copilot snapshot and an Unpackaged build with IncludeCopilotWorker=false.",
                TextWrapping = TextWrapping.Wrap
            });
            return root;
        }

        _configuredServiceIds = settings.MainWindowEnabledServices.ToArray();
        root.Children.Add(new TextBlock { Text = "Main window result cards" });
        _mainPage = new MainPage(fixture: true);
        root.Children.Add(_mainPage.MountFixtureResults());

        _settingsPage = new SettingsPage(fixture: true);
        root.Children.Add(_settingsPage.MountLegacyProfileEditor(profile.ProfileId));
        return root;
    }

    public Task ApplyPresetAsync(string presetName, CancellationToken ct = default) =>
        throw new ArgumentException($"Unknown legacy configuration preset '{presetName}'.", nameof(presetName));

    public Task InvokeActionAsync(string actionName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (actionName != "rename-and-save")
            throw new ArgumentException($"Unknown legacy configuration action '{actionName}'.", nameof(actionName));

        GetEditor().SaveLegacyProfileFixture(RenamedProfile);
        return Task.CompletedTask;
    }

    public IReadOnlyDictionary<string, object?> CaptureState() =>
        new Dictionary<string, object?>
        {
            ["actualTheme"] = _root?.ActualTheme.ToString(),
            ["canvasBackground"] = FixtureRegistry.BrushToHex(
                (_root is not null ? VisualTreeHelper.GetParent(_root) as Border : null)?.Background),
            ["configuredServiceIds"] = _configuredServiceIds,
            ["resultCardIds"] = _mainPage?.CaptureFixtureResultIds(),
            ["editor"] = GetEditor().CaptureLegacyProfileEditor(),
        };

    private SettingsPage GetEditor() => _settingsPage
        ?? throw new InvalidOperationException("The legacy Copilot snapshot and provider-excluded build are required.");

    public void Dispose()
    {
        _root = null;
        _mainPage?.ReleaseFixtureResults();
        _mainPage = null;
        _settingsPage = null;
    }
}
