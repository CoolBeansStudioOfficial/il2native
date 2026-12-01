#!/bin/bash
# Self-host validation (SPEC 10): the self-hosted il2wasm-il (il2wasm-il compiled by the .NET build of itself) compiles each program, and its
# module must be byte-identical to the .NET build's; time and peak private bytes of each self-hosted run. Through heavy.sh, on the homelab:
#   bash tools/hl-detach.sh main validate bash tools/selfhost-validate.sh [program.cs ...]
SRC=$(cd "$(dirname "$0")/.." && pwd -W)
cd "$SRC" || exit 2
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$SRC/artifacts/framework"
for p in src/Il2Wasm.IL.Cli tools/selfhost-il/Csc; do dotnet build -c Release $p -v q -nologo 2>&1 | grep -E " error |Elapsed"; done
node tools/build-corelib.mjs 2>&1 | tail -1
OUT=tests/out/validate
mkdir -p $OUT
IL=src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll
CSC=tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll
DN=${DOTNET_ROOT:-/c/Program Files/dotnet}
REF=$(cygpath -m "$(ls -d "$DN/packs/Microsoft.NETCore.App.Ref/"*/ref/net11.0 | tail -1)")
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }
echo "== the self-hosted compiler: il2wasm-il compiling itself"
s=$(date +%s)
node tools/watch-run.mjs --gb 12 --timeout 3000 -- dotnet $IL $IL -o $OUT/self.wasm --max-pages 65536 2>&1 | grep -E "watch|error"
echo "built in $(( $(date +%s) - s )) s: $(stat -c %s $OUT/self.wasm) bytes"
progs=("$@")
[ ${#progs[@]} -eq 0 ] && progs=(tools/selfhost-il/Samples/hello.cs tests/Il2Wasm.IL.Tests/FrameworkPrograms/f01_generic_virtual.cs tests/Il2Wasm.IL.Tests/FrameworkPrograms/f10_string_empty.cs tests/Il2Wasm.IL.Tests/FrameworkPrograms/f16_ascii_casing.cs tests/Il2Wasm.IL.Tests/FrameworkPrograms/f22_handover_entries.cs tests/Il2Wasm.IL.Tests/FrameworkPrograms/f30_loop_phi_root.cs tests/Il2Wasm.IL.Tests/FrameworkPrograms/f69_retborrow_throws.cs tests/Il2Wasm.IL.Tests/FrameworkPrograms/f69_weak_idiom.cs)
for src in "${progs[@]}"; do
  n=$(basename "$src" .cs)
  echo "== $n"
  dotnet $CSC "$src" -r "$REF" -out $OUT/$n.dll > /dev/null 2>&1 || { echo "  csc failed"; continue; }
  s=$(date +%s)
  dotnet $IL $OUT/$n.dll -o $OUT/$n.net.wasm --framework "$IL2WASM_FRAMEWORK" > $OUT/$n.net.txt 2>&1
  echo "  .NET build: $(( $(date +%s) - s )) s, $(stat -c %s $OUT/$n.net.wasm 2>/dev/null) bytes"
  s=$(date +%s)
  IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 node tools/watch-run.mjs --gb 12 --timeout ${TMO:-3000} -- node --stack-size=4000 host/run.mjs $OUT/self.wasm main -- \
    $(P "$SRC/$OUT/$n.dll") -o $(P "$SRC/$OUT/$n.self.wasm") --framework $(P "$IL2WASM_FRAMEWORK") > $OUT/$n.self.txt 2>&1
  rc=$?
  echo "  self-hosted: exit $rc, $(( $(date +%s) - s )) s, $(grep -o 'peak private [0-9.]* GB' $OUT/$n.self.txt | tail -1), $(stat -c %s $OUT/$n.self.wasm 2>/dev/null) bytes"
  if cmp -s $OUT/$n.net.wasm $OUT/$n.self.wasm; then echo "  byte-identical: yes"; else echo "  byte-identical: NO"; tail -3 $OUT/$n.self.txt | cut -c1-200; fi
done
