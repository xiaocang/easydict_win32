namespace Easydict.WinUI.Services;

internal static class HoverLookupTaskCoordinator
{
    internal static async Task<T> AwaitAfterUiReadyAsync<T>(
        Task<T> operation,
        Func<Task> waitForUiReady,
        CancellationTokenSource cancellation)
    {
        try
        {
            await waitForUiReady().ConfigureAwait(false);
        }
        catch
        {
            try
            {
                cancellation.Cancel();
            }
            catch (Exception exception) when (!CrashDiagnostics.IsProcessFatal(exception))
            {
            }

            try
            {
                await operation.ConfigureAwait(false);
            }
            catch (Exception exception) when (!CrashDiagnostics.IsProcessFatal(exception))
            {
            }

            throw;
        }

        return await operation.ConfigureAwait(false);
    }
}
