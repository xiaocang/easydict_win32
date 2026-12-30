using System.Text.Json;

namespace Easydict.SidecarClient.Protocol;

/// <summary>
/// JSON Lines (JSONL) serializer/deserializer.
/// Each message is a single line of JSON, terminated by newline.
/// </summary>
public static class JsonLineSerializer
{
    private static readonly JsonSerializerOptions s_options = WorkerProtocolJson.Options;

    /// <summary>
    /// Serialize an object to a JSON line (no trailing newline).
    /// </summary>
    public static string Serialize<T>(T value)
    {
        return JsonSerializer.Serialize(value, s_options);
    }

    /// <summary>
    /// Serialize an object to a JSON line with trailing newline.
    /// </summary>
    public static string SerializeLine<T>(T value)
    {
        return JsonSerializer.Serialize(value, s_options) + "\n";
    }

    /// <summary>
    /// Serialize an IPC line to UTF-8 bytes, including the trailing newline.
    /// </summary>
    public static byte[] SerializeLineUtf8Bytes<T>(T value)
    {
        return WorkerProtocolJson.SerializeLineUtf8Bytes(value);
    }

    /// <summary>
    /// Deserialize a JSON line to an object.
    /// </summary>
    public static T? Deserialize<T>(string json)
    {
        return JsonSerializer.Deserialize<T>(json, s_options);
    }

    public static T? DeserializeUtf8Bytes<T>(ReadOnlySpan<byte> utf8)
    {
        return JsonSerializer.Deserialize<T>(utf8, s_options);
    }

    /// <summary>
    /// Try to deserialize a JSON line to an object.
    /// </summary>
    public static bool TryDeserialize<T>(string json, out T? result)
    {
        try
        {
            result = JsonSerializer.Deserialize<T>(json, s_options);
            return true;
        }
        catch (JsonException)
        {
            result = default;
            return false;
        }
    }
}

