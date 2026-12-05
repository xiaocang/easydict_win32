using Easydict.TranslationService.Models;
using Easydict.WinUI.Services.Workers;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services.Workers;

public sealed class CopilotWorkerClientTests
{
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

        prompt.Should().Contain("from en to ja");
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

        prompt.Should().Contain("from et to sk");
        prompt.Should().NotContain("to en");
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
}
