#!/bin/bash
# Runs a command under the machine's limits for a heavy job: DOTNET_GCHeapHardLimit 8 GB, a timeout (GUARD_SECONDS,
# default 1800), and a watchdog that kills the command's own process tree when its private bytes pass GUARD_GB (default
# 8) in total. Meant to sit inside tests/out/heavy.sh (tools/homelab.sh does that): the slot is the heavy lock's.
#   bash tools/homelab.sh <branch> bash tools/guarded.sh <command...>
export DOTNET_GCHeapHardLimit=${DOTNET_GCHeapHardLimit:-0x200000000}
LIMIT_GB=${GUARD_GB:-8}
"$@" &
pid=$!
winpid=$(cat /proc/$pid/winpid 2>/dev/null || echo $pid)
(
  start=$SECONDS
  while kill -0 $pid 2>/dev/null; do
    sleep 5
    if [ $((SECONDS - start)) -gt ${GUARD_SECONDS:-1800} ]; then echo "[guard] timeout" >&2; kill $pid 2>/dev/null; powershell -NoProfile -Command "Stop-Process -Id $winpid -Force -ErrorAction SilentlyContinue" ; break; fi
    gb=$(powershell -NoProfile -Command "\$all = Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId; \$ids = @($winpid); do { \$n = \$ids.Count; \$ids = @(\$ids) + @(\$all | Where-Object { \$ids -contains \$_.ParentProcessId } | ForEach-Object { \$_.ProcessId }) | Sort-Object -Unique } while (\$ids.Count -gt \$n); \$sum = 0; foreach (\$i in \$ids) { \$p = Get-Process -Id \$i -ErrorAction SilentlyContinue; if (\$p) { \$sum += \$p.PrivateMemorySize64 } }; [math]::Round(\$sum / 1GB, 2)" 2>/dev/null | tr -d '\r')
    if [ -n "$gb" ] && awk "BEGIN{exit !($gb > $LIMIT_GB)}"; then
      echo "[guard] $gb GB private bytes > $LIMIT_GB: killed" >&2
      powershell -NoProfile -Command "foreach (\$i in (Get-CimInstance Win32_Process | Where-Object { \$_.ParentProcessId -eq $winpid }).ProcessId) { Stop-Process -Id \$i -Force -ErrorAction SilentlyContinue }; Stop-Process -Id $winpid -Force -ErrorAction SilentlyContinue"
      break
    fi
  done
) &
wd=$!
wait $pid
rc=$?
kill $wd 2>/dev/null
exit $rc
