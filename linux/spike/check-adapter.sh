#!/usr/bin/env bash
# Checks that this PC can run the PhoneDeck Linux spike. Reads only: it changes no Bluetooth
# setting. Paste the output when reporting a problem (it prints no addresses or keys).
set -u

ok()   { printf '  [ok]   %s\n' "$*"; }
warn() { printf '  [warn] %s\n' "$*"; }
bad()  { printf '  [FAIL] %s\n' "$*"; }

echo "System"
. /etc/os-release 2>/dev/null && ok "$PRETTY_NAME, kernel $(uname -r)"
echo "  desktop: ${XDG_CURRENT_DESKTOP:-?} on ${XDG_SESSION_TYPE:-?}"

echo "BlueZ"
if command -v bluetoothctl >/dev/null; then
  ok "bluetoothctl $(bluetoothctl --version 2>/dev/null | awk '{print $2}')"
else
  bad "bluetoothctl missing: sudo dnf install bluez"
fi
if systemctl is-active --quiet bluetooth 2>/dev/null; then ok "bluetooth.service is running"; else bad "bluetooth.service is not running: sudo systemctl enable --now bluetooth"; fi
if command -v btmgmt >/dev/null; then
  # The controller's supported settings must include 'le' and 'advertising'.
  info=$(sudo -n btmgmt info 2>/dev/null || btmgmt info 2>/dev/null)
  if [ -n "$info" ]; then
    echo "$info" | grep -E 'supported settings|current settings' | sed 's/^/  /'
    echo "$info" | grep -q 'supported settings:.* le' && ok "controller supports LE" || bad "controller does not report LE support"
    echo "$info" | grep -q 'supported settings:.*advertising' && ok "controller supports advertising" || warn "advertising not listed (BlueZ may still advertise through extended advertising)"
  else
    warn "btmgmt needs root: run 'sudo btmgmt info' and check for 'le' and 'advertising'"
  fi
else
  warn "btmgmt missing (it is in bluez on Fedora)"
fi
if busctl --system introspect org.bluez /org/bluez/hci0 2>/dev/null | grep -q LEAdvertisingManager1; then
  ok "hci0 offers LEAdvertisingManager1 and GattManager1"
else
  bad "hci0 offers no LE advertising over D-Bus (Bluetooth off, or no adapter)"
fi
powered=$(busctl --system get-property org.bluez /org/bluez/hci0 org.bluez.Adapter1 Powered 2>/dev/null | awk '{print $2}')
[ "$powered" = "true" ] && ok "adapter is on" || bad "adapter is off: turn Bluetooth on in Settings"
pairable=$(busctl --system get-property org.bluez /org/bluez/hci0 org.bluez.Adapter1 Pairable 2>/dev/null | awk '{print $2}')
[ "$pairable" = "true" ] && ok "adapter is pairable" || warn "adapter is not pairable: 'bluetoothctl pairable on' lets a new phone pair"

echo "Python"
py=/usr/bin/python3
"$py" -c 'import dbus' 2>/dev/null && ok "python3-dbus" || bad "python3-dbus missing: sudo dnf install python3-dbus"
"$py" -c 'from gi.repository import GLib' 2>/dev/null && ok "python3-gobject" || bad "python3-gobject missing: sudo dnf install python3-gobject"
"$py" -c 'import evdev' 2>/dev/null && ok "python3-evdev" || bad "python3-evdev missing (needed for forward): sudo dnf install python3-evdev"

echo "Input devices (forward mode reads these)"
for dev in /dev/input/event*; do
  name=$(cat "/sys/class/input/$(basename "$dev")/device/name" 2>/dev/null)
  case "$name" in
    *[Kk]eyboard*|*[Mm]ouse*|*[Tt]ouch[Pp]ad*|*Type\ Cover*) echo "  $dev  $name";;
  esac
done
if [ -r /dev/input/event0 ]; then ok "this user can read input devices"; else warn "input devices need root: run the spike with sudo"; fi
