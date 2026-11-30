#!/bin/bash
# The size of the self-hosted compiler at each of the given commits: a temporary worktree of each, tools/selfhost-size.sh of THIS checkout run
# in it (that script is not in older commits), the module's bytes, its code and data sections, the build's time and memory. With HELLO=1 the
# module then compiles hello (a DLL of tests/out/validate, made by tools/selfhost-validate.sh) and the run is timed. SWITCHES="A=1 B=1" are
# set for both the build and the run (a switch that changes the build's output is what the sizes then show).
# On the homelab: bash tools/hl-detach.sh claude/selfhost-il sizes bash tools/selfhost-size-bisect.sh <sha> <sha> ...
SRC=$(cd "$(dirname "$0")/.." && pwd)
REPO=/c/Users/Levi/Documents/GitHub/cs2wasm
HELLO_DLL=$SRC/tests/out/validate/hello.dll
P() { echo "$1" | sed 's|^/c||; s|^[A-Za-z]:||'; }
for sha in "$@"; do
  W=/c/Users/Levi/hl/sz_$sha
  echo "=========== $sha ${SWITCHES:+with $SWITCHES}"
  git -C "$REPO" fetch -q origin 2>/dev/null
  rm -rf "$W"; git -C "$REPO" worktree prune
  git -C "$REPO" worktree add -q --detach "$W" "$sha" || { echo "no worktree"; continue; }
  s=$(date +%s)
  env $SWITCHES bash "$SRC/tools/selfhost-size.sh" "$W" 2>&1 | grep -vE "^\s*$|warning" | cut -c1-200
  echo "total $(( $(date +%s) - s )) s"
  if [ "$HELLO" = 1 ] && [ -f "$W/tests/out/bis/size.wasm" ]; then
    cd "$W"; ls -la "$HELLO_DLL" 2>&1 | cut -c1-120
    s=$(date +%s)
    env MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL="*" $SWITCHES IL2WASM_FS_ROOT=C:/ IL2WASM_PROCESSORS=1 node "$(cygpath -m "$SRC")/tools/watch-run.mjs" --gb 8 --timeout 600 -- node --stack-size=4000 host/run.mjs tests/out/bis/size.wasm main -- \
      $(P "$HELLO_DLL") -o $(P "$W/tests/out/bis/hello.out.wasm") --framework $(P "$W/artifacts/framework") 2>&1 | tail -4 | cut -c1-200
    echo "hello self-hosted: $(( $(date +%s) - s )) s, $(stat -c %s tests/out/bis/hello.out.wasm 2>/dev/null) bytes"
  fi
  cd "$SRC"
  git -C "$REPO" worktree remove --force "$W"
done
