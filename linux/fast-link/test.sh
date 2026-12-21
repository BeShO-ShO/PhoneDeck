#!/usr/bin/env bash
# Tests when phonedeck-fast-link asks the phone for a faster rate. Uses no radio.
# Needs: gcc, and libasan and libubsan to check memory use too
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
flags=(-Wall -Wextra -g)
echo 'int main(void){return 0;}' > "$work/probe.c"
gcc -fsanitize=address,undefined -o "$work/probe" "$work/probe.c" 2>/dev/null && flags+=(-fsanitize=address,undefined -fno-sanitize-recover) ||
  echo "(without the sanitizers)"
gcc "${flags[@]}" -o "$work/test" "$here/test.c"
"$work/test" > "$work/log" || failed=1
grep -v '^\[link\]' "$work/log"
exit "${failed:-0}"
