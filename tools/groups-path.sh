#!/bin/bash
# The edges that put types in one cycle-capable component: the .NET build of il2wasm-il compiles itself (one round: the analysis
# of round 0 is what is wanted) with IL2WASM_GROUPS_PATH="A>B;C>D" (substrings of type keys): the shortest path through the
# type graph from A to B. Through heavy.sh:  bash tools/groups-path.sh "EcmaMethod>Il2Wasm.IL.Ir.Body;..."
TOOLS=$(cd "$(dirname "$0")/.." && pwd -W)
cd "$TOOLS"
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
IL=src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll
mkdir -p tests/out/bis
IL2WASM_IL_ROUNDS=${ROUNDS:-1} IL2WASM_TYPESETS_TRACE=$TSTRACE IL2WASM_GROUPS_TRACE=1 IL2WASM_GROUPS_PATH="$1" node tools/watch-run.mjs --gb 12 --timeout 3000 -- dotnet $IL $IL -o tests/out/bis/g.wasm --max-pages 65536 > tests/out/bis/gpath.log 2>&1
grep -E "^path|^  (type|hub)|^groups: [0-9]+ cycle-capable" tests/out/bis/gpath.log | cut -c1-300
