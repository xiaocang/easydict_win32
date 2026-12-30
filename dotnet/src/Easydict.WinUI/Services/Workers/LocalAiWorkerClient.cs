using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Easydict.SidecarClient;
using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService;
using Easydict.TranslationService.LocalModels;
using Easydict.TranslationService.Models;

namespace Easydict.WinUI.Services.Workers;

/// <summary>
/// Host-side adapter that runs local AI translation in a reusable child
/// worker process. All requests share one <see cref="SidecarSession"/>; the
/// session reconnects at most once after an unexpected worker exit, routing
/// streaming chunks by request id. Requests that already delivered a chunk
/// fail on disconnect instead of replaying the prefix. Cancellation never
/// respawns the worker.
/// </summary>
internal sealed class LocalAiWorkerClient : IStreamTranslationService, IGrammarCorrectionService, ILocalModelProvider, IDisposable
{
    private const string WorkerSubdir = "localai";
    private const string WorkerExeName = "Easydict.Workers.LocalAi.exe";
    private const int ConfigureTimeoutMs = 10_000;

    internal const string ServiceIdValue = "windows-local-ai";
    internal const string DisplayNameValue = "Windows Local AI";

    private readonly SettingsService _settings;
    private readonly WorkerSpawner _spawner = new();
    private readonly IStreamTranslationService? _fallbackTranslationService;
    private readonly IGrammarCorrectionService? _fallbackGrammarService;
    private readonly ILocalModelProvider? _fallbackModelProvider;
    private readonly Func<CancellationToken, Task<SidecarClient.SidecarClient>>? _spawnOverride;
    private readonly SidecarSession _session;
    private readonly SemaphoreSlim _configureLock = new(1, 1);
    private string? _configuredSnapshotKey;
    private bool _disposed;

    public LocalAiWorkerClient(
        SettingsService settings,
        IStreamTranslationService? fallbackTranslationService = null,
        IGrammarCorrectionService? fallbackGrammarService = null,
        ILocalModelProvider? fallbackModelProvider = null)
    {
        _settings = settings;
        _fallbackTranslationService = fallbackTranslationService;
        _fallbackGrammarService = fallbackGrammarService;
        _fallbackModelProvider = fallbackModelProvider;
        _session = new SidecarSession(SpawnConfiguredAsync);
    }

    internal LocalAiWorkerClient(
        SettingsService settings,
        IStreamTranslationService? fallbackTranslationService,
        IGrammarCorrectionService? fallbackGrammarService,
        ILocalModelProvider? fallbackModelProvider,
        Func<CancellationToken, Task<SidecarClient.SidecarClient>> spawnOverride)
        : this(settings, fallbackTranslationService, fallbackGrammarService, fallbackModelProvider)
    {
        _spawnOverride = spawnOverride;
    }

    public string ServiceId => ServiceIdValue;
    public string DisplayName => DisplayNameValue;
    public bool RequiresApiKey => false;
    public bool IsConfigured => true;
    public bool IsStreaming => true;
    public bool SupportsAutomaticLanguageDirection => _settings.LocalAIProvider is
        LocalAiProviderModes.WindowsAI or LocalAiProviderModes.FoundryLocal;

    public IReadOnlyList<Language> SupportedLanguages { get; } =
        Enum.GetValues<Language>().Where(l => l != Language.Auto).ToArray();

    public event EventHandler<LocalModelStatus>? StatusChanged
    {
        add
        {
            if (_fallbackModelProvider is not null)
            {
                _fallbackModelProvider.StatusChanged += value;
            }
        }
        remove
        {
            if (_fallbackModelProvider is not null)
            {
                _fallbackModelProvider.StatusChanged -= value;
            }
        }
    }

    public bool SupportsLanguagePair(Language from, Language to) => true;

    public Task<Language> DetectLanguageAsync(string text, CancellationToken cancellationToken = default)
        => Task.FromResult(Language.Auto);

    public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LocalAiWorkerClient));

        try
        {
            await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
            var result = await _session.SendRequestAsync<LocalAiTranslateResult>(
                LocalAiMethods.Translate,
                BuildParams(request),
                timeoutMs: 0,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (result is null)
            {
                throw new TranslationException("Worker returned null result")
                {
                    ErrorCode = TranslationErrorCode.Unknown,
                    ServiceId = ServiceId,
                };
            }

            return new TranslationResult
            {
                TranslatedText = result.TranslatedText,
                OriginalText = request.Text,
                ServiceName = result.ServiceName,
                TimingMs = result.TimingMs,
                DetectedLanguage = Enum.TryParse<Language>(result.DetectedLanguage, out var lang) ? lang : Language.Auto,
                TargetLanguage = request.ToLanguage,
            };
        }
        catch (Exception ex) when (CanFallbackToInProc(ex) && CanFallbackToInProcForCurrentProvider() && _fallbackTranslationService is not null)
        {
            Debug.WriteLine($"[LocalAiWorker] Falling back to in-proc TranslateAsync: {ex.Message}");
            return await _fallbackTranslationService.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (SidecarErrorException sex)
        {
            throw MapError(sex);
        }
        catch (SidecarProcessExitedException pex)
        {
            throw new TranslationException(
                $"Local AI worker exited unexpectedly (code={pex.ExitCode})", pex)
            {
                ErrorCode = TranslationErrorCode.ServiceUnavailable,
                ServiceId = ServiceId,
            };
        }
    }

    public async IAsyncEnumerable<string> TranslateStreamAsync(
        TranslationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LocalAiWorkerClient));

        var fallback = _fallbackTranslationService;
        var emittedAny = false;
        var fallbackAfterWorkerExit = false;

        try
        {
            await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (CanFallbackToInProc(ex) && CanFallbackToInProcForCurrentProvider() && fallback is not null && !cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[LocalAiWorker] Falling back to in-proc TranslateStreamAsync before start: {ex.Message}");
            fallbackAfterWorkerExit = true;
        }

        if (!fallbackAfterWorkerExit)
        {
            IAsyncEnumerator<string>? enumerator = null;
            try
            {
                enumerator = _session.StreamChunksAsync<TranslateStreamResult>(
                    LocalAiMethods.TranslateStream,
                    BuildParams(request),
                    timeoutMs: 0,
                    cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
            }
            catch (Exception ex) when (CanFallbackToInProc(ex) && CanFallbackToInProcForCurrentProvider() && fallback is not null && !cancellationToken.IsCancellationRequested)
            {
                fallbackAfterWorkerExit = true;
            }

            if (enumerator is not null)
            {
                try
                {
                    while (true)
                    {
                        bool hasNext;
                        string? chunk = null;
                        try
                        {
                            hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                            if (hasNext) chunk = enumerator.Current;
                        }
                        catch (Exception ex) when (CanFallbackToInProc(ex) && CanFallbackToInProcForCurrentProvider() && fallback is not null && !emittedAny && !cancellationToken.IsCancellationRequested)
                        {
                            Debug.WriteLine($"[LocalAiWorker] Falling back to in-proc TranslateStreamAsync after worker exit: {ex.Message}");
                            fallbackAfterWorkerExit = true;
                            break;
                        }
                        catch (SidecarErrorException sex)
                        {
                            throw MapError(sex);
                        }
                        catch (SidecarProcessExitedException pex)
                        {
                            throw new TranslationException(
                                $"Local AI worker exited unexpectedly (code={pex.ExitCode})", pex)
                            {
                                ErrorCode = TranslationErrorCode.ServiceUnavailable,
                                ServiceId = ServiceId,
                            };
                        }

                        if (!hasNext) break;
                        emittedAny = true;
                        yield return chunk!;
                    }
                }
                finally
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        if (fallbackAfterWorkerExit && fallback is not null)
        {
            await foreach (var chunk in fallback
                               .TranslateStreamAsync(request, cancellationToken)
                               .WithCancellation(cancellationToken)
                               .ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
    }

    public async IAsyncEnumerable<string> CorrectGrammarStreamAsync(
        GrammarCorrectionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LocalAiWorkerClient));

        var fallback = _fallbackGrammarService;
        var emittedAny = false;
        var fallbackAfterWorkerExit = false;

        try
        {
            await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (CanFallbackToInProc(ex) && CanFallbackToInProcForCurrentProvider() && fallback is not null && !cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[LocalAiWorker] Falling back to in-proc CorrectGrammarStreamAsync before start: {ex.Message}");
            fallbackAfterWorkerExit = true;
        }

        if (!fallbackAfterWorkerExit)
        {
            IAsyncEnumerator<string>? enumerator = null;
            try
            {
                enumerator = _session.StreamChunksAsync<TranslateStreamResult>(
                    LocalAiMethods.GrammarStream,
                    new LocalAiTranslateParams
                    {
                        Text = request.Text,
                        FromLanguage = request.Language.ToString(),
                        ToLanguage = request.Language.ToString(),
                        ProviderMode = _settings.LocalAIProvider ?? LocalAiProviderModes.Auto,
                    },
                    timeoutMs: 0,
                    cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
            }
            catch (Exception ex) when (CanFallbackToInProc(ex) && CanFallbackToInProcForCurrentProvider() && fallback is not null && !cancellationToken.IsCancellationRequested)
            {
                fallbackAfterWorkerExit = true;
            }

            if (enumerator is not null)
            {
                try
                {
                    while (true)
                    {
                        bool hasNext;
                        string? chunk = null;
                        try
                        {
                            hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                            if (hasNext) chunk = enumerator.Current;
                        }
                        catch (Exception ex) when (CanFallbackToInProc(ex) && CanFallbackToInProcForCurrentProvider() && fallback is not null && !emittedAny && !cancellationToken.IsCancellationRequested)
                        {
                            Debug.WriteLine($"[LocalAiWorker] Falling back to in-proc CorrectGrammarStreamAsync after worker exit: {ex.Message}");
                            fallbackAfterWorkerExit = true;
                            break;
                        }
                        catch (SidecarErrorException sex)
                        {
                            throw MapError(sex);
                        }
                        catch (SidecarProcessExitedException pex)
                        {
                            throw new TranslationException(
                                $"Local AI worker exited unexpectedly (code={pex.ExitCode})", pex)
                            {
                                ErrorCode = TranslationErrorCode.ServiceUnavailable,
                                ServiceId = ServiceId,
                            };
                        }

                        if (!hasNext) break;
                        emittedAny = true;
                        yield return chunk!;
                    }
                }
                finally
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        if (fallbackAfterWorkerExit && fallback is not null)
        {
            await foreach (var chunk in fallback
                               .CorrectGrammarStreamAsync(request, cancellationToken)
                               .WithCancellation(cancellationToken)
                               .ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
    }

    public bool SupportsGrammarCorrection(Language language) => true;

    public LocalModelStatus GetStatus()
        => new(LocalModelState.Ready, ResourceKey: string.Empty);

    public async Task<LocalModelStatus> PrepareAsync(CancellationToken cancellationToken)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LocalAiWorkerClient));

        var providerMode = _settings.LocalAIProvider ?? LocalAiProviderModes.Auto;
        var provider = providerMode == LocalAiProviderModes.Auto
            ? LocalAiProviderModes.WindowsAI
            : providerMode;

        try
        {
            await EnsureConfiguredAsync(cancellationToken).ConfigureAwait(false);
            var status = await _session.SendRequestAsync<LocalModelStatusDto>(
                LocalAiMethods.PrepareModel,
                new PrepareModelParams { Provider = provider },
                timeoutMs: 0,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return MapStatus(status);
        }
        catch (Exception ex) when (CanFallbackToInProc(ex) && CanFallbackToInProcForCurrentProvider() && _fallbackModelProvider is not null)
        {
            Debug.WriteLine($"[LocalAiWorker] Falling back to in-proc PrepareAsync: {ex.Message}");
            return await _fallbackModelProvider.PrepareAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsureConfiguredAsync(CancellationToken cancellationToken)
    {
        var snapshot = WorkerSpawner.BuildSnapshot(_settings);
        var key = JsonSerializer.Serialize(snapshot, WorkerProtocolJson.Options);
        if (string.Equals(key, _configuredSnapshotKey, StringComparison.Ordinal))
        {
            return;
        }

        await _configureLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (string.Equals(key, _configuredSnapshotKey, StringComparison.Ordinal))
            {
                return;
            }

            if (_session.HasRunningClient)
            {
                var result = await _session.SendRequestAsync<ConfigureResult>(
                    WorkerMethods.Configure,
                    new ConfigureParams { Settings = snapshot },
                    ConfigureTimeoutMs,
                    cancellationToken).ConfigureAwait(false);
                if (result?.Ok != true)
                {
                    throw new WorkerStartFailedException("Local AI worker configure request did not return ok=true");
                }
            }

            // If no worker is running yet, the factory configures the fresh
            // worker with the same current snapshot.
            _configuredSnapshotKey = key;
        }
        finally
        {
            _configureLock.Release();
        }
    }

    private async Task<SidecarClient.SidecarClient> SpawnConfiguredAsync(CancellationToken ct)
    {
        if (_spawnOverride is not null)
        {
            return await _spawnOverride(ct).ConfigureAwait(false);
        }

        var snapshot = WorkerSpawner.BuildSnapshot(_settings);
        var client = await _spawner.StartAndConfigureAsync(
            WorkerKinds.LocalAi, WorkerSubdir, WorkerExeName, snapshot, ct).ConfigureAwait(false);
        _configuredSnapshotKey = JsonSerializer.Serialize(snapshot, WorkerProtocolJson.Options);
        return client;
    }

    private bool CanFallbackToInProcForCurrentProvider()
    {
        return !string.Equals(_settings.LocalAIProvider, LocalAiProviderModes.OpenVINO, StringComparison.OrdinalIgnoreCase);
    }

    private LocalAiTranslateParams BuildParams(TranslationRequest request)
    {
        return new LocalAiTranslateParams
        {
            Text = request.Text,
            FromLanguage = request.FromLanguage.ToString(),
            ToLanguage = request.ToLanguage.ToString(),
            AutomaticFirstLanguage = request.AutomaticDirection?.FirstLanguage.ToString(),
            AutomaticSecondLanguage = request.AutomaticDirection?.SecondLanguage.ToString(),
            CustomPrompt = request.CustomPrompt,
            ProviderMode = _settings.LocalAIProvider ?? LocalAiProviderModes.Auto,
        };
    }

    private TranslationException MapError(SidecarErrorException sex)
    {
        var code = sex.Error.Code switch
        {
            WorkerErrorCodes.Cancelled => TranslationErrorCode.Unknown,
            WorkerErrorCodes.ModelMissing => TranslationErrorCode.InvalidModel,
            WorkerErrorCodes.ServiceError => TranslationErrorCode.ServiceUnavailable,
            _ => TranslationErrorCode.Unknown,
        };
        return new TranslationException(sex.Error.Message, sex)
        {
            ErrorCode = code,
            ServiceId = ServiceId,
        };
    }

    internal static bool CanFallbackToInProc(Exception ex)
    {
        return ex is WorkerStartFailedException
            or WorkerVersionMismatchException
            or FileNotFoundException
            or SidecarProcessExitedException;
    }

    private static LocalModelStatus MapStatus(LocalModelStatusDto? dto)
    {
        if (dto is null) return new LocalModelStatus(LocalModelState.Failed, ResourceKey: "WorkerReturnedNoStatus");
        var state = Enum.TryParse<LocalModelState>(dto.State, out var s) ? s : LocalModelState.Failed;
        return new LocalModelStatus(state, dto.StatusKey ?? string.Empty, DetailMessage: dto.Detail);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Dispose();
        _configureLock.Dispose();
    }
}
