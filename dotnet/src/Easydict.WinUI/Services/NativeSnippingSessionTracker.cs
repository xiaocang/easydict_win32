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

    internal void ObserveClipboardOwner(int processId, bool isSnippingProcess)
    {
        if (processId <= 0 || !isSnippingProcess)
        {
            return;
        }

        _hasObservedSnippingProcess = true;
        _snippingProcessIds.Add(processId);
    }

    internal bool IsSnippingClipboardOwner(int processId) =>
        processId > 0 && _snippingProcessIds.Contains(processId);

    internal bool CanAcceptBitmap(int ownerProcessId, uint sequenceBeforeRead, uint sequenceAfterRead) =>
        IsSnippingClipboardOwner(ownerProcessId) && sequenceBeforeRead == sequenceAfterRead;

    internal bool ShouldCancelForClipboardChange(bool sequenceChanged, int ownerProcessId) =>
        IsClosed && sequenceChanged && !IsSnippingClipboardOwner(ownerProcessId);
}
