#!/bin/bash
# In a branch worktree (homelab, through heavy.sh): the branch's framework, then each named thread test
# (tests/Il2Wasm.IL.Tests/ThreadPrograms/<name>*.cs) compiled in the threaded build and run 200 times, 8 at once, every output
# the same as .NET's (the oracle's output is the expectation). usage: bash tools/s3-stress.sh t281 t282 ...   (FW=skip: reuse the framework)
B=$(basename "$PWD")
FWDIR=/c/Users/Levi/hl/s3-fw-$B
export DOTNET_GCHeapHardLimit=0x200000000
if [ "$FW" != skip ]; then
  rm -rf "$FWDIR"
  node tools/build-corelib.mjs --out "$FWDIR" 2>&1 | grep -E "error|laid out" | head
fi
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error " | head
OUT=/c/Users/Levi/hl/s3-stress-$B
mkdir -p "$OUT"
for t in "$@"; do
  f=$(ls tests/Il2Wasm.IL.Tests/ThreadPrograms/$t*.cs | head -1)
  node tools/capped.mjs 600 8 dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework "$FWDIR" "$f" "$OUT/$t.wasm" || { echo "compile of $t failed"; continue; }
  echo "=== $t"
  node tools/capped.mjs 1800 8 node tools/stress.mjs "$OUT/$t.wasm" --runs 200 --par 8 | tail -8
done
echo "=== tests: threads"
IL2WASM_FRAMEWORK=$FWDIR node tools/capped.mjs 3000 8 dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll threads 2>&1 | grep -E "FAIL|passed, " | head -30
