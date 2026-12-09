// Build a .NET project to a module with no .NET install (SPEC 14, 16): restore its
// packages from nuget.org (host/nuget.mjs), compile its C# with Roslyn compiled to WebAssembly (tools/selfhost-il/Csc,
// tools/selfhost-roslyn.sh), and compile the program's IL with il2native compiled to WebAssembly.
//
// usage: node host/build.mjs <project.csproj | directory> --csc <csc.wasm> --il2native <il2native.wasm> [-o out.wasm] [--run]
//        node host/build.mjs <project> --native [-o out.wasm] [--run]       (the same build by the .NET builds of both)
//   --framework <dir>   il2native's framework (default $IL2NATIVE_FRAMEWORK, else artifacts/framework)
//   --packages <dir>    the packages folder (default $IL2NATIVE_PACKAGES, else ~/.il2native/packages)
//   --feed <url>        a NuGet V3 service index (default nuget.org)
//   --no-lock           resolve again instead of taking packages.lock.json's versions (the lock file is rewritten)
//   --restore-only      stop after the restore
//   --run               run the module (host/run.mjs) when it is built; its exit code is this command's
//   -p:<name>=<value>   a global property (as MSBuild's): read by the project's conditions
// The modules run under host/run.mjs with the machine's file system as theirs (IL2NATIVE_FS_ROOT) and one processor
// (IL2NATIVE_PROCESSORS, default 1). The obj/ and bin/ folders are the SDK's
// (obj/<configuration>/<tfm>, bin/<configuration>/<tfm>), the module goes to bin/<configuration>/<tfm>/<name>.wasm.
import * as fs from 'node:fs';
import * as path from 'node:path';
import * as os from 'node:os';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { planBuild } from './project.mjs';

const root = path.join(fileURLToPath(import.meta.url), '..', '..');
const args = process.argv.slice(2);
let project = null, csc = null, il2native = null, native = false, out = null, runIt = false, restoreOnly = false, useLock = true;
let framework = process.env.IL2NATIVE_FRAMEWORK ?? path.join(root, 'artifacts', 'framework');
let packages = process.env.IL2NATIVE_PACKAGES ?? path.join(os.homedir(), '.il2native', 'packages');
let feed;
const properties = {};
for (let i = 0; i < args.length; i++) {
  const a = args[i];
  if (a === '--csc') csc = path.resolve(args[++i]);
  else if (a === '--il2native') il2native = path.resolve(args[++i]);
  else if (a === '--native') native = true;
  else if (a === '-o') out = path.resolve(args[++i]);
  else if (a === '--run') runIt = true;
  else if (a === '--framework') framework = path.resolve(args[++i]);
  else if (a === '--packages') packages = path.resolve(args[++i]);
  else if (a === '--feed') feed = args[++i];
  else if (a === '--no-lock') useLock = false;
  else if (a === '--restore-only') restoreOnly = true;
  else if (a.startsWith('-p:') && a.includes('=')) properties[a.slice(3, a.indexOf('='))] = a.slice(a.indexOf('=') + 1);
  else if (!a.startsWith('-') && !project) project = path.resolve(a);
  else { console.error(`build: unknown argument ${a}`); process.exit(2); }
}
if (!project || (!native && !restoreOnly && (!csc || !il2native))) {
  console.error('usage: node host/build.mjs <project> (--csc csc.wasm --il2native il2native.wasm | --native) [-o out.wasm] [--run]');
  process.exit(2);
}
if (fs.statSync(project).isDirectory()) {
  const p = fs.readdirSync(project).filter((f) => f.endsWith('.csproj'));
  if (p.length !== 1) { console.error(`build: ${project} holds ${p.length} .csproj files, not one`); process.exit(2); }
  project = path.join(project, p[0]);
}

// (paths as the modules see them: the drive's root is "/"; the plan is made in those terms, so the .NET builds and the
// modules get the same strings)
const win = process.platform === 'win32';
const fsRoot = win ? path.resolve('/').slice(0, 3) : '/';
const vpath = (p) => (win ? '/' + path.resolve(p).slice(3).replaceAll('\\', '/') : path.resolve(p));
const real = (v) => (win ? fsRoot + v.slice(1) : v);
const io = {
  exists: async (p) => fs.existsSync(real(p)),
  readFile: async (p) => new Uint8Array(fs.readFileSync(real(p))),
  writeFile: async (p, b) => fs.writeFileSync(real(p), b),
  mkdir: async (p) => fs.mkdirSync(real(p), { recursive: true }),
  list: async (d) => fs.readdirSync(real(d), { recursive: true, withFileTypes: true }).filter((e) => e.isFile())
    .map((e) => path.relative(real(d), path.join(e.parentPath ?? e.path, e.name)).replaceAll('\\', '/')),
};
const t0 = performance.now();
const secs = (t) => ((performance.now() - t) / 1000).toFixed(2) + ' s';
const plan = await planBuild(vpath(project), {
  io, feed, packagesRoot: vpath(packages), useLock, properties, log: (s) => console.log(s),
});
console.log(`restore: ${secs(t0)}`);
if (restoreOnly) process.exit(0);

const exe = (dir, name) => path.join(root, dir, 'bin', 'Release', 'net11.0', win ? name + '.exe' : name);
const tool = (wasm, nativeExe, argv) => native
  ? [nativeExe, argv, {}]
  : [process.execPath, ['--stack-size=4000', path.join(root, 'host', 'run.mjs'), wasm, 'main', '--', ...argv],
    { IL2NATIVE_FS_ROOT: fsRoot, IL2NATIVE_PROCESSORS: process.env.IL2NATIVE_PROCESSORS ?? '1' }];
const step = (what, [cmd, argv, env]) => {
  const t = performance.now();
  const r = spawnSync(cmd, argv, { stdio: 'inherit', env: { ...process.env, ...env } });
  console.log(`${what}: ${secs(t)}`);
  if (r.status !== 0) { console.error(`build: ${what} failed (${r.status ?? r.signal})`); process.exit(1); }
};

// C#: obj/<name>.dll (and its PDB), then bin/ with the packages' runtime assemblies and the runtime config
const objDll = `${plan.obj}/${plan.name}.dll`;
step(`csc${native ? ' (.NET)' : ' (wasm)'}`, tool(csc, exe('tools/selfhost-il/Csc', 'il2native-csc'), plan.cscArgs(objDll)));
fs.mkdirSync(real(plan.binDir), { recursive: true });
fs.copyFileSync(real(objDll), real(plan.dll));
fs.copyFileSync(real(objDll.replace(/\.dll$/, '.pdb')), real(plan.dll.replace(/\.dll$/, '.pdb')));
for (const f of plan.runtimeFiles) fs.copyFileSync(real(f.from), real(`${plan.binDir}/${f.name}`));
fs.writeFileSync(real(`${plan.binDir}/${plan.name}.runtimeconfig.json`), plan.runtimeConfig);

// IL: the module
const wasm = out ?? real(`${plan.binDir}/${plan.name}.wasm`);
fs.mkdirSync(path.dirname(wasm), { recursive: true });
step(`il2native${native ? ' (.NET)' : ' (wasm)'}`, tool(il2native, exe('src/Il2Native.Cli', 'il2native'), [plan.dll, '-o', vpath(wasm), '--framework', vpath(framework), ...plan.il2nativeArgs]));
console.log(`built ${wasm} (${fs.statSync(wasm).size} bytes) in ${secs(t0)}`);
if (runIt) {
  const r = spawnSync(process.execPath, [path.join(root, 'host', 'run.mjs'), wasm], { stdio: 'inherit' });
  process.exit(r.status ?? 1);
}
