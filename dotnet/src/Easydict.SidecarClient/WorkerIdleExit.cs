using System.Diagnostics;
using System.Globalization;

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
    private long _idleSince;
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
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 0 && seconds <= (uint.MaxValue - 1) / 1000d)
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
                _idleSince = Stopwatch.GetTimestamp();
                _timer.Change(_ttl, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnTimer()
    {
        lock (_lock)
        {
            if (_disposed || _inFlight > 0) return;

            // A queued callback from the previous idle period may run after
            // a new request has already completed and restarted the timer.
            var remaining = _ttl - Stopwatch.GetElapsedTime(_idleSince);
            if (remaining > TimeSpan.Zero)
            {
                _timer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }

            _disposed = true;
            _timer.Dispose();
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
