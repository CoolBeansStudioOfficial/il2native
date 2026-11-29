#!/bin/bash
# The first-reach records (IL2WASM_IL_REACH) of a program that match a pattern: bash tools/reach-grep.sh prog.cs pattern
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000
IL2WASM_NAMES=1 IL2WASM_IL_REACH=tests/out/reach.txt bash tools/guarded.sh dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework artifacts/framework "$1" tests/out/reach.wasm > /dev/null 2>&1
grep -E "$2" tests/out/reach.txt | cut -c1-400 | head -${3:-40}
