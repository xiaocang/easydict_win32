using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Easydict.TranslationService.Models;

namespace Easydict.TranslationService.Services;

/// <summary>
/// Google Gemini translation service.
/// Uses the Gemini API with different protocol than OpenAI-compatible services.
/// </summary>
public sealed class GeminiService : BaseTranslationService, IStreamTranslationService, IGrammarCorrectionService, IServiceExecutionPolicyProvider
{
    public override bool SupportsAutomaticLanguageDirection => true;
    public ServiceExecutionPolicy ExecutionPolicy => ServiceExecutionPolicy.Default;
    private const string DefaultModel = "gemini-2.5-flash";
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta";

    /// <summary>
    /// Available Gemini models.
    /// </summary>
    public static readonly string[] AvailableModels = new[]
    {
        "gemini-2.5-flash",
        "gemini-2.5-flash-lite",
        "gemini-2.5-pro",
        "gemini-2.0-flash",
        "gemini-1.5-flash",
        "gemini-1.5-pro",
        "gemini-3-flash-preview",
        "gemini-3-pro-preview"
    };

    private string _apiKey = "";
    private string _model = DefaultModel;
    private double _temperature = 0.3;

    internal (string Model, string Settings) GetDocumentCacheIdentity(string? profileRevision) =>
        (_model, JsonSerializer.Serialize(new { Provider = ServiceId, BaseUrl, Temperature = _temperature, Profile = profileRevision }));

    public GeminiService(HttpClient httpClient) : base(httpClient) { }

    public override string ServiceId => "gemini";
    public override string DisplayName => "Gemini";
    public override bool RequiresApiKey => true;
    public override bool IsConfigured => !string.IsNullOrEmpty(_apiKey);
    public override IReadOnlyList<Language> SupportedLanguages => BaseOpenAIService.OpenAILanguages;

    /// <summary>
    /// This is a streaming service.
    /// </summary>
    public bool IsStreaming => true;

    /// <summary>
    /// Configure the Gemini service with API credentials and options.
    /// </summary>
    /// <param name="apiKey">Google AI API key.</param>
    /// <param name="model">Optional model name.</param>
    /// <param name="temperature">Optional temperature (0.0-2.0).</param>
    public void Configure(string apiKey, string? model = null, double? temperature = null)
    {
        _apiKey = apiKey ?? "";
        if (!string.IsNullOrEmpty(model)) _model = model;
        if (temperature.HasValue) _temperature = Math.Clamp(temperature.Value, 0.0, 2.0);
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
    /// Stream translate text using Gemini API.
    /// </summary>
    public async IAsyncEnumerable<string> TranslateStreamAsync(
        TranslationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var preparation = request.Diagnostics?.Measure(TranslationDiagnosticStage.PromptPreparation);
        ValidateConfiguration();

        var sourceLangName = request.FromLanguage == Language.Auto
            ? "the detected language"
            : request.FromLanguage.GetDisplayName();
        var targetLangName = request.ToLanguage.GetDisplayName();

        var userPrompt = request.AutomaticDirection is { } direction
            ? $"{direction.BuildInstruction()}\n\nSource text: \"\"\"{request.Text}\"\"\""
            : $"Translate the following {sourceLangName} text into {targetLangName} text: \"\"\"{request.Text}\"\"\"";

        // Build Gemini-specific request body
        var requestBody = new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text = userPrompt } }
                }
            },
            systemInstruction = new
            {
                parts = new[]
                {
                    new
                    {
                        text = string.IsNullOrWhiteSpace(request.CustomPrompt)
                            ? BaseOpenAIService.TranslationSystemPrompt
                            : $"{BaseOpenAIService.TranslationSystemPrompt}\n\nAdditional instructions: {request.CustomPrompt}"
                    }
                }
            },
            generationConfig = BuildGenerationConfig()
        };

        // Gemini uses API key as query parameter, not header
        // alt=sse enables Server-Sent Events format for proper streaming
        var endpoint = request.PreferNonStreamingResponse
            ? $"{BaseUrl}/models/{_model}:generateContent?key={_apiKey}"
            : $"{BaseUrl}/models/{_model}:streamGenerateContent?alt=sse&key={_apiKey}";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
        httpRequest.Content = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json");

        preparation?.Dispose();
        HttpResponseMessage response;
        try
        {
            using var headers = request.Diagnostics?.Measure(TranslationDiagnosticStage.ResponseHeaders);
            response = await HttpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new TranslationException($"Network error: {ex.Message}", ex)
            {
                ErrorCode = TranslationErrorCode.NetworkError,
                ServiceId = ServiceId
            };
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw CreateErrorFromResponse(response.StatusCode, errorBody);
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            if (request.PreferNonStreamingResponse)
            {
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (json.RootElement.TryGetProperty("candidates", out var candidates) &&
                    candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0 &&
                    candidates[0].TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    yield return string.Concat(parts.EnumerateArray()
                        .Where(part => !part.TryGetProperty("thought", out var thought) || thought.ValueKind != JsonValueKind.True)
                        .Select(part => part.TryGetProperty("text", out var text) ? text.GetString() : null));
                }

                yield break;
            }

            await foreach (var chunk in ParseGeminiStreamAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
    }

    /// <summary>
    /// Parse Gemini streaming response.
    /// Gemini uses a different SSE format than OpenAI.
    /// </summary>
    private static async IAsyncEnumerable<string> ParseGeminiStreamAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream);


        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            // Gemini streams JSON objects, sometimes prefixed with "data: "
            if (line.StartsWith("data: "))
            {
                line = line[6..];
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            // Skip [DONE] marker if present
            if (line == "[DONE]") break;

            // Try to parse as JSON
            string? text = null;
            try
            {
                using var doc = JsonDocument.Parse(line);

                // Gemini response format: candidates[0].content.parts[0].text
                if (doc.RootElement.TryGetProperty("candidates", out var candidates) &&
                    candidates.ValueKind == JsonValueKind.Array &&
                    candidates.GetArrayLength() > 0)
                {
                    var firstCandidate = candidates[0];
                    if (firstCandidate.TryGetProperty("content", out var content) &&
                        content.TryGetProperty("parts", out var parts) &&
                        parts.ValueKind == JsonValueKind.Array &&
                        parts.GetArrayLength() > 0)
                    {
                        var firstPart = parts[0];
                        if (firstPart.TryGetProperty("text", out var textElement))
                        {
                            text = textElement.GetString();
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Not valid JSON, skip
                continue;
            }

            if (!string.IsNullOrEmpty(text))
            {
                yield return text;
            }
        }
    }

    /// <summary>
    /// Stream grammar correction output using Gemini API.
    /// </summary>
    public async IAsyncEnumerable<string> CorrectGrammarStreamAsync(
        GrammarCorrectionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var preparation = request.Diagnostics?.Measure(TranslationDiagnosticStage.PromptPreparation);
        ValidateConfiguration();

        var requestBody = new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text = GrammarCorrectionPromptResources.BuildUserPrompt(request) } }
                }
            },
            systemInstruction = new
            {
                parts = new[] { new { text = GrammarCorrectionPromptResources.GetSystemPrompt(request.IncludeExplanations) } }
            },
            generationConfig = BuildGenerationConfig()
        };

        var endpoint = $"{BaseUrl}/models/{_model}:streamGenerateContent?alt=sse&key={_apiKey}";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
        httpRequest.Content = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json");

        preparation?.Dispose();
        HttpResponseMessage response;
        try
        {
            using var headers = request.Diagnostics?.Measure(TranslationDiagnosticStage.ResponseHeaders);
            response = await HttpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new TranslationException($"Network error: {ex.Message}", ex)
            {
                ErrorCode = TranslationErrorCode.NetworkError,
                ServiceId = ServiceId
            };
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw CreateErrorFromResponse(response.StatusCode, errorBody);
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var chunk in ParseGeminiStreamAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
    }

    private object BuildGenerationConfig()
    {
        // Gemini 2.5 Flash supports disabling its thinking phase. Lite already
        // defaults to no thinking; Pro and Gemini 3 use different controls, so
        // leave their request payloads untouched here.
        if (SupportsDisabledThinking(_model))
        {
            return new
            {
                temperature = _temperature,
                thinkingConfig = new { thinkingBudget = 0 }
            };
        }

        return new { temperature = _temperature };
    }

    internal static bool SupportsDisabledThinking(string model)
    {
        const string versionedModelPrefix = "gemini-2.5-flash-";
        var normalized = model.Trim();
        return string.Equals(normalized, "gemini-2.5-flash", StringComparison.OrdinalIgnoreCase)
            || (normalized.StartsWith(versionedModelPrefix, StringComparison.OrdinalIgnoreCase)
                && normalized.Length > versionedModelPrefix.Length
                && char.IsAsciiDigit(normalized[versionedModelPrefix.Length]));
    }

    private void ValidateConfiguration()
    {
        if (string.IsNullOrEmpty(_apiKey))
        {
            throw new TranslationException("API key is required but not configured")
            {
                ErrorCode = TranslationErrorCode.InvalidApiKey,
                ServiceId = ServiceId
            };
        }
    }

}
