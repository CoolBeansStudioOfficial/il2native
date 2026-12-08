#!/usr/bin/env bash
# usage: bash tools/ci-fanout.sh <shard> <shards> <copies> <command...>
#
# Runs <copies> copies of the test runner command at once, each on a finer shard of the programs: copy k of CI shard i
# of n gets IL2NATIVE_SHARD=(i*copies+k)/(n*copies). The runner compiles one program at a time and the compiler mostly
# uses one core, so a 4-core runner otherwise idles three of them. The checks that are no program still run once
# (Checks.FirstShard: global shard 0 only). Each copy's output is printed whole, in order, after all end; the exit
# status is 1 when any copy failed. IL2NATIVE_FANOUT=1 (or copies 1): one copy, the plain run.
set -u
shard=$1; shards=$2; copies=${IL2NATIVE_FANOUT:-$3}; shift 3
dir=$(mktemp -d)
pids=()
for ((k = 0; k < copies; k++)); do
  IL2NATIVE_SHARD=$((shard * copies + k))/$((shards * copies)) "$@" > "$dir/$k.log" 2>&1 &
  pids+=($!)
done
status=0
for ((k = 0; k < copies; k++)); do
  if wait "${pids[$k]}"; then code=0; else code=$?; status=1; fi
  echo "::group::copy $k of $copies (IL2NATIVE_SHARD=$((shard * copies + k))/$((shards * copies)), exit $code)"
  cat "$dir/$k.log"
  echo "::endgroup::"
  # (the failures again outside the fold, so that they show without opening it)
  grep -E "^   FAIL |unhandled:|passed, [0-9]+ failed" "$dir/$k.log" | sed "s/^/copy $k: /"
done
rm -rf "$dir"
exit $status
