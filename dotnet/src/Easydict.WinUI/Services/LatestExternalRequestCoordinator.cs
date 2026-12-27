namespace Easydict.WinUI.Services;

internal sealed class LatestExternalRequestCoordinator
{
    private long _version;

    internal long Begin() => Interlocked.Increment(ref _version);

    internal bool IsCurrent(long version) => version != 0 && Volatile.Read(ref _version) == version;

    internal async Task<bool> RunLatestAsync(long version, Func<Task<bool>> prepareAsync, Action submit)
    {
        ArgumentNullException.ThrowIfNull(prepareAsync);
        ArgumentNullException.ThrowIfNull(submit);

        if (!IsCurrent(version) || !await prepareAsync() || !IsCurrent(version))
        {
            return false;
        }

        submit();
        return true;
    }
}
