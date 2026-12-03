using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Easydict.SidecarClient;
using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;

namespace Easydict.WinUI.Services.Workers;

internal sealed class CopilotWorkerClient : IStreamTranslationService, IDisposable
{
    private const string WorkerSubdir = "copilot";
    private const string WorkerExeName = "Easydict.Workers.Copilot.exe";

    private readonly WorkerSpawner _spawner = new();
    private readonly SettingsService _settings;
    private bool _disposed;

    public CopilotWorkerClient(SettingsService settings)
    {
        _settings = settings;
    }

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
                new { prompt = BuildPrompt(request), model = _settings.CopilotModel },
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

    public void Dispose()
    {
        _disposed = true;
    }

    private async Task<SidecarClient.SidecarClient> SpawnAsync(CancellationToken cancellationToken)
    {
        var snapshot = WorkerSpawner.BuildSnapshot(_settings);
        return await _spawner.StartAndConfigureAsync(
            "copilot",
            WorkerSubdir,
            WorkerExeName,
            snapshot,
            cancellationToken).ConfigureAwait(false);
    }

    private static string BuildPrompt(TranslationRequest request)
    {
        var target = request.ToLanguage.ToIso639();
        var source = request.FromLanguage == Language.Auto
            ? "the detected source language"
            : request.FromLanguage.ToIso639();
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

    private sealed class CopilotModel
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = string.Empty;
    }
}
