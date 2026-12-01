#!/bin/bash
# The System.Text.Json probe compiled by il2wasm-il directly at one commit, with the phase trace on stderr (packages.mjs swallows it).
# usage: bash tools/stj-phases.sh <commit> [gb cap, default 12]      (for the homelab, inside tools/hl-detach.sh)
# With IL2WASM_IL_LIST_FUNCS=<file> set, the lowered functions are listed there and a histogram by namespace is printed at the end.
cd "$(dirname "$0")/.."
sha=${1:?commit}; gb=${2:-12}
self=$(git rev-parse HEAD)
git fetch -q origin
git reset -q --hard
git checkout -q --detach "$sha" || exit 3
git checkout -q origin/main -- tools/packages.mjs
echo "stj-phases at $(git log --oneline -1 | cut -c1-90)"
node tools/build-corelib.mjs > /dev/null 2>&1
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
probe=tests/Packages/SysJsonProbe
dotnet build $probe -c Release -nologo -v q 2>&1 | grep -E " error " | head -3
export DOTNET_GCHeapHardLimit=$(printf '0x%X' $((gb * 1024 * 1024 * 1024)))
export IL2WASM_IL_PHASES=1 IL2WASM_IL_ROUNDS_TRACE=1
mkdir -p tests/out/stjp
node tools/watch-run.mjs --gb "$gb" --timeout 3000 -- src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.exe $probe --no-build -o tests/out/stjp/probe.wasm --framework "$(pwd)/artifacts/framework"
echo "exit $?"
if [ -n "$IL2WASM_IL_LIST_FUNCS" ] && [ -f "$IL2WASM_IL_LIST_FUNCS" ]; then
  echo "functions: $(wc -l < "$IL2WASM_IL_LIST_FUNCS")"
  echo "namespaces (top 40):"
  sed -e 's/^\[[^]]*\]//' -e 's/(.*//' "$IL2WASM_IL_LIST_FUNCS" | awk -F. '{ if (NF >= 3) print $1 "." $2 "." $3; else print $0 }' | sort | uniq -c | sort -rn | head -40
fi
git reset -q --hard
git checkout -q --detach "$self"
