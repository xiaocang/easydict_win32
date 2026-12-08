using System.Text.Json.Nodes;
using Easydict.UIAutomation.Tests.Infrastructure;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using Xunit;

namespace Easydict.UIAutomation.Tests.Tests;

[Trait("Category", "UIAutomation")]
[Collection("UIAutomation")]
public class ReleasePackageSettingsTests
{
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void OpensAndCapturesLegacyProfile(string theme)
    {
        var expectedNotice = Environment.GetEnvironmentVariable("TASK67_EXPECT_NOTICE");
        if (string.IsNullOrEmpty(expectedNotice))
        {
            return;
        }

        var settingsPath = UiaSettingsIsolation.TryGetSettingsFilePath()
            ?? throw new InvalidOperationException("Test settings directory is required.");
        var fixture = JsonNode.Parse("""
            {
              "UILanguage": "en-US",
              "EnableInternationalServices": true,
              "AiContextLabEnabled": true,
              "AiWordRefinementLabEnabled": true,
              "AiServiceProfilesSchemaVersion": 1,
              "AiServiceProfiles": [
                {
                  "ProfileId": "task67-copilot",
                  "ServiceId": "ai-profile:task67-copilot",
                  "ProviderType": "copilot",
                  "Name": "Task 67 legacy Copilot",
                  "IsEnabled": true,
                  "Configuration": {}
                },
                {
                  "ProfileId": "task67-ollama",
                  "ServiceId": "ai-profile:task67-ollama",
                  "ProviderType": "ollama",
                  "Name": "Task 67 Ollama",
                  "IsEnabled": true,
                  "Configuration": {}
                }
              ]
            }
            """)!;
        fixture["AppTheme"] = theme;
        File.WriteAllText(settingsPath, fixture.ToJsonString());

        using var launcher = new AppLauncher();
        launcher.LaunchAuto(TimeSpan.FromSeconds(45));
        var window = launcher.GetMainWindow();
        var settingsButton = RequireById(window, "SettingsButton");
        ScreenshotHelper.CaptureWindow(window, $"{theme}-main");
        Thread.Sleep(TimeSpan.FromSeconds(4));
        ScreenshotHelper.CaptureWindow(window, $"{theme}-main-settled");
        Thread.Sleep(TimeSpan.FromSeconds(2));
        ScreenshotHelper.CaptureWindow(window, $"{theme}-main-settled-repeat");
        UITestHelper.ClickElement(settingsButton);
        RequireById(window, "AppThemeCombo");
        ScreenshotHelper.CaptureWindow(window, $"{theme}-general");
        CaptureLegacyProfile(window, theme, bool.Parse(expectedNotice));

        if (Environment.GetEnvironmentVariable("TASK67_SWITCH_THEME") == "1")
        {
            var nextTheme = theme == "Light" ? "Dark" : "Light";
            UITestHelper.ClickElement(RequireById(window, "SettingsTab_General"));
            RequireById(window, "AppThemeCombo").AsComboBox().Select(nextTheme == "Dark" ? 2 : 1);
            var persisted = Retry.WhileFalse(() =>
                JsonNode.Parse(File.ReadAllText(settingsPath))?["AppTheme"]?.GetValue<string>() == nextTheme,
                TimeSpan.FromSeconds(10), ignoreException: true);
            Assert.True(persisted.Result, $"App theme did not switch to {nextTheme}.");
            CaptureLegacyProfile(window, $"{theme}-to-{nextTheme}", bool.Parse(expectedNotice));
        }
    }

    private static void CaptureLegacyProfile(Window window, string label, bool expectedNotice)
    {
        UITestHelper.ClickElement(RequireById(window, "SettingsTab_Services"));
        RequireById(window, "AiProfilesTitleText");
        ScreenshotHelper.CaptureWindow(window, $"{label}-services");

        var scrollViewer = RequireById(window, "MainScrollViewer");
        var legacyProfile = ScrollHelper.ScrollToFind(scrollViewer, 15,
            () => window.FindFirstDescendant(cf => cf.ByName("Task 67 legacy Copilot").And(cf.ByControlType(ControlType.Button))));
        Assert.NotNull(legacyProfile);
        if (window.FindFirstDescendant(cf => cf.ByAutomationId("AiProfileEditorScrollViewer")) is null)
        {
            UITestHelper.ClickElement(legacyProfile!);
        }
        var editor = RequireById(window, "AiProfileEditorScrollViewer");
        AutomationElement? FindNotice() => editor.FindFirstDescendant(cf =>
            cf.ByAutomationId("AiProfileProviderUnavailable").Or(cf.ByName(
                "This provider is unavailable in this release. The saved profile is kept, but its fields cannot be edited or tested.")));
        AutomationElement? FindVisibleEditorElement()
        {
            var target = expectedNotice ? FindNotice() : legacyProfile;
            var viewport = System.Drawing.Rectangle.Intersect(scrollViewer.BoundingRectangle, window.BoundingRectangle);
            viewport.Inflate(0, -60);
            return target is { IsOffscreen: false } && viewport.Contains(target.BoundingRectangle)
                ? target
                : null;
        }
        var visible = ScrollHelper.ScrollToFind(scrollViewer, 15, FindVisibleEditorElement);
        ScreenshotHelper.CaptureWindow(window, $"{label}-copilot");
        if (expectedNotice)
        {
            Assert.NotNull(visible);
        }
        else
        {
            Assert.NotNull(visible);
            var notice = FindNotice();
            Assert.True(notice is null || notice.IsOffscreen);
        }
    }

    private static AutomationElement RequireById(Window window, string id)
    {
        var element = Retry.WhileNull(
            () => window.FindFirstDescendant(cf => cf.ByAutomationId(id)),
            TimeSpan.FromSeconds(10)).Result;
        return element ?? throw new InvalidOperationException($"Could not find {id}.");
    }
}
