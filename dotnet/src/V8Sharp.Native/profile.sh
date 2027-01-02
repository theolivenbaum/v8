#!/bin/bash
# Records the profile that the ahead-of-time build is compiled with (engine.mibc).
#   profile.sh <folder with dotnet-pgo.dll> <folder with the JIT build of the engine (V8Sharp.dll)> <out.mibc> <script.js>...
# dotnet-pgo is Microsoft's tool, from the package dotnet-pgo of the feed https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet11-transport
# (MIT), of the same version as the runtime. engine.mibc came from the Web Tooling programs lebab, babel, prettier,
# jshint, terser and postcss; the other twelve were not recorded, so that they show what other programs gain.
set -e
tool=$1; engine=$2; out=$3; shift 3
work=$(mktemp -d); runtime=$(dirname "$(dotnet --list-runtimes | awk '/NETCore.App 11/ {gsub(/[][]/, "", $3); print $3 "/" $2 "/x"}' | tail -1)")
i=0; args=()
for script in "$@"; do
  i=$((i + 1))
  DOTNET_gcServer=0 DOTNET_TieredPGO_InstrumentOnlyHotCode=0 DOTNET_TieredCompilation_BackgroundWorkerTimeoutMs=0 DOTNET_EnableEventPipe=1 \
    DOTNET_EventPipeCircularMB=1024 DOTNET_EventPipeOutputPath=$work/$i.nettrace \
    DOTNET_EventPipeConfig='Microsoft-Windows-DotNETRuntime:0x1C000080018:5' dotnet "$engine/V8Sharp.dll" "$script" > /dev/null
  dotnet "$tool/dotnet-pgo.dll" create-mibc -t $work/$i.nettrace -o $work/$i.mibc -r "$engine/*.dll" -r "$runtime/*.dll"
  args+=(-i $work/$i.mibc); rm $work/$i.nettrace
done
dotnet "$tool/dotnet-pgo.dll" merge "${args[@]}" -o "$out"
rm -r $work
