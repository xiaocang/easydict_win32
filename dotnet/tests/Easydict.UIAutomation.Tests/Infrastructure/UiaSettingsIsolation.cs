using System.Diagnostics;
using System.Text.Json;

namespace Easydict.UIAutomation.Tests.Infrastructure;

internal static class UiaSettingsIsolation
{
    private const string ExePathEnvironmentVariable = "EASYDICT_EXE_PATH";
    private const string SettingsDirectoryEnvironmentVariable = "EASYDICT_SETTINGS_DIR";

    public static void ApplyTo(ProcessStartInfo startInfo)
    {
        if (TryEnsureSettingsDirectory() is { } settingsDirectory)
        {
            startInfo.Environment[SettingsDirectoryEnvironmentVariable] = settingsDirectory;
            var settingsPath = Path.Combine(settingsDirectory, "settings.json");
            // First-launch automation deliberately supplies an empty directory;
            // creating settings.json there would make the app treat it as an
            // existing installation and skip the onboarding tests.
            var freshOnboardingProfile = Environment.GetEnvironmentVariable("EASYDICT_TEST_ONBOARDING_AUTO") == "1";
            if (!File.Exists(settingsPath) && !freshOnboardingProfile)
            {
                // Older UIA suites implicitly depended on all global hotkeys being
                // enabled. New profiles make them opt-in, so explicitly opt in for
                // the shared isolated automation profile. Individual fixtures that
                // write their own settings.json keep full control.
                File.WriteAllText(settingsPath, JsonSerializer.Serialize(new
                {
                    EnableShowWindowHotkey = true,
                    EnableTranslateSelectionHotkey = true,
                    EnableShowMiniWindowHotkey = true,
                    EnableShowFixedWindowHotkey = true,
                    EnableOcrTranslateHotkey = true,
                    EnableSilentOcrHotkey = true
                }));
            }
        }
    }

    public static string? TryGetSettingsFilePath()
    {
        return TryEnsureSettingsDirectory() is { } settingsDirectory
            ? Path.Combine(settingsDirectory, "settings.json")
            : null;
    }

    private static string? TryEnsureSettingsDirectory()
    {
        var settingsDirectory = Environment.GetEnvironmentVariable(SettingsDirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(settingsDirectory))
        {
            return EnsureDirectory(settingsDirectory);
        }

        var exePath = Environment.GetEnvironmentVariable(ExePathEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return null;
        }

        settingsDirectory = Path.Combine(
            Path.GetTempPath(),
            "Easydict.UIAutomation.Tests",
            Process.GetCurrentProcess().Id.ToString(),
            "settings");
        settingsDirectory = EnsureDirectory(settingsDirectory);
        Environment.SetEnvironmentVariable(SettingsDirectoryEnvironmentVariable, settingsDirectory);
        return settingsDirectory;
    }

    private static string EnsureDirectory(string path)
    {
        var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }
}
