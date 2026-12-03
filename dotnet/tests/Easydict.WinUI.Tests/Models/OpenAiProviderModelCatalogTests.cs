using System.Net;
using System.Text;
using Easydict.TranslationService.Services.ModelCatalog;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Models;

/// <summary>
/// Covers the OpenAI provider's catalog wiring from the settings-facing side: the provider must
/// advertise model listing (so the editor renders a refresh path), a profile-created service must
/// fetch from its own endpoint's sibling <c>/models</c> URL, and the official-vs-custom filtering
/// boundary must survive the round trip through the profile factory.
/// </summary>
public class OpenAiProviderModelCatalogTests
{
    private static AiServiceProfile OpenAiProfile(string endpoint) => new()
    {
        ProfileId = Guid.NewGuid().ToString("N"),
        ServiceId = $"ai-profile:{Guid.NewGuid():N}",
        ProviderType = "openai",
        Name = "OpenAI test",
        Configuration = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["endpoint"] = endpoint,
            ["model"] = "gpt-6-luna",
        },
    };

    [Fact]
    public void OpenAiProvider_SupportsModelListing_AndSeedListContainsDefaultModel()
    {
        var provider = AiProviderCatalog.All.Single(item => item.Id == "openai");
        var modelField = provider.Fields.Single(field => field.Id == "model");

        provider.SupportsModelListing.Should().BeTrue();
        modelField.Options.Should().Contain("gpt-6-luna",
            "the offline seed list is what the dropdown shows before any refresh succeeds");
    }

    [Fact]
    public async Task FetchModelsAsync_UsesProfileEndpointSiblingModelsUrl()
    {
        using var handler = new CatalogHandler("""{"data":[{"id":"house-model"},{"id":"text-embedding-3-small"}]}""");
        using var client = new HttpClient(handler);
        var service = AiProfileTranslationServiceFactory.Create(
            OpenAiProfile("https://gateway.example/v1/chat/completions"), _ => null, client);

        var catalog = service.Should().BeAssignableTo<IModelCatalogProvider>().Which;
        var models = await catalog.FetchModelsAsync();

        handler.RequestedUris.Should().ContainSingle()
            .Which.Should().Be("https://gateway.example/v1/models");
        models.Select(model => model.Id).Should().BeEquivalentTo("house-model", "text-embedding-3-small");
    }

    [Fact]
    public async Task FetchModelsAsync_FiltersNonChatModels_OnlyOnOfficialEndpoint()
    {
        using var officialHandler = new CatalogHandler(
            """{"data":[{"id":"gpt-6-luna"},{"id":"text-embedding-3-small"},{"id":"whisper-1"}]}""");
        using var officialClient = new HttpClient(officialHandler);
        var officialService = AiProfileTranslationServiceFactory.Create(
            OpenAiProfile("https://api.openai.com/v1/responses"), _ => null, officialClient);

        var officialModels = await ((IModelCatalogProvider)officialService).FetchModelsAsync();

        officialModels.Select(model => model.Id).Should().Equal("gpt-6-luna");
    }

    private sealed class CatalogHandler(string json) : HttpMessageHandler
    {
        public List<string> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}

