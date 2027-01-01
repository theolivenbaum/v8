#!/usr/bin/env bash
# Runs the experiment's programs on the current platform and compares their results (README.md),
# interpreted and, where there is a compiler, compiled; then with a collection every few allocations.
# usage: check.sh <directory of the built V8Sharp.NativeHeap.dll>
set -u
cd "$(dirname "$0")"
failures=0
check() { # expected, arguments...
  local expected=$1 out; shift
  out=$(dotnet "$1/V8Sharp.NativeHeap.dll" "${@:2}" 2>&1)
  if [[ "$out" == *": $expected "* ]]; then echo "ok     ${*:2}"; else echo "FAILED ${*:2}"; echo "$out" | head -40; failures=$((failures + 1)); fi
}
bin=$1
for mode in "" --jit; do
  check 2899878 "$bin" $mode --runs 5 js/tree.js
  check 1413402384:14268 "$bin" $mode --runs 5 js/tokens.js
  check 36750:579902 "$bin" $mode --runs 3 js/values.js
  check 13701882:range:true "$bin" $mode --runs 3 js/exits.js
  check 36750:579902 "$bin" $mode --runs 1 --stress 50 --major --nursery 1 js/values.js
  check 1413402384:14268 "$bin" $mode --runs 1 --stress 20 --nursery 1 js/tokens.js
  check 2899878 "$bin" $mode --runs 1 --stress 500 --major --nursery 1 js/tree.js
done
echo "$failures failed"
exit $((failures > 0))
