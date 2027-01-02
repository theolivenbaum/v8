#!/usr/bin/env bash
# Generates the engine over the native heap and builds it (with the shell): build-native.sh [output directory]
set -e
cd "$(dirname "$0")/../.."
out=${1:-artifacts/native}
dotnet build -c Release -v q src/V8Sharp | grep -E " error " && exit 1
dotnet build -c Release -v q tools/V8Sharp.NativeTranslator | grep -E " error " && exit 1
rm -rf artifacts/native-engine; mkdir -p artifacts
dotnet tools/V8Sharp.NativeTranslator/bin/Release/net11.0/V8Sharp.NativeTranslator.dll check . artifacts/native-engine > artifacts/native-engine.txt
grep -q "^0 errors" artifacts/native-engine.txt || { grep -A12 " errors:" artifacts/native-engine.txt; exit 1; }
# The build makes its own assembly attributes and global usings.
rm -f artifacts/native-engine/obj/Release/net11.0/V8Sharp.{AssemblyInfo,AssemblyAttributes}.cs artifacts/native-engine/obj/Release/net11.0/.NET*.cs artifacts/native-engine/obj/Release/net11.0/*.GlobalUsings.g.cs
dotnet build -c Release -v q src/V8Sharp.Native -o "$out" > artifacts/native-build.txt || { grep -E " error |rror\(s\)" artifacts/native-build.txt | sort -u | cut -c1-260 | head -20; exit 1; }
