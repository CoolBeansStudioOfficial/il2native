#!/bin/bash
# The self-hosted compiler's memory on f69 (docs/SELFHOST-IL.md task 3): the compiler built with IL2WASM_MEMSTATS=1
# (the heap's report at each doubling of the memory and at the end, by size class and by type), run on f69 with the phase
# marks. On the homelab, detached:  bash tools/hl-detach.sh claude/selfhost-il memstats bash tools/selfhost-memstats.sh
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$PWD/artifacts/framework"
OUT=tests/out/ms
mkdir -p $OUT
dotnet build -c Release src/Il2Wasm.IL.Cli tools/selfhost-il/Csc -v q -nologo 2>&1 | grep -E " error |Elapsed"
[ -f artifacts/framework/System.Private.CoreLib.dll ] || node tools/build-corelib.mjs 2>&1 | tail -2
DN=${DOTNET_ROOT:-/c/Program Files/dotnet}
REF=$(cygpath -m "$(ls -d "$DN/packs/Microsoft.NETCore.App.Ref/"*/ref/net11.0 | tail -1)")
IL=src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll
[ -f $OUT/f69.dll ] || dotnet tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll tests/Il2Wasm.IL.Tests/FrameworkPrograms/f69_weak_idiom.cs -r "$REF" -out $OUT/f69.dll
if [ ! -f $OUT/self-ms.wasm ] || [ -n "$REBUILD" ]; then
  echo "== build the self-hosted compiler, MEMSTATS=1 $(date +%T)"
  IL2WASM_MEMSTATS=1 IL2WASM_IL_PHASES=1 node tools/watch-run.mjs --gb 12 --timeout 3000 -- dotnet $IL $IL -o $OUT/self-ms.wasm --max-pages 65536
fi
ls -la $OUT/self-ms.wasm
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }   # (a path as the module sees it: the drive's root is "/")
echo "== run on f69 $(date +%T)"
IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 IL2WASM_IL_PHASES=${PHASES:-1} IL2WASM_IL_ROUNDS_TRACE=1 \
  node tools/watch-run.mjs --gb 12 --timeout 5400 -- node --stack-size=4000 host/run.mjs $OUT/self-ms.wasm main -- \
  $(P "$PWD/$OUT/f69.dll") -o $(P "$PWD/$OUT/f69.self.wasm") --framework $(P "$PWD/artifacts/framework")
echo "exit $?"
ls -la $OUT
