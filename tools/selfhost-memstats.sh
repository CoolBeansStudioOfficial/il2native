#!/bin/bash
# The self-hosted compiler's memory on f69 (docs/SELFHOST-IL.md task 3): the compiler built with IL2WASM_MEMSTATS=1
# (the heap's report at each doubling of the memory and at the end, by size class and by type), run on f69 with the phase
# marks. On the homelab, detached:  bash tools/hl-detach.sh claude/selfhost-il memstats bash tools/selfhost-memstats.sh
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
OUT=tests/out/ms
mkdir -p $OUT
for p in src/Il2Wasm.IL.Cli tools/selfhost-il/Csc; do dotnet build -c Release $p -v q -nologo 2>&1 | grep -E " error |Elapsed"; done
node tools/build-corelib.mjs 2>&1 | tail -2
DN=${DOTNET_ROOT:-/c/Program Files/dotnet}
REF=$(cygpath -m "$(ls -d "$DN/packs/Microsoft.NETCore.App.Ref/"*/ref/net11.0 | tail -1)")
IL=src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll
[ -f $OUT/f69.dll ] || dotnet tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll tests/Il2Wasm.IL.Tests/FrameworkPrograms/f69_weak_idiom.cs -r "$REF" -out $OUT/f69.dll
if [ ! -f $OUT/self-ms${MS:-1}.wasm ] || [ -n "$REBUILD" ]; then
  echo "== build the self-hosted compiler, MEMSTATS=1 $(date +%T)"
  IL2WASM_MEMSTATS=${MS:-1} IL2WASM_IL_PHASES=1 node tools/watch-run.mjs --gb 12 --timeout 3000 -- dotnet $IL $IL -o $OUT/self-ms${MS:-1}.wasm --max-pages 65536
fi
ls -la $OUT/self-ms${MS:-1}.wasm
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }   # (a path as the module sees it: the drive's root is "/")
echo "== run on f69 $(date +%T)"
IL2WASM_HOST_TIMES=1 IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 IL2WASM_IL_PHASES=${PHASES:-1} IL2WASM_IL_ROUNDS_TRACE=1 \
  node tools/watch-run.mjs --gb 12 --timeout ${TMO:-5400} -- node --stack-size=4000 host/run.mjs $OUT/self-ms${MS:-1}.wasm main -- \
  $(P "$(pwd -W)/$OUT/f69.dll") -o $(P "$(pwd -W)/$OUT/f69.self.wasm") --framework $(P "$(pwd -W)/artifacts/framework")
echo "exit $?"
ls -la $OUT
