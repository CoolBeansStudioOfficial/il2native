#!/bin/bash
# NetWasm's suite compiled by il2wasm-il, for the homelab (bash tools/homelab.sh <branch> bash tools/netwasm-il.sh <label> [suite options]):
# the cases, the oracle's records and NetWasm's checkout come from the homelab's shared cache, copied once into a cache of
# this script's own (NWCACHE, default /c/Users/Levi/hl/nw-cache: about 0.5 GB), so a run here neither reads nor writes the
# shared results. Every case is compiled and run again (--force), shipped mode (MODES=checked,shipped for both). The heap is
# capped at 8 GB and tools/watchdog.ps1 kills this worktree's own processes above 8 GB of private bytes. The case-by-case
# results go to $OUT/netwasm-<label>.json, the report's totals are printed.
label=${1:?label}; shift
B=$(basename "$PWD")
OUT=${OUT:-/c/Users/Levi/hl/out}; mkdir -p "$OUT"
SRC=/c/Users/Levi/AppData/Local/il2wasm/netwasm
NWCACHE=${NWCACHE:-/c/Users/Levi/hl/nw-cache}
W=work-d0cecda45cc8
if [ ! -f "$NWCACHE/$W/cases.json" ]; then
  mkdir -p "$NWCACHE/$W"
  cp -r "$SRC/checkout-d0cecda45cc8" "$SRC/dotnet-win-x86" "$NWCACHE/"
  for f in "$SRC/$W"/*; do
    case $(basename "$f") in modules|results.json|report.json) ;; *) cp -r "$f" "$NWCACHE/$W/";; esac
  done
fi
export DOTNET_GCHeapHardLimit=0x200000000
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(cygpath -w "$PWD/tools/watchdog.ps1")" -Tag "$B" -Log "$(cygpath -w "$OUT/watchdog-$B.log")" &
WD=$!
trap 'kill $WD 2>/dev/null' EXIT
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
node tools/build-corelib.mjs > /dev/null 2>&1
export IL2WASM_COMPILE="{root}/src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.exe {dll} -o {out} --framework {root}/artifacts/framework {checked} {stress} {keep}"
rm -f "$NWCACHE/$W/results.json"
node tools/netwasm-suite.mjs run --cache "$NWCACHE" --checkout "$NWCACHE/checkout-d0cecda45cc8" --modes "${MODES:-shipped}" --par 4 --timeout 600 --force "$@"
node tools/netwasm-suite.mjs report --cache "$NWCACHE" --checkout "$NWCACHE/checkout-d0cecda45cc8" --modes "${MODES:-shipped}" 2>&1 | tail -25
cp "$NWCACHE/$W/results.json" "$OUT/netwasm-$label.json"
