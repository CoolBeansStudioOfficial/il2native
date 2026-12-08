// The self-hosted IL toolchain against the .NET one (SPEC 10, 13): each C# program is compiled to a DLL by Roslyn and
// the DLL to a module by il2native, once by the .NET builds (tools/selfhost-il/Csc, src/Il2Native.Cli) and once by
// their WebAssembly builds (il2native compiling itself, docs/SELFHOST-IL.md; the C# compiler, tools/selfhost-roslyn.sh), and the DLLs
// and modules must be the same byte for byte. Exits 1 when any differs.
// usage: node tools/selfhost-il.mjs [--il2native self.wasm] [--csc csc.wasm] [--framework dir] [--out dir] [--times]
//        <program.cs>...
// Without --csc the .NET C# compiler's DLL is given to both il2native builds; without --il2native only the DLLs are
// compared. The modules run with the host's file system rooted at the drive (IL2NATIVE_FS_ROOT), so a path is given to
// them without the drive, as host/fs.mjs sees it, and are told they have one processor (IL2NATIVE_PROCESSORS=1: the
// self-hosted compilers have no threads yet, and the back end's passes then run in order).
import { cpSync, existsSync, mkdirSync, readFileSync, readdirSync } from 'node:fs';
import { join, resolve, basename } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = join(fileURLToPath(import.meta.url), '..', '..');
const args = process.argv.slice(2);
let selfIl = null, selfCsc = null, framework = process.env.IL2NATIVE_FRAMEWORK ?? join(root, 'artifacts', 'framework');
let out = join(root, 'tests', 'out', 'selfhost-il'), times = false;
const programs = [];
for (let i = 0; i < args.length; i++) {
  if (args[i] === '--il2native') selfIl = resolve(args[++i]);
  else if (args[i] === '--csc') selfCsc = resolve(args[++i]);
  else if (args[i] === '--framework') framework = resolve(args[++i]);
  else if (args[i] === '--out') out = resolve(args[++i]);
  else if (args[i] === '--times') times = true;
  else programs.push(resolve(args[i]));
}
const win = process.platform === 'win32';
const exe = (dir, name) => join(root, dir, 'bin', 'Release', 'net11.0', win ? name + '.exe' : name);
const nativeIl = exe('src/Il2Native.Cli', 'il2native'), nativeCsc = exe('tools/selfhost-il/Csc', 'il2native-csc');
for (const f of [nativeIl, nativeCsc]) if (!existsSync(f)) { console.error(`selfhost-il: no ${f} (dotnet build -c Release)`); process.exit(2); }
// (the reference assemblies a C# program compiles against: the newest reference pack of the .NET install)
const dn = process.env.DOTNET_ROOT ?? (win ? 'C:/Program Files/dotnet' : '/usr/share/dotnet');
const refPack = join(dn, 'packs', 'Microsoft.NETCore.App.Ref');
const refSrc = join(refPack, readdirSync(refPack).filter((v) => existsSync(join(refPack, v, 'ref', 'net11.0'))).sort((a, b) => a.localeCompare(b, 'en', { numeric: true })).at(-1), 'ref', 'net11.0');
// (a path as the module sees it: the drive's root is "/")
const fsRoot = win ? resolve('/').slice(0, 3) : '/';
const vpath = (p) => (win ? '/' + p.slice(3).replaceAll('\\', '/') : p);
// (the module sees one drive; a .NET install on another drive, as on GitHub's runners, is copied next to the output)
const refDir = win && refSrc.slice(0, 3).toLowerCase() !== fsRoot.toLowerCase() ? join(out, 'ref') : refSrc;
if (refDir !== refSrc) cpSync(refSrc, refDir, { recursive: true });
const run = (what, cmd, argv, env = {}) => {
  const t = performance.now();
  const r = spawnSync(cmd, argv, { encoding: 'utf8', env: { ...process.env, ...env }, maxBuffer: 1 << 28 });
  const ms = performance.now() - t;
  if (times) console.log(`   ${what}: ${(ms / 1000).toFixed(2)} s`);
  if (r.status !== 0) { console.error(`selfhost-il: ${what} failed (${r.status ?? r.signal})\n${r.stdout}${r.stderr}`); return false; }
  if (r.stderr.trim()) console.error(r.stderr.trimEnd());
  return true;
};
const module = (wasm, argv) => ['node', ['--stack-size=4000', join(root, 'host', 'run.mjs'), wasm, 'main', '--', ...argv], { IL2NATIVE_FS_ROOT: fsRoot, IL2NATIVE_PROCESSORS: process.env.IL2NATIVE_PROCESSORS ?? '1' }];
mkdirSync(out, { recursive: true });
let bad = 0;
const same = (what, a, b) => {
  const x = readFileSync(a), y = readFileSync(b);
  if (x.equals(y)) { console.log(`   same: ${what} (${x.length} bytes)`); return; }
  let i = 0; while (i < Math.min(x.length, y.length) && x[i] === y[i]) i++;
  console.log(`   DIFFERS: ${what} (${x.length} and ${y.length} bytes, first at byte ${i})`);
  bad++;
};
for (const p of programs) {
  const name = basename(p, '.cs');
  const dir = join(out, name);
  mkdirSync(join(dir, 'net'), { recursive: true }); mkdirSync(join(dir, 'self'), { recursive: true });
  console.log(`== ${name}`);
  const netDll = join(dir, 'net', name + '.dll'), selfDll = join(dir, 'self', name + '.dll');
  // (the same strings for both: the drive-less paths, the .NET build reading them on the current drive)
  const cscArgs = (o) => [vpath(p), '-r', vpath(refDir), '-out', vpath(o)];
  if (!run('csc (.NET)', nativeCsc, cscArgs(netDll))) { bad++; continue; }
  let dllForSelf = netDll;
  if (selfCsc) {
    const [c, a, e] = module(selfCsc, cscArgs(selfDll));
    if (!run('csc (self)', c, a, e)) { bad++; continue; }
    same('dll', netDll, selfDll);
    same('pdb', netDll.replace(/\.dll$/, '.pdb'), selfDll.replace(/\.dll$/, '.pdb'));
    dllForSelf = selfDll;
  }
  const netWasm = join(dir, 'net', name + '.wasm'), selfWasm = join(dir, 'self', name + '.wasm');
  if (!run('il2native (.NET)', nativeIl, [vpath(netDll), '-o', vpath(netWasm), '--framework', vpath(framework)])) { bad++; continue; }
  if (selfIl) {
    const [c, a, e] = module(selfIl, [vpath(dllForSelf), '-o', vpath(selfWasm), '--framework', vpath(framework)]);
    if (!run('il2native (self)', c, a, e)) { bad++; continue; }
    same('module', netWasm, selfWasm);
  }
}
console.log(bad === 0 ? 'all the same' : `${bad} differ or failed`);
process.exit(bad === 0 ? 0 : 1);
