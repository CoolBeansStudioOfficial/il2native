// node tools/il-tests.mjs [options] [name-prefix ...]
// The whole IL test suite (tests/Il2Native.IL.Tests) in parallel on this machine: the default run (the checks that are no
// program, Programs, FrameworkPrograms, RuntimePrograms), cycles and threads, in the shipped and the checked build. Each job
// (one program, or one group of checks) runs in a long-lived worker process (Il2Native.IL.Tests.dll worker, Program.cs), as the
// serial run runs it; the jobs are handed out longest first by the times of the last run (tests/out/il-times.json).
// The heavy programs (HEAVY below, up to 8 GB) each run alone in a fresh process of their own with an 8 GB heap, and count
// their last peak (8 GB before one is known) against the memory budget while they run, so that they start only when there
// is room; every other worker's heap is capped (DOTNET_GCHeapHardLimit) and counts 1.5 GB.
// A worker that dies, or a job that runs out of memory, is run again alone in a fresh heavy process, and the runner says so
// (a program that needs that belongs in HEAVY). Nothing else is retried.
//
// options:
//   --modes shipped,checked     the builds (default both; checked = IL2NATIVE_IL_CHECKED=1)
//   --suites default,cycles,threads   (default all three)
//   --jobs N                    worker processes at once (default: logical cores)
//   --mem GB                    memory budget for the workers (default: 85% of the machine's memory)
//   --worker-heap GB            each normal worker's heap cap (default 3)
//   --timeout S                 one job's limit in seconds (default 1200)
//   --list                      print the jobs in their order and exit
//   --no-build                  do not build the test project first
// .NET's output for each program is kept in tests/out/oracle-cache (by a hash of the program and the .NET version; IL2NATIVE_ORACLE_CACHE).
// name prefixes: only the programs (or groups) whose name starts with one of them.
// The full log is tests/out/il-tests/<mode>.log (every job's output, in name order); failures are printed at the end.
// Exit status 1 when anything failed.
import { spawn, execFileSync } from 'node:child_process';
import { readdirSync, readFileSync, writeFileSync, mkdirSync, existsSync, statSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { cpus, totalmem } from 'node:os';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const testsDir = join(root, 'tests', 'Il2Native.IL.Tests');
const dll = join(testsDir, 'bin', 'Release', 'net11.0', 'Il2Native.IL.Tests.dll');
const outDir = join(root, 'tests', 'out', 'il-tests');
const timesFile = join(root, 'tests', 'out', 'il-times.json');
const peaksFile = join(root, 'tests', 'out', 'il-peaks.json');

// the programs that use up to 8 GB: alone, in a fresh process each
const HEAVY = ['f448', 'f449', 'f451', 'f501'];

const argv = process.argv.slice(2);
const opt = (name, def) => { const i = argv.indexOf(name); if (i < 0) return def; const v = argv[i + 1]; argv.splice(i, 2); return v; };
const flag = (name) => { const i = argv.indexOf(name); if (i < 0) return false; argv.splice(i, 1); return true; };
const modes = opt('--modes', 'shipped,checked').split(',').filter(Boolean);
const suites = opt('--suites', 'default,cycles,threads').split(',').filter(Boolean);
const maxJobs = +opt('--jobs', cpus().length);
const GB = 1 << 30;
const memBudget = +opt('--mem', (totalmem() * 0.85 / GB).toFixed(1)) * GB;
const workerHeap = +opt('--worker-heap', 3) * GB;
const heavyHeap = 8 * GB;
const timeoutMs = +opt('--timeout', 1200) * 1000;
const listOnly = flag('--list');
const noBuild = flag('--no-build');
const prefixes = argv.filter((a) => !a.startsWith('--'));

if (!noBuild) execFileSync('dotnet', ['build', testsDir, '-c', 'Release', '-v', 'q', '-nologo'], { stdio: ['ignore', 'inherit', 'inherit'], cwd: root });

// ---- the jobs
const progs = (dir) => readdirSync(join(testsDir, dir)).filter((f) => f.endsWith('.cs')).map((f) => f.slice(0, -3)).sort();
const groups = (() => {
  const out = execFileSync('dotnet', [dll, 'worker'], { input: 'list-groups\n', cwd: root, encoding: 'utf8' });
  return out.split('\u0001end')[0].trim().split(' ');
})();
const jobs = [];
const add = (mode, suite, kind, a, b) => {
  const name = b ?? a;
  if (prefixes.length && !prefixes.some((p) => name.startsWith(p))) return;
  const line = b === undefined ? `${kind} ${a}` : `${kind} ${a} ${b}`;
  jobs.push({ mode, suite, line, name, key: `${mode} ${line}`, heavy: HEAVY.some((h) => name.startsWith(h)) });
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
const peaks = existsSync(peaksFile) ? JSON.parse(readFileSync(peaksFile, 'utf8')) : {}; // (MB: the heavy jobs' fresh processes)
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

// ---- the workers
let memUsed = 0, live = 0;
const MB = 1 << 20;
// (what a job is counted for: a heavy one its last peak and a fifth (6 GB before one is known); a normal worker the largest
// peak a normal worker reached last time and a tenth (1.5 GB before one is known))
const heavyReserve = (job) => peaks[job.key] ? Math.min(heavyHeap, Math.max(2 * GB, peaks[job.key] * 1.2 * MB)) : 6 * GB;
const workerReserve = peaks.worker ? Math.min(workerHeap, Math.max(0.5 * GB, peaks.worker * 1.1 * MB)) : 1.5 * GB;
// (the heavy jobs together take at most this much of the budget, so that the others keep running beside them)
const heavyShare = 0.7;
let heavyUsed = 0, workerPeak = 0;
const idle = { shipped: [], checked: [] };
const env = (mode, heap) => ({
  ...process.env,
  DOTNET_GCHeapHardLimit: '0x' + heap.toString(16),
  IL2NATIVE_IL_CHECKED: mode === 'checked' ? '1' : '0',
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  // (.NET's output for each program, asked once for both builds and kept for the next run: Build.Oracle)
  IL2NATIVE_ORACLE_CACHE: process.env.IL2NATIVE_ORACLE_CACHE ?? join(root, 'tests', 'out', 'oracle-cache'),
});
function startWorker(mode, heavy, reserve) {
  const heap = heavy ? heavyHeap : workerHeap;
  const p = spawn('dotnet', [dll, 'worker'], { cwd: root, env: env(mode, heap), stdio: ['pipe', 'pipe', 'pipe'] });
  const w = { p, mode, heavy, reserve: heavy ? reserve : workerReserve, buf: '', job: null, dead: false };
  memUsed += w.reserve; live++; if (heavy) heavyUsed += w.reserve;
  const onData = (d) => { w.buf += d; drain(w); };
  p.stdout.setEncoding('utf8'); p.stderr.setEncoding('utf8');
  p.stdout.on('data', onData); p.stderr.on('data', onData);
  p.on('exit', (code, sig) => {
    w.dead = true; memUsed -= w.reserve; live--; if (heavy) heavyUsed -= w.reserve;
    const i = idle[mode].indexOf(w); if (i >= 0) idle[mode].splice(i, 1);
    if (w.job) finish(w, { died: `the worker ended (${sig ?? 'exit ' + code})` });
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
    if (!w.heavy && peak > workerPeak) workerPeak = peak;
    finish(w, { passed, failed, ms, peak, text });
  }
}

const results = new Map(); // key -> result
const queue = [...jobs];
const t0 = Date.now();
let done = 0, retried = [];
function run(w, job) {
  w.job = job; job.start = Date.now();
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
    done++;
  }
  if (w.heavy) w.p.stdin.end();
  else if (!w.dead) idle[w.mode].push(w);
  schedule();
}
function schedule() {
  for (let i = 0; i < queue.length; i++) {
    const job = queue[i];
    if (job.heavy) {
      const need = heavyReserve(job);
      if (heavyUsed > 0 && heavyUsed + need > memBudget * heavyShare) continue;
      // (room for it: idle workers of either build give theirs back)
      while (memUsed + need > memBudget && (idle.shipped.length || idle.checked.length)) (idle.shipped.pop() ?? idle.checked.pop()).p.stdin.end();
      if (memUsed + need > memBudget && live > 0) return; // (nothing smaller jumps ahead of it: it is the longest)
      queue.splice(i--, 1);
      run(startWorker(job.mode, true, need), job);
      continue;
    }
    let w = idle[job.mode].pop();
    if (!w) {
      const other = job.mode === 'shipped' ? 'checked' : 'shipped';
      if (live >= maxJobs || memUsed + workerReserve > memBudget) {
        // (an idle worker of the other build makes room)
        const o = idle[other].pop();
        if (!o) return;
        o.p.stdin.end();
        continue; // (its exit schedules again)
      }
      w = startWorker(job.mode, false);
    }
    queue.splice(i--, 1);
    run(w, job);
  }
  if (queue.length === 0 && done === jobs.length) end();
}

let lastShown = 0;
const progress = setInterval(() => {
  if (Date.now() - lastShown > 15000) {
    lastShown = Date.now();
    console.log(`  ${((Date.now() - t0) / 1000).toFixed(0)} s: ${done} of ${jobs.length} jobs done, ${[...results.values()].reduce((n, r) => n + r.failed, 0)} checks failed, ${live} workers`);
  }
}, 1000);

let ended = false;
function end() {
  if (ended) return; ended = true;
  clearInterval(progress);
  for (const m of Object.keys(idle)) for (const w of idle[m]) w.p.stdin.end();
  const wall = (Date.now() - t0) / 1000;
  mkdirSync(outDir, { recursive: true });
  const all = [...results.values()].sort((a, b) => a.job.key < b.job.key ? -1 : 1);
  for (const mode of modes) writeFileSync(join(outDir, mode + '.log'), all.filter((r) => r.job.mode === mode).map((r) => `== ${r.job.line} (${r.ms} ms)\n${r.text}`).join(''));
  const newTimes = { ...times };
  for (const r of all) newTimes[r.job.key] = r.ms;
  mkdirSync(dirname(timesFile), { recursive: true });
  writeFileSync(timesFile, JSON.stringify(newTimes, null, 0));
  for (const r of all) if (r.job.heavy && r.peak) peaks[r.job.key] = r.peak;
  if (workerPeak) peaks.worker = workerPeak;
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
  console.log(`  wall ${wall.toFixed(0)} s with up to ${maxJobs} workers; log: ${outDir}`);
  process.exit(failed.length ? 1 : 0);
}
mkdirSync(outDir, { recursive: true });
console.log(`${jobs.length} jobs (${modes.join(', ')}; ${suites.join(', ')}), up to ${maxJobs} workers, ${(memBudget / GB).toFixed(1)} GB budget`);
schedule();
