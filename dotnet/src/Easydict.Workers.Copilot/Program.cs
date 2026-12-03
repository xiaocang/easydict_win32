using System.Text.Json;
using Microsoft.Copilot;
using Easydict.SidecarClient.Protocol;

var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
CopilotClient? client = null;
CopilotSession? session = null;

await WriteEventAsync(WorkerEvents.Ready, new ReadyEventData
{
    WorkerKind = "copilot",
    WorkerVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0",
    ProtocolVersion = WorkerProtocolVersion.Current,
    Capabilities = [WorkerMethods.Configure, WorkerMethods.Cancel, WorkerMethods.Shutdown, "copilot.list_models", "copilot.translate"]
});

using var reader = new StreamReader(Console.OpenStandardInput(), leaveOpen: true);
while (await reader.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    IpcRequest? request;
    try { request = JsonLineSerializer.Deserialize<IpcRequest>(line); }
    catch (Exception ex)
    {
        await WriteResponseAsync(null, null, ex.Message);
        continue;
    }

    try
    {
        if (request is null) throw new InvalidOperationException("Invalid JSON request");
        object? result = null;

        if (request.Method == WorkerMethods.Configure)
        {
            result = new { ok = true };
        }
        else if (request.Method == "copilot.list_models")
        {
            client ??= CreateClient();
            await client.StartAsync();
            var models = await client.ListModelsAsync();
            result = new { models = models.Select(m => new { id = m.Id, name = m.Name, provider = m.Provider?.Id }).ToArray() };
        }
        else if (request.Method == "copilot.translate")
        {
            if (request.Params is not JsonElement paramsJson)
                throw new InvalidOperationException("copilot.translate requires params");
            var prompt = paramsJson.GetProperty("prompt").GetString();
            var model = paramsJson.TryGetProperty("model", out var modelJson)
                ? modelJson.GetString() ?? "auto"
                : "auto";
            if (string.IsNullOrWhiteSpace(prompt)) throw new InvalidOperationException("prompt is required");

            client ??= CreateClient();
            await client.StartAsync();
            await StopSessionAsync();
            session = await client.CreateSessionAsync(new CreateSessionOptions
            {
                Model = model,
                Permissions = new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll },
                Tools = new SessionToolOptions { AvailableTools = new ToolSet() }
            });
            var response = await session.SendAndWaitAsync(prompt);
            result = new { text = response?.Data.Content ?? string.Empty, requestId = request.Id };
        }
        else if (request.Method == WorkerMethods.Cancel)
        {
            await StopSessionAsync();
            result = new { cancelled = true };
        }
        else if (request.Method == WorkerMethods.Shutdown)
        {
            await StopSessionAsync();
            if (client is not null) await client.StopAsync();
            result = new { ok = true };
            await WriteResponseAsync(request.Id, result, null);
            break;
        }
        else
        {
            throw new InvalidOperationException($"Unknown method: {request.Method}");
        }

        await WriteResponseAsync(request.Id, result, null);
    }
    catch (OperationCanceledException)
    {
        await WriteResponseAsync(request?.Id, null, "cancelled");
    }
    catch (Exception ex)
    {
        await WriteResponseAsync(request?.Id, null, ex.Message);
    }
}

await StopSessionAsync();
if (client is not null) await client.StopAsync();
return 0;

CopilotClient CreateClient()
{
    var baseDirectory = Path.Combine(AppContext.BaseDirectory, "copilot-session");
    Directory.CreateDirectory(baseDirectory);
    return new CopilotClient(new CopilotClientOptions
    {
        Mode = CopilotClientMode.Empty,
        Runtime = RuntimeConnection.ForInProcess(baseDirectory)
    });
}

async Task StopSessionAsync()
{
    if (session is null) return;
    await session.DisposeAsync();
    session = null;
}

async Task WriteEventAsync(string eventName, object payload)
{
    await Console.Out.WriteLineAsync(JsonLineSerializer.SerializeLine(new IpcEvent
    {
        Event = eventName,
        Data = JsonSerializer.SerializeToElement(payload)
    }));
    await Console.Out.FlushAsync();
}

async Task WriteResponseAsync(string? id, object? result, string? error)
{
    var response = new IpcResponse
    {
        Id = id,
        Result = result is null ? null : JsonSerializer.SerializeToElement(result),
        Error = error is null ? null : new IpcError { Code = "service_error", Message = error }
    };
    await Console.Out.WriteLineAsync(JsonLineSerializer.SerializeLine(response));
    await Console.Out.FlushAsync();
}
