#!/bin/bash
# The size of the self-hosted compiler at each of the given commits (no run of it): a temporary worktree of each, tools/selfhost-size.sh of
# THIS checkout run in it (that script is not in older commits), the module's bytes, its code and data sections, the build's time and memory.
# On the homelab: bash tools/hl-detach.sh claude/selfhost-il sizes bash tools/selfhost-size-bisect.sh <sha> <sha> ...
SRC=$(cd "$(dirname "$0")/.." && pwd)
REPO=/c/Users/Levi/Documents/GitHub/cs2wasm
for sha in "$@"; do
  W=/c/Users/Levi/hl/sz_$sha
  echo "=========== $sha"
  git -C "$REPO" fetch -q origin 2>/dev/null
  rm -rf "$W"; git -C "$REPO" worktree prune
  git -C "$REPO" worktree add -q --detach "$W" "$sha" || { echo "no worktree"; continue; }
  s=$(date +%s)
  bash "$SRC/tools/selfhost-size.sh" "$W" 2>&1 | grep -vE "^\s*$" | cut -c1-200
  echo "total $(( $(date +%s) - s )) s"
  git -C "$REPO" worktree remove --force "$W"
done
