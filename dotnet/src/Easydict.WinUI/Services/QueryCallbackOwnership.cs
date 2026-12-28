namespace Easydict.WinUI.Services;

internal sealed class QueryCallbackOwnership
{
    private readonly object _sync = new();
    private CancellationTokenSource? _activeQuery;
    private CancellationTokenSource? _callbackOwner;

    public CancellationTokenSource? CurrentForCancellation => Volatile.Read(ref _activeQuery);

    public CancellationTokenSource? Begin(CancellationTokenSource query)
    {
        lock (_sync)
        {
            var previous = _activeQuery;
            Volatile.Write(ref _callbackOwner, query);
            _activeQuery = query;
            return previous;
        }
    }

    public bool IsCurrent(CancellationTokenSource query) =>
        ReferenceEquals(Volatile.Read(ref _callbackOwner), query);

    public bool TryComplete(CancellationTokenSource query)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_activeQuery, query)) return false;
            _activeQuery = null;
            return true;
        }
    }
}
