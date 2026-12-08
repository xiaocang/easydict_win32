using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace Easydict.WinUI.Services;

/// <summary>Height reported by one specific rendered document.</summary>
internal sealed class MarkdownSizingEventArgs : EventArgs
{
    public MarkdownSizingEventArgs(int token, double height)
    {
        Token = token;
        Height = height;
    }

    /// <summary>The document this height belongs to.</summary>
    public int Token { get; }

    public double Height { get; }
}

/// <summary>Failure report for one specific rendering request.</summary>
internal sealed class MarkdownRenderFailedEventArgs : EventArgs
{
    public MarkdownRenderFailedEventArgs(int token, string message)
    {
        Token = token;
        Message = message;
    }

    /// <summary>The request that failed. May be stale by the time it is handled.</summary>
    public int Token { get; }

    public string Message { get; }
}

/// <summary>
/// Hosts the formatted (Markdown + LaTeX) rendering of one service result.
///
/// A WebView2 is only created when the caller actually has Markdown to show: each
/// instance is its own browser process, so creating one per result card unconditionally
/// would be far too expensive.
///
/// The page is treated as untrusted. It is loaded through <c>NavigateToString</c> with
/// every asset inlined, network requests are blocked outright, navigation away from the
/// initial document is cancelled, and no host object is exposed. The only thing it may
/// report is its own content height, which the card needs in order to size the host.
/// </summary>
internal sealed class MarkdownResultWebViewHost : IDisposable
{
    private const double MaxReportedHeight = 1_000_000;

    private readonly Panel _container;
    private readonly MarkdownRenderRequestTracker _tracker = new();

    private WebView2? _view;
    private bool _isHardened;
    private bool _disposed;

    public MarkdownResultWebViewHost(Panel container)
    {
        _container = container ?? throw new ArgumentNullException(nameof(container));
    }

    /// <summary>Raised when the current document has reported a usable height.</summary>
    public event EventHandler<MarkdownSizingEventArgs>? SizingCompleted;

    /// <summary>Raised when a rendering request fails; the token identifies which one.</summary>
    public event EventHandler<MarkdownRenderFailedEventArgs>? RenderingFailed;

    public bool IsCreated => _view is not null;

    public bool IsShown => _view is { Visibility: Visibility.Visible };

    /// <summary>
    /// Builds the document and navigates to it. Returns false when this request no longer
    /// applies (nothing was shown), in which case the caller keeps its plain text.
    /// </summary>
    public async Task<bool> ShowAsync(string markdown, MarkdownRenderPalette palette, int token)
    {
        if (_disposed || string.IsNullOrWhiteSpace(markdown) || palette is null)
        {
            return false;
        }

        try
        {
            // Claim the request before any await: a reply for an older document is
            // rejected from this moment on.
            _tracker.Begin(token);

            var view = EnsureView();
            await view.EnsureCoreWebView2Async();

            // The control paints #F3F3F3 until the controller is told otherwise, and a transparent
            // page then shows that colour instead of the card. Re-apply once the CoreWebView2 exists;
            // the constructor value covers the window between creation and initialisation.
            view.DefaultBackgroundColor = Microsoft.UI.Colors.Transparent;

            // The await is a suspension point. The card may have switched back to raw,
            // shown a different result, or been unloaded during it, so re-check before
            // touching the document at all.
            if (_disposed || !_tracker.IsCurrent(token))
            {
                return false;
            }

            var core = view.CoreWebView2;
            if (core is null)
            {
                return false;
            }

            if (!_isHardened)
            {
                Harden(core);
                _isHardened = true;
            }

            var html = MarkdownResultRenderer.BuildDocumentHtml(markdown, palette, token);

            // The container becomes visible but the view stays hidden: the plain text
            // remains readable until a height actually arrives.
            _container.Visibility = Visibility.Visible;
            view.Visibility = Visibility.Collapsed;
            view.NavigateToString(html);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MarkdownResultWebViewHost] Show failed: {ex.Message}");
            _tracker.Invalidate();
            Hide();
            RenderingFailed?.Invoke(this, new MarkdownRenderFailedEventArgs(token, ex.Message));
            return false;
        }
    }

    /// <summary>
    /// Hides the formatted view and abandons the current request, so replies already in
    /// flight can no longer make the WebView visible again.
    /// </summary>
    public void Hide()
    {
        _tracker.Invalidate();

        // Height is deliberately left intact: the container is collapsed, so it costs no
        // layout, and keeping it lets Reveal() re-show the document without a navigation.
        if (_view is { } view)
        {
            view.Visibility = Visibility.Collapsed;
        }

        _container.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Re-shows the last rendered document without navigating again. Returns false when
    /// there is nothing to reveal, so the caller knows to render afresh.
    /// </summary>
    public bool Reveal()
    {
        if (_disposed || _view is not { } view || view.Height <= 0)
        {
            return false;
        }

        _tracker.Reactivate();
        view.Visibility = Visibility.Visible;
        _container.Visibility = Visibility.Visible;
        return true;
    }

    private WebView2 EnsureView()
    {
        if (_view is not null)
        {
            return _view;
        }

        var view = new WebView2
        {
            DefaultBackgroundColor = Microsoft.UI.Colors.Transparent,
            Height = 0,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _container.Children.Clear();
        _container.Children.Add(view);
        _view = view;
        return view;
    }

    /// <summary>
    /// Everything this page needs is already inline, so the WebView does not need the
    /// network, the disk, the clipboard, the camera, or the ability to open windows.
    /// </summary>
    private void Harden(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = true; // height reporting only; payload is validated
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;

        // Block anything that would leave the machine. The document is about:blank with
        // inline assets, so a well-behaved page issues no request at all.
        core.AddWebResourceRequestedFilter("http://*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("https://*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            try
            {
                var uri = args.Request.Uri ?? string.Empty;
                var allowed = uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                              || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                              || uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);
                if (!allowed)
                {
                    args.Response = core.Environment.CreateWebResourceResponse(
                        null, 403, "Blocked", "Content-Type: text/plain");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MarkdownResultWebViewHost] request filter failed: {ex.Message}");
            }
        };

        // Only the initial injected document may load.
        core.NavigationStarting += (_, args) =>
        {
            var uri = args.Uri ?? string.Empty;
            if (!uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                args.Cancel = true;
            }
        };

        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.WebMessageReceived += OnWebMessageReceived;
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var root = document.RootElement;

            if (!root.TryGetProperty("type", out var type)
                || !root.TryGetProperty("token", out var tokenElement)
                || !tokenElement.TryGetInt32(out var token))
            {
                return;
            }

            if (type.GetString() == "md-wheel")
            {
                if (!root.TryGetProperty("deltaY", out var deltaElement)
                    || !deltaElement.TryGetDouble(out var delta)
                    || double.IsNaN(delta)
                    || double.IsInfinity(delta)
                    || Math.Abs(delta) > 10_000)
                {
                    return;
                }

                // Only the document on screen may drive the page.
                if (_tracker.IsCurrent(token))
                {
                    ScrollResultsPage(delta);
                }

                return;
            }

            if (type.GetString() != "md-size"
                || !root.TryGetProperty("height", out var heightElement)
                || !heightElement.TryGetDouble(out var height))
            {
                return;
            }

            // Decide before changing anything: a reply for a document that has been hidden
            // or replaced must have no visible effect at all.
            if (_disposed || !_tracker.TryAcceptSize(token, height, MaxReportedHeight))
            {
                return;
            }

            if (_view is not { } view)
            {
                return;
            }

            if (Math.Abs(view.Height - height) > 0.5)
            {
                view.Height = height;
            }

            view.Visibility = Visibility.Visible;
            _container.Visibility = Visibility.Visible;
            SizingCompleted?.Invoke(this, new MarkdownSizingEventArgs(token, height));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MarkdownResultWebViewHost] size message failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Moves the results page by <paramref name="deltaY"/> pixels. The rendered document cannot
    /// scroll itself, so without this the wheel stops at the WebView's edge.
    /// </summary>
    private void ScrollResultsPage(double deltaY)
    {
        // Resolved per event: a result card can be recycled into another page, and a cached viewer
        // from the previous parent would scroll the wrong thing.
        var scrollViewer = FindAncestorScrollViewer();
        if (scrollViewer is null)
        {
            return;
        }

        var target = scrollViewer.VerticalOffset + deltaY;
        if (double.IsNaN(target) || double.IsInfinity(target))
        {
            return;
        }

        scrollViewer.ChangeView(null, target, null, disableAnimation: true);
    }

    private ScrollViewer? FindAncestorScrollViewer()
    {
        DependencyObject? current = _container;
        while (current is not null)
        {
            // The card wraps its content in a disabled ScrollViewer; the page that actually scrolls
            // is further up, so skip viewers that cannot move.
            if (current is ScrollViewer viewer && viewer.VerticalScrollMode != ScrollMode.Disabled)
            {
                return viewer;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tracker.Invalidate();

        try
        {
            if (_view is { } view)
            {
                view.Close();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MarkdownResultWebViewHost] close failed: {ex.Message}");
        }

        _container.Children.Clear();
        _container.Visibility = Visibility.Collapsed;
        _view = null;
        _isHardened = false;
    }
}
