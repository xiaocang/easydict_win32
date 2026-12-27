namespace Easydict.WinUI.Services;

/// <summary>
/// Tracks the native snipping process so a later foreground app cannot be
/// mistaken for the process that will publish a delayed screenshot.
/// </summary>
internal sealed class NativeSnippingSessionTracker
{
    private readonly HashSet<int> _snippingProcessIds = [];
    private bool _hasObservedSnippingProcess;

    internal bool IsClosed { get; private set; }

    internal void ObserveForegroundProcess(int processId, bool isSnippingProcess)
    {
        if (IsClosed || processId <= 0)
        {
            return;
        }

        if (isSnippingProcess)
        {
            _hasObservedSnippingProcess = true;
            _snippingProcessIds.Add(processId);
        }
        else if (_hasObservedSnippingProcess)
        {
            IsClosed = true;
        }
    }

    internal bool IsSnippingClipboardOwner(int processId) =>
        processId > 0 && _snippingProcessIds.Contains(processId);

    internal bool ShouldCancelForClipboardChange(bool sequenceChanged, int ownerProcessId) =>
        IsClosed && sequenceChanged && !IsSnippingClipboardOwner(ownerProcessId);
}
