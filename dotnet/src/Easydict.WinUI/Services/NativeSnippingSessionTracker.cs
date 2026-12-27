namespace Easydict.WinUI.Services;

/// <summary>
/// Tracks foreground process ownership for a native Windows snipping session so
/// delayed clipboard publication can be distinguished from a later user copy.
/// </summary>
internal sealed class NativeSnippingSessionTracker(int applicationProcessId)
{
    private readonly HashSet<int> _snippingProcessIds = [];

    internal bool IsClosed { get; private set; }

    internal void ObserveForegroundProcess(int processId)
    {
        if (IsClosed || processId <= 0)
        {
            return;
        }

        if (processId == applicationProcessId)
        {
            if (_snippingProcessIds.Count > 0)
            {
                IsClosed = true;
            }

            return;
        }

        _snippingProcessIds.Add(processId);
    }

    internal bool IsSnippingClipboardOwner(int processId) =>
        processId > 0 && _snippingProcessIds.Contains(processId);

    internal bool ShouldCancelForClipboardChange(bool sequenceChanged, int ownerProcessId) =>
        IsClosed && sequenceChanged && !IsSnippingClipboardOwner(ownerProcessId);
}
