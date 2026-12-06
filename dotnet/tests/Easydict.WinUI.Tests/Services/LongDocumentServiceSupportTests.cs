using System.Security.Cryptography;
using System.Text;
using Easydict.Testing;
using Easydict.TranslationService;
using Easydict.TranslationService.LocalModels;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services.AgentCli;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "WinUI")]
public sealed class LongDocumentServiceSupportTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("openrouter")]
    [InlineData("orcarouter")]
    public void Routers_AreAvailableForGrammarAndLongDocumentsWhenConfigured(string id)
    {
        using var client = new HttpClient();
        ITranslationService service = id == "openrouter"
            ? new Easydict.TranslationService.Services.OpenRouterService(client)
            : new Easydict.TranslationService.Services.OrcaRouterService(client);
        LongDocumentServiceSupport.IsSupported(service).Should().BeTrue();
        GrammarCorrectionServiceAvailability.IsAvailable(service, Language.English).Should().BeFalse();
        var tested = new Dictionary<string, bool> { [id] = true };
        LongDocumentServiceSupport.IsReadyForSelection(service, tested).Should().BeFalse();

        if (service is Easydict.TranslationService.Services.OpenRouterService openRouter)
            openRouter.Configure("test-router-key");
        else
            ((Easydict.TranslationService.Services.OrcaRouterService)service).Configure("test-router-key");

        foreach (var language in new[] { Language.Auto, Language.English, Language.SimplifiedChinese })
            GrammarCorrectionServiceAvailability.IsAvailable(service, language).Should().BeTrue();
        LongDocumentServiceSupport.IsReadyForSelection(service, new Dictionary<string, bool>()).Should().BeFalse();
        LongDocumentServiceSupport.IsReadyForSelection(service, tested).Should().BeTrue();
    }

    [Fact]
    public void IsReadyForSelection_TreatsReadyLocalModelAsReadyWithoutServiceTestStatus()
    {
        var service = new FakeLocalModelTranslationService(
            "windows-local-ai",
            LocalModelState.Ready);

        var ready = LongDocumentServiceSupport.IsReadyForSelection(
            service,
            new Dictionary<string, bool>());

        ready.Should().BeTrue("local model readiness is tracked by provider status, not by service test state");
    }

    [Fact]
    public void IsReadyForSelection_TreatsUnpreparedLocalModelAsNotReady()
    {
        var service = new FakeLocalModelTranslationService(
            "windows-local-ai",
            LocalModelState.NeedsPreparation);

        var ready = LongDocumentServiceSupport.IsReadyForSelection(
            service,
            new Dictionary<string, bool>
            {
                [service.ServiceId] = true,
            });

        ready.Should().BeFalse("stale service test state must not hide current local model preparation state");
    }

    [Fact]
    public void IsReadyForSelection_UsesPersistedTestStatusForNonLocalServices()
    {
        var service = new FakeTranslationService("google");

        LongDocumentServiceSupport.IsReadyForSelection(service, new Dictionary<string, bool>())
            .Should().BeFalse();

        LongDocumentServiceSupport.IsReadyForSelection(
                service,
                new Dictionary<string, bool> { [service.ServiceId] = true })
            .Should().BeTrue();
    }

    [Fact]
    public void IsSupported_IncludesAgentCliStreamingServices()
    {
        using var httpClient = new HttpClient();

        LongDocumentServiceSupport.IsSupported(new ClaudeCodeService(httpClient)).Should().BeTrue();
        LongDocumentServiceSupport.IsSupported(new CodexCliService(httpClient)).Should().BeTrue();
    }

    [Fact]
    public void IsSupported_ExcludesCopilotServicesFromDocumentTranslation()
    {
        var copilotProfile = new AiServiceProfile
        {
            ProfileId = "copilot-profile",
            ServiceId = "ai-profile:copilot-profile",
            ProviderType = "copilot",
            Name = "Copilot"
        };
        var openAiProfile = new AiServiceProfile
        {
            ProfileId = "openai-profile",
            ServiceId = "ai-profile:openai-profile",
            ProviderType = "openai",
            Name = "Work account"
        };

        var legacySupported = LongDocumentServiceSupport.IsSupported(new FakeStreamingService("copilot"));
        var profileSupported = LongDocumentServiceSupport.IsSupported(
            new FakeStreamingService(copilotProfile.ServiceId), [copilotProfile, openAiProfile]);
        var unrelatedSupported = LongDocumentServiceSupport.IsSupported(
            new FakeStreamingService(openAiProfile.ServiceId), [copilotProfile, openAiProfile]);

        legacySupported.Should().BeFalse("the legacy Copilot worker has no long-document adapter");
        profileSupported.Should().BeFalse();
        unrelatedSupported.Should().BeTrue("one unsupported profile must not hide unrelated providers");

        static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        TractEvidenceObservation.WriteFingerprint(output, "copilot.longdoc.expected", "fingerprint",
            Fingerprint("False,False,True"));
        TractEvidenceObservation.WriteFingerprint(output, "copilot.longdoc.actual", "fingerprint",
            Fingerprint($"{legacySupported},{profileSupported},{unrelatedSupported}"));
    }

    private class FakeTranslationService : ITranslationService
    {
        public FakeTranslationService(string serviceId)
        {
            ServiceId = serviceId;
        }

        public string ServiceId { get; }
        public string DisplayName => ServiceId;
        public bool RequiresApiKey => false;
        public bool IsConfigured { get; init; } = true;
        public IReadOnlyList<Language> SupportedLanguages { get; } =
        [
            Language.English,
            Language.SimplifiedChinese,
        ];

        public bool SupportsLanguagePair(Language from, Language to)
        {
            return to != Language.Auto
                && (from == Language.Auto || SupportedLanguages.Contains(from))
                && SupportedLanguages.Contains(to);
        }

        public Task<TranslationResult> TranslateAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new TranslationResult
            {
                OriginalText = request.Text,
                TranslatedText = request.Text,
                DetectedLanguage = request.FromLanguage,
                TargetLanguage = request.ToLanguage,
                ServiceName = DisplayName,
            });
        }

        public Task<Language> DetectLanguageAsync(
            string text,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Language.Auto);
        }
    }

    private sealed class FakeStreamingService : FakeTranslationService, IStreamTranslationService
    {
        public FakeStreamingService(string serviceId)
            : base(serviceId)
        {
        }

        public bool IsStreaming => true;

        public async IAsyncEnumerable<string> TranslateStreamAsync(
            TranslationRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return request.Text;
        }
    }

    private sealed class FakeLocalModelTranslationService : FakeTranslationService, ILocalModelProvider
    {
        private readonly LocalModelState _state;

        public FakeLocalModelTranslationService(string serviceId, LocalModelState state)
            : base(serviceId)
        {
            _state = state;
        }

        public event EventHandler<LocalModelStatus>? StatusChanged
        {
            add { }
            remove { }
        }

        public LocalModelStatus GetStatus()
        {
            return new LocalModelStatus(_state, "Test_Status");
        }

        public Task<LocalModelStatus> PrepareAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(GetStatus());
        }
    }
}
