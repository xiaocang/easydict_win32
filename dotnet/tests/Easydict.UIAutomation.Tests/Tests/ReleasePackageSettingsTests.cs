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
        UITestHelper.ClickElement(settingsButton);
        RequireById(window, "AppThemeCombo");
        ScreenshotHelper.CaptureWindow(window, $"{theme}-general");
        UITestHelper.ClickElement(RequireById(window, "SettingsTab_Services"));
        RequireById(window, "AiProfilesTitleText");
        ScreenshotHelper.CaptureWindow(window, $"{theme}-services");

        var scrollViewer = RequireById(window, "SettingsDetailsScrollViewer");
        var legacyProfile = ScrollHelper.ScrollToFind(scrollViewer, 15,
            () => window.FindFirstDescendant(cf => cf.ByName("Task 67 legacy Copilot").And(cf.ByControlType(ControlType.Button))));
        Assert.NotNull(legacyProfile);
        UITestHelper.ClickElement(legacyProfile!);
        RequireById(window, "AiProfileEditorScrollViewer");
        var notice = window.FindFirstDescendant(cf => cf.ByAutomationId("AiProfileProviderUnavailable"));
        if (bool.Parse(expectedNotice))
        {
            notice = ScrollHelper.ScrollToFind(scrollViewer, 15,
                () => window.FindFirstDescendant(cf => cf.ByAutomationId("AiProfileProviderUnavailable")));
            Assert.NotNull(notice);
        }
        else
        {
            Assert.True(notice is null || notice.IsOffscreen);
        }
        ScreenshotHelper.CaptureWindow(window, $"{theme}-copilot");
    }

    private static AutomationElement RequireById(Window window, string id)
    {
        var element = Retry.WhileNull(
            () => window.FindFirstDescendant(cf => cf.ByAutomationId(id)),
            TimeSpan.FromSeconds(10)).Result;
        return element ?? throw new InvalidOperationException($"Could not find {id}.");
    }
}
