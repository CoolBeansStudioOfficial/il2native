#!/bin/bash
# hello42's module size with the canonical switch on and off: bash tools/canon-hello.sh
cd "$(dirname "$0")/.."
export DOTNET_GCHeapHardLimit=0x200000000
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E "rror\(s\)"
node tools/build-corelib.mjs 2>&1 | grep -E "laid out"
export IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
for m in 1 0; do
  IL2WASM_NO_CANONICAL=$m dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework artifacts/framework tools/hello42.cs /tmp/hello_$m.wasm 2>&1 | grep -v "^warning"
  echo "HELLO NO_CANONICAL=$m BYTES $(stat -c %s /tmp/hello_$m.wasm)"
done
cmp /tmp/hello_0.wasm /tmp/hello_1.wasm && echo "HELLO IDENTICAL"
