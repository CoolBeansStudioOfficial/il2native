#!/bin/bash
# Compile one program with the IL front end, traced and timed, under a watchdog (heap cap, memory cap, timeout), and print
# the module's size and sha256 (the byte-identical check of the compile-time work). Meant to run through the heavy lock:
#   bash tools/hl-detach.sh claude/compile-speed cb-hello bash tools/compile-bench.sh hello
# usage: tools/compile-bench.sh <name> [gb cap, default 12] [timeout s, default 3600]
#   name: hello | cm (library-System.ComponentModel.Tests) | roslyn (il2wasm-csc) | a path to a .dll or a .cs
# env: PROFILE=1 samples the compiler with dotnet-trace (needs C:/Users/Levi/tools-trace on this machine), the trace goes
#      to tests/out/cb/<name>.speedscope.json; EXTRA="..." adds il2wasm-il options; any IL2WASM_* switch passes through.
cd "$(dirname "$0")/.."
NAME=${1:?name}; GB=${2:-12}; TO=${3:-3600}; WGB=${4:-$GB}
export DOTNET_GCHeapHardLimit=$(printf '0x%X' $((GB * 1024 * 1024 * 1024)))
export IL2WASM_FRAMEWORK="$(pwd -W)/artifacts/framework"
export IL2WASM_IL_PHASES=${IL2WASM_IL_PHASES:-1} IL2WASM_IL_ROUNDS_TRACE=${IL2WASM_IL_ROUNDS_TRACE:-1}
[ -n "$CLIDLL" ] || for p in src/Il2Wasm.IL.Cli tests/Il2Wasm.IL.Tests; do dotnet build -c Release $p -v q -nologo 2>&1 | grep -E " error |Elapsed"; done
[ -f artifacts/framework/System.Private.CoreLib.dll ] || node tools/build-corelib.mjs 2>&1 | tail -1
mkdir -p tests/out/cb
SRC=; DLL=
case "$NAME" in
  hello) printf 'using System;\nclass P { static int Main() { Console.WriteLine("hello"); return 0; } }\n' > tests/out/cb/hello.cs
         SRC=tests/out/cb/hello.cs ;;
  cm) DLL=$(ls /c/Users/Levi/AppData/Local/il2wasm/netwasm/work-*/cases/library-System.ComponentModel.Tests/bin/Release/net11.0/win-x86/case.dll | head -1) ;;
  roslyn) dotnet build -c Release tools/selfhost-il/Csc -p:IncludeSourceRevisionInInformationalVersion=false -v q -nologo 2>&1 | grep -E " error "
          DLL=tools/selfhost-il/Csc/bin/Release/net11.0/il2wasm-csc.dll ;;
  *.cs) SRC=$NAME ;;
  *) DLL=$NAME ;;
esac
OUT=tests/out/cb/$(basename $NAME .cs).wasm
if [ -n "$SRC" ]; then
  CLI="dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework $IL2WASM_FRAMEWORK $SRC $OUT"
else
  CLI="dotnet ${CLIDLL:-src/Il2Wasm.IL.Cli/bin/Release/net11.0/il2wasm-il.dll} $DLL -o $OUT --max-pages 65536 $EXTRA"
fi
date +%T
if [ "$PROFILE" = 1 ]; then
  # (the profiler starts the compiler itself, sampling the managed threads)
  export DOTNET_ROLL_FORWARD=Major
  TRACE=C:/Users/Levi/tools-trace/tools/net8.0/any/dotnet-trace.dll; [ -f $TRACE ] || TRACE=$(ls /c/Users/Levi/.dotnet/tools/.store/dotnet-trace/*/dotnet-trace/*/tools/net8.0/any/dotnet-trace.dll | head -1)
  node tools/watch-run.mjs --gb $WGB --timeout $TO -- dotnet $TRACE collect \
    --profile dotnet-sampled-thread-time --format speedscope -o tests/out/cb/$(basename $NAME .cs) -- $CLI
else
  node tools/watch-run.mjs --gb $WGB --timeout $TO -- $CLI
fi
echo "exit $?"
date +%T
ls -l $OUT && sha256sum $OUT
