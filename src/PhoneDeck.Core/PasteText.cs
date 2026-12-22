using System.Text;

namespace PhoneDeck.Core;

/// <summary>The key presses that type a text, and how many of its characters have no key.</summary>
public readonly record struct PastePlan(IReadOnlyList<KeyTap> Taps, int Skipped);

/// <summary>
/// Turns this PC's clipboard text into key presses for the phone. A Bluetooth keyboard can only
/// press keys, so characters without a key on a US keyboard are left out and counted.
/// </summary>
public static class PasteText
{
    /// <summary>Longer than this takes minutes to type, and is more likely a mistake.</summary>
    public const int MaxLength = 5000;

    /// <summary>The shortcut while the phone has control: Ctrl+V itself stays the phone's own paste.</summary>
    public static readonly Hotkey Shortcut = new(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, 0x56);

    /// <summary>Shortest time a key is held, and the pause after it: editors drop keys typed faster.</summary>
    public const int MinStepMs = 15;

    private const byte Enter = 0x28;

    /// <param name="capsLockOn">Caps Lock on the phone swaps the case of letters, so Shift is swapped too.</param>
    public static PastePlan Plan(string text, bool capsLockOn = false)
    {
        var taps = new List<KeyTap>(text.Length);
        var skipped = 0;
        // The line break at the end of a copied line is rarely meant.
        foreach (var rune in Simplify(text).TrimEnd('\n').EnumerateRunes())
        {
            // Shift+Enter is a new line where Enter alone would send the message.
            if (rune.Value == '\n')
            {
                taps.Add(new(KeyModifiers.LeftShift, Enter));
                continue;
            }

            if (!rune.IsAscii || !HidReports.TryMapChar((char)rune.Value, out var usage, out var modifiers))
            {
                skipped++;
                continue;
            }

            if (capsLockOn && Rune.IsLetter(rune)) modifiers ^= KeyModifiers.LeftShift;
            taps.Add(new(modifiers, usage));
        }
        return new(taps, skipped);
    }

    /// <summary>Typographic characters become the plain ones; a Tab would move to another field.</summary>
    private static string Simplify(string text)
    {
        var plain = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n"))
        {
            switch (c)
            {
                case '\r' or '\u2028' or '\u2029': plain.Append('\n'); break;
                case '\t': plain.Append("    "); break;
                case '\u2018' or '\u2019': plain.Append('\''); break;
                case '\u201C' or '\u201D': plain.Append('"'); break;
                case '\u2010' or '\u2011' or '\u2013' or '\u2014' or '\u2212': plain.Append('-'); break;
                case '\u2026': plain.Append("..."); break;
                case '\u00A0' or '\u2009' or '\u202F': plain.Append(' '); break;
                case '\u200B' or '\uFEFF': break;
                default: plain.Append(c); break;
            }
        }
        return plain.ToString();
    }
}
