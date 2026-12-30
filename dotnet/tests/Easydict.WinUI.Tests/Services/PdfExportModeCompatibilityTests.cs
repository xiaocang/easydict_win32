using System.Reflection;
using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

public class PdfExportModeCompatibilityTests
{
    [Theory]
    [InlineData("")]
    [InlineData("Overlay")]
    [InlineData("mupdf")]
    [InlineData("ContentStreamReplacement")]
    [InlineData("contentstream")]
    [InlineData("Reconstruct")]
    public void CliLegacyAndCurrentValuesResolveToOverlay(string value)
    {
        var parser = typeof(LongDocumentCliCommand).GetMethod(
            "ParsePdfExportMode",
            BindingFlags.Static | BindingFlags.NonPublic);

        parser.Should().NotBeNull();
        var mode = parser!.Invoke(null, [value]);
        mode.Should().NotBeNull();
        mode!.ToString().Should().Be("Overlay");
    }
}
