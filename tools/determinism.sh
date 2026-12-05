#!/bin/bash
# The determinism check: one fixed set of programs compiled from this commit, the sha256 of every module (and of the corelib) printed.
# Run it twice on each machine and compare the lines: any difference is a bug.
# usage: bash tools/determinism.sh <label> [items: hello bench thread canon cm]   (default: all; cm is the heavy one)
# DET_MODES="serial parallel" (the default): every item compiled once per mode, and within this run every mode's module
# must equal the first mode's (a line "MISMATCH" and exit 1 otherwise). Modes (shift 1, docs/design/SHIFT-1.md 3.4):
#   plain     the environment as it is
#   serial    IL2WASM_PARALLEL=0            parallel  IL2WASM_PARALLEL=1 (or $DET_PARALLEL)
#   cold      IL2WASM_CACHE=on, an empty cache directory     warm  IL2WASM_CACHE=on, the directory cold filled
#   verify    IL2WASM_CACHE=verify on that directory         dataflow  IL2WASM_DATAFLOW=1 (shift 6's engine; its bytes may
#             differ from the rounds', so put it first or alone: DET_MODES=dataflow)
# A switch the compiler does not have is not read: then the modes are the same compile twice. With one mode the lines
# are "<sha> <item> (<size> B)" as before; with several, the first mode's lines are those and the others' carry "@mode".
cd "$(dirname "$0")/.."
label=${1:?label}; shift
items=${*:-hello bench thread canon cm}
modes=${DET_MODES:-serial parallel}
export DOTNET_GCHeapHardLimit=0x300000000
out=tests/out/det; mkdir -p $out/$label tests/out/cb
cachedir=$out/$label/cache; rm -rf "$cachedir"
setmode() {
  unset IL2WASM_PARALLEL IL2WASM_CACHE IL2WASM_CACHE_DIR IL2WASM_DATAFLOW
  [ -n "$base_parallel" ] && export IL2WASM_PARALLEL=$base_parallel
  [ -n "$base_cache" ] && export IL2WASM_CACHE=$base_cache
  [ -n "$base_dataflow" ] && export IL2WASM_DATAFLOW=$base_dataflow
  case $1 in
    plain) ;;
    serial) export IL2WASM_PARALLEL=0 ;;
    parallel) export IL2WASM_PARALLEL=${DET_PARALLEL:-1} ;;
    cold) rm -rf "$cachedir"; export IL2WASM_CACHE=on IL2WASM_CACHE_DIR="$cachedir" ;;
    warm) export IL2WASM_CACHE=on IL2WASM_CACHE_DIR="$cachedir" ;;
    verify) export IL2WASM_CACHE=verify IL2WASM_CACHE_DIR="$cachedir" ;;
    dataflow) export IL2WASM_DATAFLOW=1 ;;
    *) echo "determinism.sh: no mode $1" >&2; exit 2 ;;
  esac
}
base_parallel=$IL2WASM_PARALLEL; base_cache=$IL2WASM_CACHE; base_dataflow=$IL2WASM_DATAFLOW
node tools/build-corelib.mjs > /dev/null 2>&1
dotnet build src/Il2Wasm.Cli -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
export IL2WASM_FRAMEWORK="$(pwd -W 2>/dev/null || pwd)/artifacts/framework"
T=tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll
echo "det $label commit $(git rev-parse --short=8 HEAD)"
echo "$(sha256sum artifacts/framework/System.Private.CoreLib.dll | cut -c1-16) corelib"
first=${modes%% *}; bad=0
declare -A ref
sum() {
  local h; h=$(sha256sum "$1" 2>/dev/null | cut -c1-16); h=${h:-none}
  if [ "$mode" = "$first" ]; then ref[$2]=$h; echo "$h $2 ($(stat -c %s "$1" 2>/dev/null || echo 0) B)"; [ -f "$1" ] && cp -f "$1" "${1%.wasm}@$first.wasm"
  else
    echo "$h $2@$mode ($(stat -c %s "$1" 2>/dev/null || echo 0) B)"
    [ "$h" != "${ref[$2]}" ] && { echo "MISMATCH $2: $first ${ref[$2]}, $mode $h"; bad=1; }
    [ -f "$1" ] && mv -f "$1" "${1%.wasm}@$mode.wasm"
  fi
}
for mode in $modes; do
setmode $mode
for it in $items; do
  case $it in
    hello)
      printf 'using System;\nclass P { static int Main() { Console.WriteLine("hello"); return 0; } }\n' > tests/out/cb/hello.cs
      dotnet $T framework $IL2WASM_FRAMEWORK tests/out/cb/hello.cs $out/$label/hello.wasm > /dev/null 2>&1; sum $out/$label/hello.wasm hello ;;
    thread)
      for f in t021_threads t022_threadpool; do
        dotnet $T framework $IL2WASM_FRAMEWORK tests/Il2Wasm.IL.Tests/ThreadPrograms/$f.cs $out/$label/$f.wasm > /dev/null 2>&1; sum $out/$label/$f.wasm $f
      done ;;
    canon)
      for f in f177_make_generic_from_names f178_canonical_box f193_canonical_partial_forms; do
        dotnet $T framework $IL2WASM_FRAMEWORK tests/Il2Wasm.IL.Tests/FrameworkPrograms/$f.cs $out/$label/$f.wasm > /dev/null 2>&1; sum $out/$label/$f.wasm $f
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
      DLL=$(ls /c/Users/Levi/AppData/Local/il2wasm/netwasm/work-*/cases/library-System.ComponentModel.Tests/bin/Release/net11.0/win-x86/case.dll 2>/dev/null | head -1)
      dotnet src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll "$DLL" -o $out/$label/cm.wasm --max-pages 65536 > /dev/null 2>&1; sum $out/$label/cm.wasm cm ;;
  esac
done
done
rm -rf "$cachedir"
# (the modules keep their plain names as the first mode made them; the other modes' are beside them as name@mode.wasm)
for f in $out/$label/*@$first.wasm; do [ -f "$f" ] && mv -f "$f" "${f%@$first.wasm}.wasm"; done
exit $bad
