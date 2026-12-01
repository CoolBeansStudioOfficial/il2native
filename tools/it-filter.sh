#!/bin/bash
# The IL tests for the given filters, with the corelib rebuilt first (for the homelab, inside tools/hl-detach.sh).
# usage: bash tools/it-filter.sh <filter>...      e.g. f17 f18 f19
cd "$(dirname "$0")/.."
node tools/build-corelib.mjs > /dev/null 2>&1
export IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework" DOTNET_GCHeapHardLimit=0x200000000
dotnet build -c Release tests/Il2Wasm.IL.Tests -v q -nologo 2>&1 | grep -E " error " | head -3
for f in "$@"; do
  echo "== filter $f"
  dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll "$f" 2>&1 | grep -a "ok \|FAIL\|passed\|failed\|error\|skipped" | tail -40
done
