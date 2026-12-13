# Middle-end rebuild: execution plan

The design is `docs/SPEC.md` section 2.1. This file is the work order that reaches it. It is deleted when the last phase lands.

Fifth revision, 2026-12-12 (the owner, after the plan was checked against the goal). The fourth revision ended at
about 9 s for `f449`, six times short of the goal, and left the rest to "decide from the numbers". This revision is
built from the goal backwards: a time budget per stage (section 1), five requirements that the budget forces
(section 1), and phases ordered so that each requirement is met by design and not found later. Tasks have new
numbers; the old ones are mapped at the top of section 4.

---

## 0. The goal

**A compile is faster than NativeAOT's of the same source on the same machine**: IL to the finished module, against
NativeAOT's compiler plus its linker (`ilc.exe` over the published response file, plus `LinkNative`), cache off.

| Program | NativeAOT: ilc | link | total | Ours now | Times slower |
|---|---|---|---|---|---|
| `hello` | 0.53 s | 0.10 s | 0.63 s | 2.2 s | 3.5 |
| `f179` | 0.97 s | 0.12 s | 1.09 s | 7.7 s | 7 |
| `bench` | 0.79 s | 0.11 s | 0.90 s | 4.9 s | 5.4 |
| `f449` | 1.42 s | 0.15 s | 1.57 s | 50 s | 32 |

Measured 2026-12-12 on the homelab by `tools/nativeaot-time.ps1` (best of three ilc runs) and the **speed** gate.
From ME-D.1 on, "ours" in the goal's comparison comes from `tools/goal-time.ps1` (`node tools/middle-gate.mjs goal`): the
command line compiled ahead of time, alone, from the program's IL (its C# compiled to IL before the timed runs), cache off.

**The real project: Roslyn** (the owner, 2026-12-12). It is the proof that IL2Native works on a real program and
makes it better with no change to its source, so the goal holds for it too:

| Project | What is compiled | NativeAOT: ilc | link | total | Ours |
|---|---|---|---|---|---|
| Roslyn | `tools/selfhost-il/Csc`: the C# compiler from `Microsoft.CodeAnalysis.CSharp` 5.12.0 behind a command line (190 reference assemblies) | 20.3 s | 1.2 s | 21.5 s | not measured |

- Ours is not measured now, on the owner's word: the compile would take days of wall clock. It is measured when the
  small programs' numbers say it fits in an hour (`f449` under about 10 s), and at the end of every phase after that.
- Its check that it works exists: the module's DLLs equal the .NET build's byte for byte (`tools/selfhost-il.mjs`).
- **Later: Stride**, the game engine itself (it is written in C#), as the second real project. Not part of this
  plan's goal. A first number for when it is taken up: NativeAOT compiles `new Game().Run()` on `Stride.Engine`
  4.3.0.2507 (`tools/stride-bench`) in 38.4 s plus 1.4 s of linking, with 102 trim and AOT warnings.

What the goal costs, from these numbers:
- `f449` has about 16,000 method bodies. 1.57 s of wall on 16 cores is 15 to 20 s of CPU at best: **about 1 ms of
  CPU per body over every stage together**, and no serial part longer than a few tenths of a second. Today a body
  costs 6.5 ms of CPU (100 s) and the compile uses 2 cores on average.
- NativeAOT pays for a scan and for RyuJIT (SSA, register allocation, instruction selection) per body. WebAssembly
  needs no register allocation and no instruction selection, so our code generation can cost less per body than
  RyuJIT's. That difference is the only thing that can pay for what we do and NativeAOT does not: the whole-program
  value analysis and the memory solve (SPEC 2.1 rules out trading the memory model for build time).
- NativeAOT's compiler is compiled ahead of time; ours starts under the JIT.
- **Whether the goal can be reached is not known.** The budget below adds up on paper. Its weakest line is the
  memory solve. The plan measures first (ME-P), checks the budget again at the end of every phase, and is not done
  until the **goal** gate passes or the owner changes the goal.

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

**Measured by ME-P** (2026-12-12, `f449`, old path, command-line settings; raw files on the homelab under
`tests/out/middle/mep`). Wall 50.0 s, CPU 102.5 s, 40.5 GB allocated.

| Stage | Runs | Wall | CPU | Of which collector threads | Allocated | Once (last run) |
|---|---|---|---|---|---|---|
| Scan (the engine) | 6 | 10.0 s | 17.9 s | 7.5 s | 8.2 GB | 5.9 s (first run) |
| Solve: reach (re-imports every body) | 6 | 1.7 s | 3.7 s | 2.1 s | 1.7 GB | 0.36 s |
| Solve: groups | 6 | 7.2 s | 12.1 s | 5.0 s | 2.9 GB | about 2.0 s |
| Solve: type sets, released, signatures, rest | 6 | 3.9 s | 6.4 s | 2.3 s | 2.2 GB | about 0.7 s |
| Lower: the memory plan | 3 | 11.5 s | (with lowering) 29.0 s | 11.7 s | 14.3 GB | 4.0 s |
| Lower: lowering proper, and outside the methods | 3 | 5.1 s | | | | 1.7 s |
| Late generation, layout | 1 | 1.7 s | 2.5 s | 0.8 s | 0.8 GB | 1.7 s |
| Low passes | 1 | 5.2 s | 21.7 s | 3.4 s | 6.2 GB | 5.2 s |
| Back end | 1 | 1.4 s | 7.8 s | 1.2 s | 4.1 GB | 1.4 s |
| The tests' host compiling the test's C# (not the compiler) | 1 | 0.8 s | 1.1 s | | | 0.8 s |

What the measurement changed:
- **Done once each, the phases add to about 28 s**, not 42 s.
- **A third of all CPU is the collector**: 34 s on its threads for 2.5 s of pauses. One thread does the compile for 44
  of the 50 s. R4 is not a late tidy-up: allocation (2 MB per method) is the largest single cost.
- **The import is cheap**: 0.031 ms a body. It runs 9 times per method (176,000 imports: 66,000 in the engine,
  96,000 in the solver's reach, 14,000 in lowering) and still costs only 3.4 s. The scan's cost is the fold: the
  constant propagation runs twice per evaluation (2.9 s and 1.15 s of the scan's 10 s). A method is evaluated 2.8
  times, not 6.
- **791 dispatch nodes are processed 23,500 times** (each wakes when any type is constructed), and the engine's own
  bookkeeping is 1.3 s: together a quarter of the scan.
- **The solve is the cycle groups** (7.2 of 12.8 s), which walk every body to build its flow (`BodyFlow`); the same
  flow is built again by the owners analysis and by the memory plan.
- **Lowering is the memory plan**: 0.235 ms a method against 0.063 ms for lowering proper.
- **The low passes cost the most CPU per method** (1.06 ms), and their wall is serial: the main thread is busy 4.5
  of 5.2 s. Sharing constants alone is 7 s of CPU.
- **The JIT is 6 s on `f449`, 1.5 of `f10`'s 2.6 s.** The compiler's own start is 0.08 s.
- **Every number of "ours" in section 0 includes about 0.75 s of the tests' host compiling the test's C# source**,
  which NativeAOT's number does not. The **goal** gate must time the compiler alone (ME-D.1): `tools/goal-time.ps1`.
- Per method, done once and without the collector: scan 0.5 ms, solve 0.16, plan and lowering 0.33, low passes
  1.06, back end 0.39: about 2.4 ms. The budget is 1 ms, on every core.

Decisions taken from it (the orchestrator, 2026-12-12):
- R1 is relaxed to **two imports per method**: the raw one the scan keeps, and one directed by the final facts after
  the freeze. A body-to-body specialiser is not written while an import costs 0.03 ms.
- The scan's evaluation is one constant propagation over the kept raw body; the second propagation
  (`ExecutableCalls`) and the re-import inside the fixed point go (ME-B.2). The solver's reach import goes.
- A dispatch node wakes only for types under its slot's owner, not for every constructed type.
- A method's flow (`BodyFlow`) is built once and shared by the groups, the owners and the plan (ME-B.3).
- R4 first as reuse, then as layout: per-worker scratch (lists, dictionaries, builders) that is cleared and not
  reallocated, before any flat body form. The flat form is decided after that is measured, because the same node
  classes serve the low stage.
- Build-out is by agents, one task at a time in the one worktree (rule 1), in the plan's order: the phases build on
  each other and are not parallel. The orchestrator reviews each task's diff and its gate results before the next
  starts, and only then pushes.

**The budget** (`f449`, homelab, 16 cores, cache off). A task is done when its stage is inside its line.

| Stage | Today (wall) | Budget (wall) | Budget (CPU per body) | Requirement |
|---|---|---|---|---|
| Start, metadata loaded | about 1 s | 0.05 s | | R5 |
| Import: every reached body, IL to the kept form, once | in the scan: 12 s over 6 runs, 6 evaluations per method | 0.20 s | 0.15 ms | R1, R4 |
| Value and reach fixed point | in the scan | 0.20 s | summaries only, no body opened | R2 |
| Memory solve | 1.9 s per run, 6 runs | 0.30 s | summaries only | R2 |
| Per-method back half: specialise, plan, lower, low passes, encode | lower 5.9 s per run, low passes 5.2 s, late 1.6 s | 0.60 s | 0.5 ms | R3, R4 |
| Whole-module work and the write | back end 1.4 s | 0.15 s | | R3 |
| **Total** | **50 s** | **1.5 s** | **about 1 ms** | |

Garbage collection is inside each line: 2.6 s of pauses today, at most 0.1 s in the budget (R4).

**The five requirements.** Each is a property of the design. A task that keeps the old shape and makes it faster
does not meet them.

- **R1 One import per method.** A body is read from IL once per compile, into a form that reads no fact. Nothing
  re-imports it: not the scan when a fact changes, not the solve, not lowering.
- **R2 Analyses run on summaries.** The value and reach fixed point and the memory solve work on per-method
  summaries and the call graph. They never open a body. A body is specialised to the final facts once, after the
  freeze, as the first step of its back half.
- **R3 A pure per-method back half.** After the freeze, everything a method's code needs is marked. Specialise,
  plan, lower, the low passes and the encode of one method are one job that reads frozen data and writes its own
  output. Jobs run on every core with no lock on a path every method takes. Whole-module work is linear, and its
  serial part only merges.
- **R4 Flat, allocation-light data.** Bodies, summaries and the low form are arrays indexed by 32-bit ids in
  per-worker arenas that are reused, not object graphs the collector traces.
- **R5 The compiler ships compiled.** No JIT at start; start to first import in 50 ms.

**Targets** (homelab, cache off; estimates, checked by the **speed** gate as the phases land):

| Program | Now | After phase A (closed world) | After phase B (one import, summaries) | After phase C (back half) | After phase D (the compiler) | Goal |
|---|---|---|---|---|---|---|
| `hello` | 2.2 s | 1.9 s | 1.6 s | 1.4 s | 0.5 s | 0.63 s |
| `f179` | 7.7 s | 5.5 s | 3.5 s | 1.5 s | 1.0 s | 1.09 s |
| `f449` | 50 s | 30 s | 14 s | 2.5 s | 1.5 s | 1.57 s |
| Roslyn | not measured | not measured | measured | measured | under 21.5 s | 21.5 s |

The cache (`IL2NATIVE_CACHE_DIR`) is off in every number here; ME-D.2 is what a second build gains.

The design the phases reach is SPEC 2.1: scan once, freeze, solve once, lower once. A lowering request for
something unmarked is a build error. No resume, no round, no restart.

Vocabulary:

- **the engine**: `IL/Reach/Dataflow` (nodes: `MethodNode`, `ConstructedNode`, `SlotUseNode`, `RuntimeHelperNode`;
  sources: `MethodSource`, `LoweringNeedsSource`, `ReflectionSource`).
- **a miss**: one `FlowMisses` entry. `IL2NATIVE_DATAFLOW_MISSES=<file>` appends every miss of a compile to a file.
- **a request**: a call in lowering to `FunctionFor`, `VariantFor`, `Constructed`, `DispatchFor`, `Require`,
  `CoreMethod` or `TryCoreMethod`.
- **the old path / the closed path**: the resume loop of `CompileDataflow` (deleted by ME-A.2) / the single pass
  (`CompileClosed`, `IL/Lower/ClosedPath.cs`, the only path since ME-A.2).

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
   (`src/Il2Native/Core/TypeSystem`). The back end (`src/Il2Native/Wasm`) may change: its 1.4 s is over the
   budget by itself.
9. **Written whole, then tested** (the owner, 2026-12-12). Inside a phase the code is written to the design, with
   only the **build** gate, and pushed. The correctness and speed gates run when the phase's structure is complete.
   No gate run per slice.
10. **The budget is checked, not assumed.** At the end of each phase the **goal** gate's numbers go into section 1.
    A stage more than twice over its budget line after its phase is reported to the owner with the options, before
    the next phase starts.

---

## 3. Gates

All commands run from the repository root, on the homelab.

| Gate | Command | Passes when |
|---|---|---|
| **goal** | `tools/nativeaot-time.ps1`, then `node tools/middle-gate.mjs speed` | each program's wall is under NativeAOT's total (section 0). Reported at the end of every phase; required at the end of the plan |
| **build** | `dotnet build il2native.sln -c Release -v q -nologo` | 0 errors |
| **quick** | `node tools/il-tests.mjs --no-build --modes shipped f0 f1 c0 c1 t0 t1 r0 r5 dataflow solver needs reflect split import size borrows groups` | no failure that is not in `tests/out/middle/baseline-fail.txt` |
| **full** | `node tools/il-tests.mjs --modes shipped,checked` | the same, over everything |
| **numbers** | `node tools/middle-gate.mjs compare` | no number of the generated code worse than the baseline beyond its tolerance |
| **speed** | `node tools/middle-gate.mjs speed` (ME-S) | prints wall, CPU and each phase for `hello`, `f10`, `f179`, `bench` and `f449`, best of 3 (`f449`: of 2), cache off and cache on; fails when a wall time is more than 5% above the last saved (`speed-save`) |
| **same-bytes** | `node tools/middle-gate.mjs bytes` | every module of the quick set is byte-identical to the reference (`tests/out/middle/bytes`) |
| **workers** | `node tools/middle-gate.mjs workers` (ME-B) | the quick set's modules are byte-identical with 1 worker and with all cores, three runs each |
| **closed** | `node tools/middle-gate.mjs closed` | no program that compiled closed stops compiling; each module is identical to the old path's, or its tests pass and its size is within 1% |
| ~~**order**~~ | deleted by ME-C.1 (no order of asks is left to vary: the job list is fixed); **workers** replaces it | |

- **same-bytes** compares with the old path until the cutover (ME-A.2). After it, and after any task that is
  meant to change bytes, the reference is saved again (`bytes-save`) in that task's commit, with **full** passing.
- **closed** writes `tests/out/middle/closed-groups.txt`: what lowering still asked for, grouped, most programs first.
- A phase ends with **full**, **numbers** and **speed**.

---

## 4. Tasks

Old task numbers (fourth revision) and where they are now:

| Old | New |
|---|---|
| ME-A.1, ME-A.2, ME-A.3 | the same |
| ME-B.1 low passes and back end | ME-C.2 |
| ME-B.2 lowering on all cores | ME-C.1 |
| ME-B.3 the scan on all cores | ME-B.4 |
| ME-C.1 the scan evaluates less | ME-B.2, now the design and not an optimisation |
| ME-C.2 the solve | ME-B.3 |
| ME-C.3 small programs | ME-D.1, now a requirement |
| ME-C.4 reuse between builds | ME-D.2 |
| ME-C.5 decide the rest (flat bodies) | ME-B.1 (flat bodies); the rest is rule 10 |

Where kept text below gives an older time target, section 1's budget wins.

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
  function or two: the low passes work in function-index order (ME-C.2 fixes the order they see).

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

### ME-P: the profile (first)

The budget's lines are estimates because only wall time per phase is known. One run of `f449` and one of `f179` on
the homelab, command-line settings, with:
- CPU by stage and by thread (`dotnet-trace`, or the phase marks plus per-thread CPU): import, fold, summary, the
  engine's bookkeeping, the solve's steps, plan, lowering, each low pass, the encode, the collector, the JIT;
- per method: its evaluations and the cell whose change caused each (`tests/out/middle/evaluations.txt`);
- bytes allocated per stage.
The numbers replace the "today" column of the budget, and a line whose estimate was wrong by more than two is
re-planned before its phase. Commit `ME-P`. Nothing else waits for it: phase A's testing starts beside it.

### Phase A: the closed world (R3's precondition; 50 s to about 30 s for `f449`)

Phase A removes the repeated lowerings, which is worth about 20 s. Its value for the goal is larger than its
seconds: only when everything a method's code needs is marked before lowering is the back half a pure function of
one method (R3).

The cause of the repeated lowerings is structural: lowering has a second fixed point of its own. Its generators
(`RequestMemberRecords`, `RequestArrayTypes`, `RequestTypeAttributes`, `RequestActivation`, `BoxFromIdRound`,
`ReflectableClosure`, the delegate thunks, the tokens, the finalizers) decide what else the program needs from
state lowering accumulates (the types it gave ids, the tables its bodies read, the thunks it made), and the engine
never sees those decisions. `ScanRoots` copies some of the rules by hand; a copy that marks less costs a lowering,
one that marks more costs size (both seen on 2026-12-12). NativeAOT has one graph: every such decision is a node
whose dependencies are computed from facts the scan has, and the compile only emits what the scan marked.

**ME-A.1 The generators are sources of the engine.**
- New node kinds for what the generators read today as lowering state: a type has an id, a type is reflectable, a
  type table is read (declared by the body that reads it), a member has a record, a member has an invoke thunk. The
  exact set comes from the map of every generator's inputs (made first, kept in this task's first commit).
- **How it is built (2026-12-12, written code-first on the owner's word; not yet tested).** The generators are not
  copied into engine rules: they run themselves, as requests.
  - `Lower/RequestPass.cs`: before the solve, a compiler that lowers no body takes lowering's state from the fixed
    point (`Seed`: the summaries merged, the intrinsics' tables and flags, the type objects, the types with records,
    the constructed types, the marked methods and slots) and runs every generator. What they ask for that is not
    marked is rooted, the engine resumes, and the pass runs again until it asks for nothing. One rule each, no copy.
  - `Lower/ClosedPath.cs`: the closed path's own driver. Scan (requests, then the solve and the rules that read it,
    until nothing is added), lower once, emit. What lowering still asks for is listed; `strict` makes it the error.
  - New nodes: `IntrinsicNode` (a marked body calls the intrinsic) and the type record
    (`GeneratedNode(ReflectionRecord, t)`: a constructed type, a type object, and what its tables lead to).
  - Deleted from `ScanRoots`: its copies of the array, array template, finalizer, dynamic cast and delegate thunk
    generators. The old loop (`CompileDataflow`) has no closed branch left; ME-A.2 deletes it.
  - Known open, for the testing that follows: the pass seeds every live method and constructed type, where lowering
    has only the ones it reached, so it can mark more (size); state only a body's lowering sets (a cast's type test, a
    box) is not seeded; the rules that read the solve still cost a solve per resume; lowering's generators still run
    and decide again, inside what is marked.
- The map (2026-12-12, from reading every generator). Lowering checks the engine only for methods, constructed
  types, dispatch slots and core helpers (`Require`); type ids, reflectability, type-of, boxes and the type tables
  are never checked, and they are what the generators read. Their inputs, and what the engine gets for each:

  | Lowering state | Set when | Engine form |
  |---|---|---|
  | `_typeTables[kind]` and the flags `_assembliesWanted`, `_boxesElements`, `_objectArrayUsed`, `_dynamicUsed`, `_attributeData`, `_programTypes`, `_memberTokens`, `_instances`, `_createInstance`, `_delegateMethodUsed`, `_fieldPlansWanted` | a body that calls the intrinsic is lowered | `IntrinsicNode(key)`, declared from the imported body (`ShapeNeeds`), required by `TryIntrinsic` (**done**) |
  | `Facts.EmitTypes`, `ArrayElementTypes`, `ArrayElementUnknown`, `MarshalTargets`, `MarshalUnknown`, `NamedTypes` | a method's summary is merged as it is lowered | sets of the engine, contributed per import; lowering reads the sets |
  | `_types` (a type has an id), `_reflectable`, `_typeOfs` | `TypeId`, `Reflectable`, `NoteTypeOf`, from everywhere | a type-record node (`GeneratedNode(ReflectionRecord, t)` exists and is unchecked) and an id node; `TypeObjectRelations`' closure is their source |
  | `_typeMembers`, `_methodThunks`, `_ctorThunks`, `_fieldThunks`, `_extraMethods`, `_tokenMembers`, `_delegateFnMethods` | `RequestMemberRecords` | `ReflectedNode` (exists) is the record; the thunks are method nodes already; `InvokerReached` reads the invoker's node and not the round before |
  | `_attributeValues`, `_attributeDataIds` | `AttributeFactory` | attribute nodes (`GenKind.Attribute` exists) |
  | `_isinst`, `_cast` | cast lowering | a type-test node |
  | the shared code's owners and fat signatures (thread-static) | shared bodies' lowering | sets of the engine, from `InstantiationSource` |
  | boxes (`Boxed`) | generators and field plans | a box node |

- The generators form one cycle through `_types`, `_constructed` and `_reflectable` (member records, arrays,
  attributes, marshal records, delegate thunks, boxed elements, dispatch), and `RequestMemberRecords` reads its own
  output. In the engine that cycle is the fixed point itself. No engine rule exists at all for
  `RequestAttributeData`, `RequestProgramTypes`, `RequestMemberTokens` or `RequestMarshalRecords`.
- Order: intrinsic nodes (done); the summary facts as sets; type ids and type records with the reflectable closure
  as their source, required by `TypeId` and `Reflectable` (this makes every remaining gap visible as a miss);
  then one generator per commit: program types and member tokens (they switch others on), member records,
  attributes and attribute data, arrays and array templates, boxes from ids, marshal records, delegate thunks,
  activation, dynamic types and casts, finalizers.
- Each generator is split in two: a source that declares what it needs when its nodes are marked (conditional
  dependencies: "the array of T when the array-of table is read and T is a collection interface's argument"), and
  an emitter in lowering that walks the marked nodes and constructs nothing new. One generator per commit, the ones
  others read first (type ids and tables, the reflectable closure, member records, then arrays, boxes, activation,
  attributes, delegate thunks, tokens, finalizers).
- With each generator moved, its copy in `ScanRoots` is deleted and its misses must be zero under
  `IL2NATIVE_CLOSED=strict` over the quick set.
- State on 2026-12-12: the closed path compiles all 157 (133 lower once; the rest fall back to another lowering,
  which this task removes). Rules learned by the copies: boxes of the types the records name need the real
  reflectable closure (a copy over the marked thunks made `DateTime`'s box and brought date formatting in); the
  array elements need the types lowering gave ids (every constructed type's interfaces is too many).
- Known beside it: the import cache tests 511 to 515 fail closed (the store holds what lowering imports, which is
  nothing now; ME-C.4); `f1001`, `f670`, `fil06` and the LINQ count check fail on both paths on the homelab.
- Gates per commit: **closed**, **same-bytes**, **quick**, **order**. At the end: **full** closed, strict.

**ME-A.2 Cut over and delete.** Written, not yet tested (ca1a108b).
- The closed path is the only path, and an ask is an error. Deleted: the fallback, the resume loop after lowering
  and what only it uses in `Dependencies.cs` (`MaxResumes`, discovery rounds, merged resumes), `ScanRoots`'s
  remaining copies, the restart logic in `Threads.cs` once features are facts of the fixed point, `SeedNext`,
  `_seedNeeds`, the solver's own discovery (`Solver.Reach`'s closure, `ImportBatch`, `LateMethods`,
  `NeedsAnotherRound`, `RootExternal`: the solver loads the live set), the switch that chose the path, and the
  tests of the deleted mechanisms (listed in the commit). The import cache stores the engine's imports.
- `bytes-save` after it.
- Gates: **full**, **numbers**, **speed** (`f449` at most 38 s), **goal** reported. Commit `ME-A.2`.

**ME-A.3 Scan once, solve once.** Written, not yet tested (commit `ME-A.3`). After the cutover a compile still ran
the engine, solved, then resumed the engine for what only the solve knows (the plan's keys, the groups) and for the
`ScanRoots` rules, and solved again.
- As written: `CompileClosed` is the engine to its fixed point with the request passes, one load and solve, one
  lowering. `ScanRoots` is deleted. Its per-node rules are the engine's (`LoweringNeeds`, `ShapeFacet`: static and
  conditional dependencies); its rules that read the fixed point whole (the final view's unknown receivers and
  arguments and Top-receiver dispatches; the closures over the reflection flow; the box-from-id closure) are
  `ScanSteps`, run in each request pass, before the solve; the fat signatures are noted once after the solve
  (`NoteFatSignatures`, no node). The plan's keys are declared by the scan: the keepers at the root, the groups and
  the parts by each constructed type that a group or a pair can hold (`GroupCapable`, `PartCapable`: a superset of
  the solve's; only helper reachability is over-approximated). A key the solve picks that the scan did not mark is
  the compile's error. The reflection flow resolves an object's types as its static type's constructed cone (no
  exact types before the solve).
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

**After ME-A.3: the generators are incremental.** The request pass (ME-A.1 as built) runs every generator from
scratch on each pass, in a fresh compiler. That is one rule set, which is what phase A needs, but it is a repeated
cost. Each generator becomes a rule of its node (a type's record makes its members' records; a constructed delegate
type makes its thunk), evaluated when the node is marked, as ME-A.3 does for `ScanRoots`. Done when
`RequestPass.cs` is deleted. Commit `ME-A.4`.
- As written (untested): the generators' rules are `Lower/GeneratorNeeds.cs` (a node per fact a rule needs:
  `GenKind.TypeObject`, `ArrayOf`, `MarshalRecord`, `AttributeNode`, the thunks, ...; sets keyed per base or element),
  each decision one function lowering shares, and lowering reads the live nodes where it read its own state. What reads
  the fixed point whole is the engine's step at the fixed point (`EngineOptions.AtFixedPoint`,
  `Dependencies.cs FixedPointSteps`: the final view's unknown receivers and arguments and Top-receiver slots, and the
  records' flow resolution), which roots what it finds and lets the same run go on. `CompileClosed` is one `Run`, one
  solve, one lowering; `RequestPass.cs` and `ScanSteps` are deleted. The speed gate counts the step's mark
  ("fixed point step") as the scan's.

### Phase B: one import, analyses on summaries (R1, R2, R4; about 30 s to 14 s)

The scan and the solve are redesigned, not tuned. Today the engine reaches its fixed point by importing a method
again each time a fact it read changes (six times per method on `f449`), the solve's reach imports it again, and
lowering takes that import. After phase B a body is imported once, the fixed points run on summaries, and the body
is opened a second time only to be specialised for its own lowering.

**ME-B.1 The kept body.** (written with ME-B.2 as one piece of work)
- `Importer.Import(m, il, null)` + the plugins' `Rewrite` + the idioms that read no fact (`TypeNameIdiom`) is the
  method's **kept raw body**, made once per compile in a thread-safe get-or-import table (`Reach/Dataflow/Skeleton.cs`
  `KeptBodies`; the engine's host and the compiler that solves and lowers share it). Nobody writes it after import;
  a reader that mutates takes a `BodyCopy`.
- Every raw-body reader takes it from the table (`IReachHost.RawBody`, `IDataflowHost.Kept`): `PureCalls.BodyOf`,
  `ComputePersistentGetter`, `Borrows`, `Immortals`, the solver's writer check, `GenericsSource.Bodies`. The engine
  evaluates it; the specialisation reads it. `CalleeForInline` takes the specialised body (a pure function of the method
  and the final facts), because the raw body could ask for what the scan never declared.
- Each body's node hashes start from the method's own seed (`HashSeq.Seed`): a body is the same whichever worker makes it.
- The flat form (R4: nodes and blocks in arrays, 32-bit operand indices, ids into the compilation's tables, a
  per-worker arena) is later work; the object-graph `Body` is kept as it is.
- Done: the raw import count of a compile equals its method count (the `dataflow:` line prints raw imports).

**ME-B.2 The value and reach fixed point on the kept body.**
- A method's **skeleton** is computed once from its kept body (`Skeleton`): per block and node id, the calls, slot
  calls, `ldvirtftn`s, constructions, initializer triggers, statics read, intrinsics, delegates, throws, shape needs
  (`ShapeNeedsByNode`) and generic dependencies, as `MethodSummary.ReachOf` items.
- An **evaluation** (`Evaluation.Run`) is one SCCP over the kept body under the current facts, then the skeleton's items
  of the executable blocks applied, each site through its **site rule**: one function shared by the evaluation and the
  specialisation (folded pure calls `ImportFacts.Folds`; the format helpers `BlockImporter.PlanFormat`; the console
  idiom's encoder, decoder and text rules `ConsoleIdiom.SiteRule`, whose `PlainUtf8` is a leaf rule giving 1 in
  `ProgramFacts.Call`; devirtualisation `ImportFacts.Devirt`; casts removed and `NoWay`). It decodes no IL, imports
  nothing and copies nothing; when every block runs and no rule applies, its summary shares the skeleton's lists.
  `IL2NATIVE_EVALUATIONS=1` counts them; the trace prints raw imports, specialised imports and evaluations.
- The import cache has no role in the fixed point (an evaluation imports nothing); `ImportCache` is left compiling and
  unused until ME-D.2 decides it.
- **Specialisation after the freeze**: for each live method, an SCCP over its kept body under the final view, its
  `ImportFacts`, and one `Importer.Import(m, il, facts)` + Rewrite + idioms (`ProgramFacts.Specialise`). A pure
  function of (method, final facts), run on all cores (`ClosedPath.cs Specialise`, PhaseLog mark `r0 specialise`,
  counted as the scan by `tools/middle-gate.mjs`). `Solver.Load` takes these bodies and their summaries and imports
  nothing; its tables are rebuilt from the specialised summaries, keyed by the specialised bodies' node ids.
- **Narrow wakes**: a slot use reads `Cell('c', owner)`, the types constructed under the slot's owner, not every
  constructed type; a canonical owner, an owner with a variant parameter and an array's generic interface still read
  them all (`IL2NATIVE_NO_NARROW_SLOTS=1`: always).
- Later, from the old text: sets that saturate (a wide cone, the size chosen from the **numbers** gate), the engine's
  order by strongly connected component (target: at most 2 evaluations per method).
- Gates: **full**, **numbers**, **speed**. Commit `ME-B.1/B.2`.
- Budget: 0.20 s for `f449`.

**ME-B.3 The memory solve on summaries** (1.9 s per run on `f449`; budget 0.30 s).
- Every whole-program analysis takes the three-stage shape of GCC's IPA passes and ThinLTO: (1) a per-method
  summary, made on all cores from the method's body alone; (2) propagation over the summaries and the call graph,
  which never opens a body; (3) per-method use of the result, in lowering.
- Signatures (owned or borrowed, per parameter and result) are solved bottom-up over the call graph's strongly
  connected components, one pass, callers reading their callees' finished tags, components of one level on all
  cores (Go's escape analysis: batches bottom-up, parameter tags). Today's `sig:` trace shows 5 rounds over all
  methods.
- Whether SPEC 2.1's layers 2 and 3 are restructured further is decided from the numbers after this.
- The design (the orchestrator, from ME-P's profile: one solve 2.7 s on `f449`, `Solve: groups` 56% of it, most of that the owners'
  per-body flow (`BodyFlow`) made again on every run of its component, in every take pass, on demand and per plan; a third of the
  CPU the collector): one call graph and one decomposition shared by every analysis over calls; one local flow per method, made
  once, the iterations only propagating over it; the groups' cross-body queries as per-call-site facts propagated over the graph;
  signatures bottom-up; the per-method facts of type sets, site tokens, released and thread escape extracted in the same stage-1
  pass; R4 in all of it.
- **As written (code-first, build only; not yet tested):**
  - `Memory/CallGraph.cs`: the call graph over the method ids (the summaries' calls and the virtual calls' per-site targets, each
    callee once), its components by one Tarjan, callees first, with levels; made once after the released types (mark
    `Solve: flows`). `CallGraph.Propagate` is a worklist over its components (callees first, each to its own fixed point, a
    component run again when a node it reads outside it changes): the least fixed point whatever edges an analysis reads. The
    facts (`SolveFacts`: calls, static constructors, release nodes), the return-path Mods and both of the signatures' fixed
    points (`Long`, the demand) use it; the owners iterate its components directly (the same graph they built before, so the same
    components in the same order). The solver's Tarjan is deleted. The signatures' demand no longer round-robins every method.
  - `Owners.cs FlowLocal`: a held body's local part (node index, frame variables' stores, address-taken variables, returned values,
    the takes by the window rule, then on first use each node's own path, a call's targets, the address keys of by-ref parameters
    and results, block reachability), made once per held body in the flows stage (the body-only part on all cores, the takes
    serially in method order: they intern keys) and kept for the compile. `BodyFlow` takes it and only propagates (provenance,
    paths, classes, events, the summary) under the callees' summaries, the take keys taken as copies and the widening of that run;
    a run reuses the arrays of the flow it replaces. The owners' SCC runs, the take passes and the queries inside the solve read the
    table; after the freeze (lowering changes the held bodies in place) a query or a plan makes a local part of its own, once, as
    before.
  - `ImportedMethod.Respecialised` / `ProgramFacts.Respecialise`: a body let go is made again by the facts that specialised it
    (import, hooks, idioms, the specialised seed); `Solver.BodyOf` and `TakeBody` no longer import bare.
  - Not done in this commit: the groups' cross-body queries (`EntryFresh`, `ArgFresh`, `FreshReturn`, `CallHolds`, `KeepsArg0`,
    `CtorCallers`) as propagated facts (they are memoised recursions with a cycle cut, and `ArgFresh` and `FreshReturn` read each
    other through the callers' and callees' full flows: their fixed point is not the memo's, so changing them changes answers);
    the released types, type sets, site tokens and thread escape on a stage-1 extraction; lowering's plan (`Borrows`, `Moves`)
    on the shared local part; parallel components of one level.
- **As written, part two (code-first, build only; not yet tested):**
  - The groups on the shared flows. What the groups stage builds per body, from the code: the owners' solve (one flow per run of a
    method in its component: the fixed point, kept, its arrays recycled); one owners' query flow per body the Owned store's cases
    ask (`OwnedStores` `BodyFacts`, a new `PlanContext` per scan, so one flow per scan before); and the groups' own scans
    (`BodyScan`: a users index per scan, up to five scans per body (`Run`, `FullFlow`, `SelfFlow`, `HoldsOf` twice), and the flow
    graph (finally ends, successors, predecessors, reverse post-order) per fresh-object flow, up to three per body). Now: one query
    flow per held body (`OwnerFacts.QueryFlow`, solving false, the final take keys), shared by `Body` before the freeze, `HeldFlow`
    and the first plan of an unchanged body; one `GroupBuilder.BodyIndex` per body (users at once, flow graph on first flow),
    shared by every scan of it. What still repeats, needed: the owners' runs (one per state of the fixed point); the groups' three
    fresh-object flows of a body (`Prove` over its sites' values, `FullFlow` over every trackable value, `SelfFlow` over `this`:
    different tracked sets, different facts); the whole-program walks that index calls or stores (`CtorCallers`, the delegate
    lists, the dependent handles, `OuterDef` sites), each once per solve.
  - The cross-body group queries (`CtorCallers`, `EntryFresh`, `ArgFresh`, `FreshReturn`, `CallHolds`, `KeepsArg0`) are as they
    were: memoised recursions whose cycle cut makes answers depend on the order of asks. That order is fixed: `ScanBodies` runs on
    the solver's thread, one body at a time in method-id order, and every ask comes from a scan or from an ask; no worker count
    reaches it (the parallel stage-1 pass touches no group memo). They build no owners' flow; the flows they make are their own
    memoised facts, over the shared `BodyIndex`.
  - A body's version (`Body.Version`, `Edited`): bumped by `GuardedDevirt.Run` (a site rewritten), `IfConversion.Run` (from the
    first change of a conversion, also one that then gives up), `Ownership.SplitEdges` (an edge split), `Moves.Prepare` (a store
    moved), `Plan.Strip` (an earlier plan's nodes taken out), `Planner.InsertReloads` (a reload inserted), `Plan.Build` (at its
    end, unconditionally: a planned body is never its solve's again), `PlanMethod` around `Inline.Step`, `SlotPromotion` and
    `RedundantLoads` (unconditionally), and at import the plugins' hooks and the idioms (unconditionally). `FlowLocal` records the
    version, `ValueCount` and the block count it was made for (`Current`). A plan after the freeze whose body is the held one and
    `Current` reads the solve's local part and its query flow (taken out of the table: the plan changes the body); otherwise it
    makes a local part of its own, once per plan, as before. `HeldFlow` after the freeze the same.
  - Lowering's plan: the owners' flow is made once per `PlanContext` (the memo by context, which `Canon`'s re-plans share: a
    re-plan after inlining reads the first plan's flow, as before; every re-plan follows a change, so none is on an unchanged
    body). `Planner.Insert` takes its sets, dictionary, lists and arrays from a per-thread scratch, cleared and not made again
    (R4).
  - Not done in part two: the released types, type sets, site tokens and thread escape on one stage-1 walk (point 6 of part
    one; `ReleasedTypes` asks the type sets per node, so its body-only part is the filters and the frame variables' stores, the
    queries serial); `Borrows.Analyze`'s own maps, `Moves.Find`, `Ownership.Analyze`'s and the planner's flow graphs (finally
    ends, exception successors, each made twice per plan) on one shared index: the body changes between them (`InsertTakes`).
- Gates: **full**, **numbers** (no proof lost), **workers**, **speed**. Commit `ME-B.3`.

**ME-B.4 The scan on all cores.**
- The engine evaluates a batch of ready nodes on workers and merges their results in node order (it already
  batches: `EngineExecutor`, `IL2NATIVE_ENGINE_WORKERS`, off because imports are not thread-safe, and worth only
  24 s to 17 s when on). Two parts: make the evaluation thread-safe (the statics an import touches move into the
  compilation or become per-thread: found with the **workers** gate, one differing program at a time), and make
  batches large (a profile of why 8 workers give 1.4 times: batch sizes, the serial merge, locks).
- `MethodSource`'s `_topReceiverMethods` depends on the order of imports: it becomes a fact of the fixed point.
- On by default, one worker per core. `IL2NATIVE_ENGINE_WORKERS` is deleted.
- Gates: **full**, **numbers**, **workers**, **speed** (scan: `f449` at most 5 s). Commit `ME-B.4`.
- With ME-B.1 and ME-B.2 the parallel part is the import (independent per method, no shared writes) and the
  per-component propagation; the engine's own bookkeeping stays serial and small.
- **As written (code-first, build only; not yet tested):**
  - The batch model (unchanged): a batch is the whole queue (its never-processed part first, `FreshFirst`); each node's sources run
    against the cells as they stand at the batch's start into a private context (reads logged, sink calls recorded); then, on the
    engine's thread in node-id order, every context's reads are registered and its sink calls replayed. The batch count is the depth of
    the graph's discovery, not a size cap, so it is not changed.
  - Every node of a batch, of every kind (methods, slots, constructed, init, reflected, flow, generated, needs), is processed on the
    run's workers (`EngineWorkers`: deep-stack threads made once per `Run`, the engine's thread working too; `Work.Workers`, one per core
    up to 16, `IL2NATIVE_PROCESSORS=n` that many, which is the **workers** gate's switch); a batch under 32 nodes on the engine's thread.
    `EngineOptions.Executor`, `IImportExecutor`, `EngineExecutor` and `IL2NATIVE_ENGINE_WORKERS` are deleted.
  - Shared state, each made safe without depending on order: `MethodSource._slots` and `GenericsSource._gvms` keyed by the node
    (concurrent; a node is processed by one worker at a time); the constructed list's copy and `DispatchIndex` under one lock (a cache of
    a function of the set's prefix, which is the same for every worker of a batch); `_topReceiverMethods` is the method's own set cell
    (`TopReceiverSites`), read with a no-wake hint (only the node adds to it); `RoundFacts.BottomImpls` (first writer wins) is written at
    the merge in node order (`IMergeSink`); `IlCompiler._impl` concurrent; `ProgramFacts._indirect` locked; `KeptTypes` made once under a
    lock; the preinit manager under one lock, a cycle of static constructors lazy whichever type of it is asked first; the loaded
    assemblies frozen per batch (`EngineOptions.BatchPhase`, `IlContext.FreezeModules`; a qualified type name looks in its own assembly as
    `Load` returns it); the reflection warnings a set; `Val.EngineThread` set on the workers.
  - Cheaper bookkeeping: a value read is logged with its `Val` in place (no box); the merge reuses each node's read-cell and dependency
    lists and one scratch set; the method source's dedup sets are per-worker scratch.
  - Not done: ordering a batch by component (the engine has no call graph; inside a batch the order changes nothing).

### Phase C: the per-method back half (R3, R4; about 14 s to 2.5 s)

**ME-C.1 One job per method.**
- **What it became (parts one to six, code-first, not yet tested).** A fixed job list (`PreCreate`: every live method's function and
  every variant, in a stable order); what the frozen program names made before the jobs (`PreMake`, the prototypes, preinit); each
  job's writes to the compilation kept as its own output (`Later`, stand-ins) and made at the join, one thread, in list order; a
  freeze stage between the solve and the jobs (`ProgramSolution.FreezeForJobs`: the owners' solve, the borrows' effects, the keeper
  analyses, the type sets' and site tokens' frozen reads, the thread escape); a job layer over the solution's lazy memos (a job reads
  the shared entry, fills its own); the jobs on the pool (`Work.Each`) with per-worker scratch and set pools.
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
- Gates: **full**, **numbers**, **workers**, **speed** (lower: `f449` at most 1.5 s). `bytes-save`. Commit `ME-C.1`.
- The first step of the job is the specialisation of ME-B.2: the kept body folded with the frozen facts.
- Budget: 0.5 ms of CPU per body for the whole job, the low passes and the encode included.
- **As written, part one (code-first, build only; not yet tested).** The structure is in; the jobs do not run on the pool yet.
  - The pool (`Core/Ir/Low/Work.cs`): one pool of deep-stack workers, made on first use and kept for the process (so also once per
    compile), size the cores up to 16 or `IL2NATIVE_PROCESSORS`; `Work.Each` posts a fixed list as a job (at most `Workers` takers, one
    taker in list order when there is one worker; a worker that posts takes items itself, so nesting never waits on a full pool; the
    lowest failing item's exception). Every parallel step uses it: the engine's batches (`EngineWorkers` deleted), the specialisation,
    the solve's stage 1 (`Owners.MakeLocals`), the low passes' `Each`, `Forwards.Each`, the verifier, the back end's `EachFunction` and
    its translation. No `Parallel.For` and no thread per call is left in the compiler. `Work.WorkerIndex`/`PoolSize` are the keys of
    per-worker scratch (none uses them yet).
  - The job list (`Lower/LowerJobs.cs`, whose head comment is the inventory of what a method's lowering creates in shared state, its
    key and where it is made now): `PreCreate` makes a function for every live `MethodNode` in a stable order (the name, ordinal; ties
    in the fixed point's node order) and every variant `Signatures.VariantsOf` gives a covered live method (ChooseVariant's only
    candidates), before any method is lowered; a function made as its own body is a job. `FunctionFor`/`VariantFor` only ask after it:
    a method or variant not made is `ClosedMiss`, listed with the scan's gaps (a marked but not live method included, which the old path
    imported late without a word), answered with a trap. `LowerJob` is the old per-method compile with no late import. The jobs run once,
    in list order, before the generated parts (`ResolveDispatch`, `Finish`, the records), which only take functions already made.
  - Deleted: the queue and `DrainQueue`, `IL/Lower/ParallelLowering.cs` (waves, replay, `IL2NATIVE_LOWER_ORDER`, `IL2NATIVE_WAVE_STATS`),
    `IL/Cache/SymbolLog.cs`, `IL/Cache/LoweringWaves.cs`, `IL/Cache/ImportExecutor.cs` and `ImportHarness.cs` (`IL2NATIVE_PARALLEL`,
    `CacheSettings.Parallel`), every `LowModule.Wave`/`SerialOnly` hook (the IR's and the WASM module's), the canonical notes' routing,
    `FunctionLowering.Observer`, the late import (`Solver.Late`, `LateImports`, `LateUnseen`, `CheckEncodable`, `LateImported`), `NeedLog`
    (nothing read it) and the askers' table. Tests deleted with them: `ParallelChecks` (540-549), `WaveChecks`, and the late-import
    checks of `SolverChecks`; the cache runner's serial and parallel modes set `IL2NATIVE_PROCESSORS`.
  - Marks: `pre-create` (counted as lowering), `lower` (the jobs only), `lower parts` (the generated parts' requests, counted as late).
    The **order** gate is replaced by **workers** (`tools/middle-gate.mjs workers`).
  - Left for part two, in this order: (1) make from their nodes in `PreCreate` what the frozen program names (dispatch stubs from the used
    slots, type ids numbered by stable key, `rt.isinst`/`rt.cast` from the type tests); (2) the rest of the inventory's SHARED rows as
    references by key in a per-job record, resolved at the join in key order (literals, data blobs, static blocks, positions and scopes,
    link and exception sites, table slots, notes and sets); (3) the plan's whole-program memos (`ProgramBorrows`' effects, the key ids, the
    set pool, the site tokens' store, the inliner's prototypes) made before the jobs or per job; (4) the canonical state (`t_canon`) and
    `PhaseLog.Lowered` into the compilation; then `LowerJobs` runs on `Work.Each` with each worker's scratch (`LowBuilder`, the planner's
    `InsertScratch`, work lists) reused, and the per-function low passes move into the job. Until (1)-(4) the jobs write shared tables,
    so they run one at a time.
  - Low passes: none moved. The per-function passes that read only their function (`Graph.Simplify`, `CountPairs.EmptyCleanups`,
    `ConstBranches`, `InitChecks`, `NullChecks.Run`, `SmallBlocks`, `SameBaseLoads`, `CountConstants`, `IfConvert`, `LoopLoads`,
    `StaticLoads`, `CountPairs.Run`) all run after whole-module steps (the late rewrites of `GenerateLate`, `FinishBodies`, the
    forwarders' merge, the inliner's rounds, `FrameSlots`, `ShareConstants`), so moving them into a serial job would change their input;
    the whole-module ones stay (`Forwards`, `Inliner`, `LeafReleases`, `RcFastPaths`, `ShareConstants`, `FrameSlots`, `Fresh`,
    `NullChecks.ExpandAll`, `FloatStores`, `NoReturn`).
  - What may change, for the gates: every live method is lowered (before, only the ones asked for: a method inlined everywhere was no
    function) and every variant the solve makes (before, only the chosen ones); the function order is the stable order; methods first
    asked by `Finish` and the records are lowered before them. **numbers** shows what that costs in size; `bytes-save` after **full**.
- **As written, part two (code-first, build only; not yet tested).** Rows of the inventory (`Lower/LowerJobs.cs`' head, now with the
  treatment of each) converted; the jobs still run one at a time, because SHARED rows remain.
  - Made before the jobs from the frozen program (`PreMake`, in `PreCreate`, key order: the node's key's name, ties in node order): the
    constructed types (live `ConstructedNode`) and the reflectable ones (live type records), whose type ids are given in that order; the
    dispatch stubs of the live `SlotUseNode`/`GvmUseNode`; `rt.isinst` of the live `GenKind.TypeTest`. In a job (`_inJobs`) these are
    looked up only; one not made is `JobMiss` (the closed world's error, a trap in its place). The generated parts after the jobs still make.
  - The canonical state is a field of the compilation (`CanonShared`, handed on by `CarryOver`; `t_canon`, `EnterCanonState` and the copy
    deleted). The fat signatures are the scan's (`NoteFatSignatures`), frozen in `PreCreate`: a new one in a job is a miss. The rd and
    statics owners are sets the jobs add to and the generated parts read in key order (`Sorted`).
  - Laid out in key order, not ask order (the index a `LateAddr` holds is a handle): string literals (their text), static blocks, init flags
    and named blocks (`_staticBlockKeys`; also the preinitialized blocks and the thread-static release), thread-local blocks
    (`_tlsBlockKeys`) and the thread statics' release. The types whose `Type` object the jobs made are sorted by key at the join.
  - Facts: every job's summary is merged before the first job, in list order (`LowerJobs`); a job reads `ProgramFacts`, never the merge
    of the jobs before it alone. `PhaseLog.Lowered` is counted with `Interlocked`.
  - Unreferenced functions: dropped already by the back end's live set (`Wasm/WasmModule.cs`, from the exports and the table through the
    calls and function references); nothing added.
  - Left before `Work.Each` (the inventory's SHARED rows): guarded-call fallbacks, type ids no node names, cast/unbox/init functions, the
    literal, static and thread-local tables' inserts (their order is the key's now, the insert is still a shared write), ldstr intern
    entries, data blobs (a (job, sequence) stamp), boxes, canonical struct arrays, tokens, waits, delegate methods, positions, scopes,
    frames, link/exception/throw sites, filter functions, table slots, module globals, preinit, universal arena and rt entries, the miss
    logs, `_why*`, `MarkIndirect`/`CoreCalled`, the solver's `Take`, the plan's memos (`ProgramBorrows`, `KeyTable`, `SetPool`, `SiteTokens`,
    `Inline.s_protos`, which is order-dependent in a recursive cycle) and the job's context on the compiler (`_compiling`, `LoweringPos`,
    `_dispatchWhy`; `RoundFacts.Current` is per thread and must be set on each worker).
- **As written, part three (code-first, build only; not yet tested).** A job's output is apart; the jobs still run one at a time, in list
  order, because SHARED rows remain on the job's path (the inventory lists them).
  - `LowJob` (`Lower/LowerJobs.cs`) is one job's context and output: `Compiling`, `LoweringPos`, `DispatchWhy` (the compiler's fields are
    now properties over the running job's, or the joined job's), the writes it deferred and its stand-ins. `RunJob` marks the thread
    (`t_job`, `LowModule.JobThread`) and sets `RoundFacts.Current`; `Join` (one thread, the jobs in list order) makes each deferred write by
    calling the same function the job would have, with the context it was asked in, then `Relocate` replaces the stand-ins in the job's
    code; `AddJobFunctions` puts a job's own functions (filters, `JobFunction`) right after its function.
  - Two treatments. A write the job does not read back is `Later`: the miss logs (`Require`, `Soft`, `NoteJobMiss`), diagnostics
    (`Report`), `_why*`, `CoreIndirect`, the intrinsics' flags, `Reflectable`'s other asks, the canon context's registration. A write
    whose result the job holds is a stand-in, one per key per job (`Stand`, `StandFn`, `StandAddr`, `StandInt`): guarded-call fallbacks,
    type ids no node names (the `Tid` symbol), cast/unbox/overridden functions, `IsInstFn` of a canonical base, static blocks, init flags,
    named statics and string literals (`JobAddr`), data blobs and field data (a blob of the same bytes), the table blobs, the runtime
    helpers (`RtFns`, `ThrowNew`, `DelegateNullThis`, `ArrayFn`, the parameterless `_x ??= AddFunction` getters: exceptions, activation,
    resources, canonical specs, delegates, finalizers, method pointers, plain counts, universal stubs), module globals (thread id, TLS
    base, throw site, watch counter), delegate target functions, closed-world and job-miss traps, an inlined callee's positions and
    inline scopes (the job's own method's are read in `PreCreate`), exception sites (a marked constant), and table slots (`Builder.I32Fn`
    leaves -1 in a job). The join makes each in the job's order of asks, the jobs in list order, so what the module gets does not depend
    on when a job ran.
  - A debug build asserts that the module (`AddFunction`, a new `TableSlot`, `InlineScope`), diagnostics and the converted tables are not
    written in a job (`AssertNotInJob`, `[Conditional("DEBUG")]`).
  - Left before `Work.Each`: the makers of Groups, Threads (locked struct, the part's slow paths, TLS blocks and thread statics), Handoffs,
    MdArrays, UniversalLowering, Statics (`CctorCheck`, init functions), `Preinit/Emit.cs`, `RtEntry`, `IlLiteral`, `Boxed`/`PlanOf`,
    `NoteToken`, `NoteBlockingWait`, the throw-site notes, `LinkSite`, `NoteTypeOf`, the canonical notes (`NoteCanon`, struct arrays,
    instance declarations, dynamic thread statics, `RdExpression`), `DictLayoutOf`; in the plan, an inlined callee's `Facts.Merge`, the
    inliner's and plan's counters, `Solver.Take` (it empties the held unit `Inline`'s prototypes read), and the solution's memos behind
    the owners' `Gate` (`KeyTable` ids and `SetPool` sets interned in ask order, `ProgramBorrows`, `SiteTokens`, the query flows,
    `Inline.s_protos`). The plan for the last: prototypes made before the jobs, callees first, with no callee of the same call-graph
    component inlined into a prototype; key ids above the frozen count local to the job; a set pool per worker.
- **As written, part four (code-first, build only; not yet tested).** The compiler's side of a job writes no shared table: every maker
  on its path is converted (the inventory in `Lower/LowerJobs.cs` gives each row's treatment). The jobs still run one at a time, because
  the solution's memos remain (below).
  - One helper for a function made per key on first ask: `JobFn(table, kind, key, name, signature, make)`, a stand-in per (kind, key) in a
    job whose real function the join makes once per key in the first asker's (job, ask) order: the linked struct, move and clear structs,
    locked structs, the move-take wrapper, md-array constructors, a type's static init and a preinitialized type's count init. The
    parameterless getters (`StandFn`: arena link/unlink at and `LateFn`'s, release live, the runtime and place locks, bulk, load retain,
    store ref, cctor enter/exit, check live, loop safe point, the universal locked/linked/id-answer functions) and the blobs and globals
    (`Stand`: universal info and implements tables, its context globals, the canonical info table, `RdExpression`, attribute data, frame
    methods, throw sites) likewise. Numbers given on first ask are `StandInt` in a marked constant (`I32Stand`): link sites, throw-site
    notes, a dictionary's slots (the slot's load reads it as an address in a job); a dictionary layout is a stand-in layout and blob.
  - `Later` (read only after the jobs): `NoteTypeOf`, `NoteToken`, `IlLiteral`'s set, `RtEntry` (its address read after the layout),
    `Boxed`'s plans, the cctor types, the TLS blocks and thread statics (the address reads the index by key after the layout), the canonical
    struct arrays, `NoteInstDeclared`, `NoteDynThreadStatics`, `RequestUniversalArena`, the escape's test notes, and in `PlanMethod` an
    inlined callee's `Facts.Merge` and direct callees.
  - Made in `PreCreate`: the group facts, `CanonActive` (so `CanonKnown` is fixed), the state functions; the compile-time static
    constructors (`PreinitAll`: every type the engine asked of and every live constructor's owner, in key order; after `PreCreate` a type
    not run is lazy).
  - The solver's unit: a job reads its own (`Peek`) and lowers the held body object itself (`JobBody`); `Take` and the body's release are at
    the join. The inliner's prototypes are made before the jobs (`Inline.MakeProtos`: every method of the call graph with a caller,
    components callees first, a prototype inlining no callee of its own component), then read only. The set pool is a worker's own while
    the jobs run (`WorkerPools`; sets are equal by content). Counters: `Interlocked` or under a lock.
  - Left before `Work.Each`: the solution's memos a plan reads and fills behind the owners' `Gate` in the job's order of asks: `KeyTable`
    ids interned after the solve, `ProgramBorrows`, the site tokens' store, the owners' query and asked flows (a held body's flow made on
    first ask from a body its own job changes in place), and the lazy memos that read another method's `HeldBody` (`TypeSets`,
    `SiteTokens`, `CloneTokens`).
- **As written, part five (code-first, build only; not yet tested).** A freeze stage between the solve and the jobs; the jobs still run
  one at a time, because the site tokens' queries remain (below). The memo table is in `Lower/LowerJobs.cs`' head.
  - The freeze stage (`ProgramSolution.FreezeForJobs`, after the signatures, mark `Solve: plan facts`): the owners' solve in every round
    and their key-shape index; the borrows' slot keys, ref-cast targets and every method's call and return effects
    (`ProgramBorrows.Freeze`); the keeper analyses (`MayKeep` with its lend entries, `OutKeeps`, `ReloadPath`) of every method in method-id
    order (their recursion cut made the answers depend on the order of asks); the type sets' fixed keys and reinterpretations.
  - The job layer (`Memory/JobLayer.cs`): in a job a shared memo is only read; an entry the job computes goes into its own table, let go
    when the job ends (`TryGet`/`Put`): the owners' key ids, inner keys and alias answers, the borrows' init-only, destroy and call
    effects of a method outside the solution, the type sets' alias cache. Its value is made from frozen inputs only, so it is what it
    would be right after the freeze, whatever ran before or beside the job.
  - `KeyTable`: frozen at the jobs' start (`ProgramSolution.Jobs`, after the prototypes); a key a job interns is its own, ids from the
    frozen count up in the job's order of asks (the plans intern keys of their own bodies: interning all of them beforehand would be
    every plan's work). No key id reaches the module, and none of the job's reaches a shared memo (those entries are the job's own); the
    owners' alias answers made before the freeze over fewer keys are let go (`IndexKeys`).
  - Bodies: a job lowers a copy of the held body (`OwnerFacts.JobCopy`: one `BodyCopy` per job, released with the held one at the join),
    so every lazy memo over another method's body reads the body as the solve saw it; the copy keeps node ids, so it is the held body's
    for the node-id facts, and its flow is its own (a local part per job; before, an untouched body's first plan reused the solve's
    query flow).
  - Left before `Work.Each`: the site tokens' queries (`TokFieldHolds`, `TokElementsHold(Exact)`, `TokSlotHolds`, `CloneSlotHolds`) swap
    the solution's type-set store for every thread (`TokScope`) and `ThreadEscape` asks them in a job (threaded programs): the store
    chosen per thread, or the answers made in the freeze stage for every field and element key; the plain dictionaries over held bodies
    in `SiteTokens`, `CloneTokens`, `TypeSets` (most asked only inside the solve: checked one by one, each then frozen or per job); the
    owners' `Gate` (one lock for every flow); a per-worker `LowBuilder` scratch.
- **As written, part six (code-first, build only; not yet tested).** The switch: `LowerJobs` runs the jobs on `Work.Each` (fewer than
  8 on the compile's thread, in list order); `RunJob` sets the job, `LowModule.JobThread`, `RoundFacts.Current` and the job layer on
  its thread, the set pool is the worker's; the join is unchanged. Mark `lower` is the jobs (timer `LowerJobs`) and the join.
  - The site tokens' queries: the token state is frozen in the freeze stage (`FreezeReads`, then `FreezeTokReads`) and a query reads it
    in place on its own thread (`TokRead`: the token mode is per thread, `_tokMode` = the swap's flag or this thread's read; the token
    store's alias lists, alias ids and cone sets chosen for it), with no swap and no new variable. The answers were not enumerable (a
    job may ask of any field or element type), so they are not precomputed; each is a function of the frozen state, kept in the
    existing concurrent memos. `TokSlotHolds`/`CloneSlotHolds` (they make variables) are asked only by the groups' solve and the handoff
    proof, before the jobs: `TokScope` asserts it is not in a job.
  - The type sets' read side: `FreezeReads` (written for the old parallel lowering, called by nothing) is called in the freeze stage, so
    `HoldsSet`/`ElementsHoldExactSet` (and `FieldHolds`, which the escape asks when the tokens are off) read the frozen state and make no
    variable; in a job with no lock. Their caches (`_coneSets`, `_exact`, `_realOf`, `_aliasById`, the token cones) are in the job's
    layer; `_allIndex` made at the freeze.
  - The plain memos over held bodies (`SiteTokens` `_fresh`, `_usersOf`, `_paramNoEscape`; `CloneTokens` `_shapes`, `_paramReadOnly`,
    `_nodeById`; `TypeSets` `_paramStores`, `_passThrough`): none is on a job's path (the token solve's registration, flow and audit,
    the leaf tops, the groups' solve); a debug assertion at each write (`JobLayer.AssertShared`).
  - The owners' `Gate`: taken outside the jobs only (`OwnerFacts.Lock`); `Unions` (equal key lists as one array, equal by content, so
    no answer depends on which is kept) in the job's layer in a job, under its lock outside. The held body's shared query flow asserts
    it is not made in a job.
  - Frozen or concurrent: the thread escape (made in the freeze stage now; its embedded structs and literal tokens made in `Freeze`;
    the class and empty-array caches concurrent memos of pure functions), the handoff proof (frozen), the group facts (frozen, two
    concurrent memos), the keeper analyses (frozen; their lock stays, for address-returning methods only).
  - The held body copy stays: a job may still read another method's held body (the escape's empty-array statics, a held body's flow
    and the keepers' lend on a miss of the frozen entries). The freeze stage stays serial: the per-method effects intern keys in the
    shared key table (`DeclaredEffects`, ids in ask order) and sets in the shared pool, so on the pool their ids would depend on timing.
  - Per-worker scratch: `Work.PerWorker` (keyed by `WorkerIndex`); the builder's block sets and work list (`Finish`, `Prune`) use it.
    The lowering's own work lists are still per function.

**ME-C.2 The low passes and the back end.**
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
  Commit `ME-C.2`.
- **First part done (2026-12-12, bytes unchanged in all 157 modules).** `Work.Each` (a fixed list, deep-stack
  workers); on every core now: the low verifier (and once, not twice), the bodies' translation, the encoder's locals
  pass, count pairs, loop loads, static loads, count constants, if convert, the null checks' expansion, `Fresh`'s
  rewrite, `MayThrow`'s and the loop-callee scans, share constants' key compare. In the tests' host `f449`'s low
  passes plus back end went from 13.5 s to 9.3 s; with the command line's settings they are 6.6 s (low 5.2, back 1.4).
- **Left** (`IL2NATIVE_TIMES=1`, `f449`): share constants 1.0 s, the inliner's two rounds 0.9 s, frame slots 0.8 s
  (it inlines callees' bodies while promoting: it needs the callees' bodies fixed first), the merges 0.7 s, the
  translation 0.7 s (it scales 2.8 times on 16 cores: allocation), no return 0.2 s; the key-based references and the
  sorted function list; the **workers** gate. Done after phase A, whose seconds are larger.
- The per-function low passes move into ME-C.1's job. What is left here is whole-module: its budget is 0.15 s for
  `f449`, so each such pass is linear in the module and its serial part only merges. A pass that cannot meet that
  (the inliner's rounds, frame slots reading callees' bodies) is redesigned to run per function on frozen callee
  summaries, or removed with the **numbers** gate showing what it was worth.
- **As written (code-first, build only; not yet tested).** The classification of every step is the table at the head of
  `IL/Lower/LowPasses.cs`.
  - Dead functions: `LowModule.MarkDead` right after the join (the back end's rule: exports and table roots, through calls,
    function constants and forwarders; the runtime's functions and the destructions are roots too, as a pass may call them
    later). A dead function is skipped by every optimising pass (float stores still run on it: SPEC 8); the back end marks
    again on the final bodies and translates a still-dead function as a trap (its encoder dropped it already). Dead
    functions no longer count as callers (inlining's one-caller rule, sharing's `Pays`) nor merge targets.
  - Per-function steps run in groups, one trip through the pool each (`Group`): simplify and empty cleanups; count pairs;
    loop loads, static loads and count pairs again; const branches, init and null checks, small blocks, init and null
    checks again; same base loads; count constants and if convert. The live list is one list, made again only after a step
    that forwards or adds bodies.
  - Summaries: `Graph.Scans` keeps each body's scan (throws itself, whom it calls) on the function (`LowFunction.CallScan`),
    made again only for a body changed since (`Graph.Touch` by the steps that report what they changed; `TouchAll` after the
    groups); `MayThrow` and `CallCounts` propagate from the scans. `Fresh`: each body's local fact once, in parallel; the
    fixpoint reads no body (same iteration as before). `NoReturn`: rounds over a frozen set, cuts per body in parallel, the
    next round only the callers of what was found. Count fast paths: the rewrite per body in parallel.
  - Whole module: merge identical bodies keeps one symbol table and each body's hash over its rounds (made again only for
    the bodies a round's forwarding changed). Share constants walks each body once per run (its key with the callees'
    groups left out, and the callees in order); a refinement round's hash adds the callees' groups to it, reading no body;
    the call rewrite is per body in parallel. The slots' fixpoint and the shared bodies stay serial.
  - The inliner's rounds and frame slots: decisions in parallel on the round's start; the rewrite by levels of the call graph's
    components, callees first (`Graph.Levels`, `Inliner.ByLevels`): a level's functions on every core, a recursion's
    functions one after the other in list order after them. Inline scopes made on a worker are the function's own (negative)
    and made the module's after the level, in list order (`LowModule.WithLocalScopes`, `ResolveScopes`).
  - Back end: final tidy and locals final one trip; the code section's bodies encoded on every core into their own buffers,
    written in index order.
  - Still serial: leaf releases (its memo reads destruction bodies other functions change), share constants' slots and
    shared bodies, the forwarders, the merges' grouping, the back end's frames, memory size, live set, indices, types and
    debug sections. Not done: per-worker scratch inside the passes (work lists, dominators shared by the verifier), a key
    cached across the two merges and the two sharing runs (it needs a body version every pass keeps).
  - May change the module (for **numbers** and `bytes-save`): an inlined or promoted callee is always the copy as its round
    leaves it (before, only when it came earlier in the list); `NoReturn`'s cuts as one set per round; the inline scopes'
    numbers; dead functions not optimised and not counted.

### Phase D: the compiler itself (R5; about 2.5 s to 1.5 s, `hello` 1.4 s to 0.5 s)

**ME-D.1 The compiler ships compiled.** Published ahead of time (NativeAOT; ReadyToRun only if something blocks
it), server collector, with what breaks under it fixed (reflection in the compiler's own code, the type system's
lazy loading). Start to first import in 50 ms, measured by a phase mark at the start of `Compile`. This task does
not depend on phases A to C and is done as soon as ME-P is: it also shortens every gate run.

As written (2026-12-12; published, not run: no gate, no compile with it yet):
- `dotnet publish src/Il2Native.Cli -c Release -r win-x64 -p:Aot=true -o artifacts/il2native-aot`: NativeAOT, speed
  preference, invariant globalization, server and concurrent collector and the 8 GiB heap limit built in (the speed
  gate's `DOTNET_TieredPGO=0` has no meaning without a JIT). 0 trim and AOT warnings (8 before: plugin loading, two
  `StackFrame.GetMethod` reports, a plugin's `Assembly.Location`). 20.8 MB on the homelab, ilc 12.3 s.
- Plugins (SPEC 12.1) are .NET libraries loaded at run time, which NativeAOT cannot do. The published compiler refuses
  `--plugin` with an error (feature switch `Il2Native.Plugins.IsSupported`, false there; the loading is trimmed away);
  the compiler on .NET (the default build, the package's) keeps them.
  **Owner's decision (2026-12-12)**: plugins must work in the fast compiler. The NativeAOT publish is a stand-in for
  timing the goal, not the product: the fast compiler that ships is the self-hosted one (SPEC 14), which loads a
  plugin's IL because IL2Native compiles all IL (SPEC 12.1). The refusal is a limit of the stand-in only.
  **Follows, after the gates pass**: the plugin interface becomes stage to stage (a plugin reads one stage's frozen
  result and changes what the next stage is given), in place of version 8's hooks matched by IL offset on re-imported
  bodies. SPEC 19's Invisible API example is not built yet; it is the case the new interface must make writable.
- The command line runs the compile on a 256 MB-stack thread, as the workers.
- Start-up marks under `IL2NATIVE_IL_PHASES`: `start main`, `start compile`, `start first import`, each with the
  milliseconds since the process started.
- `tools/goal-time.ps1` and `node tools/middle-gate.mjs goal`: the goal's numbers.
- Left: the goal gate's first run; the **full** and **bytes** gates with the published compiler (the module must be
  the same bytes as the JIT build's).

**ME-D.2 Reuse between builds.** Outside the goal (the goal is cache off); kept because it is what a user's second
build costs. The cache (`IL/Cache`: a method's import and its lowered body) is re-keyed for the
closed world as ThinLTO keys its backends: a method's lowered body is reused when its IL hash and the hash of the
frozen facts its lowering read are unchanged. The reads are recorded in order during lowering and compared by hash
(rustc's red-green marking), so a change elsewhere in the program that does not reach a method's facts does not
lower it again. Per-method summaries (ME-B.2, ME-B.3) are kept the same way, keyed by the IL hash alone. Target: a
second build of `f449` after a one-line change to the program lowers under 5% of its methods.
Gates: **full**, **workers**, the cache's own checks, **speed** (cache-on numbers). Commit `ME-D.2`.


### The end

The **goal** gate on `hello`, `f179`, `bench`, `f449` and Roslyn. Roslyn is first compiled when `f449` is under
about 10 s (after phase B) and at the end of every phase after that. The plan is done when the gate passes, or the
owner changes the goal on rule 10's report.

---

## 5. Parked (not on the way to the targets)

- Switch removal batches ME-5.1-07 and ME-5.1-34 (their patches are in `tests/out/middle` on the first machine and
  did not pass the gates) and ME-5.2 (delete what tested the switches: `tools/break-check.mjs`,
  `SpeedSwitchChecks.cs`, the break-twin comment lines, the CI steps). Done after phase B, when the code they touch
  has stopped moving.
- Moving every per-compile static into a compilation object (`statics.txt`): done only for the statics ME-C.1 and
  ME-B.4 meet. The rest is cleanup after phase C.

---

## 6. Methods taken from other compilers

Checked against each project's own documentation or source on 2026-12-12, but for the rows marked *not checked*
(the page could not be read; the method is from memory and is confirmed before its task starts).

| Method | From | Lands in |
|---|---|---|
| The scan is the compile with no back end, so it is a superset by construction; its results are reused, never recomputed | NativeAOT `ILCompiler` (IL scanner) | rule "one function, two callers", ME-A.1 |
| Static, conditional and (rare, expensive) dynamic dependencies; marking ends when no dependency is new | NativeAOT dependency graph | ME-A.3 |
| A method's summary is built once and applied to new facts; summaries are linear, with no loops | Dart type flow analysis | ME-B.2 |
| A set that grows too large widens to a cone and stops growing | Dart (wide cone); GraalVM Native Image saturation (*not checked*) | ME-B.2 |
| Interprocedural analysis bottom-up over call-graph components, callees summarized as parameter tags, flow-insensitive | Go escape analysis | ME-B.3 |
| Summary per function in parallel, whole-program propagation on summaries only, transformation per function in parallel | GCC IPA (LGEN, WPA, LTRANS); LLVM ThinLTO | ME-B.3 |
| Reuse keyed by the hash of the body and of the analysis results that reach it | LLVM ThinLTO cache | ME-D.2 |
| Reads recorded in order; a result is reused when the hashes of what it read are unchanged | rustc red-green incremental compilation | ME-D.2 |
| A per-function pass may read frozen module state, never write it, never read another function | Binaryen function-parallel passes | ME-C.2 |
| Duplicate elimination: hashes computed in parallel into a pre-sized table, merged in order | Binaryen `DuplicateFunctionElimination` | ME-C.2 |
| Analysis feeds per-function code generation jobs on many threads; one thread joins results (27% wall time on Zig's own build) | Zig self-hosted back ends | ME-C.1 |
| Shared tables sharded, read without a lock, 32-bit indices instead of pointers | Zig `InternPool` | ME-C.1, ME-B.1 (flat bodies) |
| Locked shared tables stop scaling past 4 threads; arenas are per worker | rustc parallel front end | ME-C.1, ME-B.4 |
| Functions share no data and are compiled independently; the compile context is reused (*reuse not checked*) | Cranelift | ME-C.1 |
| Every step parallel; a conflict is decided by a stable priority, never by arrival order | mold (*not checked*) | rule 6, ME-C.2 |
| All items to generate are collected from the roots before code generation, in parallel | rustc monomorphization collector | the freeze (ME-A.2), ME-B.4 |

Looked at and not taken:

- **Demand-driven queries for the whole compile** (rustc, Roslyn): good for an editor, but a whole-program fixed point
  cannot be asked for piecemeal. Only the reuse rule (red-green) is taken.
- **Code generation partitions** (rustc's codegen units, GCC's LTRANS partitions): they exist to feed a slow external
  back end. Here the unit is the method.
- **A separate optimizing mid-end pass manager** (LLVM, Binaryen's pass lists): passes stay fused per method.
  Cranelift's move of GVN, LICM and alias analysis into one pass is the direction for the low passes if ME-B.1's
  numbers point at them.
- **A baseline tier** (V8 Liftoff: one pass, no IR, code 50 to 70% slower): a fast build mode that skips part of the
  solve would be the equivalent. It trades the memory model for build time, which SPEC 2.1 rules out; it is the
  owner's decision and is not planned here.
