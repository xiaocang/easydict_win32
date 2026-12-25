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

    [Fact]
    public void SuccessfulReload_ClearsWarningSoSameFailureCanBeShownAgain()
    {
        var settings = SettingsService.Instance;
        var originalAcknowledgement = settings.AcknowledgedHotkeyRegistrationWarnings;
        var failure = new[]
        {
            new HotkeyRegistrationFailure("Translate", "Ctrl+Shift+T", 1409)
        };

        try
        {
            settings.AcknowledgedHotkeyRegistrationWarnings = "";
            HotkeyWarningPolicy.ShouldShowOnce(failure).Should().BeTrue();

            HotkeyWarningPolicy.ResetIfNoFailures(Array.Empty<HotkeyRegistrationFailure>());

            HotkeyWarningPolicy.ShouldShowOnce(failure).Should().BeTrue();
        }
        finally
        {
            settings.AcknowledgedHotkeyRegistrationWarnings = originalAcknowledgement;
            settings.Save();
        }
    }
}
