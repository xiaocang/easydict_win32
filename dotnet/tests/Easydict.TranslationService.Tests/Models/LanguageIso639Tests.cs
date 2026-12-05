using Easydict.TranslationService.Models;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests.Models;

public class LanguageIso639Tests
{
    [Theory]
    [InlineData(Language.Slovak, "sk")]
    [InlineData(Language.Slovenian, "sl")]
    [InlineData(Language.Estonian, "et")]
    [InlineData(Language.Latvian, "lv")]
    [InlineData(Language.Lithuanian, "lt")]
    public void ToIso639_MapsBalticAndSlavicLanguages(Language language, string expected)
    {
        language.ToIso639().Should().Be(expected);
    }

    [Theory]
    [InlineData("sk", Language.Slovak)]
    [InlineData("sl", Language.Slovenian)]
    [InlineData("et", Language.Estonian)]
    [InlineData("lv", Language.Latvian)]
    [InlineData("lt", Language.Lithuanian)]
    public void FromIso639_RoundTripsTheSameCodes(string code, Language expected)
    {
        LanguageCodes.FromIso639(code).Should().Be(expected);
    }
}
