using System.Net;
using Easydict.TranslationService.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests.Services;

public class HttpRequestVersionHandlerTests
{
    [Fact]
    public async Task SendAsync_AppliesHttp2PreferenceWithLowerVersionFallbackToExplicitRequest()
    {
        var inner = new CapturingHandler();
        using var pipeline = new HttpRequestVersionHandler(
            inner,
            HttpVersion.Version20,
            HttpVersionPolicy.RequestVersionOrLower);
        using var client = new HttpClient(pipeline);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test/stream")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        inner.ObservedVersion.Should().Be(HttpVersion.Version20);
        inner.ObservedPolicy.Should().Be(HttpVersionPolicy.RequestVersionOrLower);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public Version? ObservedVersion { get; private set; }
        public HttpVersionPolicy ObservedPolicy { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            ObservedVersion = request.Version;
            ObservedPolicy = request.VersionPolicy;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
