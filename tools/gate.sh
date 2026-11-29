#!/bin/bash
# The preinit gate, one job after another through tools/homelab.sh (run from the desk, background it):
#   bash tools/gate.sh <branch> <base-branch> > log
# modes for the branch and the base, NetWasm for the base and the branch, bench and frames for the base and the branch.
BR=${1:-claude/preinit}; BASE=${2:-claude/preinit-base}
M="bash tools/modes.sh default naive verify checked cycles"
echo "##### modes branch"; bash tools/homelab.sh $BR $M
echo "##### modes base"; bash tools/homelab.sh $BASE $M
echo "##### netwasm base"; bash tools/homelab.sh $BASE bash tools/netwasm-il.sh base
echo "##### netwasm branch"; bash tools/homelab.sh $BR bash tools/netwasm-il.sh pre
echo "##### speed base"; bash tools/homelab.sh $BASE bash tools/speed.sh base both
echo "##### speed branch"; bash tools/homelab.sh $BR bash tools/speed.sh pre both
echo "##### gate done"
