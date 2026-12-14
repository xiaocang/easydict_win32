using System.Runtime.InteropServices;

namespace Easydict.WinUI.Services;

/// <summary>
/// One non-alphanumeric key that a hotkey can bind: its stable name (what gets
/// stored), its virtual-key code, and the US-layout characters that are accepted
/// as input aliases for it.
/// </summary>
/// <param name="Name">Stable name used in saved settings, e.g. <c>OemSemicolon</c>.</param>
/// <param name="VirtualKey">Win32 virtual-key code, e.g. <c>VK_OEM_1</c> = 0xBA.</param>
/// <param name="Aliases">Literal characters accepted while typing (US layout).</param>
public sealed record HotkeyOemKey(string Name, uint VirtualKey, IReadOnlyList<char> Aliases);

/// <summary>
/// The single table of OEM/punctuation keys shared by the hotkey parser, the
/// autocomplete list, duplicate detection and the settings display.
///
/// Saved hotkeys always use <see cref="HotkeyOemKey.Name"/>, because a literal
/// character such as <c>;</c> sits on a different physical key under a non-US
/// layout. The name maps to one virtual-key code on every layout, so a config
/// written on one keyboard stays on the same physical key elsewhere. The
/// characters are only input aliases for the US positions they occupy at the
/// unshifted layer — <c>;</c> is accepted, but <c>:</c> is not, because it needs
/// Shift and would silently bind a different combination.
///
/// <c>+</c> is deliberately absent: it is the combination separator, so the
/// plus key is only reachable by name (<c>OemPlus</c> / <c>Shift+OemPlus</c>).
/// </summary>
public static class HotkeyOemKeys
{
    /// <summary>VK_OEM_1 through VK_OEM_8, plus OEM_102 and the four named punctuation keys.</summary>
    public static readonly IReadOnlyList<HotkeyOemKey> All =
    [
        new("OemSemicolon", 0xBA, [';']),
        new("OemPlus", 0xBB, ['=']),
        new("OemComma", 0xBC, [',']),
        new("OemMinus", 0xBD, ['-']),
        new("OemPeriod", 0xBE, ['.']),
        new("OemQuestion", 0xBF, ['/']),
        new("OemTilde", 0xC0, ['`']),
        new("OemOpenBrackets", 0xDB, ['[']),
        new("OemPipe", 0xDC, ['\\']),
        new("OemCloseBrackets", 0xDD, [']']),
        new("OemQuotes", 0xDE, ['\'']),
        new("Oem8", 0xDF, []),
        new("Oem102", 0xE2, []),
    ];

    private static readonly Dictionary<uint, HotkeyOemKey> ByVirtualKey =
        All.ToDictionary(key => key.VirtualKey);

    private static readonly Dictionary<char, HotkeyOemKey> ByAlias =
        All.SelectMany(key => key.Aliases.Select(alias => (alias, key)))
           .ToDictionary(pair => pair.alias, pair => pair.key);

    /// <summary>Matches a stable key name case-insensitively, e.g. "oemplus".</summary>
    public static bool TryGetByName(string name, out HotkeyOemKey key)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                key = candidate;
                return true;
            }
        }

        key = null!;
        return false;
    }

    /// <summary>Matches a US-layout input alias such as ';' or '~'.</summary>
    public static bool TryGetByAlias(char alias, out HotkeyOemKey key) =>
        ByAlias.TryGetValue(alias, out key!);

    public static bool TryGetByVirtualKey(uint virtualKey, out HotkeyOemKey key) =>
        ByVirtualKey.TryGetValue(virtualKey, out key!);

    /// <summary>
    /// The stable name to persist for a virtual key, or null when the key is not
    /// one of the OEM punctuation keys.
    /// </summary>
    public static string? GetCanonicalName(uint virtualKey) =>
        ByVirtualKey.TryGetValue(virtualKey, out var key) ? key.Name : null;

    /// <summary>
    /// The character this key types under the active keyboard layout, if it is a
    /// printable US-punctuation alias that parses back to the same key. Returning
    /// null means the layout cannot name it unambiguously, and callers should show
    /// <see cref="GetCanonicalName"/> instead.
    /// </summary>
    public static char? GetLayoutDisplayChar(uint virtualKey)
    {
        if (!ByVirtualKey.TryGetValue(virtualKey, out var key))
        {
            return null;
        }

        uint mapped;
        try
        {
            mapped = MapVirtualKeyEx(virtualKey, MAPVK_VK_TO_CHAR, GetKeyboardLayout(0));
        }
        catch (Exception)
        {
            // No usable layout in this process (headless host, non-Windows test run):
            // fall back to the stable name rather than guess a character.
            return null;
        }

        if (mapped == 0 || (mapped & 0x80000000) != 0)
        {
            return null;
        }

        var character = (char)(mapped & 0xFFFF);

        // Only echo a character that parses back to this exact key; otherwise the
        // text we display would not round-trip through the parser.
        return ByAlias.TryGetValue(character, out var aliasOwner) && aliasOwner.VirtualKey == key.VirtualKey
            ? character
            : null;
    }

    private const uint MAPVK_VK_TO_CHAR = 2;

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint uCode, uint uMapType, nint dwhkl);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint idThread);
}
