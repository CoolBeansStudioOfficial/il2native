// node tools/web-checks.mjs
// The web stack's checks, one after another (CI's workflow web.yml runs this; it needs the compiler and the framework
// built, and Playwright's Chromium for the browser checks: require('playwright')):
//   - tools/host-imports-check.mjs (host imports, threaded and on a page's thread);
//   - tools/page-check.mjs (a module with one thread driven by a page's event loop, in Chromium);
//   - tools/web-bindings-check.mjs (the web bindings against a fake web, shipped, checked, page, determinism);
//   - tools/web-bindings-page-check.mjs (the web bindings' glue against the real DOM, WebGL and fetch, in Chromium);
//   - tools/web-net-check.mjs on f240 (threaded and with one thread) and f241 (threaded), built here.
// Exit code 0 when every check passes; each check's own output is printed as it runs.
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { tmpdir } from 'node:os';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const tests = join(root, 'tests', 'Il2Native.IL.Tests', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'Il2Native.IL.Tests.exe' : 'Il2Native.IL.Tests');
const failed = [];

function run(name, file, args, env) {
  console.log(`== ${name}`);
  const start = Date.now();
  const r = spawnSync(file, args, { cwd: root, stdio: 'inherit', env: { ...process.env, ...env } });
  const ok = r.status === 0;
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${name} (${((Date.now() - start) / 1000).toFixed(0)} s${ok ? '' : `, exit ${r.status ?? r.signal ?? r.error}`})`);
  if (!ok) failed.push(name);
  return ok;
}

for (const check of ['host-imports-check', 'page-check', 'web-bindings-check', 'web-bindings-page-check'])
  run(check, process.execPath, [join(root, 'tools', `${check}.mjs`)]);

const dir = mkdtempSync(join(tmpdir(), 'il2native-web-checks-'));
const programs = join(root, 'tests', 'Il2Native.IL.Tests', 'FrameworkPrograms');
const framework = join(root, 'artifacts', 'framework');
const modules = [
  ['f240_http_client', 'f240.wasm', {}],
  ['f240_http_client', 'f240-one-thread.wasm', { IL2NATIVE_NO_THREADS: '1' }],
  ['f241_websocket_client', 'f241.wasm', {}],
];
let built = true;
for (const [program, out, env] of modules)
  built = run(`build ${out}`, tests, ['framework', framework, join(programs, `${program}.cs`), join(dir, out)], env) && built;
if (built) run('web-net-check', process.execPath, [join(root, 'tools', 'web-net-check.mjs'), ...modules.map(([, out]) => join(dir, out))]);
rmSync(dir, { recursive: true, force: true });

console.log(failed.length ? `web-checks: ${failed.length} failed: ${failed.join(', ')}` : 'web-checks: all passed');
process.exit(failed.length ? 1 : 0);
