#!/bin/bash
# Compile a plain C# program with the IL front end (the IL tests' framework mode) and run it under node.
# usage: bash tools/il-cc.sh prog.cs   (writes prog.wasm; env switches such as IL2WASM_MEMSTATS=1 pass through)
cd "$(dirname "$0")/.."
export IL2WASM_FRAMEWORK=${IL2WASM_FRAMEWORK:-$PWD/artifacts/framework}
P=${1%.cs}
dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework "$IL2WASM_FRAMEWORK" "$P.cs" "$P.wasm" 2>&1 | tail -5
ls -la "$P.wasm"
node host/run.mjs "$P.wasm" main
echo "exit $?"
