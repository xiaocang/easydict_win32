using System;
using System.IO;

namespace Easydict.WinUI.Services;

/// <summary>
/// Resolves the offline Markdown rendering assets that live in <c>Assets\Markdown</c>
/// next to the executable. Nothing is fetched at runtime: the WebView maps that folder
/// to a private virtual host and refuses every other http/https request, so any asset
/// that is missing degrades to plain formatting rather than to a hanging page.
/// </summary>
internal static class MarkdownRenderAssets
{
    /// <summary>Private WebView2 virtual host used only for the bundled offline assets.</summary>
    public const string VirtualHostName = "easydict-markdown.invalid";

    /// <summary>Base URL the rendered document loads its stylesheets, scripts and fonts from.</summary>
    public const string AssetBaseUrl = "https://" + VirtualHostName + "/";

    /// <summary>Folder mapped to <see cref="VirtualHostName"/>; never exposed to the network.</summary>
    public static string FolderPath =>
        Path.Combine(AppContext.BaseDirectory, MarkdownResultRenderer.AssetsRelativePath);
}
