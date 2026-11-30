#!/bin/bash
# The generic definitions the shared canonical code is made for in a probe (IL2WASM_TRACE_CANON=1): bash tools/canon-trace.sh [probe]
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000 IL2WASM_TRACE_CANON=1
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E "rror\(s\)"
node tools/packages.mjs ${1:-diopen} --shipped-only 2>&1 | grep -E "open instance|shipped:" | sort | uniq
