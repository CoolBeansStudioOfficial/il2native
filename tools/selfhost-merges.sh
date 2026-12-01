#!/bin/bash
# Which stores merge arenas in the self-hosted compiler: builds il2wasm-il (MEMSTATS=1, the links' sites numbered, written to
# tests/out/bis/linksites.txt), compiles it with itself, runs it on hello; the module's report at the end lists the merges by
# site, value type and container type (memstats merge ...). Through heavy.sh:  bash tools/selfhost-merges.sh
TOOLS=$(cd "$(dirname "$0")/.." && pwd -W)
cd "$TOOLS"
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
for p in src/Il2Wasm.IL.Cli tools/selfhost-il/Csc; do dotnet build -c Release $p -v q -nologo 2>&1 | grep -E " error |Elapsed"; done
node tools/build-corelib.mjs 2>&1 | tail -1
mkdir -p tests/out/bis
IL=src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll
IL2WASM_MEMSTATS=1 IL2WASM_LINKSITES=$TOOLS/tests/out/bis/linksites.txt node tools/watch-run.mjs --gb 12 --timeout 3000 -- dotnet $IL $IL -o tests/out/bis/self-merges.wasm --max-pages 65536
ls -la tests/out/bis/self-merges.wasm tests/out/bis/linksites.txt
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }
IL2WASM_ROUND_NOTE=1 IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 node tools/watch-run.mjs --gb 12 --timeout ${TMO:-900} -- node --stack-size=4000 host/run.mjs tests/out/bis/self-merges.wasm main -- \
  $(P "$TOOLS/tests/out/bis/hello.dll") -o $(P "$TOOLS/tests/out/bis/hello.m.wasm") --framework $(P "$TOOLS/artifacts/framework")
