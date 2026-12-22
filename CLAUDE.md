# PhoneDeck: notes for Claude

PhoneDeck makes a Windows PC act as a Bluetooth LE keyboard, mouse and touchscreen for an Android
phone, whose screen is shown on the PC through a USB capture device. It is a derivative of
[windows-ble-hid](https://github.com/abhishek-raj/windows-ble-hid) by Abhishek Raj (MIT).

- [README.md](README.md): what PhoneDeck is, how it's used, and what it adds. This is the current source of truth.
- [DEVELOPMENT.md](DEVELOPMENT.md): the original author's Bluetooth constraints and research.
  **Read the relevant section before changing Bluetooth, capture or pacing behaviour.** Some
  paths and names in it predate the rename (for example `%LOCALAPPDATA%\BleHid`; PhoneDeck uses
  `%LOCALAPPDATA%\PhoneDeck`).

## Layout

- `src/PhoneDeck.Core`: GATT peripheral, HID descriptors and reports, input capture, touch
  mapping, pacing, diagnostics. Platform-independent logic belongs here so it can be tested.
- `src/PhoneDeck.App`: the WPF UI (WinForms is used only for the tray icon).
- `src/PhoneDeck.Cli`: the diagnostic and background-mode client.
- `tests/PhoneDeck.Core.Tests`: xunit tests for Core.
- `src/PhoneDeck.Linux.Service`: the Linux background service (BlueZ, evdev, D-Bus API).
  `Shared/` is compiled into the app too.
- `src/PhoneDeck.Linux.App`: the GTK 4 app and capture viewer, through Gir.Core.
- `tests/PhoneDeck.Linux.Tests`: xunit tests for both.
- `linux/`: installer, packaging, docs and service tests for Linux. `linux/spike` is a Python BlueZ
  peripheral with the same GATT layout; its tests fail if its report map or key map drifts from
  Core's. Keep the two in step. See [linux/README.md](linux/README.md).
- There is no solution file. Build each project directly.

## Tooling on this machine

- The .NET 8 SDK is at `C:\Users\bduhe\AppData\Local\Microsoft\dotnet\dotnet.exe` (not on
  PATH). Build from a copy outside OneDrive so `bin`/`obj` don't sync:
  `robocopy <repo> C:\Users\bduhe\PhoneDeck-Build\work /MIR /XD .git bin obj /XF .git`, then
  run `dotnet test` and `dotnet publish ... -r win-arm64 --self-contained true
  -p:PublishSingleFile=true -p:DebugType=none -o out\arm64` there. The copy has no `.git`, so
  add `-p:PhoneDeckVersion=<output of git describe --tags --dirty in the repo>` or Settings
  shows "development build". Install a test build by
  copying `out\arm64` over `PhoneDeck-Build\app-arm64` (keep the previous one as a backup).
- The Surface Go 3 gets its x64 build through OneDrive: `Documents\PhoneDeck-backup\
  PhoneDeck-personal-win-x64.zip` (with `PhoneDeck-Build\INSTALL.txt` inside). When you
  replace it, update the hash in `Surface Go 3 install steps.txt` there.
- git and gh aren't on PATH. Use the bundled copies:
  - `C:\Users\bduhe\PhoneDeck-Build\tools\MinGit\cmd\git.exe`
  - `C:\Users\bduhe\PhoneDeck-Build\tools\gh\bin\gh.exe`
- `.git` is a file pointing to `C:\Users\bduhe\PhoneDeck-Build\git\PhoneDeck.git`, which keeps
  git data out of OneDrive. Never edit files inside that folder by hand.
- Remotes: `origin` is BeShO-ShO/PhoneDeck. `upstream` is abhishek-raj/windows-ble-hid and is
  fetch-only; never try to push to it.
- The repo itself lives in OneDrive. Don't put build output, logs or captures in it.

## Builds and releases

- Pushing a `v*` tag runs `release.yml`, which tests, then publishes self-contained single-file
  builds for `win-x64` and `win-arm64` and attaches the zips to a GitHub release. Always ask
  before creating or pushing a tag.
- Installed test builds live outside the repo, in `C:\Users\bduhe\PhoneDeck-Build\app-arm64`
  (this Surface Pro 11, ARM64) and `app-x64` (the Surface Go 3).
- Both machines share a OneDrive desktop. A shortcut named `<Name> - GO.lnk` is for the x64
  Surface Go 3 and looks broken here. Never delete or "fix" those shortcuts.

## Code rules that are easy to break

- Target `net8.0-windows10.0.22000.0` with `SupportedOSPlatformVersion` 19041. Keep Windows
  11-only calls behind runtime guards so Windows 10 still works.
- DPI awareness is declared in `app.manifest` (PerMonitorV2), not in code, because the
  low-level hook reports physical pixels. Keep `WFAC010` suppressed and don't move it to the
  WinForms property.
- `PhoneDeck.App.csproj` removes some WinForms implicit usings because they collide with WPF
  (`Application`, `MessageBox`, `Color`, `Size`). Don't add them back.
- `InputCapture` runs on its own MTA thread with its own message loop. Don't make it STA or run
  it on the UI thread.
- Mouse motion may be coalesced. Keyboard transitions and button releases must never be dropped
  or reordered, and held keys and buttons must be released on stop or target change.
- Only one process may own the peripheral (`SingleInstance`). The app closes to the tray
  because ending the process removes the GATT service.
- WPF-UI symbol names are only checked when a page loads. A typo builds fine and then crashes
  when the user navigates to that page.
- Touch, pen and the mouse-event filter all use `VideoRegion` (Core), which `MpvVideoLocator`
  keeps on mpv's picture. Coordinates are physical pixels of the main display.
- Several fingers go out as one report per finger ("hybrid" mode: the first carries the frame's
  contact count, the rest 0). Fingers held still are re-sent every 50 ms, because Linux releases
  a contact it hasn't heard about for 100 ms. Never reuse a contact id inside one frame.
- Any change to `HidDescriptors.ReportMapValue` needs phones to forget and re-pair. Say so.

## Linux

- The Linux target is Fedora with GNOME on Wayland on the Surface Go 3 only. The wireless cast
  on Linux is a separate add-on, not part of this repo. Here there are only its hooks
  (`docs/wireless-addon.xml`, the service's `WirelessAddon`, the viewer's stream mode) and
  `linux/nm-addon`, which stays MIT because it runs inside NetworkManager. Never add the add-on's
  code, its packaging or GPL code to this repo.
- Core targets both `net8.0-windows` and plain `net8.0`. The plain build leaves out the files that
  call Windows (listed in its csproj). Keep new pure logic out of those files so it runs on both.
  The Linux projects are `net10.0`, from Fedora's `dotnet-sdk-10.0`.
- The `linux` workflow runs the Core tests on Ubuntu without the ones that need Windows
  (AdvertisingProbe, PreciseTimer, SingleInstance). `linux/tests` needs `/dev/uinput`; run it by hand.
- `linux/fast-link` has the file capability `CAP_NET_RAW`. Keep it free of input, options and
  anything but its one HCI command, and keep `NoNewPrivileges` on `phonedeck.service`.
- Never copy a Tmds.DBus `MessageWriter`; pass it by `ref`. A copy returns its buffer twice and
  corrupts a later message.
- Gir.Core 0.8 throws on `EventControllerLegacy.OnEvent`. `PictureInput` connects that signal in C.
- The viewer's `Gtk.GraphicsOffload` is on only in steady full screen, and must never use
  `BlackBackground`: GTK 4.24 left that black layer over the picture after leaving full screen.
  `GDK_DEBUG=offload` shows why a frame isn't offloaded.
- Windows and Fedora share the Surface Go 3's radio address but not its bond keys, so a phone
  paired on one OS must re-pair on the other.

## Where things stand (2026-12-22)

- v1.10.0 is the latest release and changes only Linux. Windows code is the same as v1.9.0, so a PC on
  v1.9.0 needs no update.
- Linux now asks the phone for a 15 ms Bluetooth link, as Windows does (`linux/fast-link`). Left
  alone, a Galaxy phone settles at about 47 ms. v1.10.0's Linux package lost the helper's
  `cap_net_raw` (it was listed twice in the spec); v1.10.1 fixes that, and `build-rpm.sh` now
  fails without it.
- The wireless cast on Windows has about twice the delay of Linux (about 430 ms against 215 ms). It
  is added on the Windows receiving side, not by the mouse or Bluetooth. Playing the cast faster and
  asking for no sound didn't help, and Windows refused every Wi-Fi Display announcement from an app of
  our own, so don't retry these. The capture device is the low-delay choice.

## Testing and hardware

- CI has no Bluetooth radio. Pairing, capture, touch and reconnect can only be checked on real
  hardware by the user. List what needs a hardware check instead of claiming it works.
- Before any radio, pairing or Bluetooth-setting change, or before stopping a running
  PhoneDeck, ask first. Never send key reports unless the user confirms a text field on the
  phone has focus. Unfocused keys act as phone shortcuts.
- Add or update Core tests for logic changes. Tests exist for descriptors, reports, touch,
  key mapping, pacing, gestures and lock state.

## Commits and credit

- Keep Bluetooth addresses, bond keys, hostnames, btsnoop captures and bug reports out of
  commits. `.gitignore` covers `*.local.md`, `bugreport-*/` and `*.btsnoop`.
- Keep the original author's credit intact in README, LICENSE and history. PhoneDeck changes
  are credited to BeShO-ShO.
- Commit or push only when asked.
