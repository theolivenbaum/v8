#!/usr/bin/env bash
# Runs the scripts and compares the checksums of their output with expected.txt: check.sh <engine command...>
# (each with the JIT, without it, and with a garbage collection every 1000 allocations; those with WebAssembly also with
# the compiler to machine code, which only a program compiled ahead of time chooses itself). LIMIT: seconds for each run.
here="$(cd "$(dirname "$0")" && pwd)"
limit=${LIMIT:-120}
out=$(mktemp)
failed=0
while read -r name expected <&3; do
  modes=("0" "0 --jitless" "1000")
  case $name in *wasm*|*asmjs*) modes+=("0 --machine-wasm" "1000 --machine-wasm");; esac
  for mode in "${modes[@]}"; do
    machine=; [[ $mode == *--machine-wasm ]] && machine=1
    set -f; words=(${mode%--machine-wasm}); set +f
    V8SHARP_WASM_MACHINE=$machine V8SHARP_GC_STRESS=${words[0]} "$@" "${words[@]:1}" "$here/$name" > "$out" 2>&1 &
    pid=$!
    for ((i = 0; i < 5 * limit; i++)); do kill -0 $pid 2>/dev/null || break; sleep 0.2; done
    if kill -9 $pid 2>/dev/null; then echo "HANGS $name ($mode)"; failed=1; head -c 400 "$out"; wait $pid 2>/dev/null; continue; fi
    actual=$(tr -d '\r' < "$out" | cksum | cut -d' ' -f1)
    if [ "$actual" = "$expected" ]; then echo "ok $name ($mode) ${i}"; else echo "WRONG $name ($mode)"; head -c 1500 "$out"; failed=1; fi
  done
done 3< "$here/expected.txt"
# Several isolates at once (d8's --isolate), each on its own thread: together they print the lines that each prints alone.
together=(contexts.js loads.js stores.js reductions.js closures.js)
args=()
for name in "${together[@]}"; do "$@" "$here/$name" 2>&1; done | tr -d '\r' | LC_ALL=C sort > "$out.alone"
for name in "${together[@]}"; do args+=(--isolate "$here/$name"); done
for mode in 0 2000; do
  V8SHARP_GC_STRESS=$mode "$@" "${args[@]}" > "$out" 2>&1 &
  pid=$!
  for ((i = 0; i < 10 * limit; i++)); do kill -0 $pid 2>/dev/null || break; sleep 0.2; done
  if kill -9 $pid 2>/dev/null; then echo "HANGS isolates ($mode)"; failed=1; wait $pid 2>/dev/null; continue; fi
  tr -d '\r' < "$out" | LC_ALL=C sort > "$out.together"
  if cmp -s "$out.alone" "$out.together"; then echo "ok isolates ($mode) $i"; else echo "WRONG isolates ($mode)"; diff "$out.alone" "$out.together" | head -c 1500; failed=1; fi
done
rm -f "$out.alone" "$out.together"
rm -f "$out"
exit $failed
