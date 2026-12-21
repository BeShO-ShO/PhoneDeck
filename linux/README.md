# PhoneDeck on Linux

The target is **Fedora 45 with GNOME on Wayland, on the Surface Go 3**. It covers the
capture-device and keyboard-and-mouse-only modes. The wireless cast waits, because Linux has no
reliable Miracast receiver.

| Part | Where | State |
| --- | --- | --- |
| Shared logic | `src/PhoneDeck.Core` | The same code as on Windows: reports, key map, touch, pen, hotkeys |
| Background service | `src/PhoneDeck.Linux.Service` | Works with a Galaxy S26 Ultra: pairing, keyboard, mouse, touch, reconnecting by itself |
| App and viewer | `src/PhoneDeck.Linux.App` | Works with a MacroSilicon MS2130 USB 3 dongle at 1080p60. **Pen and sound not yet tried** |
| Install script | `linux/install.sh` | Works |
| RPM | `linux/build-rpm.sh` | Works on the Surface Go 3, installed with `dnf` and from Software |
| Spike | `linux/spike` | Works with a Galaxy S26 Ultra; kept to compare against |

The architecture is in the [Linux plan doc](https://claude.ai/artifact/HoeJBBhWbMyhnPFJNqm4ZB).

## Install

From a release's RPM, for everyone on the PC: double-click it, or run
`sudo dnf install ./phonedeck-*.rpm`. It starts at the next sign-in, or when you open PhoneDeck. It
includes the udev rule described below. If you used the script before, run
`linux/install.sh --uninstall` first, because your own copy is used before the RPM's. Settings stay,
and the phone stays paired.

The RPM isn't signed and isn't from Fedora, so Software calls it unsafe. If PhoneDeck then isn't in
Software's installed list, restart Software: `gnome-software --quit`, then open it again.

Updating restarts the service if it is running. In 1.8.0 that didn't happen when Software did the
update, and removing PhoneDeck in Software left it running: there, sign out and back in.

For the least delay and processor use, install `intel-media-driver` from
[RPM Fusion](https://rpmfusion.org) (nonfree). Fedora's own Intel driver can't convert the picture's
colours, so without RPM Fusion's the viewer works on the processor.

`linux/build-rpm.sh` builds that RPM from the committed code into `artifacts/`.

From the source, for you only:

```bash
sudo dnf install bluez dotnet-sdk-10.0 gstreamer1-plugin-gtk4 gstreamer1-plugins-good \
    gstreamer1-plugins-bad-free pulseaudio-utils
linux/install.sh
```

The script builds PhoneDeck, installs it under `~/.local`, and starts the service now and at
every sign-in. If PhoneDeck can't read the keyboard yet, it prints the commands that add the udev
rule. With that rule, **every program you run can read the keyboard**, not only PhoneDeck.
`linux/install.sh --uninstall` removes PhoneDeck again.

Open **PhoneDeck** from the app grid, press **Pair**, and choose this PC in the phone's Bluetooth
settings. Then **Launch DeX** shows the phone's screen and gives it the keyboard and mouse.
Closing the window leaves the service running, so the hotkey keeps working.

Stop the spike before starting the service. Only one of them can be the phone's keyboard.

## The service

It holds the Bluetooth connection, reads the keyboard, mouse and touchpad, and answers on the
session bus as `io.github.beshosho.PhoneDeck.Service`. Settings are in
`~/.config/phonedeck/settings.json`. The app uses the same bus, and so do these commands:

| `phonedeck-service` | What it does |
| --- | --- |
| `status`, `log` | Shows the connection and what happened |
| `phone`, `pc`, `toggle` | Moves control |
| `pair` | Lets a new phone pair for a few minutes |
| `back`, `home`, `recents`, `split` | Android navigation |
| `type "text"` | Types on the phone. Without a focused text field, the keys act as shortcuts |

If the phone won't connect, or it shows as connected but the keyboard and mouse don't work, open
the arrow beside **Pair** on the app's Home page and choose **Restart Bluetooth service**, or run
`systemctl --user restart phonedeck`. It restarts only PhoneDeck's service, keeps the pairing, and
needs no password. The phone can take up to a minute to reconnect.

The phone collects mouse movements at a rate it chooses itself, for a Galaxy S26 Ultra every 47.5 ms.
Two seconds after it settles, `phonedeck-fast-link` asks for 11.25 to 15 ms, as the Windows version
does. A phone that keeps refusing is asked five times per connection, then left alone. The kernel
only takes that request from a program with `CAP_NET_RAW`, so it is a small program of its own with
that one capability, which the RPM sets; `install.sh` leaves it out. It runs only while the service
does. `journalctl --user -u phonedeck-fast-link` shows the rate, and `linux/fast-link/test.sh`
tests it. A faster rate can use a little more battery on both devices.

## The viewer

It reads the USB capture device with GStreamer, decodes JPEG on the GPU, and falls back to the
processor if the GPU refuses the stream. If blacks look crushed or colours too strong, choose
**Full** under Settings → Black and white levels; the MS2130 needs it.

Touch and pen on the picture go to the phone. Touching beside the picture, or bringing another
window forward, returns the keyboard and mouse to this PC. F11 switches full screen, which has the
least delay: there the frames go to the screen without being drawn again.

If frames stop arriving, the viewer restarts the picture by itself and logs where they stopped
(`journalctl --user | grep viewer:`). It can't tell when the capture device sends black frames
because it lost the phone. With an MS2130 and a Galaxy S26 Ultra that happens when a charger is
plugged into or pulled out of the capture device while DeX is open. Plug it in before connecting the
phone; if the picture stays black, reconnect the phone's cable.

To look at the viewer without a capture device: `phonedeck --test-picture --launch`.

## Wireless (add-on)

PhoneDeck itself shows the phone through a capture device. A separate, optional add-on can let
the phone cast over Wi-Fi instead. PhoneDeck only provides the hooks for it:

- `docs/wireless-addon.xml` is the D-Bus interface an add-on serves on the session bus. The
  service reports `WirelessAddon` when D-Bus can start one, and only then does the app offer
  Wireless; otherwise it shows "Wireless (Castglass)" with a link. The add-on was called PhoneDeck
  Wireless until 0.1.0, and its old D-Bus name still works. The viewer plays the stream the
  add-on names (MPEG-TS over UDP on 127.0.0.1).
- `linux/nm-addon` is a small library the RPM loads into NetworkManager
  (`NetworkManager.service.d/70-phonedeck-p2p.conf`). NetworkManager always lets the other side
  run a Wi-Fi Direct link, which crashes the Surface Go 3's Intel card when a phone casts. For
  connections that say this PC is a display, the library asks for GO intent 15 instead, so the
  PC runs the link. Nothing else changes. It loads when NetworkManager next starts, normally at
  the next restart of the PC. `linux/nm-addon/test.sh` tests it.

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
dotnet test tests/PhoneDeck.Linux.Tests

# The service from end to end: a stand-in for BlueZ, and a virtual keyboard and mouse.
# Needs write access to /dev/uinput, so CI doesn't run it. Stop the real service first
# (systemctl --user stop phonedeck): the tests are skipped while it runs.
dotnet build src/PhoneDeck.Linux.Service
dbus-run-session -- python3 -m pytest linux/tests
```

To run the Core tests too, use the `dotnet test` command from
[linux.yml](../.github/workflows/linux.yml) with the .NET 8 SDK. Fedora 45 has only OpenSSL 4, which
.NET 8 doesn't look for (`No usable version of libssl was found`), so first run
`export CLR_OPENSSL_VERSION_OVERRIDE=4`.

The `linux` GitHub workflow runs the spike's tests, the Linux unit tests and the Core tests that don't
need Windows, on every push.

## Credits

Ideas borrowed with thanks, both MIT:

- [BlueShift](https://github.com/uckix/blueshift) by uckix: grabbing evdev devices to make a
  Wayland PC a Bluetooth LE keyboard-and-mouse switch.
- [bt-keyboard-adapter](https://github.com/gwyntel/bt-keyboard-adapter) by gwyntel: Just Works
  pairing for Android, registering the GATT service before advertising, and pacing notifications
  so BlueZ doesn't drop them.
