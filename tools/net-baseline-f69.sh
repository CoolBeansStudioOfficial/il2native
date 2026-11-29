#!/bin/bash
# The .NET build of il2wasm-il on f69 (System.Xml.Linq reached), with a phase table, as the baseline of the self-hosted
# run's memory (docs/SELFHOST-IL.md). Run through heavy.sh (HEAVY_LOCAL=1 on the desk machine):
#   bash tools/net-baseline-f69.sh [phases level: 1 (default), 2 = heap live after a collection, and a gc dump at a phase: PAUSE=text]
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=${DOTNET_GCHeapHardLimit:-0x200000000} IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
OUT=${OUT:-tests/out/ms}
mkdir -p $OUT
DN=${DOTNET_ROOT:-/c/Program Files/dotnet}
REF=$(cygpath -m "$(ls -d "$DN/packs/Microsoft.NETCore.App.Ref/"*/ref/net11.0 | tail -1)")
CSC=tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll
[ -f $OUT/f69.dll ] || dotnet $CSC tests/Il2Wasm.IL.Tests/FrameworkPrograms/f69_weak_idiom.cs -r "$REF" -out $OUT/f69.dll
IL2WASM_IL_PHASES=${1:-1} IL2WASM_IL_PHASES_PAUSE=$PAUSE node tools/watch-run.mjs --gb 8 --timeout 1800 -- \
  dotnet src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll $OUT/f69.dll -o $OUT/f69.net.wasm --framework artifacts/framework
ls -la $OUT/f69.net.wasm
