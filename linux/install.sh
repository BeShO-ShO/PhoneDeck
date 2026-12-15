#!/usr/bin/env bash
# Builds PhoneDeck and installs it for this user only, under ~/.local.
#
#   linux/install.sh               build, install, and start the background service
#   linux/install.sh --no-start    the same, without starting it or starting it at sign-in
#   linux/install.sh --uninstall   remove it again (settings and phone pairings stay)
#
# Needs: sudo dnf install dotnet-sdk-10.0 gstreamer1-plugin-gtk4 gstreamer1-plugins-good \
#            gstreamer1-plugins-bad-free pulseaudio-utils
set -euo pipefail

repo=$(cd "$(dirname "$0")/.." && pwd)
data=${XDG_DATA_HOME:-$HOME/.local/share}
config=${XDG_CONFIG_HOME:-$HOME/.config}
lib=$HOME/.local/lib/phonedeck
bin=$HOME/.local/bin
unit=$config/systemd/user/phonedeck.service
bus=$data/dbus-1/services/io.github.beshosho.PhoneDeck.Service.service
desktop=$data/applications/io.github.beshosho.PhoneDeck.desktop
icon=$data/icons/hicolor/256x256/apps/io.github.beshosho.PhoneDeck.png

start=yes
case "${1:-}" in
  "") ;;
  --no-start) start=no ;;
  --uninstall)
    systemctl --user disable --now phonedeck.service 2>/dev/null || true
    rm -rf "$lib"
    rm -f "$unit" "$bus" "$desktop" "$icon" "$bin/phonedeck" "$bin/phonedeck-service"
    systemctl --user daemon-reload 2>/dev/null || true
    echo "PhoneDeck is removed. Settings are still in $config/phonedeck."
    [ -e /etc/udev/rules.d/70-phonedeck.rules ] && echo "To remove input access too: sudo rm /etc/udev/rules.d/70-phonedeck.rules"
    exit 0 ;;
  *) sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//'; exit 2 ;;
esac

command -v dotnet >/dev/null || { echo "The .NET SDK is missing: sudo dnf install dotnet-sdk-10.0" >&2; exit 1; }
if command -v gst-inspect-1.0 >/dev/null && ! gst-inspect-1.0 --exists gtk4paintablesink; then
  echo "The viewer needs: sudo dnf install gstreamer1-plugin-gtk4" >&2; exit 1
fi

# Built beside the old copy and swapped in at the end, so a failed build changes nothing.
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
for project in PhoneDeck.Linux.Service PhoneDeck.Linux.App; do
  echo "Building $project"
  dotnet publish "$repo/src/$project" -c Release -r linux-x64 --self-contained false \
    -p:PublishReadyToRun=true -p:DebugType=none -o "$work/lib" --verbosity quiet
done

mkdir -p "$bin" "$(dirname "$lib")" "$(dirname "$unit")" "$(dirname "$bus")" "$(dirname "$desktop")" "$(dirname "$icon")"
was_running=no
systemctl --user is-active --quiet phonedeck.service 2>/dev/null && was_running=yes
rm -rf "$lib"
mv "$work/lib" "$lib"
ln -sf "$lib/phonedeck" "$bin/phonedeck"
ln -sf "$lib/phonedeck-service" "$bin/phonedeck-service"
sed "s|@LIB@|$lib|" "$repo/linux/packaging/phonedeck.service" > "$unit"
cp "$repo/linux/packaging/io.github.beshosho.PhoneDeck.Service.service" "$bus"
sed "s|@LIB@|$lib|" "$repo/linux/packaging/io.github.beshosho.PhoneDeck.desktop" > "$desktop"
cp "$repo/linux/packaging/phonedeck-256.png" "$icon"
echo "Installed in $lib"

# event0 is often the power button, which the rule leaves alone, so look for a real keyboard.
can_read_keyboard() {
  local device
  for device in /dev/input/event*; do
    [ "$(udevadm info -q property --property=ID_INPUT_KEYBOARD --value "$device" 2>/dev/null)" = 1 ] || continue
    [ -r "$device" ]
    return
  done
}

if ! can_read_keyboard; then
  echo
  echo "PhoneDeck can't read the keyboard yet. Allow it for whoever is signed in at the screen:"
  echo "  sudo cp $repo/linux/packaging/70-phonedeck.rules /etc/udev/rules.d/"
  echo "  sudo udevadm control --reload && sudo udevadm trigger --subsystem-match=input"
fi

# Also without starting it, or systemd keeps warning that the unit changed on disk.
systemctl --user daemon-reload 2>/dev/null || true
if [ "$start" = yes ]; then
  systemctl --user enable phonedeck.service
  systemctl --user restart phonedeck.service
  echo "The service is running. Open PhoneDeck from the app grid."
elif [ "$was_running" = yes ]; then
  echo "The old version is still running. Switch with: systemctl --user restart phonedeck"
fi
