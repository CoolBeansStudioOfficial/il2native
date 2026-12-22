// Roslyn's executing tests as a conformance suite (SPEC 16): every Roslyn test that compiles a program and checks what
// it prints (CompileAndVerify with an expected output or an expected return code), C# and Visual Basic, from a pinned
// dotnet/roslyn checkout, with .NET as the oracle.
//
// The cases are not parsed out of Roslyn's test sources: Roslyn's own test utilities are instrumented in the checkout
// (tools/roslyn-tests/Il2NativeCorpus.cs, called from CompilationVerifier.EmitAndVerify, the one place a test's program
// is executed), and running Roslyn's test projects writes each case to a corpus: the emitted assembly, the non-framework
// assemblies Roslyn's runner loads beside it, the expected output and what the program did in Roslyn's own run. The
// corpus is made once per pinned commit (and recorder version) and kept outside the repository; `pack` turns it into
// one archive, the CI cache. `run` compiles each case with il2native, runs the module under host/run.mjs and compares
// with the expectation; `oracle` runs each case under .NET (win-x86 by default: the target's pointers are 32-bit) to
// confirm the expectation holds on .NET 11 there.
//
//   node tools/roslyn-tests.mjs <command> [filter] [options]
// commands:
//   fetch      clone the pinned commit into the cache
//   patch      add the corpus recorder to the checkout's test utilities
//   build      build the executing test projects (Release, net10.0)
//   extract    fetch, patch, build, then run the test projects with the recorder on: the corpus (index.json)
//   pack       the corpus as one archive (--archive <file>; default <cache>/roslyn-corpus-<key>.tar.gz)
//   unpack     an archive back into the corpus directory (--archive <file>)
//   oracle     run each case under .NET (--rid, default win-x86) and record its output
//   run        compile each case with il2native and run it; compare (results.json, summary.json)
//   report     the totals and the failures of the last run, clustered by symptom
//   list       the cases (id, language) that match
// filter: a regular expression on the case id (<test assembly>:<class>.<method>#<n>); also --filter
// options:
//   --cache <dir>        default %LOCALAPPDATA%/il2native/roslyn (or $IL2NATIVE_ROSLYN_CACHE)
//   --corpus <dir>       the corpus directory (default <cache>/corpus-<key>)
//   --results <dir>      where run and oracle write (default <cache>/results-<key>)
//   --projects <list>    test projects to extract from (names as below, comma-separated; default all)
//   --par <n>            compiles at once (default 4; $IL2NATIVE_ROSLYN_PAR)
//   --heap-gb <n>        DOTNET_GCHeapHardLimit of each compile in GB (default 3)
//   --timeout <s>        per module run and per .NET run (default 60)
//   --compile-timeout <s> per compile (default 300)
//   --shard <i>/<n>      only every n-th case from the i-th (a CI shard)
//   --lang <C#|VB>       only one language
//   --limit <n>          only the first n cases (after filter and shard)
//   --sample <n>         n cases spread evenly over the corpus (after filter and shard)
//   --force              redo cases that already have a result for this compiler build
//   --keep               keep the modules (default: deleted after the run)
//   --compiler <dll>     il2native (default src/Il2Native.Cli/bin/Release/net11.0/il2native.dll)
//   --framework <dir>    default artifacts/framework
//   --rid <rid>          the oracle's runtime (default win-x86; linux-x64 on Linux runs the machine's dotnet)
//   --test-par <n>       test projects run at once during extract (default 2)
import { spawn, execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync, readdirSync, cpSync, rmSync, statSync, copyFileSync } from 'node:fs';
import { cpus, homedir } from 'node:os';
import { dirname, join, resolve, basename } from 'node:path';
import { fileURLToPath } from 'node:url';

// the pinned dotnet/roslyn commit (main, 2026-12-07)
const PINNED = '2687c721b0e8399da52ace4c84aff8efedcbd82d';
const REPO = 'https://github.com/dotnet/roslyn';
// Roslyn's test projects that execute programs (net10.0). Left out: CSharp WinRT (net472 only: the desktop
// framework's Windows Runtime, which .NET cannot run).
const PROJECTS = {
  'cs-emit': 'src/Compilers/CSharp/Test/Emit/Microsoft.CodeAnalysis.CSharp.Emit.UnitTests.csproj',
  'cs-emit2': 'src/Compilers/CSharp/Test/Emit2/Microsoft.CodeAnalysis.CSharp.Emit2.UnitTests.csproj',
  'cs-emit3': 'src/Compilers/CSharp/Test/Emit3/Microsoft.CodeAnalysis.CSharp.Emit3.UnitTests.csproj',
  'cs-semantic': 'src/Compilers/CSharp/Test/Semantic/Microsoft.CodeAnalysis.CSharp.Semantic.UnitTests.csproj',
  'cs-symbol': 'src/Compilers/CSharp/Test/Symbol/Microsoft.CodeAnalysis.CSharp.Symbol.UnitTests.csproj',
  'cs-ioperation': 'src/Compilers/CSharp/Test/IOperation/Microsoft.CodeAnalysis.CSharp.IOperation.UnitTests.csproj',
  'cs-csharp15': 'src/Compilers/CSharp/Test/CSharp15/Microsoft.CodeAnalysis.CSharp.CSharp15.UnitTests.csproj',
  'cs-csharp16': 'src/Compilers/CSharp/Test/CSharp16/Microsoft.CodeAnalysis.CSharp.CSharp16.UnitTests.csproj',
  'cs-syntax': 'src/Compilers/CSharp/Test/Syntax/Microsoft.CodeAnalysis.CSharp.Syntax.UnitTests.csproj',
  'cs-commandline': 'src/Compilers/CSharp/Test/CommandLine/Microsoft.CodeAnalysis.CSharp.CommandLine.UnitTests.csproj',
  'cs-endtoend': 'src/Compilers/CSharp/Test/EndToEnd/Microsoft.CodeAnalysis.CSharp.EndToEnd.UnitTests.csproj',
  'vb-emit': 'src/Compilers/VisualBasic/Test/Emit/Microsoft.CodeAnalysis.VisualBasic.Emit.UnitTests.vbproj',
  'vb-semantic': 'src/Compilers/VisualBasic/Test/Semantic/Microsoft.CodeAnalysis.VisualBasic.Semantic.UnitTests.vbproj',
  'vb-symbol': 'src/Compilers/VisualBasic/Test/Symbol/Microsoft.CodeAnalysis.VisualBasic.Symbol.UnitTests.vbproj',
  'vb-ioperation': 'src/Compilers/VisualBasic/Test/IOperation/Roslyn.Compilers.VisualBasic.IOperation.UnitTests.vbproj',
  'vb-syntax': 'src/Compilers/VisualBasic/Test/Syntax/Microsoft.CodeAnalysis.VisualBasic.Syntax.UnitTests.vbproj',
  'vb-commandline': 'src/Compilers/VisualBasic/Test/CommandLine/Microsoft.CodeAnalysis.VisualBasic.CommandLine.UnitTests.vbproj',
};
const TFM = 'net10.0';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const argv = process.argv.slice(2);
const command = argv[0] ?? 'help';
const valued = new Set(['--cache', '--corpus', '--results', '--projects', '--par', '--heap-gb', '--timeout', '--compile-timeout', '--shard', '--lang', '--limit', '--sample', '--compiler', '--framework', '--rid', '--test-par', '--filter', '--archive', '--show']);
const opt = (name, dflt) => { const i = argv.indexOf(name); return i >= 0 && i + 1 < argv.length ? argv[i + 1] : dflt; };
const flag = (name) => argv.includes(name);
const positional = argv.slice(1).filter((a, i, all) => !a.startsWith('--') && !valued.has(all[i - 1]));

const recorderFile = join(root, 'tools', 'roslyn-tests', 'Il2NativeCorpus.cs');
// the corpus key: the commit and the recorder (a changed recorder makes another corpus)
const recorderHash = createHash('sha256').update(readFileSync(recorderFile, 'utf8').replaceAll('\r\n', '\n')).digest('hex').slice(0, 8);
const key = `${PINNED.slice(0, 12)}-${recorderHash}`;
const cache = resolve(opt('--cache', process.env.IL2NATIVE_ROSLYN_CACHE ?? join(process.env.LOCALAPPDATA ?? join(homedir(), '.cache'), 'il2native', 'roslyn')));
const checkout = join(cache, `src-${PINNED.slice(0, 12)}`);
const corpus = resolve(opt('--corpus', join(cache, `corpus-${key}`)));
const resultsDir = resolve(opt('--results', join(cache, `results-${key}`)));
const par = +opt('--par', process.env.IL2NATIVE_ROSLYN_PAR ?? 4);
const heapGb = +opt('--heap-gb', 3);
const timeoutMs = +opt('--timeout', 60) * 1000;
const compileTimeoutMs = +opt('--compile-timeout', 300) * 1000;
const filterText = opt('--filter', positional[0]);
const filter = filterText ? new RegExp(filterText) : null;
const compiler = resolve(opt('--compiler', join(root, 'src', 'Il2Native.Cli', 'bin', 'Release', 'net11.0', 'il2native.dll')));
const framework = resolve(opt('--framework', join(root, 'artifacts', 'framework')));
const rid = opt('--rid', process.platform === 'win32' ? 'win-x86' : 'linux-x64');
const force = flag('--force');

if (resolve(cache).toLowerCase().startsWith(root.toLowerCase())) {
  console.error(`the cache (${cache}) must be outside the repository`);
  process.exit(2);
}

// ---- processes ----

function run(cmd, args, { cwd, env, timeout = timeoutMs, input, maxOutput = 4 << 20 } = {}) {
  return new Promise((done) => {
    const t0 = Date.now();
    const e = { ...process.env, ...env };
    for (const k of Object.keys(e)) if (e[k] === undefined) delete e[k];
    let p;
    try { p = spawn(cmd, args, { cwd, env: e, windowsHide: true }); } catch (err) { done({ code: -1, stdout: '', stderr: String(err), ms: 0 }); return; }
    const out = [], err = [];
    let outLen = 0, errLen = 0, timedOut = false, truncated = false;
    const timer = setTimeout(() => { timedOut = true; killTree(p.pid); }, timeout);
    p.stdout.on('data', (d) => { if (outLen < maxOutput) { out.push(d); outLen += d.length; } else if (!truncated) { truncated = true; killTree(p.pid); } });
    p.stderr.on('data', (d) => { if (errLen < maxOutput) { err.push(d); errLen += d.length; } });
    p.stdout.on('error', () => { }); p.stderr.on('error', () => { }); p.stdin.on('error', () => { });
    if (input !== undefined) p.stdin.end(input); else p.stdin.end();
    p.on('error', (x) => { clearTimeout(timer); done({ code: -1, stdout: '', stderr: String(x), ms: Date.now() - t0, timedOut }); });
    p.on('close', (code, signal) => { clearTimeout(timer); done({ code: code ?? (signal ? -2 : -1), signal, stdout: Buffer.concat(out).toString('utf8'), stderr: Buffer.concat(err).toString('utf8'), ms: Date.now() - t0, timedOut, truncated }); });
  });
}

function killTree(pid) {
  try {
    if (process.platform === 'win32') execFileSync('taskkill', ['/pid', String(pid), '/t', '/f'], { stdio: 'ignore' });
    else process.kill(pid, 'SIGKILL');
  } catch { }
}

async function pool(items, n, fn, label = '') {
  let next = 0, doneCount = 0;
  const t0 = Date.now();
  const worker = async () => {
    while (next < items.length) {
      const i = next++;
      await fn(items[i], i);
      doneCount++;
      if (doneCount % 25 === 0 || doneCount === items.length) {
        const s = (Date.now() - t0) / 1000;
        const line = `  ${label}${doneCount}/${items.length} (${s.toFixed(0)} s, ${(s / doneCount * n).toFixed(1)} s a case per worker)`;
        if (process.stdout.isTTY) process.stdout.write(`\r${line}   `); else console.log(line);
      }
    }
  };
  await Promise.all(Array.from({ length: Math.min(n, items.length) }, worker));
  if (process.stdout.isTTY) process.stdout.write('\n');
}

const readJson = (p, dflt) => existsSync(p) ? JSON.parse(readFileSync(p, 'utf8')) : dflt;
const writeJson = (p, v) => { mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, JSON.stringify(v, null, 1)); };
const git = (...a) => run('git', ['-C', checkout, '-c', 'core.longpaths=true', ...a], { timeout: 1_800_000 });

// ---- fetch, patch, build ----

async function fetchCheckout() {
  if (existsSync(join(checkout, 'global.json'))) {
    const head = await git('rev-parse', 'HEAD');
    if (head.stdout.trim() === PINNED) { console.log(`checkout: ${checkout} (${PINNED.slice(0, 12)})`); return; }
  }
  console.log(`fetching ${REPO} ${PINNED} into ${checkout}`);
  mkdirSync(checkout, { recursive: true });
  for (const a of [['init', '-q'], ['remote', 'add', 'origin', REPO], ['fetch', '-q', '--depth', '1', 'origin', PINNED], ['config', 'core.longpaths', 'true'], ['checkout', '-q', 'FETCH_HEAD']]) {
    const r = await git(...a);
    if (r.code !== 0 && !(a[0] === 'remote' && /exists/.test(r.stderr))) { console.error(`git ${a.join(' ')}: ${r.stderr}`); process.exit(1); }
  }
}

// The recorder goes into the test utilities (Microsoft.CodeAnalysis.Test.Utilities, which every compiler test project
// references), and EmitAndVerify calls it after the program ran, before the expectation is asserted.
function patch() {
  const target = join(checkout, 'src', 'Compilers', 'Test', 'Core', 'Il2NativeCorpus.cs');
  copyFileSync(recorderFile, target);
  const verifierPath = join(checkout, 'src', 'Compilers', 'Test', 'Core', 'CompilationVerifier.cs');
  let src = readFileSync(verifierPath, 'utf8');
  if (src.includes('Il2NativeCorpus.Record')) { console.log('patch: already applied'); return; }
  const before = 'var (exitCode, output, errorOutput) = testEnvironment.Execute(args ?? []);';
  if (!src.includes(before)) { console.error(`patch: ${verifierPath} no longer has "${before}": the recorder needs a new hook for this commit`); process.exit(1); }
  const modules = '_dependencies is null ? emitData.Modules : [.. emitData.Modules, .. _dependencies]';
  src = src.replace(before, `int exitCode; string output, errorOutput;
                try
                {
                    (exitCode, output, errorOutput) = testEnvironment.Execute(args ?? []);
                }
                catch (Exception il2nativeException)
                {
                    Roslyn.Test.Utilities.Il2NativeCorpus.Record(_compilation, emitData.EmittedModule, ${modules}, expectedOutput, trimOutput, expectedReturnCode, args, null, null, null, il2nativeException);
                    throw;
                }
                Roslyn.Test.Utilities.Il2NativeCorpus.Record(_compilation, emitData.EmittedModule, ${modules}, expectedOutput, trimOutput, expectedReturnCode, args, exitCode, output, errorOutput, null);`);
  writeFileSync(verifierPath, src);
  console.log(`patch: recorder ${recorderHash} added to ${verifierPath}`);
}

function selectedProjects() {
  const names = opt('--projects') ? opt('--projects').split(',') : Object.keys(PROJECTS);
  for (const n of names) if (!PROJECTS[n]) { console.error(`unknown project ${n} (${Object.keys(PROJECTS).join(', ')})`); process.exit(2); }
  return names;
}

const testDll = (name) => {
  const proj = PROJECTS[name];
  const asm = basename(proj).replace(/\.(cs|vb)proj$/, '');
  return join(checkout, 'artifacts', 'bin', asm, 'Release', TFM, `${asm}.dll`);
};

async function build() {
  for (const name of selectedProjects()) {
    const t0 = Date.now();
    console.log(`build ${name}`);
    const r = await run('dotnet', ['build', join(checkout, PROJECTS[name]), '-c', 'Release', '-f', TFM, '-m:4', '-v:q', '-nologo', '-clp:ErrorsOnly', '-p:RunAnalyzers=false', '-p:EnableNETAnalyzers=false', '-p:TreatWarningsAsErrors=false', '-nodeReuse:false'], { cwd: checkout, timeout: 7_200_000, maxOutput: 64 << 20 });
    if (r.code !== 0 || !existsSync(testDll(name))) { console.error((r.stdout + r.stderr).slice(-8000)); console.error(`build ${name} failed`); process.exit(1); }
    console.log(`  ${((Date.now() - t0) / 1000).toFixed(0)} s`);
  }
}

// Each test project runs under dotnet test (xunit's VSTest adapter) with the recorder on. A test host that crashes
// loses the rest of its project's tests: the log says so.
async function runTests() {
  mkdirSync(join(corpus, 'cases'), { recursive: true });
  mkdirSync(join(corpus, 'logs'), { recursive: true });
  const names = selectedProjects();
  await pool(names, +opt('--test-par', 2), async (name) => {
    const t0 = Date.now();
    const r = await run('dotnet', ['test', testDll(name), '--logger', 'console;verbosity=minimal', '--', 'xUnit.MaxParallelThreads=8', 'xUnit.DiagnosticMessages=false'], {
      cwd: dirname(testDll(name)), timeout: 4 * 3600_000, maxOutput: 256 << 20,
      env: { IL2NATIVE_ROSLYN_CORPUS: corpus, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_GCHeapHardLimit: undefined, DOTNET_DbgJITDebugLaunchSetting: '1' },
    });
    writeFileSync(join(corpus, 'logs', `${name}.log`), r.stdout + '\n' + r.stderr);
    const summary = (r.stdout.match(/(Passed!|Failed!).*$/m) ?? [`exit ${r.code}`])[0];
    console.log(`tests ${name}: ${summary} (${((Date.now() - t0) / 1000).toFixed(0)} s)`);
  }, 'projects ');
}

function index() {
  const dir = join(corpus, 'cases');
  const cases = [];
  for (const h of readdirSync(dir)) {
    const f = join(dir, h, 'case.json');
    if (!existsSync(f)) continue;
    const c = JSON.parse(readFileSync(f, 'utf8'));
    cases.push({ id: c.id, dir: h, language: c.language, main: c.main, roslynPassed: c.roslyn.passed });
  }
  cases.sort((a, b) => a.id < b.id ? -1 : a.id > b.id ? 1 : 0);
  const meta = { commit: PINNED, recorder: recorderHash, date: new Date().toISOString(), cases: cases.length, languages: count(cases, (c) => c.language), roslynFailed: cases.filter((c) => !c.roslynPassed).length };
  writeJson(join(corpus, 'index.json'), { ...meta, list: cases });
  console.log(`corpus ${corpus}: ${cases.length} cases (${Object.entries(meta.languages).map(([k, v]) => `${k} ${v}`).join(', ')}), ${meta.roslynFailed} whose expectation did not hold in Roslyn's own run`);
}

function count(xs, f) { const m = {}; for (const x of xs) { const k = f(x); m[k] = (m[k] ?? 0) + 1; } return m; }

// ---- pack, unpack (the CI cache) ----

const archive = resolve(opt('--archive', join(cache, `roslyn-corpus-${key}.tar.gz`)));
async function pack() {
  if (!existsSync(join(corpus, 'index.json'))) { console.error('no corpus: extract first'); process.exit(1); }
  // (relative paths and a forward-slash archive name: Windows' bsdtar and GNU tar both read it)
  const r = await run('tar', ['-czf', archive.replaceAll('\\', '/'), '-C', dirname(corpus).replaceAll('\\', '/'), basename(corpus)], { timeout: 3600_000 });
  if (r.code !== 0) { console.error(r.stderr); process.exit(1); }
  console.log(`packed ${archive} (${(statSync(archive).size / 1048576).toFixed(1)} MB)`);
}
async function unpack() {
  mkdirSync(dirname(corpus), { recursive: true });
  const r = await run('tar', ['-xzf', archive.replaceAll('\\', '/'), '-C', dirname(corpus).replaceAll('\\', '/')], { timeout: 3600_000 });
  if (r.code !== 0) { console.error(r.stderr); process.exit(1); }
  console.log(`unpacked into ${corpus}`);
}

// ---- cases ----

function loadCases() {
  const idx = readJson(join(corpus, 'index.json'), null);
  if (!idx) { console.error(`no corpus at ${corpus}: run extract (or unpack a packed corpus)`); process.exit(1); }
  if (idx.commit !== PINNED) { console.error(`the corpus is for ${idx.commit}, the script pins ${PINNED}`); process.exit(1); }
  const [si, sn] = opt('--shard', '0/1').split('/').map(Number);
  const lang = opt('--lang');
  let cases = idx.list.filter((c, i) => i % sn === si && (!filter || filter.test(c.id)) && (!lang || c.language === (lang === 'VB' ? 'Visual Basic' : lang)));
  if (opt('--sample')) { const n = +opt('--sample'); const step = cases.length / n; cases = step <= 1 ? cases : Array.from({ length: n }, (_, k) => cases[Math.floor(k * step)]); }
  if (opt('--limit')) cases = cases.slice(0, +opt('--limit'));
  return cases;
}
const caseDir = (c) => join(corpus, 'cases', c.dir);
const caseJson = (c) => JSON.parse(readFileSync(join(caseDir(c), 'case.json'), 'utf8'));

// The exclusion list (SPEC 16: only a case .NET itself cannot run on the target's platform, each with its reason):
// tools/roslyn-tests/exclusions.json, { "<id regex>": "<reason>" }.
const exclusions = Object.entries(readJson(join(root, 'tools', 'roslyn-tests', 'exclusions.json'), {})).filter(([k]) => !k.startsWith('//')).map(([k, v]) => [new RegExp(k), v]);
const excluded = (id) => exclusions.find(([re]) => re.test(id))?.[1];

// What a run observed, compared as Roslyn compares (CompilationVerifier.EmitAndVerify): the standard output equals the
// expected output (both trimmed when the test says so), nothing on the standard error, and the exit code equals the
// expected one when the test gives one. Line endings compare as LF (the expectations come from source files; .NET on
// Windows writes CRLF; the target writes LF). When the test gives no return code the program must end as it did in
// Roslyn's own run: Main's return value there, and no unhandled exception.
const lf = (t) => (t ?? '').replaceAll('\r\n', '\n');
function judge(c, r) {
  const out = c.trimOutput ? lf(r.stdout).trim() : lf(r.stdout);
  const exp = c.trimOutput ? lf(c.expectedOutput ?? '').trim() : lf(c.expectedOutput ?? '');
  const problems = [];
  if (r.timedOut) problems.push('timeout');
  if (c.expectedOutput != null && out !== exp) problems.push('output');
  if (c.expectedOutput != null && r.stderr.trim() !== '') problems.push('stderr');
  const wantExit = c.expectedReturnCode ?? c.roslyn.exitCode ?? 0;
  if (r.code !== wantExit) problems.push('exit');
  return problems;
}

// ---- oracle: .NET ----

const hostProj = join(root, 'tools', 'roslyn-tests', 'Host');
const systemDotnet = !rid.startsWith('win-') || process.platform !== 'win32';
const dotnetRoot = join(cache, `dotnet-${rid}`);
const hostExe = join(hostProj, 'bin', 'Release', 'net11.0', rid, process.platform === 'win32' ? 'host.exe' : 'host');
const oracleEnv = () => ({
  DOTNET_GCHeapHardLimit: undefined, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_DbgJITDebugLaunchSetting: '1',
  ...(systemDotnet ? {} : { [`DOTNET_ROOT_${rid.split('-')[1].toUpperCase()}`]: dotnetRoot, ...(rid === 'win-x86' ? { 'DOTNET_ROOT(x86)': dotnetRoot } : {}) }),
});

async function setupOracle() {
  if (!systemDotnet && !existsSync(join(dotnetRoot, 'host', 'fxr'))) await assembleRuntime();
  const b = await run('dotnet', ['build', hostProj, '-c', 'Release', '-r', rid, '--self-contained', 'false', '-v', 'q', '-nologo'], { timeout: 600_000 });
  if (b.code !== 0 || !existsSync(hostExe)) { console.error(b.stdout + b.stderr); process.exit(1); }
}

// A .NET root for the oracle's runtime identifier from the runtime pack NuGet restores (no machine-wide install).
async function assembleRuntime() {
  const probe = join(cache, `runtime-probe-${rid}`);
  mkdirSync(probe, { recursive: true });
  writeFileSync(join(probe, 'probe.csproj'), `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><RuntimeIdentifier>${rid}</RuntimeIdentifier><SelfContained>true</SelfContained></PropertyGroup></Project>\n`);
  writeFileSync(join(probe, 'Probe.cs'), 'System.Console.WriteLine(System.Environment.Version);\n');
  const r = await run('dotnet', ['restore', probe, '-nologo'], { timeout: 600_000 });
  if (r.code !== 0) { console.error(r.stdout + r.stderr); process.exit(1); }
  const assets = readJson(join(probe, 'obj', 'project.assets.json'));
  const folder = Object.keys(assets.packageFolders)[0];
  const name = `microsoft.netcore.app.runtime.${rid}`;
  const dep = Object.values(assets.project.frameworks)[0].downloadDependencies.find((d) => d.name.toLowerCase() === name);
  const version = /\[([^,\]]+)/.exec(dep.version)[1].trim();
  const pack = join(folder, name, version, 'runtimes', rid);
  const fx = readdirSync(join(pack, 'lib'))[0];
  const shared = join(dotnetRoot, 'shared', 'Microsoft.NETCore.App', version);
  mkdirSync(shared, { recursive: true });
  for (const sub of [join(pack, 'lib', fx), join(pack, 'native')])
    for (const f of readdirSync(sub)) cpSync(join(sub, f), join(shared, f), { recursive: true });
  mkdirSync(join(dotnetRoot, 'host', 'fxr', version), { recursive: true });
  cpSync(join(shared, 'hostfxr.dll'), join(dotnetRoot, 'host', 'fxr', version, 'hostfxr.dll'));
  console.log(`oracle runtime: ${dotnetRoot} (${version})`);
}

async function oracle(cases) {
  await setupOracle();
  const file = join(resultsDir, `oracle-${rid}.json`);
  const results = readJson(file, {});
  const todo = cases.filter((c) => force || !results[c.id]);
  console.log(`oracle: ${todo.length} cases under .NET ${rid} (${Math.max(par, 8)} at once)`);
  const t0 = Date.now();
  let n = 0;
  await pool(todo, Math.max(par, 8), async (c) => {
    const j = caseJson(c);
    const r = await run(hostExe, [join(caseDir(c), j.main), ...(j.args ?? [])], { cwd: caseDir(c), env: oracleEnv() });
    const problems = judge(j, r);
    results[c.id] = { ok: problems.length === 0, problems, exit: r.code, ms: r.ms, ...(problems.length ? { stdout: lf(r.stdout).slice(0, 4000), stderr: r.stderr.slice(0, 2000) } : {}) };
    if (++n % 200 === 0) writeJson(file, results);
  }, 'oracle ');
  writeJson(file, results);
  const ok = todo.filter((c) => results[c.id].ok).length;
  console.log(`oracle: ${ok} of ${todo.length} as expected under .NET ${rid}; ${todo.length - ok} not (${file}) (${((Date.now() - t0) / 1000).toFixed(0)} s)`);
}

// ---- run: il2native ----

function compilerStamp() {
  // (a result is kept across runs while the compiler and the framework are the same build)
  const h = createHash('sha256');
  for (const f of [compiler, join(dirname(compiler), 'Il2Native.dll'), join(framework, 'System.Private.CoreLib.dll')])
    if (existsSync(f)) { const s = statSync(f); h.update(`${f}|${s.size}|${s.mtimeMs}`); }
  return h.digest('hex').slice(0, 12);
}

async function runIl2native(cases) {
  if (!existsSync(compiler)) { console.error(`no compiler at ${compiler}: dotnet build il2native.sln -c Release`); process.exit(1); }
  if (!existsSync(join(framework, 'System.Private.CoreLib.dll'))) { console.error(`no framework at ${framework}: node tools/build-corelib.mjs`); process.exit(1); }
  const file = join(resultsDir, 'results.json');
  const results = readJson(file, {});
  const stamp = compilerStamp();
  const oracleResults = readJson(join(resultsDir, `oracle-${rid}.json`), {});
  const todo = cases.filter((c) => force || results[c.id]?.stamp !== stamp);
  const work = join(resultsDir, 'modules');
  console.log(`run: ${todo.length} cases (${cases.length - todo.length} already have a result for this build), ${par} compiles at once, heap ${heapGb} GB each`);
  const t0 = Date.now();
  let n = 0;
  await pool(todo, par, async (c) => {
    const reason = excluded(c.id);
    if (reason) { results[c.id] = { status: 'excluded', reason, stamp }; return; }
    const j = caseJson(c);
    const out = join(work, `${c.dir}.wasm`);
    mkdirSync(work, { recursive: true });
    const compile = await run('dotnet', [compiler, join(caseDir(c), j.main), '-o', out, '--framework', framework], {
      cwd: root, timeout: compileTimeoutMs, maxOutput: 1 << 20,
      env: { DOTNET_GCHeapHardLimit: '0x' + Math.round(heapGb * 1024 * 1024 * 1024).toString(16), DOTNET_gcServer: '0', DOTNET_CLI_TELEMETRY_OPTOUT: '1' },
    });
    const base = { stamp, language: c.language, compileMs: compile.ms };
    if (compile.code !== 0 || !existsSync(out)) {
      results[c.id] = { ...base, status: compile.timedOut ? 'compile-timeout' : 'compile-fail', exit: compile.code, detail: (compile.stdout + compile.stderr).slice(-3000) };
    } else {
      const r = await run('node', [join(root, 'host', 'run.mjs'), out, ...(j.args?.length ? ['--', ...j.args] : [])], { cwd: caseDir(c) });
      const problems = judge(j, r);
      const o = oracleResults[c.id];
      // (the oracle's own answer, where it is not the expectation: the expectation's dependence on the platform, x64 vs x86)
      const matchesOracle = problems.length > 0 && o && !o.ok && o.stdout !== undefined && lf(r.stdout) === o.stdout && r.code === o.exit;
      results[c.id] = {
        ...base, runMs: r.ms,
        status: problems.length === 0 ? 'pass' : matchesOracle ? 'pass-oracle' : r.timedOut ? 'timeout' : 'fail',
        ...(problems.length && !matchesOracle ? { problems, exit: r.code, stdout: lf(r.stdout).slice(0, 4000), stderr: r.stderr.slice(-3000) } : {}),
      };
      if (!flag('--keep')) for (const f of [out, out + '.map']) rmSync(f, { force: true });
    }
    if (++n % 50 === 0) writeJson(file, results);
  }, 'run ');
  writeJson(file, results);
  console.log(`run: ${todo.length} cases in ${((Date.now() - t0) / 1000).toFixed(0)} s`);
}

// ---- report ----

// The root symptom of a failure, for clustering: a compile's first error line, a trap's message, an unhandled
// exception's type, or the kind of output mismatch.
function symptom(r, j) {
  const norm = (s) => s.replace(/\b0x[0-9a-fA-F]+\b/g, '0x?').replace(/\d+/g, 'N').replace(/'[^']*'/g, "'?'").replace(/"[^"]*"/g, '"?"').replace(/`N/g, '').slice(0, 160);
  if (r.status === 'compile-timeout') return 'compile: timeout';
  if (r.status === 'compile-fail') {
    const lines = (r.detail ?? '').split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
    const err = lines.find((l) => /il2native: error:|error [A-Z]+\d*:|Unhandled exception|Exception:/.test(l)) ?? lines[0] ?? `exit ${r.exit}`;
    return 'compile: ' + norm(err.replace(/^.*?il2native: error: /, ''));
  }
  if (r.status === 'timeout') return 'run: timeout';
  const err = r.stderr ?? '';
  const trap = /RuntimeError: ([^\n]*)/.exec(err);
  if (trap) return 'run: trap: ' + norm(trap[1]);
  const unhandled = /Unhandled exception\.\s*([\w.`]+)/.exec(err);
  if (unhandled) return 'run: unhandled ' + unhandled[1];
  const jsErr = /^(\w*Error): ([^\n]*)/m.exec(err);
  if (jsErr) return `run: host ${jsErr[1]}: ${norm(jsErr[2])}`;
  const p = r.problems ?? [];
  if (p.includes('output')) {
    const exp = lf(j.expectedOutput ?? ''), out = r.stdout ?? '';
    if (out === '') return 'run: output: nothing printed';
    if (exp.startsWith(out)) return 'run: output: stops early';
    if (out.startsWith(exp)) return 'run: output: extra output';
    const el = exp.split('\n'), ol = out.split('\n');
    let i = 0; while (i < el.length && i < ol.length && el[i] === ol[i]) i++;
    const a = el[i] ?? '', b = ol[i] ?? '';
    if (/^-?[\d.,E+-]+$/i.test(a.trim()) && /^-?[\d.,E+-]+$/i.test(b.trim())) return 'run: output: a number differs';
    if (a.toLowerCase() === b.toLowerCase()) return 'run: output: case differs';
    if (a.replace(/\s/g, '') === b.replace(/\s/g, '')) return 'run: output: whitespace differs';
    return 'run: output: differs';
  }
  if (p.includes('stderr')) return 'run: stderr: ' + norm(err.split(/\r?\n/).find((l) => l.trim()) ?? '');
  if (p.includes('exit')) return `run: exit code ${r.exit}`;
  return 'run: ' + p.join(',');
}

function report(cases) {
  const results = readJson(join(resultsDir, 'results.json'), {});
  const oracleResults = readJson(join(resultsDir, `oracle-${rid}.json`), {});
  const t = { cases: cases.length, ran: 0, pass: 0, passOracle: 0, fail: 0, compileFail: 0, compileTimeout: 0, timeout: 0, excluded: 0, notRun: 0, byLanguage: {}, oracle: { ran: 0, ok: 0 }, compileMs: 0, runMs: 0 };
  const clusters = new Map();
  for (const c of cases) {
    const r = results[c.id];
    const o = oracleResults[c.id];
    if (o) { t.oracle.ran++; if (o.ok) t.oracle.ok++; }
    if (!r) { t.notRun++; continue; }
    const L = (t.byLanguage[c.language] ??= { ran: 0, pass: 0 });
    if (r.status === 'excluded') { t.excluded++; continue; }
    t.ran++; L.ran++;
    t.compileMs += r.compileMs ?? 0; t.runMs += r.runMs ?? 0;
    if (r.status === 'pass' || r.status === 'pass-oracle') { L.pass++; if (r.status === 'pass') t.pass++; else t.passOracle++; continue; }
    if (r.status === 'compile-fail') t.compileFail++; else if (r.status === 'compile-timeout') t.compileTimeout++; else if (r.status === 'timeout') t.timeout++; else t.fail++;
    const s = symptom(r, caseJson(c));
    const k = clusters.get(s) ?? { symptom: s, count: 0, cs: 0, vb: 0, examples: [], dotnetFails: 0 };
    k.count++; if (c.language === 'C#') k.cs++; else k.vb++;
    if (o && !o.ok) k.dotnetFails++;
    if (k.examples.length < 3) k.examples.push(c.id);
    clusters.set(s, k);
  }
  const list = [...clusters.values()].sort((a, b) => b.count - a.count);
  const summary = { commit: PINNED, corpus: key, date: new Date().toISOString(), totals: t, clusters: list };
  writeJson(join(resultsDir, 'summary.json'), summary);
  console.log(`== Roslyn ${PINNED.slice(0, 12)}: ${t.cases} cases; ran ${t.ran}: ${t.pass} passed (${t.passOracle} more with .NET ${rid}'s own answer), ${t.fail} failed, ${t.compileFail} did not compile, ${t.compileTimeout} compile timeouts, ${t.timeout} run timeouts; ${t.excluded} excluded, ${t.notRun} not run`);
  for (const [l, v] of Object.entries(t.byLanguage)) console.log(`   ${l}: ${v.pass} of ${v.ran}`);
  if (t.oracle.ran) console.log(`   oracle (.NET ${rid}): ${t.oracle.ok} of ${t.oracle.ran} as expected`);
  if (t.ran) console.log(`   mean compile ${(t.compileMs / t.ran / 1000).toFixed(1)} s, mean run ${(t.runMs / Math.max(1, t.ran - t.compileFail - t.compileTimeout) / 1000).toFixed(2)} s a case`);
  const show = +opt('--show', 40);
  for (const k of list.slice(0, show)) console.log(`${String(k.count).padStart(6)}  ${k.symptom}  [C# ${k.cs}, VB ${k.vb}${k.dotnetFails ? `, .NET ${rid} also off: ${k.dotnetFails}` : ''}]  e.g. ${k.examples[0]}`);
  console.log(`(${join(resultsDir, 'summary.json')})`);
  return summary;
}

// ---- main ----

const t0 = Date.now();
switch (command) {
  case 'fetch': await fetchCheckout(); break;
  case 'patch': patch(); break;
  case 'build': await build(); break;
  case 'extract': {
    if (existsSync(join(corpus, 'index.json')) && !force) { console.log(`corpus ${corpus} exists (--force to extract again)`); break; }
    await fetchCheckout(); patch(); await build(); await runTests(); index();
    break;
  }
  case 'index': index(); break;
  case 'pack': await pack(); break;
  case 'unpack': await unpack(); break;
  case 'key': console.log(key); break;
  case 'list': for (const c of loadCases()) console.log(`${c.language}\t${c.id}`); break;
  case 'oracle': await oracle(loadCases()); break;
  case 'run': { const cs = loadCases(); await runIl2native(cs); report(cs); break; }
  case 'report': report(loadCases()); break;
  default:
    console.log(readFileSync(fileURLToPath(import.meta.url), 'utf8').split('\nimport ')[0].replace(/^\/\/ ?/gm, ''));
}
console.log(`(${((Date.now() - t0) / 1000).toFixed(0)} s)`);
