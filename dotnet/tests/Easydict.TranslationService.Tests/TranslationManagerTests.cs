using System.Security.Cryptography;
using System.Text;
using Easydict.Testing;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.TranslationService.Tests;

/// <summary>
/// Tests for TranslationManager service registration, caching, and streaming detection.
/// </summary>
[Collection(AiRefinementBlockingTestCollection.Name)]
public class TranslationManagerTests : IDisposable
{
    [Fact]
    public async Task TranslateAsync_ReprocessesCachedResultsWithCurrentInstanceProcessorAndHonorsSkipFlag()
    {
        var service = new TestTranslationService("glossary-cache", "Test");
        _manager.RegisterService(service);
        var request = new TranslationRequest
        {
            Text = "precision",
            FromLanguage = Language.English,
            ToLanguage = Language.SimplifiedChinese
        };
        var term = "精度甲";
        _manager.InstanceResultPostProcessor = (_, result) => result with
        {
            TranslatedText = result.TranslatedText.Replace("precision", term, StringComparison.Ordinal)
        };

        var first = await _manager.TranslateAsync(request, serviceId: service.ServiceId);
        term = "精度乙";
        var cached = await _manager.TranslateAsync(request, serviceId: service.ServiceId);
        var contextOnly = await _manager.TranslateAsync(
            new TranslationRequest
            {
                Text = request.Text,
                FromLanguage = request.FromLanguage,
                ToLanguage = request.ToLanguage,
                SkipResultPostProcessing = true
            },
            serviceId: service.ServiceId);

        first.TranslatedText.Should().Be("Translated: 精度甲");
        cached.FromCache.Should().BeTrue();
        cached.TranslatedText.Should().Be("Translated: 精度乙");
        contextOnly.TranslatedText.Should().Be("Translated: precision");
        service.TranslationCallCount.Should().Be(1);
    }

    [Fact]
    public async Task AutomaticDirection_ChangingPreferencesDoesNotReuseOldTranslation()
    {
        var service = new TestTranslationService("direction-cache", "Test");
        _manager.RegisterService(service);
        TranslationRequest RequestFor(Language first, Language second) => new()
        {
            Text = "bonjour le monde", FromLanguage = Language.Auto, ToLanguage = Language.Auto,
            AutomaticDirection = new(first, second)
        };
        var englishFirst = RequestFor(Language.English, Language.Japanese);
        (await _manager.TranslateAsync(englishFirst, serviceId: service.ServiceId)).FromCache.Should().BeFalse();
        (await _manager.TranslateAsync(englishFirst, serviceId: service.ServiceId)).FromCache.Should().BeTrue();
        (await _manager.TranslateAsync(RequestFor(Language.Japanese, Language.English), serviceId: service.ServiceId))
            .FromCache.Should().BeFalse();
        service.TranslationCallCount.Should().Be(2);
    }

    private readonly TranslationManager _manager;
    private readonly ITestOutputHelper _output;

    public TranslationManagerTests(ITestOutputHelper output)
    {
        _manager = new TranslationManager();
        _output = output;
    }

    [Fact]
    public void Constructor_RegistersDefaultServices()
    {
        // Assert default services are registered
        _manager.Services.Should().ContainKey("google");
        _manager.Services.Should().ContainKey("deepl");
        _manager.Services.Should().ContainKey("openai");
        _manager.Services.Should().ContainKey("ollama");
        _manager.Services.Should().ContainKey("openrouter");
        _manager.Services.Should().ContainKey("orcarouter");
    }

    [Fact]
    public void Constructor_RegistersPhase2Services()
    {
        // Assert Phase 2 services are registered
        _manager.Services.Should().ContainKey("deepseek");
        _manager.Services.Should().ContainKey("groq");
        _manager.Services.Should().ContainKey("zhipu");
        _manager.Services.Should().ContainKey("kimi");
        _manager.Services.Should().ContainKey("github");
        _manager.Services.Should().ContainKey("custom-openai");
        _manager.Services.Should().ContainKey("gemini");
    }

    [Fact]
    public void Constructor_SkipsLingueeByDefault()
    {
#if ENABLE_LINGUEE_SERVICE
        _manager.Services.Should().ContainKey("linguee");
#else
        _manager.Services.Should().NotContainKey("linguee");
#endif
    }

    [Fact]
    public void DefaultServiceId_IsGoogle()
    {
        _manager.DefaultServiceId.Should().Be("google");
    }

    [Fact]
    public void DefaultServiceId_CanBeChanged()
    {
        _manager.DefaultServiceId = "deepl";
        _manager.DefaultServiceId.Should().Be("deepl");
    }

    [Fact]
    public void DefaultServiceId_ThrowsForUnknownService()
    {
        var action = () => _manager.DefaultServiceId = "unknown-service";
        action.Should().Throw<ArgumentException>()
            .WithMessage("*Unknown service*");
    }

    [Fact]
    public void RegisterService_AddsNewService()
    {
        var mockService = new TestTranslationService("test-service", "Test Service");

        _manager.RegisterService(mockService);

        _manager.Services.Should().ContainKey("test-service");
        _manager.Services["test-service"].Should().BeSameAs(mockService);
    }

    [Fact]
    public void RegisterService_OverwritesExistingService()
    {
        var newGoogleService = new TestTranslationService("google", "New Google");

        _manager.RegisterService(newGoogleService);

        _manager.Services["google"].Should().BeSameAs(newGoogleService);
    }

    [Fact]
    public void ConfigureService_ConfiguresExistingService()
    {
        bool configured = false;

        _manager.ConfigureService("google", service =>
        {
            configured = true;
            service.Should().NotBeNull();
        });

        configured.Should().BeTrue();
    }

    [Fact]
    public void ConfigureService_DoesNothingForUnknownService()
    {
        bool configured = false;

        _manager.ConfigureService("unknown-service", service =>
        {
            configured = true;
        });

        configured.Should().BeFalse();
    }

    [Fact]
    public void IsStreamingService_ReturnsTrue_ForStreamingServices()
    {
        _manager.IsStreamingService("openai").Should().BeTrue();
        _manager.IsStreamingService("ollama").Should().BeTrue();
        _manager.IsStreamingService("openrouter").Should().BeTrue();
        _manager.IsStreamingService("orcarouter").Should().BeTrue();
        _manager.IsStreamingService("deepseek").Should().BeTrue();
        _manager.IsStreamingService("groq").Should().BeTrue();
        _manager.IsStreamingService("gemini").Should().BeTrue();
    }

    [Fact]
    public void IsStreamingService_ReturnsFalse_ForNonStreamingServices()
    {
        _manager.IsStreamingService("google").Should().BeFalse();
        _manager.IsStreamingService("deepl").Should().BeFalse();
    }

    [Fact]
    public void IsStreamingService_ReturnsFalse_ForUnknownService()
    {
        _manager.IsStreamingService("unknown-service").Should().BeFalse();
    }

    [Fact]
    public void GetStreamingService_ReturnsService_ForStreamingServices()
    {
        var service = _manager.GetStreamingService("openai");
        service.Should().NotBeNull();
        service.Should().BeAssignableTo<IStreamTranslationService>();
    }

    [Fact]
    public void GetStreamingService_ReturnsNull_ForNonStreamingServices()
    {
        var service = _manager.GetStreamingService("google");
        service.Should().BeNull();
    }

    [Fact]
    public void GetStreamingService_ReturnsNull_ForUnknownService()
    {
        var service = _manager.GetStreamingService("unknown-service");
        service.Should().BeNull();
    }

    [Fact]
    public async Task TranslateAsync_ThrowsForUnknownService()
    {
        var request = new TranslationRequest
        {
            Text = "Hello",
            ToLanguage = Language.SimplifiedChinese
        };

        var action = () => _manager.TranslateAsync(request, serviceId: "unknown-service");

        await action.Should().ThrowAsync<TranslationException>()
            .Where(e => e.Message.Contains("Unknown service"));
    }

    [Fact]
    public async Task ClearTranslationCache_RemovesCachedTranslationResults()
    {
        var service = new TestTranslationService("cache-test", "Cache Test");
        _manager.RegisterService(service);

        // "Hello" en→zh is a word lookup, which the manager would enrich with a real
        // Youdao pronunciation lookup; drop that service so the test stays offline.
        _manager.UnregisterService("youdao");

        var request = new TranslationRequest
        {
            Text = "Hello",
            FromLanguage = Language.English,
            ToLanguage = Language.SimplifiedChinese
        };

        var first = await _manager.TranslateAsync(request, serviceId: "cache-test");
        var second = await _manager.TranslateAsync(request, serviceId: "cache-test");

        first.FromCache.Should().BeFalse();
        second.FromCache.Should().BeTrue();
        service.TranslationCallCount.Should().Be(1);

        _manager.ClearTranslationCache();

        var third = await _manager.TranslateAsync(request, serviceId: "cache-test");

        third.FromCache.Should().BeFalse();
        service.TranslationCallCount.Should().Be(2);
    }

    [Fact]
    public void Services_ReturnsReadOnlyDictionary()
    {
        var services = _manager.Services;

        services.Should().NotBeNull();
        services.Should().HaveCountGreaterThan(5);
    }

    public void Dispose()
    {
        _manager.Dispose();
    }

    [Fact]
    public async Task TranslateAsync_PublishesTranslationBeforePhoneticLookupCompletes()
    {
        var lookup = new DelayedPhoneticService();
        _manager.RegisterService(lookup);
        var translationService = new TestTranslationService("progressive", "Progressive");
        _manager.RegisterService(translationService);
        var request = new TranslationRequest
        {
            Text = "hello",
            FromLanguage = Language.English,
            ToLanguage = Language.SimplifiedChinese
        };
        var published = new TaskCompletionSource<TranslationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = _manager.TranslateAsync(request, serviceId: "progressive",
            onTranslationReady: result => published.TrySetResult(result));
        try
        {
            var preliminary = await published.Task.WaitAsync(TimeSpan.FromSeconds(3));
            preliminary.TranslatedText.Should().Be("Translated: hello");
            await lookup.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            task.IsCompleted.Should().BeFalse("phonetic lookup is still pending");
        }
        finally
        {
            lookup.Release.TrySetResult(true);
        }

        // The ordering assertion above is the responsiveness check. Allow the
        // released lookup continuation to complete on a loaded CI runner.
        var final = await task.WaitAsync(TimeSpan.FromSeconds(15));
        final.TranslatedText.Should().Be("Translated: hello");
        final.WordResult!.Phonetics.Should().ContainSingle();
        translationService.LastTranslationResult.Should().NotBeNull();
        var providerFingerprint = FingerprintTranslation(translationService.LastTranslationResult!.TranslatedText);
        var pipelineFingerprint = FingerprintTranslation(final.TranslatedText);
        TractEvidenceObservation.WriteFingerprint(
            _output,
            "translation.provider_result",
            "translated_text_fingerprint",
            providerFingerprint);
        TractEvidenceObservation.WriteFingerprint(
            _output,
            "translation.pipeline_result",
            "translated_text_fingerprint",
            pipelineFingerprint);
    }

    [Fact]
    public async Task TranslateAsync_PublishesProcessedPreviewBeforeEnrichmentAndKeepsRawCache()
    {
        var lookup = new DelayedPhoneticService();
        _manager.RegisterService(lookup);
        var translationService = new TestTranslationService("processed-progressive", "Processed Progressive");
        _manager.RegisterService(translationService);
        var request = new TranslationRequest
        {
            Text = "hello",
            FromLanguage = Language.English,
            ToLanguage = Language.SimplifiedChinese
        };
        _manager.InstanceResultPostProcessor = (_, result) => result with
        {
            TranslatedText = result.TranslatedText.Replace("hello", "你好", StringComparison.Ordinal)
        };
        var published = new TaskCompletionSource<TranslationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = _manager.TranslateAsync(request, serviceId: translationService.ServiceId,
            onTranslationReady: result => published.TrySetResult(result));
        try
        {
            var preview = await published.Task.WaitAsync(TimeSpan.FromSeconds(3));
            preview.TranslatedText.Should().Be("Translated: 你好");
            await lookup.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            task.IsCompleted.Should().BeFalse("phonetic lookup is still pending");
        }
        finally
        {
            lookup.Release.TrySetResult(true);
        }

        var completed = await task.WaitAsync(TimeSpan.FromSeconds(15));
        completed.TranslatedText.Should().Be("Translated: 你好");
        completed.WordResult!.Phonetics.Should().ContainSingle();
        var rawCached = await _manager.TranslateAsync(new TranslationRequest
        {
            Text = request.Text,
            FromLanguage = request.FromLanguage,
            ToLanguage = request.ToLanguage,
            SkipResultPostProcessing = true
        }, serviceId: translationService.ServiceId);
        rawCached.FromCache.Should().BeTrue();
        rawCached.TranslatedText.Should().Be("Translated: hello");
        translationService.TranslationCallCount.Should().Be(1);
    }

    private static string FingerprintTranslation(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class DelayedPhoneticService : ITranslationService
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ServiceId => "youdao";
        public string DisplayName => "Youdao";
        public bool RequiresApiKey => false;
        public bool IsConfigured => true;
        public IReadOnlyList<Language> SupportedLanguages => new[] { Language.English, Language.SimplifiedChinese };
        public bool SupportsLanguagePair(Language from, Language to) => true;
        public Task<Language> DetectLanguageAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(Language.Auto);
        public async Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            return new TranslationResult
            {
                ServiceName = DisplayName,
                OriginalText = request.Text,
                TranslatedText = "你好",
                TargetLanguage = request.ToLanguage,
                WordResult = new WordResult { Phonetics = new[] { new Phonetic { Text = "həˈləʊ", Accent = "UK" } } }
            };
        }
    }

    /// <summary>
    /// Simple test implementation of ITranslationService for testing.
    /// </summary>
    private class TestTranslationService : ITranslationService
    {
        public TestTranslationService(string serviceId, string displayName)
        {
            ServiceId = serviceId;
            DisplayName = displayName;
        }

        public string ServiceId { get; }
        public string DisplayName { get; }
        public bool RequiresApiKey => false;
        public bool IsConfigured => true;
        public IReadOnlyList<Language> SupportedLanguages => new[] { Language.English, Language.SimplifiedChinese };
        public int TranslationCallCount { get; private set; }
        public TranslationResult? LastTranslationResult { get; private set; }

        public bool SupportsLanguagePair(Language from, Language to) => true;

        public Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            TranslationCallCount++;
            LastTranslationResult = new TranslationResult
            {
                TranslatedText = $"Translated: {request.Text}",
                OriginalText = request.Text,
                TargetLanguage = request.ToLanguage,
                ServiceName = DisplayName
            };
            return Task.FromResult(LastTranslationResult);
        }

        public Task<Language> DetectLanguageAsync(string text, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Language.Auto);
        }
    }
}
