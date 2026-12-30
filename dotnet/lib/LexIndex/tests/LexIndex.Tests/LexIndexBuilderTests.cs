using System.Buffers.Binary;
using FluentAssertions;
using Xunit;

namespace LexIndex.Tests;

public sealed class LexIndexBuilderTests
{
    [Fact]
    public async Task BuildAndOpen_RoundTripsPrefixAndWildcardQueries()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(
            ["apple", "application", "apply", "tealight", "teatime", "teatray"],
            stream);

        stream.Position = 0;
        var index = LexIndex.Open(stream);

        index.Complete("app", 10).Should().Equal("apple", "application", "apply");
        index.Match("tea*t", 10).Should().Equal("tealight");
    }

    [Fact]
    public async Task Open_PathReadsIndexWithoutLoadingTheWholeFileFirst()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lex-index-{Guid.NewGuid():N}.bin");
        try
        {
            await using (var stream = File.Create(path))
            {
                await LexIndexBuilder.BuildAsync(["apple", "application"], stream);
            }

            var index = LexIndex.Open(path);

            index.Complete("app", 10).Should().Equal("apple", "application");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task BuildAsync_PreservesOriginalVariantsForSameNormalizedKey()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(["Apple", "apple", "Ａｐｐｌｅ"], stream);

        stream.Position = 0;
        var index = LexIndex.Open(stream);

        index.Complete("apple", 10).Should().Equal("Apple", "apple", "Ａｐｐｌｅ");
    }

    [Fact]
    public async Task BuildAsync_UsesNormalizationForUnicodeAndCompatibilityForms()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(["café", "CAFÉ", "𝓐pple", "Alpha beta"], stream);

        stream.Position = 0;
        var index = LexIndex.Open(stream);

        index.Complete("café", 10).Should().Equal("CAFÉ", "café");
        index.Complete("apple", 10).Should().Equal("𝓐pple");
        index.Match("alpha?beta", 10).Should().Equal("Alpha beta");
    }

    [Fact]
    public async Task BuildAsync_MetadataReflectsMinimizationBenefit()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(["cat", "car", "cart", "dog", "dot"], stream);

        stream.Position = 0;
        var index = LexIndex.Open(stream);

        index.Metadata.StateCount.Should().BeLessThan(1 + "cat".Length + "car".Length + "cart".Length + "dog".Length + "dot".Length);
        index.Metadata.EntryCount.Should().Be(5);
    }

    [Fact]
    public async Task BuildAsync_EmptyAndWhitespaceKeysAreIgnored()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(["", " ", "\t", "apple"], stream);

        stream.Position = 0;
        var index = LexIndex.Open(stream);

        index.Metadata.EntryCount.Should().Be(1);
        index.Complete("a", 10).Should().Equal("apple");
    }

    [Fact]
    public async Task Match_QuestionAndStarRespectLimit()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(["cat", "cot", "coat", "cut"], stream);

        stream.Position = 0;
        var index = LexIndex.Open(stream);

        index.Match("c?t", 2).Should().Equal("cat", "cot");
        index.Match("c*t", 10).Should().Equal("cat", "coat", "cot", "cut");
    }

    [Fact]
    public void Open_InvalidHeaderThrows()
    {
        using var stream = new MemoryStream([1, 2, 3, 4]);

        var action = () => LexIndex.Open(stream);

        action.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task BuildAsync_WithNoUsableKeysProducesEmptyIndex()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(["", " ", "\t"], stream);

        stream.Position = 0;
        var index = LexIndex.Open(stream);

        index.Metadata.EntryCount.Should().Be(0);
        index.Complete("a", 10).Should().BeEmpty();
        index.Match("*", 10).Should().BeEmpty();
    }

    [Fact]
    public async Task BuildAsync_WritesToAsyncOnlyStreamAndPreservesIndexBytes()
    {
        var keys = new[] { "Apple", "apple", "application", "café", "CAFÉ", "Ａｐｐｌｅ" };
        using var expected = new MemoryStream();
        await LexIndexBuilder.BuildAsync(keys, expected);

        await using var output = new AsyncOnlyWriteStream();
        await LexIndexBuilder.BuildAsync(keys, output);

        output.SynchronousWriteCount.Should().Be(0);
        output.ToArray().Should().Equal(expected.ToArray());
        LexIndex.Open(new MemoryStream(output.ToArray())).Complete("app", 10)
            .Should().Equal("Apple", "apple", "Ａｐｐｌｅ", "application");
    }

    [Fact]
    public async Task BuildAsync_CancellationDuringAsyncWriteLeavesIncompleteOutput()
    {
        var keys = Enumerable.Range(0, 10_000)
            .Select(index => $"word-{index:D5}-suffix");
        await using var output = new AsyncOnlyWriteStream(blockWriteNumber: 2);
        using var cancellation = new CancellationTokenSource();

        var build = LexIndexBuilder.BuildAsync(keys, output, ct: cancellation.Token);
        await output.BlockedWriteStarted.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build);

        output.WriteCallCount.Should().Be(2);
        output.BytesWritten.Should().BeGreaterThan(0);
        var openPartialIndex = () => LexIndex.Open(new MemoryStream(output.ToArray()));
        openPartialIndex.Should().Throw<EndOfStreamException>();
    }

    [Fact]
    public async Task Open_UnsupportedVersionThrows()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(["apple"], stream);
        var bytes = stream.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, sizeof(int)), 99);

        var action = () => LexIndex.Open(new MemoryStream(bytes));

        action.Should().Throw<InvalidDataException>().WithMessage("*version*");
    }

    [Fact]
    public async Task Open_InvalidEdgeTableThrows()
    {
        using var stream = new MemoryStream();
        await LexIndexBuilder.BuildAsync(["apple"], stream);
        var bytes = stream.ToArray();
        const int headerSize = 4 + (sizeof(int) * 9);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(headerSize, sizeof(int)), 1024);

        var action = () => LexIndex.Open(new MemoryStream(bytes));

        action.Should().Throw<InvalidDataException>().WithMessage("*edge bounds*");
    }

    private sealed class AsyncOnlyWriteStream : Stream
    {
        private readonly MemoryStream _written = new();
        private readonly int? _blockWriteNumber;
        private readonly TaskCompletionSource _blockedWriteStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public AsyncOnlyWriteStream(int? blockWriteNumber = null)
        {
            _blockWriteNumber = blockWriteNumber;
        }

        public int SynchronousWriteCount { get; private set; }

        public int WriteCallCount { get; private set; }

        public long BytesWritten => _written.Length;

        public Task BlockedWriteStarted => _blockedWriteStarted.Task;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public byte[] ToArray() => _written.ToArray();

        public override void Flush() => throw new NotSupportedException();

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            SynchronousWriteCount++;
            throw new NotSupportedException();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            SynchronousWriteCount++;
            throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var writeNumber = ++WriteCallCount;
            if (writeNumber == _blockWriteNumber)
            {
                _blockedWriteStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await _written.WriteAsync(buffer, cancellationToken);
        }
    }
}
