using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Easydict.UIAutomation.Tests.Infrastructure;

internal sealed class LocalOpenAiTranslationServer : IDisposable
{
    private readonly string _translation;
    private readonly HttpListener _listener = new();
    private readonly TaskCompletionSource _requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _responseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _loop;
    private int _holdResponses;
    private string? _requestModel;

    public LocalOpenAiTranslationServer(string translation)
    {
        _translation = translation;

        var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();

        var prefix = $"http://127.0.0.1:{port}/";
        Endpoint = prefix + "v1/chat/completions";
        _listener.Prefixes.Add(prefix);
        _listener.Start();
        _loop = Task.Run(ServeAsync);
    }

    public string Endpoint { get; }
    public Task RequestStarted => _requestStarted.Task;
    public string? RequestModel => Volatile.Read(ref _requestModel);

    public bool HoldResponses
    {
        get => Volatile.Read(ref _holdResponses) != 0;
        set
        {
            if (!value) _responseGate.TrySetResult();
            Volatile.Write(ref _holdResponses, value ? 1 : 0);
        }
    }

    public void ReleaseResponses() => _responseGate.TrySetResult();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                using var reader = new StreamReader(context.Request.InputStream);
                var requestBody = await reader.ReadToEndAsync();
                using var request = JsonDocument.Parse(requestBody);
                Volatile.Write(ref _requestModel, request.RootElement.GetProperty("model").GetString());
                _requestStarted.TrySetResult();
                if (HoldResponses) await _responseGate.Task;

                var content = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new { index = 0, delta = new { content = _translation }, finish_reason = (string?)null }
                    }
                });
                var bytes = Encoding.UTF8.GetBytes($"data: {content}\n\ndata: [DONE]\n\n");
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/event-stream";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            catch (HttpListenerException)
            {
                // The client can close a request when its query is cancelled.
            }
            catch (IOException)
            {
                // The client can close a request when its query is cancelled.
            }
            finally
            {
                try { context.Response.Close(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        ReleaseResponses();
        _listener.Stop();
        _listener.Close();
        try { _loop.GetAwaiter().GetResult(); } catch (ObjectDisposedException) { }
    }
}
