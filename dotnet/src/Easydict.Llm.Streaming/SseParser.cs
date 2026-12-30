using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Easydict.Llm.Streaming;

/// <summary>
/// Parses Server-Sent Events (SSE) for OpenAI chat completions streaming format.
/// Handles: data: {"choices":[{"delta":{"content":"..."}}]} and [DONE]
/// </summary>
public static class SseParser
{
    private const string DoneMarker = "[DONE]";

    /// <summary>
    /// Parse SSE stream and yield content chunks.
    /// </summary>
    /// <param name="responseStream">HTTP response stream containing SSE data.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Async enumerable of content strings extracted from SSE events.</returns>
    public static async IAsyncEnumerable<string> ParseStreamAsync(
        Stream responseStream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        var reader = PipeReader.Create(responseStream, new StreamPipeReaderOptions(leaveOpen: false));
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
                    if (!TryGetData(line, out var data))
                    {
                        continue;
                    }

                    if (IsDone(data))
                    {
                        reader.AdvanceTo(result.Buffer.End);
                        yield break;
                    }

                    var content = ExtractContent(data);
                    if (content is not null)
                    {
                        reader.AdvanceTo(buffer.Start, buffer.Start);
                        foundChunk = true;
                        yield return content;
                        break;
                    }
                }

                if (foundChunk)
                {
                    continue;
                }

                if (result.IsCompleted)
                {
                    if (!buffer.IsEmpty && TryGetData(buffer, out var data))
                    {
                        if (IsDone(data))
                        {
                            reader.AdvanceTo(result.Buffer.End);
                            yield break;
                        }

                        var content = ExtractContent(data);
                        if (content is not null)
                        {
                            reader.AdvanceTo(result.Buffer.End);
                            yield return content;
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

    private static string? ExtractContent(ReadOnlySequence<byte> json)
    {
        try
        {
            var jsonReader = new Utf8JsonReader(json, isFinalBlock: true, state: default);
            if (!jsonReader.Read() || jsonReader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (jsonReader.Read())
            {
                if (jsonReader.TokenType == JsonTokenType.EndObject)
                {
                    return null;
                }

                if (jsonReader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var isChoices = jsonReader.ValueTextEquals("choices");
                if (!jsonReader.Read())
                {
                    return null;
                }

                if (!isChoices)
                {
                    jsonReader.Skip();
                    continue;
                }

                if (jsonReader.TokenType != JsonTokenType.StartArray ||
                    !jsonReader.Read() ||
                    jsonReader.TokenType != JsonTokenType.StartObject)
                {
                    return null;
                }

                var content = ExtractFirstChoiceContent(ref jsonReader);
                if (content is null)
                {
                    return null;
                }

                while (jsonReader.Read())
                {
                }

                return content;
            }
        }
        catch (JsonException)
        {
            // Malformed JSON, skip this chunk.
        }

        return null;
    }

    private static string? ExtractFirstChoiceContent(ref Utf8JsonReader jsonReader)
    {
        while (jsonReader.Read())
        {
            if (jsonReader.TokenType == JsonTokenType.EndObject)
            {
                return null;
            }

            if (jsonReader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            var isDelta = jsonReader.ValueTextEquals("delta");
            if (!jsonReader.Read())
            {
                return null;
            }

            if (!isDelta)
            {
                jsonReader.Skip();
                continue;
            }

            if (jsonReader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (jsonReader.Read())
            {
                if (jsonReader.TokenType == JsonTokenType.EndObject)
                {
                    return null;
                }

                if (jsonReader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var isContent = jsonReader.ValueTextEquals("content");
                if (!jsonReader.Read())
                {
                    return null;
                }

                if (isContent)
                {
                    return jsonReader.TokenType == JsonTokenType.String
                        ? jsonReader.GetString()
                        : null;
                }

                jsonReader.Skip();
            }

            return null;
        }

        return null;
    }
}
