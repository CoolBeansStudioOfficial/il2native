// SPEC 7: every optimization has a test whose output changes when the rule it relies on is deliberately broken. Each
// rule's break is a switch (IL2NATIVE_<rule>_BREAK=1, the rule's "break twin") that a test program names in its comments;
// this runs every such program with its switch set and requires it to FAIL (its output no longer equals .NET's), and,
// with --both, to pass without it.
//   node tools/break-check.mjs [--both] [--list] [--jobs N] [name-prefix...]
// Claims are found in tests/Il2Native.IL.Tests/{Programs,FrameworkPrograms,CyclePrograms,ThreadPrograms,RuntimePrograms}:
// a program whose text has IL2NATIVE_..._BREAK=<value> claims that its run fails with it (IL2NATIVE_NO_..._BREAK names a
// switch that turns off a "break" of some kind, not a rule's break twin: not a claim). A claim whose switch the compiler and
// the runtime no longer read is STALE: the break twin is gone and the rule has no test. (The checks groups that test a
// break in-process, such as GroupChecks or BorrowChecks, set the switch themselves and are not run here.)
// --list: the claims, and the IL2NATIVE_NO_* switches of the compiler and the runtime, with how many have a break claim
// by name (IL2NATIVE_NO_X and IL2NATIVE_X_BREAK).
// Logs: tests/out/break-check/<program>.<switch>.log.
import { existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { spawn } from 'node:child_process';
import { cpus } from 'node:os';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const testsDir = join(root, 'tests', 'Il2Native.IL.Tests');
const dll = join(testsDir, 'bin', 'Release', 'net11.0', 'Il2Native.IL.Tests.dll');
const args = process.argv.slice(2);
const both = args.includes('--both');
const list = args.includes('--list');
const ji = args.indexOf('--jobs');
const jobs = ji >= 0 ? +args[ji + 1] : Math.max(1, Math.min(4, Math.floor(cpus().length / 2)));
const prefixes = args.filter((a, i) => !a.startsWith('--') && !(ji >= 0 && i === ji + 1));

// the claims: (suite, program, switch, value)
const suites = { Programs: 'e2e', FrameworkPrograms: 'fw', CyclePrograms: 'cycles', ThreadPrograms: 'threads', RuntimePrograms: 'runtime' };
const claims = [];
for (const [dir, suite] of Object.entries(suites)) {
  const d = join(testsDir, dir);
  if (!existsSync(d)) continue;
  for (const f of readdirSync(d).filter((x) => x.endsWith('.cs')).sort()) {
    const name = f.slice(0, -3);
    const text = readFileSync(join(d, f), 'utf8');
    const seen = new Set();
    for (const m of text.matchAll(/\b(IL2NATIVE_[A-Z0-9_]*BREAK[A-Z0-9_]*)(?:=([0-9A-Za-z_]+))?/g)) {
      if (m[1].startsWith('IL2NATIVE_NO_')) continue;
      const value = m[2] && /^\d+$/.test(m[2]) ? m[2] : '1';
      const key = m[1] + '=' + value;
      if (seen.has(key)) continue;
      seen.add(key);
      claims.push({ suite, name, sw: m[1], value });
    }
  }
}
// the switches the compiler and the runtime read (a claim whose switch is not among them is stale)
const read = new Set();
{
  const walk = (d) => {
    for (const e of readdirSync(d, { withFileTypes: true })) {
      const p = join(d, e.name);
      if (e.isDirectory()) { if (!['bin', 'obj'].includes(e.name)) walk(p); continue; }
      if (!/\.(cs|mjs)$/.test(e.name)) continue;
      const t = readFileSync(p, 'utf8');
      for (const m of t.matchAll(/IL2NATIVE_([A-Z0-9_]+)/g)) read.add('IL2NATIVE_' + m[1]);
      // (the runtime's switches, asked as Env("NAME") in Lower/Runtime2.cs)
      for (const m of t.matchAll(/Env\("([A-Z0-9_]+)"\)/g)) read.add('IL2NATIVE_' + m[1]);
    }
  };
  walk(join(root, 'src'));
}
for (const c of claims) c.stale = !read.has(c.sw);
const chosen = claims.filter((c) => prefixes.length === 0 || prefixes.some((p) => c.name.startsWith(p) || c.sw.includes(p)));

if (list) {
  for (const c of chosen) console.log(`${c.name.padEnd(48)} ${c.sw}=${c.value}${c.stale ? '  (STALE: no longer read)' : ''}`);
  // the switches that turn a transformation off, and which of them have a break claim by name
  const switches = new Map();
  const walk = (d) => {
    for (const e of readdirSync(d, { withFileTypes: true })) {
      const p = join(d, e.name);
      if (e.isDirectory()) { if (!['bin', 'obj', 'TypeSystem'].includes(e.name)) walk(p); continue; }
      if (!e.name.endsWith('.cs')) continue;
      for (const m of readFileSync(p, 'utf8').matchAll(/\bIL2NATIVE_NO_([A-Z0-9_]+)/g)) if (!switches.has(m[1])) switches.set(m[1], p.slice(root.length + 1));
    }
  };
  walk(join(root, 'src'));
  const breaks = new Set(claims.map((c) => c.sw.replace(/^IL2NATIVE_/, '').replace(/_?BREAK_?/, '')));
  const withBreak = [...switches.keys()].filter((k) => breaks.has(k));
  console.log(`\n${claims.length} break claims in ${new Set(claims.map((c) => c.name)).size} programs, ${new Set(claims.map((c) => c.sw)).size} break switches`);
  console.log(`${switches.size} IL2NATIVE_NO_* switches; ${withBreak.length} with a break claim of the same name: ${withBreak.join(', ')}`);
  process.exit(0);
}
if (!existsSync(dll)) { console.error('no test build: dotnet build tests/Il2Native.IL.Tests -c Release'); process.exit(2); }

const logs = join(root, 'tests', 'out', 'break-check');
mkdirSync(logs, { recursive: true });

function run(c, broken) {
  return new Promise((done) => {
    const env = { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_GCHeapHardLimit: process.env.DOTNET_GCHeapHardLimit ?? '0x100000000' };
    if (broken) env[c.sw] = c.value;
    let filter = c.name;
    if (c.suite === 'cycles') { filter = 'cycles'; env.IL2NATIVE_ONLY = c.name; }
    const t0 = performance.now();
    const p = spawn('dotnet', [dll, filter], { env, cwd: root });
    let out = '';
    p.stdout.on('data', (d) => (out += d));
    p.stderr.on('data', (d) => (out += d));
    const timer = setTimeout(() => p.kill('SIGKILL'), 20 * 60_000);
    p.on('close', (code) => {
      clearTimeout(timer);
      writeFileSync(join(logs, `${c.name}.${c.sw}${broken ? '' : '.plain'}.log`), out);
      const m = /(\d+) passed, (\d+) failed/.exec(out);
      const passed = m ? +m[1] : 0, failed = m ? +m[2] : 0;
      done({ code, passed, failed, ran: passed + failed > 0, secs: (performance.now() - t0) / 1000 });
    });
  });
}

let missed = 0, idle = 0;
const queue = chosen.slice();
const results = [];
async function worker() {
  for (let c; (c = queue.shift()); ) {
    if (c.stale) { missed++; const line = `STALE   ${c.name.padEnd(48)} ${c.sw}=${c.value}  (the compiler and the runtime no longer read it)`; results.push(line); console.log(line); continue; }
    const b = await run(c, true);
    // (caught: the program ran and failed with the rule broken; a crash of the run is a failure too)
    const caught = b.code !== 0 && (b.failed > 0 || !b.ran);
    let plain = null;
    if (both) plain = await run(c, false);
    const plainOk = plain == null || (plain.code === 0 && plain.passed > 0);
    if (!caught || !plainOk) missed++;
    if (!b.ran && b.code === 0) idle++;
    const line = `${caught ? 'caught' : 'MISSED'}  ${c.name.padEnd(48)} ${c.sw}=${c.value}  (${b.secs.toFixed(0)} s${plain ? `; plain ${plainOk ? 'passes' : 'FAILS'}` : ''})`;
    results.push(line);
    console.log(line);
  }
}
await Promise.all(Array.from({ length: jobs }, worker));
console.log(`\n${chosen.length - missed} of ${chosen.length} breaks caught${idle ? ` (${idle} ran no test: wrong program name?)` : ''}`);
process.exit(missed ? 1 : 0);
