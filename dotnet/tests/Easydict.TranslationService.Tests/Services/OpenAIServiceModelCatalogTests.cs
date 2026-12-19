using System.Net;
using Easydict.TranslationService.Services;
using Easydict.TranslationService.Services.ModelCatalog;
using Easydict.TranslationService.Tests.Mocks;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests.Services;

/// <summary>
/// Tests for OpenAI's live model catalog: endpoint derivation from the configured completion
/// endpoint, the official-vs-custom filtering boundary, and the fetch path itself.
/// </summary>
public class OpenAIServiceModelCatalogTests
{
    private readonly MockHttpMessageHandler _mockHandler;
    private readonly HttpClient _httpClient;

    private readonly OpenAIService _service;

    public OpenAIServiceModelCatalogTests()
    {
        _mockHandler = new MockHttpMessageHandler();
        _httpClient = new HttpClient(_mockHandler);
        _service = new OpenAIService(_httpClient);
    }

    [Fact]
    public void DefaultModel_IsPresentInSeedList()
    {
        // The offline seed list must contain the default, otherwise the dropdown cannot show
        // the model the app is actually configured to use until a refresh succeeds.
        OpenAIService.AvailableModels.Should().Contain(OpenAIService.DefaultModel);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1/responses", "https://api.openai.com/v1/models")]
    [InlineData("https://api.openai.com/v1/chat/completions", "https://api.openai.com/v1/models")]
    [InlineData("https://api.openai.com/v1/responses/", "https://api.openai.com/v1/models")]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/models")]
    [InlineData("https://gateway.example/v1/chat/completions", "https://gateway.example/v1/models")]
    public void DeriveModelsEndpoint_ReplacesCompletionRouteWithModels(string endpoint, string expected)
    {
        OpenAIService.DeriveModelsEndpoint(endpoint).Should().Be(expected);
    }

    [Fact]
    public void DeriveModelsEndpoint_UsesOfficialCatalog_WhenEndpointIsEmpty()
    {
        // Empty means "the built-in endpoint", so the official catalog is the right target.
        OpenAIService.DeriveModelsEndpoint("").Should().Be("https://api.openai.com/v1/models");
        OpenAIService.DeriveModelsEndpoint("   ").Should().Be("https://api.openai.com/v1/models");
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://api.openai.com/v1/responses")]
    [InlineData("/relative/v1/responses")]
    public void DeriveModelsEndpoint_ThrowsForNonEmptyUnusableEndpoint(string endpoint)
    {
        // Falling back to api.openai.com here would send a key that belongs to the configured
        // address to OpenAI, so the endpoint must fail loudly instead.
        var act = () => OpenAIService.DeriveModelsEndpoint(endpoint);

        act.Should().Throw<TranslationException>()
            .Where(ex => ex.ErrorCode == TranslationErrorCode.InvalidConfiguration);
    }

    [Fact]
    public async Task FetchModelsAsync_SendsNoRequest_WhenConfiguredEndpointIsUnusable()
    {
        _service.Configure("gateway-secret", "gateway.internal/v1/chat/completions", OpenAIService.DefaultModel);

        var act = async () => await _service.FetchModelsAsync();

        await act.Should().ThrowAsync<TranslationException>()
            .Where(ex => ex.ErrorCode == TranslationErrorCode.InvalidConfiguration);
        _mockHandler.Requests.Should().BeEmpty("the configured key must not leave the machine");
    }

    [Theory]
    [InlineData("https://api.openai.com/v1/responses", true)]
    [InlineData("https://API.OPENAI.COM/v1/chat/completions", true)]
    [InlineData("https://gateway.example/v1/chat/completions", false)]
    [InlineData("https://api.openai.com.evil.example/v1", false)]
    [InlineData(null, false)]
    public void IsOfficialEndpoint_ComparesHostOnly(string? endpoint, bool expected)
    {
        OpenAIService.IsOfficialEndpoint(endpoint).Should().Be(expected);
    }

    [Fact]
    public void FilterOfficialCatalog_DropsNonChatModels_AndKeepsChatModels()
    {
        var models = new List<ModelCatalogEntry>
        {
            new("gpt-6-luna", null, false, null),
            new("gpt-5.4", null, false, null),
            new("text-embedding-3-large", null, false, null),
            new("tts-1-hd", null, false, null),
            new("whisper-1", null, false, null),
            new("gpt-4o-mini-transcribe", null, false, null),
            new("dall-e-3", null, false, null),
            new("omni-moderation-latest", null, false, null),
            new("gpt-image-1", null, false, null),
            new("gpt-4o-audio-preview", null, false, null),
            new("sora-2", null, false, null),
            new("gpt-4o-realtime-preview", null, false, null),
        };

        var filtered = OpenAIService.FilterOfficialCatalog(models);

        filtered.Select(m => m.Id).Should().Equal("gpt-6-luna", "gpt-5.4");
    }

    [Fact]
    public async Task FetchModelsAsync_UsesDerivedCatalogUrl_AndSendsBearerToken()
    {
        _service.Configure("sk-test", "https://api.openai.com/v1/responses", OpenAIService.DefaultModel);
        _mockHandler.EnqueueJsonResponse("""{"data":[{"id":"gpt-6-luna"},{"id":"gpt-5.4"}]}""");

        var models = await _service.FetchModelsAsync();

        _mockHandler.Requests.Should().ContainSingle();
        _mockHandler.LastRequest!.RequestUri!.ToString().Should().Be("https://api.openai.com/v1/models");
        _mockHandler.LastRequest.Headers.Authorization!.Scheme.Should().Be("Bearer");
        _mockHandler.LastRequest.Headers.Authorization.Parameter.Should().Be("sk-test");
        models.Select(m => m.Id).Should().Equal("gpt-5.4", "gpt-6-luna");
    }

    [Fact]
    public async Task FetchModelsAsync_FiltersNonChatModels_OnOfficialEndpoint()
    {
        _service.Configure("sk-test", "https://api.openai.com/v1/responses", OpenAIService.DefaultModel);
        _mockHandler.EnqueueJsonResponse(
            """{"data":[{"id":"gpt-6-luna"},{"id":"text-embedding-3-small"},{"id":"tts-1"}]}""");

        var models = await _service.FetchModelsAsync();

        models.Select(m => m.Id).Should().Equal("gpt-6-luna");
    }

    [Fact]
    public async Task FetchModelsAsync_DoesNotFilterOnCustomEndpoint()
    {
        // A user-supplied gateway may serve anything under any id; filtering by OpenAI naming
        // rules there would hide models that actually work.
        _service.Configure("test-key", "https://gateway.example/v1/chat/completions", OpenAIService.DefaultModel);
        _mockHandler.EnqueueJsonResponse(
            """{"data":[{"id":"my-embedding-model"},{"id":"local-tts"},{"id":"house-model"},{"id":"gpt-4o"},{"id":"gpt-4o-mini"},{"id":"gpt-4.1"},{"id":"gpt-4.1-mini"},{"id":"gpt-4o-mini-2024-07-18"}]}""");

        var models = await _service.FetchModelsAsync();

        _mockHandler.LastRequest!.RequestUri!.ToString().Should().Be("https://gateway.example/v1/models");
        models.Select(m => m.Id).Should().Equal(
            "gpt-4.1", "gpt-4.1-mini", "gpt-4o", "gpt-4o-mini", "gpt-4o-mini-2024-07-18",
            "house-model", "local-tts", "my-embedding-model");
    }

    [Fact]
    public async Task FetchModelsAsync_ThrowsWhenResponseIs200ButNotJson()
    {
        // Observed in the field: a proxy answers 200 with a short non-JSON body. It must surface
        // as a failure the Settings refresh can fall back from, never as an empty catalog.
        _service.Configure("sk-test", "https://api.openai.com/v1/responses", OpenAIService.DefaultModel);
        _mockHandler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("OK", System.Text.Encoding.UTF8, "text/plain"),
        });

        var act = async () => await _service.FetchModelsAsync();

        await act.Should().ThrowAsync<TranslationException>()
            .Where(ex => ex.ErrorCode == TranslationErrorCode.InvalidResponse);
    }

    [Fact]
    public async Task FetchModelsAsync_ThrowsInvalidApiKey_OnUnauthorized()
    {
        _service.Configure("bad-key", "https://api.openai.com/v1/responses", OpenAIService.DefaultModel);
        _mockHandler.EnqueueErrorResponse(HttpStatusCode.Unauthorized, "invalid key");

        var act = async () => await _service.FetchModelsAsync();

        await act.Should().ThrowAsync<TranslationException>()
            .Where(ex => ex.ErrorCode == TranslationErrorCode.InvalidApiKey);
    }

}
