using PhoneDeck.Core;
using Xunit;

namespace PhoneDeck.Core.Tests;

/// <summary>
/// The Linux port translates evdev key codes into HID usages, so an error here sends the wrong
/// character to the phone with no local symptom at all.
/// </summary>
public class EvdevKeyMapTests
{
    [Theory]
    [InlineData(30, 0x04)]  // KEY_A
    [InlineData(44, 0x1D)]  // KEY_Z
    [InlineData(2, 0x1E)]   // KEY_1
    [InlineData(11, 0x27)]  // KEY_0
    [InlineData(28, 0x28)]  // KEY_ENTER
    [InlineData(1, 0x29)]   // KEY_ESC
    [InlineData(57, 0x2C)]  // KEY_SPACE
    [InlineData(43, 0x31)]  // KEY_BACKSLASH: the US key, not non-US # (0x32)
    [InlineData(59, 0x3A)]  // KEY_F1
    [InlineData(87, 0x44)]  // KEY_F11 is not contiguous with F10 in evdev
    [InlineData(88, 0x45)]  // KEY_F12
    [InlineData(99, 0x46)]  // KEY_SYSRQ (Print Screen)
    [InlineData(103, 0x52)] // KEY_UP
    [InlineData(96, 0x58)]  // KEY_KPENTER
    [InlineData(82, 0x62)]  // KEY_KP0
    [InlineData(86, 0x64)]  // KEY_102ND
    [InlineData(127, 0x65)] // KEY_COMPOSE (Menu)
    public void Maps_known_keys(int code, byte expected)
    {
        Assert.True(EvdevKeyMap.TryGetUsage(code, out var usage));
        Assert.Equal(expected, usage);
    }

    [Theory]
    [InlineData(29, KeyModifiers.LeftControl)]
    [InlineData(42, KeyModifiers.LeftShift)]
    [InlineData(56, KeyModifiers.LeftAlt)]
    [InlineData(125, KeyModifiers.LeftGui)]
    [InlineData(97, KeyModifiers.RightControl)]
    [InlineData(54, KeyModifiers.RightShift)]
    [InlineData(100, KeyModifiers.RightAlt)]
    [InlineData(126, KeyModifiers.RightGui)]
    public void Maps_modifiers_to_their_bits(int code, KeyModifiers expected)
    {
        Assert.True(EvdevKeyMap.TryGetUsage(code, out var usage));
        Assert.True(EvdevKeyMap.IsModifier(usage));
        Assert.Equal(expected, EvdevKeyMap.ModifierFor(usage));
    }

    [Theory]
    [InlineData(113)] // KEY_MUTE
    [InlineData(115)] // KEY_VOLUMEUP
    [InlineData(193)] // KEY_F23, sent by the Copilot key
    [InlineData(272)] // BTN_LEFT is not a keyboard key
    public void Leaves_out_keys_the_report_map_cannot_carry(int code)
    {
        Assert.False(EvdevKeyMap.TryGetUsage(code, out _));
    }

    [Fact]
    public void Every_usage_is_within_the_report_map_and_unique()
    {
        var seen = new HashSet<byte>();
        for (var code = 0; code < 768; code++)
        {
            if (!EvdevKeyMap.TryGetUsage(code, out var usage)) continue;
            Assert.True(usage is >= 0x04 and <= 0x65 || EvdevKeyMap.IsModifier(usage), $"code {code} -> 0x{usage:X2}");
            Assert.True(seen.Add(usage), $"usage 0x{usage:X2} mapped twice");
        }
        Assert.Equal(105, seen.Count);
    }

    [Fact]
    public void Letters_and_digits_agree_with_the_ascii_mapping()
    {
        int[] letters = [30, 48, 46, 32, 18, 33, 34, 35, 23, 36, 37, 38, 50, 49, 24, 25, 16, 19, 31, 20, 22, 47, 17, 45, 21, 44];
        for (var i = 0; i < 26; i++)
        {
            Assert.True(HidReports.TryMapChar((char)('a' + i), out var expected, out _));
            Assert.True(EvdevKeyMap.TryGetUsage(letters[i], out var usage));
            Assert.Equal(expected, usage);
        }
    }
}
