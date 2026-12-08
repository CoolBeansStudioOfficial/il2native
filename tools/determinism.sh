#!/bin/bash
# The determinism check: one fixed set of programs compiled from this commit, the sha256 of every module (and of the corelib) printed.
# Run it twice on each machine and compare the lines: any difference is a bug.
# usage: bash tools/determinism.sh <label> [items: hello hello42 bench thread canon cm]   (default: all; cm is the heavy one)
# CI's determinism job (ci.yml) runs it on Linux and on Windows and requires the same lines after the first on both.
cd "$(dirname "$0")/.."
label=${1:?label}; shift
items=${*:-hello hello42 bench thread canon cm}
export DOTNET_GCHeapHardLimit=0x300000000
out=tests/out/det; rm -rf $out/$label; mkdir -p $out/$label tests/out/cb
node tools/build-corelib.mjs > /dev/null 2>&1
dotnet build src/Il2Native.Cli -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
dotnet build tests/Il2Native.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
export IL2NATIVE_FRAMEWORK="$(pwd -W 2>/dev/null || pwd)/artifacts/framework"
T=tests/Il2Native.IL.Tests/bin/Release/net11.0/Il2Native.IL.Tests.dll
echo "det $label commit $(git rev-parse --short=8 HEAD)"
echo "$(sha256sum artifacts/framework/System.Private.CoreLib.dll | cut -c1-16) corelib"
# (framework.txt: the size and sha256 of every file of the framework, CoreLib's PDB and the libraries built from source included)
echo "$(sha256sum artifacts/framework/framework.txt | cut -c1-16) framework"
# (a module that did not compile is an error, not a line that could match the other machine's)
status=0
sum() { [ -s "$1" ] || { echo "MISSING $2 (did not compile)"; status=1; return; }; echo "$(sha256sum "$1" | cut -c1-16) $2 ($(stat -c %s "$1") B)"; }
for it in $items; do
  case $it in
    hello)
      printf 'using System;\nclass P { static int Main() { Console.WriteLine("hello"); return 0; } }\n' > tests/out/cb/hello.cs
      dotnet $T framework $IL2NATIVE_FRAMEWORK tests/out/cb/hello.cs $out/$label/hello.wasm > /dev/null 2>&1; sum $out/$label/hello.wasm hello ;;
    hello42)
      dotnet $T framework $IL2NATIVE_FRAMEWORK tools/hello42.cs $out/$label/hello42.wasm > /dev/null 2>&1; sum $out/$label/hello42.wasm hello42 ;;
    thread)
      for f in t021_threads t022_threadpool; do
        dotnet $T framework $IL2NATIVE_FRAMEWORK tests/Il2Native.IL.Tests/ThreadPrograms/$f.cs $out/$label/$f.wasm > /dev/null 2>&1; sum $out/$label/$f.wasm $f
      done ;;
    canon)
      for f in f177_make_generic_from_names f178_canonical_box f193_canonical_partial_forms; do
        dotnet $T framework $IL2NATIVE_FRAMEWORK tests/Il2Native.IL.Tests/FrameworkPrograms/$f.cs $out/$label/$f.wasm > /dev/null 2>&1; sum $out/$label/$f.wasm $f
      done ;;
    bench)
      node -e "
        import('./tools/il-build.mjs').then(({ ilBuild }) => {
          const { join, resolve } = require('node:path');
          const root = resolve('.');
          ilBuild(root, { sources: [join(root, 'tools', 'bench', 'Programs.cs')], main: 'static class IlMain { static void Main() => Bench.RunAll(); }', out: join(root, '$out', '$label', 'bench.wasm') });
        });" > /dev/null 2>&1
      sum $out/$label/bench.wasm bench ;;
    cm)
      DLL=$(ls /c/Users/Levi/AppData/Local/il2native/netwasm/work-*/cases/library-System.ComponentModel.Tests/bin/Release/net11.0/win-x86/case.dll 2>/dev/null | head -1)
      [ -n "$DLL" ] || { echo "cm skipped (no ComponentModel case on this machine)"; continue; }
      dotnet src/Il2Native.Cli/bin/Release/net11.0/il2native.dll "$DLL" -o $out/$label/cm.wasm --max-pages 65536 > /dev/null 2>&1; sum $out/$label/cm.wasm cm ;;
  esac
done
exit $status
