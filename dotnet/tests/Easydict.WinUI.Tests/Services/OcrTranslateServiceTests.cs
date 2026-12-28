using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "WinUI")]
public class OcrTranslateServiceTests
{
    [Fact]
    public void CancelPreviousOperation_CancelsLiveSource()
    {
        using var cts = new CancellationTokenSource();

        OcrTranslateService.CancelPreviousOperation(cts);

        cts.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void CancelPreviousOperation_IgnoresDisposedSource()
    {
        var cts = new CancellationTokenSource();
        cts.Dispose();

        var action = () => OcrTranslateService.CancelPreviousOperation(cts);

        action.Should().NotThrow();
    }

    [Fact]
    public void ClearedOcrTarget_DoesNotCancelLaterLongDocumentWork()
    {
        var target = new OcrTranslateCancellationTarget();
        using var completedOcrCts = new CancellationTokenSource();
        using var longDocumentCts = new CancellationTokenSource();
        target.Set(completedOcrCts);
        target.Clear(completedOcrCts);

        target.Cancel();

        completedOcrCts.IsCancellationRequested.Should().BeFalse();
        longDocumentCts.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void CancelCurrentOcrTranslate_DoesNotCancelSilentOcr()
    {
        var target = new OcrTranslateCancellationTarget();
        using var translateCts = new CancellationTokenSource();
        using var silentOcrCts = new CancellationTokenSource();
        target.Set(translateCts);

        target.Cancel();

        translateCts.IsCancellationRequested.Should().BeTrue();
        silentOcrCts.IsCancellationRequested.Should().BeFalse();
        target.Clear(translateCts);
    }
}
