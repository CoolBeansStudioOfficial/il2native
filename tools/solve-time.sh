#!/bin/bash
# The type sets' and the whole compile's time on a few programs, with the solve's newer parts on and off (the compiler built
# in the tests project, IL2WASM_IL_PHASES=1): each program compiled N times (default 3) in each of the configurations below, the
# sum of the "type sets" phases over the rounds and the compile's last "at" time, the lowest of N for each.
#   bash tools/solve-time.sh [N] [program.cs ...]     (default programs: tools/hello42.cs tools/solve-time-cm.cs)
# configurations: base (IL2WASM_NO_PASS_THROUGH=1 IL2WASM_NO_STRING_CTOR_RESULT=1), pass (the default).
# usage on the homelab: bash tools/homelab.sh <branch> bash tools/solve-time.sh
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000
N=${1:-3}; shift
PROGS=${@:-"tools/hello42.cs tools/solve-time-cm.cs"}
if [ ! -f artifacts/framework/System.Private.CoreLib.dll ]; then node tools/build-corelib.mjs >/dev/null || exit 1; fi
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error "
T=tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll
mkdir -p tests/out/solve-time
for p in $PROGS; do
  for cfg in base pass; do
    case $cfg in
      base) E="IL2WASM_NO_PASS_THROUGH=1 IL2WASM_NO_STRING_CTOR_RESULT=1";;
      pass) E="";;
    esac
    best=999999; bestAt=999999
    for i in $(seq 1 $N); do
      out=$(env $E IL2WASM_IL_PHASES=1 dotnet $T framework artifacts/framework "$p" tests/out/solve-time/x.wasm 2>&1)
      ts=$(echo "$out" | awk '/phase +type sets/ {s+=$4} END {print s+0}')
      at=$(echo "$out" | awk '/phase/ {for(i=1;i<=NF;i++) if ($i=="at") a=$(i+1)} END {print a+0}')
      [ "$ts" -lt "$best" ] && best=$ts
      bestAt=$(awk -v a="$at" -v b="$bestAt" 'BEGIN {print (a<b)?a:b}')
    done
    echo "$p $cfg: type sets $best ms (lowest of $N), compile $bestAt s"
  done
done
