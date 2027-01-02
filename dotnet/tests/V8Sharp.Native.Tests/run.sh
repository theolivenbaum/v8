#!/usr/bin/env bash
# Runs a test project on the engine over the native heap: run.sh <project, e.g. V8Sharp.Tests> [test options...]
# (after tools/V8Sharp.NativeTranslator/build-native.sh)
set -e
cd "$(dirname "$0")/../.."
suite=$1; shift
dotnet build -c Release -v q "tests/$suite" | grep -E " error " && exit 1
dotnet build -c Release -v q tools/V8Sharp.NativeTranslator | grep -E " error " && exit 1
rm -rf "artifacts/native-tests/$suite"
dotnet tools/V8Sharp.NativeTranslator/bin/Release/net11.0/V8Sharp.NativeTranslator.dll tests . "artifacts/native-tests/$suite" "$suite"
dotnet build -c Release -v q tests/V8Sharp.Native.Tests -p:Suite="$suite" > "artifacts/native-tests-$suite.txt" ||
  { grep -E " error |rror\(s\)" "artifacts/native-tests-$suite.txt" | sort -u | cut -c1-260 | head -${LINES_SHOWN:-20}; exit 1; }
# Tests of parts that the engine over the native heap does not have (each with the reason).
skip=()
while read -r test _; do [[ "$test" == "$suite".* ]] && skip+=(-method- "$test"); done < tests/V8Sharp.Native.Tests/not-applicable.txt
exec dotnet "artifacts/native-tests-bin/$suite/$suite.dll" "${skip[@]}" "$@"
