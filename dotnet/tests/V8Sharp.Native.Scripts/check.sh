#!/usr/bin/env bash
# Runs the scripts and compares the checksums of their output with expected.txt: check.sh <engine command...>
# (each with the JIT, without it, and with a garbage collection every 1000 allocations)
here="$(cd "$(dirname "$0")" && pwd)"
failed=0
while read -r name expected; do
  for mode in "0" "0 --jitless" "1000"; do
    set -f; words=($mode); set +f
    actual=$(V8SHARP_GC_STRESS=${words[0]} "$@" "${words[@]:1}" "$here/$name" 2>&1 | tr -d '\r' | cksum | cut -d' ' -f1)
    if [ "$actual" = "$expected" ]; then echo "ok $name ($mode)"; else echo "WRONG $name ($mode)"; failed=1; fi
  done
done < "$here/expected.txt"
exit $failed
