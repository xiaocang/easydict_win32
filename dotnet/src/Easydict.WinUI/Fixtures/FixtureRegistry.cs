using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Easydict.WinUI.Fixtures;

public sealed record FixtureScenarioDescriptor(
    string Id,
    string Title,
    string Category,
    IReadOnlyList<string> Presets,
    IReadOnlyList<string> Actions);

public sealed class FixtureContext
{
    public required FixtureLaunchOptions Options { get; init; }
    public required string SandboxConfigDir { get; init; }
    public required Action<ElementTheme> SetTheme { get; init; }
    public required Action<int, int> ResizeWindow { get; init; }
}

public interface IFixtureScenario : IDisposable
{
    FixtureScenarioDescriptor Descriptor { get; }
    FrameworkElement BuildContent(FixtureContext context);
    Task ApplyPresetAsync(string presetName, CancellationToken ct = default);
    Task InvokeActionAsync(string actionName, CancellationToken ct = default);
    IReadOnlyDictionary<string, object?> CaptureState();

    /// <summary>
    /// Lets a scenario hold the start of automation until the UI it drives is laid out. The default
    /// is ready immediately, so only scenarios that press real controls override it.
    /// </summary>
    Task<bool> WaitForActionReadyAsync(CancellationToken ct = default) => Task.FromResult(true);
}

public static class FixtureRegistry
{
    private static readonly Dictionary<string, Func<IFixtureScenario>> Factories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["card.word-click"] = () => new Scenarios.WordClickCardScenario(),
        ["card.markdown-latex"] = () => new Scenarios.MarkdownLatexCardScenario(),
        ["theme.brushes-gallery"] = () => new Scenarios.ThemeBrushesGalleryScenario(),
        ["theme.brushes-regression"] = () => new Scenarios.ThemeBrushRegressionScenario(),
        ["config.legacy-copilot"] = () => new Scenarios.LegacyCopilotConfigScenario(),
    };

    public static IReadOnlyCollection<string> Ids => Factories.Keys;

    public static IFixtureScenario Create(string scenarioId)
    {
        if (!Factories.TryGetValue(scenarioId, out var factory))
            throw new ArgumentException($"Unknown fixture scenario: '{scenarioId}'. Available: {string.Join(", ", Factories.Keys)}");

        return factory();
    }

    public static string? BrushToHex(Brush? brush) =>
        brush is SolidColorBrush scb
            ? $"#{scb.Color.A:X2}{scb.Color.R:X2}{scb.Color.G:X2}{scb.Color.B:X2}"
            : null;
}
