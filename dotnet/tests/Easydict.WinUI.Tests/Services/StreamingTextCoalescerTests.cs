using Easydict.TranslationService.Models;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

public sealed class StreamingTextCoalescerTests
{
    [Fact]
    public void ApplySnapshot_DropsLateSnapshotAfterFinalResultWasCommitted()
    {
        var result = new ServiceQueryResult
        {
            IsStreaming = true,
            StreamingText = "partial response"
        };

        result.Result = new TranslationResult
        {
            TranslatedText = "final response",
            OriginalText = "source",
            ServiceName = "Test"
        };
        result.IsStreaming = false;

        StreamingTextCoalescer.ApplySnapshot(result, "late stale snapshot");

        result.StreamingText.Should().Be("partial response");
        result.DisplayText.Should().Be("final response");
    }
}
