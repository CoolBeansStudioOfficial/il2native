// Host imports from a package (SPEC 11.1.1): tests/Packages/HostImportProbe uses HostImportLib, whose
// [WasmImportLinkage] P/Invokes import the host's module "page" and whose page.imports.mjs implements it. The probe is
// compiled from its project file, checked and as shipped, run on host/run.mjs, and its output compared with the
// output the JavaScript defines. (No .NET oracle: under .NET the library "page" does not exist.) Then the page variant: built with
// --no-threads and run as on a browser page's main thread (host/run.mjs --no-block), the host's event loop driving it.
//   node tools/host-imports-check.mjs
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { UnhandledExitCode } from '../host/engine.mjs'; // (the exit code of a process an unhandled exception ended, as .NET's)
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const cli = join(root, 'src', 'Il2Native.Cli', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'il2native.exe' : 'il2native');
const expected = 'title: héllo from C#\nadd 42\nevent 3\nevent 4\nevents 7\nmissing: DllNotFoundException\n';
// (the page variant: built with --no-threads, run as on a page's main thread, host/run.mjs --no-block -- page: an export the host
// calls from its own loop completes a TaskCompletionSource an async method awaits after Main has returned; later the host calls the export
// again, the program's runtime whole; an exception that escapes it is reported and ends the program, so the last call does nothing)
const expectedPage = expected + 'awaiting the host\ncompleted from an export: 5\nlast await done\nevent after main 9, events 7\n';
const pageError = 'Unhandled exception. System.InvalidOperationException: from an event after Main';
let bad = 0;
for (const checked of [false, true]) {
  const out = join(root, 'tests', 'out', 'host-imports', checked ? 'checked' : 'shipped', 'probe.wasm');
  const c = spawnSync(cli, [join(root, 'tests', 'Packages', 'HostImportProbe'), '-o', out, ...(checked ? ['--checked'] : [])], { encoding: 'utf8' });
  if (c.status !== 0) { console.error(c.stdout, c.stderr); process.exit(1); }
  // the diagnostic for the library with no WASM build (SPEC 4.1, 9): id, the probe's source line, the library
  if (!/Program\.cs\(\d+,\d+\): warning IL2N1001: P\/Invoke into 'nosuchlib'/.test(c.stderr)) { console.error('no IL2N1001 diagnostic at the source line:\n' + c.stderr); bad++; }
  // the build notice for a blocking wait on the main thread (SPEC 6)
  if (!/Program\.cs\(\d+,\d+\): info IL2N4001: Thread\.Sleep blocks/.test(c.stderr)) { console.error('no IL2N4001 notice:\n' + c.stderr); bad++; }
  // the source map beside the module (SPEC 4.2)
  const map = JSON.parse(readFileSync(out + '.map', 'utf8'));
  if (map.version !== 3 || !map.sources.some((f) => f.endsWith('HostImportProbe/Program.cs')) || map.mappings.length < 8) { console.error('source map:', JSON.stringify(map).slice(0, 300)); bad++; }
  if (!existsSync(join(dirname(out), 'page.imports.mjs'))) { console.error('page.imports.mjs was not copied next to the module'); bad++; }
  const r = spawnSync(process.execPath, [join(root, 'host', 'run.mjs'), out], { encoding: 'utf8' });
  const got = r.stdout.replace(/\r\n/g, '\n');
  // the package's custom section, written as given, and the version section (WasmArtifactSections.cs)
  const mod = new WebAssembly.Module(readFileSync(out));
  const section = (n) => WebAssembly.Module.customSections(mod, n).map((b) => new TextDecoder().decode(b));
  if (section('demo.section').join() !== 'from HostImportLib') { console.error('demo.section:', section('demo.section')); bad++; }
  if (!/^il2native \S+\nabi 1\n$/.test(section('il2native.version').join())) { console.error('il2native.version:', section('il2native.version')); bad++; }
  const ok = r.status === 0 && got === expected;
  console.log(`${checked ? 'checked' : 'shipped'}: ${ok ? 'pass' : 'FAIL'}`);
  if (!ok) { bad++; console.log(got, r.stderr); }
}
for (const checked of [false, true]) {
  const out = join(root, 'tests', 'out', 'host-imports', checked ? 'page-checked' : 'page', 'probe.wasm');
  const c = spawnSync(cli, [join(root, 'tests', 'Packages', 'HostImportProbe'), '-o', out, '--no-threads', ...(checked ? ['--checked'] : [])], { encoding: 'utf8' });
  if (c.status !== 0) { console.error(c.stdout, c.stderr); process.exit(1); }
  const exportsOf = WebAssembly.Module.exports(new WebAssembly.Module(readFileSync(out))).map((e) => e.name);
  for (const x of ['il2native_timers', 'il2native_work', 'il2native_host_complete', 'page_later']) if (!exportsOf.includes(x)) { console.error(`page: no export ${x}`); bad++; }
  const r = spawnSync(process.execPath, [join(root, 'host', 'run.mjs'), out, '--no-block', '--', 'page'], { encoding: 'utf8' });
  const got = r.stdout.replace(/\r\n/g, '\n');
  const ok = (r.status >>> 0) === (UnhandledExitCode >>> 0) && got === expectedPage && r.stderr.startsWith(pageError) && !/event after main 17/.test(got);
  console.log(`page ${checked ? 'checked' : 'shipped'}: ${ok ? 'pass' : 'FAIL'}`);
  if (!ok) { bad++; console.log(`status ${r.status}\n` + got, r.stderr); }
}
process.exit(bad ? 1 : 0);
