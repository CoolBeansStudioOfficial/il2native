#!/bin/bash
# Roslyn as WebAssembly on each given file, reporting whether it ended: bash tools/csc-bisect.sh a.cs b.cs ...
cd "$(dirname "$0")/.."
for f in "$@"; do
  rm -f "${f%.cs}.self.dll"
  r=$(bash tools/csc-wasm.sh "$f" 2>&1 | grep -E "Error|error|RuntimeError|Unhandled|Exception" | head -2 | tr '\n' ' ')
  if [ -f "${f%.cs}.self.dll" ]; then echo "ok    $f $r"; else echo "FAIL  $f $r"; fi
done
