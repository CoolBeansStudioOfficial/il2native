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
// --list: the claims, and the IL2NATIVE_NO_* switches of the compiler and the runtime sorted into optimizations and the
// rest (below), with which optimizations have a break claim by name (IL2NATIVE_NO_X and IL2NATIVE_X_BREAK).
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
  // (C# programs, and the IL ones assembled with ilasm)
  for (const f of readdirSync(d).filter((x) => x.endsWith('.cs') || x.endsWith('.il')).sort()) {
    const name = f.slice(0, -3);
    const text = readFileSync(join(d, f), 'utf8');
    const seen = new Set();
    for (const m of text.matchAll(/\b(IL2NATIVE_[A-Z0-9_]*BREAK[A-Z0-9_]*)(?:=([0-9A-Za-z_]+))?/g)) {
      if (m[1].startsWith('IL2NATIVE_NO_')) continue;
      // (a number, or a lowercase word for a switch that names which rule to break: IL2NATIVE_SAME_BASE_LOADS_BREAK=overlap)
      const value = m[2] && /^(\d+|[a-z]+)$/.test(m[2]) ? m[2] : '1';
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

// The IL2NATIVE_NO_* switches that are not an optimization's (sorted by hand from each switch's comment; every other one
// turns an optimization off, analysis precision that changes the code included, and SPEC 7 wants a break twin for it):
const notOptimizations = {
  // compile speed only: the module is the same bytes either way
  speed: ['ASK_HINTS', 'ELEMS_MEMO', 'ENGINE_WORKERS', 'IMPLS_MEMO', 'IMPORT_CACHE', 'PARALLEL_LOWERING', 'REACH_WORKERS', 'READ_DEDUP',
    'REINTERPRET_INDEX', 'SHARED_IMPL', 'SHARED_PURE', 'STOREIDX', 'WILD_JOIN', 'HASHSEQ', 'ESCAPE_AT_FREEZE', 'EARLY_STOPS', 'CLONE_PREDICT',
    // (the engine's queue order: the same fixed point, but for where a range is widened)
    'FRESH_FIRST',
    // (the same answers sooner: a refusal known for any arguments, a copy made only when needed, a Bottom implementation asked first)
    'PURE_ENTRY_CHECK', 'LAZY_ARGS', 'BOTTOM_IMPL'],
  // measurements and diagnoses, not modes
  measurement: ['CANON', 'MEM_SYNC', 'METHOD_THUNKS', 'NONNULL_INLINE', 'SYNCHRONIZED', 'TAKE_IN'],
  // features, modes and correctness fixes whose switch gives back the old, less complete behaviour
  feature: ['DETERMINISM', 'THREADS', 'CANONICAL', 'NESTED_CANON', 'UNIVERSAL', 'UNIVERSAL_ARRAYS', 'UNIVERSAL_CONE', 'UNIVERSAL_CONSTRUCTED',
    'UNIVERSAL_MD_ARRAYS', 'UNIVERSAL_METHODS', 'UNIV_NAMED_VALUES', 'OPEN_GENERICS', 'OPEN_UNKNOWN_METHODS', 'OPEN_INSTANCE_ENTRIES',
    'QUERYABLE_COUNTERPARTS', 'METHOD_POINTERS', 'MEMBER_RECORDS', 'POINTER_MEMBERS', 'MADE_POINTERS', 'REFLECTABLE_TYPES',
    'REFLECTED_ARRAYS', 'DECLARED_ARRAYS', 'UNKNOWN_ARRAYS', 'LITERAL_MEMBERS', 'TYPE_ATTRIBUTES', 'USAGE_ATTRIBUTES',
    'ATTRIBUTE_ARGUMENT_MEMBERS', 'DATAFLOW_REFLECTION', 'LOOP_SAFEPOINTS', 'PLUGIN_THREAD_ESCAPE', 'REQUIRES_WARNINGS', 'GROUPS',
    'STRUCT_LINKS', 'LOWERING_ROOTS', 'MARKS_ROOTS', 'DELEGATE_LISTS', 'TYPEDESCRIPTOR_PROPERTIES', 'MARSHAL_RECORDS',
    'ACCESSOR_PROPERTIES', 'HELPER_MISS_RESUME', 'LOWERED_CONSTRUCTED', 'LATE_WITH_BOXES', 'REFUSED_PREINIT_RESUME', 'ARG_COPY_UNWIND',
    'HOLDS_CALLS', 'REFLECT_CANON', 'REFLECT_INVOKER_GATE', 'CTOR_ARITY', 'FORMAT_LOWERING', 'TYPED_HOLES', 'UTF8_DECODER_IDIOM',
    // (facts withheld for soundness: the switch brings the unsound fact back, so it is itself the break)
    'DELEGATE_BASE_FIELDS', 'ATTRIBUTE_FIELDS', 'REPLACED_RETURNS', 'REPLACED_SLOTS', 'THUNK_ARGS', 'CANON_SLOTS', 'MODE_READ',
    // (lifetimes kept longer for soundness: what an address derived by arithmetic, or a span local, keeps alive)
    'ADDRESS_ARITHMETIC', 'BYREFLIKE_LOCAL_WRITES'],
};
const kindOf = (k) => Object.entries(notOptimizations).find(([, l]) => l.includes(k))?.[0] ?? 'optimization';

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
  // (a twin named for its rule, not its switch; and the twins the checks groups break in-process, tests/Il2Native.IL.Tests/*.cs)
  const alias = { SCCP_PHI: 'SCCP', INLINE_NULL: 'IR_INLINE', INLINE_TRACE: 'INLINE_SCOPES', DOWN: 'DOWN_STORES', FRESH: 'FRESH_STORES', ISO: 'ISO_STORES' };
  const inProcess = new Set();
  for (const f of readdirSync(testsDir).filter((x) => x.endsWith('.cs')))
    for (const m of readFileSync(join(testsDir, f), 'utf8').matchAll(/\bIL2NATIVE_([A-Z0-9_]*?)_?BREAK\b/g)) if (!m[0].startsWith('IL2NATIVE_NO_')) inProcess.add(m[1]);
  const ruleOf = (n) => alias[n] ?? n;
  const breaks = new Set([...claims.filter((c) => !c.stale).map((c) => c.sw.replace(/^IL2NATIVE_/, '').replace(/_?BREAK_?/, '')), ...inProcess].map(ruleOf));
  const kinds = {};
  for (const k of switches.keys()) (kinds[kindOf(k)] ??= []).push(k);
  const opts = kinds.optimization ?? [];
  const withBreak = opts.filter((k) => breaks.has(k));
  console.log(`\n${claims.length} break claims in ${new Set(claims.map((c) => c.name)).size} programs, ${new Set(claims.map((c) => c.sw)).size} break switches (${claims.filter((c) => c.stale).length} stale)`);
  console.log(`${switches.size} IL2NATIVE_NO_* switches: ${Object.entries(kinds).map(([k, l]) => `${l.length} ${k}`).join(', ')}`);
  console.log(`optimizations with a break claim of the same name: ${withBreak.length} of ${opts.length}: ${withBreak.join(', ')}`);
  if (args.includes('--missing')) console.log('without: ' + opts.filter((k) => !breaks.has(k)).map((k) => `${k} (${switches.get(k)})`).join('\n  '));
  process.exit(0);
}
if (!existsSync(dll)) { console.error('no test build: dotnet build tests/Il2Native.IL.Tests -c Release'); process.exit(2); }

const logs = join(root, 'tests', 'out', 'break-check');
mkdirSync(logs, { recursive: true });

function run(c, broken, checked = false) {
  return new Promise((done) => {
    const env = { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_GCHeapHardLimit: process.env.DOTNET_GCHeapHardLimit ?? '0x100000000' };
    if (broken) env[c.sw] = c.value;
    if (checked) env.IL2NATIVE_IL_CHECKED = '1';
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
      writeFileSync(join(logs, `${c.name}.${c.sw}${broken ? '' : '.plain'}${checked ? '.checked' : ''}.log`), out);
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
    let b = await run(c, true);
    // (caught: the program ran and failed with the rule broken; a crash of the run is a failure too. A break that frees
    // memory still in use may print the same in the shipped build: the checked build, which poisons freed memory, is asked then)
    let caught = b.code !== 0 && (b.failed > 0 || !b.ran);
    if (!caught) { b = await run(c, true, true); caught = b.code !== 0 && (b.failed > 0 || !b.ran); if (caught) c.how = 'checked'; }
    let plain = null;
    if (both) plain = await run(c, false);
    const plainOk = plain == null || (plain.code === 0 && plain.passed > 0);
    if (!caught || !plainOk) missed++;
    if (!b.ran && b.code === 0) idle++;
    const line = `${caught ? 'caught' : 'MISSED'}  ${c.name.padEnd(48)} ${c.sw}=${c.value}  (${c.how ? c.how + ' build, ' : ''}${b.secs.toFixed(0)} s${plain ? `; plain ${plainOk ? 'passes' : 'FAILS'}` : ''})`;
    results.push(line);
    console.log(line);
  }
}
await Promise.all(Array.from({ length: jobs }, worker));
console.log(`\n${chosen.length - missed} of ${chosen.length} breaks caught${idle ? ` (${idle} ran no test: wrong program name?)` : ''}`);
process.exit(missed ? 1 : 0);
