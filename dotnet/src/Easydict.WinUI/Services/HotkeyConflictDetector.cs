namespace Easydict.WinUI.Services;

/// <summary>
/// A configured hotkey slot, as fed to <see cref="HotkeyConflictDetector"/>.
/// </summary>
/// <param name="NameKey">Localization key for the slot's friendly name.</param>
/// <param name="Hotkey">The combination exactly as typed in settings.</param>
/// <param name="Enabled">Disabled slots never register, so they cannot collide.</param>
public sealed record HotkeySlot(string NameKey, string? Hotkey, bool Enabled);

/// <summary>
/// Finds two enabled slots that resolve to the same key combination.
///
/// Detection goes through <see cref="HotkeyParser.Parse"/>, so the check compares
/// modifier flags and virtual-key codes rather than text. That is what makes
/// <c>Ctrl+;</c> and <c>Ctrl+OemSemicolon</c> — and <c>Ctrl+Shift+;</c> versus
/// <c>Ctrl+;</c> — collide exactly when they would collide at registration time.
/// </summary>
public static class HotkeyConflictDetector
{
    /// <summary>
    /// Returns every slot whose combination is already claimed by an earlier
    /// slot, in configuration order. Each duplicate is reported once.
    /// </summary>
    public static IReadOnlyList<HotkeySlot> FindConflicts(IReadOnlyList<HotkeySlot> slots)
    {
        var claimed = new Dictionary<(uint Modifiers, uint VirtualKey), string>();
        var conflicts = new List<HotkeySlot>();

        foreach (var slot in slots)
        {
            if (!slot.Enabled || string.IsNullOrWhiteSpace(slot.Hotkey))
            {
                continue;
            }

            var parsed = HotkeyParser.Parse(slot.Hotkey);
            if (!parsed.IsValid)
            {
                // An unparseable slot is reported by validation, not as a conflict.
                continue;
            }

            var key = (parsed.Modifiers, parsed.VirtualKey);
            if (!claimed.TryAdd(key, slot.NameKey))
            {
                conflicts.Add(slot);
            }
        }

        return conflicts;
    }
}
