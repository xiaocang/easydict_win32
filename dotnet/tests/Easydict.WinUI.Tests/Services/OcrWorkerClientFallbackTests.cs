using Easydict.SidecarClient;
using Easydict.SidecarClient.Protocol;
using Easydict.WinUI.Models;
using Easydict.WinUI.Services;
using Easydict.WinUI.Services.Workers;
using FluentAssertions;
using Xunit;
using SidecarClientType = Easydict.SidecarClient.SidecarClient;

namespace Easydict.WinUI.Tests.Services;

[Trait("Category", "WinUI")]
public sealed class OcrWorkerClientFallbackTests
{
    [Fact]
    public async Task DisposeAsync_MakesWorkerClientRejectNewRequests()
    {
        await using var client = new OcrWorkerClient(
            SettingsService.Instance,
            new FakeOcrService(),
            _ => throw new InvalidOperationException("worker should not start after disposal"));

        await client.DisposeAsync();

        var act = () => client.RecognizeAsync(
            new byte[] { 0, 0, 0, 255 },
            pixelWidth: 1,
            pixelHeight: 1);

        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task RecognizeAsync_ThrowsArgumentException_WhenBufferShorterThanExpected()
    {
        var fallback = new FakeOcrService();
        using var client = new OcrWorkerClient(
            SettingsService.Instance,
            fallback,
            _ => throw new InvalidOperationException("worker should not start for invalid input"));

        var act = async () => await client.RecognizeAsync(
            new byte[3],
            pixelWidth: 1,
            pixelHeight: 1,
            preferredLanguageTag: "en-US");

        await act.Should().ThrowAsync<ArgumentException>()
            .Where(ex => ex.ParamName == "pixelData");
        fallback.RecognizeCallCount.Should().Be(0);
    }

    [Fact]
    public async Task RecognizeAsync_FallsBackToInProcService_WhenWorkerStartFails()
    {
        var fallback = new FakeOcrService();
        using var client = new OcrWorkerClient(
            SettingsService.Instance,
            fallback,
            _ => Task.FromException<SidecarClientType>(new WorkerStartFailedException("missing worker")));

        var result = await client.RecognizeAsync(
            new byte[] { 0, 0, 0, 255 },
            pixelWidth: 1,
            pixelHeight: 1,
            preferredLanguageTag: "en-US");

        result.Text.Should().Be("fallback text");
        result.Lines.Should().ContainSingle().Which.Text.Should().Be("fallback text");
        fallback.RecognizeCallCount.Should().Be(1);
        fallback.LastPreferredLanguageTag.Should().Be("en-US");
    }

    [Fact]
    public void CanFallbackToInProc_ReturnsTrue_WhenWorkerProcessExitsUnexpectedly()
    {
        OcrWorkerClient.CanFallbackToInProc(new SidecarProcessExitedException(unchecked((int)0xC0000409)))
            .Should().BeTrue();
    }

    [Fact]
    public void CanFallbackToInProc_ReturnsTrue_WhenWorkerTimesOut()
    {
        OcrWorkerClient.CanFallbackToInProc(new SidecarTimeoutException("req-1"))
            .Should().BeTrue();
    }

    [Fact]
    public void CanFallback_ReturnsTrue_WhenLanguageIsUnsupportedAndFallbackEnabled()
    {
        using var client = new OcrWorkerClient(
            SettingsService.Instance,
            new FakeOcrService(),
            OcrEngineType.PpOcrV6,
            PpOcrV6ModelCatalog.SmallId,
            allowFallback: true);
        var error = new SidecarErrorException(new IpcError
        {
            Code = WorkerErrorCodes.UnsupportedLanguage,
            Message = "unsupported"
        });

        client.CanFallback(error).Should().BeTrue();
    }

    [Fact]
    public void CanFallback_ReturnsFalse_WhenLanguageIsUnsupportedAndFallbackDisabled()
    {
        using var client = new OcrWorkerClient(
            SettingsService.Instance,
            new FakeOcrService(),
            OcrEngineType.PpOcrV6,
            PpOcrV6ModelCatalog.SmallId,
            allowFallback: false);
        var error = new SidecarErrorException(new IpcError
        {
            Code = WorkerErrorCodes.UnsupportedLanguage,
            Message = "unsupported"
        });

        client.CanFallback(error).Should().BeFalse();
    }

    // Regression for issue #176: the worker used to naively join words with spaces, so CJK text
    // came back as "你 好 世 界". MapResult must re-merge per-word data with the same CJK-aware
    // merger as the in-process WindowsOcrService (no space between adjacent CJK characters).
    [Fact]
    public void MapResult_MergesCjkWordsWithoutSpaces_WhenWordsProvided()
    {
        var dto = new OcrResultDto
        {
            Text = "你 好 世 界", // legacy naive join — must be ignored when Words are present
            Lines =
            [
                new OcrLineDto
                {
                    Text = "你 好 世 界",
                    Words = ["你", "好", "世", "界"],
                    BoundingRect = new OcrRectDto(0, 0, 100, 20),
                },
            ],
        };

        var result = OcrWorkerClient.MapResult(dto);

        result.Text.Should().Be("你好世界");
        result.Lines.Should().ContainSingle().Which.Text.Should().Be("你好世界");
    }

    [Fact]
    public void MapResult_KeepsSpacesBetweenLatinWords()
    {
        var dto = new OcrResultDto
        {
            Lines =
            [
                new OcrLineDto
                {
                    Words = ["Hello", "world"],
                    BoundingRect = new OcrRectDto(0, 0, 100, 20),
                },
            ],
        };

        var result = OcrWorkerClient.MapResult(dto);

        result.Text.Should().Be("Hello world");
    }

    [Fact]
    public void MapResult_PreservesOptionAndListMarkerSpaces_AndJoinsCompounds()
    {
        var dto = new OcrResultDto
        {
            Lines =
            [
                new OcrLineDto { Words = ["git", "--help"] },
                new OcrLineDto { Words = ["-", "item"] },
                new OcrLineDto { Words = ["Open", "-", "vocabulary"] },
            ],
        };

        var result = OcrWorkerClient.MapResult(dto);

        result.Text.Should().Be($"git --help{Environment.NewLine}- item{Environment.NewLine}Open-vocabulary");
    }

    [Fact]
    public void MapResult_PreservesSpacesBeforeDotPrefixedWordsAndStandalonePunctuation()
    {
        var dto = new OcrResultDto
        {
            Lines =
            [
                new OcrLineDto { Words = ["Use", ".NET"] },
                new OcrLineDto { Words = ["the", ".git"] },
                new OcrLineDto { Words = ["echo", "%PATH%"] },
                new OcrLineDto { Words = ["echo", "!VAR!"] },
                new OcrLineDto { Words = ["call", ":label"] },
                new OcrLineDto { Words = ["sentence", "."] },
                new OcrLineDto { Words = ["Wait", "..."] },
                new OcrLineDto { Words = ["Really", "?!"] },
                new OcrLineDto { Words = ["end", ")."] },
            ],
        };

        OcrWorkerClient.MapResult(dto).Text
            .Should().Be($"Use .NET{Environment.NewLine}the .git{Environment.NewLine}echo %PATH%{Environment.NewLine}echo !VAR!{Environment.NewLine}call :label{Environment.NewLine}sentence.{Environment.NewLine}Wait...{Environment.NewLine}Really?!{Environment.NewLine}end).");
    }

    [Fact]
    public void MapResult_FallsBackToWorkerText_WhenNoWordData()
    {
        var dto = new OcrResultDto
        {
            Text = "legacy joined text",
            Lines =
            [
                new OcrLineDto
                {
                    Text = "legacy joined text",
                    BoundingRect = new OcrRectDto(0, 0, 100, 20),
                },
            ],
        };

        var result = OcrWorkerClient.MapResult(dto);

        result.Text.Should().Be("legacy joined text");
    }

    private sealed class FakeOcrService : IOcrService
    {
        public int RecognizeCallCount { get; private set; }
        public string? LastPreferredLanguageTag { get; private set; }

        public string ServiceId => "fake_ocr";
        public string DisplayName => "Fake OCR";
        public bool IsAvailable => true;

        public Task<OcrResult> RecognizeAsync(
            ReadOnlyMemory<byte> pixelData,
            int pixelWidth,
            int pixelHeight,
            string? preferredLanguageTag = null,
            CancellationToken cancellationToken = default)
        {
            RecognizeCallCount++;
            LastPreferredLanguageTag = preferredLanguageTag;
            return Task.FromResult(new OcrResult
            {
                Text = "fallback text",
                Lines =
                [
                    new OcrLine
                    {
                        Text = "fallback text",
                        BoundingRect = new OcrRect(0, 0, pixelWidth, pixelHeight),
                    },
                ],
            });
        }

        public IReadOnlyList<OcrLanguage> GetAvailableLanguages() => [];
    }
}
