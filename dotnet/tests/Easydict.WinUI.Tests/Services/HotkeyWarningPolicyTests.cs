using Easydict.WinUI.Services;
using FluentAssertions;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

public class HotkeyWarningPolicyTests
{
    [Fact]
    public void BuildSignature_IsStableAndDeduplicatesFailures()
    {
        var failures = new[]
        {
            new HotkeyRegistrationFailure("Translate", "Ctrl+Shift+T", 1409),
            new HotkeyRegistrationFailure("Show", "Ctrl+Shift+Space", 1409),
            new HotkeyRegistrationFailure("Translate", "Ctrl+Shift+T", 1409)
        };

        var signature = HotkeyWarningPolicy.BuildSignature(failures);

        signature.Should().Be(
            "Show=Ctrl+Shift+Space:1409|Translate=Ctrl+Shift+T:1409");
    }

    [Fact]
    public void BuildSignature_EmptyFailures_ReturnsEmptyString()
    {
        HotkeyWarningPolicy.BuildSignature(Array.Empty<HotkeyRegistrationFailure>())
            .Should().BeEmpty();
    }
}
