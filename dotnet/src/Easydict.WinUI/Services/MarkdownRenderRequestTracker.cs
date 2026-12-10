namespace Easydict.WinUI.Services;

/// <summary>
/// Tracks which rendered document is allowed to affect the card.
///
/// The WebView reports its height asynchronously, so a reply can arrive after the user
/// switched back to raw text, after a newer result replaced this one, or after the card
/// was unloaded. Deciding whether a reply is still wanted is subtle enough that it is kept
/// here, free of any UI type, so the ordering can be tested deterministically.
/// </summary>
internal sealed class MarkdownRenderRequestTracker
{
    /// <summary>The document currently allowed to report.</summary>
    public int CurrentToken { get; private set; }

    /// <summary>False once the current request has been abandoned.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Starts waiting on <paramref name="token"/>, superseding anything before it.</summary>
    public void Begin(int token)
    {
        CurrentToken = token;
        IsActive = true;
    }

    /// <summary>
    /// Abandons the current request. Called when the card hides the formatted view, switches
    /// back to raw, or unloads, so that replies already in flight stop being applied.
    /// </summary>
    public void Invalidate()
    {
        IsActive = false;
    }

    /// <summary>Allows the current document to report again without starting a new request.</summary>
    public void Reactivate()
    {
        if (CurrentToken != 0)
        {
            IsActive = true;
        }
    }

    /// <summary>True when <paramref name="token"/> is the document we are still waiting on.</summary>
    public bool IsCurrent(int token) => IsActive && token == CurrentToken;

    /// <summary>
    /// True when a reported height belongs to the current document and is usable.
    /// A superseded, abandoned or malformed reply is rejected.
    /// </summary>
    public bool TryAcceptSize(int token, double height, double maxHeight) =>
        IsCurrent(token) &&
        double.IsFinite(height) &&
        height > 0 &&
        height <= maxHeight;
}
