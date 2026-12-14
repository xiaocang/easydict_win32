using Easydict.WinUI.Services;
using FluentAssertions;
using System.Runtime.InteropServices;
using Xunit;

namespace Easydict.WinUI.Tests.Services;

/// <summary>
/// The OEM punctuation keys (issue #288): parsing, storage format, autocomplete
/// and duplicate detection must all agree on one key code per key.
/// </summary>
public class HotkeyOemKeyTests
{
    // The four combinations named in the issue, typed the way a US keyboard user would.
    [Theory]
    [InlineData("Ctrl+`", 0xC0)]      // VK_OEM_3, the tilde key
    [InlineData("Ctrl+;", 0xBA)]      // VK_OEM_1, the semicolon key
    [InlineData("Ctrl+-", 0xBD)]      // VK_OEM_MINUS
    [InlineData("Ctrl+[", 0xDB)]      // VK_OEM_4, the left-bracket key
    public void IssueCombinations_ParseToTheirVirtualKey(string hotkey, uint expectedVirtualKey)
    {
        var result = HotkeyParser.Parse(hotkey);

        result.IsValid.Should().BeTrue();
        result.VirtualKey.Should().Be(expectedVirtualKey);
        HotkeyParser.IsValidCombination(hotkey).Should().BeTrue();
    }

    [Fact]
    public void EveryOemKeyName_ParsesToItsOwnVirtualKey()
    {
        foreach (var key in HotkeyOemKeys.All)
        {
            var result = HotkeyParser.Parse($"Ctrl+{key.Name}");

            result.IsValid.Should().BeTrue($"{key.Name} should be a known key name");
            result.VirtualKey.Should().Be(key.VirtualKey, $"{key.Name} should map to its own virtual key");
        }
    }

    [Fact]
    public void EveryLayoutAlias_ResolvesToTheSameKeyAsItsName()
    {
        foreach (var key in HotkeyOemKeys.All)
        {
            foreach (var alias in key.Aliases)
            {
                var byAlias = HotkeyParser.Parse($"Ctrl+{alias}");
                var byName = HotkeyParser.Parse($"Ctrl+{key.Name}");

                byAlias.IsValid.Should().BeTrue($"'{alias}' should be accepted as a key");
                byAlias.VirtualKey.Should().Be(byName.VirtualKey,
                    $"'{alias}' and '{key.Name}' must be the same key");
                byAlias.Modifiers.Should().Be(byName.Modifiers);
            }
        }
    }

    [Fact]
    public void OemNames_AreCaseInsensitive()
    {
        HotkeyParser.Parse("Ctrl+oemsemicolon").VirtualKey.Should().Be(0xBA);
        HotkeyParser.Parse("CTRL+OEMPLUS").VirtualKey.Should().Be(0xBB);
    }

    [Fact]
    public void ShiftedCharacter_DoesNotSilentlyBindTheUnshiftedKey()
    {
        // ':' needs Shift on every layout we support; accepting it as a plain alias
        // would bind Ctrl+; and quietly ignore what the user typed.
        HotkeyParser.Parse("Ctrl+:").IsValid.Should().BeFalse();
    }

    [Fact]
    public void PlusKey_IsReachableByName_AndShiftIsADifferentCombination()
    {
        var plain = HotkeyParser.Parse("Ctrl+OemPlus");
        var shifted = HotkeyParser.Parse("Ctrl+Shift+OemPlus");

        plain.IsValid.Should().BeTrue();
        plain.VirtualKey.Should().Be(0xBB);
        shifted.VirtualKey.Should().Be(0xBB);
        shifted.Modifiers.Should().NotBe(plain.Modifiers);
    }

    [Fact]
    public void ExistingHotkeys_StillParseUnchanged()
    {
        // Regression guard: the OEM table must not shadow letters, digits, F-keys,
        // nor the named keys that were supported before.
        HotkeyParser.Parse("Ctrl+Alt+T").VirtualKey.Should().Be(0x54);
        HotkeyParser.Parse("F8").VirtualKey.Should().Be(0x77);
        HotkeyParser.Parse("Win+Space").VirtualKey.Should().Be(0x20);
        HotkeyParser.Parse("Ctrl+Alt+PageUp").VirtualKey.Should().Be(0x21);
        HotkeyParser.Parse("Ctrl+Alt+M").Modifiers.Should().Be(0x0001 | 0x0002);
    }
}

public class HotkeyCanonicalFormTests
{
    [Theory]
    [InlineData("Ctrl+;", "Ctrl+OemSemicolon")]
    [InlineData("Ctrl+`", "Ctrl+OemTilde")]
    [InlineData("Ctrl+-", "Ctrl+OemMinus")]
    [InlineData("Ctrl+[", "Ctrl+OemOpenBrackets")]
    [InlineData("Ctrl+,", "Ctrl+OemComma")]
    [InlineData("Ctrl+/", "Ctrl+OemQuestion")]
    public void PunctuationAliases_AreStoredUnderStableNames(string typed, string stored)
    {
        HotkeyParser.Canonicalize(typed).Should().Be(stored);
    }

    [Theory]
    [InlineData("Ctrl+Alt+T")]
    [InlineData("F8")]
    [InlineData("Win+Space")]
    [InlineData("Ctrl+Shift+F5")]
    [InlineData("Ctrl+OemSemicolon")]  // already canonical: no double rewrite
    public void OtherCombinations_AreNotRewritten(string hotkey)
    {
        HotkeyParser.Canonicalize(hotkey).Should().Be(hotkey);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyInput_StaysEmpty(string? hotkey)
    {
        HotkeyParser.Canonicalize(hotkey).Should().BeEmpty();
    }

    [Fact]
    public void Canonicalize_IsIdempotent()
    {
        var once = HotkeyParser.Canonicalize("Ctrl+Shift+;");
        HotkeyParser.Canonicalize(once).Should().Be(once);
    }

    [Fact]
    public void StoredForm_SurvivesAReloadWithTheSameKeyCode()
    {
        var stored = HotkeyParser.Canonicalize("Ctrl+;");
        var reloaded = HotkeyParser.Parse(stored);
        var typed = HotkeyParser.Parse("Ctrl+;");

        reloaded.IsValid.Should().BeTrue();
        reloaded.VirtualKey.Should().Be(typed.VirtualKey);
        reloaded.Modifiers.Should().Be(typed.Modifiers);
    }

    [Fact]
    public void AliasAndStoredName_AreEquivalentForUnsavedChangeChecks()
    {
        HotkeyParser.AreEquivalent("Ctrl+;", "Ctrl+OemSemicolon").Should().BeTrue();
        HotkeyParser.AreEquivalent("Ctrl+Alt+`", "Ctrl+Alt+OemTilde").Should().BeTrue();
    }

    [Fact]
    public void DifferentModifierSets_AreNotEquivalent()
    {
        HotkeyParser.AreEquivalent("Ctrl+;", "Ctrl+Shift+OemSemicolon").Should().BeFalse();
    }

    [Fact]
    public void DisplayText_AlwaysParsesBackToTheSameKey()
    {
        // Whatever the active keyboard layout, the text shown in the settings box
        // must round-trip: otherwise saving an untouched page would change the key.
        foreach (var key in HotkeyOemKeys.All)
        {
            var shown = HotkeyParser.FormatForDisplay($"Ctrl+{key.Name}");

            var reparsed = HotkeyParser.Parse(shown);
            reparsed.IsValid.Should().BeTrue($"display text '{shown}' must parse");
            reparsed.VirtualKey.Should().Be(key.VirtualKey);
        }
    }
}

public class HotkeyOemSuggestionTests
{
    [Fact]
    public void OemNames_AreOfferedAfterAModifier()
    {
        var suggestions = HotkeySuggestionProvider.GetSuggestions("Ctrl+Oem");

        suggestions.Should().Contain("Ctrl+OemPlus");
        suggestions.Should().Contain("Ctrl+OemSemicolon");
        suggestions.Should().Contain("Ctrl+Oem102");
    }

    [Fact]
    public void EveryOemSuggestion_IsAcceptedByTheParser()
    {
        foreach (var key in HotkeyOemKeys.All)
        {
            HotkeyParser.IsValidCombination($"Ctrl+{key.Name}").Should().BeTrue(
                $"the suggestion Ctrl+{key.Name} must be registrable");
        }
    }

    [Fact]
    public void EverySuggestionForACtrlPrefix_IsAValidCombination()
    {
        foreach (var suggestion in HotkeySuggestionProvider.GetSuggestions("Ctrl+Oem"))
        {
            if (!suggestion.EndsWith('+'))
            {
                HotkeyParser.IsValidCombination(suggestion).Should().BeTrue(
                    $"suggestion '{suggestion}' should be accepted");
            }
        }
    }

    [Fact]
    public void BareOemKeys_AreNotSuggestedWithoutAModifier()
    {
        // A bare ';' hotkey would swallow semicolons system-wide.
        HotkeySuggestionProvider.GetSuggestions("").Should().NotContain(s => s.Contains("Oem"));
    }
}

public class HotkeyConflictDetectorTests
{
    private static HotkeySlot Slot(string name, string? hotkey, bool enabled = true) =>
        new(name, hotkey, enabled);

    [Fact]
    public void LiteralAliasAndOemName_AreReportedAsADuplicate()
    {
        var conflicts = HotkeyConflictDetector.FindConflicts(
        [
            Slot("ShowWindow", "Ctrl+;"),
            Slot("TranslateSelection", "Ctrl+OemSemicolon"),
        ]);

        conflicts.Should().ContainSingle()
            .Which.NameKey.Should().Be("TranslateSelection");
    }

    [Fact]
    public void DifferentModifiers_AreNotADuplicate()
    {
        HotkeyConflictDetector.FindConflicts(
        [
            Slot("ShowWindow", "Ctrl+;"),
            Slot("TranslateSelection", "Ctrl+Shift+;"),
        ]).Should().BeEmpty();
    }

    [Fact]
    public void PlainAndShiftedPlus_AreNotADuplicate()
    {
        HotkeyConflictDetector.FindConflicts(
        [
            Slot("ShowWindow", "Ctrl+OemPlus"),
            Slot("TranslateSelection", "Ctrl+Shift+OemPlus"),
        ]).Should().BeEmpty();
    }

    [Fact]
    public void MatchingTextSpelling_IsStillTheSameCombination()
    {
        // "ctrl+;" and "Ctrl+OemSemicolon" differ textually but not at registration.
        HotkeyConflictDetector.FindConflicts(
        [
            Slot("ShowWindow", "ctrl+;"),
            Slot("TranslateSelection", "Ctrl+OemSemicolon"),
        ]).Should().ContainSingle();
    }

    [Fact]
    public void DisabledSlots_DoNotCollide()
    {
        HotkeyConflictDetector.FindConflicts(
        [
            Slot("ShowWindow", "Ctrl+;"),
            Slot("TranslateSelection", "Ctrl+;", enabled: false),
        ]).Should().BeEmpty();
    }

    [Fact]
    public void InvalidOrEmptySlots_AreSkipped()
    {
        HotkeyConflictDetector.FindConflicts(
        [
            Slot("ShowWindow", "not a hotkey"),
            Slot("TranslateSelection", ""),
            Slot("SilentOcr", "Ctrl+`"),
        ]).Should().BeEmpty();
    }

    [Fact]
    public void ThreeWayDuplicate_ReportsEachLaterSlotOnce()
    {
        var conflicts = HotkeyConflictDetector.FindConflicts(
        [
            Slot("ShowWindow", "Ctrl+["),
            Slot("TranslateSelection", "Ctrl+OemOpenBrackets"),
            Slot("ShowMiniWindow", "Ctrl+["),
        ]);

        conflicts.Should().HaveCount(2);
        conflicts.Select(c => c.NameKey).Should().Equal("TranslateSelection", "ShowMiniWindow");
    }

    [Fact]
    public void MiniDerivedShiftCombination_CollidesWithExplicitSlot()
    {
        var conflicts = HotkeyConflictDetector.FindConflicts(
        [
            new HotkeySlot("ShowMiniWindow", "Ctrl+Alt+M", true, IncludeShiftToggle: true),
            Slot("TranslateSelection", "Ctrl+Alt+Shift+M"),
        ]);

        conflicts.Should().ContainSingle()
            .Which.NameKey.Should().Be("TranslateSelection");
    }

    [Fact]
    public void FixedDerivedShiftCombination_CollidesWithExplicitSlot()
    {
        var conflicts = HotkeyConflictDetector.FindConflicts(
        [
            new HotkeySlot("ShowFixedWindow", "Ctrl+Alt+F", true, IncludeShiftToggle: true),
            Slot("SilentOcr", "Ctrl+Alt+Shift+F"),
        ]);

        conflicts.Should().ContainSingle()
            .Which.NameKey.Should().Be("SilentOcr");
    }

    [Fact]
    public void DisabledDerivedSlot_DoesNotClaimShiftCombination()
    {
        HotkeyConflictDetector.FindConflicts(
        [
            new HotkeySlot("ShowMiniWindow", "Ctrl+Alt+M", false, IncludeShiftToggle: true),
            Slot("TranslateSelection", "Ctrl+Alt+Shift+M"),
        ]).Should().BeEmpty();
    }

    [Fact]
    public void MainCombinationAlreadyContainingShift_DoesNotAddDuplicateDerivedRegistration()
    {
        var mini = HotkeyParser.Parse("Ctrl+Alt+Shift+M");
        var registrations = HotkeyParser.ExpandForRegistration(mini, includeShiftToggle: true);

        registrations.Should().ContainSingle();
    }

    [Fact]
    public void ExistingLegacyConflict_IsIgnoredWhenNoHotkeySlotChanges()
    {
        var baseline = new[]
        {
            new HotkeySlot("ShowMiniWindow", "Ctrl+Alt+M", true, IncludeShiftToggle: true),
            Slot("TranslateSelection", "Ctrl+Alt+Shift+M"),
            Slot("OcrScreenshotTranslate", "Ctrl+Alt+O"),
        };
        var unchangedPair = new[]
        {
            new HotkeySlot("ShowMiniWindow", "Ctrl+Alt+M", true, IncludeShiftToggle: true),
            Slot("TranslateSelection", "Ctrl+Alt+Shift+M"),
            Slot("OcrScreenshotTranslate", "Ctrl+Alt+P"),
        };

        HotkeyConflictDetector.FindConflicts(unchangedPair, baseline).Should().BeEmpty();
    }

    [Fact]
    public void NewConflictAgainstExistingConfiguration_IsReported()
    {
        var baseline = new[]
        {
            Slot("ShowWindow", "Ctrl+Alt+A"),
            Slot("TranslateSelection", "Ctrl+Alt+B"),
        };
        var current = new[]
        {
            Slot("ShowWindow", "Ctrl+Alt+A"),
            Slot("TranslateSelection", "Ctrl+Alt+A"),
        };

        HotkeyConflictDetector.FindConflicts(current, baseline)
            .Should().ContainSingle()
            .Which.NameKey.Should().Be("TranslateSelection");
    }
}

/// <summary>
/// Calls the real Win32 registration API, rather than only checking the parser's
/// output. Kept in the Integration category because it reserves system-wide
/// hotkeys for the short duration of each test.
/// </summary>
[Trait("Category", "Integration")]
public class HotkeyOemRegistrationTests
{
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint RegistrationModifiers = ModControl | ModAlt | ModShift;

    [Fact]
    public void EveryOemKey_CanBeRegisteredAndUnregisteredByVirtualKey()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var id = 0x4E00;
        foreach (var key in HotkeyOemKeys.All)
        {
            var hotkeyId = id++;
            var parsed = HotkeyParser.Parse($"Ctrl+Alt+Shift+{key.Name}");
            parsed.IsValid.Should().BeTrue();
            parsed.VirtualKey.Should().Be(key.VirtualKey);

            RegisterHotKey(nint.Zero, hotkeyId, RegistrationModifiers, parsed.VirtualKey)
                .Should().BeTrue($"RegisterHotKey should accept {key.Name} (VK 0x{key.VirtualKey:X2}); Win32 error={Marshal.GetLastWin32Error()}");

            UnregisterHotKey(nint.Zero, hotkeyId)
                .Should().BeTrue($"UnregisterHotKey should release {key.Name}");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}
