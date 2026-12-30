using System.Net;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Tests for LanguageDetectionService.
/// Verifies language detection and intelligent target language selection.
/// </summary>
[Trait("Category", "WinUI")]
[Collection("SettingsService")]
public class LanguageDetectionServiceTests : IDisposable
{
    [Fact]
    public async Task TryDetectLocally_DoesNotStartNetworkAndReusesCachedDetection()
    {
        var settings = SettingsService.Instance;
        var originalFirst = settings.FirstLanguage;
        var originalSecond = settings.SecondLanguage;
        try
        {
            settings.FirstLanguage = "fr";
            settings.SecondLanguage = "en";
            var calls = 0;
            using var service = new LanguageDetectionService(settings, (_, _) =>
            {
                calls++;
                return Task.FromResult(Language.French);
            });
            service.TryDetectLocally("bonjour").Should().BeNull();
            calls.Should().Be(0);
            await service.DetectAsync("bonjour");
            service.TryDetectLocally("bonjour").Should().Be(Language.French);
            calls.Should().Be(1);
            service.TryDetectLocally("カタカナ").Should().Be(Language.Japanese);
            calls.Should().Be(1);
        }
        finally
        {
            settings.FirstLanguage = originalFirst;
            settings.SecondLanguage = originalSecond;
        }
    }

    [Fact]
    public async Task TryDetectLocally_LeavesAmbiguousAsciiForConfiguredEnglishChinesePairToDetector()
    {
        var settings = SettingsService.Instance;
        var originalFirst = settings.FirstLanguage;
        var originalSecond = settings.SecondLanguage;
        try
        {
            settings.FirstLanguage = "en";
            settings.SecondLanguage = "zh";
            var calls = 0;
            using var service = new LanguageDetectionService(settings, (_, _) =>
            {
                calls++;
                return Task.FromResult(Language.French);
            });

            const string frenchSentence = "Le chat dort sur le tapis.";
            service.TryDetectLocally(frenchSentence).Should().BeNull();
            calls.Should().Be(0);
            (await service.DetectAsync(frenchSentence)).Should().Be(Language.French);
            calls.Should().Be(1);
        }
        finally
        {
            settings.FirstLanguage = originalFirst;
            settings.SecondLanguage = originalSecond;
        }
    }

    private readonly SettingsService _settings;
    private readonly LanguageDetectionService _service;

    public LanguageDetectionServiceTests()
    {
        _settings = SettingsService.Instance;
        _service = new LanguageDetectionService(_settings);
    }

    public void Dispose()
    {
        _service.Dispose();
    }

    [Fact]
    public void Constructor_WithValidSettings_CreatesInstance()
    {
        using var service = new LanguageDetectionService(_settings);

        service.Should().NotBeNull();
    }

    [Fact]
    public void Constructor_WithNullSettings_ThrowsArgumentNullException()
    {
        var act = () => new LanguageDetectionService(null!);

        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("settings");
    }

    [Fact]
    public async Task DetectAsync_WithEmptyText_ReturnsAuto()
    {
        var result = await _service.DetectAsync("");

        result.Should().Be(Language.Auto);
    }

    [Fact]
    public async Task DetectAsync_WithNullText_ReturnsAuto()
    {
        var result = await _service.DetectAsync(null!);

        result.Should().Be(Language.Auto);
    }

    [Fact]
    public async Task DetectAsync_WithWhitespaceText_ReturnsAuto()
    {
        var result = await _service.DetectAsync("   ");

        result.Should().Be(Language.Auto);
    }

    [Fact]
    public async Task DetectAsync_WithShortText_ReturnsAuto()
    {
        // Non-CJK text shorter than 4 characters should return Auto
        var result = await _service.DetectAsync("Hi");

        result.Should().Be(Language.Auto);
    }

    [Fact]
    public async Task DetectAsync_WithShortCjkText_ReturnsAuto()
    {
        // CJK text shorter than 2 characters should return Auto
        var result = await _service.DetectAsync("你");

        result.Should().Be(Language.Auto);
    }

    [Fact]
    public async Task DetectAsync_WhenCancellationRequested_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => _service.DetectAsync("This text is long enough to trigger language detection.", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void GetTargetLanguage_WhenSourceMatchesFirst_ReturnsSecond()
    {
        var firstLang = LanguageExtensions.FromCode(_settings.FirstLanguage);
        var secondLang = LanguageExtensions.FromCode(_settings.SecondLanguage);

        var result = _service.GetTargetLanguage(firstLang);

        result.Should().Be(secondLang);
    }

    [Fact]
    public void GetTargetLanguage_WhenSourceMatchesSecond_ReturnsFirst()
    {
        var firstLang = LanguageExtensions.FromCode(_settings.FirstLanguage);
        var secondLang = LanguageExtensions.FromCode(_settings.SecondLanguage);

        var result = _service.GetTargetLanguage(secondLang);

        // When source matches second language, should return first language
        result.Should().Be(firstLang);
    }

    [Fact]
    public void GetTargetLanguage_WithAuto_ReturnsFirstLanguage()
    {
        var firstLang = LanguageExtensions.FromCode(_settings.FirstLanguage);

        var result = _service.GetTargetLanguage(Language.Auto);

        // Auto doesn't match first language, so default target is first language
        result.Should().Be(firstLang);
    }

    [Fact]
    public void GetTargetLanguage_PreventsSameSourceAndTarget()
    {
        // Test the fallback logic when source equals target
        // If source is English, target should be SimplifiedChinese (fallback)
        var result = _service.GetTargetLanguage(Language.English);

        // The result should never equal the source
        result.Should().NotBe(Language.English);
    }

    [Fact]
    public void ClearCache_DoesNotThrow()
    {
        var act = () => _service.ClearCache();

        act.Should().NotThrow();
    }

    [Fact]
    public void ClearCache_CanBeCalledMultipleTimes()
    {
        var act = () =>
        {
            _service.ClearCache();
            _service.ClearCache();
            _service.ClearCache();
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        using var service = new LanguageDetectionService(_settings);

        var act = () =>
        {
            service.Dispose();
            service.Dispose();
        };

        act.Should().NotThrow();
    }

    [Fact]
    public async Task DetectAsync_AfterDispose_ReturnsAutoAndDoesNotThrow()
    {
        using var service = new LanguageDetectionService(_settings);

        service.Dispose();

        var act = async () => await service.DetectAsync("hello");

        await act.Should().NotThrowAsync();
        var result = await service.DetectAsync("hello");
        result.Should().Be(Language.Auto);
    }

    [Fact]
    public void ClearCache_AfterDispose_DoesNotThrow()
    {
        using var service = new LanguageDetectionService(_settings);

        service.Dispose();

        var act = () => service.ClearCache();

        act.Should().NotThrow();
    }

    [Fact]
    public async Task DetectAsync_WhenGoogleRateLimited_FallbackRestoresGrammarRoutingAndIsCached()
    {
        using var http = new HttpClient(new RateLimitedHandler());
        var fallbackCalls = 0;
        var warnings = 0;
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new GoogleTranslateService(http),
            ["bing"] = new StubDetector(_ =>
            {
                warnings.Should().Be(1, "the UI must be notified before waiting for the fallback");
                fallbackCalls++;
                return Task.FromResult(Language.English);
            })
        };
        using var detector = new LanguageDetectionService(_settings,
            (text, ct, notify) => LanguageDetectionService.DetectWithFallbackAsync(text, providers, ct, notify));

        var detected = await detector.DetectAsync("She go to school yesterday.", onRateLimited: () => warnings++);
        detected.Should().Be(Language.English);
        var route = new TargetLanguageSelector(_settings).ResolveQueryLanguage(
            Language.Auto, Language.English, detected, grammarCorrectionAvailable: true);
        route.EffectiveMode.Should().Be(QueryMode.GrammarCorrection);
        (await detector.DetectAsync("She go to school yesterday.", onRateLimited: () => warnings++)).Should().Be(Language.English);
        fallbackCalls.Should().Be(1);
        warnings.Should().Be(1, "a cache hit must not report a new rate-limit failure");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DetectWithFallback_WhenWrappedRateLimitAndFallbackFails_StillNotifiesUi(bool wrapped)
    {
        var error = new HttpRequestException("limited", null, HttpStatusCode.TooManyRequests);
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(_ => Task.FromException<Language>(wrapped
                ? new TranslationException("network error", error) : error)),
            ["bing"] = new StubDetector(_ => Task.FromResult(Language.Auto))
        };
        var warned = false;

        var detected = await LanguageDetectionService.DetectWithFallbackAsync(
            "hello world", providers, CancellationToken.None, () => warned = true);

        detected.Should().Be(Language.Auto);
        warned.Should().BeTrue();
    }

    [Fact]
    public async Task DetectAsync_WhenDetectionUnknown_RetriesInsteadOfCachingAuto()
    {
        var calls = 0;
        using var detector = new LanguageDetectionService(_settings,
            (_, _) => Task.FromResult(++calls == 1 ? Language.Auto : Language.French));

        (await detector.DetectAsync("Bonjour le monde")).Should().Be(Language.Auto);
        (await detector.DetectAsync("Bonjour le monde")).Should().Be(Language.French);
        calls.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetectWithFallback_WhenPrimaryUnknownOrTimesOut_TriesBing(bool timeout)
    {
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(_ => timeout
                ? Task.FromException<Language>(new TaskCanceledException())
                : Task.FromResult(Language.Auto)),
            ["bing"] = new StubDetector(_ => Task.FromResult(Language.Japanese))
        };

        var detected = await LanguageDetectionService.DetectWithFallbackAsync(
            "こんにちは世界", providers, CancellationToken.None);

        detected.Should().Be(Language.Japanese);
    }

    [Fact]
    public async Task DetectWithFallback_WhenPrimarySucceeds_DoesNotCallBing()
    {
        var fallbackCalled = false;
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(_ => Task.FromResult(Language.English)),
            ["bing"] = new StubDetector(_ =>
            {
                fallbackCalled = true;
                return Task.FromResult(Language.French);
            })
        };

        (await LanguageDetectionService.DetectWithFallbackAsync(
            "hello world", providers, CancellationToken.None)).Should().Be(Language.English);
        fallbackCalled.Should().BeFalse();
    }

    [Fact]
    public async Task DetectWithFallback_WhenUserCancels_DoesNotCallBing()
    {
        using var cts = new CancellationTokenSource();
        var fallbackCalled = false;
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(ct =>
            {
                cts.Cancel();
                return Task.FromCanceled<Language>(ct);
            }),
            ["bing"] = new StubDetector(_ =>
            {
                fallbackCalled = true;
                return Task.FromResult(Language.English);
            })
        };

        var act = () => LanguageDetectionService.DetectWithFallbackAsync("hello world", providers, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        fallbackCalled.Should().BeFalse();
    }

    [Fact]
    public async Task DetectWithFallback_WhenBothProvidersFail_ReturnsAuto()
    {
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(_ => Task.FromException<Language>(new HttpRequestException())),
            ["bing"] = new StubDetector(_ => Task.FromException<Language>(new HttpRequestException()))
        };

        (await LanguageDetectionService.DetectWithFallbackAsync(
            "hello world", providers, CancellationToken.None)).Should().Be(Language.Auto);
    }

    [Fact]
    public async Task DetectWithFallback_WhenTotalBudgetExpires_StopsBeforeNextProvider()
    {
        var fallbackCalled = false;
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(
                _ => Language.Auto, TaskContinuationOptions.ExecuteSynchronously)),
            ["bing"] = new StubDetector(_ =>
            {
                fallbackCalled = true;
                return Task.FromResult(Language.English);
            })
        };

        var detected = await LanguageDetectionService.DetectWithFallbackAsync(
            "hello world",
            providers,
            CancellationToken.None,
            onRateLimited: null,
            // The gap between the two deadlines is what this asserts, and it has to survive a
            // loaded CI agent delaying timer callbacks by seconds: with 5s here, a starved
            // thread pool let the attempt deadline land first, freeing the chain to try bing.
            attemptTimeout: TimeSpan.FromMinutes(1),
            totalTimeout: TimeSpan.FromMilliseconds(200));

        detected.Should().Be(Language.Auto, "an unreachable network must not hold the query open");
        fallbackCalled.Should().BeFalse("the chain budget was already spent on the first provider");
    }

    [Fact]
    public async Task DetectWithFallback_WhenPrimaryHangs_FallbackStillRunsWithinBudget()
    {
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(
                _ => Language.Auto, TaskContinuationOptions.ExecuteSynchronously)),
            ["bing"] = new StubDetector(_ => Task.FromResult(Language.Japanese))
        };

        var detected = await LanguageDetectionService.DetectWithFallbackAsync(
            "こんにちは世界",
            providers,
            CancellationToken.None,
            onRateLimited: null,
            // Same reasoning inverted: the budget must not be able to overtake the per-attempt
            // deadline when the agent is slow, or the fallback never gets its turn.
            attemptTimeout: TimeSpan.FromMilliseconds(50),
            totalTimeout: TimeSpan.FromMinutes(1));

        detected.Should().Be(Language.Japanese);
    }

    [Theory]
    [InlineData("こんにちは世界", Language.SimplifiedChinese, Language.English, Language.Japanese)]
    [InlineData("東京の天気", Language.SimplifiedChinese, Language.English, Language.Japanese)]
    [InlineData("こんにちは world", Language.SimplifiedChinese, Language.English, Language.Japanese)]
    [InlineData("안녕하세요 세계", Language.SimplifiedChinese, Language.English, Language.Korean)]
    [InlineData("안녕하세요 hello", Language.SimplifiedChinese, Language.English, Language.Korean)]
    [InlineData("熟能生巧", Language.SimplifiedChinese, Language.English, Language.SimplifiedChinese)]
    [InlineData("熟能生巧", Language.English, Language.SimplifiedChinese, Language.SimplifiedChinese)]
    [InlineData("熟能生巧", Language.TraditionalChinese, Language.English, Language.TraditionalChinese)]
    [InlineData("我用 Python 写代码", Language.SimplifiedChinese, Language.English, Language.SimplifiedChinese)]
    [InlineData("为什么搜索 what does this word mean 会给出这样的结果？请解释一下这个中文例句的含义。", Language.SimplifiedChinese, Language.English, Language.SimplifiedChinese)]
    [InlineData("This would work with your result", Language.SimplifiedChinese, Language.English, Language.English)]
    public void DetectByScript_WhenScriptSettlesLanguage_ReturnsIt(
        string text, Language first, Language second, Language expected)
    {
        LanguageDetectionService.DetectByScript(text, first, second).Should().Be(expected);
    }

    [Theory]
    [InlineData("Practice makes perfect", Language.SimplifiedChinese, Language.English)] // Latin: could be any language
    [InlineData("Bonjour le monde", Language.SimplifiedChinese, Language.English)]
    [InlineData("熟能生巧", Language.Japanese, Language.English)] // kanji-only Japanese is possible
    [InlineData("熟能生巧", Language.SimplifiedChinese, Language.TraditionalChinese)] // script cannot pick a variant
    [InlineData("熟能生巧", Language.English, Language.French)] // no Chinese in the pair
    [InlineData("The word 你好 means hello", Language.SimplifiedChinese, Language.English)]
    [InlineData("What does あ mean?", Language.Japanese, Language.English)]
    [InlineData("What does 안 mean?", Language.Korean, Language.English)]
    [InlineData("What あ汉字汉字汉字", Language.SimplifiedChinese, Language.English)]
    [InlineData("Привет 世界", Language.SimplifiedChinese, Language.English)]
    [InlineData("Vi vil gerne have mere tid til at have det sjovt.", Language.English, Language.Danish)]
    [InlineData("Hun vil have en from og venlig ægtefælle.", Language.English, Language.Danish)]
    public void DetectByScript_WhenScriptIsAmbiguous_ReturnsNull(string text, Language first, Language second)
    {
        LanguageDetectionService.DetectByScript(text, first, second).Should().BeNull();
    }

    [Theory]
    [InlineData("Hun vil have en from og venlig ægtefælle.")]
    [InlineData("Hun vil have en from og venlig aegtefaelle.")]
    public async Task DetectAsync_DanishSentenceWithDifferentSharedWords_UsesOnlineDetection(string text)
    {
        var originalFirst = _settings.FirstLanguage;
        var originalSecond = _settings.SecondLanguage;
        var calls = 0;
        try
        {
            _settings.FirstLanguage = "en";
            _settings.SecondLanguage = "da";
            using var detector = new LanguageDetectionService(_settings, (_, _) =>
            {
                calls++;
                return Task.FromResult(Language.Danish);
            });

            (await detector.DetectAsync(text)).Should().Be(Language.Danish);
            calls.Should().Be(1, "Danish words shared with English must not trigger the English fast path");
        }
        finally
        {
            _settings.FirstLanguage = originalFirst;
            _settings.SecondLanguage = originalSecond;
        }
    }

    [Fact]
    public async Task DetectAsync_DanishSentenceWithRepeatedSharedWord_UsesOnlineDetection()
    {
        var originalFirst = _settings.FirstLanguage;
        var originalSecond = _settings.SecondLanguage;
        var calls = 0;
        try
        {
            _settings.FirstLanguage = "en";
            _settings.SecondLanguage = "da";
            using var detector = new LanguageDetectionService(_settings, (_, _) =>
            {
                calls++;
                return Task.FromResult(Language.Danish);
            });

            (await detector.DetectAsync("Vi vil gerne have mere tid til at have det sjovt."))
                .Should().Be(Language.Danish);
            calls.Should().Be(1, "repeated shared vocabulary must not force the English fast path");
        }
        finally
        {
            _settings.FirstLanguage = originalFirst;
            _settings.SecondLanguage = originalSecond;
        }
    }

    [Fact]
    public async Task DetectAsync_EnglishSentenceWithDistinctStrongWords_UsesEnglishFastPath()
    {
        var originalFirst = _settings.FirstLanguage;
        var originalSecond = _settings.SecondLanguage;
        var calls = 0;
        try
        {
            _settings.FirstLanguage = "en";
            _settings.SecondLanguage = "da";
            using var detector = new LanguageDetectionService(_settings, (_, _) =>
            {
                calls++;
                return Task.FromResult(Language.Danish);
            });

            (await detector.DetectAsync("This would work with your result")).Should().Be(Language.English);
            calls.Should().Be(0, "a clearly English sentence should keep using the local fast path");
        }
        finally
        {
            _settings.FirstLanguage = originalFirst;
            _settings.SecondLanguage = originalSecond;
        }
    }

    [Fact]
    public async Task DetectAsync_WhenScriptSettlesLanguage_SkipsOnlineDetection()
    {
        var calls = 0;
        using var detector = new LanguageDetectionService(_settings, (_, _) =>
        {
            calls++;
            return Task.FromResult(Language.English);
        });

        (await detector.DetectAsync("こんにちは世界")).Should().Be(Language.Japanese);
        calls.Should().Be(0);
    }

    [Fact]
    public async Task DetectAsync_WhenLanguagePairChanges_ScriptResultOverridesCachedOnlineDetection()
    {
        var originalFirst = _settings.FirstLanguage;
        var originalSecond = _settings.SecondLanguage;
        var calls = 0;
        try
        {
            // Kanji-only text is ambiguous while Japanese is in the pair, so detection goes
            // online and the text-only cache stores that answer.
            _settings.FirstLanguage = "ja";
            _settings.SecondLanguage = "en";
            using var detector = new LanguageDetectionService(_settings, (_, _) =>
            {
                calls++;
                return Task.FromResult(Language.Japanese);
            });

            (await detector.DetectAsync("熟能生巧")).Should().Be(Language.Japanese);
            calls.Should().Be(1);

            _settings.FirstLanguage = "zh";
            _settings.SecondLanguage = "en";

            (await detector.DetectAsync("熟能生巧")).Should().Be(Language.SimplifiedChinese);
            calls.Should().Be(1, "a result cached for the previous pair must not hide the current script reading");
        }
        finally
        {
            _settings.FirstLanguage = originalFirst;
            _settings.SecondLanguage = originalSecond;
        }
    }

    [Fact]
    public async Task DetectWithFallback_AfterPrimaryFails_TriesFallbackFirstNextTime()
    {
        var health = new DetectionProviderHealth();
        var googleCalls = 0;
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(_ =>
            {
                googleCalls++;
                return Task.FromException<Language>(new TaskCanceledException());
            }),
            ["bing"] = new StubDetector(_ => Task.FromResult(Language.English))
        };

        (await LanguageDetectionService.DetectWithFallbackAsync(
            "hello world", providers, CancellationToken.None, health: health)).Should().Be(Language.English);
        (await LanguageDetectionService.DetectWithFallbackAsync(
            "good morning", providers, CancellationToken.None, health: health)).Should().Be(Language.English);

        googleCalls.Should().Be(1, "a provider that just timed out must not cost the next detection its timeout");
    }

    [Fact]
    public async Task DetectWithFallback_DemotedProviderIsStillTriedWhenFallbackFails()
    {
        var health = new DetectionProviderHealth();
        health.ReportFailure("google");
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(_ => Task.FromResult(Language.French)),
            ["bing"] = new StubDetector(_ => Task.FromException<Language>(new HttpRequestException()))
        };

        (await LanguageDetectionService.DetectWithFallbackAsync(
            "bonjour le monde", providers, CancellationToken.None, health: health)).Should().Be(Language.French);
        health.Order(["google", "bing"]).Should().Equal("google", "bing");
    }

    [Fact]
    public void DetectionProviderHealth_DemotionExpires()
    {
        var clock = new ManualTimeProvider();
        var health = new DetectionProviderHealth(clock, TimeSpan.FromMinutes(10));

        health.ReportFailure("google");
        health.Order(["google", "bing"]).Should().Equal("bing", "google");

        clock.Advance(TimeSpan.FromMinutes(10));
        health.Order(["google", "bing"]).Should().Equal("google", "bing");
    }

    [Fact]
    public async Task DetectWithFallback_WhenUserCancels_DoesNotDemoteProvider()
    {
        var health = new DetectionProviderHealth();
        using var cts = new CancellationTokenSource();
        var providers = new Dictionary<string, ITranslationService>
        {
            ["google"] = new StubDetector(ct =>
            {
                cts.Cancel();
                return Task.FromCanceled<Language>(ct);
            }),
            ["bing"] = new StubDetector(_ => Task.FromResult(Language.English))
        };

        var act = () => LanguageDetectionService.DetectWithFallbackAsync(
            "hello world", providers, cts.Token, health: health);

        await act.Should().ThrowAsync<OperationCanceledException>();
        health.Order(["google", "bing"]).Should().Equal("google", "bing");
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RateLimitedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
    }

    private sealed class StubDetector(Func<CancellationToken, Task<Language>> detect) : BaseTranslationService(null!)
    {
        public override string ServiceId => "stub";
        public override string DisplayName => "stub";
        public override bool RequiresApiKey => false;
        public override bool IsConfigured => true;
        public override IReadOnlyList<Language> SupportedLanguages => [];
        public override Task<Language> DetectLanguageAsync(string text, CancellationToken cancellationToken = default)
            => detect(cancellationToken);
        protected override Task<TranslationResult> TranslateInternalAsync(TranslationRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
