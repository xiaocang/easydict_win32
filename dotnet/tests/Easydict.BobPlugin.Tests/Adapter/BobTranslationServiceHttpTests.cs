using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using FluentAssertions;
using Xunit;

namespace Easydict.BobPlugin.Tests.Adapter;

/// <summary>
/// Covers <c>$http</c>: what the plugin sends, what it gets back, and what the host refuses.
/// </summary>
public class BobTranslationServiceHttpTests
{
    [Fact]
    public async Task PostSendsAJsonBodyAndTheHandlerSeesTheParsedResponse()
    {
        using var fixture = PluginFixture.Create("http-post");
        fixture.Http.EnqueueJson("""{"translation":"你好"}""");

        var result = await fixture.Service().TranslateAsync(PluginFixture.Request("hello"));

        result.TranslatedText.Should().Be("你好");

        var request = fixture.Http.Requests.Should().ContainSingle().Which;
        request.Method.Should().Be("POST");
        request.Url.Should().Be("https://plugin.invalid/translate");
        request.Headers.Should().ContainKey("X-Test").WhoseValue.Should().Be("yes");
        request.Headers["Content-Type"].Should().StartWith("application/json");
        request.Body.Should().Be("""{"text":"hello","to":"zh-Hans"}""");
    }

    [Fact]
    public async Task ANetworkFailureReachesThePluginAsAnError()
    {
        using var fixture = PluginFixture.Create("http-post");
        fixture.Http.EnqueueFailure("connection refused");

        var act = async () => await fixture.Service().TranslateAsync(PluginFixture.Request());

        var exception = (await act.Should().ThrowAsync<TranslationException>()).Which;
        exception.ErrorCode.Should().Be(TranslationErrorCode.NetworkError);
        exception.Message.Should().Contain("connection refused");
    }

    [Fact]
    public async Task ThePromiseFormWorksFromAnAsyncTranslate()
    {
        using var fixture = PluginFixture.Create("http-promise");
        fixture.Http.EnqueueJson("""{"translation":"bonjour"}""");

        var result = await fixture.Service().TranslateAsync(PluginFixture.Request("hello"));

        result.TranslatedText.Split('\n').Should().Equal("bonjour", "status=200");
        fixture.Http.Requests.Should().ContainSingle()
            .Which.Url.Should().Be("https://plugin.invalid/translate?q=hello");
    }

    [Fact]
    public async Task QueryParametersAreUrlEncoded()
    {
        using var fixture = PluginFixture.Create("http-promise");
        fixture.Http.EnqueueJson("""{"translation":"x"}""");

        await fixture.Service().TranslateAsync(PluginFixture.Request("a b&c=d"));

        fixture.Http.Requests.Should().ContainSingle()
            .Which.Url.Should().Be("https://plugin.invalid/translate?q=a%20b%26c%3Dd");
    }

    [Fact]
    public async Task StreamedChunksReachThePluginAndBecomeSnapshots()
    {
        using var fixture = PluginFixture.Create("http-stream");
        fixture.Http.EnqueueText("chunked body");

        var updates = new List<TranslationStreamUpdate>();
        await foreach (var update in fixture.Service().TranslateStreamUpdatesAsync(PluginFixture.Request()))
        {
            updates.Add(update);
        }

        updates.OfType<TranslationStreamUpdate.TextSnapshot>().Should().NotBeEmpty();
        updates.OfType<TranslationStreamUpdate.TextSnapshot>().Last().Text.Should().Be("chunked body");
        updates.OfType<TranslationStreamUpdate.Completed>().Should().ContainSingle()
            .Which.Result.TranslatedText.Should().Be("chunked body");
    }

    [Fact]
    public async Task StreamedRawDataRemainsAvailableAfterTheRequestCompletes()
    {
        using var fixture = PluginFixture.Create("http-stream-raw");
        fixture.Http.EnqueueText("chunked body");
        var service = fixture.Service();

        var result = await service.TranslateAsync(PluginFixture.Request());
        var retainedResult = await service.TranslateAsync(
            PluginFixture.Request("read-retained-chunk", from: Language.Auto));

        result.TranslatedText.Should().Be("chunked body");
        retainedResult.TranslatedText.Should().Be("chunked body");
        fixture.Http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task StreamedRawDataRemainsAvailableWhenCallIsCancelledAfterChunkDelivery()
    {
        using var fixture = PluginFixture.Create("http-stream-raw");
        fixture.Http.EnqueueText("chunked body");
        var holdRequestCancelled = new TaskCompletionSource<bool>();
        fixture.Http.EnqueueHang(holdRequestCancelled);
        var service = fixture.Service();
        using var cts = new CancellationTokenSource();

        var pendingTranslation = service.TranslateAsync(
            PluginFixture.Request("cancel-after-stream"),
            cts.Token);

        var deadline = Environment.TickCount64 + 5_000;
        while (fixture.Http.Requests.Count < 2 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
        }

        fixture.Http.Requests.Should().HaveCount(2);
        cts.Cancel();

        var act = async () => await pendingTranslation;
        await act.Should().ThrowAsync<OperationCanceledException>();

        var cancelled = await Task.WhenAny(holdRequestCancelled.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        cancelled.Should().Be(holdRequestCancelled.Task);

        var retainedResult = await service.TranslateAsync(
            PluginFixture.Request("read-retained-chunk", from: Language.Auto));

        retainedResult.TranslatedText.Should().Be("chunked body");
    }

    [Fact]
    public async Task CancellingTheCallAlsoCancelsAFollowUpRequestMadeAfterAnAwait()
    {
        // A second $http call issued from inside an async translate()'s own continuation (after the
        // first await resumes) must still carry that call's id, so the host can link and cancel it
        // - not just the request made during the initial synchronous invocation.
        using var fixture = PluginFixture.Create("http-chain");
        fixture.Http.EnqueueJson("""{"translation":"first"}""");
        var secondRequestCancelled = new TaskCompletionSource<bool>();
        fixture.Http.EnqueueHang(secondRequestCancelled);

        var service = fixture.Service();
        using var cts = new CancellationTokenSource();
        var query = service.TranslateAsync(PluginFixture.Request(), cts.Token);

        await PluginFixture.WaitForLogAsync(service, "sending second request");

        var deadline = Environment.TickCount64 + 5_000;
        while (fixture.Http.Requests.Count < 2 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10);
        }
        fixture.Http.Requests.Should().HaveCount(2, "the plugin's second $http call must have reached the host before we cancel");

        cts.Cancel();

        try
        {
            await query;
        }
        catch (OperationCanceledException)
        {
        }

        var completed = await Task.WhenAny(secondRequestCancelled.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        completed.Should().Be(secondRequestCancelled.Task,
            "the second request's own cancellation token must fire too, proving it was linked to the call - " +
            "not just the overall call's completion racing ahead independently of it");
    }

    [Fact]
    public async Task NonHttpUrlsAreRefusedWithoutReachingTheNetwork()
    {
        using var fixture = PluginFixture.Create("http-badurl");

        var act = async () => await fixture.Service().TranslateAsync(PluginFixture.Request());

        var exception = (await act.Should().ThrowAsync<TranslationException>()).Which;
        exception.Message.Should().Contain("http(s)");
        fixture.Http.Requests.Should().BeEmpty();
    }
}
