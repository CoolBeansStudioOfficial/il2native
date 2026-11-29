#!/bin/bash
# NetWasm's suite compiled by il2wasm-il, for the homelab (bash tools/homelab.sh <branch> bash tools/netwasm-il.sh): the compile
# command goes in the environment, because homelab.sh splits its arguments into words.
export DOTNET_GCHeapHardLimit=0x200000000
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
node tools/build-corelib.mjs > /dev/null 2>&1
export IL2WASM_COMPILE="{root}/src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.exe {dll} -o {out} --framework {root}/artifacts/framework {checked}"
node tools/netwasm-suite.mjs all --oracle-here --par 4 --timeout 600 "$@"
