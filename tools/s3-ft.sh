#!/bin/bash
# In a branch worktree (on the homelab, through heavy.sh): the branch's framework into its own directory (FW=skip: as it
# is), then tools/frames-threads.mjs against it under tools/capped.mjs (an hour, 8 GB private bytes). Arguments go to
# frames-threads.mjs (default: --no-aot --forced --runs 3 idle).
B=$(basename "$PWD")
FWDIR=/c/Users/Levi/hl/s3-fw-$B
export DOTNET_GCHeapHardLimit=0x200000000
if [ "$FW" != skip ]; then
  rm -rf "$FWDIR"
  node tools/build-corelib.mjs --out "$FWDIR" 2>&1 | grep -E "error|laid out" | head -20
fi
ARGS=("$@")
[ ${#ARGS[@]} -eq 0 ] && ARGS=(--no-aot --forced --runs 3 idle)
node tools/capped.mjs 3600 8 node tools/frames-threads.mjs --fw "$FWDIR" "${ARGS[@]}"
