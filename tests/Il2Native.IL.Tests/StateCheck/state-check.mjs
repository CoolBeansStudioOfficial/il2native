// SPEC 12.2 against a module with state exports: the Arena game (samples/invisible-api/Game) built with
// IL2NATIVE_STATE_EXPORTS, kept and restored with host/state.mjs.
//   node state-check.mjs arena.wasm
// Prints one "ok ..." or "FAIL ..." line per check; exits 1 when one failed.
import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
const state = await import('file://' + join(root, 'host', 'state.mjs').replace(/\\/g, '/'));
const bytes = readFileSync(process.argv[2]);
let failed = 0;
const check = (what, bad) => { if (bad) { failed++; console.log(`FAIL ${what}: ${bad}`); } else console.log(`ok ${what}`); };

let text = '';
const out = { write: (s) => { text += s; }, error: (type, message) => { text += `Unhandled exception. ${type}: ${message}\n`; } };
const take = () => { const t = text; text = ''; return t; };
const fresh = async (init = true) => { const i = await state.makeInstance(bytes, out); if (init) i.exports.init(); return i; };

// the game: a prefix, then the partial run the host runs and discards
const prefix = (x) => { x.join(1); x.join(2); x.join(9); x.input(1, 32); x.input(9, 32); x.input(2, 5); for (let i = 0; i < 3; i++) x.tick(); };
const partial = (x) => { x.input(1, 16); for (let i = 0; i < 4; i++) x.tick(); x.input(1, 17); x.input(2, 40); for (let i = 0; i < 20; i++) x.tick(); x.dump(); };

// a straight run: the prefix, then the partial run
const a = await fresh();
prefix(a.exports); take();
check('the memory in use ends below the memory', a.exports.il2native_state_end ? (stateEnd(a) < a.memory.buffer.byteLength ? null : 'it is all of it') : 'no il2native_state_end export');
function stateEnd(i) { return state.stateEnd(i); }
console.log(`   memory in use ${state.stateEnd(a)} of ${a.memory.buffer.byteLength} bytes`);
const s0 = state.captureState(a);
check('a module with no thread has all its (zero) workers parked', state.park(a) ? null : 'park timed out');
state.unpark(a);
check('a capture twice in a row is the same state', state.sameState(s0, state.captureState(a)));
partial(a.exports);
const straight = take();
check('the partial run printed its dump', straight.includes('tick ') ? null : 'no dump: ' + straight);

// the same instance, restored and run again: the partial run is discarded, and the same run gives the same output
state.restoreState(a, s0);
check('restoring puts back exactly the state captured', state.sameState(s0, state.captureState(a)));
partial(a.exports);
check('the partial run again, on the restored instance, prints what it printed', take() === straight ? null : 'differs');

// another instance of the module, never initialized, given the state
const b = await fresh(false);
state.restoreState(b, s0);
check('a fresh instance restored has the state captured', state.sameState(s0, state.captureState(b)));
partial(b.exports);
check('the partial run on a fresh restored instance prints what it printed', take() === straight ? null : 'differs');

// the state after the run on b equals the one after the run on a (determinism: the same state follows the same run)
check('the state after the same run is the same on both instances', state.sameState(state.captureState(a), state.captureState(b)));

// the state taken after the partial run is the later one: restoring it, and the earlier one, in turn
const s1 = state.captureState(b);
state.restoreState(b, s0);
check('restoring the earlier state after a later one', state.sameState(s0, state.captureState(b)));
state.restoreState(b, s1);
check('restoring the later state after the earlier one', state.sameState(s1, state.captureState(b)));
{
  b.exports.tick(); take();
  const s2 = state.captureState(b);
  state.restoreState(a, s2);
  check('a state taken after a tick, restored on the other instance', state.sameState(s2, state.captureState(a)));
}

// a worker-free park and release leave the state alone
const before = state.captureState(a);
state.park(a); state.unpark(a);
check('parking and releasing change nothing', state.sameState(before, state.captureState(a)));

process.exit(failed ? 1 : 0);
