"""Stands in for bluetoothd and the phone on a private bus, for test_service.py.

Publishes one adapter and one phone. Once the service has registered, `Connect` plays a phone that
connects, reads the report map in pieces and subscribes; every report it receives is kept.
"""

import json
import sys

import dbus
import dbus.service
from dbus.mainloop.glib import DBusGMainLoop
from gi.repository import GLib

ADAPTER, PHONE = "/org/bluez/hci0", "/org/bluez/hci0/dev_00"
PROPS = "org.freedesktop.DBus.Properties"
OM = "org.freedesktop.DBus.ObjectManager"
CHRC = "org.bluez.GattCharacteristic1"


class Object(dbus.service.Object):
    def __init__(self, bus, path, props):
        super().__init__(bus, path)
        self.props = props

    @dbus.service.method(PROPS, in_signature="ss", out_signature="v")
    def Get(self, iface, name):
        return self.props[iface][name]

    @dbus.service.method(PROPS, in_signature="ssv")
    def Set(self, iface, name, value):
        self.change(iface, name, value)

    @dbus.service.signal(PROPS, signature="sa{sv}as")
    def PropertiesChanged(self, iface, changed, invalidated):
        pass

    def change(self, iface, name, value):
        self.props[iface][name] = value
        self.PropertiesChanged(iface, {name: value}, [])


class Device(Object):
    disconnects = 0

    @dbus.service.method("org.bluez.Device1")
    def Disconnect(self):
        self.disconnects += 1
        self.change("org.bluez.Bearer.LE1", "Connected", False)
        self.change("org.bluez.Device1", "Connected", False)


class Adapter(Object):
    sender = None
    app = adv = agent = None
    on_air = False

    @dbus.service.method("org.bluez.GattManager1", in_signature="oa{sv}", sender_keyword="sender")
    def RegisterApplication(self, path, options, sender):
        self.sender, self.app = sender, path

    @dbus.service.method("org.bluez.GattManager1", in_signature="o")
    def UnregisterApplication(self, path):
        self.app = None

    @dbus.service.method("org.bluez.LEAdvertisingManager1", in_signature="oa{sv}")
    def RegisterAdvertisement(self, path, options):
        if self.adv:
            raise dbus.DBusException("Already Exists", name="org.bluez.Error.AlreadyExists")
        self.adv, self.on_air = path, True

    @dbus.service.method("org.bluez.LEAdvertisingManager1", in_signature="o")
    def UnregisterAdvertisement(self, path):
        self.adv, self.on_air = None, False


class Root(dbus.service.Object):
    def __init__(self, bus, adapter, phone):
        super().__init__(bus, "/")
        self.bus, self.adapter, self.phone = bus, adapter, phone
        self.reports, self.chrcs = [], {}
        bus.add_signal_receiver(self.report, "PropertiesChanged", PROPS, arg0=CHRC, path_keyword="path")

    def report(self, iface, changed, invalidated, path=None):
        if "Value" in changed and path in self.chrcs:
            self.reports.append([self.chrcs[path], bytes(changed["Value"]).hex()])

    @dbus.service.method(OM, out_signature="a{oa{sa{sv}}}")
    def GetManagedObjects(self):
        return {ADAPTER: self.adapter.props, PHONE: self.phone.props}

    def call(self, path, iface, method, *args):
        return self.bus.get_object(self.adapter.sender, path, introspect=False).get_dbus_method(method, iface)(*args)

    @dbus.service.method("test.Phone", out_signature="s")
    def Connect(self):
        """Discovers everything as a phone does, subscribes, and returns what it found."""
        objects = self.call(self.adapter.app, OM, "GetManagedObjects")
        advert = self.call(self.adapter.adv, PROPS, "GetAll", "org.bluez.LEAdvertisement1")
        found = {"services": [], "reports": {}, "advert": {"uuids": [str(u) for u in advert["ServiceUUIDs"]], "appearance": int(advert["Appearance"])}}
        references = {}
        for path, ifaces in objects.items():
            if "org.bluez.GattService1" in ifaces:
                found["services"].append(str(ifaces["org.bluez.GattService1"]["UUID"])[4:8])
            if "org.bluez.GattDescriptor1" in ifaces:
                reference = bytes(self.call(path, "org.bluez.GattDescriptor1", "ReadValue", dbus.Dictionary({}, signature="sv")))
                references[str(ifaces["org.bluez.GattDescriptor1"]["Characteristic"])] = reference
        subscribe = []
        for path, ifaces in objects.items():
            if CHRC not in ifaces:
                continue
            uuid, flags = str(ifaces[CHRC]["UUID"])[4:8], [str(f) for f in ifaces[CHRC]["Flags"]]
            if uuid == "2a4b":
                data = b""
                while True:
                    part = bytes(self.call(path, CHRC, "ReadValue", dbus.Dictionary({"offset": dbus.UInt16(len(data))}, signature="sv")))[:22]
                    data += part
                    if len(part) < 22:
                        break
                found["map"] = data.hex()
            if path in references:
                found["reports"][references[path].hex()] = flags
                if "notify" in flags:
                    subscribe.append((str(path), references[path][0]))
                elif references[path] == b"\x01\x02":
                    self.lamps = path
        self.phone.change("org.bluez.Device1", "Connected", True)
        self.phone.change("org.bluez.Bearer.LE1", "Connected", True)
        for path, number in subscribe:
            self.chrcs[path] = number
            self.call(path, CHRC, "StartNotify")
        self.SetLamps(1)
        return json.dumps(found)

    @dbus.service.method("test.Phone", out_signature="i")
    def ConnectSilently(self):
        """Back on the link, sure it is still subscribed, so it asks for nothing. Returns how
        often the PC dropped it so far."""
        self.phone.change("org.bluez.Device1", "Connected", True)
        self.phone.change("org.bluez.Bearer.LE1", "Connected", True)
        return self.phone.disconnects

    @dbus.service.method("test.Phone", out_signature="i")
    def Disconnects(self):
        return self.phone.disconnects

    @dbus.service.method("test.Phone", in_signature="y")
    def SetLamps(self, value):
        self.call(self.lamps, CHRC, "WriteValue", dbus.Array([dbus.Byte(value)], signature="y"),
                  dbus.Dictionary({"device": dbus.ObjectPath(PHONE)}, signature="sv"))

    @dbus.service.method("test.Phone")
    def DropLe(self):
        """Only the LE link goes: the phone stays connected for audio."""
        self.phone.change("org.bluez.Bearer.LE1", "Connected", False)

    @dbus.service.method("test.Phone", in_signature="b")
    def Power(self, on):
        # BlueZ keeps the registration while the radio is off (seen on 5.88, 2026-12-21), so
        # registering again fails until it is taken back.
        if not on:
            self.adapter.on_air = False
        self.adapter.change("org.bluez.Adapter1", "Powered", on)

    @dbus.service.method("test.Phone", out_signature="s")
    def Take(self):
        reports, self.reports = self.reports, []
        return json.dumps(reports)

    @dbus.service.method("test.Phone", out_signature="s")
    def State(self):
        return json.dumps({"app": bool(self.adapter.app), "advert": self.adapter.on_air, "agent": bool(self.agents.agent),
                           "pairable": bool(self.adapter.props["org.bluez.Adapter1"]["Pairable"])})


class Agents(dbus.service.Object):
    agent = None

    @dbus.service.method("org.bluez.AgentManager1", in_signature="os")
    def RegisterAgent(self, path, capability):
        self.agent = path

    @dbus.service.method("org.bluez.AgentManager1", in_signature="o")
    def RequestDefaultAgent(self, path):
        pass

    @dbus.service.method("org.bluez.AgentManager1", in_signature="o")
    def UnregisterAgent(self, path):
        self.agent = None


DBusGMainLoop(set_as_default=True)
bus = dbus.SessionBus()
adapter = Adapter(bus, ADAPTER, {
    "org.bluez.Adapter1": dbus.Dictionary({"Powered": True, "Pairable": False}, signature="sv"),
    "org.bluez.GattManager1": dbus.Dictionary({}, signature="sv"),
    "org.bluez.LEAdvertisingManager1": dbus.Dictionary({}, signature="sv")})
phone = Device(bus, PHONE, {
    "org.bluez.Device1": dbus.Dictionary({"Alias": "Test phone", "Paired": True, "Connected": False}, signature="sv"),
    "org.bluez.Bearer.LE1": dbus.Dictionary({"Connected": False, "Role": "central"}, signature="sv")})
root = Root(bus, adapter, phone)
root.agents = Agents(bus, "/org/bluez")
name = dbus.service.BusName("org.bluez", bus)
print("ready", flush=True)
GLib.MainLoop().run()
