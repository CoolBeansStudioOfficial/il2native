#!/bin/bash
# The self-hosted compiler module ($1, default tests/out/ms/self-ms.wasm) on a small program ($2.cs, default tests/out/t3/hello):
# usage: HEAVY_LOCAL=1 bash /c/Users/Levi/Documents/GitHub/cs2wasm/tests/out/heavy.sh bash tools/selfhost-hello.sh
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
M=${1:-tests/out/ms/self-ms.wasm}; PRG=${2:-tests/out/t3/hello}
DN=${DOTNET_ROOT:-/c/Program Files/dotnet}
REF=$(cygpath -m "$(ls -d "$DN/packs/Microsoft.NETCore.App.Ref/"*/ref/net11.0 | tail -1)")
dotnet tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll $PRG.cs -r "$REF" -out $PRG.dll
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }
IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 IL2WASM_IL_PHASES=1 node tools/watch-run.mjs --gb 8 --timeout ${TMO:-900} -- node --stack-size=4000 host/run.mjs $M main -- \
  $(P "$(pwd -W)/$PRG.dll") -o $(P "$(pwd -W)/$PRG.self.wasm") --framework $(P "$(pwd -W)/artifacts/framework")
ls -la $PRG.self.wasm
