// Proof 5, the step before the engine (node tools/proof5.mjs stub [--module game.wasm] [--panic]): the game's project
// compiled by il2native as it is (its assembly, stock GodotSharp from NuGet, Godot's source generators), run in Node on
// tests/Godot/host/godot-bridge.mjs with the oracle's log replayed (tests/Godot/host/godot-replay.mjs). The module's engine calls must be the
// oracle's, line for line.
import { existsSync, readFileSync, writeFileSync, writeSync } from 'node:fs';
import { join } from 'node:path';
import { root, project, outDir, api, run, frames } from './common.mjs';
import { il2nativeImports, threadImports } from '../../../../host/engine.mjs';
import { startIo } from '../../../../host/http.mjs';
import { memoryLimits } from '../../../../host/web/il2native-web.mjs';
import { GodotBoundary, signatures, comparable } from '../../host/godot-bridge.mjs';
import { ReplayBackend, ReplayMismatch, parseScene, playScene } from '../../host/godot-replay.mjs';

export const ticks = 170; // (the driver's last tick: driver.gd)
export const gameModule = join(outDir, 'game-net.wasm');
export const abiFile = join(outDir, 'godot-abi.json');
// (where `dotnet build` of the project in Release, as il2native builds it, writes the game's assembly and GodotSharp)
export const buildDir = join(project, '.godot', 'mono', 'temp', 'bin', 'Release');

export function compilerExe() {
  for (const c of ['Release', 'Debug']) {
    const p = join(root, 'src', 'Il2Native.Cli', 'bin', c, 'net11.0', process.platform === 'win32' ? 'il2native.exe' : 'il2native');
    if (existsSync(p)) return p;
  }
  throw new Error('no il2native: dotnet build il2native.sln -c Release');
}

/** The game's module: the project as `dotnet build` builds it (the oracle's logger left out: Il2NativeGame), compiled
 * by il2native; then the boundary's tables as the stock GodotSharp.dll of that build has them (tools/GodotAbi). */
export function compileGame(out = gameModule) {
  const t0 = performance.now();
  if (run(compilerExe(), [join(project, 'Proof5.csproj'), '-p:Il2NativeGame=true', '-o', out]) !== 0) throw new Error('il2native failed');
  console.log(`game: compiled by il2native in ${((performance.now() - t0) / 1000).toFixed(1)} s: ${out} (${readFileSync(out).length.toLocaleString('en-US')} bytes)`);
  writeAbi();
}

export function writeAbi() {
  if (run('dotnet', ['run', '--project', join(root, 'tools', 'GodotAbi'), '-c', 'Release', '--', join(buildDir, 'GodotSharp.dll'), abiFile]) !== 0) throw new Error('GodotAbi failed');
}

/** Compares a log with the oracle's: the lines that differ (at most 20), as text; '' when equal. */
export function compareLogs(expected, actual) {
  let text = '', shown = 0;
  for (let i = 0; i < Math.max(expected.length, actual.length) && shown < 20; i++) {
    const x = expected[i] ?? '<missing>', y = actual[i] ?? '<missing>';
    if (comparable(x) !== comparable(y)) { text += `line ${i + 1}: stock «${x}»\n           module «${y}»\n`; shown++; }
  }
  return text;
}

export const readLog = (file) => {
  const lines = (existsSync(file) ? readFileSync(file, 'utf8') : '').replaceAll('\r\n', '\n').split('\n');
  if (lines.at(-1) === '') lines.pop();
  return lines;
};

export async function stub(args) {
  let wasm = null, name = 'oracle-calls.txt';
  for (let i = 0; i < args.length; i++) { if (args[i] === '--module') wasm = args[++i]; else if (args[i] === '--panic') name = 'oracle-calls-panic.txt'; }
  if (!wasm) { compileGame(); wasm = gameModule; }
  if (!existsSync(abiFile)) writeAbi();
  const expected = readLog(join(project, name));
  const bytes = readFileSync(wasm);
  const module = new WebAssembly.Module(bytes);
  const limits = memoryLimits(bytes);
  const memory = new WebAssembly.Memory({ initial: limits.initial, maximum: limits.maximum, shared: true });
  const lines = [];
  let output = '';
  const out = {
    write: (s) => { output += s; writeSync(1, s); },
    error: (type, message, stack) => { process.stderr.write(`Unhandled exception. ${type}: ${message}${stack ? '\n' + stack : ''}\n`); process.exitCode = 3; },
  };
  const backend = new ReplayBackend(expected, parseScene(readFileSync(join(project, 'main.tscn'), 'utf8')), out);
  const bridge = new GodotBoundary(module, signatures(JSON.parse(readFileSync(api, 'utf8'))), backend, { log: (l) => lines.push(l) }, JSON.parse(readFileSync(abiFile, 'utf8')));
  const imports = { env: { memory }, il2native: { ...il2nativeImports(module, () => memory, out), ...threadImports(module, memory, out, () => {}) } };
  startIo(module, memory);
  const instance = new WebAssembly.Instance(module, imports);
  instance.exports.init();
  bridge.attach(instance, memory);
  let failure = '';
  const t0 = performance.now();
  try { playScene(bridge, backend, ticks, frames); }
  catch (e) { failure = e instanceof ReplayMismatch ? `the module's calls leave the oracle's at\n${e.message}\n` : `the run failed: ${e?.stack ?? e}\n`; }
  const ms = performance.now() - t0;
  const log = join(outDir, name.replace('oracle', 'stub'));
  writeFileSync(log, lines.join('\n') + '\n');
  failure ||= compareLogs(expected, lines);
  console.log(`stub: ${wasm} (${readFileSync(wasm).length.toLocaleString('en-US')} bytes): ${lines.length} log lines (${bridge.calls} engine calls) in ${ms.toFixed(0)} ms, the oracle has ${expected.length}; log at ${log}`);
  if (failure) { console.log('stub: FAILED\n' + failure); return 1; }
  console.log('stub: the engine-call log equals the oracle\'s (compared as tests/Godot/host/godot-bridge.mjs comparable() has it)');
  return 0;
}
