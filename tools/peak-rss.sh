#!/usr/bin/env bash
# Runs a command and prints its wall time and peak resident set (Linux: the kernel's VmHWM of the process, read every
# second while it runs) on stderr when it ends: "[peak-rss] 1234 s, peak RSS 8012 MB, exit 0". The exit code is the
# command's. Used by selfhost.yml and docs/design/SHIFT-5.md's measurements (GNU time is not on every machine).
#   bash tools/peak-rss.sh command args...
start=$(date +%s)
"$@" &
pid=$!
hwm=0
while kill -0 "$pid" 2>/dev/null; do
  k=$(awk '/^VmHWM:/ {print $2}' "/proc/$pid/status" 2>/dev/null)
  [ -n "$k" ] && [ "$k" -gt "$hwm" ] && hwm=$k
  sleep 1
done
wait "$pid"
code=$?
echo "[peak-rss] $(( $(date +%s) - start )) s, peak RSS $(( hwm / 1024 )) MB, exit $code" >&2
exit $code
