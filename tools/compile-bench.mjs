// The compiler's own cost: wall time, CPU time and peak RSS of a
// compile, in total and per phase, for hello, the benchmarks and the self-build, for one or more builds of the compiler
// (this tree, another commit, compiler switches, a cold or warm cache), run in turn so the builds share the machine's
// state. Reproducible: every run's raw numbers, the commits, the switches and the machine go into a JSON file; the
// table gives the median over the runs (and the spread) and each build's ratio to the first.
//
//   node tools/compile-bench.mjs [options] [build ...]
//
// A build is  name=[@ref][,SWITCH=value ...][,+cold|+warm]
//   @ref          the compiler of that commit (a git worktree under tests/out/compile-bench/trees, built once per
//                 commit); no @ref: this tree
//   SWITCH=value  compiler switches for that build's runs (IL2NATIVE_DATAFLOW=1, IL2NATIVE_CACHE=on, IL2NATIVE_PARALLEL=0, ...)
//   +cold         a cached compile from an empty cache: a fresh IL2NATIVE_CACHE_DIR for every run (IL2NATIVE_CACHE=on unless given)
//   +warm         a cached compile from a full cache: one untimed run fills the build's IL2NATIVE_CACHE_DIR, then the runs
// Default builds: main=@origin/main head=   (this tree against main).
//
// options:
//   --programs hello,bench,frames,package,self,f125   what is compiled (default hello,bench,package). package: the il2native CLI on
//                                 tests/Packages/PackagesProbe (a console project with a NuGet package, built once by
//                                 dotnet build); self: the il2native CLI compiling itself, slow and over
//                                 10 GB, with a 12 GB heap cap unless --heap is given
//   --env K=V                     a switch for every build (repeatable)
//   --runs N                      timed runs per build and program (default 3)
//   --json FILE                   the raw results (default tests/out/compile-bench/<UTC stamp>.json)
//   --no-build                    this tree is not rebuilt first (a worktree is built only when it has no build yet)
//   --framework DIR               the framework (default $IL2NATIVE_FRAMEWORK, else this tree's artifacts/framework); every
//                                 build compiles against the same framework, so only the compiler differs
//   --self-input DLL              the assembly the self-build compiles (default: the first build's il2native.dll, so every
//                                 build does the same work)
//   --heap HEX                    DOTNET_GCHeapHardLimit for the compiles (default 0x300000000;
//                                 0xC00000000 for self)
//   --compare A.json B.json       no compiles: the medians of two earlier runs side by side, B against A, for every
//                                 program and build name the two have in common (or the first build of each)
//
// Examples:
//   node tools/compile-bench.mjs                                        # A/B of this tree against origin/main
//   node tools/compile-bench.mjs --runs 1 main=@main                    # main's baseline alone
//   node tools/compile-bench.mjs off=IL2NATIVE_CACHE=off cold=+cold warm=+warm
//   node tools/compile-bench.mjs rounds= dataflow=IL2NATIVE_DATAFLOW=1
//   node tools/compile-bench.mjs --programs self --runs 1 serial=IL2NATIVE_PARALLEL=0 parallel=IL2NATIVE_PARALLEL=1
//
// What is measured. The compiles run with IL2NATIVE_IL_PHASES=1 and IL2NATIVE_IL_ROUNDS_TRACE=1. On Linux the process is
// started under a small Python wrapper (getrusage of the child: exact wall, user + system CPU and peak RSS); while it
// runs, /proc/<pid> is sampled every 25 ms and at each phase line, which gives each phase its CPU time and the peak RSS
// seen during it. Elsewhere only wall time and the compiler's own phase log are reported. hello and bench are compiled
// through the IL tests' `framework` mode, which first compiles the C# to IL with Roslyn: "wall" is the process,
// "compile" the compiler's part (the last phase's stamp). The phases are grouped as
//   reach       rN reach (import, SCCP, summaries of the reached methods)
//   solve       summaries, type sets, groups, released, rN signatures
//   lower       the lowering of rounds whose module is thrown away (all but the encoded round)
//   lower-final the encoded round's lowering
//   late        generate late, layout, late parts
//   encode      the back end
//   other       any other phase name (listed by name in the JSON)
import { spawn, execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync, rmSync } from 'node:fs';
import { cpus, totalmem, platform } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const out = join(root, 'tests', 'out', 'compile-bench');
mkdirSync(out, { recursive: true });

// ---- options
const argv = process.argv.slice(2);
const opt = (name, dflt) => { const i = argv.indexOf(name); if (i < 0) return dflt; const v = argv[i + 1]; argv.splice(i, 2); return v; };
const flag = (name) => { const i = argv.indexOf(name); if (i < 0) return false; argv.splice(i, 1); return true; };
const ci = argv.indexOf('--compare');
if (ci >= 0) { compare(argv[ci + 1], argv[ci + 2]); process.exit(0); }
const globalEnv = {};
for (let i; (i = argv.indexOf('--env')) >= 0;) { const kv = argv[i + 1] ?? ''; const j = kv.indexOf('='); if (j <= 0) { console.error(`compile-bench: --env K=V: ${kv}`); process.exit(2); } globalEnv[kv.slice(0, j)] = kv.slice(j + 1); argv.splice(i, 2); }
const programs = opt('--programs', 'hello,bench,package').split(',').filter(Boolean);
const runs = +opt('--runs', '3');
const stamp = new Date().toISOString().replace(/[-:]/g, '').replace('T', '-').slice(0, 15);
const jsonPath = resolve(opt('--json', join(out, `${stamp}.json`)));
const noBuild = flag('--no-build');
const framework = resolve(opt('--framework', process.env.IL2NATIVE_FRAMEWORK ?? join(root, 'artifacts', 'framework')));
let selfInput = opt('--self-input', null);
const heapGiven = opt('--heap', process.env.DOTNET_GCHeapHardLimit ?? null);
const heapFor = (p) => heapGiven ?? (p === 'self' ? '0xC00000000' : '0x300000000');
for (const a of argv) if (a.startsWith('--')) { console.error(`compile-bench: unknown option ${a}`); process.exit(2); }
for (const p of programs) if (!['hello', 'bench', 'frames', 'package', 'self', 'f125'].includes(p)) { console.error(`compile-bench: unknown program ${p}`); process.exit(2); }
if (!existsSync(join(framework, 'System.Private.CoreLib.dll'))) { console.error(`compile-bench: no framework at ${framework} (node tools/build-corelib.mjs)`); process.exit(2); }

const specs = argv.length ? argv : ['main=@origin/main', 'head='];
const builds = specs.map((s) => {
  const k = s.indexOf('=');
  if (k <= 0) { console.error(`compile-bench: a build is name=[@ref][,SWITCH=value...][,+cold|+warm]: ${s}`); process.exit(2); }
  const b = { name: s.slice(0, k), spec: s, ref: null, env: { ...globalEnv }, cache: null };
  for (const part of s.slice(k + 1).split(',').filter(Boolean)) {
    if (part.startsWith('@')) b.ref = part.slice(1);
    else if (part === '+cold' || part === '+warm') b.cache = part.slice(1);
    else if (part.includes('=')) { const j = part.indexOf('='); b.env[part.slice(0, j)] = part.slice(j + 1); }
    else { console.error(`compile-bench: what is "${part}" in ${s}?`); process.exit(2); }
  }
  if (b.cache && !b.env.IL2NATIVE_CACHE) b.env.IL2NATIVE_CACHE = 'on';
  return b;
});
if (new Set(builds.map((b) => b.name)).size !== builds.length) { console.error('compile-bench: two builds have one name'); process.exit(2); }

// ---- the compilers: this tree, or a worktree per commit
const git = (...a) => execFileSync('git', a, { cwd: root, encoding: 'utf8' }).trim();
const dotnetBuild = (tree) => {
  for (const proj of ['src/Il2Native.Cli', 'tests/Il2Native.IL.Tests'])
    execFileSync('dotnet', ['build', join(tree, proj), '-c', 'Release', '-v', 'q', '-nologo'], { stdio: ['ignore', 'ignore', 'inherit'] });
};
const testsDll = (tree) => join(tree, 'tests', 'Il2Native.IL.Tests', 'bin', 'Release', 'net11.0', 'Il2Native.IL.Tests.dll');
const cliDll = (tree) => join(tree, 'src', 'Il2Native.Cli', 'bin', 'Release', 'net11.0', 'il2native.dll');
const builtTrees = new Map();
for (const b of builds) {
  if (b.ref == null) {
    b.tree = root;
    b.commit = git('rev-parse', 'HEAD');
    b.dirty = git('status', '--porcelain', '--untracked-files=no') !== '';
    if (!noBuild && !builtTrees.has(root)) { console.error(`building this tree (${b.commit.slice(0, 10)}${b.dirty ? ', with changes' : ''})`); dotnetBuild(root); }
  } else {
    try { b.commit = git('rev-parse', '--verify', `${b.ref}^{commit}`); }
    catch { console.error(`compile-bench: ${b.ref} is not a commit here (git fetch origin ${b.ref.replace(/^origin\//, '')}?)`); process.exit(2); }
    b.tree = join(out, 'trees', b.commit.slice(0, 12));
    b.dirty = false;
    if (!existsSync(join(b.tree, '.git'))) { console.error(`worktree for ${b.ref} (${b.commit.slice(0, 10)})`); git('worktree', 'add', '--detach', '-f', b.tree, b.commit); }
    if (!builtTrees.has(b.tree) && (!existsSync(testsDll(b.tree)) || !existsSync(cliDll(b.tree)))) { console.error(`building ${b.ref}`); dotnetBuild(b.tree); }
  }
  builtTrees.set(b.tree, true);
  b.subject = execFileSync('git', ['log', '-1', '--format=%s', b.commit], { cwd: root, encoding: 'utf8' }).trim();
}

// ---- the programs (written once; every build compiles the same source)
const src = {};
if (programs.includes('hello')) {
  src.hello = join(out, 'hello.cs');
  writeFileSync(src.hello, 'using System;\nclass P { static int Main() { Console.WriteLine("Hello, World!"); return 0; } }\n');
}
if (programs.includes('bench')) {
  src.bench = join(out, 'bench.cs');
  writeFileSync(src.bench, readFileSync(join(root, 'tools', 'bench', 'Programs.cs'), 'utf8') + '\nstatic class IlMain { static void Main() => Bench.RunAll(); }\n');
}
if (programs.includes('frames')) {
  src.frames = join(out, 'frames.cs');
  writeFileSync(src.frames, readFileSync(join(root, 'tools', 'frames', 'Frames.cs'), 'utf8') + '\nstatic class IlMain { static void Main(string[] args) => Frames.Run(args[0]); }\n');
}
if (programs.includes('f125')) src.f125 = join(root, 'tests', 'Il2Native.IL.Tests', 'FrameworkPrograms', 'f125_ldtoken_members.cs');
let packageDll = null;
if (programs.includes('package')) {
  const proj = join(root, 'tests', 'Packages', 'PackagesProbe');
  execFileSync('dotnet', ['build', proj, '-c', 'Release', '-v', 'q', '-nologo'], { stdio: ['ignore', 'ignore', 'inherit'] });
  packageDll = join(proj, 'bin', 'Release', 'net8.0', 'PackagesProbe.dll');
  if (!existsSync(packageDll)) { console.error(`compile-bench: no ${packageDll}`); process.exit(2); }
}
if (programs.includes('self')) {
  selfInput = resolve(selfInput ?? cliDll(builds[0].tree));
  if (!existsSync(selfInput)) { console.error(`compile-bench: no ${selfInput}`); process.exit(2); }
}
const command = (b, p, wasm) => p === 'self'
  ? ['dotnet', [cliDll(b.tree), selfInput, '-o', wasm, '--max-pages', '65536', '--framework', framework]]
  : p === 'package' ? ['dotnet', [cliDll(b.tree), packageDll, '-o', wasm, '--framework', framework]]
  : ['dotnet', [testsDll(b.tree), 'framework', framework, src[p], wasm]];

// ---- one compile, measured
const linux = platform() === 'linux' && existsSync('/proc/self/stat');
const python = linux ? ['python3', 'python'].find((p) => { try { execFileSync(p, ['-c', 'import resource'], { stdio: 'ignore' }); return true; } catch { return false; } }) : null;
const TICK = 100;   // (USER_HZ: clock ticks per second in /proc/<pid>/stat on Linux)
const PAGE_KB = 4;
// (the wrapper: starts the compile, says its pid at once, waits, and says the child's getrusage)
const wrapper = 'import sys,subprocess,resource,time\n' +
  't=time.time();p=subprocess.Popen(sys.argv[1:],stdout=subprocess.DEVNULL)\n' +
  'sys.stdout.write("PID %d\\n"%p.pid);sys.stdout.flush();c=p.wait();w=time.time()-t\n' +
  'r=resource.getrusage(resource.RUSAGE_CHILDREN)\n' +
  'sys.stdout.write("RUSAGE %.3f %.3f %.3f %d %d\\n"%(w,r.ru_utime,r.ru_stime,r.ru_maxrss,c));sys.stdout.flush()\n';

function procSample(pid) {
  try {
    const stat = readFileSync(`/proc/${pid}/stat`, 'utf8');
    const f = stat.slice(stat.lastIndexOf(')') + 2).split(' ');
    const cpu = (+f[11] + +f[12]) / TICK;   // (utime, stime: fields 14 and 15)
    const rssMB = (+f[21] * PAGE_KB) / 1024;  // (rss in pages: field 24)
    return { cpu, rssMB };
  } catch { return null; }
}

function compileOnce(b, p, env) {
  return new Promise((resolveRun) => {
    const wasm = join(out, `${p}-${b.name}.wasm`);
    rmSync(wasm, { force: true });
    const [cmd, args] = command(b, p, wasm);
    const fullEnv = { ...process.env, IL2NATIVE_FRAMEWORK: framework, DOTNET_GCHeapHardLimit: heapFor(p), IL2NATIVE_IL_PHASES: '1', IL2NATIVE_IL_ROUNDS_TRACE: '1', ...env };
    const t0 = process.hrtime.bigint();
    const child = python ? spawn(python, ['-c', wrapper, cmd, ...args], { env: fullEnv, stdio: ['ignore', 'pipe', 'pipe'] })
      : spawn(cmd, args, { env: fullEnv, stdio: ['ignore', 'ignore', 'pipe'] });
    let pid = python ? null : child.pid, rusage = null, stderr = '', errBuf = '', outBuf = '';
    const phases = [], rounds = [];
    let lastCpu = 0, peakSince = 0, peakAll = 0, lastSample = null;
    const sample = () => { if (!pid || !linux) return null; const s = procSample(pid); if (s) { lastSample = s; peakSince = Math.max(peakSince, s.rssMB); peakAll = Math.max(peakAll, s.rssMB); } return s; };
    const timer = linux ? setInterval(sample, 25) : null;
    const onLine = (line) => {
      const m = /^phase (?:r(\d+) )?\s*(.+?)\s+(\d+) ms\s+at\s+([\d.]+) s\s+private\s+(\d+) MB/.exec(line);
      if (m) {
        const s = sample();
        const cpu = s ? s.cpu : lastSample?.cpu ?? 0;
        phases.push({ round: m[1] != null ? +m[1] : null, name: m[2].trim(), ms: +m[3], at: +m[4], privateMB: +m[5], cpuS: s || lastSample ? +(cpu - lastCpu).toFixed(2) : null, peakMB: linux ? Math.round(peakSince) : null });
        lastCpu = cpu; peakSince = s ? s.rssMB : 0;
        return;
      }
      const r = /^round (\d+): at ([\d.]+) s, (\d+) methods/.exec(line);
      if (r) { const im = /imports kept (\d+), made (\d+)/.exec(line); rounds.push({ round: +r[1], at: +r[2], methods: +r[3], kept: im ? +im[1] : null, made: im ? +im[2] : null, text: line }); }
    };
    child.stderr.on('data', (d) => {
      errBuf += d; stderr += d;
      if (stderr.length > 1 << 20) stderr = stderr.slice(-(1 << 19));
      let i; while ((i = errBuf.indexOf('\n')) >= 0) { onLine(errBuf.slice(0, i)); errBuf = errBuf.slice(i + 1); }
    });
    if (python) child.stdout.on('data', (d) => {
      outBuf += d;
      let i; while ((i = outBuf.indexOf('\n')) >= 0) {
        const line = outBuf.slice(0, i); outBuf = outBuf.slice(i + 1);
        if (line.startsWith('PID ')) pid = +line.slice(4);
        else if (line.startsWith('RUSAGE ')) { const [w, u, s, rss, code] = line.slice(7).split(' ').map(Number); rusage = { wall: w, user: u, sys: s, rssMB: Math.round(rss / 1024), code }; }
      }
    });
    child.on('close', (code) => {
      if (timer) clearInterval(timer);
      if (errBuf) onLine(errBuf);
      const wall = Number(process.hrtime.bigint() - t0) / 1e9;
      const exit = rusage ? rusage.code : code;
      const bytes = exit === 0 && existsSync(wasm) ? readFileSync(wasm) : null;
      resolveRun({
        exit, wall: rusage ? rusage.wall : +wall.toFixed(3),
        cpu: rusage ? +(rusage.user + rusage.sys).toFixed(2) : null, user: rusage?.user ?? null, sys: rusage?.sys ?? null,
        rssMB: rusage ? rusage.rssMB : linux ? Math.round(peakAll) : null,
        compile: phases.length ? phases[phases.length - 1].at : null,
        phases, rounds, roundCount: new Set(phases.map((x) => x.round).filter((x) => x != null)).size, size: bytes?.length ?? null, sha: bytes ? createHash('sha256').update(bytes).digest('hex').slice(0, 16) : null,
        tail: exit === 0 ? undefined : stderr.split('\n').filter((l) => !l.startsWith('phase ') && !l.startsWith('round ')).slice(-15).join('\n'),
      });
    });
  });
}

// ---- grouping the phases
function groups(run) {
  const g = { reach: [0, 0, 0], solve: [0, 0, 0], lower: [0, 0, 0], 'lower-final': [0, 0, 0], late: [0, 0, 0], encode: [0, 0, 0], other: [0, 0, 0] };
  const isBackend = name => name === 'encode' || name === 'back end';
  const enc = run.phases.find((x) => isBackend(x.name));
  const finalRound = enc?.round ?? Math.max(-1, ...run.phases.map((x) => x.round ?? -1));
  const other = {};
  for (const ph of run.phases) {
    const n = ph.name;
    let k;
    if (n === 'reach' || /^(fixed point|dataflow|engine)/.test(n)) k = 'reach';
    else if (['summaries', 'type sets', 'groups', 'released', 'signatures'].includes(n)) k = 'solve';
    else if (n === 'lower') k = ph.round === finalRound ? 'lower-final' : 'lower';
    else if (['generate late', 'layout', 'late parts, layout'].includes(n)) k = 'late';
    else if (isBackend(n)) k = 'encode';
    else { k = 'other'; other[n] = (other[n] ?? 0) + ph.ms; }
    g[k][0] += ph.ms; g[k][1] += ph.cpuS ?? 0; g[k][2] = Math.max(g[k][2], ph.peakMB ?? 0);
  }
  return { g, other };
}

// ---- the runs, builds in turn
const median = (a) => { const s = a.filter((x) => x != null).sort((x, y) => x - y); if (!s.length) return null; const m = s.length >> 1; return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2; };
const results = {};
for (const p of programs) {
  results[p] = {};
  for (const b of builds) {
    results[p][b.name] = [];
    if (b.cache) {
      b.cacheDir = join(out, 'cache', b.name);
      rmSync(b.cacheDir, { recursive: true, force: true });
      if (b.cache === 'warm') {
        console.error(`${p} ${b.name}: filling the cache (untimed)`);
        const fill = await compileOnce(b, p, { ...b.env, IL2NATIVE_CACHE_DIR: b.cacheDir });
        if (fill.exit !== 0) { console.error(`${p} ${b.name}: the fill run failed (exit ${fill.exit})\n${fill.tail}`); process.exit(1); }
      }
    }
  }
  for (let r = 0; r < runs; r++)
    for (let k = 0; k < builds.length; k++) {
      const b = builds[(k + r) % builds.length];
      const env = { ...b.env };
      if (b.cache === 'cold') { const d = join(out, 'cache', `${b.name}-cold`); rmSync(d, { recursive: true, force: true }); env.IL2NATIVE_CACHE_DIR = d; }
      else if (b.cache === 'warm') env.IL2NATIVE_CACHE_DIR = b.cacheDir;
      const res = await compileOnce(b, p, env);
      results[p][b.name].push(res);
      const { g } = groups(res);
      console.error(`${p.padEnd(5)} ${b.name.padEnd(10)} run ${r + 1}/${runs}: ${res.exit === 0 ? '' : `FAILED (exit ${res.exit}) `}wall ${res.wall.toFixed(1)} s` +
        (res.cpu != null ? `, cpu ${res.cpu.toFixed(1)} s` : '') + (res.rssMB != null ? `, peak ${res.rssMB} MB` : '') +
        `, ${res.roundCount} rounds, lower ${(g.lower[0] / 1000).toFixed(1)}+${(g['lower-final'][0] / 1000).toFixed(1)} s, ${res.size ?? '-'} B`);
      if (res.exit !== 0) console.error(res.tail);
    }
}

// ---- the report
const f1 = (x, d = 1) => (x == null ? '-' : x.toFixed(d));
const ratio = (x, y) => (x == null || y == null || y === 0 ? '' : ` (${(x / y).toFixed(2)}x)`);
const spread = (a) => { const s = a.filter((x) => x != null); if (s.length < 2) return ''; const m = median(s); return m ? ` ±${(((Math.max(...s) - Math.min(...s)) / 2 / m) * 100).toFixed(0)}%` : ''; };
const lines = [];
lines.push(`compile-bench ${stamp} UTC: ${cpus().length} cores (${cpus()[0]?.model ?? '?'}), ${(totalmem() / 2 ** 30).toFixed(0)} GB, ${platform()}, node ${process.version}, ${runs} run(s) each, median${runs > 1 ? ' ±half the range' : ''}`);
for (const b of builds) lines.push(`  ${b.name}: ${b.ref ? b.ref + ' ' : 'this tree '}${b.commit.slice(0, 10)}${b.dirty ? '+changes' : ''} "${b.subject.slice(0, 70)}"${Object.keys(b.env).length ? ' ' + Object.entries(b.env).map(([k, v]) => `${k}=${v}`).join(' ') : ''}${b.cache ? ` (${b.cache} cache)` : ''}`);
const summary = {};
for (const p of programs) {
  lines.push('', `### ${p}`, '');
  lines.push(`| build | wall s | best | compile s | cpu s | peak RSS MB | rounds | methods (trace) first → last | module B | sha |`);
  lines.push(`|---|---|---|---|---|---|---|---|---|---|`);
  const base = builds[0].name;
  summary[p] = {};
  for (const b of builds) {
    const rs = results[p][b.name].filter((x) => x.exit === 0);
    const all = results[p][b.name];
    const m = { best: rs.length ? Math.min(...rs.map((x) => x.wall)) : null, wall: median(rs.map((x) => x.wall)), compile: median(rs.map((x) => x.compile)), cpu: median(rs.map((x) => x.cpu)), rss: median(rs.map((x) => x.rssMB)) };
    summary[p][b.name] = m;
    const bm = summary[p][base];
    const shas = [...new Set(rs.map((x) => x.sha))];
    const baseSha = results[p][base].find((x) => x.exit === 0)?.sha;
    const r0 = rs[0]?.rounds ?? [];
    const shaNote = shas.length > 1 ? `NOT DETERMINISTIC: ${shas.join(' ')}` : shas[0] ? shas[0] + (b.name !== base && baseSha && shas[0] !== baseSha ? ' (differs)' : b.name !== base ? ' (same)' : '') : '-';
    lines.push(`| ${b.name}${all.length - rs.length ? ` (${all.length - rs.length} failed)` : ''} | ${f1(m.wall)}${spread(rs.map((x) => x.wall))}${b.name !== base ? ratio(m.wall, bm.wall) : ''} | ${f1(m.best)} | ${f1(m.compile)}${b.name !== base ? ratio(m.compile, bm.compile) : ''} | ${f1(m.cpu)}${spread(rs.map((x) => x.cpu))}${b.name !== base ? ratio(m.cpu, bm.cpu) : ''} | ${m.rss == null ? '-' : Math.round(m.rss)}${b.name !== base ? ratio(m.rss, bm.rss) : ''} | ${rs[0]?.roundCount ?? '-'} | ${r0.length ? `${r0[0].methods} → ${r0[r0.length - 1].methods}` : '-'} | ${rs[0]?.size ?? '-'} | ${shaNote} |`);
  }
  lines.push('', `per phase group, summed over the rounds: wall ms / cpu s / peak RSS MB during the group (median)`, '');
  const keys = ['reach', 'solve', 'lower', 'lower-final', 'late', 'encode', 'other'];
  lines.push(`| build | ${keys.join(' | ')} |`, `|---|${keys.map(() => '---').join('|')}|`);
  for (const b of builds) {
    const rs = results[p][b.name].filter((x) => x.exit === 0).map(groups);
    if (!rs.length) continue;
    lines.push(`| ${b.name} | ${keys.map((k) => { const ms = median(rs.map((x) => x.g[k][0])); return ms ? `${Math.round(ms)} / ${f1(median(rs.map((x) => x.g[k][1])))} / ${median(rs.map((x) => x.g[k][2])) || '-'}` : '-'; }).join(' | ')} |`);
    const other = rs[0].other;
    if (Object.keys(other).length) lines.push(`|  (${b.name} other: ${Object.entries(other).map(([n, ms]) => `${n} ${ms}`).join(', ')}) |`);
  }
}
const report = lines.join('\n');
console.log(report);
writeFileSync(jsonPath, JSON.stringify({
  stamp, machine: { cores: cpus().length, model: cpus()[0]?.model, memGB: +(totalmem() / 2 ** 30).toFixed(1), platform: platform(), node: process.version, dotnet: (() => { try { return execFileSync('dotnet', ['--version'], { encoding: 'utf8' }).trim(); } catch { return null; } })() },
  framework, frameworkHash: existsSync(join(framework, 'framework.txt')) ? createHash('sha256').update(readFileSync(join(framework, 'framework.txt'))).digest('hex').slice(0, 16) : null,
  heap: Object.fromEntries(programs.map((p) => [p, heapFor(p)])), env: globalEnv, runs, programs, selfInput, packageDll,
  builds: builds.map(({ name, spec, ref, commit, dirty, subject, env, cache }) => ({ name, spec, ref, commit, dirty, subject, env, cache })),
  summary, results, report,
}, null, 1));
console.error(`raw results: ${jsonPath}`);
const failed = programs.some((p) => builds.some((b) => results[p][b.name].some((x) => x.exit !== 0)));
process.exit(failed ? 1 : 0);

// ---- --compare: two earlier JSON files side by side
function compare(a, b) {
  const A = JSON.parse(readFileSync(a, 'utf8')), B = JSON.parse(readFileSync(b, 'utf8'));
  const r = (x, y) => (x == null || y == null || !y ? '-' : (x / y).toFixed(2) + 'x');
  console.log(`B ${b} (${B.stamp}) against A ${a} (${A.stamp})`);
  for (const p of Object.keys(B.summary)) {
    if (!A.summary[p]) continue;
    const common = Object.keys(B.summary[p]).filter((n) => A.summary[p][n]);
    const pairs = common.length ? common.map((n) => [n, n]) : [[Object.keys(A.summary[p])[0], Object.keys(B.summary[p])[0]]];
    for (const [na, nb] of pairs) {
      const x = A.summary[p][na], y = B.summary[p][nb];
      console.log(`${p.padEnd(8)} ${na === nb ? na : na + ' -> ' + nb}: wall ${x.wall?.toFixed(1)} -> ${y.wall?.toFixed(1)} s (${r(y.wall, x.wall)}), compile ${x.compile?.toFixed(1)} -> ${y.compile?.toFixed(1)} s (${r(y.compile, x.compile)}), cpu ${x.cpu?.toFixed(1)} -> ${y.cpu?.toFixed(1)} s (${r(y.cpu, x.cpu)}), peak ${x.rss} -> ${y.rss} MB (${r(y.rss, x.rss)})`);
    }
  }
}
