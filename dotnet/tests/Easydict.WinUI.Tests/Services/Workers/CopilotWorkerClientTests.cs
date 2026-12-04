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
}
