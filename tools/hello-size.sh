#!/bin/bash
# The size and compile time of a program (default: Console.WriteLine(42)) with each given switch set in turn, through the
# IL tests' framework mode. The framework is built if there is none.
#   bash tools/homelab.sh <branch> bash tools/hello-size.sh [prog.cs] [-- "" IL2WASM_NO_CONSOLE_IDIOM=1 ...]
# (the empty switch is the build as it is)
cd "$(dirname "$0")/.."
prog=tests/Conformance/145_size_hello.cs
if [ -n "$1" ] && [ "$1" != "--" ]; then prog=$1; shift; fi
[ "$1" = "--" ] && shift
switches=("$@")
[ ${#switches[@]} -eq 0 ] && switches=("" "IL2WASM_NO_CONSOLE_IDIOM=1")
export DOTNET_GCHeapHardLimit=0x200000000
if [ ! -f artifacts/framework/System.Private.CoreLib.dll ]; then
  bash tools/guarded.sh node tools/build-corelib.mjs || exit 1
fi
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error |rror\(s\)" 
mkdir -p tests/out/hello-size
for sw in "${switches[@]}"; do
  out=tests/out/hello-size/$(basename "$prog" .cs)${sw:+.}${sw//[^A-Za-z0-9_]/_}.wasm
  t0=$(date +%s.%N)
  env ${sw:+$sw} IL2WASM_CONSOLE_IDIOM_LOG=1 bash tools/guarded.sh dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework artifacts/framework "$prog" "$out" 2>&1 | grep -E "console idiom|error" | sort | uniq -c | head -8
  t1=$(date +%s.%N)
  printf '%s: %s bytes, compile %.1f s\n' "${sw:-as it is}" "$(stat -c %s "$out")" "$(echo "$t1 - $t0" | bc)"
  node host/run.mjs "$out" | head -3
done
