// SPEC 11.2 with worker threads (docs/SNAPSHOT.md): StateCheck/ThreadGame.cs built with state exports. A worker counts its
// turns; the host parks it at a safe point, keeps the state, lets it go on, and puts the state back into an instance that
// never ran, where a new worker goes on from the count.
//   node state-check-threads.mjs game.wasm
// Prints one "ok ..." or "FAIL ..." line per check; exits 1 when one failed.
import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
const state = await import('file://' + join(root, 'host', 'state.mjs').replace(/\\/g, '/'));
const bytes = readFileSync(process.argv[2]);
let failed = 0;
const check = (what, bad) => { if (bad) { failed++; console.log(`FAIL ${what}: ${bad}`); } else console.log(`ok ${what}`); };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const out = { write: (s) => { process.stdout.write(s); }, error: (type, message) => { console.log(`Unhandled exception. ${type}: ${message}`); failed++; } };
const until = async (what, f, ms = 10000) => { const end = performance.now() + ms; while (!f()) { if (performance.now() > end) return `${what}: timed out`; await sleep(2); } return null; };

const a = await state.makeInstance(bytes, out);
a.exports.init();
a.exports.start();
check('the worker runs', await until('ticks', () => a.exports.ticks() >= 20));
check('the worker is counted in', a.exports.il2native_workers() === 1 ? null : 'workers ' + a.exports.il2native_workers());

// parked: the worker stands still
check('park brings the worker to a safe point', state.park(a, 5000) ? null : 'timed out');
check('the one worker is parked', a.exports.il2native_parked() === 1 ? null : 'parked ' + a.exports.il2native_parked());
const t1 = a.exports.ticks();
await sleep(60);
check('a parked worker does not run', a.exports.ticks() === t1 ? null : `ticks ${t1} then ${a.exports.ticks()}`);
const d1 = a.exports.digest();
const s0 = state.captureState(a);
check('a capture twice in a row is the same state', state.sameState(s0, state.captureState(a)));
state.unpark(a);
check('an unparked worker goes on', await until('ticks', () => a.exports.ticks() > t1 + 10));

// parked again, later
check('park again', state.park(a, 5000) ? null : 'timed out');
const t2 = a.exports.ticks();
const d2 = a.exports.digest();
const s1 = state.captureState(a);
check('the later state has more turns', t2 > t1 && d2 !== d1 ? null : `ticks ${t1} ${t2} digest ${d1} ${d2}`);
state.unpark(a);
check('the first instance goes on after the second park', await until('ticks', () => a.exports.ticks() > t2 + 10));
a.exports.stop();
// (the host starts workers through one process-wide starter bound to the first instance's memory: the second instance gets its own)
delete globalThis.__il2nativeRing;

// a fresh instance, never initialized, given the first state: no worker, the first state's count and ring; a new worker goes on
const b = await state.makeInstance(bytes, out);
state.restoreState(b, s0);
check('the restored instance has no worker', b.exports.il2native_workers() === 0 && b.exports.il2native_parked() === 0 ? null : `workers ${b.exports.il2native_workers()} parked ${b.exports.il2native_parked()}`);
check('the restored instance has the count', b.exports.ticks() === t1 ? null : `ticks ${b.exports.ticks()} want ${t1}`);
check('the restored instance has the ring', b.exports.digest() === d1 ? null : `digest ${b.exports.digest()} want ${d1}`);
check('park with no worker is at once', state.park(b, 1000) ? null : 'timed out');
state.unpark(b);
b.exports.start();
check('a new worker goes on from the count', await until('ticks', () => b.exports.ticks() > t1 + 10));
check('the restored instance counts its worker', b.exports.il2native_workers() === 1 ? null : 'workers ' + b.exports.il2native_workers());
check('park the restored instance\'s worker', state.park(b, 5000) ? null : 'timed out');
state.unpark(b);

b.exports.stop();
process.exit(failed ? 1 : 0);
