// Runs a command with a timeout and a watchdog on the private bytes of its whole process tree (Windows), so a runaway
// run is killed before it fills the pagefile and the disk (the memory watchdog needs PowerShell: elsewhere only the
// timeout applies). usage:
//   node tools/watch-run.mjs --gb 12 --timeout 9000 [--log file] -- command args...
// Prints "[watch] peak private X GB, Y s, exit N" at the end; exit code is the command's (124 on timeout, 137 on memory).
import { spawn, spawnSync } from "node:child_process";
const a = process.argv.slice(2);
let gb = 8, timeout = 3600, i = 0;
for (; i < a.length && a[i] !== "--"; i++) { if (a[i] === "--gb") gb = +a[++i]; else if (a[i] === "--timeout") timeout = +a[++i]; }
const cmd = a.slice(i + 1);
const child = spawn(cmd[0], cmd.slice(1), { stdio: "inherit" });
const t0 = Date.now();
let peak = 0, why = 0;
function tree() {
    const ps = `$ids=@(${child.pid}); do { $n=$ids.Count; $ids=@($ids)+@(Get-CimInstance Win32_Process | ? { $ids -contains $_.ParentProcessId } | % { $_.ProcessId }) | Sort-Object -Unique } while ($ids.Count -gt $n); $s=0; foreach($i in $ids){ $p=Get-Process -Id $i -ErrorAction SilentlyContinue; if($p){ $s+=$p.PrivateMemorySize64 } }; "$s $($ids -join ',')"`;
    const r = spawnSync("powershell", ["-NoProfile", "-Command", ps], { encoding: "utf8" });
    const [s, ids] = (r.stdout || "").trim().split(" ");
    return { bytes: +s || 0, ids: (ids || "").split(",").filter(Boolean) };
}
function killAll(ids) { for (const id of ids) spawnSync("taskkill", ["/F", "/T", "/PID", id]); try { child.kill("SIGKILL"); } catch { } }
const timer = setInterval(() => {
    const { bytes, ids } = tree();
    if (bytes > peak) peak = bytes;
    if (bytes > gb * 2 ** 30) { why = 137; console.error(`[watch] private bytes ${(bytes / 2 ** 30).toFixed(2)} GB above ${gb} GB: killed`); killAll(ids); }
    else if ((Date.now() - t0) / 1000 > timeout) { why = 124; console.error(`[watch] timeout ${timeout} s: killed`); killAll(ids); }
}, 4000);
child.on("exit", code => {
    clearInterval(timer);
    console.error(`[watch] peak private ${(peak / 2 ** 30).toFixed(2)} GB, ${((Date.now() - t0) / 1000).toFixed(0)} s, exit ${why || code}`);
    process.exit(why || code || 0);
});
