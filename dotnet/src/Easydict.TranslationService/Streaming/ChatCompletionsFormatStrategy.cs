using System.Text.Json;
using Easydict.Llm.Streaming;
using Easydict.TranslationService.Models;
using Easydict.TranslationService.Services;

namespace Easydict.TranslationService.Streaming;

/// <summary>
/// Classic OpenAI Chat Completions wire format
/// (POST /v1/chat/completions with { model, messages[], temperature, stream }).
/// </summary>
internal sealed class ChatCompletionsFormatStrategy : IOpenAIFormatStrategy
{
    public static IOpenAIFormatStrategy Instance { get; } = new ChatCompletionsFormatStrategy();

    private ChatCompletionsFormatStrategy() { }

    public OpenAIApiFormat Format => OpenAIApiFormat.ChatCompletions;

    public object BuildRequestBody(
        IReadOnlyList<ChatMessage> messages,
        string model,
        double temperature,
        string? reasoningEffort,
        int? maxOutputTokens = null,
        bool stream = true)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = messages.Select(m => new { role = m.RoleString, content = m.Content }),
            ["temperature"] = temperature,
            ["stream"] = stream,
        };

        if (maxOutputTokens is { } limit)
        {
            body["max_tokens"] = limit;
        }

        if (!string.IsNullOrWhiteSpace(reasoningEffort))
        {
            body["reasoning_effort"] = reasoningEffort;
        }

        return body;
    }

    public string ReadResponseText(JsonElement response)
    {
        if (response.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var message) &&
            message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? "";
        }

        return "";
    }

    public IAsyncEnumerable<string> ParseStreamAsync(Stream stream, CancellationToken cancellationToken)
        => SseParser.ParseStreamAsync(stream, cancellationToken);
}
