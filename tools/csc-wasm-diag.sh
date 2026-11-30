#!/bin/bash
# The self-hosted Roslyn on each file, its diagnostics shown (csc-cmp.sh hides them):
#   CSCWASM=<module> bash tools/csc-wasm-diag.sh a.cs b.cs ...
cd "$(dirname "$0")/.."
for f in "$@"; do
  echo "== $f"
  bash tools/csc-wasm.sh "$f" "${f%.cs}.diag.dll" 2>&1 | grep -v "^$" | head -${DIAG_LINES:-8}
done
