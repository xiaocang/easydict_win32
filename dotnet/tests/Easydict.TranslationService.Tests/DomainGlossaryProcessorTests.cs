using Easydict.TranslationService.Models;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests;

public sealed class DomainGlossaryProcessorTests
{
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
