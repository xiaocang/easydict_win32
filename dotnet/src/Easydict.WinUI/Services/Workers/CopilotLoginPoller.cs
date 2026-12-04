namespace Easydict.WinUI.Services.Workers;

/// <summary>
/// Waits for a GitHub device-code login to complete. The caller's token (the settings page
/// lifetime) cancels both the delay and the worker request, so an abandoned sign-in stops polling.
/// </summary>
internal static class CopilotLoginPoller
{
    public static async Task<CopilotWorkerClient.CopilotLoginAdvanceResult?> WaitForAuthenticationAsync(
        Func<CancellationToken, Task<CopilotWorkerClient.CopilotLoginAdvanceResult>> advance,
        TimeSpan interval,
        DateTimeOffset deadline,
        CancellationToken cancellationToken,
        Action<CopilotWorkerClient.CopilotLoginAdvanceResult>? onAdvanced = null)
    {
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(interval, cancellationToken);
            var result = await advance(cancellationToken);
            onAdvanced?.Invoke(result);

            if (result.Authenticated)
            {
                return result;
            }

            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                throw new InvalidOperationException(result.Error);
            }
        }

        return null;
    }
}
