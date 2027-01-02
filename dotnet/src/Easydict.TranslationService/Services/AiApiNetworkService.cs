using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services.ModelCatalog;

namespace Easydict.TranslationService.Services;

/// <summary>
/// AI API (aiapi.network) translation service using OpenAI-compatible API. AI API is a hosted
/// API that serves models from several labs behind a single API key.
/// </summary>
public sealed class AiApiNetworkService : BaseOpenAIService, IModelCatalogProvider
{
    private const string ApiBaseUrl = "https://api.aiapi.network/v1";

    public const string DefaultModel = "glm-5.3-flash";

    /// <summary>
    /// Seed model list used before the live catalog has been fetched.
    /// </summary>
    public static readonly string[] AvailableModels = new[]
    {
        "glm-5.3-flash",
        "gpt-6.1-terra",
        "glm-5.4",
    };

    private string _apiKey = "";
    private string _model = DefaultModel;

    public AiApiNetworkService(HttpClient httpClient) : base(httpClient) { }

    public override string ServiceId => "aiapi-network";
    public override string DisplayName => "AI API (aiapi.network)";
    public override bool RequiresApiKey => true;
    public override bool IsConfigured => !string.IsNullOrEmpty(_apiKey);
    public override IReadOnlyList<Language> SupportedLanguages => OpenAILanguages;

    public override string Endpoint => ApiBaseUrl + "/chat/completions";
    public override string ApiKey => _apiKey;
    public override string Model => _model;
    public override double Temperature => 0.3;

    /// <summary>
    /// AI API's <c>/models</c> catalog endpoint.
    /// </summary>
    public string ModelsEndpoint => ApiBaseUrl + "/models";

    /// <summary>
    /// Configure the AI API service with API credentials and options.
    /// </summary>
    /// <param name="apiKey">AI API key.</param>
    /// <param name="model">Optional model name.</param>
    public void Configure(string apiKey, string? model = null)
    {
        _apiKey = apiKey ?? "";
        if (!string.IsNullOrEmpty(model)) _model = model;
    }

    /// <summary>
    /// Fetch AI API's live model catalog.
    /// </summary>
    public Task<IReadOnlyList<ModelCatalogEntry>> FetchModelsAsync(CancellationToken cancellationToken = default)
    {
        return OpenAiCompatibleModelCatalog.FetchAsync(HttpClient, ModelsEndpoint, _apiKey, cancellationToken);
    }
}
