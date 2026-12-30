using System.Diagnostics;
using Easydict.SidecarClient;
using Easydict.SidecarClient.Protocol;
using Easydict.Workers.LocalAi.Handlers;
using Easydict.Workers.LocalAi.Infrastructure;

namespace Easydict.Workers.LocalAi;

/// <summary>
/// Local-AI translation worker. Wraps PhiSilica / Foundry Local / OpenVINO so
/// their native runtimes (Windows AI, OpenVINO ORT sessions, model bytes) sit
/// in a reusable child process. The worker stays alive across requests and
/// exits on stdin EOF, an explicit "shutdown", or after the idle TTL
/// (EASYDICT_WORKER_IDLE_TTL_SECONDS, default 60, 0 = disabled) expires with no
/// in-flight requests. The legacy --long-document argument is still accepted
/// because document workers use the same lifecycle as other sessions.
/// </summary>
internal static class Program
{
    private static readonly TaskCompletionSource _shutdownRequested = new();

    public static async Task<int> Main()
    {
        WorkerSharedAssemblyResolver.Install();

        Trace.Listeners.Clear();
        Trace.Listeners.Add(new TextWriterTraceListener(Console.Error));
        Trace.AutoFlush = true;
        Trace.WriteLine($"[LocalAiWorker] Process starting. pid={Environment.ProcessId}, baseDir={AppContext.BaseDirectory}");

        using var idleExit = new WorkerIdleExit();
        var writer = new IpcEventWriter(Console.OpenStandardOutput());
        var dispatcher = new RequestDispatcher(writer, idleExit);
        var state = new WorkerState();

        dispatcher.Register(WorkerMethods.Configure, new ConfigureHandler(state).HandleAsync);
        dispatcher.Register(LocalAiMethods.Translate, new TranslateHandler(state).HandleAsync);
        dispatcher.Register(LocalAiMethods.TranslateStream,
            new TranslateStreamHandler(state, writer).HandleAsync);
        dispatcher.Register(LocalAiMethods.GrammarStream,
            new GrammarStreamHandler(state, writer).HandleAsync);
        dispatcher.Register(LocalAiMethods.PrepareModel, new PrepareModelHandler(state, writer).HandleAsync);
        dispatcher.Register(LocalAiMethods.IsAvailable, new IsAvailableHandler(state).HandleAsync);
        dispatcher.Register(LocalAiMethods.ListModels, new ListModelsHandler(state).HandleAsync);
        dispatcher.Register(WorkerMethods.Cancel, new CancelHandler(dispatcher).HandleAsync);
        dispatcher.Register(WorkerMethods.Shutdown, (_, _, _) =>
        {
            _shutdownRequested.TrySetResult();
            return Task.FromResult<object?>(new { ok = true });
        });

        await writer.WriteEventAsync(WorkerEvents.Ready, new ReadyEventData
        {
            WorkerKind = WorkerKinds.LocalAi,
            WorkerVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0",
            ProtocolVersion = WorkerProtocolVersion.Current,
            Capabilities = new[]
            {
                WorkerMethods.Configure,
                LocalAiMethods.Translate,
                LocalAiMethods.TranslateStream,
                LocalAiMethods.GrammarStream,
                LocalAiMethods.PrepareModel,
                LocalAiMethods.IsAvailable,
                LocalAiMethods.ListModels,
                WorkerMethods.Cancel,
                WorkerMethods.Shutdown,
            },
        });
        Trace.WriteLine("[LocalAiWorker] Ready event emitted.");
        idleExit.RequestCompleted();

        using var reader = new StreamReader(Console.OpenStandardInput());
        var stdinLoop = Task.Run(async () =>
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                if (_shutdownRequested.Task.IsCompleted) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                Trace.WriteLine($"[LocalAiWorker] Received stdin message. chars={line.Length}");
                _ = dispatcher.DispatchAsync(line);
            }
            Trace.WriteLine("[LocalAiWorker] Stdin loop ending.");
            _shutdownRequested.TrySetResult();
        });

        await _shutdownRequested.Task;
        Trace.WriteLine("[LocalAiWorker] Shutdown requested.");
        await Task.WhenAny(stdinLoop, Task.Delay(200));
        Trace.WriteLine("[LocalAiWorker] Process exiting cleanly.");
        return 0;
    }
}
