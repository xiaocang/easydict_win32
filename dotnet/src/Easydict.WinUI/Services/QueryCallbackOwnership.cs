namespace Easydict.WinUI.Services;

internal sealed class QueryCallbackOwnership
{
    private CancellationTokenSource? _activeQuery;
    private CancellationTokenSource? _callbackOwner;

    public CancellationTokenSource? CurrentForCancellation => Volatile.Read(ref _activeQuery);

    public CancellationTokenSource? Begin(CancellationTokenSource query)
    {
        Interlocked.Exchange(ref _callbackOwner, query);
        return Interlocked.Exchange(ref _activeQuery, query);
    }

    public bool IsCurrent(CancellationTokenSource query) =>
        ReferenceEquals(Volatile.Read(ref _callbackOwner), query);

    public bool TryComplete(CancellationTokenSource query) =>
        Interlocked.CompareExchange(ref _activeQuery, null, query) == query;
}
