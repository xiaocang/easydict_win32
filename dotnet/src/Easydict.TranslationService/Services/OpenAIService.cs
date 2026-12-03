using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services.ModelCatalog;

namespace Easydict.TranslationService.Services;

/// <summary>
/// OpenAI translation service. 
/// Defaults to the Responses API endpoint; auto-detects format if the user
/// configures a custom URL (e.g. Chat Completions for legacy or proxy setups).
/// Requires API key from user settings.
/// </summary>
public sealed class OpenAIService : BaseOpenAIService, IModelCatalogProvider
{
    public const string DefaultEndpoint = "https://api.openai.com/v1/responses";
    public const string LegacyChatCompletionsEndpoint = "https://api.openai.com/v1/chat/completions";
    public const string DefaultModel = "gpt-6-luna";

    /// <summary>
    /// Host whose catalog is OpenAI's own. Only this host is filtered down to chat models; a
    /// user-supplied endpoint may serve anything under any id, so its list is shown untouched.
    /// </summary>
    private const string OfficialHost = "api.openai.com";

    /// <summary>
    /// Suggested OpenAI models for translation, biased toward the cheap "mini"
    /// tier of recent generations. This is the offline seed list: it must contain
    /// <see cref="DefaultModel"/> so the default stays selectable without a network call.
    /// </summary>
    public static readonly string[] AvailableModels = new[]
    {
        "gpt-6-luna",
        "gpt-5.1",
        "gpt-5-mini",
        "gpt-5-nano",
        "gpt-5",
        "gpt-4.1-mini",
        "gpt-4.1-nano",
        "gpt-4o-mini",
        "gpt-4o",
    };

    /// <summary>
    /// Model-id fragments that identify a model which cannot serve a chat completion on
    /// OpenAI's own catalog (embeddings, speech, transcription, image, moderation, video).
    /// Applied only to <see cref="OfficialHost"/>; see <see cref="FilterOfficialCatalog"/>.
    /// </summary>
    private static readonly string[] NonChatModelFragments = new[]
    {
        "embedding",
        "tts",
        "whisper",
        "transcribe",
        "dall-e",
        "moderation",
        "image",
        "audio",
        "sora",
        "realtime",
    };

    private string _endpoint = DefaultEndpoint;
    private string _apiKey = "";
    private string _model = DefaultModel;
    private double _temperature = 0.3;

    public OpenAIService(HttpClient httpClient) : base(httpClient) { }

    public override string ServiceId => "openai";
    public override string DisplayName => "OpenAI";
    public override bool RequiresApiKey => true;
    public override bool IsConfigured => !string.IsNullOrEmpty(_apiKey);
    public override IReadOnlyList<Language> SupportedLanguages => OpenAILanguages;

    public override string Endpoint => _endpoint;
    public override string ApiKey => _apiKey;
    public override string Model => _model;
    public override double Temperature => _temperature;
    protected override string? ResponsesReasoningEffort => GetResponsesReasoningEffort(_model);

    /// <summary>
    /// The model list endpoint that pairs with the configured completion endpoint: the
    /// completion route (<c>/responses</c> or <c>/chat/completions</c>) is replaced by
    /// <c>/models</c> on the same base. Derived from the live endpoint rather than hardcoded,
    /// so a proxy or gateway configured for completions also serves its own catalog.
    /// </summary>
    public string ModelsEndpoint => DeriveModelsEndpoint(_endpoint);

    /// <summary>
    /// Fetch the live model catalog from <see cref="ModelsEndpoint"/>. When the endpoint is
    /// OpenAI's own, the list is filtered to models that can serve a chat completion; a
    /// user-supplied endpoint is returned as-is, because its ids need not follow OpenAI naming.
    /// </summary>
    public async Task<IReadOnlyList<ModelCatalogEntry>> FetchModelsAsync(
        CancellationToken cancellationToken = default)
    {
        var models = await OpenAiCompatibleModelCatalog.FetchAsync(
            HttpClient, ModelsEndpoint, _apiKey, cancellationToken).ConfigureAwait(false);

        return IsOfficialEndpoint(_endpoint) ? FilterOfficialCatalog(models) : models;
    }

    /// <summary>
    /// Map a completion endpoint to its sibling <c>/models</c> endpoint. A trailing
    /// <c>/responses</c> or <c>/chat/completions</c> is dropped; otherwise <c>/models</c> is
    /// appended to the given base. An empty setting means "the built-in endpoint", so the
    /// official catalog URL is used. A non-empty but unusable value throws instead of falling
    /// back: the configured API key belongs to that address, and quietly asking OpenAI for its
    /// catalog would hand the key to a host the user never chose.
    /// </summary>
    /// <exception cref="TranslationException">
    /// The value is not an absolute http(s) URL, so no catalog request is safe to send.
    /// </exception>
    public static string DeriveModelsEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return DefaultModelsEndpoint;
        }

        var trimmed = endpoint.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new TranslationException(
                $"The configured OpenAI endpoint is not a usable http(s) URL, so no model catalog was requested: {trimmed}")
            {
                ErrorCode = TranslationErrorCode.InvalidConfiguration,
            };
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        foreach (var completionSuffix in new[] { "/responses", "/chat/completions" })
        {
            if (path.EndsWith(completionSuffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^completionSuffix.Length];
                break;
            }
        }

        var builder = new UriBuilder(uri) { Path = path + "/models", Query = string.Empty, Fragment = string.Empty };
        return builder.Uri.ToString();
    }

    /// <summary>
    /// Whether <paramref name="endpoint"/> points at OpenAI's own API. This is the only signal
    /// used to decide on catalog filtering: the provider id cannot tell an official endpoint
    /// from a user's gateway, because the endpoint field accepts any URL.
    /// </summary>
    public static bool IsOfficialEndpoint(string? endpoint)
    {
        return Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri)
            && string.Equals(uri.Host, OfficialHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Drop catalog entries whose id marks them as a non-chat model (embeddings, speech, image,
    /// moderation, video). Applied only to OpenAI's own catalog; documented in
    /// <see cref="NonChatModelFragments"/>.
    /// </summary>
    public static IReadOnlyList<ModelCatalogEntry> FilterOfficialCatalog(IReadOnlyList<ModelCatalogEntry> models)
    {
        return models
            .Where(model => !NonChatModelFragments.Any(fragment =>
                model.Id.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>Unfiltered fallback catalog URL used when the endpoint cannot be parsed.</summary>
    private const string DefaultModelsEndpoint = "https://api.openai.com/v1/models";

    // Older GPT-5 reasoning models reject non-default temperature values. Keep
    // the parameter in the request, but use the API-compatible default.
    protected override double GetEffectiveTemperature(OpenAIApiFormat format)
        => IsLegacyGpt5ReasoningModel(_model)
            ? 1.0
            : Temperature;

    /// <summary>
    /// Configure the OpenAI service.
    /// </summary>
    /// <param name="apiKey">OpenAI API key (required).</param>
    /// <param name="endpoint">Custom endpoint URL (optional, defaults to OpenAI Responses API).</param>
    /// <param name="model">Model to use (optional, defaults to <see cref="DefaultModel"/>).</param>
    /// <param name="temperature">Generation temperature (optional, defaults to 0.3).</param>
    /// <param name="formatOverride">
    /// Pin the API format. <see cref="OpenAIApiFormat.Auto"/> (default) infers the
    /// format from the endpoint URL suffix (<c>/responses</c> 鈫?Responses, anything
    /// else 鈫?Chat Completions). Any other value bypasses URL inspection 鈥?the
    /// caller is responsible for ensuring the endpoint accepts the pinned format.
    /// </param>
    public void Configure(
        string apiKey,
        string? endpoint = null,
        string? model = null,
        double? temperature = null,
        OpenAIApiFormat formatOverride = OpenAIApiFormat.Auto)
    {
        _apiKey = apiKey ?? "";
        if (!string.IsNullOrEmpty(endpoint))
            _endpoint = endpoint;
        if (!string.IsNullOrEmpty(model))
            _model = model;
        if (temperature.HasValue)
            _temperature = Math.Clamp(temperature.Value, 0.0, 2.0);

        ResetFormatDetection();
        if (formatOverride != OpenAIApiFormat.Auto)
        {
            PinFormat(formatOverride);
        }
    }

    /// <summary>
    /// Reasoning effort to send to the Responses API for the given model, or null
    /// when the model has no reasoning control to set. <c>"none"</c> and
    /// <c>"minimal"</c> are the closest the GPT-5 family gets to "don't think".
    /// </summary>
    public static string? GetResponsesReasoningEffort(string model)
    {
        if (SupportsNoneReasoningEffort(model))
            return "none";

        return IsLegacyGpt5ReasoningModel(model)
            ? "minimal"
            : null;
    }

    private static bool SupportsNoneReasoningEffort(string model)
    {
        // Reasoning-capable families: gpt-5.<minor> and up (gpt-5.1+, gpt-6-luna, ...).
        // gpt-5 and the gpt-5-mini/nano tiers predate the "none" effort and are handled
        // separately by IsLegacyGpt5ReasoningModel; any "-pro" variant has no such control.
        var normalized = model.Trim().ToLowerInvariant();
        const string prefix = "gpt-";

        if (!normalized.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var suffix = normalized[prefix.Length..];
        var majorLength = 0;
        while (majorLength < suffix.Length && char.IsDigit(suffix[majorLength]))
        {
            majorLength++;
        }

        if (majorLength == 0 || !int.TryParse(suffix[..majorLength], out var majorVersion))
            return false;

        var rest = suffix[majorLength..];
        if (rest.StartsWith("-pro", StringComparison.Ordinal))
            return false;

        // Anything newer than the gpt-5 generation accepts "none" without a minor version
        // (for example the gpt-6-luna default).
        if (majorVersion > 5)
            return true;

        if (majorVersion != 5 || !rest.StartsWith(".", StringComparison.Ordinal))
            return false;

        var minorSuffix = rest[1..];
        var length = 0;
        while (length < minorSuffix.Length && char.IsDigit(minorSuffix[length]))
        {
            length++;
        }

        return length > 0
            && !minorSuffix[length..].StartsWith("-pro", StringComparison.Ordinal)
            && int.TryParse(minorSuffix[..length], out var minorVersion)
            && minorVersion >= 1;
    }

    private static bool IsLegacyGpt5ReasoningModel(string model)
    {
        var normalized = model.Trim().ToLowerInvariant();

        return normalized == "gpt-5"
            || normalized.StartsWith("gpt-5-2025-", StringComparison.Ordinal)
            || normalized == "gpt-5-mini"
            || normalized.StartsWith("gpt-5-mini-", StringComparison.Ordinal)
            || normalized == "gpt-5-nano"
            || normalized.StartsWith("gpt-5-nano-", StringComparison.Ordinal);
    }
}

