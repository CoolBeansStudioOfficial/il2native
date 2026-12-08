// Builds a .NET project to a module in a browser page (SPEC 14, 16 proofs 4 and 5): host/build.mjs's steps with no
// machine under them. The project's packages come from a pack of an already restored packages folder (the framework's
// reference pack and the project's packages, each with its .il2native.contenthash marker: host/nuget.mjs then takes them
// as restored and asks no feed); host/project.mjs plans the build over the page's memory; Roslyn compiled to
// WebAssembly (csc.wasm, tools/selfhost-il/Csc) compiles the C# and il2native compiled by itself (il2native.wasm)
// compiles the IL, each in Web Workers (run-module.mjs) on the files of the packs. The page must be cross-origin
// isolated (server.mjs sends the headers).
import { runModule } from './run-module.mjs';
import { openPack } from './vfs.mjs';
import { planBuild } from '../project.mjs';

// (where the packs' files are, as the tools see them)
export const PACKAGES = '/packages', FRAMEWORK = '/fw';

/** A file system in memory for host/project.mjs: a pack's files (read-only, copied out as they are read) and the files
 * given and written. */
function memoryIo(packBytes, files) {
  const pack = openPack(packBytes);
  const own = new Map(files.map((f) => [f.path, f.bytes]));
  const all = () => [...pack.files.keys(), ...own.keys()];
  return {
    own,
    exists: async (p) => own.has(p) || pack.files.has(p) || all().some((f) => f.startsWith(p + '/')),
    readFile: async (p) => {
      if (own.has(p)) return own.get(p);
      const at = pack.files.get(p);
      if (!at) throw new Error(`build: no file ${p}`);
      return pack.bytes.slice(at[0], at[0] + at[1]);
    },
    writeFile: async (p, b) => { own.set(p, b); },
    mkdir: async () => {},
    list: async (d) => [...new Set(all().filter((f) => f.startsWith(d + '/')).map((f) => f.slice(d.length + 1)))],
  };
}

/**
 * options: {
 *   toolchain: { csc, il2native, framework (a pack of il2native's framework under /fw), packages (a pack of the restored
 *     packages folder under /packages) }: URLs,
 *   project: the .csproj's path (absolute, with '/'), files: [{ path, bytes }] (the project's own files), properties: { name:
 *   value } (global properties, as -p:),
 *   il2nativeArgs: [string] (after the input and -o, such as --no-threads), processors (default 1: the self-hosted tools
 *   run their passes in order), onOutput(text, isError), onStep(name) }.
 * Resolves with { exit, module (Uint8Array, or null), files: Map(name -> Uint8Array) (what il2native wrote beside the
 * module, such as web.glue.mjs), dll, ms: { plan, csc, il2native, total }, steps: [{ name, exit, ms, downloads, pages }] }.
 */
export async function buildInPage(options) {
  const t0 = performance.now();
  const say = (text, isError) => options.onOutput?.(text, isError);
  const step = (name) => options.onStep?.(name);
  const tc = options.toolchain;
  step('restore');
  const packagesBytes = new Uint8Array(await (await fetch(tc.packages)).arrayBuffer());
  const io = memoryIo(packagesBytes, options.files);
  const offline = async (url) => { throw new Error(`build: the page restores no package from a feed (${url}): the packages pack lacks one`); };
  const plan = await planBuild(options.project, {
    io, fetch: offline, packagesRoot: PACKAGES, writeLock: false, properties: options.properties, log: (s) => say(s + '\n', false),
  });
  const t1 = performance.now();
  const steps = [];
  const processors = options.processors ?? 1;
  const env = { IL2NATIVE_PROCESSORS: String(processors) };
  // the files a tool sees beyond the packs: the project's own and what the plan wrote (generated sources)
  const ownFiles = () => [...io.own].map(([path, bytes]) => ({ path, bytes }));

  step('csc');
  const objDll = `${plan.obj}/${plan.name}.dll`;
  const c = await runModule({ module: tc.csc, packs: [tc.packages], files: ownFiles(), args: plan.cscArgs(objDll), env, processors, onOutput: say });
  steps.push({ name: 'csc', exit: c.exit, ms: c.ms, downloads: c.downloads, pages: c.pages });
  const dll = c.files.get(objDll);
  const t2 = performance.now();
  if (c.exit !== 0 || !dll) return { exit: c.exit || 1, module: null, files: new Map(), dll: null, ms: { plan: t1 - t0, csc: t2 - t1, il2native: 0, total: t2 - t0 }, steps };

  step('il2native');
  const out = `/out/${plan.name}.wasm`;
  const inputs = [{ path: plan.dll, bytes: dll }, { path: '/out/.keep', bytes: new Uint8Array(0) }];
  for (const f of plan.runtimeFiles) inputs.push({ path: `${plan.binDir}/${f.name}`, bytes: await io.readFile(f.from) });
  const i = await runModule({
    module: tc.il2native, packs: [tc.framework], files: inputs,
    args: [plan.dll, '-o', out, '--framework', FRAMEWORK, ...(plan.il2nativeArgs ?? []), ...(options.il2nativeArgs ?? [])], env, processors, onOutput: say,
  });
  steps.push({ name: 'il2native', exit: i.exit, ms: i.ms, downloads: i.downloads, pages: i.pages });
  const t3 = performance.now();
  const files = new Map();
  for (const [p, b] of i.files) if (p.startsWith('/out/') && p !== out && p !== '/out/.keep') files.set(p.slice(5), b);
  return { exit: i.exit, module: i.files.get(out) ?? null, files, dll, ms: { plan: t1 - t0, csc: t2 - t1, il2native: t3 - t2, total: t3 - t0 }, steps };
}
