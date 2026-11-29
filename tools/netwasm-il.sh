#!/bin/bash
# NetWasm's suite compiled by il2wasm-il, for the homelab (bash tools/homelab.sh <branch> bash tools/netwasm-il.sh [suite options]):
# the compile command goes in the environment, because homelab.sh splits its arguments into words. The heap is capped at 8 GB
# and tools/watchdog.ps1 kills this worktree's own processes above 8 GB of private bytes. RESULTS=<name> copies the case-by-case
# results (results.json) to $OUT/netwasm-<name>.json when the run ends.
B=$(basename "$PWD")
OUT=${OUT:-/c/Users/Levi/hl/out}; mkdir -p "$OUT"
export DOTNET_GCHeapHardLimit=0x200000000
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(cygpath -w "$PWD/tools/watchdog.ps1")" -Tag "$B" -Log "$(cygpath -w "$OUT/watchdog-$B.log")" &
WD=$!
trap 'kill $WD 2>/dev/null' EXIT
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
node tools/build-corelib.mjs > /dev/null 2>&1
export IL2WASM_COMPILE="{root}/src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.exe {dll} -o {out} --framework {root}/artifacts/framework {checked}"
node tools/netwasm-suite.mjs all --oracle-here --par 4 --timeout 600 "$@"
rc=$?
if [ -n "$RESULTS" ]; then cp "/c/Users/Levi/AppData/Local/il2wasm/netwasm/work-d0cecda45cc8/results.json" "$OUT/netwasm-$RESULTS.json"; fi
exit $rc
