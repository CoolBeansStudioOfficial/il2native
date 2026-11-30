#!/bin/bash
# The self-hosted compiler module on f69, with the phase table at a level: bash tools/selfhost-run.sh <module.wasm> [phases level]
# (level 2: each mark names the tracked objects still alive: the rounds' compilers that should be gone). Run through heavy.sh.
SRC=$(cd "$(dirname "$0")/.." && pwd -W)
cd "$SRC"
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
M=${1:-tests/out/ms/self-ms0.wasm}
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }
IL2WASM_HOST_TIMES=1 IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 IL2WASM_IL_PHASES=${2:-2} IL2WASM_IL_ROUNDS_TRACE=1 \
  node tools/watch-run.mjs --gb ${GB:-12} --timeout ${TMO:-3000} -- node --stack-size=4000 host/run.mjs $M main -- \
  $(P "$SRC/tests/out/ms/f69.dll") -o $(P "$SRC/tests/out/ms/f69.self2.wasm") --framework $(P "$SRC/artifacts/framework")
