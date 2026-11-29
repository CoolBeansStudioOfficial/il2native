#!/bin/bash
# In a branch worktree (on the homelab, through heavy.sh): the branch's framework into its own directory, then the IL tests
# in the given modes (default naive verify checked; threads, threads-naive, threads-checked, threads-verify, cycles), each
# mode's summary and failures. Logs: /c/Users/Levi/hl/s3-mode-<branch dir>-<mode>.log. A copy of S3's first modes script.
#   FW=skip: reuse the framework directory as it is (no rebuild)
B=$(basename "$PWD")
FWDIR=/c/Users/Levi/hl/s3-fw-$B
export IL2WASM_FRAMEWORK=$FWDIR
export DOTNET_GCHeapHardLimit=0x200000000
if [ "$FW" != skip ]; then
  rm -rf "$FWDIR"
  node tools/build-corelib.mjs --out "$FWDIR" 2>&1 | grep -E "error|laid out" | head -20
fi
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error " | head
for m in "$@"; do
  f=""
  case $m in
    default) envs="";;
    naive) envs="IL2WASM_MEM_NAIVE=1";;
    verify) envs="IL2WASM_VERIFY=1";;
    checked) envs="IL2WASM_IL_CHECKED=1";;
    threads) envs=""; f=threads;;
    threads-naive) envs="IL2WASM_MEM_NAIVE=1"; f=threads;;
    threads-checked) envs="IL2WASM_IL_CHECKED=1"; f=threads;;
    threads-verify) envs="IL2WASM_VERIFY=1"; f=threads;;
    cycles) envs=""; f=cycles;;
    plugins) envs=""; f=plugins;;
    *) echo "unknown mode $m"; continue;;
  esac
  echo "=== mode $m ($envs) $f"
  s=$(date +%s)
  env $envs timeout 3600 dotnet "$PWD/tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll" $f > "/c/Users/Levi/hl/s3-mode-$B-$m.log" 2>&1
  echo "($(( $(date +%s) - s )) s)"
  grep -E "FAIL|passed, " "/c/Users/Levi/hl/s3-mode-$B-$m.log" | head -40
done
