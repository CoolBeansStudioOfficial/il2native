# Middle end: the plan

Sixth revision, 2026-12-15 (the owner). It replaces the fifth, whose phases A to D are built or superseded; that text
is in git history (d341edf7) and what was built is recorded in `docs/MIDDLE-END-REARCH.md` section 5.

- The design is `docs/SPEC.md` section 2.1: scan, freeze, solve, lower, each once.
- Why this plan has the shape it has is `docs/COMPILER-COMPARISON.md`: what NativeAOT and NetWasm do, which of our
  differences are the product and which are mistakes. Each stage below removes mistakes listed there.
- This file is the work order. It is deleted when the goal is met.

What changed from the fifth revision:

1. The aim is a compiler several times cheaper per method, not one that spreads the same work over more cores.
2. Speed is judged at 1, 2, 4 and 8 workers, with the compiler compiled by NativeAOT.
3. No test-based iteration until the middle end is fast (section 2). Correctness returns as its own stage at the end.

---

## 0. The goal

**A compile is faster than NativeAOT's of the same source on the same machine**: IL to the finished module, against
`ilc` plus its link, cache off.

| Program | NativeAOT total | Ours, 16 workers | 8 | 4 | 2 | 1 |
|---|---|---|---|---|---|---|
| `hello` | 0.63 s | 0.17 s | | | | |
| `f179` | 1.09 s | 0.84 s | | | | |
| `f449` | 1.57 s | 5.7 s | 6.0 s | 7.5 s | 10.8 s | 16.5 s |
| Roslyn (`tools/selfhost-il/Csc`) | 21.5 s | not measured | | | | |

Ours: the NativeAOT-published `il2native.exe`, homelab (8 cores, 16 threads), medians of 3, after S2 and S2b (cebddbc4 before it:
f449 6.3, 6.6, 8.0, 11.6, 17.8 s; f179 0.87 s).

- `hello` and `f179` are met at 16 workers. `f449` is 4 times short; it has about 18,000 bodies and is the program
  the stages are measured on.
- **Every worker count matters.** A stage must not make any of 1, 2, 4, 8 worse, and gains at 1 to 4 count most: the
  compiler also runs in a browser worker, and the test suite gives each compile about one core. 16 is only a check.
- NativeAOT's own times at 1, 2, 4 and 8 workers are not measured yet (M1). Until they are, the bar at every count
  is its 16-thread time, which is the hardest reading.
- The target compiler is the self-hosted one. The NativeAOT-published compiler stands in for it until the goal is
  met; it cannot load plugins, so plugin checks are off until then.

What the goal costs: 1.57 s on 8 cores is about 10 s of CPU in all, so **about 0.5 ms of CPU per body over every
stage together, or fewer bodies**. Today a body costs about 1.7 ms. NativeAOT's own code generator spends about
0.2 ms on a small method and does no whole-program analysis of code; we must do the ownership solve inside the same
budget, and pay for it with what WebAssembly does not need (register allocation, instruction selection).
**Whether the goal can be reached is not known.** It is re-judged from the numbers at the end of every stage.

---

### M1, measured 2026-12-15: NativeAOT at each worker count, and how many bodies it compiles

`ilc` 11.0.0 alone (its link adds 0.15 to 0.26 s), medians of 3; ours at 66f9181e. Wall in seconds.

| Program | Compiler | Bodies | 1 | 2 | 4 | 8 | 16 |
|---|---|---|---|---|---|---|---|
| `hello` | ilc | 1,543 | 0.93 | 0.69 | 0.58 | 0.52 | 0.50 |
| `hello` | ours | 148 | 0.29 | 0.22 | 0.17 | 0.16 | 0.16 |
| `f179` | ilc | 4,145 | 1.95 | 1.37 | 1.07 | 0.97 | 0.93 |
| `f179` | ours | 2,056 | 1.87 | 1.25 | 0.97 | 0.84 | 0.84 |
| `f449` | ilc | 7,012 | 3.05 | 2.09 | 1.68 | 1.45 | 1.39 |
| `f449` | ours | 17,991 | 16.5 | 10.8 | 7.5 | 6.0 | 5.7 |

- `hello` and `f179` meet the goal at every worker count. Only `f449` does not: 5.4 times slower at one worker,
  4.1 at 16.
- Per body at one worker: ilc 0.44 to 0.60 ms of wall, ours 0.9 ms. So on `f449` the gap is two factors of about
  equal size: **2.6 times as many bodies** (ilc shares one body among reference-type instantiations; we compile each)
  and **about twice the cost per body**.
- ilc scales 2.2 times from 1 to 16 threads; we scale 2.9 times. Scaling is not where we lose.
- Where our programs have fewer bodies than ilc's (trimming, our own CoreLib), we already win.

### M4, measured 2026-12-15: what the 17,991 bodies of `f449` are

Probe branch `m4-probe` (44848574, local, not merged). Lowering time is per-job shape, plan and code, summed.

| Kind | Bodies | Share of lowering time |
|---|---|---|
| Non-generic | 5,871 | 48% |
| Exact generic instantiations | 7,361 | 35% |
| Reflection invoke thunks, one per reflected member | 3,010 | 8% |
| Universal bodies for instantiations made at run time | 1,749 | 9% |

- **No single cause.** ilc's 7,012 is not reached by any one change.
- **Same code, different constants:** 4,647 exact generic bodies equal another member of their canonical class once
  type ids, addresses and callee instantiations are named by position. Compiled once and stamped they leave 13,344
  bodies, but they are small: about 15% of lowering time. Only about 355 class members are really different code
  (305 by ownership plan, 50 by per-instantiation folding).
- **Lowered, then not in the output:** 7,097 bodies (39%): 2,970 merged as identical, 2,794 inlined at every call,
  1,333 dead before the passes start (roots that no code names: 769 slot implementations, about 450 reflected members).
- **Reflection:** the program's `AsQueryable()` keeps the whole of `Enumerable` (about 2,670 bodies; ilc has 117
  `System.Linq` bodies). The 3,010 thunks have 968 distinct shapes.
- **Ownership variants:** 1,264 bodies, 12% of lowering time.
- The engine has 19,785 live method nodes; 2,938 of them are never lowered.

## 1. Where the time goes (f449, one worker, about 30 s of CPU)

| Stage | CPU | What is wrong with it (COMPILER-COMPARISON section 3) |
|---|---|---|
| Engine scan | about 7 s | whole method solves repeated to a fixed point: 69,650 solves for 33,000 methods; reflection nodes reprocessed 25 to 34 times |
| Specialise, type sets, groups | about 2.5 s | (S1: specialise reuses the engine's solve and imports again only 1,664 of 19,665 methods, about 0.2 s) receivers and constructed types computed three times; ownership flows rebuilt per analysis |
| Lowering jobs | about 7 s | 31,268 memory plans for 17,991 jobs at about 44 walks each; prototypes planned, stripped, planned again |
| Late generation | about 2 s | mostly serial; a second fixed point of requests |
| Low passes | about 3.6 s (6.4 s before S2) | flat body since S2, tables by row since S2b; still about 55 walks per function; passes run two and three times |
| Back end | about 2.0 s (2.8 s before S2) | the module copied into a second model; optimiser run twice (S1: verifier and validator only when checking) |

Across all of them: 11,714 functions are compiled and then found identical to another (2,965 of them lowered from IL, about 5% of lowering); about 3,500 are optimised and
then dropped; about 9 GB is allocated.

Budget for `f449` at one worker, to be checked and corrected at the end of each stage (none of it is measured):

| | Now | After its stage |
|---|---|---|
| Scan | 7 s | 2 s |
| Solve (value facts, type sets, owners, groups, threads) | 2.5 s | 1.5 s |
| Per body: import, plan, lower | 9 s | 3 s |
| Optimise | 6.5 s | 2 s |
| Back end | 3.5 s | 1.5 s |
| **All** | **about 30 s** | **about 10 s** |

---

## 2. How the work is done

1. **No test-based iteration** until section 4 says the period is over. During it, the only runs are:
   - build, and the NativeAOT publish;
   - `hello`, `f179` and `f449` compile to completion (exit 0, a module written);
   - timings of those compiles at 1, 2, 4, 8 and 16 workers, with CPU, allocation and per-phase CPU at one worker;
   - each module's size, written beside the timings.
   No suite, no gate chain, no closed set, no byte baselines, no stress runs, and no test is written or edited.
2. **Code is written by reasoning, as if no test will catch it.** Each stage's report lists every place its author
   was unsure the change is sound. That list is what S7 checks first.
3. **A module size that moves without an explanation is a signal** to re-read the change. It is not a gate.
4. **One code-writing agent at a time**, in the one worktree (`il2native-middle`, branch `middle-end`), on Opus or
   lower. The coordinator reads every diff and every timing log before pushing. Read-only research may run beside it.
5. **Heavy runs are on the homelab**, never the owner's PC. Long runs are guarded by a background script, not by polling.
6. **Verified work is pushed to `middle-end`.** `main` and the owner's checkout are not touched.
7. **Speed is never bought with worse output.** No shared generic code, no dropped pass, no lowered budget, no lost
   precision in an analysis. Stages remove repeated and discarded work, not results.
8. **No new switches or environment toggles**, and no old path kept beside a new one past its stage.
9. **Output is deterministic by construction** for a compiler revision at every worker count: results depend only on
   inputs frozen before the parallel step, and are ordered by one sort. Bytes may change between revisions; the
   stage's report says what changed and why.
10. **A change with no measured gain that adds cost does not go in.**
11. **Each stage is its own series of commits** (`ME-S<n>: …`), so S7 can find which stage broke a test.

---

## 3. Stages

Each stage ends with the timings of section 2 and a "Built (ME-S<n>)" note in `MIDDLE-END-REARCH.md` section 5.
The CPU figures are what the stage is expected to leave for `f449` at one worker. They are estimates.

### Measurements (taken between stages; each is small)

- **M1.** NativeAOT's `ilc` on the three programs at `--parallelism` 1, 2, 4, 8: the bar at each worker count.
- **M2.** Roslyn compiled once by ours, timing only. The fifth revision set this for when `f449` fell under 10 s.
- **M3.** What the engine's interprocedural constants buy: size and run time of `f449` and `f179` with the engine's
  value facts limited to what an ilc-style scan gives. Decides how much of S3's propagation is needed.
- **M4.** How many of the 18,000 bodies are instantiations that end identical, and why the rest differ.
- **M5.** Whether both inliners (before the plan, after lowering) earn their place.

### S1. Nothing done twice, nothing done and thrown away (built)

1. One solve and one import per method: specialise uses the engine's last evaluation; the specialised body is derived
   from the kept one; variants and inline callees reuse it.
2. Verification leaves the shipping path: the low verifier and both validator runs only when checking is asked for.
   The second dead-function pass and the back end's second may-throw walk go.
3. Identical bodies are recognised before they are planned and lowered, by a key over everything the rest of the
   pipeline reads; one representative is compiled and the others forward to it. Exact generics stay.

Measured: f449 at one worker 30.9 s to 30.6 s of CPU (wall 19.1 s to 18.3 s). Items 1 and 2 built; item 3 not built: no
sound key over what lowering reads, and at most about 5% of lowering's CPU to gain (MIDDLE-END-REARCH, Built (ME-S1)).

### S2. The optimiser: a few walks on a flat body

- The low IR becomes arrays in a per-function arena (as the high IR already is), not an object per operation.
- Dominators, loops, liveness and may-throw are built once per function and kept valid across the passes that need them.
- The passes that run two and three times (forwards and merge, share constants, frame slots, count pairs, the
  checks, the inliner) are fused or ordered so each runs once. Target: about 10 walks per function, from 55.
- One canonical key serves merge and share. M5 decides the inliners.
- The back end's two peephole and two locals runs become one each.

Expected: about 22 s to about 16 s.

Measured (partly built; MIDDLE-END-REARCH, Built (ME-S2)): f449 at one worker 30.1 s to 25.6 s of CPU (wall 17.8 s to 17.2 s),
medians of 3; no module byte changed. Built: the low IR is the flat body (FBody), written directly by the builder; the low Node form
is deleted; low dominators are cached on the shape version; use counts and the back end's per-node tables are arrays by row.
Not built: the fused passes (still about 55 walks), loops, liveness and may-throw kept across passes, one key for merge and share,
the back end reading the flat body without its Wasm copy, and per-node dictionaries in about 25 pass files. Allocation rose
(f449 at 16 workers 8.84 to 9.44 GB): handles are 16 bytes, a body's arrays grow by doubling, and a trial's rows are kept.

ME-S2b: lowering's bodies built in the thread's arena and settled, the hot passes' tables by row, merge and share keys as exact
arrays, the inliner's measure without a copy. f449 at one worker 25.8 s to 24.5 s of CPU (wall 17.0 s to 16.5 s), 9.10 to 8.26 GB
allocated (low passes 1.62 to 1.16 GB); at 16 workers 9.44 to 8.62 GB, under cebddbc4's 8.84. No module byte changed. Still not
built: the fused passes (about 55 walks), kept analyses, one key for merge and share, the back end without its Wasm copy.

### S3. The scan: each method once

- One scan per method that records its dependencies and a summary. No method is solved again because a cell changed.
- Reachability is a monotone worklist with conditional edges (type constructed and slot used), as NativeAOT's.
- Value facts (constants, exact types, receivers) are solved once over the summaries, bottom-up over call-graph
  components, then frozen. Receivers and constructed types are computed once and read by the type sets and the
  thread analysis, not recomputed by them.
- Reflection flow runs only for methods that touch annotated or reflection members, and is resolved once.
- Lowering's needs are declared by the scan with the one function lowering also calls; lowering's request loop goes.
- A feature seen late (threads, generations, frames) no longer restarts the compile, and the statics that steered
  the restarts go.

Expected: about 16 s to about 11 s. M3 sets how rich the summaries must be.

### S4. The memory plan: once per body

- Ownership flows are built once per body and shared by the owners analysis, the groups and the plan.
- One plan per job: no re-plan after each inline step, slot promotion or load elimination; the plan is updated
  where the body changed. One liveness solve per plan.
- An inline prototype keeps its plan and is spliced with it.
- The owners' solve runs by call-graph level on the pool.

Expected: about 11 s to about 9 s.

### S5. A target-neutral low IR; the back ends below it

- Nothing of WebAssembly in the low IR: its operations, its control flow and the frame code that lowering emits
  today move below the boundary. Passes that exist because of one engine's behaviour move to the WASM back end.
- The WASM back end encodes from the low IR without copying the module into a second model.
- The boundary is the one the LLVM back end will use. That back end is its own plan and is not in this one.

Expected: back end from about 3.5 s to about 1.5 s; the all-stage figure to about 8 s.

### S6. Any order, one sort

- Per-body work reads frozen inputs only and writes its own result. No replay of results on one thread, no function
  created in a fixed order during the parallel step. Order is imposed once, by a sort before emission.
- Late generation (type ids, dispatch, destroy, tables) runs on the pool from the frozen plan.
- No serial stretch over 0.1 s.

Expected: no CPU change; wall at 8 workers close to CPU divided by 8.

### S7. Correctness comes back

- The full suite and the gate chain run again. Failures are fixed in the compiler; no test is edited to pass.
- The unsure lists of S1 to S6 are checked first; a failure is traced to its stage by its commits.
- Byte baselines are taken anew. The worker-count and stress checks run.
- The remaining switches are deleted (`IL2NATIVE_MEM_NAIVE`, `IL2NATIVE_IL_NO_OPT`, `IL2NATIVE_PARALLEL_FROM`, the
  count fast-path modes, `WasmOptions.Optimize`).
- Plugins read the one scan and solve through a stage interface instead of running their own, and the old Node body
  form goes with that.

---

## 4. When the no-test period ends

When the goal's `f449` line is met at 8 workers, or when a stage's numbers say it cannot be met, or on the owner's
word. Then S7 runs. From there the suite is a CI job, not the way work is checked day to day.

The risk is plain: every stage built without tests adds breakage that is found only in S7, and the longer the period
the harder S7 is. What limits it: rule 2's lists, rule 3's sizes, rule 11's commits, and the three programs still
compiling to completion at every stage.

---

## 5. Parked

- The LLVM back end (after S5 fixes its boundary).
- The 2.1 MB size gap to the bar, and the known failing tests (f1001, fil06, f670, f25): S7 or after.
- Reuse between builds (per-method caching, as NetWasm's Debug builds do): after the goal, since the goal is cache off.
- The stashed `CanonicalSpecs.cs` change and branch `t1-park`.
- S4 (the memory plan once per body) was built, gained nothing measurable, and is parked on branch `s4-park`.

---

## 6. Methods taken from other compilers

| Method | From | Stage |
|---|---|---|
| A scan that is one linear pass per method and records dependencies only; its results are frozen and reused, never recomputed | NativeAOT IL scanner | S3 |
| Static and conditional dependencies on a monotone worklist; each node processed once | NativeAOT dependency graph | S3 |
| Expensive analyses only where a method is flagged as needing them | NativeAOT reflection dataflow | S3 |
| A failing or late-discovered case is handled locally, never by restarting | NativeAOT throwing bodies | S3 |
| A method's summary is built once and applied to new facts | Dart type flow analysis | S3 |
| Interprocedural analysis bottom-up over call-graph components on summaries | Go escape analysis; GCC IPA; LLVM ThinLTO | S3, S4 |
| Per-function IR in an arena freed after the function; analyses built once mid-pipeline | RyuJIT | S2 |
| Several optimisations in one pass over the body | Cranelift | S2 |
| Duplicate bodies found by hash before the expensive work | Binaryen duplicate function elimination; LLVM ThinLTO cache keys | S1 |
| A per-function pass reads frozen module state, never writes it, never reads another function | Binaryen function-parallel passes | S6 |
| Determinism from frozen inputs and one sort before emission | NativeAOT object writer | S6 |
| Shared tables read without a lock, 32-bit indices instead of pointers | NativeAOT `LockFreeReaderHashtable`; Zig `InternPool` | S2, S6 |

Looked at and not taken: shared generic code (NativeAOT), a baseline tier that skips part of the solve (V8 Liftoff),
an external optimiser after the compiler (NetWasm's Binaryen step). Each trades the output or the memory model for
build time, which rule 7 rules out.
