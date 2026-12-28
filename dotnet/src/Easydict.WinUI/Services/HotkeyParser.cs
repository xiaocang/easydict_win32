namespace Easydict.WinUI.Services;

/// <summary>
/// Result of parsing a hotkey string.
/// </summary>
public sealed record HotkeyParseResult(bool IsValid, uint Modifiers, uint VirtualKey, string? ErrorMessage = null);

/// <summary>
/// Parses hotkey strings like "Ctrl+Alt+M" into modifier flags and virtual key codes.
/// </summary>
public static class HotkeyParser
{
    // Modifier flags (matching Win32 RegisterHotKey)
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;

    private const uint VK_SPACE = 0x20;

    /// <summary>
    /// Parse a hotkey string into modifiers and virtual key code.
    /// </summary>
    /// <param name="hotkeyString">Hotkey string like "Ctrl+Alt+M"</param>
    /// <returns>Parse result with modifiers and virtual key code</returns>
    public static HotkeyParseResult Parse(string? hotkeyString)
    {
        if (string.IsNullOrWhiteSpace(hotkeyString))
        {
            return new HotkeyParseResult(false, 0, 0, "Hotkey string is empty");
        }

        var parts = SplitParts(hotkeyString);
        if (parts.Length == 0)
        {
            return new HotkeyParseResult(false, 0, 0, "No hotkey parts found");
        }

        uint modifiers = 0;
        uint virtualKey = 0;
        bool foundKey = false;

        foreach (var part in parts)
        {
            var upperPart = part.ToUpperInvariant();

            // Check for modifiers
            if (upperPart is "CTRL" or "CONTROL")
            {
                modifiers |= MOD_CONTROL;
            }
            else if (upperPart is "ALT")
            {
                modifiers |= MOD_ALT;
            }
            else if (upperPart is "SHIFT")
            {
                modifiers |= MOD_SHIFT;
            }
            else if (upperPart is "WIN" or "WINDOWS")
            {
                modifiers |= MOD_WIN;
            }
            else
            {
                // This should be the key
                if (foundKey)
                {
                    return new HotkeyParseResult(false, 0, 0, $"Multiple keys found: already had a key, then found '{part}'");
                }

                var vk = MapKeyToVirtualKey(upperPart, part);
                if (vk == 0)
                {
                    return new HotkeyParseResult(false, 0, 0, $"Unknown key: '{part}'");
                }

                virtualKey = vk;
                foundKey = true;
            }
        }

        if (!foundKey)
        {
            return new HotkeyParseResult(false, 0, 0, "No key found in hotkey string");
        }

        return new HotkeyParseResult(true, modifiers, virtualKey);
    }

    /// <summary>
    /// True when the string parses to a combination the app can sensibly register
    /// as a global hotkey: at least one modifier key, or a bare function key
    /// (F1–F24). A bare letter/digit/named key would hijack normal typing
    /// system-wide, so it is rejected.
    /// </summary>
    public static bool IsValidCombination(string? hotkeyString)
    {
        var result = Parse(hotkeyString);
        if (!result.IsValid)
            return false;

        const uint VK_F1 = 0x70, VK_F24 = 0x87;
        return result.Modifiers != 0 || (result.VirtualKey >= VK_F1 && result.VirtualKey <= VK_F24);
    }

    /// <summary>
    /// True when the hotkey string parses to exactly Win+Space — the combination
    /// that is bound via the low-level keyboard hook (see WinSpaceHotkeyHook) and
    /// overrides the Windows input-language switcher while the app is running.
    /// </summary>
    public static bool IsWinSpace(string? hotkeyString)
    {
        var result = Parse(hotkeyString);
        return result.IsValid && result.Modifiers == MOD_WIN && result.VirtualKey == VK_SPACE;
    }

    /// <summary>
    /// Add Shift modifier to an existing hotkey result.
    /// Used for deriving toggle hotkeys from base hotkeys.
    /// </summary>
    public static HotkeyParseResult AddShiftModifier(HotkeyParseResult baseResult)
    {
        if (!baseResult.IsValid)
        {
            return baseResult;
        }

        return new HotkeyParseResult(true, baseResult.Modifiers | MOD_SHIFT, baseResult.VirtualKey);
    }

    /// <summary>
    /// Expands the base hotkey into every real registration owned by a slot.
    /// Mini and Fixed windows register both the base and a base+Shift toggle;
    /// when the base already contains Shift, the two registrations are identical
    /// and the toggle is not registered a second time.
    /// </summary>
    public static IReadOnlyList<HotkeyParseResult> ExpandForRegistration(
        HotkeyParseResult baseResult,
        bool includeShiftToggle)
    {
        if (!baseResult.IsValid)
        {
            return [];
        }

        var registrations = new List<HotkeyParseResult> { baseResult };
        if (!includeShiftToggle)
        {
            return registrations;
        }

        var shifted = AddShiftModifier(baseResult);
        if (shifted.Modifiers != baseResult.Modifiers || shifted.VirtualKey != baseResult.VirtualKey)
        {
            registrations.Add(shifted);
        }

        return registrations;
    }

    /// <summary>
    /// Rewrites any OEM token to its stable name, so <c>Ctrl+;</c> and
    /// <c>Ctrl+OemSemicolon</c> become the same string. Everything else is kept
    /// exactly as typed, so existing configs are not rewritten. Text that does
    /// not parse comes back trimmed but otherwise unchanged.
    /// </summary>
    public static string Canonicalize(string? hotkeyString)
    {
        var trimmed = hotkeyString?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return trimmed;
        }

        var parts = SplitParts(trimmed);
        for (var i = 0; i < parts.Length; i++)
        {
            if (TryResolveOemToken(parts[i], out var oemKey))
            {
                parts[i] = oemKey.Name;
            }
        }

        return string.Join('+', parts);
    }

    /// <summary>
    /// The text to show in the settings box: OEM keys appear as the character
    /// their name types on the active keyboard layout, or as the name when the
    /// layout cannot produce it unambiguously.
    /// </summary>
    public static string FormatForDisplay(string? hotkeyString)
    {
        var trimmed = hotkeyString?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return trimmed;
        }

        var parts = SplitParts(trimmed);
        for (var i = 0; i < parts.Length; i++)
        {
            if (!TryResolveOemToken(parts[i], out var oemKey))
            {
                continue;
            }

            parts[i] = HotkeyOemKeys.GetLayoutDisplayChar(oemKey.VirtualKey) is { } character
                ? character.ToString()
                : oemKey.Name;
        }

        return string.Join('+', parts);
    }

    /// <summary>
    /// Whitespace around separators is harmless. Also accept whitespace as a
    /// separator ("Ctrl Alt T") and the full-width plus commonly typed with IMEs.
    /// </summary>
    private static string[] SplitParts(string value)
    {
        return value.Replace('＋', '+')
            .Split(
                ['+', ' ', '\t', '\r', '\n', '\u00A0', '\u3000'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// Resolves a token to an OEM key by stable name or by US-layout character.
    /// </summary>
    private static bool TryResolveOemToken(string token, out HotkeyOemKey oemKey)
    {
        if (HotkeyOemKeys.TryGetByName(token, out oemKey))
        {
            return true;
        }

        if (token.Length == 1 && HotkeyOemKeys.TryGetByAlias(token[0], out oemKey))
        {
            return true;
        }

        oemKey = null!;
        return false;
    }

    /// <summary>
    /// True when two hotkey strings mean the same combination. The settings box
    /// shows "Ctrl+;" while the setting stores "Ctrl+OemSemicolon", so the page's
    /// unsaved-changes check cannot compare raw text.
    /// </summary>
    public static bool AreEquivalent(string? left, string? right) =>
        string.Equals(Canonicalize(left), Canonicalize(right), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Map a key name to its virtual key code.
    /// </summary>
    /// <param name="keyName">Upper-cased token, used for the ASCII key names.</param>
    /// <param name="rawPart">Token as typed, so punctuation aliases keep their case.</param>
    private static uint MapKeyToVirtualKey(string keyName, string rawPart)
    {
        // Single letter keys A-Z
        if (keyName.Length == 1 && keyName[0] >= 'A' && keyName[0] <= 'Z')
        {
            return (uint)keyName[0]; // VK_A (0x41) through VK_Z (0x5A)
        }

        // Number keys 0-9
        if (keyName.Length == 1 && keyName[0] >= '0' && keyName[0] <= '9')
        {
            return (uint)keyName[0]; // VK_0 (0x30) through VK_9 (0x39)
        }

        // OEM punctuation, by stable name ("OemSemicolon") or US-layout alias (";").
        if (HotkeyOemKeys.TryGetByName(keyName, out var oemKey))
        {
            return oemKey.VirtualKey;
        }

        if (rawPart.Length == 1 && HotkeyOemKeys.TryGetByAlias(rawPart[0], out oemKey))
        {
            return oemKey.VirtualKey;
        }

        // Function keys F1-F24
        if (keyName.StartsWith('F') && keyName.Length >= 2)
        {
            if (int.TryParse(keyName[1..], out int fNum) && fNum >= 1 && fNum <= 24)
            {
                return (uint)(0x70 + fNum - 1); // VK_F1 (0x70) through VK_F24 (0x87)
            }
        }

        // Special keys
        return keyName switch
        {
            "SPACE" => 0x20,      // VK_SPACE
            "ENTER" or "RETURN" => 0x0D, // VK_RETURN
            "TAB" => 0x09,        // VK_TAB
            "ESC" or "ESCAPE" => 0x1B, // VK_ESCAPE
            "BACKSPACE" or "BACK" => 0x08, // VK_BACK
            "DELETE" or "DEL" => 0x2E, // VK_DELETE
            "INSERT" or "INS" => 0x2D, // VK_INSERT
            "HOME" => 0x24,       // VK_HOME
            "END" => 0x23,        // VK_END
            "PAGEUP" or "PGUP" => 0x21, // VK_PRIOR
            "PAGEDOWN" or "PGDN" => 0x22, // VK_NEXT
            "UP" => 0x26,         // VK_UP
            "DOWN" => 0x28,       // VK_DOWN
            "LEFT" => 0x25,       // VK_LEFT
            "RIGHT" => 0x27,      // VK_RIGHT
            "NUMPAD0" => 0x60,    // VK_NUMPAD0
            "NUMPAD1" => 0x61,
            "NUMPAD2" => 0x62,
            "NUMPAD3" => 0x63,
            "NUMPAD4" => 0x64,
            "NUMPAD5" => 0x65,
            "NUMPAD6" => 0x66,
            "NUMPAD7" => 0x67,
            "NUMPAD8" => 0x68,
            "NUMPAD9" => 0x69,    // VK_NUMPAD9
            "MULTIPLY" => 0x6A,   // VK_MULTIPLY
            "ADD" => 0x6B,        // VK_ADD
            "SUBTRACT" => 0x6D,   // VK_SUBTRACT
            "DECIMAL" => 0x6E,    // VK_DECIMAL
            "DIVIDE" => 0x6F,     // VK_DIVIDE
            "PRINTSCREEN" or "PRTSC" => 0x2C, // VK_SNAPSHOT
            "SCROLLLOCK" => 0x91, // VK_SCROLL
            "PAUSE" => 0x13,      // VK_PAUSE
            "CAPSLOCK" => 0x14,   // VK_CAPITAL
            "NUMLOCK" => 0x90,    // VK_NUMLOCK
            _ => 0 // Unknown key
        };
    }
}
