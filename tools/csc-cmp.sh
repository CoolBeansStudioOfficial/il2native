#!/bin/bash
# Roslyn as WebAssembly against the .NET build on each file (the DLL named alike, in two directories): the DLLs may differ
# only in the bytes derived from a hash (the PE timestamp, the MVID, the PDB id and checksum) when the PDB differs, and the
# PDB records the runtime's version string (CoreLib's informational version), the framework's here.
# usage: bash tools/csc-cmp.sh a.cs b.cs ...   (Git Bash on Windows: cygpath)
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*"
DN=${DOTNET_ROOT:-/c/Program Files/dotnet}
REF=$(cygpath -m "$(ls -d "$DN/packs/Microsoft.NETCore.App.Ref/"*/ref/net11.0 | tail -1)")
for f in "$@"; do
  b=$(basename "${f%.cs}"); d=$(dirname "$f")/cmp; mkdir -p $d/net $d/self
  rm -f $d/net/$b.dll $d/self/$b.dll
  dotnet tools/selfhost-il/Csc/bin/Release/net11.0/il2native-csc.dll "$f" -r "$REF" -out $d/net/$b.dll > /dev/null 2>&1
  bash tools/csc-wasm.sh "$f" $d/self/$b.dll > /dev/null 2>&1
  if [ ! -f $d/self/$b.dll ]; then echo "FAIL (no output)  $f"; continue; fi
  if cmp -s $d/net/$b.dll $d/self/$b.dll; then echo "same  $f"; continue; fi
  n=$(cmp -l $d/net/$b.dll $d/self/$b.dll | wc -l); s1=$(stat -c %s $d/net/$b.dll); s2=$(stat -c %s $d/self/$b.dll)
  m=$(cmp -s $d/net/$b.pdb $d/self/$b.pdb && echo "pdb same" || echo "pdb differs")
  echo "differ in $n bytes (sizes $s1 $s2, $m)  $f"
done
