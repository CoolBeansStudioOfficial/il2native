#!/bin/bash
# The shipped sizes of the ComponentModel case, the System.Text.Json probe and hello with the declared array types made constructed (default) and without
# (IL2WASM_NO_DECLARED_ARRAYS=1): bash tools/hl-detach.sh <branch> <name> bash tools/declared-arrays-size.sh
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000
for m in 1 0; do
  echo "== NO_DECLARED_ARRAYS=$m"
  for b in hello cm; do
    echo "-- $b"
    IL2WASM_NO_DECLARED_ARRAYS=$m bash tools/compile-bench.sh $b 2>&1 | grep -E "bytes|size|sha|error" | tail -3
  done
  echo "-- stj"
  IL2WASM_NO_DECLARED_ARRAYS=$m node tools/packages.mjs stj --shipped-only 2>&1 | grep -E "shipped:|FAIL|differ|rror"
done
echo SIZES-DONE
