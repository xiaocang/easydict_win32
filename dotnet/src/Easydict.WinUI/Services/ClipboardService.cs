using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace Easydict.WinUI.Services;

/// <summary>
/// Monitors clipboard changes and provides clipboard operations.
/// </summary>
public sealed class ClipboardService : IDisposable
{
    private static readonly object AppOwnedSequenceLock = new();
    private static readonly Dictionary<uint, long> AppOwnedSequences = new();
    private const long AppOwnedSequenceLifetimeMs = 30_000;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private readonly object _pendingChangesLock = new();
    private readonly List<(uint Sequence, string Text)> _pendingChanges = new();
    private bool _isMonitoring;
    private bool _isDisposed;
    private uint? _lastPublishedClipboardSequence;

    /// <summary>
    /// Fired when clipboard text changes (only when monitoring is enabled).
    /// </summary>
    public event Action<string>? OnClipboardTextChanged;

    /// <summary>
    /// Optional callback to check if clipboard changes should be ignored
    /// (e.g., foreground app is excluded from mouse selection translate).
    /// </summary>
    public Func<bool>? ShouldSkipClipboardChange { get; set; }

    /// <summary>Defers publication while selection capture owns clipboard changes.</summary>
    internal Func<bool>? ShouldDeferClipboardChange { get; set; }

    /// <summary>
    /// Gets or sets whether clipboard monitoring is enabled.
    /// </summary>
    public bool IsMonitoringEnabled
    {
        get => _isMonitoring;
        set
        {
            if (_isMonitoring == value) return;
            _isMonitoring = value;

            if (_isMonitoring)
            {
                Clipboard.ContentChanged += OnClipboardContentChanged;
            }
            else
            {
                Clipboard.ContentChanged -= OnClipboardContentChanged;
            }
        }
    }

    private async void OnClipboardContentChanged(object? sender, object e)
    {
        if (!_isMonitoring) return;
        if (ShouldSkipClipboardChange?.Invoke() == true) return;

        try
        {
            var sequence = GetClipboardSequenceNumber();
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Text))
            {
                var text = await content.GetTextAsync();
                var confirmedSequence = GetClipboardSequenceNumber();
                QueueOrPublishClipboardText(sequence, confirmedSequence, text);
            }
        }
        catch
        {
            // Ignore clipboard access errors
        }
    }

    /// <summary>
    /// Get current clipboard text.
    /// </summary>
    public static async Task<string?> GetTextAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Text))
            {
                return await content.GetTextAsync();
            }
        }
        catch
        {
            // Ignore errors
        }
        return null;
    }

    /// <summary>
    /// Set clipboard text.
    /// </summary>
    public static void SetText(string text)
    {
        var dataPackage = new DataPackage();
        dataPackage.SetText(text);
        SetContentAndMarkAppOwnedSequence(() => Clipboard.SetContent(dataPackage), GetClipboardSequenceNumber);
    }

    internal static void SetContentAndMarkAppOwnedSequence(Action setContent, Func<uint> getSequenceNumber)
    {
        ArgumentNullException.ThrowIfNull(setContent);
        ArgumentNullException.ThrowIfNull(getSequenceNumber);

        setContent();
        MarkAppOwnedSequence(getSequenceNumber());
    }

    internal bool TryPublishClipboardText(uint sequence, string? text)
    {
        if (IsAppOwnedSequence(sequence) || string.IsNullOrWhiteSpace(text))
            return false;

        lock (_pendingChangesLock)
        {
            if (sequence == _lastPublishedClipboardSequence) return false;
            _lastPublishedClipboardSequence = sequence;
        }

        OnClipboardTextChanged?.Invoke(text);
        return true;
    }

    internal bool QueueOrPublishClipboardText(uint sequence, string? text) =>
        QueueOrPublishClipboardText(sequence, sequence, text);

    internal bool QueueOrPublishClipboardText(uint observedSequence, uint confirmedSequence, string? text)
    {
        if (observedSequence != confirmedSequence || string.IsNullOrWhiteSpace(text)) return false;

        lock (_pendingChangesLock)
        {
            if (ShouldDeferClipboardChange?.Invoke() == true)
            {
                _pendingChanges.Add((observedSequence, text));
                return false;
            }
        }

        return TryPublishClipboardText(observedSequence, text);
    }

    internal void FlushDeferredClipboardChanges()
    {
        List<(uint Sequence, string Text)> pending;
        lock (_pendingChangesLock)
        {
            if (ShouldDeferClipboardChange?.Invoke() == true || _pendingChanges.Count == 0) return;
            pending = [.. _pendingChanges];
            _pendingChanges.Clear();
        }

        foreach (var change in pending)
        {
            TryPublishClipboardText(change.Sequence, change.Text);
        }
    }

    internal static void MarkAppOwnedSequence(uint sequence)
    {
        lock (AppOwnedSequenceLock)
        {
            var now = Environment.TickCount64;
            foreach (var expired in AppOwnedSequences
                .Where(pair => now - pair.Value > AppOwnedSequenceLifetimeMs)
                .Select(pair => pair.Key)
                .ToArray())
            {
                AppOwnedSequences.Remove(expired);
            }
            AppOwnedSequences[sequence] = now;
        }
    }

    internal static bool IsAppOwnedSequence(uint sequence)
    {
        lock (AppOwnedSequenceLock)
        {
            if (!AppOwnedSequences.TryGetValue(sequence, out var markedAt)) return false;
            if (Environment.TickCount64 - markedAt <= AppOwnedSequenceLifetimeMs) return true;

            AppOwnedSequences.Remove(sequence);
            return false;
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        IsMonitoringEnabled = false;
    }
}

