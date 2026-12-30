using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Easydict.TranslationService.Streaming;

/// <summary>
/// Parses Server-Sent Events from the OpenAI Responses API streaming format.
/// Recognizes the "response.output_text.delta" event and yields its delta text.
/// </summary>
public static class ResponsesSseParser
{
    private const string DeltaEvent = "response.output_text.delta";

    public static async IAsyncEnumerable<string> ParseStreamAsync(
        Stream responseStream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        var reader = PipeReader.Create(responseStream, new StreamPipeReaderOptions(leaveOpen: false));
        bool? currentEventIsDelta = null;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var buffer = result.Buffer;
                var foundChunk = false;

                while (TryReadLine(ref buffer, result.IsCompleted, out var line))
                {
                    if (line.IsEmpty)
                    {
                        currentEventIsDelta = null;
                        continue;
                    }

                    if (TryGetEvent(line, out var isDeltaEvent))
                    {
                        currentEventIsDelta = isDeltaEvent;
                        continue;
                    }

                    if (!TryGetData(line, out var data))
                    {
                        continue;
                    }

                    if (IsDone(data))
                    {
                        reader.AdvanceTo(result.Buffer.End);
                        yield break;
                    }

                    if (currentEventIsDelta == false)
                    {
                        continue;
                    }

                    var delta = ExtractDelta(data, currentEventIsDelta == true);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        reader.AdvanceTo(buffer.Start, buffer.Start);
                        foundChunk = true;
                        yield return delta;
                        break;
                    }
                }

                if (foundChunk)
                {
                    continue;
                }

                if (result.IsCompleted)
                {
                    if (!buffer.IsEmpty &&
                        TryGetData(buffer, out var data) &&
                        !IsDone(data) &&
                        currentEventIsDelta != false)
                    {
                        var delta = ExtractDelta(data, currentEventIsDelta == true);
                        if (!string.IsNullOrEmpty(delta))
                        {
                            reader.AdvanceTo(result.Buffer.End);
                            yield return delta;
                            yield break;
                        }
                    }

                    reader.AdvanceTo(result.Buffer.End);
                    yield break;
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    private static bool TryReadLine(
        ref ReadOnlySequence<byte> buffer,
        bool isFinalBlock,
        out ReadOnlySequence<byte> line)
    {
        var sequenceReader = new SequenceReader<byte>(buffer);
        while (sequenceReader.TryRead(out var value))
        {
            if (value == (byte)'\n')
            {
                line = buffer.Slice(0, sequenceReader.Consumed - 1);
                buffer = buffer.Slice(sequenceReader.Position);
                if (!line.IsEmpty && line.Slice(line.Length - 1, 1).FirstSpan[0] == (byte)'\r')
                {
                    line = line.Slice(0, line.Length - 1);
                }

                return true;
            }

            if (value != (byte)'\r')
            {
                continue;
            }

            if (!sequenceReader.TryPeek(out var next) && !isFinalBlock)
            {
                line = default;
                return false;
            }

            var delimiterLength = 1L;
            if (sequenceReader.TryPeek(out next) && next == (byte)'\n')
            {
                sequenceReader.Advance(1);
                delimiterLength++;
            }

            line = buffer.Slice(0, sequenceReader.Consumed - delimiterLength);
            buffer = buffer.Slice(sequenceReader.Position);
            return true;
        }

        line = default;
        return false;
    }

    private static bool TryGetEvent(ReadOnlySequence<byte> line, out bool isDeltaEvent)
    {
        ReadOnlySpan<byte> prefix = "event: "u8;
        if (line.Length < prefix.Length)
        {
            isDeltaEvent = false;
            return false;
        }

        Span<byte> actualPrefix = stackalloc byte[prefix.Length];
        line.Slice(0, prefix.Length).CopyTo(actualPrefix);
        if (!actualPrefix.SequenceEqual(prefix))
        {
            isDeltaEvent = false;
            return false;
        }

        ReadOnlySpan<byte> expected = "response.output_text.delta"u8;
        var value = line.Slice(prefix.Length);
        isDeltaEvent = value.Length == expected.Length;
        if (isDeltaEvent)
        {
            Span<byte> actual = stackalloc byte[expected.Length];
            value.CopyTo(actual);
            isDeltaEvent = actual.SequenceEqual(expected);
        }

        return true;
    }

    private static bool TryGetData(ReadOnlySequence<byte> line, out ReadOnlySequence<byte> data)
    {
        ReadOnlySpan<byte> bom = [0xef, 0xbb, 0xbf];
        if (line.Length >= bom.Length)
        {
            Span<byte> actualBom = stackalloc byte[bom.Length];
            line.Slice(0, bom.Length).CopyTo(actualBom);
            if (actualBom.SequenceEqual(bom))
            {
                line = line.Slice(bom.Length);
            }
        }

        ReadOnlySpan<byte> prefix = "data: "u8;
        if (line.Length < prefix.Length)
        {
            data = default;
            return false;
        }

        Span<byte> actualPrefix = stackalloc byte[prefix.Length];
        line.Slice(0, prefix.Length).CopyTo(actualPrefix);
        if (!actualPrefix.SequenceEqual(prefix))
        {
            data = default;
            return false;
        }

        data = line.Slice(prefix.Length);
        return true;
    }

    private static bool IsDone(ReadOnlySequence<byte> data)
    {
        ReadOnlySpan<byte> marker = "[DONE]"u8;
        if (data.Length != marker.Length)
        {
            return false;
        }

        Span<byte> actual = stackalloc byte[marker.Length];
        data.CopyTo(actual);
        return actual.SequenceEqual(marker);
    }

    private static string? ExtractDelta(ReadOnlySequence<byte> json, bool eventIsDelta)
    {
        try
        {
            var jsonReader = new Utf8JsonReader(json, isFinalBlock: true, state: default);
            if (!jsonReader.Read() || jsonReader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            string? type = null;
            string? delta = null;
            while (jsonReader.Read())
            {
                if (jsonReader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (jsonReader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var isType = jsonReader.ValueTextEquals("type");
                var isDelta = jsonReader.ValueTextEquals("delta");
                if (!jsonReader.Read())
                {
                    return null;
                }

                if (isType && jsonReader.TokenType == JsonTokenType.String)
                {
                    type = jsonReader.GetString();
                }
                else if (isDelta && jsonReader.TokenType == JsonTokenType.String)
                {
                    delta = jsonReader.GetString();
                }
                else
                {
                    jsonReader.Skip();
                }
            }

            if (jsonReader.Read())
            {
                return null;
            }

            return eventIsDelta || string.Equals(type, DeltaEvent, StringComparison.Ordinal)
                ? delta
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
