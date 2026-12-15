"""HID report map, report builders and the Linux key map for the Linux spike.

Everything here is pure logic with no Bluetooth or evdev access, so it can be tested anywhere.
It mirrors PhoneDeck.Core (HidDescriptors, HidReports, EvdevKeyMap); test_hid.py checks that
the report map stays byte-for-byte identical to the Windows one, because phones cache it at
pairing and a different map means forgetting and re-pairing.
"""

from __future__ import annotations

KEYBOARD_REPORT_ID = 1
MOUSE_REPORT_ID = 2
TOUCH_REPORT_ID = 3
TOUCH_CERTIFICATE_REPORT_ID = 4
PEN_REPORT_ID = 5
TOUCH_CERTIFICATE_LENGTH = 256

REPORT_TYPE_INPUT = 1
REPORT_TYPE_OUTPUT = 2
REPORT_TYPE_FEATURE = 3

LED_NUM_LOCK = 0x01
LED_CAPS_LOCK = 0x02

# bcdHID 1.11, country code 0, flags = RemoteWake | NormallyConnectable.
HID_INFORMATION = bytes([0x11, 0x01, 0x00, 0x03])

# Copied from HidDescriptors.ReportMapValue. Never edit this by hand: change the C# first and
# copy it across, and tell anyone testing that phones must forget and re-pair.
REPORT_MAP = bytes.fromhex(
    # Keyboard (Report ID 1)
    "05010906a1018501050719e029e7150025017501950881029501750881011500"
    "2501950575010508190129059102950175039101950675081500256505071900"
    "29658100c0"
    # Mouse (Report ID 2)
    "05010902a10185020901a1000509190129031500250195037501810295017505"
    "810105010930093116018026ff7f75109502810609381581257f750895018106"
    "c0c0"
    # Touch screen, one contact (Report ID 3)
    "050d0904a10185030922a1020942093215002501750195028102950681010951"
    "257f750895018102050109300931150026ff7f751095028102c0050d09541500"
    "257f7508950181020600ff09c58504150026ff007508960001b102c0"
    # Pen (Report ID 5)
    "050d0902a10185050920a10009420944093c0945093215002501750195058102"
    "95038101050109300931150026ff7f751095028102050d093026ff0f95018102"
    "c0c0"
)

KEYBOARD_REPORT_LENGTH = 8
MOUSE_REPORT_LENGTH = 6

MOUSE_LEFT = 0x01
MOUSE_RIGHT = 0x02
MOUSE_MIDDLE = 0x04

# HID modifier bits, in usage order 0xE0..0xE7.
MOD_LEFT_CTRL = 0x01
MOD_LEFT_SHIFT = 0x02
MOD_LEFT_ALT = 0x04
MOD_LEFT_GUI = 0x08
MOD_RIGHT_CTRL = 0x10
MOD_RIGHT_SHIFT = 0x20
MOD_RIGHT_ALT = 0x40
MOD_RIGHT_GUI = 0x80


def _clamp(value: int, low: int, high: int) -> int:
    return max(low, min(high, value))


def keyboard_report(modifiers: int, usages: list[int] | tuple[int, ...] = ()) -> bytes:
    """Modifier byte, reserved byte, then up to six key usages (HidReports.Keyboard)."""
    report = bytearray(KEYBOARD_REPORT_LENGTH)
    report[0] = modifiers & 0xFF
    for i, usage in enumerate(list(usages)[:6]):
        report[2 + i] = usage & 0xFF
    return bytes(report)


def mouse_report(buttons: int, dx: int, dy: int, wheel: int = 0) -> bytes:
    """Buttons, 16-bit dx and dy, 8-bit wheel (HidReports.Mouse)."""
    x = _clamp(dx, -32767, 32767) & 0xFFFF
    y = _clamp(dy, -32767, 32767) & 0xFFFF
    w = _clamp(wheel, -127, 127) & 0xFF
    return bytes([buttons & 0x07, x & 0xFF, x >> 8, y & 0xFF, y >> 8, w])


# --- Linux evdev key codes to HID keyboard usages ---------------------------------------------
#
# The reverse of the kernel's hid_keyboard[] table (drivers/hid/hid-input.c), limited to what the
# report map can carry: usages 0x00-0x65 plus the eight modifiers. Keys outside that range
# (media keys, F13-F24, the Copilot key's F23) are not sent.

# HID usage -> evdev code, for 0x04..0x65. Index 0 is usage 0x04.
_USAGE_TO_EVDEV = [
    30, 48, 46, 32, 18, 33, 34, 35, 23, 36, 37, 38, 50, 49, 24, 25,  # a-p
    16, 19, 31, 20, 22, 47, 17, 45, 21, 44,  # q-z
    2, 3, 4, 5, 6, 7, 8, 9, 10, 11,  # 1-0
    28, 1, 14, 15, 57, 12, 13, 26, 27, 43,  # enter esc backspace tab space - = [ ] backslash
    None,  # 0x32 non-US #: the kernel maps it to KEY_BACKSLASH too, so 43 stays on 0x31
    39, 40, 41, 51, 52, 53, 58,  # ; ' ` , . / capslock
    59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 87, 88,  # F1-F12
    99, 70, 119, 110, 102, 104, 111, 107, 109,  # sysrq scrolllock pause insert home pgup del end pgdn
    106, 105, 108, 103,  # right left down up
    69, 98, 55, 74, 78, 96,  # numlock kp/ kp* kp- kp+ kpenter
    79, 80, 81, 75, 76, 77, 71, 72, 73, 82, 83,  # kp1-kp9 kp0 kpdot
    86, 127,  # 102nd (the key left of Z on ISO keyboards), compose (menu)
]

EVDEV_TO_USAGE: dict[int, int] = {
    code: 0x04 + i for i, code in enumerate(_USAGE_TO_EVDEV) if code is not None
}

# evdev code -> modifier bit.
EVDEV_MODIFIERS: dict[int, int] = {
    29: MOD_LEFT_CTRL,  # KEY_LEFTCTRL
    42: MOD_LEFT_SHIFT,  # KEY_LEFTSHIFT
    56: MOD_LEFT_ALT,  # KEY_LEFTALT
    125: MOD_LEFT_GUI,  # KEY_LEFTMETA
    97: MOD_RIGHT_CTRL,  # KEY_RIGHTCTRL
    54: MOD_RIGHT_SHIFT,  # KEY_RIGHTSHIFT
    100: MOD_RIGHT_ALT,  # KEY_RIGHTALT
    126: MOD_RIGHT_GUI,  # KEY_RIGHTMETA
}

CTRL_KEYS = {29, 97}
ALT_KEYS = {56, 100}
KEY_Q = 16


class KeyboardState:
    """The keys the phone believes are held, built from evdev presses and releases.

    Every transition produces a report, in order. A release is only forwarded for a key the
    phone saw pressed, so keys held while switching never reach the phone half-way.
    """

    def __init__(self) -> None:
        self.modifiers = 0
        self.keys: list[int] = []  # usages, oldest first

    def press(self, code: int) -> bytes | None:
        if code in EVDEV_MODIFIERS:
            self.modifiers |= EVDEV_MODIFIERS[code]
            return self.report()
        usage = EVDEV_TO_USAGE.get(code)
        if usage is None or usage in self.keys:
            return None
        self.keys.append(usage)
        return self.report()

    def release(self, code: int) -> bytes | None:
        if code in EVDEV_MODIFIERS:
            bit = EVDEV_MODIFIERS[code]
            if not self.modifiers & bit:
                return None
            self.modifiers &= ~bit
            return self.report()
        usage = EVDEV_TO_USAGE.get(code)
        if usage is None or usage not in self.keys:
            return None
        self.keys.remove(usage)
        return self.report()

    def report(self) -> bytes:
        # With more than six keys held, a real keyboard reports the six most recent ones.
        return keyboard_report(self.modifiers, self.keys[-6:])

    def any_held(self) -> bool:
        return bool(self.modifiers or self.keys)

    def clear(self) -> bytes:
        self.modifiers = 0
        self.keys.clear()
        return keyboard_report(0)


class SwitchDetector:
    """Ctrl+Alt+Q toggles control; a Ctrl+Alt tap with no other key returns it to the PC.

    Mirrors the Windows defaults (Hotkey and ReturnKeyDetector). Feed every key transition from
    every keyboard, grabbed or not.
    """

    TOGGLE = "toggle"
    RETURN = "return"

    def __init__(self) -> None:
        self.down: set[int] = set()
        self._tap_armed = False
        self._tap_spoiled = False

    def _ctrl_alt(self) -> bool:
        return bool(self.down & CTRL_KEYS) and bool(self.down & ALT_KEYS)

    def key(self, code: int, pressed: bool) -> str | None:
        if pressed:
            self.down.add(code)
            if code == KEY_Q and self._ctrl_alt():
                self._tap_spoiled = True
                return self.TOGGLE
            if code in CTRL_KEYS or code in ALT_KEYS:
                if self._ctrl_alt() and not self._tap_spoiled:
                    self._tap_armed = True
            else:
                self._tap_spoiled = True
            return None

        self.down.discard(code)
        if self.down:
            return None
        fired = self._tap_armed and not self._tap_spoiled
        self._tap_armed = False
        self._tap_spoiled = False
        return self.RETURN if fired else None


class MouseQueue:
    """Coalesces pointer motion between sends; button changes are never merged or dropped."""

    def __init__(self) -> None:
        self.buttons = 0
        self._dx = 0
        self._dy = 0
        self._wheel = 0
        self._pending: list[bytes] = []

    def move(self, dx: int = 0, dy: int = 0, wheel: int = 0) -> None:
        self._dx += dx
        self._dy += dy
        self._wheel += wheel

    def button(self, bit: int, pressed: bool) -> None:
        new = (self.buttons | bit) if pressed else (self.buttons & ~bit)
        if new == self.buttons:
            return
        # Motion before the click goes out first, so the click lands where the pointer was.
        self._flush_motion()
        self.buttons = new
        self._pending.append(mouse_report(self.buttons, 0, 0, 0))

    def _flush_motion(self) -> None:
        while self._dx or self._dy or self._wheel:
            dx = _clamp(self._dx, -32767, 32767)
            dy = _clamp(self._dy, -32767, 32767)
            wheel = _clamp(self._wheel, -127, 127)
            self._pending.append(mouse_report(self.buttons, dx, dy, wheel))
            self._dx -= dx
            self._dy -= dy
            self._wheel -= wheel

    def drain(self) -> list[bytes]:
        """Everything queued, motion included, in order. Used before a key report so a
        Shift+click or a key after a move keeps its place."""
        self._flush_motion()
        reports, self._pending = self._pending, []
        return reports

    def take(self) -> bytes | None:
        """The next report to send, or None. Call once per pacing tick."""
        if not self._pending:
            self._flush_motion()
        return self._pending.pop(0) if self._pending else None

    def release_all(self) -> bytes | None:
        """Drops queued motion and returns a release report if any button is held."""
        self._pending.clear()
        self._dx = self._dy = self._wheel = 0
        if not self.buttons:
            return None
        self.buttons = 0
        return mouse_report(0, 0, 0, 0)


def char_to_key(c: str) -> tuple[int, int] | None:
    """(usage, modifiers) for printable US-layout ASCII, like HidReports.TryMapChar."""
    if "a" <= c <= "z":
        return 0x04 + ord(c) - ord("a"), 0
    if "A" <= c <= "Z":
        return 0x04 + ord(c) - ord("A"), MOD_LEFT_SHIFT
    if "1" <= c <= "9":
        return 0x1E + ord(c) - ord("1"), 0
    simple = {"0": 0x27, "\n": 0x28, "\t": 0x2B, " ": 0x2C}
    if c in simple:
        return simple[c], 0
    unshifted_usages = [0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38]
    i = "-=[]\\;'`,./".find(c)
    if i >= 0:
        return unshifted_usages[i], 0
    i = '_+{}|:"~<>?'.find(c)
    if i >= 0:
        return unshifted_usages[i], MOD_LEFT_SHIFT
    i = "!@#$%^&*()".find(c)
    if i >= 0:
        return (0x27 if i == 9 else 0x1E + i), MOD_LEFT_SHIFT
    return None


class QuietPeriod:
    """Tells when the phone has finished setting up. After its first subscription Android reads the
    report map again and subscribes to the other reports, up to 0.7 s apart, and may ignore
    reports until that is done. Any GATT request restarts the wait."""

    def __init__(self, seconds: float = 1.5) -> None:
        self.seconds = seconds
        self._last: float | None = None

    def touch(self, now: float) -> None:
        self._last = now

    def over(self, now: float) -> bool:
        return self._last is not None and now - self._last >= self.seconds


class TouchpadTranslator:
    """Turns an absolute touchpad (the Type Cover's) into relative mouse motion, two-finger
    scrolling and tap-to-click.

    While PhoneDeck has the touchpad grabbed, GNOME's libinput no longer sees it, so this does a
    small part of libinput's job. Positions are in the device's units; resolution is units per mm.
    """

    def __init__(self, resolution_x: float, resolution_y: float, counts_per_mm: float = 6.0,
                 scroll_mm: float = 2.5, natural_scroll: bool = True,
                 tap_seconds: float = 0.18, tap_mm: float = 1.5) -> None:
        self.res_x = resolution_x or 10.0
        self.res_y = resolution_y or 10.0
        self.counts_per_mm = counts_per_mm
        self.scroll_mm = scroll_mm
        self.natural = natural_scroll
        self.tap_seconds = tap_seconds
        self.tap_mm = tap_mm
        self.count = 0
        self._last: tuple[int, int] | None = None
        self._carry_x = 0.0
        self._carry_y = 0.0
        self._scroll_carry = 0.0
        self._down_at: float | None = None
        self._max_fingers = 0
        self._moved_mm = 0.0

    def fingers(self, count: int) -> None:
        if count != self.count:
            self._last = None  # a finger landing or lifting moves the reported point
            self._scroll_carry = 0.0
        self.count = count
        self._max_fingers = max(self._max_fingers, count)

    def _delta_mm(self, x: int, y: int) -> tuple[float, float]:
        if self._last is None:
            self._last = (x, y)
            return 0.0, 0.0
        dx = (x - self._last[0]) / self.res_x
        dy = (y - self._last[1]) / self.res_y
        self._last = (x, y)
        self._moved_mm += (dx * dx + dy * dy) ** 0.5
        return dx, dy

    def position(self, x: int, y: int) -> tuple[int, int]:
        """Relative motion in mouse counts for a one-finger move."""
        dx_mm, dy_mm = self._delta_mm(x, y)
        fx = dx_mm * self.counts_per_mm + self._carry_x
        fy = dy_mm * self.counts_per_mm + self._carry_y
        ix, iy = int(fx), int(fy)
        self._carry_x, self._carry_y = fx - ix, fy - iy
        return ix, iy

    def scroll(self, x: int, y: int) -> int:
        """Wheel steps for a two-finger move."""
        _, dy_mm = self._delta_mm(x, y)
        total = self._scroll_carry + (dy_mm if self.natural else -dy_mm)
        steps = int(total / self.scroll_mm)
        self._scroll_carry = total - steps * self.scroll_mm
        return steps

    def touch_down(self, now: float) -> None:
        self._down_at = now
        self._max_fingers = 0
        self._moved_mm = 0.0

    def touch_up(self, now: float) -> int | None:
        """The button a tap stands for, or None when the touch was a move or a hold."""
        down_at, self._down_at = self._down_at, None
        self._last = None
        if down_at is None or now - down_at > self.tap_seconds or self._moved_mm > self.tap_mm:
            return None
        return {1: MOUSE_LEFT, 2: MOUSE_RIGHT, 3: MOUSE_MIDDLE}.get(self._max_fingers)
