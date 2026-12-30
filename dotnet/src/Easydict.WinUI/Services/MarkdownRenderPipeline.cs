using System;
using System.Threading.Tasks;

namespace Easydict.WinUI.Services;

/// <summary>Result of one rendering attempt.</summary>
internal enum MarkdownShowResult
{
    /// <summary>The document was navigated to and is now the current request.</summary>
    Shown,

    /// <summary>The attempt no longer applies; nothing was changed.</summary>
    Superseded,

    /// <summary>The attempt was still current and failed; the surface was abandoned.</summary>
    Failed
}

internal readonly record struct MarkdownShowOutcome(
    MarkdownShowResult Result,
    string? Error)
{
    public static MarkdownShowOutcome Shown { get; } = new(MarkdownShowResult.Shown, null);

    public static MarkdownShowOutcome Superseded { get; } = new(MarkdownShowResult.Superseded, null);

    public static MarkdownShowOutcome Failed(string error) => new(MarkdownShowResult.Failed, error);
}

/// <summary>
/// The operations one rendering attempt performs on the host. Kept behind an interface so
/// the ordering rules can be exercised with a fake surface and a controllable initialise task.
/// </summary>
internal interface IMarkdownRenderSurface
{
    /// <summary>
    /// Creates and initialises the web view. Returns false when there is no usable core.
    /// Finishing this call is a suspension point: the request may be replaced meanwhile.
    /// </summary>
    Task<bool> PrepareAsync();

    /// <summary>Paints the view's own background so it matches the page.</summary>
    void ApplyBackground(string? colour);

    /// <summary>Shows the host at its loading height while the plain text stays visible.</summary>
    void BeginLoad();

    /// <summary>Loads the document into the view.</summary>
    void Navigate(string html);

    /// <summary>Hides the view and abandons any reply still in flight.</summary>
    void Abandon();
}

/// <summary>
/// The ordering rules for showing one rendered document.
///
/// This lives apart from <see cref="MarkdownResultWebViewHost"/> because the interesting
/// cases are all "what happens when two attempts overlap in time": the initialise call is
/// awaited, so a newer request can start and an older one can fail while it is suspended.
/// A stale attempt must never repaint the surface, hide the newer document, or cancel it.
/// </summary>
internal sealed class MarkdownRenderPipeline
{
    private static readonly TimeSpan InitializationTimeout = TimeSpan.FromSeconds(20);

    public MarkdownRenderRequestTracker Tracker { get; } = new();

    public bool IsDisposed { get; private set; }

    public async Task<MarkdownShowOutcome> ShowAsync(
        int token,
        string markdown,
        MarkdownRenderPalette palette,
        IMarkdownRenderSurface surface,
        Action? onPrepared = null)
    {
        if (IsDisposed || surface is null)
        {
            return MarkdownShowOutcome.Superseded;
        }

        try
        {
            // Claim the request before any await: a reply for an older document is
            // rejected from this moment on.
            Tracker.Begin(token);
            MarkdownRenderDiagnostics.Write($"pipeline begin token={token} markdown={markdown.Length} chars");

            var prepareStarted = Environment.TickCount64;

            // WebView2 initialization can stall before there is a page to size.
            // Bound that wait independently of the document's sizing timeout.
            if (!await surface.PrepareAsync().WaitAsync(InitializationTimeout))
            {
                MarkdownRenderDiagnostics.Write(
                    $"pipeline prepare failed token={token} after={Environment.TickCount64 - prepareStarted}ms");
                return MarkdownShowOutcome.Superseded;
            }

            MarkdownRenderDiagnostics.Write(
                $"pipeline prepare ok token={token} after={Environment.TickCount64 - prepareStarted}ms");

            // The await above is a suspension point. The card may have switched back to raw,
            // shown a different result, or been unloaded during it, so re-check before
            // touching anything at all: a superseded request must not repaint the surface
            // with its own palette or navigate over the document that replaced it. The
            // document is built after this check for the same reason.
            if (IsDisposed || !Tracker.IsCurrent(token))
            {
                MarkdownRenderDiagnostics.Write($"pipeline superseded after prepare token={token}");
                return MarkdownShowOutcome.Superseded;
            }

            // The height timeout starts here, not before the WebView existed: a cold
            // WebView2 environment can take seconds to initialise, and that must not eat the
            // document's budget (it made the first render on a clean runner fall back to raw).
            onPrepared?.Invoke();

            surface.ApplyBackground(palette.Background);
            surface.BeginLoad();
            surface.Navigate(MarkdownResultRenderer.BuildDocumentHtml(markdown, palette, token));
            MarkdownRenderDiagnostics.Write($"pipeline navigate token={token} bg={palette.Background}");
            return MarkdownShowOutcome.Shown;
        }
        catch (Exception ex)
        {
            // A failure carrying a token that has already been superseded belongs to a
            // document nobody is waiting for. Cancelling or hiding here would take down the
            // request that replaced it.
            if (IsDisposed || !Tracker.IsCurrent(token))
            {
                return MarkdownShowOutcome.Superseded;
            }

            MarkdownRenderDiagnostics.Write($"pipeline exception token={token}: {ex.GetType().Name}: {ex.Message}");
            Tracker.Invalidate();
            surface.Abandon();
            return MarkdownShowOutcome.Failed(ex.Message);
        }
    }

    public void Dispose()
    {
        IsDisposed = true;
        Tracker.Invalidate();
    }
}
