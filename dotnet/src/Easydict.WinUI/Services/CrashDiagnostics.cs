using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Easydict.WinUI.Services;

internal static class CrashDiagnostics
{
    private sealed record LogWork(string Entry, TaskCompletionSource? Completion = null);

    private static readonly Channel<LogWork> OrdinaryLogQueue = Channel.CreateBounded<LogWork>(
        new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    private static readonly Lazy<string[]> LogDirectories = new(ResolveLogDirectories);
    private static readonly object DiskWriteLock = new();
    private static int _globalHandlersRegistered;

    static CrashDiagnostics()
    {
        _ = Task.Run(WriteOrdinaryLogsAsync);
    }

    internal static void RegisterGlobalHandlers()
    {
        if (Interlocked.Exchange(ref _globalHandlersRegistered, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
    }

    internal static bool IsProcessFatal(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is StackOverflowException
                or OutOfMemoryException
                or AccessViolationException
                or SEHException)
            {
                return true;
            }
        }

        return false;
    }

    internal static void Log(string message)
    {
        try
        {
            var entry = $"[{DateTime.UtcNow:O}] {message}{Environment.NewLine}";
            OrdinaryLogQueue.Writer.TryWrite(new LogWork(entry));
        }
        catch
        {
            // Diagnostic logging must never throw.
        }
    }

    internal static async Task FlushOrdinaryLogsAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await OrdinaryLogQueue.Writer.WriteAsync(new LogWork(string.Empty, completion)).ConfigureAwait(false);
        await completion.Task.ConfigureAwait(false);
    }

    internal static void LogException(
        string source,
        Exception? exception,
        bool isTerminating,
        bool isHandled)
    {
        try
        {
            var entry = $"""
[{DateTime.UtcNow:O}] source={source}
pid={Environment.ProcessId}
os={RuntimeInformation.OSDescription}
runtime={RuntimeInformation.FrameworkDescription}
processArchitecture={RuntimeInformation.ProcessArchitecture}
isTerminating={isTerminating}
isHandled={isHandled}
exception={exception?.ToString() ?? "<null>"}

""";

            AppendToLog("debug.log", entry, "Easydict-debug.log");
            AppendToLog("crash.log", entry, "Easydict-crash.log");
        }
        catch
        {
            // Diagnostic logging must never throw.
        }
    }

    private static void OnUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        try
        {
            if (e.ExceptionObject is Exception exception)
            {
                LogException(
                    "AppDomain.CurrentDomain.UnhandledException",
                    exception,
                    e.IsTerminating,
                    isHandled: false);
                return;
            }

            LogException(
                $"AppDomain.CurrentDomain.UnhandledException (non-Exception object: {e.ExceptionObject})",
                exception: null,
                e.IsTerminating,
                isHandled: false);
        }
        catch
        {
            // AppDomain exception handling must never throw.
        }
    }

    private static async Task WriteOrdinaryLogsAsync()
    {
        await foreach (var work in OrdinaryLogQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (work.Completion is not null)
            {
                work.Completion.TrySetResult();
                continue;
            }

            AppendToLog("debug.log", work.Entry, "Easydict-debug.log");
        }
    }

    private static string[] ResolveLogDirectories()
    {
        var directories = new List<string>(capacity: 2);
        var fixtureLogDir = Environment.GetEnvironmentVariable("EASYDICT_FIXTURE_LOG_DIR");
        if (!string.IsNullOrWhiteSpace(fixtureLogDir))
            directories.Add(fixtureLogDir);

        var appDataLogDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Easydict");
        directories.Add(appDataLogDir);

        return directories.ToArray();
    }

    private static void AppendToLog(string fileName, string entry, string fallbackFileName)
    {
        lock (DiskWriteLock)
        {
            foreach (var logDir in LogDirectories.Value)
            {
                try
                {
                    Directory.CreateDirectory(logDir);
                    File.AppendAllText(Path.Combine(logDir, fileName), entry);
                    return;
                }
                catch
                {
                    // Try the next cached path before falling back to temp.
                }
            }

            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), fallbackFileName), entry);
            }
            catch
            {
                // Diagnostic logging must never throw.
            }
        }
    }
}
