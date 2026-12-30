using System.Text.Json;
using Easydict.Llm.Streaming;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;

namespace Easydict.TranslationService.Streaming;

/// <summary>
/// OpenAI Responses wire format
/// (POST /v1/responses with { model, instructions, input, temperature, reasoning?, stream, store }).
/// The system message is folded into <c>instructions</c>; remaining messages are
/// concatenated into <c>input</c>.
/// </summary>
internal sealed class ResponsesFormatStrategy : IOpenAIFormatStrategy
{
    public static IOpenAIFormatStrategy Instance { get; } = new ResponsesFormatStrategy();

    private ResponsesFormatStrategy() { }

    public OpenAIApiFormat Format => OpenAIApiFormat.Responses;

    public object BuildRequestBody(
        IReadOnlyList<ChatMessage> messages,
        string model,
        double temperature,
        string? reasoningEffort,
        int? maxOutputTokens = null,
        bool stream = true)
    {
        var instructions = messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Content;
        var input = string.Join(
            "\n\n",
            messages.Where(m => m.Role != ChatRole.System).Select(m => m.Content));

        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["instructions"] = instructions,
            ["input"] = input,
            ["temperature"] = temperature,
            ["stream"] = stream,
            ["store"] = false,
        };

        if (maxOutputTokens is { } limit)
        {
            body["max_output_tokens"] = limit;
        }

        if (!string.IsNullOrWhiteSpace(reasoningEffort))
        {
            body["reasoning"] = new { effort = reasoningEffort };
        }

        return body;
    }

    public string ReadResponseText(JsonElement response)
    {
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return "";

        return string.Concat(output.EnumerateArray()
            .Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "message")
            .SelectMany(item => item.GetProperty("content").EnumerateArray())
            .Where(part => part.GetProperty("type").GetString() == "output_text")
            .Select(part => part.GetProperty("text").GetString()));
    }

    public IAsyncEnumerable<string> ParseStreamAsync(Stream stream, CancellationToken cancellationToken)
        => ResponsesSseParser.ParseStreamAsync(stream, cancellationToken);
}
