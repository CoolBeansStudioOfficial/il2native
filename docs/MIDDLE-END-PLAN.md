# Middle-end rebuild: execution plan

The design is `docs/SPEC.md` section 2.1. This file is the work order that reaches it. It is written so that an agent
with no other context can pick up one task and finish it. It is deleted when the last phase lands.

Read sections 1 to 3 before any task. Then do exactly one task from section 4.

---

## 1. Why this exists (the facts every agent needs)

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

## 2. Rules for every agent

1. **One worktree, one branch, one task at a time.** All work happens in the worktree the orchestrator names, on
   branch `middle-end`, and tasks run one after another, also the ones marked parallel. Commit directly on
   `middle-end`. Never push. Never touch `main` or the owner's checkout.
2. **Touch only the files your task names**, plus files you must change to keep the build green. If a task needs a
   file another running task owns, stop and park (rule 8).
3. **Do not redesign.** The design is SPEC 2.1 and this file. If the task as written cannot work, park it; do not
   invent a different approach.
4. **Do not change `docs/SPEC.md`**, the back end (`src/Il2Native/Wasm`), the runtime sources
   (`src/Il2Native/Upstream`) or the type system (`src/Il2Native/Core/TypeSystem`).
5. **No new switches.** Do not add an `IL2NATIVE_*` environment variable unless the task names it. Do not keep an old
   code path beside a new one unless the task says so.
6. **Never weaken a test to pass a gate.** Do not edit a test program's expected output, skip a test, or raise a
   limit. A test your task makes meaningless (it tests code the task deletes) is deleted, and you say so in the commit.
7. **Commit when the task's gate passes**, with the subject `ME-<id>: <what changed>`. One commit per task is best.
   The task id in the subject is how progress is tracked: a task is done when `git log --grep "^ME-<id>:"` finds it
   on the integration branch.
8. **Parking.** If the gate still fails after 3 honest attempts, or the task is blocked, stop. Append a note to
   `tests/out/middle/parked.md`: the task id, what you tried, the exact failing output (first 40 lines), and what you
   think is needed. Leave your branch as it is. Do not commit broken code to it as "done". Then end.
9. **Run in the foreground.** Run every build and gate as a foreground command with a 10 minute timeout and wait for
   it. Never start a command in the background. Never run the **full** gate: the orchestrator runs it.
9a. **Heavy runs.** One full-suite run at a time on the machine. Cap every compile's heap:
   `DOTNET_GCHeapHardLimit=0x200000000`. Never run the self-compile unless the task says so.
10. **Report in five lines or fewer**: task id, done or parked, the commit, the gate's result line, anything the
    next task must know.

---

## 3. Gates

All commands run from the repository root.

| Gate | Command | Passes when |
|---|---|---|
| **build** | `dotnet build il2native.sln -c Release -v q -nologo` | 0 errors |
| **quick** | `node tools/il-tests.mjs --no-build --modes shipped f0 f1 c0 c1 t0 t1 r0 r5 dataflow solver needs reflect split import size borrows groups` | no failure that is not in `tests/out/middle/baseline-fail.txt` |
| **full** | `node tools/il-tests.mjs --modes shipped,checked` | the same, over everything |
| **numbers** | `node tools/middle-gate.mjs compare` (task ME-0.2 writes it) | no number worse than the baseline beyond its tolerance |
| **same-bytes** | `node tools/middle-gate.mjs bytes` | every module of the quick set is byte-identical to the one built before the task |

- A task names its gates. `build` is always implied.
- **same-bytes** is for refactors only: tasks that must not change what the compiler emits. A task that changes
  output on purpose says so and does not use it.
- A phase ends with **full** and **numbers**, run by the integrator (section 5).

---

## 4. Tasks

Phases run in order. Inside a phase, tasks run in the order given unless marked **parallel**.

### Phase 0: baseline (serial)

**ME-0.1 Build and record the baseline failures.**
- Run `node tools/build-corelib.mjs` (the framework in `artifacts/framework` must match this commit), then **build**.
- Run **full** once. Write the names of every failing job, one per line, sorted, to
  `tests/out/middle/baseline-fail.txt`. Copy `tests/out/il-times.json` beside it.
- Done when: the file exists and a second run of **quick** reports no failure outside it.
- No commit (the files are under `tests/out`, which git ignores). Report the pass and fail counts.

**ME-0.2 Write `tools/middle-gate.mjs`.**
- Read the header comments of `tools/bench.mjs`, `tools/frames.mjs`, `tools/rc-share.mjs`, `tools/size-report.mjs`
  and `tools/compile-bench.mjs`. Use them; do not reimplement them.
- `node tools/middle-gate.mjs baseline` records, into `tests/out/middle/baseline.json`:
  - per benchmark kernel and frames scene: executed share of count operations removed (rc-share), peak memory,
    worst frame time, module size;
  - for `hello`, `bench` and test program `f449`: compile wall time, peak private memory, and the number of resumes
    (count the `dataflow: resume` lines printed with `IL2NATIVE_IL_ROUNDS_TRACE=1`; the line
    `dataflow: lowered after N resumes` gives N).
- `... compare` measures the same and exits 1 if: a removed share drops by more than 0.2 points, a module grows by
  more than 1%, peak run memory grows by more than 2%, a worst frame grows by more than 15% in two runs out of
  three, compile time grows by more than 10%, or resumes increase. It prints one table.
- `... bytes-save` builds the quick set's modules into `tests/out/middle/bytes/` (the test runner keeps each
  program's module; read `tests/Il2Native.IL.Tests/Program.cs` to find where, or add a `--keep-modules <dir>` option
  to the worker). `... bytes` rebuilds and compares with `cmp`.
- Gate: run `baseline`, then `compare` twice; both pass. Run `bytes-save`, then `bytes`; it passes.
- Commit `ME-0.2`.

**ME-0.3 Inventories.** Write these files under `tests/out/middle/`. No code changes, no commit.
- `requests.txt`: every request call site in `src/Il2Native/IL/Lower` (file:line, the method called, the enclosing
  method). Use grep for `FunctionFor(`, `VariantFor(`, `Constructed(`, `DispatchFor(`, `Require(`, `CoreMethod(`,
  `TryCoreMethod(`.
- `misses.tsv`: run **quick** with `IL2NATIVE_DATAFLOW_MISSES` set to an absolute path. Then write
  `misses-summary.txt`: the misses grouped by (node kind, the `what` text with names removed), with a count and three
  example programs for each group, largest group first.
- `statics.txt`: every mutable static field in `src/Il2Native/IL` outside `TypeSystem` (a `static` field that is not
  `readonly` and not `const`, and every `static readonly` field whose type is a mutable collection or holds
  per-compile data), with file:line and one of: `switch` (read from the environment), `memo`, `per-compile state`,
  `scratch`, `constant table`.
- `features.txt`: every read of `Ir.Constants.Threads`, `.Generations`, `.FirstChance`, `.Frames` (grep
  `Constants\.`), with file:line and whether the reading code runs in the engine or an import (before lowering) or
  only in lowering.

### Phase 1: the closed world

This is the phase that matters most. Its end state: every program compiles with one engine run, one solve and one
lowering, and the loop is deleted.

**The one rule for this phase.** When lowering needs something, the decision of whether it is needed must be made by
one function that both the engine and lowering call. Find the condition in lowering, move it into a function that
depends only on the IR operation, the types and the engine's facts, and call that function from an engine source to
declare the node. Never write a second rule that guesses what lowering will do. `ScanRoots` and `DryScan.cs` are
examples of the guessing this phase removes; do not extend them.

- A **helper** (a `RuntimeHelperNode`, a core method lowering calls) may be declared whenever it might be needed.
  Lowering only emits what it asks for, so an unused helper costs nothing in the output.
- A **constructed type** (`ConstructedNode`) must be declared exactly: by the same condition under which lowering
  constructs it.

**ME-1.1 Add the closed path as a mode.**
- In `CompileDataflow`, when the environment variable `IL2NATIVE_CLOSED` is `1` (a temporary migration switch, removed
  in ME-1.6): run the engine once; make one compiler with `FreshRound`; run `ReachPhase`, `SolvePhase` and
  `LowerPhase` once; do not call `ScanRoots`, `GeneratorScan` or any resume; do not run discovery rounds.
- After `LowerPhase`, collect what the old path would have resumed for: the unmarked plan keys (`PlanKeys()`), the
  `FlowMisses` entries, the refused static constructors (`RefusedCctors`), `BoxFromIdSeeds`, and the solver's late
  methods. If `IL2NATIVE_DATAFLOW_MISSES` is set, append them all to that file (use node kind `PlanKey`, `Refused`,
  `BoxFromId`, `Late` for the ones that are not `FlowMisses`).
- If any were collected, the compile fails with one error that lists the first 20.
- The default path is unchanged. Gates: **quick**, **same-bytes**.
- Then run **quick** with `IL2NATIVE_CLOSED=1` and the misses file set; it will fail for many programs. Write
  `tests/out/middle/closed-worklist.txt`: the collected entries grouped as in ME-0.3, largest group first, with the
  programs each group fails. Commit `ME-1.1`.

**ME-1.2 Features become facts.** (Uses `features.txt`.)
- Today a feature is a static (`Ir.Constants.Threads` and the others), set before the compile, and a compile that
  finds the feature's method late is run again (`Compile`, `CompilePass`, `EarlyStop` in `Threads.cs`).
- In the closed path: a feature is on exactly when the engine's fixed point has marked its method (the same methods
  `EarlyStop` watches). Lowering reads it from the engine's result.
- Every read listed in `features.txt` as running in the engine or in an import must stop reading the static. It reads
  an engine cell instead (see how `MethodSource` reads cells through its context, so that the node is processed again
  when the cell changes), or the code moves to lowering if it only shapes emitted code.
- In the closed path `Compile` calls `CompilePass` once and never catches `PredictionMissed`.
- Gates: **quick**, **same-bytes** on the default path; with `IL2NATIVE_CLOSED=1`, the thread programs (prefix `t0`)
  no longer fail for a feature reason. Commit `ME-1.2`.

**ME-1.3 Helpers are declared up front.**
- `IL/Memory/LoweringCalls.cs` lists every core method lowering calls by itself. In the closed path,
  `LoweringNeedsSource` declares a `RuntimeHelperNode` for each, under the narrowest condition that is cheap to state
  in the engine (for example: only when the threads fact is on, only when some constructed type has a finalizer,
  only when a cycle-capable type is constructed). When no such condition is obvious, declare it always.
- A helper's arguments come from generated code: declare them unknown, as `CoreCalled` does today.
- Check the cost: with `IL2NATIVE_CLOSED=1`, `hello`'s module must not grow by more than 1% against the default
  path, and its engine must not mark more than 10% more methods (the `dataflow: fixed point:` line). If it does, a
  helper's body is pulling in code: narrow that helper's condition.
- Gates: **quick** on the default path; the `RuntimeHelperNode` and `PlanKey` groups are gone from a fresh
  `closed-worklist.txt`. Commit `ME-1.3`.

**ME-1.4 Remove one group from the worklist.** (Repeat this task until the worklist is empty.)
- Regenerate `closed-worklist.txt` as in ME-1.1. Take the largest remaining group.
- Find the request site (the `by` and `what` columns, `requests.txt`, and `IL2NATIVE_DATAFLOW_MISSES`' text).
- Apply the phase's one rule: move the condition into a shared function and declare the node from an engine source.
  For a constructed type the condition must be exact.
- Done when: the group is gone from the worklist for every program of the quick set, no new group appeared, and on
  the default path **quick** passes. Check `hello` as in ME-1.3.
- Commit `ME-1.4: <the group>`. If the same group survives three attempts, park it with the three approaches tried,
  and take the next group.
- Stop repeating when the worklist is empty, or when every remaining group is parked.

**ME-1.5 Closed is the default.** (Only when the worklist is empty and nothing from ME-1.4 is parked.)
- The closed path becomes the only path when `IL2NATIVE_CLOSED` is not `0`. Run **full** and **numbers**.
- This task changes output on purpose. Numbers must hold; sizes may differ within the tolerance.
- Programs that fail only on the closed path go back to ME-1.4 as worklist groups. Do not commit until **full**
  passes. Commit `ME-1.5`.

**ME-1.6 Delete the old path.**
- Delete: the resume loop and everything only it uses in `Dependencies.cs` (`MaxResumes`, discovery rounds, merged
  resumes, `ScanRoots`, `GeneratorScan`, quick rescans), `IL/Lower/DryScan.cs`, the restart logic in `Threads.cs`
  (`PredictionMissed`, the speculation statics, `Confirmed`, `EarlyStop`), `SeedNext`, `_seedNeeds`, the
  `IL2NATIVE_CLOSED` switch, and every `IL2NATIVE_*` switch that only selected among the deleted code.
- Delete tests that test the deleted mechanisms (resume counts, late requesters, discovery rounds). List them in the
  commit message.
- Gates: **full**, **numbers**. Commit `ME-1.6`.

### Phase 2: import once

**ME-2.1 The solver does not reach.**
- With the world closed, the program is the engine's live set. `ReachPhase` must not discover or import: it loads
  each live method's import from the engine's result (the import the engine made last for that method, with its
  summary and facts) and each constructed type, in id order.
- Delete from `Memory/Solver.cs` what only the discovery needed: the work queue's imports, `ImportBatch`, late
  imports (`LateMethods`, `NeedsAnotherRound`), `RootExternal`, the seeds. A method lowering asks for that the solver
  does not have is a compile error.
- Gates: **quick**, **numbers**. The phase log's `r1 reach` for `f449` (run with `IL2NATIVE_IL_PHASES=1`) must drop
  by at least half; put both numbers in the commit message. Commit `ME-2.1`.

**ME-2.2 The engine keeps the raw import.**
- Today each processing of a `MethodNode` imports the method from IL again (`ImportMethod` in `IL/Lower/Phases.cs`,
  `Facts.Import`). Split it: (a) the raw import, `Importer.Import(m, il)`, which reads no fact; (b) the evaluation
  with facts (constant propagation, the summary, the import facts).
- Keep (a) per method for the whole compile. Each processing copies it (`Ir/BodyCopy.cs`) and runs (b) on the copy.
- First confirm (a) reads no fact, no feature and no switch that can differ between two processings of the same
  method. If it does, list the reads in the commit message and move each into (b).
- Gates: **quick**, **same-bytes**. Commit `ME-2.2`.

**ME-2.3 Count the re-evaluations.** No code change beyond the trace line.
- Add to the `dataflow: fixed point:` trace line the number of raw imports and the number of evaluations. For
  `hello`, `bench` and `f449`, record raw imports (must equal methods), evaluations, and the engine's time, in
  `tests/out/middle/import-once.txt`. Commit `ME-2.3`.

### Phase 3: one compilation object, then all cores

**ME-3.1 Move per-compile statics into the compilation.** (**Parallel**, one agent per directory of
`statics.txt`: `IL/Ir`, `IL/Reach`, `IL/Memory`, `IL/Lower`, `IL/Opt`, `IL/Cache`, `IL/Plugins`. Each agent touches
only files of its directory plus the call sites the build forces.)
- For every field marked `per-compile state` or `memo`: make it an instance field of the object that already owns
  that part of the compile (`IlCompiler`, `ProgramFacts`, `ProgramSolution`, `Solver`, the engine), reached through a
  parameter or an existing reference. Do not add a new static accessor (no `Current`).
- `scratch` fields become locals or `[ThreadStatic]`. `switch` and `constant table` fields stay.
- `RoundFacts.Current`, `Ir.Constants.*` and `Inline.PreinitedType` are per-compile state: they move too.
- Gates per agent: **quick**, **same-bytes**. Commit `ME-3.1-<directory>`.

**ME-3.2 Engine imports on all cores by default.**
- `EngineExecutor()` in `Dependencies.cs`: the default is one worker per core, at most 8 (it is off by default today
  because imports were not thread-safe).
- Gate: build the quick set's modules with `IL2NATIVE_ENGINE_WORKERS=1` and with `8`, three times each; all
  byte-identical (use `middle-gate.mjs bytes`). A difference is a remaining shared state: find it with the differing
  program, fix it as in ME-3.1, and run again. Then **full**. Commit `ME-3.2`.

**ME-3.3 Lowering on all cores.** Hard; park early rather than guess.
- With the world closed, a method's plan and lowering read only frozen data. Replace the wave and replay machinery
  (`IL/Lower/ParallelLowering.cs`, `IL/Cache/SymbolLog.cs`, the serial fallbacks) with: the list of methods to lower
  is fixed before lowering starts, in id order; each method is planned and lowered on a worker into its own function
  object; functions are added to the module in id order after all are done.
- Whatever lowering still creates on demand while lowering a method (a function for a callee, a type id, a data
  block, a string literal) must be created before the parallel part, from the frozen program, or be a lookup.
  List each such creation first (`requests.txt` is the starting point) and report the list before changing code.
- Gates: **full**, **numbers**, and byte-identical modules with 1 and 8 workers, three runs. Commit `ME-3.3`.

### Phase 4: the layered solve (not for a small model)

SPEC 2.1 requires the solve in three layers, each working on what the earlier ones left open. Today's analyses
(`IL/Memory`: type sets, site tokens, owners, groups, signatures, thread escape) run over the whole program each.

- **ME-4.1 (any agent)**: with `IL2NATIVE_IL_PHASES=1`, record each solve step's time and allocation for `bench`,
  `f449` and the frames program into `tests/out/middle/solve-times.txt`. No code change.
- **ME-4.2 onward** need a design pass over `IL/Memory` by a strong model before they can be written as tasks:
  which objects layer 1 and layer 2 settle, and how site tokens and groups are restricted to the rest without
  losing a proof. Do not attempt them from this file.

### Phase 5: remove the switch bloat (**parallel**, one agent per source directory)

SPEC 7 now says optimizations have no switches of their own.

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

### Phase 6: flat method bodies (not for a small model)

SPEC 2.1's storage rule (bodies as flat arrays addressed by ids) changes `Core/Ir`, the importer, every pass and the
back end's reader. It needs its own plan, written after phases 1 to 3 have landed and been measured.

---

## 5. Orchestration

- **Branch**: `middle-end`, in a worktree of its own. Every task commits on it in turn. `main` is not touched; the
  owner merges `middle-end`.
- **The verifier** is an agent that runs after each task: it checks the task's commit is there, runs the task's
  gates again, and reports pass or fail. A task that fails twice is undone (`git reset --hard` to the commit before
  it) and parked. At a phase's end the verifier runs **full** and **numbers**; if they fail the run stops.
- **Order**: phases 0, 1, 2, 3 in sequence; phase 5 may run after phase 1 in parallel with phases 2 and 3 only on
  directories those phases are not touching at that moment (simplest: run it after phase 3). Phases 4 and 6 are not
  started by this plan beyond ME-4.1.
- **ME-1.4 is a loop**: at most 40 iterations, and it ends early when two iterations in a row park.
- **Resuming**: a task is done when its `ME-<id>:` commit is on `middle-end`. A new run skips done tasks and starts
  at the first one that is neither done nor parked.
- **Stop conditions**: a phase-end gate fails; ME-1.4 ends with groups parked (phase 1 cannot finish, so phases 2
  and 3 do not start); three tasks in a row park.
- **The final report** lists: tasks done, tasks parked with their notes, the numbers table of the last phase end,
  and for `hello`, `bench` and `f449` the compile time and resume count against the baseline.

## 6. Prompt for a task agent

```
You are working in the il2native repository. Read docs/MIDDLE-END-PLAN.md sections 1, 2 and 3 completely, then do
task <ID> from section 4, and only that task. Work in the worktree you are given, on branch middle-end, and commit there. Follow the rules of section 2 exactly: do not redesign, do not weaken tests, park after three
failed attempts. Finish with the five-line report of rule 10.
```

## 7. Phase 1 as it is run (replaces ME-1.2 to ME-1.4 of section 4)

State after ME-1.1 (commit b729d9ee): `IL2NATIVE_CLOSED=1` runs the closed path. The engine may still be resumed *before* lowering (the
plan's keys and `ScanRoots`), lowering runs once, and anything lowering asks for that the engine did not mark fails the compile with a list.
78 of the quick set's 157 programs compile this way with the same bytes as the old path.

The gate is `node tools/middle-gate.mjs closed` (about 6 minutes). It prints `closed: N of 157 identical ... PASS|FAIL`, and writes
`tests/out/middle/closed-groups.txt`: what lowering still asked for, grouped, most programs first, one example each
(`program: node  <- asking method`). A group's text is `node kind | what (gen A < B < C)`: A, B, C are the compiler's own functions that
asked, innermost first. With no `(gen ...)` a method's lowering asked: the example's `<-` names that method.

### Task ME-1.4 (repeated; one group per run)

1. Run the closed gate. Read `closed-groups.txt`. Skip the group `Late | late import` (it follows from the others) and every group whose
   line is in `tests/out/middle/closed-skip.txt`. Take the first group left. If none is left, report status "finished".
2. Find where the compiler asks: grep the innermost function name under `src/Il2Native/IL/Lower`. The ask is a call of `FunctionFor`,
   `Constructed`, `CoreMethod`, `TryCoreMethod`, `VariantFor`, `DispatchFor` or `Require`. Work out which fact decides it: which types,
   attributes, queries or methods the function loops over, and the condition.
3. Make the engine mark the same nodes before lowering, in `src/Il2Native/IL/Lower/Dependencies.cs`:
   - if the fact belongs to one node the engine already marks (a constructed type, a method, a reflected member): add to or extend that
     node's case in `LoweringNeeds`, declaring through `sink` as the existing cases do (see the cases for `KeyNode` and the universal array);
   - if the fact is a whole-program fact known after the solve: add roots in `ScanRoots` as its existing rules do.
   The condition must be ONE function that both the generator and the declaration call. If the generator's condition is inline, move it
   into a function and call it from both. Never copy the logic.
4. Mark exactly what the generator will ask for. Never mark a constructed type the generator would not ask for: the module changes and
   the gate reports "differs". A helper method (a `RuntimeHelperNode`) may be marked when unsure.
5. Gates, all required: build; `node tools/middle-gate.mjs closed` ends in PASS, N is not lower than before, and the group's asks are
   gone or at most half of what they were; `node tools/middle-gate.mjs bytes` ends in PASS (the old path is unchanged; never run
   bytes-save); the quick gate of section 3.
6. Commit: `ME-1.4: <the group, shortened> declared in the scan`. Report the group's full line in the report's `group` field.
7. If it cannot be done in one attempt: change nothing, append the group's line (the text after "asks: ") to
   `tests/out/middle/closed-skip.txt`, report "parked" with what you found (which fact decides the ask, and why the engine cannot know it).

Not allowed: changing `tools/`, `tests/`, the `s_closed` code of `CompileDataflow`, or what the old path does.
