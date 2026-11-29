// A watchdog for a run: node tools/capped.mjs <timeout seconds> <private GB> <command> [args...]
// Runs the command (stdio inherited), sums the private bytes of its process tree every 3 s, and kills the tree when
// the sum passes the limit or the time is up (exit 124 for the time, 137 for the memory). Windows (PowerShell) only.
import { spawn, spawnSync } from 'node:child_process';
const [secs, gb, cmd, ...rest] = process.argv.slice(2);
const limit = +gb * 1024 ** 3;
const child = spawn(cmd, rest, { stdio: 'inherit', env: { DOTNET_GCHeapHardLimit: '0x200000000', ...process.env } });
let why = 0;
const ps = (pid) => {
  const script = `$ids=@(${pid}); $all=@(Get-CimInstance Win32_Process | Select ProcessId,ParentProcessId); $q=@(${pid}); while($q.Count){ $n=@(); foreach($p in $q){ foreach($c in $all){ if($c.ParentProcessId -eq $p -and $ids -notcontains $c.ProcessId){ $ids+=$c.ProcessId; $n+=$c.ProcessId } } }; $q=$n }; $s=0; foreach($i in $ids){ $pr=Get-Process -Id $i -ErrorAction SilentlyContinue; if($pr){ $s+=$pr.PrivateMemorySize64 } }; "$s $($ids -join ',')"`;
  const r = spawnSync('powershell', ['-NoProfile', '-NonInteractive', '-Command', script], { encoding: 'utf8' });
  const [sum, ids] = (r.stdout ?? '').trim().split(' ');
  return { sum: +sum || 0, ids: (ids ?? '').split(',').filter(Boolean) };
};
const kill = (code) => {
  why = code;
  for (const id of ps(child.pid).ids.reverse()) spawnSync('taskkill', ['/F', '/PID', id], { stdio: 'ignore' });
};
const t0 = Date.now();
const timer = setInterval(() => {
  if ((Date.now() - t0) / 1000 > +secs) { console.error(`capped: ${secs} s passed, killing`); kill(124); return; }
  const { sum } = ps(child.pid);
  if (sum > limit) { console.error(`capped: ${(sum / 1024 ** 3).toFixed(1)} GB private bytes, killing`); kill(137); }
}, 3000);
child.on('exit', (code) => { clearInterval(timer); process.exit(why || code || 0); });
