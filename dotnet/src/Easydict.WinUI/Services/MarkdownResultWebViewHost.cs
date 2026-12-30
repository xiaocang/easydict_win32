using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Easydict.WinUI.Services;

internal enum MarkdownDiagnosticLateSizeResult
{
    NotDelivered,
    DeliveredRejected,
    DeliveredAccepted
}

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
internal sealed class MarkdownResultWebViewHost : IDisposable, IMarkdownRenderSurface
{
    private const double MaxReportedHeight = 1_000_000;

    private readonly Panel _container;
    private readonly MarkdownRenderPipeline _pipeline = new();

    private WebView2? _view;
    private bool _isHardened;
    private readonly HashSet<int> _fixtureSuppressedSizingTokens = [];
    private bool _fixtureSizingSuppressionActive;

    public MarkdownResultWebViewHost(Panel container)
    {
        _container = container ?? throw new ArgumentNullException(nameof(container));
    }

    /// <summary>Raised when the current document has reported a usable height.</summary>
    public event EventHandler<MarkdownSizingEventArgs>? SizingCompleted;

    /// <summary>Raised when a rendering request fails; the token identifies which one.</summary>
    public event EventHandler<MarkdownRenderFailedEventArgs>? RenderingFailed;

    public bool IsCreated => _view is not null;

    public bool IsShown => _hasSize && _view is { Visibility: Visibility.Visible };

    private bool _hasSize;

    /// <summary>
    /// Moves the results page by the wheel delta that arrived from the document. The card supplies
    /// the existing scroll-chain walker, which skips viewers that cannot move and continues upward.
    /// </summary>
    public Action<double>? ScrollRequested { get; set; }

    /// <summary>
    /// Builds the document and navigates to it. Returns false when this request no longer
    /// applies (nothing was shown), in which case the caller keeps its plain text.
    /// </summary>
    public async Task<bool> ShowAsync(
        string markdown,
        MarkdownRenderPalette palette,
        int token,
        Action? onPrepared = null)
    {
        if (_pipeline.IsDisposed || string.IsNullOrWhiteSpace(markdown) || palette is null)
        {
            return false;
        }

        var outcome = await _pipeline.ShowAsync(token, markdown, palette, this, onPrepared);
        if (outcome.Result == MarkdownShowResult.Failed)
        {
            Debug.WriteLine($"[MarkdownResultWebViewHost] Show failed: {outcome.Error}");
            RenderingFailed?.Invoke(this, new MarkdownRenderFailedEventArgs(token, outcome.Error!));
        }

        return outcome.Result == MarkdownShowResult.Shown;
    }

    /// <summary>
    /// Hides the formatted view and abandons the current request, so replies already in
    /// flight can no longer make the WebView visible again.
    /// </summary>
    public void Hide()
    {
        _pipeline.Tracker.Invalidate();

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
        // Reveal only re-shows a document that has actually reported a height. The host keeps
        // the container at one pixel while a navigation is pending, so a plain height check
        // would treat an unsized document as ready and skip both the timeout and the fallback.
        if (_pipeline.IsDisposed || _view is not { } view || !_hasSize || _container.Height <= 0)
        {
            return false;
        }

        _pipeline.Tracker.Reactivate();
        _hasSize = true;
        view.Visibility = Visibility.Visible;
        _container.Visibility = Visibility.Visible;
        return true;
    }

#if WINUI_TEST
    private int _diagnosticCapturedToken;

    internal void CaptureDiagnosticLateSizeToken()
    {
        _diagnosticCapturedToken = _pipeline.Tracker.CurrentToken;
        MarkdownRenderDiagnostics.Write($"host diagnostic capture token={_diagnosticCapturedToken}");
    }

    internal MarkdownDiagnosticLateSizeResult InjectDiagnosticSize(double height)
    {
        var token = _diagnosticCapturedToken;
        if (token == 0)
        {
            MarkdownRenderDiagnostics.Write("host diagnostic late-size not-delivered: no captured token");
            return MarkdownDiagnosticLateSizeResult.NotDelivered;
        }

        var accepted = HandleSizeMessage(token, height);
        MarkdownRenderDiagnostics.Write(
            $"host diagnostic late-size token={token} height={height.ToString(CultureInfo.InvariantCulture)} delivered={accepted}");
        return accepted
            ? MarkdownDiagnosticLateSizeResult.DeliveredAccepted
            : MarkdownDiagnosticLateSizeResult.DeliveredRejected;
    }
#endif

    /// <summary>
    /// Used only by UI fixtures that deliberately suppress a current document's
    /// height response, so the card's normal sizing timer remains the only path
    /// that can complete the fallback.
    /// </summary>
    public void SuppressSizingResponse(int token)
    {
        _fixtureSuppressedSizingTokens.Add(token);
    }

    public void BeginFixtureSizingSuppression()
    {
        _fixtureSizingSuppressionActive = true;
        MarkdownRenderDiagnostics.Write("fixture sizing suppression began");
    }

    public void EndFixtureSizingSuppression()
    {
        _fixtureSizingSuppressionActive = false;
        _fixtureSuppressedSizingTokens.Clear();
        MarkdownRenderDiagnostics.Write("fixture sizing suppression ended");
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
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _container.Children.Clear();
        _container.Children.Add(view);
        _view = view;
        return view;
    }

    Task<bool> IMarkdownRenderSurface.PrepareAsync()
    {
        var view = EnsureView();
        return PrepareCoreAsync(view);
    }

    private static async Task<bool> PrepareCoreAsync(WebView2 view)
    {
        await view.EnsureCoreWebView2Async();
        if (view.CoreWebView2 is { } core)
        {
            try
            {
                core.SetVirtualHostNameToFolderMapping(
                    MarkdownRenderAssets.VirtualHostName,
                    MarkdownRenderAssets.FolderPath,
                    CoreWebView2HostResourceAccessKind.Allow);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MarkdownResultWebViewHost] asset mapping failed: {ex.Message}");
            }
        }
        return view.CoreWebView2 is not null;
    }

    void IMarkdownRenderSurface.ApplyBackground(string? colour)
    {
        // The control keeps painting an opaque #F3F3F3 surface of its own even when the
        // document is transparent, so the page colour (not transparency) is what makes the
        // block match the card. Give the surface the same colour as the page: with a
        // transparent one the dark theme came out 2/255 lighter than the card
        // (#242730 instead of #222731) from premultiplied compositing.
        if (_view is { } view)
        {
            view.DefaultBackgroundColor = ParseColour(colour) ?? Microsoft.UI.Colors.Transparent;
        }
    }

    void IMarkdownRenderSurface.BeginLoad()
    {
        // The container becomes visible but the view stays at its loading height: the plain
        // text remains readable until a height actually arrives.
        //
        // The view itself must not be collapsed while the document loads: a collapsed child
        // lays out at width 0, and then the document measures itself against a zero-width
        // viewport (it reported 1997 px for a 335 px result on a real device). A one-pixel-tall
        // visible view keeps the real width without showing anything.
        _hasSize = false;
        _container.Height = 1;
        _container.Visibility = Visibility.Visible;
        if (_view is { } view)
        {
            view.Visibility = Visibility.Visible;
        }
    }

    void IMarkdownRenderSurface.Navigate(string html)
    {
        var view = EnsureView();
        var core = view.CoreWebView2;
        if (core is null)
        {
            return;
        }

        if (!_isHardened)
        {
            Harden(core);
            _isHardened = true;
        }

        view.NavigateToString(html);
    }

    void IMarkdownRenderSurface.Abandon() => Hide();

    /// <summary>Parses the <c>#RRGGBB</c> form the palette uses; anything else is rejected.</summary>
    private static Windows.UI.Color? ParseColour(string? hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#')
        {
            return null;
        }

        if (!byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            || !byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            || !byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return null;
        }

        return Windows.UI.Color.FromArgb(255, r, g, b);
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

        // Block anything that would leave the machine. The only http(s) origin the page
        // may reach is the private virtual host mapped to the local Assets\Markdown folder.
        core.AddWebResourceRequestedFilter("http://*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("https://*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            try
            {
                var uri = args.Request.Uri ?? string.Empty;
                var allowed = uri.StartsWith(MarkdownRenderAssets.AssetBaseUrl, StringComparison.OrdinalIgnoreCase)
                              || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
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
                if (_pipeline.Tracker.IsCurrent(token))
                {
                    ScrollRequested?.Invoke(delta);
                }

                return;
            }

            if (type.GetString() != "md-size"
                || !root.TryGetProperty("height", out var heightElement)
                || !heightElement.TryGetDouble(out var height))
            {
                return;
            }

            HandleSizeMessage(token, height);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MarkdownResultWebViewHost] size message failed: {ex.Message}");
        }
    }

    private bool HandleSizeMessage(int token, double height)
    {
            if (_fixtureSizingSuppressionActive || _fixtureSuppressedSizingTokens.Contains(token))
            {
                MarkdownRenderDiagnostics.Write(
                    $"host size suppressed token={token} height={height.ToString(CultureInfo.InvariantCulture)}");
                return false;
            }

            // Decide before changing anything: a reply for a document that has been hidden
            // or replaced must have no visible effect at all.
            if (_pipeline.IsDisposed || !_pipeline.Tracker.TryAcceptSize(token, height, MaxReportedHeight))
            {
                MarkdownRenderDiagnostics.Write(
                    $"host size rejected token={token} height={height.ToString(CultureInfo.InvariantCulture)}");
                return false;
            }

            MarkdownRenderDiagnostics.Write(
                $"host size accepted token={token} height={height.ToString(CultureInfo.InvariantCulture)}");

            if (_view is not { } view)
            {
                return true;
            }

            // Size the host grid, not the WebView itself: a Height set on the WebView2 does not
            // reliably invalidate the card's layout, so the card kept a stale height (measured
            // too tall on one render and clipped on the next). The grid is an ordinary element
            // and the WebView stretches inside it.
            if (double.IsNaN(_container.Height) || Math.Abs(_container.Height - height) > 0.5)
            {
                _container.Height = height;
            }

            _hasSize = true;
            view.Visibility = Visibility.Visible;
            _container.Visibility = Visibility.Visible;
            SizingCompleted?.Invoke(this, new MarkdownSizingEventArgs(token, height));
            return true;
    }

    public void Dispose()
    {
        if (_pipeline.IsDisposed)
        {
            return;
        }

        _pipeline.Dispose();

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
