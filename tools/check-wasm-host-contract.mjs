// The shipped entry points must not mistake resident metadata for the legacy startup ABI.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, unlinkSync, rmdirSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkAbi } from '../host/engine.mjs';
import { makeInstance } from '../host/state.mjs';
import { runOnPage } from '../host/web/run-page.mjs';
import { runModule } from '../host/web/run-module.mjs';

const head = [0, 97, 115, 109, 1, 0, 0, 0];
const enc = new TextEncoder();
const section = (name, data) => {
  const bytes = [...enc.encode(name)];
  const payload = [bytes.length, ...bytes, ...data];
  assert(payload.length < 128);
  return [0, payload.length, ...payload];
};
const contract = (width, required, used) => section('il2native', [1, 1, width, required, used]);
const fixture = (...parts) => Uint8Array.from([...head, ...parts.flat()]);
const legacy = (abi, ...parts) => fixture(section('il2native.version', enc.encode('il2native 1.0\nabi ' + abi + '\n')), ...parts);
const mod = bytes => new WebAssembly.Module(bytes);
const requiresEh = fixture(contract(32, 4, 0));
assert.doesNotThrow(() => checkAbi(mod(legacy(1, section('il2native', [255]))))); // an ordinary old user section
assert.doesNotThrow(() => checkAbi(mod(fixture())));
assert.throws(() => checkAbi(mod(legacy(9))), /this host understands il2native ABI 1/);
assert.throws(() => checkAbi(mod(fixture(contract(32, 0, 0), contract(32, 0, 0)))), /Unknown resident ABI or feature contract/);
assert.throws(() => checkAbi(mod(fixture(contract(32, 0, 2)))), /Unknown resident ABI or feature contract/);
assert.throws(() => checkAbi(mod(fixture(contract(32, 0, 0)))), /does not support the resident startup ABI/);
assert.throws(() => checkAbi(mod(fixture(contract(64, 1, 1)))), /does not support wasm64 addresses/);

const unavailable = /Resident module requires unsupported exnref exception handling/;
assert.throws(() => checkAbi(mod(requiresEh)), unavailable);
await assert.rejects(makeInstance(requiresEh, {}), unavailable);
globalThis.location = new URL('https://example.invalid/');
const url = 'data:application/wasm;base64,' + Buffer.from(requiresEh).toString('base64');
await assert.rejects(runOnPage({ module: url, bytes: requiresEh }), unavailable);
await assert.rejects(runModule({ module: url }), unavailable);

const temp = mkdtempSync(join(tmpdir(), 'il2native-wasm-contract-'));
const file = join(temp, 'fixture.wasm');
writeFileSync(file, requiresEh);
try {
  const runner = fileURLToPath(new URL('../host/run.mjs', import.meta.url));
  const result = spawnSync(process.execPath, ['--no-experimental-wasm-exnref', runner, file],
    { encoding: 'utf8', timeout: 10000 });
  assert.ifError(result.error);
  assert.equal(result.status, 1, result.stderr);
  assert.equal(result.stdout, '');
  assert.match(result.stderr, unavailable);
} finally {
  unlinkSync(file);
  rmdirSync(temp);
}
console.log('Shipped Node, snapshot, page and worker-launch hosts reject incompatible WASM contracts');
