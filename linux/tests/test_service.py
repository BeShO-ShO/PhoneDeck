"""Runs the real service against a fake BlueZ on a private bus, with virtual input devices.

    dotnet build src/PhoneDeck.Linux.Service
    dbus-run-session -- python3 -m pytest linux/tests

Needs python3-dbus, python3-gobject, python3-evdev and write access to /dev/uinput; skipped without.
The service sees only the virtual devices, never the real keyboard.
"""

import json
import os
import re
import signal
import subprocess
import sys
import time
from pathlib import Path

import pytest

dbus = pytest.importorskip("dbus")
evdev = pytest.importorskip("evdev")
from evdev import ecodes as e  # noqa: E402

REPO = Path(__file__).resolve().parents[2]
SERVICE = REPO / "src/PhoneDeck.Linux.Service/bin/Debug/net10.0/phonedeck-service"
if not SERVICE.exists() or not os.access("/dev/uinput", os.W_OK):
    pytest.skip("needs the built service and /dev/uinput", allow_module_level=True)
# Never the desktop's own buses: this registers a fake org.bluez.
if os.environ.get("DBUS_SESSION_BUS_ADDRESS", "").startswith(f"unix:path=/run/user/{os.getuid()}/bus"):
    pytest.skip("run under dbus-run-session", allow_module_level=True)

# A PhoneDeck service already running on this desktop would see the virtual keyboard below and
# send the test's keys to a real phone. Newer services ignore it, but an older one may not.
if subprocess.run(["systemctl", "--user", "is-active", "--quiet", "phonedeck.service"]).returncode == 0 \
        or subprocess.run(["pgrep", "-x", "phonedeck-servic"], capture_output=True).returncode == 0 \
        or subprocess.run(["pgrep", "-f", "phonedeck_spike"], capture_output=True).returncode == 0:
    pytest.skip("stop the running PhoneDeck service or spike first: it would forward the test keys to the phone",
                allow_module_level=True)

NAME = "io.github.beshosho.PhoneDeck.Service"
KEYBOARD, MOUSE, TOUCH, PEN = 1, 2, 3, 5


def until(check, seconds=6.0):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        if check():
            return True
        time.sleep(0.03)
    return False


class World:
    def __init__(self, tmp):
        self.keyboard = evdev.UInput({e.EV_KEY: list(range(1, 128))}, name="PhoneDeck test keyboard")
        self.mouse = evdev.UInput({e.EV_KEY: [e.BTN_LEFT, e.BTN_RIGHT, e.BTN_MIDDLE], e.EV_REL: [e.REL_X, e.REL_Y, e.REL_WHEEL]},
                                  name="PhoneDeck test mouse")
        time.sleep(0.5)
        devices = tmp / "input"
        devices.mkdir()
        for device in (self.keyboard, self.mouse):
            (devices / Path(device.device.path).name).symlink_to(device.device.path)
        self.bluez = subprocess.Popen([sys.executable, str(Path(__file__).with_name("fake_bluez.py"))], stdout=subprocess.PIPE, text=True)
        assert self.bluez.stdout.readline().strip() == "ready"
        self.bus = dbus.SessionBus()
        self.phone = dbus.Interface(self.bus.get_object("org.bluez", "/"), "test.Phone")
        self.env = {**os.environ, "DBUS_SYSTEM_BUS_ADDRESS": os.environ["DBUS_SESSION_BUS_ADDRESS"],
                    "PHONEDECK_INPUT_FOLDER": str(devices), "XDG_CONFIG_HOME": str(tmp),
                    "PHONEDECK_SILENT_PHONE_MS": "1000"}
        self.log = open(tmp / "service.log", "w+")
        self.service = subprocess.Popen([str(SERVICE), "run"], env=self.env, stdout=self.log, stderr=self.log)
        assert until(lambda: self.state()["advert"]), self.text()

    def text(self):
        self.log.seek(0)
        return self.log.read()

    def state(self):
        return json.loads(self.phone.State())

    def status(self):
        return self.bus.get_object(NAME, "/io/github/beshosho/PhoneDeck/Service").GetStatus(dbus_interface=NAME + "1")

    def call(self, method, *args):
        return self.bus.get_object(NAME, "/io/github/beshosho/PhoneDeck/Service").get_dbus_method(method, NAME + "1")(*args)

    def press(self, *codes):
        for code in codes:
            self.keyboard.write(e.EV_KEY, code, 1)
            self.keyboard.syn()
            time.sleep(0.01)
        for code in reversed(codes):
            self.keyboard.write(e.EV_KEY, code, 0)
            self.keyboard.syn()
            time.sleep(0.01)

    def take(self, kind=None, wait=0.4):
        time.sleep(wait)
        return [report for number, report in json.loads(self.phone.Take()) if kind in (None, number)]

    def to_phone(self):
        self.press(e.KEY_LEFTCTRL, e.KEY_LEFTALT, e.KEY_Q)
        assert until(lambda: self.status()["Control"] == "phone"), self.text()
        self.take(wait=0.1)

    def close(self):
        if self.service.poll() is None:
            self.service.kill()
        self.bluez.kill()
        self.keyboard.close()
        self.mouse.close()


@pytest.fixture
def world(tmp_path):
    world = World(tmp_path)
    yield world
    world.close()


@pytest.fixture
def connected(world):
    world.found = json.loads(world.phone.Connect())
    assert until(lambda: world.status()["Ready"]), world.text()
    return world


def test_phone_finds_the_windows_layout(connected):
    found = connected.found
    source = (REPO / "linux/spike/hid.py").read_text()
    expected = "".join(re.findall(r'"([0-9a-f]+)"', source[source.index("REPORT_MAP ="):source.index("\n)", source.index("REPORT_MAP ="))]))
    assert found["map"] == expected
    assert found["services"] == ["1812", "180f"]
    assert set(found["reports"]) == {"0101", "0102", "0201", "0301", "0403", "0501"}
    assert found["reports"]["0101"] == ["encrypt-read", "notify"]
    assert found["advert"] == {"uuids": ["00001812-0000-1000-8000-00805f9b34fb"], "appearance": 0x3C1}
    assert list(connected.status()["Phones"]) == ["Test phone"]
    assert until(lambda: not connected.status()["CapsLock"])
    connected.phone.SetLamps(2)
    assert until(lambda: connected.status()["CapsLock"])


def test_typing_reaches_the_phone_only_after_the_switch(connected):
    connected.press(e.KEY_LEFTSHIFT)
    assert connected.take() == []
    connected.to_phone()
    connected.press(e.KEY_LEFTSHIFT, e.KEY_H)
    connected.press(e.KEY_I)
    assert connected.take(KEYBOARD) == ["0200000000000000", "02000b0000000000", "0200000000000000", "0000000000000000",
                                        "00000c0000000000", "0000000000000000"]
    connected.press(e.KEY_LEFTCTRL, e.KEY_LEFTALT)
    assert until(lambda: connected.status()["Control"] == "pc")
    assert connected.take(KEYBOARD)[-1] == "0000000000000000"


def test_mouse_motion_arrives_whole(connected):
    connected.to_phone()
    for _ in range(50):
        connected.mouse.write(e.EV_REL, e.REL_X, 4)
        connected.mouse.write(e.EV_REL, e.REL_Y, -2)
        connected.mouse.syn()
        time.sleep(0.004)
    reports = [bytes.fromhex(r) for r in connected.take(MOUSE)]
    assert sum(int.from_bytes(r[1:3], "little", signed=True) for r in reports) == 200
    assert sum(int.from_bytes(r[3:5], "little", signed=True) for r in reports) == -100
    assert len(reports) < 40


def test_losing_only_the_le_link_returns_control(connected):
    connected.to_phone()
    connected.phone.DropLe()
    assert until(lambda: connected.status()["Control"] == "pc")
    assert not connected.status()["Ready"]
    # The keyboard is the PC's again: another reader can take it.
    assert until(lambda: _can_grab(connected.keyboard.device.path))


def _can_grab(path):
    device = evdev.InputDevice(path)
    try:
        device.grab()
        return True
    except OSError:
        return False
    finally:
        device.close()


def test_stopping_releases_held_keys_and_unregisters(connected):
    connected.to_phone()
    assert not _can_grab(connected.keyboard.device.path)
    connected.keyboard.write(e.EV_KEY, e.KEY_A, 1)
    connected.keyboard.syn()
    assert connected.take(KEYBOARD) == ["0000040000000000"]
    connected.service.send_signal(signal.SIGTERM)
    assert connected.service.wait(8) == 0
    assert connected.take(KEYBOARD) == ["0000000000000000"]
    assert connected.state() == {"app": False, "advert": False, "agent": False, "pairable": False}


def test_bluetooth_off_and_on_advertises_again(connected):
    connected.phone.Power(False)
    assert until(lambda: connected.status()["Bluetooth"] == "off")
    connected.phone.Power(True)
    assert until(lambda: connected.state()["advert"]), connected.text()


def test_a_phone_that_comes_back_silent_is_reconnected_once(world):
    world.phone.ConnectSilently()
    assert until(lambda: world.phone.Disconnects() == 1), world.text()
    assert "isn't listening" in world.text()
    # Back again and still silent: dropped once only, so a phone that never listens isn't cycled.
    world.phone.ConnectSilently()
    time.sleep(2)
    assert world.phone.Disconnects() == 1
    # It subscribes properly when it reconnects.
    world.phone.Connect()
    assert until(lambda: world.status()["Ready"]), world.text()


def test_pairing_window_opens_and_closes(world):
    world.call("OpenPairing", dbus.UInt32(60))
    assert world.state()["agent"] and world.state()["pairable"]
    world.call("ClosePairing")
    assert not world.state()["agent"] and not world.state()["pairable"]


def test_touch_pen_and_navigation(connected):
    fingers = dbus.Array([(0, True, 0.0, 0.5), (1, True, 1.0, 1.0)], signature="(ibdd)")
    connected.call("Touch", fingers)
    lifted = dbus.Array([(0, False, 0.0, 0.5), (1, False, 1.0, 1.0)], signature="(ibdd)")
    connected.call("Touch", lifted)
    assert connected.take(TOUCH) == ["03000000004002", "0301ff7fff7f00", "00000000004002", "0001ff7fff7f00"]
    connected.call("Pen", dbus.UInt32(0x11), 0.0, 0.0, 1.0)
    assert connected.take(PEN) == ["1100000000ff0f"]
    connected.call("Navigate", "back")
    assert connected.take(KEYBOARD) == ["0800000000000000", "08002a0000000000", "0800000000000000", "0000000000000000"]
    with pytest.raises(dbus.exceptions.DBusException):
        connected.call("Navigate", "sideways")


def test_second_copy_refuses_to_start(world):
    second = subprocess.run([str(SERVICE), "run"], env=world.env, capture_output=True, text=True, timeout=10)
    assert second.returncode == 3
