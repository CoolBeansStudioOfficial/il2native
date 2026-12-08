// The removal shares of reference counting per benchmark kernel and frames scene (docs/design/SHIFT-2.md 1.1, 1.2 and
// 5.5; docs/MEMORY-IR.md 9.1): each kernel of tools/bench/Programs.cs built alone (a Main that runs that one kernel
// once), and the frames scenes (tools/frames/Frames.cs with 200 warm-up and 1,000 measured frames, one module whose
// argument picks the scene, as tools/frames.mjs builds it), each built twice: as configured ("plan") and with
// IL2NATIVE_MEM_NAIVE=1, both with IL2NATIVE_COUNT_RC=1 (Lower/RcStats.cs), run under host/run.mjs, and compared by
// tools/il-rcstats.mjs:
//   executed share   1 - executed count operations / the naive build's
//   avoidable share  the same with the frees (releases of an object whose count was 1) taken out of both sides
//   static share     1 - count call sites in the module / the naive module's; all, and without runtime and generated
//                    code (Il2Native.Runtime's C#, rt.*, destroy, the struct helpers)
//   left             the plan's executed operations by category (the lowering's RcCategory tag), the largest first
//
//   node tools/rc-share.mjs [--kernels bench,frames | <kernel>...] [--switch IL2NATIVE_NO_X[=v]]... [--json out.json]
//        [--baseline main.json] [--jobs N] [--top N] [--dir d] [--fw dir] [--no-build] [--fresh]
//
// <kernel>: a bench kernel or frames scene by name (dictionary, churn, ...), or bench:<name> / frames:<name>.
// --switch: one more plan build per switch (repeatable; "=v" defaults to 1), printed as one column each (executed /
//   static share), against the same naive build: SHIFT-2.md 1.3's table.
// --baseline: a --json of an earlier run (main's): each share's difference from it, in points.
// --json: every number, per kernel and configuration, with the categories.
// The naive builds are cached by the compiler's commit (and a hash of any uncommitted change under src/ and of the
// IL tests' driver, the framework's CoreLib, the kernel's source and the IL2NATIVE_ settings that are not switches), in
// <dir>/naive (default tests/out/rc-share): they do not change while a shift works on the plan. --fresh rebuilds them.
// The switches of the environment (IL2NATIVE_NO_..., IL2NATIVE_..._BREAK) go to the plan builds only.
// Each process gets DOTNET_GCHeapHardLimit (3 GB unless set) so --jobs builds fit; --jobs defaults to the cores.
import { createHash } from 'node:crypto';
import { spawn, execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync, statSync, rmSync } from 'node:fs';
import { cpus } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { analyze, totals, share } from './il-rcstats.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const argv = process.argv.slice(2);
const valued = new Set(['--kernels', '--switch', '--json', '--baseline', '--jobs', '--top', '--dir', '--fw']);
const opt = (n, d) => { const i = argv.indexOf(n); return i >= 0 ? argv[i + 1] : d; };
const opts = (n) => argv.flatMap((a, i) => (a === n ? [argv[i + 1]] : []));
const picked = argv.filter((a, i) => !a.startsWith('--') && !valued.has(argv[i - 1]));
if (argv.includes('--help') || argv.includes('-h')) {
  console.log(readFileSync(fileURLToPath(import.meta.url), 'utf8').split('\n').filter((l) => l.startsWith('//')).map((l) => l.slice(3)).join('\n'));
  process.exit(0);
}

const dir = resolve(opt('--dir', join(root, 'tests', 'out', 'rc-share')));
const fw = resolve(opt('--fw', process.env.IL2NATIVE_FRAMEWORK ?? join(root, 'artifacts', 'framework')));
const tests = join(root, 'tests', 'Il2Native.IL.Tests', 'bin', 'Release', 'net11.0', 'Il2Native.IL.Tests.dll');
const jobs = Math.max(1, +opt('--jobs', cpus().length));
const top = +opt('--top', 5);
const switches = opts('--switch').map((s) => (s.includes('=') ? s : s + '=1'));

// ------------------------------------------------------------------ the kernels

const benchSrc = readFileSync(join(root, 'tools', 'bench', 'Programs.cs'), 'utf8');
const framesSrc = readFileSync(join(root, 'tools', 'frames', 'Frames.cs'), 'utf8');
const benchKernels = [...benchSrc.matchAll(/Time\("(\w+)", Programs\.(\w+)\)/g)].map((m) => ({ suite: 'bench', name: m[1], method: m[2] }));
const framesScenes = [...framesSrc.matchAll(/^\s*"(\w+)" => \w+,$/gm)].map((m) => ({ suite: 'frames', name: m[1] }));
const framesCut = framesSrc.replace(/const int warm = \d+, frames = \d+;/, 'const int warm = 200, frames = 1000;');
if (framesCut === framesSrc) throw new Error("tools/frames/Frames.cs: no 'const int warm = N, frames = M;' to shorten");

let kernels = [];
for (const k of (picked.length ? picked : (opt('--kernels', 'bench,frames')).split(','))) {
  const [suite, name] = k.includes(':') ? k.split(':') : [null, k];
  if (!suite && (name === 'bench' || name === 'frames')) { kernels.push(...(name === 'bench' ? benchKernels : framesScenes)); continue; }
  const found = [...benchKernels, ...framesScenes].filter((x) => x.name === name && (!suite || x.suite === suite));
  if (!found.length) throw new Error(`no kernel ${k}: bench ${benchKernels.map((x) => x.name).join(' ')}; frames ${framesScenes.map((x) => x.name).join(' ')}`);
  kernels.push(found[0]);
}
kernels = kernels.filter((k, i) => kernels.findIndex((x) => x.suite === k.suite && x.name === k.name) === i);

// A program: one source and module per bench kernel; one for every frames scene (the scene is its argument).
function programOf(k) {
  if (k.suite === 'bench') return { id: 'bench-' + k.name, args: [], text: benchSrc + `\nstatic class RcShareMain { static void Main() => System.Console.WriteLine("check ${k.name} " + Programs.${k.method}()); }\n` };
  return { id: 'frames', args: [k.name], text: framesCut + '\nstatic class RcShareMain { static void Main(string[] args) => Frames.Run(args[0]); }\n' };
}

// ------------------------------------------------------------------ configurations and the naive cache

const isSwitch = (k) => /^IL2NATIVE_(NO_|.*_BREAK$|MEM_NAIVE$)/.test(k);
const baseEnv = { ...process.env, DOTNET_GCHeapHardLimit: process.env.DOTNET_GCHeapHardLimit ?? '0xC0000000', DOTNET_CLI_TELEMETRY_OPTOUT: '1' };
for (const k of ['IL2NATIVE_COUNT_RC', 'IL2NATIVE_COUNT_RC_SITES', 'IL2NATIVE_RCSTATS_OUT', 'IL2NATIVE_RCSTATS_PRINT']) delete baseEnv[k];
const naiveEnv = Object.fromEntries(Object.entries(baseEnv).filter(([k]) => !isSwitch(k)));
naiveEnv.IL2NATIVE_MEM_NAIVE = '1';
const envSwitches = Object.entries(baseEnv).filter(([k]) => isSwitch(k)).map(([k, v]) => `${k}=${v}`);
const configs = [{ name: 'plan', label: envSwitches.join(' ') || 'as configured', env: baseEnv }];
for (const s of switches) { const [k, v] = s.split('='); configs.push({ name: s, label: s, env: { ...baseEnv, [k]: v } }); }

const git = (...a) => { try { return execFileSync('git', a, { cwd: root, encoding: 'utf8', maxBuffer: 1 << 28 }).trim(); } catch { return ''; } };
const commit = git('rev-parse', 'HEAD') || 'unknown';
const sha = (s) => createHash('sha1').update(s).digest('hex');
const dirty = git('diff', 'HEAD', '--', 'src', 'tests/Il2Native.IL.Tests/Program.cs', 'tests/Il2Native.IL.Tests/Build.cs', 'host');
const stamp = (f) => { try { const s = statSync(f); return `${s.size}:${s.mtimeMs}`; } catch { return 'none'; } };
const settings = Object.entries(naiveEnv).filter(([k]) => k.startsWith('IL2NATIVE_')).sort().map(([k, v]) => `${k}=${v}`).join(' ');
const naiveKey = (p) => sha([commit, sha(dirty), stamp(join(fw, 'System.Private.CoreLib.dll')), fw, sha(p.text), settings].join('\n')).slice(0, 16);

// ------------------------------------------------------------------ building and running

function exec(cmd, args, env, cwd) {
  return new Promise((ok) => {
    const c = spawn(cmd, args, { env, cwd, stdio: ['ignore', 'pipe', 'pipe'] });
    let out = '', err = '';
    c.stdout.on('data', (d) => { out += d; }); c.stderr.on('data', (d) => { err += d; });
    c.on('close', (status) => ok({ status, out, err }));
  });
}

let running = 0;
const queue = [];
const slot = () => new Promise((ok) => { if (running < jobs) { running++; ok(); } else queue.push(ok); });
const free = () => { const n = queue.shift(); if (n) n(); else running--; };
async function limited(f) { await slot(); try { return await f(); } finally { free(); } }

const builds = new Map();
/// The module of a program in a configuration: its wasm and site table, built once.
function build(p, cfg, naive) {
  const key = naive ? `naive/${naiveKey(p)}/${p.id}` : `${cfg.name}/${p.id}`;
  if (builds.has(key)) return builds.get(key);
  const out = join(dir, naive ? 'naive' : 'plan', naive ? naiveKey(p) : sha(cfg.name).slice(0, 8), p.id);
  const wasm = out + '.wasm', sites = out + '.sites.tsv', done = out + '.done';
  const pr = (async () => {
    if (naive && !argv.includes('--fresh') && existsSync(done)) return { wasm, sites, cached: true };
    mkdirSync(dirname(out), { recursive: true });
    writeFileSync(out + '.cs', p.text);
    rmSync(done, { force: true });
    const t0 = Date.now();
    const r = await limited(() => exec('dotnet', [tests, 'framework', fw, out + '.cs', wasm], { ...(naive ? naiveEnv : cfg.env), IL2NATIVE_COUNT_RC: '1', IL2NATIVE_COUNT_RC_SITES: sites }, root));
    if (r.status !== 0 || !existsSync(sites)) throw new Error(`compile failed (${p.id}, ${naive ? 'naive' : cfg.name}):\n${r.err}${r.out}`);
    if (naive) writeFileSync(done, `${commit}\n${settings}\n`);
    log(`built ${p.id} ${naive ? 'naive' : cfg.name} (${((Date.now() - t0) / 1000).toFixed(0)} s)`);
    return { wasm, sites, cached: false };
  })();
  builds.set(key, pr);
  return pr;
}

/// A kernel's run of a module: the counts (cached beside a cached naive module).
async function run(k, p, cfg, naive) {
  const b = await build(p, cfg, naive);
  const runFile = b.wasm.replace(/\.wasm$/, `.${k.name}.run.json`);
  if (!(b.cached && existsSync(runFile))) {
    rmSync(runFile, { force: true });
    const r = await limited(() => exec(process.execPath, [join(root, 'host', 'run.mjs'), b.wasm, ...(p.args.length ? ['--', ...p.args] : [])], { ...baseEnv, IL2NATIVE_RCSTATS_OUT: runFile }, dirname(b.wasm)));
    if (!existsSync(runFile)) throw new Error(`no counts from ${k.suite} ${k.name} (${naive ? 'naive' : cfg.name}, exit ${r.status}):\n${r.err.slice(-4000)}`);
    const check = (r.out.match(new RegExp(`^check ${k.name} .*$`, 'm')) ?? [null])[0];
    writeFileSync(runFile + '.check', check ?? `(no checksum; exit ${r.status})`);
  }
  return { sites: b.sites, runFile, check: readFileSync(runFile + '.check', 'utf8') };
}

const t00 = Date.now();
function log(s) { process.stderr.write(`[rc-share ${((Date.now() - t00) / 1000).toFixed(0).padStart(4)} s] ${s}\n`); }

// ------------------------------------------------------------------ the shares

/// The plan's executed operations by category, the generated destroy's split by what the release did: a child that was
/// null or immortal (no count changed: "Destroy(null)", the floor bench tree's naive build shares) or a live child.
function categories(a) {
  const m = new Map();
  for (const r of a.rows) {
    if (!r.ops) continue;
    if (r.category === 'Destroy') {
      const nop = Math.max(0, r.ops - r.changed);
      m.set('Destroy(null)', (m.get('Destroy(null)') ?? 0) + nop);
      m.set('Destroy', (m.get('Destroy') ?? 0) + r.ops - nop);
    } else m.set(r.category, (m.get(r.category) ?? 0) + r.ops);
  }
  return Object.fromEntries([...m].filter(([, v]) => v > 0).sort((x, y) => y[1] - x[1]));
}

/// The module's object count call sites left, by category (what the static share has not removed).
function staticCategories(a) {
  const m = new Map();
  for (const x of a.sites) if (x && (x.kind === 'retain' || x.kind === 'release')) m.set(x.category, (m.get(x.category) ?? 0) + 1);
  return Object.fromEntries([...m].sort((x, y) => y[1] - x[1]));
}

async function measure(k) {
  const p = programOf(k);
  const naiveRun = run(k, p, null, true);
  const results = await Promise.all(configs.map((c) => run(k, p, c, false)));
  const nr = await naiveRun;
  const na = analyze(nr.sites, nr.runFile);
  const entry = { suite: k.suite, name: k.name, naive: { ops: totals(na).ops, check: nr.check }, configs: {} };
  configs.forEach((c, i) => {
    const pa = analyze(results[i].sites, results[i].runFile);
    const s = share(pa, na);
    entry.configs[c.name] = {
      executed: s.share, avoidable: s.avoidable, static: s.staticShare, staticProgram: s.staticShareWithoutRuntime,
      ops: s.plan, naiveOps: s.naive, frees: s.planFrees, naiveFrees: s.naiveFrees,
      sites: s.planSites, naiveSites: s.naiveSites, programSites: s.planProgramSites, naiveProgramSites: s.naiveProgramSites,
      check: results[i].check, checkMatches: results[i].check === nr.check, categories: categories(pa), staticCategories: staticCategories(pa),
    };
  });
  log(`measured ${k.suite} ${k.name}`);
  return entry;
}

const pc = (x) => (x == null ? '—' : (100 * x).toFixed(1) + '%');
const pts = (x, b) => (x == null || b == null ? '' : ` (${(x - b) * 100 >= 0 ? '+' : ''}${((x - b) * 100).toFixed(1)})`);
const fmtN = (n) => Math.round(n).toLocaleString('en-US');

function leftText(c) {
  const parts = Object.entries(c.categories).slice(0, top).filter(([, v]) => v / c.ops >= 0.02).map(([k, v]) => `${k} ${Math.round(100 * v / c.ops)}%`);
  return `${fmtN(c.ops)} ops: ${parts.join(', ')}`;
}

function tables(results, base) {
  const find = (e) => base?.kernels?.find((x) => x.suite === e.suite && x.name === e.name)?.configs?.plan;
  const lines = [];
  lines.push(`rc-share at ${commit.slice(0, 12)}${dirty ? ' (with uncommitted changes)' : ''}; plan: ${configs[0].label}${base ? `; (points) against ${base.commit?.slice(0, 12) ?? 'the baseline'}` : ''}`);
  lines.push('');
  lines.push('| Kernel | Executed share | Avoidable share | Static share (all / without runtime+generated) | What is left (executed, by category) |');
  lines.push('|---|---|---|---|---|');
  for (const e of results) {
    const c = e.configs.plan, b = find(e);
    lines.push(`| ${e.suite} ${e.name} | ${pc(c.executed)}${pts(c.executed, b?.executed)} | ${pc(c.avoidable)}${pts(c.avoidable, b?.avoidable)} | ${pc(c.static)} / ${pc(c.staticProgram)}${pts(c.staticProgram, b?.staticProgram)} | ${leftText(c)}${c.checkMatches ? '' : ' **checksum differs from naive**'} |`);
  }
  if (configs.length > 1) {
    lines.push('');
    lines.push(`Executed / static share (all), one plan build per switch, against the same naive build:`);
    lines.push('');
    lines.push(`| Kernel | ${configs.map((c) => (c.name === 'plan' ? 'none' : c.name)).join(' | ')} |`);
    lines.push(`|---|${configs.map(() => '---').join('|')}|`);
    for (const e of results) lines.push(`| ${e.suite} ${e.name} | ${configs.map((c) => { const x = e.configs[c.name]; return `${pc(x.executed)} / ${pc(x.static)}${x.checkMatches ? '' : ' (checksum differs)'}`; }).join(' | ')} |`);
  }
  // (the count sites left in each plan module, by category: one line per module, frames' scenes share one)
  lines.push('');
  lines.push('Count call sites left in the plan module, by category:');
  lines.push('');
  const seen = new Set();
  for (const e of results) {
    const id = e.suite === 'frames' ? 'frames' : `bench ${e.name}`;
    if (seen.has(id)) continue;
    seen.add(id);
    const c = e.configs.plan;
    lines.push(`- ${id} (${fmtN(c.sites)} sites): ${Object.entries(c.staticCategories).slice(0, 9).map(([k, v]) => `${k} ${(100 * v / c.sites).toFixed(1)}%`).join(', ')}`);
  }
  return lines.join('\n');
}

const base = opt('--baseline') ? JSON.parse(readFileSync(opt('--baseline'), 'utf8')) : null;
if (!argv.includes('--no-build')) {
  log('building the compiler and the IL tests');
  execFileSync('dotnet', ['build', join(root, 'tests', 'Il2Native.IL.Tests'), '-c', 'Release', '-v', 'q', '--nologo'], { stdio: ['ignore', 'ignore', 'inherit'], env: baseEnv });
}
if (!existsSync(join(fw, 'System.Private.CoreLib.dll'))) throw new Error(`no framework at ${fw}: node tools/build-corelib.mjs, or --fw <dir>`);
log(`${kernels.length} kernels, ${configs.length} plan configuration(s) and naive, ${jobs} jobs; ${dir}`);
const results = await Promise.all(kernels.map(measure));
const text = tables(results, base);
console.log(text);
if (opt('--json')) writeFileSync(opt('--json'), JSON.stringify({ commit, dirty: !!dirty, date: new Date().toISOString(), plan: configs[0].label, switches, kernels: results }, null, 1));
const bad = results.filter((e) => Object.values(e.configs).some((c) => !c.checkMatches));
if (bad.length) { console.error(`checksums differ from the naive build: ${bad.map((e) => e.name).join(', ')}`); process.exit(1); }
