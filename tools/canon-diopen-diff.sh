#!/bin/bash
# What the shared canonical code adds to a probe: its module with the switch off and on, and the functions that differ (tools/fnsizes.mjs).
# usage: bash tools/canon-diopen-diff.sh [probe]   (default diopen)
cd "$(dirname "$0")/.."
P=${1:-diopen}
export DOTNET_GCHeapHardLimit=0x200000000 IL2WASM_NAMES=1
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E "rror\(s\)"
D=$(node -e "console.log(require('path').join(process.cwd(),'tests','out','packages'))")
for m in 1 0; do
  IL2WASM_NO_CANONICAL=$m node tools/packages.mjs $P --shipped-only 2>&1 | grep -E "shipped:|rror"
  W=$(find tests/out -path "*run-$P/shipped/probe.wasm" | head -1)
  cp "$W" /tmp/$P-$m.wasm
  echo "saved /tmp/$P-$m.wasm $(stat -c %s /tmp/$P-$m.wasm)"
done
node tools/fnsizes.mjs /tmp/$P-1.wasm /tmp/$P-0.wasm 70
node tools/wasm-sections.mjs /tmp/$P-1.wasm 2>&1 | head -20
node tools/wasm-sections.mjs /tmp/$P-0.wasm 2>&1 | head -20
