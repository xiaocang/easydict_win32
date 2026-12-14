using System.Globalization;
using Microsoft.UI.Xaml;

namespace Easydict.WinUI.Fixtures;

public sealed record FixtureLaunchOptions
{
    public bool IsFixtureMode { get; init; }
    public string? InstanceId { get; init; }
    public string? ScenarioId { get; init; }
    public string? Preset { get; init; }
    public ElementTheme? Theme { get; init; }
    public int Width { get; init; } = 520;
    public int Height { get; init; } = 720;
    public double FontScale { get; init; } = 1.0;
    public string? ConfigPath { get; init; }
    public IReadOnlyList<string> Actions { get; init; } = [];
    public string? DumpPngPath { get; init; }
    public string? DumpStatePath { get; init; }
    public bool ExitAfterDump { get; init; }

    public static FixtureLaunchOptions Parse(string[] args)
    {
        var isFixture = false;
        string? instanceId = null;
        string? scenarioId = null;
        string? preset = null;
        ElementTheme? theme = null;
        var width = 520;
        var height = 720;
        var fontScale = 1.0;
        string? configPath = null;
        var actions = new List<string>();
        string? dumpPng = null;
        string? dumpState = null;
        var exitAfterDump = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--fixture":
                    isFixture = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        scenarioId = args[++i];
                    break;
                case "--instance-id" when i + 1 < args.Length:
                    instanceId = args[++i];
                    break;
                case "--preset" when i + 1 < args.Length:
                    preset = args[++i];
                    break;
                case "--theme" when i + 1 < args.Length:
                    theme = args[++i].ToLowerInvariant() switch
                    {
                        "light" => ElementTheme.Light,
                        "dark" => ElementTheme.Dark,
                        _ => ElementTheme.Default
                    };
                    break;
                case "--width" when i + 1 < args.Length && int.TryParse(args[i + 1], out var w):
                    width = w;
                    i++;
                    break;
                case "--height" when i + 1 < args.Length && int.TryParse(args[i + 1], out var h):
                    height = h;
                    i++;
                    break;
                    case "--font-scale" when i + 1 < args.Length &&
                        double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s):
                        fontScale = Math.Clamp(s, 0.85, 1.4);
                    i++;
                    break;
                case "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--action" when i + 1 < args.Length:
                    actions.Add(args[++i]);
                    break;
                case "--dump-png" when i + 1 < args.Length:
                    dumpPng = args[++i];
                    break;
                case "--dump-state" when i + 1 < args.Length:
                    dumpState = args[++i];
                    break;
                case "--exit-after-dump":
                    exitAfterDump = true;
                    break;
            }
        }

        return new FixtureLaunchOptions
        {
            IsFixtureMode = isFixture,
            InstanceId = instanceId,
            ScenarioId = scenarioId,
            Preset = preset,
            Theme = theme,
            Width = width,
            Height = height,
            FontScale = fontScale,
            ConfigPath = configPath,
            Actions = actions,
            DumpPngPath = dumpPng,
            DumpStatePath = dumpState,
            ExitAfterDump = exitAfterDump
        };
    }
}
