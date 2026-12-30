using System.Text.Json;
using Easydict.SidecarClient.Protocol;
using System.Text;

namespace Easydict.Workers.LocalAi.Infrastructure;

/// <summary>
/// Serializes IPC messages to stdout. All writes go through a single SemaphoreSlim
/// so concurrent handlers don't interleave their JSON lines.
/// </summary>
internal sealed class IpcEventWriter
{
    private readonly TextWriter _writer;
    private readonly Stream? _stream;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public IpcEventWriter(TextWriter writer)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    public IpcEventWriter(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _writer = TextWriter.Null;
    }

    public async Task WriteResponseAsync(string requestId, object? result)
    {
        var response = new IpcResponse { Id = requestId, Result = WorkerProtocolJson.SerializeToElement(result) };
        await WriteLineAsync(response);
    }

    public async Task WriteErrorAsync(string requestId, string code, string message, object? details = null)
    {
        var response = new IpcResponse
        {
            Id = requestId,
            Error = new IpcError
            {
                Code = code,
                Message = message,
                Details = details is null ? null : WorkerProtocolJson.SerializeToElement(details),
            },
        };
        await WriteLineAsync(response);
    }

    public async Task WriteEventAsync(string eventName, object? data, string? requestId = null)
    {
        var evt = new IpcEvent
        {
            Event = eventName,
            Id = requestId,
            Data = data is null ? null : WorkerProtocolJson.SerializeToElement(data),
        };
        await WriteLineAsync(evt);
    }

    private async Task WriteLineAsync<T>(T message)
    {
        var bytes = JsonLineSerializer.SerializeLineUtf8Bytes(message);
        await _lock.WaitAsync();
        try
        {
            if (_stream is not null)
            {
                await _stream.WriteAsync(bytes);
                await _stream.FlushAsync();
            }
            else
            {
                await _writer.WriteAsync(Encoding.UTF8.GetString(bytes));
                await _writer.FlushAsync();
            }
        }
        finally
        {
            _lock.Release();
        }
    }

}
