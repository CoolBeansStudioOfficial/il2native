// The middle-end gates (docs/MIDDLE-END-PLAN.md section 3 and section 7) on the owner's desktop, as the self-hosted runner
// of .github/workflows/desktop-gates.yml runs them. It only calls the repository's own tools with fixed arguments.
//
//   node .github/desktop-gates/gates.mjs
//
// From the environment (set by the workflow, checked here):
//   GATES   all (default) | closed | bytes | quick: which gates run after the build
//   TEST    a test name prefix (letters, digits, _ . -): run only the IL tests of that prefix, in the shipped build, in place of the gates
//   CLOSED  true: the single test runs on the closed path (IL2NATIVE_CLOSED=1), its asks written to tests/out/desktop-gates/test-misses.tsv
//   IL2NATIVE_SEED_DIR  an existing checkout on this machine whose ignored state (the bytes-save modules, the baseline failures,
//           the closed gate's best count and skip list, the test times, the oracle cache, the framework) is copied into this
//           checkout where this checkout has none. Nothing there is ever changed.
//
// Every step's output goes to the console and to tests/out/desktop-gates/<step>.log. The last lines of the log are the
// results block ("== GATES" ... "== END"), also written to the job summary. Exit 1 when any gate failed.
import { spawn } from 'node:child_process';
import { cpSync, createWriteStream, existsSync, mkdirSync, readFileSync, appendFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const logs = join(root, 'tests', 'out', 'desktop-gates');
mkdirSync(logs, { recursive: true });
const QUICK = ['f0', 'f1', 'c0', 'c1', 't0', 't1', 'r0', 'r5', 'dataflow', 'solver', 'needs', 'reflect', 'split', 'import', 'size', 'borrows', 'groups'];
const heap = { DOTNET_GCHeapHardLimit: '0x200000000' };

const gates = (process.env.GATES || 'all').trim();
const test = (process.env.TEST || '').trim();
const closed = (process.env.CLOSED || '').trim() === 'true';
if (!['all', 'closed', 'bytes', 'quick'].includes(gates)) fail(`GATES must be all, closed, bytes or quick, not "${gates}"`);
if (test && !/^[A-Za-z0-9_.-]{1,80}$/.test(test)) fail(`TEST must be a test name prefix (letters, digits, _ . -), not "${test}"`);

function fail(msg) { console.error(msg); process.exit(2); }

// one step: the child's output to the console and to its log; resolves to { code, text }
function step(name, exe, args, extra = {}) {
  console.log(`\n== ${name}: ${[exe === process.execPath ? 'node' : exe, ...args].join(' ')}`);
  const log = createWriteStream(join(logs, `${name}.log`));
  const chunks = [];
  return new Promise((done) => {
    const p = spawn(exe, args, { cwd: root, env: { ...process.env, ...extra }, stdio: ['ignore', 'pipe', 'pipe'] });
    const out = (s) => (d) => { s.write(d); log.write(d); chunks.push(d); };
    p.stdout.on('data', out(process.stdout));
    p.stderr.on('data', out(process.stderr));
    p.on('error', (e) => { log.end(); done({ code: -1, text: String(e) }); });
    p.on('close', (code) => { log.end(); done({ code: code ?? -1, text: Buffer.concat(chunks).toString('utf8') }); });
  });
}

const lastLine = (text, re) => text.split(/\r?\n/).filter((l) => re.test(l)).pop() ?? '(no result line)';
const results = [];

// ---- the seed: this checkout's ignored state, from the owner's checkout, where this one has none
const seed = (process.env.IL2NATIVE_SEED_DIR || '').trim();
if (seed) {
  if (!existsSync(seed)) fail(`IL2NATIVE_SEED_DIR is ${seed}, which does not exist on this machine`);
  for (const rel of ['tests/out/middle', 'tests/out/il-times.json', 'tests/out/il-peaks.json', 'tests/out/oracle-cache', 'artifacts/framework']) {
    const from = join(seed, rel), to = join(root, rel);
    if (!existsSync(from)) continue;
    // (force false: nothing this checkout already has is replaced, so its own closed-best.txt and logs stay)
    cpSync(from, to, { recursive: true, force: false, errorOnExist: false });
  }
}
if (!test && gates !== 'quick' && !existsSync(join(root, 'tests', 'out', 'middle', 'bytes')))
  fail('tests/out/middle/bytes (the bytes-save modules) is missing here: set the repository variable IL2NATIVE_SEED_DIR to the desk checkout that has it');

// ---- the framework, when neither this checkout nor the seed has one
if (!existsSync(join(root, 'artifacts', 'framework', 'framework.txt'))) {
  const r = await step('framework', process.execPath, ['tools/build-corelib.mjs']);
  if (r.code !== 0) { results.push(`framework: FAIL (exit ${r.code})`); finish(); }
}

// ---- build (always)
{
  const r = await step('build', 'dotnet', ['build', 'il2native.sln', '-c', 'Release', '-v', 'q', '-nologo']);
  results.push(`build: ${r.code === 0 ? 'PASS' : `FAIL (exit ${r.code})`}`);
  if (r.code !== 0) finish();
}

const failedKeys = (text) => [...text.matchAll(/^== FAILED (.+?)\s*$/gm)].map((m) => m[1]);

if (test) {
  // ---- one test (prefix), shipped build, the old or the closed path
  const extra = { ...heap, ...(closed ? { IL2NATIVE_CLOSED: '1', IL2NATIVE_DATAFLOW_MISSES: join(logs, 'test-misses.tsv') } : {}) };
  const r = await step('test', process.execPath, ['tools/il-tests.mjs', '--no-build', '--modes', 'shipped', test], extra);
  const bad = failedKeys(r.text);
  results.push(`test ${test}${closed ? ' (closed path)' : ''}: ${r.code === 0 ? 'PASS' : `FAIL (exit ${r.code}${bad.length ? ': ' + bad.join(', ') : ''})`}`);
} else {
  if (gates === 'all' || gates === 'closed') {
    const r = await step('closed', process.execPath, ['tools/middle-gate.mjs', 'closed'], heap);
    results.push(lastLine(r.text, /^closed: /) + (r.code === 0 ? '' : ` [exit ${r.code}]`));
  }
  if (gates === 'all' || gates === 'bytes') {
    const r = await step('bytes', process.execPath, ['tools/middle-gate.mjs', 'bytes'], heap);
    results.push(lastLine(r.text, /^bytes: /) + (r.code === 0 ? '' : ` [exit ${r.code}]`));
  }
  if (gates === 'all' || gates === 'quick') {
    // (plan section 3: quick passes when no job fails that is not in tests/out/middle/baseline-fail.txt; a line there is a job's
    // key as il-tests prints it after "== FAILED", or that key without its mode, or the job's name alone)
    const r = await step('quick', process.execPath, ['tools/il-tests.mjs', '--no-build', '--modes', 'shipped', ...QUICK], heap);
    const baseFile = join(root, 'tests', 'out', 'middle', 'baseline-fail.txt');
    const known = new Set(existsSync(baseFile) ? readFileSync(baseFile, 'utf8').split(/\r?\n/).map((l) => l.trim()).filter(Boolean) : []);
    const isKnown = (k) => { const w = k.split(' '); return known.has(k) || known.has(w.slice(1).join(' ')) || known.has(w[w.length - 1]); };
    const bad = failedKeys(r.text), fresh = bad.filter((k) => !isKnown(k));
    const crashed = r.code !== 0 && bad.length === 0;
    const ok = !crashed && fresh.length === 0;
    results.push(`quick: ${bad.length} failed, ${bad.length - fresh.length} of them in baseline-fail.txt${existsSync(baseFile) ? '' : ' (no baseline-fail.txt here)'}: ${ok ? 'PASS' : 'FAIL'}` +
      (fresh.length ? `\n  new failures: ${fresh.join(', ')}` : '') + (crashed ? ` [exit ${r.code}, no failure listed]` : ''));
  }
}
finish();

function finish() {
  const ok = results.every((l) => /PASS/.test(l.split('\n')[0]) && !/FAIL|\[exit/.test(l.split('\n')[0]));
  const block = ['== GATES ' + (ok ? 'PASS' : 'FAIL'), ...results, '== END'].join('\n');
  console.log('\n' + block);
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, '```\n' + block + '\n```\n');
  process.exit(ok ? 0 : 1);
}
