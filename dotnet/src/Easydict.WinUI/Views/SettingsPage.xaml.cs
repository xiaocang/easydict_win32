using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Numerics;
using Easydict.BobPlugin;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;
using Easydict.TranslationService.Services.AgentCli;
using Easydict.TranslationService.Services.Auth;
using Easydict.TranslationService.Services.ModelCatalog;
using TranslationLanguage = Easydict.TranslationService.Models.Language;
using Easydict.OpenVINO.Services;
using Easydict.WindowsAI.Services;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Services.SavedItems;
using Easydict.WinUI.Services.Workers;
using Easydict.SidecarClient.Protocol;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using Windows.UI.ViewManagement;
using Microsoft.UI.Composition;

namespace Easydict.WinUI.Views;

internal enum SettingsTabId
{
    General,
    Services,
    Views,
    Hotkeys,
    Plugins,
    Advanced,
    Labs,
    Language,
    About
}

internal sealed record SettingsTabBrushes(
    Brush? Background,
    Brush? BorderBrush,
    Brush? Foreground,
    Brush? SelectedBackground,
    Brush? SelectedBorderBrush,
    Brush? SelectedForeground);

internal sealed class SettingsTabItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _label = string.Empty;
    private string _tooltip = string.Empty;
    private Brush? _background;
    private Brush? _borderBrush;
    private Brush? _foreground;
    private Brush? _selectedBackground;
    private Brush? _selectedBorderBrush;
    private Brush? _selectedForeground;

    public required SettingsTabId Id { get; init; }
    public required string IconGlyph { get; init; }
    public string AutomationId => $"SettingsTab_{Id}";

    public string Label
    {
        get => _label;
        set => SetField(ref _label, value);
    }

    public string Tooltip
    {
        get => _tooltip;
        set => SetField(ref _tooltip, value);
    }

    public Brush? Background
    {
        get => _background;
        private set => SetField(ref _background, value);
    }

    public Brush? BorderBrush
    {
        get => _borderBrush;
        private set => SetField(ref _borderBrush, value);
    }

    public Brush? Foreground
    {
        get => _foreground;
        private set => SetField(ref _foreground, value);
    }

    public Brush? SelectedBackground
    {
        get => _selectedBackground;
        private set => SetField(ref _selectedBackground, value);
    }

    public Brush? SelectedBorderBrush
    {
        get => _selectedBorderBrush;
        private set => SetField(ref _selectedBorderBrush, value);
    }

    public Brush? SelectedForeground
    {
        get => _selectedForeground;
        private set => SetField(ref _selectedForeground, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void RefreshThemeBindings(SettingsTabBrushes brushes)
    {
        Background = brushes.Background;
        BorderBrush = brushes.BorderBrush;
        Foreground = brushes.Foreground;
        SelectedBackground = brushes.SelectedBackground;
        SelectedBorderBrush = brushes.SelectedBorderBrush;
        SelectedForeground = brushes.SelectedForeground;
        OnPropertyChanged(nameof(IsSelected));
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>
/// Settings page for configuring translation services, hotkeys, and behavior.
/// </summary>
public sealed partial class SettingsPage : Page
{
    private static readonly Regex NonServiceIdCharRegex = new("[^a-z0-9-]", RegexOptions.Compiled);
    private const string ServiceConfigurationIconTag = "ServiceConfigurationIcon";
    private const string ReorderButtonEmoji = "\u2195\uFE0F";
    private const int PasswordTailVisibleLength = 3;
    private const double PasswordTailHintMaxWidth = 72;
    private const double PasswordTailHintTrailingMargin = 44;
    private const string PasswordTailHintPrefix = "...";
    private const int SettingsTabSwitchIndicatorDelayMs = 50;
    private const int SettingsTabSwitchIndicatorFrameDelayMs = 16;
    private const int DeferredUnloadTeardownDelayMs = 250;
    private const string TtsVoicePreviewText = "This is a text-to-speech preview.";

    private static readonly Uri _storeReviewUri = new("ms-windows-store://review/?ProductId=9P7NQVXF9DZJ");
    private static readonly Uri _storeProductPageUri = new("https://apps.microsoft.com/detail/9P7NQVXF9DZJ");
    private static readonly Dictionary<string, int> PreferredServiceDisplayOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bing"] = 0,
        ["google"] = 10,
        ["google_web"] = 20,
        ["deepl"] = 30,
        [LocalAITranslationService.ServiceIdValue] = 40,
        ["ollama"] = 60,
        ["openai"] = 70,
        ["deepseek"] = 90,
        ["zhipu"] = 100,
        ["kimi"] = 105,
        ["groq"] = 110,
        ["gemini"] = 120,
        ["github"] = 130,
        ["custom-openai"] = 140,
        ["openrouter"] = 145,
        ["orcarouter"] = 148,
        ["doubao"] = 150,
        ["caiyun"] = 160,
        ["niutrans"] = 170,
        ["youdao"] = 180,
        ["volcano"] = 190,
#if ENABLE_LINGUEE_SERVICE
        ["linguee"] = 200,
#endif
    };
    private readonly SettingsService _settings = SettingsService.Instance;
    private readonly ModelCatalogCacheService _modelCatalogCache = new();
    private readonly PpOcrV6ModelStore _ppOcrV6ModelStore = new();
    private bool _isLoading = true; // Prevent change detection during initial load
    private bool _isSaving; // Serializes SaveSettingsAsync: an in-flight save owns every dialog/OS effect
    private bool _isReturningToMainPage;
    private bool _launchAtStartupUserEdited;
    private StartupRefusal _startupRefusal;
    private bool _isInitialized;
    private bool _isUnloaded;
    private bool _isTornDown;
    private bool _changeHandlersRegistered;
    private bool _servicesChangeHandlersRegistered;
    private bool _advancedChangeHandlersRegistered;
    private bool _labsChangeHandlersRegistered;
    private bool _hotkeysChangeHandlersRegistered;
    private bool _languageChangeHandlersRegistered;
    private bool _suppressTtsVoiceSelectionChanged;
    private string _pendingTtsVoiceId = string.Empty;
    private bool _hasUnsavedChanges; // Track whether any settings have been modified since last save
    private bool _suppressAgentCliToggleDialog; // Reentrancy guard while reverting an agent CLI toggle
    private bool _hasRefreshedClaudeCodeModels;
    private bool _hasRefreshedCodexModels;
    private bool _hasRefreshedDeepSeekModels;
    private bool _hasRefreshedZhipuModels;
    private bool _hasRefreshedKimiModels;
    private bool _hasRefreshedOpenRouterModels;
    private bool _hasRefreshedOrcaRouterModels;
    private bool _isMainWindowReorderModeEnabled;
    private bool _isMiniWindowReorderModeEnabled;
    private bool _isFixedWindowReorderModeEnabled;
    private bool _themeChromeRefreshQueued;
    private (string Setting, ElementTheme Requested, ElementTheme Actual, bool Minimal, bool HighContrast)?
        _appliedThemeChromeState;
    private bool _deferredSettingsIoStarted;
    private bool _teardownQueued;
    private bool _releaseVisualTreeImmediatelyOnUnload;
    private int _settingsTabSwitchVersion;
    private readonly Dictionary<PasswordBox, bool> _visiblePasswordBoxes = new();
    private readonly Dictionary<PasswordBox, PasswordTailHint> _passwordTailHints = new();
    private ContentDialog? _currentDialog; // Track open dialog to prevent COMException
    internal bool HasOpenDialog => _currentDialog is not null;
    private readonly CancellationTokenSource _lifetimeCts = new();

    // Service selection collections for each window (populated from TranslationManager.Services)
    private readonly ObservableCollection<ServiceCheckItem> _mainWindowServices = [];
    private readonly ObservableCollection<ServiceCheckItem> _miniWindowServices = [];
    private readonly ObservableCollection<ServiceCheckItem> _fixedWindowServices = [];

    // Available language checkbox items for the ItemsRepeater
    private List<LanguageCheckboxItem> _languageItems = [];

    // Snapshot of SelectedLanguages at page load, restored on discard
    private List<string> _originalSelectedLanguages = [];

    // Dynamic UI references for encrypted MDX dictionary credential fields
    private readonly Dictionary<string, (TextBox EmailBox, PasswordBox RegcodeBox)> _mdxCredentialFields = new();
    private readonly List<(Image Icon, string IconName)> _serviceConfigurationHeaderIcons = [];
    private readonly ObservableCollection<AiProfileDraft> _aiProfileDrafts = [];
    private readonly Dictionary<string, (Border Card, ContentControl EditorHost, FontIcon ExpandCollapseIcon)> _aiProfileCards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _aiProfileFieldControls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deletedAiProfileIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _aiProfileServiceIdsToRemoveFromUi = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<UIElement, object> _motionBoundElements = new();
    private readonly UISettings _uiSettings = new();
    private AiProfileDraft? _selectedAiProfileDraft;
    private AiProfileDraft? _pendingAiProfileDraft;
    private bool _aiProfileEditorInitialized;
    private CancellationTokenSource? _aiProfileActionCts;
    private CancellationTokenSource? _copilotOperationCts;
    private AiProfileActionKind _aiProfileActionKind;

    /// <summary>Which AI-profile action owns <see cref="_aiProfileActionCts"/>, and so which edits interrupt it.</summary>
    private enum AiProfileActionKind
    {
        None,
        Test,
        RefreshModels,
    }
    private CancellationTokenSource? _magpieDiscoveryCts;
    private CancellationTokenSource? _aiRefinementPreviewCts;
    private ServiceQueryResult? _aiRefinementPreviewResult;
    private bool _isAiRefinementPreviewInitializing = true;

    /// <summary>Inline "remote gateway needs a key" message created with the scope selector, if any.</summary>
    private TextBlock? _magpieRemoteKeyErrorText;

    /// <summary>Copilot profile editor controls created for the currently selected provider.</summary>
    private Button? _copilotProfileSignInButton;
    private Button? _copilotProfileSignOutButton;
    private TextBlock? _copilotProfileStatusText;
    // Device-code panel shown while a sign-in flow is waiting for the user in the browser. Hidden by default:
    // an unauthenticated user should not be able to pick a model, and the code must be impossible to miss.
    private Border? _copilotProfileDeviceCodePanel;
    private TextBlock? _copilotProfileDeviceCodeText;
    private ComboBox? _copilotProfileModelCombo;
    /// <summary>Last observed Copilot auth state, shared by the profile editor and the legacy expander.</summary>
    private bool _copilotAuthenticated;
    private bool _copilotHasModels;
    /// <summary>A legacy-expander sign-in is running; its own status must win over the expand probe.</summary>
    private bool _legacyCopilotSignInActive;
    /// <summary>
    /// Incremented by every explicit sign-in/sign-out on either entry point. An async probe may
    /// only publish its result if no explicit action happened while it was in flight.
    /// </summary>
    private int _copilotAuthEpoch;
    private bool _isBuildingAiProfileEditor;
    private ContentControl? _aiProfileEditorHost;
    private StackPanel? _aiProfileCustomPromptRow;

    private readonly ObservableCollection<SettingsTabItem> _settingsTabs =
    [
        new() { Id = SettingsTabId.General, IconGlyph = "\uE713", IsSelected = true },
        new() { Id = SettingsTabId.Services, IconGlyph = "\uE90F" },
        new() { Id = SettingsTabId.Views, IconGlyph = "\uE8A7" },
        new() { Id = SettingsTabId.Hotkeys, IconGlyph = "\uE765" },
        new() { Id = SettingsTabId.Plugins, IconGlyph = "\uEA86" },
        new() { Id = SettingsTabId.Advanced, IconGlyph = "\uE771" },
        new() { Id = SettingsTabId.Labs, IconGlyph = "\uEA80" },
        new() { Id = SettingsTabId.Language, IconGlyph = "\uE774" },
        new() { Id = SettingsTabId.About, IconGlyph = "\uE946" }
    ];
    private readonly HashSet<SettingsTabId> _initializedSettingsTabData = [];
    private bool? _pendingEnableInternationalServices;
    private sealed record SettingsSearchEntry(string Label, SettingsTabId Tab, string Keywords)
    {
        public override string ToString() => Label;
    }
    private static readonly SettingsSearchEntry[] SettingsSearchIndex =
    [
        new("App theme 应用主题", SettingsTabId.General, "theme dark light minimal appearance 主题 深色 浅色 外观"),
        new("App window and taskbar icon 主窗口与任务栏图标", SettingsTabId.General, "icon logo taskbar app 图标 标志 任务栏"),
        new("Keep running in background when closing 关闭窗口后后台运行", SettingsTabId.General, "close background tray exit 关闭 后台 托盘 退出"),
        new("Mouse selection translation 划词翻译", SettingsTabId.General, "mouse selection popup delay 划词 选词 鼠标 延迟"),
        new("Clipboard monitoring 剪贴板监控", SettingsTabId.General, "clipboard monitor 剪贴板 监控"),
        new("Always on top / pin 始终置顶", SettingsTabId.General, "pin topmost always on top 置顶 固定"),
        new("Start minimized to tray 启动后最小化", SettingsTabId.General, "startup startup minimize tray 开机 启动 最小化"),
        new("Enabled services 翻译服务", SettingsTabId.Services, "service youdao google bing deepl openai api key 服务 有道 谷歌 必应 密钥"),
        new("Window service lists 窗口服务", SettingsTabId.Views, "main mini fixed window providers 主窗口 迷你 固定 服务"),
        new("Hotkeys 快捷键", SettingsTabId.Hotkeys, "hotkey shortcut key 快捷键 按键"),
        new("Plugins and text actions 插件与文本操作", SettingsTabId.Plugins, "bob plugin text actions import 插件 文本操作 导入"),
        new("MDX dictionaries 词典导入", SettingsTabId.Services, "mdx dictionary imported dictionary 词典 导入 词库"),
        new("OCR and screenshots 截图识别", SettingsTabId.Advanced, "ocr screenshot image recognition model gpu threads 截图 识别 模型 线程"),
        new("Long document and prompts 长文档与提示词", SettingsTabId.Advanced, "long document translation layout detection custom prompt queue 长文档 翻译 版面 检测 提示词 队列"),
        new("Labs experiments 实验室功能", SettingsTabId.Labs, "labs experimental anki ai context word refinement 实验室 实验 Anki 词义 优化"),
        new("Languages 语言", SettingsTabId.Language, "language english chinese chinese target source 语言 英文 中文 目标 源"),
        new("About and updates 关于", SettingsTabId.About, "about version update github 关于 版本 更新"),
    ];

    private sealed record PasswordTailHint(Border Container, TextBlock Text);

    private sealed class AiProfileDraft : INotifyPropertyChanged
    {
        private string _name;
        private bool _isEnabled;
        private string _displayLabel;

        public AiProfileDraft(
            string draftKey,
            string? profileId,
            string? serviceId,
            AiProviderDefinition provider,
            string name,
            bool isEnabled,
            Dictionary<string, string> configuration,
            bool isNew,
            ImageSource iconSource,
            bool isAutoConnected = false)
        {
            DraftKey = draftKey;
            ProfileId = profileId;
            ServiceId = serviceId;
            Provider = provider;
            _name = name;
            _displayLabel = name;
            _isEnabled = isEnabled;
            Configuration = configuration;
            BaseName = name;
            BaseIsEnabled = isEnabled;
            BaseConfiguration = new Dictionary<string, string>(configuration, StringComparer.Ordinal);
            IsNew = isNew;
            IsAutoConnected = isAutoConnected;
            IconSource = iconSource;
        }

        public string DraftKey { get; }
        public string? ProfileId { get; set; }
        public string? ServiceId { get; set; }
        public AiProviderDefinition Provider { get; }
        public string ProviderType => Provider.Id;
        public string ProviderDisplayName => $"{Provider.DisplayName} · {AiProfileText(IsEnabled ? "AiProfileEnabled" : "AiProfileDisabled", IsEnabled ? "Enabled" : "Disabled")}";
        public ImageSource IconSource { get; }
        public bool IsNew { get; }
        public bool IsAutoConnected { get; set; }
        public bool AgentCliRiskAcknowledged { get; set; }
        public string BaseName { get; }
        public bool BaseIsEnabled { get; }
        public Dictionary<string, string> BaseConfiguration { get; }
        public Dictionary<string, string> Configuration { get; }
        public Dictionary<string, string> SecretEdits { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ClearedSecretFields { get; } = new(StringComparer.Ordinal);

        public string Name
        {
            get => _name;
            set
            {
                if (string.Equals(_name, value, StringComparison.Ordinal)) return;
                _name = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled == value) return;
                _isEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProviderDisplayName));
            }
        }

        public string DisplayLabel
        {
            get => _displayLabel;
            set
            {
                if (string.Equals(_displayLabel, value, StringComparison.Ordinal)) return;
                _displayLabel = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public void NotifyLocalizationChanged()
        {
            OnPropertyChanged(nameof(ProviderDisplayName));
            OnPropertyChanged(nameof(DisplayLabel));
        }
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }


#if DEBUG
    private static readonly object DebugInstanceTrackerGate = new();
    private static readonly List<WeakReference<SettingsPage>> DebugTrackedInstances = [];
    private static int s_nextDebugInstanceId;
    private static int s_lastFullGcSurvivorCount;
    private static int s_lastTrackedGen2CollectionCount = GC.CollectionCount(2);

    private readonly Stopwatch _perfWatch = new();
    private readonly int _debugInstanceId;
    private string _debugDeferredIoState = "idle";

    private static int RegisterDebugInstance(SettingsPage page)
    {
        lock (DebugInstanceTrackerGate)
        {
            PruneDeadTrackedInstancesUnsafe();
            DebugTrackedInstances.Add(new WeakReference<SettingsPage>(page));
            return ++s_nextDebugInstanceId;
        }
    }

    private static int PruneDeadTrackedInstancesUnsafe()
    {
        for (int i = DebugTrackedInstances.Count - 1; i >= 0; i--)
        {
            if (!DebugTrackedInstances[i].TryGetTarget(out _))
            {
                DebugTrackedInstances.RemoveAt(i);
            }
        }

        return DebugTrackedInstances.Count;
    }

    private static void ForceTrackedFullCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static (int LiveInstances, int SurvivingAfterFullGc, int LastTrackedGen2Count) GetTrackedInstanceCounts(
        bool forceFullCollection)
    {
        if (forceFullCollection)
        {
            ForceTrackedFullCollection();
        }

        lock (DebugInstanceTrackerGate)
        {
            var liveInstances = PruneDeadTrackedInstancesUnsafe();
            if (forceFullCollection)
            {
                s_lastFullGcSurvivorCount = liveInstances;
                s_lastTrackedGen2CollectionCount = GC.CollectionCount(2);
            }

            return (liveInstances, s_lastFullGcSurvivorCount, s_lastTrackedGen2CollectionCount);
        }
    }

    [Conditional("DEBUG")]
    private void PerfLog(string event_)
    {
        Debug.WriteLine($"[SettingsPage] {_perfWatch.ElapsedMilliseconds,5}ms | {event_}");
    }

    [Conditional("DEBUG")]
    private void LogLifetimeState(string label, bool forceFullCollection = false)
    {
        var (liveInstances, survivingAfterFullGc, lastTrackedGen2Count) = GetTrackedInstanceCounts(forceFullCollection);
        Debug.WriteLine(
            $"[SettingsPage][Lifetime] #{_debugInstanceId} {label} | liveInstances={liveInstances} | globalLiveInstances={liveInstances} | survivorsAfterLastFullGC={survivingAfterFullGc} | globalSurvivorsAfterLastTrackedFullGC={survivingAfterFullGc} | lastTrackedGen2={lastTrackedGen2Count}");
    }

    [Conditional("DEBUG")]
    private void LogObjectState(string label)
    {
        var mdxPanelCount = ImportedMdxConfigPanel?.Children.Count ?? -1;
        var backStackDepth = Frame?.BackStackDepth ?? -1;
        Debug.WriteLine(
            $"[SettingsPage][Objects] #{_debugInstanceId} {label} | services={_mainWindowServices.Count}/{_miniWindowServices.Count}/{_fixedWindowServices.Count} | languages={_languageItems.Count} | activeTab={_settingsTabs.FirstOrDefault(t => t.IsSelected)?.Id} | mdxPanels={mdxPanelCount} | mdxCredentialFields={_mdxCredentialFields.Count} | backStack={backStackDepth} | deferredIo={_debugDeferredIoState}");
    }

    [Conditional("DEBUG")]
    private void LogDebugState(string label, bool forceFullCollection = false)
    {
        LogLifetimeState(label, forceFullCollection);
        LogObjectState(label);
    }

    [Conditional("DEBUG")]
    private void UpdateDeferredIoState(string state)
    {
        _debugDeferredIoState = state;
        Debug.WriteLine($"[SettingsPage][DeferredIO] #{_debugInstanceId} state={state}");
    }

    [Conditional("DEBUG")]
    private void ScheduleDelayedLifetimeCheck(string label, int delayMs = 250)
    {
        var instanceId = _debugInstanceId;
        var pageReference = new WeakReference<SettingsPage>(this);
        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
            var (liveInstances, survivingAfterFullGc, lastTrackedGen2Count) =
                GetTrackedInstanceCounts(MemoryDiagnostics.ForceFullGcForDiagnostics);
            var trackedInstanceAliveAfterDelayedFullGC = pageReference.TryGetTarget(out _);
            Debug.WriteLine(
                $"[SettingsPage][Lifetime] #{instanceId} {label} | trackedInstanceAliveAfterDelayedFullGC={trackedInstanceAliveAfterDelayedFullGC} | liveInstances={liveInstances} | globalLiveInstances={liveInstances} | survivorsAfterDelayedFullGC={survivingAfterFullGc} | globalSurvivorsAfterDelayedFullGC={survivingAfterFullGc} | lastTrackedGen2={lastTrackedGen2Count}");
        });
    }
#endif

    public SettingsPage() : this(fixture: false)
    {
    }

    internal SettingsPage(bool fixture)
    {
        if (fixture)
        {
            InitializeComponent();
            // The Services subtree is x:Load-deferred; fixture scenarios still need
            // the AI profile editor controls to exist.
            FindName(nameof(ServicesTabContent));
            InitializeAiProfilesEditor();
            return;
        }

#if DEBUG
        _perfWatch.Start();
        _debugInstanceId = RegisterDebugInstance(this);
        LogLifetimeState("ctor registered");
        PerfLog("ctor: begin InitializeComponent");
#endif
        // Resolve page-local theme resources using the app preference even before
        // the page is attached to its Frame (whose theme otherwise arrives later).
        RequestedTheme = MinimalThemeService.ToElementTheme(SettingsService.Instance.AppTheme);
        this.InitializeComponent();
            InitializeFluentSettingsLayout();
        ApplyThemeChrome();
        ApplyLingueeAvailability();
        // Services is x:Load="False". Its icons, AI profile editor and password hints
        // are initialized by EnsureTabContentLoaded(SettingsTabId.Services) on first use.
        // Labs is also x:Load="False"; its AI-refinement preview is initialized by
        // EnsureTabContentLoaded(SettingsTabId.Labs) on first use.
        InitializePasswordTailHints();
#if DEBUG
        PerfLog("ctor: end InitializeComponent");
        MemoryDiagnostics.LogSnapshot("SettingsPage.ctor after InitializeComponent");
        LogObjectState("ctor after InitializeComponent");
        CrashDiagnostics.Log(PluginsTabContent is null
            ? "[SettingsLazy] plugins: DEFERRED (field is null at ctor)"
            : "[SettingsLazy] plugins: INFLATED AT CTOR (x:Load NOT effective)");
#endif
        this.Loaded += OnPageLoaded;
        this.Loaded += OnSettingsPageLoaded;
        this.Unloaded += OnPageUnloaded;
        this.ActualThemeChanged += OnActualThemeChanged;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Frame.BackStack.Clear();
        Frame.ForwardStack.Clear();

        if (e.Parameter is string section
            && string.Equals(section, "services", StringComparison.OrdinalIgnoreCase))
        {
            _ = SelectSettingsTabAsync(SettingsTabId.Services, resetScroll: true);
        }
    }

    private void ApplyLingueeAvailability()
    {
#if ENABLE_LINGUEE_SERVICE
        // LingueeFreeServicePanel lives inside the lazily inflated Services subtree.
        if (LingueeFreeServicePanel is { } lingueePanel)
        {
            lingueePanel.Visibility = Visibility.Visible;
        }
#endif
    }

    private void InitializeServiceConfigurationHeaderIcons()
    {
        _serviceConfigurationHeaderIcons.Clear();
        foreach (var expander in ServiceConfigurationSection.Children.OfType<Expander>())
        {
            if (expander.Tag is string iconName && !string.IsNullOrWhiteSpace(iconName))
            {
                AddServiceConfigurationHeaderIcon(expander, iconName);
            }
        }

        UpdateServiceConfigurationHeaderIconSources();
    }

    private void InitializeAiProfilesEditor()
    {
        var oldProviderTags = new HashSet<string>(StringComparer.Ordinal)
        {
            "Ollama", "OpenAI", "DeepSeek", "Groq", "Zhipu", "Kimi", "GitHub",
            "Gemini", "CustomOpenAI", "OpenRouter", "OrcaRouter", "Doubao",
            "claude-code", "codex"
        };
        foreach (var expander in ServiceConfigurationSection.Children.OfType<Expander>())
        {
            if (expander.Tag is string tag && oldProviderTags.Contains(tag))
            {
                expander.Visibility = Visibility.Collapsed;
            }
        }

        if (!AiProviderCatalog.IsAvailable("copilot"))
        {
            CopilotExpander.Visibility = Visibility.Collapsed;
        }

        ApplyAiProfileEditorLocalization();

        foreach (var provider in AiProviderCatalog.All.Where(provider => AiProviderCatalog.IsAvailable(provider.Id)))
        {
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(new Image
            {
                Source = CreateAiProviderIcon(provider),
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = provider.DisplayName,
                VerticalAlignment = VerticalAlignment.Center
            });
            var item = new ComboBoxItem
            {
                Content = content,
                Tag = provider.Id
            };
            AutomationProperties.SetName(item, provider.DisplayName);
            AiProfileProviderComboBox.Items.Add(item);
        }
        UpdateMagpieConnectVisibility();

        AiProfileListView.ItemsSource = _aiProfileDrafts;
        _aiProfileDrafts.CollectionChanged -= OnAiProfilesCollectionChanged;
        _aiProfileDrafts.CollectionChanged += OnAiProfilesCollectionChanged;
        if (_settings.AiServiceProfilesLoadError is not null)
        {
            AiProfileActionStatusText.Text = _settings.AiServiceProfilesLoadError;
            AiProfileCommitPendingButton.IsEnabled = false;
            AiProfileProviderComboBox.IsEnabled = false;
        }
        else
        {
            foreach (var profile in _settings.AiServiceProfiles)
            {
                if (AiProviderCatalog.TryGet(profile.ProviderType, out var provider))
                {
                    _aiProfileDrafts.Add(CreateAiProfileDraft(profile, provider));
                }
            }
        }

        RefreshAiProfileListLabels();
        AiProfileListView.SelectedItem = null;
        _selectedAiProfileDraft = null;
        _aiProfileEditorInitialized = true;
        RenderAiProfileEditor(null);
    }

    private void OnAiProfilesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            DetachAiProfileEditorFromHost();
            _aiProfileCards.Clear();
            AiProfileCardsPanel.Children.Clear();
            AiProfileEditorParking.Children.Clear();
            AiProfileEditorParking.Children.Add(AiProfileEditorScrollViewer);
        }

        if (e.OldItems is not null)
        {
            foreach (AiProfileDraft draft in e.OldItems)
                RemoveAiProfileCard(draft);
        }
        if (e.NewItems is not null)
        {
            foreach (AiProfileDraft draft in e.NewItems)
                AddAiProfileCard(draft);
        }
    }

    private void AddAiProfileCard(AiProfileDraft draft)
    {
        if (_aiProfileCards.ContainsKey(draft.DraftKey)) return;

        var card = new Border
        {
            Padding = new Thickness(0, 4, 0, 4),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var cardContent = new StackPanel { Spacing = 10 };
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var openButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Padding = new Thickness(4, 2, 8, 2)
        };
        AutomationProperties.SetName(openButton, draft.Name);
        var identity = new Grid { ColumnSpacing = 10 };
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        identity.Children.Add(new Image
        {
            Source = draft.IconSource,
            Width = 22,
            Height = 22,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        name.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = draft, Path = new PropertyPath(nameof(AiProfileDraft.DisplayLabel)) });
        var providerLabel = new TextBlock
        {
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        providerLabel.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = draft, Path = new PropertyPath(nameof(AiProfileDraft.ProviderDisplayName)) });
        labels.Children.Add(name);
        labels.Children.Add(providerLabel);
        Grid.SetColumn(labels, 1);
        identity.Children.Add(labels);
        var expandCollapseIcon = new FontIcon
        {
            Glyph = "\uE70D",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 112, 112, 112))
        };
        Grid.SetColumn(expandCollapseIcon, 2);
        identity.Children.Add(expandCollapseIcon);
        openButton.Content = identity;
        openButton.Click += (_, _) =>
        {
            var expand = !ReferenceEquals(AiProfileListView.SelectedItem, draft);
            AiProfileListView.SelectedItem = expand ? draft : null;
            expandCollapseIcon.Glyph = expand ? "\uE70E" : "\uE70D";
        };
        Grid.SetColumn(openButton, 0);
        header.Children.Add(openButton);

        cardContent.Children.Add(header);

        var editorHost = new ContentControl
            {
                Visibility = Visibility.Collapsed,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
        cardContent.Children.Add(editorHost);
        card.Child = cardContent;
        _aiProfileCards[draft.DraftKey] = (card, editorHost, expandCollapseIcon);
        AiProfileCardsPanel.Children.Add(card);
    }

    private void RemoveAiProfileCard(AiProfileDraft draft)
    {
        if (!_aiProfileCards.Remove(draft.DraftKey, out var parts)) return;
        if (ReferenceEquals(_aiProfileEditorHost, parts.EditorHost))
        {
            parts.EditorHost.Content = null;
            _aiProfileEditorHost = null;
            AiProfileEditorParking.Children.Add(AiProfileEditorScrollViewer);
        }
        AiProfileCardsPanel.Children.Remove(parts.Card);
    }

    private static string AiProfileText(string key, string fallback)
    {
        var localized = LocalizationService.Instance.GetString(key);
        return string.Equals(localized, key, StringComparison.Ordinal) ? fallback : localized;
    }

    private void ApplyAiProfileEditorLocalization()
    {
        if (AiProfilesTitleText is null) return;
        AiProfilesTitleText.Text = AiProfileText("AiProfilesTitle", "AI profiles");
        AiProfilesSubtitleText.Text = AiProfileText("AiProfilesSubtitle", "Choose a provider, then configure each account in its own profile.");
        AiProfileCommitPendingButton.Content = AiProfileText("AiProfileConfirm", "Confirm profile");
        AiProfileCommitHintText.Text = AiProfileText(
            "AiProfileConfirmHint",
            "Not saved yet — press Save Settings to apply.");
        AiProfileConnectMagpieButton.Content = AiProfileText("AiProfileConnectMagpie", "Connect Magpie");
        AiProfileCancelMagpieButton.Content = AiProfileText("AiProfileCancelAction", "Cancel");
        AiProfileProviderComboBox.PlaceholderText = AiProfileText("AiProfileSelectProvider", "Add AI Provider");
        AiProfileNameBox.Header = AiProfileText("AiProfileName", "Profile name");
        AiProfileEnabledToggle.Header = AiProfileText("AiProfileEnabled", "Enabled");
        AiProfileDeleteButton.Content = new SymbolIcon(Symbol.Delete)
        {
            Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 204, 51, 51))
        };
        ToolTipService.SetToolTip(AiProfileDeleteButton, AiProfileText("AiProfileDelete", "Delete"));
        AutomationProperties.SetName(AiProfileDeleteButton, AiProfileText("AiProfileDelete", "Delete"));
        ToolTipService.SetToolTip(AiProfileDismissPendingButton, AiProfileText("Dismiss", "Dismiss"));
        AutomationProperties.SetName(AiProfileDismissPendingButton, AiProfileText("Dismiss", "Dismiss"));
        AiProfileTestButton.Content = AiProfileText("AiProfileTest", "Test");
        AiProfileRefreshModelsButton.Content = AiProfileText("AiProfileRefreshModels", "Refresh models");
        AiProfileCancelActionButton.Content = AiProfileText("AiProfileCancelAction", "Cancel");
        AiProfileEmptyStateText.Text = AiProfileText("AiProfileEmptyState", "Select a profile or add one to configure an AI service.");
        AiProfileEditorHintText.Text = AiProfileText("AiProfileSaveHint", "Changes take effect when you save settings.");
        foreach (var draft in _aiProfileDrafts) draft.NotifyLocalizationChanged();
        if (_pendingAiProfileDraft is not null) RenderAiProfileEditor(_pendingAiProfileDraft);
        else if (_selectedAiProfileDraft is not null) RenderAiProfileEditor(_selectedAiProfileDraft);
    }

    private static string AiProfileFieldText(AiProviderFieldDefinition field)
    {
        var key = field.Id switch
        {
            "apiKey" => "ApiKey",
            "token" => "Token",
            "endpoint" => "Endpoint",
            "model" => "Model",
            "temperature" => "Temperature",
            "apiFormat" => "ApiFormat",
            "promptStyle" => "PromptStyle",
            "customPrompt" => "CustomPrompt",
            "signedInViaSso" => "SignedInViaSso",
            "executablePath" => "ExecutablePath",
            "reasoningEffort" => "ReasoningEffort",
            _ => field.Id
        };
        return AiProfileText($"AiProfileField{key}", field.Id);
    }

    private AiProfileDraft CreateAiProfileDraft(AiServiceProfile profile, AiProviderDefinition provider)
    {
        var draft = new AiProfileDraft(
            profile.ProfileId,
            profile.ProfileId,
            profile.ServiceId,
            provider,
            profile.Name,
            profile.IsEnabled,
            new Dictionary<string, string>(profile.Configuration, StringComparer.Ordinal),
            isNew: false,
            CreateAiProviderIcon(provider),
            profile.IsAutoConnected);
        draft.AgentCliRiskAcknowledged = provider.RequiresAgentCliAcknowledgment && profile.IsEnabled;
        return draft;
    }

    private AiProfileDraft CreateNewAiProfileDraft(AiProviderDefinition provider)
    {
        var baseName = provider.DisplayName;
        var name = baseName;
        var suffix = 2;
        while (_aiProfileDrafts.Any(draft => draft.ProviderType == provider.Id
            && string.Equals(draft.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            name = $"{baseName} {suffix++}";
        }

        return new AiProfileDraft(
            $"draft:{Guid.NewGuid():N}",
            null,
            null,
            provider,
            name,
            isEnabled: provider.NewProfilesEnabledByDefault,
            provider.Fields.Where(field => !field.IsSecret)
                .ToDictionary(field => field.Id, field => field.DefaultValue, StringComparer.Ordinal),
            isNew: true,
            CreateAiProviderIcon(provider));
    }

    private ImageSource CreateAiProviderIcon(AiProviderDefinition provider)
    {
        var iconName = provider.Id switch
        {
            "openai" => "OpenAI",
            "ollama" => "Ollama",
            "deepseek" => "DeepSeek",
            "groq" => "Groq",
            "zhipu" => "Zhipu",
            "kimi" => "Kimi",
            "github" => ServiceIconAssetResolver.GitHubOnLightIconName,
            "copilot" => ServiceIconAssetResolver.GitHubOnLightIconName,
            "custom-openai" => "CustomOpenAI",
            "magpie" => "Magpie",
            "openrouter" => "OpenRouter",
            "orcarouter" => "OrcaRouter",
            "gemini" => "Gemini",
            "doubao" => "Doubao",
            "claude-code" => "claude-code",
            "codex" => "codex",
            _ => provider.Id
        };
        return new BitmapImage(ServiceIconAssetResolver.GetIconUri(iconName, ActualTheme));
    }

    private void RefreshAiProfileListLabels()
    {
        var groups = _aiProfileDrafts.GroupBy(
            draft => $"{draft.ProviderType}\0{draft.Name.Trim()}",
            StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var duplicateCount = group.Count();
            var index = 1;
            foreach (var draft in group)
            {
                draft.DisplayLabel = duplicateCount > 1 ? $"{draft.Name} ({index++})" : draft.Name;
            }
        }
    }

    private void ResetAiProfileDrafts()
    {
        var pendingDraft = _pendingAiProfileDraft;
        _isBuildingAiProfileEditor = true;
        try
        {
            _deletedAiProfileIds.Clear();
            _aiProfileDrafts.Clear();
            foreach (var profile in _settings.AiServiceProfiles)
            {
                if (AiProviderCatalog.TryGet(profile.ProviderType, out var provider))
                {
                    _aiProfileDrafts.Add(CreateAiProfileDraft(profile, provider));
                }
            }
            RefreshAiProfileListLabels();
            AiProfileListView.SelectedItem = null;
            _pendingAiProfileDraft = pendingDraft;
            _selectedAiProfileDraft = pendingDraft;
            RenderAiProfileEditor(_selectedAiProfileDraft);
        }
        finally
        {
            _isBuildingAiProfileEditor = false;
        }
    }

    private void OnAddAiProfileClick(object sender, RoutedEventArgs e)
    {
        if (_pendingAiProfileDraft is not { } draft) return;
        _pendingAiProfileDraft = null;
        _aiProfileDrafts.Add(draft);
        RefreshAiProfileListLabels();
        AiProfileListView.SelectedItem = draft;
        _selectedAiProfileDraft = draft;
        RenderAiProfileEditor(draft);
        MarkAiProfileEditorChanged();
    }

    private void OnDismissPendingAiProfileClick(object sender, RoutedEventArgs e)
    {
        CancelAiProfileOrcaRouterSignIn();
        CancelAiProfileAction();
        _pendingAiProfileDraft = null;
        _selectedAiProfileDraft = null;
        AiProfileListView.SelectedItem = null;
        AiProfileProviderComboBox.SelectedItem = null;
        RenderAiProfileEditor(null);
    }

    private void OnAiProfileProviderSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_aiProfileEditorInitialized) return;
        CancelAiProfileOrcaRouterSignIn();
        CancelAiProfileAction();
        _pendingAiProfileDraft = null;
        _selectedAiProfileDraft = null;
        AiProfileListView.SelectedItem = null;
        if (AiProfileProviderComboBox.SelectedItem is ComboBoxItem { Tag: string providerId }
            && AiProviderCatalog.TryGet(providerId, out var provider))
        {
            _pendingAiProfileDraft = CreateNewAiProfileDraft(provider);
            _selectedAiProfileDraft = _pendingAiProfileDraft;
            RenderAiProfileEditor(_pendingAiProfileDraft);
        }
        else
        {
            RenderAiProfileEditor(null);
        }
        UpdateMagpieConnectVisibility();
    }

    private void UpdateMagpieConnectVisibility()
    {
        var isMagpieSelected = _selectedAiProfileDraft?.ProviderType == "magpie";
        if (AiProfileConnectMagpieButton is not null)
            AiProfileConnectMagpieButton.Visibility = isMagpieSelected ? Visibility.Visible : Visibility.Collapsed;
        if (AiProfileCancelMagpieButton is not null
            && _magpieDiscoveryCts is null)
            AiProfileCancelMagpieButton.Visibility = Visibility.Collapsed;
    }

    private async void OnConnectMagpieClick(object sender, RoutedEventArgs e)
    {
        if (_magpieDiscoveryCts is not null) return;

        // A remote gateway cannot be discovered without a key, so say so in place instead of firing a request
        // that is guaranteed to be rejected.
        var preselected = _selectedAiProfileDraft;
        if (preselected?.ProviderType == "magpie"
            && string.Equals(preselected.Configuration.GetValueOrDefault("allowRemote"), "true", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(GetPendingMagpieApiKey(preselected)))
        {
            if (_magpieRemoteKeyErrorText is not null)
                _magpieRemoteKeyErrorText.Visibility = Visibility.Visible;
            AiProfileActionStatusText.Text =
                AiProfileText("AiProfileMagpieRemoteKeyRequired", "A remote gateway needs an API key before it can be connected.");
            return;
        }

        UpdateAiProfileListLabelsAndDirtyState();
        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _magpieDiscoveryCts = source;
        AiProfileConnectMagpieButton.IsEnabled = false;
        AiProfileConnectMagpieButton.Content = AiProfileText("AiProfileMagpieConnecting", "Connecting…");
        AiProfileCancelMagpieButton.Visibility = Visibility.Visible;
        try
        {
            using var handle = TranslationManagerService.Instance.AcquireHandle();
            var httpClient = handle.Manager.SharedHttpClient;
            var targetDraft = _selectedAiProfileDraft?.ProviderType == "magpie"
                ? _selectedAiProfileDraft
                : null;
            if (targetDraft is null) return;
            var priorConfiguration = targetDraft.Configuration;
            var priorEndpoint = priorConfiguration?.GetValueOrDefault("endpoint");
            var allowRemote = string.Equals(priorConfiguration?.GetValueOrDefault("allowRemote"), "true", StringComparison.OrdinalIgnoreCase);
            // Local mode keeps a loopback endpoint the user configured (so a custom local port survives), but a
            // remote address left over from a previous setup must not make "this computer" fail: that case uses
            // the default local gateway for this attempt only.
            var savedBaseAddress = GetMagpieBaseAddress(priorEndpoint);
            var savedIsLocal = savedBaseAddress is not null && MagpieGatewayDiscoveryService.IsLoopbackAddress(savedBaseAddress);
            var baseAddress = allowRemote
                ? savedBaseAddress ?? MagpieGatewayDiscoveryService.DefaultBaseAddress
                : savedIsLocal ? savedBaseAddress! : MagpieGatewayDiscoveryService.DefaultBaseAddress;
            string? remoteKey = targetDraft.ClearedSecretFields.Contains("apiKey")
                    ? null
                    : targetDraft.SecretEdits.GetValueOrDefault("apiKey")
                        ?? (targetDraft.ProfileId is null ? null : _settings.GetAiServiceProfileSecret(targetDraft.ProfileId, "apiKey"));
            var result = await MagpieGatewayDiscoveryService.DiscoverAsync(
                httpClient, baseAddress, remoteKey, allowRemote, source.Token);

            if (!result.IsSuccess && result.Status is not (MagpieDiscoveryStatus.Cancelled or MagpieDiscoveryStatus.NoModels))
            {
                var overrideOptions = await ShowMagpieManualOverrideAsync(source.Token, baseAddress, allowRemote);
                if (overrideOptions is null)
                {
                    result = new(MagpieDiscoveryStatus.Cancelled);
                }
                else
                {
                    baseAddress = overrideOptions.BaseAddress;
                    remoteKey = overrideOptions.ApiKey;
                    result = await MagpieGatewayDiscoveryService.DiscoverAsync(
                        httpClient, baseAddress, remoteKey, overrideOptions.AllowRemote, source.Token);
                }
            }

            if (source.IsCancellationRequested || !ReferenceEquals(_magpieDiscoveryCts, source)) return;
            if (!result.IsSuccess)
            {
                if (result.Status != MagpieDiscoveryStatus.Cancelled)
                {
                    await ShowMagpieInfoAsync(GetMagpieDiscoveryMessage(result));
                }
                return;
            }

            var previouslyConfiguredModel = targetDraft.Configuration.GetValueOrDefault("model");
            var hasPreviouslyConfiguredModel = !string.IsNullOrWhiteSpace(previouslyConfiguredModel);
            var existingModel = hasPreviouslyConfiguredModel
                ? result.Models!.FirstOrDefault(model => string.Equals(model.Id, previouslyConfiguredModel, StringComparison.Ordinal))?.Id
                : null;
            // No second picker: connecting fills the same model dropdown that refresh fills and leaves the choice
            // there. A previously configured model is kept when the gateway still offers it.
            if (source.IsCancellationRequested || !ReferenceEquals(_magpieDiscoveryCts, source)) return;

            if (!AiProviderCatalog.TryGet("magpie", out _)) return;
            var draft = targetDraft;

            // Persist the address only when it belongs to this mode: a temporary default used because the stored
            // value pointed at a remote gateway must not overwrite the user's remote setup.
            if (allowRemote || savedIsLocal)
            {
                draft.Configuration["endpoint"] = new Uri(result.BaseAddress!, "v1/chat/completions").AbsoluteUri;
            }
            draft.Configuration["allowRemote"] = MagpieGatewayDiscoveryService.IsLoopbackAddress(baseAddress) ? "false" : "true";
            if (!string.IsNullOrWhiteSpace(existingModel)) draft.Configuration["model"] = existingModel;
            else draft.Configuration.Remove("model");
            draft.SecretEdits["apiKey"] = MagpieGatewayDiscoveryService.ApiKeyForProfile(baseAddress, remoteKey);
            draft.ClearedSecretFields.Remove("apiKey");
            RefreshAiProfileListLabels();
            AiProfileListView.SelectedItem = draft;
            if (ReferenceEquals(_selectedAiProfileDraft, draft))
            {
                if (_aiProfileFieldControls.TryGetValue("endpoint", out var endpointControl) && endpointControl is TextBox endpointBox)
                    endpointBox.Text = draft.Configuration["endpoint"];
                if (_aiProfileFieldControls.TryGetValue("model", out var modelControl) && modelControl is ComboBox modelCombo)
                {
                    // Fill the dropdown with what the gateway offers; the previous model stays selected/visible
                    // when it is still listed, otherwise the field is simply left for the user to choose from.
                    ReplaceEditableComboOptions(modelCombo, result.Models!, existingModel ?? string.Empty);
                }
                if (_aiProfileFieldControls.TryGetValue("allowRemote", out var remoteControl) && remoteControl is ToggleSwitch remoteToggle)
                    remoteToggle.IsOn = draft.Configuration["allowRemote"] == "true";
                MarkAiProfileEditorChanged();
            }
            AiProfileActionStatusText.Text = string.IsNullOrWhiteSpace(draft.Configuration.GetValueOrDefault("model"))
                ? AiProfileText("AiProfileMagpieModelRequired", "Choose a model to finish connecting Magpie.")
                : AiProfileText("AiProfileMagpieSaveHint", "Magpie is ready. Save settings to apply this connection.");
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_magpieDiscoveryCts, source))
                AiProfileActionStatusText.Text = AiProfileText("Cancelled", "Canceled.");
        }
        catch (Exception ex)
        {
            if (!source.IsCancellationRequested) await ShowMagpieInfoAsync(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_magpieDiscoveryCts, source))
            {
                _magpieDiscoveryCts = null;
                AiProfileConnectMagpieButton.IsEnabled = true;
                AiProfileConnectMagpieButton.Content = AiProfileText("AiProfileConnectMagpie", "Connect Magpie");
                AiProfileCancelMagpieButton.Visibility = Visibility.Collapsed;
            }
            source.Dispose();
        }
    }

    private static string? GetMagpieBaseAddress(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return new UriBuilder(uri) { Path = "/", Query = "", Fragment = "", UserName = "", Password = "" }.Uri.AbsoluteUri.TrimEnd('/');
    }

    private sealed record MagpieManualOverride(string BaseAddress, string ApiKey, bool AllowRemote);

    private async Task<MagpieManualOverride?> ShowMagpieManualOverrideAsync(
        CancellationToken cancellationToken,
        string initialAddress,
        bool initialAllowRemote)
    {
        var addressBox = new TextBox
        {
            Header = AiProfileText("AiProfileMagpieAddress", "Gateway address"),
            Text = initialAddress
        };
        AutomationProperties.SetName(addressBox, "Magpie gateway address");
        var allowRemoteBox = new CheckBox
        {
            Content = AiProfileText("AiProfileMagpieAllowRemote", "Allow remote gateway (HTTPS only)"),
            IsChecked = initialAllowRemote
        };
        AutomationProperties.SetName(allowRemoteBox, "Allow remote Magpie gateway");
        var apiKeyBox = new PasswordBox
        {
            Header = AiProfileText("AiProfileMagpieRemoteKey", "Remote gateway key")
        };
        AutomationProperties.SetName(apiKeyBox, "Remote Magpie gateway key");
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = AiProfileText("AiProfileMagpieNotFound", "Magpie was not found at the local address. Enter another gateway address if needed."),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(addressBox);
        content.Children.Add(allowRemoteBox);
        content.Children.Add(apiKeyBox);
        var dialog = new ContentDialog
        {
            Title = AiProfileText("AiProfileConnectMagpie", "Connect Magpie"),
            Content = content,
            PrimaryButtonText = AiProfileText("OK", "Connect"),
            CloseButtonText = AiProfileText("Cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        using var registration = cancellationToken.Register(() =>
            DispatcherQueue.TryEnqueue(() => { try { dialog.Hide(); } catch (COMException) { } }));
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || cancellationToken.IsCancellationRequested)
            return null;
        return new(addressBox.Text?.Trim() ?? "", apiKeyBox.Password, allowRemoteBox.IsChecked == true);
    }

    private async Task ShowMagpieInfoAsync(string message)
    {
        var dialog = new ContentDialog
        {
            Title = AiProfileText("ConnectMagpieTitle", "Magpie connection"),
            Content = message,
            CloseButtonText = AiProfileText("OK", "OK"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        await ShowDialogAsync(dialog);
    }

    private string GetMagpieDiscoveryMessage(MagpieDiscoveryResult result) => result.Status switch
    {
        MagpieDiscoveryStatus.NotReachable => AiProfileText("AiProfileMagpieNotRunning", "Magpie could not be reached. Start Magpie or enter another gateway address."),
        MagpieDiscoveryStatus.WrongServer => AiProfileText("AiProfileMagpieWrongServer", "The address responded, but it is not a Magpie gateway."),
        MagpieDiscoveryStatus.Unauthorized => AiProfileText("AiProfileMagpieUnauthorized", "The gateway rejected the key. Check the authorized gateway key."),
        MagpieDiscoveryStatus.NoModels => AiProfileText("AiProfileMagpieNoModels", "Magpie returned no available models."),
        MagpieDiscoveryStatus.Timeout => AiProfileText("AiProfileMagpieTimeout", "Magpie discovery timed out."),
        MagpieDiscoveryStatus.InvalidAddress => result.Detail ?? AiProfileText("AiProfileMagpieInvalidAddress", "Check the gateway address and remote access options."),
        MagpieDiscoveryStatus.RequestFailed => result.Detail ?? AiProfileText("AiProfileMagpieFailed", "Magpie discovery failed."),
        _ => AiProfileText("AiProfileMagpieFailed", "Magpie discovery failed.")
    };

    private void OnCancelMagpieDiscoveryClick(object sender, RoutedEventArgs e)
    {
        try { _magpieDiscoveryCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnAiProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBuildingAiProfileEditor) return;
        CancelAiProfileOrcaRouterSignIn();
        _pendingAiProfileDraft = null;
        CancelAiProfileAction();
        _selectedAiProfileDraft = AiProfileListView.SelectedItem as AiProfileDraft;
        RenderAiProfileEditor(_selectedAiProfileDraft);
    }

    private void RenderAiProfileEditor(AiProfileDraft? draft)
    {
        _isBuildingAiProfileEditor = true;
        CancelCopilotOperation();
        _copilotProfileSignInButton = null;
        _copilotProfileSignOutButton = null;
        _copilotProfileStatusText = null;
        _copilotProfileDeviceCodePanel = null;
        _copilotProfileDeviceCodeText = null;
        _copilotProfileModelCombo = null;
        try
        {
            SetAiProfileEditorCard(draft);
            _aiProfileFieldControls.Clear();
            _aiProfileCustomPromptRow = null;
            AiProfileFieldsPanel.Children.Clear();
            AiProfileProviderUnavailableText.Visibility = Visibility.Collapsed;
            var isPending = draft is not null && ReferenceEquals(draft, _pendingAiProfileDraft);
            if (draft is null || !AiProviderCatalog.IsAvailable(draft.ProviderType))
            {
                if (draft is null)
                {
                    AiProfileEditorPanel.Visibility = Visibility.Collapsed;
                    AiProfileEmptyStateText.Visibility = _aiProfileDrafts.Count == 0
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                    AiProfileActionStatusText.Text = string.Empty;
                    return;
                }

                AiProfileEmptyStateText.Visibility = Visibility.Collapsed;
                AiProfileEditorPanel.Visibility = Visibility.Visible;
                AiProfileNameBox.Text = draft.Name;
                AiProfileEnabledToggle.IsOn = draft.IsEnabled;
                AiProfileDeleteButton.Visibility = isPending ? Visibility.Collapsed : Visibility.Visible;
                AiProfileCommitPendingButton.Visibility = isPending ? Visibility.Visible : Visibility.Collapsed;
                AiProfileCommitHintText.Visibility = isPending ? Visibility.Visible : Visibility.Collapsed;
                AiProfileTestButton.IsEnabled = false;
                AiProfileRefreshModelsButton.IsEnabled = false;
                AiProfileRefreshModelsButton.Visibility = Visibility.Collapsed;
                UpdateMagpieConnectVisibility();
                AiProfileActionProgressRing.IsActive = false;
                AiProfileActionProgressRing.Visibility = Visibility.Collapsed;
                AiProfileCancelActionButton.Visibility = Visibility.Collapsed;
                AiProfileActionStatusText.Text = string.Empty;

                AiProfileProviderUnavailableText.Text = AiProfileText(
                    "AiProfileProviderUnavailable",
                    "This provider is unavailable in this release. The saved profile is kept, but its fields cannot be edited or tested.");
                AiProfileProviderUnavailableText.Visibility = Visibility.Visible;
                return;
            }

            AiProfileEmptyStateText.Visibility = Visibility.Collapsed;
            AiProfileEditorPanel.Visibility = Visibility.Visible;
            AiProfileNameBox.Text = draft.Name;
            AiProfileEnabledToggle.IsOn = draft.IsEnabled;
            AiProfileProviderUnavailableText.Visibility = Visibility.Collapsed;
            AiProfileDeleteButton.Visibility = isPending ? Visibility.Collapsed : Visibility.Visible;
            AiProfileCommitPendingButton.Visibility = isPending ? Visibility.Visible : Visibility.Collapsed;
            AiProfileCommitHintText.Visibility = isPending ? Visibility.Visible : Visibility.Collapsed;
            AiProfileTestButton.IsEnabled = !isPending;
            AiProfileRefreshModelsButton.IsEnabled = true;
            // One entry per provider: Magpie lists its models through the connect action, so showing a second
            // "Refresh models" button next to it would reintroduce the duplicate entry the issue reports.
            AiProfileRefreshModelsButton.Visibility =
                draft.Provider.SupportsModelListing && !string.Equals(draft.ProviderType, "magpie", StringComparison.Ordinal)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            UpdateMagpieConnectVisibility();
            AiProfileActionProgressRing.IsActive = false;
            AiProfileActionProgressRing.Visibility = Visibility.Collapsed;
            AiProfileCancelActionButton.Visibility = Visibility.Collapsed;
            AiProfileActionStatusText.Text = string.Empty;

            foreach (var field in draft.Provider.Fields)
            {
                // Magpie's scope selector owns "allowRemote"; generating the legacy toggle as well would show two
                // controls for one setting (and the old one stayed visible because it is nested deeper than the row).
                if (string.Equals(draft.ProviderType, "magpie", StringComparison.Ordinal)
                    && (string.Equals(field.Id, "allowRemote", StringComparison.Ordinal)
                        || string.Equals(field.Id, "localEndpoint", StringComparison.Ordinal)
                        || string.Equals(field.Id, "remoteEndpoint", StringComparison.Ordinal)))
                {
                    continue;
                }

                BuildAiProfileField(draft, field);
            }

            // Magpie connectivity is an explicit either/or instead of a lone "allow remote" toggle that the user
            // had to interpret: local gateways need no key, remote ones must ask for it up front.
            if (string.Equals(draft.ProviderType, "magpie", StringComparison.Ordinal))
            {
                InsertMagpieScopeSelector(draft);
            }

            // Copilot has no API key: the account is authorized through GitHub device code. The editor needs
            // a visible sign-in button and, once signed in, the account's real model list (issue #48).
            if (string.Equals(draft.ProviderType, "copilot", StringComparison.Ordinal))
            {
                InsertCopilotSignInSection(draft);
            }
        }
        finally
        {
            _isBuildingAiProfileEditor = false;
        }
    }

    private void SetAiProfileEditorCard(AiProfileDraft? draft)
    {
        DetachAiProfileEditorFromHost();

        foreach (var (card, _, expandCollapseIcon) in _aiProfileCards.Values)
        {
            card.BorderThickness = new Thickness(1);
            expandCollapseIcon.Glyph = "\uE70D";
        }

        AiProfilePendingCard.Visibility = Visibility.Collapsed;

        if (draft is null || !_aiProfileCards.TryGetValue(draft.DraftKey, out var parts))
        {
            if (draft is not null && ReferenceEquals(draft, _pendingAiProfileDraft))
            {
                if (AiProfileEditorParking.Children.Contains(AiProfileEditorScrollViewer))
                    AiProfileEditorParking.Children.Remove(AiProfileEditorScrollViewer);
                AiProfilePendingTitle.Text = draft.ProviderDisplayName;
                AiProfilePendingIcon.Source = draft.IconSource;
                AiProfilePendingCard.Visibility = Visibility.Visible;
                AiProfilePendingEditorHost.Content = AiProfileEditorScrollViewer;
                AiProfilePendingEditorHost.Visibility = Visibility.Visible;
                AiProfileEditorParking.Visibility = Visibility.Collapsed;
                return;
            }

            if (!AiProfileEditorParking.Children.Contains(AiProfileEditorScrollViewer))
                AiProfileEditorParking.Children.Add(AiProfileEditorScrollViewer);
            AiProfileEditorParking.Visibility = Visibility.Collapsed;
            return;
        }

        if (AiProfileEditorParking.Children.Contains(AiProfileEditorScrollViewer))
            AiProfileEditorParking.Children.Remove(AiProfileEditorScrollViewer);
        parts.Card.BorderThickness = new Thickness(2);
        parts.ExpandCollapseIcon.Glyph = "\uE70E";
        parts.EditorHost.Content = AiProfileEditorScrollViewer;
        parts.EditorHost.Visibility = Visibility.Visible;
        _aiProfileEditorHost = parts.EditorHost;
        AiProfileEditorParking.Visibility = Visibility.Collapsed;
    }

    private void DetachAiProfileEditorFromHost()
    {
        if (_aiProfileEditorHost is not null)
        {
            _aiProfileEditorHost.Content = null;
            _aiProfileEditorHost.Visibility = Visibility.Collapsed;
            _aiProfileEditorHost = null;
        }

        if (ReferenceEquals(AiProfilePendingEditorHost.Content, AiProfileEditorScrollViewer))
        {
            AiProfilePendingEditorHost.Content = null;
            AiProfilePendingEditorHost.Visibility = Visibility.Collapsed;
            AiProfilePendingCard.Visibility = Visibility.Collapsed;
        }

        if (AiProfileEditorParking.Children.Contains(AiProfileEditorScrollViewer))
            AiProfileEditorParking.Children.Remove(AiProfileEditorScrollViewer);
    }

    private void BuildAiProfileField(AiProfileDraft draft, AiProviderFieldDefinition field)
    {
        draft.Configuration.TryGetValue(field.Id, out var configValue);
        var value = configValue ?? field.DefaultValue;
        var label = AiProfileFieldText(field);
        var row = new StackPanel { Spacing = 4 };

        if (field.IsSecret)
        {
            row.Children.Add(CreateAiProfileFieldLabel(draft, field, label));
            var controls = new Grid { ColumnSpacing = 8 };
            controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var password = new PasswordBox
            {
                PlaceholderText = draft.IsNew
                    ? label
                    : AiProfileText("AiProfileKeepSecretHint", "A saved secret is protected. Leave blank to keep it unchanged."),
                PasswordRevealMode = PasswordRevealMode.Hidden
            };
            password.PasswordChanged += (_, _) => OnAiProfileFieldChanged(field.Id, password);
            Grid.SetColumn(password, 0);
            controls.Children.Add(password);
            var revealButton = new Button
            {
                Content = new FontIcon { Glyph = "\uE890", FontSize = 14 },
                Tag = password,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Resources["SettingsInlineIconButtonStyle"]
            };
            revealButton.Click += OnPasswordRevealButtonClick;
            UpdatePasswordRevealButtonState(revealButton, LocalizationService.Instance);
            Grid.SetColumn(revealButton, 1);
            controls.Children.Add(revealButton);
            var clearButton = new Button
            {
                Content = AiProfileText("AiProfileClearSecret", "Clear"),
                Tag = field.Id,
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !draft.IsNew && !string.IsNullOrEmpty(_settings.GetAiServiceProfileSecret(draft.ProfileId!, field.Id))
            };
            clearButton.Click += OnClearAiProfileSecretClick;
            Grid.SetColumn(clearButton, 2);
            controls.Children.Add(clearButton);
            row.Children.Add(controls);
            row.Children.Add(new TextBlock
            {
                Text = AiProfileText("AiProfileKeepSecretHint", "A saved secret is protected. Leave blank to keep it unchanged."),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap
            });
            _aiProfileFieldControls[field.Id] = password;
        }
        else if (field.Id is "apiFormat" or "promptStyle" or "reasoningEffort"
            || field.Id == "model" && (field.Options is { Count: > 0 } || draft.Provider.SupportsModelListing))
        {
            var combo = new ComboBox
            {
                Header = draft.ProviderType == "magpie" && field.Id == "model" ? null : label,
                MinWidth = 230,
                HorizontalAlignment = HorizontalAlignment.Left,
                IsEditable = field.Id == "model"
            };
            if (draft.ProviderType == "magpie" && field.Id == "model")
                row.Children.Add(CreateAiProfileFieldLabel(draft, field, label));
            if (draft.ProviderType == "magpie" && field.Id == "model")
                ToolTipService.SetToolTip(combo, AiProfileText(
                    "AiProfileMagpieModelHelp",
                    "Connect Magpie or Refresh models to load its /v1/models list. Choose a model and save settings."));
            var options = field.Id == "model" && field.Options is { Count: > 0 }
                ? field.Options.ToArray()
                : field.Id switch
            {
                "apiFormat" => new[] { "Auto", "ChatCompletions", "Responses" },
                "promptStyle" => new[] { "Standard", "Concise", "Custom" },
                "reasoningEffort" => new[] { "none", "minimal", "low", "medium", "high", "xhigh" },
                _ => [value]
            };
            foreach (var option in options.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                combo.Items.Add(new ComboBoxItem
                {
                    Content = GetAiProfileOptionDisplayText(field.Id, option),
                    Tag = option
                });
            }
            if (field.Id == "model")
                SetEditableComboValue(combo, value);
            else
                SelectComboByTag(combo, value);
            combo.SelectionChanged += (_, _) => OnAiProfileFieldChanged(field.Id, combo);
            if (field.Id == "model")
                combo.LostFocus += (_, _) => OnAiProfileFieldChanged(field.Id, combo);
            _aiProfileFieldControls[field.Id] = combo;
            row.Children.Add(combo);
        }
        else if (field.Id == "signedInViaSso" && draft.ProviderType == "orcarouter")
        {
            var signInButton = new Button
            {
                Content = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                    ? AiProfileText("DisconnectOrcaRouter", "Disconnect OrcaRouter")
                    : AiProfileText("SignInWithOrcaRouter", "Sign in with OrcaRouter"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Tag = draft
            };
            signInButton.Click += OnSignInAiProfileOrcaRouterClick;
            _aiProfileFieldControls[field.Id] = signInButton;
            row.Children.Add(signInButton);
            var ssoStatus = new TextBlock
            {
                Text = AiProfileText("OrcaRouterSignInSucceeded", "Connected through OrcaRouter sign-in."),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Visibility = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible
                    : Visibility.Collapsed
            };
            row.Children.Add(ssoStatus);
        }
        else if (field.Id == "signedInViaSso")
        {
            // This metadata flag is controlled by the provider's sign-in action rather than a
            // user-editable boolean switch.
            return;
        }
        else if (field.Id is "signedInViaSso" or "allowRemote")
        {
            var toggle = new ToggleSwitch
            {
                Header = label,
                IsOn = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            };
            toggle.Toggled += (_, _) => OnAiProfileFieldChanged(field.Id, toggle);
            _aiProfileFieldControls[field.Id] = toggle;
            row.Children.Add(toggle);
        }
        else
        {
            var textBox = new TextBox
            {
                Header = label,
                Text = value,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                TextWrapping = field.Id == "customPrompt" ? TextWrapping.Wrap : TextWrapping.NoWrap,
                AcceptsReturn = field.Id == "customPrompt",
                MinHeight = field.Id == "customPrompt" ? 110 : 0,
                PlaceholderText = field.Id == "executablePath" ? "Automatic discovery" : string.Empty
            };
            textBox.TextChanged += (_, _) => OnAiProfileFieldChanged(field.Id, textBox);
            _aiProfileFieldControls[field.Id] = textBox;
            if (field.Id == "executablePath" && draft.ProviderType == "claude-code")
            {
                var pathGrid = new Grid { ColumnSpacing = 8 };
                pathGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pathGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(textBox, 0);
                pathGrid.Children.Add(textBox);
                var browseButton = new Button
                {
                    Content = AiProfileText("Browse", "Browse"),
                    Tag = textBox,
                    VerticalAlignment = VerticalAlignment.Bottom
                };
                browseButton.Click += OnBrowseAiProfileExecutableClick;
                Grid.SetColumn(browseButton, 1);
                pathGrid.Children.Add(browseButton);
                row.Children.Add(pathGrid);
            }
            else
            {
                row.Children.Add(textBox);
            }
        }

        if (field.Id == "customPrompt")
        {
            _aiProfileCustomPromptRow = row;
            row.Visibility = string.Equals(
                draft.Configuration.GetValueOrDefault("promptStyle", "Standard"),
                "Custom",
                StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        AiProfileFieldsPanel.Children.Add(row);
    }

    /// <summary>
    /// Adds the explicit "this computer / remote gateway" choice to a Magpie profile and keeps the endpoint and
    /// key fields in step with it. The selection is stored in the existing <c>allowRemote</c> configuration key,
    /// so no settings schema change is needed.
    /// </summary>
    private void InsertMagpieScopeSelector(AiProfileDraft draft)
    {
        if (AiProfileFieldsPanel is null) return;

        var isRemote = string.Equals(
            draft.Configuration.GetValueOrDefault("allowRemote"), "true", StringComparison.OrdinalIgnoreCase);

        var row = new StackPanel { Spacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = AiProfileText("AiProfileMagpieScope", "Magpie gateway"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        });

        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        AutomationProperties.SetAutomationId(options, "AiProfileMagpieScopeSelector");

        var localOption = new RadioButton
        {
            Content = AiProfileText("AiProfileMagpieScopeLocalLabel", "This computer"),
            GroupName = $"magpieScope-{draft.DraftKey}",
            IsChecked = !isRemote
        };
        AutomationProperties.SetAutomationId(localOption, "AiProfileMagpieScopeLocal");

        var remoteOption = new RadioButton
        {
            Content = AiProfileText("AiProfileMagpieScopeRemoteLabel", "Remote gateway"),
            GroupName = $"magpieScope-{draft.DraftKey}",
            IsChecked = isRemote
        };
        AutomationProperties.SetAutomationId(remoteOption, "AiProfileMagpieScopeRemote");

        var keyError = new TextBlock
        {
            Text = AiProfileText("AiProfileMagpieRemoteKeyRequired", "A remote gateway needs an API key before it can be connected."),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(keyError, "AiProfileMagpieRemoteKeyError");
        _magpieRemoteKeyErrorText = keyError;
        if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var criticalBrush)
            && criticalBrush is Brush brush)
        {
            keyError.Foreground = brush;
        }

        options.Children.Add(localOption);
        options.Children.Add(remoteOption);
        row.Children.Add(options);
        row.Children.Add(keyError);

        // The toggle it replaces would say the same thing twice.
        if (_aiProfileFieldControls.TryGetValue("allowRemote", out var remoteToggleControl)
            && FindAiProfileFieldRow(remoteToggleControl) is { } toggleRow)
        {
            toggleRow.Visibility = Visibility.Collapsed;
        }

        // The endpoint and key controls are the generated fields; give them stable automation ids so the
        // behaviour tests can drive them without depending on layout order.
        if (_aiProfileFieldControls.TryGetValue("endpoint", out var endpointField))
            AutomationProperties.SetAutomationId(endpointField, "AiProfileMagpieRemoteEndpoint");
        if (_aiProfileFieldControls.TryGetValue("apiKey", out var apiKeyField))
            AutomationProperties.SetAutomationId(apiKeyField, "AiProfileMagpieRemoteKey");

        void ApplyScope(bool remote, bool markChanged)
        {
            // Switching scope invalidates a discovery that is still running for the previous scope, otherwise its
            // result would be written back against the new choice.
            try { _magpieDiscoveryCts?.Cancel(); } catch (ObjectDisposedException) { }

            // The active endpoint always describes the current mode, so saving and translation validation see a
            // usable address. The remote address is kept in its own key and restored when the user goes back.
            var currentEndpoint = draft.Configuration.GetValueOrDefault("endpoint");
            var currentBase = GetMagpieBaseAddress(currentEndpoint);
            var currentIsLocal = currentBase is null || MagpieGatewayDiscoveryService.IsLoopbackAddress(currentBase);
            var localEndpoint = MagpieGatewayDiscoveryService.DefaultBaseAddress.TrimEnd('/') + "/v1/chat/completions";

            if (currentIsLocal && string.IsNullOrWhiteSpace(draft.Configuration.GetValueOrDefault("localEndpoint")))
            {
                // Seed the remembered local address from the old configuration once.
                draft.Configuration["localEndpoint"] = currentEndpoint ?? localEndpoint;
            }

            if (remote)
            {
                if (currentIsLocal) draft.Configuration["localEndpoint"] = currentEndpoint!;
                var savedRemote = draft.Configuration.GetValueOrDefault("remoteEndpoint");
                if (!currentIsLocal)
                {
                    draft.Configuration["remoteEndpoint"] = currentEndpoint!;
                }
                else if (!string.IsNullOrWhiteSpace(savedRemote))
                {
                    draft.Configuration["endpoint"] = savedRemote!;
                }
            }
            else
            {
                if (!currentIsLocal) draft.Configuration["remoteEndpoint"] = currentEndpoint!;
                var savedLocal = draft.Configuration.GetValueOrDefault("localEndpoint");
                draft.Configuration["endpoint"] = string.IsNullOrWhiteSpace(savedLocal) ? localEndpoint : savedLocal!;
            }

            draft.Configuration["allowRemote"] = remote ? "true" : "false";

            foreach (var fieldId in new[] { "endpoint", "apiKey" })
            {
                if (_aiProfileFieldControls.TryGetValue(fieldId, out var control)
                    && FindAiProfileFieldRow(control) is { } fieldRow)
                {
                    fieldRow.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
                }
            }

            // Only mirror the endpoint into the control while it is visible. Writing it while hidden raises
            // TextChanged with the stale text, which would write the old remote address back into the draft.
            if (remote
                && _aiProfileFieldControls.TryGetValue("endpoint", out var endpointControl)
                && endpointControl is TextBox endpointTextBox
                && draft.Configuration.TryGetValue("endpoint", out var activeEndpoint))
            {
                endpointTextBox.Text = activeEndpoint;
            }

            keyError.Visibility = Visibility.Collapsed;
            if (markChanged) MarkAiProfileEditorChanged();
        }

        localOption.Checked += (_, _) => ApplyScope(false, markChanged: true);
        remoteOption.Checked += (_, _) => ApplyScope(true, markChanged: true);

        if (!isRemote) ApplyScope(false, markChanged: false);

        AiProfileFieldsPanel.Children.Insert(0, row);
    }

    /// <summary>
    /// The API key that would be used if the profile were saved now: a pending edit, else the stored secret.
    /// Mirrors what the connect flow reads so the pre-check and the actual request agree.
    /// </summary>
    private string? GetPendingMagpieApiKey(AiProfileDraft draft)
        => draft.ClearedSecretFields.Contains("apiKey")
            ? null
            : draft.SecretEdits.GetValueOrDefault("apiKey")
                ?? (draft.ProfileId is null ? null : _settings.GetAiServiceProfileSecret(draft.ProfileId, "apiKey"));

    /// <summary>
    /// Adds the GitHub sign-in row to a Copilot profile. Copilot has no API key, so the account is
    /// authorized with a device code; after that the worker's model list fills the model dropdown (issue #48).
    /// </summary>
    private void InsertCopilotSignInSection(AiProfileDraft draft)
    {
        if (AiProfileFieldsPanel is null) return;

        var row = new StackPanel { Spacing = 8 };

        var status = new TextBlock
        {
            Text = AiProfileText("CopilotStatusChecking", "Checking GitHub sign-in…"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
        AutomationProperties.SetAutomationId(status, "AiProfileCopilotStatus");

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var signIn = new Button
        {
            Content = AiProfileText("CopilotSignIn", "Sign in with GitHub"),
            Tag = draft,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(signIn, "AiProfileCopilotSignInButton");
        signIn.Click += OnCopilotProfileSignInClick;

        var signOut = new Button
        {
            Content = AiProfileText("CopilotSignOut", "Sign out"),
            Tag = draft,
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(signOut, "AiProfileCopilotSignOutButton");
        signOut.Click += OnCopilotProfileSignOutClick;

        // Prominent device-code panel: the GitHub verification page asks the user to type a short code, so it
        // must not be buried in 12pt status text. Hidden until a sign-in flow actually returns a code.
        var deviceCodeText = new TextBlock
        {
            FontSize = 22,
            FontFamily = new FontFamily("Consolas"),
            IsTextSelectionEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(deviceCodeText, "AiProfileCopilotDeviceCode");
        var copyCode = new Button
        {
            Content = AiProfileText("CopilotCopyCode", "Copy code"),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(copyCode, "AiProfileCopilotCopyCodeButton");
        copyCode.Click += (_, _) => CopyCopilotDeviceCode();
        var codeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        codeRow.Children.Add(deviceCodeText);
        codeRow.Children.Add(copyCode);
        var deviceCodePanel = new Border
        {
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(6),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock
                    {
                        Text = AiProfileText("CopilotDeviceCodeHint",
                            "Enter this code on the GitHub page that just opened:"),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    },
                    codeRow
                }
            }
        };
        AutomationProperties.SetAutomationId(deviceCodePanel, "AiProfileCopilotDeviceCodePanel");

        // The generic "Refresh models" action already lights up for Copilot now that the provider
        // advertises model listing; a second button here would duplicate it.
        buttons.Children.Add(signIn);
        buttons.Children.Add(signOut);
        row.Children.Add(status);
        row.Children.Add(deviceCodePanel);
        row.Children.Add(buttons);

        _copilotProfileSignInButton = signIn;
        _copilotProfileSignOutButton = signOut;
        _copilotProfileStatusText = status;
        _copilotProfileDeviceCodePanel = deviceCodePanel;
        _copilotProfileDeviceCodeText = deviceCodeText;
        _copilotProfileModelCombo =
            _aiProfileFieldControls.TryGetValue("model", out var modelControl) && modelControl is ComboBox modelCombo
                ? modelCombo
                : null;

        // Until the probe (or a sign-in) reports an authenticated account with a real model list, the model
        // dropdown must be inert: an unauthenticated user cannot pick a model, and a static default would look
        // like a usable catalog. Keep the saved value visible but disabled.
        ApplyCopilotAuthState(authenticated: false, hasModels: false);

        AiProfileFieldsPanel.Children.Insert(0, row);

        // Probe the existing keychain credential so an already-signed-in machine shows the real
        // model list without forcing another device-code round trip.
        _ = ProbeCopilotSignInAsync(draft);
    }

    private async Task ProbeCopilotSignInAsync(AiProfileDraft draft)
    {
        var source = BeginCopilotOperation();
        var epoch = _copilotAuthEpoch;
        try
        {
            await using var copilot = new Easydict.WinUI.Services.Workers.CopilotWorkerClient(_settings);
            var status = await copilot.LoginAsync(source.Token);
            if (!IsCurrentCopilotOperation(source, draft) || epoch != _copilotAuthEpoch) return;
            ApplyCopilotSignInResult(draft, status.Authenticated, status.Login, status.Models);
        }
        catch (OperationCanceledException)
        {
            // The editor was rebuilt or the page unloaded; a newer probe owns the status text.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Copilot] sign-in probe failed: {ex.Message}");
            if (IsCurrentCopilotOperation(source, draft) && epoch == _copilotAuthEpoch)
            {
                ApplyCopilotAuthState(authenticated: false, hasModels: false);
                SetCopilotProfileStatus(
                    AiProfileText("CopilotNotSignedIn", "Not signed in. Sign in with GitHub to load Copilot models."),
                    isSuccess: false);
            }
        }
        finally
        {
            EndCopilotOperation(source);
        }
    }

    private async void OnCopilotProfileSignInClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AiProfileDraft draft } button) return;
        if (!ReferenceEquals(_selectedAiProfileDraft, draft)) return;

        _copilotAuthEpoch++;
        var source = BeginCopilotOperation();
        button.IsEnabled = false;
        ApplyCopilotAuthState(authenticated: false, hasModels: false, busy: true);
        HideCopilotProfileDeviceCode();
        SetCopilotProfileStatus(AiProfileText("CopilotStarting", "Starting GitHub sign-in…"), isSuccess: null);
        await using var copilot = new Easydict.WinUI.Services.Workers.CopilotWorkerClient(_settings);
        try
        {
            var began = await copilot.BeginLoginAsync(source.Token);
            if (!IsCurrentCopilotOperation(source, draft))
            {
                await TryCancelCopilotLoginAsync(copilot);
                return;
            }
            if (!string.IsNullOrWhiteSpace(began.VerificationUri))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = began.VerificationUri,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Copilot] could not open browser: {ex.Message}");
                }
            }

            var codeText = string.IsNullOrWhiteSpace(began.UserCode)
                ? string.Empty
                : $" Device code: {began.UserCode}.";
            ShowCopilotProfileDeviceCode(began.UserCode);
            SetCopilotProfileStatus(
                $"Waiting for GitHub authorization.{codeText}",
                isSuccess: null);

            var interval = began.Interval > 0 ? began.Interval : 5;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(began.ExpiresIn > 0 ? began.ExpiresIn : 900);
            var advanced = await Easydict.WinUI.Services.Workers.CopilotLoginPoller.WaitForAuthenticationAsync(
                copilot.AdvanceLoginAsync,
                TimeSpan.FromSeconds(interval),
                deadline,
                source.Token,
                _ =>
                {
                    if (IsCurrentCopilotOperation(source, draft))
                    {
                        SetCopilotProfileStatus(
                            $"Waiting for GitHub authorization.{codeText}",
                            isSuccess: null);
                    }
                });

            if (advanced is null)
            {
                await copilot.CancelLoginAsync(CancellationToken.None);
                if (IsCurrentCopilotOperation(source, draft))
                {
                    HideCopilotProfileDeviceCode();
                    SetCopilotProfileStatus(AiProfileText("CopilotTimedOut", "Sign-in timed out."), isSuccess: false);
                }
                return;
            }

            if (!IsCurrentCopilotOperation(source, draft)) return;
            ApplyCopilotSignInResult(draft, advanced.Authenticated, advanced.Login, advanced.Models);
        }
        catch (OperationCanceledException)
        {
            try { await copilot.CancelLoginAsync(CancellationToken.None); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Copilot] cancel failed: {ex.Message}"); }
        }
        catch (Exception ex)
        {
            if (IsCurrentCopilotOperation(source, draft))
            {
                HideCopilotProfileDeviceCode();
                SetCopilotProfileStatus(
                    $"Sign-in failed: {ex.Message}",
                    isSuccess: false);
            }
        }
        finally
        {
            // A newer operation (or another selected provider) owns the controls now; the
            // cancelled flow must not overwrite its state on the way out.
            if (IsCurrentCopilotOperation(source, draft))
            {
                ApplyCopilotAuthState(_copilotAuthenticated, _copilotHasModels);
            }
            EndCopilotOperation(source);
        }
    }

    /// <summary>
    /// A flow may only touch the editor while it still owns the operation slot and the same
    /// draft is selected; otherwise a cancelled or superseded flow would overwrite newer state.
    /// </summary>
    private bool IsCurrentCopilotOperation(CancellationTokenSource source, AiProfileDraft draft)
        => ReferenceEquals(_copilotOperationCts, source)
            && ReferenceEquals(_selectedAiProfileDraft, draft);

    private async void OnCopilotProfileSignOutClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AiProfileDraft draft } button) return;
        if (!ReferenceEquals(_selectedAiProfileDraft, draft)) return;
        if (!await ConfirmCopilotSignOutAsync()) return;
        // The dialog is async: the user may have switched provider while it was open.
        if (!ReferenceEquals(_selectedAiProfileDraft, draft)) return;

        _copilotAuthEpoch++;
        var source = BeginCopilotOperation();
        button.IsEnabled = false;
        ApplyCopilotAuthState(authenticated: true, hasModels: _copilotHasModels, busy: true);
        HideCopilotProfileDeviceCode();
        SetCopilotProfileStatus(AiProfileText("CopilotSigningOut", "Signing out…"), isSuccess: null);
        try
        {
            await using var copilot = new Easydict.WinUI.Services.Workers.CopilotWorkerClient(_settings);
            var result = await copilot.LogoutAsync(source.Token);
            if (!IsCurrentCopilotOperation(source, draft)) return;
            if (!result.Authenticated)
            {
                ApplyCopilotAuthState(authenticated: false, hasModels: false);
                SetCopilotProfileStatus(
                    AiProfileText("CopilotSignedOut", "Signed out of GitHub Copilot."),
                    isSuccess: true);
            }
            else
            {
                ApplyCopilotAuthState(authenticated: true, hasModels: result.Models.Length > 0);
                SetCopilotProfileStatus(
                    AiProfileText("CopilotSignOutBlocked",
                        "Couldn't sign out: the account is still authenticated."),
                    isSuccess: false);
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentCopilotOperation(source, draft))
            {
                ApplyCopilotAuthState(_copilotAuthenticated, _copilotHasModels);
            }
        }
        catch (Exception ex)
        {
            if (IsCurrentCopilotOperation(source, draft))
            {
                ApplyCopilotAuthState(_copilotAuthenticated, _copilotHasModels);
                SetCopilotProfileStatus(
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        AiProfileText("CopilotSignOutFailed", "Sign-out failed: {0}"),
                        ex.Message),
                    isSuccess: false);
            }
        }
        finally
        {
            EndCopilotOperation(source);
        }
    }

    private async Task<bool> ConfirmCopilotSignOutAsync()
    {
        var dialog = new ContentDialog
        {
            Title = AiProfileText("CopilotSignOutConfirmTitle", "Sign out of GitHub Copilot?"),
            Content = AiProfileText(
                "CopilotSignOutConfirmMessage",
                "Copilot models will stop working until you sign in again."),
            PrimaryButtonText = AiProfileText("CopilotSignOut", "Sign out"),
            CloseButtonText = AiProfileText("Cancel", "Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private void ApplyCopilotSignInResult(
        AiProfileDraft draft,
        bool authenticated,
        string? login,
        IReadOnlyList<Easydict.WinUI.Services.Workers.CopilotWorkerClient.CopilotModel> models)
    {
        if (!authenticated)
        {
            ApplyCopilotAuthState(authenticated: false, hasModels: false);
            HideCopilotProfileDeviceCode();
            SetCopilotProfileStatus(
                AiProfileText("CopilotNotSignedIn", "Not signed in. Sign in with GitHub to load Copilot models."),
                isSuccess: false);
            return;
        }

        if (models.Count > 0)
        {
            ApplyCopilotAuthState(authenticated: true, hasModels: true);
            HideCopilotProfileDeviceCode();
            FillCopilotModelCombo(draft, models);
            var accountSuffix = string.IsNullOrWhiteSpace(login) ? string.Empty : $" as {login}";
            SetCopilotProfileStatus(
                string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    AiProfileText("CopilotSignedInWithModels", "Signed in{0}. Loaded {1} models."),
                    accountSuffix,
                    models.Count),
                isSuccess: true);
        }
        else
        {
            // Signed in but the account exposes no models: keep the dropdown inert rather than letting the
            // user pick the stale default value.
            ApplyCopilotAuthState(authenticated: true, hasModels: false);
            HideCopilotProfileDeviceCode();
            SetCopilotProfileStatus(
                AiProfileText("CopilotSignedInNoModels", "Signed in, but no models were returned."),
                isSuccess: false);
        }
    }

    /// <summary>
    /// Applies one Copilot auth observation to both entry points (the AI-profile editor and the
    /// legacy Services expander): signed in disables sign-in and reveals Sign out, signed out does
    /// the opposite. Busy states keep both actions disabled so a second sign-in cannot start while
    /// a device-code flow or a sign-out is running.
    /// </summary>
    private void ApplyCopilotAuthState(bool authenticated, bool hasModels, bool busy = false)
    {
        _copilotAuthenticated = authenticated;
        _copilotHasModels = hasModels;
        var state = new Easydict.WinUI.Models.CopilotAuthState(authenticated, busy, hasModels);

        if (_copilotProfileSignInButton is not null)
        {
            _copilotProfileSignInButton.IsEnabled = state.CanSignIn;
        }
        if (_copilotProfileSignOutButton is not null)
        {
            _copilotProfileSignOutButton.Visibility = state.ShowSignOut ? Visibility.Visible : Visibility.Collapsed;
            _copilotProfileSignOutButton.IsEnabled = state.CanSignOut;
        }
        SetCopilotModelSelectionEnabled(state.CanSelectModel);

        CopilotLoginButton.IsEnabled = state.CanSignIn;
        CopilotSignOutButton.Visibility = state.ShowSignOut ? Visibility.Visible : Visibility.Collapsed;
        CopilotSignOutButton.IsEnabled = state.CanSignOut;
        CopilotModelCombo.IsEnabled = state.CanSelectModel;
    }

    /// <summary>
    /// Repopulates the model dropdown from the account's live list but keeps the profile's saved model
    /// selected (or typed in) until the user picks another one, matching the refresh behaviour of other
    /// providers: a saved model that is no longer offered stays visible instead of being cleared silently.
    /// </summary>
    private void FillCopilotModelCombo(
        AiProfileDraft draft,
        IReadOnlyList<Easydict.WinUI.Services.Workers.CopilotWorkerClient.CopilotModel> models)
    {
        if (!_aiProfileFieldControls.TryGetValue("model", out var control) || control is not ComboBox combo)
        {
            return;
        }

        var savedModel = draft.Configuration.GetValueOrDefault("model")
            ?? draft.Provider.Fields.First(field => field.Id == "model").DefaultValue;

        // The sign-in probe and the device-code flow both land here asynchronously, so the model field
        // may already hold text the user typed after the request started (draft text is only copied on
        // LostFocus). Read the control instead of the draft so that in-progress typing is not replaced
        // by a stale value.
        var currentModel = GetEditableComboValue(combo, savedModel);

        // Reuse the shared catalog filler: it repopulates the dropdown and re-selects the saved model, and
        // when that model is no longer offered it sets the text directly instead of selecting another item.
        // Selecting items[0] here would raise SelectionChanged and overwrite the draft, defeating the
        // "keep the saved model until the user picks another" rule.
        var entries = models
            .Select(model => new Easydict.TranslationService.Services.ModelCatalog.ModelCatalogEntry(
                model.Id, null, false, null))
            .ToArray();
        ReplaceEditableComboOptions(combo, entries, currentModel);
    }

    private CancellationTokenSource BeginCopilotOperation()
    {
        CancelCopilotOperation();
        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _copilotOperationCts = source;
        return source;
    }

    private void EndCopilotOperation(CancellationTokenSource source)
    {
        if (ReferenceEquals(_copilotOperationCts, source))
        {
            _copilotOperationCts = null;
        }

        source.Dispose();
    }

    private void SetCopilotProfileStatus(string text, bool? isSuccess)
    {
        if (_copilotProfileStatusText is null) return;
        _copilotProfileStatusText.Text = text;
        _copilotProfileStatusText.Foreground = isSuccess switch
        {
            true => (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"],
            false => (Brush)Application.Current.Resources["SystemFillColorCautionBrush"],
            _ => (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        };
    }

    /// <summary>Reveals the prominent device-code panel with the code the user must type on GitHub.</summary>
    private void ShowCopilotProfileDeviceCode(string? userCode)
    {
        if (_copilotProfileDeviceCodePanel is null || _copilotProfileDeviceCodeText is null) return;
        if (string.IsNullOrWhiteSpace(userCode))
        {
            HideCopilotProfileDeviceCode();
            return;
        }

        _copilotProfileDeviceCodeText.Text = userCode.Trim();
        _copilotProfileDeviceCodePanel.Visibility = Visibility.Visible;
    }

    private void HideCopilotProfileDeviceCode()
    {
        if (_copilotProfileDeviceCodePanel is null || _copilotProfileDeviceCodeText is null) return;
        _copilotProfileDeviceCodePanel.Visibility = Visibility.Collapsed;
        _copilotProfileDeviceCodeText.Text = string.Empty;
    }

    /// <summary>
    /// Gates the Copilot profile model dropdown on a real signed-in model list. An unauthenticated account
    /// must not be able to pick a model, and the stored value stays visible-but-inert until sign-in succeeds.
    /// </summary>
    private void SetCopilotModelSelectionEnabled(bool enabled)
    {
        if (_copilotProfileModelCombo is not null)
        {
            _copilotProfileModelCombo.IsEnabled = enabled;
        }
    }

    private void CopyCopilotDeviceCode()
    {
        var code = _copilotProfileDeviceCodeText?.Text;
        if (string.IsNullOrWhiteSpace(code)) return;
        if (TryCopyToClipboard(code))
        {
            SetCopilotProfileStatus(
                AiProfileText("CopilotCodeCopied", "Device code copied to the clipboard."),
                isSuccess: true);
        }
        else
        {
            SetCopilotProfileStatus(
                AiProfileText(
                    "CopilotCodeCopyFailed",
                    "Couldn't copy automatically. Select the code above and copy it manually."),
                isSuccess: false);
        }
    }

    private bool TryCopyToClipboard(string text)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Copilot] clipboard copy failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Walks up from a field control to the row that was added to the fields panel.</summary>
    private FrameworkElement? FindAiProfileFieldRow(UIElement control)
    {
        var current = control as DependencyObject;
        while (current is not null)
        {
            if (current is FrameworkElement element && ReferenceEquals(element.Parent, AiProfileFieldsPanel))
            {
                return element;
            }

            current = (current as FrameworkElement)?.Parent;
        }

        return null;
    }

    private FrameworkElement CreateAiProfileFieldLabel(
        AiProfileDraft draft,
        AiProviderFieldDefinition field,
        string label)
    {
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        if (draft.ProviderType == "magpie" && field.Id is "apiKey" or "model")
        {
            var helpButton = new Button
            {
                Content = "?",
                Width = 20,
                Height = 20,
                MinWidth = 20,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Resources["SettingsInlineIconButtonStyle"]
            };
            var helpText = field.Id == "apiKey"
                ? AiProfileText(
                    "AiProfileMagpieApiKeyHelp",
                    "A local Magpie gateway uses EasyDict's local attribution key; no upstream provider key is needed. A remote gateway requires its authorized gateway key.")
                : AiProfileText(
                    "AiProfileMagpieModelHelp",
                    "Connect Magpie or Refresh models to load its /v1/models list. Choose a model and save settings.");
            ToolTipService.SetToolTip(helpButton, helpText);
            AutomationProperties.SetName(helpButton, AiProfileText("Help", "Help"));
            header.Children.Add(helpButton);
        }
        return header;
    }

    private string GetAiProfileOptionDisplayText(string fieldId, string option)
    {
        if (fieldId == "apiFormat")
        {
            var key = option switch
            {
                "Auto" => "AutoDetect",
                "Responses" => "ResponsesApi",
                "ChatCompletions" => "ChatCompletionsApi",
                _ => option
            };
            var localized = LocalizationService.Instance.GetString(key);
            return string.Equals(localized, key, StringComparison.Ordinal)
                ? option switch
                {
                    "Auto" => "Auto-detect",
                    "Responses" => "Responses API",
                    "ChatCompletions" => "Chat Completions API",
                    _ => option
                }
                : localized;
        }

        if (fieldId == "promptStyle")
        {
            var key = $"OllamaPromptStyle_{option}";
            var localized = LocalizationService.Instance.GetString(key);
            if (!string.Equals(localized, key, StringComparison.Ordinal)) return localized;
            return option switch
            {
                "Standard" => "Standard (detailed)",
                "Concise" => "Concise (small models)",
                _ => option
            };
        }

        if (fieldId == "reasoningEffort")
        {
            var key = option switch
            {
                "none" => "Codex_ReasoningEffortDefault",
                "minimal" => "Codex_ReasoningEffortMinimal",
                "low" => "Codex_ReasoningEffortLow",
                "medium" => "Codex_ReasoningEffortMedium",
                "high" => "Codex_ReasoningEffortHigh",
                "xhigh" => "Codex_ReasoningEffortXHigh",
                _ => option
            };
            var localized = LocalizationService.Instance.GetString(key);
            if (!string.Equals(localized, key, StringComparison.Ordinal)) return localized;
            return option == "none" ? "Default" : option;
        }
        return option;
    }

    private void UpdateAiProfileCustomPromptVisibility(AiProfileDraft draft)
    {
        if (draft.ProviderType != "ollama" || _aiProfileCustomPromptRow is null) return;
        _aiProfileCustomPromptRow.Visibility = string.Equals(
            draft.Configuration.GetValueOrDefault("promptStyle", "Standard"),
            "Custom",
            StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnAiProfileFieldChanged(string fieldId, FrameworkElement control)
    {
        if (_isBuildingAiProfileEditor || _selectedAiProfileDraft is null) return;
        var draft = _selectedAiProfileDraft;
        if (control is PasswordBox password)
        {
            if (!string.IsNullOrEmpty(password.Password))
            {
                draft.SecretEdits[fieldId] = password.Password;
                draft.ClearedSecretFields.Remove(fieldId);
            }
            else
            {
                draft.SecretEdits.Remove(fieldId);
            }
            if (draft.ProviderType == "orcarouter" && fieldId == "apiKey")
                draft.Configuration["signedInViaSso"] = "false";
        }
        else if (control is TextBox textBox)
        {
            draft.Configuration[fieldId] = textBox.Text;
        }
        else if (control is ComboBox combo)
        {
            draft.Configuration[fieldId] = fieldId == "model"
                ? GetEditableComboValue(combo, draft.Provider.Fields.First(field => field.Id == fieldId).DefaultValue)
                : GetTagComboValue(combo, draft.Configuration.GetValueOrDefault(fieldId, string.Empty));
        }
        else if (control is ToggleSwitch toggle)
        {
            draft.Configuration[fieldId] = toggle.IsOn ? "true" : "false";
        }

        // A running action is cancelled when an edit changes what its request describes. The single exception is
        // the model during a catalog refresh (see AiProfileFieldAffectsRunningAction).
        if (AiProfileFieldAffectsRunningAction(fieldId, _aiProfileActionKind))
        {
            CancelAiProfileAction();
        }

        if (fieldId == "promptStyle") UpdateAiProfileCustomPromptVisibility(draft);
        RefreshAiProfileListLabels();
        if (!ReferenceEquals(draft, _pendingAiProfileDraft))
            MarkAiProfileEditorChanged();
    }

    private async void OnBrowseAiProfileExecutableClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TextBox pathBox }) return;
        try
        {
            var mainWindow = App.MainWindow;
            if (mainWindow is null) return;
            var path = await Services.Storage.PickerFactory.PickSingleFileAsync(
                mainWindow,
                Services.Storage.PickerFactory.SettingsIdentifiers.ClaudeCodeExecutable,
                [".exe", ".cmd", ".bat", ".com"]);
            if (!string.IsNullOrWhiteSpace(path)) pathBox.Text = path;
        }
        catch (Exception ex)
        {
            await ShowAgentCliErrorAsync(ex);
        }
    }

    private async void OnSignInAiProfileOrcaRouterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AiProfileDraft draft } || draft.ProviderType != "orcarouter") return;
        if (_orcaRouterSignInCts is { } active)
        {
            try { active.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }

        if (string.Equals(draft.Configuration.GetValueOrDefault("signedInViaSso"), "true", StringComparison.OrdinalIgnoreCase))
        {
            draft.SecretEdits.Remove("apiKey");
            draft.ClearedSecretFields.Add("apiKey");
            draft.Configuration["signedInViaSso"] = "false";
            RenderAiProfileEditor(draft);
            if (!ReferenceEquals(draft, _pendingAiProfileDraft)) MarkAiProfileEditorChanged();
            return;
        }

        using var signInCts = new CancellationTokenSource();
        _orcaRouterSignInCts = signInCts;
        var loc = LocalizationService.Instance;
        if (_aiProfileFieldControls.TryGetValue("signedInViaSso", out var control) && control is Button signInButton)
            signInButton.Content = AiProfileText("Cancel", "Cancel");
        try
        {
            using var timeoutCts = new CancellationTokenSource(OrcaRouterSignInTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                signInCts.Token, timeoutCts.Token, _lifetimeCts.Token);
            var session = PkceSession.Create();
            using var listener = new LoopbackCallbackListener();
            var authorizeUri = OrcaRouterAuthClient.BuildAuthorizeUri(
                listener.CallbackUrl, session.CodeChallenge, session.State);
            if (!await TryLaunchUriAsync(authorizeUri, LaunchUriAsync))
            {
                AiProfileActionStatusText.Text = loc.GetString("OrcaRouterSignInBrowserFailed");
                return;
            }

            AiProfileActionStatusText.Text = loc.GetString("OrcaRouterSignInWaiting");
            var callback = await listener.WaitForCallbackAsync(session.State, linked.Token);
            if (!callback.IsSuccess)
            {
                var reason = callback.ErrorDescription ?? callback.Error ?? "unknown";
                AiProfileActionStatusText.Text = string.Format(loc.GetString("OrcaRouterSignInFailed"), reason);
                return;
            }

            using var handle = TranslationManagerService.Instance.AcquireHandle();
            var client = new OrcaRouterAuthClient(handle.Manager.SharedHttpClient);
            var apiKey = await client.ExchangeCodeForApiKeyAsync(callback.Code!, session.CodeVerifier, linked.Token);
            if (!ReferenceEquals(_selectedAiProfileDraft, draft)) return;
            draft.SecretEdits["apiKey"] = apiKey;
            draft.ClearedSecretFields.Remove("apiKey");
            draft.Configuration["signedInViaSso"] = "true";
            RenderAiProfileEditor(draft);
            AiProfileActionStatusText.Text = AiProfileText("AiProfileUnsavedHint", "Changes take effect when you save settings.");
            if (!ReferenceEquals(draft, _pendingAiProfileDraft)) MarkAiProfileEditorChanged();
        }
        catch (OperationCanceledException)
        {
            AiProfileActionStatusText.Text = loc.GetString("OrcaRouterSignInCancelled");
        }
        catch (Exception ex)
        {
            AiProfileActionStatusText.Text = string.Format(loc.GetString("OrcaRouterSignInFailed"), ex.Message);
        }
        finally
        {
            _orcaRouterSignInCts = null;
            if (ReferenceEquals(_selectedAiProfileDraft, draft)
                && _aiProfileFieldControls.TryGetValue("signedInViaSso", out var currentControl)
                && currentControl is Button button)
            {
                button.Content = string.Equals(draft.Configuration.GetValueOrDefault("signedInViaSso"), "true", StringComparison.OrdinalIgnoreCase)
                    ? AiProfileText("DisconnectOrcaRouter", "Disconnect OrcaRouter")
                    : AiProfileText("SignInWithOrcaRouter", "Sign in with OrcaRouter");
            }
        }
    }

    private void CancelAiProfileOrcaRouterSignIn()
    {
        try { _orcaRouterSignInCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnAiProfileNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_isBuildingAiProfileEditor || _selectedAiProfileDraft is null) return;
        _selectedAiProfileDraft.Name = AiProfileNameBox.Text;
        RefreshAiProfileListLabels();
        if (!ReferenceEquals(_selectedAiProfileDraft, _pendingAiProfileDraft))
            MarkAiProfileEditorChanged();
    }

    private async void OnAiProfileEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_isBuildingAiProfileEditor || _selectedAiProfileDraft is not { } draft) return;

        var enable = AiProfileEnabledToggle.IsOn;
        if (draft.Provider.RequiresAgentCliAcknowledgment)
        {
            if (enable && !draft.AgentCliRiskAcknowledged)
            {
                if (!await ConfirmAgentCliRiskAsync())
                {
                    _isBuildingAiProfileEditor = true;
                    try { AiProfileEnabledToggle.IsOn = false; }
                    finally { _isBuildingAiProfileEditor = false; }
                    return;
                }

                draft.AgentCliRiskAcknowledged = true;
            }
            else if (!enable)
            {
                draft.AgentCliRiskAcknowledged = false;
            }
        }

        draft.IsEnabled = enable;
        if (!ReferenceEquals(draft, _pendingAiProfileDraft))
            MarkAiProfileEditorChanged();
    }

    private void OnClearAiProfileSecretClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string fieldId } || _selectedAiProfileDraft is null) return;
        var draft = _selectedAiProfileDraft;
        draft.SecretEdits.Remove(fieldId);
        draft.ClearedSecretFields.Add(fieldId);
        if (draft.ProviderType == "orcarouter" && fieldId == "apiKey")
            draft.Configuration["signedInViaSso"] = "false";
        if (_aiProfileFieldControls.TryGetValue(fieldId, out var control) && control is PasswordBox password)
        {
            _isBuildingAiProfileEditor = true;
            password.Password = string.Empty;
            _isBuildingAiProfileEditor = false;
        }
        if (!ReferenceEquals(draft, _pendingAiProfileDraft))
            MarkAiProfileEditorChanged();
    }

    private void MarkAiProfileEditorChanged()
    {
        if (_isBuildingAiProfileEditor) return;
        _hasUnsavedChanges = HasAnyTrackedSettingChanges();
        SaveButton.Visibility = _hasUnsavedChanges ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCancelAiProfileActionClick(object sender, RoutedEventArgs e)
        => CancelAiProfileAction();

    /// <summary>
    /// Fields whose edit changes what a running AI-profile request describes. Every field does, with one
    /// exception: the model, while the catalog is being fetched. The answer lists what the endpoint offers and
    /// must carry a model typed meanwhile forward, and focusing "Refresh models" makes the model combo lose
    /// focus, which reports a model change and would cancel the refresh it had just started. A test sends the
    /// model, so editing it still cancels the test.
    /// </summary>
    private static bool AiProfileFieldAffectsRunningAction(string fieldId, AiProfileActionKind actionKind)
        => !(fieldId is "model" && actionKind == AiProfileActionKind.RefreshModels);

    private void CancelAiProfileAction()
    {
        try { _aiProfileActionCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        try { _magpieDiscoveryCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void CancelCopilotOperation()
    {
        try { _copilotOperationCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        _copilotOperationCts = null;
    }

    private async void OnDeleteAiProfileClick(object sender, RoutedEventArgs e)
    {
        if (_selectedAiProfileDraft is not { } draft) return;
        await DeleteAiProfileAsync(draft);
    }

    private async Task DeleteAiProfileAsync(AiProfileDraft draft)
    {
        if (!draft.IsNew)
        {
            var dialog = new ContentDialog
            {
                Title = AiProfileText("AiProfileDeleteTitle", "Delete AI profile?"),
                Content = AiProfileText("AiProfileDeleteMessage", "This profile will be removed when you save."),
                PrimaryButtonText = AiProfileText("AiProfileDelete", "Delete"),
                CloseButtonText = AiProfileText("Cancel", "Cancel"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            _deletedAiProfileIds.Add(draft.ProfileId!);
        }

        var index = _aiProfileDrafts.IndexOf(draft);
        _aiProfileDrafts.Remove(draft);
        RefreshAiProfileListLabels();
        if (_aiProfileDrafts.Count == 0)
        {
            AiProfileListView.SelectedItem = null;
            _selectedAiProfileDraft = null;
            RenderAiProfileEditor(null);
        }
        else
        {
            AiProfileListView.SelectedIndex = Math.Clamp(index, 0, _aiProfileDrafts.Count - 1);
        }
        MarkAiProfileEditorChanged();
    }

    private bool AiProfileDraftHasChanges(AiProfileDraft draft)
    {
        if (draft.IsNew
            || !string.Equals(draft.Name.Trim(), draft.BaseName, StringComparison.Ordinal)
            || draft.IsEnabled != draft.BaseIsEnabled
            || !AiProfileConfigurationsEqual(draft.Configuration, draft.BaseConfiguration))
        {
            return true;
        }

        foreach (var fieldId in draft.ClearedSecretFields)
        {
            if (!string.IsNullOrEmpty(_settings.GetAiServiceProfileSecret(draft.ProfileId!, fieldId))) return true;
        }
        foreach (var pair in draft.SecretEdits)
        {
            if (!string.Equals(pair.Value, _settings.GetAiServiceProfileSecret(draft.ProfileId!, pair.Key), StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool AiProfileConfigurationsEqual(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right)
    {
        return left.Count == right.Count
            && left.All(pair => right.TryGetValue(pair.Key, out var value)
                && string.Equals(pair.Value, value, StringComparison.Ordinal));
    }

    private bool AiProfileEditorHasChanges()
        => _deletedAiProfileIds.Count > 0 || _aiProfileDrafts.Any(AiProfileDraftHasChanges);

    private bool ValidateAiProfileDrafts(out string? error)
    {
        error = null;
        foreach (var draft in _aiProfileDrafts.Where(AiProfileDraftHasChanges))
        {
            if (string.IsNullOrWhiteSpace(draft.Name))
            {
                error = AiProfileText("AiProfileNameRequired", "Enter a name for this AI profile.");
                return false;
            }

            if (!AiProviderCatalog.IsAvailable(draft.ProviderType))
            {
                continue;
            }

            if (!draft.IsEnabled) continue;

            // Never re-derive the mode from the address: the user picked it, and a remote gateway can legitimately
            // be reached through a loopback port (SSH forwarding). Only a local choice with a non-loopback address
            // is rejected, because that combination cannot work.
            if (string.Equals(draft.ProviderType, "magpie", StringComparison.Ordinal))
            {
                var allowRemote = string.Equals(
                    draft.Configuration.GetValueOrDefault("allowRemote"), "true", StringComparison.OrdinalIgnoreCase);
                var endpoint = draft.Configuration.GetValueOrDefault("endpoint");
                if (!allowRemote && !string.IsNullOrWhiteSpace(endpoint)
                    && !MagpieGatewayDiscoveryService.IsLoopbackAddress(endpoint))
                {
                    error = AiProfileText(
                        "AiProfileMagpieLocalEndpointRequired",
                        "\"This computer\" needs a local gateway address (127.0.0.1). Choose the remote option to keep a remote address.");
                    return false;
                }
            }

            if (draft.Provider.RequiresModel
                && (!draft.Configuration.TryGetValue("model", out var model) || string.IsNullOrWhiteSpace(model)))
            {
                error = AiProfileText("AiProfileModelRequired", "Enter a model for this profile before saving.");
                return false;
            }

            foreach (var secretField in draft.Provider.SecretFields)
            {
                var secret = draft.SecretEdits.TryGetValue(secretField.Id, out var editedSecret)
                    ? editedSecret
                    : draft.ClearedSecretFields.Contains(secretField.Id)
                        ? string.Empty
                        : draft.IsNew
                            ? string.Empty
                            : _settings.GetAiServiceProfileSecret(draft.ProfileId!, secretField.Id);
                if (draft.Provider.RequiresApiKey && string.IsNullOrWhiteSpace(secret))
                {
                    error = AiProfileText("AiProfileApiKeyRequired", "Enter the required credential or disable this profile before saving.");
                    return false;
                }
            }

            if (draft.ProviderType == "magpie"
                && draft.Configuration.TryGetValue("endpoint", out var magpieEndpoint)
                && !MagpieGatewayDiscoveryService.IsLoopbackAddress(magpieEndpoint))
            {
                var allowRemote = draft.Configuration.GetValueOrDefault("allowRemote", "false");
                var remoteKey = draft.SecretEdits.TryGetValue("apiKey", out var editedKey)
                    ? editedKey
                    : draft.ClearedSecretFields.Contains("apiKey")
                        ? string.Empty
                        : draft.IsNew ? string.Empty : _settings.GetAiServiceProfileSecret(draft.ProfileId!, "apiKey");
                if (!Uri.TryCreate(magpieEndpoint, UriKind.Absolute, out var remoteUri)
                    || remoteUri.Scheme != Uri.UriSchemeHttps
                    || !string.Equals(allowRemote, "true", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(remoteKey)
                    || string.Equals(remoteKey, MagpieGatewayDiscoveryService.LocalAttributionKey, StringComparison.Ordinal))
                {
                    error = AiProfileText("AiProfileMagpieRemoteRequired", "Remote Magpie profiles require explicit opt-in, HTTPS, and an authorized gateway key.");
                    return false;
                }
            }
        }
        return true;
    }

    private void ApplyAiProfileDrafts()
    {
        var submissions = _aiProfileDrafts.Select(draft => new AiServiceProfileDraftSubmission(
            draft.DraftKey,
            draft.ProfileId,
            draft.ServiceId,
            draft.ProviderType,
            draft.Name,
            draft.IsEnabled,
            new Dictionary<string, string>(draft.Configuration, StringComparer.Ordinal),
            new Dictionary<string, string>(draft.SecretEdits, StringComparer.Ordinal),
            new HashSet<string>(draft.ClearedSecretFields, StringComparer.Ordinal),
            draft.IsNew,
            AiProfileDraftHasChanges(draft),
            draft.IsAutoConnected)).ToArray();
        var result = AiServiceProfileDraftSaver.Save(_settings, submissions, _deletedAiProfileIds.ToArray());

        foreach (var draft in _aiProfileDrafts)
        {
            if (!result.ProfilesByDraftKey.TryGetValue(draft.DraftKey, out var profile)) continue;
            draft.ProfileId = profile.ProfileId;
            draft.ServiceId = profile.ServiceId;
        }

        foreach (var change in result.ReferenceChanges)
        {
            _aiProfileServiceIdsToRemoveFromUi.Add(change.FromServiceId);
            var replacement = change.ToServiceId is null
                ? null
                : _aiProfileDrafts.FirstOrDefault(draft => draft.ServiceId == change.ToServiceId);
            RedirectAiProfileServiceCollection(_mainWindowServices, change.FromServiceId, replacement);
            RedirectAiProfileServiceCollection(_miniWindowServices, change.FromServiceId, replacement);
            RedirectAiProfileServiceCollection(_fixedWindowServices, change.FromServiceId, replacement);
        }

        RefreshAiProfileDependentServiceCombos();
    }

    private void RefreshAiProfileDependentServiceCombos()
    {
        // Hover-word lookup lives in the x:Load-deferred Labs subtree; the vision layout
        // combo lives in x:Load-deferred Advanced. A save from another tab can reach this
        // method before either subtree exists, so update only combos that are present.
        // LoadSettingsForTab rebuilds them from the current profiles once they inflate.
        if (HoverWordLookupServiceCombo is { } hoverWordLookupCombo)
        {
            foreach (var serviceId in _aiProfileServiceIdsToRemoveFromUi)
            {
                RemoveComboItemsByTag(hoverWordLookupCombo, serviceId);
            }
            AppendAiProfileChoices(hoverWordLookupCombo);
            SetTagComboValue(hoverWordLookupCombo, _settings.HoverWordLookupServiceId, "");
        }
        _aiProfileServiceIdsToRemoveFromUi.Clear();
        RefreshVisionLayoutProfileChoices();
    }

    private void AppendAiProfileChoices(ComboBox combo)
    {
        foreach (var profile in _settings.AiServiceProfiles)
        {
            var label = AiProviderCatalog.TryGet(profile.ProviderType, out var provider)
                ? $"{profile.Name} · {provider.DisplayName}"
                : profile.Name;
            var item = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(candidate =>
                string.Equals(candidate.Tag as string, profile.ServiceId, StringComparison.Ordinal));
            if (item is null)
            {
                combo.Items.Add(new ComboBoxItem { Content = label, Tag = profile.ServiceId });
            }
            else
            {
                item.Content = label;
            }
        }
    }

    private void RefreshVisionLayoutProfileChoices()
    {
        if (VisionLayoutServiceCombo is null)
        {
            // Advanced is x:Load-deferred. LoadSettingsForTab(Advanced) rebuilds these
            // choices from the current AI profiles once the subtree exists.
            return;
        }

        var legacyAiIds = AiProviderCatalog.All.Select(provider => provider.LegacyServiceId)
            .Append("custom_openai")
            .ToHashSet(StringComparer.Ordinal);
        for (var index = VisionLayoutServiceCombo.Items.Count - 1; index >= 0; index--)
        {
            if (VisionLayoutServiceCombo.Items[index] is ComboBoxItem item
                && (legacyAiIds.Contains(item.Tag as string ?? string.Empty)
                    || (item.Tag as string)?.StartsWith("ai-profile:", StringComparison.Ordinal) == true
                    || string.Equals(item.Name, "AiProfileNoneChoice", StringComparison.Ordinal)))
            {
                // Remove by object: removing the selected item raises SelectionChanged,
                // which can re-enter and mutate the collection before a stale index is used.
                VisionLayoutServiceCombo.Items.Remove(item);
            }
        }

        VisionLayoutServiceCombo.Items.Insert(0, new ComboBoxItem
        {
            Name = "AiProfileNoneChoice",
            Content = AiProfileText("AiProfileNone", "Not set"),
            Tag = string.Empty
        });
        foreach (var profile in _settings.AiServiceProfiles)
        {
            var providerName = AiProviderCatalog.TryGet(profile.ProviderType, out var provider)
                ? provider.DisplayName
                : profile.ProviderType;
            VisionLayoutServiceCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{profile.Name} · {providerName}",
                Tag = profile.ServiceId
            });
        }
        SetTagComboValue(VisionLayoutServiceCombo, _settings.VisionLayoutServiceId, string.Empty);
    }

    private static void RemoveComboItemsByTag(ComboBox combo, string serviceId)
    {
        for (var index = combo.Items.Count - 1; index >= 0; index--)
        {
            if (combo.Items[index] is ComboBoxItem item
                && string.Equals(item.Tag as string, serviceId, StringComparison.Ordinal))
            {
                combo.Items.Remove(item);
            }
        }
    }

    private static void RedirectAiProfileServiceCollection(
        ObservableCollection<ServiceCheckItem> collection,
        string removedServiceId,
        AiProfileDraft? replacement)
    {
        var removed = collection.FirstOrDefault(item => item.ServiceId == removedServiceId);
        if (removed is null) return;
        var existingReplacement = replacement is null
            ? null
            : collection.FirstOrDefault(item => item.ServiceId == replacement.ServiceId);
        if (replacement is not null && existingReplacement is null)
        {
            collection.Add(new ServiceCheckItem
            {
                ServiceId = replacement.ServiceId!,
                DisplayName = replacement.Name,
                IsChecked = removed.IsChecked,
                EnabledQuery = removed.EnabledQuery,
                IsAvailable = removed.IsAvailable,
                IsUnconfigured = false
            });
        }
        else if (existingReplacement is not null)
        {
            existingReplacement.IsChecked |= removed.IsChecked;
        }
        collection.Remove(removed);
    }

    private AiServiceProfile CreateRuntimeSnapshotForAiProfileDraft(AiProfileDraft draft)
    {
        var draftId = draft.ProfileId ?? draft.DraftKey;
        return new AiServiceProfile
        {
            ProfileId = draftId,
            ServiceId = draft.ServiceId ?? $"ai-profile:{draftId}",
            ProviderType = draft.ProviderType,
            Name = string.IsNullOrWhiteSpace(draft.Name) ? draft.ProviderDisplayName : draft.Name.Trim(),
            IsEnabled = true,
            IsAutoConnected = draft.IsAutoConnected,
            ConfigurationRevision = 0,
            Configuration = new Dictionary<string, string>(draft.Configuration, StringComparer.Ordinal)
        };
    }

    private ITranslationService CreateRuntimeServiceForAiProfileDraft(AiProfileDraft draft)
    {
        return AiProfileTranslationServiceFactory.Create(
            CreateRuntimeSnapshotForAiProfileDraft(draft),
            fieldId => draft.ClearedSecretFields.Contains(fieldId)
                ? null
                : draft.SecretEdits.TryGetValue(fieldId, out var editedSecret)
                    ? editedSecret
                    : draft.ProfileId is null
                        ? null
                        : _settings.GetAiServiceProfileSecret(draft.ProfileId, fieldId),
            TranslationManagerService.Instance.Manager.SharedHttpClient,
            WorkerSpawner.BuildCopilotSnapshot(_settings));
    }

    private CancellationTokenSource BeginAiProfileAction(AiProfileDraft draft, string status, AiProfileActionKind kind)
    {
        CancelAiProfileAction();
        _aiProfileActionCts?.Dispose();
        var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        source.CancelAfter(TimeSpan.FromSeconds(20));
        _aiProfileActionCts = source;
        _aiProfileActionKind = kind;
        AiProfileActionStatusText.Text = status;
        AiProfileActionProgressRing.Visibility = Visibility.Visible;
        AiProfileActionProgressRing.IsActive = true;
        AiProfileTestButton.IsEnabled = false;
        AiProfileRefreshModelsButton.IsEnabled = false;
        AiProfileCancelActionButton.Visibility = Visibility.Visible;
        return source;
    }

    private void EndAiProfileAction(AiProfileDraft draft, CancellationTokenSource source, string? status = null)
    {
        var isCurrent = ReferenceEquals(_aiProfileActionCts, source);
        var isSelected = _selectedAiProfileDraft?.DraftKey == draft.DraftKey;
        if (isCurrent) _aiProfileActionCts = null;
        if (isCurrent) _aiProfileActionKind = AiProfileActionKind.None;
        source.Dispose();
        if (!isCurrent || !isSelected) return;

        AiProfileActionProgressRing.IsActive = false;
        AiProfileActionProgressRing.Visibility = Visibility.Collapsed;
        AiProfileTestButton.IsEnabled = true;
        AiProfileRefreshModelsButton.IsEnabled = draft.Provider.SupportsModelListing;
        AiProfileCancelActionButton.Visibility = Visibility.Collapsed;
        if (status is not null) AiProfileActionStatusText.Text = status;
    }

    private async void OnTestAiProfileClick(object sender, RoutedEventArgs e)
    {
        var draft = _selectedAiProfileDraft;
        if (draft is null) return;
        if (draft.Provider.RequiresAgentCliAcknowledgment && !draft.AgentCliRiskAcknowledged)
        {
            if (!await ConfirmAgentCliRiskAsync()) return;
            draft.AgentCliRiskAcknowledged = true;
        }

        UpdateAiProfileListLabelsAndDirtyState();
        var source = BeginAiProfileAction(draft, AiProfileText("AiProfileTesting", "Testing…"), AiProfileActionKind.Test);
        try
        {
            var service = CreateRuntimeServiceForAiProfileDraft(draft);
            var request = new TranslationRequest
            {
                Text = AiProfileText("AiProfileTestInput", "Hello. Please translate this sentence into Chinese."),
                FromLanguage = TranslationLanguage.English,
                ToLanguage = TranslationLanguage.SimplifiedChinese,
                BypassCache = true
            };
            var result = await service.TranslateAsync(request, source.Token);
            var message = string.IsNullOrWhiteSpace(result.TranslatedText)
                ? result.InfoMessage ?? AiProfileText("AiProfileModelPickerEmpty", "No result was returned.")
                : AiProfileText("AiProfileTestSuccess", "Test succeeded.");
            EndAiProfileAction(draft, source, message);
        }
        catch (OperationCanceledException)
        {
            EndAiProfileAction(draft, source, AiProfileText("Cancelled", "Canceled."));
        }
        catch (Exception ex)
        {
            EndAiProfileAction(draft, source, ex.Message);
        }
    }

    private async void OnRefreshAiProfileModelsClick(object sender, RoutedEventArgs e)
    {
        var draft = _selectedAiProfileDraft;
        if (draft is null || !draft.Provider.SupportsModelListing) return;
        UpdateAiProfileListLabelsAndDirtyState();
        var source = BeginAiProfileAction(draft, AiProfileText("AiProfileLoadingModels", "Loading models…"), AiProfileActionKind.RefreshModels);
        // What this request describes. The answer may only be applied while it still describes the editor:
        // switching profile, gateway or account while it runs makes it an answer to another question.
        var catalogSource = AiProfileCatalogSource(draft);
        try
        {
            var service = CreateRuntimeServiceForAiProfileDraft(draft);
            if (service is not IModelCatalogProvider catalog)
            {
                EndAiProfileAction(draft, source, AiProfileText("AiProfileModelsUnavailable", "This provider does not support model listing."));
                return;
            }

            var models = await catalog.FetchModelsAsync(source.Token);
            if (!IsAiProfileCatalogSourceCurrent(draft, catalogSource, source))
            {
                // End without a status: the request belongs to a configuration the user has left.
                EndAiProfileAction(draft, source, string.Empty);
                return;
            }

            if (models.Count == 0)
            {
                EndAiProfileAction(draft, source, AiProfileText("AiProfileModelPickerEmpty", "No models were returned."));
                return;
            }

            // Fill the editor's own model control and leave the choice there: the dialog-based picker was the
            // duplicated "pick a model again" step reported in task #9. A saved model that is no longer offered
            // stays visible instead of being cleared silently.
            // The value to keep is read from the control when the list is applied, not captured before the
            // request, so a model typed while the catalog was loading survives the replacement.
            if (_aiProfileFieldControls.TryGetValue("model", out var modelField) && modelField is ComboBox modelFieldCombo)
            {
                var selectedModel = GetEditableComboValue(
                    modelFieldCombo,
                    draft.Configuration.GetValueOrDefault("model") ?? string.Empty);
                ReplaceEditableComboOptions(modelFieldCombo, models, selectedModel);
            }

            // The Copilot dropdown starts disabled until a real signed-in list arrives; a manual refresh is
            // one such source, so a login that returned no models can still become selectable once refreshed.
            if (string.Equals(draft.ProviderType, "copilot", StringComparison.Ordinal)
                && ReferenceEquals(_selectedAiProfileDraft, draft))
            {
                SetCopilotModelSelectionEnabled(true);
            }

            var loadedMessage = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                AiProfileText("AiProfileModelsLoaded", "Loaded {0} models."),
                models.Count);
            var savedModel = _aiProfileFieldControls.TryGetValue("model", out var currentModelField)
                && currentModelField is ComboBox currentModelCombo
                    ? GetEditableComboValue(currentModelCombo, string.Empty)
                    : draft.Configuration.GetValueOrDefault("model");
            if (!string.IsNullOrWhiteSpace(savedModel)
                && !models.Any(model => string.Equals(model.Id, savedModel, StringComparison.Ordinal)))
            {
                loadedMessage += " " + AiProfileText(
                    "AiProfileMagpieModelRemoved",
                    "The previously selected model is no longer available. Choose a current model.");
            }
            EndAiProfileAction(draft, source, loadedMessage);
        }
        catch (OperationCanceledException)
        {
            EndAiProfileAction(draft, source, AiProfileText("Cancelled", "Canceled."));
        }
        catch (Exception ex)
        {
            if (!IsAiProfileCatalogSourceCurrent(draft, catalogSource, source))
            {
                EndAiProfileAction(draft, source, string.Empty);
                return;
            }

            EndAiProfileAction(draft, source, ex.Message);
        }
    }

    /// <summary>
    /// Identity of the configuration a model-catalog request was issued for: the profile, its endpoint and
    /// its API key. A catalog belongs to one account on one host, so an answer that arrives after any of
    /// those changed must not be shown — it would present one account's models under another. The key is
    /// compared by hash; the plaintext never leaves this method.
    /// </summary>
    private string AiProfileCatalogSource(AiProfileDraft draft)
    {
        var endpoint = (draft.Configuration.GetValueOrDefault("endpoint") ?? string.Empty).Trim();
        var apiKey = draft.ClearedSecretFields.Contains("apiKey")
            ? string.Empty
            : draft.SecretEdits.TryGetValue("apiKey", out var editedSecret)
                ? editedSecret
                : draft.ProfileId is null
                    ? string.Empty
                    : _settings.GetAiServiceProfileSecret(draft.ProfileId, "apiKey") ?? string.Empty;
        var identity = draft.DraftKey + "\n" + endpoint + "\n" + apiKey;
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity));
        return Convert.ToHexString(hash);
    }

    private bool IsAiProfileCatalogSourceCurrent(
        AiProfileDraft draft,
        string source,
        CancellationTokenSource tokenSource)
    {
        // The token source, not only the values, is the identity of the request: switching to another
        // profile and back (or changing the endpoint and changing it back) restores the same profile and
        // the same fingerprint, but that answer belongs to a run the user has already abandoned.
        return ReferenceEquals(_aiProfileActionCts, tokenSource)
            && !tokenSource.IsCancellationRequested
            && ReferenceEquals(_selectedAiProfileDraft, draft)
            && string.Equals(AiProfileCatalogSource(draft), source, StringComparison.Ordinal);
    }

    private void UpdateAiProfileListLabelsAndDirtyState()
    {
        if (_isBuildingAiProfileEditor) return;
        if (_selectedAiProfileDraft is not null)
        {
            _selectedAiProfileDraft.Name = AiProfileNameBox.Text;
            _selectedAiProfileDraft.IsEnabled = AiProfileEnabledToggle.IsOn;
            RefreshAiProfileListLabels();
        }
    }

    private void AddServiceConfigurationHeaderIcon(Expander expander, string iconName)
    {
        var icon = CreateServiceConfigurationHeaderIcon();
        switch (expander.Header)
        {
            case Grid grid:
                AddIconToHeaderGrid(grid, icon);
                _serviceConfigurationHeaderIcons.Add((icon, iconName));
                break;
            case TextBlock title:
                expander.Header = CreateServiceConfigurationHeaderGrid(icon, title);
                _serviceConfigurationHeaderIcons.Add((icon, iconName));
                break;
        }
    }

    private static Image CreateServiceConfigurationHeaderIcon()
    {
        var icon = new Image
        {
            Width = 20,
            Height = 20,
            Margin = new Thickness(0, 0, 10, 0),
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = ServiceConfigurationIconTag
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        icon.ImageFailed += (_, _) => icon.Visibility = Visibility.Collapsed;
        return icon;
    }

    private static void AddIconToHeaderGrid(Grid grid, Image icon)
    {
        if (grid.Children.OfType<Image>().Any(image => image.Tag as string == ServiceConfigurationIconTag))
        {
            return;
        }

        var existingChildren = grid.Children.ToList();
        grid.HorizontalAlignment = HorizontalAlignment.Stretch;
        grid.ColumnDefinitions.Clear();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        foreach (var child in existingChildren)
        {
            var isTrailingStatus = child is TextBlock textBlock
                && textBlock.HorizontalAlignment == HorizontalAlignment.Right;
            if (child is FrameworkElement element)
            {
                Grid.SetColumn(element, isTrailingStatus ? 2 : 1);
                element.VerticalAlignment = VerticalAlignment.Center;
            }
        }

        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);
    }

    private static Grid CreateServiceConfigurationHeaderGrid(Image icon, TextBlock title)
    {
        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var titleCopy = new TextBlock
        {
            Text = title.Text,
            FontWeight = title.FontWeight,
            FontSize = title.FontSize,
            FontStyle = title.FontStyle,
            VerticalAlignment = VerticalAlignment.Center
        };

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(titleCopy, 1);
        grid.Children.Add(icon);
        grid.Children.Add(titleCopy);
        return grid;
    }

    private void UpdateServiceConfigurationHeaderIconSources()
    {
        foreach (var (icon, iconName) in _serviceConfigurationHeaderIcons)
        {
            icon.Visibility = Visibility.Visible;
            icon.Source = new BitmapImage(ServiceIconAssetResolver.GetIconUri(iconName, ActualTheme));
        }
    }

    public void ApplyThemeChrome()
    {
        var themeSetting = SettingsService.Instance.AppTheme;
        var requestedTheme = MinimalThemeService.ToElementTheme(themeSetting);
        var minimal = MinimalThemeService.IsActive;
        var highContrast = ThemeResourceService.IsHighContrastActive();
        var state = (themeSetting, requestedTheme, ActualTheme, minimal, highContrast);
        if (_appliedThemeChromeState == state)
        {
            return;
        }

        // Assigning RequestedTheme raises ActualThemeChanged even when the effective
        // theme did not change. Only write it when needed, then record the applied state
        // so the queued notification cannot repeat the full brush pass.
        if (RequestedTheme != requestedTheme)
        {
            RequestedTheme = requestedTheme;
        }

        var chrome = CreateSettingsThemeChrome();
        Background = chrome.PageBackground;
        SaveButton.Shadow = minimal ? null : new ThemeShadow();
        if (LoadingOverlayRing is not null)
        {
            LoadingOverlayRing.IsActive = !minimal;
            LoadingOverlayRing.Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
        }
        if (NavigationLoadingRing is not null
            && NavigationLoadingOverlay is { Visibility: Visibility.Visible })
        {
            NavigationLoadingRing.IsActive = true;
            NavigationLoadingRing.Visibility = Visibility.Visible;
        }

        var tabBrushes = CreateSettingsTabBrushes();
        foreach (var tab in _settingsTabs)
        {
            tab.RefreshThemeBindings(tabBrushes);
        }

        RefreshSettingsControlChrome(chrome);
        UpdateAllPasswordTailHints();
        _appliedThemeChromeState = (themeSetting, requestedTheme, ActualTheme, minimal, highContrast);
    }

    /// <summary>
    /// Applies the current chrome to a lazily inflated tab. The rest of the page already
    /// has its brushes; do not re-apply the theme setting or walk unrelated tabs.
    /// </summary>
    private void ApplyThemeChromeToSubtree(DependencyObject root)
    {
        RefreshSettingsControlChrome(CreateSettingsThemeChrome(), root);
        UpdateAllPasswordTailHints();
    }

    private void RefreshSettingsControlChrome(SettingsThemeChrome chrome, DependencyObject? root = null)
    {
        var tabStyle = Resources["SettingsTabButtonStyle"] as Style;
        var accentButtonStyle = Resources["SettingsAccentButtonStyle"] as Style;
        var inlineIconButtonStyle = Resources["SettingsInlineIconButtonStyle"] as Style;
        var sectionStyle = Resources["SettingsSectionStyle"] as Style;
        var placeholderForeground = ThemeResourceService.GetBrush("TextControlPlaceholderForeground", this);

        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root ?? this);
        while (pending.Count > 0)
        {
            var current = pending.Dequeue();

            if (current is Button { Style: { } buttonStyle } && ReferenceEquals(buttonStyle, tabStyle))
            {
                continue;
            }

            if (current is Border border && ReferenceEquals(border.Style, sectionStyle))
            {
                border.Background = chrome.CardBackground;
                border.BorderBrush = chrome.CardBorder;
            }
            else if (current is ComboBox comboBox)
            {
                ApplyComboBoxChrome(comboBox, chrome);
            }
            else if (current is TextBox textBox)
            {
                ApplyTextBoxChrome(textBox, chrome, placeholderForeground);
            }
            else if (current is PasswordBox passwordBox)
            {
                ApplyPasswordBoxChrome(passwordBox, chrome);
            }
            else if (current is Expander expander)
            {
                ApplyExpanderChrome(expander, chrome);
            }
            else if (current is TextBlock textBlock)
            {
                textBlock.Foreground = GetSettingsTextForeground(
                    textBlock,
                    chrome.PrimaryForeground,
                    chrome.SecondaryForeground);
            }
            else if (current is FontIcon fontIcon)
            {
                fontIcon.Foreground = chrome.SecondaryForeground;
            }
            else if (current is HyperlinkButton hyperlinkButton)
            {
                hyperlinkButton.Foreground = chrome.HyperlinkForeground;
                SetResourceIfNotNull(hyperlinkButton.Resources, "TextFillColorPrimaryBrush", chrome.HyperlinkForeground);
                SetResourceIfNotNull(hyperlinkButton.Resources, "TextFillColorSecondaryBrush", chrome.HyperlinkForeground);
                continue;
            }
            else if (current is Button button && !ReferenceEquals(button.Style, tabStyle))
            {
                if (ReferenceEquals(button.Style, accentButtonStyle) ||
                    ReferenceEquals(button, BackButton) ||
                    ReferenceEquals(button, SaveButton))
                {
                    ApplyButtonChrome(
                        button,
                        chrome.AccentBackground,
                        chrome.AccentHoverBackground,
                        chrome.AccentPressedBackground,
                        chrome.AccentForeground,
                        chrome.InputBorder);
                }
                else if (ReferenceEquals(button.Style, inlineIconButtonStyle))
                {
                    if (chrome.ButtonForeground is not null)
                    {
                        button.Foreground = chrome.ButtonForeground;
                    }

                    SetResourceIfNotNull(button.Resources, "ButtonForeground", chrome.ButtonForeground);
                    SetResourceIfNotNull(button.Resources, "ButtonForegroundPointerOver", chrome.ButtonForeground);
                    SetResourceIfNotNull(button.Resources, "ButtonForegroundPressed", chrome.ButtonForeground);
                }
                else
                {
                    ApplyButtonChrome(
                        button,
                        chrome.CardBackground,
                        chrome.InputBackground,
                        chrome.InputBackground,
                        chrome.ButtonForeground,
                        chrome.InputBorder);
                }

                continue;
            }
            else if (current is ToggleSwitch toggleSwitch)
            {
                ApplyToggleSwitchChrome(toggleSwitch, chrome);
            }
            else if (current is CheckBox checkBox)
            {
                ApplyCheckBoxChrome(checkBox, chrome);
            }
            else if (current is Slider slider)
            {
                ApplySliderChrome(slider, chrome);
            }
            else if (current is RadioButton radioButton)
            {
                radioButton.Foreground = chrome.PrimaryForeground;
            }
            else if (current is ComboBoxItem comboBoxItem)
            {
                comboBoxItem.Background = chrome.CardBackground;
                comboBoxItem.Foreground = chrome.PrimaryForeground;
            }

            EnqueueVisualChildren(current, pending);
        }
    }

    private static void ApplyComboBoxChrome(ComboBox comboBox, SettingsThemeChrome chrome)
    {
        comboBox.Background = chrome.CardBackground;
        comboBox.Foreground = chrome.PrimaryForeground;
        comboBox.BorderBrush = chrome.InputBorder;
    }

    private static void ApplyTextBoxChrome(
        TextBox textBox,
        SettingsThemeChrome chrome,
        Brush? placeholderForeground)
    {
        textBox.Background = chrome.InputBackground;
        textBox.Foreground = chrome.PrimaryForeground;
        textBox.BorderBrush = chrome.InputBorder;
        textBox.PlaceholderForeground = placeholderForeground;
    }

    private static void ApplyPasswordBoxChrome(PasswordBox passwordBox, SettingsThemeChrome chrome)
    {
        passwordBox.Background = chrome.InputBackground;
        passwordBox.Foreground = chrome.PrimaryForeground;
        passwordBox.BorderBrush = chrome.InputBorder;
    }

    private static void ApplySliderChrome(Slider slider, SettingsThemeChrome chrome)
    {
        slider.Foreground = chrome.PrimaryForeground;
    }

    private static void ApplyToggleSwitchChrome(ToggleSwitch toggleSwitch, SettingsThemeChrome chrome)
    {
        toggleSwitch.Foreground = chrome.PrimaryForeground;
    }

    private static void ApplyExpanderChrome(Expander expander, SettingsThemeChrome chrome)
    {
        expander.Foreground = chrome.PrimaryForeground;
    }

    private static void ApplyCheckBoxChrome(CheckBox checkBox, SettingsThemeChrome chrome)
    {
        checkBox.Foreground = chrome.PrimaryForeground;
    }

    private SettingsTabBrushes CreateSettingsTabBrushes()
    {
        return new SettingsTabBrushes(
            Background: CreateThemeBrush("SettingsTabBackgroundColor"),
            BorderBrush: CreateThemeBrush("SettingsTabBorderColor"),
            Foreground: CreateThemeBrush("SettingsTabForegroundColor"),
            SelectedBackground: CreateThemeBrush("SettingsTabSelectedBackgroundColor"),
            SelectedBorderBrush: CreateThemeBrush("SettingsTabSelectedBorderColor"),
            SelectedForeground: CreateThemeBrush("SettingsTabSelectedForegroundColor"));
    }

    private SettingsThemeChrome CreateSettingsThemeChrome()
    {
        var primaryForeground = CreateThemeBrush("QueryTextColor");
        var inputBackground = CreateThemeBrush("FloatingInputBackgroundColor");
        var inputBorder = CreateThemeBrush("FloatingInputBorderColor");
        var accentBackground = CreateThemeBrush("AccentColor");

        return new SettingsThemeChrome(
            PageBackground: CreateThemeBrush("FloatingWindowBackgroundColor"),
            CardBackground: CreateThemeBrush("EasydictCardBackgroundColor"),
            CardBorder: CreateThemeBrush("EasydictCardBorderColor"),
            InputBackground: inputBackground,
            InputBorder: inputBorder,
            PrimaryForeground: primaryForeground,
            SecondaryForeground: CreateThemeBrush("ServiceResultHeaderSecondaryForegroundColor")
                ?? primaryForeground,
            ButtonForeground: CreateThemeBrush("FloatingIconForegroundColor")
                ?? primaryForeground,
            AccentBackground: accentBackground,
            AccentForeground: CreateThemeBrush("AccentForegroundColor"),
            AccentHoverBackground: CreateThemeBrush("AccentPointerOverColor") ?? accentBackground,
            AccentPressedBackground: CreateThemeBrush("AccentPressedColor") ?? accentBackground,
            HyperlinkForeground: CreateThemeBrush("BlueAccentColor"));
    }

    private static Brush? GetSettingsTextForeground(
        TextBlock textBlock,
        Brush? primaryForeground,
        Brush? secondaryForeground)
    {
        if (IsStatusOrSuccessText(textBlock))
        {
            return textBlock.Foreground;
        }

        if (!HasLocalValue(textBlock, TextBlock.ForegroundProperty) || IsPrimarySettingsText(textBlock))
        {
            return primaryForeground;
        }

        return secondaryForeground ?? primaryForeground;
    }

    private static bool IsPrimarySettingsText(TextBlock textBlock)
    {
        return textBlock.FontWeight.Weight >= 600 || textBlock.FontSize >= 18;
    }

    private static bool IsStatusOrSuccessText(TextBlock textBlock)
    {
        return string.Equals(textBlock.Text, "✓", StringComparison.Ordinal);
    }

    private sealed record SettingsThemeChrome(
        Brush? PageBackground,
        Brush? CardBackground,
        Brush? CardBorder,
        Brush? InputBackground,
        Brush? InputBorder,
        Brush? PrimaryForeground,
        Brush? SecondaryForeground,
        Brush? ButtonForeground,
        Brush? AccentBackground,
        Brush? AccentForeground,
        Brush? AccentHoverBackground,
        Brush? AccentPressedBackground,
        Brush? HyperlinkForeground);

    private Brush? CreateThemeBrush(string colorKey)
    {
        return ThemeResourceService.GetColor(colorKey, this) is { } color
            ? new SolidColorBrush(color)
            : null;
    }

    private static void ApplyButtonChrome(
        Button button,
        Brush? background,
        Brush? hoverBackground,
        Brush? pressedBackground,
        Brush? foreground,
        Brush? border)
    {
        if (background is not null)
        {
            button.Background = background;
        }

        if (foreground is not null)
        {
            button.Foreground = foreground;
        }

        if (border is not null)
        {
            button.BorderBrush = border;
        }

        SetResourceIfNotNull(button.Resources, "ButtonBackground", background);
        SetResourceIfNotNull(button.Resources, "ButtonBackgroundPointerOver", hoverBackground ?? background);
        SetResourceIfNotNull(button.Resources, "ButtonBackgroundPressed", pressedBackground ?? hoverBackground ?? background);
        SetResourceIfNotNull(button.Resources, "ButtonForeground", foreground);
        SetResourceIfNotNull(button.Resources, "ButtonForegroundPointerOver", foreground);
        SetResourceIfNotNull(button.Resources, "ButtonForegroundPressed", foreground);
        SetResourceIfNotNull(button.Resources, "ButtonBorderBrush", border);
        SetResourceIfNotNull(button.Resources, "ButtonBorderBrushPointerOver", border);
        SetResourceIfNotNull(button.Resources, "ButtonBorderBrushPressed", border);
        SetResourceIfNotNull(button.Resources, "AccentTextFillColorPrimaryBrush", foreground);
    }

    private static void SetResourceIfNotNull(ResourceDictionary resources, string key, object? value)
    {
        if (value is not null)
        {
            resources[key] = value;
        }
    }

    private static bool HasLocalValue(DependencyObject obj, DependencyProperty property)
    {
        return !ReferenceEquals(obj.ReadLocalValue(property), DependencyProperty.UnsetValue);
    }

    private static void EnqueueVisualChildren(
        DependencyObject parent,
        Queue<DependencyObject> pending)
    {
        int count;
        try
        {
            count = VisualTreeHelper.GetChildrenCount(parent);
        }
        catch (COMException)
        {
            return;
        }
        catch (ArgumentException)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            pending.Enqueue(VisualTreeHelper.GetChild(parent, i));
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateServiceConfigurationHeaderIconSources();
        // The tray icon picker lives in the x:Load-deferred Labs subtree. LoadSettings
        // calls UpdateTrayIconOptions when Labs is inflated, so skip it while it is null.
        if (!_isUnloaded && !_isTornDown && LabsTabContent is not null)
            UpdateTrayIconOptions();
        QueueApplyThemeChrome();
    }

    private void QueueApplyThemeChrome()
    {
        if (_themeChromeRefreshQueued || _isUnloaded || _isTornDown)
        {
            return;
        }

        _themeChromeRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _themeChromeRefreshQueued = false;
            if (!_isUnloaded && !_isTornDown)
            {
                ApplyThemeChrome();
            }
        }))
        {
            _themeChromeRefreshQueued = false;
        }
    }

    private static bool IsDeferredIoDisabledForDebug()
    {
#if DEBUG
        var value = Environment.GetEnvironmentVariable("EASYDICT_DEBUG_DISABLE_SETTINGS_DEFERRED_IO");
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
#else
        return false;
#endif
    }

    private static bool TryGetLivePage(WeakReference<SettingsPage> pageReference, [NotNullWhen(true)] out SettingsPage? page)
    {
        if (pageReference.TryGetTarget(out page) && !page._isUnloaded)
        {
            return true;
        }

        page = null;
        return false;
    }

    private static async Task<long> GetCacheEntryCountAsync()
    {
        using var cacheService = new TranslationCacheService();
        return await cacheService.GetEntryCountAsync().ConfigureAwait(false);
    }

    private void InitializeSettingsTabs()
    {
        SettingsTabsHost.ItemsSource = _settingsTabs;
        SelectSettingsTab(SettingsTabId.General, resetScroll: false);
    }

    private void OnSettingsPageLoaded(object sender, RoutedEventArgs e)
        => AttachSettingsInteractionAnimations(SettingsContentRoot);

    private bool SettingsAnimationsEnabled
    {
        get
        {
#if WINUI_TEST
            if (string.Equals(
                Environment.GetEnvironmentVariable("EASYDICT_UIA_DISABLE_SETTINGS_ANIMATIONS"),
                "true",
                StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
#endif
            return _uiSettings.AnimationsEnabled;
        }
    }

    private void AttachSettingsInteractionAnimations(DependencyObject root)
    {
        if (!SettingsAnimationsEnabled) return;

        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            if (current is UIElement element && !_motionBoundElements.TryGetValue(element, out _))
            {
                _motionBoundElements.Add(element, new object());
                switch (element)
                {
                    case Button button:
                        button.PointerPressed += OnMotionPointerPressed;
                        button.PointerReleased += OnMotionPointerReleased;
                        button.PointerCaptureLost += OnMotionPointerCaptureLost;
                        button.KeyDown += OnMotionButtonKeyDown;
                        button.KeyUp += OnMotionButtonKeyUp;
                        break;
                    case ComboBox comboBox:
                        comboBox.DropDownOpened += OnMotionComboBoxDropDownOpened;
                        comboBox.DropDownClosed += OnMotionComboBoxDropDownClosed;
                        break;
                    case Expander expander:
                        expander.Expanding += OnMotionExpanderExpanding;
                        break;
                }
            }

            int childCount;
            try
            {
                childCount = VisualTreeHelper.GetChildrenCount(current);
            }
            catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
            {
                LogSettingsMotionFailure("ReadVisualChildren", current as UIElement, ex);
                continue;
            }

            for (var index = 0; index < childCount; index++)
            {
                try
                {
                    pending.Enqueue(VisualTreeHelper.GetChild(current, index));
                }
                catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
                {
                    LogSettingsMotionFailure("GetVisualChild", current as UIElement, ex);
                    break;
                }
            }
        }
    }

    private void OnMotionPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement element) AnimateScale(element, 0.975f, TimeSpan.FromMilliseconds(80), "ButtonPointerPress");
    }

    private void OnMotionPointerReleased(object sender, PointerRoutedEventArgs e)
        => RestoreMotionScale(sender, "ButtonPointerRelease");

    private void OnMotionPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => RestoreMotionScale(sender, "ButtonPointerCaptureLost");

    private void OnMotionButtonKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Enter or VirtualKey.Space && sender is UIElement element)
        {
            AnimateScale(element, 0.975f, TimeSpan.FromMilliseconds(80), "ButtonKeyboardPress");
        }
    }

    private void OnMotionButtonKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Enter or VirtualKey.Space) RestoreMotionScale(sender, "ButtonKeyboardRelease");
    }

    private void OnMotionComboBoxDropDownOpened(object? sender, object e)
    {
        if (sender is not UIElement element || !SettingsAnimationsEnabled) return;
        Visual? visual = null;
        try
        {
            visual = ElementCompositionPreview.GetElementVisual(element);
            visual.CenterPoint = new Vector3((float)element.ActualSize.X / 2, (float)element.ActualSize.Y / 2, 0);
            var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(180);
            animation.InsertKeyFrame(0, visual.Scale);
            animation.InsertKeyFrame(0.42f, new Vector3(1.018f, 1.018f, 1f), CreateSettingsEase(visual.Compositor));
            animation.InsertKeyFrame(1, Vector3.One, CreateSettingsEase(visual.Compositor));
            visual.StartAnimation(nameof(Visual.Scale), animation);
        }
        catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
        {
            ResetMotionVisual(visual, nameof(Visual.Scale), Vector3.One);
            LogSettingsMotionFailure("ComboBoxDropDownOpened", element, ex);
        }
    }

    private void OnMotionComboBoxDropDownClosed(object? sender, object e)
        => RestoreMotionScale(sender, "ComboBoxDropDownClosed");

    private void OnMotionExpanderExpanding(Expander sender, ExpanderExpandingEventArgs e)
    {
        if (sender is Expander { Content: UIElement content }) AnimateSettingsEntrance(content, "ExpanderExpanding");
    }

    private void RestoreMotionScale(object? sender, string operation)
    {
        if (sender is UIElement element) AnimateScale(element, 1f, TimeSpan.FromMilliseconds(150), operation);
    }

    private void AnimateScale(UIElement element, float scale, TimeSpan duration, string operation)
    {
        if (!SettingsAnimationsEnabled) return;
        Visual? visual = null;
        try
        {
            visual = ElementCompositionPreview.GetElementVisual(element);
            visual.CenterPoint = new Vector3((float)element.ActualSize.X / 2, (float)element.ActualSize.Y / 2, 0);
            var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.Duration = duration;
            animation.InsertKeyFrame(1, new Vector3(scale, scale, 1f), CreateSettingsEase(visual.Compositor));
            visual.StartAnimation(nameof(Visual.Scale), animation);
        }
        catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
        {
            ResetMotionVisual(visual, nameof(Visual.Scale), Vector3.One);
            LogSettingsMotionFailure(operation, element, ex);
        }
    }

    private void AnimateSettingsEntrance(UIElement element, string operation)
    {
        if (!SettingsAnimationsEnabled || element is not FrameworkElement { IsLoaded: true }) return;
        Visual? visual = null;
        var originalOffset = Vector3.Zero;
        try
        {
            visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            originalOffset = visual.Offset;
            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = TimeSpan.FromMilliseconds(240);
            opacity.InsertKeyFrame(0, 0f);
            opacity.InsertKeyFrame(1, 1f, CreateSettingsEase(compositor));
            var offset = compositor.CreateVector3KeyFrameAnimation();
            offset.Duration = TimeSpan.FromMilliseconds(300);
            offset.InsertKeyFrame(0, originalOffset + new Vector3(0, 5, 0));
            offset.InsertKeyFrame(1, originalOffset, CreateSettingsEase(compositor));
            visual.Opacity = 0;
            visual.Offset = originalOffset + new Vector3(0, 5, 0);
            visual.StartAnimation(nameof(Visual.Opacity), opacity);
            visual.StartAnimation(nameof(Visual.Offset), offset);
        }
        catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
        {
            ResetMotionVisual(visual, nameof(Visual.Opacity), 1f);
            ResetMotionVisual(visual, nameof(Visual.Offset), originalOffset);
            LogSettingsMotionFailure(operation, element, ex);
        }
    }

    private static void ResetMotionVisual(Visual? visual, string propertyName, object value)
    {
        if (visual is null) return;
        try
        {
            visual.StopAnimation(propertyName);
            switch (value)
            {
                case Vector3 vector:
                    if (propertyName == nameof(Visual.Scale)) visual.Scale = vector;
                    else if (propertyName == nameof(Visual.Offset)) visual.Offset = vector;
                    break;
                case float scalar when propertyName == nameof(Visual.Opacity):
                    visual.Opacity = scalar;
                    break;
            }
        }
        catch (Exception ex) when (!CrashDiagnostics.IsProcessFatal(ex))
        {
            CrashDiagnostics.LogException(
                $"SettingsPage.Motion.Reset.{propertyName}",
                ex,
                isTerminating: false,
                isHandled: true);
        }
    }

    private static void LogSettingsMotionFailure(string operation, UIElement? element, Exception exception)
    {
        var control = element switch
        {
            FrameworkElement { Name.Length: > 0 } frameworkElement => frameworkElement.Name,
            null => "<unavailable>",
            _ => element.GetType().FullName ?? element.GetType().Name
        };
        CrashDiagnostics.LogException(
            $"SettingsPage.Motion.{operation} control={control}",
            exception,
            isTerminating: false,
            isHandled: true);
    }

    private static CubicBezierEasingFunction CreateSettingsEase(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));

    private async void OnSettingsTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SettingsTabId tabId })
        {
            return;
        }

        try
        {
            await SelectSettingsTabAsync(tabId, resetScroll: true);
        }
        catch (Exception ex)
        {
            // Keep initialization/binding failures visible to the global error path.
            // The non-critical motion helpers catch their own failures and simply skip
            // that animation, so an exception here means the tab transition itself failed.
            CrashDiagnostics.LogException(
                $"SettingsPage.SelectTab tab={tabId}",
                ex,
                isTerminating: false,
                isHandled: false);
            throw;
        }
    }

    private void OnQuickStartFromAboutClick(object sender, RoutedEventArgs e)
    {
        QuickStartService.Open(QuickStartEntryPoint.About);
    }

    private async void OnGitHubStarSupportClick(object sender, RoutedEventArgs e)
    {
        if (!await GitHubSupportService.OpenAsync())
        {
            Debug.WriteLine("[Settings] Could not open GitHub support page.");
        }
    }

    private async void OnRateAppLinkClick(object sender, RoutedEventArgs e)
    {
        if (!await LaunchStoreRatingAsync(LaunchUriAsync))
        {
            Debug.WriteLine("[Settings] Could not open Microsoft Store rating page.");
        }
    }

    internal static async Task<bool> LaunchStoreRatingAsync(Func<Uri, Task<bool>> launchAsync)
    {
        ArgumentNullException.ThrowIfNull(launchAsync);

        if (await TryLaunchUriAsync(_storeReviewUri, launchAsync))
        {
            return true;
        }

        return await TryLaunchUriAsync(_storeProductPageUri, launchAsync);
    }

    private static Task<bool> LaunchUriAsync(Uri uri) => Launcher.LaunchUriAsync(uri).AsTask();

    private static async Task<bool> TryLaunchUriAsync(Uri uri, Func<Uri, Task<bool>> launchAsync)
    {
        try
        {
            return await launchAsync(uri);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Could not launch URI: {ex.Message}");
            return false;
        }
    }

    private void OnSettingsTabButtonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not SettingsTabItem tab)
        {
            return;
        }

        AutomationProperties.SetAutomationId(button, tab.AutomationId);
        AutomationProperties.SetName(button, tab.Label);
    }

    private async Task SelectSettingsTabAsync(SettingsTabId tabId, bool resetScroll)
    {
        if (_isUnloaded || _isTornDown)
        {
            return;
        }

        var switchVersion = ++_settingsTabSwitchVersion;
        var needsDeferredInitialization = _isInitialized && !IsSettingsTabReadyForImmediateSwitch(tabId);
        if (needsDeferredInitialization && IsSettingsTabContentAvailableForImmediateReveal(tabId))
        {
            ApplySettingsTabSelection(tabId, resetScroll);
            ShowSettingsTabSwitchProgress();

            await Task.Delay(SettingsTabSwitchIndicatorFrameDelayMs);
            if (_isUnloaded || _isTornDown || switchVersion != _settingsTabSwitchVersion)
            {
                return;
            }

            try
            {
                EnsureSettingsTabDataInitialized(tabId);
            }
            finally
            {
                if (switchVersion == _settingsTabSwitchVersion)
                {
                    HideSettingsTabSwitchProgress();
                }
            }

            return;
        }

        var showProgress = ShouldShowSettingsTabSwitchProgress(tabId);
        if (showProgress)
        {
            ShowSettingsTabSwitchProgress();
            if (RequiresSettingsTabSwitchPreRenderDelay(tabId))
            {
                await Task.Delay(SettingsTabSwitchIndicatorDelayMs);
            }
            else
            {
                await Task.Delay(SettingsTabSwitchIndicatorFrameDelayMs);
            }

            if (_isUnloaded || _isTornDown || switchVersion != _settingsTabSwitchVersion)
            {
                return;
            }
        }
        else
        {
            HideSettingsTabSwitchProgress();
        }

        try
        {
            SelectSettingsTab(tabId, resetScroll);
        }
        finally
        {
            if (showProgress && switchVersion == _settingsTabSwitchVersion)
            {
                HideSettingsTabSwitchProgress();
            }
        }
    }

    private bool ShouldShowSettingsTabSwitchProgress(SettingsTabId tabId)
    {
        if (!_isInitialized || _settingsTabs.FirstOrDefault(tab => tab.IsSelected)?.Id == tabId)
        {
            return false;
        }

        return !IsSettingsTabReadyForImmediateSwitch(tabId);
    }

    private bool RequiresSettingsTabSwitchPreRenderDelay(SettingsTabId tabId)
    {
        return !IsSettingsTabReadyForImmediateSwitch(tabId);
    }

    private bool IsSettingsTabReadyForImmediateSwitch(SettingsTabId tabId)
    {
        // Ask the mapping table instead of hard-coding Views: any tab that is deferred
        // (x:Load="False") reports null here until EnsureTabContentLoaded() inflates it.
        return _initializedSettingsTabData.Contains(tabId) && GetSettingsTabContent(tabId) is not null;
    }

    private bool IsSettingsTabContentAvailableForImmediateReveal(SettingsTabId tabId)
    {
        // Same invariant as above: the name promises "content can be shown right now",
        // so a deferred-but-not-yet-inflated tab must answer false.
        return GetSettingsTabContent(tabId) is not null;
    }

    private void ShowSettingsTabSwitchProgress()
    {
        if (SettingsTabSwitchRing is null)
        {
            return;
        }

        SettingsTabSwitchRing.Visibility = Visibility.Visible;
        SettingsTabSwitchRing.IsActive = true;
    }

    private void HideSettingsTabSwitchProgress()
    {
        if (SettingsTabSwitchRing is null)
        {
            return;
        }

        SettingsTabSwitchRing.IsActive = false;
        SettingsTabSwitchRing.Visibility = Visibility.Collapsed;
    }

    private void SelectSettingsTab(SettingsTabId tabId, bool resetScroll)
    {
        EnsureTabContentLoaded(tabId);
        if (_isInitialized)
        {
            EnsureSettingsTabDataInitialized(tabId);
        }

        ApplySettingsTabSelection(tabId, resetScroll);
    }

    private void ApplySettingsTabSelection(SettingsTabId tabId, bool resetScroll)
    {
        var previousTabId = _settingsTabs.FirstOrDefault(item => item.IsSelected)?.Id;
        foreach (var item in _settingsTabs)
        {
            item.IsSelected = item.Id == tabId;
        }

        GeneralTabContent.Visibility = tabId == SettingsTabId.General ? Visibility.Visible : Visibility.Collapsed;
        if (ServicesTabContent != null)
        {
            ServicesTabContent.Visibility = tabId == SettingsTabId.Services ? Visibility.Visible : Visibility.Collapsed;
        }
        if (ViewsTabContent != null)
        {
            ViewsTabContent.Visibility = tabId == SettingsTabId.Views ? Visibility.Visible : Visibility.Collapsed;
        }
        if (HotkeysTabContent != null)
        {
            HotkeysTabContent.Visibility = tabId == SettingsTabId.Hotkeys ? Visibility.Visible : Visibility.Collapsed;
        }
        if (PluginsTabContent != null)
        {
            PluginsTabContent.Visibility = tabId == SettingsTabId.Plugins ? Visibility.Visible : Visibility.Collapsed;
        }
        if (AdvancedTabContent != null)
        {
            AdvancedTabContent.Visibility = tabId == SettingsTabId.Advanced ? Visibility.Visible : Visibility.Collapsed;
        }
        if (LabsTabContent != null)
        {
            LabsTabContent.Visibility = tabId == SettingsTabId.Labs ? Visibility.Visible : Visibility.Collapsed;
        }
        if (LanguageTabContent != null)
        {
            LanguageTabContent.Visibility = tabId == SettingsTabId.Language ? Visibility.Visible : Visibility.Collapsed;
        }
        if (AboutTabContent != null)
        {
            AboutTabContent.Visibility = tabId == SettingsTabId.About ? Visibility.Visible : Visibility.Collapsed;
        }
        AutomationProperties.SetHelpText(MainScrollViewer, $"SelectedSettingsTab:{tabId}");

        if (resetScroll)
        {
            MainScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            SettingsDetailsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            _settingsDetailsOffset = _settingsStackedOffset = 0;
        }

        // Theme chrome is refreshed on actual theme changes and when lazy tab XAML is
        // first inflated. Visibility-toggle switches reuse those brushes; motion wiring is
        // attached only to the newly selected subtree and remains idempotent.
        if (previousTabId != tabId && GetSettingsTabContent(tabId) is { } selectedContent)
        {
            AttachSettingsInteractionAnimations(selectedContent);
            AnimateSettingsEntrance(selectedContent, "TabEntrance");
        }
        QueueSettingsTabRenderProbe(tabId);
    }

    private UIElement? GetSettingsTabContent(SettingsTabId tabId) => tabId switch
    {
        SettingsTabId.General => GeneralTabContent,
        SettingsTabId.Services => ServicesTabContent,
        SettingsTabId.Views => ViewsTabContent,
        SettingsTabId.Hotkeys => HotkeysTabContent,
        SettingsTabId.Plugins => PluginsTabContent,
        SettingsTabId.Advanced => AdvancedTabContent,
        SettingsTabId.Labs => LabsTabContent,
        SettingsTabId.Language => LanguageTabContent,
        SettingsTabId.About => AboutTabContent,
        _ => null
    };

    partial void QueueSettingsTabRenderProbe(SettingsTabId tabId);
    partial void CancelSettingsTabRenderProbe();

    private void EnsureTabContentLoaded(SettingsTabId tabId)
    {
        switch (tabId)
        {
            case SettingsTabId.Services when ServicesTabContent == null:
                // Services is x:Load="False": the generated field stays null and none of
                // its ~240 named controls exist until this first FindName call.
                FindName(nameof(ServicesTabContent));
                // These three initializers used to run from the constructor. They read
                // the Services visual tree, so they move here with the deferred subtree.
                InitializeServiceConfigurationHeaderIcons();
                InitializeAiProfilesEditor();
                InitializePasswordTailHints();
                ApplyLingueeAvailability();
                // Chrome only the newly inflated subtree. The rest of the page already
                // has its brushes; this is the same contract as Views/Plugins.
                if (ServicesTabContent is { } servicesContent)
                {
                    ApplyThemeChromeToSubtree(servicesContent);
                }
                // RegisterChangeHandlers()/ApplyLocalization() ran while these controls
                // were still null and skipped the Services-only subscriptions/strings.
                // When the page is already initialized (first click on Services, or a
                // save that inflates the tab), complete those now that controls exist.
                if (_changeHandlersRegistered)
                {
                    RegisterServicesChangeHandlers();
                }
                break;
            case SettingsTabId.Advanced when AdvancedTabContent == null:
                // Advanced is x:Load="False": OCR, layout detection, proxy, cache and
                // custom prompt controls do not exist until this FindName call.
                FindName(nameof(AdvancedTabContent));
                // Advanced owns the OCR password reveal button. The startup pass of
                // InitializePasswordTailHints ran while that button was still null.
                InitializePasswordTailHints();
                // Chrome only the newly inflated subtree, same contract as the other tabs.
                if (AdvancedTabContent is { } advancedContent)
                {
                    ApplyThemeChromeToSubtree(advancedContent);
                }
                // Handler registration ran while these controls were still null; attach
                // the Advanced-only subscriptions now that the tab exists.
                if (_changeHandlersRegistered)
                {
                    RegisterAdvancedChangeHandlers();
                }
                break;
            case SettingsTabId.Labs when LabsTabContent == null:
                // Labs is x:Load="False": Anki, hover lookup, tray icon and AI-refinement
                // preview controls do not exist until this FindName call.
                FindName(nameof(LabsTabContent));
                // The preview selector used to be initialized from the constructor while
                // all Labs controls were eagerly created. It reads those controls, so it
                // moves here with the deferred subtree.
                InitializeAiRefinementDemoPreview();
                // Chrome only the newly inflated subtree, same contract as the other tabs.
                if (LabsTabContent is { } labsContent)
                {
                    ApplyThemeChromeToSubtree(labsContent);
                }
                // Handler registration ran while these controls were still null; attach
                // the Labs-only subscriptions now that the tab exists.
                if (_changeHandlersRegistered)
                {
                    RegisterLabsChangeHandlers();
                }
                break;
            case SettingsTabId.Hotkeys when HotkeysTabContent == null:
                // Hotkeys is x:Load="False": its six AutoSuggestBoxes and toggles do not
                // exist until this FindName call.
                FindName(nameof(HotkeysTabContent));
                if (HotkeysTabContent is { } hotkeysContent)
                {
                    ApplyThemeChromeToSubtree(hotkeysContent);
                }
                // Handler registration ran while these controls were still null; attach
                // the Hotkeys-only subscriptions now that the tab exists.
                if (_changeHandlersRegistered)
                {
                    RegisterHotkeysChangeHandlers();
                }
                break;
            case SettingsTabId.About when AboutTabContent == null:
                // About is x:Load="False"; its links and version label are not created
                // during the initial SettingsPage XAML load. It needs no custom init or
                // change handlers: LoadSettings fills VersionText and ApplyLocalization
                // runs right after inflation.
                FindName(nameof(AboutTabContent));
                if (AboutTabContent is { } aboutContent)
                {
                    ApplyThemeChromeToSubtree(aboutContent);
                }
                break;
            case SettingsTabId.Language when LanguageTabContent == null:
                // Language is x:Load="False": the language preference combo boxes, the
                // available-languages grid and the UI language combo do not exist until
                // this FindName call. The grid/combos are filled by
                // EnsureSettingsTabDataInitialized(Language) right after inflation.
                FindName(nameof(LanguageTabContent));
                if (LanguageTabContent is { } languageContent)
                {
                    ApplyThemeChromeToSubtree(languageContent);
                }
                // Handler registration ran while these controls were still null; attach
                // the Language-only subscriptions now that the tab exists.
                if (_changeHandlersRegistered)
                {
                    RegisterLanguageChangeHandlers();
                }
                break;
            case SettingsTabId.Plugins when PluginsTabContent == null:
                FindName(nameof(PluginsTabContent));
                // These three populate methods have null guards and are otherwise only
                // called from LoadSettings' Plugins block, which already ran while this
                // subtree did not exist. Without them the tab inflates as an empty shell
                // (no plugin cards, no Text Actions rows). They also apply the localized
                // strings - see SettingsPage.BobPlugins.cs / SettingsPage.TextActions.cs.
                UpdateBobPluginsSummary();
                BuildInstalledBobPluginsConfigUI();
                BuildTextActionsUI();
                // Chrome last: style only the subtree that was just created.
                if (PluginsTabContent is { } pluginsContent)
                {
                    ApplyThemeChromeToSubtree(pluginsContent);
                }
#if DEBUG
                CrashDiagnostics.Log($"[SettingsLazy] plugins: INFLATED on demand (textActions={TextActionsPanel?.Children.Count ?? -1}, bobConfig={InstalledBobPluginsConfigPanel?.Children.Count ?? -1})");
#endif
                break;
            case SettingsTabId.Views when ViewsTabContent == null:
                FindName(nameof(ViewsTabContent));
                BindWindowServicePanels();
                ApplyWindowResultsLocalization(LocalizationService.Instance);
                // Chrome only the newly-inflated subtree; unrelated tabs already have
                // their brushes and must not be walked again here.
                if (ViewsTabContent is { } viewsContent)
                {
                    ApplyThemeChromeToSubtree(viewsContent);
                }
                break;
        }
    }

    private void ReleaseViewsTabContent()
    {
        if (ViewsTabContent == null)
        {
            return;
        }

        if (MainWindowServicesPanel != null)
        {
            MainWindowServicesPanel.ItemsSource = null;
        }

        if (MiniWindowServicesPanel != null)
        {
            MiniWindowServicesPanel.ItemsSource = null;
        }

        if (FixedWindowServicesPanel != null)
        {
            FixedWindowServicesPanel.ItemsSource = null;
        }

        UnloadObject(ViewsTabContent);
    }

    private bool ShouldLoadSettingsTab(SettingsTabId tabId, bool deferLazyTabData)
    {
        return !deferLazyTabData || _initializedSettingsTabData.Contains(tabId);
    }

    private void EnsureSettingsTabDataInitialized(SettingsTabId tabId)
    {
        if (_initializedSettingsTabData.Contains(tabId))
        {
            return;
        }

        var wasLoading = _isLoading;
        _isLoading = true;
        try
        {
        // Services is both x:Load-deferred and data-deferred. Saving initializes every
        // tab without selecting it, so inflate the lazy subtree before filling it.
        if (tabId == SettingsTabId.Services && ServicesTabContent == null)
        {
            EnsureTabContentLoaded(SettingsTabId.Services);
        }

        // Advanced is both x:Load-deferred and data-deferred. The Save path inflates it
        // without selecting it, so make sure its controls exist before filling them.
        if (tabId == SettingsTabId.Advanced && AdvancedTabContent == null)
        {
            EnsureTabContentLoaded(SettingsTabId.Advanced);
        }

        // Labs is both x:Load-deferred and data-deferred. The Save path inflates it
        // without selecting it, so make sure its controls exist before filling them.
        if (tabId == SettingsTabId.Labs && LabsTabContent == null)
        {
            EnsureTabContentLoaded(SettingsTabId.Labs);
        }

        // Hotkeys is both x:Load-deferred and data-deferred. The Save path inflates it
        // without selecting it, so make sure its controls exist before filling them.
        if (tabId == SettingsTabId.Hotkeys && HotkeysTabContent == null)
        {
            EnsureTabContentLoaded(SettingsTabId.Hotkeys);
        }

        // About is both x:Load-deferred and data-deferred. The Save path inflates it
        // without selecting it, so make sure its controls exist before filling them.
        if (tabId == SettingsTabId.About && AboutTabContent == null)
        {
            EnsureTabContentLoaded(SettingsTabId.About);
        }

        // Language is both x:Load-deferred and data-deferred. Its special block below
        // populates the language grid and combos, so inflate the subtree first (the
        // Save path can reach this without the user ever selecting the tab).
        if (tabId == SettingsTabId.Language && LanguageTabContent == null)
        {
            EnsureTabContentLoaded(SettingsTabId.Language);
        }

        // Views is both x:Load-deferred and data-deferred. Saving initializes every tab
        // without selecting it, so make sure its controls exist before filling them.
        if (tabId == SettingsTabId.Views && ViewsTabContent == null)
        {
            EnsureTabContentLoaded(SettingsTabId.Views);
        }

        // The old early `if (!_initializedSettingsTabData.Add(tabId))` marker is
        // replaced by a success-only Add after the data transaction below.
            if (tabId == SettingsTabId.Language)
            {
                PopulateLanguageCheckboxGrid();
                var loc = LocalizationService.Instance;
                PopulateSettingsLanguageCombo(FirstLanguageCombo, loc);
                PopulateSettingsLanguageCombo(SecondLanguageCombo, loc);
            }

            LoadSettingsForTab(tabId);
            if (tabId == SettingsTabId.Services && ServicesTabContent is { } servicesTab)
            {
                // LoadSettingsForTab creates dynamic MDX credential rows; chrome them too.
                ApplyThemeChromeToSubtree(servicesTab);
            }
            ApplyLocalization();

            if (tabId == SettingsTabId.Views)
            {
                BindWindowServicePanels();
                ApplyWindowResultsLocalization(LocalizationService.Instance);
            }

            if (tabId == SettingsTabId.Advanced)
            {
                QueueDeferredSettingsIo(_lifetimeCts.Token);
            }

            // Mark only after inflation, loading and subscriptions all succeeded.
            _initializedSettingsTabData.Add(tabId);
        }
        finally
        {
            _isLoading = wasLoading;
        }
    }

    private void LoadSettingsForTab(SettingsTabId tabId)
    {
        var initializedTabs = _initializedSettingsTabData.ToArray();
        _initializedSettingsTabData.Clear();
        _initializedSettingsTabData.Add(tabId);
        try
        {
            LoadSettings(deferLazyTabData: true);
        }
        finally
        {
            _initializedSettingsTabData.Clear();
            foreach (var initializedTab in initializedTabs)
            {
                _initializedSettingsTabData.Add(initializedTab);
            }
        }
    }

    private void EnsureAllSettingsTabDataInitialized()
    {
        foreach (var tabId in Enum.GetValues<SettingsTabId>())
        {
            EnsureSettingsTabDataInitialized(tabId);
        }
    }

    private void BindWindowServicePanels()
    {
        if (MainWindowServicesPanel != null)
        {
            MainWindowServicesPanel.ItemsSource = _mainWindowServices;
        }

        if (MiniWindowServicesPanel != null)
        {
            MiniWindowServicesPanel.ItemsSource = _miniWindowServices;
        }

        if (FixedWindowServicesPanel != null)
        {
            FixedWindowServicesPanel.ItemsSource = _fixedWindowServices;
        }
    }

    /// <summary>
    /// Apply localization to all UI elements using LocalizationService.
    /// NOTE: Service names (Google Translate, DeepL, etc.) remain in English.
    /// </summary>
    private void ApplyLocalization()
    {
        var loc = LocalizationService.Instance;
        HistoryPrivacyHeaderText.Text = loc.GetString("HistoryPrivacyTitle");
        HistoryEnabledToggle.Header = null;
        HistoryEnabledTitleText.Text = loc.GetString("HistoryEnabledLabel");
        AutomationProperties.SetName(HistoryEnabledToggle, HistoryEnabledTitleText.Text);
        HistoryPrivacyDescriptionText.Text = loc.GetString("HistoryPrivacyDescription");
        HistoryRetentionDaysBox.Header = null;
        HistoryRetentionTitleText.Text = loc.GetString("HistoryRetentionLabel");
        AutomationProperties.SetName(HistoryRetentionDaysBox, HistoryRetentionTitleText.Text);
        HistoryRetentionDescriptionText.Text = loc.GetString("HistoryRetentionDescription");
        ClearHistoryButton.Content = loc.GetString("HistoryClearLabel");

        // Main header
        if (SettingsHeaderText != null)
            SettingsHeaderText.Text = loc.GetString("Settings");
        SettingsSearchBox.PlaceholderText = loc.GetString("SettingsSearchPlaceholder");

        // The Enabled Services / International Services strings live inside the
        // x:Load-deferred Services subtree. Skip them until that subtree exists;
        // EnsureSettingsTabDataInitialized calls ApplyLocalization again after inflating it.
        if (ServicesTabContent is not null)
        {
            // Enabled Services section
            if (EnabledServicesHeaderText != null)
                EnabledServicesHeaderText.Text = loc.GetString("EnabledServices");
            if (EnabledServicesDescriptionText != null)
                EnabledServicesDescriptionText.Text = loc.GetString("EnabledServicesDescription");

            // International Services toggle
            EnableInternationalServicesHeaderText.Text = loc.GetString("EnableInternationalServices");
            if (EnableInternationalServicesDescriptionText != null)
                EnableInternationalServicesDescriptionText.Text = loc.GetString("EnableInternationalServicesDescription");
        }

        ApplyWindowResultsLocalization(loc);

        // Language Preferences and Available Languages controls belong to the
        // x:Load-deferred Language subtree. Skip these strings until it exists; the first
        // selection/save calls ApplyLocalization again right after inflating it.
        if (LanguageTabContent is not null)
        {
            // Language Preferences section
            if (LanguagePreferencesHeaderText != null)
                LanguagePreferencesHeaderText.Text = loc.GetString("LanguagePreferences");
            if (LanguagePreferencesDescriptionText != null)
                LanguagePreferencesDescriptionText.Text = loc.GetString("LanguagePreferencesDescription");

            FirstLanguageCombo.Header = loc.GetString("FirstLanguage");
            SecondLanguageCombo.Header = loc.GetString("SecondLanguage");
            AutoSelectTargetToggle.Header = loc.GetString("AutoSelectTargetLanguage");

            // First/Second Language combos are populated dynamically in
            // EnsureSettingsTabDataInitialized(Language) via PopulateSettingsLanguageCombo()

            // Available Languages section
            if (AvailableLanguagesHeaderText != null)
                AvailableLanguagesHeaderText.Text = loc.GetString("AvailableLanguages");
            if (AvailableLanguagesDescText != null)
                AvailableLanguagesDescText.Text = loc.GetString("AvailableLanguagesDesc");
        }

        // Service Configuration through Free Services (API keys, endpoints, provider
        // editors, local AI panels and their test buttons) all belong to the
        // x:Load-deferred Services subtree. The block is applied on first Services
        // selection/save, when EnsureTabContentLoaded has materialized the controls.
        if (ServicesTabContent is not null)
        {
        // Service Configuration section
        if (ServiceConfigurationHeaderText != null)
            ServiceConfigurationHeaderText.Text = loc.GetString("ServiceConfiguration");
        if (ServiceConfigurationDescriptionText != null)
            ServiceConfigurationDescriptionText.Text = loc.GetString("ServiceConfigurationDescription");

        // Local AI configuration
        if (WindowsLocalAITitleText != null)
            WindowsLocalAITitleText.Text = loc.GetString(LocalAIResources.UiKeys.Title);
        if (LocalAIProviderLabelText != null)
            LocalAIProviderLabelText.Text = loc.GetString(LocalAIResources.UiKeys.ProviderLabel);
        if (LocalAIProviderCombo != null)
            AutomationProperties.SetName(LocalAIProviderCombo, loc.GetString(LocalAIResources.UiKeys.ProviderAutomationName));
        if (LocalAIProviderAutoItem != null)
            LocalAIProviderAutoItem.Content = loc.GetString(LocalAIResources.ProviderKeys.Auto);
        if (LocalAIProviderWindowsAILabelText != null)
            LocalAIProviderWindowsAILabelText.Text = loc.GetString(LocalAIResources.ProviderKeys.WindowsAI);
        if (LocalAIProviderFoundryLocalLabelText != null)
            LocalAIProviderFoundryLocalLabelText.Text = loc.GetString(LocalAIResources.ProviderKeys.FoundryLocal);
        if (LocalAIProviderOpenVINOLabelText != null)
            LocalAIProviderOpenVINOLabelText.Text = loc.GetString(LocalAIResources.ProviderKeys.OpenVINO);

        var windowsAIRating = loc.GetString(LocalAIResources.RatingKeys.WindowsAI);
        var windowsAIRatingTip = loc.GetString(LocalAIResources.RatingTooltipKeys.WindowsAI);
        SetLocalAiRating(LocalAIProviderWindowsAIRatingText, windowsAIRating, windowsAIRatingTip);
        SetLocalAiRating(WindowsLocalAISectionRatingText, windowsAIRating, windowsAIRatingTip);

        var foundryLocalRating = loc.GetString(LocalAIResources.RatingKeys.FoundryLocal);
        var foundryLocalRatingTip = loc.GetString(LocalAIResources.RatingTooltipKeys.FoundryLocal);
        SetLocalAiRating(LocalAIProviderFoundryLocalRatingText, foundryLocalRating, foundryLocalRatingTip);
        SetLocalAiRating(FoundryLocalRatingText, foundryLocalRating, foundryLocalRatingTip);

        var openVinoRating = loc.GetString(LocalAIResources.RatingKeys.OpenVINO);
        var openVinoRatingTip = loc.GetString(LocalAIResources.RatingTooltipKeys.OpenVINO);
        SetLocalAiRating(LocalAIProviderOpenVINORatingText, openVinoRating, openVinoRatingTip);
        SetLocalAiRating(OpenVinoRatingText, openVinoRating, openVinoRatingTip);
        if (WindowsLocalAIDescriptionText != null)
            UpdateLocalAIProviderDescription();
        if (WindowsLocalAISectionTitleText != null)
            WindowsLocalAISectionTitleText.Text = loc.GetString(LocalAIResources.UiKeys.WindowsAISectionTitle);
        if (WindowsLocalAIPrepareButton != null)
            WindowsLocalAIPrepareButton.Content = loc.GetString(PhiSilicaResources.UiKeys.PrepareButton);
        if (WindowsLocalAIWindowsUpdateLink != null)
        {
            WindowsLocalAIWindowsUpdateLink.Content = loc.GetString(PhiSilicaResources.ProgressKeys.WindowsUpdateLink);
            WindowsLocalAIWindowsUpdateLink.NavigateUri = new Uri("ms-settings:windowsupdate");
        }
        if (FoundryLocalTitleText != null)
            FoundryLocalTitleText.Text = loc.GetString(FoundryLocalResources.UiKeys.ConfigTitle);
        if (FoundryLocalEndpointBox != null)
        {
            FoundryLocalEndpointBox.Header = loc.GetString(FoundryLocalResources.UiKeys.EndpointLabel);
            FoundryLocalEndpointBox.PlaceholderText = loc.GetString(FoundryLocalResources.UiKeys.EndpointPlaceholder);
        }
        if (FoundryLocalModelBox != null)
            FoundryLocalModelBox.Header = loc.GetString(FoundryLocalResources.UiKeys.ModelLabel);
        if (FoundryLocalStartButton != null)
            FoundryLocalStartButton.Content = loc.GetString(FoundryLocalResources.UiKeys.StartButton);
        if (FoundryLocalDescriptionText != null)
            FoundryLocalDescriptionText.Text = loc.GetString(FoundryLocalResources.UiKeys.ConfigDescription);
        if (FoundryLocalInstallLink != null)
        {
            FoundryLocalInstallLink.Content = loc.GetString(FoundryLocalResources.UiKeys.DocsLinkText);
            FoundryLocalInstallLink.NavigateUri = new Uri(FoundryLocalResources.InstallDocumentationUrl);
        }
        if (OpenVinoTitleText != null)
            OpenVinoTitleText.Text = loc.GetString(OpenVinoResources.UiKeys.ConfigTitle);
        if (OpenVinoDescriptionText != null)
            OpenVinoDescriptionText.Text = loc.GetString(OpenVinoResources.UiKeys.ConfigDescription);

        // Service configuration controls (API Keys, Endpoints, Models, etc.)
        DeepLFreeCheck.Content = loc.GetString("DeepLFreeOption");
        DeepLQualityCheck.Content = loc.GetString("DeepLQualityOption");
        DeepLDescriptionText.Text = loc.GetString("DeepLDescription");
        UpdateDeepLApiKeyRequirementUi();
        OpenAIKeyHeaderText.Text = loc.GetString("ApiKey");
        OpenAIEndpointBox.Header = loc.GetString("EndpointOptional");
        OpenAIModelCombo.Header = loc.GetString("Model");
        DeepSeekKeyHeaderText.Text = loc.GetString("ApiKey");
        DeepSeekModelCombo.Header = loc.GetString("Model");
        RefreshDeepSeekModelsButton.Content = loc.GetString("Refresh");
        GroqKeyHeaderText.Text = loc.GetString("ApiKey");
        GroqModelCombo.Header = loc.GetString("Model");
        ZhipuKeyHeaderText.Text = loc.GetString("ApiKey");
        ZhipuModelCombo.Header = loc.GetString("Model");
        RefreshZhipuModelsButton.Content = loc.GetString("Refresh");
        KimiKeyHeaderText.Text = loc.GetString("ApiKey");
        KimiModelCombo.Header = loc.GetString("Model");
        RefreshKimiModelsButton.Content = loc.GetString("Refresh");
        CopilotModelCombo.Header = loc.GetString("Model");
        GeminiKeyHeaderText.Text = loc.GetString("ApiKey");
        GeminiModelCombo.Header = loc.GetString("Model");
        CustomOpenAIKeyHeaderText.Text = loc.GetString("ApiKeyOptional");
        CustomOpenAIEndpointBox.Header = loc.GetString("EndpointRequired");
        CustomOpenAIModelBox.Header = loc.GetString("Model");
        OllamaEndpointBox.Header = loc.GetString("EndpointOptional");
        OllamaModelCombo.Header = loc.GetString("Model");
        OllamaPromptStyleCombo.Header = loc.GetString("OllamaPromptStyle");
        OllamaPromptStyleStandardItem.Content = loc.GetString("OllamaPromptStyle_Standard");
        OllamaPromptStyleConciseItem.Content = loc.GetString("OllamaPromptStyle_Concise");
        OllamaPromptStyleCustomItem.Content = loc.GetString("OllamaPromptStyle_Custom");
        OllamaCustomPromptBox.Header = loc.GetString("OllamaCustomPrompt");
        OllamaCustomPromptBox.PlaceholderText = loc.GetString("OllamaCustomPrompt_Placeholder");
        OpenRouterKeyHeaderText.Text = loc.GetString("ApiKey");
        OpenRouterModelCombo.Header = loc.GetString("Model");
        OpenRouterDescriptionText.Text = loc.GetString("OpenRouterDescription");
        OpenRouterFreeModelsBadgeText.Text = loc.GetString("FreeModelsBadge");
        OpenRouterGetKeyLink.Content = loc.GetString("GetApiKeyLink");
        OpenRouterGetKeyLink.NavigateUri = new Uri(OpenRouterService.SignUpUrl);
        RefreshOpenRouterModelsButton.Content = loc.GetString("Refresh");
        OrcaRouterKeyHeaderText.Text = loc.GetString("ApiKey");
        OrcaRouterModelCombo.Header = loc.GetString("Model");
        OrcaRouterDescriptionText.Text = loc.GetString("OrcaRouterDescription");
        OrcaRouterFreeModelsBadgeText.Text = loc.GetString("FreeModelsBadge");
        OrcaRouterGetKeyLink.Content = loc.GetString("GetApiKeyReferralLink");
        OrcaRouterGetKeyLink.NavigateUri = new Uri(OrcaRouterService.ReferralUrl);
        RefreshOrcaRouterModelsButton.Content = loc.GetString("Refresh");
        ApplyOrcaRouterSignInLocalization(loc);
        DoubaoKeyHeaderText.Text = loc.GetString("ApiKey");
        DoubaoEndpointBox.Header = loc.GetString("EndpointOptional");
        DoubaoModelBox.Header = loc.GetString("Model");
        CaiyunKeyHeaderText.Text = loc.GetString("ApiKey");
        NiuTransKeyHeaderText.Text = loc.GetString("ApiKey");
        VolcanoAccessKeyIdHeaderText.Text = loc.GetString("VolcanoAccessKeyId");
        VolcanoSecretAccessKeyHeaderText.Text = loc.GetString("VolcanoSecretAccessKey");
        YoudaoAppKeyHeaderText.Text = loc.GetString("AppKey");
        YoudaoAppSecretHeaderText.Text = loc.GetString("AppSecret");
        YoudaoUseOfficialApiToggle.Header = loc.GetString("UseOfficialApi");
        YoudaoUseOfficialApiToggle.OnContent = loc.GetString("OfficialApi");
        YoudaoUseOfficialApiToggle.OffContent = loc.GetString("WebFree");
        ClaudeCodeEnabledToggle.Header = loc.GetString("ClaudeCode_EnableToggle");
        ClaudeCodeModelCombo.Header = loc.GetString("Model");
        RefreshClaudeCodeModelsButton.Content = loc.GetString("Refresh");
        ClaudeCodeExecutablePathBox.Header = loc.GetString("AgentCli_ExecutablePath");
        ClaudeCodeExecutablePathBox.PlaceholderText = loc.GetString("AgentCli_AutomaticDiscovery");
        BrowseClaudeCodeExecutableButton.Content = loc.GetString("Browse");
        ClaudeCodeDescriptionText.Text = loc.GetString("ClaudeCode_Description");
        ClaudeCodeInstallLink.Content = loc.GetString("AgentCli_InstallLinkText");
        ClaudeCodeInstallLink.NavigateUri = new Uri(ClaudeCodeService.InstallDocumentationUrl);
        CodexEnabledToggle.Header = loc.GetString("Codex_EnableToggle");
        CodexModelCombo.Header = loc.GetString("Model");
        CodexModelCombo.PlaceholderText = loc.GetString("Codex_ModelPlaceholder");
        RefreshCodexModelsButton.Content = loc.GetString("Refresh");
        CodexReasoningEffortCombo.Header = loc.GetString("Codex_ReasoningEffort");
        CodexEffortDefaultItem.Content = loc.GetString("Codex_EffortDefault");
        CodexDescriptionText.Text = loc.GetString("Codex_Description");
        CodexInstallLink.Content = loc.GetString("AgentCli_InstallLinkText");
        CodexInstallLink.NavigateUri = new Uri(CodexCliService.InstallDocumentationUrl);

        // Refresh button for Ollama
        RefreshOllamaButton.Content = loc.GetString("Refresh");

        // Test buttons for all services
        var testButtonText = loc.GetString("Test");
        TestDeepLButton.Content = testButtonText;
        TestOpenAIButton.Content = testButtonText;
        TestDeepSeekButton.Content = testButtonText;
        TestGroqButton.Content = testButtonText;
        TestZhipuButton.Content = testButtonText;
        TestKimiButton.Content = testButtonText;
        TestCopilotButton.Content = testButtonText;
        TestGeminiButton.Content = testButtonText;
        TestCustomOpenAIButton.Content = testButtonText;
        TestOllamaButton.Content = testButtonText;
        TestOpenRouterButton.Content = testButtonText;
        TestOrcaRouterButton.Content = testButtonText;
        TestDoubaoButton.Content = testButtonText;
        TestCaiyunButton.Content = testButtonText;
        TestNiuTransButton.Content = testButtonText;
        TestVolcanoButton.Content = testButtonText;
        TestClaudeCodeButton.Content = testButtonText;
        TestCodexButton.Content = testButtonText;

        // Free Services section
        if (FreeServicesHeaderText != null)
            FreeServicesHeaderText.Text = loc.GetString("FreeServicesTitle");
        if (FreeServicesDescriptionText != null)
            FreeServicesDescriptionText.Text = loc.GetString("FreeServicesDescription");
        }

        // CJK Font through HTTP Proxy (and the OCR/layout-detection helpers below) live
        // in the x:Load-deferred Advanced subtree. Skip these segments until it exists;
        // EnsureSettingsTabDataInitialized calls ApplyLocalization again after inflating it.
        if (AdvancedTabContent is not null)
        {
        // CJK Font section
        if (CjkFontHeaderText != null)
            CjkFontHeaderText.Text = loc.GetString("CjkFont_Title");
        if (CjkFontDescriptionText != null)
            CjkFontDescriptionText.Text = loc.GetString("CjkFont_Description");
        CjkFontDownloadButton.Content = loc.GetString("CjkFont_Download");
        CjkFontDeleteButton.Content = loc.GetString("CjkFont_Delete");
        if (CjkFontNoteText != null)
            CjkFontNoteText.Text = loc.GetString("CjkFont_Note");

        // Formula Detection section
        if (FormulaDetectionHeaderText != null)
            FormulaDetectionHeaderText.Text = loc.GetString("FormulaDetection_Title");
        if (FormulaDetectionDescriptionText != null)
            FormulaDetectionDescriptionText.Text = loc.GetString("FormulaDetection_Description");
        FormulaFontPatternBox.Header = loc.GetString("FormulaDetection_FontPattern");
        FormulaCharPatternBox.Header = loc.GetString("FormulaDetection_CharPattern");
        if (FormulaDetectionNoteText != null)
            FormulaDetectionNoteText.Text = loc.GetString("FormulaDetection_Note");

        // Translation Cache section
        if (TranslationCacheHeaderText != null)
            TranslationCacheHeaderText.Text = loc.GetString("TranslationCache_Title");
        if (TranslationCacheDescriptionText != null)
            TranslationCacheDescriptionText.Text = loc.GetString("TranslationCache_Description");
        TranslationCacheToggle.Header = loc.GetString("TranslationCache_Title");
        ClearCacheButton.Content = loc.GetString("TranslationCache_Clear");
        if (TranslationCacheNoteText != null)
            TranslationCacheNoteText.Text = loc.GetString("TranslationCache_Note");

        // Custom Prompt section
        if (CustomPromptHeaderText != null)
            CustomPromptHeaderText.Text = loc.GetString("CustomPrompt_Title");
        if (CustomPromptDescriptionText != null)
            CustomPromptDescriptionText.Text = loc.GetString("CustomPrompt_Description");
        CustomPromptBox.Header = loc.GetString("CustomPrompt_Title");
        if (CustomPromptNoteText != null)
            CustomPromptNoteText.Text = loc.GetString("CustomPrompt_Note");

        // HTTP Proxy section
        if (HttpProxyHeaderText != null)
            HttpProxyHeaderText.Text = loc.GetString("HttpProxy");

        ProxyEnabledToggle.Header = loc.GetString("UseHttpProxy");
        ProxyUriBox.Header = loc.GetString("ProxyUrl");
        ProxyBypassLocalToggle.Header = loc.GetString("BypassProxyForLocalhost");
        ProxyBypassChinaToggle.Header = loc.GetString("BypassProxyForChinaMainland");
        }

        // Toggle switch On/Off content (override system locale defaults)
        var toggleOn = loc.GetString("ToggleOn");
        var toggleOff = loc.GetString("ToggleOff");
        if (LanguageTabContent is not null)
        {
            AutoSelectTargetToggle.OnContent = toggleOn;
            AutoSelectTargetToggle.OffContent = toggleOff;
        }
        if (ServicesTabContent is not null)
        {
            EnableInternationalServicesToggle.OnContent = toggleOn;
            EnableInternationalServicesToggle.OffContent = toggleOff;
        }
        if (AdvancedTabContent is not null)
        {
            ProxyEnabledToggle.OnContent = toggleOn;
            ProxyEnabledToggle.OffContent = toggleOff;
            ProxyBypassLocalToggle.OnContent = toggleOn;
            ProxyBypassLocalToggle.OffContent = toggleOff;
            ProxyBypassChinaToggle.OnContent = toggleOn;
            ProxyBypassChinaToggle.OffContent = toggleOff;
            TranslationCacheToggle.OnContent = toggleOn;
            TranslationCacheToggle.OffContent = toggleOff;
        }
        MinimizeToTrayToggle.OnContent = toggleOn;
        MinimizeToTrayToggle.OffContent = toggleOff;
        MinimizeToTrayOnStartupToggle.OnContent = toggleOn;
        MinimizeToTrayOnStartupToggle.OffContent = toggleOff;
        ClipboardMonitorToggle.OnContent = toggleOn;
        ClipboardMonitorToggle.OffContent = toggleOff;
        MouseSelectionTranslateToggle.OnContent = toggleOn;
        MouseSelectionTranslateToggle.OffContent = toggleOff;
        if (LabsTabContent is not null)
        {
            AiContextLabToggle.OnContent = AiWordRefinementLabToggle.OnContent = toggleOn;
            AiContextLabToggle.OffContent = AiWordRefinementLabToggle.OffContent = toggleOff;
            AnkiEnabledToggle.OnContent = AnkiQuickAddToggle.OnContent = toggleOn;
            AnkiEnabledToggle.OffContent = AnkiQuickAddToggle.OffContent = toggleOff;
            HoverWordLookupToggle.OnContent = toggleOn;
            HoverWordLookupToggle.OffContent = toggleOff;
            HoverWordLookupOcrFallbackToggle.OnContent = toggleOn;
            HoverWordLookupOcrFallbackToggle.OffContent = toggleOff;
        }
        AlwaysOnTopToggle.OnContent = toggleOn;
        AlwaysOnTopToggle.OffContent = toggleOff;
        LaunchAtStartupToggle.OnContent = toggleOn;
        LaunchAtStartupToggle.OffContent = toggleOff;
        if (AdvancedTabContent is not null)
        {
            OcrEnableThinkingToggle.OnContent = toggleOn;
            OcrEnableThinkingToggle.OffContent = toggleOff;
        }

        // Hotkeys section controls are x:Load="False" and skipped until the tab is inflated.
        if (HotkeysTabContent is not null)
        {
            if (HotkeysHeaderText != null)
                HotkeysHeaderText.Text = loc.GetString("Hotkeys");
            if (HotkeysDescriptionText != null)
                HotkeysDescriptionText.Text = loc.GetString("HotkeysDescription");

            ShowHotkeyBox.Header = loc.GetString("ShowWindow");
            TranslateHotkeyBox.Header = loc.GetString("TranslateSelection");
            ShowMiniHotkeyBox.Header = loc.GetString("ShowMiniWindow");
            ShowFixedHotkeyBox.Header = loc.GetString("ShowFixedWindow");
            OcrTranslateHotkeyBox.Header = loc.GetString("OcrScreenshotTranslate");
            SilentOcrHotkeyBox.Header = loc.GetString("SilentOcr");
        }

        // About section controls are x:Load="False" and skipped until the tab is inflated.
        if (AboutTabContent is not null)
        {
            if (AboutHeaderText != null)
                AboutHeaderText.Text = loc.GetString("About");
            if (IssueFeedbackLink != null)
                IssueFeedbackLink.Content = loc.GetString("IssueFeedback");
            if (GitHubRepositoryLink != null)
                GitHubRepositoryLink.Content = loc.GetStringOrDefault("GitHubStarSupport", "GitHub Star - Support Easydict");
            if (RateAppLink != null)
            {
                RateAppLink.Content = loc.GetString("RateApp");
                RateAppLink.Visibility = EasydictConditions.CanRateApp
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }


        // Save Settings button
        SaveButton.Content = loc.GetString("SaveSettings");

        UpdateSettingsTabLabels(loc);

        // App Theme
        AppThemeCombo.Header = loc.GetString("AppTheme");
        if (AppThemeDescriptionText != null)
            AppThemeDescriptionText.Text = loc.GetString("AppThemeDescription");

        // Localize Theme ComboBox items
        if (AppThemeCombo.Items.Count >= 3)
        {
            ((ComboBoxItem)AppThemeCombo.Items[0]).Content = loc.GetString("ThemeSystem");
            ((ComboBoxItem)AppThemeCombo.Items[1]).Content = loc.GetString("ThemeLight");
            ((ComboBoxItem)AppThemeCombo.Items[2]).Content = loc.GetString("ThemeDark");
            if (AppThemeCombo.Items.Count >= 4)
            {
                var minimalText = loc.GetString("ThemeMinimal");
                ((ComboBoxItem)AppThemeCombo.Items[3]).Content =
                    string.IsNullOrWhiteSpace(minimalText) || minimalText == "ThemeMinimal"
                        ? "Minimal"
                        : minimalText;
            }
        }

        // Help icon tooltips (the first two icons live in the deferred Services subtree)
        if (ServicesTabContent is not null)
        {
            ToolTipService.SetToolTip(EnabledServicesHelpIcon, loc.GetString("EnabledServicesHelpTip"));
            ToolTipService.SetToolTip(ServiceConfigHelpIcon, loc.GetString("ServiceConfigHelpTip"));
        }
        if (HotkeysTabContent is not null)
        {
            ToolTipService.SetToolTip(HotkeysHelpIcon, loc.GetString("HotkeysHelpTip"));
        }

        // Behavior, TTS, UI Language (General tab); OCR + Layout Detection (Advanced tab)
        ApplyBehaviorLocalization(loc);
        ApplyTtsLocalization(loc);
        if (LanguageTabContent is not null)
        {
            ApplyUILanguageLocalization(loc);
        }
        if (AdvancedTabContent is not null)
        {
            ApplyOcrLocalization(loc);
            ApplyLayoutDetectionLocalization(loc);
        }
        ApplyPasswordRevealLocalization(loc);
        if (ServicesTabContent is not null)
        {
            ApplyAiProfileEditorLocalization();
        }
    }

    private static void SetLocalAiRating(TextBlock? ratingText, string rating, string tooltip)
    {
        if (ratingText == null)
        {
            return;
        }

        ratingText.Text = rating;
        ToolTipService.SetToolTip(ratingText, tooltip);
    }

    private void ApplyTtsLocalization(LocalizationService loc)
    {
        TtsSettingsHeaderText.Text = loc.GetString("TtsSettingsHeader");
        TtsSpeedLabelText.Text = loc.GetString("TtsSpeedLabel");
        AutoPlayTranslationToggle.Header = loc.GetString("AutoPlayTranslation");
        TtsVoiceLabelText.Text = loc.GetString("TtsVoiceLabel");
        AutomationProperties.SetName(TtsVoiceCombo, TtsVoiceLabelText.Text);
        TtsVoicePreviewButtonText.Text = loc.GetString("TtsVoicePreviewButton");
        AutomationProperties.SetName(TtsVoicePreviewButton, TtsVoicePreviewButtonText.Text);
        var voiceRefreshText = loc.GetString("TtsVoiceRefreshTooltip");
        ToolTipService.SetToolTip(TtsVoiceRefreshButton, voiceRefreshText);
        AutomationProperties.SetName(TtsVoiceRefreshButton, voiceRefreshText);
    }

    private void ApplyBehaviorLocalization(LocalizationService loc)
    {
        BehaviorHeaderText.Text = loc.GetString("Behavior");
        MinimizeToTrayToggle.Header = loc.GetString("MinimizeToTray");
        MinimizeToTrayOnStartupToggle.Header = loc.GetString("MinimizeToTrayOnStartup");
        ClipboardMonitorToggle.Header = loc.GetString("MonitorClipboard");
        MouseSelectionTranslateToggle.Header = loc.GetString("MouseSelectionTranslate");
        MouseSelectionExcludedAppsBox.Header = loc.GetString("ExcludedApps");
        MouseSelectionExcludedAppsBox.PlaceholderText = loc.GetString("ExcludedAppsPlaceholder");
        MouseSelectionExcludedAppsDescriptionText.Text = loc.GetString("ExcludedAppsDescription");
        MouseSelectionGameExcludedAppsBox.Header = loc.GetString("GameExcludedApps");
        MouseSelectionGameExcludedAppsDescriptionText.Text = loc.GetString("GameExcludedAppsDescription");
        MouseSelectionCopyAllowedAppsBox.Header = loc.GetString("CopyAllowedApps");
        MouseSelectionCopyAllowedAppsDescriptionText.Text = loc.GetString("CopyAllowedAppsDescription");
        // Hover word lookup, Anki, tray icon and AI-refinement controls live in the
        // x:Load-deferred Labs subtree. Skip their strings until it exists; the first
        // selection/save calls ApplyLocalization again right after inflating it.
        if (LabsTabContent is not null)
        {
        HoverWordLookupToggle.Header = loc.GetString("HoverWordLookup");
        HoverWordLookupModifierLabel.Text = loc.GetString("HoverWordLookupModifier");
        HoverWordLookupTriggerDescriptionRun.Text = " " + loc.GetString("HoverWordLookupTriggerDescription");
        AutomationProperties.SetName(HoverWordLookupModifierCombo, loc.GetString("HoverWordLookupModifier"));
        HoverWordLookupModifierNoneItem.Content = loc.GetString("HoverWordLookupModifierNone");
        HoverWordLookupModifierCtrlItem.Content = loc.GetString("HoverWordLookupModifierCtrl");
        HoverWordLookupModifierShiftItem.Content = loc.GetString("HoverWordLookupModifierShift");
        HoverWordLookupModifierAltItem.Content = loc.GetString("HoverWordLookupModifierAlt");
        HoverWordLookupServiceCombo.Header = loc.GetString("HoverWordLookupService");
        if (_hoverWordLookupServiceAutoItem != null)
            _hoverWordLookupServiceAutoItem.Content = loc.GetString("HoverWordLookupServiceAuto");
        HoverWordLookupOcrFallbackToggle.Header = loc.GetString("HoverWordLookupOcrFallback");
        HoverWordLookupDescriptionText.Text = loc.GetString("HoverWordLookupDescription");
        HoverWordLookupDelayLabel.Text = loc.GetString("HoverWordLookupDelay");
        HoverWordLookupAdvancedExpander.Header = loc.GetString("HoverWordLookupAdvanced");
        AutomationProperties.SetName(HoverWordLookupDelaySlider, loc.GetString("HoverWordLookupDelay"));
        HoverWordLookupDelayDescriptionText.Text = loc.GetString("HoverWordLookupDelayDescription");
        }
        AlwaysOnTopToggle.Header = loc.GetString("AlwaysOnTop");
        CompactModeToggle.Header = loc.GetString("CompactMode");
        CompactModeDescriptionText.Text = loc.GetString("CompactModeDescription");
        ResultFontSizeLabel.Text = loc.GetString("ResultFontSize");
        ResultFontSizeDescriptionText.Text = loc.GetString("ResultFontSizeDescription");
        PhoneticFontSizeLabel.Text = loc.GetString("PhoneticFontSize");
        PhoneticFontSizeDescriptionText.Text = loc.GetString("PhoneticFontSizeDescription");
        QuickActionsHeaderText.Text = loc.GetString("QuickActionsHeader");
        ShowOcrButtonToggle.Header = loc.GetString("ShowOcrButton");
        ShowPinButtonToggle.Header = loc.GetString("ShowPinButton");
        ShowSourcePlayButtonToggle.Header = loc.GetString("ShowSourcePlayButton");
        ShowSwapButtonToggle.Header = loc.GetString("ShowSwapButton");
        LaunchAtStartupToggle.Header = loc.GetString("LaunchAtStartup");
        HideEmptyServiceResultsToggle.Header = loc.GetString("HideEmptyServiceResults");
        MarkdownResultRenderingToggle.Header = loc.GetString("MarkdownResultRenderingEnabled");
        EnableLocalDictionarySuggestionsLabelText.Text = loc.GetString("EnableLocalDictionarySuggestions");
        AutomationProperties.SetName(EnableLocalDictionarySuggestionsToggle, loc.GetString("EnableLocalDictionarySuggestions"));
        AppIconLabelText.Text = loc.GetString("AppIconLabel");
        AppIconDescriptionText.Text = loc.GetString("AppIconDescription");
        AutomationProperties.SetName(AppIconCombo, AppIconLabelText.Text);
        CloseToBackgroundLabelText.Text = loc.GetString("CloseToBackground");
        AutomationProperties.SetName(CloseToBackgroundToggle, CloseToBackgroundLabelText.Text);
        if (LabsTabContent is not null)
        {
        AnkiEnabledToggle.Header = loc.GetStringOrDefault("AnkiEnabled", "AnkiConnect");
        AnkiQuickAddToggle.Header = loc.GetStringOrDefault("AnkiQuickAdd", "Quick add (skip preview)");
        AnkiConfigureButton.Content = loc.GetStringOrDefault("AnkiConfigure", "Configure Anki");
        AnkiPreferredActionCombo.Header = loc.GetStringOrDefault("AnkiPreferredAction", "Preferred button");
        AnkiPreferredFavoriteItem.Content = loc.GetStringOrDefault("AnkiPreferredFavorite", "Favorite");
        AnkiPreferredAnkiItem.Content = loc.GetStringOrDefault("AnkiPreferredAnki", "Add to Anki");
        AnkiTargetPolicyCombo.Header = loc.GetStringOrDefault("AnkiTargetPolicy", "Deck and note type");
        AnkiUseDefaultItem.Content = loc.GetStringOrDefault("AnkiUseDefault", "Always use defaults");
        AnkiUseLastItem.Content = loc.GetStringOrDefault("AnkiUseLast", "Remember last used");
        LabsHeaderText.Text = loc.GetString("SettingsTab_Labs");
        LabsDescriptionText.Text = loc.GetString("SettingsTab_Labs_Tooltip");
        AiContextLabToggle.Header = loc.GetStringOrDefault("AiContextLabHeader", "Add translation context");
        AutomationProperties.SetName(AiContextLabToggle, AiContextLabToggle.Header?.ToString() ?? string.Empty);
        AiContextLabDescriptionText.Text = loc.GetStringOrDefault(
            "AiContextLabDescription",
            "Add instructions to revise a translation using the same AI service.");
        AiWordRefinementLabToggle.Header = loc.GetStringOrDefault("AiWordRefinementLabHeader", "Word-level alternatives");
        AutomationProperties.SetName(AiWordRefinementLabToggle, AiWordRefinementLabToggle.Header?.ToString() ?? string.Empty);
        AiWordRefinementLabDescriptionText.Text = loc.GetStringOrDefault(
            "AiWordRefinementLabDescription",
            "Ask the AI service for word alternatives after translation completes. This makes an additional model request.");
        AiRefinementDemoHeaderText.Text = loc.GetStringOrDefault("AiRefinementDemoHeader", "Interactive AI refinement preview");
        AiRefinementDemoDescriptionText.Text = loc.GetStringOrDefault(
            "AiRefinementDemoDescription",
            "This preview uses fixed local data. It does not call a model or translation service.");
        AiRefinementDemoOpenButton.Content = loc.GetStringOrDefault("AiRefinementDemoOpen", "Open interactive preview");
        AiRefinementDemoServiceLabelText.Text = loc.GetStringOrDefault("AiRefinementDemoServiceLabel", "Preview service");
        AiRefinementDemoAiServiceItem.Content = loc.GetStringOrDefault("AiRefinementDemoAiService", "AI demo (offline)");
        AiRefinementDemoStandardServiceItem.Content = loc.GetStringOrDefault("AiRefinementDemoStandardService", "Google Translate (offline)");
        AiRefinementDemoRunButton.Content = loc.GetStringOrDefault("AiRefinementDemoRun", "Run demo translation");
        AiRefinementDemoCloseButton.Content = loc.GetStringOrDefault("AiRefinementDemoClose", "Close preview");
        AiRefinementDemoResultCard.RefreshAiRefinementDemoLocalization();
        var trayIconLabel = loc.GetString("TrayIcon");
        TrayIconLabelText.Text = trayIconLabel;
        AutomationProperties.SetName(TrayIconOptions, trayIconLabel);
        TrayIconDescriptionText.Text = loc.GetString("TrayIconDescription");
        SetTrayIconOptionLabel(TrayIconDefaultOption, TrayIconDefaultCaption, loc.GetString("TrayIconDefault"));
        SetTrayIconOptionLabel(TrayIconEOption, TrayIconECaption, loc.GetString("TrayIconE"));
        SetTrayIconOptionLabel(TrayIconAjpOption, TrayIconAjpCaption, loc.GetString("TrayIconAjp"));
        SetTrayIconOptionLabel(TrayIconWenOption, TrayIconWenCaption, loc.GetString("TrayIconWen"));
        UpdateTrayIconOptions();
        }
        MouseSelectionPopDelayLabel.Text = loc.GetString("MouseSelectionPopDelay");
        MouseSelectionPopDelayDescriptionText.Text = loc.GetString("MouseSelectionPopDelayDescription");
    }

    private void ApplyUILanguageLocalization(LocalizationService loc)
    {
        UILanguageCombo.Header = loc.GetString("UILanguage");
        UILanguageDescriptionText.Text = loc.GetString("UILanguageDescription");
    }

    private void ApplyOcrLocalization(LocalizationService loc)
    {
        OcrSettingsHeaderText.Text = loc.GetString("OcrSettingsHeader");
        OcrEngineCombo.Header = loc.GetString("OcrEngine");
        OcrEngineNativeItem.Content = loc.GetString("OcrEngineNative");
        OcrEngineCustomApiItem.Content = loc.GetString("OcrEngineCustomApi");
        OcrEnginePpOcrV6Item.Content = loc.GetString("PpOcrV6EngineLocal");
        OcrApiKeyHeaderText.Text = loc.GetString("OcrApiKey");
        OcrEndpointBox.Header = loc.GetString("OcrEndpoint");
        OcrModelBox.Header = loc.GetString("OcrModel");
        OcrSystemPromptBox.Header = loc.GetString("OcrSystemPrompt");
        OcrEnableThinkingToggle.Header = loc.GetString("OcrEnableThinking");
        OcrEnableThinkingDescriptionText.Text = loc.GetString("OcrEnableThinkingDescription");
        TestOcrConnectionButton.Content = loc.GetString("TestOcrConnection");
        OcrTestStatusBox.Header = loc.GetString("OcrTestResult");
        PpOcrV6ModelCombo.Header = loc.GetString("PpOcrV6ModelLabel");
        PpOcrV6DownloadButton.Content = loc.GetString("PpOcrV6ActionDownload");
        PpOcrV6ThreadCountBox.Header = loc.GetString("PpOcrV6CpuThreads");
        PpOcrV6GpuToggle.Header = loc.GetString("PpOcrV6UseGpu");
        PpOcrV6FallbackToggle.Header = loc.GetString("PpOcrV6Fallback");
        PpOcrV6TestButton.Content = loc.GetString("PpOcrV6TestButton");
        PpOcrV6TestStatusBox.Header = loc.GetString("OcrTestResult");
    }

    private void ApplyPasswordRevealLocalization(LocalizationService loc)
    {
        foreach (var button in GetPasswordRevealButtons())
        {
            UpdatePasswordRevealButtonState(button, loc);
        }
    }

    private IEnumerable<Button> GetPasswordRevealButtons()
    {
        // Every button except OcrApiKeyRevealButton lives in the x:Load-deferred
        // Services subtree. Its generated field (and the buttons' own fields) are null
        // until that tab is inflated, so callers must only see buttons that exist.
        Button?[] revealButtons =
        [
            DeepLKeyRevealButton,
            OpenAIKeyRevealButton,
            DeepSeekKeyRevealButton,
            GroqKeyRevealButton,
            ZhipuKeyRevealButton,
            KimiKeyRevealButton,
            GeminiKeyRevealButton,
            CustomOpenAIKeyRevealButton,
            OpenRouterKeyRevealButton,
            OrcaRouterKeyRevealButton,
            DoubaoKeyRevealButton,
            CaiyunKeyRevealButton,
            NiuTransKeyRevealButton,
            VolcanoAccessKeyIdRevealButton,
            VolcanoSecretAccessKeyRevealButton,
            YoudaoAppKeyRevealButton,
            YoudaoAppSecretRevealButton,
            OcrApiKeyRevealButton
        ];

        foreach (var button in revealButtons)
        {
            if (button is null)
            {
                continue;
            }

            yield return button;
        }
    }

    private void InitializePasswordTailHints()
    {
        foreach (var button in GetPasswordRevealButtons())
        {
            if (button is null
                || button.Tag is not PasswordBox passwordBox
                || _passwordTailHints.ContainsKey(passwordBox)
                || passwordBox.Parent is not Grid grid)
            {
                continue;
            }

            var hintText = new TextBlock
            {
                FontSize = 12,
                MaxWidth = PasswordTailHintMaxWidth,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAccessibilityView(hintText, AccessibilityView.Raw);

            var hintContainer = new Border
            {
                Child = hintText,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Right,
                IsHitTestVisible = false,
                Margin = new Thickness(0, 0, PasswordTailHintTrailingMargin, 0),
                Padding = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAccessibilityView(hintContainer, AccessibilityView.Raw);

            Canvas.SetZIndex(hintContainer, 1);
            Canvas.SetZIndex(button, 2);
            grid.Children.Add(hintContainer);
            _passwordTailHints[passwordBox] = new PasswordTailHint(hintContainer, hintText);
            passwordBox.PasswordChanged += OnPasswordTailHintPasswordChanged;
            UpdatePasswordTailHint(passwordBox);
        }
    }

    private void UpdatePasswordRevealButtonState(Button button, LocalizationService loc)
    {
        if (button is null || button.Tag is not PasswordBox passwordBox)
        {
            return;
        }

        var isVisible = _visiblePasswordBoxes.TryGetValue(passwordBox, out var visible) && visible;
        if (button.Content is FontIcon icon)
        {
            icon.Glyph = isVisible ? "\uE8F5" : "\uE890";
        }

        var secretName = loc.GetString(GetPasswordRevealSecretResourceKey(passwordBox));
        var label = loc.GetString(isVisible ? "HideSecretFormat" : "ShowSecretFormat", secretName);
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        UpdatePasswordTailHint(passwordBox);
    }

    private void OnPasswordTailHintPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox passwordBox)
        {
            UpdatePasswordTailHint(passwordBox);
        }
    }

    private void UpdateAllPasswordTailHints()
    {
        foreach (var passwordBox in _passwordTailHints.Keys)
        {
            UpdatePasswordTailHint(passwordBox);
        }
    }

    private void UpdatePasswordTailHint(PasswordBox passwordBox)
    {
        if (!_passwordTailHints.TryGetValue(passwordBox, out var hint))
        {
            return;
        }

        var password = passwordBox.Password ?? string.Empty;
        var isFullyVisible = _visiblePasswordBoxes.TryGetValue(passwordBox, out var visible) && visible;
        if (isFullyVisible || password.Length == 0)
        {
            hint.Container.Visibility = Visibility.Collapsed;
            return;
        }

        var tailLength = Math.Min(PasswordTailVisibleLength, password.Length);
        hint.Text.Text = PasswordTailHintPrefix + password.Substring(password.Length - tailLength);
        hint.Text.Foreground = CreateThemeBrush("ServiceResultHeaderSecondaryForegroundColor")
            ?? CreateThemeBrush("QueryTextColor");
        hint.Container.Background = CreateThemeBrush("FloatingInputBackgroundColor");
        hint.Container.Visibility = Visibility.Visible;
    }

    private void UnregisterPasswordTailHints()
    {
        foreach (var (passwordBox, hint) in _passwordTailHints.ToList())
        {
            passwordBox.PasswordChanged -= OnPasswordTailHintPasswordChanged;
            if (hint.Container.Parent is Grid grid)
            {
                grid.Children.Remove(hint.Container);
            }
        }

        _passwordTailHints.Clear();
    }

    private string GetPasswordRevealSecretResourceKey(PasswordBox passwordBox)
    {
        if (ReferenceEquals(passwordBox, YoudaoAppKeyBox))
        {
            return "AppKey";
        }

        if (ReferenceEquals(passwordBox, YoudaoAppSecretBox))
        {
            return "AppSecret";
        }

        if (ReferenceEquals(passwordBox, VolcanoAccessKeyIdBox))
        {
            return "VolcanoAccessKeyId";
        }

        if (ReferenceEquals(passwordBox, VolcanoSecretAccessKeyBox))
        {
            return "VolcanoSecretAccessKey";
        }

        if (ReferenceEquals(passwordBox, OcrApiKeyBox))
        {
            return "OcrApiKey";
        }

        return "ApiKey";
    }

    private void ApplyLayoutDetectionLocalization(LocalizationService loc)
    {
        LayoutDetectionHeaderText.Text = loc.GetString("LayoutDetection_Title");
        LayoutDetectionDescriptionText.Text = loc.GetString("LayoutDetection_Description");
        LayoutDetectionModeCombo.Header = loc.GetString("LayoutDetection_DetectionMode");
        LayoutDetectionAutoItem.Content = loc.GetString("LayoutDetection_Auto");
        LayoutDetectionOnnxItem.Content = loc.GetString("LayoutDetection_OnnxLocal");
        LayoutDetectionHeuristicItem.Content = loc.GetString("LayoutDetection_Heuristic");
        DownloadOnnxModelButton.Content = loc.GetString("LayoutDetection_DownloadModel");
        DeleteOnnxModelButton.Content = loc.GetString("DeleteOnnxModel");
        VisionLayoutServiceCombo.Header = loc.GetString("LayoutDetection_VisionService");
        VisionLLMDescriptionText.Text = loc.GetString("VisionLLMDescription");
    }

    private void UpdateSettingsTabLabels(LocalizationService loc)
    {
        foreach (var tab in _settingsTabs)
        {
            tab.Label = loc.GetString($"SettingsTab_{tab.Id}");
            tab.Tooltip = loc.GetString($"SettingsTab_{tab.Id}_Tooltip");
        }
    }

    private void ApplyWindowResultsLocalization(LocalizationService loc)
    {
        if (WindowResultsHeaderText != null)
            WindowResultsHeaderText.Text = loc.GetString("WindowResults");
        if (WindowResultsDescriptionText != null)
            WindowResultsDescriptionText.Text = loc.GetString("WindowResultsDescription");
        if (MainWindowHeaderText != null)
            MainWindowHeaderText.Text = loc.GetString("MainWindow");
        if (MiniWindowHeaderText != null)
            MiniWindowHeaderText.Text = loc.GetString("MiniWindow");
        if (FixedWindowHeaderText != null)
            FixedWindowHeaderText.Text = loc.GetString("FixedWindow");
        UpdateAllServiceReorderModeButtonText();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        InitializePasswordTailHints();

        if (_isUnloaded || _isInitialized)
        {
            return;
        }

#if DEBUG
        LogDebugState("OnPageLoaded");
        MemoryDiagnostics.LogSnapshot("SettingsPage.OnPageLoaded");
#endif
#if DEBUG
        PerfLog("OnPageLoaded: first load, dispatching deferred init");
        UpdateDeferredIoState("queued");
#endif
        var token = _lifetimeCts.Token;
        // First load: show loading overlay, defer heavy work
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (_isUnloaded || _isInitialized || token.IsCancellationRequested)
                {
                    return;
                }

                InitializeSettingsContent(token);
            });
    }

    /// <summary>
    /// Performs all heavy initialization work on first load, then reveals content.
    /// Dispatched at Low priority so the loading overlay renders first.
    /// </summary>
    private void InitializeSettingsContent(CancellationToken cancellationToken)
    {
        if (_isUnloaded || _isInitialized || cancellationToken.IsCancellationRequested)
        {
            return;
        }

#if DEBUG
        PerfLog("InitializeSettingsContent: begin");
        var initializeBaseline = MemoryDiagnostics.GetTotalMemoryForDiagnostics();
        MemoryDiagnostics.LogSnapshot("SettingsPage.InitializeSettingsContent begin");
        LogObjectState("InitializeSettingsContent begin");
#endif
        _isLoading = true;
        InitializeSettingsTabs();
        _initializedSettingsTabData.Clear();
        foreach (var tabId in Enum.GetValues<SettingsTabId>())
        {
            // Every non-default tab stays out of this set on purpose. Their subtrees are
            // x:Load="False" and read groups of control values, so their controls, value
            // reads/localization and event subscriptions should all wait until the tab is
            // first selected (or Save needs to fill them). Being absent here is what lets
            // LoadSettings below skip them and tab selection initialize them.
            //
            // Two existing paths keep this safe and must stay in place:
            //  * EnsureSettingsTabDataInitialized() re-marks the tab when the user selects it
            //    (SelectSettingsTabAsync already routes a not-yet-ready tab through it);
            //  * EnsureAllSettingsTabDataInitialized(), called first thing in
            //    SaveSettingsCoreAsync, forces the data in before anything is persisted, so a
            //    tab that was never opened cannot be saved back as default values.
            // Dirty tracking is guarded the same way: HasAnyTrackedSettingChanges() asks
            // IsSettingsTabInitialized() first, so never-filled controls cannot report
            // themselves as user edits.
            if (tabId == SettingsTabId.Services)
            {
                continue;
            }
            if (tabId == SettingsTabId.Views)
            {
                continue;
            }
            if (tabId == SettingsTabId.Advanced)
            {
                continue;
            }
            if (tabId == SettingsTabId.Labs)
            {
                continue;
            }
            if (tabId == SettingsTabId.Hotkeys)
            {
                continue;
            }
            if (tabId == SettingsTabId.About)
            {
                continue;
            }
            if (tabId == SettingsTabId.Language)
            {
                continue;
            }

            _initializedSettingsTabData.Add(tabId);
        }

        // Snapshot original SelectedLanguages for discard/restore
        _originalSelectedLanguages = new List<string>(_settings.SelectedLanguages);

        // Language tab content (available-languages grid and the First/Second/UI language
        // combos) is x:Load-deferred. EnsureSettingsTabDataInitialized(Language) inflates
        // the subtree and populates those controls on first selection or Save.

#if DEBUG
        PerfLog("LoadSettings: begin");
#endif
        // deferLazyTabData: true => fill only the tabs marked above. Every non-default
        // tab is excluded, which defers both its x:Load control instantiation and its
        // value reads until first selection (or until Save inflates them in
        // EnsureSettingsTabDataInitialized).
        LoadSettings(deferLazyTabData: true);
#if DEBUG
        PerfLog("LoadSettings: end");
        MemoryDiagnostics.LogSnapshot("SettingsPage.LoadSettings complete");
        LogObjectState("LoadSettings complete");
        PerfLog("ApplyLocalization: begin");
#endif

        // Apply localization to all UI elements
        ApplyLocalization();
#if DEBUG
        PerfLog("ApplyLocalization: end");
#endif

#if DEBUG
        PerfLog("RegisterChangeHandlers: begin");
#endif
        RegisterChangeHandlers();
#if DEBUG
        PerfLog("RegisterChangeHandlers: end");
#endif
        _isLoading = false;
        _isInitialized = true;

        // Reveal content, hide loading overlay
        LoadingOverlay.Visibility = Visibility.Collapsed;
        MainScrollViewer.Visibility = Visibility.Visible;
        MainScrollViewer.IsEnabled = true;
        BackButton.IsEnabled = true;
        SaveButton.IsEnabled = true;
#if DEBUG
        PerfLog("Content revealed");
        MemoryDiagnostics.LogDelta("SettingsPage.InitializeSettingsContent retained after init", initializeBaseline);
        MemoryDiagnostics.LogSnapshot("SettingsPage.InitializeSettingsContent complete");
        LogDebugState("InitializeSettingsContent complete");
#endif

        // Defer disk I/O (ONNX model check, SQLite cache) to after content is visible
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (_isUnloaded || cancellationToken.IsCancellationRequested)
                {
#if DEBUG
                    UpdateDeferredIoState("canceled-before-start");
#endif
                    return;
                }

                if (IsDeferredIoDisabledForDebug())
                {
#if DEBUG
                    UpdateDeferredIoState("skipped");
                    PerfLog("Deferred I/O: skipped by EASYDICT_DEBUG_DISABLE_SETTINGS_DEFERRED_IO");
                    MemoryDiagnostics.LogSnapshot("SettingsPage.Deferred I/O skipped");
                    LogObjectState("Deferred I/O skipped");
#endif
                    return;
                }

#if DEBUG
                UpdateDeferredIoState("io-dispatched");
                PerfLog("Deferred I/O: dispatching queued work");
#endif
                if (!TryBeginDeferredSettingsIo(cancellationToken))
                {
                    return;
                }

                RunDeferredSettingsIo(cancellationToken);
            });
    }

    private void QueueDeferredSettingsIo(CancellationToken cancellationToken)
    {
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (_isUnloaded || cancellationToken.IsCancellationRequested || IsDeferredIoDisabledForDebug())
                {
                    return;
                }

                if (!TryBeginDeferredSettingsIo(cancellationToken))
                {
                    return;
                }

                RunDeferredSettingsIo(cancellationToken);
            });
    }

    private bool TryBeginDeferredSettingsIo(CancellationToken cancellationToken)
    {
        // ONNX model status and the translation cache status both live in the
        // x:Load-deferred Advanced tab. Running this work while its controls are null
        // would only waste startup I/O; opening (or saving) Advanced queues it again.
        if (AdvancedTabContent is null
            || _deferredSettingsIoStarted
            || _isUnloaded
            || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        _deferredSettingsIoStarted = true;
        return true;
    }

    private void RunDeferredSettingsIo(CancellationToken cancellationToken)
    {
#if DEBUG
        UpdateDeferredIoState("onnx-running");
        PerfLog("Deferred I/O: begin UpdateOnnxModelStatus");
#endif
        UpdateOnnxModelStatus();
#if DEBUG
        UpdateDeferredIoState("onnx-complete");
        PerfLog("Deferred I/O: end UpdateOnnxModelStatus");
        UpdateDeferredIoState("cache-dispatched");
        PerfLog("Deferred I/O: begin UpdateCacheStatusAsync");
#endif
        _ = UpdateCacheStatusAsync(new WeakReference<SettingsPage>(this), DispatcherQueue, cancellationToken);
#if DEBUG
        PerfLog("Deferred I/O: end (UpdateCacheStatusAsync dispatched)");
#endif
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
#if DEBUG
        LogDebugState("OnPageUnloaded queued deferred teardown");
        MemoryDiagnostics.LogSnapshot("SettingsPage.OnPageUnloaded (deferred teardown queued)");
#endif
        QueueTeardownOnUnload(deferVisualTreeRelease: !_releaseVisualTreeImmediatelyOnUnload);
        _releaseVisualTreeImmediatelyOnUnload = false;
    }

    private void QueueTeardownOnUnload(bool deferVisualTreeRelease = true)
    {
        if (_isTornDown || _teardownQueued)
        {
            return;
        }

        _teardownQueued = true;
        _isUnloaded = true;
        _isLoading = true;
#if DEBUG
        UpdateDeferredIoState("teardown-queued");
#endif

        try
        {
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed by shutdown path.
        }
        CancelAiRefinementPreviewSession();

        // Stop new UI callbacks immediately; release the heavy visual tree after
        // MainPage has had a chance to present its first frame.
        this.Loaded -= OnPageLoaded;
        this.Unloaded -= OnPageUnloaded;
        this.ActualThemeChanged -= OnActualThemeChanged;

        CancelSettingsTabRenderProbe();

        if (deferVisualTreeRelease)
        {
            _ = CompleteTeardownOnUnloadAsync();
            return;
        }

        TeardownOnUnload();
    }

    private async Task CompleteTeardownOnUnloadAsync()
    {
        await Task.Delay(DeferredUnloadTeardownDelayMs).ConfigureAwait(false);

        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
#if DEBUG
                PerfLog("OnPageUnloaded: deferred teardown begin");
                MemoryDiagnostics.LogSnapshot("SettingsPage.OnPageUnloaded deferred teardown begin");
#endif
                TeardownOnUnload();
#if DEBUG
                MemoryDiagnostics.LogSnapshot("SettingsPage.OnPageUnloaded deferred teardown complete");
                LogDebugState("OnPageUnloaded deferred teardown complete");
                ScheduleDelayedLifetimeCheck("OnPageUnloaded delayed full GC (250ms)", 250);
                ScheduleDelayedLifetimeCheck("OnPageUnloaded delayed full GC (1000ms)", 1000);
#endif
            });
    }

    private void TeardownOnUnload()
    {
        if (_isTornDown)
        {
            return;
        }

        _isTornDown = true;
        _isUnloaded = true;
        _isLoading = true;
        CancelSettingsTabRenderProbe();
#if DEBUG
        UpdateDeferredIoState("teardown");
#endif

        try
        {
            _ppOcrV6DownloadCts?.Cancel();
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed by shutdown path.
        }
        _lifetimeCts.Dispose();

        // Disconnect lifecycle handlers to avoid retaining the page.
        this.Loaded -= OnPageLoaded;
        this.Unloaded -= OnPageUnloaded;
        this.ActualThemeChanged -= OnActualThemeChanged;

        UnregisterPasswordTailHints();
        UnregisterChangeHandlers();
        UnregisterLanguageCheckboxHandlers();
        TeardownPhiSilicaPanel();
        TeardownFoundryLocalPanel();
        TeardownOpenVinoPanel();
        TeardownOrcaRouterSignIn();
        HideSettingsTabSwitchProgress();

        try { _currentDialog?.Hide(); } catch (COMException) { }
        _currentDialog = null;

        ReleaseViewsTabContent();
        if (LanguageCheckboxGrid != null)
        {
            LanguageCheckboxGrid.ItemsSource = null;
        }
        SettingsTabsHost.ItemsSource = null;

        // ImportedMdxConfigPanel is part of the x:Load-deferred Services subtree and is
        // null when the page is torn down before Services was ever opened.
        ImportedMdxConfigPanel?.Children.Clear();
        _mdxCredentialFields.Clear();

        InstalledBobPluginsConfigPanel?.Children.Clear();
        _bobOptionFields.Clear();

        _mainWindowServices.Clear();
        _miniWindowServices.Clear();
        _fixedWindowServices.Clear();
        _languageItems.Clear();
        _settingsTabs.Clear();

        Content = null;
        _isInitialized = false;

#if DEBUG
        LogObjectState("TeardownOnUnload complete");
#endif
    }

    /// <summary>
    /// Register event handlers to detect settings changes.
    /// </summary>
    private void RegisterChangeHandlers()
    {
        if (_changeHandlersRegistered)
        {
            return;
        }

        // PR A probe: reset so the dumped numbers describe one register/detach cycle,
        // not a running total that doubles on the second cycle.
#if DEBUG
        s_tolerantPathHits = 0;
        s_attachCalls = 0;
        s_detachCalls = 0;
        s_attachedPairs.Clear();
#endif

        // ComboBox changes

        // ToggleSwitch changes
        AttachToggled(MinimizeToTrayToggle, OnSettingChanged);
        AttachToggled(CloseToBackgroundToggle, OnSettingChanged);
        AttachToggled(MinimizeToTrayOnStartupToggle, OnSettingChanged);
        AttachToggled(ClipboardMonitorToggle, OnSettingChanged);
        AttachToggled(MouseSelectionTranslateToggle, OnSettingChanged);
        AttachToggled(MouseSelectionTranslateToggle, OnMouseSelectionTranslateToggled);
        AttachTextChanged(MouseSelectionExcludedAppsBox, OnSettingChanged);
        AttachTextChanged(MouseSelectionGameExcludedAppsBox, OnSettingChanged);
        AttachTextChanged(MouseSelectionCopyAllowedAppsBox, OnSettingChanged);
        AttachToggled(AlwaysOnTopToggle, OnSettingChanged);
        AttachToggled(CompactModeToggle, OnSettingChanged);
        AttachToggled(ShowOcrButtonToggle, OnSettingChanged);
        AttachToggled(ShowPinButtonToggle, OnSettingChanged);
        AttachToggled(ShowSourcePlayButtonToggle, OnSettingChanged);
        AttachToggled(ShowSwapButtonToggle, OnSettingChanged);
        AttachToggled(LaunchAtStartupToggle, OnSettingChanged);
        AttachToggled(HideEmptyServiceResultsToggle, OnSettingChanged);
        AttachToggled(MarkdownResultRenderingToggle, OnSettingChanged);
        AttachToggled(EnableLocalDictionarySuggestionsToggle, OnSettingChanged);
        TtsSpeedSlider.ValueChanged += OnSettingChanged;
        ResultFontScaleSlider.ValueChanged += OnSettingChanged;
        PhoneticFontScaleSlider.ValueChanged += OnSettingChanged;
        MouseSelectionPopDelaySlider.ValueChanged += OnSettingChanged;
        AttachToggled(AutoPlayTranslationToggle, OnSettingChanged);
        AttachSelectionChanged(TtsVoiceCombo, OnTtsVoiceSelectionChanged);

        // TextBox/PasswordBox changes (non-Services tabs)

        // Layout detection changes

        // Service selection changes (via PropertyChanged on ServiceCheckItem)
        RegisterServiceCollectionHandlers(_mainWindowServices);
        RegisterServiceCollectionHandlers(_miniWindowServices);
        RegisterServiceCollectionHandlers(_fixedWindowServices);
        RegisterServicesChangeHandlers();

        RegisterAdvancedChangeHandlers();

        RegisterLabsChangeHandlers();

        RegisterHotkeysChangeHandlers();

        RegisterLanguageChangeHandlers();

        _changeHandlersRegistered = true;
    }

    /// <summary>
    /// Subscribes to change notifications raised by controls inside the x:Load-deferred
    /// Services subtree. RegisterChangeHandlers calls this once controls exist (its first
    /// call usually runs while the subtree is still null); EnsureTabContentLoaded calls
    /// it again when Services is inflated after page initialization.
    /// </summary>
    private void RegisterServicesChangeHandlers()
    {
        if (ServicesTabContent is null || _servicesChangeHandlersRegistered)
        {
            return;
        }

        AttachSelectionChanged(OpenAIModelCombo, OnSettingChanged);
        AttachSelectionChanged(OpenAIApiFormatCombo, OnOpenAIApiFormatChanged);
        AttachSelectionChanged(OllamaModelCombo, OnSettingChanged);
        AttachSelectionChanged(OllamaPromptStyleCombo, OnOllamaPromptStyleChanged);
        AttachSelectionChanged(OpenRouterModelCombo, OnSettingChanged);
        AttachSelectionChanged(OrcaRouterModelCombo, OnSettingChanged);
        AttachSelectionChanged(DeepSeekModelCombo, OnSettingChanged);
        AttachSelectionChanged(GroqModelCombo, OnSettingChanged);
        AttachSelectionChanged(ZhipuModelCombo, OnSettingChanged);
        AttachSelectionChanged(KimiModelCombo, OnSettingChanged);
        AttachSelectionChanged(CopilotModelCombo, OnSettingChanged);
        AttachSelectionChanged(GeminiModelCombo, OnSettingChanged);
        AttachPasswordChanged(DeepLKeyBox, OnSettingChanged);
        AttachPasswordChanged(OpenAIKeyBox, OnSettingChanged);
        AttachTextChanged(OpenAIEndpointBox, OnSettingChanged);
        AttachTextChanged(OllamaEndpointBox, OnSettingChanged);
        AttachTextChanged(OllamaCustomPromptBox, OnSettingChanged);
        AttachTextChanged(FoundryLocalEndpointBox, OnSettingChanged);
        AttachTextChanged(FoundryLocalModelBox, OnSettingChanged);
        AttachPasswordChanged(DeepSeekKeyBox, OnSettingChanged);
        AttachPasswordChanged(GroqKeyBox, OnSettingChanged);
        AttachPasswordChanged(ZhipuKeyBox, OnSettingChanged);
        AttachPasswordChanged(KimiKeyBox, OnSettingChanged);
        AttachPasswordChanged(GeminiKeyBox, OnSettingChanged);
        AttachTextChanged(CustomOpenAIEndpointBox, OnSettingChanged);
        AttachPasswordChanged(CustomOpenAIKeyBox, OnSettingChanged);
        AttachTextChanged(CustomOpenAIModelBox, OnSettingChanged);
        AttachPasswordChanged(OpenRouterKeyBox, OnSettingChanged);
        AttachPasswordChanged(OrcaRouterKeyBox, OnSettingChanged);
        AttachPasswordChanged(DoubaoKeyBox, OnSettingChanged);
        AttachTextChanged(DoubaoEndpointBox, OnSettingChanged);
        AttachTextChanged(DoubaoModelBox, OnSettingChanged);
        AttachPasswordChanged(CaiyunKeyBox, OnSettingChanged);
        AttachPasswordChanged(NiuTransKeyBox, OnSettingChanged);
        AttachPasswordChanged(VolcanoAccessKeyIdBox, OnSettingChanged);
        AttachPasswordChanged(VolcanoSecretAccessKeyBox, OnSettingChanged);
        AttachPasswordChanged(YoudaoAppKeyBox, OnSettingChanged);
        AttachPasswordChanged(YoudaoAppSecretBox, OnSettingChanged);
        AttachToggled(YoudaoUseOfficialApiToggle, OnSettingChanged);
        AttachToggled(ClaudeCodeEnabledToggle, OnSettingChanged);
        AttachToggled(ClaudeCodeEnabledToggle, OnAgentCliEnabledToggled);
        AttachSelectionChanged(ClaudeCodeModelCombo, OnSettingChanged);
        ClaudeCodeModelCombo.LostFocus += OnSettingChanged;
        AttachTextChanged(ClaudeCodeExecutablePathBox, OnSettingChanged);
        AttachToggled(CodexEnabledToggle, OnSettingChanged);
        AttachToggled(CodexEnabledToggle, OnAgentCliEnabledToggled);
        AttachSelectionChanged(CodexModelCombo, OnSettingChanged);
        CodexModelCombo.LostFocus += OnSettingChanged;
        AttachSelectionChanged(CodexReasoningEffortCombo, OnSettingChanged);
        DeepLFreeCheck.Checked += OnDeepLModeChanged;
        DeepLFreeCheck.Unchecked += OnDeepLModeChanged;
        DeepLQualityCheck.Checked += OnDeepLModeChanged;
        DeepLQualityCheck.Unchecked += OnDeepLModeChanged;

        _servicesChangeHandlersRegistered = true;
    }

    private void UnregisterChangeHandlers()
    {
        UnregisterServicesChangeHandlers();

        UnregisterAdvancedChangeHandlers();

        UnregisterLabsChangeHandlers();

        UnregisterHotkeysChangeHandlers();

        UnregisterLanguageChangeHandlers();

        if (!_changeHandlersRegistered)
        {
            return;
        }


        DetachToggled(MinimizeToTrayToggle, OnSettingChanged);
        DetachToggled(CloseToBackgroundToggle, OnSettingChanged);
        DetachToggled(MinimizeToTrayOnStartupToggle, OnSettingChanged);
        DetachToggled(ClipboardMonitorToggle, OnSettingChanged);
        DetachToggled(MouseSelectionTranslateToggle, OnSettingChanged);
        DetachToggled(MouseSelectionTranslateToggle, OnMouseSelectionTranslateToggled);
        DetachTextChanged(MouseSelectionExcludedAppsBox, OnSettingChanged);
        DetachTextChanged(MouseSelectionGameExcludedAppsBox, OnSettingChanged);
        DetachTextChanged(MouseSelectionCopyAllowedAppsBox, OnSettingChanged);
        DetachToggled(AlwaysOnTopToggle, OnSettingChanged);
        DetachToggled(LaunchAtStartupToggle, OnSettingChanged);
        DetachToggled(HideEmptyServiceResultsToggle, OnSettingChanged);
        DetachToggled(MarkdownResultRenderingToggle, OnSettingChanged);
        DetachToggled(EnableLocalDictionarySuggestionsToggle, OnSettingChanged);
        DetachToggled(ShowOcrButtonToggle, OnSettingChanged);
        DetachToggled(CompactModeToggle, OnSettingChanged);
        DetachToggled(ShowPinButtonToggle, OnSettingChanged);
        DetachToggled(ShowSourcePlayButtonToggle, OnSettingChanged);
        DetachToggled(ShowSwapButtonToggle, OnSettingChanged);
        TtsSpeedSlider.ValueChanged -= OnSettingChanged;
        ResultFontScaleSlider.ValueChanged -= OnSettingChanged;
        PhoneticFontScaleSlider.ValueChanged -= OnSettingChanged;
        MouseSelectionPopDelaySlider.ValueChanged -= OnSettingChanged;
        DetachToggled(AutoPlayTranslationToggle, OnSettingChanged);
        DetachSelectionChanged(TtsVoiceCombo, OnTtsVoiceSelectionChanged);


        UnregisterServiceCollectionHandlers(_mainWindowServices);
        UnregisterServiceCollectionHandlers(_miniWindowServices);
        UnregisterServiceCollectionHandlers(_fixedWindowServices);

        _changeHandlersRegistered = false;
        DumpAttachPairs();
    }

    private void UnregisterServicesChangeHandlers()
    {
        if (!_servicesChangeHandlersRegistered)
        {
            return;
        }

        DetachSelectionChanged(OpenAIModelCombo, OnSettingChanged);
        DetachSelectionChanged(OpenAIApiFormatCombo, OnOpenAIApiFormatChanged);
        DetachSelectionChanged(OllamaModelCombo, OnSettingChanged);
        DetachSelectionChanged(OllamaPromptStyleCombo, OnOllamaPromptStyleChanged);
        DetachSelectionChanged(OpenRouterModelCombo, OnSettingChanged);
        DetachSelectionChanged(OrcaRouterModelCombo, OnSettingChanged);
        DetachSelectionChanged(DeepSeekModelCombo, OnSettingChanged);
        DetachSelectionChanged(GroqModelCombo, OnSettingChanged);
        DetachSelectionChanged(ZhipuModelCombo, OnSettingChanged);
        DetachSelectionChanged(KimiModelCombo, OnSettingChanged);
        DetachSelectionChanged(CopilotModelCombo, OnSettingChanged);
        DetachSelectionChanged(GeminiModelCombo, OnSettingChanged);
        DetachPasswordChanged(DeepLKeyBox, OnSettingChanged);
        DetachPasswordChanged(OpenAIKeyBox, OnSettingChanged);
        DetachTextChanged(OpenAIEndpointBox, OnSettingChanged);
        DetachTextChanged(OllamaEndpointBox, OnSettingChanged);
        DetachTextChanged(OllamaCustomPromptBox, OnSettingChanged);
        DetachTextChanged(FoundryLocalEndpointBox, OnSettingChanged);
        DetachTextChanged(FoundryLocalModelBox, OnSettingChanged);
        DetachPasswordChanged(DeepSeekKeyBox, OnSettingChanged);
        DetachPasswordChanged(GroqKeyBox, OnSettingChanged);
        DetachPasswordChanged(ZhipuKeyBox, OnSettingChanged);
        DetachPasswordChanged(KimiKeyBox, OnSettingChanged);
        DetachPasswordChanged(GeminiKeyBox, OnSettingChanged);
        DetachTextChanged(CustomOpenAIEndpointBox, OnSettingChanged);
        DetachPasswordChanged(CustomOpenAIKeyBox, OnSettingChanged);
        DetachTextChanged(CustomOpenAIModelBox, OnSettingChanged);
        DetachPasswordChanged(OpenRouterKeyBox, OnSettingChanged);
        DetachPasswordChanged(OrcaRouterKeyBox, OnSettingChanged);
        DetachPasswordChanged(DoubaoKeyBox, OnSettingChanged);
        DetachTextChanged(DoubaoEndpointBox, OnSettingChanged);
        DetachTextChanged(DoubaoModelBox, OnSettingChanged);
        DetachPasswordChanged(CaiyunKeyBox, OnSettingChanged);
        DetachPasswordChanged(NiuTransKeyBox, OnSettingChanged);
        DetachPasswordChanged(VolcanoAccessKeyIdBox, OnSettingChanged);
        DetachPasswordChanged(VolcanoSecretAccessKeyBox, OnSettingChanged);
        DetachPasswordChanged(YoudaoAppKeyBox, OnSettingChanged);
        DetachPasswordChanged(YoudaoAppSecretBox, OnSettingChanged);
        DetachToggled(YoudaoUseOfficialApiToggle, OnSettingChanged);
        DetachToggled(ClaudeCodeEnabledToggle, OnSettingChanged);
        DetachToggled(ClaudeCodeEnabledToggle, OnAgentCliEnabledToggled);
        DetachSelectionChanged(ClaudeCodeModelCombo, OnSettingChanged);
        ClaudeCodeModelCombo.LostFocus -= OnSettingChanged;
        DetachTextChanged(ClaudeCodeExecutablePathBox, OnSettingChanged);
        DetachToggled(CodexEnabledToggle, OnSettingChanged);
        DetachToggled(CodexEnabledToggle, OnAgentCliEnabledToggled);
        DetachSelectionChanged(CodexModelCombo, OnSettingChanged);
        CodexModelCombo.LostFocus -= OnSettingChanged;
        DetachSelectionChanged(CodexReasoningEffortCombo, OnSettingChanged);
        DeepLFreeCheck.Checked -= OnDeepLModeChanged;
        DeepLFreeCheck.Unchecked -= OnDeepLModeChanged;
        DeepLQualityCheck.Checked -= OnDeepLModeChanged;
        DeepLQualityCheck.Unchecked -= OnDeepLModeChanged;

        _servicesChangeHandlersRegistered = false;
    }

    /// <summary>
    /// Subscribes to change notifications raised by controls inside the x:Load-deferred
    /// Advanced subtree. RegisterChangeHandlers calls this once controls exist (its first
    /// call runs while the subtree is still null); EnsureTabContentLoaded calls it again
    /// when Advanced is inflated after page initialization.
    /// </summary>
    private void RegisterAdvancedChangeHandlers()
    {
        if (AdvancedTabContent is null || _advancedChangeHandlersRegistered)
        {
            return;
        }

        AttachToggled(ProxyEnabledToggle, OnSettingChanged);
        AttachToggled(ProxyBypassLocalToggle, OnSettingChanged);
        AttachToggled(ProxyBypassChinaToggle, OnSettingChanged);
        AttachTextChanged(ProxyUriBox, OnSettingChanged);
        AttachSelectionChanged(OcrEngineCombo, OnOcrEngineChanged);
        AttachPasswordChanged(OcrApiKeyBox, OnSettingChanged);
        AttachTextChanged(OcrEndpointBox, OnSettingChanged);
        AttachTextChanged(OcrModelBox, OnSettingChanged);
        AttachTextChanged(OcrSystemPromptBox, OnSettingChanged);
        AttachToggled(OcrEnableThinkingToggle, OnSettingChanged);
        AttachSelectionChanged(LayoutDetectionModeCombo, OnLayoutDetectionModeChanged);
        AttachSelectionChanged(VisionLayoutServiceCombo, OnSettingChanged);

        _advancedChangeHandlersRegistered = true;
    }

    private void UnregisterAdvancedChangeHandlers()
    {
        if (!_advancedChangeHandlersRegistered)
        {
            return;
        }

        DetachToggled(ProxyEnabledToggle, OnSettingChanged);
        DetachToggled(ProxyBypassLocalToggle, OnSettingChanged);
        DetachToggled(ProxyBypassChinaToggle, OnSettingChanged);
        DetachTextChanged(ProxyUriBox, OnSettingChanged);
        DetachSelectionChanged(OcrEngineCombo, OnOcrEngineChanged);
        DetachPasswordChanged(OcrApiKeyBox, OnSettingChanged);
        DetachTextChanged(OcrEndpointBox, OnSettingChanged);
        DetachTextChanged(OcrModelBox, OnSettingChanged);
        DetachTextChanged(OcrSystemPromptBox, OnSettingChanged);
        DetachToggled(OcrEnableThinkingToggle, OnSettingChanged);
        DetachSelectionChanged(LayoutDetectionModeCombo, OnLayoutDetectionModeChanged);
        DetachSelectionChanged(VisionLayoutServiceCombo, OnSettingChanged);

        _advancedChangeHandlersRegistered = false;
    }

    /// <summary>
    /// Subscribes to change notifications raised by controls inside the x:Load-deferred
    /// Labs subtree. RegisterChangeHandlers calls this once controls exist (its first
    /// call runs while the subtree is still null); EnsureTabContentLoaded calls it again
    /// when Labs is inflated after page initialization.
    /// </summary>
    private void RegisterLabsChangeHandlers()
    {
        if (LabsTabContent is null || _labsChangeHandlersRegistered)
        {
            return;
        }

        AttachToggled(AiContextLabToggle, OnSettingChanged);
        AttachToggled(AiContextLabToggle, OnAiRefinementLabFeatureToggled);
        AttachToggled(AiWordRefinementLabToggle, OnSettingChanged);
        AttachToggled(AiWordRefinementLabToggle, OnAiRefinementLabFeatureToggled);
        AttachToggled(AnkiEnabledToggle, OnSettingChanged);
        AttachToggled(AnkiEnabledToggle, OnAnkiEnabledToggled);
        AttachToggled(AnkiQuickAddToggle, OnSettingChanged);
        AttachSelectionChanged(AnkiPreferredActionCombo, OnSettingChanged);
        AttachSelectionChanged(AnkiTargetPolicyCombo, OnSettingChanged);
        AttachToggled(HoverWordLookupToggle, OnSettingChanged);
        _settings.HoverWordLookupEnabledChanged += OnHoverWordLookupEnabledChanged;
        AttachToggled(HoverWordLookupToggle, OnHoverWordLookupToggled);
        AttachSelectionChanged(HoverWordLookupModifierCombo, OnSettingChanged);
        AttachSelectionChanged(HoverWordLookupServiceCombo, OnSettingChanged);
        AttachToggled(HoverWordLookupOcrFallbackToggle, OnSettingChanged);
        HoverWordLookupDelaySlider.ValueChanged += OnHoverWordLookupDelayChanged;

        _labsChangeHandlersRegistered = true;
    }

    private void UnregisterLabsChangeHandlers()
    {
        if (!_labsChangeHandlersRegistered)
        {
            return;
        }

        DetachToggled(AiContextLabToggle, OnSettingChanged);
        DetachToggled(AiContextLabToggle, OnAiRefinementLabFeatureToggled);
        DetachToggled(AiWordRefinementLabToggle, OnSettingChanged);
        DetachToggled(AiWordRefinementLabToggle, OnAiRefinementLabFeatureToggled);
        DetachToggled(AnkiEnabledToggle, OnSettingChanged);
        DetachToggled(AnkiEnabledToggle, OnAnkiEnabledToggled);
        DetachToggled(AnkiQuickAddToggle, OnSettingChanged);
        DetachSelectionChanged(AnkiPreferredActionCombo, OnSettingChanged);
        DetachSelectionChanged(AnkiTargetPolicyCombo, OnSettingChanged);
        DetachToggled(HoverWordLookupToggle, OnSettingChanged);
        _settings.HoverWordLookupEnabledChanged -= OnHoverWordLookupEnabledChanged;
        DetachToggled(HoverWordLookupToggle, OnHoverWordLookupToggled);
        DetachSelectionChanged(HoverWordLookupModifierCombo, OnSettingChanged);
        DetachSelectionChanged(HoverWordLookupServiceCombo, OnSettingChanged);
        DetachToggled(HoverWordLookupOcrFallbackToggle, OnSettingChanged);
        HoverWordLookupDelaySlider.ValueChanged -= OnHoverWordLookupDelayChanged;

        _labsChangeHandlersRegistered = false;
    }

    /// <summary>
    /// Subscribes to change notifications raised by controls inside the x:Load-deferred
    /// Hotkeys subtree. RegisterChangeHandlers calls this once controls exist (its first
    /// call runs while the subtree is still null); EnsureTabContentLoaded calls it again
    /// when Hotkeys is inflated after page initialization.
    /// </summary>
    private void RegisterHotkeysChangeHandlers()
    {
        if (HotkeysTabContent is null || _hotkeysChangeHandlersRegistered)
        {
            return;
        }

        AttachTextChanged(ShowHotkeyBox, OnSettingChanged);
        AttachTextChanged(TranslateHotkeyBox, OnSettingChanged);
        AttachTextChanged(ShowMiniHotkeyBox, OnSettingChanged);
        AttachTextChanged(ShowFixedHotkeyBox, OnSettingChanged);
        AttachTextChanged(OcrTranslateHotkeyBox, OnSettingChanged);
        AttachTextChanged(SilentOcrHotkeyBox, OnSettingChanged);
        AttachToggled(ShowHotkeyEnabledToggle, OnSettingChanged);
        AttachToggled(TranslateHotkeyEnabledToggle, OnSettingChanged);
        AttachToggled(ShowMiniHotkeyEnabledToggle, OnSettingChanged);
        AttachToggled(ShowFixedHotkeyEnabledToggle, OnSettingChanged);
        AttachToggled(OcrTranslateHotkeyEnabledToggle, OnSettingChanged);
        AttachToggled(SilentOcrHotkeyEnabledToggle, OnSettingChanged);

        _hotkeysChangeHandlersRegistered = true;
    }

    private void UnregisterHotkeysChangeHandlers()
    {
        if (!_hotkeysChangeHandlersRegistered)
        {
            return;
        }

        DetachTextChanged(ShowHotkeyBox, OnSettingChanged);
        DetachTextChanged(TranslateHotkeyBox, OnSettingChanged);
        DetachTextChanged(ShowMiniHotkeyBox, OnSettingChanged);
        DetachTextChanged(ShowFixedHotkeyBox, OnSettingChanged);
        DetachTextChanged(OcrTranslateHotkeyBox, OnSettingChanged);
        DetachTextChanged(SilentOcrHotkeyBox, OnSettingChanged);
        DetachToggled(ShowHotkeyEnabledToggle, OnSettingChanged);
        DetachToggled(TranslateHotkeyEnabledToggle, OnSettingChanged);
        DetachToggled(ShowMiniHotkeyEnabledToggle, OnSettingChanged);
        DetachToggled(ShowFixedHotkeyEnabledToggle, OnSettingChanged);
        DetachToggled(OcrTranslateHotkeyEnabledToggle, OnSettingChanged);
        DetachToggled(SilentOcrHotkeyEnabledToggle, OnSettingChanged);

        _hotkeysChangeHandlersRegistered = false;
    }

    /// <summary>
    /// Subscribes to change notifications raised by controls inside the x:Load-deferred
    /// Language subtree. RegisterChangeHandlers calls this once controls exist (its first
    /// call runs while the subtree is still null); EnsureTabContentLoaded calls it again
    /// when Language is inflated after page initialization.
    /// </summary>
    private void RegisterLanguageChangeHandlers()
    {
        if (LanguageTabContent is null || _languageChangeHandlersRegistered)
        {
            return;
        }

        AttachSelectionChanged(FirstLanguageCombo, OnSettingChanged);
        AttachSelectionChanged(SecondLanguageCombo, OnSettingChanged);
        AttachToggled(AutoSelectTargetToggle, OnSettingChanged);

        _languageChangeHandlersRegistered = true;
    }

    private void UnregisterLanguageChangeHandlers()
    {
        if (!_languageChangeHandlersRegistered)
        {
            return;
        }

        DetachSelectionChanged(FirstLanguageCombo, OnSettingChanged);
        DetachSelectionChanged(SecondLanguageCombo, OnSettingChanged);
        DetachToggled(AutoSelectTargetToggle, OnSettingChanged);

        _languageChangeHandlersRegistered = false;
    }

    /// <summary>
    /// Named handler for ServiceCheckItem.PropertyChanged, replacing the lambda
    /// so it can be properly unregistered to prevent memory leaks.
    /// </summary>
    private void OnServiceItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnSettingChanged(sender!, e);
    }

    // ---------------------------------------------------------------------------------
    // PR A: null-tolerant attach/detach helpers.
    //
    // These exist so RegisterChangeHandlers / UnregisterChangeHandlers / ApplyLocalization
    // can tolerate controls that are not in the visual tree. Services, Views and Plugins are
    // x:Load-deferred, so the tolerant branch is expected to run until those subtrees exist.
    //
    // Three debug counters help verify pairing:
    //   tolerant      -> null controls skipped because their lazy subtree does not exist yet
    //   attach/detach -> every subscription actually made is later removed (symmetric pairs)
    // DumpAttachPairs() additionally logs the sorted (controlExpression|event) set so two builds
    // can be compared item by item instead of relying on counts.
    //
    // controlExpr captures the *argument text* ("KimiModelCombo"), which stays readable when the
    // control is null -- [CallerMemberName] would only ever say "RegisterChangeHandlers".
    // ---------------------------------------------------------------------------------
#if DEBUG
    private static int s_tolerantPathHits;
    private static int s_attachCalls;
    private static int s_detachCalls;
    private static readonly HashSet<string> s_attachedPairs = new(StringComparer.Ordinal);
#endif

    [Conditional("DEBUG")]
    private static void NoteTolerantPath(string controlExpr, string member)
    {
#if DEBUG
        s_tolerantPathHits++;
        CrashDiagnostics.Log($"[SettingsTolerant] null control '{controlExpr}' reached via {member} (hits={s_tolerantPathHits})");
#endif
    }

    [Conditional("DEBUG")]
    private static void DumpAttachPairs()
    {
#if DEBUG
        var pairs = s_attachedPairs.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        CrashDiagnostics.Log($"[SettingsTolerant] stats tolerant={s_tolerantPathHits} attach={s_attachCalls} detach={s_detachCalls} unique={pairs.Length}");
        CrashDiagnostics.Log($"[SettingsTolerant] pairs={string.Join(",", pairs)}");
#endif
    }

    private static void AttachToggled(Microsoft.UI.Xaml.Controls.ToggleSwitch? control, RoutedEventHandler handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.Toggled += handler;
#if DEBUG
        s_attachCalls++;
        s_attachedPairs.Add(controlExpr + "|Toggled|" + handler.Method.Name);
#endif
    }

    private static void DetachToggled(Microsoft.UI.Xaml.Controls.ToggleSwitch? control, RoutedEventHandler handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.Toggled -= handler;
#if DEBUG
        s_detachCalls++;
#endif
    }

    private static void AttachSelectionChanged(Microsoft.UI.Xaml.Controls.Primitives.Selector? control, SelectionChangedEventHandler handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.SelectionChanged += handler;
#if DEBUG
        s_attachCalls++;
        s_attachedPairs.Add(controlExpr + "|SelectionChanged|" + handler.Method.Name);
#endif
    }

    private static void DetachSelectionChanged(Microsoft.UI.Xaml.Controls.Primitives.Selector? control, SelectionChangedEventHandler handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.SelectionChanged -= handler;
#if DEBUG
        s_detachCalls++;
#endif
    }

    private static void AttachTextChanged(Microsoft.UI.Xaml.Controls.TextBox? control, TextChangedEventHandler handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.TextChanged += handler;
#if DEBUG
        s_attachCalls++;
        s_attachedPairs.Add(controlExpr + "|TextChanged|" + handler.Method.Name);
#endif
    }

    private static void DetachTextChanged(Microsoft.UI.Xaml.Controls.TextBox? control, TextChangedEventHandler handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.TextChanged -= handler;
#if DEBUG
        s_detachCalls++;
#endif
    }

    private static void AttachTextChanged(Microsoft.UI.Xaml.Controls.AutoSuggestBox? control, Windows.Foundation.TypedEventHandler<Microsoft.UI.Xaml.Controls.AutoSuggestBox, Microsoft.UI.Xaml.Controls.AutoSuggestBoxTextChangedEventArgs> handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.TextChanged += handler;
#if DEBUG
        s_attachCalls++;
        s_attachedPairs.Add(controlExpr + "|TextChanged|" + handler.Method.Name);
#endif
    }

    private static void DetachTextChanged(Microsoft.UI.Xaml.Controls.AutoSuggestBox? control, Windows.Foundation.TypedEventHandler<Microsoft.UI.Xaml.Controls.AutoSuggestBox, Microsoft.UI.Xaml.Controls.AutoSuggestBoxTextChangedEventArgs> handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.TextChanged -= handler;
#if DEBUG
        s_detachCalls++;
#endif
    }

    private static void AttachPasswordChanged(Microsoft.UI.Xaml.Controls.PasswordBox? control, RoutedEventHandler handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.PasswordChanged += handler;
#if DEBUG
        s_attachCalls++;
        s_attachedPairs.Add(controlExpr + "|PasswordChanged|" + handler.Method.Name);
#endif
    }

    private static void DetachPasswordChanged(Microsoft.UI.Xaml.Controls.PasswordBox? control, RoutedEventHandler handler,
        [CallerArgumentExpression(nameof(control))] string controlExpr = "", [CallerMemberName] string member = "")
    {
        if (control is null) { NoteTolerantPath(controlExpr, member); return; }
        control.PasswordChanged -= handler;
#if DEBUG
        s_detachCalls++;
#endif
    }

    private void RegisterServiceCollectionHandlers(ObservableCollection<ServiceCheckItem> collection)
    {
        foreach (var item in collection)
        {
            item.PropertyChanged -= OnServiceItemPropertyChanged;
            item.PropertyChanged += OnServiceItemPropertyChanged;
        }
    }

    private void UnregisterServiceCollectionHandlers(ObservableCollection<ServiceCheckItem> collection)
    {
        foreach (var item in collection)
        {
            item.PropertyChanged -= OnServiceItemPropertyChanged;
        }
    }

    /// <summary>
    /// Apply localized On/Off content to service ToggleSwitches in DataTemplates.
    /// Called when each ToggleSwitch is loaded.
    /// </summary>
    private void OnServiceToggleSwitchLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch toggle)
        {
            var loc = LocalizationService.Instance;
            toggle.OnContent = loc.GetString("Auto");
            toggle.OffContent = loc.GetString("Manual");
        }
    }

    private void OnToggleMainWindowReorderModeClicked(object sender, RoutedEventArgs e)
    {
        SetMainWindowReorderMode(!_isMainWindowReorderModeEnabled);
    }

    private void OnToggleMiniWindowReorderModeClicked(object sender, RoutedEventArgs e)
    {
        SetMiniWindowReorderMode(!_isMiniWindowReorderModeEnabled);
    }

    private void OnToggleFixedWindowReorderModeClicked(object sender, RoutedEventArgs e)
    {
        SetFixedWindowReorderMode(!_isFixedWindowReorderModeEnabled);
    }

    private void SetMainWindowReorderMode(bool isEnabled)
    {
        _isMainWindowReorderModeEnabled = isEnabled;
        ApplyServiceReorderMode(_mainWindowServices, isEnabled);
        UpdateServiceReorderModeButtonText(MainWindowReorderModeButton, isEnabled);
    }

    private void SetMiniWindowReorderMode(bool isEnabled)
    {
        _isMiniWindowReorderModeEnabled = isEnabled;
        ApplyServiceReorderMode(_miniWindowServices, isEnabled);
        UpdateServiceReorderModeButtonText(MiniWindowReorderModeButton, isEnabled);
    }

    private void SetFixedWindowReorderMode(bool isEnabled)
    {
        _isFixedWindowReorderModeEnabled = isEnabled;
        ApplyServiceReorderMode(_fixedWindowServices, isEnabled);
        UpdateServiceReorderModeButtonText(FixedWindowReorderModeButton, isEnabled);
    }

    private void ResetServiceReorderModes()
    {
        SetMainWindowReorderMode(false);
        SetMiniWindowReorderMode(false);
        SetFixedWindowReorderMode(false);
    }

    private static void ApplyServiceReorderMode(ObservableCollection<ServiceCheckItem> collection, bool isEnabled)
    {
        foreach (var item in collection)
        {
            item.IsReorderModeEnabled = isEnabled;
        }
    }

    private void UpdateAllServiceReorderModeButtonText()
    {
        UpdateServiceReorderModeButtonText(MainWindowReorderModeButton, _isMainWindowReorderModeEnabled);
        UpdateServiceReorderModeButtonText(MiniWindowReorderModeButton, _isMiniWindowReorderModeEnabled);
        UpdateServiceReorderModeButtonText(FixedWindowReorderModeButton, _isFixedWindowReorderModeEnabled);
    }

    private static void UpdateServiceReorderModeButtonText(Button? button, bool isEnabled)
    {
        if (button == null)
        {
            return;
        }

        var loc = LocalizationService.Instance;
        button.Content = $"{ReorderButtonEmoji} {loc.GetString(
            isEnabled
                ? "EnabledServicesDoneReorderingButton"
                : "EnabledServicesReorderButton")}";
    }

    /// <summary>
    /// Move a service one position up in the given collection.
    /// </summary>
    private static void MoveServiceUp(ObservableCollection<ServiceCheckItem> collection, string? serviceId)
    {
        if (string.IsNullOrEmpty(serviceId)) return;
        for (int i = 1; i < collection.Count; i++)
        {
            if (collection[i].ServiceId == serviceId)
            {
                collection.Move(i, i - 1);
                return;
            }
        }
    }

    /// <summary>
    /// Move a service one position down in the given collection.
    /// </summary>
    private static void MoveServiceDown(ObservableCollection<ServiceCheckItem> collection, string? serviceId)
    {
        if (string.IsNullOrEmpty(serviceId)) return;
        for (int i = 0; i < collection.Count - 1; i++)
        {
            if (collection[i].ServiceId == serviceId)
            {
                collection.Move(i, i + 1);
                return;
            }
        }
    }

    private void OnMoveMainServiceUp(object sender, RoutedEventArgs e)
    {
        MoveServiceUp(_mainWindowServices, (sender as FrameworkElement)?.Tag as string);
        OnSettingChanged(sender, e);
    }

    private void OnMoveMainServiceDown(object sender, RoutedEventArgs e)
    {
        MoveServiceDown(_mainWindowServices, (sender as FrameworkElement)?.Tag as string);
        OnSettingChanged(sender, e);
    }

    private void OnMoveMiniServiceUp(object sender, RoutedEventArgs e)
    {
        MoveServiceUp(_miniWindowServices, (sender as FrameworkElement)?.Tag as string);
        OnSettingChanged(sender, e);
    }

    private void OnMoveMiniServiceDown(object sender, RoutedEventArgs e)
    {
        MoveServiceDown(_miniWindowServices, (sender as FrameworkElement)?.Tag as string);
        OnSettingChanged(sender, e);
    }

    private void OnMoveFixedServiceUp(object sender, RoutedEventArgs e)
    {
        MoveServiceUp(_fixedWindowServices, (sender as FrameworkElement)?.Tag as string);
        OnSettingChanged(sender, e);
    }

    private void OnMoveFixedServiceDown(object sender, RoutedEventArgs e)
    {
        MoveServiceDown(_fixedWindowServices, (sender as FrameworkElement)?.Tag as string);
        OnSettingChanged(sender, e);
    }

    /// <summary>
    /// Show the floating save button only when a user-editable setting differs
    /// from the persisted settings snapshot. Some UI events are raised while
    /// refreshing status panels or reselecting an already-saved value; those
    /// should not create an unsaved-changes state.
    /// </summary>
    private void OnSettingChanged(object sender, object e)
    {
        if (_isLoading) return;

        if (ReferenceEquals(sender, LaunchAtStartupToggle))
        {
            _launchAtStartupUserEdited = true;
        }

        if (!DoesChangedControlDifferFromSettings(sender, e) && !HasAnyTrackedSettingChanges())
        {
            _hasUnsavedChanges = false;
            SaveButton.Visibility = Visibility.Collapsed;
            return;
        }

        _hasUnsavedChanges = true;
        SaveButton.Visibility = Visibility.Visible;
    }

    private bool DoesChangedControlDifferFromSettings(object? sender, object? e)
    {
        if (sender is null) return false;

        if (e is PropertyChangedEventArgs { PropertyName: nameof(ServiceCheckItem.IsReorderModeEnabled) or nameof(ServiceCheckItem.IsAvailable) })
        {
            return false;
        }

        if (ReferenceEquals(sender, LocalAIProviderCombo))
        {
            return !SameSetting(GetSelectedTag(LocalAIProviderCombo) ?? "Auto", _settings.LocalAIProvider);
        }

        if (ReferenceEquals(sender, AppThemeCombo))
        {
            return !SameSetting(GetSelectedTag(AppThemeCombo) ?? "System", _settings.AppTheme);
        }

        if (sender is RadioButton { GroupName: "TrayIcon" })
        {
            return !SameSetting(SelectedTrayIconId, TrayIconCatalog.Normalize(_settings.TrayIconId));
        }

        if (ReferenceEquals(sender, AppIconCombo))
        {
            return !SameSetting(GetSelectedTag(AppIconCombo) ?? TrayIconCatalog.DefaultId,
                TrayIconCatalog.Normalize(_settings.AppIconId));
        }

        if (ReferenceEquals(sender, HoverWordLookupModifierCombo))
        {
            return !SameSetting(GetTagComboValue(HoverWordLookupModifierCombo, "Ctrl"), _settings.HoverWordLookupModifier);
        }

        if (ReferenceEquals(sender, HoverWordLookupServiceCombo))
        {
            return !SameSetting(GetTagComboValue(HoverWordLookupServiceCombo, ""), _settings.HoverWordLookupServiceId ?? "");
        }

        if (ReferenceEquals(sender, UILanguageCombo))
        {
            return !SameUiLanguageSetting(GetSelectedTag(UILanguageCombo), _settings.UILanguage);
        }

        if (ReferenceEquals(sender, FirstLanguageCombo))
        {
            return !SameSetting(GetSelectedTag(FirstLanguageCombo) ?? "zh", _settings.FirstLanguage);
        }

        if (ReferenceEquals(sender, SecondLanguageCombo))
        {
            return !SameSetting(GetSelectedTag(SecondLanguageCombo) ?? "en", _settings.SecondLanguage);
        }

        if (ReferenceEquals(sender, EnableInternationalServicesToggle))
        {
            return EnableInternationalServicesToggle.IsOn != _settings.EnableInternationalServices;
        }

        if (ReferenceEquals(sender, AutoSelectTargetToggle))
        {
            return AutoSelectTargetToggle.IsOn != _settings.AutoSelectTargetLanguage;
        }

        if (ReferenceEquals(sender, CloseToBackgroundToggle))
        {
            return CloseToBackgroundToggle.IsOn != _settings.CloseToBackground;
        }

        if (ReferenceEquals(sender, FoundryLocalEndpointBox))
        {
            return !SameSetting(FoundryLocalEndpointBox.Text?.Trim() ?? "", _settings.FoundryLocalEndpoint);
        }

        if (ReferenceEquals(sender, FoundryLocalModelBox))
        {
            var model = FoundryLocalModelBox.Text?.Trim();
            return !SameSetting(string.IsNullOrWhiteSpace(model) ? FoundryLocalService.DefaultModel : model, _settings.FoundryLocalModel);
        }

        if (sender is ServiceCheckItem)
        {
            return ServicesDifferFromSettings();
        }

        return false;
    }

    private bool HasAnyTrackedSettingChanges()
    {
        return AiProfileEditorHasChanges()
            || IsSettingsTabInitialized(SettingsTabId.Services) && ServicesTabSettingsDifferFromSettings()
            || IsSettingsTabInitialized(SettingsTabId.General) && GeneralTabSettingsDifferFromSettings()
            || IsSettingsTabInitialized(SettingsTabId.Labs) && LabsTabSettingsDifferFromSettings()
            || IsSettingsTabInitialized(SettingsTabId.Language) && LanguageTabSettingsDifferFromSettings()
            || IsSettingsTabInitialized(SettingsTabId.Hotkeys) && HotkeyTabSettingsDifferFromSettings()
            || IsSettingsTabInitialized(SettingsTabId.Advanced) && AdvancedTabSettingsDifferFromSettings()
            || IsSettingsTabInitialized(SettingsTabId.Views) && ServicesDifferFromSettings();
    }

    private bool IsSettingsTabInitialized(SettingsTabId tabId)
    {
        return _initializedSettingsTabData.Contains(tabId);
    }

    private bool ServicesTabSettingsDifferFromSettings()
    {
        var openAIEndpoint = OpenAIEndpointBox.Text?.Trim();
        var customModel = CustomOpenAIModelBox.Text?.Trim();
        var ollamaEndpoint = OllamaEndpointBox.Text?.Trim();
        var foundryLocalModel = FoundryLocalModelBox.Text?.Trim();
        var doubaoEndpoint = DoubaoEndpointBox.Text?.Trim();
        var doubaoModel = DoubaoModelBox.Text?.Trim();

        return EnableInternationalServicesToggle.IsOn != _settings.EnableInternationalServices
            || !SameSecret(DeepLKeyBox.Password, _settings.DeepLApiKey)
            || (DeepLFreeCheck.IsChecked ?? true) != _settings.DeepLUseFreeApi
            || (DeepLQualityCheck.IsChecked ?? false) != _settings.DeepLUseQualityOptimized
            || !SameSecret(OpenAIKeyBox.Password, _settings.OpenAIApiKey)
            || !SameSetting(string.IsNullOrWhiteSpace(openAIEndpoint) ? OpenAIService.DefaultEndpoint : openAIEndpoint, _settings.OpenAIEndpoint)
            || !SameSetting(GetTagComboValue(OpenAIApiFormatCombo, "Auto"), string.IsNullOrEmpty(_settings.OpenAIApiFormatOverride) ? "Auto" : _settings.OpenAIApiFormatOverride)
            || !SameSetting(GetEditableComboValue(OpenAIModelCombo, OpenAIService.DefaultModel), _settings.OpenAIModel)
            || !SameSecret(DeepSeekKeyBox.Password, _settings.DeepSeekApiKey)
            || !SameSetting(GetEditableComboValue(DeepSeekModelCombo, "deepseek-chat"), _settings.DeepSeekModel)
            || !SameSecret(GroqKeyBox.Password, _settings.GroqApiKey)
            || !SameSetting(GetEditableComboValue(GroqModelCombo, "llama-3.3-70b-versatile"), _settings.GroqModel)
            || !SameSecret(ZhipuKeyBox.Password, _settings.ZhipuApiKey)
            || !SameSetting(GetEditableComboValue(ZhipuModelCombo, "glm-4.5-flash"), _settings.ZhipuModel)
            || !SameSecret(KimiKeyBox.Password, _settings.KimiApiKey)
            || !SameSetting(GetEditableComboValue(KimiModelCombo, "kimi-k2-turbo-preview"), _settings.KimiModel)
            || !SameSetting(GetEditableComboValue(CopilotModelCombo, "gpt-6-luna"), _settings.CopilotModel)
            || !SameSecret(GeminiKeyBox.Password, _settings.GeminiApiKey)
            || !SameSetting(GetEditableComboValue(GeminiModelCombo, "gemini-2.5-flash"), _settings.GeminiModel)
            || !SameSetting(CustomOpenAIEndpointBox.Text?.Trim() ?? "", _settings.CustomOpenAIEndpoint)
            || !SameSecret(CustomOpenAIKeyBox.Password, _settings.CustomOpenAIApiKey)
            || !SameSetting(string.IsNullOrWhiteSpace(customModel) ? "gpt-3.5-turbo" : customModel, _settings.CustomOpenAIModel)
            || !SameSetting(string.IsNullOrWhiteSpace(ollamaEndpoint) ? "http://localhost:11434/v1/chat/completions" : ollamaEndpoint, _settings.OllamaEndpoint)
            || !SameSetting(GetEditableComboValue(OllamaModelCombo, "llama3.2"), _settings.OllamaModel)
            || !SameSetting(GetTagComboValue(OllamaPromptStyleCombo, "Standard"), _settings.OllamaPromptStyle)
            || !SameSetting(OllamaCustomPromptBox.Text?.Trim() ?? "", _settings.OllamaCustomPrompt)
            || !SameSetting(GetSelectedTag(LocalAIProviderCombo) ?? "Auto", _settings.LocalAIProvider)
            || !SameSetting(FoundryLocalEndpointBox.Text?.Trim() ?? "", _settings.FoundryLocalEndpoint)
            || !SameSetting(string.IsNullOrWhiteSpace(foundryLocalModel) ? FoundryLocalService.DefaultModel : foundryLocalModel, _settings.FoundryLocalModel)
            || !SameSetting(GetEditableComboValue(OpenRouterModelCombo, "openrouter/free"), _settings.OpenRouterModel)
            || !SameSecret(OpenRouterKeyBox.Password, _settings.OpenRouterApiKey)
            || !SameSetting(GetEditableComboValue(OrcaRouterModelCombo, "orcarouter/free"), _settings.OrcaRouterModel)
            || !SameSecret(OrcaRouterKeyBox.Password, _settings.OrcaRouterApiKey)
            || !SameSecret(DoubaoKeyBox.Password, _settings.DoubaoApiKey)
            || !SameSetting(string.IsNullOrWhiteSpace(doubaoEndpoint) ? "https://ark.cn-beijing.volces.com/api/v3/responses" : doubaoEndpoint, _settings.DoubaoEndpoint)
            || !SameSetting(string.IsNullOrWhiteSpace(doubaoModel) ? "doubao-seed-translation-250915" : doubaoModel, _settings.DoubaoModel)
            || !SameSecret(CaiyunKeyBox.Password, _settings.CaiyunApiKey)
            || !SameSecret(NiuTransKeyBox.Password, _settings.NiuTransApiKey)
            || !SameSecret(VolcanoAccessKeyIdBox.Password, _settings.VolcanoAccessKeyId)
            || !SameSecret(VolcanoSecretAccessKeyBox.Password, _settings.VolcanoSecretAccessKey)
            || !SameSecret(YoudaoAppKeyBox.Password, _settings.YoudaoAppKey)
            || !SameSecret(YoudaoAppSecretBox.Password, _settings.YoudaoAppSecret)
            || YoudaoUseOfficialApiToggle.IsOn != _settings.YoudaoUseOfficialApi
            || ClaudeCodeEnabledToggle.IsOn != _settings.ClaudeCodeEnabled
            || !SameSetting(GetEditableComboValue(ClaudeCodeModelCombo, ClaudeCodeService.DefaultModel), _settings.ClaudeCodeModel)
            || !SameSetting(ClaudeCodeExecutablePathBox.Text?.Trim() ?? "", _settings.ClaudeCodeExecutablePath)
            || CodexEnabledToggle.IsOn != _settings.CodexEnabled
            || !SameSetting(GetEditableComboValue(CodexModelCombo, CodexCliService.DefaultModel), _settings.CodexModel)
            || !SameSetting(
                GetTagComboValue(CodexReasoningEffortCombo, CodexCliService.DefaultReasoningEffort),
                _settings.CodexReasoningEffort);
    }

    private bool GeneralTabSettingsDifferFromSettings()
    {
        return !SameSetting(GetSelectedTag(AppThemeCombo) ?? "System", _settings.AppTheme)
            || MinimizeToTrayToggle.IsOn != _settings.MinimizeToTray
            || MinimizeToTrayOnStartupToggle.IsOn != _settings.MinimizeToTrayOnStartup
            || CloseToBackgroundToggle.IsOn != _settings.CloseToBackground
            || !SameSetting(GetSelectedTag(AppIconCombo) ?? TrayIconCatalog.DefaultId, TrayIconCatalog.Normalize(_settings.AppIconId))
            || ClipboardMonitorToggle.IsOn != _settings.ClipboardMonitoring
            || MouseSelectionTranslateToggle.IsOn != _settings.MouseSelectionTranslate
            || !SameSequence(GetCommaSeparatedValues(MouseSelectionExcludedAppsBox.Text), _settings.MouseSelectionExcludedApps)
            || !SameSequence(GetCommaSeparatedValues(MouseSelectionGameExcludedAppsBox.Text), _settings.MouseSelectionGameExcludedApps)
            || !SameSequence(GetCommaSeparatedValues(MouseSelectionCopyAllowedAppsBox.Text), _settings.MouseSelectionCopyAllowedApps)
            || AlwaysOnTopToggle.IsOn != _settings.AlwaysOnTop
            || (_launchAtStartupUserEdited && LaunchAtStartupToggle.IsOn != _settings.LaunchAtStartup)
            || !SameDouble(TtsSpeedSlider.Value, _settings.TtsSpeed)
            || !SameSetting(_pendingTtsVoiceId, _settings.SelectedTtsVoiceId)
            || AutoPlayTranslationToggle.IsOn != _settings.AutoPlayTranslation
            || HideEmptyServiceResultsToggle.IsOn != _settings.HideEmptyServiceResults
            || MarkdownResultRenderingToggle.IsOn != _settings.MarkdownResultRenderingEnabled
            || EnableLocalDictionarySuggestionsToggle.IsOn != _settings.EnableLocalDictionarySuggestions
            || !SameDouble(ResultFontScaleSlider.Value, _settings.ResultFontScale)
            || !SameDouble(PhoneticFontScaleSlider.Value, _settings.PhoneticFontScale)
            || (int)Math.Round(MouseSelectionPopDelaySlider.Value) != _settings.MouseSelectionPopDelayMs
            || CompactModeToggle.IsOn != _settings.CompactMode
            || ShowOcrButtonToggle.IsOn != _settings.ShowOcrButton
            || ShowPinButtonToggle.IsOn != _settings.ShowPinButton
            || ShowSourcePlayButtonToggle.IsOn != _settings.ShowSourcePlayButton
            || ShowSwapButtonToggle.IsOn != _settings.ShowSwapButton;
    }

    private bool LabsTabSettingsDifferFromSettings()
    {
        return AiContextLabToggle.IsOn != _settings.AiContextLabEnabled
            || AiWordRefinementLabToggle.IsOn != _settings.AiWordRefinementLabEnabled
            || AnkiEnabledToggle.IsOn != _settings.AnkiEnabled
            || AnkiQuickAddToggle.IsOn != _settings.AnkiQuickAdd
            || !SameSetting(GetSelectedTag(AnkiPreferredActionCombo) ?? SettingsService.AnkiPreferredFavorite, _settings.AnkiPreferredAction)
            || (GetSelectedTag(AnkiTargetPolicyCombo) == "Last") != _settings.AnkiRememberLast
            || !SameSetting(SelectedTrayIconId, TrayIconCatalog.Normalize(_settings.TrayIconId))
            || HoverWordLookupToggle.IsOn != _settings.HoverWordLookupEnabled
            || !SameSetting(GetTagComboValue(HoverWordLookupModifierCombo, "Ctrl"), _settings.HoverWordLookupModifier)
            || HoverWordLookupOcrFallbackToggle.IsOn != _settings.HoverWordLookupUseOcrFallback
            || (int)Math.Round(HoverWordLookupDelaySlider.Value) != _settings.HoverWordLookupDelayMs
            || !SameSetting(GetTagComboValue(HoverWordLookupServiceCombo, ""), _settings.HoverWordLookupServiceId ?? "");
    }

    private bool LanguageTabSettingsDifferFromSettings()
    {
        return !SameSetting(GetSelectedTag(FirstLanguageCombo) ?? "zh", _settings.FirstLanguage)
            || !SameSetting(GetSelectedTag(SecondLanguageCombo) ?? "en", _settings.SecondLanguage)
            || !SameUiLanguageSetting(GetSelectedTag(UILanguageCombo), _settings.UILanguage)
            || AutoSelectTargetToggle.IsOn != _settings.AutoSelectTargetLanguage
            || !SettingsPresentationComparison.LanguagesEqual(_languageItems.Where(item => item.IsSelected).Select(item => item.Tag), _settings.SelectedLanguages);
    }

    private bool HotkeyTabSettingsDifferFromSettings()
    {
        return !SameHotkey(ShowHotkeyBox.Text, _settings.ShowWindowHotkey)
            || !SameHotkey(TranslateHotkeyBox.Text, _settings.TranslateSelectionHotkey)
            || !SameHotkey(ShowMiniHotkeyBox.Text, _settings.ShowMiniWindowHotkey)
            || !SameHotkey(ShowFixedHotkeyBox.Text, _settings.ShowFixedWindowHotkey)
            || !SameHotkey(OcrTranslateHotkeyBox.Text, _settings.OcrTranslateHotkey)
            || !SameHotkey(SilentOcrHotkeyBox.Text, _settings.SilentOcrHotkey)
            || ShowHotkeyEnabledToggle.IsOn != _settings.EnableShowWindowHotkey
            || TranslateHotkeyEnabledToggle.IsOn != _settings.EnableTranslateSelectionHotkey
            || ShowMiniHotkeyEnabledToggle.IsOn != _settings.EnableShowMiniWindowHotkey
            || ShowFixedHotkeyEnabledToggle.IsOn != _settings.EnableShowFixedWindowHotkey
            || OcrTranslateHotkeyEnabledToggle.IsOn != _settings.EnableOcrTranslateHotkey
            || SilentOcrHotkeyEnabledToggle.IsOn != _settings.EnableSilentOcrHotkey;
    }

    private bool AdvancedTabSettingsDifferFromSettings()
    {
        var ocrOptions = GetCurrentOcrServiceOptions();

        return ocrOptions.Engine != _settings.OcrEngine
            || !SameSetting(ocrOptions.ApiKey, _settings.OcrApiKey)
            || !SameSetting(ocrOptions.Endpoint, _settings.OcrEndpoint)
            || (ocrOptions.Engine != OcrEngineType.PpOcrV6 && !SameSetting(ocrOptions.Model, _settings.OcrModel))
            || !SameSetting(ocrOptions.SystemPrompt, _settings.OcrSystemPrompt)
            || ocrOptions.EnableThinking != _settings.OcrEnableThinking
            || PpOcrV6SettingsDifferFromSettings()
            || ProxyEnabledToggle.IsOn != _settings.ProxyEnabled
            || ProxyBypassLocalToggle.IsOn != _settings.ProxyBypassLocal
            || ProxyBypassChinaToggle.IsOn != _settings.ProxyBypassChina
            || !SameSetting(ProxyUriBox.Text?.Trim() ?? "", _settings.ProxyUri)
            || !SameSetting(GetSelectedTag(LayoutDetectionModeCombo) ?? "Auto", _settings.LayoutDetectionMode)
            || !SameSetting(GetSelectedTag(VisionLayoutServiceCombo) ?? "gemini", _settings.VisionLayoutServiceId)
            || !SameSetting(FormulaFontPatternBox.Text?.Trim() ?? "", _settings.FormulaFontPattern)
            || !SameSetting(FormulaCharPatternBox.Text?.Trim() ?? "", _settings.FormulaCharPattern)
            || TranslationCacheToggle.IsOn != _settings.EnableTranslationCache
            || !SameSetting(CustomPromptBox.Text?.Trim() ?? "", _settings.LongDocCustomPrompt);
    }

    private bool ServicesDifferFromSettings()
    {
        return !SameSequence(GetEnabledServicesFromCollection(_mainWindowServices), _settings.MainWindowEnabledServices)
            || !SameSequence(GetEnabledServicesFromCollection(_miniWindowServices), _settings.MiniWindowEnabledServices)
            || !SameSequence(GetEnabledServicesFromCollection(_fixedWindowServices), _settings.FixedWindowEnabledServices)
            || !SettingsPresentationComparison.QueryModesEqual(GetEnabledQueryFromCollection(_mainWindowServices), _settings.MainWindowServiceEnabledQuery)
            || !SettingsPresentationComparison.QueryModesEqual(GetEnabledQueryFromCollection(_miniWindowServices), _settings.MiniWindowServiceEnabledQuery)
            || !SettingsPresentationComparison.QueryModesEqual(GetEnabledQueryFromCollection(_fixedWindowServices), _settings.FixedWindowServiceEnabledQuery);
    }

    private static bool SameSetting(string? current, string? saved)
    {
        return string.Equals(current ?? "", saved ?? "", StringComparison.Ordinal);
    }

    /// <summary>
    /// Compares hotkeys by meaning, not text. The box shows "Ctrl+;" while the
    /// setting stores "Ctrl+OemSemicolon", so a raw string comparison would mark
    /// the page dirty the moment it loads.
    /// </summary>
    private static bool SameHotkey(string? current, string? saved)
    {
        return HotkeyParser.AreEquivalent(current, saved);
    }

    private static bool SameSecret(string? current, string? saved)
    {
        var normalizedCurrent = string.IsNullOrWhiteSpace(current) ? null : current;
        return string.Equals(normalizedCurrent, saved, StringComparison.Ordinal);
    }

    private static bool SameUiLanguageSetting(string? current, string? saved)
    {
        var currentLanguage = current ?? LocalizationService.Instance.CurrentLanguage;
        var savedLanguage = string.IsNullOrWhiteSpace(saved)
            ? LocalizationService.Instance.CurrentLanguage
            : saved;
        return string.Equals(currentLanguage, savedLanguage, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameDouble(double current, double saved)
    {
        return Math.Abs(current - saved) < 0.0001;
    }

    private static List<string> GetCommaSeparatedValues(string? value)
    {
        return (value ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0)
            .ToList();
    }

    private static bool SameSequence(IReadOnlyList<string> current, IReadOnlyList<string> saved)
    {
        return current.SequenceEqual(saved, StringComparer.OrdinalIgnoreCase);
    }

    private static bool SameDictionary(IReadOnlyDictionary<string, bool> current, IReadOnlyDictionary<string, bool> saved)
    {
        return current.Count == saved.Count
            && current.All(pair => saved.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    private void OnDeepLModeChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        ApplyDeepLModeMutualExclusion();
        OnSettingChanged(sender, e);
    }

    private void ApplyDeepLModeMutualExclusion()
    {
        var useQualityOptimized = DeepLQualityCheck.IsChecked == true;
        if (useQualityOptimized && DeepLFreeCheck.IsChecked == true)
        {
            // Suppress re-entry into OnDeepLModeChanged from the IsChecked mutation;
            // we'll call OnSettingChanged once from the outer handler.
            var wasLoading = _isLoading;
            _isLoading = true;
            try { DeepLFreeCheck.IsChecked = false; }
            finally { _isLoading = wasLoading; }
        }

        DeepLFreeCheck.IsEnabled = !useQualityOptimized;
        UpdateDeepLApiKeyRequirementUi();
    }

    private void UpdateDeepLApiKeyRequirementUi()
    {
        DeepLKeyHeaderText.Text = LocalizationService.Instance.GetString(
            DeepLQualityCheck.IsChecked == true ? "ApiKey" : "ApiKeyOptional");
    }

    private async Task<bool> ValidateDeepLQualityApiKeyAsync(string titleKey)
    {
        if (DeepLQualityCheck.IsChecked != true || !string.IsNullOrWhiteSpace(DeepLKeyBox.Password))
        {
            return true;
        }

        var loc = LocalizationService.Instance;
        var message = loc.GetString("DeepLQualityApiKeyRequiredMessage");
        if (titleKey == "TestFailedTitle")
        {
            await ShowTestFailureAsync(message);
        }
        else
        {
            await ShowSimpleDialogAsync(loc.GetString(titleKey), message);
        }
        return false;
    }

    private void LoadSettings(bool deferLazyTabData = false)
    {
        if (ShouldLoadSettingsTab(SettingsTabId.Services, deferLazyTabData))
        {
            // International services toggle
            EnableInternationalServicesToggle.IsOn = _settings.EnableInternationalServices;

            // DeepL settings (SettingsService normalizes on Load: Quality => !Free)
            DeepLKeyBox.Password = _settings.DeepLApiKey ?? string.Empty;
            DeepLFreeCheck.IsChecked = _settings.DeepLUseFreeApi;
            DeepLQualityCheck.IsChecked = _settings.DeepLUseQualityOptimized;
            ApplyDeepLModeMutualExclusion();

            // OpenAI settings
            OpenAIKeyBox.Password = _settings.OpenAIApiKey ?? string.Empty;
            OpenAIEndpointBox.Text = _settings.OpenAIEndpoint;
            SetTagComboValue(OpenAIApiFormatCombo, _settings.OpenAIApiFormatOverride, "Auto");
            SetEditableComboValue(OpenAIModelCombo, _settings.OpenAIModel);

            // DeepSeek settings
            DeepSeekKeyBox.Password = _settings.DeepSeekApiKey ?? string.Empty;
            SetEditableComboValue(DeepSeekModelCombo, _settings.DeepSeekModel);

            // Groq settings
            GroqKeyBox.Password = _settings.GroqApiKey ?? string.Empty;
            SetEditableComboValue(GroqModelCombo, _settings.GroqModel);

            // Zhipu settings
            ZhipuKeyBox.Password = _settings.ZhipuApiKey ?? string.Empty;
            SetEditableComboValue(ZhipuModelCombo, _settings.ZhipuModel);

            // Kimi settings
            KimiKeyBox.Password = _settings.KimiApiKey ?? string.Empty;
            SetEditableComboValue(KimiModelCombo, _settings.KimiModel);

            // GitHub Copilot sidecar settings
            SetEditableComboValue(CopilotModelCombo, _settings.CopilotModel);

            // Gemini settings
            GeminiKeyBox.Password = _settings.GeminiApiKey ?? string.Empty;
            SetEditableComboValue(GeminiModelCombo, _settings.GeminiModel);

            // Custom OpenAI settings
            CustomOpenAIEndpointBox.Text = _settings.CustomOpenAIEndpoint;
            CustomOpenAIKeyBox.Password = _settings.CustomOpenAIApiKey ?? string.Empty;
            CustomOpenAIModelBox.Text = _settings.CustomOpenAIModel;

            // Ollama settings
            OllamaEndpointBox.Text = _settings.OllamaEndpoint;
            OllamaModelCombo.Text = _settings.OllamaModel;
            SelectComboByTag(OllamaPromptStyleCombo,
                Easydict.TranslationService.Models.OllamaPromptStyleParser.Parse(_settings.OllamaPromptStyle).ToString());
            OllamaCustomPromptBox.Text = _settings.OllamaCustomPrompt;
            UpdateOllamaCustomPromptVisibility();

            // Foundry Local settings
            FoundryLocalEndpointBox.Text = _settings.FoundryLocalEndpoint;
            FoundryLocalModelBox.Text = _settings.FoundryLocalModel;

            // OpenRouter settings
            SetEditableComboValue(OpenRouterModelCombo, _settings.OpenRouterModel);
            OpenRouterKeyBox.Password = _settings.OpenRouterApiKey ?? string.Empty;

            // OrcaRouter settings
            SetEditableComboValue(OrcaRouterModelCombo, _settings.OrcaRouterModel);
            OrcaRouterKeyBox.Password = _settings.OrcaRouterApiKey ?? string.Empty;
            ApplyOrcaRouterSignInLocalization(LocalizationService.Instance);

            // Doubao settings
            DoubaoKeyBox.Password = _settings.DoubaoApiKey ?? string.Empty;
            DoubaoEndpointBox.Text = _settings.DoubaoEndpoint;
            DoubaoModelBox.Text = _settings.DoubaoModel;

            // Caiyun settings
            CaiyunKeyBox.Password = _settings.CaiyunApiKey ?? string.Empty;

            // NiuTrans settings
            NiuTransKeyBox.Password = _settings.NiuTransApiKey ?? string.Empty;

            // Volcano settings
            VolcanoAccessKeyIdBox.Password = _settings.VolcanoAccessKeyId ?? string.Empty;
            VolcanoSecretAccessKeyBox.Password = _settings.VolcanoSecretAccessKey ?? string.Empty;

            // Youdao settings
            YoudaoAppKeyBox.Password = _settings.YoudaoAppKey ?? string.Empty;
            YoudaoAppSecretBox.Password = _settings.YoudaoAppSecret ?? string.Empty;
            YoudaoUseOfficialApiToggle.IsOn = _settings.YoudaoUseOfficialApi;

            // Agent CLI settings (Claude Code / Codex)
            ClaudeCodeEnabledToggle.IsOn = _settings.ClaudeCodeEnabled;
            SetEditableComboValue(ClaudeCodeModelCombo, _settings.ClaudeCodeModel);
            ClaudeCodeExecutablePathBox.Text = _settings.ClaudeCodeExecutablePath;
            CodexEnabledToggle.IsOn = _settings.CodexEnabled;
            SetEditableComboValue(CodexModelCombo, _settings.CodexModel);
            SetTagComboValue(
                CodexReasoningEffortCombo,
                _settings.CodexReasoningEffort,
                CodexCliService.DefaultReasoningEffort);

            // Restore test status indicators
            RestoreTestStatusIndicators();

            BeginLocalAIStatusSnapshot();
            try
            {
                // Also initializes the OpenVINO panel (status + StatusChanged
                // subscription) when it is visible for the selected provider.
                InitializeLocalAIProviderCombo();

                // Probe Windows AI (Phi Silica) availability and attach to any
                // shared preparation task started from another surface.
                InitializePhiSilicaPanel();
                InitializeFoundryLocalPanel();

                if (!_openVinoSubscribed)
                {
                    // Same for the OpenVINO local NLLB provider: read cache status and
                    // subscribe to status-change events for download progress.
                    InitializeOpenVinoPanel();
                }
            }
            finally
            {
                EndLocalAIStatusSnapshot();
            }
        }

        if (ShouldLoadSettingsTab(SettingsTabId.Plugins, deferLazyTabData))
        {
            UpdateBobPluginsSummary();
            BuildInstalledBobPluginsConfigUI();
            BuildTextActionsUI();
        }

        if (ShouldLoadSettingsTab(SettingsTabId.General, deferLazyTabData))
        {
            // TTS settings
            TtsSpeedSlider.Value = _settings.TtsSpeed;
            AutoPlayTranslationToggle.IsOn = _settings.AutoPlayTranslation;
            _pendingTtsVoiceId = _settings.SelectedTtsVoiceId;

            _ = LoadTtsVoicesAsync();

            // App Theme - select based on current setting
            SelectComboByTag(AppThemeCombo, _settings.AppTheme);

            MinimizeToTrayToggle.IsOn = _settings.MinimizeToTray;
            CloseToBackgroundToggle.IsOn = _settings.CloseToBackground;
            SelectComboByTag(AppIconCombo, TrayIconCatalog.Normalize(_settings.AppIconId));
            MinimizeToTrayOnStartupToggle.IsOn = _settings.MinimizeToTrayOnStartup;
            ClipboardMonitorToggle.IsOn = _settings.ClipboardMonitoring;
            MouseSelectionTranslateToggle.IsOn = _settings.MouseSelectionTranslate;
            HistoryEnabledToggle.IsOn = _settings.HistoryEnabled;
            HistoryRetentionDaysBox.Value = _settings.HistoryRetentionDays;
            HistoryRetentionDaysBox.IsEnabled = _settings.HistoryEnabled;
            MouseSelectionExcludedAppsBox.Text = string.Join(", ", _settings.MouseSelectionExcludedApps);
            MouseSelectionGameExcludedAppsBox.Text = string.Join(", ", _settings.MouseSelectionGameExcludedApps);
            MouseSelectionCopyAllowedAppsBox.Text = string.Join(", ", _settings.MouseSelectionCopyAllowedApps);
            MouseSelectionOptionsPanel.Visibility = _settings.MouseSelectionTranslate
                ? Visibility.Visible : Visibility.Collapsed;
            AlwaysOnTopToggle.IsOn = _settings.AlwaysOnTop;
            ResultFontScaleSlider.Value = _settings.ResultFontScale;
            PhoneticFontScaleSlider.Value = Math.Clamp(
                _settings.PhoneticFontScale, PhoneticFontScaleSlider.Minimum, PhoneticFontScaleSlider.Maximum);
            MouseSelectionPopDelaySlider.Value = _settings.MouseSelectionPopDelayMs;
            CompactModeToggle.IsOn = _settings.CompactMode;
            ShowOcrButtonToggle.IsOn = _settings.ShowOcrButton;
            ShowPinButtonToggle.IsOn = _settings.ShowPinButton;
            ShowSourcePlayButtonToggle.IsOn = _settings.ShowSourcePlayButton;
            ShowSwapButtonToggle.IsOn = _settings.ShowSwapButton;
            LaunchAtStartupToggle.IsOn = _settings.LaunchAtStartup;
            _ = SyncLaunchAtStartupToggleFromSystemAsync();
            HideEmptyServiceResultsToggle.IsOn = _settings.HideEmptyServiceResults;
            MarkdownResultRenderingToggle.IsOn = _settings.MarkdownResultRenderingEnabled;
            EnableLocalDictionarySuggestionsToggle.IsOn = _settings.EnableLocalDictionarySuggestions;
            var localDictionarySuggestionsState = GetLocalDictionarySuggestionsToggleState(_settings.ImportedMdxDictionaries.Count);
            EnableLocalDictionarySuggestionsToggle.IsEnabled = localDictionarySuggestionsState.IsEnabled;
            EnableLocalDictionarySuggestionsHintText.Text = localDictionarySuggestionsState.HintText;
            EnableLocalDictionarySuggestionsHintText.Visibility = string.IsNullOrEmpty(localDictionarySuggestionsState.HintText)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if (ShouldLoadSettingsTab(SettingsTabId.Labs, deferLazyTabData))
        {
            AiContextLabToggle.IsOn = _settings.AiContextLabEnabled;
            AiWordRefinementLabToggle.IsOn = _settings.AiWordRefinementLabEnabled;
            ApplyAiRefinementPreviewFeatureFlags();
            AnkiEnabledToggle.IsOn = _settings.AnkiEnabled;
            AnkiQuickAddToggle.IsOn = _settings.AnkiQuickAdd;
            SelectComboByTag(AnkiPreferredActionCombo, _settings.AnkiPreferredAction);
            SelectComboByTag(AnkiTargetPolicyCombo, _settings.AnkiRememberLast ? "Last" : "Default");
            AnkiOptionsPanel.Visibility = _settings.AnkiEnabled ? Visibility.Visible : Visibility.Collapsed;
            SelectTrayIconOption(_settings.TrayIconId);
            UpdateTrayIconOptions();
            HoverWordLookupToggle.IsOn = _settings.HoverWordLookupEnabled;
            SetTagComboValue(HoverWordLookupModifierCombo, _settings.HoverWordLookupModifier, "Ctrl");
            HoverWordLookupOcrFallbackToggle.IsOn = _settings.HoverWordLookupUseOcrFallback;
            HoverWordLookupDelaySlider.Value = _settings.HoverWordLookupDelayMs;
            HoverWordLookupDelayValueText.Text = $"{_settings.HoverWordLookupDelayMs} ms";
            PopulateHoverWordLookupServiceCombo();
            AppendAiProfileChoices(HoverWordLookupServiceCombo);
            SetTagComboValue(HoverWordLookupServiceCombo, _settings.HoverWordLookupServiceId, "");
            HoverWordLookupPanel.Visibility = _settings.HoverWordLookupEnabled
                ? Visibility.Visible : Visibility.Collapsed;
        }

        if (ShouldLoadSettingsTab(SettingsTabId.Language, deferLazyTabData))
        {
            // Language preferences
            SelectComboByTag(FirstLanguageCombo, _settings.FirstLanguage);
            SelectComboByTag(SecondLanguageCombo, _settings.SecondLanguage);
            AutoSelectTargetToggle.IsOn = _settings.AutoSelectTargetLanguage;

            // UI Language - select based on current setting or system default
            var currentLanguage = LocalizationService.Instance.CurrentLanguage;
            SelectComboByTag(UILanguageCombo, currentLanguage);
        }

        if (ShouldLoadSettingsTab(SettingsTabId.Hotkeys, deferLazyTabData))
        {
            // Saved values are canonical; show OEM keys as the character they type
            // on the active layout so the box reads like the physical keyboard.
            ShowHotkeyBox.Text = HotkeyParser.FormatForDisplay(_settings.ShowWindowHotkey);
            TranslateHotkeyBox.Text = HotkeyParser.FormatForDisplay(_settings.TranslateSelectionHotkey);
            ShowMiniHotkeyBox.Text = HotkeyParser.FormatForDisplay(_settings.ShowMiniWindowHotkey);
            ShowFixedHotkeyBox.Text = HotkeyParser.FormatForDisplay(_settings.ShowFixedWindowHotkey);
            OcrTranslateHotkeyBox.Text = HotkeyParser.FormatForDisplay(_settings.OcrTranslateHotkey);
            SilentOcrHotkeyBox.Text = HotkeyParser.FormatForDisplay(_settings.SilentOcrHotkey);
            ShowHotkeyEnabledToggle.IsOn = _settings.EnableShowWindowHotkey;
            TranslateHotkeyEnabledToggle.IsOn = _settings.EnableTranslateSelectionHotkey;
            ShowMiniHotkeyEnabledToggle.IsOn = _settings.EnableShowMiniWindowHotkey;
            ShowFixedHotkeyEnabledToggle.IsOn = _settings.EnableShowFixedWindowHotkey;
            OcrTranslateHotkeyEnabledToggle.IsOn = _settings.EnableOcrTranslateHotkey;
            SilentOcrHotkeyEnabledToggle.IsOn = _settings.EnableSilentOcrHotkey;
        }

        if (ShouldLoadSettingsTab(SettingsTabId.Advanced, deferLazyTabData))
        {
            // OCR Engine settings
            SelectComboByTag(OcrEngineCombo, _settings.OcrEngine.ToString());
            OcrApiKeyBox.Password = _settings.OcrApiKey ?? string.Empty;
            OcrEndpointBox.Text = _settings.OcrEndpoint;
            OcrModelBox.Text = PpOcrV6ModelCatalog.TryGet(_settings.OcrModel, out _)
                ? OcrServiceOptions.DefaultModel
                : _settings.OcrModel;
            OcrSystemPromptBox.Text = _settings.OcrSystemPrompt;
            OcrEnableThinkingToggle.IsOn = _settings.OcrEnableThinking;
            InitializePpOcrV6Settings();
            ApplyOcrEngineDefaultsIfNeeded(GetSelectedOcrEngine());
            UpdateOcrEngineUI();

            // HTTP Proxy settings
            ProxyEnabledToggle.IsOn = _settings.ProxyEnabled;
            ProxyUriBox.Text = _settings.ProxyUri;
            ProxyBypassLocalToggle.IsOn = _settings.ProxyBypassLocal;
            ProxyBypassChinaToggle.IsOn = _settings.ProxyBypassChina;

            // Layout Detection settings
            SelectComboByTag(LayoutDetectionModeCombo, _settings.LayoutDetectionMode);
            SelectComboByTag(VisionLayoutServiceCombo, _settings.VisionLayoutServiceId);
            RefreshVisionLayoutProfileChoices();
            UpdateLayoutDetectionUI();

            // Formula Detection
            FormulaFontPatternBox.Text = _settings.FormulaFontPattern;
            FormulaCharPatternBox.Text = _settings.FormulaCharPattern;

            // Translation Cache
            TranslationCacheToggle.IsOn = _settings.EnableTranslationCache;

            // Custom Prompt
            CustomPromptBox.Text = _settings.LongDocCustomPrompt;
        }

        if (ShouldLoadSettingsTab(SettingsTabId.Views, deferLazyTabData))
        {
            // Enabled services for each window (populate from TranslationManager.Services)
            // Acquire handle once for all three collections to avoid repeated handle acquisition
            UnregisterServiceCollectionHandlers(_mainWindowServices);
            UnregisterServiceCollectionHandlers(_miniWindowServices);
            UnregisterServiceCollectionHandlers(_fixedWindowServices);
            using (var handle = TranslationManagerService.Instance.AcquireHandle())
            {
                var manager = handle.Manager;
                PopulateServiceCollection(_mainWindowServices, _settings.MainWindowEnabledServices, _settings.MainWindowServiceEnabledQuery, manager, _pendingEnableInternationalServices);
                PopulateServiceCollection(_miniWindowServices, _settings.MiniWindowEnabledServices, _settings.MiniWindowServiceEnabledQuery, manager, _pendingEnableInternationalServices);
                PopulateServiceCollection(_fixedWindowServices, _settings.FixedWindowEnabledServices, _settings.FixedWindowServiceEnabledQuery, manager, _pendingEnableInternationalServices);
            }
            ResetServiceReorderModes();
            if (_changeHandlersRegistered)
            {
                RegisterServiceCollectionHandlers(_mainWindowServices);
                RegisterServiceCollectionHandlers(_miniWindowServices);
                RegisterServiceCollectionHandlers(_fixedWindowServices);
            }
        }

        if (ShouldLoadSettingsTab(SettingsTabId.About, deferLazyTabData))
        {
            // Set version from assembly metadata
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            VersionText.Text = $"Version {version?.ToString(3) ?? "Unknown"}";
        }
    }

    /// <summary>
    /// Restores test success indicators based on persisted ServiceTestStatus.
    /// </summary>
    private void RestoreTestStatusIndicators()
    {
        var statusMap = new Dictionary<string, TextBlock>
        {
            ["deepl"] = DeepLStatusText,
            ["openai"] = OpenAIStatusText,
            ["deepseek"] = DeepSeekStatusText,
            ["groq"] = GroqStatusText,
            ["zhipu"] = ZhipuStatusText,
            ["kimi"] = KimiStatusText,
            ["copilot"] = CopilotStatusText,
            ["gemini"] = GeminiStatusText,
            ["custom-openai"] = CustomOpenAIStatusText,
            ["ollama"] = OllamaStatusText,
            ["openrouter"] = OpenRouterStatusText,
            ["orcarouter"] = OrcaRouterStatusText,
            ["doubao"] = DoubaoStatusText,
            ["caiyun"] = CaiyunStatusText,
            ["niutrans"] = NiuTransStatusText,
            ["volcano"] = VolcanoStatusText,
            ["claude-code"] = ClaudeCodeStatusText,
            ["codex"] = CodexStatusText
        };

        foreach (var (serviceId, indicator) in statusMap)
        {
            if (_settings.ServiceTestStatus.TryGetValue(serviceId, out var passed) && passed)
            {
                indicator.Visibility = Visibility.Visible;
            }
        }

        UpdateImportedMdxSummary();
        BuildImportedMdxConfigUI();
    }

    private void UpdateImportedMdxSummary()
    {
        ImportedMdxSummaryText.Text = _settings.ImportedMdxDictionaries.Count switch
        {
            0 => "No MDX dictionaries imported",
            1 => "1 MDX dictionary imported",
            var c => $"{c} MDX dictionaries imported"
        };
    }

    internal static (bool IsEnabled, string HintText) GetLocalDictionarySuggestionsToggleState(int importedDictionaryCount)
    {
        if (importedDictionaryCount > 0)
        {
            return (true, string.Empty);
        }

        return (false, "Import a custom MDX dictionary to enable input suggestions.");
    }

    /// <summary>
    /// Dynamically builds Expander config UI for each imported MDX dictionary.
    /// Encrypted dictionaries show email/regcode fields + test button.
    /// Non-encrypted dictionaries show a "ready to use" status.
    /// All dictionaries show file path and a delete button.
    /// </summary>
    private void BuildImportedMdxConfigUI()
    {
        ImportedMdxConfigPanel.Children.Clear();
        _mdxCredentialFields.Clear();

        var allDicts = _settings.ImportedMdxDictionaries;
        if (allDicts.Count == 0)
        {
#if DEBUG
            LogObjectState("BuildImportedMdxConfigUI empty");
#endif
            return;
        }

        // Sync IsEncrypted from live services (handles stale settings data)
        using var handle = TranslationManagerService.Instance.AcquireHandle();
        bool settingsChanged = false;
        foreach (var d in allDicts)
        {
            if (handle.Manager.Services.TryGetValue(d.ServiceId, out var svc)
                && svc is MdxDictionaryTranslationService mdx
                && mdx.IsEncrypted != d.IsEncrypted)
            {
                d.IsEncrypted = mdx.IsEncrypted;
                settingsChanged = true;
            }
        }
        if (settingsChanged) _settings.Save();

        var loc = LocalizationService.Instance;

        foreach (var dict in allDicts)
        {
            var expander = new Expander
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };

            // Header with name (icon varies by encryption status) and status indicator
            var headerGrid = new Grid();
            // Strip any existing emoji prefix from DisplayName (import hardcodes 📚)
            var rawName = dict.DisplayName;
            if (rawName.StartsWith("\U0001f4da ")) rawName = rawName["\U0001f4da ".Length..];
            if (rawName.StartsWith("\U0001f512 ")) rawName = rawName["\U0001f512 ".Length..];
            var icon = dict.IsEncrypted ? "\U0001f512" : "\U0001f4da";
            var nameText = new TextBlock
            {
                Text = $"{icon} {rawName}",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var statusText = new TextBlock
            {
                Text = "\u2713",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (SolidColorBrush)Application.Current.Resources["SystemFillColorSuccessBrush"],
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 8, 0),
                Visibility = _settings.ServiceTestStatus.TryGetValue(dict.ServiceId, out var passed) && passed
                    ? Visibility.Visible : Visibility.Collapsed
            };
            headerGrid.Children.Add(nameText);
            headerGrid.Children.Add(statusText);
            expander.Header = headerGrid;

            // Content panel
            var contentPanel = new StackPanel { Spacing = 12, Padding = new Thickness(0, 8, 0, 0) };

            // File path (read-only, selectable)
            var filePathBox = new TextBox
            {
                Header = loc.GetString("MdxFilePath"),
                Text = dict.FilePath ?? string.Empty,
                IsReadOnly = true,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            contentPanel.Children.Add(filePathBox);

            if (dict.IsEncrypted)
            {
                // Encrypted: email + regcode + help text + test button
                var emailBox = new TextBox
                {
                    Header = "Email",
                    Width = 350,
                    PlaceholderText = loc.GetString("MdxEmailPlaceholder"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Text = dict.Email ?? string.Empty
                };
                contentPanel.Children.Add(emailBox);

                var regcodeBox = new PasswordBox
                {
                    Header = loc.GetString("MdxRegistrationCode"),
                    Width = 350,
                    PlaceholderText = loc.GetString("MdxRegistrationCode"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Password = dict.Regcode ?? string.Empty
                };
                contentPanel.Children.Add(regcodeBox);

                var helpText = new TextBlock
                {
                    Text = loc.GetString("MdxEncryptedHelpText"),
                    FontSize = 12,
                    Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    TextWrapping = TextWrapping.Wrap
                };
                contentPanel.Children.Add(helpText);

                var testButton = new Button { Content = loc.GetString("Test"), Padding = new Thickness(8, 4, 8, 4) };

                // Capture variables for the closure
                var capturedDict = dict;
                var capturedEmailBox = emailBox;
                var capturedRegcodeBox = regcodeBox;
                var capturedStatusText = statusText;

                testButton.Click += async (s, args) =>
                {
                    await TestEncryptedMdxAsync(capturedDict, capturedEmailBox, capturedRegcodeBox, (Button)s!, capturedStatusText);
                };
                contentPanel.Children.Add(testButton);

                // Register for Save button credential persistence
                _mdxCredentialFields[dict.ServiceId] = (emailBox, regcodeBox);
            }
            else
            {
                // Non-encrypted: ready to use info
                var readyText = new TextBlock
                {
                    Text = loc.GetString("MdxDictionaryReady"),
                    FontSize = 12,
                    Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    TextWrapping = TextWrapping.Wrap
                };
                contentPanel.Children.Add(readyText);
            }

            // MDD Resource Files section
            var mddLabel = new TextBlock
            {
                Text = loc.GetString("MddAssociatedFiles") ?? "Resource Files",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 13,
                Margin = new Thickness(0, 4, 0, 2)
            };
            contentPanel.Children.Add(mddLabel);

            if (dict.MddFilePaths.Count > 0)
            {
                foreach (var mddPath in dict.MddFilePaths)
                {
                    var mddFileText = new TextBlock
                    {
                        Text = Path.GetFileName(mddPath),
                        FontSize = 12,
                        Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        Margin = new Thickness(8, 0, 0, 0)
                    };
                    contentPanel.Children.Add(mddFileText);
                }
            }
            else
            {
                var noMddText = new TextBlock
                {
                    Text = loc.GetString("MddNoFilesDetected") != null
                        ? string.Format(loc.GetString("MddNoFilesDetected")!, string.Empty).Trim()
                        : "No companion MDD resource files found.",
                    FontSize = 12,
                    Foreground = (SolidColorBrush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    Margin = new Thickness(8, 0, 0, 0)
                };
                contentPanel.Children.Add(noMddText);
            }

            // MDD button row: Add MDD + Re-scan
            var mddButtonPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 4, 0, 4)
            };

            var capturedDictForMdd = dict;
            var addMddButton = new Button
            {
                Content = loc.GetString("MddAddFile") ?? "Add MDD File...",
                Padding = new Thickness(8, 4, 8, 4)
            };
            addMddButton.Click += async (s, args) =>
            {
                try
                {
                    var mainWindow = App.MainWindow;
                    if (mainWindow is null) return;

                    var path = await Services.Storage.PickerFactory.PickSingleFileAsync(
                        mainWindow,
                        Services.Storage.PickerFactory.SettingsIdentifiers.MddAdd,
                        new[] { ".mdd" });
                    if (string.IsNullOrWhiteSpace(path)) return;

                    if (!capturedDictForMdd.MddFilePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                    {
                        capturedDictForMdd.MddFilePaths.Add(path);
                        _settings.Save();

                        // Load into live service
                        using var h = TranslationManagerService.Instance.AcquireHandle();
                        if (h.Manager.Services.TryGetValue(capturedDictForMdd.ServiceId, out var svc)
                            && svc is MdxDictionaryTranslationService mdxSvc)
                        {
                            mdxSvc.LoadMddFiles([path]);
                        }

                        BuildImportedMdxConfigUI();
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SettingsPage] Failed to add MDD file: {ex.Message}");
                }
            };
            mddButtonPanel.Children.Add(addMddButton);

            var rescanMddButton = new Button
            {
                Content = loc.GetString("MddRescanFiles") ?? "Re-scan MDD Files",
                Padding = new Thickness(8, 4, 8, 4)
            };
            var capturedDictForRescan = dict;
            rescanMddButton.Click += (s, args) =>
            {
                var discovered = MdxDictionaryTranslationService.DiscoverMddFiles(capturedDictForRescan.FilePath ?? string.Empty);
                capturedDictForRescan.MddFilePaths = discovered;
                _settings.Save();

                // Reconfigure services to reload MDD files
                TranslationManagerService.Instance.ReconfigureServices();
                BuildImportedMdxConfigUI();
            };
            mddButtonPanel.Children.Add(rescanMddButton);
            contentPanel.Children.Add(mddButtonPanel);

            // Button row: re-detect encryption + delete
            var buttonPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 4, 0, 0)
            };

            var redetectButton = new Button
            {
                Content = loc.GetString("MdxRedetectEncryption"),
                Padding = new Thickness(8, 4, 8, 4)
            };
            var capturedDictForRedetect = dict;
            redetectButton.Click += (s, args) =>
            {
                var btn = (Button)s!;
                btn.IsEnabled = false;
                try
                {
                    // Reconfigure services to re-detect encryption via constructor
                    TranslationManagerService.Instance.ReconfigureServices();

                    // Sync IsEncrypted from live services back to settings
                    foreach (var d in _settings.ImportedMdxDictionaries)
                    {
                        if (TranslationManagerService.Instance.Manager.Services.TryGetValue(d.ServiceId, out var svc)
                            && svc is MdxDictionaryTranslationService mdxSvc)
                        {
                            d.IsEncrypted = mdxSvc.IsEncrypted;
                        }
                    }
                    _settings.Save();

                    // Rebuild UI
                    BuildImportedMdxConfigUI();
                }
                finally
                {
                    btn.IsEnabled = true;
                }
            };
            buttonPanel.Children.Add(redetectButton);

            var capturedDictForDelete = dict;
            var deleteButton = new Button
            {
                Content = loc.GetString("MdxDeleteDictionary"),
                Foreground = (SolidColorBrush)Application.Current.Resources["SystemFillColorCriticalBrush"],
                Padding = new Thickness(8, 4, 8, 4)
            };
            deleteButton.Click += async (s, args) =>
            {
                await DeleteMdxDictionaryAsync(capturedDictForDelete);
            };
            buttonPanel.Children.Add(deleteButton);

            contentPanel.Children.Add(buttonPanel);

            expander.Content = contentPanel;
            ImportedMdxConfigPanel.Children.Add(expander);
        }

#if DEBUG
        LogObjectState($"BuildImportedMdxConfigUI complete (dicts={allDicts.Count})");
#endif
    }

    /// <summary>
    /// Deletes an imported MDX dictionary after user confirmation.
    /// Removes from settings, service lists, test status, and TranslationManager.
    /// </summary>
    private async Task DeleteMdxDictionaryAsync(SettingsService.ImportedMdxDictionary dict)
    {
        var loc = LocalizationService.Instance;

        var confirmDialog = new ContentDialog
        {
            Title = loc.GetString("MdxDeleteConfirmTitle"),
            Content = string.Format(loc.GetString("MdxDeleteConfirmMessage"), dict.DisplayName),
            PrimaryButtonText = loc.GetString("MdxDeleteDictionary"),
            CloseButtonText = loc.GetString("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };

        var result = await ShowDialogAsync(confirmDialog);
        if (result != ContentDialogResult.Primary) return;

        var serviceId = dict.ServiceId;

        // Remove from imported dictionaries list
        _settings.ImportedMdxDictionaries.Remove(dict);

        // Remove from enabled services lists
        _settings.MainWindowEnabledServices.Remove(serviceId);
        _settings.MiniWindowEnabledServices.Remove(serviceId);
        _settings.FixedWindowEnabledServices.Remove(serviceId);

        // Remove from test status
        _settings.ServiceTestStatus.Remove(serviceId);

        // Remove from credential fields cache
        _mdxCredentialFields.Remove(serviceId);

        _settings.Save();

        // Unregister from TranslationManager
        TranslationManagerService.Instance.UnregisterMdxDictionary(serviceId);

        // Rebuild only the regions this removal changed. LoadSettings would also re-read
        // every other initialized tab and revert unsaved edits there.
        RefreshAfterServiceListChange(serviceId, dictionaries: true, plugins: false);
    }

    /// <summary>
    /// Persists encrypted MDX credential values from the dynamic UI into settings.
    /// Called by SaveSettingsAsync when the user clicks Save.
    /// </summary>
    private void SaveEncryptedMdxCredentials()
    {
        foreach (var dict in _settings.ImportedMdxDictionaries.Where(d => d.IsEncrypted))
        {
            if (_mdxCredentialFields.TryGetValue(dict.ServiceId, out var fields))
            {
                var email = fields.EmailBox.Text?.Trim();
                var regcode = fields.RegcodeBox.Password?.Trim();
                dict.Email = string.IsNullOrEmpty(email) ? null : email;
                dict.Regcode = string.IsNullOrEmpty(regcode) ? null : regcode;
            }
        }
    }

    /// <summary>
    /// Tests encrypted MDX dictionary credentials by attempting to open the dictionary
    /// with the provided email and registration code.
    /// </summary>
    private async Task TestEncryptedMdxAsync(
        SettingsService.ImportedMdxDictionary dict,
        TextBox emailBox,
        PasswordBox regcodeBox,
        Button testButton,
        TextBlock statusIndicator)
    {
        var loc = LocalizationService.Instance;
        var originalContent = testButton.Content;
        testButton.IsEnabled = false;
        testButton.Content = loc.GetString("Testing");

        try
        {
            var email = emailBox.Text?.Trim();
            var regcode = regcodeBox.Password?.Trim();

            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(regcode))
            {
                await ShowTestFailureAsync("Please enter both email and registration code.");
                return;
            }

            // Try to open the dictionary with the provided credentials
            var testService = new MdxDictionaryTranslationService(
                dict.ServiceId, dict.DisplayName, dict.FilePath,
                regcode, email);

            if (!testService.IsConfigured)
            {
                throw new TranslationException("Invalid credentials — dictionary could not be decrypted.");
            }

            // Test a lookup to verify the dictionary is readable
            var request = new TranslationRequest
            {
                Text = "test",
                FromLanguage = TranslationLanguage.English,
                ToLanguage = TranslationLanguage.SimplifiedChinese
            };
            await testService.TranslateAsync(request);

            // Success — save credentials and reconfigure the live service
            dict.Regcode = regcode;
            dict.Email = email;
            _settings.ServiceTestStatus[dict.ServiceId] = true;
            _settings.Save();

            statusIndicator.Visibility = Visibility.Visible;

            // Reconfigure the live service in TranslationManager
            TranslationManagerService.Instance.ReconfigureServices();

            var successDialog = new ContentDialog
            {
                Title = loc.GetString("TestSuccessTitle"),
                Content = "Dictionary credentials verified successfully. The dictionary is now ready to use.",
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(successDialog);
        }
        catch (Exception ex)
        {
            _settings.ServiceTestStatus.Remove(dict.ServiceId);
            _settings.Save();
            statusIndicator.Visibility = Visibility.Collapsed;

            await ShowTestFailureAsync($"Credential verification failed: {ex.Message}");
        }
        finally
        {
            testButton.Content = originalContent;
            testButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Populate a service collection from TranslationManager.Services with enabled state and EnabledQuery settings.
    /// </summary>
    private static void PopulateServiceCollection(
        ObservableCollection<ServiceCheckItem> collection,
        List<string> enabledServices,
        Dictionary<string, bool> enabledQuerySettings,
        TranslationManager? sharedManager = null,
        bool? internationalOverride = null)
    {
        collection.Clear();

        var settings = SettingsService.Instance;
        var internationalEnabled = internationalOverride ?? settings.EnableInternationalServices;

        var handle = sharedManager == null ? TranslationManagerService.Instance.AcquireHandle() : null;
        var manager = sharedManager ?? handle!.Manager;

        try
        {
            // Sort enabled services to the user's saved order; disabled services follow in
            // manager registration order. This preserves the up/down reorder UI choice.
            var orderIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < enabledServices.Count; i++)
            {
                orderIndex[enabledServices[i]] = i;
            }

            var managerOrder = manager.Services.Keys.ToList();
            var ordered = managerOrder
                .Select((id, idx) => (id, idx))
                .OrderBy(t => orderIndex.TryGetValue(t.id, out var sortIdx) ? sortIdx : int.MaxValue)
                .ThenBy(t => GetSettingsServiceDisplayOrder(t.id, t.idx))
                .ThenBy(t => t.idx)
                .Select(t => t.id);

            foreach (var serviceId in ordered)
            {
                if (!ShouldIncludeServiceInViews(serviceId, SettingsService.Instance.AiServiceProfiles))
                    continue;
                if (!manager.Services.TryGetValue(serviceId, out var service))
                    continue;

                // Default EnabledQuery is true (auto-query); use stored setting if available
                var enabledQuery = enabledQuerySettings.TryGetValue(serviceId, out var stored) ? stored : true;

                var isInternationalOnly = SettingsService.InternationalOnlyServices.Contains(serviceId);
                var isAvailable = internationalEnabled || !isInternationalOnly;

                var item = new ServiceCheckItem
                {
                    ServiceId = serviceId,
                    DisplayName = service.DisplayName,
                    IsChecked = isAvailable && enabledServices.Contains(serviceId),
                    EnabledQuery = enabledQuery,
                    IsAvailable = isAvailable,
                    IsUnconfigured = service.RequiresApiKey && !service.IsConfigured,
                    OriginBadgeText = ServiceOriginHelper.BadgeText(ServiceOriginHelper.Resolve(service, serviceId))
                };

                collection.Add(item);
            }
        }
        finally
        {
            handle?.Dispose();
        }
    }

    internal static bool ShouldIncludeServiceInViews(string serviceId, IEnumerable<AiServiceProfile> savedProfiles)
    {
        var isSavedProfile = savedProfiles.Any(profile =>
            string.Equals(profile.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase));
        var isProfileService = serviceId.StartsWith("ai-profile:", StringComparison.OrdinalIgnoreCase);
        if (isProfileService)
            return isSavedProfile;
        if (isSavedProfile)
            return true;

        var isLegacyAiPlaceholder = AiProviderCatalog.All.Any(provider =>
                string.Equals(provider.LegacyServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
            || string.Equals(serviceId, "custom_openai", StringComparison.OrdinalIgnoreCase);
        return !isLegacyAiPlaceholder;
    }

    internal static int GetSettingsServiceDisplayOrder(string serviceId, int registrationIndex)
    {
        if (PreferredServiceDisplayOrder.TryGetValue(serviceId, out var sortIndex))
        {
            return sortIndex;
        }

        if (serviceId.StartsWith("mdx::", StringComparison.OrdinalIgnoreCase))
        {
            return 1000 + registrationIndex;
        }

        // Third-party plugins sit after everything Easydict ships, never interleaved with it.
        if (serviceId.StartsWith(BobServiceIds.Prefix, StringComparison.Ordinal))
        {
            return 1500 + registrationIndex;
        }

        return 2000 + registrationIndex;
    }

    private async void OnImportMdxDictionaryClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var mainWindow = App.MainWindow;
            if (mainWindow is null) return;

            var path = await Services.Storage.PickerFactory.PickSingleFileAsync(
                mainWindow,
                Services.Storage.PickerFactory.SettingsIdentifiers.MdxImport,
                new[] { ".mdx" });
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var displayName = Path.GetFileNameWithoutExtension(path);
            var serviceId = BuildMdxServiceId(displayName, path);

            // Discover companion MDD resource files
            var mddFiles = MdxDictionaryTranslationService.DiscoverMddFiles(path);

            var imported = new SettingsService.ImportedMdxDictionary
            {
                ServiceId = serviceId,
                DisplayName = $"📚 {displayName}",
                FilePath = path,
                MddFilePaths = mddFiles
            };

            if (!TranslationManagerService.Instance.TryRegisterMdxDictionary(imported, out var error))
            {
                await ShowSimpleDialogAsync("Import failed", $"Unable to load MDX dictionary: {error}");
                return;
            }

            // Load MDD files into the registered service
            using var handle = TranslationManagerService.Instance.AcquireHandle();
            if (handle.Manager.Services.TryGetValue(serviceId, out var service) &&
                service is MdxDictionaryTranslationService mdxService)
            {
                if (mdxService.IsEncrypted)
                    imported.IsEncrypted = true;

                if (mddFiles.Count > 0)
                    mdxService.LoadMddFiles(mddFiles);
            }

            _settings.ImportedMdxDictionaries.RemoveAll(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase));
            _settings.ImportedMdxDictionaries.Add(imported);

            // Enable imported service by default in all windows.
            if (!_settings.MainWindowEnabledServices.Contains(serviceId)) _settings.MainWindowEnabledServices.Add(serviceId);
            if (!_settings.MiniWindowEnabledServices.Contains(serviceId)) _settings.MiniWindowEnabledServices.Add(serviceId);
            if (!_settings.FixedWindowEnabledServices.Contains(serviceId)) _settings.FixedWindowEnabledServices.Add(serviceId);

            _settings.Save();
            // Rebuild only the regions this import changed; a full LoadSettings would
            // re-read unrelated initialized tabs and revert their unsaved edits.
            RefreshAfterServiceListChange(serviceId, dictionaries: true, plugins: false);

            var loc = LocalizationService.Instance;
            if (imported.IsEncrypted)
            {
                await ShowSimpleDialogAsync("Encrypted Dictionary",
                    "This dictionary is encrypted. Please configure your credentials (Email and Registration Code) " +
                    "in the Service Configuration section below.");
            }
            else if (mddFiles.Count > 0)
            {
                var msg = string.Format(loc.GetString("MddFilesDetected") ?? "Imported '{0}' with {1} companion resource file(s).",
                    displayName, mddFiles.Count);
                await ShowSimpleDialogAsync("Import Successful", msg);
            }
            else
            {
                var msg = string.Format(loc.GetString("MddNoFilesDetected") ?? "Imported '{0}'. No companion MDD resource files found.",
                    displayName);
                await ShowSimpleDialogAsync("Import Successful", msg);
            }
        }
        catch (Exception ex)
        {
            await ShowSimpleDialogAsync("Import failed", ex.Message);
        }
    }

    internal static string BuildMdxServiceId(string displayName, string filePath)
    {
        var stableHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(filePath))).ToLowerInvariant()[..8];
        var normalizedName = displayName.Trim().ToLowerInvariant().Replace(' ', '-');
        normalizedName = NonServiceIdCharRegex.Replace(normalizedName, "-");
        normalizedName = Regex.Replace(normalizedName, "-+", "-").Trim('-');
        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            normalizedName = "dictionary";
        }
        return $"mdx::{normalizedName}-{stableHash}";
    }

    private async Task ShowSimpleDialogAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = title,
            Content = message,
            CloseButtonText = "OK"
        };
        await ShowDialogAsync(dialog);
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && item.Tag?.ToString() == tag)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        // Default to first item
        if (combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private static string? GetSelectedTag(ComboBox combo)
    {
        if (combo.SelectedItem is ComboBoxItem item)
        {
            return item.Tag?.ToString();
        }
        return null;
    }

    private OcrServiceOptions GetCurrentOcrServiceOptions()
    {
        var engine = GetSelectedOcrEngine();

        return new OcrServiceOptions(
            engine,
            OcrApiKeyBox.Password,
            OcrEndpointBox.Text,
            engine == OcrEngineType.PpOcrV6
                ? GetSelectedPpOcrV6ModelId()
                : OcrModelBox.Text,
            OcrSystemPromptBox.Text,
            OcrEnableThinkingToggle.IsOn);
    }

    /// <summary>
    /// Gets the value from an editable ComboBox. Returns the typed text if available,
    /// otherwise returns the selected item's tag.
    /// </summary>
    private static string GetEditableComboValue(ComboBox combo, string defaultValue)
    {
        // For editable ComboBox, prefer Text (user-typed value)
        var text = combo.Text?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            // If text matches a dropdown item's Content, return its Tag (programmatic value).
            // This handles cases where Content differs from Tag (e.g., "glm-4-flash-250414 (GLM)" → "glm-4-flash-250414").
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem item && item.Content?.ToString() == text && item.Tag != null)
                {
                    return item.Tag.ToString() ?? defaultValue;
                }
            }
            // Custom user-typed value
            return text;
        }
        // Fall back to selected item's tag
        if (combo.SelectedItem is ComboBoxItem selectedItem && selectedItem.Tag != null)
        {
            return selectedItem.Tag.ToString() ?? defaultValue;
        }
        return defaultValue;
    }

    /// <summary>
    /// Sets the value for an editable ComboBox. If the value matches a dropdown item,
    /// selects it. Otherwise, sets the Text property for custom values.
    /// </summary>
    private static void SetEditableComboValue(ComboBox combo, string value)
    {
        // Try to find matching item in dropdown
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && item.Tag?.ToString() == value)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        // Custom value - set Text directly
        combo.Text = value;
    }

    private static void ReplaceEditableComboOptions(
        ComboBox combo,
        IReadOnlyList<string> options,
        string selectedValue)
    {
        combo.Items.Clear();
        foreach (var option in options)
        {
            combo.Items.Add(new ComboBoxItem
            {
                Content = option,
                Tag = option,
            });
        }

        SetEditableComboValue(combo, selectedValue);
    }

    /// <summary>
    /// Repopulate an editable ComboBox from a fetched model catalog: <see cref="ModelCatalogEntry.DisplayLabel"/>
    /// (which reads "id — name  (Free)") is shown, but <see cref="ModelCatalogEntry.Id"/> stays the
    /// item's Tag, which is what settings persist and what <see cref="GetEditableComboValue"/> returns.
    /// </summary>
    private static void ReplaceEditableComboOptions(
        ComboBox combo,
        IReadOnlyList<ModelCatalogEntry> models,
        string selectedValue)
    {
        combo.Items.Clear();
        foreach (var model in models)
        {
            combo.Items.Add(new ComboBoxItem
            {
                Content = model.DisplayLabel,
                Tag = model.Id,
            });
        }

        SetEditableComboValue(combo, selectedValue);
    }

    /// <summary>
    /// Select the item whose Tag matches <paramref name="value"/> (case-insensitive),
    /// falling back to the item with Tag = <paramref name="defaultTag"/>.
    /// For non-editable combos.
    /// </summary>
    private static void SetTagComboValue(ComboBox combo, string? value, string defaultTag)
    {
        var target = string.IsNullOrEmpty(value) ? defaultTag : value;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), target, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }

        // Fall back to default tag if the saved value is unrecognized.
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), defaultTag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private static string GetTagComboValue(ComboBox combo, string defaultTag)
    {
        if (combo.SelectedItem is ComboBoxItem item && item.Tag is string tag && !string.IsNullOrEmpty(tag))
        {
            return tag;
        }
        return defaultTag;
    }

    private async void OnBackClick(object sender, RoutedEventArgs e)
    {
        await ReturnToMainPageForHotkeyAsync();
    }

    internal async Task<bool> ReturnToMainPageForHotkeyAsync()
    {
        // Ignore re-entrant hotkeys while a dialog or save is already in flight.
        // ShowDialogAsync replaces the active dialog, so a second request must not reach it.
        if (_isReturningToMainPage || _isSaving)
            return false;

        _isReturningToMainPage = true;
        App.SetSettingsReturnInProgress(true);
        var returnedToMainPage = false;
        try
        {
            returnedToMainPage = await ReturnToMainPageCoreAsync();
            return returnedToMainPage;
        }
        finally
        {
            _isReturningToMainPage = false;
            App.SetSettingsReturnInProgress(false);
            if (!returnedToMainPage && !_isUnloaded)
            {
                SetSettingsInteractionEnabled(true);
            }
        }
    }

    private async Task<bool> ReturnToMainPageCoreAsync()
    {
        // Deferred native TextChanged events can arrive after a tab has loaded.
        // Decide from the current editors, rather than a transient dirty flag.
        _hasUnsavedChanges = HasAnyTrackedSettingChanges();
        if (_hasUnsavedChanges)
        {
            var loc = LocalizationService.Instance;
            var dialog = new ContentDialog
            {
                Title = loc.GetString("UnsavedChangesTitle"),
                Content = loc.GetString("UnsavedChangesMessage"),
                PrimaryButtonText = loc.GetString("SaveSettings"),
                SecondaryButtonText = loc.GetString("DontSave"),
                CloseButtonText = loc.GetString("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            var result = await ShowDialogAsync(dialog);

            if (result == ContentDialogResult.Primary)
            {
                var saved = await SaveSettingsAsync();
                if (!saved)
                {
                    HideNavigationLoadingOverlay();
                    return false;
                }

                if (_startupRefusal != StartupRefusal.None)
                {
                    await ShowSaveResultDialogAsync();
                }
            }
            else if (result == ContentDialogResult.Secondary)
            {
                // Discard changes — restore SelectedLanguages to pre-edit snapshot
                _settings.SelectedLanguages = _originalSelectedLanguages;
                _hasUnsavedChanges = false;
            }
            else
            {
                return false;
            }
        }

        if (Frame is null)
        {
            HideNavigationLoadingOverlay();
            return false;
        }

        var frame = Frame;
        bool navigated;
        try
        {
            // Returning to the cached MainPage should feel immediate. The old
            // outgoing slide kept all Settings chrome animating for another frame
            // budget while the large page was being unloaded, making Back appear
            // to hang. Enter Settings can still use the right-to-left slide.
            var transition = new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo();
            navigated = frame.Navigate(typeof(MainPage), null, transition);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SettingsPage] Failed to navigate back to MainPage: {ex.Message}");
            HideNavigationLoadingOverlay();
            return false;
        }

        if (navigated)
        {
            // Settings owns a large, lazily-inflated tree for service/window controls.
            // Keep the outgoing visual tree alive through the slide-out; tearing
            // it down on Unloaded makes the reverse transition visibly flicker.
            QueueTeardownOnUnload(deferVisualTreeRelease: true);
            frame.BackStack.Clear();
            frame.ForwardStack.Clear();
            return true;
        }

        HideNavigationLoadingOverlay();
        return false;
    }

    private void HideNavigationLoadingOverlay()
    {
        if (NavigationLoadingOverlay is null || NavigationLoadingRing is null)
        {
            return;
        }

        NavigationLoadingRing.IsActive = false;
        NavigationLoadingOverlay.Visibility = Visibility.Collapsed;
        BackButton.IsEnabled = true;
        SaveButton.IsEnabled = true;
        MainScrollViewer.IsEnabled = true;
    }

    private async Task SyncLaunchAtStartupToggleFromSystemAsync()
    {
        try
        {
            ApplyLaunchAtStartupRead(await App.LaunchAtStartupRead, duringSave: false);
        }
        catch (Exception ex)
        {
            CrashDiagnostics.Log($"[SettingsPage] LaunchAtStartup read failed: {ex.Message}");
        }
    }

    // Show the system state on the toggle without writing settings.json. A settings
    // save copies the toggle into LaunchAtStartup and persists it.
    private void ApplyLaunchAtStartupRead(bool? effective, bool duringSave)
    {
        if (effective is not bool value || _launchAtStartupUserEdited || _isUnloaded)
        {
            return;
        }

        if (!duringSave && _isSaving)
        {
            return;
        }

        if (!IsSettingsTabInitialized(SettingsTabId.General) || LaunchAtStartupToggle.IsOn == value)
        {
            return;
        }

        var wasLoading = _isLoading;
        _isLoading = true;
        try
        {
            LaunchAtStartupToggle.IsOn = value;
        }
        finally
        {
            _isLoading = wasLoading;
        }
    }

    private async Task ShowSaveResultDialogAsync()
    {
        var loc = LocalizationService.Instance;
        var dialog = new ContentDialog
        {
            Title = loc.GetString("SettingsSaved"),
            Content = StartupRefusalMessage() ?? loc.GetString("SettingsSavedMessage"),
            CloseButtonText = loc.GetString("OK"),
            XamlRoot = this.XamlRoot
        };
        await ShowDialogAsync(dialog);
    }

    private string? StartupRefusalMessage()
    {
        var key = _startupRefusal switch
        {
            StartupRefusal.DisabledByUser => "StartupRefusedByUser",
            StartupRefusal.DisabledByPolicy => "StartupRefusedByPolicy",
            StartupRefusal.EnabledByPolicy => "StartupKeptByPolicy",
            StartupRefusal.RunKeyUnavailable => "StartupRunKeyUnavailable",
            StartupRefusal.Failed => "StartupRefusedGeneric",
            _ => null,
        };
        return key is null ? null : LocalizationService.Instance.GetString(key);
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var saved = await SaveSettingsAsync();
        if (!saved || App.IsIconRefreshRestartPending) return;

        await ShowSaveResultDialogAsync();
    }

    /// <summary>
    /// Serialized entry point: while a save is in flight (it may await on the startup
    /// task for a while), a re-entrant call (double-clicked Save/Back) exits early and
    /// returns false — the in-flight save already owns all feedback and OS effects.
    /// </summary>
    private async Task<bool> SaveSettingsAsync()
    {
        if (_isSaving) return false;
        _isSaving = true;
        SetSettingsInteractionEnabled(false);
        try
        {
            return await SaveSettingsCoreAsync();
        }
        finally
        {
            _isSaving = false;
            if (!_isReturningToMainPage && !_isUnloaded)
            {
                SetSettingsInteractionEnabled(true);
            }
        }
    }

    private void SetSettingsInteractionEnabled(bool enabled)
    {
        MainScrollViewer.IsEnabled = enabled;
        BackButton.IsEnabled = enabled;
        SaveButton.IsEnabled = enabled;
    }

    /// <summary>
    /// Validates and saves all settings. Returns true if save was successful, false if validation failed.
    /// </summary>
    private async Task<bool> SaveSettingsCoreAsync()
    {
        _startupRefusal = StartupRefusal.None;
        EnsureAllSettingsTabDataInitialized();

        // Get localization service instance once for the entire method
        var loc = LocalizationService.Instance;

        // Capture original proxy settings to detect changes
        var originalProxyEnabled = _settings.ProxyEnabled;
        var originalProxyUri = _settings.ProxyUri;
        var originalProxyBypassLocal = _settings.ProxyBypassLocal;
        var originalProxyBypassChina = _settings.ProxyBypassChina;
        var originalAppIconId = TrayIconCatalog.Normalize(_settings.AppIconId);

        // Capture whether any enabled hotkey was already Win+Space, so the
        // OS-override notice is shown only when the user newly selects it.
        var hadWinSpaceHotkey = HasEnabledWinSpaceHotkey();

        // === Validate all inputs before modifying any settings ===

        // Validate language preferences
        var firstLang = GetSelectedTag(FirstLanguageCombo) ?? "zh";
        var secondLang = GetSelectedTag(SecondLanguageCombo) ?? "en";

        if (firstLang == secondLang)
        {
            var errorDialog = new ContentDialog
            {
                Title = loc.GetString("InvalidLanguageSelection"),
                Content = loc.GetString("InvalidLanguageSelectionMessage"),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(errorDialog);
            return false;
        }

        if (!await ValidateDeepLQualityApiKeyAsync("StatusError"))
        {
            return false;
        }

        // Validate proxy URI
        var proxyUri = ProxyUriBox.Text?.Trim() ?? "";
        if (ProxyEnabledToggle.IsOn && string.IsNullOrWhiteSpace(proxyUri))
        {
            var errorDialog = new ContentDialog
            {
                Title = loc.GetString("InvalidProxyUrl"),
                Content = loc.GetString("InvalidProxyUrlMessage"),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(errorDialog);
            return false;
        }
        if (ProxyEnabledToggle.IsOn && !string.IsNullOrWhiteSpace(proxyUri))
        {
            if (!Uri.TryCreate(proxyUri, UriKind.Absolute, out _))
            {
                var errorDialog = new ContentDialog
                {
                    Title = loc.GetString("InvalidProxyUrl"),
                    Content = loc.GetString("InvalidProxyUrlMessage"),
                    CloseButtonText = loc.GetString("OK"),
                    XamlRoot = this.XamlRoot
                };
                await ShowDialogAsync(errorDialog);
                return false;
            }
        }

        string? installedPpOcrV6ModelId = null;
        if (GetSelectedOcrEngine() == OcrEngineType.PpOcrV6)
        {
            var modelId = GetSelectedPpOcrV6ModelId();
            if (await Task.Run(() => _ppOcrV6ModelStore.GetStateBySize(modelId)) == PpOcrV6ModelState.Installed)
            {
                installedPpOcrV6ModelId = modelId;
            }
            else
            {
                var errorDialog = new ContentDialog
                {
                    Title = loc.GetString("PpOcrV6ModelUnavailableTitle"),
                    Content = loc.GetString("PpOcrV6ModelUnavailableMessage", modelId),
                    CloseButtonText = loc.GetString("OK"),
                    XamlRoot = this.XamlRoot
                };
                await ShowDialogAsync(errorDialog);
                return false;
            }
        }

        // Validate hotkey strings — an enabled hotkey that cannot be parsed
        // (or that has no modifier and is not a function key) would silently
        // fail to register, so block the save and tell the user.
        var invalidHotkeys = new List<string>();
        CollectInvalidHotkey(ShowHotkeyEnabledToggle.IsOn, ShowHotkeyBox.Text, "ShowWindow", invalidHotkeys);
        CollectInvalidHotkey(TranslateHotkeyEnabledToggle.IsOn, TranslateHotkeyBox.Text, "TranslateSelection", invalidHotkeys);
        CollectInvalidHotkey(ShowMiniHotkeyEnabledToggle.IsOn, ShowMiniHotkeyBox.Text, "ShowMiniWindow", invalidHotkeys);
        CollectInvalidHotkey(ShowFixedHotkeyEnabledToggle.IsOn, ShowFixedHotkeyBox.Text, "ShowFixedWindow", invalidHotkeys);
        CollectInvalidHotkey(OcrTranslateHotkeyEnabledToggle.IsOn, OcrTranslateHotkeyBox.Text, "OcrScreenshotTranslate", invalidHotkeys);
        CollectInvalidHotkey(SilentOcrHotkeyEnabledToggle.IsOn, SilentOcrHotkeyBox.Text, "SilentOcr", invalidHotkeys);

        if (invalidHotkeys.Count > 0)
        {
            var errorDialog = new ContentDialog
            {
                Title = loc.GetString("InvalidHotkeyTitle"),
                Content = loc.GetString("InvalidHotkeyMessage")
                    + "\n\n"
                    + string.Join("\n", invalidHotkeys),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(errorDialog);
            return false;
        }

        // Two enabled actions resolving to the same modifiers + key cannot both
        // register; the second would silently lose. Compare parsed values, so
        // "Ctrl+;" and "Ctrl+OemSemicolon" are caught as the same combination.
        var conflicts = HotkeyConflictDetector.FindConflicts(
        [
            new("ShowWindow", ShowHotkeyBox.Text, ShowHotkeyEnabledToggle.IsOn),
            new("TranslateSelection", TranslateHotkeyBox.Text, TranslateHotkeyEnabledToggle.IsOn),
            new("ShowMiniWindow", ShowMiniHotkeyBox.Text, ShowMiniHotkeyEnabledToggle.IsOn, IncludeShiftToggle: true),
            new("ShowFixedWindow", ShowFixedHotkeyBox.Text, ShowFixedHotkeyEnabledToggle.IsOn, IncludeShiftToggle: true),
            new("OcrScreenshotTranslate", OcrTranslateHotkeyBox.Text, OcrTranslateHotkeyEnabledToggle.IsOn),
            new("SilentOcr", SilentOcrHotkeyBox.Text, SilentOcrHotkeyEnabledToggle.IsOn),
        ],
        [
            new("ShowWindow", _settings.ShowWindowHotkey, _settings.EnableShowWindowHotkey),
            new("TranslateSelection", _settings.TranslateSelectionHotkey, _settings.EnableTranslateSelectionHotkey),
            new("ShowMiniWindow", _settings.ShowMiniWindowHotkey, _settings.EnableShowMiniWindowHotkey, IncludeShiftToggle: true),
            new("ShowFixedWindow", _settings.ShowFixedWindowHotkey, _settings.EnableShowFixedWindowHotkey, IncludeShiftToggle: true),
            new("OcrScreenshotTranslate", _settings.OcrTranslateHotkey, _settings.EnableOcrTranslateHotkey),
            new("SilentOcr", _settings.SilentOcrHotkey, _settings.EnableSilentOcrHotkey),
        ]);

        if (conflicts.Count > 0)
        {
            var lines = conflicts
                .Select(c => $"{loc.GetString(c.NameKey)}: {HotkeyParser.FormatForDisplay(c.Hotkey)}")
                .Distinct();

            var duplicateDialog = new ContentDialog
            {
                Title = loc.GetString("DuplicateHotkeyTitle"),
                Content = loc.GetString("DuplicateHotkeyMessage")
                    + "\n\n"
                    + string.Join("\n", lines),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(duplicateDialog);
            return false;
        }

        if (!ValidateAiProfileDrafts(out var aiProfileValidationError))
        {
            var errorDialog = new ContentDialog
            {
                Title = AiProfileText("AiProfilesTitle", "AI profiles"),
                Content = aiProfileValidationError,
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(errorDialog);
            return false;
        }

        // === All validations passed — apply settings ===

        ApplyAiProfileDrafts();

        // Save international services setting
        _settings.EnableInternationalServices = EnableInternationalServicesToggle.IsOn;
        _settings.HasUserConfiguredServices = true;

        _settings.FirstLanguage = firstLang;
        _settings.SecondLanguage = secondLang;
        _settings.AutoSelectTargetLanguage = AutoSelectTargetToggle.IsOn;

        // Save selected languages from checkbox grid
        _settings.SelectedLanguages = _languageItems
            .Where(item => item.IsSelected)
            .Select(item => item.Tag)
            .ToList();

        // Save DeepL settings (SettingsService.Save normalizes: Quality => !Free)
        var deepLKey = DeepLKeyBox.Password;
        _settings.DeepLApiKey = string.IsNullOrWhiteSpace(deepLKey) ? null : deepLKey;
        _settings.DeepLUseFreeApi = DeepLFreeCheck.IsChecked ?? true;
        _settings.DeepLUseQualityOptimized = DeepLQualityCheck.IsChecked ?? false;

        // Save OpenAI settings
        var openAIKey = OpenAIKeyBox.Password;
        _settings.OpenAIApiKey = string.IsNullOrWhiteSpace(openAIKey) ? null : openAIKey;
        var openAIEndpoint = OpenAIEndpointBox.Text?.Trim();
        _settings.OpenAIEndpoint = string.IsNullOrWhiteSpace(openAIEndpoint)
            ? OpenAIService.DefaultEndpoint
            : openAIEndpoint;
        _settings.OpenAIApiFormatOverride = GetTagComboValue(OpenAIApiFormatCombo, "Auto");
        _settings.OpenAIModel = GetEditableComboValue(OpenAIModelCombo, OpenAIService.DefaultModel);

        // Save DeepSeek settings
        var deepSeekKey = DeepSeekKeyBox.Password;
        _settings.DeepSeekApiKey = string.IsNullOrWhiteSpace(deepSeekKey) ? null : deepSeekKey;
        _settings.DeepSeekModel = GetEditableComboValue(DeepSeekModelCombo, "deepseek-chat");

        // Save Groq settings
        var groqKey = GroqKeyBox.Password;
        _settings.GroqApiKey = string.IsNullOrWhiteSpace(groqKey) ? null : groqKey;
        _settings.GroqModel = GetEditableComboValue(GroqModelCombo, "llama-3.3-70b-versatile");

        // Save Zhipu settings
        var zhipuKey = ZhipuKeyBox.Password;
        _settings.ZhipuApiKey = string.IsNullOrWhiteSpace(zhipuKey) ? null : zhipuKey;
        _settings.ZhipuModel = GetEditableComboValue(ZhipuModelCombo, "glm-4.5-flash");

        // Save Kimi settings
        var kimiKey = KimiKeyBox.Password;
        _settings.KimiApiKey = string.IsNullOrWhiteSpace(kimiKey) ? null : kimiKey;
        _settings.KimiModel = GetEditableComboValue(KimiModelCombo, "kimi-k2-turbo-preview");

        // Save GitHub Copilot sidecar model; no API key or token is stored here.
        _settings.CopilotModel = GetEditableComboValue(CopilotModelCombo, "gpt-6-luna");

        // Save Gemini settings
        var geminiKey = GeminiKeyBox.Password;
        _settings.GeminiApiKey = string.IsNullOrWhiteSpace(geminiKey) ? null : geminiKey;
        _settings.GeminiModel = GetEditableComboValue(GeminiModelCombo, "gemini-2.5-flash");

        // Save Custom OpenAI settings
        var customEndpoint = CustomOpenAIEndpointBox.Text?.Trim() ?? "";
        _settings.CustomOpenAIEndpoint = customEndpoint;
        var customKey = CustomOpenAIKeyBox.Password;
        _settings.CustomOpenAIApiKey = string.IsNullOrWhiteSpace(customKey) ? null : customKey;
        var customModel = CustomOpenAIModelBox.Text?.Trim();
        _settings.CustomOpenAIModel = string.IsNullOrWhiteSpace(customModel) ? "gpt-3.5-turbo" : customModel;

        // Save Ollama settings
        var ollamaEndpoint = OllamaEndpointBox.Text?.Trim();
        _settings.OllamaEndpoint = string.IsNullOrWhiteSpace(ollamaEndpoint)
            ? "http://localhost:11434/v1/chat/completions"
            : ollamaEndpoint;
        _settings.OllamaModel = GetEditableComboValue(OllamaModelCombo, "llama3.2");
        _settings.OllamaPromptStyle = GetTagComboValue(OllamaPromptStyleCombo, "Standard");
        _settings.OllamaCustomPrompt = OllamaCustomPromptBox.Text?.Trim() ?? "";
        _settings.LocalAIProvider = GetSelectedTag(LocalAIProviderCombo) ?? "Auto";
        _settings.FoundryLocalEndpoint = FoundryLocalEndpointBox.Text?.Trim() ?? "";
        var foundryLocalModel = FoundryLocalModelBox.Text?.Trim();
        _settings.FoundryLocalModel = string.IsNullOrWhiteSpace(foundryLocalModel)
            ? FoundryLocalService.DefaultModel
            : foundryLocalModel;

        // Save OCR Engine settings
        var ocrOptions = GetCurrentOcrServiceOptions();
        _settings.OcrEngine = ocrOptions.Engine;
        _settings.OcrApiKey = ocrOptions.ApiKey;
        _settings.OcrEndpoint = ocrOptions.Endpoint;
        if (ocrOptions.Engine != OcrEngineType.PpOcrV6)
        {
            _settings.OcrModel = ocrOptions.Model;
        }
        _settings.OcrSystemPrompt = ocrOptions.SystemPrompt;
        _settings.OcrEnableThinking = ocrOptions.EnableThinking;
        SavePpOcrV6Settings(installedPpOcrV6ModelId);

        // Save OpenRouter settings
        _settings.OpenRouterModel = GetEditableComboValue(OpenRouterModelCombo, "openrouter/free");
        var openRouterKey = OpenRouterKeyBox.Password;
        _settings.OpenRouterApiKey = string.IsNullOrWhiteSpace(openRouterKey) ? null : openRouterKey;

        // Save OrcaRouter settings
        _settings.OrcaRouterModel = GetEditableComboValue(OrcaRouterModelCombo, "orcarouter/free");
        var orcaRouterKey = OrcaRouterKeyBox.Password;
        _settings.OrcaRouterApiKey = string.IsNullOrWhiteSpace(orcaRouterKey) ? null : orcaRouterKey;

        // Save Doubao settings
        var doubaoKey = DoubaoKeyBox.Password;
        _settings.DoubaoApiKey = string.IsNullOrWhiteSpace(doubaoKey) ? null : doubaoKey;
        var doubaoEndpoint = DoubaoEndpointBox.Text?.Trim();
        _settings.DoubaoEndpoint = string.IsNullOrWhiteSpace(doubaoEndpoint)
            ? "https://ark.cn-beijing.volces.com/api/v3/responses"
            : doubaoEndpoint;
        var doubaoModel = DoubaoModelBox.Text?.Trim();
        _settings.DoubaoModel = string.IsNullOrWhiteSpace(doubaoModel)
            ? "doubao-seed-translation-250915"
            : doubaoModel;

        // Save Caiyun settings
        var caiyunKey = CaiyunKeyBox.Password;
        _settings.CaiyunApiKey = string.IsNullOrWhiteSpace(caiyunKey) ? null : caiyunKey;

        // Save NiuTrans settings
        var niutransKey = NiuTransKeyBox.Password;
        _settings.NiuTransApiKey = string.IsNullOrWhiteSpace(niutransKey) ? null : niutransKey;

        // Save Volcano settings
        var volcanoAccessKeyId = VolcanoAccessKeyIdBox.Password;
        _settings.VolcanoAccessKeyId = string.IsNullOrWhiteSpace(volcanoAccessKeyId) ? null : volcanoAccessKeyId;
        var volcanoSecretAccessKey = VolcanoSecretAccessKeyBox.Password;
        _settings.VolcanoSecretAccessKey = string.IsNullOrWhiteSpace(volcanoSecretAccessKey) ? null : volcanoSecretAccessKey;

        // Save Youdao settings
        var youdaoAppKey = YoudaoAppKeyBox.Password;
        _settings.YoudaoAppKey = string.IsNullOrWhiteSpace(youdaoAppKey) ? null : youdaoAppKey;
        var youdaoAppSecret = YoudaoAppSecretBox.Password;
        _settings.YoudaoAppSecret = string.IsNullOrWhiteSpace(youdaoAppSecret) ? null : youdaoAppSecret;
        _settings.YoudaoUseOfficialApi = YoudaoUseOfficialApiToggle.IsOn;

        // Save Agent CLI settings (Claude Code / Codex)
        _settings.ClaudeCodeEnabled = ClaudeCodeEnabledToggle.IsOn;
        _settings.ClaudeCodeModel = GetEditableComboValue(ClaudeCodeModelCombo, ClaudeCodeService.DefaultModel);
        _settings.ClaudeCodeExecutablePath = ClaudeCodeExecutablePathBox.Text?.Trim() ?? "";
        _settings.CodexEnabled = CodexEnabledToggle.IsOn;
        _settings.CodexModel = GetEditableComboValue(CodexModelCombo, CodexCliService.DefaultModel);
        _settings.CodexReasoningEffort = GetTagComboValue(
            CodexReasoningEffortCombo,
            CodexCliService.DefaultReasoningEffort);

        // Save encrypted MDX dictionary credentials from dynamic UI
        SaveEncryptedMdxCredentials();

        // Save Bob plugin options from dynamic UI (secure ones go to the credential store)
        SaveBobPluginOptions();

        // Save HTTP Proxy settings (already validated above)
        _settings.ProxyEnabled = ProxyEnabledToggle.IsOn;
        _settings.ProxyBypassLocal = ProxyBypassLocalToggle.IsOn;
        _settings.ProxyBypassChina = ProxyBypassChinaToggle.IsOn;
        _settings.ProxyUri = proxyUri;

        // Save behavior settings
        _settings.MinimizeToTray = MinimizeToTrayToggle.IsOn;
        _settings.CloseToBackground = CloseToBackgroundToggle.IsOn;
        _settings.MinimizeToTrayOnStartup = MinimizeToTrayOnStartupToggle.IsOn;
        _settings.ClipboardMonitoring = ClipboardMonitorToggle.IsOn;
        _settings.MouseSelectionTranslate = MouseSelectionTranslateToggle.IsOn;
        _settings.MouseSelectionExcludedApps = MouseSelectionExcludedAppsBox.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0)
            .ToList();
        _settings.MouseSelectionGameExcludedApps = GetCommaSeparatedValues(MouseSelectionGameExcludedAppsBox.Text).ToList();
        _settings.MouseSelectionCopyAllowedApps = GetCommaSeparatedValues(MouseSelectionCopyAllowedAppsBox.Text).ToList();
        _settings.TrayIconId = SelectedTrayIconId;
        _settings.AppIconId = GetSelectedTag(AppIconCombo) is { Length: > 0 } appIconId
            ? TrayIconCatalog.Normalize(appIconId)
            : TrayIconCatalog.DefaultId;
        _settings.AiContextLabEnabled = AiContextLabToggle.IsOn;
        _settings.AiWordRefinementLabEnabled = AiWordRefinementLabToggle.IsOn;
        _settings.AnkiEnabled = AnkiEnabledToggle.IsOn;
        _settings.AnkiQuickAdd = AnkiQuickAddToggle.IsOn;
        _settings.AnkiPreferredAction = SettingsService.NormalizeAnkiPreferredAction(GetSelectedTag(AnkiPreferredActionCombo));
        _settings.AnkiRememberLast = GetSelectedTag(AnkiTargetPolicyCombo) == "Last";
        _settings.HoverWordLookupEnabled = HoverWordLookupToggle.IsOn;
        _settings.HoverWordLookupModifier = GetTagComboValue(HoverWordLookupModifierCombo, "Ctrl");
        _settings.HoverWordLookupUseOcrFallback = HoverWordLookupOcrFallbackToggle.IsOn;
        _settings.HoverWordLookupDelayMs = (int)Math.Round(HoverWordLookupDelaySlider.Value);
        _settings.HoverWordLookupServiceId = GetTagComboValue(HoverWordLookupServiceCombo, "");
        _settings.AlwaysOnTop = AlwaysOnTopToggle.IsOn;
        _settings.ResultFontScale = ResultFontScaleSlider.Value;
        _settings.PhoneticFontScale = PhoneticFontScaleSlider.Value;
        _settings.MouseSelectionPopDelayMs = (int)Math.Round(MouseSelectionPopDelaySlider.Value);
        _settings.CompactMode = CompactModeToggle.IsOn;
        _settings.ShowOcrButton = ShowOcrButtonToggle.IsOn;
        _settings.ShowPinButton = ShowPinButtonToggle.IsOn;
        _settings.ShowSourcePlayButton = ShowSourcePlayButtonToggle.IsOn;
        _settings.ShowSwapButton = ShowSwapButtonToggle.IsOn;
        if (!_launchAtStartupUserEdited)
        {
            try
            {
                var read = await App.LaunchAtStartupRead;
                if (!_launchAtStartupUserEdited)
                {
                    ApplyLaunchAtStartupRead(read, duringSave: true);
                }
            }
            catch (Exception ex)
            {
                CrashDiagnostics.Log($"[SettingsPage] LaunchAtStartup read failed: {ex.Message}");
            }
        }

        _settings.LaunchAtStartup = LaunchAtStartupToggle.IsOn;
        _settings.TtsSpeed = TtsSpeedSlider.Value;
        _settings.SelectedTtsVoiceId = _pendingTtsVoiceId;
        _settings.AutoPlayTranslation = AutoPlayTranslationToggle.IsOn;
        _settings.HideEmptyServiceResults = HideEmptyServiceResultsToggle.IsOn;
        _settings.MarkdownResultRenderingEnabled = MarkdownResultRenderingToggle.IsOn;
        _settings.EnableLocalDictionarySuggestions = EnableLocalDictionarySuggestionsToggle.IsOn;

        // Apply startup setting to Windows (StartupTask on MSIX builds, Run key on portable).
        // Reconcile when Windows refuses the request (DisabledByUser via Task Manager,
        // policy, or unwritable Run key) so the toggle never claims a state the OS
        // will not honor.
        var requestedStartupSetting = _settings.LaunchAtStartup;
        var startupResult = await StartupService.SetEnabledAsync(requestedStartupSetting);
        _startupRefusal = startupResult.Refusal;
        if (startupResult.Effective != requestedStartupSetting)
        {
            CrashDiagnostics.Log($"[SettingsPage] Startup setting reconciled to {startupResult.Effective} ({startupResult.Refusal})");
            var wasLoading = _isLoading;
            _isLoading = true;
            try
            {
                LaunchAtStartupToggle.IsOn = startupResult.Effective;
                _settings.LaunchAtStartup = startupResult.Effective;
            }
            finally
            {
                _isLoading = wasLoading;
            }
        }

        // Save hotkey settings
        // Store OEM keys under their stable names, so a config written on one
        // keyboard layout keeps working on another. All other tokens are untouched.
        _settings.ShowWindowHotkey = HotkeyParser.Canonicalize(ShowHotkeyBox.Text);
        _settings.TranslateSelectionHotkey = HotkeyParser.Canonicalize(TranslateHotkeyBox.Text);
        _settings.ShowMiniWindowHotkey = HotkeyParser.Canonicalize(ShowMiniHotkeyBox.Text);
        _settings.ShowFixedWindowHotkey = HotkeyParser.Canonicalize(ShowFixedHotkeyBox.Text);
        _settings.OcrTranslateHotkey = HotkeyParser.Canonicalize(OcrTranslateHotkeyBox.Text);
        _settings.SilentOcrHotkey = HotkeyParser.Canonicalize(SilentOcrHotkeyBox.Text);
        _settings.EnableShowWindowHotkey = ShowHotkeyEnabledToggle.IsOn;
        _settings.EnableTranslateSelectionHotkey = TranslateHotkeyEnabledToggle.IsOn;
        _settings.EnableShowMiniWindowHotkey = ShowMiniHotkeyEnabledToggle.IsOn;
        _settings.EnableShowFixedWindowHotkey = ShowFixedHotkeyEnabledToggle.IsOn;
        _settings.EnableOcrTranslateHotkey = OcrTranslateHotkeyEnabledToggle.IsOn;
        _settings.EnableSilentOcrHotkey = SilentOcrHotkeyEnabledToggle.IsOn;

        // Save enabled services for each window (from collections)
        _settings.MainWindowEnabledServices = GetEnabledServicesFromCollection(_mainWindowServices);
        _settings.MiniWindowEnabledServices = GetEnabledServicesFromCollection(_miniWindowServices);
        _settings.FixedWindowEnabledServices = GetEnabledServicesFromCollection(_fixedWindowServices);

        // Layout Detection settings
        _settings.LayoutDetectionMode = GetSelectedTag(LayoutDetectionModeCombo) ?? "Auto";
        _settings.VisionLayoutServiceId = GetSelectedTag(VisionLayoutServiceCombo) ?? "gemini";

        // Formula Detection
        _settings.FormulaFontPattern = FormulaFontPatternBox.Text?.Trim() ?? "";
        _settings.FormulaCharPattern = FormulaCharPatternBox.Text?.Trim() ?? "";

        // Translation Cache
        _settings.EnableTranslationCache = TranslationCacheToggle.IsOn;

        // Custom Prompt
        _settings.LongDocCustomPrompt = CustomPromptBox.Text?.Trim() ?? "";

        // Save EnabledQuery settings for each window
        _settings.MainWindowServiceEnabledQuery = GetEnabledQueryFromCollection(_mainWindowServices);
        _settings.MiniWindowServiceEnabledQuery = GetEnabledQueryFromCollection(_miniWindowServices);
        _settings.FixedWindowServiceEnabledQuery = GetEnabledQueryFromCollection(_fixedWindowServices);

        // Validate that at least one service is enabled for each window (updates collection too)
        EnsureDefaultServiceEnabled(_mainWindowServices, _settings.MainWindowEnabledServices);
        EnsureDefaultServiceEnabled(_miniWindowServices, _settings.MiniWindowEnabledServices);
        EnsureDefaultServiceEnabled(_fixedWindowServices, _settings.FixedWindowEnabledServices);

        // Persist to storage
        _settings.Save();
        ResetAiProfileDrafts();
        ResetServiceReorderModes();

        // Reload hotkeys immediately
        CrashDiagnostics.Log("[SettingsPage] Triggering hotkey reload");
        var hotkeyFailures = App.HotkeyService?.ReloadHotkeys();
        if (hotkeyFailures is { Count: 0 })
        {
            HotkeyWarningPolicy.ResetIfNoFailures(hotkeyFailures);
        }

        // Refresh window service results to pick up new EnabledQuery settings
        MiniWindowService.Instance.RefreshServiceResults();
        FixedWindowService.Instance.RefreshServiceResults();

        // Refresh language combos in open windows to pick up SelectedLanguages changes
        MiniWindowService.Instance.RefreshLanguageCombos();
        FixedWindowService.Instance.RefreshLanguageCombos();

        // If proxy settings changed, recreate manager with new proxy (includes service configuration)
        // Otherwise, just reconfigure services with new settings (API keys, models, endpoints)
        var proxyChanged = originalProxyEnabled != _settings.ProxyEnabled ||
                           originalProxyUri != _settings.ProxyUri ||
                           originalProxyBypassLocal != _settings.ProxyBypassLocal ||
                           originalProxyBypassChina != _settings.ProxyBypassChina;
        if (proxyChanged)
        {
            TranslationManagerService.Instance.ReconfigureProxy();
        }
        else
        {
            TranslationManagerService.Instance.ReconfigureServices();
        }

        LoadSettingsForTab(SettingsTabId.Views);
        LoadSettingsForTab(SettingsTabId.Labs);

        // Apply always-on-top setting immediately
        App.ApplyAlwaysOnTop(_settings.AlwaysOnTop);

        // Apply appearance (result font size + button visibility) immediately (issue #172)
        App.ApplyAppearance();

        // Apply clipboard monitoring immediately
        App.ApplyClipboardMonitoring(_settings.ClipboardMonitoring);
        App.ApplyTrayIcon();
        App.ApplyMouseSelectionTranslate(_settings.MouseSelectionTranslate);
        App.ApplyHoverWordLookup();

        // Hide the floating save button and reset unsaved changes flag
        _hasUnsavedChanges = false;
        SaveButton.Visibility = Visibility.Collapsed;

        // Warn the user about any hotkeys that could not be registered
        // (e.g. reserved by Windows or in use by another app).
        if (EasydictConditions.ShouldShowHotkeyRegistrationWarnings &&
            hotkeyFailures is { Count: > 0 } &&
            HotkeyWarningPolicy.ShouldShowOnce(hotkeyFailures))
        {
            var lines = hotkeyFailures
                .Select(f => $"{loc.GetString(f.NameKey)}: {f.HotkeyString}")
                .Distinct()
                .ToList();

            var failureDialog = new ContentDialog
            {
                Title = loc.GetString("HotkeyRegistrationFailedTitle"),
                Content = loc.GetString("HotkeyRegistrationFailedMessage")
                    + "\n\n"
                    + string.Join("\n", lines),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(failureDialog);
        }

        // Win+Space is captured via a low-level keyboard hook that overrides the
        // Windows input-language switcher; notify the user when they first pick it.
        if (!hadWinSpaceHotkey && HasEnabledWinSpaceHotkey())
        {
            var winSpaceDialog = new ContentDialog
            {
                Title = loc.GetString("WinSpaceHotkeyWarningTitle"),
                Content = loc.GetString("WinSpaceHotkeyWarningMessage"),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(winSpaceDialog);
        }

        if (!string.Equals(originalAppIconId, TrayIconCatalog.Normalize(_settings.AppIconId), StringComparison.Ordinal))
        {
            var restart = true;
            if (App.HasActiveLongDocumentWork)
            {
                var restartDialog = new ContentDialog
                {
                    Title = "Restart to update the app icon?",
                    Content = "A long-document translation or export is still running. Restarting now will stop it. Choose Later to keep the current icon until you restart manually.",
                    PrimaryButtonText = "Restart now",
                    CloseButtonText = "Later",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot
                };
                restart = await ShowDialogAsync(restartDialog) == ContentDialogResult.Primary;
            }
            if (restart) App.RestartForIconRefresh();
        }

        return true;
    }

    /// <summary>
    /// Shared handler for all hotkey AutoSuggestBoxes: offers autocomplete while
    /// typing and validates the text in real time, showing an inline error for
    /// combinations that could not be registered.
    /// </summary>
    private void OnHotkeyBoxTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            sender.ItemsSource = HotkeySuggestionProvider.GetSuggestions(sender.Text);
        }
        UpdateHotkeyErrorText(sender);
    }

    private void UpdateHotkeyErrorText(AutoSuggestBox box)
    {
        var errorText = GetHotkeyErrorTextBlock(box);
        if (errorText is null) return;

        var text = box.Text?.Trim() ?? "";
        var isInvalid = text.Length > 0 && !HotkeyParser.IsValidCombination(text);
        if (isInvalid)
        {
            errorText.Text = LocalizationService.Instance.GetString("InvalidHotkeyInlineError");
        }
        errorText.Visibility = isInvalid ? Visibility.Visible : Visibility.Collapsed;
    }

    private TextBlock? GetHotkeyErrorTextBlock(AutoSuggestBox box)
    {
        if (ReferenceEquals(box, ShowHotkeyBox)) return ShowHotkeyErrorText;
        if (ReferenceEquals(box, TranslateHotkeyBox)) return TranslateHotkeyErrorText;
        if (ReferenceEquals(box, ShowMiniHotkeyBox)) return ShowMiniHotkeyErrorText;
        if (ReferenceEquals(box, ShowFixedHotkeyBox)) return ShowFixedHotkeyErrorText;
        if (ReferenceEquals(box, OcrTranslateHotkeyBox)) return OcrTranslateHotkeyErrorText;
        if (ReferenceEquals(box, SilentOcrHotkeyBox)) return SilentOcrHotkeyErrorText;
        return null;
    }

    /// <summary>
    /// Adds a "label: text" line to <paramref name="invalid"/> when an enabled
    /// hotkey's text is not a registrable combination.
    /// </summary>
    private static void CollectInvalidHotkey(bool enabled, string? text, string nameKey, List<string> invalid)
    {
        // Empty means "don't bind this action". It is not an invalid shortcut.
        if (!enabled || string.IsNullOrWhiteSpace(text) || HotkeyParser.IsValidCombination(text)) return;

        var label = LocalizationService.Instance.GetString(nameKey);
        invalid.Add(string.IsNullOrWhiteSpace(text) ? label : $"{label}: {text}");
    }

    /// <summary>
    /// True when any enabled hotkey in the saved settings is bound to Win+Space.
    /// </summary>
    private bool HasEnabledWinSpaceHotkey()
    {
        return (_settings.EnableShowWindowHotkey && HotkeyParser.IsWinSpace(_settings.ShowWindowHotkey))
            || (_settings.EnableTranslateSelectionHotkey && HotkeyParser.IsWinSpace(_settings.TranslateSelectionHotkey))
            || (_settings.EnableShowMiniWindowHotkey && HotkeyParser.IsWinSpace(_settings.ShowMiniWindowHotkey))
            || (_settings.EnableShowFixedWindowHotkey && HotkeyParser.IsWinSpace(_settings.ShowFixedWindowHotkey))
            || (_settings.EnableOcrTranslateHotkey && HotkeyParser.IsWinSpace(_settings.OcrTranslateHotkey))
            || (_settings.EnableSilentOcrHotkey && HotkeyParser.IsWinSpace(_settings.SilentOcrHotkey));
    }

    private void OnMouseSelectionTranslateToggled(object sender, RoutedEventArgs e)
    {
        MouseSelectionOptionsPanel.Visibility = MouseSelectionTranslateToggle.IsOn
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnHoverWordLookupEnabledChanged(object? sender, EventArgs e)
    {
        // This SettingsService event can fire before the x:Load-deferred Labs subtree
        // exists. Its controls are filled from _settings when Labs is inflated, so there
        // is nothing to synchronize yet.
        if (LabsTabContent is null)
        {
            return;
        }

        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => OnHoverWordLookupEnabledChanged(sender, e));
            return;
        }
        if (_isUnloaded || _isTornDown || HoverWordLookupToggle.IsOn == _settings.HoverWordLookupEnabled) return;

        var wasLoading = _isLoading;
        _isLoading = true;
        try { HoverWordLookupToggle.IsOn = _settings.HoverWordLookupEnabled; }
        finally { _isLoading = wasLoading; }
        // A tray change is already persisted; keep any other pending page edits.
        OnSettingChanged(HoverWordLookupToggle, e);
    }

    private void OnHoverWordLookupDelayChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        HoverWordLookupDelayValueText.Text = $"{(int)Math.Round(e.NewValue)} ms";
        OnSettingChanged(sender, e);
    }

    private void InitializeAiRefinementDemoPreview()
    {
        _isAiRefinementPreviewInitializing = true;
        AiRefinementDemoServiceCombo.SelectedItem = AiRefinementDemoAiServiceItem;
        AiRefinementDemoPanel.Visibility = Visibility.Collapsed;
        AiRefinementDemoOpenButton.Visibility = Visibility.Visible;
        AiRefinementDemoResultCard.Visibility = Visibility.Collapsed;
        _isAiRefinementPreviewInitializing = false;
    }

    private void OnAiRefinementLabFeatureToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        ApplyAiRefinementPreviewFeatureFlags();
    }

    private void ApplyAiRefinementPreviewFeatureFlags()
    {
        var state = _aiRefinementPreviewResult?.AiRefinementDemo;
        if (state is null) return;

        state.ContextFeatureEnabled = AiContextLabToggle.IsOn;
        state.WordRefinementEnabled = AiWordRefinementLabToggle.IsOn;
        if (state.CanShowWordRefinement
            && _aiRefinementPreviewResult?.HasSuccessfulResult == true
            && _aiRefinementPreviewResult.IsStreaming == false)
        {
            _ = state.PrefetchCandidatesAsync();
        }
    }

    private void OnOpenAiRefinementDemoClicked(object sender, RoutedEventArgs e)
    {
        AiRefinementDemoOpenButton.Visibility = Visibility.Collapsed;
        AiRefinementDemoPanel.Visibility = Visibility.Visible;
        if (_aiRefinementPreviewResult is null)
        {
            _ = RunAiRefinementDemoAsync();
        }
    }

    private async void OnRunAiRefinementDemoClicked(object sender, RoutedEventArgs e) =>
        await RunAiRefinementDemoAsync();

    private void OnCloseAiRefinementDemoClicked(object sender, RoutedEventArgs e)
    {
        AiRefinementDemoPanel.Visibility = Visibility.Collapsed;
        AiRefinementDemoOpenButton.Visibility = Visibility.Visible;
        CancelAiRefinementPreviewSession();
    }

    private void OnAiRefinementDemoServiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isAiRefinementPreviewInitializing || AiRefinementDemoPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        _ = RunAiRefinementDemoAsync();
    }

    private async Task RunAiRefinementDemoAsync()
    {
        var selected = AiRefinementDemoServiceCombo.SelectedItem as ComboBoxItem
            ?? AiRefinementDemoAiServiceItem;
        var supportsAiExtensions = string.Equals(
            selected.Tag as string,
            "ai-refinement-capable",
            StringComparison.Ordinal);
        var displayName = selected.Content?.ToString()
            ?? (supportsAiExtensions ? "AI demo (offline)" : "Google Translate (offline)");
        const string sourceText = "A quiet workspace helps ideas grow.";
        var state = new AiRefinementDemoState(
            sourceText,
            supportsAiExtensions,
            AiContextLabToggle.IsOn,
            AiWordRefinementLabToggle.IsOn);
        var serviceId = supportsAiExtensions ? "openai" : "google";
        var result = new ServiceQueryResult
        {
            ServiceId = serviceId,
            ServiceDisplayName = displayName,
            AiRefinementDemo = state,
            IsExpanded = true,
            EnabledQuery = true,
            IsLoading = true,
            IsStreaming = true
        };

        var cancellation = new CancellationTokenSource();
        var previousCancellation = _aiRefinementPreviewCts;
        _aiRefinementPreviewCts = cancellation;
        try
        {
            previousCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The previous local preview completed concurrently with this rerun.
        }
        _aiRefinementPreviewResult?.AiRefinementDemo?.Dispose();
        _aiRefinementPreviewResult = result;
        AiRefinementDemoResultCard.ServiceResult = result;
        AiRefinementDemoResultCard.Visibility = Visibility.Visible;

        var chunks = supportsAiExtensions
            ? new[] { "安静的空间，", "让想法自由生长。" }
            : new[] { "一个安静的工作空间，", "能让灵感持续生长。" };
        var streamingText = string.Empty;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            foreach (var chunk in chunks)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_aiRefinementPreviewResult, result)) return;
                streamingText += chunk;
                result.StreamingText = streamingText;
                // Keep each offline sample chunk visible long enough to inspect its selectable text.
                await Task.Delay(TimeSpan.FromMilliseconds(700), cancellation.Token);
            }

            if (!ReferenceEquals(_aiRefinementPreviewResult, result)) return;
            result.Result = new TranslationResult
            {
                OriginalText = sourceText,
                TranslatedText = supportsAiExtensions ? state.TranslationText : streamingText,
                TargetLanguage = TranslationLanguage.SimplifiedChinese,
                ServiceName = displayName,
                TimingMs = stopwatch.ElapsedMilliseconds
            };
            result.IsStreaming = false;
            result.IsLoading = false;
            result.StreamingText = string.Empty;

            if (state.CanShowWordRefinement)
            {
                _ = state.PrefetchCandidatesAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // A new preview, close, or page teardown replaced this local-only run.
        }
        finally
        {
            if (ReferenceEquals(_aiRefinementPreviewCts, cancellation))
            {
                _aiRefinementPreviewCts = null;
            }
            cancellation.Dispose();
        }
    }

    private void CancelAiRefinementPreviewSession()
    {
        var cancellation = _aiRefinementPreviewCts;
        _aiRefinementPreviewCts = null;
        cancellation?.Cancel();
        _aiRefinementPreviewResult?.AiRefinementDemo?.Dispose();
        _aiRefinementPreviewResult = null;
        if (AiRefinementDemoResultCard is not null)
        {
            AiRefinementDemoResultCard.ServiceResult = null;
            AiRefinementDemoResultCard.Visibility = Visibility.Collapsed;
        }
    }

    private void OnAnkiEnabledToggled(object sender, RoutedEventArgs e)
    {
        AnkiOptionsPanel.Visibility = AnkiEnabledToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnAnkiConfigureClicked(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is not null) await Controls.AnkiConnectDialog.ShowSettingsAsync(XamlRoot);
    }

    private void OnHoverWordLookupToggled(object sender, RoutedEventArgs e)
    {
        HoverWordLookupPanel.Visibility = HoverWordLookupToggle.IsOn
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private ComboBoxItem? _hoverWordLookupServiceAutoItem;

    /// <summary>
    /// Fill the hover word lookup service combo: "Auto" plus the services enabled in the
    /// Mini/Main windows (user order). A saved id that is registered but no longer enabled is
    /// kept so the selection round-trips.
    /// </summary>
    private void PopulateHoverWordLookupServiceCombo()
    {
        var loc = LocalizationService.Instance;
        HoverWordLookupServiceCombo.Items.Clear();

        _hoverWordLookupServiceAutoItem = new ComboBoxItem
        {
            Content = loc.GetString("HoverWordLookupServiceAuto"),
            Tag = ""
        };
        HoverWordLookupServiceCombo.Items.Add(_hoverWordLookupServiceAutoItem);

        try
        {
            using var handle = TranslationManagerService.Instance.AcquireHandle();
            var services = handle.Manager.Services;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = _settings.MiniWindowEnabledServices
                .Concat(_settings.MainWindowEnabledServices)
                .Append(_settings.HoverWordLookupServiceId ?? "");

            foreach (var serviceId in candidates)
            {
                if (string.IsNullOrWhiteSpace(serviceId) || !seen.Add(serviceId))
                    continue;
                if (!ShouldIncludeServiceInViews(serviceId, _settings.AiServiceProfiles))
                    continue;
                if (!services.TryGetValue(serviceId, out var service))
                    continue;

                HoverWordLookupServiceCombo.Items.Add(new ComboBoxItem
                {
                    Content = service.DisplayName,
                    Tag = serviceId
                });
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsPage] Failed to enumerate services for hover lookup: {ex.Message}");
        }
    }

    private void OnHistoryEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        var previousValue = _settings.HistoryEnabled;
        try
        {
            _settings.HistoryEnabled = HistoryEnabledToggle.IsOn;
            _settings.Save();
            HistoryRetentionDaysBox.IsEnabled = HistoryEnabledToggle.IsOn;
        }
        catch (Exception exception)
        {
            _settings.HistoryEnabled = previousValue;
            HistoryEnabledToggle.IsOn = previousValue;
            HistoryRetentionDaysBox.IsEnabled = previousValue;
            HistoryRetentionValidationText.Text = exception.Message;
            HistoryRetentionValidationText.Foreground = ThemeResourceService.GetBrush("SystemFillColorCriticalBrush", this);
            HistoryRetentionValidationText.Visibility = Visibility.Visible;
        }
    }

    private int _historyRetentionGeneration;

    private async void OnHistoryRetentionDaysValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (_isLoading || double.IsNaN(e.NewValue))
        {
            return;
        }

        var value = Math.Clamp((int)Math.Round(e.NewValue), 1, 3650);
        var previousValue = _settings.HistoryRetentionDays;
        if (value == previousValue) return;
        var generation = ++_historyRetentionGeneration;
        var persisted = false;
        try
        {
            _settings.HistoryRetentionDays = value;
            _settings.Save();
            persisted = true;
            if (Math.Abs(HistoryRetentionDaysBox.Value - value) > double.Epsilon)
            {
                _isLoading = true;
                try { HistoryRetentionDaysBox.Value = value; }
                finally { _isLoading = false; }
            }
            HistoryRetentionValidationText.Visibility = Visibility.Collapsed;
            if (value < previousValue)
            {
                await SavedItemsService.Instance.PruneExpiredHistoryAsync(_lifetimeCts.Token);
            }
            if (generation != _historyRetentionGeneration) return;
            HistoryRetentionValidationText.Text = LocalizationService.Instance.GetString("HistoryRetentionUpdated");
            HistoryRetentionValidationText.Foreground = ThemeResourceService.GetBrush("SystemFillColorSuccessBrush", this);
            HistoryRetentionValidationText.Visibility = Visibility.Visible;
        }
        catch (Exception exception)
        {
            if (generation != _historyRetentionGeneration) return;
            if (!persisted)
            {
                _settings.HistoryRetentionDays = previousValue;
                _isLoading = true;
                try { HistoryRetentionDaysBox.Value = previousValue; }
                finally { _isLoading = false; }
            }
            HistoryRetentionValidationText.Text = exception.Message;
            HistoryRetentionValidationText.Foreground = ThemeResourceService.GetBrush("SystemFillColorCriticalBrush", this);
            HistoryRetentionValidationText.Visibility = Visibility.Visible;
        }
    }

    private async void OnClearHistoryClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = LocalizationService.Instance.GetString("HistoryClearTitle"),
            Content = LocalizationService.Instance.GetString("HistoryClearDescription"),
            PrimaryButtonText = LocalizationService.Instance.GetString("HistoryClearLabel"),
            CloseButtonText = LocalizationService.Instance.GetString("Cancel")
        };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        ClearHistoryButton.IsEnabled = false;
        try
        {
            await SavedItemsService.Instance.ClearHistoryAsync(_lifetimeCts.Token);
            HistoryRetentionValidationText.Text = LocalizationService.Instance.GetString("HistoryCleared");
            HistoryRetentionValidationText.Foreground = ThemeResourceService.GetBrush("SystemFillColorSuccessBrush", this);
            HistoryRetentionValidationText.Visibility = Visibility.Visible;
        }
        catch (Exception exception)
        {
            HistoryRetentionValidationText.Text = exception.Message;
            HistoryRetentionValidationText.Foreground = ThemeResourceService.GetBrush("SystemFillColorCriticalBrush", this);
            HistoryRetentionValidationText.Visibility = Visibility.Visible;
        }
        finally
        {
            ClearHistoryButton.IsEnabled = true;
        }
    }

    private void OnOcrEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isLoading)
        {
            ApplyOcrEngineDefaultsIfNeeded(GetSelectedOcrEngine());
        }

        UpdateOcrEngineUI();
        OnSettingChanged(sender, e);
    }

    private void UpdateOcrEngineUI()
    {
        var engine = GetSelectedOcrEngine();
        var isAdvanced = engine is OcrEngineType.Ollama or OcrEngineType.CustomApi;
        AdvancedOcrPanel.Visibility = isAdvanced ? Visibility.Visible : Visibility.Collapsed;
        OcrEndpointBox.PlaceholderText = OcrServiceOptions.GetDefaultEndpoint(engine);
        OcrModelBox.PlaceholderText = OcrServiceOptions.GetDefaultModel(engine);
        PpOcrV6Panel.Visibility = engine == OcrEngineType.PpOcrV6
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (engine == OcrEngineType.PpOcrV6 && !_ppOcrV6UiLoading)
        {
            UpdatePpOcrV6ModelUi();
        }
    }

    private void OnPasswordRevealButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not PasswordBox passwordBox)
        {
            return;
        }

        var isVisible = !_visiblePasswordBoxes.TryGetValue(passwordBox, out var wasVisible) || !wasVisible;
        _visiblePasswordBoxes[passwordBox] = isVisible;
        passwordBox.PasswordRevealMode = isVisible ? PasswordRevealMode.Visible : PasswordRevealMode.Hidden;

        UpdatePasswordRevealButtonState(button, LocalizationService.Instance);
    }

    private OcrEngineType GetSelectedOcrEngine()
    {
        return Enum.TryParse<OcrEngineType>(GetSelectedTag(OcrEngineCombo), out var parsedEngine)
            ? parsedEngine
            : OcrEngineType.WindowsNative;
    }

    private void ApplyOcrEngineDefaultsIfNeeded(OcrEngineType engine)
    {
        if (OcrServiceOptions.IsKnownDefaultEndpoint(OcrEndpointBox.Text))
        {
            OcrEndpointBox.Text = OcrServiceOptions.GetDefaultEndpoint(engine);
        }

        if (OcrServiceOptions.IsKnownDefaultModel(OcrModelBox.Text))
        {
            OcrModelBox.Text = OcrServiceOptions.GetDefaultModel(engine);
        }
    }

    private async void OnTestOcrConnection(object sender, RoutedEventArgs e)
    {
        OcrTestStatusBox.Text = "Select a region on your screen to test OCR...";
        TestOcrConnectionButton.IsEnabled = false;

        try
        {
            var captureService = new ScreenCaptureService();
            var capture = await captureService.CaptureRegionAsync();

            if (capture == null)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    OcrTestStatusBox.Text = "Test cancelled.";
                });
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                OcrTestStatusBox.Text = "Processing image with AI...";
            });

            using (capture)
            {
                using var httpClient = OcrServiceFactory.CreateProxyAwareHttpClient(
                    ProxyEnabledToggle.IsOn,
                    ProxyUriBox.Text,
                    ProxyBypassLocalToggle.IsOn);
                var ocrEngine = OcrServiceFactory.Create(GetCurrentOcrServiceOptions(), httpClient);
                try
                {
                    var result = await ocrEngine.RecognizeAsync(capture, null, CancellationToken.None);

                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (string.IsNullOrWhiteSpace(result.Text))
                        {
                            OcrTestStatusBox.Text = "Success: Image processed, but no text was recognized.";
                        }
                        else
                        {
                            OcrTestStatusBox.Text = result.Text;
                        }
                    });
                }
                finally
                {
                    if (ocrEngine is IAsyncDisposable asyncDisposable)
                    {
                        await asyncDisposable.DisposeAsync();
                    }
                    else
                    {
                        (ocrEngine as IDisposable)?.Dispose();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                OcrTestStatusBox.Text = $"[Error] {ex.Message}";
            });
        }
        finally
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                TestOcrConnectionButton.IsEnabled = true;
            });
        }
    }

    /// <summary>
    /// Refreshes installed and cloud Ollama models using the shared catalog provider.
    /// </summary>
    private async void OnRefreshOllamaModels(object sender, RoutedEventArgs e)
    {
        RefreshOllamaButton.IsEnabled = false;
        try
        {
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var service = new OllamaService(httpClient);
            service.Configure(endpoint: OllamaEndpointBox.Text?.Trim());
            var models = await service.FetchModelsAsync(_lifetimeCts.Token);
            if (_isUnloaded) return;
            var currentSelection = GetEditableComboValue(OllamaModelCombo, "llama3.2");
            ReplaceEditableComboOptions(OllamaModelCombo, models, currentSelection);
        }
        catch (OperationCanceledException) when (_isUnloaded)
        {
            // Navigating away cancels the refresh without showing a connection error.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] Failed to refresh Ollama models: {ex.Message}");
            var loc = LocalizationService.Instance;
            var errorDialog = new ContentDialog
            {
                Title = loc.GetString("CannotConnectToOllama"),
                Content = loc.GetString("CannotConnectToOllamaMessage"),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(errorDialog);
        }
        finally
        {
            if (!_isUnloaded)
                RefreshOllamaButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Get list of enabled services from a collection.
    /// </summary>
    private static List<string> GetEnabledServicesFromCollection(ObservableCollection<ServiceCheckItem> collection)
    {
        return collection
            .Where(item => item.IsChecked)
            .Select(item => item.ServiceId)
            .ToList();
    }

    /// <summary>
    /// Ensure at least one service is checked when the collection has no services selected.
    /// Uses region-appropriate default (bing for China, google for international),
    /// falling back to the first available service if the default is unavailable.
    /// Updates both the settings and the collection item.
    /// </summary>
    private static void EnsureDefaultServiceEnabled(ObservableCollection<ServiceCheckItem> collection, List<string> services)
    {
        if (services.Count > 0) return;

        var defaultServiceId = SettingsService.GetRegionDefaultServiceId();

        // If the region default is not available, pick the first available service
        var defaultItem = collection.FirstOrDefault(item => item.ServiceId == defaultServiceId && item.IsAvailable)
                       ?? collection.FirstOrDefault(item => item.IsAvailable);

        if (defaultItem != null)
        {
            services.Add(defaultItem.ServiceId);
            defaultItem.IsChecked = true;
        }
    }

    /// <summary>
    /// Handle Enable International Services toggle change.
    /// Updates availability and clears selections that become unavailable.
    /// </summary>
    private void OnEnableInternationalServicesToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;

        var enabled = EnableInternationalServicesToggle.IsOn;
        _pendingEnableInternationalServices = enabled;
        EnsureSettingsTabDataInitialized(SettingsTabId.Views);

        UpdateServiceAvailability(_mainWindowServices, enabled);
        UpdateServiceAvailability(_miniWindowServices, enabled);
        UpdateServiceAvailability(_fixedWindowServices, enabled);

        // Ensure at least one available service is still enabled after unchecking unavailable ones
        var mainServices = GetEnabledServicesFromCollection(_mainWindowServices);
        var miniServices = GetEnabledServicesFromCollection(_miniWindowServices);
        var fixedServices = GetEnabledServicesFromCollection(_fixedWindowServices);
        EnsureDefaultServiceEnabled(_mainWindowServices, mainServices);
        EnsureDefaultServiceEnabled(_miniWindowServices, miniServices);
        EnsureDefaultServiceEnabled(_fixedWindowServices, fixedServices);

        OnSettingChanged(sender, e);
    }

    /// <summary>
    /// Rebuilds only the regions that an MDX/Bob import or removal actually changed.
    ///
    /// Those paths used to call LoadSettings(deferLazyTabData: true), which re-reads every
    /// already-initialized tab from disk and silently reverted unsaved edits in unrelated
    /// tabs (the review's P1). Keep the refresh scoped:
    ///  * Services: the imported-dictionary cards and their credential rows.
    ///  * Plugins: the Bob plugin cards and the Text Actions rows.
    ///  * Views: the one list entry that was added or removed, inserted or deleted in place
    ///    so the other rows keep their unsaved checkbox and query-mode edits.
    /// Everything else (General, Language, Hotkeys, ...) keeps whatever the user has typed.
    ///
    /// The caller has already mutated _settings and saved it, so a tab that was never
    /// opened has nothing to refresh; it reads the new state on first selection.
    /// </summary>
    private void RefreshAfterServiceListChange(string? changedServiceId, bool dictionaries, bool plugins)
    {
        var wasLoading = _isLoading;
        _isLoading = true;
        try
        {
            if (dictionaries && IsSettingsTabInitialized(SettingsTabId.Services))
            {
                // Rebuilding the cards re-creates every credential editor, including the ones
                // belonging to dictionaries this call did not touch. Those editors hold text
                // that only reaches settings on Save, so carry their drafts across the rebuild.
                var mdxDrafts = CaptureMdxCredentialDrafts();
                UpdateImportedMdxSummary();
                BuildImportedMdxConfigUI();
                ApplyMdxCredentialDrafts(mdxDrafts);
                RefreshLocalDictionarySuggestionState();
                if (ServicesTabContent is { } servicesContent)
                {
                    ApplyThemeChromeToSubtree(servicesContent);
                }
            }

            if (plugins && IsSettingsTabInitialized(SettingsTabId.Plugins))
            {
                // Same contract as the MDX cards: an unrelated plugin's option editors keep
                // whatever the user has typed but not saved yet.
                var bobDrafts = CaptureBobOptionDrafts();
                UpdateBobPluginsSummary();
                BuildInstalledBobPluginsConfigUI();
                ApplyBobOptionDrafts(bobDrafts);
                BuildTextActionsUI();
                if (PluginsTabContent is { } pluginsContent)
                {
                    ApplyThemeChromeToSubtree(pluginsContent);
                }
            }

            if (!string.IsNullOrEmpty(changedServiceId))
            {
                ApplyServiceListDeltaToViews(changedServiceId);
            }

            RefreshHoverWordLookupServiceChoices();
        }
        finally
        {
            _isLoading = wasLoading;
        }
    }

    /// <summary>
    /// Adds or removes the changed service in the Views lists when that tab is live. The
    /// surrounding rows are left exactly as they are: rebuilding the collections from
    /// _settings here would revert unsaved checkboxes the user has not saved yet.
    /// </summary>
    private void ApplyServiceListDeltaToViews(string serviceId)
    {
        if (!IsSettingsTabInitialized(SettingsTabId.Views))
        {
            return;
        }

        using var handle = TranslationManagerService.Instance.AcquireHandle();
        var manager = handle.Manager;
        ApplyServiceListDelta(_mainWindowServices, _settings.MainWindowEnabledServices, _settings.MainWindowServiceEnabledQuery, manager, serviceId, _isMainWindowReorderModeEnabled);
        ApplyServiceListDelta(_miniWindowServices, _settings.MiniWindowEnabledServices, _settings.MiniWindowServiceEnabledQuery, manager, serviceId, _isMiniWindowReorderModeEnabled);
        ApplyServiceListDelta(_fixedWindowServices, _settings.FixedWindowEnabledServices, _settings.FixedWindowServiceEnabledQuery, manager, serviceId, _isFixedWindowReorderModeEnabled);
    }

    private void ApplyServiceListDelta(
        ObservableCollection<ServiceCheckItem> collection,
        List<string> enabledServices,
        Dictionary<string, bool> enabledQuerySettings,
        TranslationManager manager,
        string serviceId,
        bool isReorderModeEnabled)
    {
        var existingIndex = -1;
        ServiceCheckItem? existing = null;
        for (var i = 0; i < collection.Count; i++)
        {
            if (string.Equals(collection[i].ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
            {
                existingIndex = i;
                existing = collection[i];
                break;
            }
        }

        // Present in _settings means the operation added it; absent means it removed it.
        var stillEnabled = enabledServices.Contains(serviceId, StringComparer.OrdinalIgnoreCase);

        if (!stillEnabled)
        {
            if (existing is null)
            {
                return;
            }

            existing.PropertyChanged -= OnServiceItemPropertyChanged;
            collection.Remove(existing);
            return;
        }

        var item = CreateServiceCheckItem(serviceId, enabledServices, enabledQuerySettings, manager, isReorderModeEnabled);
        if (item is null)
        {
            return;
        }

        if (existing is not null)
        {
            // Re-installing a Bob plugin keeps its ServiceId but may change its name and resets
            // the three window query modes to manual. The row is bound with {Binding}, so an
            // init-only setter would leave the old name and the old auto-query on screen and a
            // later Save would write that stale value back. Replace the row in place: the other
            // rows keep their unsaved checkbox, query-mode and order edits.
            existing.PropertyChanged -= OnServiceItemPropertyChanged;
            if (_changeHandlersRegistered)
            {
                item.PropertyChanged += OnServiceItemPropertyChanged;
            }

            collection[existingIndex] = item;
            return;
        }

        // Insert where a full rebuild would put it, so the saved order survives without
        // re-creating the rows around it.
        var managerOrder = manager.Services.Keys.ToList();
        var insertAt = collection.Count;
        var candidateKey = ServiceSortKey(serviceId, enabledServices, managerOrder);
        for (var i = 0; i < collection.Count; i++)
        {
            var otherKey = ServiceSortKey(collection[i].ServiceId, enabledServices, managerOrder);
            if (otherKey.CompareTo(candidateKey) > 0)
            {
                insertAt = i;
                break;
            }
        }

        if (_changeHandlersRegistered)
        {
            item.PropertyChanged += OnServiceItemPropertyChanged;
        }

        collection.Insert(insertAt, item);
    }

    /// <summary>
    /// Builds a Views row exactly the way <see cref="PopulateServiceCollection"/> does, or null
    /// when the service is not offered in Views or is no longer registered.
    /// </summary>
    private ServiceCheckItem? CreateServiceCheckItem(
        string serviceId,
        List<string> enabledServices,
        Dictionary<string, bool> enabledQuerySettings,
        TranslationManager manager,
        bool isReorderModeEnabled)
    {
        if (!ShouldIncludeServiceInViews(serviceId, _settings.AiServiceProfiles))
        {
            return null;
        }

        if (!manager.Services.TryGetValue(serviceId, out var service))
        {
            return null;
        }

        var internationalEnabled = _pendingEnableInternationalServices ?? _settings.EnableInternationalServices;
        var isInternationalOnly = SettingsService.InternationalOnlyServices.Contains(serviceId);
        var isAvailable = internationalEnabled || !isInternationalOnly;

        return new ServiceCheckItem
        {
            ServiceId = serviceId,
            DisplayName = service.DisplayName,
            IsChecked = isAvailable && enabledServices.Contains(serviceId),
            EnabledQuery = enabledQuerySettings.TryGetValue(serviceId, out var stored) ? stored : true,
            IsAvailable = isAvailable,
            IsUnconfigured = service.RequiresApiKey && !service.IsConfigured,
            OriginBadgeText = ServiceOriginHelper.BadgeText(ServiceOriginHelper.Resolve(service, serviceId)),
            // A list in reorder mode shows move buttons on every row; a row inserted or replaced
            // while it is on must look like its neighbours instead of silently losing the controls.
            IsReorderModeEnabled = isReorderModeEnabled
        };
    }

    /// <summary>
    /// The sort key PopulateServiceCollection orders by: saved position first, then the
    /// built-in display order, then registration order.
    /// </summary>
    private static (int EnabledIndex, int DisplayOrder, int RegistrationIndex) ServiceSortKey(
        string serviceId,
        List<string> enabledServices,
        List<string> managerOrder)
    {
        var enabledIndex = enabledServices.FindIndex(id =>
            string.Equals(id, serviceId, StringComparison.OrdinalIgnoreCase));
        if (enabledIndex < 0)
        {
            enabledIndex = int.MaxValue;
        }

        var registrationIndex = managerOrder.FindIndex(id =>
            string.Equals(id, serviceId, StringComparison.OrdinalIgnoreCase));
        if (registrationIndex < 0)
        {
            registrationIndex = int.MaxValue;
        }

        // GetSettingsServiceDisplayOrder adds its offset to the index, so cap it to keep
        // an unregistered id from overflowing.
        var orderIndex = registrationIndex == int.MaxValue ? 0 : registrationIndex;
        var displayOrder = GetSettingsServiceDisplayOrder(serviceId, orderIndex);
        return (enabledIndex, displayOrder, registrationIndex);
    }

    /// <summary>
    /// Re-reads the one General affordance that depends on the imported-dictionary count,
    /// without touching the rest of General. Importing an MDX dictionary enables input
    /// suggestions; deleting the last one disables it and shows the hint again.
    /// </summary>
    private void RefreshLocalDictionarySuggestionState()
    {
        if (!IsSettingsTabInitialized(SettingsTabId.General) || EnableLocalDictionarySuggestionsToggle is null)
        {
            return;
        }

        var state = GetLocalDictionarySuggestionsToggleState(_settings.ImportedMdxDictionaries.Count);
        EnableLocalDictionarySuggestionsToggle.IsEnabled = state.IsEnabled;
        EnableLocalDictionarySuggestionsHintText.Text = state.HintText;
        EnableLocalDictionarySuggestionsHintText.Visibility = string.IsNullOrEmpty(state.HintText)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    /// <summary>
    /// Snapshots the MDX credential editors as they are on screen. Only the fields that are
    /// actually live are captured; a dictionary whose card has never been built has nothing
    /// to carry over and is read from settings as usual.
    /// </summary>
    private Dictionary<string, (string Email, string Regcode)> CaptureMdxCredentialDrafts()
    {
        var drafts = new Dictionary<string, (string Email, string Regcode)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (serviceId, fields) in _mdxCredentialFields)
        {
            drafts[serviceId] = (fields.EmailBox.Text, fields.RegcodeBox.Password);
        }
        return drafts;
    }

    /// <summary>
    /// Puts the captured credential drafts back into the editors the rebuild just created.
    /// Settings are deliberately untouched: Save remains the only path to disk.
    /// </summary>
    private void ApplyMdxCredentialDrafts(Dictionary<string, (string Email, string Regcode)> drafts)
    {
        foreach (var (serviceId, draft) in drafts)
        {
            if (!_mdxCredentialFields.TryGetValue(serviceId, out var fields))
            {
                continue;
            }

            fields.EmailBox.Text = draft.Email;
            fields.RegcodeBox.Password = draft.Regcode;
        }
    }

    /// <summary>
    /// Snapshots the Bob option editors, keyed by plugin and option identifier. Same contract
    /// as the MDX drafts: what the user typed survives a rebuild of the plugin cards.
    /// </summary>
    private Dictionary<(string ServiceId, string OptionId), string> CaptureBobOptionDrafts()
    {
        var drafts = new Dictionary<(string ServiceId, string OptionId), string>();
        foreach (var (serviceId, fields) in _bobOptionFields)
        {
            foreach (var (option, field) in fields)
            {
                var value = field switch
                {
                    PasswordBox password => password.Password,
                    TextBox text => text.Text,
                    ComboBox combo => (combo.SelectedItem as ComboBoxItem)?.Tag as string,
                    _ => null
                };
                if (value is not null)
                {
                    drafts[(serviceId, option.Identifier)] = value;
                }
            }
        }
        return drafts;
    }

    private void ApplyBobOptionDrafts(Dictionary<(string ServiceId, string OptionId), string> drafts)
    {
        foreach (var (serviceId, fields) in _bobOptionFields)
        {
            foreach (var (option, field) in fields)
            {
                if (!drafts.TryGetValue((serviceId, option.Identifier), out var draft))
                {
                    continue;
                }

                switch (field)
                {
                    case PasswordBox password:
                        password.Password = draft;
                        break;
                    case TextBox text:
                        text.Text = draft;
                        break;
                    case ComboBox combo:
                        var item = combo.Items.OfType<ComboBoxItem>()
                            .FirstOrDefault(candidate => string.Equals(candidate.Tag as string, draft, StringComparison.Ordinal));
                        if (item is not null)
                        {
                            combo.SelectedItem = item;
                        }
                        break;
                }
            }
        }
    }

    /// <summary>
    /// The hover-word lookup combo in Labs lists the services enabled in the Mini and Main
    /// windows, so an MDX/Bob import or removal changes its options. Rebuild only the options
    /// and keep the user's current pick when it is still offered: the pick is often an
    /// unsaved edit, and blanking it would look like the user changed it.
    /// </summary>
    private void RefreshHoverWordLookupServiceChoices()
    {
        if (HoverWordLookupServiceCombo is null)
        {
            return;
        }

        var current = GetTagComboValue(HoverWordLookupServiceCombo, "");

        PopulateHoverWordLookupServiceCombo();
        AppendAiProfileChoices(HoverWordLookupServiceCombo);

        var stillOffered = HoverWordLookupServiceCombo.Items.OfType<ComboBoxItem>().Any(item =>
            string.Equals(item.Tag as string, current, StringComparison.OrdinalIgnoreCase));
        SetTagComboValue(HoverWordLookupServiceCombo, stillOffered ? current : "", "");
    }

    /// <summary>
    /// Update IsAvailable and uncheck unavailable services in a collection.
    /// </summary>
    private static void UpdateServiceAvailability(ObservableCollection<ServiceCheckItem> collection, bool internationalEnabled)
    {
        foreach (var item in collection)
        {
            var isInternationalOnly = SettingsService.InternationalOnlyServices.Contains(item.ServiceId);
            item.IsAvailable = internationalEnabled || !isInternationalOnly;
            if (!item.IsAvailable && item.IsChecked)
            {
                item.IsChecked = false;
            }
        }

        // Sort: available items first, unavailable items last (preserve relative order within each group)
        var sorted = collection.OrderBy(item => item.IsAvailable ? 0 : 1).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            var currentIndex = collection.IndexOf(sorted[i]);
            if (currentIndex != i)
                collection.Move(currentIndex, i);
        }
    }

    private bool _trayIconPreviewFailureHooked;

    private string SelectedTrayIconId =>
        TrayIconEOption.IsChecked == true ? TrayIconCatalog.EId :
        TrayIconAjpOption.IsChecked == true ? TrayIconCatalog.AjpId :
        TrayIconWenOption.IsChecked == true ? TrayIconCatalog.WenId :
        TrayIconCatalog.DefaultId;

    private static void SetTrayIconOptionLabel(RadioButton option, TextBlock caption, string label)
    {
        caption.Text = label;
        AutomationProperties.SetName(option, label);
        ToolTipService.SetToolTip(option, label);
    }

    private void SelectTrayIconOption(string? id)
    {
        var option = TrayIconCatalog.Normalize(id) switch
        {
            TrayIconCatalog.EId => TrayIconEOption,
            TrayIconCatalog.AjpId => TrayIconAjpOption,
            TrayIconCatalog.WenId => TrayIconWenOption,
            _ => TrayIconDefaultOption
        };
        option.IsChecked = true;
    }

    private void OnTrayIconOptionChecked(object sender, RoutedEventArgs e)
    {
        UpdateTrayIconOptions();
        OnSettingChanged(sender, e);
    }

    private void OnSettingsSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        var query = sender.Text.Trim();
        sender.ItemsSource = query.Length == 0
            ? Array.Empty<SettingsSearchEntry>()
            : SettingsSearchIndex.Where(entry =>
                entry.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(8).ToArray();
        if (sender.ItemsSource is SettingsSearchEntry[] { Length: > 0 } matches)
            sender.IsSuggestionListOpen = true;
    }

    private void OnSettingsSearchSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is SettingsSearchEntry entry)
        {
            sender.Text = entry.Label;
        }
    }

    private void OnSettingsSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var entry = args.ChosenSuggestion as SettingsSearchEntry
            ?? SettingsSearchIndex.FirstOrDefault(item =>
                item.Label.Contains(sender.Text.Trim(), StringComparison.OrdinalIgnoreCase) ||
                item.Keywords.Contains(sender.Text.Trim(), StringComparison.OrdinalIgnoreCase));
        if (entry is not null) _ = OpenSettingsSearchEntryAsync(entry);
    }

    private async Task OpenSettingsSearchEntryAsync(SettingsSearchEntry entry)
    {
        await SelectSettingsTabAsync(entry.Tab, resetScroll: true);
        SettingsSearchBox.IsSuggestionListOpen = false;
        SettingsSearchBox.Text = string.Empty;
    }

    private void OnAppIconSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        OnSettingChanged(sender, e);
    }

    private int _appliedTrayIconOptionColumns;
    private double _appliedTrayIconOptionWidth = double.NaN;
    private bool _applyingTrayIconOptionLayout;

    private void OnTrayIconOptionsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isUnloaded || _isTornDown || _applyingTrayIconOptionLayout)
            return;

        ApplyTrayIconOptionLayout(e.NewSize.Width);
    }

    private void ApplyTrayIconOptionLayout(double width)
    {
        if (width < 32)
            return;

        var layout = TrayIconOptionLayout.Compute(width);
        if (_appliedTrayIconOptionColumns == layout.Columns
            && Math.Abs(_appliedTrayIconOptionWidth - width) < 0.5)
            return;

        _applyingTrayIconOptionLayout = true;
        try
        {
            // Place into the surviving columns before dropping the extras, or Grid.SetColumn throws.
            if (layout.Columns < TrayIconOptions.ColumnDefinitions.Count)
                PlaceTrayIconOptions(layout.Columns);
            EnsureTrayIconColumnCount(layout.Columns);
            PlaceTrayIconOptions(layout.Columns);
            TrayIconOptions.RowSpacing = layout.Columns == 4 ? 0 : TrayIconOptionLayout.ColumnGap;

            SetTrayIconTileSize(TrayIconDefaultImage, layout.ImageSize);
            SetTrayIconTileSize(TrayIconEImage, layout.ImageSize);
            SetTrayIconTileSize(TrayIconAjpImage, layout.ImageSize);
            SetTrayIconTileSize(TrayIconWenImage, layout.ImageSize);

            _appliedTrayIconOptionColumns = layout.Columns;
            _appliedTrayIconOptionWidth = width;
        }
        finally
        {
            _applyingTrayIconOptionLayout = false;
        }

        var actual = TrayIconOptions.ActualWidth;
        if (actual >= 32 && Math.Abs(actual - width) >= 0.5)
            ApplyTrayIconOptionLayout(actual);
    }

    private void EnsureTrayIconColumnCount(int columns)
    {
        var definitions = TrayIconOptions.ColumnDefinitions;
        while (definitions.Count > columns)
            definitions.RemoveAt(definitions.Count - 1);
        while (definitions.Count < columns)
            definitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
    }

    private void PlaceTrayIconOptions(int columns)
    {
        if (columns >= 4)
        {
            PlaceTrayIconOption(TrayIconDefaultOption, 0, 0);
            PlaceTrayIconOption(TrayIconEOption, 1, 0);
            PlaceTrayIconOption(TrayIconAjpOption, 2, 0);
            PlaceTrayIconOption(TrayIconWenOption, 3, 0);
            return;
        }

        PlaceTrayIconOption(TrayIconDefaultOption, 0, 0);
        PlaceTrayIconOption(TrayIconEOption, 1, 0);
        PlaceTrayIconOption(TrayIconAjpOption, 0, 1);
        PlaceTrayIconOption(TrayIconWenOption, 1, 1);
    }

    private static void PlaceTrayIconOption(RadioButton option, int column, int row)
    {
        Grid.SetColumn(option, column);
        Grid.SetRow(option, row);
    }

    private static void SetTrayIconTileSize(Image image, double size)
    {
        if (Math.Abs(image.Width - size) < 0.5 && Math.Abs(image.Height - size) < 0.5)
            return;

        image.Width = size;
        image.Height = size;
    }

    private void UpdateTrayIconOptions()
    {
        if (_isUnloaded || _isTornDown)
            return;

        if (!_trayIconPreviewFailureHooked)
        {
            _trayIconPreviewFailureHooked = true;
            HookTrayIconImageFailure(TrayIconDefaultImage, TrayIconDefaultFallback);
            HookTrayIconImageFailure(TrayIconEImage, TrayIconEFallback);
            HookTrayIconImageFailure(TrayIconAjpImage, TrayIconAjpFallback);
            HookTrayIconImageFailure(TrayIconWenImage, TrayIconWenFallback);
        }

        var dark = ThemedIconService.IsTaskbarDark;
        ShowTrayIconPreview(TrayIconDefaultImage, TrayIconDefaultFallback, TrayIconCatalog.DefaultId, dark);
        ShowTrayIconPreview(TrayIconEImage, TrayIconEFallback, TrayIconCatalog.EId, dark);
        ShowTrayIconPreview(TrayIconAjpImage, TrayIconAjpFallback, TrayIconCatalog.AjpId, dark);
        ShowTrayIconPreview(TrayIconWenImage, TrayIconWenFallback, TrayIconCatalog.WenId, dark);

        var id = SelectedTrayIconId;
        var missing = id != TrayIconCatalog.DefaultId && !TrayIconCatalog.HasBundledIcon(id, dark);
        TrayIconMissingText.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        if (missing)
        {
            TrayIconMissingText.Text = LocalizationService.Instance.GetString("TrayIconPlaceholderMissing")
                + " " + TrayIconCatalog.ExpectedFileHint(id);
        }
    }

    private static void HookTrayIconImageFailure(Image image, TextBlock fallback)
    {
        image.ImageFailed += (_, _) =>
        {
            image.Visibility = Visibility.Collapsed;
            fallback.Visibility = Visibility.Visible;
        };
    }

    private static void ShowTrayIconPreview(Image image, TextBlock fallback, string id, bool dark)
    {
        var previewPath = TrayIconCatalog.TryGetPreviewPath(id, dark);
        if (previewPath is null)
        {
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            fallback.Visibility = Visibility.Visible;
            return;
        }

        fallback.Visibility = Visibility.Collapsed;
        image.Visibility = Visibility.Visible;
        var bitmap = new BitmapImage();
        bitmap.UriSource = new Uri(previewPath);
        image.Source = bitmap;
    }

    /// <summary>
    /// Handle app theme selection change.
    /// </summary>
    private void OnAppThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;

        var selectedTag = GetSelectedTag(AppThemeCombo);
        if (string.IsNullOrEmpty(selectedTag)) return;

        System.Diagnostics.Debug.WriteLine($"[SettingsPage] User selected theme: {selectedTag}");

        // Save the theme setting
        _settings.AppTheme = selectedTag;
        _settings.Save();

        // Apply theme immediately
        App.ApplyTheme(selectedTag);

        if (!HasAnyTrackedSettingChanges())
        {
            _hasUnsavedChanges = false;
            SaveButton.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Handle UI language selection change.
    /// </summary>
    private async void OnUILanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;

        var selectedTag = GetSelectedTag(UILanguageCombo);
        if (string.IsNullOrEmpty(selectedTag)) return;

        try
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsPage] User selected language: {selectedTag}");

            // Set the language (this also saves to settings)
            LocalizationService.Instance.SetLanguage(selectedTag);

            System.Diagnostics.Debug.WriteLine($"[SettingsPage] Language set and saved successfully");

            // Show restart required message
            var loc = LocalizationService.Instance;
            var dialog = new ContentDialog
            {
                Title = loc.GetString("RestartRequired"),
                Content = loc.GetString("RestartRequiredMessage"),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(dialog);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsPage] ERROR: Failed to save language: {ex.Message}");

            // Show error dialog to user
            var loc = LocalizationService.Instance;
            var errorDialog = new ContentDialog
            {
                Title = loc.GetString("StatusError"),
                Content = $"Failed to save language setting: {ex.Message}\n\nPlease check if the application has write permissions.",
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(errorDialog);
        }
    }

    /// <summary>
    /// Get EnabledQuery dictionary from a service collection.
    /// Only includes services that are checked (enabled).
    /// </summary>
    private static Dictionary<string, bool> GetEnabledQueryFromCollection(ObservableCollection<ServiceCheckItem> collection)
    {
        var dict = new Dictionary<string, bool>();
        foreach (var item in collection)
        {
            if (item.IsChecked)
            {
                dict[item.ServiceId] = item.EnabledQuery;
            }
        }
        return dict;
    }

    #region Service Test Handlers

    /// <summary>
    /// Creates a fresh, isolated service instance for testing.
    /// This ensures the test uses current UI values without modifying the shared service.
    /// </summary>
    private static ITranslationService? CreateFreshService(string serviceId, HttpClient httpClient)
    {
        return serviceId switch
        {
            "deepl" => new DeepLService(httpClient),
            "openai" => new OpenAIService(httpClient),
            "ollama" => new OllamaService(httpClient),
            "deepseek" => new DeepSeekService(httpClient),
            "groq" => new GroqService(httpClient),
            "zhipu" => new ZhipuService(httpClient),
            "kimi" => new KimiService(httpClient),
            "github" => new GitHubModelsService(httpClient),
            "gemini" => new GeminiService(httpClient),
            "custom-openai" => new CustomOpenAIService(httpClient),
            "magpie" => new MagpieService(httpClient),
            "openrouter" => new OpenRouterService(httpClient),
            "orcarouter" => new OrcaRouterService(httpClient),
            "doubao" => new DoubaoService(httpClient),
            "caiyun" => new CaiyunService(httpClient),
            "niutrans" => new NiuTransService(httpClient),
            "volcano" => new VolcanoService(httpClient),
            "claude-code" => new ClaudeCodeService(httpClient),
            "codex" => new CodexCliService(httpClient),
            _ => null
        };
    }

    /// <summary>
    /// Test a translation service with current UI configuration.
    /// </summary>
    /// <param name="serviceId">The service ID to test.</param>
    /// <param name="configureAction">Action to configure the service with current UI values.</param>
    /// <param name="testButton">The test button to disable during testing.</param>
    /// <param name="statusIndicator">Optional TextBlock to show success indicator.</param>
    private async Task TestServiceAsync(string serviceId, Action<ITranslationService> configureAction, Button testButton, TextBlock? statusIndicator = null, Action<ITranslationService>? onSuccess = null)
    {
        var loc = LocalizationService.Instance;
        var originalContent = testButton.Content;

        testButton.IsEnabled = false;
        testButton.Content = loc.GetString("Testing");

        try
        {
            // Create an isolated service instance so the test uses UI values
            // and doesn't modify the shared service in TranslationManager.
            using var handle = TranslationManagerService.Instance.AcquireHandle();
            var service = CreateFreshService(serviceId, handle.Manager.SharedHttpClient);
            if (service == null)
            {
                throw new TranslationException($"Service '{serviceId}' not found");
            }

            // Configure the fresh instance with current UI values
            configureAction(service);

            // Check if configured
            if (!service.IsConfigured)
            {
                await ShowTestFailureAsync(loc.GetString("TestNotConfigured"));
                return;
            }

            // Create a simple test request
            var request = new TranslationRequest
            {
                Text = "hello",
                FromLanguage = TranslationLanguage.English,
                ToLanguage = TranslationLanguage.SimplifiedChinese
            };

            // Run the test translation
            var result = await service.TranslateAsync(request);

            // Let callers inspect post-translate state (e.g. detected API format).
            onSuccess?.Invoke(service);

            // Show success indicator on expander header
            if (statusIndicator != null)
            {
                statusIndicator.Visibility = Visibility.Visible;
            }

            // Save test success status
            _settings.ServiceTestStatus[serviceId] = true;
            _settings.Save();

            // Show success
            var successDialog = new ContentDialog
            {
                Title = loc.GetString("TestSuccessTitle"),
                Content = string.Format(loc.GetString("TestSuccessMessage"), result.TimingMs),
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(successDialog);
        }
        catch (TranslationException ex)
        {
            // Clear test passed status and hide indicator
            _settings.ServiceTestStatus.Remove(serviceId);
            _settings.Save();
            if (statusIndicator != null)
            {
                statusIndicator.Visibility = Visibility.Collapsed;
            }

            await ShowTestFailureAsync(string.Format(
                loc.GetString("TestFailedMessage"),
                Controls.ServiceResultStatusTextProvider.GetErrorText(ex)));
        }
        catch (Exception ex)
        {
            // Clear test passed status and hide indicator
            _settings.ServiceTestStatus.Remove(serviceId);
            _settings.Save();
            if (statusIndicator != null)
            {
                statusIndicator.Visibility = Visibility.Collapsed;
            }

            await ShowTestFailureAsync(string.Format(loc.GetString("TestFailedMessage"), ex.Message));
        }
        finally
        {
            testButton.Content = originalContent;
            testButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Test DeepL configuration.
    /// </summary>
    private async void OnTestDeepL(object sender, RoutedEventArgs e)
    {
        if (!await ValidateDeepLQualityApiKeyAsync("TestFailedTitle"))
        {
            return;
        }

        await TestServiceAsync("deepl", service =>
        {
            if (service is DeepLService deepl)
            {
                var apiKey = DeepLKeyBox.Password;
                deepl.Configure(
                    string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
                    useWebFirst: DeepLFreeCheck.IsChecked ?? true,
                    useQualityOptimized: DeepLQualityCheck.IsChecked ?? false);
            }
        }, TestDeepLButton, DeepLStatusText);
    }

    /// <summary>
    /// Test OpenAI configuration.
    /// </summary>
    private async void OnTestOpenAI(object sender, RoutedEventArgs e)
    {
        var formatTag = GetTagComboValue(OpenAIApiFormatCombo, "Auto");
        var formatOverride = Enum.TryParse<OpenAIApiFormat>(formatTag, ignoreCase: true, out var f)
            ? f
            : OpenAIApiFormat.Auto;

        await TestServiceAsync("openai", service =>
        {
            if (service is OpenAIService openai)
            {
                var apiKey = OpenAIKeyBox.Password;
                var endpoint = OpenAIEndpointBox.Text?.Trim();
                var model = GetEditableComboValue(OpenAIModelCombo, OpenAIService.DefaultModel);

                openai.Configure(
                    string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey,
                    string.IsNullOrWhiteSpace(endpoint) ? OpenAIService.DefaultEndpoint : endpoint,
                    model,
                    formatOverride: formatOverride);
            }
        }, TestOpenAIButton, OpenAIStatusText, onSuccess: service =>
        {
            if (service is OpenAIService openai && formatOverride == OpenAIApiFormat.Auto)
            {
                UpdateOpenAIDetectedFormatText(openai.DetectedFormat);
            }
        });
    }

    /// <summary>
    /// Show or hide the "Detected: X" hint under the API Format combo based on
    /// the current selection. The hint only appears in Auto mode after a
    /// successful test has resolved a concrete format.
    /// </summary>
    private void OnOllamaPromptStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        OnSettingChanged(sender, e);
        UpdateOllamaCustomPromptVisibility();
    }

    private void UpdateOllamaCustomPromptVisibility()
    {
        OllamaCustomPromptBox.Visibility =
            GetTagComboValue(OllamaPromptStyleCombo, "Standard") == "Custom"
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private void OnOpenAIApiFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        OnSettingChanged(sender, e);

        var tag = GetTagComboValue(OpenAIApiFormatCombo, "Auto");
        if (!string.Equals(tag, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            // Pinned modes: format is explicit, no detection result to surface.
            OpenAIDetectedFormatText.Visibility = Visibility.Collapsed;
        }
        // In Auto mode the label stays whatever it was — it's populated by a
        // successful test in OnTestOpenAI.
    }

    private void UpdateOpenAIDetectedFormatText(OpenAIApiFormat detected)
    {
        if (detected == OpenAIApiFormat.Auto)
        {
            OpenAIDetectedFormatText.Visibility = Visibility.Collapsed;
            return;
        }

        var label = detected == OpenAIApiFormat.Responses
            ? "Responses API"
            : "Chat Completions API";
        OpenAIDetectedFormatText.Text = $"Detected: {label}";
        OpenAIDetectedFormatText.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Test DeepSeek configuration.
    /// </summary>
    private async void OnTestDeepSeek(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("deepseek", service =>
        {
            if (service is DeepSeekService deepseek)
            {
                var apiKey = DeepSeekKeyBox.Password;
                var model = GetEditableComboValue(DeepSeekModelCombo, "deepseek-chat");
                deepseek.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey, model: model);
            }
        }, TestDeepSeekButton, DeepSeekStatusText);
    }

    /// <summary>
    /// Test Groq configuration.
    /// </summary>
    private async void OnTestGroq(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("groq", service =>
        {
            if (service is GroqService groq)
            {
                var apiKey = GroqKeyBox.Password;
                var model = GetEditableComboValue(GroqModelCombo, "llama-3.3-70b-versatile");
                groq.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey, model: model);
            }
        }, TestGroqButton, GroqStatusText);
    }

    /// <summary>
    /// Test Zhipu configuration.
    /// </summary>
    private async void OnTestZhipu(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("zhipu", service =>
        {
            if (service is ZhipuService zhipu)
            {
                var apiKey = ZhipuKeyBox.Password;
                var model = GetEditableComboValue(ZhipuModelCombo, "glm-4.5-flash");
                zhipu.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey, model: model);
            }
        }, TestZhipuButton, ZhipuStatusText);
    }

    /// <summary>
    /// Test Kimi configuration.
    /// </summary>
    private async void OnTestKimi(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("kimi", service =>
        {
            if (service is KimiService kimi)
            {
                var apiKey = KimiKeyBox.Password;
                var model = GetEditableComboValue(KimiModelCombo, "kimi-k2-turbo-preview");
                kimi.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey, model: model);
            }
        }, TestKimiButton, KimiStatusText);
    }

    private async void OnCopilotLoginClick(object sender, RoutedEventArgs e)
    {
        var button = CopilotLoginButton;
        _copilotAuthEpoch++;
        _legacyCopilotSignInActive = true;
        button.IsEnabled = false;
        ApplyCopilotAuthState(authenticated: false, hasModels: false, busy: true);
        CopilotStatusText.Text = "Starting GitHub sign-in…";
        var lifetimeToken = _lifetimeCts.Token;
        await using var copilot = new Easydict.WinUI.Services.Workers.CopilotWorkerClient(_settings);
        try
        {
            var began = await copilot.BeginLoginAsync(lifetimeToken);
            if (!string.IsNullOrWhiteSpace(began.VerificationUri))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = began.VerificationUri,
                    UseShellExecute = true
                });
            }
            var codeText = string.IsNullOrWhiteSpace(began.UserCode)
                ? string.Empty
                : $" Device code: {began.UserCode}.";
            CopilotStatusText.Text = $"Waiting for GitHub authorization.{codeText}";
            ShowCopilotDeviceCode(began.UserCode);

            var interval = began.Interval > 0 ? began.Interval : 5;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(began.ExpiresIn > 0 ? began.ExpiresIn : 900);
            var advanced = await Easydict.WinUI.Services.Workers.CopilotLoginPoller.WaitForAuthenticationAsync(
                copilot.AdvanceLoginAsync,
                TimeSpan.FromSeconds(interval),
                deadline,
                lifetimeToken,
                result =>
                {
                    CopilotStatusText.Text = "Copilot login Advance checked";
                    if (!string.IsNullOrWhiteSpace(result.VerificationUri))
                    {
                        CopilotStatusText.Text = $"Waiting for GitHub authorization. Advance checked.{codeText}";
                    }
                });

            if (advanced is null)
            {
                await copilot.CancelLoginAsync(CancellationToken.None);
                HideCopilotDeviceCode();
                CopilotStatusText.Text = "Sign-in timed out";
                CopilotStatusText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
                return;
            }

            if (advanced.Models.Length > 0)
            {
                CopilotModelCombo.Items.Clear();
                foreach (var model in advanced.Models)
                    CopilotModelCombo.Items.Add(new ComboBoxItem { Content = model.Id, Tag = model.Id });
                CopilotModelCombo.IsEnabled = true;
                var existing = GetEditableComboValue(CopilotModelCombo, _settings.CopilotModel);
                if (advanced.Models.Any(model => model.Id == existing))
                {
                    SetEditableComboValue(CopilotModelCombo, existing);
                }
                else
                {
                    SetEditableComboValue(CopilotModelCombo, advanced.Models[0].Id);
                }
                ApplyCopilotAuthState(authenticated: true, hasModels: true);
            }
            else
            {
                ApplyCopilotAuthState(authenticated: true, hasModels: false);
            }
            HideCopilotDeviceCode();
            CopilotStatusText.Text = advanced.Models.Length > 0 ? "Signed in" : "Signed in, no models available";
            CopilotStatusText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
            await TryCancelCopilotLoginAsync(copilot);
        }
        catch (Exception ex)
        {
            HideCopilotDeviceCode();
            CopilotStatusText.Text = "Sign-in failed";
            System.Diagnostics.Debug.WriteLine($"[Copilot] login failed: {ex.Message}");
        }
        finally
        {
            _legacyCopilotSignInActive = false;
            ApplyCopilotAuthState(_copilotAuthenticated, _copilotHasModels);
        }
    }

    private async void OnCopilotExpanderExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (_legacyCopilotSignInActive) return;
        var epoch = _copilotAuthEpoch;
        try
        {
            await using var copilot = new Easydict.WinUI.Services.Workers.CopilotWorkerClient(_settings);
            var status = await copilot.LoginAsync(_lifetimeCts.Token);
            // A device-code flow may have started while the probe was in flight; its status is newer.
            if (_legacyCopilotSignInActive || epoch != _copilotAuthEpoch || _copilotOperationCts is not null) return;
            ApplyCopilotAuthState(status.Authenticated, status.Models.Length > 0);
            if (!status.Authenticated)
            {
                SetLegacyCopilotStatus("Not signed in", isSuccess: false);
                return;
            }

            CopilotModelCombo.Items.Clear();
            foreach (var model in status.Models)
            {
                CopilotModelCombo.Items.Add(new ComboBoxItem { Content = model.Id, Tag = model.Id });
            }
            var saved = GetEditableComboValue(CopilotModelCombo, _settings.CopilotModel);
            if (status.Models.Any(model => model.Id == saved))
            {
                SetEditableComboValue(CopilotModelCombo, saved);
            }
            SetLegacyCopilotStatus(
                string.IsNullOrWhiteSpace(status.Login) ? "Signed in" : $"Signed in as {status.Login}",
                isSuccess: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Copilot] auth probe failed: {ex.Message}");
            if (_legacyCopilotSignInActive || epoch != _copilotAuthEpoch || _copilotOperationCts is not null) return;
            SetLegacyCopilotStatus("Couldn't check GitHub sign-in", isSuccess: false);
        }
    }

    private async void OnCopilotSignOutClick(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmCopilotSignOutAsync()) return;

        _copilotAuthEpoch++;
        var source = BeginCopilotOperation();
        ApplyCopilotAuthState(authenticated: true, hasModels: _copilotHasModels, busy: true);
        SetLegacyCopilotStatus("Signing out…", isSuccess: null);
        try
        {
            await using var copilot = new Easydict.WinUI.Services.Workers.CopilotWorkerClient(_settings);
            var result = await copilot.LogoutAsync(source.Token);
            if (!result.Authenticated)
            {
                ApplyCopilotAuthState(authenticated: false, hasModels: false);
                CopilotModelCombo.Items.Clear();
                SetLegacyCopilotStatus("Signed out of GitHub Copilot", isSuccess: true);
            }
            else
            {
                ApplyCopilotAuthState(authenticated: true, hasModels: result.Models.Length > 0);
                SetLegacyCopilotStatus("Couldn't sign out: the account is still authenticated", isSuccess: false);
            }
        }
        catch (OperationCanceledException)
        {
            ApplyCopilotAuthState(_copilotAuthenticated, _copilotHasModels);
        }
        catch (Exception ex)
        {
            ApplyCopilotAuthState(_copilotAuthenticated, _copilotHasModels);
            SetLegacyCopilotStatus($"Sign-out failed: {ex.Message}", isSuccess: false);
        }
        finally
        {
            EndCopilotOperation(source);
        }
    }

    private void SetLegacyCopilotStatus(string text, bool? isSuccess)
    {
        CopilotStatusText.Text = text;
        CopilotStatusText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
            isSuccess switch
            {
                true => "SystemFillColorSuccessBrush",
                false => "SystemFillColorCautionBrush",
                _ => "TextFillColorSecondaryBrush"
            }];
    }

    private void ShowCopilotDeviceCode(string? userCode)
    {
        if (string.IsNullOrWhiteSpace(userCode))
        {
            HideCopilotDeviceCode();
            return;
        }

        CopilotDeviceCodeText.Text = userCode.Trim();
        CopilotDeviceCodePanel.Visibility = Visibility.Visible;
    }

    private void HideCopilotDeviceCode()
    {
        CopilotDeviceCodePanel.Visibility = Visibility.Collapsed;
        CopilotDeviceCodeText.Text = string.Empty;
    }

    private void OnCopyCopilotDeviceCodeClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CopilotDeviceCodeText.Text)) return;
        if (TryCopyToClipboard(CopilotDeviceCodeText.Text))
        {
            CopilotStatusText.Text = "Device code copied to the clipboard.";
            CopilotStatusText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        }
        else
        {
            CopilotStatusText.Text = "Couldn't copy automatically. Select the code and copy it manually.";
            CopilotStatusText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
        }
    }

    private static async Task TryCancelCopilotLoginAsync(Easydict.WinUI.Services.Workers.CopilotWorkerClient copilot)
    {
        try
        {
            await copilot.CancelLoginAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Copilot] login cancel failed: {ex.Message}");
        }
    }

    private async void OnTestCopilot(object sender, RoutedEventArgs e)
    {
        var button = TestCopilotButton;
        button.IsEnabled = false;
        try
        {
            // Test the model currently in the control, not the saved value: clicking Test right after
            // changing the dropdown (before Save) must exercise the new selection. The proxy snapshot is
            // still built from live settings so a configured proxy keeps applying.
            var testModel = GetEditableComboValue(
                CopilotModelCombo,
                _settings.CopilotModel ?? "gpt-6-luna");
            await using var copilot = new Easydict.WinUI.Services.Workers.CopilotWorkerClient(
                testModel,
                WorkerSpawner.BuildCopilotSnapshot(_settings));
            var result = await copilot.TranslateAsync(new TranslationRequest
            {
                Text = "Hello",
                FromLanguage = TranslationLanguage.English,
                ToLanguage = TranslationLanguage.SimplifiedChinese,
            });
            CopilotStatusText.Text = string.IsNullOrWhiteSpace(result.TranslatedText)
                ? "Test returned empty result"
                : "Test passed";
        }
        catch (Exception ex)
        {
            CopilotStatusText.Text = "Test failed";
            System.Diagnostics.Debug.WriteLine($"[Copilot] test failed: {ex.Message}");
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void OnCopilotModelChanged(object sender, SelectionChangedEventArgs e)
    {
        OnSettingChanged(sender, e);
    }

    /// <summary>
    /// Test Gemini configuration.
    /// </summary>
    private async void OnTestGemini(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("gemini", service =>
        {
            if (service is GeminiService gemini)
            {
                var apiKey = GeminiKeyBox.Password;
                var model = GetEditableComboValue(GeminiModelCombo, "gemini-2.5-flash");
                gemini.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey, model);
            }
        }, TestGeminiButton, GeminiStatusText);
    }

    /// <summary>
    /// Test Custom OpenAI configuration.
    /// </summary>
    private async void OnTestCustomOpenAI(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("custom-openai", service =>
        {
            if (service is CustomOpenAIService customOpenai)
            {
                var endpoint = CustomOpenAIEndpointBox.Text?.Trim() ?? "";
                var apiKey = CustomOpenAIKeyBox.Password;
                var model = CustomOpenAIModelBox.Text?.Trim();
                customOpenai.Configure(
                    endpoint,
                    string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
                    string.IsNullOrWhiteSpace(model) ? "gpt-3.5-turbo" : model);
            }
        }, TestCustomOpenAIButton, CustomOpenAIStatusText);
    }

    /// <summary>
    /// Test Ollama configuration.
    /// </summary>
    private async void OnTestOllama(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("ollama", service =>
        {
            if (service is OllamaService ollama)
            {
                var endpoint = OllamaEndpointBox.Text?.Trim();
                var model = GetEditableComboValue(OllamaModelCombo, "llama3.2");
                ollama.Configure(
                    string.IsNullOrWhiteSpace(endpoint) ? "http://localhost:11434/v1/chat/completions" : endpoint,
                    model);
                // Test with the prompt as currently selected, so it can be tried before saving.
                ollama.ConfigurePrompt(
                    Easydict.TranslationService.Models.OllamaPromptStyleParser.Parse(
                        GetTagComboValue(OllamaPromptStyleCombo, "Standard")),
                    OllamaCustomPromptBox.Text);
            }
        }, TestOllamaButton, OllamaStatusText);
    }

    /// <summary>
    /// Test OpenRouter configuration.
    /// </summary>
    private async void OnTestOpenRouter(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("openrouter", service =>
        {
            if (service is OpenRouterService openRouter)
            {
                var apiKey = OpenRouterKeyBox.Password;
                var model = GetEditableComboValue(OpenRouterModelCombo, "openrouter/free");
                openRouter.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey, model: model);
            }
        }, TestOpenRouterButton, OpenRouterStatusText);
    }

    /// <summary>
    /// Test OrcaRouter configuration.
    /// </summary>
    private async void OnTestOrcaRouter(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("orcarouter", service =>
        {
            if (service is OrcaRouterService orcaRouter)
            {
                var apiKey = OrcaRouterKeyBox.Password;
                var model = GetEditableComboValue(OrcaRouterModelCombo, "orcarouter/free");
                orcaRouter.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey, model: model);
            }
        }, TestOrcaRouterButton, OrcaRouterStatusText);
    }

    /// <summary>
    /// Test Doubao configuration.
    /// </summary>
    private async void OnTestDoubao(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("doubao", service =>
        {
            if (service is DoubaoService doubao)
            {
                var apiKey = DoubaoKeyBox.Password;
                var endpoint = DoubaoEndpointBox.Text?.Trim();
                var model = DoubaoModelBox.Text?.Trim();
                doubao.Configure(
                    string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey,
                    string.IsNullOrWhiteSpace(endpoint) ? "https://ark.cn-beijing.volces.com/api/v3/responses" : endpoint,
                    string.IsNullOrWhiteSpace(model) ? "doubao-seed-translation-250915" : model);
            }
        }, TestDoubaoButton, DoubaoStatusText);
    }

    /// <summary>
    /// Test Caiyun configuration.
    /// </summary>
    private async void OnTestCaiyun(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("caiyun", service =>
        {
            if (service is CaiyunService caiyun)
            {
                var apiKey = CaiyunKeyBox.Password;
                caiyun.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey);
            }
        }, TestCaiyunButton, CaiyunStatusText);
    }

    /// <summary>
    /// Test NiuTrans configuration.
    /// </summary>
    private async void OnTestNiuTrans(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("niutrans", service =>
        {
            if (service is NiuTransService niutrans)
            {
                var apiKey = NiuTransKeyBox.Password;
                niutrans.Configure(string.IsNullOrWhiteSpace(apiKey) ? "" : apiKey);
            }
        }, TestNiuTransButton, NiuTransStatusText);
    }

    /// <summary>
    /// Test Volcano Engine configuration.
    /// </summary>
    private async void OnTestVolcano(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("volcano", service =>
        {
            if (service is VolcanoService volcano)
            {
                var accessKeyId = VolcanoAccessKeyIdBox.Password;
                var secretAccessKey = VolcanoSecretAccessKeyBox.Password;
                volcano.Configure(
                    string.IsNullOrWhiteSpace(accessKeyId) ? "" : accessKeyId,
                    string.IsNullOrWhiteSpace(secretAccessKey) ? "" : secretAccessKey);
            }
        }, TestVolcanoButton, VolcanoStatusText);
    }

    private async void OnClaudeCodeExpanding(Expander sender, ExpanderExpandingEventArgs e)
    {
        if (_hasRefreshedClaudeCodeModels) return;

        _hasRefreshedClaudeCodeModels = true;
        await RefreshClaudeCodeModelsAsync();
    }

    private async void OnRefreshClaudeCodeModels(object sender, RoutedEventArgs e)
    {
        await RefreshClaudeCodeModelsAsync();
    }

    private Task RefreshClaudeCodeModelsAsync()
    {
        return RefreshAgentCliModelsAsync(
            ClaudeCodeModelCombo,
            RefreshClaudeCodeModelsButton,
            ClaudeCodeService.DefaultModel,
            async () =>
            {
                using var httpClient = new HttpClient();
                var service = new ClaudeCodeService(httpClient);
                service.Configure(
                    enabled: true,
                    GetEditableComboValue(ClaudeCodeModelCombo, ClaudeCodeService.DefaultModel),
                    ClaudeCodeExecutablePathBox.Text?.Trim());
                return await service.DiscoverModelsAsync();
            });
    }

    private async void OnCodexExpanding(Expander sender, ExpanderExpandingEventArgs e)
    {
        if (_hasRefreshedCodexModels) return;

        _hasRefreshedCodexModels = true;
        await RefreshCodexModelsAsync();
    }

    private async void OnRefreshCodexModels(object sender, RoutedEventArgs e)
    {
        await RefreshCodexModelsAsync();
    }

    private Task RefreshCodexModelsAsync()
    {
        return RefreshAgentCliModelsAsync(
            CodexModelCombo,
            RefreshCodexModelsButton,
            CodexCliService.DefaultModel,
            async () =>
            {
                using var httpClient = new HttpClient();
                var service = new CodexCliService(httpClient);
                return await service.DiscoverModelsAsync();
            });
    }

    private async void OnBrowseClaudeCodeExecutable(object sender, RoutedEventArgs e)
    {
        try
        {
            var mainWindow = App.MainWindow;
            if (mainWindow is null) return;

            var path = await Services.Storage.PickerFactory.PickSingleFileAsync(
                mainWindow,
                Services.Storage.PickerFactory.SettingsIdentifiers.ClaudeCodeExecutable,
                [".exe", ".cmd", ".bat", ".com"]);
            if (!string.IsNullOrWhiteSpace(path))
            {
                ClaudeCodeExecutablePathBox.Text = path;
            }
        }
        catch (Exception ex)
        {
            await ShowAgentCliErrorAsync(ex);
        }
    }

    private async void OnDeepSeekExpanding(Expander sender, ExpanderExpandingEventArgs e)
    {
        if (_hasRefreshedDeepSeekModels) return;

        _hasRefreshedDeepSeekModels = true;
        await RefreshCatalogModelsAsync(
            "deepseek",
            DeepSeekModelCombo,
            RefreshDeepSeekModelsButton,
            "deepseek-chat",
            forceRefresh: false,
            showErrorDialog: false,
            FetchDeepSeekModelsAsync);
    }

    private async void OnRefreshDeepSeekModels(object sender, RoutedEventArgs e)
    {
        await RefreshCatalogModelsAsync(
            "deepseek",
            DeepSeekModelCombo,
            RefreshDeepSeekModelsButton,
            "deepseek-chat",
            forceRefresh: true,
            showErrorDialog: true,
            FetchDeepSeekModelsAsync);
    }

    private async Task<IReadOnlyList<ModelCatalogEntry>> FetchDeepSeekModelsAsync()
    {
        using var handle = TranslationManagerService.Instance.AcquireHandle();
        var service = new DeepSeekService(handle.Manager.SharedHttpClient);
        service.Configure(DeepSeekKeyBox.Password);
        return await service.FetchModelsAsync();
    }

    private async void OnZhipuExpanding(Expander sender, ExpanderExpandingEventArgs e)
    {
        if (_hasRefreshedZhipuModels) return;

        _hasRefreshedZhipuModels = true;
        await RefreshCatalogModelsAsync(
            "zhipu",
            ZhipuModelCombo,
            RefreshZhipuModelsButton,
            "glm-4.5-flash",
            forceRefresh: false,
            showErrorDialog: false,
            FetchZhipuModelsAsync);
    }

    private async void OnRefreshZhipuModels(object sender, RoutedEventArgs e)
    {
        await RefreshCatalogModelsAsync(
            "zhipu",
            ZhipuModelCombo,
            RefreshZhipuModelsButton,
            "glm-4.5-flash",
            forceRefresh: true,
            showErrorDialog: true,
            FetchZhipuModelsAsync);
    }

    private async Task<IReadOnlyList<ModelCatalogEntry>> FetchZhipuModelsAsync()
    {
        using var handle = TranslationManagerService.Instance.AcquireHandle();
        var service = new ZhipuService(handle.Manager.SharedHttpClient);
        service.Configure(ZhipuKeyBox.Password);
        return await service.FetchModelsAsync();
    }

    private async void OnKimiExpanding(Expander sender, ExpanderExpandingEventArgs e)
    {
        if (_hasRefreshedKimiModels) return;

        _hasRefreshedKimiModels = true;
        await RefreshCatalogModelsAsync(
            "kimi",
            KimiModelCombo,
            RefreshKimiModelsButton,
            "kimi-k2-turbo-preview",
            forceRefresh: false,
            showErrorDialog: false,
            FetchKimiModelsAsync);
    }

    private async void OnRefreshKimiModels(object sender, RoutedEventArgs e)
    {
        await RefreshCatalogModelsAsync(
            "kimi",
            KimiModelCombo,
            RefreshKimiModelsButton,
            "kimi-k2-turbo-preview",
            forceRefresh: true,
            showErrorDialog: true,
            FetchKimiModelsAsync);
    }

    private async Task<IReadOnlyList<ModelCatalogEntry>> FetchKimiModelsAsync()
    {
        using var handle = TranslationManagerService.Instance.AcquireHandle();
        var service = new KimiService(handle.Manager.SharedHttpClient);
        service.Configure(KimiKeyBox.Password);
        return await service.FetchModelsAsync();
    }

    private async void OnOpenRouterExpanding(Expander sender, ExpanderExpandingEventArgs e)
    {
        if (_hasRefreshedOpenRouterModels) return;

        _hasRefreshedOpenRouterModels = true;
        await RefreshCatalogModelsAsync(
            "openrouter",
            OpenRouterModelCombo,
            RefreshOpenRouterModelsButton,
            "openrouter/free",
            forceRefresh: false,
            showErrorDialog: false,
            FetchOpenRouterModelsAsync);
    }

    private async void OnRefreshOpenRouterModels(object sender, RoutedEventArgs e)
    {
        await RefreshCatalogModelsAsync(
            "openrouter",
            OpenRouterModelCombo,
            RefreshOpenRouterModelsButton,
            "openrouter/free",
            forceRefresh: true,
            showErrorDialog: true,
            FetchOpenRouterModelsAsync);
    }

    private static async Task<IReadOnlyList<ModelCatalogEntry>> FetchOpenRouterModelsAsync()
    {
        using var handle = TranslationManagerService.Instance.AcquireHandle();
        var service = new OpenRouterService(handle.Manager.SharedHttpClient);
        return await service.FetchModelsAsync();
    }

    private async void OnOrcaRouterExpanding(Expander sender, ExpanderExpandingEventArgs e)
    {
        if (_hasRefreshedOrcaRouterModels) return;

        _hasRefreshedOrcaRouterModels = true;
        await RefreshCatalogModelsAsync(
            "orcarouter",
            OrcaRouterModelCombo,
            RefreshOrcaRouterModelsButton,
            "orcarouter/free",
            forceRefresh: false,
            showErrorDialog: false,
            FetchOrcaRouterModelsAsync);
    }

    private async void OnRefreshOrcaRouterModels(object sender, RoutedEventArgs e)
    {
        await RefreshCatalogModelsAsync(
            "orcarouter",
            OrcaRouterModelCombo,
            RefreshOrcaRouterModelsButton,
            "orcarouter/free",
            forceRefresh: true,
            showErrorDialog: true,
            FetchOrcaRouterModelsAsync);
    }

    private async Task<IReadOnlyList<ModelCatalogEntry>> FetchOrcaRouterModelsAsync()
    {
        using var handle = TranslationManagerService.Instance.AcquireHandle();
        var service = new OrcaRouterService(handle.Manager.SharedHttpClient);
        service.Configure(OrcaRouterKeyBox.Password);
        return await service.FetchModelsAsync();
    }

    /// <summary>
    /// Populates an OpenAI-compatible service's model dropdown from the on-disk catalog cache,
    /// refetching from the network when the cache is missing/stale (or when
    /// <paramref name="forceRefresh"/> is set, e.g. from an explicit Refresh button click).
    /// A failed lazy (non-forced) fetch falls back to a stale cache, then to the dropdown's
    /// existing seed items, and stays silent — opening Settings offline must never pop an error
    /// dialog. A failed forced refresh shows the same "test failed" dialog used elsewhere on
    /// this page when <paramref name="showErrorDialog"/> is set.
    /// </summary>
    private async Task RefreshCatalogModelsAsync(
        string serviceId,
        ComboBox combo,
        Button refreshButton,
        string defaultModel,
        bool forceRefresh,
        bool showErrorDialog,
        Func<Task<IReadOnlyList<ModelCatalogEntry>>> fetchAsync)
    {
        var selectedModel = GetEditableComboValue(combo, defaultModel);

        if (!forceRefresh)
        {
            var fresh = await _modelCatalogCache.TryGetFreshAsync(serviceId);
            if (fresh is { Count: > 0 })
            {
                ReplaceEditableComboOptions(combo, fresh, selectedModel);
                return;
            }
        }

        refreshButton.IsEnabled = false;
        try
        {
            var models = await fetchAsync();
            if (models.Count > 0)
            {
                ReplaceEditableComboOptions(combo, models, selectedModel);
                await _modelCatalogCache.SaveAsync(serviceId, models);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Settings] Failed to refresh {serviceId} models: {ex.Message}");

            var stale = await _modelCatalogCache.TryGetAnyAsync(serviceId);
            if (stale is { Count: > 0 })
            {
                ReplaceEditableComboOptions(combo, stale, selectedModel);
            }

            if (showErrorDialog)
            {
                await ShowAgentCliErrorAsync(ex);
            }
        }
        finally
        {
            if (!_isUnloaded)
            {
                refreshButton.IsEnabled = true;
            }
        }
    }

    private async Task RefreshAgentCliModelsAsync(
        ComboBox combo,
        Button refreshButton,
        string defaultModel,
        Func<Task<IReadOnlyList<string>>> discoverAsync)
    {
        var selectedModel = GetEditableComboValue(combo, defaultModel);
        refreshButton.IsEnabled = false;
        try
        {
            var models = await discoverAsync();
            ReplaceEditableComboOptions(combo, models, selectedModel);
        }
        catch (Exception ex)
        {
            await ShowAgentCliErrorAsync(ex);
        }
        finally
        {
            if (!_isUnloaded)
            {
                refreshButton.IsEnabled = true;
            }
        }
    }

    private async Task ShowAgentCliErrorAsync(Exception exception)
    {
        if (_isUnloaded) return;

        var loc = LocalizationService.Instance;
        var errorText = GetAgentCliErrorText(
            exception,
            Controls.ServiceResultStatusTextProvider.GetErrorText);
        await ShowTestFailureAsync(string.Format(loc.GetString("TestFailedMessage"), errorText));
    }

    internal static string GetAgentCliErrorText(
        Exception exception,
        Func<TranslationException, string> getTranslationErrorText)
    {
        return exception is TranslationException translationError
            ? getTranslationErrorText(translationError)
            : exception.Message;
    }

    /// <summary>
    /// Test Claude Code CLI configuration. The probe instance is force-enabled
    /// so the test exercises the CLI regardless of the toggle state.
    /// </summary>
    private async void OnTestClaudeCode(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("claude-code", service =>
        {
            if (service is ClaudeCodeService claudeCode)
            {
                claudeCode.Configure(
                    enabled: true,
                    GetEditableComboValue(ClaudeCodeModelCombo, ClaudeCodeService.DefaultModel),
                    ClaudeCodeExecutablePathBox.Text?.Trim());
            }
        }, TestClaudeCodeButton, ClaudeCodeStatusText);
    }

    /// <summary>
    /// Test Codex CLI configuration. The probe instance is force-enabled
    /// so the test exercises the CLI regardless of the toggle state.
    /// </summary>
    private async void OnTestCodex(object sender, RoutedEventArgs e)
    {
        await TestServiceAsync("codex", service =>
        {
            if (service is CodexCliService codex)
            {
                codex.Configure(
                    enabled: true,
                    GetEditableComboValue(CodexModelCombo, CodexCliService.DefaultModel),
                    GetTagComboValue(
                        CodexReasoningEffortCombo,
                        CodexCliService.DefaultReasoningEffort));
            }
        }, TestCodexButton, CodexStatusText);
    }

    /// <summary>
    /// Risk acknowledgment shown when enabling an agent CLI service (Claude
    /// Code / Codex), mirroring the upstream macOS gate: translation queries
    /// consume the user's subscription quota and require a signed-in CLI.
    /// Reverts the toggle if the user cancels.
    /// </summary>
    private async void OnAgentCliEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _suppressAgentCliToggleDialog) return;
        if (sender is not ToggleSwitch toggle || !toggle.IsOn) return;

        // Only prompt when moving from persisted-off to on.
        var alreadyEnabled = ReferenceEquals(toggle, ClaudeCodeEnabledToggle)
            ? _settings.ClaudeCodeEnabled
            : _settings.CodexEnabled;
        if (alreadyEnabled) return;

        if (!await ConfirmAgentCliRiskAsync())
        {
            // Reverting IsOn re-fires Toggled; the suppress flag skips the
            // dialog while OnSettingChanged still recomputes the dirty state.
            _suppressAgentCliToggleDialog = true;
            try
            {
                toggle.IsOn = false;
            }
            finally
            {
                _suppressAgentCliToggleDialog = false;
            }
        }
    }

    private async Task<bool> ConfirmAgentCliRiskAsync()
    {
        var loc = LocalizationService.Instance;
        var dialog = new ContentDialog
        {
            Title = loc.GetString("AgentCliRiskTitle"),
            Content = loc.GetString("AgentCliRiskMessage"),
            PrimaryButtonText = loc.GetString("AgentCliRiskConfirm"),
            CloseButtonText = loc.GetString("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    #region Layout Detection

    private void OnLayoutDetectionModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading) return;
        OnSettingChanged(sender, e);
        UpdateLayoutDetectionUI();
        UpdateOnnxModelStatus();
    }

    private void UpdateLayoutDetectionUI()
    {
        var mode = GetSelectedTag(LayoutDetectionModeCombo) ?? "Auto";

        // Show/hide ONNX model panel for Auto and OnnxLocal modes
        var showOnnx = mode is "Auto" or "OnnxLocal";
        OnnxModelPanel.Visibility = showOnnx ? Visibility.Visible : Visibility.Collapsed;

        // Show/hide Vision LLM panel for VisionLLM mode
        VisionLLMPanel.Visibility = mode == "VisionLLM" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateOnnxModelStatus()
    {
#if DEBUG
        MemoryDiagnostics.LogSnapshot("SettingsPage.UpdateOnnxModelStatus begin");
#endif
        using var downloadService = new LayoutModelDownloadService();
        var loc = LocalizationService.Instance;

        if (downloadService.IsReady)
        {
            OnnxModelStatusText.Text = loc.GetString("LayoutDetection_Downloaded");
            OnnxModelStatusIcon.Visibility = Visibility.Visible;
            DownloadOnnxModelButton.Visibility = Visibility.Collapsed;
            DeleteOnnxModelButton.Visibility = Visibility.Visible;
            _settings.OnnxModelDownloaded = true;
        }
        else
        {
            OnnxModelStatusText.Text = loc.GetString("LayoutDetection_NotDownloaded");
            OnnxModelStatusIcon.Visibility = Visibility.Collapsed;
            DownloadOnnxModelButton.Visibility = Visibility.Visible;
            DeleteOnnxModelButton.Visibility = Visibility.Collapsed;
            _settings.OnnxModelDownloaded = false;
        }

#if DEBUG
        MemoryDiagnostics.LogSnapshot("SettingsPage.UpdateOnnxModelStatus complete");
        LogObjectState("UpdateOnnxModelStatus complete");
#endif
    }

    private async void OnDownloadOnnxModelClick(object sender, RoutedEventArgs e)
    {
        DownloadOnnxModelButton.IsEnabled = false;
        OnnxDownloadProgress.Visibility = Visibility.Visible;
        OnnxDownloadProgressText.Visibility = Visibility.Visible;

        try
        {
            using var downloadService = new LayoutModelDownloadService();
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (p.Percentage >= 0)
                    {
                        OnnxDownloadProgress.IsIndeterminate = false;
                        OnnxDownloadProgress.Value = p.Percentage;
                    }
                    else
                    {
                        OnnxDownloadProgress.IsIndeterminate = true;
                    }

                    var stageName = p.Stage == "runtime" ? "ONNX Runtime" : "Model";
                    var mb = p.BytesDownloaded / (1024.0 * 1024.0);
                    var totalMb = p.TotalBytes > 0 ? p.TotalBytes / (1024.0 * 1024.0) : 0;
                    OnnxDownloadProgressText.Text = totalMb > 0
                        ? $"{stageName}: {mb:F1} / {totalMb:F1} MB"
                        : $"{stageName}: {mb:F1} MB";
                });
            });

            await downloadService.EnsureAvailableAsync(progress);

            _settings.OnnxModelDownloaded = true;
            _settings.Save();
            UpdateOnnxModelStatus();
        }
        catch (Exception ex)
        {
            var loc = LocalizationService.Instance;
            var dialog = new ContentDialog
            {
                Title = loc.GetString("LayoutDetection_DownloadFailed"),
                Content = ex.Message,
                CloseButtonText = loc.GetString("OK"),
                XamlRoot = this.XamlRoot
            };
            await ShowDialogAsync(dialog);
        }
        finally
        {
            DownloadOnnxModelButton.IsEnabled = true;
            OnnxDownloadProgress.Visibility = Visibility.Collapsed;
            OnnxDownloadProgressText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnDeleteOnnxModelClick(object sender, RoutedEventArgs e)
    {
        using var downloadService = new LayoutModelDownloadService();
        downloadService.DeleteAll();
        _settings.OnnxModelDownloaded = false;
        _settings.Save();
        UpdateOnnxModelStatus();
    }

    #endregion

    #region Formula Detection

    private void OnFormulaPatternChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading) return;
        OnSettingChanged(sender, new RoutedEventArgs());
    }

    #endregion

    #region Translation Cache

    private void OnTranslationCacheToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading) return;
        OnSettingChanged(sender, new RoutedEventArgs());
    }

    private async void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        ClearCacheButton.IsEnabled = false;
        try
        {
            using var cacheService = new TranslationCacheService();
            await cacheService.ClearAsync();
            TranslationManagerService.Instance.ClearTranslationCache();
            CacheStatusText.Text = "Cache cleared.";
        }
        catch (Exception ex)
        {
            CacheStatusText.Text = $"Error: {ex.Message}";
        }
        finally
        {
            ClearCacheButton.IsEnabled = true;
        }
    }

    private static async Task UpdateCacheStatusAsync(
        WeakReference<SettingsPage> pageReference,
        Microsoft.UI.Dispatching.DispatcherQueue dispatcherQueue,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || !TryGetLivePage(pageReference, out var page))
        {
            return;
        }

#if DEBUG
        page.UpdateDeferredIoState("cache-running");
        MemoryDiagnostics.LogSnapshot("SettingsPage.UpdateCacheStatusAsync begin");
#endif
        try
        {
            // Microsoft.Data.Sqlite's async API completes synchronously, so opening the
            // database (native init, schema check) and COUNT(*) would otherwise run on
            // the UI thread right after Settings appears.
            var count = await Task.Run(() => GetCacheEntryCountAsync(), cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
#if DEBUG
                if (pageReference.TryGetTarget(out var canceledPage))
                {
                    canceledPage.UpdateDeferredIoState("cache-canceled");
                }
#endif
                return;
            }

            dispatcherQueue.TryEnqueue(() =>
            {
                if (cancellationToken.IsCancellationRequested || !TryGetLivePage(pageReference, out var activePage))
                {
#if DEBUG
                    if (pageReference.TryGetTarget(out var canceledPage))
                    {
                        canceledPage.UpdateDeferredIoState("cache-canceled");
                    }
#endif
                    return;
                }

                if (activePage.CacheStatusText is not null)
                {
                    activePage.CacheStatusText.Text = $"{count} cached entries";
                }

#if DEBUG
                activePage.UpdateDeferredIoState("cache-complete");
                MemoryDiagnostics.LogSnapshot("SettingsPage.UpdateCacheStatusAsync complete");
                activePage.LogObjectState("UpdateCacheStatusAsync complete");
#endif
            });
        }
        catch (OperationCanceledException)
        {
#if DEBUG
            if (pageReference.TryGetTarget(out var canceledPage))
            {
                canceledPage.UpdateDeferredIoState("cache-canceled");
            }
#endif
            // Ignore when teardown has canceled background work.
        }
        catch
        {
#if DEBUG
            if (pageReference.TryGetTarget(out var faultedPage))
            {
                faultedPage.UpdateDeferredIoState("cache-faulted");
            }
#endif
            // Ignore if cache DB doesn't exist yet
        }
    }

    #endregion

    #region Custom Prompt

    private void OnCustomPromptChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading) return;
        OnSettingChanged(sender, new RoutedEventArgs());
    }

    #endregion

    #region CJK Font

    private async void OnCjkFontDownloadClick(object sender, RoutedEventArgs e)
    {
        CjkFontDownloadButton.IsEnabled = false;
        CjkFontProgressBar.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        CjkFontProgressBar.Value = 0;
        CjkFontStatusText.Text = "Downloading...";

        try
        {
            using var fontService = new FontDownloadService();
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    CjkFontProgressBar.Value = p.Percentage;
                    CjkFontStatusText.Text = $"Downloading {p.Stage}... {p.Percentage:F0}%";
                });
            });

            // Download fonts for all CJK languages
            var languages = new[]
            {
                Easydict.TranslationService.Models.Language.SimplifiedChinese,
                Easydict.TranslationService.Models.Language.TraditionalChinese,
                Easydict.TranslationService.Models.Language.Japanese,
                Easydict.TranslationService.Models.Language.Korean,
            };

            foreach (var lang in languages)
            {
                await fontService.EnsureFontAsync(lang, progress);
            }

            CjkFontStatusText.Text = $"CJK fonts downloaded ({fontService.GetTotalFontSizeBytes() / 1024 / 1024}MB).";
        }
        catch (Exception ex)
        {
            CjkFontStatusText.Text = $"Download failed: {ex.Message}";
        }
        finally
        {
            CjkFontDownloadButton.IsEnabled = true;
            CjkFontProgressBar.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        }
    }

    private void OnCjkFontDeleteClick(object sender, RoutedEventArgs e)
    {
        using var fontService = new FontDownloadService();
        fontService.DeleteAllFonts();
        CjkFontStatusText.Text = "CJK fonts deleted.";
    }

    #endregion

    private async Task ShowTestFailureAsync(string message)
    {
        var loc = LocalizationService.Instance;
        var copyStatus = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
        content.Children.Add(copyStatus);

        var dialog = new ContentDialog
        {
            Title = loc.GetString("TestFailedTitle"),
            Content = content,
            PrimaryButtonText = loc.GetString("Copy"),
            CloseButtonText = loc.GetString("OK"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            try
            {
                ClipboardService.SetText(message);
                dialog.PrimaryButtonText = loc.GetString("FluentCopied");
                copyStatus.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SettingsPage] Failed to copy test error: {ex.Message}");
                dialog.PrimaryButtonText = loc.GetString("Copy");
                copyStatus.Text = loc.GetString("FluentCopyFailed");
                copyStatus.Visibility = Visibility.Visible;
            }
        };
        await ShowDialogAsync(dialog);
    }

    /// <summary>
    /// Shows a ContentDialog, hiding any currently-open dialog first.
    /// WinUI 3 allows only one ContentDialog open at a time per XamlRoot.
    /// </summary>
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_isUnloaded || _lifetimeCts.IsCancellationRequested)
        {
            return ContentDialogResult.None;
        }

        try { _currentDialog?.Hide(); } catch (COMException) { }
        PrepareDialogForDisplay(dialog);
        _currentDialog = dialog;

        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            if (_currentDialog == dialog)
            {
                _currentDialog = null;
            }
        }
    }

    private void PrepareDialogForDisplay(ContentDialog dialog)
    {
        dialog.XamlRoot ??= XamlRoot;
        dialog.RequestedTheme = ResolveDialogRequestedTheme();
    }

    private ElementTheme ResolveDialogRequestedTheme()
    {
        if (ThemeResourceService.IsHighContrastActive() && !MinimalThemeService.IsActive)
        {
            return ElementTheme.Default;
        }

        return ActualTheme switch
        {
            ElementTheme.Dark => ElementTheme.Dark,
            ElementTheme.Light => ElementTheme.Light,
            _ => MinimalThemeService.ToElementTheme(_settings.AppTheme)
        };
    }

    #endregion

    #region Available Languages Checkbox

    /// <summary>
    /// Build the language checkbox items from AllLanguages, sorted by group
    /// with the user's FirstLanguage group shown first.
    /// </summary>
    private void PopulateLanguageCheckboxGrid()
    {
        UnregisterLanguageCheckboxHandlers();

#if DEBUG
        MemoryDiagnostics.LogSnapshot("SettingsPage.PopulateLanguageCheckboxGrid begin");
#endif

        var loc = LocalizationService.Instance;
        var selectedSet = new HashSet<string>(_settings.SelectedLanguages, StringComparer.OrdinalIgnoreCase);

        // Determine which group the user's FirstLanguage belongs to
        var firstLangGroup = LanguageComboHelper.AllLanguages
            .FirstOrDefault(e => string.Equals(e.Tag, _settings.FirstLanguage, StringComparison.OrdinalIgnoreCase))
            .GroupOrder;

        _languageItems = LanguageComboHelper.AllLanguages
            .OrderBy(e => e.GroupOrder == firstLangGroup ? 0 : 1) // User's group first
            .ThenBy(e => e.GroupOrder) // Then by group order
            .Select(entry =>
            {
                var emoji = entry.Language.GetFlagEmoji();
                var name = loc.GetString(entry.LocalizationKey);
                var isEnglish = entry.Tag == "en";

                var item = new LanguageCheckboxItem
                {
                    Language = entry.Language,
                    Tag = entry.Tag,
                    DisplayText = $"{emoji} {name}",
                    IsEnabled = !isEnglish, // English is always selected and disabled
                    IsSelected = isEnglish || selectedSet.Contains(entry.Tag)
                };

                item.PropertyChanged += OnLanguageCheckboxChanged;
                return item;
            })
            .ToList();

        // Set up the ItemTemplate programmatically since LanguageCheckboxItem is a private inner class
        LanguageCheckboxGrid.ItemTemplate = CreateLanguageCheckboxTemplate();
        LanguageCheckboxGrid.ItemsSource = _languageItems;

#if DEBUG
        MemoryDiagnostics.LogSnapshot("SettingsPage.PopulateLanguageCheckboxGrid end");
#endif
    }

    private void UnregisterLanguageCheckboxHandlers()
    {
        foreach (var item in _languageItems)
        {
            item.PropertyChanged -= OnLanguageCheckboxChanged;
        }
    }

    /// <summary>
    /// Creates a DataTemplate for language checkbox items using XamlReader.
    /// Uses Binding (not x:Bind) since the model type is private.
    /// Cached to avoid repeated XamlReader.Load() calls.
    /// </summary>
    private static Microsoft.UI.Xaml.DataTemplate? _cachedLanguageCheckboxTemplate;
    private static Microsoft.UI.Xaml.DataTemplate CreateLanguageCheckboxTemplate()
    {
        if (_cachedLanguageCheckboxTemplate != null)
            return _cachedLanguageCheckboxTemplate;

        var xaml = """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <CheckBox Content="{Binding DisplayText}"
                          IsChecked="{Binding IsSelected, Mode=TwoWay}"
                          IsEnabled="{Binding IsEnabled}"
                          MinWidth="160" Padding="4,0" />
            </DataTemplate>
            """;
        _cachedLanguageCheckboxTemplate = (Microsoft.UI.Xaml.DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(xaml);
        return _cachedLanguageCheckboxTemplate;
    }

    /// <summary>
    /// Handle checkbox changes in the Available Languages grid.
    /// Validates minimum selection and updates dependent combos.
    /// </summary>
    private void OnLanguageCheckboxChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isLoading || e.PropertyName != nameof(LanguageCheckboxItem.IsSelected)) return;
        if (sender is not LanguageCheckboxItem changedItem) return;

        // Count currently selected languages
        var selectedCount = _languageItems.Count(item => item.IsSelected);

        // Enforce minimum of 2 selected languages
        if (selectedCount < 2 && !changedItem.IsSelected)
        {
            // Revert the uncheck
            _isLoading = true;
            changedItem.IsSelected = true;
            _isLoading = false;
            return;
        }

        // Build new selected languages list
        var newSelectedLanguages = _languageItems
            .Where(item => item.IsSelected)
            .Select(item => item.Tag)
            .ToList();

        // Check if First/Second language was unchecked — reset if so
        var firstLang = GetSelectedTag(FirstLanguageCombo) ?? _settings.FirstLanguage;
        var secondLang = GetSelectedTag(SecondLanguageCombo) ?? _settings.SecondLanguage;

        if (!newSelectedLanguages.Contains(firstLang, StringComparer.OrdinalIgnoreCase))
        {
            // Reset First Language to the first available selected language (prefer "zh")
            firstLang = newSelectedLanguages.Contains("zh") ? "zh" : newSelectedLanguages[0];
        }

        if (!newSelectedLanguages.Contains(secondLang, StringComparer.OrdinalIgnoreCase))
        {
            // Reset Second Language to a still-selected language that differs from First
            secondLang = newSelectedLanguages.FirstOrDefault(t =>
                !string.Equals(t, firstLang, StringComparison.OrdinalIgnoreCase)) ?? newSelectedLanguages[0];
        }

        // Update settings temporarily for combo helpers to pick up
        _settings.SelectedLanguages = newSelectedLanguages;

        // Always rebuild First/Second Language combos since available languages changed
        _isLoading = true;
        try
        {
            var loc = LocalizationService.Instance;
            PopulateSettingsLanguageCombo(FirstLanguageCombo, loc);
            PopulateSettingsLanguageCombo(SecondLanguageCombo, loc);
            SelectComboByTag(FirstLanguageCombo, firstLang);
            SelectComboByTag(SecondLanguageCombo, secondLang);
        }
        finally
        {
            _isLoading = false;
        }

        OnSettingChanged(null!, null!);
    }

    /// <summary>
    /// Populate a settings First/Second language combo with active languages (flag emoji + name).
    /// Unlike the window combos, these don't have Auto Detect.
    /// </summary>
    private static void PopulateSettingsLanguageCombo(ComboBox combo, LocalizationService loc)
    {
        combo.Items.Clear();
        foreach (var entry in LanguageComboHelper.SelectableLanguages)
        {
            var emoji = entry.Language.GetFlagEmoji();
            var name = loc.GetString(entry.LocalizationKey);
            combo.Items.Add(new ComboBoxItem
            {
                Content = $"{emoji} {name}",
                Tag = entry.Tag
            });
        }
    }

    /// <summary>
    /// Model class for language checkbox items in the Available Languages grid.
    /// </summary>
    private sealed class LanguageCheckboxItem : INotifyPropertyChanged
    {
        public TranslationLanguage Language { get; init; }
        public string Tag { get; init; } = string.Empty;
        public string DisplayText { get; init; } = string.Empty;
        public bool IsEnabled { get; init; } = true;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    #region TTS Voice Selection
    private async Task LoadTtsVoicesAsync()
    {
        IReadOnlyList<TextToSpeechService.TtsVoiceEntry> voices;
        var enumerationSucceeded = true;
        try
        {
            voices = await Task.Run(() => TextToSpeechService.Instance.GetAllVoices());
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Failed to enumerate TTS voices: {ex}");
            voices = Array.Empty<TextToSpeechService.TtsVoiceEntry>();
            enumerationSucceeded = false;
        }

        if (_isUnloaded || _isTornDown)
        {
            return;
        }

        PopulateTtsVoiceCombo(voices, enumerationSucceeded);
    }


    private void PopulateTtsVoiceCombo(
        IReadOnlyList<TextToSpeechService.TtsVoiceEntry> voices,
        bool enumerationSucceeded)
    {
        var wasSuppressed = _suppressTtsVoiceSelectionChanged;
        _suppressTtsVoiceSelectionChanged = true;
        try
        {
        TtsVoiceCombo.Items.Clear();

        var loc = LocalizationService.Instance;
        var autoItem = new ComboBoxItem
        {
            Content = loc.GetString("TtsVoiceAuto"),
            Tag = string.Empty
        };
        TtsVoiceCombo.Items.Add(autoItem);

        var sortedVoices = voices.OrderByDescending(v => v.IsNeural)
                                 .ThenBy(v => v.DisplayName)
                                 .ToList();

        foreach (var voice in sortedVoices)
        {
            var suffix = voice.IsSapi5 ? " [SAPI]" : "";
            var item = new ComboBoxItem
            {
                Content = $"{voice.DisplayName} - {voice.Language}{suffix}",
                Tag = voice.Id
            };
            TtsVoiceCombo.Items.Add(item);
        }

        var selectedVoiceId = _pendingTtsVoiceId;
        if (string.IsNullOrEmpty(selectedVoiceId))
        {
            TtsVoiceCombo.SelectedIndex = 0;
        }
        else
        {
            var selectedItem = TtsVoiceCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => (string?)i.Tag == selectedVoiceId);
            
            if (selectedItem != null)
            {
                TtsVoiceCombo.SelectedItem = selectedItem;
            }
            else
            {
                TtsVoiceCombo.SelectedIndex = 0;
                if (enumerationSucceeded)
                {
                    _pendingTtsVoiceId = string.Empty;
                    OnSettingChanged(TtsVoiceCombo, EventArgs.Empty);
                }
            }
        }
        }
        finally
        {
            _suppressTtsVoiceSelectionChanged = wasSuppressed;
        }
    }

    private void OnTtsVoiceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTtsVoiceSelectionChanged)
        {
            return;
        }

        if (TtsVoiceCombo.SelectedItem is ComboBoxItem item && item.Tag is string voiceId)
        {
            _pendingTtsVoiceId = voiceId;
            OnSettingChanged(sender, e);
        }
    }

    private async void OnTtsVoicePreviewClicked(object sender, RoutedEventArgs e)
    {
        if (_isUnloaded || _isTornDown)
        {
            return;
        }

        var tts = TextToSpeechService.Instance;
        if (TtsVoicePreviewIcon.Glyph == "\uE71A")
        {
            tts.Stop();
            return;
        }

        var lifetimeToken = _lifetimeCts.Token;
        TtsVoicePreviewIcon.Glyph = "\uE71A";
        try
        {
            await tts.SpeakPreviewAsync(
                TtsVoicePreviewText,
                TranslationLanguage.English,
                _pendingTtsVoiceId,
                TtsSpeedSlider.Value,
                lifetimeToken);
        }
        finally
        {
            if (!_isUnloaded && !_isTornDown)
            {
                TtsVoicePreviewIcon.Glyph = "\uE768";
            }
        }
    }

    private async void OnTtsVoiceRefreshClicked(object sender, RoutedEventArgs e)
    {
        if (!TtsVoiceRefreshButton.IsEnabled) return;

        TtsVoiceRefreshButton.IsEnabled = false;
        TtsVoiceCombo.IsEnabled = false;
        TtsVoiceRefreshProgress.Visibility = Visibility.Visible;

        try
        {
            var voices = await Task.Run(() => TextToSpeechService.Instance.RefreshVoices());
            if (_isUnloaded || _isTornDown)
            {
                return;
            }

            PopulateTtsVoiceCombo(voices, enumerationSucceeded: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Failed to refresh TTS voices: {ex}");
        }
        finally
        {
            if (!_isUnloaded && !_isTornDown)
            {
                TtsVoiceRefreshButton.IsEnabled = true;
                TtsVoiceCombo.IsEnabled = true;
                TtsVoiceRefreshProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    #endregion

    #endregion
}

/// <summary>
/// Converts a boolean value to Visibility.
/// True = Visible, False = Collapsed.
/// </summary>
public class BoolToVisibilityConverter : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is bool boolValue)
        {
            return boolValue ? Visibility.Visible : Visibility.Collapsed;
        }
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        if (value is Visibility visibility)
        {
            return visibility == Visibility.Visible;
        }
        return false;
    }
}

/// <summary>
/// Converts a boolean value to opacity.
/// True = 1.0 (fully opaque), False = 0.4 (grayed out).
/// </summary>
public class BoolToOpacityConverter : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is bool boolValue)
        {
            return boolValue ? 1.0 : 0.4;
        }
        return 1.0;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
    {
        if (value is double opacity)
        {
            return opacity > 0.5;
        }
        return true;
    }
}

/// <summary>
/// Converts a boolean (IsAvailable) to margin for compact layout.
/// True = normal spacing, False = reduced spacing for unavailable items.
/// </summary>
public class BoolToCompactMarginConverter : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? new Thickness(0, 4, 0, 0) : new Thickness(0, 1, 0, 0);

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}
/// <summary>
/// Converts a boolean (IsAvailable) to font size for compact layout.
/// True = normal size (14), False = smaller size (12) for unavailable items.
/// </summary>
public class BoolToCompactFontSizeConverter : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? 14.0 : 12.0;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}

/// <summary>
/// Converts a boolean (IsUnconfigured) to FontStyle.
/// True = Italic (needs configuration), False = Normal.
/// </summary>
public class BoolToItalicFontStyleConverter : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotImplementedException();
}
