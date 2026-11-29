#!/bin/bash
# The IL tests in one mode, for the homelab (bash tools/homelab.sh <branch> bash tools/il-modes.sh <mode> [filter]):
#   default   the shipped build (Release)
#   naive     IL2WASM_MEM_NAIVE=1 (Release)
#   checked   IL2WASM_IL_CHECKED=1 (Release)
#   verify    IL2WASM_VERIFY=1 (Debug: the plan's verifier is compiled in Debug builds only)
# Prints the failing lines and the totals. Builds the framework first (node tools/build-corelib.mjs).
mode=${1:-default}; filter=${2:-}
export DOTNET_GCHeapHardLimit=0x200000000
node tools/build-corelib.mjs > /dev/null 2>&1
cfg=Release
case "$mode" in
  naive) export IL2WASM_MEM_NAIVE=1 ;;
  checked) export IL2WASM_IL_CHECKED=1 ;;
  verify) export IL2WASM_VERIFY=1; cfg=Debug ;;
esac
dotnet build tests/Il2Wasm.IL.Tests -c $cfg -v q -nologo 2>&1 | grep -E " error " | head -3
start=$(date +%s)
timeout 7000 dotnet run --no-build --project tests/Il2Wasm.IL.Tests -c $cfg -- $filter > "il-modes-$mode.log" 2>&1
echo "mode $mode: exit $? in $(( $(date +%s) - start )) s"
grep -E "^\s+FAIL" "il-modes-$mode.log" | sort | head -60
tail -1 "il-modes-$mode.log"
# (what a failing program printed, and the lines the environment asks for: SHOWLOG=regex)
grep -a -A60 -E "^\s+FAIL" "il-modes-$mode.log" | grep -a -v warning | head -${SHOWLINES:-150}
[ -n "$SHOWLOG" ] && grep -a -E "$SHOWLOG" "il-modes-$mode.log" | head -60
