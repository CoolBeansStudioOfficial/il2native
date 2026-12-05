# Hosts

An il2wasm module imports its memory (`env.memory`, shared when it has threads) and the `il2wasm.*` functions
(`engine.mjs` lists them). These are the hosts in this repository:

| Host | Files | What it gives a module |
|---|---|---|
| Node | `run.mjs` (entry), `engine.mjs`, `fs.mjs`, `http.mjs` + `io.mjs`, `spawner.mjs` + `worker.mjs` | console, time, files (a directory of the machine as `/`), HTTP, threads |
| Browser | `web/run-module.mjs` (page), `web/module-worker.mjs`, `web/il2wasm-web.mjs`, `web/vfs.mjs`, `web/server.mjs` | console, time, files in memory (packs), threads from a fixed pool; no HTTP yet |
| Browser page's main thread | `web/run-page.mjs`, `web/il2wasm-web.mjs` | a module with one thread driven by the page's event loop (below); console, time, the packages' host imports |
| Godot | `godot-bridge.mjs` with `godot-replay.mjs` (no engine) or `web/godot-web.mjs` (stock web export) | the `godot.*` imports (GodotSharp's `NativeFuncs`) |

## Threads: never start a thread from a busy worker

A thread of a module is a worker running a new instance of the module on the shared memory. A worker (Node's or a
browser's) is only started by an event loop that gets control back, and a thread of the module never gives its loop
back: it runs the module until it ends, and blocks in `memory.atomic.wait` when the module waits. So a worker that a
module's thread starts itself may never start, and the thread that waits for it (a lock, a join, PLINQ's
producers) waits forever. The self-hosted compiler on 12 threads hung that way.

Every embedder must therefore start the module's threads from a worker that runs none of the module:

- Node: `spawner.mjs`, a worker of the main thread whose loop only takes requests from a ring in shared memory and
  starts workers (`worker.mjs`), keeping one ready. Any thread asks it (`thread_spawn` in `engine.mjs`).
- Browser: `web/run-module.mjs` makes a fixed pool of workers (16 by default, `pool`) before the module runs; a
  `thread_spawn` takes a free one through the control block (`web/module-worker.mjs`). When all are busy the spawn
  fails with a message naming the pool's size: give the page a bigger `pool`, or tell the module fewer cores
  (`processors`: .NET's thread pool, PLINQ and Roslyn's concurrent build follow `Environment.ProcessorCount`).

The page's own thread must not block either: a module run on it, such as a Godot game in the web export without
threads, is told so (`mainCanBlock: false`, the import `main_can_block`), and `web/il2wasm-web.mjs` without a pool
starts no threads for it (`thread_spawn` fails with `NotSupportedException`).

## A page's main thread: the host's event loop drives the module

A module with one thread (`il2wasm --no-threads`, `Il2WasmNoThreads`, `IL2WASM_NO_THREADS=1`) on a host whose main thread
must not block (`main_can_block` answers 0) runs as .NET's single-threaded browser build does: the host's own event loop
drives it (`src/Il2Wasm/Upstream/System.Private.CoreLib/Boundary/EventLoop.cs`). This is how a web framework's page runs
its C# (its Web API bindings are `[WasmImportLinkage]` host imports, its events `[UnmanagedCallersOnly]` exports:
docs/PACKAGES.md). On a host whose main thread may block (Node) the same module runs its timers and its pool's work
inside its waits instead, and a module with threads keeps its timer thread, workers and pump: neither changes.

The protocol, beyond the imports every host gives (`engine.mjs` lists them):

| Direction | Name | Meaning |
|---|---|---|
| import | `schedule_timer(ms)` | call `il2wasm_timers` after `ms` milliseconds, in place of the call asked for before (one at a time: TimerQueue.Browser's `ReplaceNextTimer`) |
| export | `il2wasm_timers()` | fires the due timers on this call (as TimerQueue.Browser's `TimerHandler`) and asks for the next |
| import | `schedule_work()` | call `il2wasm_work` soon from the loop, as a macrotask (`setTimeout(…, 0)`, as .NET's browser runtime schedules its background job); asked again only after that call |
| export | `il2wasm_work()` | runs the thread pool's queue: task continuations, `Task.Run`, `ThreadPool.QueueUserWorkItem` (ThreadPool.Browser's `BackgroundJobHandler`; it yields after 30 ms and asks again) |
| export | `il2wasm_host_complete(op, result, messageLength)` | a host operation (`HostOps.cs`: fetch) has ended. `messageLength` -1: it succeeded with `result`; otherwise it failed, and the runtime reads the message (UTF-16, `messageLength` chars) at once through the import `host_completion_message(op, buffer, length)` and faults the task with `HostOperationException`. A completion for an operation that is not pending is ignored. Call it from the loop, never inside a call into the module. This replaces the pump thread's `host_next_completion`. |
| import | `main_async()` | `Main` is async: `main` returns at the first `await` that does not complete at once (its result is no exit code) |
| import | `main_finished(exitCode)` | the async `Main`'s task has ended with this exit code (an `int` result, else `Environment.ExitCode`). An exception that ended it was reported first through `report_exception`, as for a synchronous `Main`. |

Every export may be called from the loop at any time after `main` (a package's events, these three). Each runs with the
whole runtime: an exception that escapes it is reported through `report_exception`, and its heap state stays as .NET's
would. What it queues (a `TaskCompletionSource` it completes, with continuations to run) runs from the host's next
`il2wasm_work`, not inside the export.

**Waits.** `RuntimeFeature.IsMultithreadingSupported` is false, so .NET 11's own single-threaded paths apply: a wait that
would block throws `PlatformNotSupportedException` ("Operation is not supported on this platform.": `Task.Wait`, `Result`
and `GetAwaiter().GetResult()` on a task not done, `Task.WaitAll`, `Task.WaitAny`, `ManualResetEventSlim.Wait`,
`SemaphoreSlim.Wait`, `Monitor.Wait`, `Thread.Start`, `ThreadPool.RegisterWaitForSingleObject`); a wait with a timeout of
0 answers at once; a wait on what is already done returns. What still waits (`Thread.Sleep`, a `WaitHandle`) holds the
page for its time and runs nothing meanwhile (no timer fires during a `Thread.Sleep`), as the browser build's does; a
wait for what only the loop could bring never ends, as there. `Environment.ProcessorCount` is 1, the pool reports one
thread. The compiler's IL2W4001 notice marks the waits it sees on the main thread.

**The end.** The program ends when its host ends the instance; nothing in the program ends it (`Environment.Exit` is not
supported). `host/run.mjs --no-block` ends it when nothing is left to run (Node's loop is empty: no timer, no work, no
host operation pending), or at the first unhandled exception (an exception that escapes `Main`, an async `Main`'s task, an
export, a timer or a work item), after which it calls nothing more, as the process would have ended. A page ends it when
it is done with it (`run-page.mjs`: `end()`), or at an unhandled exception. A timer still pending when `Main` returns keeps
running on a page, as in .NET's browser build (in .NET's console host the process would end). **The exit heap check**
(the end-of-run reports: `IL2WASM_PRINT_LIVE`, the tests' heap report) is made when the host ends the instance, not when
`Main` returns: what is live then must be reachable from the statics, the scheduled timers included (they are held by
the timer queue's statics).

**Hosts.** `host/run.mjs --no-block` emulates the page under Node (the tests: `// no-block` in the IL tests, the page
variant of `tools/host-imports-check.mjs`). `web/run-page.mjs` runs such a module on a real page's main thread
(`runOnPage({ module, args, env, onOutput })` resolves after `main` with its exports, `mainDone` and `end()`), with the
packages' `<module>.imports.mjs` loaded from beside the module; `tools/page-check.mjs` runs the probe's page variant in
Chromium. Another embedder supplies the four imports and calls the three exports the same way
(`web/il2wasm-web.mjs`'s `webImports` with `exports`, `ended`, `onMainAsync` and `onMainFinished`).

## A module's state kept between processes

`IL2WASM_SNAPSHOT=<file> node host/run.mjs module.wasm main -- ...` (`snapshot.mjs`): when the entry has returned 0
the module's memory and mutable globals are written to the file, and a later process puts them back in place of
`init` and calls the entry on them: the second call of the entry in one process, in a new one (SPEC sections 7.2 and
7.6). For the self-hosted compiler its libraries stay parsed and bound from one build to the next, as under `--watch`.
A snapshot is used only while what it was made from is unchanged: the module's bytes, the environment the module is
given, and every path the module asked the file system about while the state was made (size and time of change),
except the paths its command line names and those it wrote, which the entry reads anew on every call. None is taken
of a module that started a thread, has a file open, moved its working directory or used HTTP.
What is written is the memory as the entry left it, so after a large program the snapshot is large;
`IL2WASM_SNAPSHOT_KEEP=1` never writes one that holds again (one made with a small program stays small).
`IL2WASM_SNAPSHOT_WHY=1` says what was done; `tools/snapshot-check.sh` proves each rule; `tools/selfsnap.mjs` compares
the compiler's modules on a snapshot with the .NET-hosted compiler's and times them. `IL2WASM_REPEAT=n` calls the
entry n times in one instance (what an embedder that keeps the module pays for a later call).
