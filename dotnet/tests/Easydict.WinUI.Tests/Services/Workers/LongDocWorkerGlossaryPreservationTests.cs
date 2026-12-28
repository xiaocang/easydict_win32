extern alias LongDocWorker;

using Easydict.SidecarClient.Protocol;
using Easydict.TranslationService.Models;
using FluentAssertions;
using WorkerDomainGlossary = LongDocWorker::Easydict.Workers.LongDoc.Infrastructure.WorkerDomainGlossary;
using Xunit;

namespace Easydict.WinUI.Tests.Services.Workers;

public class LongDocWorkerGlossaryPreservationTests
{
    [Fact]
    public void Glossary_PreservesExactDollarWrappedTuple_ButTranslatesOutsideOccurrence()
    {
        var snapshot = new SettingsSnapshot
        {
            DomainGlossaryEnabled = true,
            CustomGlossaryTerms = "x1 => 错误"
        };
        var request = new TranslationRequest
        {
            Text = "The tuple $(x1, ..., xn)$ is a sequence.",
            FromLanguage = Language.English,
            ToLanguage = Language.SimplifiedChinese
        };
        var result = new TranslationResult
        {
            OriginalText = request.Text,
            ServiceName = "stub",
            TargetLanguage = Language.SimplifiedChinese,
            TranslatedText = "序列中的元组是 (x1, ..., xn)，而 x1 表示一个变量。"
        };

        var applied = WorkerDomainGlossary.Apply(snapshot, request, result);

        applied.TranslatedText.Should().Be("序列中的元组是 (x1, ..., xn)，而 错误 表示一个变量。");
    }
}
