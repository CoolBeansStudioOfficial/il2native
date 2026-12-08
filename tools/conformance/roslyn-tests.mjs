// Roslyn's executing tests (MIT) run against il2native, with .NET as the oracle (SPEC 16): every Roslyn compiler test
// that compiles a program and checks what it prints or returns (CompileAndVerify with an expected output or return
// code), C# and Visual Basic.
//
// Roslyn is pinned at the commit the .NET SDK 11.0.100 ships (dotnet/dotnet's v11.0.100 src/source-manifest.json), in a
// cache outside the repository. The `corpus` step instruments its test utilities (tools/conformance/roslyn/
// ConformanceDump.cs and one call in CompilationVerifier.EmitAndVerify), builds its compiler test projects and runs them
// with IL2NATIVE_ROSLYN_DUMP set: each program a test runs is written out, with its references, arguments and expected
// output. Roslyn's restore needs the dnceng Azure DevOps feeds, so that step runs where they are reachable (the
// conformance workflow's corpus jobs, a desk); the corpus is then a directory (or the merged corpus artifacts).
// From the corpus, generated runners call the programs' entry points in groups (tools/conformance/Conformance
// roslyn-runners); the oracle, run, report and triage are the runtime tests' (tools/conformance/harness.mjs).
//
//   node tools/conformance/roslyn-tests.mjs <command> [options]
// commands:
//   fetch       clone Roslyn at the pinned commit and instrument it
//   corpus      build the test projects (--projects a,b; default every compiler test project but WinRT) and run them,
//               dumping into <cache>/roslyn-corpus/<project>
//   runners     generate and build the runners from the corpus (--corpus <dir>, default <cache>/roslyn-corpus)
//   oracle | run | report | triage    as tools/conformance/runtime-tests.mjs
// options: --cache --filter --shard --par --compile --modes --runs --timeout --compile-timeout --force --heap --oracle-heap, as there;
//   --group-size n (default 40)
import { existsSync, mkdirSync, readFileSync, writeFileSync, copyFileSync, readdirSync } from 'node:fs';
import { cpus, homedir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { topReasons, readJson, writeJson, run, msbuildAll } from './lib.mjs';
import { harness, shardOf } from './harness.mjs';

// the Roslyn of the .NET SDK 11.0.100 (dotnet/dotnet v11.0.100, 297acf930f: src/source-manifest.json's roslyn entry)
const ROSLYN = 'e0bd2197e4b99450c257606527b04d451ae92293';
const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const argv = process.argv.slice(2);
const command = argv[0] ?? 'runners';
const opt = (name, dflt) => { const i = argv.indexOf(name); return i >= 0 && i + 1 < argv.length ? argv[i + 1] : dflt; };
const flag = (name) => argv.includes(name);

const cache = resolve(opt('--cache', process.env.IL2NATIVE_CONFORMANCE_CACHE ?? join(homedir(), '.cache', 'il2native', 'conformance')));
const checkout = join(cache, `roslyn-${ROSLYN.slice(0, 12)}`);
const corpus = resolve(opt('--corpus', join(cache, 'roslyn-corpus')));
const work = join(cache, `roslyn-work-${ROSLYN.slice(0, 12)}`);
const par = +opt('--par', Math.max(1, Math.floor(cpus().length / 2)));
const cli = join(root, 'src', 'Il2Native.Cli', 'bin', 'Release', 'net11.0', 'il2native.dll');
const tool = join(root, 'tools', 'conformance', 'Conformance');
const toolDll = join(tool, 'bin', 'Release', 'net11.0', 'conformance.dll');
if (cache.toLowerCase().startsWith(root.toLowerCase())) { console.error(`the cache (${cache}) must be outside the repository`); process.exit(2); }

async function sh(cmd, args, o = {}) {
  const r = await run(cmd, args, { timeout: 4 * 3_600_000, maxOutput: 64 << 20, ...o });
  if (r.code !== 0 && !o.ok) { console.error(`${cmd} ${args.join(' ')}\n${r.stdout.slice(-6000)}${r.stderr.slice(-6000)}`); process.exit(1); }
  return r;
}

const testProjects = () => {
  const out = [];
  for (const lang of ['CSharp', 'VisualBasic']) {
    const dir = join(checkout, 'src', 'Compilers', lang, 'Test');
    for (const d of readdirSync(dir).sort()) {
      if (d === 'WinRT') continue;   // (Windows Runtime metadata: tests of a Windows-only platform)
      const p = readdirSync(join(dir, d)).find((f) => f.endsWith('.csproj') || f.endsWith('.vbproj'));
      if (p) out.push({ name: `${lang}.${d}`, path: join(dir, d, p) });
    }
  }
  return out;
};

async function fetch() {
  if (!existsSync(join(checkout, '.git'))) {
    mkdirSync(checkout, { recursive: true });
    await sh('git', ['-C', checkout, 'init', '-q']);
    await sh('git', ['-C', checkout, 'remote', 'add', 'origin', 'https://github.com/dotnet/roslyn.git']);
  }
  const head = await run('git', ['-C', checkout, 'rev-parse', 'HEAD']);
  if (head.stdout.trim() !== ROSLYN) {
    await sh('git', ['-C', checkout, 'fetch', '-q', '--depth', '1', 'origin', ROSLYN]);
    await sh('git', ['-C', checkout, 'checkout', '-q', '-f', 'FETCH_HEAD']);
  }
  // the instrumentation: the dump class beside CompilationVerifier, and its two calls around the program's run
  copyFileSync(join(root, 'tools', 'conformance', 'roslyn', 'ConformanceDump.cs'), join(checkout, 'src', 'Compilers', 'Test', 'Core', 'ConformanceDump.cs'));
  const verifier = join(checkout, 'src', 'Compilers', 'Test', 'Core', 'CompilationVerifier.cs');
  let src = readFileSync(verifier, 'utf8');
  const call = 'var (exitCode, output, errorOutput) = testEnvironment.Execute(args ?? []);';
  if (!src.includes('ConformanceDump.Write')) {
    if (!src.includes(call)) { console.error(`CompilationVerifier.cs has no "${call}": the instrumentation needs updating for this Roslyn`); process.exit(1); }
    src = src.replace(call, `var conformanceDump = ConformanceDump.Write(emitData.EmittedModule, emitData.Modules, expectedOutput, trimOutput, expectedReturnCode, args);\n                ${call}\n                ConformanceDump.Observed(conformanceDump, exitCode, output, errorOutput);`);
    writeFileSync(verifier, src);
  }
  console.log(`roslyn ${ROSLYN.slice(0, 12)} in ${checkout}, instrumented`);
}

async function corpusStep() {
  const want = opt('--projects') ? opt('--projects').split(',') : null;
  const projs = testProjects().filter((p) => !want || want.includes(p.name));
  const script = process.platform === 'win32' ? join(checkout, 'build.cmd') : join(checkout, 'build.sh');
  console.log(`restoring Roslyn with its own build, then building ${projs.map((p) => p.name).join(', ')}`);
  // (Roslyn's restore installs the SDK and runtimes its global.json names into .dotnet, from the dnceng feeds)
  await sh(script, ['--restore', '--configuration', 'Release'], { cwd: checkout });
  const dotnet = existsSync(join(checkout, '.dotnet')) ? join(checkout, '.dotnet', process.platform === 'win32' ? 'dotnet.exe' : 'dotnet') : 'dotnet';
  const tfm = /<NetRoslyn>([^<]+)<\/NetRoslyn>/.exec(readFileSync(join(checkout, 'eng', 'targets', 'TargetFrameworks.props'), 'utf8'))[1];
  for (const p of projs) await sh(dotnet, ['build', p.path, '-c', 'Release', '-f', tfm, '-v', 'q', '-nologo'], { cwd: checkout, env: { DOTNET_ROOT: dirname(dotnet) } });
  for (const p of projs) {
    const dump = join(corpus, p.name);
    mkdirSync(dump, { recursive: true });
    console.log(`running ${p.name} (${tfm}) with the dump into ${dump}`);
    const r = await run(dotnet, ['test', p.path, '-c', 'Release', '-f', tfm, '--no-build', '--blame-hang-timeout', '15m', '--', 'RunConfiguration.TestSessionTimeout=7200000'], { cwd: checkout, env: { IL2NATIVE_ROSLYN_DUMP: dump, DOTNET_ROOT: dirname(dotnet) }, timeout: 4 * 3_600_000, maxOutput: 32 << 20 });
    writeFileSync(join(dump, 'test-run.log'), r.stdout.slice(-200_000) + '\n' + r.stderr.slice(-50_000));
    const n = readdirSync(dump).filter((d) => existsSync(join(dump, d, 'case.json'))).length;
    console.log(`  ${p.name}: ${n} programs dumped (test run exit ${r.code}${r.timedOut ? ', timed out' : ''}; summary: ${(/(Passed!|Failed!)[^\n]*/.exec(r.stdout) ?? [''])[0]})`);
  }
}

async function runners() {
  await sh('dotnet', ['build', tool, '-c', 'Release', '-v', 'q', '-nologo']);
  const r = await sh('dotnet', [toolDll, 'roslyn-runners', '--corpus', corpus, '--work', work, '--group-size', opt('--group-size', '40')]);
  process.stdout.write(r.stdout);
  // the shared settings: none of the runtime tests' (the runners are plain console projects)
  writeFileSync(join(work, 'Directory.Build.props'), '<Project />\n');
  writeFileSync(join(work, 'Directory.Build.targets'), '<Project />\n');
  writeFileSync(join(work, 'Directory.Packages.props'), '<Project />\n');
  // (with --shard, only that shard's runners: a CI shard building the runners its isolate step changed)
  const [si, sn] = opt('--shard', '0/1').split('/').map(Number);
  const groups = readJson(join(work, 'groups.json')).filter((g) => shardOf(g, sn) === si);
  console.log(`building ${groups.length} runners`);
  const errors = await msbuildAll(work, par, 'runners.proj', groups.map((g) => join(dirname(dirname(dirname(g.dll))), 'Runner.csproj')), (p) => { const m = /\/runners\/([^/]+)\/(Runner\.csproj|Shims\.ilproj)$/.exec(p.replaceAll('\\', '/')); return m ? (/^\d+$/.test(m[1]) ? 'r/' : 's/') + m[1] : null; }, 100);
  // (once more for the runners that did not build: parallel restores of the IL SDK's ilasm package race, and lose)
  const failed = groups.filter((g) => !existsSync(g.dll) || errors[g.name]);
  if (failed.length) {
    console.log(`building ${failed.length} runners again`);
    const again = await msbuildAll(work, par, 'runners-again.proj', failed.map((g) => join(dirname(dirname(dirname(g.dll))), 'Runner.csproj')), (p) => { const m = /\/runners\/([^/]+)\/(Runner\.csproj|Shims\.ilproj)$/.exec(p.replaceAll('\\', '/')); return m ? (/^\d+$/.test(m[1]) ? 'r/' : 's/') + m[1] : null; }, 100);
    for (const g of failed) errors[g.name] = again[g.name];
  }
  const status = sn > 1 ? readJson(join(work, 'runners.json'), {}) : {};
  for (const g of groups) status[g.name] = existsSync(g.dll) && !errors[g.name] ? { ok: true } : { ok: false, reason: errors[g.name] ? [...errors[g.name]].slice(0, 6).join('\n') : 'no output (see runners.log)' };
  writeJson(join(work, 'runners.json'), status);
  console.log(`built ${groups.filter((g) => status[g.name].ok).length} of ${groups.length} runners`);
  topReasons(status);
}

const h = harness({
  label: `Roslyn ${ROSLYN.slice(0, 12)} executing tests`, work, root, par, runs: +opt('--runs', 2),
  timeoutMs: +opt('--timeout', 300) * 1000, compileTimeoutMs: +opt('--compile-timeout', 900) * 1000,
  filter: opt('--filter') ? new RegExp(opt('--filter')) : null, shard: opt('--shard', '0/1'), modes: opt('--modes', 'shipped').split(','),
  oracleArch: opt('--oracle-arch', ''), dotnet: opt('--dotnet', 'dotnet'),
  force: flag('--force'), heap: opt('--heap', '0x100000000'), oracleHeap: opt('--oracle-heap', '0xC0000000').replace(/^0$/, ''),
  compileCmd: opt('--compile', process.env.IL2NATIVE_COMPILE ?? `dotnet ${cli} {dll} -o {out} --framework ${join(root, 'artifacts', 'framework')} {checked}`),
});

/** Each Roslyn case's main assembly name (what il2native's errors name), from the corpus. */
function caseAssemblies() {
  const out = {};
  for (const g of readJson(join(work, 'groups.json'), [])) for (const c of g.cases) {
    const j = readJson(join(corpus, c, 'case.json'), null);
    const main = j?.files?.find((f) => f.main)?.file ?? '';
    out[c] = main.split('/').pop().replace(/\.(dll|exe)$/i, '');
  }
  return out;
}

const steps = { isolate: async () => h.isolate(caseAssemblies()), fetch, corpus: corpusStep, runners, oracle: h.oracle, run: h.run, report: async () => h.report(+opt('--show', 0)), recompare: async () => h.recompare(), merge: async () => h.merge(argv.slice(1).filter((a) => a.endsWith('.json'))), triage: async () => h.triage(+opt('--top', 40)) };
if (steps[command]) await steps[command]();
else { console.error(`unknown command ${command}`); process.exit(2); }
