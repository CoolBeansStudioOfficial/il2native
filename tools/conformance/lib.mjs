// What the conformance harnesses (tools/conformance/*-tests.mjs) share: processes with timeouts, a pool, the run of a
// group program that a test ended early (continued after it), per-test segments of a run's output, comparisons and the
// triage of failures by root cause.
import { spawn, execFileSync } from 'node:child_process';
import { constants } from 'node:os';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';

export const readJson = (p, dflt) => existsSync(p) ? JSON.parse(readFileSync(p, 'utf8')) : dflt;
export const writeJson = (p, v) => { mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, JSON.stringify(v, null, 1)); };

export function run(cmd, args, { cwd, env, timeout = 300_000, input, maxOutput = 4 << 20 } = {}) {
  return new Promise((done) => {
    const t0 = Date.now();
    const e = { ...process.env, ...env };
    for (const k of Object.keys(e)) if (e[k] === undefined) delete e[k];
    const p = spawn(cmd, args, { cwd, env: e, windowsHide: true, detached: process.platform !== 'win32' });
    const out = [], err = [];
    let outBytes = 0, timedOut = false;
    const timer = setTimeout(() => { timedOut = true; killTree(p.pid); }, timeout);
    p.stdout.on('data', (d) => { if (outBytes < maxOutput) out.push(d); outBytes += d.length; });
    p.stderr.on('data', (d) => { if (err.length < 1000) err.push(d); });
    p.stdin.on('error', () => { });
    if (input !== undefined) p.stdin.end(input); else p.stdin.end();
    p.on('error', (x) => { clearTimeout(timer); done({ code: -1, stdout: '', stderr: String(x), ms: Date.now() - t0, timedOut }); });
    // (a process a signal ended reports 128 + the signal's number, as a shell does: .NET's abort on Linux is 134, the module's too)
    p.on('close', (code, signal) => { clearTimeout(timer); done({ code: code ?? (signal ? 128 + (constants.signals[signal] ?? 0) : -1), stdout: Buffer.concat(out).toString('utf8'), stderr: Buffer.concat(err).toString('utf8'), ms: Date.now() - t0, timedOut }); });
  });
}

export function killTree(pid) {
  try {
    if (process.platform === 'win32') execFileSync('taskkill', ['/pid', String(pid), '/t', '/f'], { stdio: 'ignore' });
    else process.kill(-pid, 'SIGKILL');
  } catch { try { process.kill(pid, 'SIGKILL'); } catch { } }
}

export async function pool(items, n, fn, label = '') {
  let next = 0, doneCount = 0;
  const t0 = Date.now();
  let last = 0;
  const worker = async () => {
    while (next < items.length) {
      const i = next++;
      await fn(items[i], i);
      doneCount++;
      if (Date.now() - last > 15000 || doneCount === items.length) {
        last = Date.now();
        console.log(`  ${label}${doneCount}/${items.length} (${((Date.now() - t0) / 1000).toFixed(0)} s)`);
      }
    }
  };
  await Promise.all(Array.from({ length: Math.min(n, items.length) }, worker));
}

/** Splits a command template into words (double quotes group) and fills its {placeholders}. */
export function template(cmd, vars) {
  const words = cmd.match(/"[^"]*"|\S+/g) ?? [];
  return words.map((w) => w.replace(/^"|"$/g, '').replace(/\{(\w+)\}/g, (_, k) => vars[k] ?? '')).filter((w) => w !== '');
}

export const lf = (t) => t.replaceAll('\r\n', '\n');

/** A recorded segment with `exit signal SIGxxx` (recorded before signals were numbered) as `exit 128+n`. */
export const normExit = (s) => s == null ? s : s.replace(/exit signal (SIG\w+)/g, (_, n) => `exit ${128 + (constants.signals[n] ?? 0)}`);

/**
 * Runs a group program (a runner of `count` tests, whose first argument is the test to start at) to the end: when the
 * process ends inside a test (a crash, an exit, a trap, a timeout), that test's segment records how it ended and the
 * program runs again from the next test. `start(i)` runs the program from test i and resolves to run()'s result.
 * Returns one segment per test: what the test printed, then its end line or how the process ended.
 */
export async function runSegments(count, start) {
  const segs = new Array(count).fill(null);
  const runs = [];
  let from = 0;
  while (from < count) {
    const r = await start(from);
    runs.push({ from, code: r.code, ms: r.ms, timedOut: r.timedOut, stderr: r.stderr.slice(-3000) });
    const text = lf(r.stdout);
    let cur = -1, buf = [];
    let reached = from - 1;
    for (const line of text.split('\n')) {
      const b = /^##\[(\d+)\] begin$/.exec(line);
      const e = /^##\[(\d+)\] end (.*)$/.exec(line);
      if (b) { cur = +b[1]; buf = []; reached = Math.max(reached, cur); continue; }
      if (e && +e[1] === cur) { segs[cur] = buf.concat([`=> ${e[2]}`]).join('\n'); cur = -1; continue; }
      if (cur >= 0) buf.push(line);
    }
    if (cur >= 0) {
      // the process ended inside test `cur`
      if (buf.length && buf[buf.length - 1] === '') buf.pop();
      segs[cur] = buf.concat([`=> process ended: ${r.timedOut ? 'timeout' : `exit ${r.code}`}`]).join('\n');
      from = cur + 1;
    } else if (reached < count - 1) {
      // ended between tests (or before the first): every test not reached is marked, the run continues after the first
      const k = reached + 1;
      segs[k] = `=> process ended before the test: ${r.timedOut ? 'timeout' : `exit ${r.code}`}`;
      from = k + 1;
    } else from = count;
  }
  return { segs, runs };
}

/** A main-mode case: its whole output and how it ended is its one segment. */
export function mainSegment(r) {
  return lf(r.stdout).replace(/\n?$/, '\n') + (r.timedOut ? '=> timeout' : `=> exit ${r.code}`);
}

/** The root-cause signature of a failure, for clustering: names, numbers and paths taken out. */
/** The commonest reasons in a build status map, printed (the CI log is where they are read). */
export function topReasons(status, n = 10) {
  const c = {};
  for (const s of Object.values(status)) if (!s.ok) { const k = signature(String(s.reason).replace(/^.*?: error /m, 'error ')); c[k] = (c[k] ?? 0) + 1; }
  for (const [k, v] of Object.entries(c).sort((a, b) => b[1] - a[1]).slice(0, n)) console.log(`  ${String(v).padStart(5)}  ${k}`);
}

export function signature(text) {
  return String(text ?? '').split('\n').find((l) => l.trim())?.trim()
    // (the method an il2native error is in, "[asm]Type.Method(params): ", is where, not why)
    .replace(/(\[[^\]\s]+\][^\s(]*\([^)]*\):\s*)+/g, '').replace(/\bIL_[0-9a-fA-F]+\b/g, 'IL_N')
    .replace(/'[^']*'/g, "'…'").replace(/"[^"]*"/g, '"…"').replace(/`[^`]*`/g, '`…`')
    .replace(/(\/|[A-Z]:\\)[^\s:]+/g, '<path>').replace(/0x[0-9a-fA-F]+/g, '<hex>').replace(/\b\d+\b/g, 'N')
    .replace(/\b[A-Za-z_][\w.]*\.[A-Z]\w*(`\d+)?(\[[^\]]*\])?::?\w*/g, (m) => m.split(/[.:]/).slice(-1)[0] ? '<member>' : m)
    .slice(0, 160) ?? '(no output)';
}

/** One traversal project and one msbuild with -m over every project; errors attributed to their project's directory. */
let warmed = false;
/** Restores the IL SDK's packages once, alone: restored by many projects at once, its ilasm package races and is lost
 *  ("Package runtime.<rid>.microsoft.netcore.ilasm was not restored"). */
async function warmIlSdk(work) {
  if (warmed) return;
  warmed = true;
  const dir = join(work, '_warm');
  mkdirSync(dir, { recursive: true });
  writeFileSync(join(dir, 'Warm.ilproj'), '<Project Sdk="Microsoft.NET.Sdk.IL/11.0.0">\n  <PropertyGroup><TargetFramework>net11.0</TargetFramework><MicrosoftNETCoreILAsmVersion>11.0.0</MicrosoftNETCoreILAsmVersion><EnableDefaultItems>false</EnableDefaultItems></PropertyGroup>\n</Project>\n');
  const r = await run('dotnet', ['restore', join(dir, 'Warm.ilproj'), '-v:q', '-nologo'], { cwd: dir, timeout: 900_000 });
  if (r.code !== 0) console.log(`  (restoring the IL SDK alone failed: ${(r.stdout + r.stderr).trim().split('\n').slice(-2).join(' ')})`);
}

export async function msbuildAll(work, par, name, paths, relOf, batch = 400, extra = []) {
  // (in batches: one msbuild over thousands of projects grows past the memory of a small machine and dies quietly)
  await warmIlSdk(work);
  const errors = {};
  const log = [];
  for (let at = 0; at < paths.length; at += batch) {
    const part = paths.slice(at, at + batch);
    const proj = join(work, name);
    writeFileSync(proj, `<Project>\n  <ItemGroup>\n${part.map((p) => `    <P Include="${p}" />`).join('\n')}\n  </ItemGroup>\n  <Target Name="Restore"><MSBuild Projects="@(P)" Targets="Restore" BuildInParallel="true" ContinueOnError="true" /></Target>\n  <Target Name="Build"><MSBuild Projects="@(P)" Targets="Build" BuildInParallel="true" ContinueOnError="true" Properties="Configuration=Release" /></Target>\n</Project>\n`);
    const r = await run('dotnet', ['msbuild', proj, '-restore', '-t:Build', '-p:Configuration=Release', `-m:${Math.max(par, 2)}`, '-v:q', '-nologo', '-clp:NoSummary', '-nodeReuse:false', ...extra], { cwd: work, timeout: 2 * 3_600_000, maxOutput: 64 << 20 });
    log.push(`== batch ${at}..${at + part.length} exit ${r.code}${r.timedOut ? ' (timed out)' : ''}\n` + r.stdout + r.stderr);
    for (const line of (r.stdout + r.stderr).split(/\r?\n/)) {
      const m = / error [^:]*:.*\[([^\]]+\.(?:cs|il)proj)[^\]]*\]$/.exec(line) ?? /: error [^[]*\[([^\]]+\.(?:cs|il)proj)/.exec(line);
      if (!m) continue;
      const key = relOf(m[1]);
      if (key) (errors[key] ??= new Set()).add(line.replace(/\s*\[[^\]]*\]$/, '').replace(/^.*?\/proj\//, '').slice(0, 400));
    }
    console.log(`  msbuild ${Math.min(at + batch, paths.length)}/${paths.length} (exit ${r.code})`);
  }
  writeFileSync(join(work, name.replace(/\.proj$/, '.log')), log.join('\n'));
  return errors;
}
