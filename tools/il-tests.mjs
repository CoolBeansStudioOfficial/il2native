// node tools/il-tests.mjs [options] [name-prefix ...]
// The whole IL test suite (tests/Il2Native.IL.Tests) in parallel on this machine: the default run (the checks that are no
// program, Programs, FrameworkPrograms, RuntimePrograms), cycles and threads, in the shipped and the checked build. Each job
// (one program, or one group of checks) runs in a long-lived worker process (Il2Native.IL.Tests.dll worker, Program.cs), as the
// serial run runs it; the jobs are handed out longest first by the times of the last run (tests/out/il-times.json).
// The heavy programs (HEAVY below, and any job whose last run alone peaked past 1.5 GB: tests/out/il-peaks.json) each run
// alone in a fresh process of their own with an 8 GB heap; every other worker's heap is capped at 2 GB (DOTNET_GCHeapHardLimit).
// Memory: a job starts on a host only while the host's available memory, less what the jobs started there lately may still
// take (a normal job 1.5 GB for its first 20 s, a heavy one its last peak, each less its worker's working set), stays above 2 GB; the heavy jobs together
// take at most 70% of what the host had free at the start. A remote host's available memory is read every 5 s over ssh.
// A worker that dies, or a job that runs out of memory, is run again alone in a fresh heavy process, and the runner says so
// (its peak then makes it heavy from the next run on). Nothing else is retried.
//
// options:
//   --modes shipped,checked     the builds (default both; checked = IL2NATIVE_IL_CHECKED=1)
//   --suites default,cycles,threads   (default all three)
//   --jobs N                    worker processes at once (default: logical cores)
//   --mem GB                    the memory this machine's workers may take (default: what is available at the start)
//   --worker-heap GB            each normal worker's heap cap (default 2; a job that runs out of it is run again alone)
//   --timeout S                 one job's limit in seconds (default 1200)
//   --remote host,dir,jobs,GB   also run up to `jobs` workers, in at most GB, on another machine over ssh (repeatable): its checkout at dir
//                               must be this commit, built (dotnet build il2native.sln -c Release) with its framework
//   --list                      print the jobs in their order and exit
//   --no-build                  do not build the test project first
// .NET's output for each program is kept in tests/out/oracle-cache (by a hash of the program and the .NET version; IL2NATIVE_ORACLE_CACHE).
// name prefixes: only the programs (or groups) whose name starts with one of them.
// The full log is tests/out/il-tests/<mode>.log (every job's output, in name order); failures are printed at the end.
// Exit status 1 when anything failed.
import { spawn, execFileSync } from 'node:child_process';
import { readdirSync, readFileSync, writeFileSync, mkdirSync, existsSync, statSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { cpus, totalmem, freemem } from 'node:os';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const testsDir = join(root, 'tests', 'Il2Native.IL.Tests');
const dll = join(testsDir, 'bin', 'Release', 'net11.0', 'Il2Native.IL.Tests.dll');
const outDir = join(root, 'tests', 'out', 'il-tests');
const timesFile = join(root, 'tests', 'out', 'il-times.json');
const peaksFile = join(root, 'tests', 'out', 'il-peaks.json');

// the programs that use up to 8 GB: alone, in a fresh process each
const HEAVY = ['f218', 'f448', 'f449', 'f451', 'f501', 'f199', 'f219', 't483', 'f196', 'fil14'];   // (fil14, f196: a dynamic binder or expression trees, past 2 GB in a shared worker, 2026-12-08; f218_dynamic_binder: ~260 s on the desk too; f199, f219, t483: out of memory in a shared worker on the homelab, 2026-12-08)

const argv = process.argv.slice(2);
const opt = (name, def) => { const i = argv.indexOf(name); if (i < 0) return def; const v = argv[i + 1]; argv.splice(i, 2); return v; };
const flag = (name) => { const i = argv.indexOf(name); if (i < 0) return false; argv.splice(i, 1); return true; };
const modes = opt('--modes', 'shipped,checked').split(',').filter(Boolean);
const suites = opt('--suites', 'default,cycles,threads').split(',').filter(Boolean);
const maxJobs = +opt('--jobs', cpus().length);
const GB = 1 << 30;
const memBudget = +opt('--mem', (freemem() / GB).toFixed(1)) * GB;
const workerHeap = +opt('--worker-heap', 2) * GB;
// (a host's available memory, whatever else runs on it, never planned below this)
const freeFloor = 2 * GB;
const heavyHeap = 8 * GB;
const timeoutMs = +opt('--timeout', 1200) * 1000;
const listOnly = flag('--list');
const noBuild = flag('--no-build');
const remotes = []; for (let r; (r = opt('--remote', null)) != null;) remotes.push(r);
const prefixes = argv.filter((a) => !a.startsWith('--'));

if (!noBuild) execFileSync('dotnet', ['build', testsDir, '-c', 'Release', '-v', 'q', '-nologo'], { stdio: ['ignore', 'inherit', 'inherit'], cwd: root });

// ---- the jobs
const MB = 1 << 20;
const peaks = existsSync(peaksFile) ? JSON.parse(readFileSync(peaksFile, 'utf8')) : {}; // (MB: the heavy jobs' fresh processes; worker: the normal workers' largest)
const progs = (dir) => readdirSync(join(testsDir, dir)).filter((f) => f.endsWith('.cs') || f.endsWith('.il')).map((f) => f.slice(0, -3)).sort();
const groups = (() => {
  const out = execFileSync('dotnet', [dll, 'worker'], { input: 'list-groups\n', cwd: root, encoding: 'utf8' });
  return out.split('\u0001end')[0].trim().split(' ');
})();
const jobs = [];
const add = (mode, suite, kind, a, b) => {
  const name = b ?? a;
  if (prefixes.length && !prefixes.some((p) => name.startsWith(p))) return;
  const line = b === undefined ? `${kind} ${a}` : `${kind} ${a} ${b}`;
  const key = `${mode} ${line}`;
  // (heavy: named below, or a job whose last run alone peaked past what a normal worker has room for)
  jobs.push({ mode, suite, line, name, key, heavy: HEAVY.some((h) => name.startsWith(h)) || (peaks[key] ?? 0) * MB > workerHeap * 0.75 });
};
for (const mode of modes) {
  if (suites.includes('default')) {
    for (const g of groups) add(mode, 'default', 'group', g);
    for (const p of progs('Programs')) add(mode, 'default', 'prog', 'Programs', p);
    for (const p of progs('FrameworkPrograms')) add(mode, 'default', 'prog', 'FrameworkPrograms', p);
    // (RuntimePrograms compile each program as both builds themselves: run once, in the first mode)
    if (mode === modes[0]) { add(mode, 'default', 'rt', 'r00'); for (const p of progs('RuntimePrograms')) add(mode, 'default', 'rt', p); }
  }
  if (suites.includes('cycles')) for (const p of progs('CyclePrograms')) add(mode, 'cycles', 'prog', 'CyclePrograms', p);
  if (suites.includes('threads')) for (const p of progs('ThreadPrograms')) add(mode, 'threads', 'prog', 'ThreadPrograms', p);
}

// ---- longest first: the last run's times; without one, heavy first, then by source size
const times = existsSync(timesFile) ? JSON.parse(readFileSync(timesFile, 'utf8')) : {};
const guess = (j) => {
  if (times[j.key] != null) return times[j.key];
  if (j.heavy) return 600_000;
  const [, dir, name] = j.line.split(' ');
  const file = j.line.startsWith('prog') ? join(testsDir, dir, name + '.cs') : null;
  return 8000 + (file && existsSync(file) ? statSync(file).size : 0);
};
for (const j of jobs) j.cost = guess(j);
jobs.sort((a, b) => b.cost - a.cost);
if (listOnly) { for (const j of jobs) console.log(`${(j.cost / 1000).toFixed(1).padStart(7)} s  ${j.heavy ? 'heavy ' : ''}${j.key}`); process.exit(0); }

// ---- the hosts and their workers
// (what a job may still take once started: a heavy one its last peak and a tenth (6 GB before one is known), a normal one
// 1.5 GB: the workers hand their memory back between jobs, Program.cs Worker)
const heavyReserve = (job) => peaks[job.key] ? Math.min(heavyHeap, Math.max(2 * GB, peaks[job.key] * 1.1 * MB)) : 6 * GB;
const workerReserve = 1.5 * GB;
const pendingMs = 20_000;
// (the heavy jobs together take at most this much of what a host had, so that the others keep running beside them)
const heavyShare = 0.7;
let workerPeak = 0, ended = false;
const vars = (mode, heap, oracleDir) => ({
  DOTNET_GCHeapHardLimit: '0x' + heap.toString(16),
  IL2NATIVE_IL_CHECKED: mode === 'checked' ? '1' : '0',
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  // (.NET's output for each program, asked once for both builds and kept for the next run: Build.Oracle)
  IL2NATIVE_ORACLE_CACHE: oracleDir,
});
const host = (name, maxJobs, budget, launch, local) => ({ name, maxJobs, budget, launch, local, live: 0, heavyUsed: 0, workers: new Set(), avail: local ? freemem : null, idle: { shipped: [], checked: [] } });
const hosts = [host('local', maxJobs, memBudget, (mode, heap) =>
  spawn('dotnet', [dll, 'worker'], { cwd: root, env: { ...process.env, ...vars(mode, heap, process.env.IL2NATIVE_ORACLE_CACHE ?? join(root, 'tests', 'out', 'oracle-cache')) }, stdio: 'pipe' }), true)];
// (--remote ssh-host,dir,jobs,GB: more workers on another machine, through ssh; its checkout at dir is this commit, built, with
// its framework. A Windows host (dir with a drive letter) runs them under cmd, any other under sh)
for (const spec of remotes) {
  const [sshHost, dir, jobs, gb] = spec.split(',');
  const win = /^[A-Za-z]:/.test(dir);
  const sep = win ? '\\' : '/';
  const rdll = [dir, 'tests', 'Il2Native.IL.Tests', 'bin', 'Release', 'net11.0', 'Il2Native.IL.Tests.dll'].join(sep);
  const oracle = [dir, 'tests', 'out', 'oracle-cache'].join(sep);
  hosts.push(host(sshHost, +jobs, +gb * GB, (mode, heap) => {
    const v = Object.entries(vars(mode, heap, oracle));
    const cmd = win
      ? `cmd /c "${v.map(([k, x]) => `set ${k}=${x}&& `).join('')}cd /d ${dir}&& dotnet ${rdll} worker"`
      : `cd '${dir}' && ${v.map(([k, x]) => `${k}='${x}'`).join(' ')} dotnet '${rdll}' worker`;
    return spawn('ssh', ['-o', 'BatchMode=yes', '-T', sshHost, cmd], { stdio: 'pipe' });
  }, false));
  // (its available memory every 5 s, in MB, one number a line)
  const h = hosts.at(-1);
  const poll = win
    ? ['powershell', '-NoProfile', '-EncodedCommand', Buffer.from('while (1) { [Console]::WriteLine((Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory).AvailableMBytes); Start-Sleep 5 }', 'utf16le').toString('base64')].join(' ')
    : `while :; do awk '/MemAvailable/ { print int($2 / 1024) }' /proc/meminfo; sleep 5; done`;
  const m = spawn('ssh', ['-o', 'BatchMode=yes', '-T', sshHost, poll], { stdio: ['ignore', 'pipe', 'ignore'] });
  let last = null;
  m.stdout.setEncoding('utf8');
  m.stdout.on('data', (d) => { const v = d.trim().split(/\s+/).map(Number).filter((x) => x > 0).at(-1); if (v) last = v * MB; });
  h.avail = () => last ?? h.budget;
  h.monitor = m;
}

function startWorker(h, mode, heavy, reserve) {
  const p = h.launch(mode, heavy ? heavyHeap : workerHeap);
  const w = { p, h, mode, heavy, reserve: heavy ? reserve : workerReserve, buf: '', job: null, dead: false };
  h.live++; h.workers.add(w); if (heavy) h.heavyUsed += w.reserve;
  const onData = (d) => {
    // (the worker's working set, every 2 s: taken out wherever it fell)
    w.buf = (w.buf + d).replace(/\u0001mem (\d+)\r?\n/g, (_, mb) => { w.rss = +mb * MB; return ''; });
    drain(w);
  };
  p.stdout.setEncoding('utf8'); p.stderr.setEncoding('utf8');
  p.stdout.on('data', onData); p.stderr.on('data', onData);
  p.on('exit', (code, sig) => {
    w.dead = true; h.live--; h.workers.delete(w); if (heavy) h.heavyUsed -= w.reserve;
    const i = h.idle[mode].indexOf(w); if (i >= 0) h.idle[mode].splice(i, 1);
    if (w.job) finish(w, { died: `the worker on ${h.name} ended (${sig ?? 'exit ' + code})` });
    schedule();
  });
  return w;
}
function drain(w) {
  for (;;) {
    const at = w.buf.indexOf('\u0001end ');
    if (at < 0 || !w.job) return;
    const nl = w.buf.indexOf('\n', at);
    if (nl < 0) return;
    const [passed, failed, ms, peak] = w.buf.slice(at + 5, nl).trim().split(' ').map(Number);
    const text = w.buf.slice(0, at);
    w.buf = w.buf.slice(nl + 1);
    if (!w.heavy && w.h.local && peak > workerPeak) workerPeak = peak;
    finish(w, { passed, failed, ms, peak, text });
  }
}

const results = new Map(); // key -> result
const queue = [...jobs];
const t0 = Date.now();
let done = 0, retried = [];
function run(w, job) {
  w.job = job; job.start = Date.now(); job.host = w.h.name;
  w.timer = setTimeout(() => { job.timedOut = true; w.p.kill(); }, timeoutMs);
  w.p.stdin.write(job.line + '\n');
}
function finish(w, r) {
  const job = w.job; w.job = null; clearTimeout(w.timer);
  r.text = (w.buf && r.died ? w.buf : '') + (r.text ?? '');
  if (r.died) w.buf = '';
  const oom = /OutOfMemoryException|GCHeapHardLimit|heap hard limit/i.test(r.text);
  if ((r.died || oom) && !job.timedOut && !job.retry) {
    // (again alone, in a fresh heavy process: a worker's heap cap, or something an earlier job left, may be the cause)
    retried.push(`${job.key}: ${r.died ?? 'out of memory'}`);
    queue.unshift({ ...job, heavy: true, retry: true });
  } else {
    if (r.died) { r.passed = 0; r.failed = 1; r.text += `\n   FAIL ${job.key}: ${job.timedOut ? `timed out after ${timeoutMs / 1000} s` : r.died}\n`; }
    r.ms ??= Date.now() - job.start;
    const tm = /\u0001time (\d+) (\d+) (\d+)/.exec(r.text);
    r.text = r.text.replace(/\u0001time .*\n/, '');
    results.set(job.key, { ...r, job, times: tm ? tm.slice(1).map(Number) : null });
    if (r.failed > 0) console.log(`  FAIL ${job.key} (${job.host}): ${r.text.split('\n').filter((l) => l.startsWith('   FAIL ')).map((l) => l.slice(8)).join(' | ').slice(0, 300)}`);
    done++;
  }
  if (w.heavy) w.p.stdin.end();
  else if (!w.dead) w.h.idle[w.mode].push(w);
  schedule();
}
// (whether host h has the memory for `need` more: its available memory less what its jobs started lately may still take)
function pending(h) {
  let p = 0;
  for (const w of h.workers) {
    if (!w.job) continue;
    const t = Date.now() - w.job.start;
    // (what it has taken so far, its working set, is already out of the available memory: only the rest of its reserve)
    if (w.heavy) p += Math.max(0, w.reserve - (w.rss ?? 0));
    else if (t < pendingMs) p += Math.max(0, w.reserve - (w.rss ?? 0));
  }
  return p;
}
const fits = (h, need) => h.live === 0 || h.avail() - pending(h) >= freeFloor + need;
function placeHeavy(job) {
  const need = heavyReserve(job);
  for (const h of hosts) {
    if (h.heavyUsed > 0 && h.heavyUsed + need > h.budget * heavyShare) continue;
    // (room for it: idle workers of either build give theirs back)
    if (fits(h, need)) { run(startWorker(h, job.mode, true, need), job); return true; }
    // (an idle worker gives its memory back, one a turn)
    (h.idle.shipped.pop() ?? h.idle.checked.pop())?.p.stdin.end();
  }
  return false;
}
function placeNormal(job) {
  for (const h of hosts) { const w = h.idle[job.mode].pop(); if (w) { run(w, job); return true; } }
  for (const h of hosts) if (h.live < h.maxJobs && fits(h, workerReserve)) { run(startWorker(h, job.mode, false), job); return true; }
  // (an idle worker of the other build makes room; its exit schedules again)
  const other = job.mode === 'shipped' ? 'checked' : 'shipped';
  for (const h of hosts) { const o = h.idle[other].pop(); if (o) { o.p.stdin.end(); return false; } }
  return false;
}
function schedule() {
  if (ended) return;
  for (let i = 0; i < queue.length; i++) {
    const job = queue[i];
    if (job.heavy) {
      // (a heavy job that has no room waits for it, and nothing smaller jumps ahead of it while every heavy share is full)
      if (placeHeavy(job)) queue.splice(i--, 1);
      else if (hosts.every((h) => h.heavyUsed === 0)) return;
      continue;
    }
    if (!placeNormal(job)) return;
    queue.splice(i--, 1);
  }
  if (queue.length === 0 && done === jobs.length) end();
}

let lastShown = 0;
const progress = setInterval(() => {
  schedule();
  if (Date.now() - lastShown > 15000) {
    lastShown = Date.now();
    console.log(`  ${((Date.now() - t0) / 1000).toFixed(0)} s: ${done} of ${jobs.length} jobs done, ${[...results.values()].reduce((n, r) => n + r.failed, 0)} checks failed, ${hosts.map((h) => h.live).join('+')} workers`);
  }
}, 1000);

function end() {
  if (ended) return; ended = true;
  clearInterval(progress);
  for (const h of hosts) { for (const m of Object.keys(h.idle)) for (const w of h.idle[m]) w.p.stdin.end(); h.monitor?.kill(); }
  const wall = (Date.now() - t0) / 1000;
  mkdirSync(outDir, { recursive: true });
  const all = [...results.values()].sort((a, b) => a.job.key < b.job.key ? -1 : 1);
  for (const mode of modes) writeFileSync(join(outDir, mode + '.log'), all.filter((r) => r.job.mode === mode).map((r) => `== ${r.job.line} (${r.ms} ms)\n${r.text}`).join(''));
  const newTimes = { ...times };
  for (const r of all) newTimes[r.job.key] = r.ms;
  mkdirSync(dirname(timesFile), { recursive: true });
  writeFileSync(timesFile, JSON.stringify(newTimes, null, 0));
  for (const r of all) if (r.job.heavy && r.peak) peaks[r.job.key] = r.peak;
  if (workerPeak && all.length >= 200) peaks.worker = workerPeak;   // (a small run's workers say little of a full run's)
  writeFileSync(peaksFile, JSON.stringify(peaks, null, 0));
  const heavies = all.filter((r) => r.job.heavy).map((r) => `${r.job.key} ${(r.ms / 1000).toFixed(0)} s ${r.peak ?? '?'} MB`);
  if (heavies.length) console.log('heavy jobs: ' + heavies.join(', '));
  const failed = all.filter((r) => r.failed > 0);
  for (const r of failed) {
    console.log(`\n== FAILED ${r.job.key}`);
    console.log(r.text.split('\n').filter((l) => !l.startsWith('   ok ')).join('\n').trimEnd());
  }
  if (retried.length) console.log('\nrun again alone in a fresh process (add to HEAVY in tools/il-tests.mjs if it needs that):\n  ' + retried.join('\n  '));
  console.log('\nsummary:');
  for (const mode of modes) for (const suite of suites) {
    const rs = all.filter((r) => r.job.mode === mode && r.job.suite === suite);
    if (!rs.length) continue;
    const p = rs.reduce((n, r) => n + r.passed, 0), f = rs.reduce((n, r) => n + r.failed, 0);
    const cpu = rs.reduce((n, r) => n + r.ms, 0) / 1000;
    console.log(`  ${mode.padEnd(8)} ${suite.padEnd(8)} ${String(rs.length).padStart(4)} jobs  ${p} passed, ${f} failed  (${cpu.toFixed(0)} job-seconds)`);
  }
  const slow = all.slice().sort((a, b) => b.ms - a.ms).slice(0, 8).map((r) => `${r.job.key} ${(r.ms / 1000).toFixed(1)} s`);
  console.log(`  slowest: ${slow.join(', ')}`);
  const tsum = all.filter((r) => r.times).reduce((s, r) => [s[0] + r.times[0], s[1] + r.times[1], s[2] + r.times[2]], [0, 0, 0]).map((x) => (x / 1000).toFixed(0));
  console.log(`  program steps in all: oracle ${tsum[0]} s, compile ${tsum[1]} s, run ${tsum[2]} s`);
  console.log(`  normal workers' peak ${workerPeak} MB`);
  console.log(`  wall ${wall.toFixed(0)} s with up to ${hosts.map((h) => `${h.maxJobs} on ${h.name}`).join(', ')}; log: ${outDir}`);
  process.exit(failed.length ? 1 : 0);
}
mkdirSync(outDir, { recursive: true });
console.log(`${jobs.length} jobs (${modes.join(', ')}; ${suites.join(', ')}), workers: ${hosts.map((h) => `${h.maxJobs} on ${h.name} (${(h.budget / GB).toFixed(1)} GB)`).join(', ')}`);
schedule();
