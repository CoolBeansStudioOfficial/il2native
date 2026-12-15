// The numbers and bytes gates of the middle-end rebuild (docs/MIDDLE-END-PLAN.md section 3). It calls the existing tools
// and compares their JSON; it measures nothing itself except the compile cost, which no tool here reports on Windows.
//
//   node tools/middle-gate.mjs baseline [--part p,...] [--runs N]   records tests/out/middle/baseline.json
//   node tools/middle-gate.mjs compare  [--part p,...] [--runs N]   measures again, prints one table, exit 1 on a regression
//   node tools/middle-gate.mjs bytes-save [--part i/n]              the quick set's modules into tests/out/middle/bytes/
//   node tools/middle-gate.mjs bytes      [--part i/n]              the quick set again into tests/out/middle/bytes-now/, cmp'd with bytes/
//   node tools/middle-gate.mjs closed                            the quick set compiled and run: every job passes (sizes reported)
//   node tools/middle-gate.mjs workers    [--runs N]                the quick set with 1 worker and with all cores, N runs each: identical bytes
//   node tools/middle-gate.mjs goal       [--part p,...] [--runs N] the compiler compiled ahead of time against NativeAOT (tools/goal-time.ps1)
//
// Parts (default: all of them; each part is one run of one existing tool, so a long one can be split over calls):
//   rc            tools/rc-share.mjs --kernels bench,frames --json: the executed and avoidable removal shares, per kernel
//   frames        tools/frames.mjs --no-aot --runs 1 --json, three times: worst frame of each run, and peak memory, per scene
//                 (il2native's side only)
//   bench         tools/bench.mjs --runs 3 --json: the module's size and peak memory, the kernels' best times
//                 (needs the NativeAOT build for WebAssembly: tests/out/bench/naot-wasm, published with EMSDK if absent)
//   compile:hello, compile:bench, compile:f449
//                 wall time, peak private memory (psapi PeakPagefileUsage: committed private bytes) and peak working set
//                 (PeakWorkingSetSize). (The resumes after the solve were counted here until ME-A.3, which removed them.)
//                 hello and bench: the framework mode of the IL tests (Program.cs), as tools/il-build.mjs builds them;
//                 f449: the same framework mode on its FrameworkPrograms source (f449_expression_trees_captures.cs).
//                 Each run is a child process started by PowerShell (Windows: getrusage is not available); the median over --runs.
//
// Left out, because no existing tool reports it: the module size of each frames scene (frames.mjs keeps no module size;
// the bench kernels' module sizes are in). A frames scene's worst frame is the best of three runs; it is a regression when it is over
// the baseline's by more than 15% and by more than 0.5 ms.
// Peak private memory of a compile is recorded but not gated (the plan gates peak run memory, not compile memory).
//
// compare thresholds (plan section 3): a removed share (executed, avoidable) drops by more than 0.2 points; a bench module
// grows by more than 1%; peak run memory (bench module, frames' module) grows by more than 2%; a frames worst frame grows
// by more than 15%; a compile's median wall time grows by more than 10%.
// The bytes gate: every module of the quick set (QUICK below) is written by the IL tests' dump
// (IL2NATIVE_IL_TESTS_DUMP, tests/Il2Native.IL.Tests/EndToEnd.cs) and must be byte-identical to the bytes-save run.
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync, readdirSync, rmSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { cpus } from 'node:os';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const argv = process.argv.slice(2);
const cmd = argv[0];
const opt = (name, dflt) => { const i = argv.indexOf(name); return i >= 0 ? argv[i + 1] : dflt; };
const outDir = join(root, 'tests', 'out', 'middle');
const scratch = join(outDir, 'gate');
const baselineFile = join(outDir, 'baseline.json');
const fw = join(root, 'artifacts', 'framework');
const testsDll = join(root, 'tests', 'Il2Native.IL.Tests', 'bin', 'Release', 'net11.0', 'Il2Native.IL.Tests.dll');
const QUICK = ['f0', 'f1', 'c0', 'c1', 't0', 't1', 'r0', 'r5', 'dataflow', 'solver', 'needs', 'reflect', 'split', 'import', 'size', 'borrows', 'groups'];
const COMPILE = ['compile:hello', 'compile:bench', 'compile:f449'];
const PARTS = ['rc', 'frames', 'bench', ...COMPILE];
const runs = +opt('--runs', 3);

// the gate's environment: every compile is heap-capped (plan section 2, rule 9a)
const env = { ...process.env, DOTNET_GCHeapHardLimit: '0x200000000' };

function run(exe, args, extra = {}) {
  const r = spawnSync(exe, args, { stdio: 'inherit', env: { ...env, ...extra } });
  if (r.status !== 0) throw new Error(`${exe} ${args.join(' ')} exited ${r.status}`);
}

function parts() {
  const p = opt('--part', null);
  return p ? p.split(',') : PARTS;
}

// ---- the measurements

function measureRc() {
  const f = join(scratch, 'rc.json');
  run(process.execPath, [join(root, 'tools', 'rc-share.mjs'), '--kernels', 'bench,frames', '--no-build', '--json', f]);
  const j = JSON.parse(readFileSync(f, 'utf8'));
  const rc = {};
  for (const e of j.kernels) {
    const c = e.configs.plan;
    rc[`${e.suite}:${e.name}`] = { executed: c.executed, avoidable: c.avoidable, staticProgram: c.staticProgram, checkMatches: c.checkMatches };
  }
  return rc;
}

// frames.mjs with one run each, three times over (its own --runs keeps the lowest of its runs, which would hide the
// "two runs out of three" rule): worsts[] holds each run's worst frame; worst is the lowest of them.
function measureFrames() {
  const frames = {};
  for (let i = 0; i < 3; i++) {
    const f = join(scratch, `frames-${i}.json`);
    run(process.execPath, [join(root, 'tools', 'frames.mjs'), '--no-aot', '--runs', '1', '--json', f]);
    const res = JSON.parse(readFileSync(f, 'utf8'));
    for (const [scene, { il2native: s }] of Object.entries(res)) {
      const o = frames[scene] ?? (frames[scene] = { worsts: [], median: Infinity, p999: Infinity, peak: Infinity });
      o.worsts.push(s.worst);
      o.median = Math.min(o.median, s.median); o.p999 = Math.min(o.p999, s.p999); o.peak = Math.min(o.peak, s.peak); o.check = s.check;
    }
  }
  for (const o of Object.values(frames)) o.worst = Math.min(...o.worsts);
  return frames;
}

function measureBench() {
  const f = join(scratch, 'bench.json');
  run(process.execPath, [join(root, 'tools', 'bench.mjs'), '--runs', String(runs), '--json', f]);
  const j = JSON.parse(readFileSync(f, 'utf8'));
  const kernels = {};
  for (const [k, v] of Object.entries(j.il2native)) kernels[k] = { best: v.best, check: v.check };
  return { wasmSize: j.wasmSize, wasmPeak: j.wasmPeak, kernels };
}

// one compile, as a child process of PowerShell, which reports its wall time and its peak memory on exit
function timedCompile(name, args, logFile, extraEnv = { IL2NATIVE_IL_ROUNDS_TRACE: '1' }) {
  const q = (s) => `'${String(s).replace(/'/g, "''")}'`;
  // (peak memory: psapi's GetProcessMemoryInfo on the child's handle; the Process object's Peak properties read as empty here)
  const script = [
    'Add-Type -TypeDefinition @"',
    'using System; using System.Runtime.InteropServices;',
    'public class PeakMem {',
    '  [StructLayout(LayoutKind.Sequential)] public struct PMC { public uint cb; public uint PageFaultCount; public UIntPtr PeakWorkingSetSize; public UIntPtr WorkingSetSize; public UIntPtr QuotaPeakPagedPoolUsage; public UIntPtr QuotaPagedPoolUsage; public UIntPtr QuotaPeakNonPagedPoolUsage; public UIntPtr QuotaNonPagedPoolUsage; public UIntPtr PagefileUsage; public UIntPtr PeakPagefileUsage; }',
    '  [DllImport("psapi.dll", SetLastError = true)] public static extern bool GetProcessMemoryInfo(IntPtr hProcess, out PMC counters, uint size);',
    '}',
    '"@',
    '$si = New-Object System.Diagnostics.ProcessStartInfo',
    `$si.FileName = ${q('dotnet')}`,
    `$si.Arguments = ${q(args.map((a) => (/\s/.test(a) ? `"${a}"` : a)).join(' '))}`,
    '$si.UseShellExecute = $false',
    '$si.RedirectStandardError = $true',
    '$si.RedirectStandardOutput = $true',
    `$si.EnvironmentVariables['DOTNET_GCHeapHardLimit'] = ${q(env.DOTNET_GCHeapHardLimit)}`,
    ...Object.entries(extraEnv).map(([k, v]) => `$si.EnvironmentVariables[${q(k)}] = ${q(v)}`),
    '$sw = [System.Diagnostics.Stopwatch]::StartNew()',
    '$p = [System.Diagnostics.Process]::Start($si)',
    '$errTask = $p.StandardError.ReadToEndAsync()',
    '$outTask = $p.StandardOutput.ReadToEndAsync()',
    '$p.WaitForExit()',
    '$sw.Stop()',
    '$c = New-Object PeakMem+PMC',
    '$c.cb = [uint32][System.Runtime.InteropServices.Marshal]::SizeOf([type]([PeakMem+PMC]))',
    '$ok = [PeakMem]::GetProcessMemoryInfo($p.Handle, [ref]$c, $c.cb)',
    `[System.IO.File]::WriteAllText(${q(logFile)}, $errTask.Result + $outTask.Result)`,
    'Write-Output ("RESULT " + $sw.ElapsedMilliseconds + " " + [math]::Round($c.PeakPagefileUsage.ToUInt64() / 1MB, 1) + " " + [math]::Round($c.PeakWorkingSetSize.ToUInt64() / 1MB, 1) + " " + $p.ExitCode + " " + $ok + " " + [int]$p.TotalProcessorTime.TotalMilliseconds)',
  ].join('\n');
  const ps1 = join(scratch, `timed-${name.replace(/[:]/g, '-')}.ps1`);
  writeFileSync(ps1, script);
  const r = spawnSync('powershell', ['-NoProfile', '-NonInteractive', '-File', ps1], { encoding: 'utf8', env });
  const m = /RESULT (\d+) ([\d.]+) ([\d.]+) (-?\d+) (True|False) (\d+)/.exec(r.stdout ?? '');
  if (!m) throw new Error(`${name}: no result from the timed run: ${r.stdout} ${r.stderr}`);
  if (m[5] !== 'True') throw new Error(`${name}: GetProcessMemoryInfo failed`);
  const log = readFileSync(logFile, 'utf8');
  if (+m[4] !== 0) throw new Error(`${name}: the compile exited ${m[4]}\n${log.split('\n').slice(0, 40).join('\n')}`);
  return { wall: +m[1], privateMB: +m[2], rssMB: +m[3], cpu: +m[6], log };
}

function measureCompile(name, n) {
  const dir = join(scratch, name.replace(':', '-'));
  mkdirSync(dir, { recursive: true });
  const samples = [];
  for (let i = 0; i < n; i++) {
    const out = join(dir, `${name.slice(8)}.wasm`);
    const log = join(dir, `run${i}.log`);
    if (name === 'compile:f449') {
      // (a FrameworkPrograms program: its source, against the framework, as the framework mode compiles it)
      const src = join(root, 'tests', 'Il2Native.IL.Tests', 'FrameworkPrograms', 'f449_expression_trees_captures.cs');
      samples.push(timedCompile(`${name}-${i}`, [testsDll, 'framework', fw, src, out], log));
    } else {
      const cs = join(dir, `${name.slice(8)}.cs`);
      if (name === 'compile:hello') {
        writeFileSync(cs, 'using System;\nclass P { static int Main() { Console.WriteLine("Hello, World!"); return 0; } }\n');
      } else {
        const sources = readFileSync(join(root, 'tools', 'bench', 'Programs.cs'), 'utf8');
        writeFileSync(cs, sources + '\n' + 'static class IlMain { static void Main() => Bench.RunAll(); }' + '\n');
      }
      samples.push(timedCompile(`${name}-${i}`, [testsDll, 'framework', fw, cs, out], log));
    }
  }
  const med = (xs) => { const s = [...xs].sort((a, b) => a - b); return s[Math.floor(s.length / 2)]; };
  return { wall: med(samples.map((s) => s.wall)), privateMB: med(samples.map((s) => s.privateMB)), rssMB: med(samples.map((s) => s.rssMB)), walls: samples.map((s) => s.wall), runs: n };
}

// (a measurement: { rc?, frames?, bench?, compile? }, holding only the parts asked for)
function measure(list) {
  const now = {};
  mkdirSync(scratch, { recursive: true });
  for (const p of list) {
    if (p === 'rc') now.rc = measureRc();
    else if (p === 'frames') now.frames = measureFrames();
    else if (p === 'bench') now.bench = measureBench();
    else now.compile = { ...(now.compile ?? {}), [p]: measureCompile(p, +opt('--runs', p === 'compile:f449' ? 1 : 3)) };
  }
  return now;
}

// ---- the commands

function readBaseline() {
  if (!existsSync(baselineFile)) throw new Error(`no ${baselineFile}: run baseline first`);
  return JSON.parse(readFileSync(baselineFile, 'utf8'));
}

function head() {
  return spawnSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }).stdout.trim();
}

if (cmd === 'baseline') {
  const list = parts();
  const now = measure(list);
  const prev = existsSync(baselineFile) ? JSON.parse(readFileSync(baselineFile, 'utf8')) : {};
  const merged = { ...prev, commit: head(), date: new Date().toISOString() };
  for (const k of ['rc', 'frames', 'bench', 'compile']) if (now[k]) merged[k] = { ...(prev[k] ?? {}), ...now[k] };
  writeFileSync(baselineFile, JSON.stringify(merged, null, 1));
  console.log(JSON.stringify(now, null, 1));
  console.log(`baseline written: ${baselineFile} (parts ${list.join(', ')})`);
  process.exit(0);
}

if (cmd === 'compare') {
  const base = readBaseline();
  const list = parts();
  const now = measure(list);
  const fails = [];
  const rows = [];
  const pct = (a, b) => (b ? (100 * (a - b)) / b : 0);
  const med = (xs) => { const s = [...xs].sort((a, b) => a - b); return s[Math.floor(s.length / 2)]; };
  const row = (name, b, n, limit, bad) => { rows.push(`${name.padEnd(38)} ${String(b).padStart(12)} ${String(n).padStart(12)}  ${limit.padEnd(14)} ${bad ? 'REGRESSED' : 'ok'}`); if (bad) fails.push(name); };
  console.log(`${'metric'.padEnd(38)} ${'baseline'.padStart(12)} ${'now'.padStart(12)}  ${'limit'.padEnd(14)} verdict`);
  for (const k of Object.keys(now.rc ?? {})) {
    const b = base.rc?.[k], n = now.rc[k];
    if (b && (b.checkMatches === false) !== (n.checkMatches === false)) fails.push(`rc ${k} checksum`);
    if (!b) continue;
    for (const f of ['executed', 'avoidable']) {
      if (b[f] == null || n[f] == null) continue;
      const drop = (b[f] - n[f]) * 100;
      row(`rc ${k} ${f} share (points)`, (100 * b[f]).toFixed(2), (100 * n[f]).toFixed(2), '> 0.2 drop', drop > 0.2);
    }
  }
  if (now.bench && base.bench) {
    row('bench module size (B)', base.bench.wasmSize, now.bench.wasmSize, '> +1%', pct(now.bench.wasmSize, base.bench.wasmSize) > 1);
    row('bench peak memory (B)', base.bench.wasmPeak, now.bench.wasmPeak, '> +2%', pct(now.bench.wasmPeak, base.bench.wasmPeak) > 2);
  }
  for (const s of Object.keys(now.frames ?? {})) {
    const b = base.frames?.[s], n = now.frames[s];
    if (!b) continue;
    row(`frames ${s} peak (B)`, b.peak, n.peak, '> +2%', pct(n.peak, b.peak) > 2);
    // (a regression: the best of the three runs' worst frames is over the baseline's best by more than 15% and by more
    // than 0.5 ms: sub-millisecond worst frames vary more than that between runs on a desk in use)
    const over = pct(n.worst, b.worst) > 15 && n.worst - b.worst > 500000;
    row(`frames ${s} worst frame (ns, best of ${n.worsts.length})`, b.worst, n.worst, '> +15% and +0.5 ms', over);
  }
  for (const c of Object.keys(now.compile ?? {})) {
    const b = base.compile?.[c], n = now.compile[c];
    if (!b) continue;
    row(`${c} wall (ms, median)`, b.wall, n.wall, '> +10%', pct(n.wall, b.wall) > 10);
    console.log(`  (${c}: peak private ${b.privateMB} -> ${n.privateMB} MB, peak working set ${b.rssMB} -> ${n.rssMB} MB; not gated)`);
  }
  console.log(rows.join('\n'));
  for (const k of Object.keys(now.frames ?? {})) if (base.frames?.[k] && now.frames[k].check !== base.frames[k].check) console.log(`  note: frames ${k} checksum ${base.frames[k].check} -> ${now.frames[k].check}`);
  console.log(fails.length ? `compare: FAIL (${fails.length} regressed)` : 'compare: PASS');
  process.exit(fails.length ? 1 : 0);
}

if (cmd === 'bytes-save' || cmd === 'bytes') {
  const dir = join(outDir, cmd === 'bytes-save' ? 'bytes' : 'bytes-now');
  const partOpt = opt('--part', null);
  let prefixes = QUICK;
  let i = 1;
  if (partOpt) { const [a, b] = partOpt.split('/').map(Number); i = a; prefixes = QUICK.filter((_, k) => k % b === a - 1); }
  if (!partOpt || i === 1) rmSync(dir, { recursive: true, force: true });
  mkdirSync(dir, { recursive: true });
  // (the IL tests' failures do not matter here: a module is written when it compiles)
  spawnSync(process.execPath, [join(root, 'tools', 'il-tests.mjs'), '--no-build', '--modes', 'shipped', ...prefixes], { stdio: 'inherit', env: { ...env, IL2NATIVE_IL_TESTS_DUMP: dir } });
  const files = readdirSync(dir).filter((f) => f.endsWith('.wasm'));
  if (cmd === 'bytes-save') { console.log(`bytes-save: ${files.length} modules in ${dir}`); process.exit(0); }
  const saved = join(outDir, 'bytes');
  const bad = [];
  for (const f of files) {
    if (!existsSync(join(saved, f))) { bad.push(`${f}: not in bytes-save`); continue; }
    if (Buffer.compare(readFileSync(join(saved, f)), readFileSync(join(dir, f))) !== 0) bad.push(`${f}: differs`);
  }
  if (!partOpt) for (const f of readdirSync(saved).filter((x) => x.endsWith('.wasm'))) if (!files.includes(f)) bad.push(`${f}: missing`);
  console.log(bad.length ? bad.slice(0, 40).join('\n') : '');
  console.log(`bytes: ${files.length} modules compared, ${bad.length} differ or missing: ${bad.length ? 'FAIL' : 'PASS'}`);
  process.exit(bad.length ? 1 : 0);
}

// closed: the quick set compiled and run (the closed path is the only one since ME-A.2, docs/MIDDLE-END-PLAN.md phase A). It passes when
// every job of the quick set passes its tests (ME-T.3: judged by the run, not by the old path's bytes, which the middle end's
// rewrite no longer reproduces). The modules' sizes are reported beside the old path's (tests/out/middle/bytes, bytes-save), not gated.
// The jobs that passed are kept as the best run so far (tests/out/middle/closed-best.txt). What lowering still asked for is grouped in
// tests/out/middle/closed-groups.txt. IL2NATIVE_PROCESSORS from the environment, so the same gate runs serial or with workers.
if (cmd === 'closed') {
  const dir = join(outDir, 'bytes-closed'), list = join(outDir, 'closed-worklist.tsv'), best = join(outDir, 'closed-best.txt');
  rmSync(dir, { recursive: true, force: true }); rmSync(list, { force: true });
  mkdirSync(dir, { recursive: true });
  const r = spawnSync(process.execPath, [join(root, 'tools', 'il-tests.mjs'), '--no-build', '--modes', 'shipped', ...QUICK], { encoding: 'utf8', maxBuffer: 1 << 30, env: { ...env, IL2NATIVE_IL_TESTS_DUMP: dir, IL2NATIVE_DATAFLOW_MISSES: list } });
  const out = (r.stdout ?? '') + (r.stderr ?? '');
  writeFileSync(join(outDir, 'closed.log'), out);
  const jobs = Number(/^(\d+) jobs \(/m.exec(out)?.[1] ?? NaN);
  const failed = [...new Set([...out.matchAll(/^== FAILED (.+)$/gm)].map((m) => m[1].trim()))];
  const passed = Number.isFinite(jobs) ? jobs - failed.length : 0;
  // (the sizes: each module beside the old path's, when that has one)
  const saved = join(outDir, 'bytes');
  const mods = readdirSync(dir).filter((f) => f.endsWith('.wasm'));
  let total = 0, savedTotal = 0, compared = 0, bigger = 0, smaller = 0;
  const growth = [];
  for (const f of mods) {
    const n = readFileSync(join(dir, f)).length;
    total += n;
    if (!existsSync(join(saved, f))) continue;
    const o = readFileSync(join(saved, f)).length;
    savedTotal += o; compared++;
    if (n > o) bigger++; else if (n < o) smaller++;
    growth.push([f, n, o]);
  }
  growth.sort((a, b) => (b[1] - b[2]) / b[2] - (a[1] - a[2]) / a[2]);
  const groups = new Map();
  if (existsSync(list)) for (const line of readFileSync(list, 'utf8').split(/\r?\n/)) {
    const c = line.split('\t');
    if (c.length < 7 || c[3] !== 'True') continue;
    const key = c[2] + ' | ' + c[4].replace(/ (of|for|in) .*/, '');
    const g = groups.get(key) ?? { n: 0, programs: new Set(), example: c[0] + ': ' + c[6] + (c[5] ? '  <- ' + c[5] : '') };
    g.n++; g.programs.add(c[0]); groups.set(key, g);
  }
  const sorted = [...groups].sort((x, y) => y[1].programs.size - x[1].programs.size || y[1].n - x[1].n);
  writeFileSync(join(outDir, 'closed-groups.txt'), sorted.map(([k, g]) => `${g.programs.size} programs, ${g.n} asks: ${k}\n    e.g. ${g.example}`).join('\n') + '\n');
  const was = existsSync(best) ? Number(readFileSync(best, 'utf8')) : 0;
  const ok = Number.isFinite(jobs) && jobs > 0 && failed.length === 0;
  if (passed > was) writeFileSync(best, String(passed));
  for (const f of failed.slice(0, 40)) console.log(`FAILED ${f}`);
  console.log(sorted.slice(0, 12).map(([k, g]) => `  ${g.programs.size} programs, ${g.n} asks: ${k}`).join('\n'));
  const pct = (a, b) => (b ? ((100 * (a - b)) / b).toFixed(2) : '?');
  console.log(`sizes: ${mods.length} modules, ${total} bytes; ${compared} beside the old path's: ${total && compared ? growth.reduce((n, g) => n + g[1], 0) : 0} vs ${savedTotal} bytes (${pct(growth.reduce((n, g) => n + g[1], 0), savedTotal)}%), ${bigger} bigger, ${smaller} smaller`);
  for (const [f, n, o] of growth.slice(0, 5)) console.log(`  most grown: ${f} ${o} -> ${n} (${pct(n, o)}%)`);
  console.log(`closed: ${passed} of ${jobs} jobs pass (best so far ${Math.max(was, passed)}), ${failed.length} fail: ${ok ? 'PASS' : 'FAIL'}`);
  process.exit(ok ? 0 : 1);
}

// workers (ME-C.1, replaces `order`): the quick set compiled with one worker (IL2NATIVE_PROCESSORS=1: every parallel step a list processed
// in order, rule 7) and with every core (unset), three runs each; every module must be byte-identical across all six runs. The list of
// methods to lower is fixed before lowering in a stable order (Lower/LowerJobs.cs), so no order of asks is left to vary; a difference is
// state a parallel step fills in the order its workers finish.
if (cmd === 'workers') {
  const runsEach = +opt('--runs', 3);
  const dirs = [];
  // (all: the compiler's default, the cores up to 16, named here: the suite runner gives each job 2 when it is not set, tools/il-tests.mjs --threads)
  for (const [label, extra] of [['one', { IL2NATIVE_PROCESSORS: '1' }], ['all', { IL2NATIVE_PROCESSORS: String(Math.min(cpus().length, 16)) }]]) {
    for (let i = 0; i < runsEach; i++) {
      const dir = join(outDir, `bytes-workers-${label}-${i}`);
      rmSync(dir, { recursive: true, force: true });
      mkdirSync(dir, { recursive: true });
      const e = { ...env, ...extra, IL2NATIVE_IL_TESTS_DUMP: dir };
      const r = spawnSync(process.execPath, [join(root, 'tools', 'il-tests.mjs'), '--no-build', '--modes', 'shipped', ...QUICK], { encoding: 'utf8', maxBuffer: 1 << 30, env: e });
      writeFileSync(join(outDir, `workers-${label}-${i}.log`), (r.stdout ?? '') + (r.stderr ?? ''));
      dirs.push(dir);
    }
  }
  const all = new Set(dirs.flatMap((d) => readdirSync(d).filter((f) => f.endsWith('.wasm'))));
  const bad = [];
  for (const f of [...all].sort()) {
    const present = dirs.filter((d) => existsSync(join(d, f)));
    if (present.length !== dirs.length) { bad.push(`${f}: compiles in ${present.length} of ${dirs.length} runs`); continue; }
    const first = readFileSync(join(dirs[0], f));
    const differ = dirs.slice(1).filter((d) => !first.equals(readFileSync(join(d, f))));
    if (differ.length) bad.push(`${f}: differs from ${dirs[0]} in ${differ.map((d) => d.replace(/^.*bytes-workers-/, '')).join(', ')}`);
  }
  console.log(bad.join('\n'));
  console.log(`workers: ${all.size} modules, ${bad.length} depend on the workers: ${bad.length ? 'FAIL' : 'PASS'}`);
  process.exit(bad.length ? 1 : 0);
}

// fast (T1): the inner loop's check, a few minutes: the quick set compiled and run (as `closed`, its modules dumped), each module compared
// byte for byte with a saved set (--bytes dir: a run's bytes-fast or bytes-closed copied aside; none given: not compared), and a determinism
// spot check beside it: f134 compiled cold in fresh processes (the tests' `framework` command) with 1 worker and with 7, twice each, the
// four modules identical. Passes when the only failed jobs are the known ones (KNOWN_CLOSED), every module is identical to the saved set,
// and the spot check gives one module. It is no substitute for the full chain (docs/MIDDLE-END-REARCH.md, "The test suite's speed").
const KNOWN_CLOSED = ['shipped prog FrameworkPrograms f1001_destroy_shapes'];
if (cmd === 'fast') {
  const t0 = Date.now();
  const dir = join(outDir, 'bytes-fast'), spot = join(outDir, 'fast-spot');
  for (const d of [dir, spot]) { rmSync(d, { recursive: true, force: true }); mkdirSync(d, { recursive: true }); }
  // (the spot check's compiles, four fresh processes started first and run beside the quick set)
  const prog = join(root, 'tests', 'Il2Native.IL.Tests', 'FrameworkPrograms', 'f134_expression_nullable_member.cs');
  const spots = [['1', 'a'], ['7', 'a'], ['1', 'b'], ['7', 'b']].map(([p, k]) => new Promise((res) => {
    const out = join(spot, `f134.${p}.${k}.wasm`);
    const c = spawn('dotnet', [testsDll, 'framework', fw, prog, out], { env: { ...env, IL2NATIVE_PROCESSORS: p }, stdio: ['ignore', 'pipe', 'pipe'] });
    let log = ''; c.stdout.on('data', (d) => (log += d)); c.stderr.on('data', (d) => (log += d));
    c.on('exit', (code) => res({ p, k, out, code, log }));
  }));
  const r = spawnSync(process.execPath, [join(root, 'tools', 'il-tests.mjs'), '--no-build', '--modes', 'shipped', ...QUICK], { encoding: 'utf8', maxBuffer: 1 << 30, env: { ...env, IL2NATIVE_IL_TESTS_DUMP: dir } });
  const out = (r.stdout ?? '') + (r.stderr ?? '');
  writeFileSync(join(outDir, 'fast.log'), out);
  const jobs = Number(/^(\d+) jobs \(/m.exec(out)?.[1] ?? NaN);
  const failed = [...new Set([...out.matchAll(/^== FAILED (.+)$/gm)].map((m) => m[1].trim()))];
  const unknown = failed.filter((f) => !KNOWN_CLOSED.includes(f));
  for (const f of failed) console.log(`FAILED ${f}${KNOWN_CLOSED.includes(f) ? ' (known)' : ''}`);
  console.log(`closed: ${Number.isFinite(jobs) ? jobs - failed.length : 0} of ${jobs} jobs pass, ${unknown.length} unknown failures: ${Number.isFinite(jobs) && jobs > 0 && unknown.length === 0 ? 'PASS' : 'FAIL'}`);
  let bytesOk = true;
  const base = opt('--bytes', null);
  if (base) {
    const a = new Set(readdirSync(base).filter((f) => f.endsWith('.wasm'))), b = new Set(readdirSync(dir).filter((f) => f.endsWith('.wasm')));
    const diff = [];
    let same = 0, bytes = 0;
    for (const f of [...new Set([...a, ...b])].sort()) {
      if (!a.has(f) || !b.has(f)) { diff.push(`${f}: ${a.has(f) ? 'missing now' : 'new'}`); continue; }
      const x = readFileSync(join(base, f)), y = readFileSync(join(dir, f));
      bytes += y.length;
      if (x.equals(y)) same++; else diff.push(`${f}: ${x.length} -> ${y.length}`);
    }
    for (const d of diff.slice(0, 20)) console.log('  ' + d);
    bytesOk = diff.length === 0;
    console.log(`bytes vs ${base}: ${a.size} modules, ${same} identical (${bytes} bytes), ${diff.length} differ: ${bytesOk ? 'PASS' : 'FAIL'}`);
  } else console.log('bytes: no saved set given (--bytes dir): not compared');
  const sp = await Promise.all(spots);
  const hashes = new Set(sp.filter((s) => s.code === 0 && existsSync(s.out)).map((s) => readFileSync(s.out).toString('base64')));
  const spotOk = sp.every((s) => s.code === 0) && hashes.size === 1;
  for (const s of sp) if (s.code !== 0) console.log(`  spot f134 at ${s.p} workers exit ${s.code}: ${s.log.split('\n').slice(-5).join(' | ')}`);
  console.log(`determinism spot: f134 cold in ${sp.length} fresh processes (1 and 7 workers), ${hashes.size} distinct: ${spotOk ? 'PASS' : 'FAIL'}`);
  const ok = Number.isFinite(jobs) && jobs > 0 && unknown.length === 0 && bytesOk && spotOk;
  console.log(`fast: ${ok ? 'PASS' : 'FAIL'} in ${((Date.now() - t0) / 1000).toFixed(0)} s`);
  process.exit(ok ? 0 : 1);
}

// ---- speed (docs/MIDDLE-END-PLAN.md section 3): wall, CPU and each phase of five compiles (rows "name:off", the name they had
// when the import cache, deleted in ME-R4.8, had an "on" row beside them).
// speed-save writes tests/out/middle/speed.json; speed compares with it (a wall time more than 5% above fails).
if (cmd === 'speed' || cmd === 'speed-save') {
  const file = join(outDir, 'speed.json');
  const dir = join(scratch, 'speed');
  mkdirSync(dir, { recursive: true });
  const fwProgram = (n) => join(root, 'tests', 'Il2Native.IL.Tests', 'FrameworkPrograms', n + '.cs');
  const hello = join(dir, 'hello.cs'), bench = join(dir, 'bench.cs');
  writeFileSync(hello, 'using System;\nclass P { static int Main() { Console.WriteLine("Hello, World!"); return 0; } }\n');
  writeFileSync(bench, readFileSync(join(root, 'tools', 'bench', 'Programs.cs'), 'utf8') + '\nstatic class IlMain { static void Main() => Bench.RunAll(); }\n');
  const programs = { hello, f10: fwProgram('f10_string_empty'), f179: fwProgram('f179_canonical_lookups'), bench, f449: fwProgram('f449_expression_trees_captures') };
  const only = opt('--part', null)?.split(',');
  // (a phase line: "phase r2 low passes   294 ms  at ..."; a solve step: "phase    groups   106 ms  at ...")
  const phases = (log) => {
    const p = { scan: 0, solve: 0, lower: 0, late: 0, low: 0, back: 0, scans: 0, solves: 0, lowers: 0 };
    for (const m of log.matchAll(/^phase (r\d+ )?\s*(.+?)\s+(\d+) ms/gm)) {
      const n = m[2], ms = +m[3];
      // ("reach" is the solve's load of the live set (ClosedPath.cs LoadPhase), counted as the scan's; "signatures" ends each solve)
      if (n === 'reach') { p.scan += ms; p.scans++; }
      else if (n === 'signatures') { p.solve += ms; p.solves++; }
      // (ME-P's marks: the engine's runs and what leads to a resume were inside the next "reach" before; the tests' host's own steps are no phase)
      else if (n === 'engine' || n === 'engine start') p.scan += ms;
      // (ME-B.2: the specialisation after the freeze, the live methods' kept raw bodies imported once under the final facts (ClosedPath.cs
      // LoadPhase), is the scan's last step)
      else if (n === 'specialise') p.scan += ms;
      // (the engine's steps at the fixed point, ME-A.4 (Engine.Run's AtFixedPoint, Lower/Dependencies.cs FixedPointSteps): part of the
      // scan, before the solve; counted apart too. The request passes and resumes they replace are gone)
      else if (n === 'fixed point step') { p.scan += ms; p.fixedPoint = (p.fixedPoint ?? 0) + ms; p.fixedPointSteps = (p.fixedPointSteps ?? 0) + 1; }
      else if (n.startsWith('host:')) p.host = (p.host ?? 0) + ms;
      // (ME-C.1: "pre-create" makes every function of the frozen program, "lower" is the jobs; "lower parts" the generated parts' requests after them)
      else if (n === 'lower') { p.lower += ms; p.lowers++; }
      else if (n === 'pre-create') p.lower += ms;
      else if (n === 'lower parts') p.late += ms;
      else if (n === 'low passes') p.low += ms;
      else if (n === 'back end') p.back += ms;
      else if (n === 'generate late' || n.includes('layout')) p.late += ms;
      else p.solve += ms;
    }
    return p;
  };
  const now = {};
  for (const [name, src] of Object.entries(programs)) {
    if (only && !only.includes(name)) continue;
    const n = +opt('--runs', name === 'f449' ? 2 : 3);
    for (const mode of ['off']) {
      // (the runtime settings of the command line, src/Il2Native.Cli: the server collector and no instrumented tier; the tests'
      // host has neither, and a compile there pauses for the collector five times as long)
      const e = { IL2NATIVE_IL_PHASES: '1', DOTNET_gcServer: '1', DOTNET_TieredPGO: '0' };
      let best = null;
      for (let i = 0; i < n; i++) {
        const r = timedCompile(`speed-${name}-${mode}-${i}`, [testsDll, 'framework', fw, src, join(dir, name + '.wasm')], join(dir, `${name}.${mode}.${i}.log`), e);
        if (!best || r.wall < best.wall) best = r;
      }
      now[`${name}:${mode}`] = { wall: best.wall, cpu: best.cpu, privateMB: best.privateMB, ...phases(best.log) };
    }
  }
  const row = (k, v) => `${k.padEnd(10)} wall ${String(v.wall).padStart(6)} ms  cpu ${String(v.cpu).padStart(6)}  mem ${String(Math.round(v.privateMB)).padStart(5)} MB  scan ${String(v.scan).padStart(5)} (${v.scans})  solve ${String(v.solve).padStart(5)}  lower ${String(v.lower).padStart(5)} (${v.lowers})  late ${String(v.late).padStart(4)}  low ${String(v.low).padStart(5)}  back ${String(v.back).padStart(5)}`;
  if (cmd === 'speed-save') {
    const saved = existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')) : {};
    writeFileSync(file, JSON.stringify({ ...saved, ...now, commit: head() }, null, 1));
    for (const [k, v] of Object.entries(now)) console.log(row(k, v));
    console.log(`speed-save: ${Object.keys(now).length} rows in ${file}`);
    process.exit(0);
  }
  if (!existsSync(file)) throw new Error(`no ${file}: run speed-save first`);
  const saved = JSON.parse(readFileSync(file, 'utf8'));
  let bad = 0;
  for (const [k, v] of Object.entries(now)) {
    const was = saved[k];
    const slower = was && v.wall > was.wall * 1.05 + 100;
    // (ME-A.3: a compile loads, solves and lowers once; more than one of any is a resume after the solve)
    const again = v.scans > 1 || v.solves > 1 || v.lowers > 1;
    if (slower || again) bad++;
    console.log(row(k, v) + (was ? `   was ${was.wall} ms (${((v.wall / was.wall - 1) * 100).toFixed(1)}%)${slower ? '  SLOWER' : ''}` : '   (new)') + (again ? `  MORE THAN ONCE (${v.scans} loads, ${v.solves} solves, ${v.lowers} lowerings)` : ''));
  }
  console.log(`speed: ${Object.keys(now).length} rows, ${bad} slower than saved: ${bad ? 'FAIL' : 'PASS'}`);
  process.exit(bad ? 1 : 0);
}

// ---- goal (docs/MIDDLE-END-PLAN.md section 0, ME-D.1): the command line compiled ahead of time, alone, beside NativeAOT's ilc plus
// link (tools/goal-time.ps1, which compiles each program's C# to IL first, outside the timed runs). Passes when every program is at
// or under NativeAOT's time. Needs artifacts/il2native-aot (dotnet publish src/Il2Native.Cli -c Release -r win-x64 -p:Aot=true -o
// artifacts/il2native-aot) and tests/out/middle/nativeaot.json (tools/nativeaot-time.ps1).
if (cmd === 'goal') {
  const args = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', join(root, 'tools', 'goal-time.ps1'), '-Runs', String(+opt('--runs', 3))];
  const only = opt('--part', null);
  if (only) args.push('-Programs', only);
  if (argv.includes('--phases')) args.push('-Phases');
  const r = spawnSync('powershell', args, { stdio: 'inherit', env: process.env });
  process.exit(r.status ?? 1);
}

console.error('usage: node tools/middle-gate.mjs baseline|compare [--part p,...] [--runs N] | bytes-save|bytes [--part i/n] | closed | workers [--runs N] | speed-save|speed [--part hello,f10,f179,bench,f449] [--runs N] | goal [--part hello,f179,bench,f449] [--runs N] [--phases]');
process.exit(2);
