// The steps every conformance suite shares once its runners exist (tools/conformance/runtime-tests.mjs,
// roslyn-tests.mjs): the oracle (each group program under .NET), the run (il2native's module of each group, test by
// test against the oracle), the report and the triage of failures by root cause. A suite's work directory holds
// groups.json (the group programs), tests.json (every test, callable or not, with notes) and runners.json (which
// runners built); this module writes oracle/, modules/, results.json, report.json, triage.md and triage.json there.
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { readJson, writeJson, run, pool, template, runSegments, mainSegment, signature, normExit } from './lib.mjs';

/**
 * ctx: { label, work, root, par, runs, timeoutMs, compileTimeoutMs, filter (RegExp|null), shard "i/n", modes, force,
 *        heap, compileCmd, preOutcomes(mode) -> entries for cases that never reached a runner (excluded, build failures) }
 */
/** A group's CI shard: by its name, or by the group a case was taken out of, so regenerated groups keep their shards. */
export function shardOf(g, n) { let x = 0; for (const ch of g.from ?? g.name) x = (x * 31 + ch.charCodeAt(0)) >>> 0; return x % n; }

export function harness(ctx) {
  // (.NET's records: oracle/ from the main oracle, linux-x64; oracle-x86/ from Windows x86, --oracle-arch x86)
  const oracleDir = ctx.oracleArch ? `oracle-${ctx.oracleArch}` : 'oracle';
  const { work } = ctx;
  const hostRun = join(ctx.root, 'host', 'run.mjs');
  const gfile = (g) => g.name.replaceAll('/', '_');
  // (.NET's heap is capped at --oracle-heap: the target's memory is 32-bit, so a heap past that cannot exist there either,
  // and an uncapped GC scenario test takes the whole machine, and the CI runner with it)
  const dotnetEnv = (g) => ({ ...g.environment, DOTNET_GCHeapHardLimit: ctx.oracleHeap || undefined, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_DbgEnableMiniDump: '0' });
  const argWords = (s) => (String(s ?? '').match(/"[^"]*"|\S+/g) ?? []).map((w) => w.replace(/^"|"$/g, ''));

  function loadGroups() {
    const groups = readJson(join(work, 'groups.json'), null) ?? (console.error('run the runners step first'), process.exit(1));
    // (a work directory made on another machine, a CI shard on Windows: its paths are rebased onto this one)
    for (const g of groups) if (g.dll && !existsSync(g.dll)) {
      const m = /[\\/](runners[\\/].*|proj[\\/].*)$/.exec(g.dll);
      if (m) g.dll = join(work, ...m[1].split(/[\\/]/));
    }
    const rs = readJson(join(work, 'runners.json'), {});
    const [si, sn] = (ctx.shard ?? '0/1').split('/').map(Number);
    return groups.filter((g) => shardOf(g, sn) === si && (!ctx.filter || g.cases.some((c) => ctx.filter.test(c))) && (g.kind === 'main' || rs[g.name]?.ok));
  }

  async function segmentsOf(g, startOne) {
    if (g.kind === 'main') { const r = await startOne(null); return { segs: [mainSegment(r)], runs: [{ code: r.code, ms: r.ms, timedOut: r.timedOut, stderr: r.stderr.slice(-3000) }] }; }
    return runSegments(g.tests.length, startOne);
  }
  const progArgs = (g, from) => g.kind === 'main' ? argWords(g.arguments) : [String(from)];

  // a test that did not finish under .NET within the time limit has no expected output: never a pass
  const oracleTimedOut = (e) => /=> (process ended[^\n]*: )?timeout$/.test(e ?? '');

  // .NET killed (in practice: the out-of-memory killer, with other groups running beside it) has no expected output either
  const oracleKilled = (e) => /=> exit (signal SIGKILL|137)$/.test(e ?? '');

  /** A test's status from .NET's output and ours. Where .NET's own output differs between runs (thread timing, heap
   *  sizes), only the exit code is compared: those tests check themselves and report through it. */
  function judge(exp, actual, x86) {
    if (oracleTimedOut(exp.expected)) return { status: 'oracle-timeout' };
    if (oracleKilled(exp.expected)) return { status: 'oracle-killed' };
    if (normExit(actual) === normExit(exp.expected) || exp.others.some((x) => normExit(x) === normExit(actual))) return { status: 'pass' };
    // (SPEC 16: where the output depends on the pointer size, 32-bit .NET is the oracle: Windows x86's records, when there are any)
    if (x86 && [x86.expected, ...(x86.others ?? [])].some((x) => x != null && normExit(x) === normExit(actual))) return { status: 'pass', x86: true };
    const exit = (o) => /=> ([^\n]*)$/.exec(normExit(o ?? ''))?.[1];
    if (!exp.stable && exit(actual) != null && exit(actual) === exit(exp.expected)) return { status: 'pass', exitOnly: true };
    return { status: /=> (process ended[^\n]*timeout|timeout)$/.test(actual ?? '') ? 'timeout' : 'fail' };
  }

  const sameTests = (o, g) => o != null && o.tests.length === g.tests.length && o.tests.every((t, i) => t.id === g.tests[i]);

  async function oracle() {
    const groups = loadGroups();
    // (a record is for the group's tests as they are: a regenerated group of the same name is run again)
    const todo = groups.filter((g) => ctx.force || !sameTests(readJson(join(work, oracleDir, gfile(g) + '.json'), null), g));
    const wasKilled = (g) => readJson(join(work, oracleDir, gfile(g) + '.json'), { tests: [] }).tests.some((t) => oracleKilled(t.expected));
    // (and groups recorded as killed before, which are only run alone)
    const before = groups.filter((g) => !todo.includes(g) && wasKilled(g));
    console.log(`${ctx.label} oracle: ${todo.length} groups x ${ctx.runs} runs under .NET (${ctx.par} at once)`);
    const one = async (g) => {
      const cwd = dirname(g.dll);
      const all = [];
      for (let k = 0; k < ctx.runs; k++) {
        all.push(await segmentsOf(g, (from) => run(ctx.dotnet ?? 'dotnet', [g.dll, ...progArgs(g, from)], { cwd, env: dotnetEnv(g), timeout: ctx.timeoutMs })));
        // (a group that timed out under .NET is not run again: its timed-out tests have no expected output)
        if (all[k].runs.some((r) => r.timedOut)) break;
      }
      const tests = g.tests.map((id, i) => {
        const outs = all.map((a) => a.segs[i]);
        return { id, expected: outs[0], stable: outs.every((o) => o === outs[0]), others: [...new Set(outs.slice(1).filter((o) => o !== outs[0]))] };
      });
      writeJson(join(work, oracleDir, gfile(g) + '.json'), { group: g.name, tests, runs: all.map((a) => a.runs) });
    };
    await pool(todo, ctx.par, one, 'oracle ');
    // groups that .NET was killed in are run again one at a time, so the memory is theirs alone
    const killed = [...before, ...(ctx.par > 1 ? todo.filter(wasKilled) : [])];
    if (killed.length) { console.log(`${ctx.label} oracle: ${killed.length} groups killed, run again alone`); await pool(killed, 1, one, 'oracle-alone '); }
  }

  async function runModules() {
    const groups = loadGroups();
    const results = readJson(join(work, 'results.json'), {});
    const todo = [];
    for (const g of groups) {
      const o = readJson(join(work, 'oracle', gfile(g) + '.json'), null);
      if (!sameTests(o, g)) continue;
      for (const mode of ctx.modes) if (ctx.force || !g.tests.every((id) => results[`${id}|${mode}`]?.group === g.name)) todo.push({ g, o, mode });
    }
    console.log(`${ctx.label} run: ${todo.length} group-modes, ${ctx.par} at once (${ctx.compileCmd})`);
    let lastWrite = 0;
    await pool(todo, ctx.par, async ({ g, o, mode }) => {
      const o86 = readJson(join(work, 'oracle-x86', gfile(g) + '.json'), null);
      const out = join(work, 'modules', mode, gfile(g) + '.wasm');
      mkdirSync(dirname(out), { recursive: true });
      const words = template(ctx.compileCmd, { dll: g.dll, out, checked: mode === 'checked' ? '--checked' : '' });
      const c = await run(words[0], words.slice(1), { cwd: ctx.root, timeout: ctx.compileTimeoutMs, env: { DOTNET_GCHeapHardLimit: ctx.heap } });
      if (c.code !== 0 || !existsSync(out)) {
        const detail = (c.stdout + c.stderr).slice(-3000) + `\n(exit ${c.code}${c.timedOut ? ', timed out' : ''}, ${Math.round(c.ms / 1000)} s)`;
        for (const id of g.tests) results[`${id}|${mode}`] = { status: 'compile-fail', group: g.name, detail, compileMs: c.ms };
      } else {
        const cwd = dirname(g.dll);
        const got = await segmentsOf(g, (from) => run('node', [hostRun, out, '--', ...progArgs(g, from)], { cwd, env: g.environment, timeout: ctx.timeoutMs }));
        g.tests.forEach((id, i) => {
          const exp = o.tests[i];
          const actual = got.segs[i];
          const j = judge(exp, actual, o86?.tests[i]?.id === id ? o86.tests[i] : null);
          results[`${id}|${mode}`] = j.status === 'pass'
            ? { ...j, group: g.name, stable: exp.stable, compileMs: c.ms }
            : { ...j, group: g.name, stable: exp.stable, expected: exp.expected?.slice(-2000), actual: actual?.slice(-2000), stderr: got.runs.at(-1)?.stderr, compileMs: c.ms };
        });
      }
      // (written now and then as groups finish: a run cut short keeps what it did)
      if (Date.now() - lastWrite > 20000) { lastWrite = Date.now(); writeJson(join(work, 'results.json'), results); }
    }, 'run ');
    writeJson(join(work, 'results.json'), results);
  }

  /** Every test's outcome in a mode: excluded, or pass, or the step where it failed, with its detail. */
  function outcomes(mode) {
    const tests = readJson(join(work, 'tests.json'), []);
    const groups = readJson(join(work, 'groups.json'), []);
    const rs = readJson(join(work, 'runners.json'), {});
    const results = readJson(join(work, 'results.json'), {});
    const groupOf = {};
    for (const g of groups) for (const t of g.tests) groupOf[t] = g;
    const out = ctx.preOutcomes ? ctx.preOutcomes(mode, new Set(tests.map((t) => t.case))) : [];
    for (const t of tests) {
      if (ctx.filter && !ctx.filter.test(t.case)) continue;
      if (t.excluded) { out.push({ id: t.id, case: t.case, status: 'excluded', detail: t.excluded }); continue; }
      if (!t.call) { out.push({ id: t.id, case: t.case, status: 'not-callable', detail: (t.notes ?? []).join('; ') }); continue; }
      const g = groupOf[t.id];
      if (!g) { out.push({ id: t.id, case: t.case, status: 'not-grouped', detail: '' }); continue; }
      if (g.kind === 'runner' && !rs[g.name]?.ok) { out.push({ id: t.id, case: t.case, status: 'runner-build-fail', detail: rs[g.name]?.reason ?? 'not built' }); continue; }
      const r = results[`${t.id}|${mode}`];
      if (!r) { out.push({ id: t.id, case: t.case, status: 'not-run', detail: '' }); continue; }
      out.push({ id: t.id, case: t.case, status: r.status, detail: r.status === 'compile-fail' ? r.detail : r.status === 'pass' ? '' : `expected:\n${r.expected}\nactual:\n${r.actual}\nstderr:\n${r.stderr ?? ''}`, stable: r.stable, exitOnly: r.exitOnly, x86: r.x86 });
    }
    return out;
  }

  function report(show = 0) {
    const rep = { suite: ctx.label, date: new Date().toISOString(), modes: {} };
    for (const mode of ctx.modes) {
      const o = outcomes(mode);
      const counts = {};
      for (const x of o) counts[x.status] = (counts[x.status] ?? 0) + 1;
      // (passes where .NET's output varied between runs, so only the exit code was compared)
      const exitOnly = o.filter((x) => x.status === 'pass' && x.exitOnly).length;
      const x86 = o.filter((x) => x.status === 'pass' && x.x86).length;
      const cases = o.filter((x) => x.status !== 'excluded');
      rep.modes[mode] = { entries: o.length, counts, passExitCodeOnly: exitOnly, passX86Oracle: x86, passRate: cases.length ? +(100 * (counts.pass ?? 0) / cases.length).toFixed(2) : 0 };
      console.log(`== ${ctx.label}, ${mode}: ${o.length} entries; ` + Object.entries(counts).sort((a, b) => b[1] - a[1]).map(([k, v]) => `${v} ${k}`).join(', ') + ` (pass ${rep.modes[mode].passRate}% of the non-excluded; ${exitOnly} passes compared by exit code only, .NET's output varying; ${x86} matching x86 .NET only)`);
      for (const x of o.filter((x) => !['pass', 'excluded'].includes(x.status)).slice(0, show)) console.log(`FAIL ${mode} ${x.status} ${x.id}\n  ${String(x.detail).split('\n').slice(0, 6).join('\n  ')}`);
    }
    writeJson(join(work, 'report.json'), rep);
    return rep;
  }

  /** The root cause of a failure as a short signature: the step, then the first meaningful line of what went wrong. */
  function rootCause(x) {
    const d = String(x.detail ?? '');
    if (x.status === 'compile-fail') {
      const lines = d.split('\n');
      const line = lines.find((l) => /error|exception|unsupported|not supported|Unhandled|not implemented/i.test(l)) ?? lines.find((l) => l.trim());
      return 'il2native compile: ' + signature(line);
    }
    if (x.status === 'fail' || x.status === 'timeout') {
      const actual = /actual:\n([\s\S]*?)\nstderr:/.exec(d)?.[1] ?? '';
      const expected = /expected:\n([\s\S]*?)\nactual:/.exec(d)?.[1] ?? '';
      const stderr = d.split('\nstderr:\n')[1] ?? '';
      const aEnd = actual.split('\n').at(-1) ?? '', eEnd = expected.split('\n').at(-1) ?? '';
      if (/process ended/.test(aEnd)) {
        const why = stderr.split('\n').find((l) => /RuntimeError|unreachable|trap|abort|Error:|exception|out of bounds/i.test(l));
        return `run: process ended (${aEnd.replace(/^=> process ended[^:]*: /, '')})` + (why ? ': ' + signature(why) : '');
      }
      if (aEnd !== eEnd) return `run: result differs: expected ${signature(eEnd)}; got ${signature(aEnd)}`;
      return 'run: output differs before the result';
    }
    if (x.status === 'case-build-fail' || x.status === 'runner-build-fail') return `${x.status}: ` + signature(d.split('\n')[0].replace(/^.*?: error /, 'error '));
    if (x.status === 'not-callable') return 'not-callable: ' + signature(d);
    return x.status;
  }

  function triage(top = 40) {
    const mode = ctx.modes[0];
    const o = outcomes(mode).filter((x) => !['pass', 'excluded'].includes(x.status));
    const clusters = {};
    for (const x of o) (clusters[rootCause(x)] ??= []).push(x);
    const sorted = Object.entries(clusters).sort((a, b) => b[1].length - a[1].length);
    const lines = [`# ${ctx.label} against il2native (${mode}): ${o.length} failing entries in ${sorted.length} clusters`, ''];
    for (const [k, xs] of sorted) {
      lines.push(`## ${xs.length} × ${k}`, '');
      for (const x of xs.slice(0, 5)) lines.push(`- ${x.id}`);
      const ex = xs[0].detail ? String(xs[0].detail).split('\n').slice(0, 14).join('\n') : '';
      if (ex) lines.push('', '```', ex, '```');
      lines.push('');
    }
    writeFileSync(join(work, 'triage.md'), lines.join('\n'));
    writeJson(join(work, 'triage.json'), sorted.map(([k, xs]) => ({ cause: k, count: xs.length, tests: xs.map((x) => x.id) })));
    console.log(lines[0]);
    for (const [k, xs] of sorted.slice(0, top)) console.log(`${String(xs.length).padStart(6)}  ${k}`);
    console.log(`(triage.md in ${work})`);
  }

  /** Compares recorded failures again (after a change to how outputs compare), from the oracle records. */
  function recompare() {
    const results = readJson(join(work, 'results.json'), {});
    const groups = Object.fromEntries(readJson(join(work, 'groups.json'), []).map((g) => [g.name, g]));
    let changed = 0;
    for (const [k, r] of Object.entries(results)) {
      if (!['fail', 'timeout', 'oracle-killed'].includes(r.status) || r.actual == null) continue;
      const o = readJson(join(work, 'oracle', r.group.replaceAll('/', '_') + '.json'), null);
      const id = k.slice(0, k.lastIndexOf('|'));
      const exp = o?.tests.find((t) => t.id === id);
      if (!exp || r.actual.length >= 2000) continue;
      const x86 = readJson(join(work, 'oracle-x86', r.group.replaceAll('/', '_') + '.json'), null)?.tests.find((t) => t.id === id);
      const j = judge(exp, r.actual, x86);
      if (j.status === r.status) continue;
      results[k] = j.status === 'pass' ? { ...j, group: r.group, stable: exp.stable, compileMs: r.compileMs } : { ...r, ...j, expected: exp.expected?.slice(-2000) };
      changed++;
    }
    writeJson(join(work, 'results.json'), results);
    console.log(`${ctx.label}: ${changed} recorded failures changed status when compared again`);
  }

  /** Cases of a runner group that did not compile with il2native: the case the error names (else every case of the group)
   *  goes into isolate.json, so the next runners step gives it a runner of its own and one case's failure costs only itself.
   *  asmOf: case id -> its assembly's simple name. */
  function isolate(asmOf) {
    const results = readJson(join(work, 'results.json'), {});
    const set = new Set(readJson(join(work, 'isolate.json'), []));
    const before = set.size;
    for (const g of readJson(join(work, 'groups.json'), [])) {
      if (g.kind !== 'runner' || g.cases.length < 2) continue;
      const r = g.tests.flatMap((t) => ctx.modes.map((m) => results[`${t}|${m}`])).find((x) => x?.status === 'compile-fail' && x.group === g.name);
      if (!r) continue;
      const named = new Set([...String(r.detail).matchAll(/\[([^\]\s]+)\]/g)].map((m) => m[1].toLowerCase()));
      const guilty = g.cases.filter((c) => named.has(String(asmOf[c]).toLowerCase()));
      for (const c of guilty.length ? guilty : g.cases) set.add(c);
      // (the group's results go: what is left of it, and its cases alone, run again)
      for (const t of g.tests) for (const m of ctx.modes) delete results[`${t}|${m}`];
    }
    writeJson(join(work, 'results.json'), results);
    writeJson(join(work, 'isolate.json'), [...set].sort());
    console.log(`${set.size - before} cases of groups that did not compile get runners of their own (isolate.json: ${set.size})`);
  }

  /** Merges results files (from CI shards) into the work directory's results.json. */
  function merge(files) {
    const results = readJson(join(work, 'results.json'), {});
    for (const f of files) Object.assign(results, readJson(f, {}));
    writeJson(join(work, 'results.json'), results);
    console.log(`${ctx.label}: merged ${files.length} results files, ${Object.keys(results).length} results`);
  }

  return { oracle, run: runModules, report, triage, outcomes, merge, recompare, isolate };
}
