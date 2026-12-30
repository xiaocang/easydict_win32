using Polyglot.TextLayout;
using PdfSharp.Drawing;

namespace Easydict.WinUI.Services.DocumentExport;

/// <summary>
/// Measures text advance widths using PDFsharp's XGraphics.MeasureString.
/// Used by PdfExportService for TextLayout integration.
/// </summary>
internal sealed class XGraphicsMeasurer : ITextMeasurer
{
    private readonly XGraphics _gfx;
    private readonly XFont _font;
    private readonly Dictionary<string, double> _widths = new(StringComparer.Ordinal);

    public XGraphicsMeasurer(XGraphics gfx, XFont font)
    {
        _gfx = gfx;
        _font = font;
    }

    public double MeasureSegment(string text)
    {
        if (!_widths.TryGetValue(text, out var width))
        {
            width = _gfx.MeasureString(text, _font).Width;
            _widths.Add(text, width);
        }
        return width;
    }

    public double MeasureGrapheme(string grapheme) => MeasureSegment(grapheme);
}
