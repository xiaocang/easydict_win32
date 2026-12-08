using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

/// <summary>
/// Hosts the formatted (Markdown + LaTeX) rendering of one service result.
///
/// A WebView2 is only created when the caller actually has Markdown to show: each
/// instance is its own browser process, so creating one per result card unconditionally
/// would be far too expensive.
///
/// The page is treated as untrusted. It is loaded through <c>NavigateToString</c> with
/// every asset inlined, network requests are blocked outright, navigation away from the
/// initial document is cancelled, and no host object is exposed. The only message it may
/// send back is its own content height, which the card needs in order to size the host.
/// </summary>
internal sealed class MarkdownResultWebViewHost : IDisposable
{
    private const double MaxReportedHeight = 1_000_000;

    private readonly Panel _container;
    private WebView2? _view;
    private bool _isHardened;
    private bool _disposed;

    // Identifies the document currently on screen; a size reply carrying any other value
    // belongs to content that has already been replaced.
    private int _currentToken;

    public MarkdownResultWebViewHost(Panel container)
    {
        _container = container ?? throw new ArgumentNullException(nameof(container));
    }

    /// <summary>Raised once the current document has reported a usable height.</summary>
    public event EventHandler<MarkdownSizingEventArgs>? SizingCompleted;

    /// <summary>Raised when rendering failed and the caller should fall back to plain text.</summary>
    public event EventHandler<string>? RenderingFailed;

    public bool IsCreated => _view is not null;

    public bool IsShown => _view is { Visibility: Visibility.Visible };

    /// <summary>
    /// Builds the document and navigates to it. Returns false when nothing was shown,
    /// in which case the caller keeps displaying its plain text control.
    /// </summary>
    public async Task<bool> ShowAsync(string markdown, MarkdownRenderPalette palette, int token)
    {
        if (_disposed || string.IsNullOrWhiteSpace(markdown) || palette is null)
        {
            return false;
        }

        try
        {
            var view = EnsureView();
            await view.EnsureCoreWebView2Async();
            var core = view.CoreWebView2;
            if (_disposed || core is null)
            {
                return false;
            }

            if (!_isHardened)
            {
                Harden(core);
                _isHardened = true;
            }

            var html = MarkdownResultRenderer.BuildDocumentHtml(markdown, palette, token);

            // Only adopt the new token once the document is actually being replaced.
            _currentToken = token;
            _container.Visibility = Visibility.Visible;
            view.Visibility = Visibility.Collapsed;
            view.NavigateToString(html);

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MarkdownResultWebViewHost] Show failed: {ex.Message}");
            Hide();
            RenderingFailed?.Invoke(this, ex.Message);
            return false;
        }
    }

    public void Hide()
    {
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
        if (_view is not { } view || view.Height <= 0)
        {
            return false;
        }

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
                || type.GetString() != "md-size"
                || !root.TryGetProperty("height", out var heightElement)
                || !heightElement.TryGetDouble(out var height)
                || !double.IsFinite(height) || height <= 0 || height > MaxReportedHeight)
            {
                return;
            }

            // A reply from a document that is no longer on screen must not size this one.
            if (!root.TryGetProperty("token", out var tokenElement)
                || !tokenElement.TryGetInt32(out var token)
                || token != _currentToken)
            {
                return;
            }

            if (_view is not { } view || _disposed)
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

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
