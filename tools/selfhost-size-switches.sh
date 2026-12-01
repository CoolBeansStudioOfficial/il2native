#!/bin/bash
# The self-hosted compiler's size at a commit with each switch off in turn (tools/selfhost-size-bisect.sh once per switch).
#   bash tools/hl-detach.sh claude/selfhost-il sw bash tools/selfhost-size-switches.sh <sha> IL2WASM_NO_A=1 IL2WASM_NO_B=1 ...
cd "$(dirname "$0")/.."
sha=$1; shift
for sw in "$@"; do SWITCHES="$sw" bash tools/selfhost-size-bisect.sh "$sha" 2>&1 | grep -E "^=|module bytes|^type:|total|watch" | sed 's/custom name.*//' | cut -c1-260; done
