"""Tests for hid.py. Run with: python3 -m pytest linux/spike"""

import re
from pathlib import Path

import hid

REPO = Path(__file__).resolve().parents[2]
CORE = REPO / "src" / "PhoneDeck.Core"


def _csharp_report_map() -> bytes:
    """Reads HidDescriptors.ReportMapValue out of the C# source."""
    src = (CORE / "HidDescriptors.cs").read_text()
    body = src[src.index("ReportMapValue =") :]
    body = body[body.index("[") + 1 : body.index("];")]
    consts = {
        "KeyboardReportId": hid.KEYBOARD_REPORT_ID,
        "MouseReportId": hid.MOUSE_REPORT_ID,
        "TouchReportId": hid.TOUCH_REPORT_ID,
        "TouchCertificateReportId": hid.TOUCH_CERTIFICATE_REPORT_ID,
        "PenReportId": hid.PEN_REPORT_ID,
    }
    out = []
    for line in body.splitlines():
        code = line.split("//")[0]
        for token in re.findall(r"0x[0-9A-Fa-f]+|[A-Za-z]+Id\b", code):
            out.append(int(token, 16) if token.startswith("0x") else consts[token])
    return bytes(out)


def _csharp_evdev_map() -> dict[int, int]:
    """Reads the code -> usage pairs out of Core's EvdevKeyMap.cs."""
    src = (CORE / "EvdevKeyMap.cs").read_text()
    return {int(c): int(u, 16) for c, u in re.findall(r"\[(\d+)\]\s*=\s*(0x[0-9A-Fa-f]+)", src)}


def test_report_map_matches_windows():
    assert hid.REPORT_MAP == _csharp_report_map()


def test_hid_information_matches_windows():
    src = (CORE / "HidDescriptors.cs").read_text()
    m = re.search(r"HidInformationValue = \[(.*?)\]", src)
    assert hid.HID_INFORMATION == bytes(int(t, 16) for t in m.group(1).split(","))


def test_key_map_matches_core():
    core = _csharp_evdev_map()
    python = dict(hid.EVDEV_TO_USAGE)
    python.update({code: 0xE0 + bit.bit_length() - 1 for code, bit in hid.EVDEV_MODIFIERS.items()})
    assert core == python


def test_letters_and_digits():
    assert hid.EVDEV_TO_USAGE[30] == 0x04  # KEY_A
    assert hid.EVDEV_TO_USAGE[44] == 0x1D  # KEY_Z
    assert hid.EVDEV_TO_USAGE[2] == 0x1E  # KEY_1
    assert hid.EVDEV_TO_USAGE[11] == 0x27  # KEY_0
    assert hid.EVDEV_TO_USAGE[43] == 0x31  # KEY_BACKSLASH, not the non-US 0x32
    assert hid.EVDEV_TO_USAGE[127] == 0x65  # KEY_COMPOSE (menu)
    assert max(hid.EVDEV_TO_USAGE.values()) <= 0x65  # the report map's logical maximum


def test_keyboard_report_layout():
    assert hid.keyboard_report(hid.MOD_LEFT_SHIFT, [0x04]) == bytes([0x02, 0, 0x04, 0, 0, 0, 0, 0])
    assert hid.keyboard_report(0, list(range(4, 12))) == bytes([0, 0, 4, 5, 6, 7, 8, 9])


def test_mouse_report_layout():
    assert hid.mouse_report(hid.MOUSE_LEFT, -1, 300, -2) == bytes([1, 0xFF, 0xFF, 0x2C, 0x01, 0xFE])
    assert hid.mouse_report(0, 99999, -99999, 500) == bytes([0, 0xFF, 0x7F, 0x01, 0x80, 0x7F])


def test_keyboard_state_only_releases_what_the_phone_saw():
    state = hid.KeyboardState()
    assert state.release(30) is None  # A was pressed before the switch
    assert state.press(29) == hid.keyboard_report(hid.MOD_LEFT_CTRL)
    assert state.press(46) == hid.keyboard_report(hid.MOD_LEFT_CTRL, [0x06])
    assert state.press(46) is None  # autorepeat adds nothing
    assert state.release(46) == hid.keyboard_report(hid.MOD_LEFT_CTRL)
    assert state.any_held()
    assert state.clear() == hid.keyboard_report(0)
    assert not state.any_held()


def test_keyboard_state_keeps_six_most_recent():
    state = hid.KeyboardState()
    for code in [30, 48, 46, 32, 18, 33, 34]:
        report = state.press(code)
    assert report == hid.keyboard_report(0, [0x05, 0x06, 0x07, 0x08, 0x09, 0x0A])


def test_hotkey_toggles():
    sw = hid.SwitchDetector()
    assert sw.key(29, True) is None
    assert sw.key(56, True) is None
    assert sw.key(16, True) == hid.SwitchDetector.TOGGLE
    for code in (16, 56, 29):
        assert sw.key(code, False) is None  # no tap after a hotkey


def test_ctrl_alt_tap_returns():
    sw = hid.SwitchDetector()
    sw.key(97, True)
    sw.key(100, True)
    assert sw.key(97, False) is None
    assert sw.key(100, False) == hid.SwitchDetector.RETURN


def test_ctrl_alt_with_another_key_is_not_a_tap():
    sw = hid.SwitchDetector()
    sw.key(29, True)
    sw.key(56, True)
    sw.key(111, True)  # Ctrl+Alt+Delete
    for code in (111, 56, 29):
        assert sw.key(code, False) is None


def test_mouse_queue_coalesces_motion_but_not_buttons():
    q = hid.MouseQueue()
    q.move(3, 4)
    q.move(2, -1)
    q.button(hid.MOUSE_LEFT, True)
    q.move(1, 1)
    q.button(hid.MOUSE_LEFT, False)
    assert q.take() == hid.mouse_report(0, 5, 3)
    assert q.take() == hid.mouse_report(hid.MOUSE_LEFT, 0, 0)
    assert q.take() == hid.mouse_report(hid.MOUSE_LEFT, 1, 1)
    assert q.take() == hid.mouse_report(0, 0, 0)
    assert q.take() is None


def test_mouse_queue_drain_keeps_order():
    q = hid.MouseQueue()
    q.move(1, 2)
    q.button(hid.MOUSE_LEFT, True)
    q.move(3, 0)
    assert q.drain() == [
        hid.mouse_report(0, 1, 2),
        hid.mouse_report(hid.MOUSE_LEFT, 0, 0),
        hid.mouse_report(hid.MOUSE_LEFT, 3, 0),
    ]
    assert q.take() is None


def test_touchpad_motion():
    pad = hid.TouchpadTranslator(resolution_x=10, resolution_y=10, counts_per_mm=5)
    pad.fingers(1)
    assert pad.position(100, 100) == (0, 0)  # first sample only sets the origin
    assert pad.position(110, 104) == (5, 2)  # 1.0 mm and 0.4 mm
    assert pad.position(111, 104) == (0, 0)  # 0.5 counts carried over
    assert pad.position(112, 104) == (1, 0)


def test_touchpad_two_finger_scroll_is_natural_by_default():
    pad = hid.TouchpadTranslator(resolution_x=10, resolution_y=10, counts_per_mm=5, scroll_mm=2)
    pad.fingers(2)
    pad.position(100, 100)
    assert pad.scroll(100, 70) == -1  # fingers up 3 mm: content follows, so the wheel goes down
    assert pad.scroll(100, 60) == -1  # 1 mm left over plus 1 mm more
    assert pad.scroll(100, 59) == 0


def test_touchpad_tap():
    pad = hid.TouchpadTranslator(resolution_x=10, resolution_y=10, counts_per_mm=5)
    pad.touch_down(1.00)
    pad.fingers(1)
    pad.position(100, 100)
    pad.position(105, 100)  # 0.5 mm: still a tap
    assert pad.touch_up(1.10) == hid.MOUSE_LEFT
    pad.touch_down(2.00)
    pad.fingers(2)
    pad.position(100, 100)
    assert pad.touch_up(2.05) == hid.MOUSE_RIGHT
    pad.touch_down(3.00)
    pad.fingers(1)
    pad.position(100, 100)
    assert pad.touch_up(3.50) is None  # too long
    pad.touch_down(4.00)
    pad.fingers(1)
    pad.position(100, 100)
    pad.position(140, 100)  # 4 mm: a move, not a tap
    assert pad.touch_up(4.10) is None


def test_mouse_queue_release_all():
    q = hid.MouseQueue()
    q.button(hid.MOUSE_RIGHT, True)
    q.move(10, 10)
    assert q.release_all() == hid.mouse_report(0, 0, 0)
    assert q.take() is None
    assert q.release_all() is None


def test_char_to_key_matches_core():
    assert hid.char_to_key("a") == (0x04, 0)
    assert hid.char_to_key("Z") == (0x1D, hid.MOD_LEFT_SHIFT)
    assert hid.char_to_key("0") == (0x27, 0)
    assert hid.char_to_key(")") == (0x27, hid.MOD_LEFT_SHIFT)
    assert hid.char_to_key("?") == (0x38, hid.MOD_LEFT_SHIFT)
    assert hid.char_to_key("é") is None


def test_quiet_period_restarts_on_every_request():
    quiet = hid.QuietPeriod(1.5)
    assert not quiet.over(100.0)  # nothing has happened yet
    quiet.touch(100.0)
    assert not quiet.over(101.4)
    quiet.touch(101.4)
    assert not quiet.over(102.0)
    assert quiet.over(102.9)
