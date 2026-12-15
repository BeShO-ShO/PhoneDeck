#!/usr/bin/env python3
"""PhoneDeck Linux spike: the PC as a Bluetooth LE keyboard and mouse for an Android phone.

This is phase 1 of the Linux plan. It answers one question on real hardware: will a phone accept
BlueZ on this PC as PhoneDeck's HID device? It registers the same GATT layout and report map as
the Windows app, advertises, pairs, and then either runs a test or forwards the PC's own
keyboard, mouse and touchpad to the phone.

Commands (see linux/README.md for the full walkthrough):
    serve        advertise and log only; nothing is sent to the phone
    mouse-test   move the phone's pointer in a square once the phone subscribes
    type TEXT    type TEXT on the phone, after you confirm a text field has focus
    forward      Ctrl+Alt+Q gives the keyboard, mouse and touchpad to the phone; Ctrl+Alt+Q or a
                 Ctrl+Alt tap brings them back (the default)

Ideas borrowed, with thanks: BlueShift by uckix (MIT) for grabbing evdev devices as a Wayland
KVM, and bt-keyboard-adapter by gwyntel (MIT) for Just Works pairing with Android, registering the
GATT application before advertising, and pacing notifications so BlueZ doesn't drop them.
"""

from __future__ import annotations

import argparse
import os
import signal
import sys
import threading
import time

try:
    import dbus
    import dbus.exceptions
    import dbus.mainloop.glib
    import dbus.service
    from gi.repository import GLib
except ImportError as exc:  # pragma: no cover - depends on the machine
    sys.exit(f"Missing {exc.name}. On Fedora: sudo dnf install python3-dbus python3-gobject")

import hid

BLUEZ = "org.bluez"
OM_IFACE = "org.freedesktop.DBus.ObjectManager"
PROPS_IFACE = "org.freedesktop.DBus.Properties"
ADAPTER_IFACE = "org.bluez.Adapter1"
DEVICE_IFACE = "org.bluez.Device1"
GATT_MANAGER_IFACE = "org.bluez.GattManager1"
GATT_SERVICE_IFACE = "org.bluez.GattService1"
GATT_CHRC_IFACE = "org.bluez.GattCharacteristic1"
GATT_DESC_IFACE = "org.bluez.GattDescriptor1"
ADV_MANAGER_IFACE = "org.bluez.LEAdvertisingManager1"
ADV_IFACE = "org.bluez.LEAdvertisement1"
AGENT_MANAGER_IFACE = "org.bluez.AgentManager1"
AGENT_IFACE = "org.bluez.Agent1"

APP_PATH = "/org/phonedeck/spike"
ADV_PATH = "/org/phonedeck/spike/advertisement"
AGENT_PATH = "/org/phonedeck/spike/agent"

APPEARANCE_KEYBOARD = 0x03C1

_started = time.monotonic()


# Restarted by every GATT request from the phone; see hid.QuietPeriod.
_setup = hid.QuietPeriod()


def log(message: str) -> None:
    try:
        print(f"[{time.monotonic() - _started:8.3f}] {message}", flush=True)
    except BrokenPipeError:
        # Ctrl+C also stops a `| tee` reading this. Losing the log must not stop the cleanup that
        # releases held keys, so drop all further output instead of raising.
        os.dup2(os.open(os.devnull, os.O_WRONLY), sys.stdout.fileno())


def uuid16(value: int) -> str:
    return f"0000{value:04x}-0000-1000-8000-00805f9b34fb"


def to_dbus_bytes(data: bytes) -> dbus.Array:
    return dbus.Array([dbus.Byte(b) for b in data], signature="y")


class InvalidArgs(dbus.exceptions.DBusException):
    _dbus_error_name = "org.freedesktop.DBus.Error.InvalidArgs"


class NotSupported(dbus.exceptions.DBusException):
    _dbus_error_name = "org.bluez.Error.NotSupported"


class Rejected(dbus.exceptions.DBusException):
    _dbus_error_name = "org.bluez.Error.Rejected"


# --- GATT application -------------------------------------------------------------------------


class Application(dbus.service.Object):
    def __init__(self, bus: dbus.Bus) -> None:
        self.path = APP_PATH
        self.services: list[Service] = []
        super().__init__(bus, self.path)

    def add(self, service: "Service") -> None:
        self.services.append(service)

    @dbus.service.method(OM_IFACE, out_signature="a{oa{sa{sv}}}")
    def GetManagedObjects(self):
        objects = {}
        for service in self.services:
            objects[service.get_path()] = service.properties()
            for chrc in service.characteristics:
                objects[chrc.get_path()] = chrc.properties()
                for desc in chrc.descriptors:
                    objects[desc.get_path()] = desc.properties()
        return objects


class Service(dbus.service.Object):
    def __init__(self, bus: dbus.Bus, index: int, uuid: str) -> None:
        self.path = f"{APP_PATH}/service{index}"
        self.bus = bus
        self.uuid = uuid
        self.characteristics: list[Characteristic] = []
        super().__init__(bus, self.path)

    def get_path(self) -> dbus.ObjectPath:
        return dbus.ObjectPath(self.path)

    def properties(self) -> dict:
        return {GATT_SERVICE_IFACE: {
            "UUID": self.uuid,
            "Primary": True,
            "Characteristics": dbus.Array([c.get_path() for c in self.characteristics], signature="o"),
        }}

    def characteristic(self, uuid: str, flags: list[str], value: bytes = b"", name: str = "") -> "Characteristic":
        chrc = Characteristic(self.bus, len(self.characteristics), self, uuid, flags, value, name)
        self.characteristics.append(chrc)
        return chrc


class Characteristic(dbus.service.Object):
    def __init__(self, bus, index, service, uuid, flags, value, name) -> None:
        self.path = f"{service.path}/char{index}"
        self.bus = bus
        self.service = service
        self.uuid = uuid
        self.flags = flags
        self.value = bytes(value)
        self.name = name or uuid
        self.descriptors: list[Descriptor] = []
        self.notifying = False
        self.on_write = None  # callable(bytes)
        self.on_notify_change = None  # callable(bool)
        super().__init__(bus, self.path)

    def get_path(self) -> dbus.ObjectPath:
        return dbus.ObjectPath(self.path)

    def properties(self) -> dict:
        return {GATT_CHRC_IFACE: {
            "Service": self.service.get_path(),
            "UUID": self.uuid,
            "Flags": dbus.Array(self.flags, signature="s"),
            "Descriptors": dbus.Array([d.get_path() for d in self.descriptors], signature="o"),
        }}

    def descriptor(self, uuid: str, flags: list[str], value: bytes) -> "Descriptor":
        desc = Descriptor(self.bus, len(self.descriptors), self, uuid, flags, value)
        self.descriptors.append(desc)
        return desc

    @dbus.service.method(GATT_CHRC_IFACE, in_signature="a{sv}", out_signature="ay")
    def ReadValue(self, options):
        _setup.touch(time.monotonic())
        offset = int(options.get("offset", 0))
        if offset == 0:
            log(f"[read] {self.name}")
        return to_dbus_bytes(self.value[offset:])

    @dbus.service.method(GATT_CHRC_IFACE, in_signature="aya{sv}")
    def WriteValue(self, value, options):
        _setup.touch(time.monotonic())
        data = bytes(value)
        if self.on_write:
            self.on_write(data)
        else:
            log(f"[write] {self.name}: {data.hex()}")

    @dbus.service.method(GATT_CHRC_IFACE)
    def StartNotify(self):
        if self.notifying:
            return
        self.notifying = True
        _setup.touch(time.monotonic())
        log(f"[subs] phone subscribed to {self.name}")
        if self.on_notify_change:
            self.on_notify_change(True)

    @dbus.service.method(GATT_CHRC_IFACE)
    def StopNotify(self):
        if not self.notifying:
            return
        self.notifying = False
        log(f"[subs] phone unsubscribed from {self.name}")
        if self.on_notify_change:
            self.on_notify_change(False)

    @dbus.service.signal(PROPS_IFACE, signature="sa{sv}as")
    def PropertiesChanged(self, interface, changed, invalidated):
        pass

    def notify(self, data: bytes) -> bool:
        self.value = bytes(data)
        if not self.notifying:
            return False
        self.PropertiesChanged(GATT_CHRC_IFACE, {"Value": to_dbus_bytes(self.value)}, [])
        return True


class Descriptor(dbus.service.Object):
    def __init__(self, bus, index, chrc, uuid, flags, value) -> None:
        self.path = f"{chrc.path}/desc{index}"
        self.chrc = chrc
        self.uuid = uuid
        self.flags = flags
        self.value = bytes(value)
        super().__init__(bus, self.path)

    def get_path(self) -> dbus.ObjectPath:
        return dbus.ObjectPath(self.path)

    def properties(self) -> dict:
        return {GATT_DESC_IFACE: {
            "Characteristic": self.chrc.get_path(),
            "UUID": self.uuid,
            "Flags": dbus.Array(self.flags, signature="s"),
        }}

    @dbus.service.method(GATT_DESC_IFACE, in_signature="a{sv}", out_signature="ay")
    def ReadValue(self, options):
        _setup.touch(time.monotonic())
        return to_dbus_bytes(self.value[int(options.get("offset", 0)):])


class HidPeripheral:
    """The same layout as BleHidPeripheral on Windows: one HID service with keyboard (1, plus the
    LED output report), mouse (2), touch (3, plus the 256-byte feature 4) and pen (5), and a
    Battery service."""

    def __init__(self, bus: dbus.Bus, encrypt: bool) -> None:
        read = ["encrypt-read"] if encrypt else ["read"]
        write = ["encrypt-write"] if encrypt else ["write"]
        self.app = Application(bus)

        hid_service = Service(bus, 0, uuid16(0x1812))
        hid_service.characteristic(uuid16(0x2A4A), read, hid.HID_INFORMATION, "HID Information")
        hid_service.characteristic(uuid16(0x2A4B), read, hid.REPORT_MAP, "Report Map")
        control = hid_service.characteristic(uuid16(0x2A4C), ["write-without-response"], b"", "HID Control Point")
        control.on_write = lambda data: log("[hid ] control point: " + ("suspend" if data[:1] == b"\x00" else "exit suspend"))
        mode = hid_service.characteristic(uuid16(0x2A4E), read + ["write-without-response"], b"\x01", "Protocol Mode")
        mode.on_write = lambda data: log(f"[hid ] protocol mode -> {data.hex()}")

        def report(name, report_id, report_type, flags, value):
            chrc = hid_service.characteristic(uuid16(0x2A4D), flags, value, name)
            chrc.descriptor(uuid16(0x2908), read, bytes([report_id, report_type]))
            return chrc

        notify = read + ["notify"]
        self.keyboard = report("keyboard report", hid.KEYBOARD_REPORT_ID, hid.REPORT_TYPE_INPUT,
                               notify, hid.keyboard_report(0))
        leds = report("keyboard LEDs", hid.KEYBOARD_REPORT_ID, hid.REPORT_TYPE_OUTPUT,
                      read + write + ["write-without-response"], b"\x00")
        leds.on_write = self._leds
        self.mouse = report("mouse report", hid.MOUSE_REPORT_ID, hid.REPORT_TYPE_INPUT,
                            notify, hid.mouse_report(0, 0, 0))
        self.touch = report("touch report", hid.TOUCH_REPORT_ID, hid.REPORT_TYPE_INPUT,
                            notify, bytes(7))
        certificate = report("touch certificate", hid.TOUCH_CERTIFICATE_REPORT_ID, hid.REPORT_TYPE_FEATURE,
                             read + write, bytes(hid.TOUCH_CERTIFICATE_LENGTH))
        certificate.on_write = lambda data: None
        self.pen = report("pen report", hid.PEN_REPORT_ID, hid.REPORT_TYPE_INPUT, notify, bytes(7))
        self.app.add(hid_service)

        battery = Service(bus, 1, uuid16(0x180F))
        battery.characteristic(uuid16(0x2A19), ["read", "notify"], b"\x64", "Battery Level")
        self.app.add(battery)

        self.leds = 0

    def _leds(self, data: bytes) -> None:
        value = data[0] if data else 0
        if value != self.leds:
            self.leds = value
            log(f"[hid ] phone lock lamps: caps {'on' if value & hid.LED_CAPS_LOCK else 'off'}, "
                f"num {'on' if value & hid.LED_NUM_LOCK else 'off'}")

    @property
    def ready(self) -> bool:
        return self.keyboard.notifying or self.mouse.notifying


# --- Advertising and pairing ------------------------------------------------------------------


class Advertisement(dbus.service.Object):
    def __init__(self, bus: dbus.Bus, appearance: int) -> None:
        self.appearance = appearance
        super().__init__(bus, ADV_PATH)

    @dbus.service.method(PROPS_IFACE, in_signature="s", out_signature="a{sv}")
    def GetAll(self, interface):
        if interface != ADV_IFACE:
            raise InvalidArgs()
        return {
            "Type": "peripheral",
            "ServiceUUIDs": dbus.Array([uuid16(0x1812)], signature="s"),
            # Windows refuses to advertise an Appearance; BlueZ allows it, so the phone can show
            # a keyboard icon before it connects.
            "Appearance": dbus.UInt16(self.appearance),
            "Discoverable": dbus.Boolean(True),
            "Includes": dbus.Array(["local-name"], signature="s"),
        }

    @dbus.service.method(ADV_IFACE)
    def Release(self):
        log("[adv ] BlueZ released the advertisement")


class Agent(dbus.service.Object):
    """Just Works pairing. A keyboard with a passkey prompt can't be completed on Android, and
    NoInputNoOutput avoids it. New pairings are only accepted during the pairing window."""

    def __init__(self, bus: dbus.Bus, pair_seconds: int) -> None:
        self.until = time.monotonic() + pair_seconds
        super().__init__(bus, AGENT_PATH)

    def _check(self, what: str, device) -> None:
        if time.monotonic() > self.until:
            log(f"[pair] refused {what} from {device}: the pairing window has closed "
                "(restart with --pair-seconds to reopen it)")
            raise Rejected("pairing window closed")
        log(f"[pair] accepted {what} from {device}")

    @dbus.service.method(AGENT_IFACE)
    def Release(self):
        pass

    @dbus.service.method(AGENT_IFACE, in_signature="os")
    def AuthorizeService(self, device, uuid):
        log(f"[pair] {device} uses service {uuid}")

    @dbus.service.method(AGENT_IFACE, in_signature="o")
    def RequestAuthorization(self, device):
        self._check("pairing", device)

    @dbus.service.method(AGENT_IFACE, in_signature="ou")
    def RequestConfirmation(self, device, passkey):
        self._check(f"pairing with code {passkey:06d}", device)

    @dbus.service.method(AGENT_IFACE, in_signature="o", out_signature="s")
    def RequestPinCode(self, device):
        raise Rejected("no PIN with Just Works")

    @dbus.service.method(AGENT_IFACE, in_signature="o", out_signature="u")
    def RequestPasskey(self, device):
        raise Rejected("no passkey with Just Works")

    @dbus.service.method(AGENT_IFACE, in_signature="ouq")
    def DisplayPasskey(self, device, passkey, entered):
        log(f"[pair] passkey {passkey:06d} for {device}")

    @dbus.service.method(AGENT_IFACE, in_signature="os")
    def DisplayPinCode(self, device, pincode):
        log(f"[pair] PIN {pincode} for {device}")

    @dbus.service.method(AGENT_IFACE)
    def Cancel(self):
        log("[pair] pairing cancelled")


def find_adapter(bus: dbus.Bus, wanted: str | None):
    objects = dbus.Interface(bus.get_object(BLUEZ, "/"), OM_IFACE).GetManagedObjects()
    for path, ifaces in objects.items():
        if GATT_MANAGER_IFACE in ifaces and ADV_MANAGER_IFACE in ifaces:
            if wanted is None or path.endswith("/" + wanted):
                return path, ifaces[ADAPTER_IFACE], objects
    return None, None, objects


# --- Sending, with pacing ---------------------------------------------------------------------


class Sender:
    """One ordered queue of reports, sent one per tick. Motion is coalesced in MouseQueue until a
    tick is free; keys and button changes are queued in order and never dropped."""

    def __init__(self, peripheral: HidPeripheral, interval_ms: int) -> None:
        self.peripheral = peripheral
        self.keyboard = hid.KeyboardState()
        self.mouse = hid.MouseQueue()
        self.outbox: list[tuple[Characteristic, bytes]] = []
        self.sent = 0
        GLib.timeout_add(interval_ms, self._tick)

    def _drain_mouse(self) -> None:
        self.outbox.extend((self.peripheral.mouse, r) for r in self.mouse.drain())

    def key(self, code: int, pressed: bool) -> None:
        report = self.keyboard.press(code) if pressed else self.keyboard.release(code)
        if report is not None:
            self._drain_mouse()
            self.outbox.append((self.peripheral.keyboard, report))

    def raw_key(self, report: bytes) -> None:
        self._drain_mouse()
        self.outbox.append((self.peripheral.keyboard, report))

    def button(self, bit: int, pressed: bool) -> None:
        self.mouse.button(bit, pressed)
        self._drain_mouse()

    def move(self, dx: int = 0, dy: int = 0, wheel: int = 0) -> None:
        self.mouse.move(dx, dy, wheel)

    def release_all(self) -> None:
        """Queued after anything already waiting, so the phone sees presses before releases."""
        self._drain_mouse()
        if self.keyboard.any_held():
            self.outbox.append((self.peripheral.keyboard, self.keyboard.clear()))
        release = self.mouse.release_all()
        if release:
            self.outbox.append((self.peripheral.mouse, release))

    def flush_now(self) -> None:
        """On exit: send everything left immediately."""
        self._drain_mouse()
        for chrc, report in self.outbox:
            chrc.notify(report)
        self.outbox.clear()

    def _tick(self) -> bool:
        if self.outbox:
            chrc, report = self.outbox.pop(0)
        else:
            report = self.mouse.take()
            chrc = self.peripheral.mouse
        if report is not None:
            if chrc.notify(report):
                self.sent += 1
        return True


# --- Forwarding the PC's input ----------------------------------------------------------------


class Forwarder:
    LOCAL, PENDING_GRAB, PHONE = "local", "pending-grab", "phone"

    def __init__(self, sender: Sender, peripheral: HidPeripheral, args) -> None:
        import evdev  # imported here so the other commands work without it

        self.evdev = evdev
        self.ecodes = evdev.ecodes
        self.sender = sender
        self.peripheral = peripheral
        self.args = args
        self.switch = hid.SwitchDetector()
        self.state = self.LOCAL
        self.devices: dict[str, tuple[object, int, str]] = {}  # path -> (device, watch id, kind)
        self.pads: dict[str, dict] = {}
        self.grabbed: set[str] = set()
        self.rescan()
        GLib.timeout_add_seconds(2, self._rescan_tick)
        log("[fwd ] ready: press Ctrl+Alt+Q to give the keyboard and mouse to the phone; "
            "Ctrl+Alt+Q or a Ctrl+Alt tap brings them back")

    def _kind(self, dev) -> str | None:
        e = self.ecodes
        caps = dev.capabilities()
        keys = set(caps.get(e.EV_KEY, []))
        rel = set(caps.get(e.EV_REL, []))
        absolute = {code for code, _ in caps.get(e.EV_ABS, [])}
        props = set(dev.input_props())
        if e.INPUT_PROP_DIRECT in props:
            return None  # touchscreens and pens stay with GNOME in this spike
        if e.ABS_MT_POSITION_X in absolute and e.BTN_TOOL_FINGER in keys:
            return "touchpad"
        if e.REL_X in rel and e.BTN_LEFT in keys:
            return "mouse"
        if e.KEY_A in keys and e.KEY_SPACE in keys:
            return "keyboard"
        return None

    def rescan(self) -> None:
        for path in self.evdev.list_devices():
            if path in self.devices:
                continue
            try:
                dev = self.evdev.InputDevice(path)
            except OSError as exc:
                log(f"[fwd ] can't open {path}: {exc}. See linux/README.md for input access.")
                continue
            kind = self._kind(dev)
            if kind is None:
                dev.close()
                continue
            watch = GLib.io_add_watch(dev.fd, GLib.IO_IN | GLib.IO_ERR | GLib.IO_HUP, self._readable, path)
            self.devices[path] = (dev, watch, kind)
            if kind == "touchpad":
                ax = dict(dev.capabilities()[self.ecodes.EV_ABS])
                rx = ax.get(self.ecodes.ABS_X)
                ry = ax.get(self.ecodes.ABS_Y)
                self.pads[path] = {
                    "pad": hid.TouchpadTranslator(rx.resolution if rx else 0, ry.resolution if ry else 0,
                                                  counts_per_mm=self.args.touchpad_speed,
                                                  natural_scroll=not self.args.no_natural_scroll),
                    "x": None, "y": None, "fingers": 0, "touching": False, "moved": False,
                }
            log(f"[fwd ] using {kind}: {dev.name} ({path})")
            if self.state == self.PHONE:
                self._grab(path)

    def _rescan_tick(self) -> bool:
        self.rescan()
        return True

    def _drop(self, path: str) -> None:
        dev, watch, kind = self.devices.pop(path)
        GLib.source_remove(watch)
        self.grabbed.discard(path)
        self.pads.pop(path, None)
        try:
            dev.close()
        except OSError:
            pass
        log(f"[fwd ] {kind} removed: {path}")

    def _grab(self, path: str) -> None:
        dev = self.devices[path][0]
        try:
            dev.grab()
            self.grabbed.add(path)
        except OSError as exc:
            log(f"[fwd ] could not grab {dev.name}: {exc}")

    def _ungrab_all(self) -> None:
        for path in list(self.grabbed):
            try:
                self.devices[path][0].ungrab()
            except OSError:
                pass
        self.grabbed.clear()

    def _anything_held(self) -> bool:
        for dev, _, _ in self.devices.values():
            try:
                if dev.active_keys():
                    return True
            except OSError:
                pass
        return False

    # Switching ----------------------------------------------------------------------------

    def to_phone(self) -> None:
        if not self.peripheral.ready:
            log("[fwd ] no phone has subscribed yet: tap Connect for this PC on the phone first")
            return
        self.state = self.PENDING_GRAB
        self._try_grab()

    def _try_grab(self) -> None:
        # Grab only once every key is up, or GNOME never sees the hotkey's releases and keeps
        # Ctrl and Alt stuck down.
        if self.state != self.PENDING_GRAB or self._anything_held():
            return
        for path in self.devices:
            self._grab(path)
        self.state = self.PHONE
        log("[fwd ] the phone has the keyboard and mouse")

    def to_local(self, why: str) -> None:
        if self.state == self.LOCAL:
            return
        self.sender.release_all()
        self._ungrab_all()
        self.state = self.LOCAL
        log(f"[fwd ] back to this PC ({why})")

    def stop(self) -> None:
        self.to_local("stopping")

    # Events -------------------------------------------------------------------------------

    def _readable(self, fd, condition, path) -> bool:
        if path not in self.devices:
            return False
        dev, _, kind = self.devices[path]
        try:
            events = list(dev.read())
        except (OSError, BlockingIOError) as exc:
            if getattr(exc, "errno", None) == 11:  # EAGAIN
                return True
            self._drop(path)
            return False
        for event in events:
            self._event(path, kind, event)
        return True

    def _event(self, path: str, kind: str, ev) -> None:
        e = self.ecodes
        if ev.type == e.EV_KEY and ev.value in (0, 1) and kind == "keyboard":
            action = self.switch.key(ev.code, ev.value == 1)
            # The hotkey's own Q never reaches the phone; its Ctrl and Alt are released below.
            if self.state == self.PHONE and action != hid.SwitchDetector.TOGGLE:
                self.sender.key(ev.code, ev.value == 1)
            if action == hid.SwitchDetector.TOGGLE:
                if self.state == self.LOCAL:
                    self.to_phone()
                else:
                    self.to_local("hotkey")
            elif action == hid.SwitchDetector.RETURN and self.state == self.PHONE:
                self.to_local("Ctrl+Alt tap")
            if ev.value == 0:
                self._try_grab()
            return

        if kind == "touchpad":
            self._touchpad(path, ev)
            return

        if ev.type == e.EV_KEY and ev.value in (0, 1):
            if ev.value == 0:
                self._try_grab()
            if self.state != self.PHONE:
                return
            bit = {e.BTN_LEFT: hid.MOUSE_LEFT, e.BTN_RIGHT: hid.MOUSE_RIGHT, e.BTN_MIDDLE: hid.MOUSE_MIDDLE}.get(ev.code)
            if bit:
                self.sender.button(bit, ev.value == 1)
        elif ev.type == e.EV_REL and self.state == self.PHONE:
            if ev.code == e.REL_X:
                self.sender.move(dx=ev.value)
            elif ev.code == e.REL_Y:
                self.sender.move(dy=ev.value)
            elif ev.code == e.REL_WHEEL:
                self.sender.move(wheel=ev.value)

    def _touchpad(self, path: str, ev) -> None:
        e = self.ecodes
        s = self.pads[path]
        pad: hid.TouchpadTranslator = s["pad"]
        fingers = {e.BTN_TOOL_FINGER: 1, e.BTN_TOOL_DOUBLETAP: 2, e.BTN_TOOL_TRIPLETAP: 3,
                   e.BTN_TOOL_QUADTAP: 4, e.BTN_TOOL_QUINTTAP: 5}
        if ev.type == e.EV_KEY:
            if ev.value == 0:
                self._try_grab()
            if ev.code in fingers:
                if ev.value == 1:
                    s["fingers"] = fingers[ev.code]
                elif s["fingers"] == fingers[ev.code]:
                    s["fingers"] = 0
            elif ev.code == e.BTN_TOUCH:
                now = time.monotonic()
                if ev.value == 1:
                    pad.touch_down(now)
                else:
                    tap = pad.touch_up(now)
                    if tap and self.state == self.PHONE:
                        self.sender.button(tap, True)
                        self.sender.button(tap, False)
            elif ev.code == e.BTN_LEFT and self.state == self.PHONE:
                # A clickpad press with two fingers down is a right click, as in GNOME.
                bit = hid.MOUSE_RIGHT if s["fingers"] >= 2 and ev.value == 1 else hid.MOUSE_LEFT
                if ev.value == 1:
                    s["click"] = bit
                self.sender.button(s.get("click", bit), ev.value == 1)
        elif ev.type == e.EV_ABS:
            if ev.code == e.ABS_X:
                s["x"] = ev.value
            elif ev.code == e.ABS_Y:
                s["y"] = ev.value
        elif ev.type == e.EV_SYN and s["x"] is not None and s["y"] is not None:
            pad.fingers(s["fingers"])
            if s["fingers"] == 1:
                dx, dy = pad.position(s["x"], s["y"])
                if self.state == self.PHONE and (dx or dy):
                    self.sender.move(dx, dy)
            elif s["fingers"] == 2:
                steps = pad.scroll(s["x"], s["y"])
                if self.state == self.PHONE and steps:
                    self.sender.move(wheel=steps)


# --- Main -------------------------------------------------------------------------------------


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("command", nargs="?", default="forward", choices=["serve", "mouse-test", "type", "forward"])
    parser.add_argument("text", nargs="?", default="Hello from PhoneDeck on Linux")
    parser.add_argument("--adapter", help="adapter name, such as hci0 (default: the first LE adapter)")
    parser.add_argument("--interval-ms", type=int, default=15,
                        help="minimum time between reports (default 15; try 30 if motion stutters)")
    parser.add_argument("--pair-seconds", type=int, default=180,
                        help="accept new pairings for this long after start (default 180)")
    parser.add_argument("--no-encryption", action="store_true",
                        help="serve reports without encryption (diagnostics only; HOGP requires it)")
    parser.add_argument("--appearance", type=lambda v: int(v, 0), default=APPEARANCE_KEYBOARD,
                        help="GAP Appearance to advertise (default 0x03C1, keyboard)")
    parser.add_argument("--touchpad-speed", type=float, default=6.0, help="mouse counts per mm of touchpad travel")
    parser.add_argument("--no-natural-scroll", action="store_true", help="traditional two-finger scroll direction")
    args = parser.parse_args()

    dbus.mainloop.glib.DBusGMainLoop(set_as_default=True)
    bus = dbus.SystemBus()
    loop = GLib.MainLoop()

    adapter_path, adapter, objects = find_adapter(bus, args.adapter)
    if adapter_path is None:
        log("No Bluetooth adapter with LE advertising and GATT server support was found.")
        log("Run linux/spike/check-adapter.sh and include its output when reporting this.")
        return 2
    log(f"[bt  ] adapter {adapter_path}: {adapter.get('Name')} {adapter.get('Address')}")
    if not adapter.get("Powered"):
        log("[bt  ] the adapter is off. Turn Bluetooth on in GNOME Settings, then run this again.")
        return 2
    if not adapter.get("Pairable"):
        log("[bt  ] the adapter is not pairable: new phones can't pair. "
            "`bluetoothctl pairable on` allows it (already-paired phones still work).")

    peripheral = HidPeripheral(bus, encrypt=not args.no_encryption)
    sender = Sender(peripheral, args.interval_ms)
    agent = Agent(bus, args.pair_seconds)
    advertisement = Advertisement(bus, args.appearance)
    gatt = dbus.Interface(bus.get_object(BLUEZ, adapter_path), GATT_MANAGER_IFACE)
    adverts = dbus.Interface(bus.get_object(BLUEZ, adapter_path), ADV_MANAGER_IFACE)
    agents = dbus.Interface(bus.get_object(BLUEZ, "/org/bluez"), AGENT_MANAGER_IFACE)

    agents.RegisterAgent(AGENT_PATH, "NoInputNoOutput")
    try:
        agents.RequestDefaultAgent(AGENT_PATH)
    except dbus.exceptions.DBusException as exc:
        log(f"[pair] could not become the default agent ({exc.get_dbus_name()}); GNOME may handle pairing prompts")

    def fail(what):
        def handler(error):
            log(f"[bt  ] {what} failed: {error}")
            loop.quit()
        return handler

    def advertise():
        adverts.RegisterAdvertisement(ADV_PATH, {},
                                      reply_handler=lambda: log("[adv ] advertising as a keyboard; "
                                                                "pair from the phone's Bluetooth settings"),
                                      error_handler=fail("RegisterAdvertisement"))
        return False

    # Register the GATT database first and advertise half a second later, so a phone that
    # connects at once finds the HID service (bt-keyboard-adapter's finding).
    gatt.RegisterApplication(APP_PATH, {},
                             reply_handler=lambda: (log("[gatt] HID service registered"),
                                                    GLib.timeout_add(500, advertise)),
                             error_handler=fail("RegisterApplication"))

    # Log every connection change; leave the phone on any disconnect while it has control.
    forwarder: Forwarder | None = None

    def device_changed(interface, changed, invalidated, path=None):
        if interface != DEVICE_IFACE:
            return
        if "Connected" in changed:
            log(f"[bt  ] {path} {'connected' if changed['Connected'] else 'disconnected'}")
            if not changed["Connected"] and forwarder:
                forwarder.to_local("phone disconnected")
        if "Paired" in changed and changed["Paired"]:
            log(f"[bt  ] {path} paired. If keys don't arrive, forget the PC on the phone and pair again.")

    bus.add_signal_receiver(device_changed, dbus_interface=PROPS_IFACE, signal_name="PropertiesChanged",
                            arg0=DEVICE_IFACE, path_keyword="path")

    started = {"done": False}

    def on_ready(subscribed: bool) -> None:
        if not subscribed:
            if forwarder:
                forwarder.to_local("phone unsubscribed")
            return
        if started["done"]:
            return
        started["done"] = True
        if args.command in ("mouse-test", "type"):
            GLib.timeout_add(100, start_when_set_up)

    peripheral.keyboard.on_notify_change = on_ready
    peripheral.mouse.on_notify_change = on_ready

    def start_when_set_up() -> bool:
        if not peripheral.ready:
            started["done"] = False  # it left during setup: start over when it comes back
            return False
        if not _setup.over(time.monotonic()):
            return True
        log("[test] the phone has finished setting up")
        if args.command == "mouse-test":
            start_mouse_test()
        else:
            threading.Thread(target=confirm_and_type, daemon=True).start()
        return False

    def start_mouse_test() -> None:
        log("[test] moving the phone's pointer in a square, four times")
        for _ in range(4):
            for dx, dy in ((1, 0), (0, 1), (-1, 0), (0, -1)):
                for _ in range(20):
                    sender.move(dx * 10, dy * 10)
                    sender.outbox.extend((peripheral.mouse, r) for r in sender.mouse.drain())

    def confirm_and_type() -> None:
        # CLAUDE.md: never send keys unless a text field on the phone has focus, because
        # unfocused keys act as phone shortcuts.
        answer = input("\nIs a text field focused on the phone? Type yes to send the text: ").strip().lower()
        if answer != "yes":
            log("[test] not sending any keys")
            return

        def send() -> bool:
            if not peripheral.keyboard.notifying:
                log("[test] the phone is no longer subscribed to the keyboard: nothing sent")
                return False
            for c in args.text:
                mapped = hid.char_to_key(c)
                if mapped is None:
                    log(f"[test] skipping {c!r}: not on a US keyboard")
                    continue
                usage, mods = mapped
                sender.raw_key(hid.keyboard_report(mods, [usage]))
                sender.raw_key(hid.keyboard_report(0))
            log(f"[test] queued {len(args.text)} characters")
            return False

        GLib.idle_add(send)

    if args.command == "forward":
        try:
            forwarder = Forwarder(sender, peripheral, args)
        except ImportError:
            log("python3-evdev is missing. On Fedora: sudo dnf install python3-evdev")
            return 2
    elif args.command == "serve":
        log("[test] serve: advertising and logging only; nothing will be sent")

    def shutdown(*_):
        log("stopping: releasing held keys and buttons")
        if forwarder:
            forwarder.stop()
        sender.flush_now()
        for call in (lambda: adverts.UnregisterAdvertisement(ADV_PATH),
                     lambda: gatt.UnregisterApplication(APP_PATH),
                     lambda: agents.UnregisterAgent(AGENT_PATH)):
            try:
                call()
            except dbus.exceptions.DBusException:
                pass
        loop.quit()
        return False

    GLib.unix_signal_add(GLib.PRIORITY_HIGH, signal.SIGINT, shutdown)
    GLib.unix_signal_add(GLib.PRIORITY_HIGH, signal.SIGTERM, shutdown)

    log(f"PhoneDeck Linux spike: {args.command}. Ctrl+C here stops it.")
    if os.geteuid() == 0 and args.command == "forward":
        log("running as root: fine for this spike; the real service will use a udev rule instead")
    loop.run()
    log(f"sent {sender.sent} reports")
    return 0


if __name__ == "__main__":
    sys.exit(main())
