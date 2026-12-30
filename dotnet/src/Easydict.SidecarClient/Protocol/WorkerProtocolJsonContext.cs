using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Easydict.SidecarClient.Protocol;

/// <summary>
/// Shared source-generated metadata for the worker wire protocol. All workers
/// and the host use this context so protocol payloads are serialized directly
/// from typed metadata instead of reflection.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(IpcError))]
[JsonSerializable(typeof(IpcEvent))]
[JsonSerializable(typeof(TranslateParams))]
[JsonSerializable(typeof(ReadyEventData))]
[JsonSerializable(typeof(ConfigureParams))]
[JsonSerializable(typeof(ConfigureResult))]
[JsonSerializable(typeof(CancelRequestParams))]
[JsonSerializable(typeof(CancelRequestResult))]
[JsonSerializable(typeof(SettingsSnapshot))]
[JsonSerializable(typeof(AiServiceProfileSnapshot))]
[JsonSerializable(typeof(LocalAiTranslateParams))]
[JsonSerializable(typeof(LocalAiTranslateResult))]
[JsonSerializable(typeof(ChunkEventData))]
[JsonSerializable(typeof(TranslateStreamResult))]
[JsonSerializable(typeof(PrepareModelParams))]
[JsonSerializable(typeof(LocalModelStatusDto))]
[JsonSerializable(typeof(DownloadProgressEventData))]
[JsonSerializable(typeof(IsAvailableParams))]
[JsonSerializable(typeof(IsAvailableResult))]
[JsonSerializable(typeof(ListModelsParams))]
[JsonSerializable(typeof(ListModelsResult))]
[JsonSerializable(typeof(TranslateDocumentParams))]
[JsonSerializable(typeof(TranslateDocumentResult))]
[JsonSerializable(typeof(BlockTranslatedEventData))]
[JsonSerializable(typeof(StatusEventData))]
[JsonSerializable(typeof(ProgressEventData))]
[JsonSerializable(typeof(OcrRecognizeParams))]
[JsonSerializable(typeof(OcrResultDto))]
[JsonSerializable(typeof(OcrLineDto))]
[JsonSerializable(typeof(OcrLanguageDto))]
public partial class WorkerProtocolJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Shared options/metadata for protocol lines. Source-generated metadata is
/// tried first; reflection metadata remains only as a fallback for anonymous
/// result objects in less hot workers.
/// </summary>
public static class WorkerProtocolJson
{
    private static readonly JsonSerializerOptions s_options = CreateOptions();

    public static JsonSerializerOptions Options => s_options;

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(WorkerProtocolJsonContext.Default.Options);
        options.TypeInfoResolver = JsonTypeInfoResolver.Combine(
            WorkerProtocolJsonContext.Default,
            new DefaultJsonTypeInfoResolver());
        return options;
    }

    public static byte[] SerializeToUtf8Bytes<T>(T value)
        => JsonSerializer.SerializeToUtf8Bytes(value, s_options);

    public static byte[] SerializeToUtf8Bytes(object? value, Type type)
        => JsonSerializer.SerializeToUtf8Bytes(value, type, s_options);

    public static byte[] SerializeLineUtf8Bytes<T>(T value)
    {
        var payload = SerializeToUtf8Bytes(value);
        var line = new byte[payload.Length + 1];
        payload.CopyTo(line.AsSpan());
        line[^1] = (byte)'\n';
        return line;
    }

    public static byte[] SerializeLineUtf8Bytes(object? value, Type type)
    {
        var payload = SerializeToUtf8Bytes(value, type);
        var line = new byte[payload.Length + 1];
        payload.CopyTo(line.AsSpan());
        line[^1] = (byte)'\n';
        return line;
    }

    public static JsonElement SerializeToElement<T>(T value)
    {
        using var doc = JsonDocument.Parse(SerializeToUtf8Bytes(value));
        return doc.RootElement.Clone();
    }

    public static JsonElement SerializeToElement(object? value)
    {
        if (value is null)
        {
            return default;
        }

        using var doc = JsonDocument.Parse(SerializeToUtf8Bytes(value, value.GetType()));
        return doc.RootElement.Clone();
    }
}
