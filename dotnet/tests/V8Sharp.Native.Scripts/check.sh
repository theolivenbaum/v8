#!/usr/bin/env bash
# Runs the scripts and compares the checksums of their output with expected.txt: check.sh <engine command...>
# (each with the JIT, without it, and with a garbage collection every 1000 allocations). LIMIT: seconds for each run.
here="$(cd "$(dirname "$0")" && pwd)"
limit=${LIMIT:-120}
out=$(mktemp)
failed=0
while read -r name expected <&3; do
  for mode in "0" "0 --jitless" "1000"; do
    set -f; words=($mode); set +f
    V8SHARP_GC_STRESS=${words[0]} "$@" "${words[@]:1}" "$here/$name" > "$out" 2>&1 &
    pid=$!
    for ((i = 0; i < 5 * limit; i++)); do kill -0 $pid 2>/dev/null || break; sleep 0.2; done
    if kill -9 $pid 2>/dev/null; then echo "HANGS $name ($mode)"; failed=1; head -c 400 "$out"; wait $pid 2>/dev/null; continue; fi
    actual=$(tr -d '\r' < "$out" | cksum | cut -d' ' -f1)
    if [ "$actual" = "$expected" ]; then echo "ok $name ($mode) ${i}"; else echo "WRONG $name ($mode)"; head -c 1500 "$out"; failed=1; fi
  done
done 3< "$here/expected.txt"
rm -f "$out"
exit $failed
