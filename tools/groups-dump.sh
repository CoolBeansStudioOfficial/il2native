#!/bin/bash
# The groups analysis of the self-hosted compile (which types are cycle-capable and why): the .NET build of il2wasm-il compiles
# itself with IL2WASM_GROUPS_DUMP=<file>. Run in a checkout through heavy.sh:  bash tools/groups-dump.sh <checkout>
TOOLS=$(cd "$(dirname "$0")/.." && pwd -W)
cd "${1:-$TOOLS}" || exit 2
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
IL=src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll
mkdir -p tests/out/bis
IL2WASM_IL_ROUNDS=1 IL2WASM_GROUPS_DUMP=tests/out/bis/groups.txt node $TOOLS/tools/watch-run.mjs --gb 12 --timeout 2400 -- dotnet $IL $IL -o tests/out/bis/g.wasm --max-pages 65536
ls -la tests/out/bis/groups.txt
