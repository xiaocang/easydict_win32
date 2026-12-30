using System.Globalization;
using Easydict.TranslationService.Models;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests;

public sealed class DomainGlossaryProcessorTests
{
    [Fact]
    public void GetTermsSnapshot_CachesAndInvalidatesWhenGlossaryFileChanges()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"easydict_glossary_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var filePath = Path.Combine(directory, "glossary.txt");
        try
        {
            File.WriteAllText(filePath, "precision => 精度");
            var originalLastWriteTime = File.GetLastWriteTimeUtc(filePath);
            var first = DomainGlossaryProcessor.GetTermsSnapshot("", filePath);
            var cached = DomainGlossaryProcessor.GetTermsSnapshot("", filePath);

            cached.Should().BeSameAs(first);
            first["precision"].Should().Be("精度");

            File.WriteAllText(filePath, "precision => 精准");
            File.SetLastWriteTimeUtc(filePath, originalLastWriteTime);
            var updated = DomainGlossaryProcessor.GetTermsSnapshot("", filePath);

            updated.Should().NotBeSameAs(first);
            updated["precision"].Should().Be("精准");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CreateTerms_ReturnsImmutableSnapshot()
    {
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        ((IDictionary<string, string>)terms).IsReadOnly.Should().BeTrue();
        terms["precision"].Should().Be("精度");
    }

    [Fact]
    public void ReplaceTerms_UsesSharedProtectionForMoneyFormulaUrlEmailAndMarkdown()
    {
        const string text = "Fee $5 and precision costs $8; formula $\\alpha + precision$; inline \\(precision + \\alpha\\); display \\[precision = \\frac{a}{b}\\]; escaped \\\\(precision + precision\\\\); URL https://example.com/search?q=(outer(precision)); mail precision@example.com; precision; `precision`; [precision](https://example.com/precision)";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        var rewritten = DomainGlossaryProcessor.ReplaceTerms(text, terms);

        rewritten.Should().Be(
            "Fee $5 and 精度 costs $8; formula $\\alpha + precision$; inline \\(precision + \\alpha\\); display \\[precision = \\frac{a}{b}\\]; escaped \\\\(精度 + 精度\\\\); URL https://example.com/search?q=(outer(precision)); mail precision@example.com; 精度; `precision`; [精度](https://example.com/precision)");
    }

    [Fact]
    public void ReplaceTerms_ProtectsInternationalizedEmailDomainsAndRewritesOutsideTerm()
    {
        const string text = "precision@例子.中国; precision@例子。precision.cn; precision@例子．precision.cn; precision@例子｡precision.cn; precision@𠮷.中国; precision@example.com; precision@xn--fsqu00a.xn--fiqs8s; precision";
        var terms = DomainGlossaryProcessor.CreateTerms(null);

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("precision@例子.中国; precision@例子。precision.cn; precision@例子．precision.cn; precision@例子｡precision.cn; precision@𠮷.中国; precision@example.com; precision@xn--fsqu00a.xn--fiqs8s; 精确率");
    }

    [Fact]
    public void ReplaceTerms_PreservesEmailAtSentenceEndAndRewritesIncompleteAddress()
    {
        const string text = "Contact precision@example.com.; 请联系 precision@例子.中国。; Pattern precision@; Email precision@example.com. Thanks.";
        var terms = DomainGlossaryProcessor.CreateTerms(null);

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("Contact precision@example.com.; 请联系 precision@例子.中国。; Pattern 精确率@; Email precision@example.com. Thanks.");
    }

    [Fact]
    public void ReplaceTerms_RewritesLinkTextButPreservesNestedParenthesisDestination()
    {
        const string text = "[precision](docs/(a/(precision)))";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("[精度](docs/(a/(precision)))");
    }

    [Fact]
    public void ReplaceTerms_PreservesAngleBracketDestinationWithUnbalancedParenthesis()
    {
        const string text = "[precision](<docs/(precision>)";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("[精度](<docs/(precision>)");
    }

    [Fact]
    public void ReplaceTerms_EscapedBracketInLinkLabelDoesNotShiftDestinationRange()
    {
        const string text = "[literal \\](precision)](docs/precision)";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("[literal \\](精度)](docs/precision)");
    }

    [Fact]
    public void ReplaceTerms_MapsRepeatedNestedDestinationsInQuotedMultilineLink()
    {
        const string text = "> [a\r\n> ![precision](docs/precision)](docs/precision)";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("> [a\r\n> ![精度](docs/precision)](docs/precision)");
    }

    [Fact]
    public void ReplaceTerms_MapsRepeatedNestedDestinationsInMultilineListLink()
    {
        const string text = "- [a\r\n  ![precision](docs/precision)](docs/precision)";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("- [a\r\n  ![精度](docs/precision)](docs/precision)");
    }

    [Fact]
    public void ReplaceTerms_MapsRepeatedNestedDestinationsAfterCodeInLinkLabel()
    {
        const string text = "> [`docs/precision`\r\n> ![precision](docs/precision)](docs/precision)";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("> [`docs/precision`\r\n> ![精度](docs/precision)](docs/precision)");
    }

    [Fact]
    public void ReplaceTerms_PreservesRepeatedDestinationForNestedImageAndLink()
    {
        const string text = "[![precision](docs/precision)](docs/precision)";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("[![精度](docs/precision)](docs/precision)");
    }

    [Fact]
    public void ReplaceTerms_PreservesDifferentDestinationsForNestedImageAndLink()
    {
        const string text = "[![precision](docs/image)](docs/page)";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("[![精度](docs/image)](docs/page)");
    }

    [Fact]
    public void ReplaceTerms_DoesNotUseCodeInLinkLabelToLocateRepeatedDestination()
    {
        const string text = "[![`docs/outer`](docs/inner)](docs/outer)";
        var terms = DomainGlossaryProcessor.CreateTerms("outer => 外\ninner => 内");

        DomainGlossaryProcessor.ReplaceTerms(text, terms).Should().Be(text);
    }

    [Fact]
    public void ReplaceTerms_MapsQuotedMultilineDestinationBackToOriginalSource()
    {
        const string text = "> [a\r\n> b](docs/precision)\r\n\r\nprecision";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("> [a\r\n> b](docs/precision)\r\n\r\n精度");
    }

    [Fact]
    public void ReplaceTerms_UnclosedLinkDestinationDoesNotProtectFollowingParagraph()
    {
        const string text = "[precision](unfinished\n\nThen precision.";
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms)
            .Should().Be("[精度](unfinished\n\nThen 精度.");
    }

    [Fact]
    public void ReplaceTerms_AsciiMatchingIsCultureInvariantUnderTurkishCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var terms = DomainGlossaryProcessor.CreateTerms("precision inference => 精度推理");

            DomainGlossaryProcessor.ReplaceTerms("PRECISION INFERENCE precision inference", terms)
                .Should().Be("精度推理 精度推理");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void ReplaceTerms_EscapedCurrencyDollarDoesNotConsumeFollowingFormula()
    {
        const string text = @"Cost \$5; formula $\alpha+1$";
        var terms = DomainGlossaryProcessor.CreateTerms("alpha = 阿尔法");

        DomainGlossaryProcessor.ReplaceTerms(text, terms).Should().Be(text);
    }

    [Theory]
    [InlineData(
        "precision outside\r\n```text\r\nprecision\r\n```\r\nprecision after",
        "精度 outside\r\n```text\r\nprecision\r\n```\r\n精度 after")]
    [InlineData(
        "precision outside\r\n> ```text\r\n> precision\r\n> ```\r\nprecision after",
        "精度 outside\r\n> ```text\r\n> precision\r\n> ```\r\n精度 after")]
    [InlineData(
        "precision outside\r\n\r\n    precision\r\n\r\nprecision after",
        "精度 outside\r\n\r\n    precision\r\n\r\n精度 after")]
    [InlineData(
        "precision outside\n\n \tprecision\n\nprecision after",
        "精度 outside\n\n \tprecision\n\n精度 after")]
    [InlineData(
        "precision outside\n\n  \tprecision\n\nprecision after",
        "精度 outside\n\n  \tprecision\n\n精度 after")]
    [InlineData(
        "precision outside\n\n   \tprecision\n\nprecision after",
        "精度 outside\n\n   \tprecision\n\n精度 after")]
    [InlineData(
        "precision outside\r\n\r\n \tprecision\r\n\r\nprecision after",
        "精度 outside\r\n\r\n \tprecision\r\n\r\n精度 after")]
    [InlineData(
        "precision outside\r\n\r\n  \tprecision\r\n\r\nprecision after",
        "精度 outside\r\n\r\n  \tprecision\r\n\r\n精度 after")]
    [InlineData(
        ">     precision\r\n> outside",
        ">     precision\r\n> outside")]
    [InlineData(
        "-     precision\r\n- outside",
        "-     precision\r\n- outside")]
    public void ReplaceTerms_UsesMarkdigCodeRangesAndRewritesOutsideCode(string text, string expected)
    {
        var terms = DomainGlossaryProcessor.CreateTerms("precision => 精度");

        DomainGlossaryProcessor.ReplaceTerms(text, terms).Should().Be(expected);
    }

    [Fact]
    public void ApplyTerms_PreservesMddRichEntryAcrossDisplayCopyAndReplace()
    {
        var result = new TranslationResult
        {
            OriginalText = "entry",
            TranslatedText = "precision is high",
            RawHtml = "<p><strong>precision</strong> is high</p>",
            TargetLanguage = Language.SimplifiedChinese,
            ServiceName = "dictionary"
        };

        DomainGlossaryProcessor.ApplyTerms(result, DomainGlossaryProcessor.CreateTerms("precision => 精度"))
            .Should().BeSameAs(result);
    }
}
