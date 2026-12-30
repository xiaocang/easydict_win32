using System.Text.Json;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;
using Easydict.TranslationService.Tests.Mocks;
using Xunit;

namespace Easydict.TranslationService.Tests.Services;

public class DocumentBatchTransportTests
{
    [Theory]
    [InlineData("chat/completions", """{"choices":[{"message":{"content":"bonjour"}}]}""")]
    [InlineData("responses", """{"output":[{"type":"reasoning"},{"type":"message","content":[{"type":"output_text","text":"bon"},{"type":"output_text","text":"jour"}]}]}""")]
    public async Task OpenAICompatibleBatch_UsesCompleteResponse(string path, string response)
    {
        using var handler = new MockHttpMessageHandler();
        using var client = new HttpClient(handler);
        var service = new CustomOpenAIService(client);
        service.Configure($"http://localhost:8080/v1/{path}", model: "fixture");
        handler.EnqueueJsonResponse(response);

        var result = await service.TranslateAsync(BatchRequest());

        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.False(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("bonjour", result.TranslatedText);
    }

    [Fact]
    public async Task GeminiBatch_UsesGenerateContentAndJoinsAnswerParts()
    {
        using var handler = new MockHttpMessageHandler();
        using var client = new HttpClient(handler);
        var service = new GeminiService(client);
        service.Configure("test-key");
        handler.EnqueueJsonResponse("""
            {"candidates":[{"content":{"parts":[{"thought":true,"text":"hidden"},{"text":"bon"},{"text":"jour"}]}}]}
            """);

        var result = await service.TranslateAsync(BatchRequest());

        Assert.EndsWith(":generateContent", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Equal("bonjour", result.TranslatedText);
    }

    private static TranslationRequest BatchRequest() => new()
    {
        Text = "hello",
        FromLanguage = Language.English,
        ToLanguage = Language.French,
        PreferNonStreamingResponse = true,
    };
}
