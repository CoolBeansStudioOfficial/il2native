// Proof 2 (SPEC 16): a .NET project with NuGet packages and a P/Invoke into a native library shipped in a package
// as WASM, compiled by il2native from the project file; its output must equal .NET's, checked and as shipped.
//   node tools/packages.mjs [native|managed] [--checked-only]
// Probes: stj (SysJsonProbe: System.Text.Json with its source generator), native (PInvokeProbe: the native library), managed (PackagesProbe: System.Collections.Immutable), json (JsonProbe: Newtonsoft.Json; opt-in, its compile needs over 8 GB today).
// Steps: the native library (tests/Packages/NativeLib/nativelib.c) built twice with clang: a WASM side module (shared
// memory) and, for the .NET oracle, the platform's build (a Windows DLL, a Linux shared object); packed with its
// managed wrapper into a local feed
// at a version from the sources' hash; the probe (tests/Packages/PInvokeProbe) built and run under .NET; then
// `il2native <project>` and the module run on host/run.mjs. Everything is written under tests/out/packages.
// The library logs every call made into it, and the probe prints the log last: the output comparison is then also SPEC 16's
// native-library oracle (the same sequence of calls, with the same arguments, under .NET with the native build as with
// the WASM build).
// Environment: EMSDK (Emscripten's clang; default C:/tools/emsdk, else the clang, lld and wasm-ld on PATH),
// IL2NATIVE_FRAMEWORK (else artifacts/framework here or in the main checkout).
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const out = join(root, 'tests', 'out', 'packages');
const libDir = join(root, 'tests', 'Packages', 'NativeLib');
const emsdk = process.env.EMSDK ?? 'C:/tools/emsdk';
const bin = join(emsdk, 'upstream', 'bin');
// (Emscripten's LLVM when there is one, else the system's: any clang with the wasm32 target and lld)
const exe = (n) => { const e = join(bin, process.platform === 'win32' ? n + '.exe' : n); return existsSync(e) ? e : n; };
const env = { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_ROLL_FORWARD: process.env.DOTNET_ROLL_FORWARD ?? 'Major', MSBUILDDISABLENODEREUSE: '1', DOTNET_GCHeapHardLimit: process.env.DOTNET_GCHeapHardLimit ?? '0x200000000' };

function run(cmd, args, opts = {}) {
  const r = spawnSync(cmd, args, { encoding: 'utf8', env, timeout: 900_000, ...opts });
  if (r.error) throw r.error;
  return r;
}
function must(cmd, args, opts) {
  const r = run(cmd, args, opts);
  if (r.status !== 0) { console.error(`packages: ${cmd} ${args.join(' ')} failed (${r.status})\n${r.stdout}\n${r.stderr}`); process.exit(1); }
  return r;
}
function framework() {
  for (const d of [process.env.IL2NATIVE_FRAMEWORK, join(root, 'artifacts', 'framework'), join(root, '..', '..', '..', 'artifacts', 'framework')])
    if (d && existsSync(join(d, 'System.Private.CoreLib.dll'))) return d;
  throw new Error('no framework: node tools/build-corelib.mjs, or set IL2NATIVE_FRAMEWORK');
}

mkdirSync(join(out, 'native'), { recursive: true });
// (the native library needs Emscripten's clang: only the native probe builds it, the managed probes run without it)
const needNative = process.argv.slice(2).filter((x) => !x.startsWith('--')).length === 0 || process.argv.includes('native');
// 1. the native library, both builds
const src = join(libDir, 'nativelib.c');
if (needNative) must(exe('clang'), ['--target=wasm32', '-O2', '-fPIC', '-nostdlib', '-matomics', '-mbulk-memory', '-fvisibility=hidden',
  '-Wl,-shared', '-Wl,--shared-memory', '-Wl,--no-entry', '-Wl,--export-dynamic', '-o', join(out, 'native', 'nativelib.wasm'), src]);
if (needNative && process.platform === 'win32') {
  must(exe('clang'), ['--target=x86_64-pc-windows-msvc', '-O2', '-c', '-o', join(out, 'native', 'nativelib.obj'), src]);
  must(exe('lld'), ['-flavor', 'link', '-dll', '-noentry', '-nodefaultlib', '-out:' + join(out, 'native', 'nativelib.dll'), join(out, 'native', 'nativelib.obj')]);
} else if (needNative && process.platform === 'linux') {
  // (the system's clang and linker: the platform's own toolchain)
  must('clang', ['-O2', '-shared', '-fPIC', '-nostdlib', '-fvisibility=hidden', '-o', join(out, 'native', 'libnativelib.so'), src]);
}
// 2. the package, at a version from what is in it
const hash = createHash('sha256');
for (const f of ['nativelib.c', 'NativeLib.cs', 'NativeLib.csproj']) hash.update(readFileSync(join(libDir, f)));
hash.update(process.platform); // (the native build in the package is the platform's)
const version = '1.0.0-h' + hash.digest('hex').slice(0, 10);
const feed = join(out, 'feed');
const props = [`-p:NativeLibVersion=${version}`, `-p:NativeLibFeed=${feed}`, `-p:NativeOut=${join(out, 'native')}`];
if (needNative && !existsSync(join(feed, `il2native.samples.nativelib.${version}.nupkg`)))
  must('dotnet', ['pack', join(libDir, 'NativeLib.csproj'), '-c', 'Release', '-o', feed, '-nologo', '-v', 'q', ...props]);
// 3. the probes: the oracle under .NET, then il2native from the project file, checked and as shipped
const lines = (t) => t.replaceAll('\r\n', '\n');
const which = process.argv.slice(2).filter((a) => !a.startsWith('--'));
const probes = (which.length ? which : ['native', 'managed']).filter((p) => ['native', 'managed', 'json', 'stj', 'markdig', 'di', 'diopen'].includes(p));
const only = process.argv.includes('--checked-only') ? ['checked'] : process.argv.includes('--shipped-only') ? ['shipped'] : ['shipped', 'checked'];
let failed = 0;
for (const name of probes) {
  const proj = { native: 'PInvokeProbe', managed: 'PackagesProbe', json: 'JsonProbe', stj: 'SysJsonProbe', markdig: 'MarkdigProbe', di: 'DiProbe', diopen: 'DiOpenProbe' }[name];
  const probe = join(root, 'tests', 'Packages', proj);
  const dir = join(out, 'run-' + name);
  mkdirSync(dir, { recursive: true });
  must('dotnet', ['build', probe, '-c', 'Release', '-nologo', '-v', 'q', ...props]);
  const dll = join(probe, 'bin', 'Release', 'net8.0', proj + '.dll');
  const oracle = lines(must('dotnet', [dll]).stdout);
  writeFileSync(join(dir, 'expected.txt'), oracle);
  for (const mode of only) {
    const wasm = join(dir, mode, 'probe.wasm');
    const cli = ['Release', 'Debug'].map((c) => join(root, 'src', 'Il2Native.Cli', 'bin', c, 'net11.0', process.platform === 'win32' ? 'il2native.exe' : 'il2native')).find(existsSync);
    if (!cli) throw new Error('no il2native: dotnet build src/Il2Native.Cli -c Release');
    const t0 = performance.now();
    const c = run(cli, [probe, '--no-build', '-o', wasm, '--framework', framework(), ...props, ...(mode === 'checked' ? ['--checked'] : [])]);
    const warnings = (c.stderr ?? '').split('\n').filter((l) => l.startsWith('warning:'));
    if (process.env.IL2NATIVE_TRACE_CANON === '1') for (const l of new Set((c.stderr ?? '').split('\n').filter((x) => x.startsWith('open instance')))) console.log(l);
    if (c.status !== 0) { console.log(`${name} ${mode}: il2native failed (${c.status})\n${c.stderr}`); failed++; continue; }
    const r = run('node', [join(root, 'host', 'run.mjs'), wasm], { timeout: 120_000 });
    const got = lines(r.stdout ?? '');
    writeFileSync(join(dir, mode, 'output.txt'), got);
    const same = got === oracle && r.status === 0;
    console.log(`${name} ${mode}: ${readFileSync(wasm).length} bytes in ${((performance.now() - t0) / 1000).toFixed(1)} s; output ${same ? 'equals' : 'DIFFERS from'} .NET (${oracle.split('\n').length - 1} lines)`);
    for (const w of warnings) console.log('  ' + w);
    if (!same) {
      failed++;
      const a = oracle.split('\n'), b = got.split('\n');
      for (let i = 0, shown = 0; i < Math.max(a.length, b.length) && shown < 10; i++) if (a[i] !== b[i]) { console.log(`  line ${i + 1}: .NET <${a[i] ?? ''}>\n          il2native <${b[i] ?? ''}>`); shown++; }
      if (r.stderr) console.log(r.stderr.split('\n').slice(0, 15).join('\n'));
    }
  }
}
process.exit(failed ? 1 : 0);
