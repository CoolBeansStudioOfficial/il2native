// Proof 4's page (SPEC 16): builds the program's C# sources in the browser with the self-hosted toolchain (Roslyn and
// il2native compiled to WebAssembly, in Web Workers: host/web/build-in-page.mjs), then runs the module on this page's own
// thread (host/web/run-page.mjs), where it makes #app's content and handles its events through host imports alone.
// The page's address chooses:
//   ?module=<url>    a module built elsewhere (with its web.glue.mjs beside it), in place of the build in the browser
//   ?processors=<n>  the cores the tools are told they have (default 1)
// What happened is left in window.proof4 ({ state, build, output, exit, error }) for tools/proof4.mjs's check.
import { buildInPage } from './host/web/build-in-page.mjs';
import { runOnPage } from './host/web/run-page.mjs';

const params = new URLSearchParams(location.search);
const result = (window.proof4 = { state: 'starting', build: null, output: '', exit: null, error: null });
const status = (text) => { document.getElementById('status').textContent = text; result.state = text; };
const print = (text) => { result.output += text; const o = document.getElementById('output'); o.textContent += text; };

async function build() {
  status('downloading the program\'s sources');
  const manifest = await (await fetch('sources.json')).json();
  const files = await Promise.all(manifest.sources.map(async (s) => ({ path: s.path, bytes: new Uint8Array(await (await fetch(s.url)).arrayBuffer()) })));
  const r = await buildInPage({
    toolchain: manifest.toolchain, project: manifest.project, files, il2nativeArgs: manifest.il2nativeArgs,
    processors: params.has('processors') ? +params.get('processors') : 1,
    onOutput: (text) => print(text),
    onStep: (name) => status(`building in the browser: ${name}`),
  });
  result.build = { exit: r.exit, bytes: r.module?.length ?? 0, ms: r.ms, steps: r.steps.map((s) => ({ name: s.name, exit: s.exit, ms: s.ms, pages: s.pages, downloads: s.downloads })) };
  if (r.exit !== 0 || !r.module) throw new Error(`the build failed (exit ${r.exit})`);
  result.module = r.module;
  print(`built ${r.module.length} bytes in ${(r.ms.total / 1000).toFixed(1)} s (csc ${(r.ms.csc / 1000).toFixed(1)} s, il2native ${(r.ms.il2native / 1000).toFixed(1)} s)\n`);
  return { bytes: r.module, files: r.files };
}

try {
  const built = params.has('module') ? null : await build();
  status('running');
  const run = await runOnPage({
    module: params.get('module') ?? 'proof4.wasm', bytes: built?.bytes, files: built?.files,
    onOutput: (text, isError) => print((isError ? 'ERR ' : '') + text),
  });
  result.exit = await run.mainDone;
  status(result.exit === 0 ? 'running: Main has returned, the page goes on' : `Main ended with ${result.exit}`);
} catch (e) {
  result.error = String(e?.stack ?? e);
  status('failed: ' + e);
}
