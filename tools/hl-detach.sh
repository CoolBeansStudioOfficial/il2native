#!/bin/bash
# Like tools/homelab.sh, but the run is detached on the homelab (it survives this session and the ssh connection; a
# background tool task here dies after about ten minutes): the output goes to C:/Users/Levi/hl-logs/<name>.log, and
# <name>.done holds the exit code when it ends.
# usage: bash tools/hl-detach.sh <branch> <name> <command...>      (the command runs in the branch's worktree, inside heavy.sh)
#        bash tools/hl-detach.sh --tail <name> [lines]             (the log's end, and whether it is done)
#        bash tools/hl-detach.sh --kill <name>                     (stop it)

SSH() { ssh -o BatchMode=yes homelab '& "C:\Program Files\Git\bin\bash.exe" -l -s' 2>&1 | grep --line-buffered -v -E "post-quantum|store now, decrypt|server may need to be upgraded" || true; }
if [ "$1" = "--tail" ]; then
  echo "L=/c/Users/Levi/hl-logs; tail -n ${3:-30} \$L/$2.log; if [ -f \$L/$2.done ]; then echo \"[done] exit \$(cat \$L/$2.done)\"; else echo '[running]'; fi" | SSH; exit 0
fi
if [ "$1" = "--kill" ]; then
  echo "L=/c/Users/Levi/hl-logs; cat \$L/$2.pid | while read p; do taskkill //F //T //PID \$p; done; echo 137 > \$L/$2.done" | SSH; exit 0
fi
BR=${1:?branch}; NAME=${2:?name}; shift 2
CMD=$*
SAFE=$(echo "$BR" | tr '/' '_')
JOB=$(cat <<EOF
#!/bin/bash
L=/c/Users/Levi/hl-logs
echo \$\$ > \$L/$NAME.pid
rm -f \$L/$NAME.done
{
cd /c/Users/Levi/Documents/GitHub/cs2wasm
git fetch -q origin "+$BR:refs/hl/$SAFE"
C=\$(git rev-parse "refs/hl/$SAFE")
W=/c/Users/Levi/hl/$SAFE
if [ -d "\$W" ]; then cd "\$W"; git checkout -q --detach "\$C" 2>/dev/null || git -C /c/Users/Levi/Documents/GitHub/cs2wasm worktree remove --force "\$W"; fi
if [ ! -d "\$W" ]; then mkdir -p /c/Users/Levi/hl; git worktree add -q --detach "\$W" "\$C"; fi
cd "\$W"
git checkout -q --detach "\$C"
echo "[homelab] \$(git log --oneline -1 | cut -c1-80)  \$(date)"
bash /c/Users/Levi/Documents/GitHub/cs2wasm/tests/out/heavy.sh $CMD
RC=\$?
echo "[exit] \$RC"
echo \$RC > \$L/$NAME.done
} > \$L/$NAME.log 2>&1
EOF
)
{ echo "mkdir -p /c/Users/Levi/hl-logs; cat > /c/Users/Levi/hl-logs/$NAME.sh <<'JOBEOF'"; echo "$JOB"; echo "JOBEOF"; } | SSH
# (CIM's Create starts the process outside ssh's job, so it lives on after the connection closes)
ssh -o BatchMode=yes homelab "Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine='\"C:\\Program Files\\Git\\bin\\bash.exe\" -l /c/Users/Levi/hl-logs/$NAME.sh'} | Select-Object ReturnValue,ProcessId" 2>&1 | grep -v -E "post-quantum|store now|server may"
