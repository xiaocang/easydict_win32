using System.Diagnostics;
using System.Text.Json;
using Easydict.SidecarClient;
using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService.Services;
using Easydict.OpenVINO.Services;
using Easydict.WinUI.Models;

namespace Easydict.WinUI.Services.Workers;

/// <summary>
/// Spawns a worker process (long-doc or local-AI), performs the handshake,
/// validates the protocol version, and ships the SettingsSnapshot via the
/// "configure" request. Returns a SidecarClient ready for typed method calls.
/// </summary>
internal sealed class WorkerSpawner
{
    private const int HandshakeTimeoutMs = 10_000;
    private const int ConfigureTimeoutMs = 10_000;

    /// <summary>
    /// Start the worker exe at the resolved path, await its "ready" event,
    /// and send "configure" with the snapshot. Caller owns disposal of the
    /// returned client.
    /// </summary>
    public async Task<SidecarClient.SidecarClient> StartAndConfigureAsync(
        string workerKind,
        string workerSubdir,
        string workerExeName,
        SettingsSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        var exePath = ResolveWorkerExePath(workerSubdir, workerExeName);
        if (!File.Exists(exePath))
        {
            throw new WorkerStartFailedException(
                $"Worker executable not found: {exePath}. " +
                "Check that the build pipeline published it into the host package.");
        }

        var options = new SidecarClientOptions
        {
            ExecutablePath = exePath,
            // 0 = no default timeout for long-running ops; per-call timeouts are passed
            // explicitly. Workers themselves report ready inside HandshakeTimeoutMs.
            DefaultTimeoutMs = 0,
            // MSIX builds bundle a shared .NET runtime at <install>/dotnet. Local
            // dev and portable builds do not, so BuildEnvironmentVariables only
            // pins DOTNET_ROOT when that bundled runtime layout is present.
            EnvironmentVariables = BuildEnvironmentVariables(workerSubdir),
        };

        Debug.WriteLine($"[WorkerSpawner:{workerKind}] Starting worker: {exePath}");

        var client = new SidecarClient.SidecarClient(options);

        ReadyEventData? ready = null;
        var readyTcs = new TaskCompletionSource<ReadyEventData>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnEvent(IpcEvent evt)
        {
            if (evt.Event != WorkerEvents.Ready || evt.Data is null) return;
            try
            {
                var data = evt.Data.Value.Deserialize<ReadyEventData>(JsonOptions);
                if (data is not null) readyTcs.TrySetResult(data);
            }
            catch (JsonException ex)
            {
                readyTcs.TrySetException(new WorkerStartFailedException(
                    $"Worker emitted malformed ready event: {ex.Message}"));
            }
        }

        void OnProcessExited(int? exitCode)
        {
            Debug.WriteLine($"[WorkerSpawner:{workerKind}] Worker exited before ready/configure completed: code={exitCode}");
            readyTcs.TrySetException(new WorkerStartFailedException(
                $"Worker process exited (code={exitCode}) before handshake completed"));
        }

        void OnStderrLog(string line)
        {
            Debug.WriteLine($"[WorkerSpawner:{workerKind}] {line}");
        }

        client.OnEvent += OnEvent;
        client.OnProcessExited += OnProcessExited;
        client.OnStderrLog += OnStderrLog;

        try
        {
            client.Start();

            // Wait for ready or handshake timeout.
            using var timeoutCts = new CancellationTokenSource(HandshakeTimeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            using (linkedCts.Token.Register(() => readyTcs.TrySetException(
                new WorkerStartFailedException($"Worker {workerKind} did not emit ready within {HandshakeTimeoutMs}ms"))))
            {
                ready = await readyTcs.Task.ConfigureAwait(false);
            }

            if (ready.WorkerKind != workerKind)
            {
                throw new WorkerStartFailedException(
                    $"Expected worker kind '{workerKind}' but worker reported '{ready.WorkerKind}'");
            }

            Debug.WriteLine(
                $"[WorkerSpawner:{workerKind}] Ready: workerVersion={ready.WorkerVersion}, protocol={ready.ProtocolVersion}, capabilities={string.Join(",", ready.Capabilities)}");

            if (ready.ProtocolVersion != WorkerProtocolVersion.Current)
            {
                throw new WorkerVersionMismatchException(
                    $"Worker {workerKind} reports protocol version {ready.ProtocolVersion}; " +
                    $"host expects {WorkerProtocolVersion.Current}");
            }

            // Send configure request.
            var configureResult = await client.SendRequestAsync<ConfigureResult>(
                WorkerMethods.Configure,
                new ConfigureParams { Settings = snapshot },
                timeoutMs: ConfigureTimeoutMs,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (configureResult?.Ok != true)
            {
                throw new WorkerStartFailedException(
                    $"Worker {workerKind} configure request did not return ok=true");
            }

            Debug.WriteLine($"[WorkerSpawner:{workerKind}] Configure completed.");

            // Unhook the ready-only event handler; consumers will subscribe to OnEvent themselves.
            client.OnEvent -= OnEvent;
            client.OnProcessExited -= OnProcessExited;
            return client;
        }
        catch
        {
            // Best-effort cleanup on failure path.
            client.OnEvent -= OnEvent;
            client.OnProcessExited -= OnProcessExited;
            try { await client.DisposeAsync(); } catch { /* swallow */ }
            throw;
        }
    }

    /// <summary>
    /// Resolve the worker exe path within the app install directory. Layout:
    ///   {AppContext.BaseDirectory}/workers/{workerSubdir}/{workerExeName}
    /// </summary>
    public static string ResolveWorkerExePath(string workerSubdir, string workerExeName)
    {
        return Path.Combine(AppContext.BaseDirectory, "workers", workerSubdir, workerExeName);
    }

    /// <summary>
    /// Build the environment block for the worker. When a bundled runtime exists,
    /// points every DOTNET_ROOT variant at &lt;install&gt;/dotnet so framework-dependent
    /// workers find it regardless of which probe order the local .NET host uses.
    /// </summary>
    internal static Dictionary<string, string> BuildEnvironmentVariables(string workerSubdir)
        => BuildEnvironmentVariables(workerSubdir, AppContext.BaseDirectory);

    internal static Dictionary<string, string> BuildEnvironmentVariables(string workerSubdir, string baseDirectory)
    {
        var dotnetRoot = Path.Combine(baseDirectory, "dotnet");
        var sharedDir = Path.Combine(baseDirectory, "workers", "shared");
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["EASYDICT_WORKER_SHARED_DIR"] = sharedDir,
            // Suppress global telemetry from the worker apphost (the host itself
            // already opts out via its csproj). Worker startup cost is on the
            // critical path of every translate request — skip the network sniff.
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        };

        if (HasBundledDotnetRuntime(dotnetRoot))
        {
            variables["DOTNET_ROOT"] = dotnetRoot;
            variables["DOTNET_ROOT_X64"] = dotnetRoot;
            variables["DOTNET_ROOT_ARM64"] = dotnetRoot;
        }

        if (string.Equals(workerSubdir, "localai", StringComparison.OrdinalIgnoreCase))
        {
            variables[OpenVinoRuntimeDownloadService.EnableOpenVinoEpEnvironmentVariable] =
                Environment.GetEnvironmentVariable(OpenVinoRuntimeDownloadService.EnableOpenVinoEpEnvironmentVariable) ?? "";

            if (OpenVinoRuntimeDownloadService.IsOpenVinoEpPathInjectionEnabled())
            {
                var openVinoRuntimeDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Easydict",
                    "runtimes",
                    "openvino",
                    OpenVinoRuntimeDownloadService.PackageVersion,
                    "win-x64",
                    "native");
                variables["EASYDICT_OPENVINO_RUNTIME_DIR"] = openVinoRuntimeDir;

                var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                variables["PATH"] = string.IsNullOrWhiteSpace(existingPath)
                    ? openVinoRuntimeDir
                    : openVinoRuntimeDir + Path.PathSeparator + existingPath;
            }
        }

        return variables;
    }

    private static bool HasBundledDotnetRuntime(string dotnetRoot)
    {
        return Directory.Exists(Path.Combine(dotnetRoot, "host", "fxr"))
            && Directory.Exists(Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App"));
    }

    /// <summary>
    /// Build a SettingsSnapshot from the current SettingsService values. Reads
    /// decrypted secrets here (DPAPI/AES happens in-process before crossing
    /// the pipe).
    /// </summary>
    public static SettingsSnapshot BuildCopilotSnapshot(SettingsService settings)
    {
        return new SettingsSnapshot
        {
            ProxyEnabled = settings.ProxyEnabled,
            ProxyUri = settings.ProxyUri,
            ProxyBypassLocal = settings.ProxyBypassLocal,
            ProxyBypassChina = settings.ProxyBypassChina,
            ProxyBypassList = ProxyBypassRules.BuildBypassList(settings.ProxyBypassChina),
        };
    }

    public static SettingsSnapshot BuildSnapshot(SettingsService settings, bool includeAiServiceProfiles = false)
    {
        return new SettingsSnapshot
        {
            AiServiceProfiles = includeAiServiceProfiles && settings.AiServiceProfilesLoadError is null
                ? settings.AiServiceProfiles.Select(profile =>
                {
                    AiProviderCatalog.TryGet(profile.ProviderType, out var provider);
                    return new AiServiceProfileSnapshot
                    {
                        ProfileId = profile.ProfileId,
                        ServiceId = profile.ServiceId,
                        ProviderType = profile.ProviderType,
                        LegacyServiceId = provider.LegacyServiceId,
                        Name = profile.Name,
                        IsEnabled = profile.IsEnabled,
                        ConfigurationRevision = profile.ConfigurationRevision,
                        Configuration = new Dictionary<string, string>(profile.Configuration, StringComparer.Ordinal),
                        Secrets = provider.SecretFields
                            .Select(field => (field.Id, Value: settings.GetAiServiceProfileSecret(profile.ProfileId, field.Id)))
                            .Where(item => item.Value is not null)
                            .ToDictionary(item => item.Id, item => item.Value!, StringComparer.Ordinal),
                        SupportsStreaming = provider.SupportsStreaming,
                        SupportsCorrection = provider.SupportsCorrection
                    };
                }).ToArray()
                : null,

            // Cloud LLM provider credentials — pass everything configured; the worker
            // only uses the keys whose service the host selects via translate_document.
            OpenAIApiKey = settings.OpenAIApiKey,
            OpenAIEndpoint = settings.OpenAIEndpoint,
            OpenAIModel = settings.OpenAIModel,
            OpenAITemperature = (float)settings.OpenAITemperature,
            OpenAIApiFormatOverride = settings.OpenAIApiFormatOverride,
            DeepLApiKey = settings.DeepLApiKey,
            DeepLUseFreeApi = settings.DeepLUseFreeApi,
            DeepLUseQualityOptimized = settings.DeepLUseQualityOptimized,
            DeepSeekApiKey = settings.DeepSeekApiKey,
            DeepSeekModel = settings.DeepSeekModel,
            GeminiApiKey = settings.GeminiApiKey,
            GeminiModel = settings.GeminiModel,
            GroqApiKey = settings.GroqApiKey,
            GroqModel = settings.GroqModel,
            ZhipuApiKey = settings.ZhipuApiKey,
            ZhipuModel = settings.ZhipuModel,
            KimiApiKey = settings.KimiApiKey,
            KimiModel = settings.KimiModel,
            DoubaoApiKey = settings.DoubaoApiKey,
            DoubaoModel = settings.DoubaoModel,
            // GitHubModelsApiKey: SettingsService does not currently expose a key
            // property for github-models (the service uses a different auth flow).
            // When that service is plumbed through the worker, add the corresponding
            // SettingsService property and uncomment.
            GitHubModelsModel = settings.GitHubModelsModel,
            // CaiyunToken: not currently in SettingsService — leave null and surface
            // when caiyun is invoked via the worker.
            NiuTransApiKey = settings.NiuTransApiKey,
            CustomOpenAIApiKey = settings.CustomOpenAIApiKey,
            CustomOpenAIEndpoint = settings.CustomOpenAIEndpoint,
            CustomOpenAIModel = settings.CustomOpenAIModel,
            OllamaEndpoint = settings.OllamaEndpoint,
            OllamaModel = settings.OllamaModel,
            OllamaPromptStyle = settings.OllamaPromptStyle,
            OllamaCustomPrompt = settings.OllamaCustomPrompt,
            OpenRouterApiKey = settings.OpenRouterApiKey,
            OpenRouterModel = settings.OpenRouterModel,
            OrcaRouterApiKey = settings.OrcaRouterApiKey,
            OrcaRouterModel = settings.OrcaRouterModel,

            // Local AI
            FoundryLocalEndpoint = settings.FoundryLocalEndpoint,
            FoundryLocalModel = settings.FoundryLocalModel,
            OpenVinoDevice = settings.OpenVinoDevice,
            LocalAIProvider = settings.LocalAIProvider,

            // Network
            ProxyEnabled = settings.ProxyEnabled,
            ProxyUri = settings.ProxyUri,
            ProxyBypassLocal = settings.ProxyBypassLocal,
            ProxyBypassChina = settings.ProxyBypassChina,
            ProxyBypassList = ProxyBypassRules.BuildBypassList(settings.ProxyBypassChina),

            // Long-doc specifics
            LongDocMaxConcurrency = settings.LongDocMaxConcurrency,
            LongDocTranslationCachePath = settings.EnableTranslationCache ? LongDocumentBlockCache.DefaultPath : null,
            LongDocEnableDocumentContextPass = settings.LongDocEnableDocumentContextPass,
            EnableTatrTableStructure = settings.EnableTatrTableStructure,
            FormulaFontPattern = settings.FormulaFontPattern,
            FormulaCharPattern = settings.FormulaCharPattern,
            LongDocCustomPrompt = settings.LongDocCustomPrompt,
            DomainGlossaryEnabled = settings.DomainGlossaryEnabled,
            CustomGlossaryTerms = settings.CustomGlossaryTerms,
            LayoutDetectionMode = settings.LayoutDetectionMode,
            EnableInternationalServices = settings.EnableInternationalServices,
        };
    }

    /// <summary>
    /// Minimal snapshot for the local OCR worker: it never calls cloud
    /// providers, so cloud API keys and long-doc settings are not shipped over
    /// the worker pipe. Only network settings that could affect future
    /// downloads are carried.
    /// </summary>
    public static SettingsSnapshot BuildOcrSnapshot(SettingsService settings)
    {
        return new SettingsSnapshot
        {
            ProxyEnabled = settings.ProxyEnabled,
            ProxyUri = settings.ProxyUri,
            ProxyBypassLocal = settings.ProxyBypassLocal,
            ProxyBypassChina = settings.ProxyBypassChina,
            ProxyBypassList = ProxyBypassRules.BuildBypassList(settings.ProxyBypassChina),
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
}

/// <summary>Worker failed to emit ready / configure within the handshake window.</summary>
internal sealed class WorkerStartFailedException : Exception
{
    public WorkerStartFailedException(string message) : base(message) { }
}

/// <summary>Worker's reported protocol version doesn't match the host's.</summary>
internal sealed class WorkerVersionMismatchException : Exception
{
    public WorkerVersionMismatchException(string message) : base(message) { }
}
