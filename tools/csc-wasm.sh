#!/bin/bash
# Roslyn as WebAssembly on one file: bash tools/csc-wasm.sh prog.cs [out.dll]   (CSCWASM = the module, default tests/out/roslyn/il2native-csc.wasm)
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
M=${CSCWASM:-tests/out/roslyn/il2native-csc.wasm}
DN=${DOTNET_ROOT:-/c/Program Files/dotnet}
REF=$(cygpath -m "$(ls -d "$DN/packs/Microsoft.NETCore.App.Ref/"*/ref/net11.0 | tail -1)")
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }
W=$(pwd -W 2>/dev/null || pwd); SRC=$W/$1; OUT=$W/${2:-${1%.cs}.self.dll}
IL2NATIVE_FS_ROOT=C:/ IL2NATIVE_PROCESSORS=1 node --stack-trace-limit=80 --stack-size=4000 host/run.mjs $M main -- $(P "$SRC") -r "$(P "$REF")" -out $(P "$OUT")
