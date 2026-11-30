#!/bin/bash
# Roslyn (tools/selfhost-il/Csc, il2wasm-csc) compiled to WebAssembly by the IL front end, with the phases and the rounds
# traced, under the 12 GB heap cap, a timeout and a watchdog on private bytes. Meant to be run detached on the homelab:
#   bash tools/hl-detach.sh claude/selfhost-il roslyn bash tools/selfhost-roslyn.sh [timeout seconds, default 9000]
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
for p in src/Il2Wasm.IL.Cli tools/selfhost-il/Csc; do dotnet build -c Release $p -v q -nologo 2>&1 | grep -E " error |Elapsed"; done
node tools/build-corelib.mjs 2>&1 | tail -2
mkdir -p tests/out/roslyn
date +%T
IL2WASM_IL_PHASES=1 IL2WASM_IL_ROUNDS_TRACE=1 node tools/watch-run.mjs --gb ${WATCH_GB:-12} --timeout ${1:-9000} -- \
  dotnet src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll \
  -o ${OUTWASM:-tests/out/roslyn/il2wasm-csc.wasm} --max-pages 65536 $CCFLAGS
echo "exit $?"
date +%T
ls -la tests/out/roslyn
