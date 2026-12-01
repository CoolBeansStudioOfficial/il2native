#!/bin/bash
# Two commits' ComponentModel compile, back to back in one slot: A, B, B, A (so a drift in the machine's load shows). For the homelab, inside tools/hl-detach.sh.
# usage: bash tools/cm-ab.sh <commitA> <commitB>
cd "$(dirname "$0")/.."
a=${1:?commit A}; b=${2:?commit B}
self=$(git rev-parse HEAD)
git fetch -q origin
for sha in $a $b $b $a; do
  git reset -q --hard
  git checkout -q --detach "$sha" || exit 3
  echo "cm-ab: $(git log --oneline -1 | cut -c1-70)"
  t0=$(date +%s)
  bash tools/compile-bench.sh cm 12 3000 2>&1 | grep -a "\[watch\]\|sha256\|\*tests" | tr '\n' ' '
  echo "| wall $(( $(date +%s) - t0 )) s"
done
git reset -q --hard
git checkout -q --detach "$self"
