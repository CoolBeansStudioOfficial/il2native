// Proof 5, what the page serves (node tools/proof5.mjs web [--module game.wasm] [--no-export]), in tests/out/proof5/site:
//   godot/        the web variant of the project (no C# scripts: each scripted node has il2native_node.gd and its C#
//                 script's path in metadata; the autoload Il2Native is the bridge's engine end), exported for the web
//                 with the stock templates (the build without threads): the stock editor writes the pack, and the
//                 template's files are put beside it here (see the note at that step)
//   toolchain/    the engine's method signatures for the bridge (signatures.json) and stock GodotSharp's boundary
//                 tables (godot-abi.json, tools/GodotAbi). (The self-hosted compiler and its library pack, for the
//                 build in the page, were here for the retired front end; the IL front end has no such step yet.)
//   game.wasm     the game's module, compiled from its project by il2native (check/stub.mjs compileGame), or --module
//   index.html, main.mjs, host/   the page and the browser host
import { cpSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { inflateRawSync } from 'node:zlib';
import { root, project, outDir, version, api, editor, run } from './common.mjs';
import { compileGame, gameModule, abiFile, writeAbi } from './stub.mjs';
import { parseScene } from '../../host/godot-replay.mjs';
import { makeToolchainPacks } from '../../../../tools/site-packs.mjs';
import { signatures } from '../../host/godot-bridge.mjs';

export const site = join(outDir, 'site');
const vpathOf = (p) => (process.platform === 'win32' ? '/' + p.slice(3).replaceAll('\\', '/') : p);
const kb = (n) => `${n.toLocaleString('en-US')} bytes`;

/** The stock export templates' directory (IL2NATIVE_GODOT_TEMPLATES, or the editor's own place for them). */
export function templates() {
  if (process.env.IL2NATIVE_GODOT_TEMPLATES) return process.env.IL2NATIVE_GODOT_TEMPLATES;
  const data = process.platform === 'win32' ? join(process.env.APPDATA ?? '', 'Godot') : process.platform === 'darwin' ? join(process.env.HOME ?? '', 'Library', 'Application Support', 'Godot') : join(process.env.HOME ?? '', '.local', 'share', 'godot');
  return join(data, 'export_templates', version + '.stable.mono');
}

/** A zip archive's files: [[name, bytes]]. */
function unzip(zip) {
  const out = [];
  let end = zip.length - 22;
  while (end >= 0 && zip.readUInt32LE(end) !== 0x06054b50) end--;
  if (end < 0) throw new Error('not a zip archive');
  let at = zip.readUInt32LE(end + 16);
  for (let n = zip.readUInt16LE(end + 10); n > 0; n--) {
    const method = zip.readUInt16LE(at + 10), size = zip.readUInt32LE(at + 20), nameLen = zip.readUInt16LE(at + 28), extra = zip.readUInt16LE(at + 30), comment = zip.readUInt16LE(at + 32), local = zip.readUInt32LE(at + 42);
    const name = zip.subarray(at + 46, at + 46 + nameLen).toString('utf8');
    const data = local + 30 + zip.readUInt16LE(local + 26) + zip.readUInt16LE(local + 28);
    if (!name.endsWith('/')) out.push([name, method === 0 ? zip.subarray(data, data + size) : inflateRawSync(zip.subarray(data, data + size))]);
    at += 46 + nameLen + extra + comment;
  }
  return out;
}

/** The project without C#: where a node had a C# script it has the proxy script and the C# script's path. */
export function webVariant(dir) {
  rmSync(dir, { recursive: true, force: true });
  mkdirSync(dir, { recursive: true });
  let settings = readFileSync(join(project, 'project.godot'), 'utf8').replaceAll('\r\n', '\n');
  settings = settings.replace('PackedStringArray("4.7", "C#")', 'PackedStringArray("4.7")')
    .replace(/\[dotnet\]\n\n[^\[]*/, '')
    .replace('[autoload]\n\n', '[autoload]\n\nIl2Native="*res://il2native_bridge.gd"\n');
  writeFileSync(join(dir, 'project.godot'), settings);
  let scene = readFileSync(join(project, 'main.tscn'), 'utf8').replaceAll('\r\n', '\n');
  const parsed = parseScene(scene);
  let proxied = 0;
  const csharp = new Map([...parsed.ext].filter(([, res]) => res.type === 'Script' && res.path.endsWith('.cs')));
  for (const [id, res] of csharp)
    scene = scene.replace(`[ext_resource type="Script" path="${res.path}" id="${id}"]`, `[ext_resource type="Script" path="res://il2native_node.gd" id="${id}"]`);
  // a scripted node: the script's line, then (as the editor writes a scene) the values of the script's properties.
  // Those go into metadata with the C# script's path: the export keeps of a node only what its class or the script
  // standing there declares.
  const out = [];
  let script = null, values = [];
  const close = () => {
    if (script) {
      out.push(`metadata/il2native_script = "${script}"`);
      if (values.length) out.push(`metadata/il2native_properties = { ${values.map(([k, v]) => `"${k}": ${v}`).join(', ')} }`);
      proxied++;
    }
    script = null; values = [];
  };
  for (const line of scene.split('\n')) {
    let m;
    if (script && (m = /^([\w/]+) = (.*)$/.exec(line)) && !m[1].startsWith('metadata/')) { values.push([m[1], m[2]]); continue; }
    if (script && (line === '' || line.startsWith('['))) close();
    out.push(line);
    if ((m = /^script = ExtResource\("([^"]+)"\)$/.exec(line)) && csharp.has(m[1])) script = csharp.get(m[1]).path;
  }
  close();
  scene = out.join('\n');
  writeFileSync(join(dir, 'main.tscn'), scene);
  for (const f of ['driver.gd', 'icon.svg']) cpSync(join(project, f), join(dir, f));
  for (const f of ['il2native_bridge.gd', 'il2native_node.gd']) cpSync(join(root, 'tests', 'Godot', 'host', 'web', 'godot', f), join(dir, f));
  writeFileSync(join(dir, 'export_presets.cfg'), `[preset.0]

name="Web"
platform="Web"
runnable=true
dedicated_server=false
custom_features=""
export_filter="all_resources"
include_filter=""
exclude_filter=""
export_path=""
patches=PackedStringArray()
encryption_include_filters=""
encryption_exclude_filters=""
seed=0
encrypt_pck=false
encrypt_directory=false
script_export_mode=2

[preset.0.options]

custom_template/debug=""
custom_template/release=""
variant/extensions_support=false
variant/thread_support=false
vram_texture_compression/for_desktop=true
vram_texture_compression/for_mobile=false
html/export_icon=true
html/custom_html_shell=""
html/head_include=""
html/canvas_resize_policy=0
html/focus_canvas_on_start=true
html/experimental_virtual_keyboard=false
progressive_web_app/enabled=false
`);
  return proxied;
}

export async function web(args) {
  const flags = new Set(args);
  mkdirSync(site, { recursive: true });

  // 1. the game's module: the project compiled by il2native (the .NET-hosted compiler), or the one --module names
  const mi = args.indexOf('--module');
  if (mi >= 0) { cpSync(args[mi + 1], join(site, 'game.wasm')); if (!existsSync(abiFile)) writeAbi(); }
  else { compileGame(); cpSync(gameModule, join(site, 'game.wasm')); }
  console.log(`web: game.wasm: ${kb(statSync(join(site, 'game.wasm')).size)}`);

  const toolchain = join(site, 'toolchain');
  mkdirSync(toolchain, { recursive: true });
  // the bridge's table of the engine's methods (what the page needs of extension_api.json), and GodotSharp's tables
  const sigs = Object.fromEntries(signatures(JSON.parse(readFileSync(api, 'utf8'))));
  writeFileSync(join(toolchain, 'signatures.json'), JSON.stringify(sigs));
  cpSync(abiFile, join(toolchain, 'godot-abi.json'));

  // 2. the engine: the project's web variant, exported by the stock editor
  if (!flags.has('--no-export')) {
    const variant = join(outDir, 'webproject');
    const proxied = webVariant(variant);
    const godot = join(site, 'godot');
    rmSync(godot, { recursive: true, force: true });
    mkdirSync(godot, { recursive: true });
    // The stock editor with .NET writes the project's pack for the Web preset but refuses the last step of a web export
    // ("not supported in Godot 4 when using C#/.NET... use a non-C# editor build"), whatever the project holds. That
    // step is: the stock web template's files under the export's name beside the pack, and the page's configuration.
    // So it is done here from the stock template archive (the build without threads).
    run(editor(), ['--headless', '--path', variant, '--import']);
    const status = run(editor(), ['--headless', '--path', variant, '--export-pack', 'Web', join(godot, 'index.pck')]);
    if (!existsSync(join(godot, 'index.pck'))) { console.error(`web: the pack's export failed (the editor exited ${status})`); return 1; }
    // IL2NATIVE_GODOT_WEB_TEMPLATE: the web template archive to use, in place of the stock one where the editor keeps it
    const archive = process.env.IL2NATIVE_GODOT_WEB_TEMPLATE ?? join(templates(), 'web_nothreads_release.zip');
    if (!existsSync(archive)) { console.error('web: no web template at ' + archive); return 1; }
    const template = unzip(readFileSync(archive));
    if (!template.some(([name]) => name === 'godot.wasm') || !template.some(([name]) => name === 'godot.js')) {
      console.error(`web: ${archive} is not a web export template (it has no godot.wasm and godot.js; its first file is ${template[0]?.[0]}). Set IL2NATIVE_GODOT_WEB_TEMPLATE to a web_nothreads_release.zip of Godot ${version}.`);
      return 1;
    }
    for (const [name, bytes] of template) {
      if (name === 'godot.html' || name.includes('service.worker') || name.includes('offline')) continue; // (the page is this proof's own)
      writeFileSync(join(godot, name.replace(/^godot\./, 'index.')), bytes);
    }
    writeFileSync(join(godot, 'template.txt'), archive + '\n');
    // (what the exporter writes into its page as GODOT_CONFIG)
    writeFileSync(join(godot, 'config.json'), JSON.stringify({
      args: [], canvasResizePolicy: 0, emscriptenPoolSize: 0, ensureCrossOriginIsolationHeaders: false, executable: 'index', experimentalVK: false,
      fileSizes: { 'index.pck': statSync(join(godot, 'index.pck')).size, 'index.wasm': statSync(join(godot, 'index.wasm')).size }, focusCanvas: true, gdextensionLibs: [],
    }));
    console.log(`web: godot/: the web variant (${proxied} scripted nodes), the pack by the stock editor, the engine from ${archive}: index.wasm ${kb(statSync(join(godot, 'index.wasm')).size)}, index.pck ${kb(statSync(join(godot, 'index.pck')).size)}`);
  }

  // 3. the toolchain for the build in the page, when its two modules are given (--csc, --il2native): their packs
  // (tools/site-packs.mjs) and the project's own files as the page's build sees them (game/sources.json)
  const ci = args.indexOf('--csc'), ii = args.indexOf('--il2native');
  if (ci >= 0 && ii >= 0) {
    const vdir = '/src/Proof5', properties = { Il2NativeGame: 'true' };
    const plan = await makeToolchainPacks({ projectFile: join(project, 'Proof5.csproj'), packagesDir: join(outDir, 'packages'), frameworkDir: join(root, 'artifacts', 'framework'),
      outDir: toolchain, properties, log: (s) => console.log(`web: ${s}`) });
    cpSync(args[ci + 1], join(toolchain, 'csc.wasm'));
    cpSync(args[ii + 1], join(toolchain, 'il2native.wasm'));
    const game = join(site, 'game');
    rmSync(game, { recursive: true, force: true });
    const own = ['Proof5.csproj', ...plan.sources.filter((f) => f.startsWith(vpathOf(project) + '/') && f.endsWith('.cs')).map((f) => f.slice(vpathOf(project).length + 1)).filter((f) => !f.startsWith('obj/'))]; // (obj/: what the plan writes, written again in the page)
    for (const f of own) { mkdirSync(join(game, 'src', f, '..'), { recursive: true }); cpSync(join(project, f), join(game, 'src', f)); }
    writeFileSync(join(game, 'sources.json'), JSON.stringify({
      project: `${vdir}/Proof5.csproj`, properties,
      sources: own.map((f) => ({ path: `${vdir}/${f}`, url: `game/src/${f}` })),
      toolchain: { csc: 'toolchain/csc.wasm', il2native: 'toolchain/il2native.wasm', framework: 'toolchain/framework.pack', packages: 'toolchain/packages.pack' },
      il2nativeArgs: [],
    }, null, 2));
    for (const f of ['packages.pack', 'framework.pack', 'csc.wasm', 'il2native.wasm']) console.log(`web: toolchain/${f} ${kb(statSync(join(toolchain, f)).size)}`);
    console.log(`web: game/: ${own.length} files of the project for the build in the page`);
  } else console.log('web: no toolchain modules given (--csc, --il2native): the page can play only the module built here (?module=game.wasm)');

  // 4. the page and the browser host
  for (const f of ['index.html', 'main.mjs']) cpSync(join(project, 'web', f), join(site, f));
  for (const f of ['oracle-calls.txt', 'oracle-calls-panic.txt']) cpSync(join(project, f), join(site, f)); // (the page compares with them too)
  rmSync(join(site, 'host'), { recursive: true, force: true });
  mkdirSync(join(site, 'host', 'web'), { recursive: true });
  cpSync(join(root, 'tests', 'Godot', 'host', 'godot-bridge.mjs'), join(site, 'host', 'godot-bridge.mjs'));
  cpSync(join(root, 'host', 'table.mjs'), join(site, 'host', 'table.mjs'));
  for (const f of readdirSync(join(root, 'host', 'web'))) if (f.endsWith('.mjs') && f !== 'server.mjs') cpSync(join(root, 'host', 'web', f), join(site, 'host', 'web', f));
  // (host/web/build-in-page.mjs plans the build with host/project.mjs, which reads packages with host/nuget.mjs)
  for (const f of ['project.mjs', 'nuget.mjs']) cpSync(join(root, 'host', f), join(site, 'host', f));
  cpSync(join(root, 'tests', 'Godot', 'host', 'web', 'godot-web.mjs'), join(site, 'host', 'web', 'godot-web.mjs'));
  console.log(`web: the site is at ${site}; serve it with: node host/web/server.mjs ${relative(root, site)}`);
  return 0;
}
