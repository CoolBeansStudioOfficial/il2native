#!/bin/bash
# the self-hosted module on hello with the phase table (level 2: the tracked round compilers still alive named at each mark)
#   bash tools/selfhost-hello2.sh [module.wasm (relative to ROOT)]     ROOT = the checkout whose framework and module to use
TOOLS=$(cd "$(dirname "$0")/.." && pwd -W)
SRC=${ROOT:-$TOOLS}
cd "$SRC"
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
M=${1:-tests/out/ms/self-ms0.wasm}
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }
IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 IL2WASM_IL_PHASES=2 IL2WASM_IL_ROUNDS_TRACE=1 \
  node $TOOLS/tools/watch-run.mjs --gb 12 --timeout ${TMO:-900} -- node --stack-size=4000 host/run.mjs $M main -- \
  $(P "$TOOLS/tests/out/bis/hello.dll") -o $(P "$TOOLS/tests/out/bis/hello.p3.wasm") --framework $(P "$SRC/artifacts/framework")
