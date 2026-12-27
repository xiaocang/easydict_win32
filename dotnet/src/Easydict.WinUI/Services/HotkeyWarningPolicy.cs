namespace Easydict.WinUI.Services;

/// <summary>
/// Remembers which hotkey-registration conflicts have already been surfaced so a
/// persistent conflict does not pop a dialog on every launch or settings save.
/// A different failure set is shown once; once registration succeeds again the
/// acknowledgement is cleared so a later regression can notify once more.
/// </summary>
internal static class HotkeyWarningPolicy
{
    internal static string BuildSignature(IEnumerable<HotkeyRegistrationFailure> failures)
    {
        return string.Join(
            "|",
            failures
                .Select(f => $"{f.NameKey}={f.HotkeyString}:{f.ErrorCode}")
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal));
    }

    internal static bool ShouldShowOnce(IReadOnlyList<HotkeyRegistrationFailure> failures)
    {
        if (failures.Count == 0)
        {
            return false;
        }

        var settings = SettingsService.Instance;
        var signature = BuildSignature(failures);
        if (string.Equals(
                settings.AcknowledgedHotkeyRegistrationWarnings,
                signature,
                StringComparison.Ordinal))
        {
            return false;
        }

        settings.AcknowledgedHotkeyRegistrationWarnings = signature;
        settings.Save();
        return true;
    }

    internal static void ResetIfNoFailures(IReadOnlyCollection<HotkeyRegistrationFailure> failures)
    {
        if (failures.Count != 0)
        {
            return;
        }

        var settings = SettingsService.Instance;
        if (string.IsNullOrEmpty(settings.AcknowledgedHotkeyRegistrationWarnings))
        {
            return;
        }

        settings.AcknowledgedHotkeyRegistrationWarnings = "";
        settings.Save();
    }
}
