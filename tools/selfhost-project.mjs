// Proof 4 (SPEC 10, 13; docs/SELFHOST-PROJECT.md): a project with NuGet packages built end to end with no .NET install,
// against the same build by the .NET builds of the tools. Each project is copied twice; one copy is built by
// `host/build.mjs --native` (the restore in JavaScript, Roslyn and il2native on .NET), the other by `host/build.mjs --csc
// <csc.wasm> --il2native <il2native.wasm>` (Roslyn and il2native as WebAssembly, in Node). The lock files, the DLLs, the PDBs
// and the modules must be equal byte for byte (the copies sit in different folders: the C# compiler maps the project's
// folder to /_/), and the module's output must equal the project's expected.txt (what `dotnet run` printed) when it has
// one. Exits 1 when anything differs or fails.
// usage: node tools/selfhost-project.mjs --csc csc.wasm --il2native il2native.wasm [--out dir] [--packages dir] <project dir>...
//        node tools/selfhost-project.mjs --native-only <project dir>...      (the .NET-hosted build and its run alone)
import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, readdirSync } from 'node:fs';
import { join, resolve, basename } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = join(fileURLToPath(import.meta.url), '..', '..');
const args = process.argv.slice(2);
let csc = null, il2native = null, out = join(root, 'tests', 'out', 'selfhost-project'), packages = null, nativeOnly = false;
const projects = [];
for (let i = 0; i < args.length; i++) {
  if (args[i] === '--csc') csc = resolve(args[++i]);
  else if (args[i] === '--il2native') il2native = resolve(args[++i]);
  else if (args[i] === '--out') out = resolve(args[++i]);
  else if (args[i] === '--packages') packages = resolve(args[++i]);
  else if (args[i] === '--native-only') nativeOnly = true;
  else projects.push(resolve(args[i]));
}
if (!projects.length || (!nativeOnly && (!csc || !il2native))) {
  console.error('usage: node tools/selfhost-project.mjs (--csc csc.wasm --il2native il2native.wasm | --native-only) <project dir>...');
  process.exit(2);
}
let bad = 0;
const fail = (s) => { console.log(`   FAILED: ${s}`); bad++; };
const same = (what, a, b) => {
  if (!existsSync(a) || !existsSync(b)) return fail(`${what}: missing`);
  const x = readFileSync(a), y = readFileSync(b);
  if (x.equals(y)) { console.log(`   same: ${what} (${x.length} bytes)`); return; }
  let i = 0; while (i < Math.min(x.length, y.length) && x[i] === y[i]) i++;
  fail(`${what} differs (${x.length} and ${y.length} bytes, first at byte ${i})`);
};
const build = (dir, extra) => {
  const argv = [join(root, 'host', 'build.mjs'), dir, ...extra, ...(packages ? ['--packages', packages] : [])];
  const t = performance.now();
  const r = spawnSync(process.execPath, argv, { encoding: 'utf8', maxBuffer: 1 << 28 });
  process.stdout.write((r.stdout + r.stderr).split('\n').filter(Boolean).map((l) => `     ${l}\n`).join(''));
  console.log(`   build ${extra[0] === '--native' ? '(.NET-hosted)' : '(wasm)'}: ${((performance.now() - t) / 1000).toFixed(1)} s, exit ${r.status}`);
  return r.status === 0;
};
for (const p of projects) {
  const name = basename(p);
  console.log(`== ${name}`);
  const copy = (side) => {
    const d = join(out, name, side);
    rmSync(d, { recursive: true, force: true });
    mkdirSync(d, { recursive: true });
    for (const e of readdirSync(p)) if (!/^(bin|obj)$/i.test(e)) cpSync(join(p, e), join(d, e), { recursive: true });
    return d;
  };
  const sides = nativeOnly ? ['net'] : ['net', 'self'];
  const dirs = Object.fromEntries(sides.map((s) => [s, copy(s)]));
  if (!build(dirs.net, ['--native'])) { fail('the .NET-hosted build'); continue; }
  if (!nativeOnly && !build(dirs.self, ['--csc', csc, '--il2native', il2native])) { fail('the wasm build'); continue; }
  const proj = readdirSync(p).find((f) => f.endsWith('.csproj'));
  const xml = readFileSync(join(p, proj), 'utf8');
  const tfm = /<TargetFramework>([^<]+)</.exec(xml)[1];
  const asm = /<AssemblyName>([^<]+)</.exec(xml)?.[1] ?? proj.replace(/\.csproj$/, '');
  const bin = (s) => join(dirs[s], 'bin', 'Release', tfm);
  if (existsSync(join(p, 'packages.lock.json'))) same('packages.lock.json (the committed one)', join(p, 'packages.lock.json'), join(dirs.net, 'packages.lock.json'));
  if (!nativeOnly) {
    same('packages.lock.json', join(dirs.net, 'packages.lock.json'), join(dirs.self, 'packages.lock.json'));
    for (const ext of ['dll', 'pdb', 'wasm']) same(`${asm}.${ext}`, join(bin('net'), `${asm}.${ext}`), join(bin('self'), `${asm}.${ext}`));
  }
  // the module runs (the wasm build's when there is one), and prints what .NET printed
  const wasm = join(bin(sides.at(-1)), `${asm}.wasm`);
  const r = spawnSync(process.execPath, [join(root, 'host', 'run.mjs'), wasm], { encoding: 'utf8', maxBuffer: 1 << 28 });
  if (r.status !== 0) { fail(`the module exited ${r.status}:\n${r.stdout}${r.stderr}`); continue; }
  const expected = join(p, 'expected.txt');
  if (!existsSync(expected)) console.log(`   ran (no expected.txt):\n${r.stdout}`);
  else if (r.stdout.replace(/\r\n/g, '\n') === readFileSync(expected, 'utf8').replace(/\r\n/g, '\n')) console.log(`   same: the module's output and expected.txt (${r.stdout.length} chars)`);
  else fail(`the module's output is not expected.txt:\n${r.stdout}${r.stderr}`);
}
console.log(bad === 0 ? 'all the same' : `${bad} differ or failed`);
process.exit(bad === 0 ? 0 : 1);
