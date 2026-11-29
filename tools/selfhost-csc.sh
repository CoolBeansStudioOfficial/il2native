#!/bin/bash
# Roslyn as WebAssembly (tests/out/roslyn/il2wasm-csc.wasm, from tools/selfhost-roslyn.sh) on small programs: its DLL and PDB
# are compared with the .NET build's byte for byte (tools/selfhost-il.mjs --csc). On the homelab, detached:
#   bash tools/hl-detach.sh claude/selfhost-il csc bash tools/selfhost-csc.sh
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000 IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
for p in src/Il2Wasm.IL.Cli tools/selfhost-il/Csc; do dotnet build -c Release $p -v q -nologo 2>&1 | grep -E " error |Elapsed"; done
M=${CSCWASM:-tests/out/roslyn/il2wasm-csc.wasm}
ls -la $M
node tools/watch-run.mjs --gb 8 --timeout ${TMO:-3600} -- node tools/selfhost-il.mjs --csc $M --times --out tests/out/csc ${PROGS:-tools/selfhost-il/Samples/hello.cs tools/selfhost-il/Samples/mix.cs}
echo "exit $?"
