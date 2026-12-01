#!/bin/bash
# The System.Text.Json probe (packages.mjs stj, shipped) at one commit, with the peak measured (for the homelab, inside tools/hl-detach.sh).
# usage: bash tools/stj-probe.sh <commit> [gb cap, default 12]
# It checks the commit out detached in this worktree, rebuilds the corelib and the compiler, and runs the probe under tools/watch-run.mjs.
# The harness (tools/packages.mjs) is main's newest: an older one builds the native library with a clang the homelab does not have.
cd "$(dirname "$0")/.."
sha=${1:?commit}; gb=${2:-12}
self=$(git rev-parse HEAD)
git fetch -q origin
git reset -q --hard
git checkout -q --detach "$sha" || exit 3
git checkout -q origin/main -- tools/packages.mjs
echo "stj-probe at $(git log --oneline -1 | cut -c1-90)"
node tools/build-corelib.mjs > /dev/null 2>&1
dotnet build src/Il2Wasm.IL.Cli -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
export DOTNET_GCHeapHardLimit=$(printf '0x%X' $((gb * 1024 * 1024 * 1024)))
node tools/watch-run.mjs --gb "$gb" --timeout 3000 -- node tools/packages.mjs ${PROBE:-stj} --shipped-only
echo "exit $?"
git reset -q --hard
git checkout -q --detach "$self"
