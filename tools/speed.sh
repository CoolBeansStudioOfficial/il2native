#!/bin/bash
# In a worktree on the homelab (tools/homelab.sh <branch> bash tools/speed.sh <label> [bench|frames|both] [K=V ...]):
# bench.mjs and frames.mjs (the IL front end) against the NativeAOT-LLVM WebAssembly builds made on the desk machine
# (AOT=/c/Users/Levi/hl/speed-s1). The framework goes into the worktree's own directory, the heap is capped at 8 GB, each
# run has a timeout and tools/watchdog.ps1 kills this worktree's own processes above 8 GB of private bytes.
# Results: $OUT/<label>-bench.json and <label>-frames.json (OUT defaults to /c/Users/Levi/hl/out).
label=${1:?label}; what=${2:-both}; shift; shift
B=$(basename "$PWD")
OUT=${OUT:-/c/Users/Levi/hl/out}; mkdir -p "$OUT"
AOT=${AOT:-/c/Users/Levi/hl/speed-s1}
FWDIR=${FWDIR:-/c/Users/Levi/hl/fw-$B}
export DOTNET_GCHeapHardLimit=0x200000000
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(cygpath -w "$PWD/tools/watchdog.ps1")" -Tag "$B" -Log "$(cygpath -w "$OUT/watchdog-$B.log")" &
WD=$!
trap 'kill $WD 2>/dev/null' EXIT
if [ "${FW:-0}" = 1 ] || [ ! -f "$FWDIR/System.Private.CoreLib.dll" ]; then
  rm -rf "$FWDIR"
  timeout 3600 node tools/build-corelib.mjs --out "$FWDIR" 2>&1 | grep -E "error|laid out" | head -20
fi
for kv in "$@"; do export "$kv"; done
if [ $what != frames ]; then
  timeout 2400 node tools/bench.mjs --aot-dir $AOT/naot-bench --fw "$FWDIR" --runs ${RUNS:-3} --json "$OUT/$label-bench.json"
fi
if [ $what != bench ]; then
  timeout 2400 node tools/frames.mjs --aot-dir $AOT/naot-frames --fw "$FWDIR" --runs ${RUNS:-3} --js-young 32 --json "$OUT/$label-frames.json" $SCENES
fi
