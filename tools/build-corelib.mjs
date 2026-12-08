// node tools/build-corelib.mjs [--out DIR] [--check] [--warm]
// Builds tools/BuildCoreLib, then il2native's framework directory (docs/CORELIB.md): System.Private.CoreLib.dll + .pdb
// built from dotnet/runtime v11.0.0 with the manifest, and the stock browser-wasm IL beside it.
// --check: builds a second time into a fresh directory and requires every file to be byte-identical.
// --warm: then fills the compiler's cache (shift 1, docs/design/SHIFT-1.md 3.3) by compiling hello and the benchmarks
//         against the new framework with IL2NATIVE_CACHE=on (unless IL2NATIVE_CACHE says otherwise), so the first real
//         compile finds the framework's methods imported and lowered. The cache directory is the compiler's default
//         (beside the framework) or $IL2NATIVE_CACHE_DIR; IL2NATIVE_IL_CHECKED=1 warms the checked configuration instead.
//         A compiler without the cache just compiles the programs (a smoke test of the framework).
//         The default set is hello, bench and t021_threads (the threaded configuration is a key of its own).
// --warm-set a,b,...: --warm with another set: hello, bench, framework | threads | cycles | runtime (every IL test program
//         of that directory), a test program's name, or a .cs file (a shipped framework cache warms the framework set).
import { execFileSync } from 'node:child_process';
import { readFileSync, rmSync, mkdtempSync, mkdirSync, writeFileSync, readdirSync, existsSync } from 'node:fs';
import { join, dirname, basename, resolve } from 'node:path';
import { tmpdir } from 'node:os';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const args = process.argv.slice(2);
const outAt = args.indexOf('--out');
const out = outAt >= 0 ? args[outAt + 1] : join(root, 'artifacts', 'framework');
const run = (cmd, a) => execFileSync(cmd, a, { stdio: 'inherit', cwd: root });

run('dotnet', ['build', join(root, 'tools', 'BuildCoreLib'), '-c', 'Release', '-v', 'q', '-nologo']);
const tool = join(root, 'tools', 'BuildCoreLib', 'bin', 'Release', 'net11.0', 'BuildCoreLib.dll');
run('dotnet', [tool, 'build', '--out', out]);

if (args.includes('--check')) {
  const again = mkdtempSync(join(tmpdir(), 'il2native-framework-'));
  try {
    run('dotnet', [tool, 'build', '--out', again]);
    const list = d => readFileSync(join(d, 'framework.txt'), 'utf8').split('\n').filter(l => l && !l.startsWith('#'));
    const a = list(out), b = list(again);
    const diff = a.filter((l, i) => l !== b[i]);
    if (a.length !== b.length || diff.length) { console.error('not reproducible:\n' + diff.join('\n')); process.exit(1); }
    console.log(`reproducible: ${a.length} files byte-identical`);
  } finally { rmSync(again, { recursive: true, force: true }); }
}

if (args.includes('--warm') || args.includes('--warm-set')) {
  const { ilBuild } = await import('./il-build.mjs');
  const dir = join(root, 'tests', 'out', 'warm');
  mkdirSync(dir, { recursive: true });
  const hello = join(dir, 'hello-src.cs');
  writeFileSync(hello, 'using System;\nclass P { static int Main() { Console.WriteLine("Hello, World!"); return 0; } }\n');
  const env = { ...process.env, IL2NATIVE_CACHE: process.env.IL2NATIVE_CACHE ?? 'on', IL2NATIVE_CACHE_STATS: process.env.IL2NATIVE_CACHE_STATS ?? '1', DOTNET_GCHeapHardLimit: process.env.DOTNET_GCHeapHardLimit ?? '0x300000000' };
  // (the set: hello, bench, framework | threads | cycles | runtime (every program of that IL test directory), a test
  // program's name (f177_make_generic_from_names), or a .cs file; the default warms the single-thread configuration
  // (hello, bench) and the threaded one (t021_threads, a program that starts threads))
  const wi = args.indexOf('--warm-set');
  const set = (wi >= 0 ? args[wi + 1] ?? '' : 'hello,bench,t021_threads').split(',').filter(Boolean);
  const testDirs = { framework: 'FrameworkPrograms', threads: 'ThreadPrograms', cycles: 'CyclePrograms', runtime: 'RuntimePrograms' };
  const testsRoot = join(root, 'tests', 'Il2Native.IL.Tests');
  const progs = [];
  for (const item of set) {
    if (item === 'hello') progs.push(['hello', { sources: [hello], main: '' }]);
    else if (item === 'bench') progs.push(['bench', { sources: [join(root, 'tools', 'bench', 'Programs.cs')], main: 'static class IlMain { static void Main() => Bench.RunAll(); }' }]);
    else if (testDirs[item]) for (const f of readdirSync(join(testsRoot, testDirs[item])).filter((f) => f.endsWith('.cs')).sort()) progs.push([f.slice(0, -3), { sources: [join(testsRoot, testDirs[item], f)], main: '' }]);
    else if (item.endsWith('.cs')) progs.push([basename(item, '.cs'), { sources: [resolve(item)], main: '' }]);
    else {
      const d = Object.values(testDirs).find((d) => existsSync(join(testsRoot, d, item + '.cs')));
      if (!d) { console.error(`warm: no program ${item} (hello, bench, framework, threads, cycles, runtime, a test program's name, or a .cs file)`); process.exit(2); }
      progs.push([item, { sources: [join(testsRoot, d, item + '.cs')], main: '' }]);
    }
  }
  let first = true, failed = 0, total = 0;
  for (const [name, p] of progs) {
    // (ilBuild names the program's assembly after the output file, which a test program's own name must match)
    const outFile = join(dir, `${name}.wasm`);
    try {
      const ms = ilBuild(root, { ...p, out: outFile, fw: out, build: first, env });
      total += ms;
      console.log(`warm: ${name} compiled in ${(ms / 1000).toFixed(1)} s`);
    } catch (e) { failed++; console.error(`warm: ${name} did not compile (${String(e.message).split('\n')[0]})`); }
    first = false;
  }
  console.log(`warm: ${progs.length - failed} of ${progs.length} programs in ${(total / 1000).toFixed(1)} s (IL2NATIVE_CACHE=${env.IL2NATIVE_CACHE}${env.IL2NATIVE_CACHE_DIR ? ', IL2NATIVE_CACHE_DIR=' + env.IL2NATIVE_CACHE_DIR : ''})`);
}
