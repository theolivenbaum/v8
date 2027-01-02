#!/usr/bin/env bash
# Runs conformance suites on the engine over the native heap: conformance.sh <suites and runner options...>
# (after building tools/V8Sharp.TestRunner.Native to artifacts/native-runner). Fails if a test newly fails that
# not-applicable-conformance.txt doesn't list. RUNNER=<program>: the runner published ahead of time instead.
cd "$(dirname "$0")/../.."
log=$(mktemp)
V8SHARP_TESTS_PER_WORKER=25 ${RUNNER:-dotnet artifacts/native-runner/V8Sharp.TestRunner.dll} "$@" --v8-root "$PWD/.." --engine v8sharp --show-failures 3000 | tee "$log" | tr -d '\r' |
  awk '/^\[/ { if (++n % 20 == 0) print; next } { print }'
grep -qE "as expected \(" "$log" || { echo "The run did not finish."; exit 1; }
new=$(tr -d '\r' < "$log" | sed -n 's/^  NEW FAIL \([^:]*\):.*/\1/p' | grep -vxF -f <(sed 's/ *#.*//; /^$/d' tests/V8Sharp.Native.Tests/not-applicable-conformance.txt))
rm -f "$log"
[ -z "$new" ] || { echo "Newly failing:"; echo "$new"; exit 1; }
