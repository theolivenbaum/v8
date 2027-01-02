#!/usr/bin/env bash
# Builds the engine over the native heap, with the shell, into one directory: build-native.sh [output directory]
# (`dotnet build -c Release src/V8Sharp.Native`, whose build generates the source, with its errors only).
cd "$(dirname "$0")/../.."
mkdir -p artifacts
dotnet build -c Release -v q src/V8Sharp.Native -o "${1:-artifacts/native}" > artifacts/native-build.txt && exit 0
grep -E " error |rror\(s\)" artifacts/native-build.txt | sort -u | cut -c1-260 | head -20
grep -A12 " errors:" artifacts/native-engine.txt
exit 1
