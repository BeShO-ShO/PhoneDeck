using PhoneDeck.Core;

namespace PhoneDeck.Linux.Input;

/// <summary>The few numbers needed from linux/input-event-codes.h.</summary>
public static class Ev
{
    public const int Syn = 0, Key = 1, Rel = 2, Abs = 3;
    public const int SynReport = 0, SynDropped = 3;
    public const int RelX = 0, RelY = 1, RelWheel = 8;
    public const int AbsX = 0, AbsY = 1, AbsMtPositionX = 0x35;
    public const int BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112;
    public const int BtnToolQuintTap = 0x148, BtnToolFinger = 0x145, BtnTouch = 0x14A;
    public const int BtnToolDoubleTap = 0x14D, BtnToolTripleTap = 0x14E, BtnToolQuadTap = 0x14F;
    public const int KeyA = 30, KeySpace = 57, KeyF23 = 193;
    public const int PropDirect = 1;
}

/// <summary>
/// Evdev key codes as the Windows virtual keys that Core's <see cref="Hotkey"/> and
/// <see cref="ReturnKeyDetector"/> speak, so both systems share one set of switching rules.
/// </summary>
public static class EvdevVirtualKeys
{
    private static readonly Dictionary<int, int> Special = new()
    {
        [29] = ReturnKeyDetector.LeftControl, [97] = ReturnKeyDetector.RightControl,
        [56] = ReturnKeyDetector.LeftAlt, [100] = ReturnKeyDetector.RightAlt,
        [42] = ReturnKeyDetector.LeftShift, [54] = ReturnKeyDetector.RightShift,
        [125] = ReturnKeyDetector.LeftWin, [126] = ReturnKeyDetector.RightWin,
        [Ev.KeyF23] = ReturnKeyDetector.F23,
        [57] = 0x20, [119] = 0x13, [70] = 0x91, [110] = 0x2D, [102] = 0x24, [107] = 0x23,
        [104] = 0x21, [109] = 0x22, [41] = 0xC0,
    };

    /// <summary>The virtual key, or a number no virtual key uses for keys without one.</summary>
    public static int For(int evdevCode)
    {
        if (Special.TryGetValue(evdevCode, out var known)) return known;
        if (EvdevKeyMap.TryGetUsage(evdevCode, out var usage))
        {
            switch (usage)
            {
                case >= 0x04 and <= 0x1D: return 'A' + usage - 0x04;
                case >= 0x1E and <= 0x26: return '1' + usage - 0x1E;
                case 0x27: return '0';
                case >= 0x3A and <= 0x45: return 0x70 + usage - 0x3A;
            }
        }
        return 0x10000 + evdevCode;
    }
}
