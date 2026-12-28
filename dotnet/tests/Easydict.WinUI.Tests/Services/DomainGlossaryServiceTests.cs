using Easydict.TranslationService.ContentPreservation;
using Easydict.TranslationService.FormulaProtection;
using Easydict.TranslationService.LongDocument;
using Easydict.TranslationService.Models;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

public sealed class DomainGlossaryServiceTests
{
    [Fact]
    public void ApplyTerms_RewritesTextAndMeaningsButPreservesUrlsAndRawResult()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["large language model"] = "大语言模型",
            ["0"] = "零"
        };
        var raw = new TranslationResult
        {
            TranslatedText = "[large language model](https://example.com/large-language-model/0) and large language model 0",
            OriginalText = "source",
            ServiceName = "dictionary",
            TargetLanguage = Language.SimplifiedChinese,
            WordResult = new WordResult
            {
                Definitions =
                [
                    new Definition
                    {
                        PartOfSpeech = "noun",
                        Meanings = ["large language model at https://example.com/large-language-model/0"]
                    }
                ]
            }
        };

        var rewritten = DomainGlossaryService.ApplyTerms(raw, terms);

        rewritten.TranslatedText.Should().Be(
            "[大语言模型](https://example.com/large-language-model/0) and 大语言模型 零");
        rewritten.WordResult!.Definitions![0].Meanings![0].Should().Be(
            "大语言模型 at https://example.com/large-language-model/0");
        raw.TranslatedText.Should().Contain("and large language model 0");
        raw.WordResult!.Definitions![0].Meanings![0].Should().StartWith("large language model");
    }

    [Fact]
    public void ApplyTerms_PreservesMddRichEntryTextAcrossDisplayCopyAndReplace()
    {
        var result = new TranslationResult
        {
            OriginalText = "entry",
            TranslatedText = "precision is high",
            RawHtml = "<p><strong>precision</strong> is high</p>",
            TargetLanguage = Language.SimplifiedChinese,
            ServiceName = "dictionary"
        };
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率"
        };

        var processed = DomainGlossaryService.ApplyTerms(result, terms);

        processed.RawHtml.Should().Be("<p><strong>precision</strong> is high</p>");
        processed.TranslatedText.Should().Be("precision is high");
        processed.Should().BeSameAs(result,
            "display uses RawHtml while copy and replacement use TranslatedText, so rich entries must remain unchanged");
    }

    [Fact]
    public void ApplyTerms_PreservesRelativeMarkdownReferenceDestinations()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["large language model"] = "大语言模型",
            ["0"] = "零"
        };

        var rewritten = DomainGlossaryService.ReplaceTerms(
            "[model]: /large-language-model/0\nlarge language model 0",
            terms);

        rewritten.Should().Be("[model]: /large-language-model/0\n大语言模型 零");
    }

    [Fact]
    public void ApplyTerms_PreservesCrLfFencedCodeAndRewritesSameTermOutsideFence()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision_score"] = "精确率"
        };
        const string markdown = "```\r\nprecision_score\r\n```\r\nprecision_score";

        var rewritten = DomainGlossaryService.ReplaceTerms(markdown, terms);

        rewritten.Should().Be("```\r\nprecision_score\r\n```\r\n精确率");
    }

    [Theory]
    [InlineData("[metric][precision]\n[precision]: /metric\nprecision", "[metric][precision]\n[precision]: /metric\n精确率")]
    [InlineData("[precision][]\n[precision]: /metric\nprecision", "[precision][]\n[precision]: /metric\n精确率")]
    [InlineData("[precision]\n[precision]: /metric\nprecision", "[precision]\n[precision]: /metric\n精确率")]
    [InlineData("![precision]\n[precision]: /metric\nprecision", "![precision]\n[precision]: /metric\n精确率")]
    [InlineData("![precision][]\n[precision]: /metric\nprecision", "![precision][]\n[precision]: /metric\n精确率")]
    public void ApplyTerms_PreservesDefinedMarkdownReferenceIds(string markdown, string expected)
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率"
        };

        DomainGlossaryService.ReplaceTerms(markdown, terms).Should().Be(expected);
    }

    [Fact]
    public void ApplyTerms_PreservesBareEmailsAndMarkdownEmailLinkDestinations()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率"
        };
        const string text = "precision@example.com and user+precision@precision.example and precision@localhost; [contact](mailto:precision@example.com) precision";

        DomainGlossaryService.ReplaceTerms(text, terms).Should().Be(
            "precision@example.com and user+precision@precision.example and precision@localhost; [contact](mailto:precision@example.com) 精确率");
    }

    [Fact]
    public void ApplyTerms_PreservesInlineAndFencedMarkdownCode()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["large language model"] = "大语言模型"
        };
        const string markdown = "A large language model uses `large language model` and ``large language model``.\n\n```csharp\nvar name = \"large language model\";\n```\n\n~~~\nlarge language model\n~~~";

        var rewritten = DomainGlossaryService.ReplaceTerms(markdown, terms);

        rewritten.Should().Be("A 大语言模型 uses `large language model` and ``large language model``.\n\n```csharp\nvar name = \"large language model\";\n```\n\n~~~\nlarge language model\n~~~");
    }

    [Fact]
    public void ApplyTerms_PreservesParenthesizedUrlPartsAndRewritesOutsideUrl()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率"
        };

        DomainGlossaryService.ReplaceTerms(
                "https://example.com/search?q=(precision) and precision",
                terms)
            .Should().Be("https://example.com/search?q=(precision) and 精确率");
    }

    [Fact]
    public void ApplyTerms_PreservesGlossaryTermsInsideUnderscoreIdentifiers()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率",
            ["recall"] = "召回率"
        };

        DomainGlossaryService.ReplaceTerms("precision_score recall_at_k", terms)
            .Should().Be("precision_score recall_at_k");
    }

    [Fact]
    public void ApplyTerms_StillRewritesGlossaryTermsInOrdinaryProse()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率",
            ["recall"] = "召回率"
        };

        DomainGlossaryService.ReplaceTerms("precision and recall", terms)
            .Should().Be("精确率 and 召回率");
    }

    [Fact]
    public void ApplyTerms_RewritesExplicitWholeUnderscoreTerm()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率",
            ["precision_score"] = "精确率分数"
        };

        DomainGlossaryService.ReplaceTerms("precision_score precision", terms)
            .Should().Be("精确率分数 精确率");
    }

    [Fact]
    public void ApplyTerms_RewritesCurrencySurroundingProseButPreservesDollarMath()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率"
        };
        const string text = "The fee is $5 and precision costs $8. The formula is $\\alpha + precision$.";

        DomainGlossaryService.ReplaceTerms(text, terms).Should().Be(
            "The fee is $5 and 精确率 costs $8. The formula is $\\alpha + precision$.");
    }

    [Fact]
    public void ApplyTerms_PreservesNestedParenthesesInUrlAndRewritesOutsideUrl()
    {
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率"
        };

        DomainGlossaryService.ReplaceTerms(
                "https://example.com/search?q=(outer(precision)) and precision",
                terms)
            .Should().Be("https://example.com/search?q=(outer(precision)) and 精确率");
    }

    [Fact]
    public void ApplyTerms_PreservesFormulaPlaceholdersAndExactSpansWhileRewritingProse()
    {
        const string source = "The precision of \\alpha equals (x1, ..., xn); precision after.";
        var preservation = new FormulaPreservationService();
        var context = new BlockContext
        {
            Text = source,
            BlockType = SourceBlockType.Paragraph
        };
        var protectedBlock = preservation.Protect(
            context,
            new ProtectionPlan { Mode = PreservationMode.None, SkipTranslation = false });
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["precision"] = "精确率",
            ["v0"] = "初始速度",
            ["x1"] = "错误"
        };

        protectedBlock.ProtectedText.Should().Contain("{v0}");
        protectedBlock.SoftSpans.Should().ContainSingle(span => span.RequiresExactPreservation);

        var rewritten = DomainGlossaryService.ReplaceTerms(protectedBlock.ProtectedText, terms);
        var restored = preservation.Restore(rewritten, protectedBlock);

        restored.Status.Should().Be(RestoreStatus.FullRestore,
            $"ProtectedText='{protectedBlock.ProtectedText}', rewritten='{rewritten}', restored='{restored.Text}'");
        restored.Text.Should().Be("The 精确率 of \\alpha equals (x1, ..., xn); 精确率 after.");
    }
}
