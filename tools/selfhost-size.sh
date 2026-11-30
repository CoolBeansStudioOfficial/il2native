#!/bin/bash
# The size of the self-hosted compiler of a checkout (no run): builds il2wasm-il and the framework there, compiles il2wasm-il
# with itself, prints the module's size, its sections (code/data) and the build's time and memory.
#   HEAVY_LOCAL=1 bash /c/Users/Levi/Documents/GitHub/cs2wasm/tests/out/heavy.sh bash tools/selfhost-size.sh <checkout dir>
SRC=$(cd "$(dirname "$0")/.." && pwd -W)
cd "${1:-$SRC}" || exit 2
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
git log --oneline -1 | cut -c1-100
dotnet build -c Release src/Il2Wasm.IL.Cli -v q -nologo 2>&1 | grep -E " error |Elapsed"
node tools/build-corelib.mjs 2>&1 | tail -1
mkdir -p tests/out/bis
IL=src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll
node $SRC/tools/watch-run.mjs --gb 12 --timeout 3000 -- dotnet $IL $IL -o tests/out/bis/size.wasm --max-pages 65536
ls -l tests/out/bis/size.wasm | awk '{print "module bytes", $5}'
node $SRC/tools/wasm-sections.mjs tests/out/bis/size.wasm
