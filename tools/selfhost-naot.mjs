// SPEC 13, proof 3: the self-hosted il2native against NativeAOT-LLVM's WebAssembly build of il2native, on fixed programs,
// in the same Node: wall time and peak memory of each compile, and the modules compared byte for byte. The .NET (JIT)
// build is measured too, as a reference only.
//   node tools/selfhost-naot.mjs [--self il2native.self.wasm] [--naot dir] [--runs n] [--json file] <program>...
// A program is a C# file (compiled by Roslyn's .NET build, tools/selfhost-il/Csc, as tools/selfhost-il.mjs does) or a
// project directory (dotnet build -c Release; its output assembly, with its package assemblies beside it).
// --naot: the directory of `dotnet publish tools/selfhost-naot/il2native-naot.csproj -c Release -o <dir>` (EMSDK set to
// the Emscripten SDK 3.1.56; default tests/out/selfhost-naot/naot, published when missing). --self: the self-hosted
// module (docs/SELFHOST-IL.md); without it that column is left out. Each compile is the best of --runs (default 1).
// Peak memory: the process's peak resident set (Linux VmHWM, Windows PeakWorkingSet64), and for the two WebAssembly
// builds the module's linear memory at exit (a memory never shrinks), the measure tools/bench.mjs takes.
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { join, resolve, basename } from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = join(fileURLToPath(import.meta.url), '..', '..');
const args = process.argv.slice(2);
let self = null, naotDir = join(root, 'tests', 'out', 'selfhost-naot', 'naot'), runs = 1, jsonOut = null;
let framework = process.env.IL2NATIVE_FRAMEWORK ?? join(root, 'artifacts', 'framework');
const programs = [];
for (let i = 0; i < args.length; i++) {
  if (args[i] === '--self') self = resolve(args[++i]);
  else if (args[i] === '--naot') naotDir = resolve(args[++i]);
  else if (args[i] === '--runs') runs = +args[++i];
  else if (args[i] === '--json') jsonOut = resolve(args[++i]);
  else if (args[i] === '--framework') framework = resolve(args[++i]);
  else programs.push(resolve(args[i]));
}
const win = process.platform === 'win32';
const exe = (dir, name) => join(root, dir, 'bin', 'Release', 'net11.0', win ? name + '.exe' : name);
const nativeIl = exe('src/Il2Native.Cli', 'il2native'), nativeCsc = exe('tools/selfhost-il/Csc', 'il2native-csc');
for (const f of [nativeIl, nativeCsc]) if (!existsSync(f)) { console.error(`selfhost-naot: no ${f} (dotnet build -c Release)`); process.exit(2); }
const out = join(root, 'tests', 'out', 'selfhost-naot');

// NativeAOT-LLVM's build of il2native
// NativeAOT-LLVM's build is the reference for proof 3's numbers only: a failure there is reported (naotBad) and never sets
// the exit code, which only the self-hosted build against the .NET build's modules does (SPEC 13).
const naotJs = join(naotDir, 'il2native-naot.js');
let naotOk = existsSync(naotJs), naotBad = 0;
if (!naotOk) {
  const emsdk = process.env.EMSDK ?? (existsSync('C:/tools/emsdk') ? 'C:/tools/emsdk' : null);
  if (!emsdk) { console.error('selfhost-naot: NativeAOT-LLVM links with Emscripten 3.1.56: EMSDK is not set, so its build is left out'); naotBad++; }
  else {
    console.error('publishing il2native with NativeAOT-LLVM for WebAssembly...');
    const sep = win ? ';' : ':';
    const env = { ...process.env, EMSDK: emsdk, PATH: [emsdk, join(emsdk, 'upstream', 'emscripten'), process.env.PATH].join(sep) };
    const r = spawnSync('dotnet', ['publish', join(root, 'tools', 'selfhost-naot', 'il2native-naot.csproj'), '-c', 'Release', '-o', naotDir, '-v', 'q', '--nologo'], { stdio: 'inherit', env });
    if (r.status === 0) naotOk = true;
    else { console.error(`selfhost-naot: publishing NativeAOT-LLVM's build failed (${r.status}), so its build is left out`); naotBad++; }
  }
}

// (the reference assemblies a C# program compiles against: the newest reference pack of the .NET install)
const dn = process.env.DOTNET_ROOT ?? (win ? 'C:/Program Files/dotnet' : '/usr/share/dotnet');
const refPack = join(dn, 'packs', 'Microsoft.NETCore.App.Ref');
const refDir = join(refPack, readdirSync(refPack).filter((v) => existsSync(join(refPack, v, 'ref', 'net11.0'))).sort((a, b) => a.localeCompare(b, 'en', { numeric: true })).at(-1), 'ref', 'net11.0');
// (a path as the modules see it: the drive's root is "/")
const fsRoot = win ? resolve('/').slice(0, 3) : '/';
const vpath = (p) => (win ? '/' + p.slice(3).replaceAll('\\', '/') : p);

// One process, its wall time and peak resident set (sampled; the kernel's high-water mark on Linux). limitMs: killed when it
// runs longer (r.over set).
function measure(cmd, argv, env, limitMs) {
  return new Promise((done) => {
    const t = performance.now();
    const child = spawn(cmd, argv, { env: { ...process.env, ...env } });
    let stdout = '', stderr = '', peak = 0;
    child.stdout.on('data', (d) => (stdout += d));
    child.stderr.on('data', (d) => (stderr += d));
    const sample = () => {
      try {
        if (win) {
          const r = spawnSync('powershell', ['-NoProfile', '-Command', `(Get-Process -Id ${child.pid}).PeakWorkingSet64`], { encoding: 'utf8' });
          peak = Math.max(peak, +r.stdout.trim() || 0);
        } else {
          const m = /VmHWM:\s+(\d+) kB/.exec(readFileSync(`/proc/${child.pid}/status`, 'utf8'));
          if (m) peak = Math.max(peak, +m[1] * 1024);
        }
      } catch { }
    };
    const timer = setInterval(sample, win ? 1000 : 50);
    let over = false;
    const limit = limitMs ? setTimeout(() => { over = true; child.kill('SIGKILL'); }, limitMs) : null;
    child.on('exit', (code, signal) => {
      clearInterval(timer);
      if (limit) clearTimeout(limit);
      done({ code: code ?? signal, ms: performance.now() - t, peak, stdout, stderr, over });
    });
  });
}

const builds = [
  { key: 'naot', name: 'NativeAOT-LLVM wasm', cmd: (dll, wasm) => ['node', ['--stack-size=4000', '-r', join(root, 'tools', 'bench-naot-wasm', 'peak.cjs'), naotJs, vpath(dll), '-o', vpath(wasm), '--framework', vpath(framework)], { PEAK_FILE: wasm + '.peak' }] },
  ...(self ? [{ key: 'self', name: 'self-hosted', cmd: (dll, wasm) => ['node', ['--stack-size=4000', join(root, 'host', 'run.mjs'), self, 'main', '--', vpath(dll), '-o', vpath(wasm), '--framework', vpath(framework)], { IL2NATIVE_FS_ROOT: fsRoot, IL2NATIVE_PROCESSORS: '1', IL2NATIVE_PRINT_MEMORY: '1' }] }] : []),
  { key: 'net', name: '.NET JIT (reference)', cmd: (dll, wasm) => [nativeIl, [dll, '-o', wasm, '--framework', framework], {}] },
].filter((b) => b.key !== 'naot' || naotOk);
// (NativeAOT-LLVM's build: the file peak.cjs wrote, as its process ends without Node's exit event)
const linear = (r, wasm) => { if (existsSync(wasm + '.peak')) return +readFileSync(wasm + '.peak', 'utf8'); const a = /peak_bytes=(\d+)/.exec(r.stdout); if (a) return +a[1]; const b = /memory: (\d+) pages/.exec(r.stderr); return b ? +b[1] * 65536 : null; };
const mb = (b) => (b == null ? '-' : (b / 2 ** 20).toFixed(0) + ' MB');

const results = [];
let bad = 0;
for (const p of programs) {
  const name = basename(p, '.cs');
  const dir = join(out, name);
  mkdirSync(dir, { recursive: true });
  let dll;
  if (p.endsWith('.cs')) {
    dll = join(dir, name + '.dll');
    const r = spawnSync(nativeCsc, [vpath(p), '-r', vpath(refDir), '-out', vpath(dll)], { encoding: 'utf8' });
    if (r.status !== 0) { console.error(`selfhost-naot: csc failed on ${p}\n${r.stdout}${r.stderr}`); bad++; continue; }
  } else {
    const r = spawnSync('dotnet', ['build', p, '-c', 'Release', '--nologo', '-v', 'q', `-p:OutDir=${join(dir, 'bin')}/`], { encoding: 'utf8' });
    if (r.status !== 0) { console.error(`selfhost-naot: dotnet build failed on ${p}\n${r.stdout}${r.stderr}`); bad++; continue; }
    const asm = readdirSync(join(dir, 'bin')).filter((f) => f.endsWith('.runtimeconfig.json'))[0];
    dll = join(dir, 'bin', asm.replace('.runtimeconfig.json', '.dll'));
  }
  console.log(`== ${name}`);
  const row = { program: name };
  for (const b of builds) {
    const wasm = join(dir, `${name}.${b.key}.wasm`);
    let best = null;
    for (let i = 0; i < runs; i++) {
      const [c, a, e] = b.cmd(dll, wasm);
      rmSync(wasm + '.peak', { force: true });
      // (the self-hosted compiler either beats NativeAOT-LLVM's build or fails: it is stopped once it has run as long as
      // NativeAOT-LLVM's best on the same program, and how much slower it would have been is not measured; the owner, 2026-12-07)
      const r = await measure(c, a, e, b.key === 'self' && row.naot ? row.naot.s * 1000 : 0);
      if (r.over) { console.error(`selfhost-naot: ${b.name} is slower than NativeAOT-LLVM's build on ${name} (stopped at ${row.naot.s} s)`); best = null; bad++; break; }
      r.linear = linear(r, wasm);
      if (r.code !== 0) { console.error(`selfhost-naot: ${b.name} failed (${r.code})\n${r.stdout.slice(-4000)}${r.stderr.slice(-4000)}`); best = null; if (b.key === 'naot') naotBad++; else bad++; break; }
      if (!best || r.ms < best.ms) best = { ...r, peak: Math.max(r.peak, best?.peak ?? 0) };
    }
    if (!best) { row[b.key] = null; continue; }
    row[b.key] = { s: +(best.ms / 1000).toFixed(2), peakRss: best.peak, linear: best.linear, bytes: statSync(wasm).size };
    console.log(`   ${b.name.padEnd(22)} ${(best.ms / 1000).toFixed(2).padStart(8)} s   peak RSS ${mb(best.peak).padStart(8)}   linear memory ${mb(best.linear).padStart(8)}`);
  }
  // (the same module from every build)
  const ref = join(dir, `${name}.net.wasm`);
  for (const b of builds) {
    if (b.key === 'net' || !row[b.key] || !existsSync(ref)) continue;
    if (!readFileSync(join(dir, `${name}.${b.key}.wasm`)).equals(readFileSync(ref))) { console.log(`   DIFFERS: ${b.name}'s module from the .NET build's`); if (b.key === 'naot') naotBad++; else bad++; }
  }
  if (row.self && row.naot) console.log(`   self-hosted / NativeAOT-LLVM: time ${(row.self.s / row.naot.s).toFixed(2)}x, peak RSS ${(row.self.peakRss / row.naot.peakRss).toFixed(2)}x, linear memory ${(row.self.linear / row.naot.linear).toFixed(2)}x`);
  results.push(row);
}
const size = (f) => (existsSync(f) ? statSync(f).size : null);
const summary = { naotWasmBytes: size(join(naotDir, 'il2native-naot.wasm')), naotJsBytes: size(naotJs), selfWasmBytes: self ? size(self) : null, results };
console.log(`modules: NativeAOT-LLVM ${mb(summary.naotWasmBytes)} + ${(summary.naotJsBytes / 1024).toFixed(0)} KB of JavaScript${self ? `, self-hosted ${mb(summary.selfWasmBytes)}` : ''}`);
if (jsonOut) writeFileSync(jsonOut, JSON.stringify(summary, null, 2));
if (naotBad) console.log(`NativeAOT-LLVM's build: ${naotBad} failed or differ (reported only: it does not set the exit code)`);
console.log(bad === 0 ? 'all the same' : `${bad} differ or failed`);
process.exit(bad === 0 ? 0 : 1);
