// node tools/build-corelib.mjs [--out DIR] [--check] [--warm]
// Builds tools/BuildCoreLib, then il2wasm's framework directory (docs/CORELIB.md): System.Private.CoreLib.dll + .pdb
// built from dotnet/runtime v11.0.0 with the manifest, and the stock browser-wasm IL beside it.
// --check: builds a second time into a fresh directory and requires every file to be byte-identical.
// --warm: then fills the compiler's cache (shift 1, docs/design/SHIFT-1.md 3.3) by compiling hello and the benchmarks
//         against the new framework with IL2WASM_CACHE=on (unless IL2WASM_CACHE says otherwise), so the first real
//         compile finds the framework's methods imported and lowered. The cache directory is the compiler's default
//         (beside the framework) or $IL2WASM_CACHE_DIR; IL2WASM_IL_CHECKED=1 warms the checked configuration instead.
//         A compiler without the cache just compiles the two programs (a smoke test of the framework).
import { execFileSync } from 'node:child_process';
import { readFileSync, rmSync, mkdtempSync, mkdirSync, writeFileSync } from 'node:fs';
import { join, dirname } from 'node:path';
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
  const again = mkdtempSync(join(tmpdir(), 'il2wasm-framework-'));
  try {
    run('dotnet', [tool, 'build', '--out', again]);
    const list = d => readFileSync(join(d, 'framework.txt'), 'utf8').split('\n').filter(l => l && !l.startsWith('#'));
    const a = list(out), b = list(again);
    const diff = a.filter((l, i) => l !== b[i]);
    if (a.length !== b.length || diff.length) { console.error('not reproducible:\n' + diff.join('\n')); process.exit(1); }
    console.log(`reproducible: ${a.length} files byte-identical`);
  } finally { rmSync(again, { recursive: true, force: true }); }
}

if (args.includes('--warm')) {
  const { ilBuild } = await import('./il-build.mjs');
  const dir = join(root, 'tests', 'out', 'warm');
  mkdirSync(dir, { recursive: true });
  const hello = join(dir, 'hello-src.cs');
  writeFileSync(hello, 'using System;\nclass P { static int Main() { Console.WriteLine("Hello, World!"); return 0; } }\n');
  const env = { ...process.env, IL2WASM_CACHE: process.env.IL2WASM_CACHE ?? 'on', IL2WASM_CACHE_STATS: process.env.IL2WASM_CACHE_STATS ?? '1', DOTNET_GCHeapHardLimit: process.env.DOTNET_GCHeapHardLimit ?? '0x300000000' };
  const progs = [
    ['hello', { sources: [hello], main: '' }],
    ['bench', { sources: [join(root, 'tools', 'bench', 'Programs.cs')], main: 'static class IlMain { static void Main() => Bench.RunAll(); }' }],
  ];
  let first = true;
  for (const [name, p] of progs) {
    const ms = ilBuild(root, { ...p, out: join(dir, `${name}.wasm`), fw: out, build: first, env });
    first = false;
    console.log(`warm: ${name} compiled in ${(ms / 1000).toFixed(1)} s (IL2WASM_CACHE=${env.IL2WASM_CACHE}${env.IL2WASM_CACHE_DIR ? ', IL2WASM_CACHE_DIR=' + env.IL2WASM_CACHE_DIR : ''})`);
  }
}
