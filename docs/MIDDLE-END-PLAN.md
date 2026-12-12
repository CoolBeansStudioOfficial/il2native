# Middle-end rebuild: execution plan

The design is `docs/SPEC.md` section 2.1. This file is the work order that reaches it. It is deleted when the last phase lands.

Revised 2026-12-12 (third revision): the plan is ordered by compile time. Every task names the seconds it removes,
measured by the **speed** gate, and structural work is in the plan where it removes time or is needed by a task
that does. Section 6 lists the methods taken from other compilers and the task each lands in.

---

## 1. Where the time goes

Measured on the homelab (16 logical cores), cache off, old path, 2026-12-12.

| Program | Methods | Wall | CPU | Scan | Solve | Lower | Late | Low passes | Back end |
|---|---|---|---|---|---|---|---|---|---|
| `f10_string_empty` (hello-sized) | 464 | 3.6 s | | 1.5 s (2 runs) | 0.5 s (2) | 0.3 s | 0.1 s | 0.3 s | 0.3 s |
| `f179_canonical_lookups` | 2,337 | 13.5 s | 17 s | 4.6 s (4) | 2.2 s (4) | 3.5 s (2) | 0.1 s | 1.6 s | 1.2 s |
| `f449_expression_trees_captures` | 19,603 | 71 s | 91 s | 20.5 s (6) | 14.5 s (6) | 21.9 s (3) | 1.8 s | 9.0 s | 4.8 s |

Three causes, in the order of what they cost:

1. **The work is done several times.** `f449` scans 6 times, solves 6 times and lowers 3 times. Done once each,
   its phases add up to about 42 s.
2. **One core does almost all of it.** CPU time is 1.2 times wall time on 16 cores. The engine is serial by default
   (its imports are not thread-safe). Lowering is serial by default, and its parallel mode (`IL2NATIVE_PARALLEL=1`:
   waves and replay) is slower than serial (`f449` lowers in 27 s with it, 22 s without). The low passes are
   parallel per function and still take 9 s. The back end is serial.
3. **The scan evaluates each method about six times.** `f449`'s engine makes 51,609 imports and redoes 64,895 for
   19,603 methods. Each is a full import from IL.

A fourth, for small programs: `f10` spends about 1 s outside every phase (the compiler's own start), and its second
scan run costs 1.1 s for 160 new methods.

**The table above was measured in the tests' host**, which runs the workstation collector with the instrumented JIT
tier. The command line (`src/Il2Native.Cli`) runs the server collector without that tier, and there `f449` pauses
for the collector 2.6 s instead of 12 s. The **speed** gate uses the command line's settings from ME-S on; its first
saved numbers (after the first part of ME-B.1) are the "now" column below.

**Targets** (homelab, cache off; estimates, each checked by the **speed** gate as the phases land):

| Program | Now (2026-12-12) | After phase A (once) | After phase B (all cores) | After phase C (less work) |
|---|---|---|---|---|
| `hello` | 2.2 s | 1.9 s | 1.7 s | 1.0 s |
| `f179` | 7.7 s | 5.5 s | 3 s | 2.5 s |
| `f449` | 50 s | 30 s | 12 s | 9 s |

The cache (`IL2NATIVE_CACHE_DIR`) changes none of these numbers by more than noise today (ME-C.4).

The design the phases reach is SPEC 2.1: scan once, freeze, solve once, lower once. A lowering request for
something unmarked is a build error. No resume, no round, no restart.

Vocabulary:

- **the engine**: `IL/Reach/Dataflow` (nodes: `MethodNode`, `ConstructedNode`, `SlotUseNode`, `RuntimeHelperNode`;
  sources: `MethodSource`, `LoweringNeedsSource`, `ReflectionSource`).
- **a miss**: one `FlowMisses` entry. `IL2NATIVE_DATAFLOW_MISSES=<file>` appends every miss of a compile to a file.
- **a request**: a call in lowering to `FunctionFor`, `VariantFor`, `Constructed`, `DispatchFor`, `Require`,
  `CoreMethod` or `TryCoreMethod`.
- **the old path / the closed path**: the resume loop of `CompileDataflow` (`IL/Lower/Dependencies.cs`) / the
  single pass (`IL2NATIVE_CLOSED=1` until the cutover).

---

## 2. Rules

1. **One worktree, one branch.** All work is on branch `middle-end`, one task at a time, committed there with the
   subject `ME-<id>: <what changed>`. `main` and the owner's checkout are not touched; the owner merges.
2. **Heavy runs are on the homelab** (`ssh homelab`, checkout `C:\Users\Levi\il2native-middle`): every suite, gate
   and timing. Never on the owner's PC. One full-suite run at a time; every compile's heap is capped
   (`DOTNET_GCHeapHardLimit=0x200000000`).
3. **Every task is timed.** Its commit message gives the **speed** gate's numbers before and after. A task that
   misses its number is reported with the reason, not adjusted to look done.
4. **No new switches** beyond the ones a task names, and no old code path kept beside a new one past its task.
5. **Never weaken a test to pass a gate.** A test a task makes meaningless is deleted, and the commit says so.
6. **Runtime behaviour is the same on every platform** for the same source and compiler version. Module bytes may
   change between tasks; within one build they do not depend on the worker count or the machine.
7. **One worker gives the same bytes.** The compiler also runs as WASM in a browser worker (SPEC 14), where there
   may be one thread: every parallel step is a list processed in order when there is one worker, and phases A and C
   are what make that host fast.
8. **Not changed by this plan**: the runtime sources (`src/Il2Native/Upstream`), the type system
   (`src/Il2Native/Core/TypeSystem`). The back end (`src/Il2Native/Wasm`) is changed only to run on all cores (ME-B.1).

---

## 3. Gates

All commands run from the repository root, on the homelab.

| Gate | Command | Passes when |
|---|---|---|
| **build** | `dotnet build il2native.sln -c Release -v q -nologo` | 0 errors |
| **quick** | `node tools/il-tests.mjs --no-build --modes shipped f0 f1 c0 c1 t0 t1 r0 r5 dataflow solver needs reflect split import size borrows groups` | no failure that is not in `tests/out/middle/baseline-fail.txt` |
| **full** | `node tools/il-tests.mjs --modes shipped,checked` | the same, over everything |
| **numbers** | `node tools/middle-gate.mjs compare` | no number of the generated code worse than the baseline beyond its tolerance |
| **speed** | `node tools/middle-gate.mjs speed` (ME-S) | prints wall, CPU and each phase for `hello`, `f10`, `f179`, `bench` and `f449`, best of 3 (`f449`: of 2), cache off and cache on; fails when a wall time is more than 5% above the last saved (`speed-save`) |
| **same-bytes** | `node tools/middle-gate.mjs bytes` | every module of the quick set is byte-identical to the reference (`tests/out/middle/bytes`) |
| **workers** | `node tools/middle-gate.mjs workers` (ME-B) | the quick set's modules are byte-identical with 1 worker and with all cores, three runs each |
| **closed** | `node tools/middle-gate.mjs closed` | no program that compiled closed stops compiling; each module is identical to the old path's, or its tests pass and its size is within 1% |
| **order** | `node tools/middle-gate.mjs order` (after **closed**) | every program of the closed set compiles, passes its tests and lowers the same methods when the method asked for last is lowered first |

- **same-bytes** compares with the old path until the cutover (ME-A.2). After it, and after any task that is
  meant to change bytes, the reference is saved again (`bytes-save`) in that task's commit, with **full** passing.
- **closed** writes `tests/out/middle/closed-groups.txt`: what lowering still asked for, grouped, most programs first.
- A phase ends with **full**, **numbers** and **speed**.

---

## 4. Tasks

### Done

- Phase 0 (baseline, `tools/middle-gate.mjs`, the inventories) and the switch removal, but for batches ME-5.1-07,
  ME-5.1-34 and ME-5.2 (parked: section 5).
- ME-1.1: `IL2NATIVE_CLOSED=1` runs the closed path: the engine may still be resumed before lowering (the plan's
  keys, `ScanRoots`; at most 24 times), lowering runs once, and anything lowering asks for that the engine did not
  mark fails the compile with a list.
- ME-1.4, about 40 groups: 133 of the quick set's 157 programs compile closed (c094af03).
- ME-1.7: the closed path timed. A program the old path never resumes takes the same time; one it resumes is 8 to
  15% faster; `f449` 71 s old, about 55 s closed (it does not compile closed yet). The closed path still scans and
  solves up to 4 times: only ME-A.3 removes that.
- ME-1.8: the **order** gate. Both orders lower the same methods in all 133 programs. 45 modules differ by a
  function or two: the low passes work in function-index order (ME-B.1 fixes the order they see).

### Rules learned (each holds from here)

- **Marking is emitting.** A marked helper's body is compiled: a helper is declared by lowering's exact condition.
- **One function, two callers.** The condition under which lowering needs a thing is one function that the
  declaration and lowering both call.
- **`ScanRoots` is debt.** Its closed-path rules run after the fixed point and each may resume the engine, and a
  resume costs a solve. No rule is added to it for a need an engine source can declare.
- **Lowering's own state is a hidden round** (`CanonNow`'s fat signatures, f183). The **order** gate finds these.
- **The existing parallel machinery does not pay.** Waves and replay cost more than they save. Parallel work in
  this plan is always: a list fixed beforehand, each item computed from frozen data into its own object, results
  joined in list order.

### ME-S: the speed gate

`middle-gate.mjs speed` and `speed-save` as section 3 says (it wraps what `tools/compile-bench.mjs` already does and
adds CPU time and the per-phase sums of `IL2NATIVE_IL_PHASES=1`, solve steps included). The cache-on numbers are
recorded beside the cache-off ones: the cache is what a user runs with, and no task may make it slower.
The first saved numbers are section 1's table. Commit `ME-S`.

### Phase A: everything once (71 s to about 42 s for `f449`)

**ME-A.1 The remaining groups.** One group of `closed-groups.txt` per commit until all 157 compile closed. Most of
what is left is a generator deciding from what lowering has accumulated (`RequestMemberRecords` and the types its
records' signatures make reflectable, `RequestArrayTypes`, `BoxFromIdRound`, `RequestActivation`,
`AttributeFactory`, `RequestFinalizers`): its input becomes the scan's result, computed by one function the scan
and the generator both call.
- Also here: the canonical programs' +1.2% size, then the **closed** gate's size tolerance stays at 1%.
- Gates per commit: **closed**, **same-bytes**, **quick**, **order**.
- **Changed 2026-12-12: an ask is no longer a failure.** On the closed path the engine resumes from what lowering
  asked for and the program is lowered again (`IL2NATIVE_CLOSED=strict` keeps the error). All 157 compile closed
  and pass; 133 lower once. So ME-A.2 no longer waits for this task: each group left costs the programs that have
  it one more lowering, and is removed here one at a time.
- Left (`closed-groups.txt`, 24 programs): late imports (15 programs, mostly what follows from the others), boxes
  from type ids (10), `RequestArrayTypes` (10), dispatches and methods asked again by every lowering (6:
  `ICollection<T>.get_Count` on a read-only collection, `Span<ValueTuple<__Canon,__Canon>>..ctor`),
  `RequestActivation` (5), `AttributeFactory` (3), `MakeCtor` (3).
- `f449` closed: lowered 3 times, 60 s; its first lowering asks for 249 things (was 998). With the box rule below it
  lowers twice, 54.7 s; lowered once it would be about 38 s.
- Rules learned: a scan rule that marks more than lowering asks for costs size, and the **closed** gate's size
  check finds it. (a) Boxes of the value types the marked members' records name: lowering constructs fewer
  (`ReflectableClosure` reads the ids and tables lowering made), and `DateTime`'s box brought date formatting in.
  Not adopted. (b) The collection interfaces of every constructed type as array elements: lowering reads only the
  types it gave ids; the owners of the marked methods and slots are the nearest set the scan has.
- The box rule needs `ReflectableClosure` over the scan's result: the types with ids and the tables read are
  lowering's state today. That function taking a view both the scan and lowering give is the next step here.
- Closed-path tests that fail for a reason of their own: the import cache group (511 to 515: the store holds only
  what lowering imports, which closed is nothing; ME-C.4 replaces the store). `f1001_destroy_shapes` fails on both
  paths (it did before this plan's work: "short gone, alive 0" for 9).

**ME-A.2 Cut over and delete.**
- When all 157 compile closed: **full** with `IL2NATIVE_CLOSED=1`, and **numbers**. Failures go back to ME-A.1.
- Then the closed path is the only path. Deleted: the resume loop after lowering and what only it uses in
  `Dependencies.cs` (`MaxResumes`, discovery rounds, merged resumes, `GeneratorScan`, quick rescans),
  `IL/Lower/DryScan.cs`, the restart logic in `Threads.cs` once features are facts of the fixed point, `SeedNext`,
  `_seedNeeds`, the solver's own discovery (`Solver.Reach`'s closure, `ImportBatch`, `LateMethods`,
  `NeedsAnotherRound`, `RootExternal`: the solver loads the live set), the `IL2NATIVE_CLOSED` switch, and the tests
  of the deleted mechanisms (listed in the commit).
- `bytes-save` after it.
- Gates: **full**, **numbers**, **speed** (`f449` at most 56 s). Commit `ME-A.2`.

**ME-A.3 Scan once, solve once.** After the cutover a compile still runs the engine, solves, then resumes the
engine for what only the solve knows (the plan's keys, the groups) and for the `ScanRoots` rules, and solves again.
- Each `ScanRoots` rule moves into an engine source, declared when its node is processed. A rule of the form "B is
  needed when A and C are both live" (a member record when its type is reflected and its method live; a dispatch
  case when the slot is used and the type constructed) is a conditional dependency of the engine, as in NativeAOT's
  dependency graph, and not a pass over the live set after the fixed point.
- What the solve feeds back (`plan: groups`, `plan: keepers`, `plan: parts`) is listed with the nodes each adds
  (`IL2NATIVE_IL_ROUNDS_TRACE=1` prints them). Each is either declared by the scan without the solve (a superset the
  condition of which the scan can evaluate), or computed after the one solve without touching the scan.
- Done when `dataflow: resume` never prints. A feedback that cannot be removed is reported before any workaround.
- Gates: **full**, **numbers**, **speed** (`f449` at most 43 s, `f179` at most 9.5 s, one scan and one solve in each
  trace). Commit `ME-A.3`.

### Phase B: all cores (about 42 s to 15 s)

Order: B.1 does not depend on phase A and is done first, while ME-A.1's gate runs are short. B.2 and B.3 need the
cutover.

**ME-B.1 The low passes and the back end** (13.8 s of `f449`, 2.8 s of `f179`).
- First a profile (`dotnet-trace`, main thread only) of `LowPasses.Run`, `GenerateLate` and the encode: which steps
  are serial. Known serial work: the whole-module passes (`ShareConstants`, `BodyKey`'s merging) and the encode.
- Per-function passes run on all cores over a fixed function list, under Binaryen's rule: a per-function pass may
  read the module's frozen state, never write it, and never read another function's body.
- Whole-module passes are split as Binaryen's duplicate-function elimination is: a parallel part that fills one
  slot per function in a table sized beforehand (a hash, a key), and a serial part that only groups and merges in
  list order.
- Function bodies are encoded on all cores into their own buffers and written in index order. A body refers to
  functions, types and data by key until then; indices are assigned once, after the list is sorted (what a linker's
  relocations do), so no pass depends on the order lowering asked in.
- The function list the low passes see is sorted by a stable key before they run, so their result no longer
  depends on the order lowering asked in (the 45 modules of ME-1.8).
- Gates: **full**, **numbers**, **workers**, **speed** (low passes plus back end: `f449` at most 4 s). `bytes-save`.
  Commit `ME-B.1`.
- **First part done (2026-12-12, bytes unchanged in all 157 modules).** `Work.Each` (a fixed list, deep-stack
  workers); on every core now: the low verifier (and once, not twice), the bodies' translation, the encoder's locals
  pass, count pairs, loop loads, static loads, count constants, if convert, the null checks' expansion, `Fresh`'s
  rewrite, `MayThrow`'s and the loop-callee scans, share constants' key compare. In the tests' host `f449`'s low
  passes plus back end went from 13.5 s to 9.3 s; with the command line's settings they are 6.6 s (low 5.2, back 1.4).
- **Left** (`IL2NATIVE_TIMES=1`, `f449`): share constants 1.0 s, the inliner's two rounds 0.9 s, frame slots 0.8 s
  (it inlines callees' bodies while promoting: it needs the callees' bodies fixed first), the merges 0.7 s, the
  translation 0.7 s (it scales 2.8 times on 16 cores: allocation), no return 0.2 s; the key-based references and the
  sorted function list; the **workers** gate. Done after phase A, whose seconds are larger.

**ME-B.2 Lowering on all cores** (6.2 s of `f449` once phase A is done).
- With the world closed, the list of methods to lower is the frozen live set, in stable-key order. Each method is
  planned, lowered, run through the per-function low passes and encoded as one job on one worker, with no barrier
  between those steps (Zig's pipeline: analysis feeds code generation jobs, one thread joins the results). Only the
  whole-module passes wait for all functions.
- Each worker keeps its scratch state (arenas, work lists, the function builder) and reuses it for the next method
  (rustc's per-worker arenas, Cranelift's reused context): `f179` allocates 600 MB in lowering today.
- Whatever lowering still creates on demand while lowering one method (a function for a callee, a type id, a data
  block, a string literal) is created before the parallel part from the frozen program, or is a reference by key
  resolved at the join. No lock is taken on a path every method takes: rustc's parallel front end stops scaling past
  4 threads on locked shared tables. Where a shared table is unavoidable it is sharded and read without a lock (Zig's
  `InternPool`). The list of such creations is made first (`requests.txt` is the start) and reported before code changes.
- Deleted: the wave and replay machinery (`IL/Lower/ParallelLowering.cs`, `IL/Cache/SymbolLog.cs`, the serial
  fallbacks), `IL2NATIVE_PARALLEL`, `IL2NATIVE_LOWER_ORDER` (the **workers** gate replaces **order**).
- Statics that lowering writes move into the compilation as they are met (the inventory is `statics.txt`); only
  those, not every static.
- Gates: **full**, **numbers**, **workers**, **speed** (lower: `f449` at most 1.5 s). `bytes-save`. Commit `ME-B.2`.

**ME-B.3 The scan on all cores** (about 17 s of `f449` once phase A is done).
- The engine evaluates a batch of ready nodes on workers and merges their results in node order (it already
  batches: `EngineExecutor`, `IL2NATIVE_ENGINE_WORKERS`, off because imports are not thread-safe, and worth only
  24 s to 17 s when on). Two parts: make the evaluation thread-safe (the statics an import touches move into the
  compilation or become per-thread: found with the **workers** gate, one differing program at a time), and make
  batches large (a profile of why 8 workers give 1.4 times: batch sizes, the serial merge, locks).
- `MethodSource`'s `_topReceiverMethods` depends on the order of imports: it becomes a fact of the fixed point.
- On by default, one worker per core. `IL2NATIVE_ENGINE_WORKERS` is deleted.
- Gates: **full**, **numbers**, **workers**, **speed** (scan: `f449` at most 5 s). Commit `ME-B.3`.

### Phase C: less work (about 15 s to 11 s; `f10` 2.5 s to 1.5 s)

Each task starts from the **speed** gate's numbers after phase B, and the order below is redone from them.

**ME-C.1 The scan evaluates less.**
- Count, per method, its evaluations and the cell whose change caused each (added to the `dataflow: fixed point:`
  trace). Record for `f10`, `f179`, `f449` in `tests/out/middle/evaluations.txt`.
- The raw import is kept: `Importer.Import(m, il)` reads no fact (confirmed first; a read that can differ between
  two evaluations moves into the evaluation).
- An evaluation does not copy and re-run the body. The import produces a **summary** once: the method's calls,
  constructions, field and static reads and writes, and the branches that depend on a fact, as a list in order with
  no loop in it (Dart's type flow summaries). An evaluation applies the summary to the current facts. What needs the
  whole body (constant propagation for lowering, null and range facts) runs once, after the freeze.
- Sets saturate: a receiver or type set above a fixed size becomes "any subtype of the declared type" and is never
  evaluated again for growth (Dart's wide cone, GraalVM's saturation). The size is chosen from the **numbers** gate:
  the largest that loses no proof on the benchmarks.
- The engine's order: a node whose inputs are still changing waits for them (callers before callees for
  arguments, callees before callers for returns: by strongly connected component). Target: at most 2 evaluations
  per method on average (6 today).
- Gates: **full**, **numbers**, **speed**. Commit `ME-C.1`.

**ME-C.2 The solve** (3 s of `f449` once, 1.8 s of it the groups, 0.5 s the type sets).
- Every whole-program analysis takes the three-stage shape of GCC's IPA passes and ThinLTO: (1) a per-method
  summary, made on all cores from the method's body alone; (2) propagation over the summaries and the call graph,
  which never opens a body; (3) per-method use of the result, in lowering.
- Signatures (owned or borrowed, per parameter and result) are solved bottom-up over the call graph's strongly
  connected components, one pass, callers reading their callees' finished tags, components of one level on all
  cores (Go's escape analysis: batches bottom-up, parameter tags). Today's `sig:` trace shows 5 rounds over all
  methods.
- Whether SPEC 2.1's layers 2 and 3 are restructured further is decided from the numbers after this.
- Gates: **full**, **numbers** (no proof lost), **workers**, **speed**. Commit `ME-C.2`.

**ME-C.3 Small programs** (`f10`: about 1 s outside the phases). Measure the compiler's start (JIT, loading the
framework's metadata, the cache's open) with `IL2NATIVE_IL_PHASES=1` marks at the start of `Compile`; publish the
compiler ReadyToRun if the JIT is most of it.

**ME-C.4 Reuse between builds.** The cache (`IL/Cache`: a method's import and its lowered body) is re-keyed for the
closed world as ThinLTO keys its backends: a method's lowered body is reused when its IL hash and the hash of the
frozen facts its lowering read are unchanged. The reads are recorded in order during lowering and compared by hash
(rustc's red-green marking), so a change elsewhere in the program that does not reach a method's facts does not
lower it again. Per-method summaries (ME-C.1, ME-C.2) are kept the same way, keyed by the IL hash alone. Target: a
second build of `f449` after a one-line change to the program lowers under 5% of its methods.
Gates: **full**, **workers**, the cache's own checks, **speed** (cache-on numbers). Commit `ME-C.4`.

**ME-C.5 Decide the rest from the numbers**: flat method bodies (allocation was 600 MB to 800 MB per phase in
`f179`), the layered solve, anything the **speed** gate shows above 15% of a compile.

---

## 5. Parked (not on the way to the targets)

- Switch removal batches ME-5.1-07 and ME-5.1-34 (their patches are in `tests/out/middle` on the first machine and
  did not pass the gates) and ME-5.2 (delete what tested the switches: `tools/break-check.mjs`,
  `SpeedSwitchChecks.cs`, the break-twin comment lines, the CI steps). Done after phase B, when the code they touch
  has stopped moving.
- Moving every per-compile static into a compilation object (`statics.txt`): done only for the statics ME-B.2 and
  ME-B.3 meet. The rest is cleanup after phase C.

---

## 6. Methods taken from other compilers

Checked against each project's own documentation or source on 2026-12-12, but for the rows marked *not checked*
(the page could not be read; the method is from memory and is confirmed before its task starts).

| Method | From | Lands in |
|---|---|---|
| The scan is the compile with no back end, so it is a superset by construction; its results are reused, never recomputed | NativeAOT `ILCompiler` (IL scanner) | rule "one function, two callers", ME-A.1 |
| Static, conditional and (rare, expensive) dynamic dependencies; marking ends when no dependency is new | NativeAOT dependency graph | ME-A.3 |
| A method's summary is built once and applied to new facts; summaries are linear, with no loops | Dart type flow analysis | ME-C.1 |
| A set that grows too large widens to a cone and stops growing | Dart (wide cone); GraalVM Native Image saturation (*not checked*) | ME-C.1 |
| Interprocedural analysis bottom-up over call-graph components, callees summarized as parameter tags, flow-insensitive | Go escape analysis | ME-C.2 |
| Summary per function in parallel, whole-program propagation on summaries only, transformation per function in parallel | GCC IPA (LGEN, WPA, LTRANS); LLVM ThinLTO | ME-C.2 |
| Reuse keyed by the hash of the body and of the analysis results that reach it | LLVM ThinLTO cache | ME-C.4 |
| Reads recorded in order; a result is reused when the hashes of what it read are unchanged | rustc red-green incremental compilation | ME-C.4 |
| A per-function pass may read frozen module state, never write it, never read another function | Binaryen function-parallel passes | ME-B.1 |
| Duplicate elimination: hashes computed in parallel into a pre-sized table, merged in order | Binaryen `DuplicateFunctionElimination` | ME-B.1 |
| Analysis feeds per-function code generation jobs on many threads; one thread joins results (27% wall time on Zig's own build) | Zig self-hosted back ends | ME-B.2 |
| Shared tables sharded, read without a lock, 32-bit indices instead of pointers | Zig `InternPool` | ME-B.2, ME-C.5 (flat bodies) |
| Locked shared tables stop scaling past 4 threads; arenas are per worker | rustc parallel front end | ME-B.2, ME-B.3 |
| Functions share no data and are compiled independently; the compile context is reused (*reuse not checked*) | Cranelift | ME-B.2 |
| Every step parallel; a conflict is decided by a stable priority, never by arrival order | mold (*not checked*) | rule 6, ME-B.1 |
| All items to generate are collected from the roots before code generation, in parallel | rustc monomorphization collector | the freeze (ME-A.2), ME-B.3 |

Looked at and not taken:

- **Demand-driven queries for the whole compile** (rustc, Roslyn): good for an editor, but a whole-program fixed point
  cannot be asked for piecemeal. Only the reuse rule (red-green) is taken.
- **Code generation partitions** (rustc's codegen units, GCC's LTRANS partitions): they exist to feed a slow external
  back end. Here the unit is the method.
- **A separate optimizing mid-end pass manager** (LLVM, Binaryen's pass lists): passes stay fused per method.
  Cranelift's move of GVN, LICM and alias analysis into one pass is the direction for the low passes if ME-C.5's
  numbers point at them.
- **A baseline tier** (V8 Liftoff: one pass, no IR, code 50 to 70% slower): a fast build mode that skips part of the
  solve would be the equivalent. It trades the memory model for build time, which SPEC 2.1 rules out; it is the
  owner's decision and is not planned here.
