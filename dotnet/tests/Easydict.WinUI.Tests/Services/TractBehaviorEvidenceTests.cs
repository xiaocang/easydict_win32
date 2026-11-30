using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// Executes the small core behaviors described by contracts/*.behavior.yaml and writes
/// Tract evidence from observed test inputs/outputs. Evidence deliberately contains only
/// hashes for settings and translation text, never API keys or user content.
/// </summary>
[Trait("Category", "Configuration")]
public sealed class TractBehaviorEvidenceTests
{
    [Fact]
    public void SavingSettingsPreservesUneditedServiceConfigurationAcrossRestart()
    {
        using var directory = new TestDirectory();
        const string fixtureKey = "tract-test-key-not-a-credential";
        const string fixtureEndpoint = "https://tract-fixture.invalid/v1";
        const string fixtureModel = "tract-fixture-model";

        var seeded = new SettingsService(directory.Path)
        {
            OpenAIApiKey = fixtureKey,
            OpenAIEndpoint = fixtureEndpoint,
            OpenAIModel = fixtureModel,
        };
        seeded.Save();
        var beforeFingerprint = Fingerprint(fixtureKey, fixtureEndpoint, fixtureModel);

        // A separate SettingsService instance simulates opening Settings and saving an
        // unrelated preference without visiting or editing the Services tab.
        var settingsPage = new SettingsService(directory.Path) { UILanguage = "en-US" };
        settingsPage.Save();

        // Reconstruct from disk to verify the persisted state, not the in-memory instance.
        var restarted = new SettingsService(directory.Path);
        var afterFingerprint = Fingerprint(
            restarted.OpenAIApiKey,
            restarted.OpenAIEndpoint,
            restarted.OpenAIModel);
        afterFingerprint.Should().Be(beforeFingerprint);

        WriteEvidence(
            "settings.jsonl",
            "settings.save",
            [
                Event("settings.service_configuration.before_save", 2,
                    new { fingerprint = beforeFingerprint }),
                Event("settings.service_configuration.after_restart", 3,
                    new { fingerprint = afterFingerprint }),
            ]);
    }

    [Fact]
    public async Task TranslationPipelineReturnsSuccessfulProviderTextUnchanged()
    {
        using var manager = new TranslationManager();
        const string sourceText = "This is a contract fixture sentence.";
        const string providerText = "这是合同测试句子。";
        var service = new FixedTranslationService(providerText);
        manager.RegisterService(service);

        var request = new TranslationRequest
        {
            Text = sourceText,
            FromLanguage = Language.English,
            ToLanguage = Language.SimplifiedChinese,
        };
        var result = await manager.TranslateAsync(request, serviceId: service.ServiceId);
        result.TranslatedText.Should().Be(providerText);

        WriteEvidence(
            "translation.jsonl",
            "translation.request",
            [
                Event("translation.provider_result", 2,
                    new { translated_text = Fingerprint(providerText) }),
                Event("translation.pipeline_result", 3,
                    new { translated_text = Fingerprint(result.TranslatedText) }),
            ]);
    }

    private static object Event(string name, int sequence, object data) => new
    {
        type = "event",
        id = $"{sequence}-{name}",
        trace_id = "tract-behavior-tests",
        scope_id = "tract-behavior-tests",
        seq = sequence,
        name,
        kind = "emit",
        data,
    };

    private static void WriteEvidence(string fileName, string scopeName, object[] events)
    {
        var outputDirectory = Environment.GetEnvironmentVariable("TRACT_EVIDENCE_DIR");
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            outputDirectory = Path.Combine(Path.GetTempPath(), "Easydict.TractEvidence");
        }

        Directory.CreateDirectory(outputDirectory);
        var records = new List<object>
        {
            new
            {
                type = "meta",
                spec = "tract-evidence/0.1",
                run_id = $"{Environment.ProcessId}-{Guid.NewGuid():N}",
                sdk = "easydict-winui-tests/1",
                ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
            new
            {
                type = "event",
                id = "tract-behavior-tests",
                trace_id = "tract-behavior-tests",
                scope_id = "tract-behavior-tests",
                seq = 1,
                name = scopeName,
                kind = "scope",
            },
        };
        records.AddRange(events);
        records.Add(new
        {
            type = "close",
            trace_id = "tract-behavior-tests",
            scope_id = "tract-behavior-tests",
            complete = true,
            pending_async = 0,
        });

        var content = string.Join(Environment.NewLine, records.Select(record => JsonSerializer.Serialize(record))) + Environment.NewLine;
        File.WriteAllText(Path.Combine(outputDirectory, fileName), content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string Fingerprint(params string?[] values)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(values));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private sealed class FixedTranslationService(string translatedText) : ITranslationService
    {
        public string ServiceId => "tract-fixture";
        public string DisplayName => "Tract fixture";
        public bool RequiresApiKey => false;
        public bool IsConfigured => true;
        public IReadOnlyList<Language> SupportedLanguages => [Language.English, Language.SimplifiedChinese];
        public bool SupportsLanguagePair(Language from, Language to) => true;
        public Task<Language> DetectLanguageAsync(string text, CancellationToken cancellationToken = default) =>
            Task.FromResult(Language.Auto);
        public Task<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TranslationResult
            {
                OriginalText = request.Text,
                TranslatedText = translatedText,
                TargetLanguage = request.ToLanguage,
                ServiceName = DisplayName,
            });
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "Easydict.TractSettings", Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
