using System.Diagnostics;
using Easydict.BobPlugin;
using Easydict.BobPlugin.Adapter;
using Easydict.OpenVINO.Inference;
using Easydict.OpenVINO.Services;
using Easydict.TranslationService;
using Easydict.TranslationService.LocalModels;
using Easydict.TranslationService.Services;
using Easydict.TranslationService.Services.AgentCli;
using Easydict.WindowsAI.Services;
using Easydict.WinUI.Models;

namespace Easydict.WinUI.Services;

/// <summary>
/// Singleton service that provides a shared TranslationManager instance.
/// Centralizes HttpClient, cache, and service configuration.
/// </summary>
public sealed class TranslationManagerService : IDisposable
{
    // Use PublicationOnly to allow retry on initialization failure instead of caching exception forever
    private static readonly Lazy<TranslationManagerService> _instance =
        new(() => new TranslationManagerService(), LazyThreadSafetyMode.PublicationOnly);

    private TranslationManager _translationManager;
    private readonly SettingsService _settings;
    private readonly object _lock = new object();

    // Imported MDX services registered by RegisterImportedMdxServices, keyed by service id,
    // with the descriptor they were built from. Accessed only from ConfigureServices.
    private readonly Dictionary<string, (string Key, SettingsService.ImportedMdxDictionary Descriptor, MdxDictionaryTranslationService Service)> _mdxRegistrations =
        new(StringComparer.Ordinal);

    // Reference counting for safe disposal during streaming operations
    private readonly Dictionary<TranslationManager, int> _handleCounts = new();
    private readonly List<TranslationManager> _disposalQueue = new();

    // Local AI providers are stateful: Phi Silica readiness is expensive to
    // probe repeatedly, and OpenVINO lazy-loads ONNX sessions. Reuse instances
    // across ConfigureServices/ReconfigureProxy so a warmed model isn't
    // discarded when the user toggles unrelated settings.
    // Bob plugin instances, keyed by service id. Each owns a JavaScript engine that is only
    // built on first use, so registering them at startup costs nothing.
    private readonly Dictionary<string, BobTranslationService> _bobServices = new(StringComparer.Ordinal);

    // The manager the instances above are registered with. A proxy change replaces the manager,
    // and the plugins have to be rebuilt against its handler rather than silently disappearing.
    private TranslationManager? _bobServicesManager;

    // One client for every plugin of a given manager: it shares the manager's proxy-configured
    // handler but drops its 30 s timeout, which is the host's policy for built-in services rather
    // than something a plugin's backend agreed to.
    private HttpClient? _bobHttpClient;

    // Bob services (and their shared client) retired by a manager swap but not yet disposed,
    // because the manager they were registered on may still have active handles (an in-flight
    // call). Disposed together with that manager - see DisposeManagerAndPendingBob.
    private readonly Dictionary<TranslationManager, (List<BobTranslationService> Services, HttpClient? HttpClient)> _pendingBobDisposal = new();
    private readonly Dictionary<string, ITranslationService?> _aiProfilePreviousServices = new(StringComparer.Ordinal);

    private PhiSilicaTranslationService? _phiSilicaService;
    private FoundryLocalService? _foundryLocalService;
    private OpenVINOTranslationService? _openVinoService;
    private LocalAITranslationService? _localAIService;
    // When SettingsService.UseLocalAiWorker is true at startup, _localAIWorkerClient
    // is registered instead of _localAIService. Toggling the setting at runtime
    // requires an app restart (not auto-swappable).
    private Workers.LocalAiWorkerClient? _localAIWorkerClient;
    private Workers.CopilotWorkerClient? _copilotWorkerClient;

    public static TranslationManagerService Instance => _instance.Value;

    /// <summary>
    /// The shared TranslationManager instance.
    /// For streaming operations, prefer using AcquireHandle() to prevent disposal during use.
    /// </summary>
    public TranslationManager Manager
    {
        get
        {
            lock (_lock)
            {
                return _translationManager;
            }
        }
    }

    internal OpenVINOTranslationService? OpenVinoService
    {
        get
        {
            lock (_lock)
            {
                return _openVinoService;
            }
        }
    }

    internal OpenVINOTranslationService GetOrCreateOpenVinoService()
    {
        lock (_lock)
        {
            _openVinoService ??= new OpenVINOTranslationService();
            _openVinoService.Configure(ParseOpenVinoDevice(_settings.OpenVinoDevice));
            return _openVinoService;
        }
    }

    internal FoundryLocalService? FoundryLocalService
    {
        get
        {
            lock (_lock)
            {
                return _foundryLocalService;
            }
        }
    }

    public Task<LocalModelStatus> PrepareFoundryLocalAsync(CancellationToken cancellationToken)
    {
        FoundryLocalService? service;
        lock (_lock)
        {
            _foundryLocalService ??= new FoundryLocalService(_translationManager.FoundryHttpClient);
            _foundryLocalService.Configure(_settings.FoundryLocalEndpoint, _settings.FoundryLocalModel);
            service = _foundryLocalService;
        }

        return service.PrepareAsync(cancellationToken);
    }

    public Task<LocalModelStatus> PrepareFoundryLocalAsync(
        string? endpoint,
        string? model,
        CancellationToken cancellationToken)
    {
        var service = CreateFoundryLocalProbeService(endpoint, model);
        return service.PrepareAsync(cancellationToken);
    }

    public Task<LocalModelStatus> GetFoundryLocalStatusAsync(CancellationToken cancellationToken)
    {
        FoundryLocalService? service;
        lock (_lock)
        {
            _foundryLocalService ??= new FoundryLocalService(_translationManager.FoundryHttpClient);
            _foundryLocalService.Configure(_settings.FoundryLocalEndpoint, _settings.FoundryLocalModel);
            service = _foundryLocalService;
        }

        return service.CheckRuntimeStatusAsync(cancellationToken);
    }

    public Task<LocalModelStatus> GetFoundryLocalStatusAsync(
        string? endpoint,
        string? model,
        CancellationToken cancellationToken)
    {
        var service = CreateFoundryLocalProbeService(endpoint, model);
        return service.CheckRuntimeStatusAsync(cancellationToken);
    }

    private FoundryLocalService CreateFoundryLocalProbeService(string? endpoint, string? model)
    {
        HttpClient httpClient;
        lock (_lock)
        {
            httpClient = _translationManager.SharedHttpClient;
        }

        var service = new FoundryLocalService(httpClient);
        service.Configure(endpoint, model);
        return service;
    }

    /// <summary>
    /// Acquires a reference-counted handle to the current TranslationManager.
    /// The manager is guaranteed not to be disposed while any handle is held.
    /// Use this for streaming operations that may take longer than the disposal delay.
    /// </summary>
    /// <returns>A SafeManagerHandle that must be disposed when the operation completes.</returns>
    public SafeManagerHandle AcquireHandle()
    {
        lock (_lock)
        {
            var manager = _translationManager;

            if (!_handleCounts.ContainsKey(manager))
            {
                _handleCounts[manager] = 0;
            }
            _handleCounts[manager]++;

            Debug.WriteLine($"[TranslationManagerService] Handle acquired, count={_handleCounts[manager]}");

            return new SafeManagerHandle(manager, () => ReleaseHandle(manager));
        }
    }

    /// <summary>
    /// Releases a handle to a TranslationManager instance.
    /// If the manager is queued for disposal and all handles are released, it will be disposed.
    /// </summary>
    private void ReleaseHandle(TranslationManager manager)
    {
        lock (_lock)
        {
            if (_handleCounts.TryGetValue(manager, out var count))
            {
                count--;
                if (count <= 0)
                {
                    _handleCounts.Remove(manager);
                    Debug.WriteLine("[TranslationManagerService] Handle released, count=0");

                    // Check if this manager is queued for disposal
                    if (_disposalQueue.Contains(manager))
                    {
                        _disposalQueue.Remove(manager);
                        Debug.WriteLine("[TranslationManagerService] Disposing queued manager after last handle release");
                        DisposeManagerAndPendingBob(manager);
                    }
                }
                else
                {
                    _handleCounts[manager] = count;
                    Debug.WriteLine($"[TranslationManagerService] Handle released, count={count}");
                }
            }
        }
    }

    /// <summary>
    /// Safely disposes a manager, catching any exceptions.
    /// </summary>
    private static void DisposeManagerSafely(TranslationManager manager)
    {
        try
        {
            manager.Dispose();
            Debug.WriteLine("[TranslationManagerService] Manager disposed successfully");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TranslationManagerService] Error disposing manager: {ex.Message}");
        }
    }

    /// <summary>
    /// Disposes a manager together with any Bob plugin services and HttpClient a proxy swap
    /// retired alongside it (see RegisterBobPluginServices). Those are only safe to dispose once
    /// this manager - and therefore any in-flight call still holding a handle to it - is actually
    /// going away, which this method's two call sites (queued-handle release and the no-handles
    /// delayed disposal) are exactly the points that know that.
    /// </summary>
    private void DisposeManagerAndPendingBob(TranslationManager manager)
    {
        DisposeManagerSafely(manager);

        List<BobTranslationService>? services = null;
        HttpClient? httpClient = null;
        lock (_lock)
        {
            if (_pendingBobDisposal.Remove(manager, out var pending))
            {
                services = pending.Services;
                httpClient = pending.HttpClient;
            }
        }

        if (services is not null)
        {
            foreach (var service in services)
            {
                service.Dispose();
            }
        }

        httpClient?.Dispose();
    }

    private TranslationManagerService()
    {
        _settings = SettingsService.Instance;

        var options = new TranslationManagerOptions
        {
            ProxyEnabled = _settings.ProxyEnabled,
            ProxyUri = _settings.ProxyUri,
            ProxyBypassLocal = _settings.ProxyBypassLocal,
            ProxyBypassChina = _settings.ProxyBypassChina
        };

        _translationManager = new TranslationManager(options);
        ConfigureServices();

        _settings.EnableInternationalServicesChanged += (_, _) => ReconfigureServices();

        Debug.WriteLine("[TranslationManagerService] Initialized");
    }

    /// <summary>
    /// Configure all LLM services from settings.
    /// </summary>
    private void ConfigureServices()
    {
        RestoreAiProfileServices();

        // Configure Bing Translate (use China host if international services are disabled)
        _translationManager.ConfigureService("bing", service =>
        {
            if (service is BingTranslateService bing)
            {
                bing.Configure(useChinaHost: !_settings.EnableInternationalServices);
            }
        });

        // Configure DeepL
        _translationManager.ConfigureService("deepl", service =>
        {
            if (service is DeepLService deepl)
            {
                deepl.Configure(
                    _settings.DeepLApiKey,
                    useWebFirst: _settings.DeepLUseFreeApi,
                    useQualityOptimized: _settings.DeepLUseQualityOptimized);
            }
        });

        // Configure OpenAI
        _translationManager.ConfigureService("openai", service =>
        {
            if (service is OpenAIService openai)
            {
                openai.Configure(
                    _settings.OpenAIApiKey ?? "",
                    _settings.OpenAIEndpoint,
                    _settings.OpenAIModel,
                    _settings.OpenAITemperature,
                    ParseOpenAIApiFormat(_settings.OpenAIApiFormatOverride));
            }
        });

        // Configure Ollama
        _translationManager.ConfigureService("ollama", service =>
        {
            if (service is OllamaService ollama)
            {
                ollama.Configure(
                    _settings.OllamaEndpoint,
                    _settings.OllamaModel);
                ollama.ConfigurePrompt(
                    Easydict.TranslationService.Models.OllamaPromptStyleParser.Parse(_settings.OllamaPromptStyle),
                    _settings.OllamaCustomPrompt);
            }
        });

        // Local AI is exposed as one user-facing service. Auto mode tries
        // Phi Silica first, then Foundry Local, then OpenVINO/NLLB as the
        // hardware-accelerated translation fallback.
        //
        // The three providers are wrapped in Lazy<> so they don't materialize
        // until the user actually translates via local AI. PhiSilica's health
        // monitor, FoundryLocal's CLI endpoint resolver, and OpenVINO's
        // ModelDownloadService all sit idle when a user picks Google or DeepL
        // as their provider and never touches local AI.
        _localAIService ??= CreateLocalAITranslationService();
        if (_localAIWorkerClient == null && _settings.UseLocalAiWorker)
        {
            _localAIWorkerClient = new Workers.LocalAiWorkerClient(
                _settings,
                _localAIService,
                _localAIService,
                _localAIService);
        }

        _translationManager.UnregisterService(LocalAITranslationService.LegacyOpenVinoServiceId);
        ITranslationService localAiRegistration = _settings.UseLocalAiWorker && _localAIWorkerClient is not null
            ? _localAIWorkerClient
            : _localAIService;
        _translationManager.RegisterService(localAiRegistration);

        // Re-apply settings to already-materialized sub-services so a settings
        // change picks up new endpoint/device values without forcing materialization.
        if (_foundryLocalService != null)
        {
            _foundryLocalService.Configure(_settings.FoundryLocalEndpoint, _settings.FoundryLocalModel);
        }
        if (_openVinoService != null)
        {
            _openVinoService.Configure(ParseOpenVinoDevice(_settings.OpenVinoDevice));
        }
        // Configure the in-proc service even when the worker is active; it is the
        // fallback path if the worker exe is missing or cannot complete handshake.
        _localAIService?.Configure(LocalAIProviderModeExtensions.Parse(_settings.LocalAIProvider));

        // Configure DeepSeek
        _translationManager.ConfigureService("deepseek", service =>
        {
            if (service is DeepSeekService deepseek)
            {
                deepseek.Configure(
                    _settings.DeepSeekApiKey ?? "",
                    model: _settings.DeepSeekModel);
            }
        });

        // Configure Groq
        _translationManager.ConfigureService("groq", service =>
        {
            if (service is GroqService groq)
            {
                groq.Configure(
                    _settings.GroqApiKey ?? "",
                    model: _settings.GroqModel);
            }
        });

        // Configure Zhipu
        _translationManager.ConfigureService("zhipu", service =>
        {
            if (service is ZhipuService zhipu)
            {
                zhipu.Configure(
                    _settings.ZhipuApiKey ?? "",
                    model: _settings.ZhipuModel);
            }
        });

        // Configure Kimi
        _translationManager.ConfigureService("kimi", service =>
        {
            if (service is KimiService kimi)
            {
                kimi.Configure(
                    _settings.KimiApiKey ?? "",
                    model: _settings.KimiModel);
            }
        });

        // GitHub Copilot replacement for the retired GitHub Models provider.
        // The sidecar owns Copilot SDK credentials and runtime dependencies.
        if (AiProviderCatalog.IsAvailable("copilot"))
        {
            _copilotWorkerClient ??= new Workers.CopilotWorkerClient(_settings);
            _translationManager.RegisterService(_copilotWorkerClient);
        }
        _translationManager.UnregisterService("github");

        // Configure Custom OpenAI
        _translationManager.ConfigureService("custom-openai", service =>
        {
            if (service is CustomOpenAIService customOpenai)
            {
                customOpenai.Configure(
                    _settings.CustomOpenAIEndpoint,
                    _settings.CustomOpenAIApiKey,
                    _settings.CustomOpenAIModel);
            }
        });

        // Configure OpenRouter
        _translationManager.ConfigureService("openrouter", service =>
        {
            if (service is OpenRouterService openRouter)
            {
                openRouter.Configure(
                    _settings.OpenRouterApiKey ?? "",
                    model: _settings.OpenRouterModel);
            }
        });

        // Configure OrcaRouter
        _translationManager.ConfigureService("orcarouter", service =>
        {
            if (service is OrcaRouterService orcaRouter)
            {
                orcaRouter.Configure(
                    _settings.OrcaRouterApiKey ?? "",
                    model: _settings.OrcaRouterModel);
            }
        });

        // Configure Gemini
        _translationManager.ConfigureService("gemini", service =>
        {
            if (service is GeminiService gemini)
            {
                gemini.Configure(
                    _settings.GeminiApiKey ?? "",
                    _settings.GeminiModel);
            }
        });

        // Configure Doubao
        _translationManager.ConfigureService("doubao", service =>
        {
            if (service is DoubaoService doubao)
            {
                doubao.Configure(
                    _settings.DoubaoApiKey ?? "",
                    _settings.DoubaoEndpoint,
                    _settings.DoubaoModel);
            }
        });

        // Configure Caiyun
        _translationManager.ConfigureService("caiyun", service =>
        {
            if (service is CaiyunService caiyun)
            {
                caiyun.Configure(_settings.CaiyunApiKey ?? "");
            }
        });

        // Configure NiuTrans
        _translationManager.ConfigureService("niutrans", service =>
        {
            if (service is NiuTransService niutrans)
            {
                niutrans.Configure(_settings.NiuTransApiKey ?? "");
            }
        });

        // Configure Youdao
        _translationManager.ConfigureService("youdao", service =>
        {
            if (service is YoudaoService youdao)
            {
                youdao.Configure(
                    _settings.YoudaoAppKey,
                    _settings.YoudaoAppSecret,
                    _settings.YoudaoUseOfficialApi);
            }
        });

        // Configure Volcano
        _translationManager.ConfigureService("volcano", service =>
        {
            if (service is VolcanoService volcano)
            {
                volcano.Configure(
                    _settings.VolcanoAccessKeyId ?? "",
                    _settings.VolcanoSecretAccessKey ?? "");
            }
        });

        // Configure Claude Code CLI
        _translationManager.ConfigureService("claude-code", service =>
        {
            if (service is ClaudeCodeService claudeCode)
            {
                claudeCode.Configure(
                    _settings.ClaudeCodeEnabled,
                    _settings.ClaudeCodeModel,
                    _settings.ClaudeCodeExecutablePath);
            }
        });

        // Configure Codex CLI
        _translationManager.ConfigureService("codex", service =>
        {
            if (service is CodexCliService codex)
            {
                codex.Configure(_settings.CodexEnabled, _settings.CodexModel, _settings.CodexReasoningEffort);
            }
        });

        ConfigureAiProfileServices();

        RegisterImportedMdxServices();
        RegisterBobPluginServices();

        Debug.WriteLine("[TranslationManagerService] Services configured");
    }

    private void RestoreAiProfileServices()
    {
        foreach (var (serviceId, previousService) in _aiProfilePreviousServices)
        {
            if (previousService is null)
            {
                _translationManager.UnregisterService(serviceId);
            }
            else
            {
                _translationManager.RegisterService(previousService);
            }
        }

        _aiProfilePreviousServices.Clear();
    }

    private void ConfigureAiProfileServices()
    {
        // An invalid collection is kept verbatim by SettingsService. In that case, retain the
        // legacy-configured services above so the app stays usable while the data is recovered.
        if (_settings.AiServiceProfilesLoadError is not null)
        {
            return;
        }

        var profiledServiceIds = _settings.AiServiceProfiles
            .Select(profile => profile.ServiceId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var provider in AiProviderCatalog.All)
        {
            var hasProfilesForProvider = _settings.AiServiceProfiles.Any(profile => profile.ProviderType == provider.Id);
            if (profiledServiceIds.Contains(provider.LegacyServiceId))
            {
                continue;
            }

            // Keep unconfigured legacy service entries available to selectors. A provider
            // with old credentials/options but no profile is stale compatibility state (for
            // example after its last profile was deleted), so do not revive that service.
            if (!hasProfilesForProvider
                && !_settings.HasLegacyAiProviderConfiguration(provider.Id))
            {
                continue;
            }

            _aiProfilePreviousServices.TryAdd(
                provider.LegacyServiceId,
                _translationManager.Services.TryGetValue(provider.LegacyServiceId, out var previous) ? previous : null);
            _translationManager.UnregisterService(provider.LegacyServiceId);
        }

        foreach (var profile in _settings.AiServiceProfiles)
        {
            // Defensive: a profile whose provider this build no longer offers must not acquire a
            // runtime service (retired entries are normally dropped while the collection loads).
            if (!AiProviderCatalog.IsAvailable(profile.ProviderType) || !AiProviderCatalog.TryGet(profile.ProviderType, out _))
            {
                continue;
            }

            try
            {
                _aiProfilePreviousServices.TryAdd(
                    profile.ServiceId,
                    _translationManager.Services.TryGetValue(profile.ServiceId, out var previous) ? previous : null);
                var profiledService = AiProfileTranslationServiceFactory.Create(
                    profile,
                    _settings,
                    _translationManager.SharedHttpClient);
                _translationManager.RegisterService(profiledService);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TranslationManagerService] Could not register AI profile '{profile.ProfileId}': {ex.Message}");
            }
        }
    }

    private LocalAITranslationService CreateLocalAITranslationService()
    {
        var phiSilicaLazy = new Lazy<PhiSilicaTranslationService>(
            () =>
            {
                lock (_lock)
                {
                    return _phiSilicaService ??= new PhiSilicaTranslationService();
                }
            },
            LazyThreadSafetyMode.ExecutionAndPublication);

        var foundryLocalLazy = new Lazy<IStreamTranslationService>(
            () =>
            {
                lock (_lock)
                {
                    _foundryLocalService ??= new FoundryLocalService(_translationManager.FoundryHttpClient);
                    _foundryLocalService.Configure(_settings.FoundryLocalEndpoint, _settings.FoundryLocalModel);
                    return _foundryLocalService;
                }
            },
            LazyThreadSafetyMode.ExecutionAndPublication);

        var openVinoLazy = new Lazy<OpenVINOTranslationService>(
            GetOrCreateOpenVinoService,
            LazyThreadSafetyMode.ExecutionAndPublication);

        return new LocalAITranslationService(phiSilicaLazy, foundryLocalLazy, openVinoLazy);
    }

    private void RegisterImportedMdxServices()
    {
        foreach (var dictionary in _settings.ImportedMdxDictionaries)
        {
            if (string.IsNullOrWhiteSpace(dictionary.ServiceId) || string.IsNullOrWhiteSpace(dictionary.FilePath))
            {
                continue;
            }

            // ConfigureServices runs on every Settings save. Keep a dictionary that is
            // still registered with an unchanged descriptor: replacing it would drop the
            // parsed MDX (the next lookup re-reads the file) and re-probe its MDD files.
            var registrationKey = BuildMdxRegistrationKey(dictionary);
            if (_mdxRegistrations.TryGetValue(dictionary.ServiceId, out var registration)
                && registration.Key == registrationKey
                && ReferenceEquals(registration.Descriptor, dictionary)
                && _translationManager.Services.TryGetValue(dictionary.ServiceId, out var registered)
                && ReferenceEquals(registered, registration.Service))
            {
                LocalDictionaryIndexService.Instance.RegisterDescriptor(dictionary);
                continue;
            }

            try
            {
                var service = new MdxDictionaryTranslationService(
                    dictionary.ServiceId,
                    dictionary.DisplayName,
                    dictionary.FilePath,
                    dictionary.Regcode,
                    dictionary.Email,
                    deferLoad: true,
                    isEncryptedHint: dictionary.IsEncrypted);

                // Load MDD resource files (from stored paths, or re-discover for migration)
                var mddPaths = dictionary.MddFilePaths;
                if (mddPaths.Count == 0)
                {
                    mddPaths = MdxDictionaryTranslationService.DiscoverMddFiles(dictionary.FilePath);
                    if (mddPaths.Count > 0)
                    {
                        dictionary.MddFilePaths = mddPaths;
                        Debug.WriteLine($"[TranslationManagerService] Auto-discovered {mddPaths.Count} MDD file(s) for '{dictionary.FilePath}'");
                    }
                }

                if (mddPaths.Count > 0)
                {
                    service.LoadMddFiles(mddPaths);
                }

                service.DictionaryLoaded += loadedService => QueueMdxIndexBuild(dictionary, loadedService);
                _translationManager.RegisterService(service);
                _mdxRegistrations[dictionary.ServiceId] = (BuildMdxRegistrationKey(dictionary), dictionary, service);
                LocalDictionaryIndexService.Instance.RegisterDescriptor(dictionary);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TranslationManagerService] Failed to load MDX dictionary '{dictionary.FilePath}': {ex.Message}");
            }
        }
    }

    private static string BuildMdxRegistrationKey(SettingsService.ImportedMdxDictionary dictionary)
    {
        return string.Join(
            "\n",
            dictionary.DisplayName,
            dictionary.FilePath,
            dictionary.IsEncrypted ? "1" : "0",
            dictionary.Regcode ?? string.Empty,
            dictionary.Email ?? string.Empty,
            string.Join("\t", dictionary.MddFilePaths));
    }

    /// <summary>
    /// Unregister an MDX dictionary service by its ID.
    /// </summary>
    public void UnregisterMdxDictionary(string serviceId)
    {
        lock (_lock)
        {
            _translationManager.UnregisterService(serviceId);
        }

        LocalDictionaryIndexService.Instance.RemoveDictionary(serviceId);
    }

    /// <summary>
    /// Register every installed Bob plugin. Failures are per plugin: a broken one is skipped and
    /// logged rather than taking the rest of the service list with it.
    /// </summary>
    private void RegisterBobPluginServices()
    {
        if (!ReferenceEquals(_bobServicesManager, _translationManager))
        {
            // Retire without disposing yet: the manager these instances (and this HttpClient) were
            // registered on may still have an in-flight call holding a handle to it (see
            // AcquireHandle/ReconfigureProxy). Disposing here would pull the rug out from under
            // that call. Instead, stash them and dispose alongside their owning manager, once
            // DisposeManagerAndPendingBob confirms that manager is actually going away.
            if (_bobServicesManager is not null && (_bobServices.Count > 0 || _bobHttpClient is not null))
            {
                _pendingBobDisposal[_bobServicesManager] = (_bobServices.Values.ToList(), _bobHttpClient);
            }

            _bobServices.Clear();
            _bobHttpClient = null;
            _bobServicesManager = _translationManager;
        }

        foreach (var plugin in _settings.InstalledBobPlugins)
        {
            if (string.IsNullOrWhiteSpace(plugin.ServiceId) || string.IsNullOrWhiteSpace(plugin.InstallDirectory))
            {
                continue;
            }

            if (_bobServices.ContainsKey(plugin.ServiceId))
            {
                continue;
            }

            if (!TryCreateBobService(plugin, out var service, out var error))
            {
                Debug.WriteLine($"[TranslationManagerService] Skipping Bob plugin '{plugin.ServiceId}': {error}");
                continue;
            }

            _bobServices[plugin.ServiceId] = service!;
            _translationManager.RegisterService(service!);
            ServiceIconAssetResolver.RegisterFileIcon(plugin.ServiceId, plugin.IconPath);
        }
    }

    /// <summary>
    /// Register a single Bob plugin, replacing any instance already registered under its id
    /// (which is what a reinstall or an options change amounts to).
    /// </summary>
    public bool TryRegisterBobPlugin(SettingsService.InstalledBobPlugin plugin, out string? error)
    {
        ArgumentNullException.ThrowIfNull(plugin);

        if (!TryCreateBobService(plugin, out var service, out error))
        {
            return false;
        }

        lock (_lock)
        {
            if (_bobServices.Remove(plugin.ServiceId, out var previous))
            {
                _translationManager.UnregisterService(plugin.ServiceId);
                previous.Dispose();
            }

            _bobServices[plugin.ServiceId] = service!;
            _translationManager.RegisterService(service!);
        }

        ServiceIconAssetResolver.RegisterFileIcon(plugin.ServiceId, plugin.IconPath);
        return true;
    }

    /// <summary>Unregister a Bob plugin and shut its engine down.</summary>
    public void UnregisterBobPlugin(string serviceId)
    {
        BobTranslationService? service;
        lock (_lock)
        {
            _bobServices.Remove(serviceId, out service);
            _translationManager.UnregisterService(serviceId);
        }

        service?.Dispose();
        ServiceIconAssetResolver.UnregisterFileIcon(serviceId);
    }

    /// <summary>The registered instance of a Bob plugin, or <c>null</c> when it failed to load.</summary>
    public BobTranslationService? GetBobPlugin(string serviceId)
    {
        lock (_lock)
        {
            return _bobServices.GetValueOrDefault(serviceId);
        }
    }

    /// <summary>
    /// Ask a plugin which languages it supports. Done once at install time so startup never has
    /// to spin up a JavaScript engine; an empty list means "no restriction".
    /// </summary>
    public async Task<IReadOnlyList<string>> ProbeBobPluginLanguagesAsync(
        string serviceId,
        CancellationToken cancellationToken = default)
    {
        var service = GetBobPlugin(serviceId);
        if (service is null)
        {
            return [];
        }

        try
        {
            return await service.GetSupportedLanguageCodesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TranslationManagerService] Could not probe languages of '{serviceId}': {ex.Message}");
            return [];
        }
    }

    private bool TryCreateBobService(
        SettingsService.InstalledBobPlugin plugin,
        out BobTranslationService? service,
        out string? error)
    {
        service = null;
        error = null;

        try
        {
            var descriptor = BobPlugins.BobPluginInstaller.ToDescriptor(plugin, _settings);
            _bobHttpClient ??= _translationManager.CreateSharedHandlerClient(Timeout.InfiniteTimeSpan);
            service = new BobTranslationService(descriptor, _bobHttpClient);
            return true;
        }
        catch (Exception ex) when (ex is BobPluginException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Reconfigure all services after settings change.
    /// </summary>
    public void ReconfigureServices()
    {
        lock (_lock)
        {
            ConfigureServices();
        }
    }

    /// <summary>
    /// Clear translation result caches for all live manager instances.
    /// </summary>
    public void ClearTranslationCache()
    {
        List<TranslationManager> managersToClear;

        lock (_lock)
        {
            managersToClear = [_translationManager];

            foreach (var manager in _handleCounts.Keys)
            {
                if (!managersToClear.Contains(manager))
                {
                    managersToClear.Add(manager);
                }
            }

            foreach (var manager in _disposalQueue)
            {
                if (!managersToClear.Contains(manager))
                {
                    managersToClear.Add(manager);
                }
            }
        }

        foreach (var manager in managersToClear)
        {
            manager.ClearTranslationCache();
        }

        Debug.WriteLine($"[TranslationManagerService] Cleared translation cache for {managersToClear.Count} manager(s)");
    }

    public bool TryRegisterMdxDictionary(SettingsService.ImportedMdxDictionary dictionary, out string? error)
    {
        error = null;
        try
        {
            var service = new MdxDictionaryTranslationService(
                dictionary.ServiceId, dictionary.DisplayName, dictionary.FilePath,
                dictionary.Regcode, dictionary.Email,
                deferLoad: false,
                isEncryptedHint: dictionary.IsEncrypted);
            lock (_lock)
            {
                _translationManager.RegisterService(service);
            }

            service.DictionaryLoaded += loadedService => QueueMdxIndexBuild(dictionary, loadedService);
            QueueMdxIndexBuild(dictionary, service);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Recreate the TranslationManager with new proxy settings.
    /// The old manager is disposed when all active handles are released.
    /// If no handles are held, disposal happens after a brief delay.
    /// </summary>
    public void ReconfigureProxy()
    {
        TranslationManager? oldManager;
        bool hasActiveHandles;

        lock (_lock)
        {
            var options = new TranslationManagerOptions
            {
                ProxyEnabled = _settings.ProxyEnabled,
                ProxyUri = _settings.ProxyUri,
                ProxyBypassLocal = _settings.ProxyBypassLocal,
                ProxyBypassChina = _settings.ProxyBypassChina
            };

            oldManager = _translationManager;
            _translationManager = new TranslationManager(options);
            _aiProfilePreviousServices.Clear();
            _foundryLocalService = null;
            // Unhook the wrapper's StatusChanged subscriptions before dropping
            // the reference, otherwise the inner providers keep the old wrapper
            // alive and double-forward events to the new instance.
            _localAIService?.Dispose();
            _localAIService = null;
            _localAIWorkerClient?.Dispose();
            _localAIWorkerClient = null;
            ConfigureServices();

            // Check if the old manager has active handles
            hasActiveHandles = _handleCounts.TryGetValue(oldManager, out var count) && count > 0;

            if (hasActiveHandles)
            {
                // Queue for disposal when all handles are released
                _disposalQueue.Add(oldManager);
                Debug.WriteLine($"[TranslationManagerService] Old manager queued for disposal (active handles: {count})");
            }

            Debug.WriteLine("[TranslationManagerService] Proxy reconfigured");
        }

        // If no active handles, dispose after a brief delay for any non-streaming operations
        if (oldManager != null && !hasActiveHandles)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000); // Shorter delay since streaming ops use handles
                lock (_lock)
                {
                    // Re-check in case handles were acquired during the delay
                    if (_handleCounts.TryGetValue(oldManager, out var count) && count > 0)
                    {
                        // Handles were acquired, queue for disposal instead
                        if (!_disposalQueue.Contains(oldManager))
                        {
                            _disposalQueue.Add(oldManager);
                        }
                        Debug.WriteLine($"[TranslationManagerService] Old manager now has handles ({count}), queuing for disposal");
                        return;
                    }
                }
                DisposeManagerAndPendingBob(oldManager);
            });
        }
    }

    public void Dispose()
    {
        // TranslationManager.Dispose() doesn't dispose registered services, and
        // OpenVINOTranslationService owns native ORT sessions plus a SemaphoreSlim.
        // Dispose it explicitly so we don't leak the warmed model on app shutdown.
        _openVinoService?.Dispose();
        _openVinoService = null;
        // Unhook StatusChanged from the inner providers so the singleton
        // PhiSilica/OpenVINO instances don't retain the disposed wrapper.
        _localAIService?.Dispose();
        _localAIService = null;
        _localAIWorkerClient?.Dispose();
        _localAIWorkerClient = null;
        // FoundryLocalService isn't IDisposable but it caches a reference to
        // _translationManager.SharedHttpClient. Null it for parity with the
        // other provider fields so it can't be accidentally used after the
        // manager (and its HttpClient) are disposed.
        _foundryLocalService = null;
        _phiSilicaService = null;

        // Each plugin owns a JavaScript engine and the thread it runs on.
        foreach (var service in _bobServices.Values)
        {
            service.Dispose();
        }

        _bobServices.Clear();
        _bobHttpClient?.Dispose();
        _bobHttpClient = null;

        // A proxy swap may still be waiting on an in-flight call's handle for an older manager
        // (see DisposeManagerAndPendingBob); app shutdown does not wait for that, so dispose
        // whatever is left rather than leaking a plugin's engine thread or its HttpClient.
        foreach (var (services, httpClient) in _pendingBobDisposal.Values)
        {
            foreach (var service in services)
            {
                service.Dispose();
            }

            httpClient?.Dispose();
        }

        _pendingBobDisposal.Clear();

        _translationManager.Dispose();
        Debug.WriteLine("[TranslationManagerService] Disposed");
    }

    private static OpenVINODevice ParseOpenVinoDevice(string? value)
    {
        return Enum.TryParse<OpenVINODevice>(value, ignoreCase: true, out var parsed)
            ? parsed
            : OpenVINODevice.Auto;
    }

    private static OpenAIApiFormat ParseOpenAIApiFormat(string? value)
    {
        return Enum.TryParse<OpenAIApiFormat>(value, ignoreCase: true, out var parsed)
            ? parsed
            : OpenAIApiFormat.Auto;
    }

    private static void QueueMdxIndexBuild(
        SettingsService.ImportedMdxDictionary dictionary,
        MdxDictionaryTranslationService service)
    {
        _ = LocalDictionaryIndexService.Instance
            .EnsureIndexAsync(dictionary, service)
            .ContinueWith(
                task =>
                {
                    if (task.Exception is not null)
                    {
                        Debug.WriteLine(
                            $"[TranslationManagerService] Failed to build MDX index for '{dictionary.ServiceId}': {task.Exception.GetBaseException().Message}");
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
    }
}
