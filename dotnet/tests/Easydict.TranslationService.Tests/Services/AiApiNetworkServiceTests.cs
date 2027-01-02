using Easydict.TranslationService.Services;
using Easydict.TranslationService.Tests.Mocks;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests.Services;

/// <summary>
/// Tests for AiApiNetworkService specific behavior.
/// </summary>
public class AiApiNetworkServiceTests
{
    private readonly AiApiNetworkService _service = new(new HttpClient(new MockHttpMessageHandler()));

    [Fact]
    public void DefaultConfiguration_UsesAiApiEndpoints()
    {
        _service.ServiceId.Should().Be("aiapi-network");
        _service.Endpoint.Should().Be("https://api.aiapi.network/v1/chat/completions");
        _service.ModelsEndpoint.Should().Be("https://api.aiapi.network/v1/models");
        _service.Model.Should().Be("glm-5.3-flash");
    }

    [Fact]
    public void IsConfigured_OnlyWithApiKey()
    {
        _service.RequiresApiKey.Should().BeTrue();
        _service.IsConfigured.Should().BeFalse();

        _service.Configure("test-key", model: "gpt-6.1-terra");

        _service.IsConfigured.Should().BeTrue();
        _service.Model.Should().Be("gpt-6.1-terra");
    }
}
