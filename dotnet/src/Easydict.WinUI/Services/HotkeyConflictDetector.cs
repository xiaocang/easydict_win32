namespace Easydict.WinUI.Services;

/// <summary>
/// A configured hotkey slot, as fed to <see cref="HotkeyConflictDetector"/>.
/// </summary>
/// <param name="NameKey">Localization key for the slot's friendly name.</param>
/// <param name="Hotkey">The combination exactly as typed in settings.</param>
/// <param name="Enabled">Disabled slots never register, so they cannot collide.</param>
public sealed record HotkeySlot(
    string NameKey,
    string? Hotkey,
    bool Enabled,
    bool IncludeShiftToggle = false);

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
    public static IReadOnlyList<HotkeySlot> FindConflicts(
        IReadOnlyList<HotkeySlot> slots,
        IReadOnlyList<HotkeySlot>? baselineSlots = null)
    {
        var claimed = new Dictionary<(uint Modifiers, uint VirtualKey), string>();
        var baselineOwners = baselineSlots is null
            ? null
            : BuildRegistrationMap(baselineSlots);
        var baselineByName = baselineSlots?.ToDictionary(slot => slot.NameKey, slot => slot);
        var conflicts = new List<HotkeySlot>();
        var conflictNames = new HashSet<string>();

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

            foreach (var registration in HotkeyParser.ExpandForRegistration(
                         parsed,
                         slot.IncludeShiftToggle))
            {
                var key = (registration.Modifiers, registration.VirtualKey);
                if (claimed.TryGetValue(key, out var earlierName))
                {
                    var isExistingLegacyConflict = IsExistingLegacyConflict(
                        slot,
                        earlierName,
                        key,
                        slots,
                        baselineByName,
                        baselineOwners);

                    if (!isExistingLegacyConflict)
                    {
                        if (conflictNames.Add(slot.NameKey))
                        {
                            conflicts.Add(slot);
                        }
                    }
                }
                else
                {
                    claimed[key] = slot.NameKey;
                }
            }
        }

        return conflicts;
    }

    private static Dictionary<(uint Modifiers, uint VirtualKey), HashSet<string>> BuildRegistrationMap(
        IReadOnlyList<HotkeySlot> slots)
    {
        var map = new Dictionary<(uint Modifiers, uint VirtualKey), HashSet<string>>();

        foreach (var slot in slots)
        {
            if (!slot.Enabled || string.IsNullOrWhiteSpace(slot.Hotkey))
            {
                continue;
            }

            var parsed = HotkeyParser.Parse(slot.Hotkey);
            if (!parsed.IsValid)
            {
                continue;
            }

            foreach (var registration in HotkeyParser.ExpandForRegistration(
                         parsed,
                         slot.IncludeShiftToggle))
            {
                var key = (registration.Modifiers, registration.VirtualKey);
                if (!map.TryGetValue(key, out var owners))
                {
                    owners = [];
                    map[key] = owners;
                }

                owners.Add(slot.NameKey);
            }
        }

        return map;
    }

    private static bool IsExistingLegacyConflict(
        HotkeySlot currentSlot,
        string earlierName,
        (uint Modifiers, uint VirtualKey) key,
        IReadOnlyList<HotkeySlot> currentSlots,
        IReadOnlyDictionary<string, HotkeySlot>? baselineByName,
        IReadOnlyDictionary<(uint Modifiers, uint VirtualKey), HashSet<string>>? baselineOwners)
    {
        if (baselineByName is null || baselineOwners is null)
        {
            return false;
        }

        if (!baselineOwners.TryGetValue(key, out var baselineNames))
        {
            return false;
        }

        if (!baselineNames.Contains(currentSlot.NameKey) || !baselineNames.Contains(earlierName))
        {
            return false;
        }

        foreach (var name in new[] { currentSlot.NameKey, earlierName })
        {
            if (!baselineByName.TryGetValue(name, out var baselineSlot))
            {
                return false;
            }

            var currentSlotValue = currentSlots.FirstOrDefault(slot => slot.NameKey == name);
            if (currentSlotValue is null)
            {
                return false;
            }

            if (!SameRegistration(currentSlotValue, baselineSlot))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameRegistration(HotkeySlot left, HotkeySlot right)
    {
        if (left.Enabled != right.Enabled)
        {
            return false;
        }

        var leftParsed = HotkeyParser.Parse(left.Hotkey);
        var rightParsed = HotkeyParser.Parse(right.Hotkey);
        if (!leftParsed.IsValid || !rightParsed.IsValid)
        {
            return string.Equals(left.Hotkey?.Trim(), right.Hotkey?.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        var leftKeys = HotkeyParser.ExpandForRegistration(leftParsed, left.IncludeShiftToggle)
            .Select(result => (result.Modifiers, result.VirtualKey))
            .ToHashSet();
        var rightKeys = HotkeyParser.ExpandForRegistration(rightParsed, right.IncludeShiftToggle)
            .Select(result => (result.Modifiers, result.VirtualKey))
            .ToHashSet();

        return leftKeys.SetEquals(rightKeys);
    }
}
