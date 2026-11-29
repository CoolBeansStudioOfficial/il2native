#!/bin/bash
# The IL tests in the four modes, one after the other (bash tools/homelab.sh <branch> bash tools/il-modes-all.sh).
for m in default naive checked verify; do bash tools/il-modes.sh $m; done
