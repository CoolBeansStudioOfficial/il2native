// Host imports from a package (SPEC 6.1, 8.2): tests/Packages/HostImportProbe uses HostImportLib, whose
// [WasmImportLinkage] P/Invokes import the host's module "page" and whose page.imports.mjs implements it. The probe is
// compiled from its project file, checked and as shipped, run on host/run.mjs, and its output compared with the
// output the JavaScript defines. (No .NET oracle: under .NET the library "page" does not exist.)
//   node tools/host-imports-check.mjs
import { existsSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const cli = join(root, 'src', 'Il2Wasm.Cli', 'bin', 'Release', 'net11.0', process.platform === 'win32' ? 'il2wasm.exe' : 'il2wasm');
const expected = 'title: héllo from C#\nadd 42\nevent 3\nevent 4\nevents 7\n';
let bad = 0;
for (const checked of [false, true]) {
  const out = join(root, 'tests', 'out', 'host-imports', checked ? 'checked' : 'shipped', 'probe.wasm');
  const c = spawnSync(cli, [join(root, 'tests', 'Packages', 'HostImportProbe'), '-o', out, ...(checked ? ['--checked'] : [])], { encoding: 'utf8' });
  if (c.status !== 0) { console.error(c.stdout, c.stderr); process.exit(1); }
  if (!existsSync(join(dirname(out), 'page.imports.mjs'))) { console.error('page.imports.mjs was not copied next to the module'); bad++; }
  const r = spawnSync(process.execPath, [join(root, 'host', 'run.mjs'), out], { encoding: 'utf8' });
  const got = r.stdout.replace(/\r\n/g, '\n');
  const ok = r.status === 0 && got === expected;
  console.log(`${checked ? 'checked' : 'shipped'}: ${ok ? 'pass' : 'FAIL'}`);
  if (!ok) { bad++; console.log(got, r.stderr); }
}
process.exit(bad ? 1 : 0);
