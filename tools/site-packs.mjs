// The packs a page's in-browser build reads (host/web/build-in-page.mjs), made in Node: the project's restore as the page
// will plan it (host/project.mjs over a packages folder, from nuget.org), then
//   packages.pack   the folders the plan uses (the framework's reference pack and each package's), without XML docs,
//                   under /packages, each with its .il2native.contenthash marker so the page restores nothing
//   framework.pack  il2native's framework under /fw (the self-hosted il2native's --framework)
// Used by tools/proof4.mjs and tests/Godot/proof5_hello2d/check/web.mjs.
import { existsSync, mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { planBuild } from '../host/project.mjs';
import { makePack } from '../host/web/vfs.mjs';

/** Every file under a directory: [{ rel, full }]. */
export function walk(dir, skip = () => false) {
  const r = [];
  for (const e of readdirSync(dir, { recursive: true, withFileTypes: true })) {
    if (!e.isFile()) continue;
    const full = join(e.parentPath ?? e.path, e.name), rel = relative(dir, full).replaceAll('\\', '/');
    if (!skip(rel)) r.push({ rel, full });
  }
  return r;
}

const vpath = (p) => (process.platform === 'win32' ? '/' + resolve(p).slice(3).replaceAll('\\', '/') : resolve(p));
const real = (v) => (process.platform === 'win32' ? resolve('/').slice(0, 3) + v.slice(1) : v);

/** options: { projectFile, packagesDir, frameworkDir, outDir, properties, log }. Writes outDir/packages.pack and
 * outDir/framework.pack; resolves with the plan. */
export async function makeToolchainPacks(o) {
  const log = o.log ?? (() => {});
  const io = {
    exists: async (p) => existsSync(real(p)),
    readFile: async (p) => new Uint8Array(readFileSync(real(p))),
    writeFile: async (p, b) => { mkdirSync(dirname(real(p)), { recursive: true }); writeFileSync(real(p), b); },
    mkdir: async (p) => mkdirSync(real(p), { recursive: true }),
    list: async (d) => walk(real(d)).map((f) => f.rel),
  };
  const t0 = performance.now();
  const plan = await planBuild(vpath(o.projectFile), { io, packagesRoot: vpath(o.packagesDir), writeLock: false, properties: o.properties, log });
  log(`restored in ${((performance.now() - t0) / 1000).toFixed(1)} s`);
  const used = [plan.references[0].replace(/\/ref\/[^/]+$/, ''), ...plan.packages.map((g) => g.dir)];
  const packed = [];
  for (const d of used)
    for (const f of walk(real(d), (rel) => rel.endsWith('.xml') && !rel.endsWith('.nuspec')))
      packed.push({ path: '/packages/' + relative(o.packagesDir, f.full).replaceAll('\\', '/'), bytes: readFileSync(f.full) });
  mkdirSync(o.outDir, { recursive: true });
  writeFileSync(join(o.outDir, 'packages.pack'), makePack(packed));
  writeFileSync(join(o.outDir, 'framework.pack'), makePack(walk(o.frameworkDir).map((f) => ({ path: '/fw/' + f.rel, bytes: readFileSync(f.full) }))));
  return plan;
}
