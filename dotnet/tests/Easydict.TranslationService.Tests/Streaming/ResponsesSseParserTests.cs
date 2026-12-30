using System.Text;
using Easydict.TranslationService.Streaming;
using FluentAssertions;
using Xunit;

namespace Easydict.TranslationService.Tests.Streaming;

public class ResponsesSseParserTests
{
    private static Stream ToStream(string sse) =>
        new MemoryStream(Encoding.UTF8.GetBytes(sse));

    [Fact]
    public async Task ParseStreamAsync_YieldsDeltas_FromOutputTextDeltaEvents()
    {
        var sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hello\"}\n" +
            "\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\" world\"}\n" +
            "\n" +
            "data: [DONE]\n\n";

        var chunks = new List<string>();
        await foreach (var c in ResponsesSseParser.ParseStreamAsync(ToStream(sse)))
            chunks.Add(c);

        chunks.Should().Equal("Hello", " world");
    }

    [Fact]
    public async Task ParseStreamAsync_IgnoresOtherEventTypes()
    {
        var sse =
            "event: response.created\n" +
            "data: {\"type\":\"response.created\",\"response\":{}}\n" +
            "\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"X\"}\n" +
            "\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\"}\n\n";

        var chunks = new List<string>();
        await foreach (var c in ResponsesSseParser.ParseStreamAsync(ToStream(sse)))
            chunks.Add(c);

        chunks.Should().Equal("X");
    }

    [Fact]
    public async Task ParseStreamAsync_StopsAtDoneMarker()
    {
        var sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"a\"}\n" +
            "\n" +
            "data: [DONE]\n" +
            "\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"should-not-arrive\"}\n";

        var chunks = new List<string>();
        await foreach (var c in ResponsesSseParser.ParseStreamAsync(ToStream(sse)))
            chunks.Add(c);

        chunks.Should().Equal("a");
    }

    [Fact]
    public async Task ParseStreamAsync_TolerantToMalformedJson()
    {
        var sse =
            "event: response.output_text.delta\n" +
            "data: {not-json}\n" +
            "\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ok\"}\n\n";

        var chunks = new List<string>();
        await foreach (var c in ResponsesSseParser.ParseStreamAsync(ToStream(sse)))
            chunks.Add(c);

        chunks.Should().Equal("ok");
    }

    [Fact]
    public async Task ParseStreamAsync_HandlesUtf8AndLineBoundariesAcrossReads()
    {
        var sse =
            "event: response.output_text.delta\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"你好🌍\"}\r\n" +
            "\r\n" +
            "data: [DONE]\r\n";

        var chunks = new List<string>();
        await foreach (var chunk in ResponsesSseParser.ParseStreamAsync(
                           new OneByteReadStream(Encoding.UTF8.GetBytes(sse))))
        {
            chunks.Add(chunk);
        }

        chunks.Should().Equal("你好🌍");
    }

    [Fact]
    public async Task ParseStreamAsync_HandlesBareCarriageReturnLineEndings()
    {
        var sse =
            "event: response.output_text.delta\r" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"A\"}\r\r" +
            "event: response.output_text.delta\r" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"B\"}\r";

        var chunks = new List<string>();
        await foreach (var chunk in ResponsesSseParser.ParseStreamAsync(ToStream(sse)))
        {
            chunks.Add(chunk);
        }

        chunks.Should().Equal("A", "B");
    }

    [Fact]
    public async Task ParseStreamAsync_SkipsJsonWithTrailingGarbage()
    {
        var sse =
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"A\"}garbage\n\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"B\"}\n\n";

        var chunks = new List<string>();
        await foreach (var chunk in ResponsesSseParser.ParseStreamAsync(ToStream(sse)))
        {
            chunks.Add(chunk);
        }

        chunks.Should().Equal("B");
    }

    private sealed class OneByteReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(count, 1));

        public override int Read(Span<byte> buffer) =>
            base.Read(buffer[..Math.Min(buffer.Length, 1)]);

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, 1), cancellationToken);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    }
}
