# Middle-end rebuild: execution plan

The design is `docs/SPEC.md` section 2.1. This file is the work order that reaches it. It is deleted when the last phase lands.

Revised 2026-12-12 after the first run (phases 0 and 5 done, phase 1 at 133 of 157 programs): section 4 is the order from here.

---

## 1. Why this exists

The compiler today (`src/Il2Native/IL`) does this for one compile:

1. The dataflow engine (`IL/Reach/Dataflow/Engine.cs`) reaches the program and imports every method, some several
   times (an import is redone when a fact it read changes).
2. `CompileDataflow` in `IL/Lower/Dependencies.cs` then loops (`for (int resume = 0; ; resume++)`). Each pass makes a
   fresh `IlCompiler` (`FreshRound`), reaches the program again (`ReachPhase`, `Memory/Solver.cs`, which imports the
   methods again), solves the memory model for the whole program (`SolvePhase`) and lowers the whole program
   (`LowerPhase`).
3. Lowering asks for things the engine did not mark (`Require` in `Dependencies.cs` records each as a `FlowMisses`
   entry). The loop then resumes the engine and starts the pass again. Up to 5 passes, plus scanner passes
   (`ScanRoots`, `DryScan.cs`, `GeneratorScan`).
4. `Compile` in `IL/Lower/Threads.cs` can restart all of that when a feature (threads, generations, first-chance,
   frames) is found late.

The target (SPEC 2.1): scan once, freeze, solve once, lower once. A lowering request for something unmarked is a
build error. No resume, no round, no restart.

Vocabulary used below:

- **the engine**: `IL/Reach/Dataflow` (nodes: `MethodNode`, `ConstructedNode`, `SlotUseNode`, `RuntimeHelperNode`;
  sources: `MethodSource`, `LoweringNeedsSource`, `ReflectionSource`).
- **a miss**: one `FlowMisses` entry. `IL2NATIVE_DATAFLOW_MISSES=<file>` appends every miss of a compile to a file
  (columns: program, resume, node kind, primary, what, by, node).
- **a request**: a call in lowering to `FunctionFor`, `VariantFor`, `Constructed`, `DispatchFor`, `Require`,
  `CoreMethod` or `TryCoreMethod`.
- **the old path / the closed path**: the loop above / the single pass this plan builds.

---

---

## 2. Rules

1. **One worktree, one branch.** All work is on branch `middle-end`, one task at a time, committed there with the
   subject `ME-<id>: <what changed>`. `main` and the owner's checkout are not touched; the owner merges.
2. **Heavy runs are on the homelab** (`ssh homelab`, checkout `C:\Users\Levi\il2native-middle`): every suite, gate
   and timing. Never on the owner's PC. One full-suite run at a time; every compile's heap is capped
   (`DOTNET_GCHeapHardLimit=0x200000000`).
3. **No new switches** beyond the ones a task names, and no old code path kept beside a new one past its task.
4. **Never weaken a test to pass a gate.** A test a task makes meaningless is deleted, and the commit says so.
5. **Not changed by this plan**: the back end (`src/Il2Native/Wasm`), the runtime sources (`src/Il2Native/Upstream`),
   the type system (`src/Il2Native/Core/TypeSystem`).

---

## 3. Gates

All commands run from the repository root, on the homelab.

| Gate | Command | Passes when |
|---|---|---|
| **build** | `dotnet build il2native.sln -c Release -v q -nologo` | 0 errors |
| **quick** | `node tools/il-tests.mjs --no-build --modes shipped f0 f1 c0 c1 t0 t1 r0 r5 dataflow solver needs reflect split import size borrows groups` | no failure that is not in `tests/out/middle/baseline-fail.txt` |
| **full** | `node tools/il-tests.mjs --modes shipped,checked` | the same, over everything |
| **numbers** | `node tools/middle-gate.mjs compare` | no number worse than the baseline beyond its tolerance |
| **same-bytes** | `node tools/middle-gate.mjs bytes` | every module of the quick set is byte-identical to the old path's (`tests/out/middle/bytes`; never `bytes-save` before the cutover) |
| **closed** | `node tools/middle-gate.mjs closed` | no program that compiled closed stops compiling; each module is identical to the old path's, or its tests pass and its size is within 1% |
| **order** | `node tools/middle-gate.mjs order` (after **closed**) | every program of the closed set still compiles, passes its tests and lowers the same methods (the list the tests write beside each module) and has the same size within 1% (the low passes work in function-index order: ME-3.3) when the method asked for last is lowered first |

- **same-bytes** holds until the cutover (ME-1.11): the old path stays what the closed path is compared with.
- **closed** writes `tests/out/middle/closed-groups.txt`: what lowering still asked for, grouped, most programs first.
  A group's text is `node kind | what (gen A < B < C)`: A, B, C are the compiler's own functions that asked, innermost
  first; with no `(gen ...)` a method's lowering asked.
- A phase ends with **full** and **numbers**.

---

## 4. Tasks

### Done

- Phase 0 (baseline, `tools/middle-gate.mjs`, the inventories).
- ME-1.1: `IL2NATIVE_CLOSED=1` runs the closed path: the engine may still be resumed *before* lowering (the plan's
  keys, `ScanRoots`; at most 24 times), lowering runs once, and anything lowering asks for that the engine did not
  mark fails the compile with a list.
- ME-1.4, about 40 groups: 133 of the quick set's 157 programs compile closed (commit c094af03).
- Phase 5 but for what its section lists.

### What the first run taught (each is a rule from here)

- **Marking is emitting.** A marked helper's body is compiled: marking every runtime helper up front grew modules by
  up to 50%. A helper is declared by lowering's exact condition, as a constructed type is.
- **One function, two callers.** The condition under which lowering needs a thing is one function that the
  declaration and lowering both call; the logic is never copied.
- **`ScanRoots` is debt.** Its closed-path rules run after the fixed point and each may resume the engine. They were
  put there because a declaration in an engine source changes the old path's bytes. No rule is added to it for a
  need an engine source can declare under `IlCompiler.ClosedPath`; the ones there are folded in ME-1.12.
- **Lowering's own state is a hidden round.** A fact lowering fills as it goes and reads elsewhere (`CanonNow`'s
  fat signatures, f183) worked only because an earlier round filled it. The closed path's error does not see these;
  the **order** gate does.

### Phase 1: the closed world (the rest)

**ME-1.7 Time the closed path.** No code change.
- `node tools/compile-bench.mjs --programs hello,bench,package old= closed=,IL2NATIVE_CLOSED=1` on the homelab, and
  the same for `f449` with `middle-gate`'s compile part if it compiles closed. Record wall time, peak memory, the
  engine resumes of each path and the per-phase split into `tests/out/middle/closed-times.txt`.
- The result orders the rest: if the scan's resumes are a large share of the closed time, ME-1.12 moves before
  ME-1.10.
- **Done (2026-12-12, homelab, 81 programs).** A program the old path never resumes (most) takes the same time closed.
  One it resumes 2 to 4 times is 8 to 15% faster closed, with 1 or 2 scan resumes left; `f449` is 73 s old and 38 s
  closed (it does not compile closed yet). The split of `f179` closed: the engine's first fixed point is most of
  `r1 reach` (4,612 imports, 4,163 of them redone) and the solver's own reach 0.3 s of it; each scan resume pays a
  solve and signatures again (two of three thrown away); lower, the low passes and the back end are half the total,
  the low passes the largest single phase.

**ME-1.8 The order gate.**
- A diagnostic switch, `IL2NATIVE_LOWER_ORDER=last`, lowers the method asked for last first (serially).
  `middle-gate.mjs order` builds the closed set that way and compares each program with the closed run: it compiles,
  its tests pass, its size is the same. (Not its bytes: functions are numbered in the order they are asked for until
  ME-3.3 fixes the list before lowering; from then the gate compares bytes.)
- Each difference is a fact lowering fills as it goes: it moves to the scan (as the fat signatures did) or is
  computed before lowering. Known suspects: `CanonNow.Known`, the two owner sets beside it
  (`s_rdOwners`, `s_staticOwners`), and `MethodSource`'s `_topReceiverMethods` (order of imports, not of lowering:
  checked by `IL2NATIVE_ENGINE_WORKERS` 1 against 8).
- Gates: **closed**, **same-bytes**, **order**. Commit `ME-1.8`.
- **Done (2026-12-12).** `order: 133 modules, 0 depend on the order: PASS`. Both orders lower the same methods. The
  modules still differ by a function or two in 45 programs: the low passes work in function-index order (ME-3.3).

**ME-1.9 The solver does not reach** (was ME-2.1; moved here because the largest group left, `Late | late import`,
is the solver finding methods by itself).
- On the closed path `ReachPhase` does not discover or import: it loads each live method's import from the engine's
  result and each constructed type, in id order. A method lowering asks for that the solver does not have is the
  closed path's error.
- What only the discovery needed (`ImportBatch`, `LateMethods`, `NeedsAnotherRound`, `RootExternal`, the seeds) is
  bypassed on the closed path and deleted in ME-1.11.
- Gates: **closed** (the late-import group is gone or names real misses), **same-bytes**, **quick**. Record
  `r1 reach` for `f449` before and after (`IL2NATIVE_IL_PHASES=1`). Commit `ME-1.9`.
- **Measured (ME-1.7):** the late imports are methods the scan never marked (ME-1.10's work, not this task's), and
  the solver's reach is 0.3 s of `f179`'s 7 s reach. This task is a cleanup, not a speed-up.

**ME-1.10 The remaining groups.** One group of `closed-groups.txt` per commit, `ME-1.4: <the group>` as before,
until all 157 compile closed. Most of what is left is a generator deciding from what lowering has accumulated
(`RequestArrayTypes`, `BoxFromIdRound`, `RequestActivation`, `RequestMemberRecords`, `AttributeFactory`,
`RequestFinalizers`): its input becomes the frozen scan result, read by the generator and the declaration alike.
- Also here: the canonical programs' +1.2% (the whole-type `ReflectedNode` of an open definition's shared instance
  pulls in the ignore-case lookup): narrowed to the members lowering's records list.
- Gates per commit: **closed**, **same-bytes**, **quick**, **order**.

**ME-1.11 Cut over and delete** (was ME-1.5 and ME-1.6, as one step: two paths are what force closed-only rules).
- When all 157 compile closed: **full** with `IL2NATIVE_CLOSED=1`, and **numbers**. Programs that fail go back to
  ME-1.10.
- Then the closed path is the only path. Deleted: the resume loop after lowering and what only it uses in
  `Dependencies.cs` (`MaxResumes`, discovery rounds, merged resumes, `GeneratorScan`, quick rescans),
  `IL/Lower/DryScan.cs`, the restart logic in `Threads.cs` (`PredictionMissed`, the speculation statics,
  `Confirmed`, `EarlyStop`) once features are facts of the fixed point, `SeedNext`, `_seedNeeds`, the solver's
  discovery (ME-1.9), the `IL2NATIVE_CLOSED` switch, and the tests of the deleted mechanisms (listed in the commit).
- `bytes-save` is run once after it: the closed path's modules are the new **same-bytes** reference.
- Gates: **full**, **numbers**. Commit `ME-1.11`.

**ME-1.12 Scan once.** The closed-path rules of `ScanRoots` move into engine sources (`LoweringNeeds`, the
reflection and instantiation sources), each declared when its node is processed, until the engine is not resumed
before lowering. A rule that needs the solve's result (the plan's keys, the groups) is the exception: listed in the
commit with the reason. Gates: **full**, **numbers** (compile time must not grow). Commit `ME-1.12`.

### Phase 2: import once

**ME-2.2 The engine keeps the raw import.**
- Today each processing of a `MethodNode` imports the method from IL again (`ImportMethod` in `IL/Lower/Phases.cs`,
  `Facts.Import`). Split it: (a) the raw import, `Importer.Import(m, il)`, which reads no fact; (b) the evaluation
  with facts (constant propagation, the summary, the import facts).
- Keep (a) per method for the whole compile. Each processing copies it (`Ir/BodyCopy.cs`) and runs (b) on the copy.
- First confirm (a) reads no fact, no feature and no switch that can differ between two processings of the same
  method. If it does, list the reads in the commit message and move each into (b).
- Gates: **quick**, **same-bytes**. Commit `ME-2.2`.

**ME-2.3 Count the re-evaluations.** Add to the `dataflow: fixed point:` trace line the number of raw imports and
the number of evaluations. For `hello`, `bench` and `f449`, record raw imports (must equal methods), evaluations,
and the engine's time, in `tests/out/middle/import-once.txt`. Commit `ME-2.3`.

### Phase 3: one compilation object, then all cores

**ME-3.1 Move per-compile statics into the compilation.** (One directory of `statics.txt` at a time: `IL/Ir`,
`IL/Reach`, `IL/Memory`, `IL/Lower`, `IL/Opt`, `IL/Cache`, `IL/Plugins`.)
- For every field marked `per-compile state` or `memo`: make it an instance field of the object that already owns
  that part of the compile (`IlCompiler`, `ProgramFacts`, `ProgramSolution`, `Solver`, the engine), reached through a
  parameter or an existing reference. Do not add a new static accessor (no `Current`).
- `scratch` fields become locals or `[ThreadStatic]`. `switch` and `constant table` fields stay.
- `RoundFacts.Current`, `Ir.Constants.*` and `Inline.PreinitedType` are per-compile state: they move too.
- Gates per directory: **quick**, **same-bytes**. Commit `ME-3.1-<directory>`.

**ME-3.2 Engine imports on all cores by default.**
- `EngineExecutor()` in `Dependencies.cs`: the default is one worker per core, at most 8 (it is off by default today
  because imports were not thread-safe).
- Gate: build the quick set's modules with `IL2NATIVE_ENGINE_WORKERS=1` and with `8`, three times each; all
  byte-identical (use `middle-gate.mjs bytes`). A difference is a remaining shared state: find it with the differing
  program, fix it as in ME-3.1, and run again. Then **full**. Commit `ME-3.2`.

**ME-3.3 Lowering on all cores.**
- With the world closed, a method's plan and lowering read only frozen data. Replace the wave and replay machinery
  (`IL/Lower/ParallelLowering.cs`, `IL/Cache/SymbolLog.cs`, the serial fallbacks) with: the list of methods to lower
  is fixed before lowering starts, in id order; each method is planned and lowered on a worker into its own function
  object; functions are added to the module in id order after all are done.
- Whatever lowering still creates on demand while lowering a method (a function for a callee, a type id, a data
  block, a string literal) must be created before the parallel part, from the frozen program, or be a lookup.
  List each such creation first (`requests.txt` is the starting point) and report the list before changing code.
- Gates: **full**, **numbers**, and byte-identical modules with 1 and 8 workers, three runs. Commit `ME-3.3`.

### Phase 4: the layered solve (decided after phases 1 to 3 are measured)

SPEC 2.1 requires the solve in three layers, each working on what the earlier ones left open. Today's analyses
(`IL/Memory`: type sets, site tokens, owners, groups, signatures, thread escape) run over the whole program each.

- **ME-4.1**: with `IL2NATIVE_IL_PHASES=1`, record each solve step's time and allocation for `bench`,
  `f449` and the frames program into `tests/out/middle/solve-times.txt`. No code change.
- **ME-4.2 onward** need a design pass over `IL/Memory` first: which objects layer 1 and layer 2 settle, and how
  site tokens and groups are restricted to the rest without losing a proof. Whether the phase is done at all is
  decided from ME-4.1's numbers and the compile times measured after phase 3.

### Phase 5: remove the switch bloat (done, but for the two batches below and ME-5.2)

SPEC 7 now says optimizations have no switches of their own. Left: batches ME-5.1-07 and ME-5.1-34 (their
patches are in `tests/out/middle` on the first machine and did not pass the gates), and ME-5.2.

**ME-5.1-<directory>** For each file of the directory:
- Remove every `IL2NATIVE_NO_*` switch and every `IL2NATIVE_*_BREAK`, `*_WITHOUT`, `*_ALWAYS`, `*_FORCE` switch:
  keep the code that runs when the variable is unset, delete the other branch and the field.
- **Keep**: `IL2NATIVE_NO_THREADS`, `IL2NATIVE_MEM_NAIVE`, `IL2NATIVE_COUNT_RC*`, `IL2NATIVE_IL_CHECKED`,
  `IL2NATIVE_FRAMEWORK`, `IL2NATIVE_CACHE*`, `IL2NATIVE_PARALLEL`, `IL2NATIVE_ENGINE_WORKERS`,
  `IL2NATIVE_PROCESSORS`, and every switch that only prints or writes diagnostics (`*_TRACE`, `*_DUMP`, `*_STATS`,
  `*_WHY`, `IL2NATIVE_IL_*`). Also keep any switch a file under `tools/` or `.github/` sets for a purpose other than
  testing that switch; list those in the commit message.
- Gates: **quick**, **same-bytes**. Commit `ME-5.1-<directory>`.

**ME-5.2** Delete what tested the switches: `tools/break-check.mjs`, `tests/Il2Native.IL.Tests/SpeedSwitchChecks.cs`,
the break-twin comment lines in test programs, test checks that set a removed switch, and the CI steps that ran them.
Gate: **full**. Commit `ME-5.2`.

### Phase 6: flat method bodies (decided after phases 1 to 3 are measured)

SPEC 2.1's storage rule (bodies as flat arrays addressed by ids) changes `Core/Ir`, the importer, every pass and the
back end's reader. It needs its own plan, written after phases 1 to 3 have landed and been measured.

