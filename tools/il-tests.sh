#!/bin/bash
# The IL tests (optionally a filter) under the machine's limits: bash tools/homelab.sh <branch> bash tools/il-tests.sh [filter]
# (the mode by the environment: IL2WASM_MEM_NAIVE=1, IL2WASM_VERIFY=1, IL2WASM_IL_CHECKED=1, IL2WASM_NO_CONSOLE_IDIOM=1)
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000
if [ ! -f artifacts/framework/System.Private.CoreLib.dll ]; then bash tools/guarded.sh node tools/build-corelib.mjs || exit 1; fi
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error "
GUARD_SECONDS=${GUARD_SECONDS:-3000} bash tools/guarded.sh dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll "$@"
