#!/bin/bash
# Does the self-hosted compiler of a checkout (a worktree of any commit) compile hello? Builds il2wasm-il and the framework
# there, compiles il2wasm-il with itself, runs the module on hello (a 5-minute limit). Run through heavy.sh.
#   HEAVY_LOCAL=1 bash /c/Users/Levi/Documents/GitHub/cs2wasm/tests/out/heavy.sh bash tools/selfhost-bisect.sh <checkout dir>
SRC=$(cd "$(dirname "$0")/.." && pwd -W)
cd "${1:-$SRC}" || exit 2
ROOT=$PWD
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
export DOTNET_GCHeapHardLimit=0x300000000 IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
for p in src/Il2Wasm.IL.Cli tools/selfhost-il/Csc; do dotnet build -c Release $p -v q -nologo 2>&1 | grep -E " error |Elapsed"; done
node tools/build-corelib.mjs 2>&1 | tail -1
mkdir -p tests/out/bis
IL=src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll
node $SRC/tools/watch-run.mjs --gb 12 --timeout 3000 -- dotnet $IL $IL -o tests/out/bis/self.wasm --max-pages 65536 $CCFLAGS
ls -la tests/out/bis/self.wasm
DN=${DOTNET_ROOT:-/c/Program Files/dotnet}
REF=$(cygpath -m "$(ls -d "$DN/packs/Microsoft.NETCore.App.Ref/"*/ref/net11.0 | tail -1)")
cp $SRC/tools/selfhost-il/Samples/hello.cs tests/out/bis/hello.cs
dotnet tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll tests/out/bis/hello.cs -r "$REF" -out tests/out/bis/hello.dll
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }
IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 node $SRC/tools/watch-run.mjs --gb 8 --timeout ${TMO:-300} -- node $NODEOPT --stack-size=4000 host/run.mjs tests/out/bis/self.wasm main -- \
  $(P "$(pwd -W)/tests/out/bis/hello.dll") -o $(P "$(pwd -W)/tests/out/bis/hello.out.wasm") --framework $(P "$(pwd -W)/artifacts/framework")
ls -la tests/out/bis/hello.out.wasm
