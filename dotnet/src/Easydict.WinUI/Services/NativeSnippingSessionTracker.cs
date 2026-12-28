namespace Easydict.WinUI.Services;

/// <summary>
/// Tracks the native snipping process so a later foreground app cannot be
/// mistaken for the process that will publish a delayed screenshot.
/// </summary>
internal sealed class NativeSnippingSessionTracker
{
    private readonly HashSet<int> _snippingProcessIds = [];
    private bool _hasObservedSnippingProcess;
    private bool _hasObservedClipboardSequence;
    private bool _snippingClosedSinceLastClipboardObservation;
    private uint? _clipboardSequenceChangedWhileSnipping;
    private uint _lastClipboardSequence;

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
        else if (_hasObservedSnippingProcess && !IsClosed)
        {
            IsClosed = true;
            _snippingClosedSinceLastClipboardObservation = true;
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

    internal bool CanReadBitmapFromOwner(
        int ownerProcessId,
        bool isSystemClipboardProxy,
        uint sequenceBeforeRead) =>
        IsSnippingClipboardOwner(ownerProcessId) ||
        (isSystemClipboardProxy && _clipboardSequenceChangedWhileSnipping == sequenceBeforeRead);

    internal bool CanAcceptBitmap(
        int ownerProcessId,
        uint sequenceBeforeRead,
        uint sequenceAfterRead,
        bool isSystemClipboardProxy = false) =>
        CanReadBitmapFromOwner(ownerProcessId, isSystemClipboardProxy, sequenceBeforeRead) &&
        sequenceBeforeRead == sequenceAfterRead;

    internal bool ObserveClipboardSequence(uint sequence, bool isSnippingForeground = false)
    {
        var sequenceChanged = _hasObservedClipboardSequence && sequence != _lastClipboardSequence;
        if (sequenceChanged)
        {
            _clipboardSequenceChangedWhileSnipping =
                _hasObservedSnippingProcess &&
                ((isSnippingForeground && !IsClosed) || _snippingClosedSinceLastClipboardObservation)
                    ? sequence
                    : null;
        }
        _snippingClosedSinceLastClipboardObservation = false;
        _lastClipboardSequence = sequence;
        _hasObservedClipboardSequence = true;
        return sequenceChanged;
    }

    internal bool ShouldCancelForClipboardChange(
        bool sequenceChangedSinceLastObservation,
        int ownerProcessId,
        bool isSystemClipboardProxy = false) =>
        IsClosed && sequenceChangedSinceLastObservation &&
        !CanReadBitmapFromOwner(ownerProcessId, isSystemClipboardProxy, _lastClipboardSequence);
}
