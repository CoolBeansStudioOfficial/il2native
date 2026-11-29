# Snapshot, restore and partial runs (SPEC 11.2)

A module's whole state is its linear memory and its mutable globals (SPEC 4.6): nothing lives in JavaScript, in
WasmGC objects, or in tables that change after start-up. A host that keeps both can put an instance back where it was,
in the same instance or in a new one that has not run `init`, and run code from there as many times as it likes.

## What the compiler exports

Always: every mutable global the module uses is exported under its own name (`rt.destroy.depth`, `il2wasm.watch`, the
stack pointer...). The memory is the host's (`env.memory`, shared).

With state exports (`IlCompiler.StateExports`, `IL2WASM_STATE_EXPORTS=1`, or a plugin's `PluginContext.ExportState()`;
without them the module is byte for byte the one without), also:

| export | meaning |
|---|---|
| `il2wasm_state_end() -> i32` | the end of the memory in use: the data, the statics, the stack, the heap up to its top (`Rt.HeapUsed`), rounded up to 16. Bytes below it are the state; above it memory is zero. A snapshot costs in proportion to this, not to the memory's size |
| `il2wasm_park_request()` | worker threads park at their next safe point (a flag in memory) |
| `il2wasm_park_release()` | the flag cleared, the parked workers woken |
| `il2wasm_parked() -> i32` | workers parked now |
| `il2wasm_workers() -> i32` | workers alive (the thread runtime counts them in and out with `il2wasm.worker_enter` / `worker_exit`) |
| `il2wasm_park_reset()` | the three words zeroed: after a restore the instance has no worker, whatever the state it was given says |
| `il2wasm_safepoint()` | the safe point: returns at once while no park is requested, else counts the caller in `il2wasm_parked` and waits (`memory.atomic.wait32`) for the release |

## Taking and putting back a state (`host/state.mjs`)

```js
const inst = await makeInstance(bytes, out);  inst.exports.init();
... run ...
park(inst);                     // with threads: every worker at a safe point (true), or the time ran out (false)
const s = captureState(inst);   // memory below il2wasm_state_end (a copy) + every mutable global + the memory's size
unpark(inst);
... run on, then discard it ...
restoreState(inst, s);          // or another instance from makeInstance that has not run init
```

A restore copies the memory in, zeroes whatever the instance used beyond it (a fresh page is zero to the allocator), sets
the globals, and resets the park words. What the host keeps outside the module (open files, a clock, an HTTP request in
flight) is the host's to keep: the module's side of those is in memory and goes back with the rest.

## With threads

A snapshot of live memory with workers running would catch a worker between the stores of one operation. So a host parks
them: `il2wasm_park_request`, then waits until `il2wasm_parked() == il2wasm_workers()`. A worker parks where it calls
`il2wasm_safepoint`; the thread runtime places the calls at the points where a worker's state is whole and which it
reaches often: a blocking wait (`Monitor`, `Join`, `Sleep`), thread start and end, and an allocation's slow path. A worker
in a loop that reaches none of them is not parked; `park` then returns false after its time, and the host decides
(try again, or release and give up the snapshot). A safe point on every loop back edge would make every loop pay for a
rare event and is not made.

The thread runtime places them (`Rt.StateWanted()` is a compile-time constant, 1 only in a build with state exports, so
a build without them has none of this code):

| where | call |
|---|---|
| `Threads.SpawnCore`, before the engine is asked for the thread | `il2wasm.worker_enter` (a worker is counted from its start, so a host that parks waits for one still starting); `worker_exit` again if the start fails |
| `__thread_entry`, after the thread's block is marked finished | `il2wasm.worker_exit` |
| `Threads.Run`, at its start and at the start of its `finally` | `Rt.ParkHere()`: a thread that starts while a park is requested waits for the release; one that ends parks before its blocks go |
| `Threads.SafePoint` and `ParkPoint` (every blocking wait of the thread runtime: `Monitor`, `Join`, `Sleep`, the waits of the queues, a lock's wait) | `Rt.ParkHere()` |
| `Rt.Refill`, the allocator's slow path (a thread's list is empty: a new page or the shared lists), before the heap's lock is taken | `Rt.ParkHere()` |

`Rt.ParkHere()` parks only a worker (never the main thread, which the host stops itself) that does not hold the runtime
lock (a parked holder would stall every other thread's wait for it). A worker parked inside a `lock` still holds it: a state
captured then has that lock held, and after a restore into an instance with no worker nobody releases it, so a host that
restores should capture with the program's own locks free (the program's idle points), as with any state a thread was in the
middle of.

`tests/Il2Wasm.IL.Tests/StateCheck/state-check-threads.mjs` (built from `ThreadGame.cs` with state exports, run by
`PluginChecks`; `IL2WASM_NO_THREAD_STATE=1` skips it): a worker counts turns and fills a ring of arrays; the host parks it
(one worker counted, one parked, no turn while parked), captures, lets it go, parks again, and puts the first state into an
instance that never ran: no worker there, the first state's count and ring, a new worker goes on from the count.

## Test

`tests/Il2Wasm.IL.Tests/PluginChecks.cs` builds the Arena game with state exports and runs
`tests/Il2Wasm.IL.Tests/StateCheck/state-check.mjs`: a prefix of play, a capture, a partial run whose output is kept and
whose state is discarded; the same partial run after a restore on the same instance, and on a fresh instance that never ran
`init`, prints the same; restored states compare equal byte for byte and global for global; parking and releasing change
nothing. `dotnet run --project tests/Il2Wasm.IL.Tests -- plugins`.
