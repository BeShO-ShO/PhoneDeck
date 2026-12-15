namespace PhoneDeck.Core;

/// <summary>
/// Maps Linux evdev key codes (<c>KEY_*</c> in <c>linux/input-event-codes.h</c>) to HID keyboard
/// usage IDs, for the Linux port. It is the reverse of the kernel's <c>hid_keyboard[]</c> table,
/// limited to what <see cref="HidDescriptors.ReportMapValue"/> can carry: usages 0x04 to 0x65
/// and the eight modifiers 0xE0 to 0xE7.
/// </summary>
/// <remarks>
/// Unlike Windows virtual keys, evdev codes are physical positions and never depend on Num Lock,
/// so no scan-code special case is needed. <c>linux/spike/hid.py</c> keeps a copy of this table,
/// and its tests fail if the two drift apart.
/// </remarks>
public static class EvdevKeyMap
{
    /// <summary>The first modifier usage (Left Control). Modifiers 0xE0-0xE7 map to bits 0-7.</summary>
    public const byte FirstModifierUsage = 0xE0;

    private static readonly IReadOnlyDictionary<int, byte> Usages = new Dictionary<int, byte>
    {
            [30] = 0x04, // KEY_A
            [48] = 0x05, // KEY_B
            [46] = 0x06, // KEY_C
            [32] = 0x07, // KEY_D
            [18] = 0x08, // KEY_E
            [33] = 0x09, // KEY_F
            [34] = 0x0A, // KEY_G
            [35] = 0x0B, // KEY_H
            [23] = 0x0C, // KEY_I
            [36] = 0x0D, // KEY_J
            [37] = 0x0E, // KEY_K
            [38] = 0x0F, // KEY_L
            [50] = 0x10, // KEY_M
            [49] = 0x11, // KEY_N
            [24] = 0x12, // KEY_O
            [25] = 0x13, // KEY_P
            [16] = 0x14, // KEY_Q
            [19] = 0x15, // KEY_R
            [31] = 0x16, // KEY_S
            [20] = 0x17, // KEY_T
            [22] = 0x18, // KEY_U
            [47] = 0x19, // KEY_V
            [17] = 0x1A, // KEY_W
            [45] = 0x1B, // KEY_X
            [21] = 0x1C, // KEY_Y
            [44] = 0x1D, // KEY_Z
            [2] = 0x1E, // KEY_1
            [3] = 0x1F, // KEY_2
            [4] = 0x20, // KEY_3
            [5] = 0x21, // KEY_4
            [6] = 0x22, // KEY_5
            [7] = 0x23, // KEY_6
            [8] = 0x24, // KEY_7
            [9] = 0x25, // KEY_8
            [10] = 0x26, // KEY_9
            [11] = 0x27, // KEY_0
            [28] = 0x28, // KEY_Enter
            [1] = 0x29, // KEY_Esc
            [14] = 0x2A, // KEY_Backspace
            [15] = 0x2B, // KEY_Tab
            [57] = 0x2C, // KEY_Space
            [12] = 0x2D, // KEY_Minus
            [13] = 0x2E, // KEY_Equal
            [26] = 0x2F, // KEY_LeftBrace
            [27] = 0x30, // KEY_RightBrace
            [43] = 0x31, // KEY_Backslash
            [39] = 0x33, // KEY_Semicolon
            [40] = 0x34, // KEY_Apostrophe
            [41] = 0x35, // KEY_Grave
            [51] = 0x36, // KEY_Comma
            [52] = 0x37, // KEY_Dot
            [53] = 0x38, // KEY_Slash
            [58] = 0x39, // KEY_CapsLock
            [59] = 0x3A, // KEY_F1
            [60] = 0x3B, // KEY_F2
            [61] = 0x3C, // KEY_F3
            [62] = 0x3D, // KEY_F4
            [63] = 0x3E, // KEY_F5
            [64] = 0x3F, // KEY_F6
            [65] = 0x40, // KEY_F7
            [66] = 0x41, // KEY_F8
            [67] = 0x42, // KEY_F9
            [68] = 0x43, // KEY_F10
            [87] = 0x44, // KEY_F11
            [88] = 0x45, // KEY_F12
            [99] = 0x46, // KEY_SysRq (Print Screen)
            [70] = 0x47, // KEY_ScrollLock
            [119] = 0x48, // KEY_Pause
            [110] = 0x49, // KEY_Insert
            [102] = 0x4A, // KEY_Home
            [104] = 0x4B, // KEY_PageUp
            [111] = 0x4C, // KEY_Delete
            [107] = 0x4D, // KEY_End
            [109] = 0x4E, // KEY_PageDown
            [106] = 0x4F, // KEY_Right
            [105] = 0x50, // KEY_Left
            [108] = 0x51, // KEY_Down
            [103] = 0x52, // KEY_Up
            [69] = 0x53, // KEY_NumLock
            [98] = 0x54, // KEY_KpSlash
            [55] = 0x55, // KEY_KpAsterisk
            [74] = 0x56, // KEY_KpMinus
            [78] = 0x57, // KEY_KpPlus
            [96] = 0x58, // KEY_KpEnter
            [79] = 0x59, // KEY_Kp1
            [80] = 0x5A, // KEY_Kp2
            [81] = 0x5B, // KEY_Kp3
            [75] = 0x5C, // KEY_Kp4
            [76] = 0x5D, // KEY_Kp5
            [77] = 0x5E, // KEY_Kp6
            [71] = 0x5F, // KEY_Kp7
            [72] = 0x60, // KEY_Kp8
            [73] = 0x61, // KEY_Kp9
            [82] = 0x62, // KEY_Kp0
            [83] = 0x63, // KEY_KpDot
            [86] = 0x64, // KEY_102nd (ISO key left of Z)
            [127] = 0x65, // KEY_Compose (Menu)
            [29] = 0xE0, // KEY_LeftCtrl
            [42] = 0xE1, // KEY_LeftShift
            [56] = 0xE2, // KEY_LeftAlt
            [125] = 0xE3, // KEY_LeftMeta
            [97] = 0xE4, // KEY_RightCtrl
            [54] = 0xE5, // KEY_RightShift
            [100] = 0xE6, // KEY_RightAlt
            [126] = 0xE7, // KEY_RightMeta
    };

    /// <summary>The HID usage for an evdev key code, or false for keys the report map can't send
    /// (media keys, F13-F24 and the Copilot key's F23, for example).</summary>
    public static bool TryGetUsage(int evdevCode, out byte usage) =>
        Usages.TryGetValue(evdevCode, out usage);

    /// <summary>True when the usage is a modifier, carried as a bit rather than in a key slot.</summary>
    public static bool IsModifier(byte usage) => usage >= FirstModifierUsage && usage <= 0xE7;

    /// <summary>The modifier bit for a modifier usage.</summary>
    public static KeyModifiers ModifierFor(byte usage) =>
        IsModifier(usage) ? (KeyModifiers)(1 << (usage - FirstModifierUsage)) : KeyModifiers.None;
}
