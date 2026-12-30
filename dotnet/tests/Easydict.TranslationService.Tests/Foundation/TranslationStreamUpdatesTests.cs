using System.Text;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Streaming;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests.Foundation;

public class TranslationStreamUpdatesTests : IDisposable
{
    private readonly TranslationManager _manager = new();

    private static TranslationRequest Request(
        bool bypassCache = false,
        bool skipResultPostProcessing = false) => new()
    {
        Text = "hello",
        FromLanguage = Language.English,
        ToLanguage = Language.SimplifiedChinese,
        BypassCache = bypassCache,
        SkipResultPostProcessing = skipResultPostProcessing
    };

    private static TranslationResult Completed(string text, TranslationResultKind kind = TranslationResultKind.Success) => new()
    {
        TranslatedText = text,
        OriginalText = "hello",
        ServiceName = "Rich",
        ResultKind = kind,
        InfoMessage = kind == TranslationResultKind.NoResult ? "nothing" : null
    };

    private async Task<List<TranslationStreamUpdate>> CollectAsync(string serviceId, TranslationRequest? request = null)
    {
        var list = new List<TranslationStreamUpdate>();
        await foreach (var u in _manager.TranslateStreamUpdatesAsync(request ?? Request(), serviceId: serviceId))
        {
            list.Add(u);
        }

        return list;
    }

    [Fact]
    public async Task LegacyStreamingService_IsWrappedAsDeltas()
    {
        _manager.RegisterService(new LegacyStreamTestService("legacy", "你", "好"));

        var updates = await CollectAsync("legacy");

        updates.Should().AllBeOfType<TranslationStreamUpdate.TextDelta>();
        updates.Cast<TranslationStreamUpdate.TextDelta>().Select(d => d.Text).Should().Equal("你", "好");
    }

    [Fact]
    public async Task RichService_IsPassedThroughIncludingCompleted()
    {
        var scripted = new TranslationStreamUpdate[]
        {
            new TranslationStreamUpdate.TextSnapshot("你"),
            new TranslationStreamUpdate.TextSnapshot("你好"),
            new TranslationStreamUpdate.Completed(Completed("你好"))
        };
        _manager.RegisterService(new RichStreamTestService("rich", scripted));

        var updates = await CollectAsync("rich");

        updates.Should().HaveCount(3);
        updates[2].Should().BeOfType<TranslationStreamUpdate.Completed>()
            .Which.Result.TranslatedText.Should().Be("你好");
    }

    [Fact]
    public async Task RichService_NoResultCompletion_IsDeliveredWithEmptyText()
    {
        var scripted = new TranslationStreamUpdate[] { new TranslationStreamUpdate.Completed(Completed("", TranslationResultKind.NoResult)) };
        _manager.RegisterService(new RichStreamTestService("rich-none", scripted));

        var updates = await CollectAsync("rich-none");

        var done = updates.Should().ContainSingle().Which.Should().BeOfType<TranslationStreamUpdate.Completed>().Which;
        done.Result.ResultKind.Should().Be(TranslationResultKind.NoResult);
        done.Result.TranslatedText.Should().BeEmpty();
    }

    [Fact]
    public async Task NonStreamingService_YieldsSingleCompleted()
    {
        _manager.RegisterService(new PolicyTestService("plain"));

        var updates = await CollectAsync("plain");

        updates.Should().ContainSingle().Which.Should().BeOfType<TranslationStreamUpdate.Completed>()
            .Which.Result.TranslatedText.Should().Be("Translated: hello");
    }

    [Fact]
    public async Task RichService_ConservativePolicy_IsExecutedEveryTime()
    {
        var service = new RichStreamTestService("rich-nocache",
            new TranslationStreamUpdate[] { new TranslationStreamUpdate.Completed(Completed("x")) });
        _manager.RegisterService(service);

        await CollectAsync("rich-nocache");
        var second = await CollectAsync("rich-nocache");

        service.StreamCallCount.Should().Be(2);
        second.OfType<TranslationStreamUpdate.Completed>().Single().Result.FromCache.Should().BeFalse();
    }

    [Fact]
    public async Task RichService_CachingPolicy_ServesSecondCallFromCache()
    {
        var service = new RichStreamTestService("rich-cache",
            new TranslationStreamUpdate[] { new TranslationStreamUpdate.TextSnapshot("x"), new TranslationStreamUpdate.Completed(Completed("x")) },
            ServiceExecutionPolicy.Default);
        _manager.RegisterService(service);

        await CollectAsync("rich-cache");
        var second = await CollectAsync("rich-cache");

        service.StreamCallCount.Should().Be(1);
        second.Should().ContainSingle().Which.Should().BeOfType<TranslationStreamUpdate.Completed>()
            .Which.Result.FromCache.Should().BeTrue();
    }

    [Fact]
    public async Task RichService_EmptySuccessfulCompletion_IsNotCached()
    {
        var service = new RichStreamTestService(
            "rich-empty-success",
            new TranslationStreamUpdate[] { new TranslationStreamUpdate.Completed(Completed("")) },
            ServiceExecutionPolicy.Default);
        _manager.RegisterService(service);

        var first = await CollectAsync("rich-empty-success");
        var second = await CollectAsync("rich-empty-success");

        first.OfType<TranslationStreamUpdate.Completed>().Single().Result.TranslatedText.Should().BeEmpty();
        second.OfType<TranslationStreamUpdate.Completed>().Single().Result.FromCache.Should().BeFalse();
        service.StreamCallCount.Should().Be(2);
    }

    [Fact]
    public async Task LegacyStreamingService_CachingPolicyCachesCompletedTextAndHonorsBypass()
    {
        var service = new LegacyStreamTestService("legacy-cache", ServiceExecutionPolicy.Default, "你", "好");
        _manager.RegisterService(service);

        await CollectAsync("legacy-cache");
        var cached = await CollectAsync("legacy-cache");
        var retried = await CollectAsync("legacy-cache", Request(bypassCache: true));

        service.CallCount.Should().Be(2);
        cached.OfType<TranslationStreamUpdate.Completed>().Single().Result.FromCache.Should().BeTrue();
        cached.OfType<TranslationStreamUpdate.Completed>().Single().Result.TranslatedText.Should().Be("你好");
        retried.OfType<TranslationStreamUpdate.Completed>()
            .Should()
            .NotContain(update => update.Result.FromCache);
    }

    [Fact]
    public async Task EmptyLegacyStream_IsNotCachedAndCanBeRetried()
    {
        var service = new SequencedLegacyStreamTestService(
            "legacy-empty",
            ServiceExecutionPolicy.Default,
            new[] { " ", "\t" },
            new[] { " translated " });
        _manager.RegisterService(service);

        var first = await CollectAsync("legacy-empty", Request(skipResultPostProcessing: true));
        var second = await CollectAsync("legacy-empty", Request(skipResultPostProcessing: true));

        service.CallCount.Should().Be(2);
        first.OfType<TranslationStreamUpdate.TextDelta>().Select(delta => delta.Text).Should().Equal(" ", "\t");
        second.OfType<TranslationStreamUpdate.TextDelta>().Select(delta => delta.Text).Should().Equal(" translated ");
    }

    [Fact]
    public async Task LegacyStreamingService_WithNoDeltas_IsNotCachedAndCanBeRetried()
    {
        var service = new SequencedLegacyStreamTestService(
            "legacy-no-deltas",
            ServiceExecutionPolicy.Default,
            Array.Empty<string>(),
            new[] { "retry translation" });
        _manager.RegisterService(service);

        var first = await CollectAsync("legacy-no-deltas");
        var second = await CollectAsync("legacy-no-deltas");

        first.OfType<TranslationStreamUpdate.TextDelta>().Should().BeEmpty();
        second.OfType<TranslationStreamUpdate.TextDelta>().Select(delta => delta.Text).Should().Equal("retry translation");
        service.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task QuoteOnlyStream_RetriesWhenVisibleTextIsEmpty()
    {
        var service = new SequencedLegacyStreamTestService(
            "legacy-empty-after-cleanup",
            ServiceExecutionPolicy.Default,
            new[] { "\"", " \t", "\"" },
            new[] { "retry translation" });
        _manager.RegisterService(service);

        var first = await CollectAsync("legacy-empty-after-cleanup");
        TranslationTextCleanup.Normalize(string.Concat(first.OfType<TranslationStreamUpdate.TextDelta>().Select(update => update.Text)))
            .Should().BeEmpty();
        var second = await CollectAsync("legacy-empty-after-cleanup");

        service.CallCount.Should().Be(2);
        second.OfType<TranslationStreamUpdate.TextDelta>().Select(update => update.Text).Should().Equal("retry translation");
    }

    [Fact]
    public async Task OrdinaryRequest_RetriesWhenCachedRawTextNormalizesToEmpty_AndSkipRequestKeepsRawCache()
    {
        var service = new SequencedLegacyStreamTestService(
            "legacy-empty-cache-read",
            ServiceExecutionPolicy.Default,
            new[] { "\"", " \t", "\"" },
            new[] { "retry translation" });
        _manager.RegisterService(service);

        var raw = await CollectAsync("legacy-empty-cache-read", Request(skipResultPostProcessing: true));
        var rawCacheHit = await CollectAsync("legacy-empty-cache-read", Request(skipResultPostProcessing: true));
        var ordinaryRetry = await CollectAsync("legacy-empty-cache-read");

        raw.OfType<TranslationStreamUpdate.TextDelta>().Select(update => update.Text).Should().Equal("\"", " \t", "\"");
        rawCacheHit.OfType<TranslationStreamUpdate.Completed>().Single().Result.TranslatedText.Should().Be("\" \t\"");
        rawCacheHit.OfType<TranslationStreamUpdate.Completed>().Single().Result.FromCache.Should().BeTrue();
        ordinaryRetry.OfType<TranslationStreamUpdate.TextDelta>().Select(update => update.Text).Should().Equal("retry translation");
        service.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task OrdinaryQuery_DoesNotCacheTextThatNormalizesToEmpty()
    {
        var responseIndex = 0;
        var service = new PolicyTestService("query-empty-after-cleanup")
        {
            ResultFactory = request => new TranslationResult
            {
                TranslatedText = responseIndex++ == 0 ? "\" \t\"" : "retry translation",
                OriginalText = request.Text,
                TargetLanguage = request.ToLanguage,
                ServiceName = "Test"
            }
        };
        _manager.RegisterService(service);

        var first = await _manager.TranslateAsync(Request(), serviceId: "query-empty-after-cleanup");
        var second = await _manager.TranslateAsync(Request(), serviceId: "query-empty-after-cleanup");

        first.TranslatedText.Should().BeEmpty();
        second.TranslatedText.Should().Be("retry translation");
        second.FromCache.Should().BeFalse();
        service.CallCount.Should().Be(2);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OrdinaryQuery_CachesSuccessfulStructuredResultWithEmptyText(
        bool includeWordResult,
        bool includeRawHtml)
    {
        var service = new PolicyTestService(
            "query-empty-with-structured-result",
            new ServiceExecutionPolicy(AllowPhoneticEnrichment: false))
        {
            ResultFactory = request => new TranslationResult
            {
                TranslatedText = string.Empty,
                OriginalText = request.Text,
                TargetLanguage = request.ToLanguage,
                ServiceName = "Test",
                WordResult = includeWordResult
                    ? new WordResult
                    {
                        Phonetics = new[] { new Phonetic { Text = "/wɜːd/", Accent = "US" } }
                    }
                    : null,
                RawHtml = includeRawHtml ? "<article>definition</article>" : null
            }
        };
        _manager.RegisterService(service);

        var first = await _manager.TranslateAsync(Request(), serviceId: service.ServiceId);
        var second = await _manager.TranslateAsync(Request(), serviceId: service.ServiceId);

        first.TranslatedText.Should().BeEmpty();
        second.TranslatedText.Should().BeEmpty();
        second.FromCache.Should().BeTrue();
        second.WordResult?.Phonetics.Should().HaveCount(includeWordResult ? 1 : 0);
        second.RawHtml.Should().Be(includeRawHtml ? "<article>definition</article>" : null);
        service.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task OrdinaryQuery_RetriesWhenCachedRawTextNormalizesToEmpty()
    {
        var responseIndex = 0;
        var service = new PolicyTestService("query-empty-cache-read")
        {
            ResultFactory = request => new TranslationResult
            {
                TranslatedText = responseIndex++ == 0 ? "\" \t\"" : "retry translation",
                OriginalText = request.Text,
                TargetLanguage = request.ToLanguage,
                ServiceName = "Test"
            }
        };
        _manager.RegisterService(service);

        var raw = await _manager.TranslateAsync(
            Request(skipResultPostProcessing: true),
            serviceId: "query-empty-cache-read");
        var ordinary = await _manager.TranslateAsync(Request(), serviceId: "query-empty-cache-read");

        raw.TranslatedText.Should().Be("\" \t\"");
        raw.FromCache.Should().BeFalse();
        ordinary.TranslatedText.Should().Be("retry translation");
        ordinary.FromCache.Should().BeFalse();
        service.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task ColdStream_HotStreamAndOrdinaryQuery_UseTheSameNormalizedText()
    {
        var service = new LegacyStreamTestService("legacy-normalize", ServiceExecutionPolicy.Default,
            "  \" ",
            " translated ",
            "\"  ");
        _manager.RegisterService(service);

        var cold = await CollectAsync("legacy-normalize");
        var coldText = TranslationTextCleanup.Normalize(string.Concat(
            cold.OfType<TranslationStreamUpdate.TextDelta>().Select(delta => delta.Text)));
        var hot = await CollectAsync("legacy-normalize");
        var hotResult = hot.OfType<TranslationStreamUpdate.Completed>().Single().Result;
        var ordinary = await _manager.TranslateAsync(Request(bypassCache: true), serviceId: "legacy-normalize");

        coldText.Should().Be("translated");
        hotResult.TranslatedText.Should().Be(coldText);
        hotResult.FromCache.Should().BeTrue();
        ordinary.TranslatedText.Should().Be(coldText);
        ordinary.FromCache.Should().BeFalse();
        service.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task SkipPostProcessing_ReturnsRawTextFromCacheFilledByOrdinaryQuery()
    {
        var service = new PolicyTestService("skip-processing")
        {
            ResultFactory = request => new TranslationResult
            {
                TranslatedText = "  \"  code  \"  ",
                OriginalText = request.Text,
                TargetLanguage = request.ToLanguage,
                ServiceName = "Test"
            }
        };
        _manager.RegisterService(service);

        var ordinary = await _manager.TranslateAsync(Request(), serviceId: "skip-processing");
        var skipPostProcessing = await _manager.TranslateAsync(
            Request(skipResultPostProcessing: true),
            serviceId: "skip-processing");

        ordinary.TranslatedText.Should().Be("code");
        skipPostProcessing.TranslatedText.Should().Be("  \"  code  \"  ");
        skipPostProcessing.FromCache.Should().BeTrue();
        service.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task UnknownService_Throws()
    {
        var act = async () => await CollectAsync("nope");
        await act.Should().ThrowAsync<TranslationException>();
    }

    [Fact]
    public async Task RichService_CompletedResultResolvesAutomaticDirectionTarget()
    {
        var auto = Completed("こんにちは") with { TargetLanguage = Language.Auto };
        _manager.RegisterService(new RichStreamTestService("rich-auto",
            new TranslationStreamUpdate[] { new TranslationStreamUpdate.Completed(auto) }));

        TranslationResult? result = null;
        await foreach (var update in _manager.TranslateStreamUpdatesAsync(new TranslationRequest
        {
            Text = "bonjour", FromLanguage = Language.French, ToLanguage = Language.Auto,
            AutomaticDirection = new(Language.English, Language.Japanese)
        }, serviceId: "rich-auto"))
        {
            if (update is TranslationStreamUpdate.Completed done) result = done.Result;
        }

        result!.TargetLanguage.Should().Be(Language.English,
            "text-to-speech must not receive the Auto sentinel from automatic-direction routing");
    }

    [Fact]
    public async Task ToDeltas_EmitsOnlyExtensions()
    {
        var updates = new TranslationStreamUpdate[]
        {
            new TranslationStreamUpdate.TextDelta("ab"),
            new TranslationStreamUpdate.TextSnapshot("abcd"),   // extends → "cd"
            new TranslationStreamUpdate.TextSnapshot("zz"),     // non-monotonic → ignored
            new TranslationStreamUpdate.TextSnapshot("abc"),    // shorter → ignored
            new TranslationStreamUpdate.Completed(Completed("abcdef")) // extends → "ef"
        };

        var deltas = new List<string>();
        await foreach (var d in StreamUpdateAdapter.ToDeltas(ToAsync(updates)))
        {
            deltas.Add(d);
        }

        deltas.Should().Equal("ab", "cd", "ef");
    }

    [Fact]
    public void SuffixIfExtends_Cases()
    {
        StreamUpdateAdapter.SuffixIfExtends(new StringBuilder(), "abc").Should().Be("abc");
        StreamUpdateAdapter.SuffixIfExtends(new StringBuilder("ab"), "abc").Should().Be("c");
        StreamUpdateAdapter.SuffixIfExtends(new StringBuilder("ab"), "ab").Should().BeEmpty();
        StreamUpdateAdapter.SuffixIfExtends(new StringBuilder("ab"), "a").Should().BeNull();
        StreamUpdateAdapter.SuffixIfExtends(new StringBuilder("ab"), "xb").Should().BeNull();
        StreamUpdateAdapter.SuffixIfExtends(new StringBuilder("ab"), null).Should().BeNull();
    }

    private static async IAsyncEnumerable<TranslationStreamUpdate> ToAsync(IEnumerable<TranslationStreamUpdate> updates)
    {
        foreach (var u in updates)
        {
            await Task.Yield();
            yield return u;
        }
    }

    public void Dispose() => _manager.Dispose();

    private sealed class SequencedLegacyStreamTestService : ITranslationService, IStreamTranslationService, IServiceExecutionPolicyProvider
    {
        private readonly string[][] _responses;

        public SequencedLegacyStreamTestService(
            string serviceId,
            ServiceExecutionPolicy policy,
            params string[][] responses)
        {
            ServiceId = serviceId;
            ExecutionPolicy = policy;
            _responses = responses;
        }

        public string ServiceId { get; }
        public string DisplayName => $"Legacy {ServiceId}";
        public bool RequiresApiKey => false;
        public bool IsConfigured => true;
        public IReadOnlyList<Language> SupportedLanguages => new[] { Language.English };
        public bool IsStreaming => true;
        public ServiceExecutionPolicy ExecutionPolicy { get; }
        public int CallCount { get; private set; }

        public bool SupportsLanguagePair(Language from, Language to) => true;

        public Task<TranslationResult> TranslateAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TranslationResult
            {
                TranslatedText = string.Concat(_responses[Math.Min(CallCount, _responses.Length - 1)]),
                OriginalText = request.Text,
                TargetLanguage = request.ToLanguage,
                ServiceName = DisplayName
            });

        public async IAsyncEnumerable<string> TranslateStreamAsync(
            TranslationRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var responseIndex = Math.Min(CallCount, _responses.Length - 1);
            CallCount++;
            foreach (var chunk in _responses[responseIndex])
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return chunk;
            }
        }

        public Task<Language> DetectLanguageAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult(Language.Auto);
    }
}
