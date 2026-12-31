using System.Security.Cryptography;
using System.Text;
using Easydict.Testing;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Easydict.TranslationService;
using Easydict.WinUI.Services;
using Easydict.WinUI.Views;
using FluentAssertions;
using Microsoft.UI.Xaml;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "WinUI")]
public class SettingsPageSplitTabsTests(ITestOutputHelper output)
{
    private static readonly string ProjectRoot = FindProjectRoot();
    private static readonly string SettingsPageXamlPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml");
    private static readonly string SettingsPageCodeBehindPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.xaml.cs");
    private static readonly string SettingsPageResourcesPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Themes", "SettingsPageResources.xaml");
    private static readonly string ColorsResourcesPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Themes", "Colors.xaml");
    private static readonly string MinimalResourcesPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Themes", "MinimalResources.xaml");
    private static readonly string SettingsPagePhiSilicaPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.PhiSilica.cs");
    private static readonly string SettingsPageFoundryLocalPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.FoundryLocal.cs");
    private static readonly string SettingsPageOpenVinoPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.OpenVino.cs");
    private static readonly string SettingsPageOrcaRouterSignInPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "SettingsPage.OrcaRouterSignIn.cs");
    private static readonly string TranslationManagerServicePath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Services", "TranslationManagerService.cs");
    private static readonly string AppCodeBehindPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "App.xaml.cs");
    private static readonly string ServiceResultItemXamlPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "Controls", "ServiceResultItem.xaml");
    private static readonly string ServiceResultItemCodeBehindPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "Controls", "ServiceResultItem.xaml.cs");
    private static readonly string MainPageCodeBehindPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MainPage.xaml.cs");
    private static readonly string MiniWindowCodeBehindPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "MiniWindow.xaml.cs");
    private static readonly string FixedWindowCodeBehindPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Views", "FixedWindow.xaml.cs");
    private static readonly string StringsPath = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Strings");

    private static readonly string[] ExpectedTabs =
    [
        "General",
        "Services",
        "Views",
        "Hotkeys",
        "Plugins",
        "Advanced",
        "Labs",
        "Language",
        "About"
    ];

    private static readonly string[] ExpectedTabResourceKeys =
    [
        "SettingsTab_General",
        "SettingsTab_General_Tooltip",
        "SettingsTab_Services",
        "SettingsTab_Services_Tooltip",
        "SettingsTab_Plugins",
        "SettingsTab_Plugins_Tooltip",
        "SettingsTab_Views",
        "SettingsTab_Views_Tooltip",
        "SettingsTab_Hotkeys",
        "SettingsTab_Hotkeys_Tooltip",
        "SettingsTab_Advanced",
        "SettingsTab_Advanced_Tooltip",
        "SettingsTab_Labs",
        "SettingsTab_Labs_Tooltip",
        "SettingsTab_Language",
        "SettingsTab_Language_Tooltip",
        "SettingsTab_About",
        "SettingsTab_About_Tooltip",
        "WindowResults",
        "WindowResultsDescription",
        "LocalAI_Title",
        "LocalAI_ProviderLabel",
        "LocalAI_ProviderAutomationName",
        "LocalAI_Provider_Auto",
        "LocalAI_Provider_WindowsAI",
        "LocalAI_Provider_FoundryLocal",
        "LocalAI_Provider_OpenVINO",
        "LocalAI_Rating_WindowsAI",
        "LocalAI_Rating_WindowsAI_Tooltip",
        "LocalAI_Rating_FoundryLocal",
        "LocalAI_Rating_FoundryLocal_Tooltip",
        "LocalAI_Rating_OpenVINO",
        "LocalAI_Rating_OpenVINO_Tooltip",
        "LocalAI_Description",
        "LocalAI_Description_Auto",
        "LocalAI_Description_WindowsAI",
        "LocalAI_Description_FoundryLocal",
        "LocalAI_Description_OpenVINO",
        "LocalAI_WindowsAISectionTitle",
        "FoundryLocal_ConfigTitle",
        "FoundryLocal_EndpointLabel",
        "FoundryLocal_EndpointPlaceholder",
        "FoundryLocal_ModelLabel",
        "FoundryLocal_ConfigDescription",
        "FoundryLocal_InstallLinkText",
        "FoundryLocal_DocsLinkText",
        "FoundryLocal_StartButton",
        "FoundryLocal_Title_Ready",
        "FoundryLocal_Title_Unavailable",
        "FoundryLocal_Status_Checking",
        "FoundryLocal_Status_Ready",
        "FoundryLocal_Status_NotConfigured",
        "FoundryLocal_Status_NotInstalled",
        "FoundryLocal_Status_NotRunning",
        "FoundryLocal_Status_Starting",
        "FoundryLocal_Status_LoadingModel",
        "FoundryLocal_Status_StartFailed",
        "OpenVINO_ConfigTitle",
        "OpenVINO_ConfigDescription",
        "PhiSilicaModelPrompt_Title",
        "PhiSilicaModelPrompt_Message",
        "PhiSilicaModelPrompt_DownloadNow",
        "PhiSilicaModelPrompt_NotNow",
        "PhiSilicaModelPrompt_Disable",
        "WindowsLocalAI_PrepareButton",
        "PhiSilicaPreparationProgress_Checking",
        "PhiSilicaPreparationProgress_Requesting",
        "PhiSilicaPreparationProgress_Waiting",
        "PhiSilicaPreparationProgress_Finalizing",
        "PhiSilicaPreparationProgress_ReusingExisting",
        "PhiSilicaPreparationProgress_DeliveryOptimizationEstimate",
        "PhiSilicaPreparationProgress_TimeUnknown",
        "PhiSilicaPreparationProgress_WindowsUpdateLink",
        "WindowsLocalAI_Status_UnsupportedWindowsAIBaseline",
        "FreeModelsBadge",
        "GetApiKeyReferralLink"
    ];

    private static readonly string[] ExpectedServiceConfigurationIconAssets =
    [
        "DeepL",
        "windows-local-ai",
        "Ollama",
        "OpenAI",
        "DeepSeek",
        "Groq",
        "Zhipu",
        "Kimi",
        "GitHub",
        "Gemini",
        "CustomOpenAI",
        "OpenRouter",
        "OrcaRouter",
        "Doubao",
        "Caiyun",
        "NiuTrans",
        "Youdao",
        "Volcano",
        "Google",
        "Linguee"
    ];

    private static readonly string[] ExpectedThemeVariantIconAssets =
    [
        ServiceIconAssetResolver.GitHubOnLightIconName
    ];

    [Fact]
    public void SettingsPage_CopilotExpanderRemainsVisibleForLogin()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);

        xaml.Should().Contain("Tag=\"Copilot\"");
        xaml.Should().Contain("AutomationProperties.AutomationId=\"CopilotExpander\"");
        xaml.Should().Contain("x:Name=\"CopilotLoginButton\"");
        xaml.Should().Contain("x:Name=\"CopilotStatusText\"");
        xaml.Should().Contain("x:Name=\"CopilotModelCombo\"");
        xaml.Should().Contain("Click=\"OnCopilotLoginClick\"");
        codeBehind.Should().Contain("BeginLoginAsync(lifetimeToken)");
        codeBehind.Should().Contain("copilot.AdvanceLoginAsync");
        codeBehind.Should().Contain("CancelLoginAsync(CancellationToken.None)");
        codeBehind.Should().Contain("InitializeAiProfilesEditor()");
    }

    /// <summary>
    /// Issue #48: the Copilot account has no API key, so the profile editor (the UI users actually configure
    /// services in) must offer a GitHub sign-in action and load the account's real model list afterwards. The
    /// sign-in must be cancellable through the page lifetime and the provider must advertise model listing.
    /// </summary>
    [Fact]
    public void SettingsPage_CopilotProfileEditorSignsInAndListsModels()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);

        codeBehind.Should().Contain("InsertCopilotSignInSection(");
        codeBehind.Should().Contain("OnCopilotProfileSignInClick");
        codeBehind.Should().Contain("AiProfileCopilotSignInButton");
        codeBehind.Should().Contain("copilot.LoginAsync(source.Token)");
        codeBehind.Should().Contain("copilot.BeginLoginAsync(source.Token)");
        codeBehind.Should().Contain("FillCopilotModelCombo(");
    }

    [Fact]
    public void SettingsPage_UnavailableLegacyProviderShowsCompatibilityState()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);

        codeBehind.Should().Contain("!AiProviderCatalog.IsAvailable(draft.ProviderType)");
        codeBehind.Should().Contain("AiProfileProviderUnavailable");
        codeBehind.Should().Contain("AiProfileDeleteButton.Visibility");
        codeBehind.Should().Contain("AiProfileCommitPendingButton.Visibility");
        codeBehind.Should().Contain("AiProfileTestButton.IsEnabled = false");
          codeBehind.Should().Contain("if (!AiProviderCatalog.IsAvailable(draft.ProviderType))");
          codeBehind.Should().Contain("draft.Provider.RequiresModel");
          codeBehind.Should().Contain("AiProfileProviderUnavailableText.Visibility = Visibility.Visible");
          var xaml = File.ReadAllText(SettingsPageXamlPath);
          xaml.Should().Contain("x:Name=\"AiProfileProviderUnavailableText\"");
          xaml.Should().Contain("{ThemeResource TextFillColorPrimaryBrush}");
    }

    /// <summary>
    /// #48 follow-up: once signed in, the sign-in action must become inert and a confirmed
    /// sign-out must be available in both the profile editor and the legacy expander.
    /// </summary>
    [Fact]
    public void SettingsPage_CopilotSignInDisablesAfterAuthAndSignOutIsConfirmed()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var worker = File.ReadAllText(Path.Combine(
            ProjectRoot, "src", "Easydict.Workers.Copilot", "Program.cs"));

        xaml.Should().Contain("CopilotSignOutButton");
        xaml.Should().Contain("OnCopilotSignOutClick");
        codeBehind.Should().Contain("AiProfileCopilotSignOutButton");
        codeBehind.Should().Contain("OnCopilotProfileSignOutClick");
        codeBehind.Should().Contain("ConfirmCopilotSignOutAsync");
        codeBehind.Should().Contain("copilot.LogoutAsync(source.Token)");
        codeBehind.Should().Contain("ApplyCopilotAuthState");
        worker.Should().Contain("copilot.logout");
        worker.Should().Contain("LogoutCurrentAsync");
        worker.Should().Contain("UseLoggedInUser = false");
    }

    [Fact]
    public void SettingsPage_ProfileConfirmationFollowsTheFieldsAndUsesAccentStyle()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var document = XDocument.Load(SettingsPageXamlPath);
        var fields = document.Descendants().Single(node => (string?)node.Attribute(xaml + "Name") == "AiProfileFieldsPanel");
        var confirm = document.Descendants().Single(node => (string?)node.Attribute(xaml + "Name") == "AiProfileCommitPendingButton");
        var actions = confirm.Parent!;
        var hint = actions.Elements().Single(node => (string?)node.Attribute(xaml + "Name") == "AiProfileCommitHintText");
        var afterFields = fields.ElementsAfterSelf().Contains(actions);
        var accent = (string?)confirm.Attribute("Style");
        var aligned = (string?)confirm.Attribute("VerticalAlignment") == "Center"
            && (string?)hint.Attribute("VerticalAlignment") == "Center";
        var label = (string?)confirm.Attribute("Content");

        static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        TractEvidenceObservation.WriteFingerprint(output, "copilot.profile.confirm.expected", "fingerprint",
            Fingerprint("True|{StaticResource SettingsAccentButtonStyle}|True|Confirm profile"));
        TractEvidenceObservation.WriteFingerprint(output, "copilot.profile.confirm.actual", "fingerprint",
            Fingerprint($"{afterFields}|{accent}|{aligned}|{label}"));
    }

    [Fact]
    public void SettingsPage_DeviceCodeCopyFeedbackFollowsClipboardResult()
    {
        var source = File.ReadAllText(SettingsPageCodeBehindPath);
        static string Body(string source, string handler) => Regex.Match(source,
            $@"(?ms)^    private void {handler}\([^\r\n]*\)\s*\{{(?<body>.*?)^    \}}").Groups["body"].Value;
        static bool HasFeedback(string handler, string success, string failure)
        {
            var pattern = $@"(?s)if \(TryCopyToClipboard\([^\r\n]+\)\)\s*\{{[^}}]*{Regex.Escape(success)}[^}}]*\}}\s*else\s*\{{[^}}]*{Regex.Escape(failure)}";
            return Regex.IsMatch(handler, pattern) && !handler.Contains("HideCopilot", StringComparison.Ordinal);
        }

        var profile = HasFeedback(Body(source, "CopyCopilotDeviceCode"), "CopilotCodeCopied", "CopilotCodeCopyFailed");
        var legacy = HasFeedback(Body(source, "OnCopyCopilotDeviceCodeClick"),
            "Device code copied to the clipboard.", "Select the code and copy it manually.");
        static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        TractEvidenceObservation.WriteFingerprint(output, "copilot.device.copy.expected", "fingerprint", Fingerprint("True|True"));
        TractEvidenceObservation.WriteFingerprint(output, "copilot.device.copy.actual", "fingerprint", Fingerprint($"{profile}|{legacy}"));
    }

    [Fact]
    public void SettingsPage_UsesTopSquareTabsInsteadOfFloatingNavRail()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);

        xaml.Should().Contain("SettingsTabsHost");
        xaml.Should().Contain("OnSettingsTabClick");
        xaml.Should().Contain("ToolTipService.ToolTip=\"{Binding Tooltip}\"");
        xaml.Should().NotContain("NavSidebar");
        xaml.Should().NotContain("NavIndicators");
        xaml.Should().NotContain("Floating Navigation Sidebar");

        codeBehind.Should().NotContain("InitializeNavigation");
        codeBehind.Should().NotContain("OnScrollViewChanged");
        codeBehind.Should().NotContain("OnNavIconClick");
    }

    [Fact]
    public void SettingsPage_TabSwitchingUsesInlineLoadingRing()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var onSettingsTabClick = GetMethodBody(codeBehind, "OnSettingsTabClick");
        var selectSettingsTabAsync = GetMethodBody(codeBehind, "SelectSettingsTabAsync");

        xaml.Should().Contain("x:Name=\"SettingsTabSwitchRing\"");
        xaml.Should().Contain("<ProgressRing x:Name=\"SettingsTabSwitchRing\"");
        xaml.Should().Contain("Width=\"20\"");
        xaml.Should().Contain("Visibility=\"Collapsed\"");
        xaml.Should().NotContain("x:Name=\"SettingsTabSwitchOverlay\"",
            "tab switching should show a lightweight inline indicator, not a masking overlay");
        onSettingsTabClick.Should().Contain("await SelectSettingsTabAsync(tabId, resetScroll: true);");
        selectSettingsTabAsync.Should().Contain("ShouldShowSettingsTabSwitchProgress(tabId)");
        selectSettingsTabAsync.Should().Contain("ShowSettingsTabSwitchProgress();");
        selectSettingsTabAsync.Should().Contain("await Task.Delay(SettingsTabSwitchIndicatorFrameDelayMs)");
        selectSettingsTabAsync.Should().NotContain("SettingsTabSwitchIndicatorDelayMs",
            "a fixed 50ms pre-render delay must not stall tab switches");
        selectSettingsTabAsync.Should().Contain("HideSettingsTabSwitchProgress();");
        codeBehind.Should().Contain("private bool IsSettingsTabReadyForImmediateSwitch(SettingsTabId tabId)");
        codeBehind.Should().Contain("return !IsSettingsTabReadyForImmediateSwitch(tabId);",
            "tab switches should only show loading while the target tab is still uninitialized");
    }

    [Fact]
    public void SettingsPage_DefinesExpectedTopLevelTabsInOrder()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var initializer = GetSettingsTabsInitializer(codeBehind);

        Regex.Matches(initializer, @"Id = SettingsTabId\.(\w+)")
            .Select(match => match.Groups[1].Value)
            .Should()
            .Equal(ExpectedTabs);

        foreach (var tabName in ExpectedTabs)
        {
            codeBehind.Should().Contain($"SettingsTabId.{tabName}");
            xaml.Should().Contain($"x:Name=\"{tabName}TabContent\"");
        }

        codeBehind.Should().NotContain("SettingsTabId.Main");
        codeBehind.Should().NotContain("SettingsTabId.Mini");
        codeBehind.Should().NotContain("SettingsTabId.Fixed");
        xaml.Should().NotContain("x:Name=\"MainTabContent\"");
        xaml.Should().NotContain("x:Name=\"MiniTabContent\"");
        xaml.Should().NotContain("x:Name=\"FixedTabContent\"");
    }

    [Fact]
    public void SettingsPage_ViewsTab_IsDeferredLoaded()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var pattern = @"<StackPanel\s+x:Name=""ViewsTabContent""[\s\S]*?x:Load=""False""";

        Regex.IsMatch(xaml, pattern).Should().BeTrue(
            "window result settings should not be built during initial SettingsPage XAML load");
    }

    [Fact]
    public void SettingsPage_CodeBehindLoadsDeferredViewsTabOnDemand()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);

        codeBehind.Should().Contain("EnsureTabContentLoaded");
        codeBehind.Should().Contain("case SettingsTabId.Views when ViewsTabContent == null:");
        codeBehind.Should().Contain("FindName(nameof(ViewsTabContent))");
        codeBehind.Should().Contain("BindWindowServicePanels");
        codeBehind.Should().NotContain("FindName(nameof(MainTabContent))");
        codeBehind.Should().NotContain("FindName(nameof(MiniTabContent))");
        codeBehind.Should().NotContain("FindName(nameof(FixedTabContent))");
    }

    [Fact]
    public void SettingsPage_DefersViewsTabUntilSelected()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var initializeSettingsContent = GetMethodBody(codeBehind, "InitializeSettingsContent");
        var applySettingsTabSelection = GetMethodBody(codeBehind, "ApplySettingsTabSelection");
        var teardownOnUnload = GetMethodBody(codeBehind, "TeardownOnUnload");

        initializeSettingsContent.Should().NotContain("EnsureTabContentLoaded(SettingsTabId.Views);",
            "Views is x:Load-deferred and should inflate only when the user selects it");
        initializeSettingsContent.Should().Contain("if (tabId == SettingsTabId.Views)",
            "Views data must stay out of the initial load just like its deferred visual tree");
        initializeSettingsContent.Should().Contain("LoadSettings(deferLazyTabData: true);",
            "initial loading fills only the marked tabs; deferred tabs load on first open");
        initializeSettingsContent.Should().NotContain("QueueSettingsTabWarmup(cancellationToken);",
            "tab warm-up should not be needed once Settings loads all tabs before revealing content");
        applySettingsTabSelection.Should().Contain("ViewsTabContent.Visibility = tabId == SettingsTabId.Views ? Visibility.Visible : Visibility.Collapsed;");
        applySettingsTabSelection.Should().NotContain("ReleaseViewsTabContent();",
            "high-frequency tab switches should not rebuild the Views tab after it has been loaded");
        teardownOnUnload.Should().Contain("ReleaseViewsTabContent();",
            "leaving SettingsPage should still release lazily loaded tab content");
    }

    [Fact]
    public void SettingsPage_ChromeRefreshStylesOnlyTheInflatedViewsSubtree()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var ensureTabContentLoaded = GetMethodBody(codeBehind, "EnsureTabContentLoaded");

        ensureTabContentLoaded.Should().Contain("ApplyThemeChromeToSubtree(viewsContent);",
            "a lazy tab should receive chrome without walking the unrelated tabs again");
        ensureTabContentLoaded.Should().NotContain("ApplyThemeChrome();",
            "inflating Views must not run the full-page theme pass");
    }

    [Fact]
    public void SettingsPage_CoalescesNoOpThemeChromeRefreshes()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var applyThemeChrome = GetMethodBody(codeBehind, "ApplyThemeChrome");

        applyThemeChrome.Should().Contain("if (_appliedThemeChromeState == state)",
            "ActualThemeChanged can fire again after a theme was already applied");
        applyThemeChrome.Should().Contain("if (RequestedTheme != requestedTheme)",
            "assigning the same RequestedTheme value raises redundant theme change notifications");
    }

    [Fact]
    public void SettingsPage_LoadingDoesFullPageLocalizationOnce()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var ensureInitialized = GetMethodBody(codeBehind, "EnsureSettingsTabDataInitialized");
        var initializeSettingsContent = GetMethodBody(codeBehind, "InitializeSettingsContent");

        codeBehind.Should().Contain("EnsureSettingsTabDataInitialized(SettingsTabId tabId, bool applyLocalization = true)");
        ensureInitialized.Should().Contain("if (applyLocalization)");
        ensureInitialized.Should().Contain("ApplyLocalization();");
        codeBehind.Should().Contain("EnsureSettingsTabDataInitialized(tabId, applyLocalization: false);",
            "the save path inflates every lazy tab but localizes the full page only once afterwards");
        initializeSettingsContent.Should().Contain("ApplyLocalization();",
            "initial loading localizes the full page once after all tab content is present");
        initializeSettingsContent.Should().NotContain("ApplyLocalizationForWarmedSettingsTab",
            "there should be no separate background warm-up localization path");
    }

    [Fact]
    public void SettingsPage_DefaultTabIsGeneral()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var initializer = GetSettingsTabsInitializer(codeBehind);

        codeBehind.Should().Contain("SelectSettingsTab(SettingsTabId.General, resetScroll: false)");
        initializer.Should().Contain("Id = SettingsTabId.General");
        initializer.Should().Contain("IsSelected = true");
    }

    [Fact]
    public void SettingsPage_AboutSection_IsInAboutTab()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var generalStart = xaml.IndexOf("x:Name=\"GeneralTabContent\"", StringComparison.Ordinal);
        var aboutTabStart = xaml.IndexOf("x:Name=\"AboutTabContent\"", StringComparison.Ordinal);
        var aboutSectionStart = xaml.IndexOf("x:Name=\"AboutSection\"", StringComparison.Ordinal);
        var advancedStart = xaml.IndexOf("x:Name=\"AdvancedTabContent\"", StringComparison.Ordinal);

        generalStart.Should().BeGreaterOrEqualTo(0);
        aboutTabStart.Should().BeGreaterThan(generalStart);
        aboutSectionStart.Should().BeGreaterThan(aboutTabStart);
        advancedStart.Should().BeGreaterThan(aboutSectionStart);
    }

    [Fact]
    public void SettingsPage_ServiceConfiguration_PutsLocalAiBeforeCloudAi()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var windowsLocalAiIndex = xaml.IndexOf("x:Name=\"WindowsLocalAIExpander\"", StringComparison.Ordinal);
        var localAiProviderIndex = xaml.IndexOf("x:Name=\"LocalAIProviderCombo\"", StringComparison.Ordinal);
        var openVinoIndex = xaml.IndexOf("x:Name=\"OpenVinoConfigPanel\"", StringComparison.Ordinal);
        var ollamaIndex = xaml.IndexOf("x:Name=\"OllamaEndpointBox\"", StringComparison.Ordinal);
        var openAiIndex = xaml.IndexOf("x:Name=\"OpenAIKeyBox\"", StringComparison.Ordinal);

        windowsLocalAiIndex.Should().BeGreaterOrEqualTo(0);
        localAiProviderIndex.Should().BeGreaterThan(windowsLocalAiIndex);
        openVinoIndex.Should().BeGreaterOrEqualTo(0);
        ollamaIndex.Should().BeGreaterOrEqualTo(0);
        openAiIndex.Should().BeGreaterOrEqualTo(0);

        windowsLocalAiIndex.Should().BeLessThan(openAiIndex);
        openVinoIndex.Should().BeLessThan(openAiIndex);
        ollamaIndex.Should().BeLessThan(openAiIndex);
    }

    [Fact]
    public void SettingsPage_WindowServiceOrder_PutsLocalAiNearTop()
    {
        var openAiOrder = SettingsPage.GetSettingsServiceDisplayOrder("openai", registrationIndex: 0);

        SettingsPage.GetSettingsServiceDisplayOrder("windows-local-ai", registrationIndex: 999)
            .Should().BeLessThan(openAiOrder);
        SettingsPage.GetSettingsServiceDisplayOrder("ollama", registrationIndex: 999)
            .Should().BeLessThan(openAiOrder);
    }

    [Fact]
    public void SettingsPage_LocalAiProviderCombo_ConfiguresLocalAiProvidersTogether()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);

        xaml.Should().Contain("x:Name=\"LocalAIProviderCombo\"");
        xaml.Should().Contain("x:Name=\"LocalAIProviderAutoItem\"");
        xaml.Should().Contain("x:Name=\"LocalAIProviderWindowsAIItem\"");
        xaml.Should().Contain("x:Name=\"LocalAIProviderFoundryLocalItem\"");
        xaml.Should().Contain("x:Name=\"LocalAIProviderOpenVINOItem\"");
        xaml.Should().Contain("x:Name=\"LocalAIProviderWindowsAIRatingText\"");
        xaml.Should().Contain("x:Name=\"LocalAIProviderFoundryLocalRatingText\"");
        xaml.Should().Contain("x:Name=\"LocalAIProviderOpenVINORatingText\"");
        xaml.Should().Contain("x:Name=\"WindowsLocalAISectionRatingText\"");
        xaml.Should().Contain("x:Name=\"WindowsLocalAIPrepareProgressPanel\"");
        xaml.Should().Contain("x:Name=\"WindowsLocalAIPrepareProgressText\"");
        xaml.Should().Contain("x:Name=\"WindowsLocalAIPrepareProgressBar\"");
        xaml.Should().Contain("x:Name=\"WindowsLocalAIWindowsUpdateLink\"");
        xaml.Should().Contain("ms-settings:windowsupdate");
        xaml.Should().Contain("x:Name=\"FoundryLocalRatingText\"");
        xaml.Should().Contain("x:Name=\"OpenVinoRatingText\"");
        xaml.Should().Contain("Text=\"★★★★★\"");
        xaml.Should().Contain("Text=\"★★★★\"");
        xaml.Should().Contain("Text=\"★★\"");
        xaml.Should().Contain("ToolTipService.ToolTip");
        xaml.Should().NotContain("Segoe UI Emoji");
        xaml.Should().Contain("x:Name=\"FoundryLocalConfigPanel\"");
        xaml.Should().Contain("x:Name=\"FoundryLocalEndpointBox\"");
        xaml.Should().Contain("x:Name=\"FoundryLocalModelBox\"");
        xaml.Should().Contain("x:Name=\"FoundryLocalStatusBar\"");
        xaml.Should().Contain("x:Name=\"FoundryLocalStartButton\"");
        xaml.Should().Contain("x:Name=\"FoundryLocalInstallLink\"");
        xaml.Should().Contain("Tag=\"Auto\"");
        xaml.Should().Contain("Tag=\"WindowsAI\"");
        xaml.Should().Contain("Tag=\"FoundryLocal\"");
        xaml.Should().Contain("Tag=\"OpenVINO\"");
        codeBehind.Should().Contain("LocalAIResources.ProviderKeys.Auto");
        codeBehind.Should().Contain("LocalAIResources.ProviderKeys.FoundryLocal");
        codeBehind.Should().Contain("LocalAIProviderWindowsAILabelText");
        codeBehind.Should().Contain("LocalAIResources.RatingTooltipKeys.WindowsAI");
        codeBehind.Should().Contain("LocalAIResources.RatingTooltipKeys.FoundryLocal");
        codeBehind.Should().Contain("LocalAIResources.RatingTooltipKeys.OpenVINO");
        codeBehind.Should().Contain("SetLocalAiRating");
        codeBehind.Should().Contain("PhiSilicaResources.UiKeys.PrepareButton");
        codeBehind.Should().Contain("PhiSilicaResources.ProgressKeys.WindowsUpdateLink");
        codeBehind.Should().Contain("FoundryLocalResources.UiKeys.ConfigDescription");
        codeBehind.Should().Contain("FoundryLocalResources.UiKeys.DocsLinkText");
        codeBehind.Should().Contain("FoundryLocalResources.InstallDocumentationUrl");
        // Accept either wiring style: the direct `+=` form, or the null-tolerant helper
        // that the handler wiring was centralised onto. Either way this box must still be
        // attached to OnSettingChanged, so removing the attachment still fails here.
        var foundryEndpointWired =
            codeBehind.Contains("FoundryLocalEndpointBox.TextChanged += OnSettingChanged")
            || codeBehind.Contains("AttachTextChanged(FoundryLocalEndpointBox, OnSettingChanged)");
        foundryEndpointWired.Should().BeTrue(
            "the Foundry Local endpoint box must stay wired to OnSettingChanged");
        codeBehind.Should().Contain("_settings.FoundryLocalEndpoint");
        codeBehind.Should().Contain("LocalAIResources.ProviderKeys.OpenVINO");
        codeBehind.Should().Contain("UpdateLocalAIProviderDescription()");
        codeBehind.Should().Contain("OpenVinoResources.UiKeys.ConfigDescription");
        File.ReadAllText(SettingsPagePhiSilicaPath).Should().Contain("LocalAIResources.DescriptionKeys.WindowsAI");
        File.ReadAllText(SettingsPagePhiSilicaPath).Should().Contain("LocalAIResources.DescriptionKeys.FoundryLocal");
        File.ReadAllText(SettingsPagePhiSilicaPath).Should().Contain("LocalAIResources.DescriptionKeys.OpenVINO");
        File.ReadAllText(SettingsPagePhiSilicaPath).Should().Contain("ShowPhiSilicaPrepareProgress");
        File.ReadAllText(SettingsPagePhiSilicaPath).Should().Contain("PhiSilicaResources.ProgressKeys.Waiting");
        var foundryLocalCode = File.ReadAllText(SettingsPageFoundryLocalPath);
        foundryLocalCode.Should().Contain("GetFoundryLocalStatusAsync");
        foundryLocalCode.Should().Contain("PrepareFoundryLocalAsync");
        foundryLocalCode.Should().NotContain("PersistFoundryLocalSettingsForRuntime");
        foundryLocalCode.Should().NotContain("ReconfigureServices()");
        foundryLocalCode.Should().NotContain("_settings.FoundryLocalEndpoint =");
        foundryLocalCode.Should().NotContain("_settings.FoundryLocalModel =");
        File.ReadAllText(SettingsPageOpenVinoPath).Should().Contain("GetOrCreateOpenVinoService()");
        File.ReadAllText(SettingsPagePhiSilicaPath).Should().Contain("InitializeOpenVinoPanel();");
        File.ReadAllText(TranslationManagerServicePath).Should().Contain("internal OpenVINOTranslationService GetOrCreateOpenVinoService()");
        xaml.Should().NotContain("x:Name=\"OpenVinoExpander\"");
    }

    [Fact]
    public void ServiceResultItem_ExposesFoundryLocalRecoveryActions()
    {
        var xaml = File.ReadAllText(ServiceResultItemXamlPath);
        var codeBehind = File.ReadAllText(ServiceResultItemCodeBehindPath);
        var mainPage = File.ReadAllText(MainPageCodeBehindPath);

        xaml.Should().Contain("x:Name=\"FoundryLocalRecoveryPanel\"");
        xaml.Should().Contain("x:Name=\"FoundryLocalStartButton\"");
        xaml.Should().Contain("x:Name=\"FoundryLocalDocsLink\"");
        xaml.Should().Contain("Padding=\"8,2\"");
        xaml.Should().Contain("MinHeight=\"24\"");
        codeBehind.Should().Contain("FoundryLocalStartRequested");
        codeBehind.Should().Contain("FoundryLocalResources.StartRecoveryAction");
        codeBehind.Should().Contain("FoundryLocalResources.InstallRecoveryAction");
        codeBehind.Should().Contain("FoundryLocalResources.InstallDocumentationUrl");
        mainPage.Should().Contain("OnFoundryLocalStartRequested");
        mainPage.Should().Contain("PrepareFoundryLocalAsync");
        mainPage.Should().Contain("FoundryLocalRecoveryCoordinator.StartAndRetryAsync");
        mainPage.Should().Contain("OnServiceQueryRequestedAsync(sender, serviceResult)");
    }

    [Fact]
    public void StreamingResultCompletion_ClearsLoadingStateBeforeSettingResult()
    {
        foreach (var path in new[] { MainPageCodeBehindPath, MiniWindowCodeBehindPath, FixedWindowCodeBehindPath })
        {
            var code = File.ReadAllText(path).Replace("\r\n", "\n");

            // The published result can be a local copy (the mini window publishes before
            // enrichment continues), so only the clearing order matters, not the variable name.
            code.Should().MatchRegex(
                @"serviceResult\.IsLoading = false;\s+" +
                @"serviceResult\.IsStreaming = false;\s+" +
                @"serviceResult\.StreamingText = """";\s+" +
                @"serviceResult\.Result = \w+;",
                $"{Path.GetFileName(path)} should not leave a completed streaming result stuck in Translating");
            code.Should().Contain(
                "Streaming service returned an empty response",
                $"{Path.GetFileName(path)} should surface an empty stream as an error instead of a blank completed result");
        }
    }

    [Fact]
    public void SettingsPage_PhiSilicaProgressResumesFromSharedCoordinator()
    {
        var codeBehind = File.ReadAllText(SettingsPagePhiSilicaPath);

        codeBehind.Should().Contain("SyncPhiSilicaPreparationProgressFromCoordinator");
        GetMethodBody(codeBehind, "InitializePhiSilicaPanel")
            .Should().Contain("SyncPhiSilicaPreparationProgressFromCoordinator();");
        GetMethodBody(codeBehind, "ShowPhiSilicaPrepareProgress")
            .Should().Contain("PhiSilicaModelPreparationCoordinator.Instance.CreatePreparingSnapshot(resourceKey)");
    }

    [Fact]
    public void WindowsLocalAi_UnavailableStatusPointsToLocalFallback()
    {
        foreach (var languageDir in Directory.GetDirectories(StringsPath))
        {
            var reswPath = Path.Combine(languageDir, "Resources.resw");
            var doc = XDocument.Load(reswPath);
            var hardware = GetResourceValue(doc, "WindowsLocalAI_Status_NotCompatibleHardware");
            var unsupported = GetResourceValue(doc, "WindowsLocalAI_Status_NotSupported");

            hardware.Should().Contain("OpenVINO", $"{languageDir} should point users to the local fallback");
            unsupported.Should().Contain("OpenVINO", $"{languageDir} should point users to the local fallback");
            hardware.Should().Contain("NLLB-200", $"{languageDir} should clarify which local fallback is used");
            unsupported.Should().Contain("NLLB-200", $"{languageDir} should clarify which local fallback is used");
            hardware.Should().NotContain("Ollama");
            unsupported.Should().NotContain("Ollama");
        }
    }

    [Fact]
    public void WindowsLocalAi_ModelPreparationCopySetsSeveralGbExpectation()
    {
        foreach (var languageDir in Directory.GetDirectories(StringsPath))
        {
            var reswPath = Path.Combine(languageDir, "Resources.resw");
            var doc = XDocument.Load(reswPath);

            GetResourceValue(doc, "PhiSilicaModelPrompt_Message")
                .Should().Contain("GB", $"{languageDir} should set a practical first-use download expectation");
            GetResourceValue(doc, "WindowsLocalAI_Status_NotReady")
                .Should().Contain("GB", $"{languageDir} should set a practical Settings prepare expectation");
            GetResourceValue(doc, "PhiSilicaPreparationProgress_Waiting")
                .Should().Contain("GB", $"{languageDir} should keep the size expectation visible during preparation");
        }
    }

    [Fact]
    public void SettingsPage_LocalAiProviderSelectionUsesSaveWorkflow()
    {
        var codeBehind = File.ReadAllText(SettingsPagePhiSilicaPath);
        var method = GetMethodBody(codeBehind, "OnLocalAIProviderChanged");

        method.Should().Contain("UpdateLocalAIProviderPanels()");
        method.Should().Contain("OnSettingChanged(sender, e)");
        method.Should().NotContain("_settings.Save()");
        method.Should().NotContain("ReconfigureServices()");
    }

    [Fact]
    public void SettingsPage_LocalAiProviderSelectionShowsAllConfigsInAutoAndHighlightsFirstAvailable()
    {
        var codeBehind = File.ReadAllText(SettingsPagePhiSilicaPath);
        var method = GetMethodBody(codeBehind, "UpdateLocalAIProviderPanels");

        method.Should().Contain("mode == LocalAIProviderMode.Auto || mode == LocalAIProviderMode.WindowsAI");
        method.Should().Contain("mode == LocalAIProviderMode.Auto || mode == LocalAIProviderMode.FoundryLocal");
        method.Should().Contain("mode == LocalAIProviderMode.Auto || mode == LocalAIProviderMode.OpenVINO");
        method.Should().Contain("UpdateLocalAIProviderPanelEmphasis(mode)");

        var firstAvailableStart = codeBehind.IndexOf(
            "private LocalAIProviderMode? GetFirstAvailableLocalAIProviderMode()",
            StringComparison.Ordinal);
        firstAvailableStart.Should().BeGreaterThanOrEqualTo(0);
        var firstAvailableEnd = codeBehind.IndexOf(
            "private static void SetLocalAIProviderPanelEmphasis",
            firstAvailableStart,
            StringComparison.Ordinal);
        firstAvailableEnd.Should().BeGreaterThan(firstAvailableStart);
        var firstAvailableMethod = codeBehind[firstAvailableStart..firstAvailableEnd];
        firstAvailableMethod.IndexOf("LocalAIProviderMode.WindowsAI", StringComparison.Ordinal)
            .Should()
            .BeLessThan(firstAvailableMethod.IndexOf("LocalAIProviderMode.FoundryLocal", StringComparison.Ordinal));
        firstAvailableMethod.IndexOf("LocalAIProviderMode.FoundryLocal", StringComparison.Ordinal)
            .Should()
            .BeLessThan(firstAvailableMethod.IndexOf("LocalAIProviderMode.OpenVINO", StringComparison.Ordinal));

        codeBehind.Should().Contain("var fontSize = isPrimary ? LocalAIPrimaryTitleFontSize : LocalAISecondaryTitleFontSize");
    }

    [Fact]
    public void WindowsLocalAi_HasServiceIconAssets()
    {
        var iconDir = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Assets", "ServiceIcons");
        foreach (var scale in new[] { 100, 125, 150, 175, 200 })
        {
            var iconPath = Path.Combine(iconDir, $"windows-local-ai.scale-{scale}.png");
            File.Exists(iconPath).Should().BeTrue(
                $"the windows-local-ai service should have a scale-{scale} icon asset");
            new FileInfo(iconPath).Length.Should().BeGreaterThan(0);
        }
    }

    [Fact]
    public void SettingsPage_ServiceConfigurationUsesServiceIconsWhenAvailable()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var iconDir = Path.Combine(ProjectRoot, "src", "Easydict.WinUI", "Assets", "ServiceIcons");

        codeBehind.Should().Contain("InitializeServiceConfigurationHeaderIcons();");
        codeBehind.Should().Contain("ServiceIconAssetResolver.GetIconUri");
        codeBehind.Should().NotContain("Foreground = title.Foreground");

        foreach (var assetName in ExpectedServiceConfigurationIconAssets)
        {
            File.Exists(Path.Combine(iconDir, $"{assetName}.scale-100.png")).Should().BeTrue(
                $"Settings service configuration references the {assetName} icon asset");

            if (assetName is "Google" or "Linguee")
            {
                xaml.Should().Contain($"Source=\"ms-appx:///Assets/ServiceIcons/{assetName}.png\"");
            }
            else if (assetName == "GitHub")
            {
                xaml.Should().Contain("Tag=\"Copilot\"");
            }
            else
            {
                xaml.Should().Contain($"Tag=\"{assetName}\"");
            }
        }

        foreach (var assetName in ExpectedThemeVariantIconAssets)
        {
            File.Exists(Path.Combine(iconDir, $"{assetName}.scale-100.png")).Should().BeTrue(
                $"theme-specific service icon asset {assetName} should be available");
        }
    }

    [Theory]
    [InlineData("OpenRouter")]
    [InlineData("OrcaRouter")]
    public void SettingsPage_FreeModelServicesShowLocalizedHeaderBadge(string serviceName)
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);

        xaml.Should().Contain($"x:Name=\"{serviceName}FreeModelsBadgeText\"");
        codeBehind.Should().Contain(
            $"{serviceName}FreeModelsBadgeText.Text = loc.GetString(\"FreeModelsBadge\");");
    }

    [Fact]
    public void SettingsPage_OrcaRouterDisclosesReferralLink()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);

        xaml.Should().Contain("Content=\"Get an API key (referral link)\"");
        codeBehind.Should().Contain(
            "OrcaRouterGetKeyLink.Content = loc.GetString(\"GetApiKeyReferralLink\");");
        codeBehind.Should().Contain(
            "OpenRouterGetKeyLink.Content = loc.GetString(\"GetApiKeyLink\");");
    }

    /// <summary>
    /// "Sign in with OrcaRouter" (PKCE loopback SSO) must be wired end to end: a button and a
    /// status line in the OrcaRouter expander, a localized label, the key exchange going
    /// through the proxy-aware shared client, and teardown cancelling an in-flight sign-in.
    /// </summary>
    [Fact]
    public void SettingsPage_OrcaRouterSignInIsWiredUp()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var signIn = File.ReadAllText(SettingsPageOrcaRouterSignInPath);

        xaml.Should().Contain("x:Name=\"SignInWithOrcaRouterButton\"");
        xaml.Should().Contain("Click=\"OnSignInWithOrcaRouter\"");
        xaml.Should().Contain("x:Name=\"OrcaRouterSignInStatusText\"");

        signIn.Should().Contain("loc.GetString(\"SignInWithOrcaRouter\")");
        signIn.Should().Contain("TranslationManagerService.Instance.AcquireHandle()");
        signIn.Should().Contain("handle.Manager.SharedHttpClient");
        signIn.Should().NotContain("new HttpClient(");
        signIn.Should().Contain("listener.WaitForCallbackAsync(session.State,",
            "the callback must be validated against this attempt's CSRF state");

        codeBehind.Should().Contain("ApplyOrcaRouterSignInLocalization(loc);");
        codeBehind.Should().Contain("TeardownOrcaRouterSignIn();");
    }

    /// <summary>
    /// A key obtained via sign-in locks the key box and swaps the button to Disconnect, so the
    /// user isn't left wondering whether it's still safe to hand-edit the field (issue: a
    /// signed-in key looked exactly like a manually-pasted one with no way to tell them apart).
    /// </summary>
    [Fact]
    public void SettingsPage_OrcaRouterSignInLocksKeyBoxAndOffersDisconnect()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var signIn = File.ReadAllText(SettingsPageOrcaRouterSignInPath);

        signIn.Should().Contain("IsOrcaRouterSignedInViaSso");
        signIn.Should().Contain("OrcaRouterKeyBox.IsEnabled = !IsOrcaRouterSignedInViaSso;");
        signIn.Should().Contain("loc.GetString(\"DisconnectOrcaRouter\")");
        signIn.Should().Contain("private void DisconnectOrcaRouter()");
        signIn.Should().Contain("_settings.OrcaRouterSignedInViaSso = false;",
            "Disconnect must clear the flag, not just the key, or the box stays locked");
        signIn.Should().Contain("_settings.OrcaRouterSignedInViaSso = true;",
            "a successful sign-in must record that the key came from SSO, not manual entry");

        // Applied on initial load too, not only after a fresh sign-in this session.
        codeBehind.Should().Contain("ApplyOrcaRouterSignInLocalization(LocalizationService.Instance);");
    }

    [Theory]
    [InlineData("FetchDeepSeekModelsAsync")]
    [InlineData("FetchZhipuModelsAsync")]
    [InlineData("FetchKimiModelsAsync")]
    [InlineData("FetchOpenRouterModelsAsync")]
    [InlineData("FetchOrcaRouterModelsAsync")]
    public void SettingsPage_ModelCatalogFetchesUseProxyAwareSharedClient(string methodName)
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var method = GetMethodBody(codeBehind, methodName);

        method.Should().Contain("TranslationManagerService.Instance.AcquireHandle()");
        method.Should().Contain("handle.Manager.SharedHttpClient");
        method.Should().NotContain("new HttpClient(");
    }

    /// <summary>
    /// Maps each registered service that <see cref="ITranslationService.RequiresApiKey"/>
    /// to a token that must appear in SettingsPage.xaml, proving the service has a
    /// configuration entry users can fill in.
    /// </summary>
    /// <remarks>
    /// The set of services to verify is derived from the live <see cref="TranslationManager"/>
    /// registry (the source of truth), not a hand-maintained list. Adding a new service that
    /// requires an API key without also adding configuration UI (the root cause of issue #167,
    /// where Volcano Engine was registered and advertised in the README but had no settings entry)
    /// fails this test until both a config marker and the UI are added.
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, string> ServiceConfigurationMarkers =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["openai"] = "x:Name=\"OpenAIKeyBox\"",
            ["deepseek"] = "x:Name=\"DeepSeekKeyBox\"",
            ["groq"] = "x:Name=\"GroqKeyBox\"",
            ["zhipu"] = "x:Name=\"ZhipuKeyBox\"",
            ["kimi"] = "x:Name=\"KimiKeyBox\"",
            ["gemini"] = "x:Name=\"GeminiKeyBox\"",
            ["doubao"] = "x:Name=\"DoubaoKeyBox\"",
            ["caiyun"] = "x:Name=\"CaiyunKeyBox\"",
            ["niutrans"] = "x:Name=\"NiuTransKeyBox\"",
            ["volcano"] = "x:Name=\"VolcanoAccessKeyIdBox\"",
            ["openrouter"] = "x:Name=\"OpenRouterKeyBox\"",
            ["orcarouter"] = "x:Name=\"OrcaRouterKeyBox\"",
        };

    [Fact]
    public void SettingsPage_ProvidesConfigurationUiForEveryServiceRequiringApiKey()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);

        using var manager = new TranslationManager();
        var servicesRequiringConfiguration = manager.Services.Values
            .Where(service => service.RequiresApiKey)
            .Where(service => !string.Equals(service.ServiceId, "github", StringComparison.OrdinalIgnoreCase))
            .Select(service => service.ServiceId)
            .ToList();

        servicesRequiringConfiguration.Should().NotBeEmpty(
            "the translation registry should expose services that require API keys");

        foreach (var serviceId in servicesRequiringConfiguration)
        {
            ServiceConfigurationMarkers.Should().ContainKey(serviceId,
                $"service '{serviceId}' requires an API key, so it must expose a configuration entry " +
                "on the settings page (see issue #167); add its UI and a marker to ServiceConfigurationMarkers");

            xaml.Should().Contain(ServiceConfigurationMarkers[serviceId],
                $"SettingsPage.xaml should contain the configuration UI for the '{serviceId}' service");
        }
    }

    [Fact]
    public void ServiceIconAssetResolver_UsesDarkGitHubIconOnLightTheme()
    {
        ServiceIconAssetResolver.GetIconName("github", ElementTheme.Light)
            .Should().Be(ServiceIconAssetResolver.GitHubOnLightIconName);
        ServiceIconAssetResolver.GetIconName("GitHub", ElementTheme.Default)
            .Should().Be(ServiceIconAssetResolver.GitHubOnLightIconName);
        ServiceIconAssetResolver.GetIconName("GitHub", ElementTheme.Dark)
            .Should().Be("GitHub");
        ServiceIconAssetResolver.GetIconName("OpenAI", ElementTheme.Light)
            .Should().Be("OpenAI");
    }

    [Fact]
    public void SettingsPage_ScopesCommonControlForegroundsForExplicitLightTheme()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var settingsResources = File.ReadAllText(SettingsPageResourcesPath);
        var colorsResources = File.ReadAllText(ColorsResourcesPath);
        var minimalResources = File.ReadAllText(MinimalResourcesPath);

        foreach (var resourceKey in new[]
        {
            "TextFillColorDisabledBrush",
            "ComboBoxHeaderForeground",
            "ComboBoxHeaderForegroundDisabled",
            "ComboBoxHeaderForegroundThemeBrush",
            "TextControlHeaderForeground",
            "TextControlHeaderForegroundDisabled",
            "TextControlHeaderForegroundThemeBrush",
            "SliderHeaderForeground",
            "SliderHeaderForegroundDisabled",
            "SliderHeaderForegroundThemeBrush",
            "ToggleSwitchContentForeground",
            "ToggleSwitchContentForegroundDisabled",
            "ToggleSwitchHeaderForeground",
            "ToggleSwitchHeaderForegroundDisabled",
            "ToggleSwitchForegroundThemeBrush",
            "ToggleSwitchDisabledForegroundThemeBrush",
            "ToggleSwitchHeaderForegroundThemeBrush",
            "ToggleSwitchHeaderDisabledForegroundThemeBrush",
            "ExpanderHeaderForeground",
            "ExpanderHeaderForegroundPointerOver",
            "ExpanderHeaderForegroundPressed",
            "ExpanderHeaderDisabledForeground",
            "ExpanderChevronForeground",
            "CheckBoxForegroundUnchecked",
            "CheckBoxForegroundUncheckedPointerOver",
            "CheckBoxForegroundUncheckedPressed",
            "CheckBoxForegroundUncheckedDisabled",
            "CheckBoxForegroundChecked",
            "CheckBoxForegroundCheckedPointerOver",
            "CheckBoxForegroundCheckedPressed",
            "CheckBoxForegroundCheckedDisabled",
            "CheckBoxForegroundIndeterminate",
            "CheckBoxForegroundIndeterminatePointerOver",
            "CheckBoxForegroundIndeterminatePressed",
            "CheckBoxForegroundIndeterminateDisabled"
        })
        {
            settingsResources.Should().Contain($"x:Key=\"{resourceKey}\"",
                $"{resourceKey} must be scoped close to SettingsPage templates through SettingsPageResources.xaml");
            colorsResources.Should().Contain($"x:Key=\"{resourceKey}\"",
                $"{resourceKey} must live in the theme dictionary instead of SettingsPage code-behind");
            minimalResources.Should().Contain($"x:Key=\"{resourceKey}\"",
                $"{resourceKey} must be defined for Minimal resources too");
        }

        xaml.Should().Contain("ms-appx:///Themes/SettingsPageResources.xaml",
            "SettingsPage should consume Settings-specific control chrome through one resource dictionary");
        xaml.Should().NotContain("HeaderTemplate=\"{x:Null}\"",
            "SettingsPage should not need per-control header-template opt-outs when header foregrounds are resource-scoped");

        settingsResources.Should().Contain("x:Key=\"SettingsAccentButtonStyle\"");
        settingsResources.Should().Contain("x:Key=\"SettingsSectionStyle\"");
        settingsResources.Should().Contain("x:Key=\"SettingsInlineIconButtonStyle\"");
        settingsResources.Should().Contain("x:Key=\"SettingsLinkForegroundBrush\"");
        settingsResources.Should().Contain("x:Key=\"SettingsLinkButtonStyle\"");
        settingsResources.Should().Contain("x:Key=\"SettingsTabButtonStyle\"");
        settingsResources.Should().NotContain("x:Key=\"SettingsControlHeaderTemplate\"",
            "a shared HeaderTemplate binds arbitrary DataContexts in item templates and can surface model type names");
        settingsResources.Should().NotContain("HeaderTemplate\" Value=\"{StaticResource SettingsControlHeaderTemplate}\"");

        foreach (var resourceKey in new[]
        {
            "AccentFillColorDefaultBrush",
            "AccentFillColorSecondaryBrush",
            "AccentFillColorTertiaryBrush",
            "AccentFillColorDisabledBrush",
            "TextOnAccentFillColorPrimaryBrush",
            "TextOnAccentFillColorSecondaryBrush",
            "TextOnAccentFillColorDisabledBrush",
            "ToggleSwitchFillOn",
            "ToggleSwitchFillOnPointerOver",
            "ToggleSwitchFillOnPressed",
            "ToggleSwitchFillOnDisabled",
            "ToggleSwitchStrokeOn",
            "ToggleSwitchStrokeOnPointerOver",
            "ToggleSwitchStrokeOnPressed",
            "ToggleSwitchStrokeOnDisabled",
            "ToggleSwitchKnobFillOn",
            "ToggleSwitchKnobFillOnPointerOver",
            "ToggleSwitchKnobFillOnPressed",
            "ToggleSwitchKnobFillOnDisabled",
            "CheckBoxCheckBackgroundStrokeChecked",
            "CheckBoxCheckBackgroundStrokeCheckedPointerOver",
            "CheckBoxCheckBackgroundStrokeCheckedPressed",
            "CheckBoxCheckBackgroundStrokeCheckedDisabled",
            "CheckBoxCheckBackgroundStrokeIndeterminate",
            "CheckBoxCheckBackgroundStrokeIndeterminatePointerOver",
            "CheckBoxCheckBackgroundStrokeIndeterminatePressed",
            "CheckBoxCheckBackgroundStrokeIndeterminateDisabled",
            "CheckBoxCheckBackgroundFillChecked",
            "CheckBoxCheckBackgroundFillCheckedPointerOver",
            "CheckBoxCheckBackgroundFillCheckedPressed",
            "CheckBoxCheckBackgroundFillCheckedDisabled",
            "CheckBoxCheckBackgroundFillIndeterminate",
            "CheckBoxCheckBackgroundFillIndeterminatePointerOver",
            "CheckBoxCheckBackgroundFillIndeterminatePressed",
            "CheckBoxCheckBackgroundFillIndeterminateDisabled",
            "CheckBoxCheckGlyphForegroundChecked",
            "CheckBoxCheckGlyphForegroundCheckedPointerOver",
            "CheckBoxCheckGlyphForegroundCheckedPressed",
            "CheckBoxCheckGlyphForegroundCheckedDisabled",
            "CheckBoxCheckGlyphForegroundIndeterminate",
            "CheckBoxCheckGlyphForegroundIndeterminatePointerOver",
            "CheckBoxCheckGlyphForegroundIndeterminatePressed",
            "CheckBoxCheckGlyphForegroundIndeterminateDisabled"
        })
        {
            settingsResources.Should().Contain($"x:Key=\"{resourceKey}\"",
                $"{resourceKey} should pin Settings checked/on visuals to the app accent instead of the Windows system accent");
        }

        foreach (var targetType in new[]
        {
            "ComboBox",
            "ComboBoxItem",
            "TextBox",
            "PasswordBox",
            "ToggleSwitch",
            "CheckBox",
            "Slider",
            "Expander"
        })
        {
            settingsResources.Should().NotContain($"<Style TargetType=\"{targetType}\">",
                $"SettingsPageResources.xaml should override {targetType} template brushes through resource keys, not implicit styles");
        }

        codeBehind.Should().NotContain("ScopedThemeResourceBrushes");
        codeBehind.Should().NotContain("CreateSettingsHeaderContent");
        codeBehind.Should().NotContain("ComboBoxHeaderForeground\", chrome.");
        codeBehind.Should().NotContain("TextControlHeaderForeground\", chrome.");
        codeBehind.Should().NotContain("ToggleSwitchHeaderForeground\", chrome.");
    }

    [Fact]
    public void SettingsPage_AboutLinksUseSettingsLinkResources()
    {
        var xaml = File.ReadAllText(SettingsPageXamlPath);
        var settingsResources = File.ReadAllText(SettingsPageResourcesPath);

        settingsResources.Should().Contain("SettingsLinkForegroundBrush");
        settingsResources.Should().Contain("DictionaryHtmlLinkColor");
        settingsResources.Should().Contain("SettingsLinkButtonStyle");

        foreach (var automationId in new[]
        {
            "GitHubRepositoryLink",
            "IssueFeedbackLink",
            "InspiredByLink"
        })
        {
            xaml.Should().MatchRegex(
                $@"<HyperlinkButton[\s\S]*AutomationProperties\.AutomationId=""{automationId}""[\s\S]*Style=""{{StaticResource SettingsLinkButtonStyle}}""",
                $"{automationId} should use the app Settings link color instead of the Windows system hyperlink color");
        }

        xaml.Should().MatchRegex(
            @"x:Name=""AboutHeaderText""[\s\S]*Foreground=""{ThemeResource TextFillColorPrimaryBrush}""",
            "About header should use the same primary Settings foreground as the other tab headers");
        xaml.Should().MatchRegex(
            @"AutomationProperties\.AutomationId=""AboutAppNameText""[\s\S]*Foreground=""{ThemeResource TextFillColorPrimaryBrush}""",
            "About app name should remain readable on the light Settings surface");
    }

    [Fact]
    public void SettingsPage_BackNavigationUsesReverseSlideWithoutSpinner()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var onBackClick = GetMethodBody(codeBehind, "OnBackClick");
        var guardedReturn = GetMethodBody(codeBehind, "ReturnToMainPageForHotkeyAsync");
        var returnToMain = GetMethodBody(codeBehind, "ReturnToMainPageCoreAsync");

        onBackClick.Should().Contain("ReturnToMainPageForHotkeyAsync");
        guardedReturn.Should().Contain("if (_isReturningToMainPage || _isSaving)",
            "repeat hotkeys and an independent in-flight save must not replace an active dialog");
        guardedReturn.Should().Contain("_isReturningToMainPage = true;");
        guardedReturn.Should().Contain("finally");
        returnToMain.Should().NotContain("ShowNavigationLoadingOverlayAsync");
        returnToMain.Should().Contain("SuppressNavigationTransitionInfo",
            "returning to the cached MainPage should not spend frames animating the large Settings teardown");
        returnToMain.Should().NotContain("SlideNavigationTransitionEffect.FromLeft");
        returnToMain.Should().Contain("HideNavigationLoadingOverlay()");
        returnToMain.Should().Contain("frame.Navigate(typeof(MainPage), null, transition)");
        returnToMain.Should().Contain("var frame = Frame;");
        returnToMain.Should().Contain("frame.BackStack.Clear();");
        returnToMain.Should().Contain("frame.ForwardStack.Clear();");
        returnToMain.Should().NotContain("_releaseVisualTreeImmediatelyOnUnload");
        returnToMain.Should().Contain("navigated = frame.Navigate(typeof(MainPage), null, transition);");
        returnToMain.Should().MatchRegex(
            @"if \(navigated\)[\s\S]*QueueTeardownOnUnload\(deferVisualTreeRelease: true\);[\s\S]*frame\.BackStack\.Clear\(\);[\s\S]*frame\.ForwardStack\.Clear\(\);",
            "SettingsPage must stay visible through its slide-out and then leave the navigation stack");
        codeBehind.Should().NotContain("ShowNavigationLoadingOverlayAsync");
    }

    [Fact]
    public void SettingsPage_BackNavigationDefersUnloadTeardown()
    {
        var codeBehind = File.ReadAllText(SettingsPageCodeBehindPath);
        var onPageUnloaded = GetMethodBody(codeBehind, "OnPageUnloaded");
        var queueTeardown = GetMethodBody(codeBehind, "QueueTeardownOnUnload");
        var completeTeardown = GetMethodBody(codeBehind, "CompleteTeardownOnUnloadAsync");

        codeBehind.Should().Contain("DeferredUnloadTeardownDelayMs",
            "SettingsPage should keep the main-window return path responsive before reclaiming tab content");
        onPageUnloaded.Should().Contain("QueueTeardownOnUnload(deferVisualTreeRelease: !_releaseVisualTreeImmediatelyOnUnload);");
        onPageUnloaded.Should().NotContain("        TeardownOnUnload();",
            "the unload handler should not synchronously walk and clear the full Settings visual tree");
        queueTeardown.Should().Contain("_lifetimeCts.Cancel();",
            "queued deferred I/O work should stop immediately after navigation starts");
        completeTeardown.Should().Contain("await Task.Delay(DeferredUnloadTeardownDelayMs)");
        completeTeardown.Should().Contain("DispatcherQueuePriority.Low");
        completeTeardown.Should().Contain("TeardownOnUnload();",
            "the existing release path should still run after the main page has rendered");
    }

    [Fact]
    public void MainPage_BackNavigationDefersThemeChromeRefresh()
    {
        var mainPage = File.ReadAllText(MainPageCodeBehindPath);
        var app = File.ReadAllText(AppCodeBehindPath);
        var onNavigatedTo = GetMethodBody(mainPage, "OnNavigatedTo");
        var onPageLoaded = GetMethodBody(mainPage, "OnPageLoaded");
        var onRootFrameNavigated = GetMethodBody(app, "OnRootFrameNavigated");

        mainPage.Should().Contain("QueueApplyThemeChrome",
            "theme chrome refresh should be coalesced instead of run several times during Settings -> Main navigation");
        onNavigatedTo.Should().Contain("e.NavigationMode == NavigationMode.Back");
        onNavigatedTo.Should().Contain("_deferLoadedThemeChrome = true");
        onNavigatedTo.Should().Contain("DispatcherQueuePriority.Low");
        onPageLoaded.Should().Contain("_deferLoadedThemeChrome");
        onPageLoaded.Should().Contain("QueueApplyThemeChrome(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low)");
        onRootFrameNavigated.Should().Contain("e.NavigationMode == NavigationMode.Back && frame.Content is MainPage");
    }

    [Fact]
    public void AllLanguages_HaveSettingsTabResources()
    {
        foreach (var languageDir in Directory.GetDirectories(StringsPath))
        {
            var reswPath = Path.Combine(languageDir, "Resources.resw");
            File.Exists(reswPath).Should().BeTrue($"{languageDir} should contain Resources.resw");

            var doc = XDocument.Load(reswPath);
            foreach (var key in ExpectedTabResourceKeys)
            {
                var element = doc.Descendants("data")
                    .FirstOrDefault(e => e.Attribute("name")?.Value == key);

                element.Should().NotBeNull($"{languageDir} should contain {key}");
                element!.Element("value")?.Value.Should().NotBeNullOrWhiteSpace(
                    $"{languageDir} should provide a non-empty {key} translation");
            }
        }
    }

    private static string GetSettingsTabsInitializer(string codeBehind)
    {
        var start = codeBehind.IndexOf("private readonly ObservableCollection<SettingsTabItem> _settingsTabs", StringComparison.Ordinal);
        start.Should().BeGreaterOrEqualTo(0, "SettingsPage should keep a declarative tab list");

        var end = codeBehind.IndexOf("];", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start, "SettingsPage tab list should use collection expression syntax");

        return codeBehind.Substring(start, end - start);
    }

    private static string GetResourceValue(XDocument doc, string key)
    {
        var element = doc.Descendants("data")
            .FirstOrDefault(e => e.Attribute("name")?.Value == key);

        element.Should().NotBeNull($"Resources.resw should contain {key}");
        return element!.Element("value")?.Value ?? string.Empty;
    }

    private static string GetMethodBody(string codeBehind, string methodName)
    {
        var prefixes = new[]
        {
            "public void",
            "private void",
            "private static void",
            "private async void",
            "private async Task",
            "private static async Task",
            "private async Task<IReadOnlyList<ModelCatalogEntry>>",
            "private static async Task<IReadOnlyList<ModelCatalogEntry>>",
            "private async Task<bool>",
            "internal async Task<bool>",
            "protected override void"
        };
        var start = prefixes
            .Select(prefix => codeBehind.IndexOf($"{prefix} {methodName}(", StringComparison.Ordinal))
            .Where(index => index >= 0)
            .DefaultIfEmpty(-1)
            .Min();
        start.Should().BeGreaterOrEqualTo(0, $"{methodName} should exist");

        var braceStart = codeBehind.IndexOf('{', start);
        braceStart.Should().BeGreaterThan(start, $"{methodName} should have a body");

        var depth = 0;
        for (var i = braceStart; i < codeBehind.Length; i++)
        {
            if (codeBehind[i] == '{')
            {
                depth++;
            }
            else if (codeBehind[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return codeBehind.Substring(braceStart, i - braceStart + 1);
                }
            }
        }

        throw new InvalidOperationException($"Could not parse {methodName} body.");
    }

    private static string FindProjectRoot()
    {
        var current = AppDomain.CurrentDomain.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "Easydict.Win32.sln")))
            {
                return current;
            }

            current = Path.GetDirectoryName(current);
        }

        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..");
    }
}
