#!/bin/bash
# The self-hosted Roslyn (csc.wasm, built by tools/selfhost-roslyn.sh) against the .NET build of the same Roslyn on every program
# of tests/selfhost/csc: each DLL must be the same bytes (tools/csc-cmp.sh). Meant to run detached on the homelab:
#   bash tools/hl-detach.sh <branch> cmp bash tools/selfhost-csc-compare.sh [wasm path] [files...]
cd "$(dirname "$0")/.."
export CSCWASM=${1:-C:/Users/Levi/hl/main/tests/out/roslyn/il2wasm-csc.wasm}
shift
dotnet build -c Release tools/selfhost-il/Csc -v q -nologo 2>&1 | grep -E " error |Elapsed"
files=("$@")
[ ${#files[@]} -eq 0 ] && files=(tests/selfhost/csc/n3.cs tests/selfhost/csc/*.cs)
date +%T
bash tools/csc-cmp.sh "${files[@]}"
date +%T
