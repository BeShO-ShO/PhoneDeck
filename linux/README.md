# PhoneDeck on Linux

This folder is where the Linux port starts. The target is **Fedora 45 with GNOME on Wayland, on
the Surface Go 3**. The capture-device and keyboard-and-mouse-only modes come first. The
wireless cast waits, because Linux has no reliable Miracast receiver.

The full plan, with the architecture and the phases, is in the
[Linux plan doc](https://claude.ai/artifact/HoeJBBhWbMyhnPFJNqm4ZB). In short:

1. **Bluetooth spike** (this folder, now): prove that BlueZ can be PhoneDeck's HID keyboard and
   mouse for the phone, and use it day to day with DeX on a separate monitor.
2. **Make Core portable**: interfaces around the few Windows calls, `EvdevKeyMap` (done), and Core
   tests on Linux in CI (done for the tests that don't need Windows).
3. **Linux service in C#**: BlueZ peripheral, evdev capture, a `systemd --user` unit.
4. **GTK 4 app and capture viewer**: GStreamer viewer, touch and pen from the window.
5. **Packaging**: GNOME Shell extension, udev rule, RPM, a step in the surface-go3-fedora setup.

Decided so far: own code (ideas borrowed with credit, not a fork), Surface Go 3 only, wireless
later, the Linux code lives in this repository, and installation is a script and an RPM rather
than Flatpak.

## The spike

`spike/phonedeck_spike.py` makes the PC a Bluetooth LE HID device with **exactly the Windows GATT
layout and report map**: keyboard with the lock-lamp report, mouse, touch with its feature
report, pen, and a Battery service. A test fails if the report map drifts from
`HidDescriptors.ReportMapValue`, because phones cache it at pairing.

| Command | What it does |
| --- | --- |
| `serve` | Advertises and logs. Sends nothing. |
| `mouse-test` | Once the phone subscribes, moves its pointer in a square four times. |
| `type "text"` | Asks you to confirm a text field on the phone has focus, then types the text. |
| `forward` (default) | **Ctrl+Alt+Q** gives the keyboard, mouse and Type Cover touchpad to the phone. **Ctrl+Alt+Q** again, or a **Ctrl+Alt tap**, brings them back. |

In `forward`, the devices are grabbed (EVIOCGRAB), so GNOME stops seeing them while the phone
has control. Keys held at the switch are released on the phone, a phone disconnect returns
control to the PC, and Ctrl+C in the terminal releases everything. The touchpad supports one-finger
motion, two-finger scroll (natural by default), tap to click, two-finger tap or click for a right
click.

Useful options: `--interval-ms 30` if motion stutters or reports are dropped,
`--touchpad-speed 8` for a faster touchpad, `--no-natural-scroll`, `--pair-seconds 300` for a
longer pairing window. `--help` lists them all.

## Testing on the Surface Go 3

### 1. Get the code

```bash
git clone https://github.com/BeShO-ShO/PhoneDeck.git ~/PhoneDeck
cd ~/PhoneDeck
git checkout claude/project-thread-7db5l2   # until the pull request is merged
```

### 2. Install what the spike needs

```bash
sudo dnf install bluez python3-dbus python3-gobject python3-evdev
```

### 3. Check the radio

```bash
linux/spike/check-adapter.sh
```

Every line should say `[ok]`, apart from the input-devices warning. The spike needs no `sudo` when
the last line says `this user can read input devices` (for example, if you are in the `input`
group). Otherwise put `sudo` before the command in step 8. If `btmgmt` needs root, run
`sudo btmgmt info` and check that **supported settings** include `le` and `advertising`.

### 4. Prepare the phone

**Forget this PC on the phone first.** Windows and Fedora share the radio's address but keep
different pairing keys, so a phone paired with Windows PhoneDeck fails to connect to Fedora,
and the other way round. See [Dual boot](#dual-boot-and-pairing) below.

### 5. Pair and watch

```bash
python3 linux/spike/phonedeck_spike.py serve 2>&1 | tee -i ~/phonedeck-spike.log
```

Within 3 minutes, pair from the phone's Bluetooth settings (the PC shows with a keyboard icon).
Good signs in the log:

- `[gatt] HID service registered` and `[adv ] advertising as a keyboard`
- `[pair] accepted pairing` and `[bt  ] ... paired`
- `[read] Report Map`, then `[subs] phone subscribed to keyboard report` (and mouse, touch, pen)
- `[hid ] phone lock lamps: ...` when the phone writes its Caps Lock and Num Lock state

On the phone, in the PC's Bluetooth details, leave only **Input device** on.

Stop it with Ctrl+C. `tee -i` keeps the log running through the Ctrl+C, so it includes the
clean-up. Keep the log outside the repository: it contains Bluetooth addresses.

### 6. Pointer test

```bash
python3 linux/spike/phonedeck_spike.py mouse-test
```

Tap **Connect** on the phone if it doesn't reconnect by itself. The pointer should trace a square
four times. Note whether it's smooth or jumpy.

### 7. Typing test

Open a text field on the phone (Keep, Messages) and tap into it so it has focus. Then:

```bash
python3 linux/spike/phonedeck_spike.py type "Hello from Fedora"
```

The question appears once the phone has finished setting up, a few seconds after it connects.
Type `yes` when asked. Without a focused text field, keys act as phone shortcuts, so the spike
always asks first.

### 8. Daily use: keyboard and mouse only

Start DeX on a monitor (or open the phone's own screen), then:

```bash
python3 linux/spike/phonedeck_spike.py
```

Press **Ctrl+Alt+Q** to control the phone, and **Ctrl+Alt** (tap) or **Ctrl+Alt+Q** to come
back.

### What to report back

- The `check-adapter.sh` output.
- Which of the good signs above appeared, and how pairing went on the phone.
- How the pointer feels at the default 15 ms, and at `--interval-ms 30` if 15 stutters.
- Whether typing, Caps Lock, shortcuts (Ctrl+C, Alt+Tab in DeX) and the touchpad work.
- Whether the phone reconnects after you stop and start the spike (DEVELOPMENT.md documents an
  Android reconnect problem when the Windows provider restarts; BlueZ may avoid it).

If something fails, a Bluetooth capture helps a lot:
`sudo btmon -w ~/phonedeck.btsnoop` in a second terminal while you repeat the step. Keep captures
out of the repository (`*.btsnoop` is ignored).

## Dual boot and pairing

The phone keeps one set of keys for the PC's address, and only the OS that created them can
connect. For now, pair on Fedora for these tests and re-pair with Windows PhoneDeck when you go
back. Copying the LE keys from the Windows registry into `/var/lib/bluetooth` would let one pairing
work in both. [bt-keys-sync](https://github.com/KeyofBlueS/bt-keys-sync) does this for classic
Bluetooth but not yet for LE, so this needs a small helper of our own later; the
[Arch wiki](https://wiki.archlinux.org/title/Bluetooth) describes the manual
steps.

## Running the tests

```bash
python3 -m pytest linux/spike
```

To run the Core tests too, use the `dotnet test` command from
[linux.yml](../.github/workflows/linux.yml) with the .NET 8 SDK. Fedora 45 has only OpenSSL 4, which
.NET 8 doesn't look for (`No usable version of libssl was found`), so first run
`export CLR_OPENSSL_VERSION_OVERRIDE=4`.

The `linux` GitHub workflow runs these and the Core tests that don't need Windows, on every push.

## Credits

Ideas borrowed with thanks, both MIT:

- [BlueShift](https://github.com/uckix/blueshift) by uckix: grabbing evdev devices to make a
  Wayland PC a Bluetooth LE keyboard-and-mouse switch.
- [bt-keyboard-adapter](https://github.com/gwyntel/bt-keyboard-adapter) by gwyntel: Just Works
  pairing for Android, registering the GATT service before advertising, and pacing notifications
  so BlueZ doesn't drop them.
