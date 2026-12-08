// dotnet/runtime's runtime tests (src/tests, MIT) run against il2native, with .NET as the oracle (SPEC 16).
//
// The tests come from a sparse checkout of dotnet/runtime at the tag CoreLib is built from (tools/BuildCoreLib's Tag),
// in a cache outside the repository. tools/conformance/Conformance turns each upstream test project into a plain SDK
// project over the same sources (C# or IL, ilasm from nuget.org's Microsoft.NET.Sdk.IL), with upstream's test libraries
// built from the same checkout; its xunit test methods are found in the built assemblies and called by generated
// runners, one console program per group of cases (projects with their own Main run as they are). Each runner runs
// under .NET (the oracle, twice: an output that differs between runs is unstable) and is compiled by il2native; the
// module's output must equal the oracle's, test by test, in the shipped and the checked build.
//
//   node tools/conformance/runtime-tests.mjs <command> [options]
// commands:
//   fetch     sparse-clone dotnet/runtime's src/tests and eng at the tag, and arcade's XUnitExtensions at the VMR commit
//             runtime's eng/Version.Details.xml names
//   extract   the case projects (work/proj), projects.json; project-level exclusions
//   build     build every case project (one msbuild, -m), build.json
//   runners   discover the tests (tests.json), generate and build the runners (groups.json)
//   oracle    run every group under .NET (--runs, default 2), oracle/<group>.json
//   run       compile every group with il2native and run the module, results.json
//   isolate   cases of runner groups that il2native did not compile get runners of their own at the next runners step
//   report    totals, report.json; --show n failures
//   triage    failures clustered by root cause, triage.md and triage.json in the work directory
//   all       fetch, extract, build, runners, oracle, run, report, triage
// options:
//   --cache <dir>        default $IL2NATIVE_CONFORMANCE_CACHE or ~/.cache/il2native/conformance
//   --filter <regex>     only the groups with a case whose id matches
//   --shard <i>/<n>      only every n-th group from the i-th (a CI shard)
//   --par <n>            processes at once (default: half the cores)
//   --compile "<cmd>"    the compile step, with {dll} {out} {checked}; default the repository's il2native and framework
//   --modes <list>       shipped,checked (default shipped)
//   --runs <n>           oracle runs per group (default 2)
//   --timeout <s>        per test process (default 300); --compile-timeout <s> (default 900)
//   --force              redo oracle runs and compiles that have results
//   --heap <bytes>       DOTNET_GCHeapHardLimit for each compile (default 0x100000000)
//   --oracle-heap <bytes> DOTNET_GCHeapHardLimit for .NET as the oracle (default 0xC0000000, 3 GB; 0 for none)
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync, rmSync } from 'node:fs';
import { cpus, homedir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { topReasons, readJson, writeJson, run, msbuildAll } from './lib.mjs';
import { harness, shardOf } from './harness.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const argv = process.argv.slice(2);
const command = argv[0] ?? 'all';
const opt = (name, dflt) => { const i = argv.indexOf(name); return i >= 0 && i + 1 < argv.length ? argv[i + 1] : dflt; };
const flag = (name) => argv.includes(name);

const TAG = /Tag = "([^"]+)"/.exec(readFileSync(join(root, 'tools', 'BuildCoreLib', 'Build.cs'), 'utf8'))[1];
const cache = resolve(opt('--cache', process.env.IL2NATIVE_CONFORMANCE_CACHE ?? join(homedir(), '.cache', 'il2native', 'conformance')));
const checkout = join(cache, `runtime-${TAG}`);
const vmr = join(cache, 'vmr-xunitext');
const work = join(cache, `runtime-work-${TAG}`);
const par = +opt('--par', Math.max(1, Math.floor(cpus().length / 2)));
const runs = +opt('--runs', 2);
const timeoutMs = +opt('--timeout', 300) * 1000;
const compileTimeoutMs = +opt('--compile-timeout', 900) * 1000;
const filter = opt('--filter') ? new RegExp(opt('--filter')) : null;
const modes = opt('--modes', 'shipped').split(',');
const force = flag('--force');
const heap = opt('--heap', '0x100000000');
const oracleHeap = opt('--oracle-heap', '0xC0000000');
const cli = join(root, 'src', 'Il2Native.Cli', 'bin', 'Release', 'net11.0', 'il2native.dll');
const compileCmd = opt('--compile', process.env.IL2NATIVE_COMPILE ?? `dotnet ${cli} {dll} -o {out} --framework ${join(root, 'artifacts', 'framework')} {checked}`);
const tool = join(root, 'tools', 'conformance', 'Conformance');
const toolDll = join(tool, 'bin', 'Release', 'net11.0', 'conformance.dll');

if (cache.toLowerCase().startsWith(root.toLowerCase())) { console.error(`the cache (${cache}) must be outside the repository`); process.exit(2); }

async function sh(cmd, args, o = {}) {
  const r = await run(cmd, args, { timeout: 3_600_000, ...o });
  if (r.code !== 0 && !o.ok) { console.error(`${cmd} ${args.join(' ')}\n${r.stdout.slice(-4000)}${r.stderr.slice(-4000)}`); process.exit(1); }
  return r;
}

// ---- fetch ----

async function sparse(dir, url, ref, patterns, { depth = true } = {}) {
  if (!existsSync(join(dir, '.git'))) {
    mkdirSync(dir, { recursive: true });
    await sh('git', ['clone', '-q', '--filter=blob:none', '--no-checkout', ...(depth ? ['--depth', '1', '--branch', ref] : []), url, dir]);
  }
  await sh('git', ['-C', dir, 'sparse-checkout', 'set', '--no-cone', ...patterns]);
  await sh('git', ['-C', dir, 'checkout', '-q', depth ? 'HEAD' : ref]);
}

async function fetch() {
  console.log(`dotnet/runtime ${TAG} src/tests into ${checkout}`);
  await sparse(checkout, 'https://github.com/dotnet/runtime.git', TAG, ['/src/tests/', '/eng/Versions.props', '/eng/Version.Details.xml', '/src/libraries/Common/tests/TestUtilities/System/Buffers/']);
  const details = readFileSync(join(checkout, 'eng', 'Version.Details.xml'), 'utf8');
  const sha = /Name="Microsoft\.DotNet\.XUnitExtensions"[\s\S]*?<Sha>([0-9a-f]+)<\/Sha>/.exec(details)[1];
  console.log(`arcade's Microsoft.DotNet.XUnitExtensions at dotnet/dotnet ${sha.slice(0, 12)} into ${vmr}`);
  if (!existsSync(join(vmr, '.git'))) {
    mkdirSync(vmr, { recursive: true });
    await sh('git', ['clone', '-q', '--filter=blob:none', '--no-checkout', 'https://github.com/dotnet/dotnet.git', vmr]);
  }
  await sh('git', ['-C', vmr, 'sparse-checkout', 'set', '--no-cone', '/src/arcade/src/Microsoft.DotNet.XUnitExtensions/', '/src/arcade/src/Microsoft.DotNet.XUnitExtensions.Shared/']);
  const have = await run('git', ['-C', vmr, 'rev-parse', 'HEAD']);
  if (have.stdout.trim() !== sha) {
    await sh('git', ['-C', vmr, 'fetch', '-q', '--depth', '1', '--filter=blob:none', 'origin', sha]);
    await sh('git', ['-C', vmr, 'checkout', '-q', sha]);
  }
}

// ---- extract, build, runners ----

async function buildTool() { await sh('dotnet', ['build', tool, '-c', 'Release', '-v', 'q', '-nologo']); }

async function extract() {
  await buildTool();
  const r = await sh('dotnet', [toolDll, 'runtime-extract', '--checkout', checkout, '--xunitext', join(vmr, 'src', 'arcade', 'src'), '--work', work, '--exclusions', join(root, 'tools', 'conformance', 'runtime-exclusions.txt')]);
  process.stdout.write(r.stdout);
}

const projects = () => readJson(join(work, 'projects.json'), null) ?? (console.error('run extract first'), process.exit(1));
const projPath = (c) => join(work, 'proj', c.id, c.assemblyName + (c.kind === 'il' ? '.ilproj' : '.csproj'));
const caseDll = (c) => join(work, 'proj', c.id, 'bin', 'Release', c.assemblyName + '.dll');

async function build() {
  const all = projects().filter((c) => !c.excluded);
  console.log(`building ${all.length} case projects (-m:${par}) in ${work}`);
  const errors = await msbuildAll(work, par, 'cases.proj', all.map(projPath), (p) => { const m = /\/proj\/(.*)\/[^/]+\.(?:cs|il)proj$/.exec(p.replaceAll('\\', '/')); return m?.[1]; });
  const status = {};
  for (const c of all) status[c.id] = existsSync(caseDll(c)) && !errors[c.id] ? { ok: true } : { ok: false, reason: errors[c.id] ? [...errors[c.id]].slice(0, 6).join('\n') : 'no output (see cases.log)' };
  writeJson(join(work, 'build.json'), status);
  const ok = Object.values(status).filter((s) => s.ok).length;
  console.log(`built ${ok} of ${all.length}`);
}

async function runners() {
  await buildTool();
  // twice at most: the cases of a group whose runner did not build are given runners of their own, so one case that
  // does not build with the others costs only itself
  for (let pass = 0; pass < 2; pass++) {
    const r = await sh('dotnet', [toolDll, 'runtime-runners', '--work', work, '--group-size', opt('--group-size', '24')]);
    process.stdout.write(r.stdout);
    const groups = readJson(join(work, 'groups.json'));
    // (with --shard, only that shard's runners: a CI shard building the runners its isolate step changed)
    const [si, sn] = opt('--shard', '0/1').split('/').map(Number);
    const rg = groups.filter((g) => g.kind === 'runner' && shardOf(g, sn) === si);
    console.log(`building ${rg.length} runners`);
    const errors = await msbuildAll(work, par, 'runners.proj', rg.map((g) => join(work, 'runners', g.name.slice(2), 'Runner.csproj')), (p) => { const m = /\/runners\/([^/]+)\/Runner\.csproj$/.exec(p.replaceAll('\\', '/')); return m ? (/^\d+$/.test(m[1]) ? 'r/' : 's/') + m[1] : null; }, 100,
      // (a CI shard has the built cases and TestLibrary but not the sources they build from: it uses their outputs)
      sn > 1 ? ['-p:BuildProjectReferences=false'] : []);
    const status = sn > 1 ? readJson(join(work, 'runners.json'), {}) : {};
    for (const g of rg) status[g.name] = existsSync(g.dll) && !errors[g.name] ? { ok: true } : { ok: false, reason: errors[g.name] ? [...errors[g.name]].slice(0, 6).join('\n') : 'no output (see runners.log)' };
    writeJson(join(work, 'runners.json'), status);
    const bad = rg.filter((g) => !status[g.name].ok);
    console.log(`built ${rg.length - bad.length} of ${rg.length} runners`);
    topReasons(status);
    const isolate = new Set(readJson(join(work, 'isolate.json'), []));
    const more = bad.filter((g) => g.cases.length > 1).flatMap((g) => g.cases).filter((c) => !isolate.has(c));
    if (!more.length) break;
    writeJson(join(work, 'isolate.json'), [...isolate, ...more].sort());
    console.log(`${more.length} cases of runners that did not build get runners of their own`);
  }
}

// ---- oracle, run, report, triage (tools/conformance/harness.mjs) ----

const h = harness({
  label: `dotnet/runtime ${TAG} src/tests`, work, root, par, runs, timeoutMs, compileTimeoutMs, filter, shard: opt('--shard', '0/1'),
  modes, force, heap, oracleHeap: oracleHeap === '0' ? '' : oracleHeap, compileCmd,
  // the projects that never reached a runner: excluded, no tests, not built
  preOutcomes: (mode, discovered) => {
    const built = readJson(join(work, 'build.json'), {});
    const out = [];
    for (const c of projects()) {
      if (c.helper || (filter && !filter.test(c.id))) continue;
      if (c.excluded) out.push({ id: c.id, case: c.id, status: 'excluded', detail: c.excluded });
      else if (c.mode === '') out.push({ id: c.id, case: c.id, status: 'no-tests', detail: 'no xunit test method and no Main in the sources' });
      else if (!built[c.id]?.ok) out.push({ id: c.id, case: c.id, status: 'case-build-fail', detail: built[c.id]?.reason ?? 'not built' });
      else if (!discovered.has(c.id)) out.push({ id: c.id, case: c.id, status: 'not-discovered', detail: 'the runners step has not run' });
    }
    return out;
  },
});

/** Cases of a runner group that did not compile with il2native: the case the error names (else every case of the group)
 *  goes into isolate.json, so the next runners step gives it a runner of its own and one case's failure costs only itself. */
async function isolateCompileFails() {
  const results = readJson(join(work, 'results.json'), {});
  const asm = Object.fromEntries(projects().map((c) => [c.id, c.assemblyName]));
  const isolate = new Set(readJson(join(work, 'isolate.json'), []));
  const before = isolate.size;
  for (const g of readJson(join(work, 'groups.json'), [])) {
    if (g.kind !== 'runner' || g.cases.length < 2) continue;
    const r = g.tests.flatMap((t) => modes.map((m) => results[`${t}|${m}`])).find((x) => x?.status === 'compile-fail' && x.group === g.name);
    if (!r) continue;
    const named = new Set([...String(r.detail).matchAll(/\[([^\]\s]+)\]/g)].map((m) => m[1].toLowerCase()));
    const guilty = g.cases.filter((c) => named.has(String(asm[c]).toLowerCase()));
    for (const c of guilty.length ? guilty : g.cases) isolate.add(c);
    // (the group's results go: what is left of it, and its cases alone, run again)
    for (const t of g.tests) for (const m of modes) delete results[`${t}|${m}`];
  }
  writeJson(join(work, 'results.json'), results);
  writeJson(join(work, 'isolate.json'), [...isolate].sort());
  console.log(`${isolate.size - before} cases of groups that did not compile get runners of their own (isolate.json: ${isolate.size})`);
}

const steps = { isolate: isolateCompileFails, fetch, extract, build, runners, oracle: h.oracle, run: h.run, report: async () => h.report(+opt('--show', 0)), recompare: async () => h.recompare(), merge: async () => h.merge(argv.slice(1).filter((a) => a.endsWith('.json'))), triage: async () => h.triage(+opt('--top', 40)) };
if (command === 'all') { for (const s of ['fetch', 'extract', 'build', 'runners', 'oracle', 'run', 'report', 'triage']) await steps[s](); }
else if (steps[command]) await steps[command]();
else { console.error(`unknown command ${command}`); process.exit(2); }
