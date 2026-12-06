using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Easydict.SidecarClient;
using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services.ModelCatalog;

namespace Easydict.WinUI.Services.Workers;

internal sealed class CopilotWorkerClient : IStreamTranslationService, IModelCatalogProvider, IDisposable, IAsyncDisposable
{
    private const string WorkerSubdir = "copilot";
    private const string WorkerExeName = "Easydict.Workers.Copilot.exe";

    private readonly WorkerSpawner _spawner = new();
    private readonly Func<string?> _modelProvider;
    private readonly SettingsSnapshot _settingsSnapshot;
    private readonly Func<SettingsSnapshot>? _settingsSnapshotFactory;
    private bool _disposed;
    private SidecarClient.SidecarClient? _loginClient;

    public CopilotWorkerClient(SettingsService settings)
    {
        _modelProvider = () => settings.CopilotModel;
        _settingsSnapshot = WorkerSpawner.BuildCopilotSnapshot(settings);
        // Resolve per spawn so a proxy change (ReconfigureProxy rebuilds the manager
        // but reuses this client) reaches the worker without an app restart.
        _settingsSnapshotFactory = () => WorkerSpawner.BuildCopilotSnapshot(settings);
    }

    /// <summary>Creates the profile-scoped client that pins one model from the profile configuration.</summary>
    public CopilotWorkerClient(string? model)
        : this(model, new SettingsSnapshot())
    {
    }

    public CopilotWorkerClient(string? model, SettingsSnapshot settingsSnapshot)
    {
        _modelProvider = () => model;
        _settingsSnapshot = settingsSnapshot;
    }

    internal SettingsSnapshot CurrentSettingsSnapshot => _settingsSnapshotFactory?.Invoke() ?? _settingsSnapshot;

    public string ServiceId => "copilot";
    public string DisplayName => "GitHub Copilot";
    public bool RequiresApiKey => false;
    public bool IsConfigured => true;
    public bool IsStreaming => true;
    public bool SupportsAutomaticLanguageDirection => true;
    public IReadOnlyList<Language> SupportedLanguages =>
        Enum.GetValues<Language>().Where(language => language != Language.Auto).ToArray();

    public bool SupportsLanguagePair(Language from, Language to) => true;

    public Task<Language> DetectLanguageAsync(string text, CancellationToken cancellationToken = default)
        => Task.FromResult(Language.Auto);

    public async Task<TranslationResult> TranslateAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await using var client = await SpawnAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            string? activeRequestId = null;
            using var cancelRegistration = cancellationToken.Register(() =>
            {
                if (activeRequestId is null) return;
                _ = client.SendRequestAsync(
                    WorkerMethods.Cancel,
                    new CancelRequestParams { TargetRequestId = activeRequestId },
                    timeoutMs: 5_000);
            });

            var result = await client.SendRequestAsync<CopilotTranslateResult>(
                "copilot.translate",
                new { prompt = BuildPrompt(request), model = _modelProvider() ?? "gpt-6-luna" },
                timeoutMs: 0,
                cancellationToken: cancellationToken,
                onRequestId: requestId => activeRequestId = requestId).ConfigureAwait(false);

            return new TranslationResult
            {
                TranslatedText = result?.Text ?? string.Empty,
                OriginalText = request.Text,
                TargetLanguage = request.ToLanguage,
                DetectedLanguage = Language.Auto,
                ServiceName = DisplayName,
            };
        }
        catch (SidecarErrorException ex)
        {
            throw new TranslationException(ex.Message, ex)
            {
                ErrorCode = TranslationErrorCode.ServiceUnavailable,
                ServiceId = ServiceId,
            };
        }
        catch (SidecarProcessExitedException ex)
        {
            throw new TranslationException("Copilot worker exited unexpectedly", ex)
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
        var result = await TranslateAsync(request, cancellationToken).ConfigureAwait(false);
        yield return result.TranslatedText;
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await using var client = await SpawnAsync(cancellationToken).ConfigureAwait(false);
        var result = await client.SendRequestAsync<CopilotModelListResult>(
            "copilot.list_models",
            timeoutMs: 30_000,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result?.Models?.Select(model => model.Id).ToArray() ?? [];
    }

    /// <summary>
    /// The Copilot sidecar has no HTTP catalog endpoint; model ids come over the worker's JSONL
    /// protocol through <see cref="ListModelsAsync"/>. The settings editor only uses the value for
    /// telemetry, so a descriptive placeholder is enough to satisfy <see cref="IModelCatalogProvider"/>.
    /// </summary>
    public string ModelsEndpoint => "copilot://worker/list_models";

    public async Task<IReadOnlyList<ModelCatalogEntry>> FetchModelsAsync(CancellationToken cancellationToken = default)
    {
        var ids = await ListModelsAsync(cancellationToken).ConfigureAwait(false);
        return ids.Select(id => new ModelCatalogEntry(id, null, false, null)).ToArray();
    }

    public async Task<CopilotLoginResult> LoginAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await using var client = await SpawnAsync(cancellationToken).ConfigureAwait(false);
        var result = await client.SendRequestAsync<CopilotLoginResult>(
            "copilot.login",
            timeoutMs: 300_000,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result ?? new CopilotLoginResult();
    }

    public async Task<CopilotLoginBeginResult> BeginLoginAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await DisposeLoginClientAsync();
        _loginClient = await SpawnAsync(cancellationToken).ConfigureAwait(false);
        var result = await _loginClient.SendRequestAsync<CopilotLoginBeginResult>(
            "copilot.login.begin",
            timeoutMs: 300_000,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result ?? new CopilotLoginBeginResult();
    }

    public async Task<CopilotLoginAdvanceResult> AdvanceLoginAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_loginClient is null)
            throw new InvalidOperationException("No active Copilot login flow");
        var result = await _loginClient.SendRequestAsync<CopilotLoginAdvanceResult>(
            "copilot.login.advance",
            new { input = (string?)null },
            timeoutMs: 300_000,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result?.Authenticated == true)
            await DisposeLoginClientAsync();
        return result ?? new CopilotLoginAdvanceResult();
    }

    public async Task CancelLoginAsync(CancellationToken cancellationToken = default)
    {
        if (_loginClient is null) return;
        await _loginClient.SendRequestAsync(
            "copilot.login.cancel",
            timeoutMs: 30_000,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await DisposeLoginClientAsync();
    }

    /// <summary>
    /// Removes the Copilot-managed GitHub credential and reports the resulting auth state.
    /// The worker never adopts a GitHub CLI or environment credential, so this is the account
    /// the settings editor created and can legitimately sign out.
    /// </summary>
    public async Task<CopilotLogoutResult> LogoutAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await DisposeLoginClientAsync();
        await using var client = await SpawnAsync(cancellationToken).ConfigureAwait(false);
        var result = await client.SendRequestAsync<CopilotLogoutResult>(
            "copilot.logout",
            timeoutMs: 120_000,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result ?? new CopilotLogoutResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        var loginClient = _loginClient;
        _loginClient = null;
        if (loginClient is not null)
        {
            await loginClient.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var loginClient = _loginClient;
        _loginClient = null;
        if (loginClient is not null)
        {
            _ = ReleaseLoginClientAsync(loginClient);
        }
    }

    private static async Task ReleaseLoginClientAsync(SidecarClient.SidecarClient loginClient)
    {
        try
        {
            await loginClient.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Copilot] could not dispose login worker: {ex.Message}");
        }
    }

    private async Task DisposeLoginClientAsync()
    {
        if (_loginClient is null) return;
        await _loginClient.DisposeAsync().ConfigureAwait(false);
        _loginClient = null;
    }

    private async Task<SidecarClient.SidecarClient> SpawnAsync(CancellationToken cancellationToken)
    {
        return await _spawner.StartAndConfigureAsync(
            "copilot",
            WorkerSubdir,
            WorkerExeName,
            CurrentSettingsSnapshot,
            cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildPrompt(TranslationRequest request)
    {
        if (request.AutomaticDirection is { } direction)
        {
            return $"{direction.BuildInstruction()}\n{request.Text}";
        }

        // Use display names, not ISO codes: ToIso639 collapses distinct languages onto one code
        // (ClassicalChinese and SimplifiedChinese both become "zh-CN"), so an explicit target like
        // Classical Chinese would silently translate as Simplified. Display names keep them distinct.
        var target = request.ToLanguage.GetDisplayName();
        var source = request.FromLanguage == Language.Auto
            ? "the detected source language"
            : request.FromLanguage.GetDisplayName();
        return $"Translate the following text from {source} to {target}. Return only the translated text, with no quotes or explanation:\n{request.Text}";
    }

    private sealed class CopilotTranslateResult
    {
        [JsonPropertyName("text")]
        public string Text { get; init; } = string.Empty;
    }

    private sealed class CopilotModelListResult
    {
        [JsonPropertyName("models")]
        public CopilotModel[] Models { get; init; } = [];
    }

    public sealed class CopilotModel
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = string.Empty;
    }

    public sealed class CopilotLoginResult
    {
        [JsonPropertyName("authenticated")]
        public bool Authenticated { get; init; }

        [JsonPropertyName("login")]
        public string? Login { get; init; }

        [JsonPropertyName("authType")]
        public string? AuthType { get; init; }

        [JsonPropertyName("models")]
        public CopilotModel[] Models { get; init; } = [];
    }

    public sealed class CopilotLogoutResult
    {
        [JsonPropertyName("signedOut")]
        public bool SignedOut { get; init; }

        [JsonPropertyName("authenticated")]
        public bool Authenticated { get; init; }

        [JsonPropertyName("login")]
        public string? Login { get; init; }

        [JsonPropertyName("authType")]
        public string? AuthType { get; init; }

        [JsonPropertyName("models")]
        public CopilotModel[] Models { get; init; } = [];
    }

    public sealed class CopilotLoginBeginResult
    {
        [JsonPropertyName("flowId")]
        public string? FlowId { get; init; }

        [JsonPropertyName("kind")]
        public string? Kind { get; init; }

        [JsonPropertyName("verificationUri")]
        public string? VerificationUri { get; init; }

        [JsonPropertyName("userCode")]
        public string? UserCode { get; init; }

        [JsonPropertyName("interval")]
        public int Interval { get; init; } = 5;

        [JsonPropertyName("expiresIn")]
        public int ExpiresIn { get; init; }
    }

    public sealed class CopilotLoginAdvanceResult
    {
        [JsonPropertyName("kind")]
        public string? Kind { get; init; }

        [JsonPropertyName("authenticated")]
        public bool Authenticated { get; init; }

        [JsonPropertyName("login")]
        public string? Login { get; init; }

        [JsonPropertyName("models")]
        public CopilotModel[] Models { get; init; } = [];

        [JsonPropertyName("verificationUri")]
        public string? VerificationUri { get; init; }

        [JsonPropertyName("userCode")]
        public string? UserCode { get; init; }

        [JsonPropertyName("interval")]
        public int Interval { get; init; } = 5;

        [JsonPropertyName("expiresIn")]
        public int ExpiresIn { get; init; }

        [JsonPropertyName("error")]
        public string? Error { get; init; }
    }
}
