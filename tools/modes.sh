#!/bin/bash
# The IL tests in the given modes, in this worktree (run through tests/out/heavy.sh, on the homelab: tools/homelab.sh):
#   bash tools/modes.sh default naive verify checked cycles        (threads and threads-naive... as in the old s3-modes.sh)
# The framework goes into its own directory (not artifacts/), the heap is capped at 8 GB, each mode has a timeout, and a
# watchdog kills this worktree's own dotnet and node processes above 8 GB of private bytes. Each mode's log is
# $OUT/modes-<tag>-<mode>.log (OUT defaults to /c/Users/Levi/hl/out); its failures and totals are printed.
B=$(basename "$PWD")
OUT=${OUT:-/c/Users/Levi/hl/out}; mkdir -p "$OUT"
FWDIR=${FWDIR:-/c/Users/Levi/hl/fw-$B}
export IL2WASM_FRAMEWORK=$FWDIR
export DOTNET_GCHeapHardLimit=0x200000000
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(cygpath -w "$PWD/tools/watchdog.ps1")" -Tag "$B" -Log "$(cygpath -w "$OUT/watchdog-$B.log")" &
WD=$!
trap 'kill $WD 2>/dev/null' EXIT
if [ ! -f "$FWDIR/System.Private.CoreLib.dll" ] || [ "${FW:-0}" = 1 ]; then
  rm -rf "$FWDIR"
  timeout 3600 node tools/build-corelib.mjs --out "$FWDIR" 2>&1 | grep -E "error|laid out" | head -20
fi
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error " | head
for m in "$@"; do
  f=""
  case $m in
    default) envs="";;
    naive) envs="IL2WASM_MEM_NAIVE=1";;
    verify) envs="IL2WASM_VERIFY=1";;
    checked) envs="IL2WASM_IL_CHECKED=1";;
    cycles) envs=""; f=cycles;;
    cycles-checked) envs="IL2WASM_IL_CHECKED=1"; f=cycles;;
    threads) envs=""; f=threads;;
    *) envs="$m";;
  esac
  echo "=== mode $m ($envs) $f"
  s=$(date +%s)
  env $envs timeout 3600 dotnet "$PWD/tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll" $f > "$OUT/modes-$B-$m.log" 2>&1
  echo "($(( $(date +%s) - s )) s)"
  grep -E "FAIL|passed, " "$OUT/modes-$B-$m.log" | head -40
done
