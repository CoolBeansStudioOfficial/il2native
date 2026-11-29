// node tools/probe.mjs <project dir> [--checked] [--no-oracle]
// A project run under .NET (the oracle) and compiled by il2wasm-il and run on host/run.mjs; the outputs must be equal.
// The packages probes that need no native library (tests/Packages/JsonProbe, PackagesProbe) without tools/packages.mjs's
// Emscripten step. Everything is written under tests/out/probe.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const args = process.argv.slice(2);
const probe = resolve(args.find((a) => !a.startsWith('--')) ?? '');
const name = basename(probe);
const out = join(root, 'tests', 'out', 'probe', name);
mkdirSync(out, { recursive: true });
const env = { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: '1', DOTNET_ROLL_FORWARD: 'Major', MSBUILDDISABLENODEREUSE: '1', DOTNET_GCHeapHardLimit: process.env.DOTNET_GCHeapHardLimit ?? '0x200000000' };
const run = (cmd, a, o = {}) => spawnSync(cmd, a, { encoding: 'utf8', env, timeout: 1_800_000, maxBuffer: 1 << 28, ...o });
const lines = (t) => t.replaceAll('\r\n', '\n');
const framework = [process.env.IL2WASM_FRAMEWORK, join(root, 'artifacts', 'framework')].find((d) => d && existsSync(join(d, 'System.Private.CoreLib.dll')));
if (!framework) throw new Error('no framework: node tools/build-corelib.mjs');
const b = run('dotnet', ['build', probe, '-c', 'Release', '-nologo', '-v', 'q']);
if (b.status !== 0) { console.error(b.stdout + b.stderr); process.exit(1); }
const dll = join(probe, 'bin', 'Release', 'net8.0', name + '.dll');
const oracle = lines(run('dotnet', [dll]).stdout);
writeFileSync(join(out, 'expected.txt'), oracle);
const cli = ['Release', 'Debug'].map((c) => join(root, 'src', 'Il2Wasm.IL.Cli', 'bin', c, 'net11.0', process.platform === 'win32' ? 'il2wasm-il.exe' : 'il2wasm-il')).find(existsSync);
if (!cli) throw new Error('no il2wasm-il: dotnet build src/Il2Wasm.IL.Cli -c Release');
const wasm = join(out, 'probe.wasm');
const t0 = performance.now();
const c = run(cli, [probe, '--no-build', '-o', wasm, '--framework', framework, ...(args.includes('--checked') ? ['--checked'] : [])]);
const warnings = (c.stderr ?? '').split('\n').filter((l) => l.startsWith('warning:'));
if (c.status !== 0) { console.log(`${name}: il2wasm-il failed (${c.status})\n${c.stdout}\n${c.stderr}`); process.exit(1); }
for (const w of warnings) console.log('  ' + w);
const r = run('node', [join(root, 'host', 'run.mjs'), wasm], { timeout: 300_000 });
const got = lines(r.stdout ?? '');
writeFileSync(join(out, 'output.txt'), got);
const same = got === oracle && r.status === 0;
console.log(`${name}: ${readFileSync(wasm).length} bytes in ${((performance.now() - t0) / 1000).toFixed(1)} s; output ${same ? 'equals' : 'DIFFERS from'} .NET (${oracle.split('\n').length - 1} lines)`);
if (!same) {
  const a = oracle.split('\n'), bb = got.split('\n');
  for (let i = 0, shown = 0; i < Math.max(a.length, bb.length) && shown < 12; i++) if (a[i] !== bb[i]) { console.log(`  line ${i + 1}: .NET <${a[i] ?? ''}>\n          il2wasm <${bb[i] ?? ''}>`); shown++; }
  if (r.stderr) console.log(r.stderr.split('\n').slice(0, 20).join('\n'));
}
process.exit(same ? 0 : 1);
