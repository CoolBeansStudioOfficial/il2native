#!/bin/bash
# The IL tests in all four modes (default, naive, verify, checked) and the cycles filter, for a branch's gate.
# Run in a checkout, one heavy job at a time; each mode runs under tools/watch-run.mjs (8 GB on Windows, 90 minutes). Logs: tests/out/gate-<mode>.txt.
# usage: bash tools/gate-il.sh [filter]    ("" = all)
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000 IL2NATIVE_FRAMEWORK="$(pwd -W 2>/dev/null || pwd)/artifacts/framework"
dotnet build -c Release tests/Il2Native.IL.Tests -v q -nologo 2>&1 | grep -E " error |Warn.*0|Elapsed"
node tools/build-corelib.mjs 2>&1 | tail -3
F=$1
run() { # name, env...
  local n=$1; shift
  echo "=== $n $(date +%T)"
  env "$@" node tools/watch-run.mjs --gb 8 --timeout 5400 -- dotnet run -c Release --no-build --project tests/Il2Native.IL.Tests -- $F > "tests/out/gate-$n.txt" 2>&1
  echo "exit $?"; grep -E "passed|FAIL" "tests/out/gate-$n.txt" | tail -8
}
mkdir -p tests/out
run default X=1
run naive IL2NATIVE_MEM_NAIVE=1
run verify IL2NATIVE_VERIFY=1
run checked IL2NATIVE_IL_CHECKED=1
F=cycles
run cycles X=1
