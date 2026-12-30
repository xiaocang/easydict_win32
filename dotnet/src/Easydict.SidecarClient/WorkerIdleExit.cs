using System.Diagnostics;

namespace Easydict.SidecarClient;

/// <summary>
/// Shared idle-exit policy for long-lived workers. The TTL starts only after
/// the last in-flight request completes; requests in progress are never
/// interrupted. Default is 60 seconds, 0 disables idle exit.
/// </summary>
public sealed class WorkerIdleExit : IDisposable
{
    public const string IdleTtlEnvironmentVariable = "EASYDICT_WORKER_IDLE_TTL_SECONDS";
    public static readonly TimeSpan DefaultIdleTtl = TimeSpan.FromSeconds(60);

    private readonly object _lock = new();
    private readonly TimeSpan _ttl;
    private readonly Action _onIdle;
    private readonly Timer _timer;
    private int _inFlight;
    private bool _disposed;

    public WorkerIdleExit(TimeSpan? ttl = null, Action? onIdle = null)
    {
        _ttl = ttl ?? ParseEnvironmentTtl();
        _onIdle = onIdle ?? (() => Environment.Exit(0));
        _timer = new Timer(_ => OnTimer(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public TimeSpan IdleTtl => _ttl;
    public bool Enabled => _ttl > TimeSpan.Zero;

    public static TimeSpan ParseEnvironmentTtl()
    {
        var raw = Environment.GetEnvironmentVariable(IdleTtlEnvironmentVariable);
        if (double.TryParse(raw, out var seconds) && seconds >= 0 && !double.IsNaN(seconds) && !double.IsInfinity(seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return DefaultIdleTtl;
    }

    /// <summary>Call when a request begins processing.</summary>
    public void RequestStarted()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _inFlight++;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    /// <summary>Call in a finally block when a request finishes.</summary>
    public void RequestCompleted()
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_inFlight > 0) _inFlight--;
            if (_inFlight == 0 && Enabled)
            {
                _timer.Change(_ttl, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnTimer()
    {
        lock (_lock)
        {
            if (_disposed || _inFlight > 0) return;
            _disposed = true;
        }

        Debug.WriteLine($"[WorkerIdleExit] idle for {_ttl.TotalSeconds}s with no in-flight requests; exiting.");
        _onIdle();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
        }
    }
}
