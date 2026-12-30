using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Easydict.Llm.Streaming;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Streaming;

namespace Easydict.TranslationService.Services;

/// <summary>
/// Base class for OpenAI-compatible streaming translation services.
/// Mirrors macOS BaseOpenAIService pattern with SSE streaming support.
/// Supports both Chat Completions and Responses API formats; the format
/// is chosen per request based on the endpoint URL suffix
/// (<c>/responses</c> → Responses, anything else → Chat Completions) or
/// by an explicit override via <see cref="PinFormat"/>. Pinning bypasses
/// URL inspection — the caller is responsible for ensuring the endpoint
/// accepts the pinned format.
/// </summary>
public abstract partial class BaseOpenAIService : BaseTranslationService, IStreamTranslationService, IGrammarCorrectionService, IContextTranslationService, IWordRefinementService, IServiceExecutionPolicyProvider
{
    public override bool SupportsAutomaticLanguageDirection => true;
    public ServiceExecutionPolicy ExecutionPolicy => ServiceExecutionPolicy.Default;
    /// <summary>
    /// Common set of languages supported by most LLM services.
    /// </summary>
    internal static readonly IReadOnlyList<Language> OpenAILanguages = new[]
    {
        Language.SimplifiedChinese,
        Language.TraditionalChinese,
        Language.English,
        Language.Japanese,
        Language.Korean,
        Language.French,
        Language.Spanish,
        Language.Portuguese,
        Language.Italian,
        Language.German,
        Language.Russian,
        Language.Arabic,
        Language.Dutch,
        Language.Polish,
        Language.Vietnamese,
        Language.Thai,
        Language.Indonesian,
        Language.Turkish,
        Language.Swedish,
        Language.Danish,
        Language.Norwegian,
        Language.Finnish,
        Language.Greek,
        Language.Czech,
        Language.Romanian,
        Language.Hungarian,
        Language.Ukrainian,
        Language.Hebrew,
        Language.Hindi,
        Language.Bengali,
        Language.Tamil,
        Language.Persian
    };

    /// <summary>
    /// System prompt from macOS StreamService.translationSystemPrompt.
    /// Instructs the model to act as a translation expert.
    /// </summary>
    internal const string TranslationSystemPrompt = """
        You are a translation expert proficient in various languages, focusing solely on translating text without interpretation. You accurately understand the meanings of proper nouns, idioms, metaphors, allusions, and other obscure words in sentences, translating them appropriately based on the context and language environment. The translation should be natural and fluent. Only return the translated text, without including redundant quotes or additional notes.
        """;

    private OpenAIApiFormat? _formatOverride;

    protected BaseOpenAIService(HttpClient httpClient) : base(httpClient) { }

    /// <summary>
    /// API endpoint URL for chat completions or responses.
    /// </summary>
    public abstract string Endpoint { get; }

    /// <summary>
    /// API key for authentication.
    /// </summary>
    public abstract string ApiKey { get; }

    /// <summary>
    /// Model identifier to use for generation.
    /// </summary>
    public abstract string Model { get; }

    /// <summary>
    /// Temperature for generation (0.0-1.0).
    /// Lower values produce more deterministic output.
    /// Default: 0.3 for consistent translations.
    /// </summary>
    public virtual double Temperature => 0.3;

    /// <summary>
    /// Optional Responses API reasoning effort. OpenAI's GPT-5 family uses this
    /// newer control surface for reasoning behavior; third-party
    /// OpenAI-compatible services leave it unset by default.
    /// </summary>
    protected virtual string? ResponsesReasoningEffort => null;

    /// <summary>
    /// Upper bound on generated tokens for an input of <paramref name="inputText"/>,
    /// or null to leave it to the provider (the default). Cloud providers already cap
    /// output; a local server may not, and one runaway generation then holds it busy.
    /// </summary>
    protected virtual int? GetMaxOutputTokens(string inputText) => null;

    /// <summary>
    /// Whether this service requires an API key to function.
    /// Override to false for services like Ollama that don't need auth.
    /// </summary>
    public override bool RequiresApiKey => true;

    /// <summary>
    /// This is a streaming service.
    /// </summary>
    public bool IsStreaming => true;

    /// <summary>
    /// Format that will be used for the next request — either the explicit
    /// override (set via <see cref="PinFormat"/>) or the format inferred from
    /// the endpoint URL.
    /// </summary>
    public OpenAIApiFormat DetectedFormat => _formatOverride ?? DetectFormatFromUrl(Endpoint);

    /// <summary>
    /// Clear any pinned format. The next request will infer the format from
    /// the endpoint URL. Subclasses call this from their Configure() methods.
    /// </summary>
    protected void ResetFormatDetection() => _formatOverride = null;

    /// <summary>
    /// Pin the API format, bypassing URL inspection. Subclasses call this
    /// from Configure() when the user has explicitly chosen a format.
    /// </summary>
    protected void PinFormat(OpenAIApiFormat format)
    {
        if (format == OpenAIApiFormat.Auto)
        {
            throw new ArgumentException(
                "Use ResetFormatDetection() to clear the pinned format.", nameof(format));
        }
        _formatOverride = format;
    }

    /// <summary>
    /// Inspect the endpoint URL path to determine API format. Returns
    /// <see cref="OpenAIApiFormat.ChatCompletions"/> for any URL that
    /// doesn't end with the Responses suffix — Chat Completions is the
    /// safe default since it is supported by virtually every
    /// OpenAI-compatible third-party provider.
    /// </summary>
    internal static OpenAIApiFormat DetectFormatFromUrl(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return OpenAIApiFormat.ChatCompletions;

        var path = uri.AbsolutePath.TrimEnd('/');
        return path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? OpenAIApiFormat.Responses
            : OpenAIApiFormat.ChatCompletions;
    }

    /// <summary>
    /// Implement non-streaming translation by consuming the stream.
    /// </summary>
    protected override async Task<TranslationResult> TranslateInternalAsync(
        TranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        var translatedText = CleanupResult(
            await ConsumeStreamAsync(TranslateStreamAsync(request, cancellationToken), cancellationToken));

        return new TranslationResult
        {
            TranslatedText = translatedText,
            OriginalText = request.Text,
            DetectedLanguage = request.FromLanguage,
            TargetLanguage = request.ToLanguage,
            ServiceName = DisplayName
        };
    }

    /// <summary>
    /// Stream translate text using OpenAI-compatible API.
    /// Dispatches to Chat Completions or Responses path based on the endpoint URL.
    /// </summary>
    public virtual async IAsyncEnumerable<string> TranslateStreamAsync(
        TranslationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var promptPreparation = request.Diagnostics?.Measure(TranslationDiagnosticStage.PromptPreparation);
        ValidateConfiguration();

        var detectedFormat = DetectedFormat;
        var strategy = OpenAIFormatStrategies.For(detectedFormat);
        var messages = BuildChatMessages(request);
        var requestBody = strategy.BuildRequestBody(
            messages,
            Model,
            GetEffectiveTemperature(detectedFormat),
            GetReasoningEffort(detectedFormat),
            GetMaxOutputTokens(request.Text),
            stream: !request.PreferNonStreamingResponse);

        promptPreparation?.Dispose();
        await foreach (var chunk in SendAndParseAsync(
            strategy, requestBody, cancellationToken, request.Diagnostics, request.PreferNonStreamingResponse).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    /// <summary>
    /// Stream grammar correction output using OpenAI-compatible API.
    /// </summary>
    public virtual async IAsyncEnumerable<string> CorrectGrammarStreamAsync(
        GrammarCorrectionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var promptPreparation = request.Diagnostics?.Measure(TranslationDiagnosticStage.PromptPreparation);
        ValidateConfiguration();

        var detectedFormat = DetectedFormat;
        var strategy = OpenAIFormatStrategies.For(detectedFormat);
        var messages = BuildGrammarCorrectionMessages(request);
        var requestBody = strategy.BuildRequestBody(
            messages,
            Model,
            GetEffectiveTemperature(detectedFormat),
            GetReasoningEffort(detectedFormat),
            GetMaxOutputTokens(request.Text));

        promptPreparation?.Dispose();
        await foreach (var chunk in SendAndParseAsync(strategy, requestBody, cancellationToken, request.Diagnostics).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    /// <summary>
    /// Build chat messages for translation request.
    /// Override to customize prompts.
    /// </summary>
    protected virtual List<ChatMessage> BuildChatMessages(TranslationRequest request)
    {
        var sourceLangName = request.FromLanguage == Language.Auto
            ? "the detected language"
            : request.FromLanguage.GetDisplayName();
        var targetLangName = request.ToLanguage.GetDisplayName();

        var systemPrompt = GetTranslationSystemPrompt(request);
        if (!string.IsNullOrWhiteSpace(request.CustomPrompt))
        {
            systemPrompt += $"\n\nAdditional instructions: {request.CustomPrompt}";
        }

        return new List<ChatMessage>
        {
            new(ChatRole.System, systemPrompt),
            new(ChatRole.User, request.AutomaticDirection is { } direction
                ? $"{direction.BuildInstruction()}\n\nSource text: \"\"\"{request.Text}\"\"\""
                : $"Translate the following {sourceLangName} text into {targetLangName} text: \"\"\"{request.Text}\"\"\"")
        };
    }

    /// <summary>
    /// System prompt for a translation request, before any per-request custom instructions
    /// are appended. Override to give a service its own prompt.
    /// </summary>
    protected virtual string GetTranslationSystemPrompt(TranslationRequest request) => TranslationSystemPrompt;

    internal (string Model, string Settings)? GetDocumentCacheIdentity(TranslationRequest request, string? profileRevision)
    {
        // Some custom endpoints embed secrets. Cache only endpoints we can identify without them.
        var endpoint = Endpoint;
        var model = Model;
        if (string.IsNullOrWhiteSpace(model) || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return null;

        var format = DetectedFormat;
        return (model, System.Text.Json.JsonSerializer.Serialize(new
        {
            Provider = GetType().Name, Endpoint = endpoint, Format = format, Profile = profileRevision,
            Temperature = GetEffectiveTemperature(format), ReasoningEffort = GetReasoningEffort(format),
            SystemPrompt = GetTranslationSystemPrompt(request),
        }));
    }

    /// <summary>
    /// Build chat messages for grammar correction request.
    /// Override to customize prompts.
    /// </summary>
    protected virtual List<ChatMessage> BuildGrammarCorrectionMessages(GrammarCorrectionRequest request)
    {
        return new List<ChatMessage>
        {
            new(ChatRole.System, GrammarCorrectionPromptResources.GetSystemPrompt(request.IncludeExplanations)),
            new(ChatRole.User, GrammarCorrectionPromptResources.BuildUserPrompt(request))
        };
    }

    /// <summary>
    /// Hook for subclasses to add custom headers or modify the HTTP request
    /// before it is sent. Called after Authorization header is set.
    /// </summary>
    protected virtual void ConfigureHttpRequest(HttpRequestMessage request) { }

    /// <summary>
    /// Allows provider-specific model compatibility adjustments before the
    /// request body is serialized.
    /// </summary>
    protected virtual double GetEffectiveTemperature(OpenAIApiFormat format) => Temperature;

    protected virtual string? GetReasoningEffort(OpenAIApiFormat format) => ResponsesReasoningEffort;

    /// <summary>
    /// Validate service configuration before making API calls.
    /// </summary>
    protected virtual void ValidateConfiguration()
    {
        if (string.IsNullOrEmpty(Endpoint))
        {
            throw new TranslationException("Endpoint is not configured")
            {
                ErrorCode = TranslationErrorCode.ServiceUnavailable,
                ServiceId = ServiceId
            };
        }

        if (RequiresApiKey && string.IsNullOrEmpty(ApiKey))
        {
            throw new TranslationException("API key is required but not configured")
            {
                ErrorCode = TranslationErrorCode.InvalidApiKey,
                ServiceId = ServiceId
            };
        }
    }

    private async IAsyncEnumerable<string> SendAndParseAsync(
        IOpenAIFormatStrategy strategy,
        object requestBody,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        TranslationDiagnostics? diagnostics = null,
        bool completeResponse = false)
    {
        using var preparation = diagnostics?.Measure(TranslationDiagnosticStage.RequestPreparation);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        httpRequest.Content = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json");

        if (!string.IsNullOrEmpty(ApiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        }

        ConfigureHttpRequest(httpRequest);
        preparation?.Dispose();

        HttpResponseMessage response;
        try
        {
            using var headers = diagnostics?.Measure(TranslationDiagnosticStage.ResponseHeaders);
            response = await HttpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNetworkException(ex))
        {
            throw CreateNetworkException(ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw CreateErrorFromResponse(response.StatusCode, errorBody);
            }

            Stream stream;
            try
            {
                stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNetworkException(ex))
            {
                throw CreateNetworkException(ex);
            }

            if (completeResponse)
            {
                string text;
                try
                {
                    using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                    text = strategy.ReadResponseText(json.RootElement);
                }
                catch (Exception ex) when (IsNetworkException(ex))
                {
                    throw CreateNetworkException(ex);
                }

                yield return text;
                yield break;
            }

            await using var enumerator = strategy
                .ParseStreamAsync(stream, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (IsNetworkException(ex))
                {
                    throw CreateNetworkException(ex);
                }

                if (!hasNext)
                {
                    yield break;
                }

                yield return enumerator.Current;
            }
        }
    }

    private TranslationException CreateNetworkException(Exception ex)
    {
        return new TranslationException($"Network error: {ex.Message}", ex)
        {
            ErrorCode = TranslationErrorCode.NetworkError,
            ServiceId = ServiceId
        };
    }

    private static bool IsNetworkException(Exception ex)
    {
        return ex is HttpRequestException or IOException;
    }
}
