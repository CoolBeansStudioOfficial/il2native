#!/bin/bash
# JsonProbe (Newtonsoft.Json) through il2wasm-il, for the homelab (bash tools/homelab.sh <branch> bash tools/json-il.sh [--checked-only|--shipped-only]).
export DOTNET_GCHeapHardLimit=0x200000000
node tools/build-corelib.mjs > /dev/null 2>&1
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
timeout 3000 node tools/packages.mjs json "$@"
