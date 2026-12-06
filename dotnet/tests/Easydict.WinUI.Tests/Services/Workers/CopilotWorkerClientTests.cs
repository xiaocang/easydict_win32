using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Easydict.Testing;
using Easydict.TranslationService;
using Easydict.TranslationService.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Services.Workers;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Easydict.WinUI.Tests.Services.Workers;

public sealed class CopilotWorkerClientTests(ITestOutputHelper output)
{
    [Fact]
    public void BuildGrammarPrompt_UsesSharedCorrectionRulesAndKeepsTheLanguage()
    {
        var request = new GrammarCorrectionRequest
        {
            Text = "She go to school yesterday.",
            Language = Language.English,
            IncludeExplanations = true
        };

        var prompt = CopilotWorkerClient.BuildGrammarPrompt(request);

        prompt.Should().Contain("grammar correction expert");
        prompt.Should().Contain("NEVER translate the text");
        prompt.Should().Contain("MUST remain in English");
        prompt.Should().Contain("She go to school yesterday.");
        Observe("copilot.correction.prompt.expected",
            $"{Easydict.TranslationService.Services.GrammarCorrectionPromptResources.SystemPromptWithExplanation}\n\nCorrect the grammar in the following English text. The result MUST remain in English:\n\n{request.Text}".Replace("\r\n", "\n"));
        Observe("copilot.correction.prompt.actual", prompt.Replace("\r\n", "\n"));
    }

    [Fact]
    public void BuildContextPrompt_CarriesSourceTranslationContextAndTargetLanguage()
    {
        var request = new TranslationRefinementRequest(
            SourceText: "The bank is closed.",
            TranslatedText: "银行关门了。",
            TargetLanguage: Language.SimplifiedChinese,
            Context: "This is about a river bank, not a financial institution.");

        var prompt = CopilotWorkerClient.BuildContextPrompt(request);

        prompt.Should().Contain("Revise the translation");
        prompt.Should().Contain("TargetLanguage: Chinese (Simplified)");
        prompt.Should().Contain("The bank is closed.");
        prompt.Should().Contain("银行关门了。");
        prompt.Should().Contain("river bank");
        var payloadStart = prompt.IndexOf("\n\n", StringComparison.Ordinal);
        payloadStart.Should().BeGreaterThanOrEqualTo(0);
        var payload = JsonSerializer.Deserialize<TranslationRefinementRequest>(prompt[(payloadStart + 2)..]);
        payload.Should().Be(request);
        Observe("copilot.context.prompt.expected", JsonSerializer.Serialize(request));
        Observe("copilot.context.prompt.actual", JsonSerializer.Serialize(payload));
    }

    [Fact]
    public void BuildPrompt_UsesAutomaticDirectionInsteadOfAutoTarget()
    {
        var request = new TranslationRequest
        {
            Text = "hello world",
            FromLanguage = Language.Auto,
            ToLanguage = Language.Auto,
            AutomaticDirection = new AutomaticLanguageDirection(Language.English, Language.SimplifiedChinese)
        };

        var prompt = CopilotWorkerClient.BuildPrompt(request);

        prompt.Should().Contain("first language is English");
        prompt.Should().Contain("second language is Chinese (Simplified)");
        prompt.Should().Contain("If the source language is English, translate into Chinese (Simplified)");
        prompt.Should().NotContain("to auto");
        prompt.Should().EndWith("hello world");
        Observe("copilot.prompt.automatic.expected", request.AutomaticDirection!.BuildInstruction() + "\nhello world");
        Observe("copilot.prompt.automatic.actual", prompt);
    }

    [Fact]
    public void BuildPrompt_UsesExplicitTargetWhenAnsweringWithoutAutomaticDirection()
    {
        var request = new TranslationRequest
        {
            Text = "hello world",
            FromLanguage = Language.English,
            ToLanguage = Language.Japanese
        };

        var prompt = CopilotWorkerClient.BuildPrompt(request);

        prompt.Should().Contain("from English to Japanese");
        prompt.Should().Contain("Return only the translated text");
        prompt.Should().EndWith("hello world");
    }

    [Fact]
    public void BuildPrompt_KeepsTargetLanguageThatPreviouslyFellBackToEnglish()
    {
        var request = new TranslationRequest
        {
            Text = "tere",
            FromLanguage = Language.Estonian,
            ToLanguage = Language.Slovak
        };

        var prompt = CopilotWorkerClient.BuildPrompt(request);

        prompt.Should().Contain("from Estonian to Slovak");
        prompt.Should().NotContain("to en");
    }

    [Fact]
    public void BuildPrompt_KeepsClassicalChineseDistinctFromSimplified()
    {
        var request = new TranslationRequest
        {
            Text = "学而时习之",
            FromLanguage = Language.ClassicalChinese,
            ToLanguage = Language.English
        };

        var prompt = CopilotWorkerClient.BuildPrompt(request);

        prompt.Should().Contain("from Classical Chinese to English");
        prompt.Should().NotContain("zh-CN");

        const string instruction = "Return only the translated text, with no quotes or explanation:";
        Observe("copilot.prompt.explicit.expected", $"Translate the following text from Classical Chinese to English. {instruction}\n{request.Text}");
        Observe("copilot.prompt.explicit.actual", prompt);

        var reverse = new TranslationRequest
        {
            Text = "Learn and practice often.",
            FromLanguage = Language.English,
            ToLanguage = Language.ClassicalChinese
        };
        Observe("copilot.prompt.target.expected", $"Translate the following text from English to Classical Chinese. {instruction}\n{reverse.Text}");
        Observe("copilot.prompt.target.actual", CopilotWorkerClient.BuildPrompt(reverse));
    }

    [Fact]
    public void SettingsSnapshotFactory_TracksProxyChangesWithoutAppRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "easydict-copilot-proxy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "settings.json"), "{}");
            var settings = new SettingsService(directory);
            using var client = new CopilotWorkerClient(settings);

            client.CurrentSettingsSnapshot.ProxyEnabled.Should().BeFalse();

            settings.ProxyEnabled = true;
            settings.ProxyUri = "http://127.0.0.1:7890";

            client.CurrentSettingsSnapshot.ProxyEnabled.Should().BeTrue();
            client.CurrentSettingsSnapshot.ProxyUri.Should().Be("http://127.0.0.1:7890");
            Observe("copilot.proxy.expected", $"{settings.ProxyEnabled}:{settings.ProxyUri}");
            var snapshot = client.CurrentSettingsSnapshot;
            Observe("copilot.proxy.actual", $"{snapshot.ProxyEnabled}:{snapshot.ProxyUri}");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task WaitForAuthentication_StopsPollingWhenSettingsPageLifetimeIsCancelled()
    {
        using var lifetime = new CancellationTokenSource();
        var calls = 0;

        var task = CopilotLoginPoller.WaitForAuthenticationAsync(
            _ =>
            {
                calls++;
                return Task.FromResult(new CopilotWorkerClient.CopilotLoginAdvanceResult());
            },
            TimeSpan.FromMilliseconds(10),
            DateTimeOffset.UtcNow.AddSeconds(30),
            lifetime.Token);

        await Task.Delay(40);
        lifetime.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        calls.Should().BeLessThan(20, "abandoned sign-in polling must stop once the page unloads");
    }

    [Fact]
    public async Task WaitForAuthentication_ReturnsAsSoonAsAuthorizationCompletes()
    {
        var result = await CopilotLoginPoller.WaitForAuthenticationAsync(
            _ => Task.FromResult(new CopilotWorkerClient.CopilotLoginAdvanceResult { Authenticated = true }),
            TimeSpan.FromMilliseconds(1),
            DateTimeOffset.UtcNow.AddSeconds(5),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Authenticated.Should().BeTrue();
    }
    private void Observe(
        string eventName,
        string value,
        [System.Runtime.CompilerServices.CallerMemberName] string member = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        TractEvidenceObservation.WriteFingerprint(output, eventName, "fingerprint", fingerprint,
            callerMemberName: member, callerLineNumber: line);
    }
}
