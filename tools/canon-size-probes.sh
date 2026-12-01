#!/bin/bash
# The package probes' shipped sizes with shared canonical code on and off (IL2WASM_NO_CANONICAL=1): bash tools/canon-size-probes.sh [probes...]
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E "rror\(s\)"
for p in ${@:-stj di diopen markdig json}; do
  for m in 1 0; do
    echo "== $p NO_CANONICAL=$m"
    IL2WASM_NO_CANONICAL=$m node tools/packages.mjs $p --shipped-only 2>&1 | grep -E "shipped:|FAIL|differ|rror"
  done
done
