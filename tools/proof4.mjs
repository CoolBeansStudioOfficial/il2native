// Proof 4 (SPEC 16): a web page. tests/Web/proof4_page is a program that drives a page through host imports alone (Web API
// bindings); the page builds it in the browser with the self-hosted toolchain (Roslyn and il2native compiled to
// WebAssembly: host/web/build-in-page.mjs) and runs the module on its own thread with no runtime.
//   node tools/proof4.mjs site [--csc csc.wasm --il2native il2native.wasm]
//        tests/out/proof4/site: the page, the browser host, the program's sources (sources.json), the packages pack (the
//        framework's reference pack restored from nuget.org: host/project.mjs), il2native's framework as a pack, the
//        toolchain's two modules when given, and proof4.wasm, the module the .NET-hosted il2native builds (the reference)
//   node tools/proof4.mjs check [--module] [--timeout s] [--shot page.png] [--headed]
//        server + headless Chromium (Playwright): the page builds the program (--module: runs proof4.wasm instead), the
//        program's content must appear, three clicks must add three items, the timer must tick and the fetch must be
//        summed. Reports the build's times in the browser and whether its module has the reference's bytes.
//   node tools/proof4.mjs serve [--port n]   the site for a browser; stays up
import { cpSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';
import { planBuild } from '../host/project.mjs';
import { makePack } from '../host/web/vfs.mjs';
import { serve } from '../host/web/server.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const source = join(root, 'tests', 'Web', 'proof4_page');
const out = join(root, 'tests', 'out', 'proof4');
const site = join(out, 'site');
const name = 'Proof4Page';
const vdir = `/src/${name}`; // (the project's place as the page's tools see it)
const args = process.argv.slice(2);
const opt = (n) => { const i = args.indexOf(n); return i >= 0 ? args[i + 1] : null; };
const flag = (n) => args.includes(n);
const cli = join(root, 'src', 'Il2Native.Cli', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'il2native.exe' : 'il2native');
const kb = (n) => `${n.toLocaleString('en-US')} bytes`;

/** The project's own files: its directory's, and Interop.cs (the bindings' attributes) beside them. */
function projectFiles() {
  const files = [];
  for (const f of readdirSync(source)) if (/\.(cs|csproj)$/.test(f)) files.push({ name: f, bytes: readFileSync(join(source, f)) });
  files.push({ name: 'Interop.cs', bytes: readFileSync(join(root, 'src', 'Il2Native.Interop', 'Interop.cs')) });
  return files;
}

/** Every file under a directory: [{ rel, full }]. */
function walk(dir, skip = () => false) {
  const r = [];
  for (const e of readdirSync(dir, { recursive: true, withFileTypes: true })) {
    if (!e.isFile()) continue;
    const full = join(e.parentPath ?? e.path, e.name), rel = relative(dir, full).replaceAll('\\', '/');
    if (!skip(rel)) r.push({ rel, full });
  }
  return r;
}

async function makeSite() {
  rmSync(site, { recursive: true, force: true });
  mkdirSync(join(site, 'toolchain'), { recursive: true });
  // the project, as the reference build and the page see it
  const project = join(out, 'project');
  rmSync(project, { recursive: true, force: true });
  mkdirSync(project, { recursive: true });
  const files = projectFiles();
  for (const f of files) writeFileSync(join(project, f.name), f.bytes);
  mkdirSync(join(site, 'src'), { recursive: true });
  for (const f of files) writeFileSync(join(site, 'src', f.name), f.bytes);

  // the restore, in Node (as the page will plan it, over a packages folder): the reference pack from nuget.org
  const packages = join(out, 'packages');
  const vpath = (p) => (process.platform === 'win32' ? '/' + resolve(p).slice(3).replaceAll('\\', '/') : resolve(p));
  const real = (v) => (process.platform === 'win32' ? resolve('/').slice(0, 3) + v.slice(1) : v);
  const io = {
    exists: async (p) => existsSync(real(p)),
    readFile: async (p) => new Uint8Array(readFileSync(real(p))),
    writeFile: async (p, b) => { mkdirSync(dirname(real(p)), { recursive: true }); writeFileSync(real(p), b); },
    mkdir: async (p) => mkdirSync(real(p), { recursive: true }),
    list: async (d) => walk(real(d)).map((f) => f.rel),
  };
  const t0 = performance.now();
  const plan = await planBuild(vpath(join(project, `${name}.csproj`)), { io, packagesRoot: vpath(packages), writeLock: false, log: (s) => console.log(`site: ${s}`) });
  console.log(`site: restored in ${((performance.now() - t0) / 1000).toFixed(1)} s`);
  // the packages pack: the folders the plan uses (the reference pack, and each package's), without the XML docs
  const used = [plan.references[0].replace(/\/ref\/[^/]+$/, ''), ...plan.packages.map((g) => g.dir)];
  const packed = [];
  for (const d of used)
    for (const f of walk(real(d), (rel) => rel.endsWith('.xml') && !rel.endsWith('.nuspec')))
      packed.push({ path: '/packages/' + relative(packages, f.full).replaceAll('\\', '/'), bytes: readFileSync(f.full) });
  writeFileSync(join(site, 'toolchain', 'packages.pack'), makePack(packed));
  // il2native's framework, as the self-hosted il2native reads it (--framework /fw)
  const fw = join(root, 'artifacts', 'framework');
  writeFileSync(join(site, 'toolchain', 'framework.pack'), makePack(walk(fw).map((f) => ({ path: '/fw/' + f.rel, bytes: readFileSync(f.full) }))));
  for (const p of ['packages.pack', 'framework.pack']) console.log(`site: toolchain/${p} ${kb(statSync(join(site, 'toolchain', p)).size)}`);
  // the toolchain's modules, when given
  for (const [flagName, file] of [['--csc', 'csc.wasm'], ['--il2native', 'il2native.wasm']]) {
    const f = opt(flagName);
    if (f) { cpSync(resolve(f), join(site, 'toolchain', file)); console.log(`site: toolchain/${file} ${kb(statSync(resolve(f)).size)}`); }
  }
  if (!opt('--csc') || !opt('--il2native')) console.log('site: no toolchain modules given (--csc, --il2native): the page can run only the reference module (?module=proof4.wasm)');
  // the reference: the module the .NET-hosted il2native builds from the same project
  const c = spawnSync(cli, [project, '-o', join(site, 'proof4.wasm'), '--no-threads'], { encoding: 'utf8' });
  if (c.status !== 0) throw new Error(`the reference build failed:\n${c.stdout}${c.stderr}`);
  console.log(`site: proof4.wasm (the .NET-hosted build) ${kb(statSync(join(site, 'proof4.wasm')).size)}`);
  // the page and the browser host
  cpSync(join(source, 'web'), site, { recursive: true });
  for (const f of readdirSync(join(root, 'host'))) if (f.endsWith('.mjs')) cpSync(join(root, 'host', f), join(site, 'host', f));
  cpSync(join(root, 'host', 'web'), join(site, 'host', 'web'), { recursive: true });
  writeFileSync(join(site, 'sources.json'), JSON.stringify({
    project: `${vdir}/${name}.csproj`,
    sources: files.map((f) => ({ path: `${vdir}/${f.name}`, url: `src/${f.name}` })),
    toolchain: { csc: 'toolchain/csc.wasm', il2native: 'toolchain/il2native.wasm', framework: 'toolchain/framework.pack', packages: 'toolchain/packages.pack' },
    il2nativeArgs: ['--no-threads'],
  }, null, 2));
  console.log(`site: ${site}`);
}

async function check() {
  const useModule = flag('--module');
  if (!useModule && (!existsSync(join(site, 'toolchain', 'csc.wasm')) || !existsSync(join(site, 'toolchain', 'il2native.wasm'))))
    throw new Error('the site has no toolchain modules: node tools/proof4.mjs site --csc csc.wasm --il2native il2native.wasm (or check --module)');
  const timeout = (+(opt('--timeout') ?? 3600)) * 1000;
  const { chromium } = createRequire(import.meta.url)('playwright');
  const { server, url } = await serve(site, 0);
  const browser = await chromium.launch({ headless: !flag('--headed') });
  let bad = 0;
  const fail = (s) => { console.log(`check: FAIL ${s}`); bad++; };
  try {
    const page = await browser.newPage();
    page.on('pageerror', (e) => fail(`page error: ${e.message}`));
    const t0 = Date.now();
    await page.goto(url + 'index.html' + (useModule ? '?module=proof4.wasm' : ''));
    await page.waitForFunction(() => /^(running:|failed|Main ended)/.test(window.proof4?.state ?? ''), null, { timeout, polling: 1000 });
    const r = await page.evaluate(() => ({ ...window.proof4, module: undefined, moduleBytes: window.proof4.module ? btoa(String.fromCharCode(...window.proof4.module)) : null }));
    if (r.error) { fail(`the page: ${r.error}`); console.log(r.output); return; }
    if (r.build) {
      const s = (ms) => (ms / 1000).toFixed(1) + ' s';
      console.log(`check: built in the browser: ${kb(r.build.bytes)} in ${s(r.build.ms.total)} (restore plan ${s(r.build.ms.plan)}, csc ${s(r.build.ms.csc)}, il2native ${s(r.build.ms.il2native)})`);
      for (const st of r.build.steps) console.log(`check:   ${st.name}: exit ${st.exit}, downloads ${s(st.ms.download)}, compiling its module ${s(st.ms.compile)}, run ${s(st.ms.run)}, memory ${(st.pages * 65536 / 1048576).toFixed(0)} MB`);
      const ref = readFileSync(join(site, 'proof4.wasm'));
      console.log(`check: the module built in the browser ${Buffer.from(r.moduleBytes, 'base64').equals(ref) ? 'has the same bytes as' : 'differs from'} the .NET-hosted build`);
    }
    if (r.exit !== 0) fail(`Main returned ${r.exit}`);
    await page.waitForSelector('#app[data-state=ready]', { timeout: 30000 });
    const text = async (sel) => (await page.textContent(sel))?.trim();
    const expect = async (sel, want) => { const got = await text(sel); if (got !== want) fail(`${sel}: "${got}", expected "${want}"`); else console.log(`check: ${sel}: ${got}`); };
    await expect('#title', 'A page made by C#');
    await expect('#count', 'items: 0');
    await expect('#data', 'data: 8 numbers, sum 31, max 9');
    for (let i = 0; i < 3; i++) await page.click('#add');
    await expect('#count', 'items: 3');
    await expect('#item1', 'item 1: fib 55, sum so far 1');
    await expect('#item2', 'item 2: fib 89, sum so far 3');
    await expect('#item3', 'item 3: fib 144, sum so far 6');
    await page.waitForFunction(() => document.querySelector('#ticks')?.textContent === 'ticks: 3', null, { timeout: 10000 }).catch(() => {});
    await expect('#ticks', 'ticks: 3');
    if (!r.output.includes('ready')) fail(`the program's output: ${JSON.stringify(r.output.slice(-400))}`);
    if (opt('--shot')) await page.screenshot({ path: resolve(opt('--shot')), fullPage: true });
    console.log(`check: ${Math.round((Date.now() - t0) / 1000)} s in the page`);
  } finally {
    await browser.close();
    server.close();
  }
  console.log(bad ? `check: ${bad} failed` : `check: the page ${useModule ? 'ran the reference module' : 'built the program in the browser and ran it'}: all as expected`);
  process.exit(bad ? 1 : 0);
}

const cmd = args[0];
if (cmd === 'site') await makeSite();
else if (cmd === 'check') await check();
else if (cmd === 'serve') { const { url } = await serve(site, +(opt('--port') ?? 8086)); console.log(`proof 4's site: ${url}index.html`); }
else { console.error('usage: node tools/proof4.mjs site [--csc f --il2native f] | check [--module] [--timeout s] [--shot f] | serve [--port n]'); process.exit(2); }
