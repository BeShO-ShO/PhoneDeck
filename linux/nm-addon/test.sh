#!/usr/bin/env bash
# Tests phonedeck-nm-p2p.so on a private D-Bus: Connect's GO intent becomes 15 only after WFDIEs
# that describe a sink, and other calls never change.
#   linux/nm-addon/test.sh path/to/phonedeck-nm-p2p.so
# Needs: gcc glib2-devel dbus-daemon dbus-tools
set -euo pipefail
so=$(realpath "$1")
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'kill $(jobs -p) 2>/dev/null || :; rm -rf "$work"' EXIT

gcc -O2 -Wall -o "$work/send" "$here/test-send.c" $(pkg-config --cflags --libs gio-2.0)
eval "$(dbus-daemon --session --fork --print-address=1 --print-pid=1 | {
  read -r a; read -r p; echo "export DBUS_SESSION_BUS_ADDRESS='$a' bus_pid=$p"; })"
trap 'kill $bus_pid $(jobs -p) 2>/dev/null || :; rm -rf "$work"' EXIT

fail=0
# 1: description, 2: expected intent in Connect, rest: WFDIEs set before it
check() {
  local what=$1 want=$2
  shift 2
  dbus-monitor --session "path='/test'" > "$work/mon" 2>&1 &
  local mon=$!
  sleep 0.5
  LD_PRELOAD=$so "$work/send" "$@" 2> /dev/null
  sleep 0.5
  kill $mon; wait $mon 2>/dev/null || :
  local got other keep
  got=$(grep -A8 'member=Connect' "$work/mon" | grep -A1 '"go_intent"' | grep -o 'int32 [0-9]*' | cut -d' ' -f2)
  other=$(grep -A8 'member=Scan' "$work/mon" | grep -A1 '"go_intent"' | grep -o 'int32 [0-9]*' | cut -d' ' -f2)
  keep=$(grep -A8 'member=Connect' "$work/mon" | grep -c '"wps_method"' || :)
  if [ "$got" = "$want" ] && [ "$other" = 7 ] && [ "$keep" = 1 ]; then echo "ok   $what: Connect $got"
  else echo "FAIL $what: Connect '$got' (want $want), Scan '$other' (want 7), wps_method $keep"; fail=1; fi
}
check "no display IEs" 7
check "primary sink (PhoneDeck)" 15 00000600111c4400c8
check "secondary sink" 15 00000600121c4400c8
check "source" 7 00000600101c4400c8
check "dual-role" 7 00000600131c4400c8
check "empty IEs" 7 -
check "sink, then cleared" 7 00000600111c4400c8 -
check "source, then sink" 15 00000600101c4400c8 00000600111c4400c8
check "sink after another subelement" 15 0100020000000006001100000000
check "cut short" 7 0000060011
exit $fail
