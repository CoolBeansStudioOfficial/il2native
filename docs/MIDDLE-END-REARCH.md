# Middle end: the re-architecture

Status: proposal, 2026-12-13. Not started. Follows `MIDDLE-END-PLAN.md` (the single-pass structure, done) and
`MIDDLE-END-PROFILE.md` (where the time goes).

## 1. Goal and rule

- **Goal:** a compile faster than NativeAOT's (ilc + link) of the same source on the same machine, timed with the
  ahead-of-time compiler, cache off. f449: 1.57 s. We are at 15.9 s. hello (0.24 s against 0.64 s) already wins; f179
  is 1.41 s against 1.08 s.
- **Rule (owner, 2026-12-13):** speed comes from producing the same or better output faster. No pass dropped, no
  analysis coarsened, no budget lowered, and none of NativeAOT's compromises (shared generic bodies with a run-time
  type argument, less devirtualization, less inlining). Where NativeAOT is fast because it gives something up, we solve
  the problem instead.

## 2. What the measurements say (f449, 16 workers, AOT compiler)

| | Now | NativeAOT |
|---|---|---|
| Wall | 15.9 s | 1.57 s |
| CPU | 77 s (about 26 s of it GC) | 3.8 s |
| Functions lowered | 27,147 jobs: 16,660 live, 10,487 dead | 6,816 emitted |
| Distinct bodies in the output | about 8,500 (after the merges and constant sharing) | 6,816 |
| Allocated | about 25 GB | |
| Serial wall | about 5 s | |
| Walks of a body | about 89 per lowering job, 77–120 per function in the low passes | |
| IR nodes per IL instruction | 9.4 at lowering | |

Three facts decide the design:

1. **Our output already holds about as many distinct bodies as NativeAOT's.** `MergeIdenticalBodies` forwards 11,723
   functions and `ShareConstants` turns 9,031 into stubs over 709 shared bodies; the 9,910 generic functions end as
   4,788 bodies. We do the full work on every instantiation and find out afterwards that most of it was the same work.
2. **That sameness cannot be found early by comparing bodies.** Exact identity after specialisation catches only 1,999
   jobs (3.5% of CPU); most identity appears only after inlining and folding, or holds only up to constants (type ids,
   callee instantiations). The largest definitions (`SZArrayHelper.GetEnumerator` 159, `EqualityComparer` 127,
   `ObjectEqualityComparer.Equals` 117) merge to nothing early and to 2–10 bodies late.
3. **A third of the lowering is dead** (10,487 jobs, 8 s CPU), and per body the cost is in object churn and repeated
   walks, not in the algorithms.

So the three levers are: do each definition's work once (not each instantiation's), do no dead work, and make the work
on one body about five times cheaper.

## 3. The design

### 3.1 Flat IR

One representation from import to the back end's input.

- A body is a set of arrays: fixed-size node records (opcode, type, operands as indices), blocks as index ranges with
  successor lists, regions. Indices are dense and stable: the index of a node is its identity. Removing marks dead;
  compaction is an explicit step that returns the remap.
- No per-node objects, no hash codes (today's depend on the creating thread and reach output order), no dictionaries
  keyed by node: every side table is an array indexed by node or block.
- A body carries a **shape version** (control flow) and a **value version**. Analyses (dominators as tree intervals,
  liveness, uses, loops) are cached on the body against the version and shared by every pass and by the verifier.
- Bodies live in **per-worker arenas** reset between methods; what outlives a job (held bodies, summaries) is copied
  once into a compact frozen form. Target: under 2 GB allocated on f449.
- References out of a body (methods, types, fields, functions) are stable keys, never object identities, so a body
  means the same thing on any thread and in any order.

### 3.2 Templates: a generic definition's work is done once

> **Withdrawn after measurement (ba1919fb, f449).** Templates do not pay in any stage. Keyed on everything the plan
> and lowering read (specialised body, ownership variant, plan facts, layouts), the 16,660 live jobs fall into 12,117
> classes; the work past each class's first job is at most 2.3 s of 76 s CPU (3.6 s with dead jobs, which 3.3
> removes anyway). Even keyed on the final code with every patchable integer and callee as a hole it is 11,505
> classes and 2.8 s. The 7,161 live non-generic jobs are each their own class; the 9,499 live generic jobs make 4,956.
> The sameness in today's output (11,723 forwards, 9,031 constant-sharing stubs) is mostly generated helpers and equal
> bodies across different definitions, which only the existing late merge can find. In the scan the bound is 4-6.5%
> (see 5, stage 2). The text below is kept as the record of the idea; nothing is built on it.

This is the answer to shared generics. The output stays fully specialised: every instantiation gets code as specialised
as today's, and nothing takes a type argument at run time that it does not take today.

- **A template** is a definition's body processed with its type parameters as **holes**: a hole stands for whatever of
  the type argument the code can observe (layout class, type id, the callee instantiation a call resolves to, a static's
  storage, a constant).
- The scan, the solve and the memory plan run on the template wherever the result does not depend on the hole's value;
  where a fact does depend on it (a call that devirtualizes for one argument and not another, a type test that folds, a
  different ownership signature of a callee), the template **splits** into shape classes on exactly that fact. A shape
  class is (definition, the values of the facts its code depends on). Measured: 2,588 live definitions, and splitting
  by shape and callee adds about 2,400 classes.
- **Instantiating** a shape class for one argument is filling holes: no import, no evaluation, no plan, no low passes.
  Where today's output is a stub passing constants to a shared body (9,031 functions), the instantiation is that stub,
  made directly. Where today's output is a forwarder (11,723), it is that forwarder, made directly. Where the
  instantiation is inlined into its callers, the callers take the class's body with holes filled.
- Value-type arguments with different layouts are different shape classes by construction, so they stay specialised.
- The decisions today's late passes take (which bodies merge, which share with constants as parameters) become the
  template's own: same output, decided before the work instead of after it. The late merges stay as a check and for
  the non-generic matches (unrelated functions that happen to be identical).

Expected: bodies fully processed fall from 27,147 to roughly 9,000 (4,788 generic + about 4,000 non-generic and
thunks); the rest are stamps.

### 3.3 Decide before lowering: no dead work

> **Built differently (ME-R3.8): demand-driven jobs, not decide/apply.** A separate decide pass would have to run the
> plan twice (its liveness at last use picks the variant, its planned body's size caps inlining) or keep every planned
> body. Instead the plan runs once, in the job, and the job list is no longer what runs: the slots (one function per
> live method and per variant `Signatures.VariantsOf` makes, all made in `PreCreate` as before) are filled only when
> demanded. The roots (`JobRoots`) are the slots something other than a job's call reaches: what `LowModule.MarkDead`
> roots (exports, table roots, the runtime's functions by name), the entry, static constructors, function-pointer
> targets, and every method the fixed point reaches by an edge that is not a "call" from a job's method (slot
> implementations, canonical slot cases, reflected members and thunks, native servers, the engine's roots): those are
> what the join's makers and late generation can name. A job, once planned and lowered, demands every slot its code
> names (an atomic claim per slot, `Work.Demand`'s growing work list); variants are only ever demanded. The set that
> runs is the least fixed point from the roots, the same for any worker count and order, since a job's output depends
> only on its slot and the frozen facts. Unrun slots are traps; a live function naming one at the low passes' start is
> an error (`CheckDemand`). A variant's function is never a root by its name (`LowFunction.NotByName`: a variant of a
> runtime method shares the method's `Il2Native.Runtime.` name, which `MarkDead` would otherwise root). Measured before building (f449): 9,101 of the 10,487 dead jobs (93% of their CPU) never
> run; f179: 1,175 of 1,356. The jobs that still run and end dead are roots no generated part named (mostly slot
> implementations and canonical cases no dispatch reaches once devirtualised) and what the low passes inline away.
> The text below is the original proposal.

- The solve produces, per call site, the frozen decision lowering takes today inside the job: which ownership variant
  it calls, and whether it inlines. That needs the plan's liveness at last use and the inliner's growth accounting to
  run as a **decide** pass over the solved bodies (bottom-up by call-graph level, on the pool), separate from the
  **apply** pass in the job.
- The job list is then exactly what is emitted. A job that turns out dead is a compile error in debug builds.
- One inliner, bottom-up, before lowering, with today's budgets and heuristics moved, not changed; the low passes'
  two inline rounds remain only for what lowering itself exposes (fast paths), and are measured to see if they still
  find anything.
- The scan declares the memory plan's group and arena run time only once the solve knows a group exists (a second,
  bounded declaration step after the solve: no re-scan). This also removes most of the 3.9% size growth.

> **Built (ME-R3.9): withdrawn after the solve, not declared after it.** The scan still declares the group run time from
> `GroupCapable` types (the solve must see its bodies when it does pick groups, and the engine is not resumed). Once the
> solve has decided, a program it gave no group withdraws the key (`IlCompiler.WithdrawPlanKeys`, `Result.Withdraw`):
> the key and what only it reaches are not live, so they get no slot and no job. The facts and the solve stay as they
> were. Measured: about 150 run-time functions fewer lowered in each program without groups, but only 26 KB fewer bytes
> over the quick set (55,856,365 -> 55,830,230), because the back end already dropped those functions. The size this
> item expected is not there. With the key not declared at all (a measurement, not a build), the 79 quick-set programs
> without groups shrink 3.2% (8,801,852 -> 8,518,943). That gain comes from the run time's bodies weakening the
> program's facts (for example a statistics static only the arena code writes keeps `Rt.MsMergeReport` live), and only a
> scan without them gets it back. The other 78 programs have groups and need the run time. Their 2.1 MB gap to the old
> pipeline (old 53,789,929 in all) is not the group run time.

### 3.4 About ten walks per body

- The plan's single-purpose walks and the per-function low passes are fused into a fixed sequence of combined passes
  over the flat body. Fusing may not change what a pass decides; where it changes the order two passes see each other's
  results, the numbers gate (run-time speed and size) must show the same or better, or the fusion does not land.
- Analyses are computed once per version (3.1), which is where most of the 240 M block-hash lookups go.

### 3.5 No serial stage over 0.1 s

- Groups: unions interned; per-body flow on the pool, merged in key order; the owners' solve by call-graph level.
- Late generation (dispatch, destroy switch, records): cases keyed structurally and built per item on the pool; emitted
  in key order. With templates most cases are stamps.
- Engine register/replay, the join, may-throw propagation, section writing: per item with an ordered merge.
- Rule carried from the profile: everything a job reads is made before the jobs; no lock and no lazy table on a job's
  path; membership is by index, never a search.

## 4. Budget

> **Revised after the template measurement.** The table below assumed about 9,000 processed bodies; the real floor is
> the 16,660 live jobs (plus about 50,000 scan evaluations). What remains: no dead jobs (7.4 s of plan and lowering
> CPU today), the walks per body (3.4), allocation and GC (about 26 s today), the cost of a call answer in the scan
> (5.8 s), and the serial stretches (3.5). Reaching 1.5 s wall now needs about 0.5 ms of CPU per live body all stages
> included, a scan near 5 s CPU, and scaling close to linear on 16 workers rather than today's 6x. None of that is
> measured; the goal is re-timed after each stage and is not promised.

| | Now | Target |
|---|---|---|
| Bodies fully processed | 27,147 | about 9,000 |
| CPU per processed body, all stages | 2.8 ms | at most 0.8 ms |
| Stamps | 0 | about 8,000 at under 0.02 ms |
| Total CPU incl. GC | 77 s | about 8 s |
| Serial wall | about 5 s | at most 0.3 s |
| Wall at the measured 6× scaling | 15.9 s | about 1.5 s |

This is tight. It asks for a per-body cost within about 1.5× of RyuJIT's while also doing the whole-program ownership
analysis NativeAOT does not do. Whether it holds is not known until stage 1 is measured; each stage below ends with
the goal timed, and the plan is re-judged there.

## 5. Order of work

Each stage lands in place, behind the existing gates (workers, closed, the full suite, numbers). No second pipeline
and no switch. Output is byte-identical through stages 1–3 unless stated.

1. **Flat IR at import, in the scan and in specialisation** (3.1). The engine's evaluation reads flat bodies. Measured
   checkpoint: scan CPU and allocation per body.
2. **Templates in the scan and specialisation** (3.2): definitions evaluated once with holes, shape classes, stamps.
   Checkpoint: bodies processed, evaluations.
   **Measured before building (baeb57af, f449), and not built:** templates here save at most 0.75-1.25 s of the scan's
   19 s CPU (4-6.5%; f179 about 1%). 60% of evaluations are of generic instantiations, but they fall into 19,045
   classes for 29,694 evaluations, because instantiations of one definition rarely get the same argument and return
   facts, and 74-77% of an evaluation is the oracle's answers (646,176 call asks, 5.8 s), which are each
   instantiation's own facts and are how the engine records what wakes it: a stamp would have to ask them again.
   The scan's lever is the cost of a call answer, not repetition. Whether templates pay in the solve, the plan and
   lowering is measured in stage 3 (classes keyed on what those stages read) before anything is built on it; the
   27,147 to 9,000 figure in 3.2 and 4 is unconfirmed until then.
3. **Solve and memory plan on the flat form, with templates; the decide pass** (3.3). Checkpoint: no dead jobs.
4. **Lowering and the fused low passes on the flat form** (3.4); late generation by key (3.5). Bytes may change here:
   judged by the numbers gate.
   **Built (ME-R4.1): lowering reads the flat body.** FunctionLowering (and BoundsFacts, NullFacts, Structure, the
   intrinsics, the thread escape's per-node answers, Handoff.After) reads the job's planned FBody and the MethodPlan's
   tables by node directly; FlatToNodes on the job path, MethodPlan.ForNodes, LoweringPlan and NodeFlow are gone, and
   the thawed copy is released after lowering. FlatToNodes is left only for the plugins' view (PluginContext.BodyOf),
   PureCalls' hash-sequence skip and the importer's test. Output is byte-identical. Measured before it (2ad8fa6c, AOT
   CLI, default workers, medians of 5; exclusive thread CPU ms / allocated MB; a walk is one enumeration of a body's
   block list):

   | Part (f449: 17,991 jobs, 20,561 live functions) | CPU ms | MB | walks |
   |---|---|---|---|
   | job: thaw / guarded devirt / if conversion | 21 / 156 / 90 | 5 / 54 / 65 | 0 / 36,711 / 36,233 |
   | job: FlatToNodes + ForNodes (removed here) | 138 + 5 | 134 + 5 | 35,982 |
   | plan (LowerPlan phase, process CPU) | 10,375 | | |
   | plan: borrows / slot takes / redundant loads / ownership / insert | 4,429 / 1,603 / 940 / 873 / 818 | 1,304 / 351 / 115 / 548 / 278 | 260,730 / 221,613 / 19,180 / 192,848 / 37,843 |
   | plan: liveness / variants / result / inline step / find bases / kinds | 527 / 390 / 344 / 327 / 273 / 261 | 312 / 159 / 137 / 157 / 199 / 78 | 75,686 / 37,843 / 117,699 / 90,713 / 42,492 / 202,522 |
   | plan: immortal instances / moves prepare / build / insert takes / canon run / the rest | 241 / 232 / 176 / 169 / 93 / 240 | 82 / 105 / 24 / 14 / 43 / 166 | |
   | lowering (LowerCode phase): ctor / gc regions + unwind free / rd lookups / bounds / null facts / run | 122 / 456 / 49 / 19 / 36 / 1,896 | 83 / 228 / 21 / 11 / 29 / 778 | 17,991 / 57,447 / 36,893 / 18,001 / 0 / 10 |
   | join (LowerJoin) / late generation / layout | 147 / 1,672 / 156 | – / 439 / 54 | |
   | low passes (process CPU) | 13,609 | 4,258 | 2,329,513 |
   | low steps: forwarders+merge / share constants / null-check group / count pairs / loop loads+count pairs again | 2,625 / 2,750 / 1,500 / 828 / 828 | 318 / 933 / 1,073 / 449 / 422 | 505,046 / 259,970 / 265,255 / 132,031 / 136,267 |
   | low steps: inline again / frame slots / merge again / inline / fresh / the rest | 750 / 578 / 547 / 531 / 516 / 1,172 | 139 / 228 / 128 / 126 / 132 / 221 | |
   | per-function passes: count pairs / again / null checks / again / const branches / simplify / same base / count constants | 806 / 792 / 540 / 408 / 385 / 207 / 120 / 98 | 448 / 396 / 446 / 416 / 158 / 37 / 27 / 0 | |
   | back end: verify / translate / encode | 1,203 / 4,547 / 2,578 | 4,099 in all | |

   Walks per body: the plan and lowering make about 108 per job (1.93 M; f179 114, hello 111), the low passes about
   113 per live function (2.33 M; f179 124, hello 103), against the 3.4 target of about ten. The adapter was about 1%
   of a job's CPU (f179: 48 ms of 1,726); the plan is three quarters of it, and borrows alone over 40% of the plan.
   After (f449, default workers, medians of 5): lowering CPU 3,231 -> 2,874 ms and 32 MB less allocated; wall
   13,852 -> 13,880 ms and total CPU 66.1 -> 66.8 s are within run-to-run noise. At 1/4/8/16 workers lowering CPU
   falls 5-14% at each.
5. **Back end reads the flat low form**; remaining serial stretches (3.5).
   **Built (ME-R4.2): the wall-clock timeline, and the first serial stretches put on the pool.** Measured at 12637684
   with temporary phase marks (none landed), AOT CLI, f449, medians of 5 at 16 workers / 3 at 1 worker: wall 14,552 /
   31,194 ms, CPU 66.4 / 48.6 s, peak working set 3,695 / 3,238 MB, about 22.2 GB allocated. The homelab is 8 cores with
   SMT (16 logical): "16 workers" is about 8 cores' worth, and mutator CPU rises from 30 s at 1 worker to 45 s at 16.
   Wall by stretch at 16 workers (ms wall / parallelism): groups 2,488 / 1.3 (the owners' solve: OwnerFacts.Solve under
   BodyScan.OwnedSteps, 2.0 s of it, serial over 18,064 call-graph components in 70 levels); low passes 2,173 / 6.6
   (share constants 560, frame slots 344 serial by levels, forwarders + merge 233); the scan's engine batches
   1,486 + 992 + 646 / 5.3-6.6, of which their serial register and replay about 1.6 s; back end 1,224 / 6.0; jobs: run
   899 / 13.9; type sets 475 serial; emit: finish bodies 409 serial; lower parts' request loop 387 serial; signatures
   297; late generation about 860 serial (destroy switch 228, eh and type ids 180, dispatch stubs 165); fixed point steps
   4 x about 90; inline protos 168; layout 148; released 139; jobs: join 120. GC at 16 workers: 83 / 42 / 24 collections
   (gen0/1/2), about 1.3 s pause (9% of wall), GC threads about 20.7 s CPU (server 13.7 s, background 7.0 s);
   about 10.7k contended locks, nearly all in the engine batches. GC settings tried (f449 wall / peak MB, f179 wall,
   hello wall): default 14,781 / 3,700, 1,321, 245; concurrent off 14,815 / 3,470, 1,387, 250; DATAS off 14,213 / 5,024,
   1,331, 244; concurrent and DATAS off 14,031 / 5,084, 1,364, 247; that + gen0size 64 MB 14,737 / 5,052; + 256 MB
   14,923 / 4,820; + 8 heaps 14,680 / 4,504; + no affinity 14,466 / 5,071; workstation 21,942 / 3,417, 1,941; + gen0
   budget 1 GB 14,888 / 8,208. None lowers wall on all three programs, and the f449 gains (at most 0.75 s) cost 1.3-1.4 GB
   of peak: the GC configuration is unchanged. Put on the pool, byte-identical: the engine's reads array and distinct
   cells made on each processing's worker (the three engine stretches 3,124 -> 2,932 ms), Module.FinishBodies' prunes
   (409 -> 158 ms). After (0d8cbbad vs 12637684, AOT CLI, alternating, medians of 10): f449 13,999 -> 13,495 ms wall,
   CPU unchanged (67.4 s), peak 3,642 -> 3,609 MB; f179 1,273 -> 1,268; hello 203 -> 198. f449 at 1 / 4 / 8 / 16 workers
   (medians of 3): 30,418 -> 31,022, 16,283 -> 16,061, 14,946 -> 14,007, 15,478 -> 14,146. Left, by wall: the owners' solve (about 2 s; by call-graph level it needs its key interning, set pool
   and unions made order-independent first), the engine's remaining register and replay, type sets, late generation,
   frame slots' serial levels, lower parts' request loop, signatures, the fixed point steps.
   **Built (ME-R4.3): the solve stage's serial stretches, made cheaper where they repeated work.** Measured with temporary
   phase marks on a scratch branch (none landed). The owners' solve cannot run by call-graph level without changing its
   answer: its large components hit the 25-run cap (f449: 67 of 113 members in the slowest one), so the run order inside a
   component decides the summaries, and the levels' critical path was 1.0 of its 1.2 s anyway. What landed keeps the
   schedule exactly (same runs and changes per component) and removes repeated work: the callees' wild-key unions made once
   per pair of interned arrays (OwnerFacts.WildUnion), capped summaries compared by their interned key arrays, a replaced
   flow's lists and tables kept, AccessPath's hash made once. Owners passes 1.81 -> 0.59 s, groups 2.51 -> 1.25 s.
   Signatures: MayBeFinalizable asked once per parameter type (demand 134 -> 15 ms). Fixed point steps: the literal names
   on a type kept per type and literal scope (a step 94-103 -> 51-63 ms). All 157 closed modules byte-identical to
   90be78f4. After (1fe4d730 vs 90be78f4, AOT CLI, alternating, medians of 10): f449 13,754 -> 12,235 ms wall, CPU 65.7 ->
   65.0 s, peak 3,661 -> 3,593 MB, solve CPU 5.1 -> 3.6 s; f179 1,252 -> 1,251; hello 197 -> 199. f449 at 1 / 4 / 8 / 16
   workers (medians of 3): 31,117 -> 29,395, 16,098 -> 14,342, 14,700 -> 12,720, 13,798 -> 11,956. Left serial in the
   solve, by wall at 16 workers: the owners' solve 0.59 s (one 113-member component 0.31 s of it: its capped runs), type
   sets 0.50 s (variable ids made in visit order), body facts in the groups step 0.26 s, released 0.15 s, the fixed point
   steps' live list about 30 ms each, signatures' per-body analysis 70 ms.
   **Built (ME-R4.4): the owners' solve cap made sound; the engine's merge by shards.** The cap first: a component's
   members start at their bottom (BodyFlow.Callee: a member with no summary yet is none), and the worklist stopped
   running a member after 25 runs, so a member whose callee changed after its 25th run kept a summary below the fixed
   point (f449: 240 such members over the two take passes). Not sound. Now a member due a 26th run is capped: its
   summary is the conservative one (OwnerFacts.Capped, MethodOwners.Top's answer with its own parameter arrays), which no
   callee can change, its callers in the component run again against it, and once the component is done its flow is
   made again against its callees' final summaries (its stores and takes for the Shared solve). Every summary is then at
   or above its callees' (a post-fixed point, so above the least one). f449: 1,634 -> 1,637 Shared keys; the 157 closed
   modules, f449, f179 and hello byte-identical. Then the engine (Reach/Dataflow/Engine.cs): with workers, the cell
   tables are in 32 shards by the cell's hash; a processing buckets its reads, contributions and additions by shard on its
   worker and notes which dependencies target a node not marked before the batch (marks only grow); the merge registers
   and replays per shard on the pool, nodes in id order (each cell sees one thread's sequence: same meets, same widening),
   then replays only the marks that can mark on the engine's thread in id order (same node ids), then the memos, then what
   the shards woke (the queue is a set taken in id order). One worker, the check and the evaluations profile keep the
   serial merge. And ILLink's substitutions are read from a published copy with no lock (every read took the lock: about
   120,000 failed tries in the first engine stretch). Measured with temporary phase marks (none landed), AOT CLI, f449,
   medians of 3 at 16 workers: register + replay 1,136 -> 302 ms (the shard step 248, the marks 54); the three engine
   stretches 2,901 -> 2,189 ms wall, their CPU / wall 6.2x -> 8.7x; the batches' own processing 1,645 -> 1,793 ms (the
   bucketing, on the workers); main-thread CPU 7.06 -> 6.27 s; at 1 worker the engine stretches 6.94 -> 6.78 s (the serial
   merge, unchanged). Lock contention (Monitor.LockContentionCount, engine stretches) 7.3k -> 10.1k: the program's own
   locks fell (substitutions 120,961 failed tries -> 0; left: the dispatch index under MethodSource's lock about 1,100,
   preinit's gate about 90, the reflection invokers about 70), the pool's own wake-ups for the extra shard step per batch
   rose. All 157 closed modules byte-identical to c2a211c0. After (fc70536f vs c2a211c0, AOT CLI,
   alternating, medians of 10): f449 12,438 -> 11,302 ms wall, CPU 65.2 -> 65.7 s, allocated 22.13 -> 22.33 GB (the
   buckets), peak 3,622 -> 3,640 MB; f179 1,245 -> 1,239; hello 199 -> 197. f449 at 1 / 4 / 8 / 16 workers (medians of
   3): 28,487 -> 27,878, 15,038 -> 13,945, 12,929 -> 11,779, 12,016 -> 11,932. Not done in this slice, left serial by
   wall at 16 workers (same marks, after): lower parts' request loop 0.37 s (member records 0.28 s of it: the per-type
   query keys 0.11 s and MembersOf 0.12 s, both rounds); frame slots 0.38 + 0.12 s (the by-levels promotion 0.35 s, of it
   a recursion's functions one after the other: running them together changes what each inlines); type sets 0.52 s;
   share constants 0.50 s and forwarders + merge 0.22 s (whole-module steps); late generation about 0.85 s (destroy switch
   0.22 s, eh and type ids 0.18, dispatch stubs 0.17, fallbacks and type tests 0.12; a structural key for a case must be
   proven equal to the trial's equality before it replaces the trial, which this slice did not do); the engine's marks and
   shard step 0.30 s; inline protos 0.16 s; layout 0.15 s; join 0.12 s.
   **Built (ME-R4.5): the remaining serial stretches, where repeated or one-thread work could go without changing a byte.**
   Measured with temporary phase marks on a scratch branch (none landed), AOT CLI, f449 at 16 workers, ms of wall before
   (37ff069f) -> after. Late generation: PrefixAlloc and AllocClasses walked every node of every function on one thread
   (151 -> 20): the calls are found per body on the pool, the rewrite and the class functions made in the functions' order
   as before; the stubs', guards' and type tests' constructed types and implementations are read on the pool (the dispatch
   index completed, read through CastsAmong in RelatedConstructed's order; the functions written on one thread as before):
   type tests 74 -> 60, the stubs unchanged at about 168, of which DispatchCasesHook is 108 (bucketing its Same comparisons
   by a class Same requires equal was tried, gained nothing, and was not landed: the hook's time is not the comparisons).
   Member records: the queries indexed by their Type, a type reading its own and the untyped ones in the queries' order
   (keys 107 -> 85; MembersOf 118 unchanged: it makes the records, thunks and functions in order); the request loop 277 ->
   255. Merge identical bodies: the keys of functions whose hash another shares made on the pool before the buckets are
   filled in order (194 -> 165). Share constants: the slots' fixpoint runs a plan only when a plan its members call (itself
   among them) changed columns or Dead since its last run, or its own columns changed in it, and keeps its last key (slots
   180 -> 73); the groups' key comparisons per member on the pool; the step 603 -> 345. Not done, by why: the destroy switch
   (216): its time is the trials (f449: 2,357 cases, each its own class, 167 ms) and their emission (43 ms); a case body
   emits into rt.destroy's builder and asks for module functions on the way (Rt.ReleaseStruct, Rt.Range, the element
   releases, FreeFor), made on first ask in order, so building them on several threads needs those made first and the
   bodies written against another builder; not attempted. Type sets (0.50 s): the worklist is 360-420 ms of it (44,705
   evaluations), whose variable ids are made in visit order and which read and write the shared state; the IR callees'
   step (61 ms) reads Targets, whose memo is not concurrent outside the jobs. Frame slots (bylevels 300-390 ms in the first
   run): one recursion of 5,946 functions is 265-343 ms of it, its functions in list order, each reading the others' bodies
   as left (running them otherwise changes what they inline); every other level together is a few ms (running a level's
   recursions on the pool with its single functions, one scope log per recursion, was tried: no measured gain, not landed).
   The engine's marks and shard step, inline protos, layout and the join were not touched (time box). All 157 closed
   modules byte-identical to bytes-r41. After (3bc15324 vs 37ff069f, AOT CLI, alternating, medians of 10): f449 11,322 ->
   11,024 ms wall, CPU 64.8 -> 64.6 s, allocated 22.33 -> 22.19 GB, peak 3,588 -> 3,536 MB; f179 1,251 -> 1,222; hello 197 ->
   192. f449 at 1 / 4 / 8 / 16 workers (medians of 3): 28,791 -> 28,120, 13,855 -> 13,725, 12,194 -> 11,602, 11,456 ->
   11,361. Left serial by wall at 16 workers (same marks, after): the groups step about 1.1 s (the owners' solve and the body
   facts; not in this slice's list); type sets 0.50 s; frame slots' recursion 0.27-0.34 s; destroy switch 0.22 s; the
   stubs 0.17 s (DispatchCasesHook 0.11 s); the request loop 0.26 s (MembersOf 0.12 s); share constants 0.35 s and merge
   0.17 s (wall, partly on the pool); the engine's marks and shard step 0.30 s; inline protos 0.17 s; layout 0.15 s; join
   0.12 s; EmitGroupsLate's per-type functions 0.08 s.

   **Built (ME-R4.6): the compile's total work, its allocation first.** Measured with dotnet-trace on the JIT CLI (f449, 8
   workers, TieredCompilation off, server GC; GCAllocationTick for allocation by type and allocating site, the sample
   profiler for CPU, waits left out), before 4384f11a and after. Sampled allocation 22,091 -> 16,067 MB (-27%); CPU samples
   28,826 -> 26,394 (-8%). The top allocating sites before (MB): Locals.Analyze 1,065; the engine's Ctx.Add 982, Buffered
   710, Ctx.Value 599, Ctx.Contribute 515, Ctx.Static 427 (the read and operation logs, 3.2 GB together); AllocateLocals
   600 (+172 in its Edge); Stackify 522; ProgramBorrows.Aliases 399; CountPairs.ZeroReleases 358; NullChecks' Facts.Copy
   333; UseCounts.Of 320; LowVerifier.CheckOrThrow 272; FList's enumerator 257; FindUnwindFree 248; BodyKey.Walk 247;
   ShareConstants.Key 236; PureCalls.Evaluate 209. CPU, exclusive: Array.Copy 28%, BulkMoveWithWriteBarrier 12%,
   MemberwiseClone 4.4%, Array.Resize 2.8% (copies, most of them the engine's logs growing and its 100-byte reads copied
   with write barriers); inclusive: the engine's batches 22%, the lowering jobs 20%, Plan.Build 14%, MethodSource's
   dependencies 14%, Sccp 9%, ProgramFacts.Call 8%, LowStructure 7%, FunctionLowering 6%, inline protos 6%, the solver 6%,
   borrows 5%. By phase (AOT CLI, 16 workers, CPU s / allocated GB, medians of 5 at 37ff069f): the engine 19.7 / 6.0, the
   lowering jobs 14.9 / 5.7, the low passes 13.9 / 4.1, the back end 7.3 / 4.1, groups 1.9 / 0.6; of the 64.5 s, 20.7 s on
   the GC's threads. The cuts, largest first: (1) the engine: a processing's reads, operations and values go into lists
   the thread keeps (a stack of them, so a nested processing gets its own; cleared before reuse, dropped past 2^20), copied
   once into exact arrays when the processing ends, the lists then let go so nothing later writes through them; an
   operation is a compact struct (kind, cell, two references, reason) with a contributed value kept in a values array
   beside it, so the operations array holds fewer references; the marks' table presized (logs 3.2 GB -> 1.1 GB; Op[]
   1,971 -> 467, Read[] 1,235 -> 556). (2) The back end's liveness (Locals): successors, handlers and live sets in flat
   arrays and bit rows the thread keeps (1,065 -> under 68); AllocateLocals' liveness and interference in bit rows when
   blocks x words is at most 2^18, the sets as before above that (600 -> under 68, its Edge 172 -> 167); Stackify's tables
   made once per function and cleared, no lambda per search (522 -> 270); the verifier's sets per thread, cleared (272 ->
   79). (3) Borrows: an alias set's part per key (its id and the slot keys it may alias) made once per key with a shared id
   (a function of the key and the slots, both fixed once made; a key a job interned itself is made again each time) (399
   -> under 68). (4) Count pairs' and null checks' and FindUnwindFree's working sets reused (358 -> 74, 333 -> 216, 248 ->
   207); dead blocks pruned with one sweep per region instead of a Remove per block (Prune's CPU 376 -> 280 samples). (5)
   Small ones: no iterator for a call with no byref-like local argument, the purity check's delegates cached and one
   lookup, no closure per implementation read in ProgramFacts.Call, id sets sorted and deduplicated in place. Each used
   table is read for membership only, or in an order fixed before (no HashSet order reaches output); all 157 closed
   modules byte-identical to bytes-r41 after each step. After: (06238883 vs 4384f11a, AOT CLI, alternating, medians of 10) f449 10,974 -> 9,852 ms wall, CPU 65.0 -> 56.8 s, allocated 22.19 -> 16.09 GB, peak 3,684 -> 2,715 MB, GCs (gen0/1/2, medians of 5) 77/36/18 -> 65/32/14 and their pauses 1,326 -> 1,110 ms; f179 1,235 -> 1,187 (allocated 2.44 -> 1.98 GB); hello 192 -> 191. f449 at 1 / 4 / 8 / 16 workers (medians of 3): 28,613 -> 25,910, 13,763 -> 12,373, 11,405 -> 10,352, 11,157 -> 9,613. By phase (CPU s / allocated GB, 16 workers): the engine 19.9 / 6.0 -> 15.2 / 3.5, the lowering jobs 14.0 / 5.7 -> 13.0 / 4.8, the low passes 14.9 / 4.1 -> 13.9 / 3.5, the back end 7.7 / 4.1 -> 4.6 / 2.0; on the GC's threads 21.7 -> 16.0 s. What dominates now: the engine's read log
   (Ctx.Value's copies are still 5.5% of CPU, 4.5% from RoundFacts.ReturnCore's reads: a read is about 104 bytes with six
   references; dropping repeated reads of one cell within a processing would halve it but changes the import cache's key
   text, not attempted), Array.Copy (27% of CPU, spread over list growth in many passes), the GC's own threads, then
   UseCounts.Of (328 MB), Stackify (270), FList's boxed enumerator (250: its callers are spread), BodyKey.Walk (248) and
   ShareConstants.Key (233), LiveSets.Solve (220), ReflectionSource's ByName / Flow / Eval (565 together), NullChecks' facts
   (538 together), Planner.Insert's list copies (1.2% of CPU) and Dominance.Of's arrays (1.3%).

   **Built (ME-R4.7): the copies attributed, and a second round of allocation cut.** The copies first. By the sample
   profiler (f449, JIT CLI, 8 workers, at 19942615) Array.Copy 27.5% of CPU, BulkMoveWithWriteBarrier 13.1%, Array.Resize
   3.0%, MemberwiseClone 2.7%; by caller: struct copies in our own code 12.8% (the engine's Ctx.Value 5.6%, 4.5% of it
   under RoundFacts.ReturnCore; Ctx.Conditional 1.8% under SlotNeeds; Static, Add, Ask), Dictionary resizes about 10%,
   List growth 5.0%, HashSet resizes about 4%, Stack growth about 2%, List.ToArray 1.6%, Planner.Insert's AddRange 1.4%,
   HashSet's copy constructor (MemberwiseClone) 1.5%. But the sample profiler suspends the runtime to sample, so its samples
   land at safepoints, and a copy loop is one. A kernel sampler with the true instruction pointers (ETW, the same compile,
   DOTNET_ReadyToRun=0) puts copies under our frames at 1.7% of CPU, not 45%: coreclr is 39% of the samples, almost all of
   it the server GC (background_mark_simple1 4.2%, relocate_address 3.3%, mark_object_simple1 2.8%, plan_phase 2.7%,
   compaction's memcopy 2.6%, background_sweep 2.0%, find_first_object 2.0%, the card marks 2.4%), the GC's threads about
   34% of all samples. What costs is the allocation and what survives it, not the copying. The GC's settings were measured
   and not landed (f449 AOT, 3 runs each, identical output): gcConcurrent=0 9.9-10.5 s against 9.6-9.9; GCgen0size 128 MB
   less CPU (50-54 s against 56) but slower (10.3-10.7 s) and a peak of 3.1 GB; both 47-49 s CPU and 10.8-11.4 s;
   ConserveMemory=0 with DynamicAdaptationMode=0 9.4-9.8 s at a 4.2 GB peak. The cuts (sampled allocation 16,064 -> 12,997
   MB, -19%): (1) the engine's log: a processing writes into an arena the thread keeps for the engine (cleared when a new
   batch starts, the used ranges only; a nested or busy processing gets a log of its own), its operations and values read
   in place as ranges of it until the merge, its reads copied once to an exact array (the result's Reads, the check's
   ReadChanged and Folded keep them); Ctx.Finish 1,000 -> 546 MB. (2) NullChecks: no Facts.Copy; a block's facts come from
   the thread's pool, cleared when given back, the transfer reuses its input; the per-block tables made only for a block
   that reads or stores a variable (Facts.Copy and In 538 -> 168). (3) RemoveDead's use counts in id-indexed arrays the
   thread keeps, cleared after (UseCounts.Of 217 -> gone from the top). (4) BodyKey.Walk and ShareConstants.Key: id-indexed
   places (231 -> gone). (5) FindUnwindFree: a block's held set made when something first flows into it, the must
   analysis' working sets reused, no Distinct or Concat (205 -> 71). (6) Stackify's positions by id; CountUses presized;
   no closure per node (271 -> 99). (7) AllocateLocals' interference sets from the thread's pool. (8) Planner.Insert: no
   Distinct().Count() (Ownership.OneSuccessor) and the sets refilled by HashSet.AddAll, not UnionWith, which copies
   another set's arrays whole into an empty one (141 -> gone). (9) Body.Nodes and FBody.Nodes struct enumerators (the
   boxed iterator 250 -> gone from the top). (10) ReflectionSource's ByName over a keyed array sorted by (name, position)
   and its names and reasons made once (212 + 200 -> 149); ImplementationOn memoized per context (116 -> gone). (11) Owners:
   a recycled flow's key set given to the next. Each pooled set or array is cleared before reuse and never part of a
   result; every reused table is read for membership or in the order its adds were made. Read-log deduplication was not
   attempted. All 157 closed modules byte-identical to bytes-r41; workers PASS. After (5c84202f vs 06238883, AOT CLI,
   alternating, medians of 10): f449 9,725 -> 9,588 ms wall, CPU 55.6 -> 53.5 s, allocated 16.09 -> 12.94 GB, peak 2,713 ->
   2,698 MB, GCs (gen0/1/2, medians of 5) 67/32/15 -> 59/28/13, pauses 1,101 -> 1,063 ms; f179 1,185 -> 1,111 (allocated
   1.98 -> 1.64 GB); hello 191 -> 192. f449 at 1 / 4 / 8 / 16 workers (medians of 3): 25,561 -> 24,116, 12,497 -> 12,110,
   10,350 -> 10,108, 9,743 -> 9,619. What dominates now: the GC (by true IPs 39% coreclr, the server GC's mark, plan and
   relocate), so the survivors: the engine's kept reads (546 MB, about 104 bytes each), Ctx.AddRead's growth (164),
   CalleeWrites' key sets (169), NullChecks (168), ReflectionSource.Eval (149), LiveSets' result sets (217 with ToSet); by
   CPU inclusive the engine's batches 20%, MethodSource's dependencies 15%, Plan.Build 13%, Sccp 9%, ProgramFacts.Call 7%.
   **Built (ME-R4.8): the import cache deleted (the owner's decision), then the engine's read log cut.** (1) Deleted, 4,182
   lines: `IL/Cache/` whole (the store, `ConfigKey`/`CacheSettings` with `IL2NATIVE_CACHE=off|on|verify` and its `_DIR`, `_STATS`,
   `_CAP_MB`, the reader and writer, `ImportCodec`, `SymbolCodec`, `LoweredCodec` and the `Symbols` interface only it read),
   `Reach/ImportCache.cs`; RoundFacts' per-thread read log, its replay and the slot implementations' text; `ProgramFacts.Cache`;
   `EngineOptions.ImportConfig` with `MethodSource.ImportConfig` and `DataflowImportConfig` (every switch read and every plugin
   hashed per compile for the store's key); the tests whose sole subject was the cache (`cachechecks` 500-509, `importcache`
   510-516) and the mode runner's cache modes (plain, serial and parallel stay); the tooling's cache options. Nothing had
   called the cache since the fixed point (`Hit` and `Put` had no caller). The closed set loses `fw.hello` (only the
   `importcache` group's round trip compiled hello on the framework); the other 156 modules byte-identical to bytes-r41.
   (2) The read log, now that no key depends on its text: `EngineOptions.KeepReads` (on for the tests' engines and the probe;
   the compile's engine only under `IL2NATIVE_DATAFLOW_READS`; the check keeps them regardless). Off, a processing's reads
   are registered in place as a range of the thread's log, as its operations already were, and none is kept past the merge
   (`Ctx.Finish`'s copy, 546 MB, every array kept to the end of the run, is gone); and a read that repeats one the
   processing made (same cell, kind and answer; an Ask's same hint, and same question unless the hint names a key) is not
   logged, found in an open-addressed table of log indices stamped per processing. Wakes are identical: a plain read adds
   the node to the cell's reader set (a set); an Ask whose answer cannot change registers nothing; a no to Contains(key) lists
   the node under (cell, key), which wakes it once and is removed with the node's next registration; any other Ask adds
   (question, answer), and a copy, the same function of the same set, differs exactly when the first does. First loggings
   stay in place, so the distinct cells and the shards' read order are unchanged; cells do not change within a processing
   anyway. Sampled allocation of `Read[]` 76 MB after (the log's growth); `Ctx.Finish` gone from the top. After (a61ea871 vs
   77511f9d, AOT CLI, alternating, medians of 10): f449 9,659 -> 9,388 ms wall, CPU 53.8 -> 51.8 s, allocated 12.94 -> 12.29
   GB, peak 2,776 -> 2,568 MB, GCs 60/28/13 -> 58/28/13, pauses 1,077 -> 1,021 ms; the engine's marks 14.0 -> 12.3 s CPU,
   2.50 -> 1.85 GB; f179 1,129 -> 1,136 (allocated 1.64 -> 1.63 GB); hello 191 -> 190. f449 at 1 / 4 / 8 / 16 workers
   (medians of 3): 23,823 -> 23,089, 11,692 -> 11,459, 10,310 -> 9,650, 9,875 -> 9,332.

   **Built (ME-R4.9): the walks of a body counted, and the low passes' repeated walks cut.** Measured with a probe on a local
   branch (never landed): every enumeration of a body's block list (the low `Body.Blocks` and the flat `FBody.Blocks`) counted as
   a walk, exclusive thread time and allocation per nested scope (each pass, each helper: dominators, loops, use counts, remove
   dead, simplify, call scan; every method of the module passes), JIT CLI, f449, 16 workers. Thread times there include GC pauses
   and the probe's own cost, so the table ranks by walks and calls; CPU is from the timings below.

   *Inventory, before (732947f8).* Plan + lowering, on the flat IR, 17,991 jobs: Plan.Build runs 37,843 times (each job's
   build, 6,783 canonical re-runs after an inline step, 1,319 replans, and 11,750 plans outside the jobs for the inliner's
   planned callees), about 36 walks each: borrows 7 (260,918), slot takes 6 (221,734), kinds 5 (202,458), ownership 5 (192,848),
   result 3 (117,699), init stores 2, liveness 2, moves 2, then one each for find bases, arm counts, conventions, immortal
   instances, insert, insert takes, insert reloads, strip, variants; the inline steps 90,713, redundant loads 19,180, guarded
   devirtualization 2 and if conversion 2 per job; lowering 8 per job (gc regions + unwind free 3.8, rd lookups 2, bounds facts,
   the constructor). In all about 1.91 M walks, 106 per job (1.43 M inside the jobs, 0.48 M in the outside plans). Low passes
   (19,801-20,563 live functions): 2,266,076 walks, 110 per live function, by step: forwarders + merge 459,433 (of them
   ResolveForwards 283,749: every body with a body, dead ones too, six times; BodyKey 185,217 over 61,739 keys; call scans
   72,510), share constants 258,272 (key 87,566 over 43,783 keys, loop calls' loops 38,515, the plans' node order 31,967), the
   checks group 265,255 (null checks twice 52,186, init checks twice 41,122, const branches' const locals, fold and remove dead
   about 80,000, small blocks 20,561), inline again 149,960, count pairs 132,031 and again 136,267 (each: borrows 2 walks,
   pairs, transfers, zero releases, use counts, remove dead), inline 123,131, frame slots 116,816 and again 81,409, fresh 112,133
   (LocalOf 3.7 walks a call), no return 76,118, null checks expanded 63,680, dead functions 45,536, the rest under 42,000 each.
   The helpers, all steps: dominators 114,985 computations (5.6 per live function; Loops makes its own each time), loops 98,246,
   use counts 127,390, remove dead 27,046 calls (120,226 walks: its rounds), call scans 134,182 (6.5 per function: TouchAll after
   every per-function group let every scan go), simplify 45,419, const locals 30,383. Back end, 17,026 functions translated:
   verification 7 walks + dominators each (on always: IlCompiler sets ValidateAlways), the structuring 7.8 walks each, then five
   per-function passes over the WASM instruction lists (peephole, locals, cold exits, final tidy, locals final) and the encoding;
   by thread time the structuring and the locals lead (about 3.9 and 1.5 s).

   *What was cut (all byte-identical: 156 closed modules equal to bytes-r41, also under IL2NATIVE_VALIDATE).* (1) The scan of a
   body (LowCallScan, let go by Graph.Touch whenever a pass changes the body in place; already what MayThrow, CallCounts, frame
   slots and no return relied on) is used as the body's mark of being unchanged: facts made of the body while its scan is the
   function's are kept on the scan and die with it (Graph.Current, ScanOf). ResolveForwards walks only bodies whose scan names a
   forwarder (283,749 -> 6,936); Graph.LoopCalls keeps its answer on the scan and needs no walk for a body that calls nothing;
   MergeIdenticalBodies keeps each body's key hash and numbers on the scan with one table of symbols per module, so the second
   merge rehashes only what changed (the merge again step 117,784 -> 12,137). The argument for sameness: each kept fact is a
   function of the body alone (and of inputs that are part of its validity check: the frame flag and name, the table), and is
   read only while the body is unchanged. (2) The per-function groups touch only the bodies their passes say they changed (they
   returned it already) instead of TouchAll, so scans and kept facts live through them (call scans 134,182 -> 94,736); and a
   pass is not run again on a body it last ran on to no effect: init checks again when init checks and null checks changed
   nothing, null checks again when null checks, init checks again and small blocks changed nothing, count pairs again when loop
   loads and static loads changed nothing in a body count pairs left alone with no Touch since (LowFunction.Edits, bumped by
   Touch). Count pairs runs 41,122 -> 22,872 times, null checks 41,122 -> 23,234, init checks 41,122 -> 21,606. Each pass is a
   function of its body and of state the group does not change, so it would make no change again. NullChecks.ExpandAll and
   FloatStores now let go the scans of what they change: a later TouchAll had covered them, and with it gone the validation below
   found the stale scans at once (rt.elem_addr, DynLayout.Make: a call the expansion added). (3) The inliner keeps a callee's
   size, leaf test and cleaned measures on its scan (Size 49,410 -> 33,854 walks) and looks for call sites only in bodies whose
   scan names a callee of the round (inline again 149,960 -> 56,082). Staleness cannot pass silently: under IL2NATIVE_VALIDATE
   (an existing switch) every step checks each kept scan and fact against its body (Graph.CheckKept: the scan, loop calls, merge
   key and numbers, inliner measures), a skipped pass is run anyway and a change is a problem, and a group's body its passes
   said they left alone must print the same; the closed set and f10, f179, f449, f501 and hello compile with no problem so.

   *After (34b16151, same probe):* low passes 2,266,076 -> 1,615,499 walks (110 -> 79 per live function): forwarders + merge
   459,433 -> 266,245, inline again 149,960 -> 56,082, merge again 117,784 -> 12,137, share constants 258,272 -> 241,167, frame
   slots again 81,409 -> 48,060, loop loads + count pairs again 136,267 -> 35,792, the checks group 265,255 -> 223,968, null checks
   expanded 63,680 -> 40,517, no return 76,118 -> 50,088; dominators 114,985 -> 95,775, loops 98,246 -> 79,036, use counts
   127,390 -> 105,519. Plan + lowering and the back end are unchanged (not cut in this slice). Timings (34b16151 vs 732947f8,
   AOT CLI, alternating, medians of 10): f449 9,523 -> 9,343 ms wall, CPU 50.9 -> 49.4 s, allocated 12.29 -> 12.08 GB, peak
   2,564 -> 2,571 MB, GCs 58/28/13 -> 57/27/13, pauses 1,011 -> 1,007 ms; the low passes' CPU 11.98 -> 9.54 s (by the phase
   tool, medians of 5: wall 1,973 -> 1,783 ms, CPU 12.5 -> 10.0 s of which on the GC's threads 3.2 -> 2.6 s, allocated 2,294 ->
   2,088 MB; the whole compile's GC-thread CPU 14.0 -> 14.2 s, mutator CPU 37.2 -> 34.6 s); f179 1,115 -> 1,139 (within its
   noise; low passes' CPU 1,173 -> 689 ms, allocated 1.62 -> 1.59 GB); hello 190 -> 192. f449 at 1 / 4 / 8 / 16 workers (medians
   of 3): 24,066 -> 22,461, 11,808 -> 11,672, 10,060 -> 9,701, 9,469 -> 9,307.

   *Design: the low passes at about ten walks a body, in order (the cost of each item measured above).*
   1. A flat low IR like FBody (node and block arrays, ids dense) whose mutation API bumps a shape version and a value version
      itself. Today's mark of being unchanged is a contract (every pass must Touch what it changed); the validation found two
      places that broke it as soon as a later TouchAll stopped hiding them. With the versions bumped by the edits themselves
      every kept fact below is exact by construction, and the validation becomes a debug assertion.
   2. Analyses cached per version on the body: dominators (95,775 computations now), loops (79,036), use counts (105,519),
      the scan (94,736). Loops reuses the body's dominators; RemoveDead's rounds count uses once and decrement (120,226 walks
      in 25,368 calls today). Expected: these five go from about 22 walks a body to about 3.
   3. One body key per version, written once and read by both merges and both share-constants runs: the share key is the merge
      key with the i32 constants and callees as marked holes, so both are one canonical numbering (today 147,075 + 87,566 walks
      and 1.1-2.9 s of thread time for the share key's per-value delegate calls).
   4. Fuse the checks group into two walks in dominator order: one forward "available facts" walk carrying null facts, init
      checks and same base loads (each a must-analysis over dominating paths; their mutual order today is init, null, init,
      small blocks, null, so the fused result must be shown equal or better by the numbers gate: it may change bytes), and one
      local peephole walk (const fold, count constants, if conversion, small blocks). Today 224,000 + 21,000 + 41,000 walks.
   5. Count pairs as one walk plus its dataflow: pairs, transfers and borrows are block-local scans that can share one walk
      (each sees the previous one's result, so the fused order gives the same result only if each rewrite stays within its block
      and reads nothing the later ones of another block change: to be shown per rewrite, not assumed), zero releases is the one
      dataflow. Today 5-6 walks per run.
   6. Inliner rounds: the decisions already read kept measures; the rewrite needs the call graph only (kept scans). Fold the
      ConstLocals/fold/tidy after a round into the rewrite of the bodies that changed. Frame slots' ScanFrame and Fresh's LocalOf
      kept per version (Fresh walks 3.7 times a call today).
   7. What stays separate and why: the whole-module steps that read other bodies as left by the step (frame slots by levels,
      the inliner by levels, no return's rounds) keep their schedule; each is one walk of a body per round on top of the kept
      analyses. Merge and share constants stay whole-module (they decide over all keys). Target: dead functions 0 (scan kept),
      forwarders + merge 1, inline rounds 2-3, share 1, frame slots 1-2, fresh 1, count pairs 2, checks 2, the rest 1 each:
      about 12-14, then about 10 once the flat low IR lets the back end's structuring read the passes' last analyses.
   Plan + lowering, next: Plan.Build's 36 walks are a fixed sequence of analyses over one body; ownership, kinds, borrows and
   slot takes each walk 5-7 times because each re-derives the value-to-variable maps and the block order. Kept per version on
   the FBody (it has the versions already), and the canonical re-run after an inline step (6,783 builds, a third of the plan's
   borrows) planning only the blocks the inline step touched, the plan would be about 15 walks a build.
   Byte-changing wins noted earlier and skipped for identity, now worth doing under the owner's rule (no regression, size not
   larger, deterministic): late generation by structural key (destroy switch, stubs, about 0.85 s serial), the owners' solve on
   the pool by call-graph level with the cap's order made level-local (0.59 s serial), frame slots' recursion run as groups on the
   pool (0.27-0.34 s serial), type sets with variable ids in a fixed order (0.5 s serial), and item 4 above.
   Not done in this slice (time box): items 1-7; any change to plan + lowering or the back end; no byte-changing change was made.

   **Built (ME-R4.10): late generation and the lower parts' records on the pool; the destroy switch's trials hashed whole.**
   Allowed to change bytes, the slice changed none: each step it landed came out identical to bytes-r41 (156 modules). Measured
   with a local probe (f449, 16 workers, phase marks; before at 390e6170, after on the three commits):
   - The dispatch stubs (166 ms -> about 100 ms). DispatchCases is asked for every stub at once (CasesAllHook): the candidates'
     functions are asked in the order the stub-by-stub hook asked them (FunctionFor's notes alike), the bodies Same would have
     finished are closed on this thread in the order first met (closing makes nodes: HashSeq) and pruned each alone on the pool,
     then every stub's classes are made on the pool comparing closed bodies only (SameClosed throws on an open one). The writer then
     writes the stubs in order as before. What is left is the writer itself: EmitIdSwitch and the stubs' bodies make functions on
     demand (Rt.*, the module's function list's order is the output's), so they stay on one thread.
   - The type tests (127 ms -> 9 ms). The template ids and the dynamic types' ids made once (they were made per test, removed by
     a list search per id), each test's body on the pool with its nodes' hashes seeded by its place in the list.
   - The lower parts' member records (384 ms -> about 250 ms). A candidate type's queries and record key (RecordQueries) read only
     what was made before the walk, so they are made on the pool; the records (MembersOf, which makes functions) in order after.
   - The destroy switch (226 ms -> 86 ms). Not by building the cases in parallel: the probe split its time, and the trials were
     cheap (8-47 ms of emission, the finalizer lookups 75-85 ms of tests) while LowTrial's hash summed only the operations, kinds and
     ints, so the 2,357 cases (each its own class) met in a handful of buckets and every case was compared with most before it.
     The hash now takes every part Equals compares, as Equals compares it; equal trials hash alike, so the classes are the same.
   Not done, each with what it would take:
   - The owners' solve (groups, 1.15 s; the solve's loop about 0.6 s). Its components by call-graph level have a longest path of
     about 0.45 s, so the pool could win at most about 0.15 s. It interns keys while it propagates (AddrKeys, FieldKey), writes the
     shared method and flow memos (the flows' insertion order reaches the output), and its type sets reads change state before the
     freeze. Sketched: per level, each component run under a JobLayer with a key table that refuses a new key (then that component
     redone on this thread), memos as arrays by component. Too much for the bound and the time box.
   - Type sets (534 ms). One worklist over shared state; variable ids are given in visit order. A fixed-order id scheme first.
   - Frame slots' recursion (about 240 ms of the 303 ms; f449's largest group has 1,304 active members run in list order). In a
     strongly connected group every member can reach every other and frame sizes change as members are done, so no parallel
     schedule gives the same frames; a snapshot schedule changes inlining and could inline a frame before its promotion, a run-time
     risk that needs a run-time study, not done.
   - Late per-type functions (EmitGroupsLate 3 ms, EmitTypeTables 45 ms, array functions 22 ms) and the eh and type ids: small, and
     each makes functions on demand, whose order is the output's.
   - The checks fusion (item 7): not reached.

   **Built (ME-R4.11): the groups step's owners' solve cut by more than half; the type sets' setup and first evaluations on the
   pool; the frame slots' recursions tried on the pool and left serial.** Measured with a local probe (f449, 16 workers):
   - The owners' solve (in the groups step). 89% of the runs that changed a summary changed only its Writes (a wild key set,
     moving one call edge per run), and 240 members ran 25 times to the cap. Nothing in a flow reads its callees' Writes but its
     own Writes, so a member now runs again only when the rest of its summary changed, and the Writes settle after the rest by
     replaying each body's write log (BodyFlow.ReplayWrites: no flow made again). Then the component's members run in sweeps over
     the rank order, where a priority queue ran a member once per callee's change: f449 makes 20,656 flows (was 33,403), caps none
     (was 240, now three more keys Unique), and the solve takes about 0.40 s (was 0.73-0.81 s). The groups' per-body indexes are
     made on every core. Not done: the components on the pool by level. With the loop at about 0.28 s its longest path is
     0.08-0.10 s, so the pool could save about 0.18 s, but a run interns keys, reads type-set memos that are not yet frozen, and
     writes shared memos. The JobLayer gives the means (a frozen key table whose new keys are a job's own, worker set pools,
     job-local memos): a component whose job made a key would run again on this thread after its level, in order, with fresh local
     parts. The audit of the reads before the freeze did not fit this slice. Still serial in the step: ScanBodies' proofs
     (0.33 s), the graph (0.08 s), ParamProv and SolveShared (0.13 s over the two take passes).
   - Type sets (0.52-0.58 s -> 0.44-0.48 s). The calls' targets are made on every core before the setup's walk asks them (its
     setup went from 99-107 ms to 50-53 ms), and each body's state before its first evaluation. The walk itself (44,705
     evaluations, its variables' ids in visit order) is as it was.
   - Frame slots' recursions: an exact schedule was built and measured, then left out. Each framed member of a unit ran on the pool
     reading its fellows' bodies as they were (copies), and one that read a fellow before it in the list ran again after, in list
     order. The output was the same as one after the other (the closed modules unchanged), but copying the bodies cost more than
     the pass: the units took 339-774 ms (was about 240) and the second run's 382-836 ms (was 66-82). 387 of 1,311 framed members
     read an earlier fellow, mostly to measure it. A schedule that changes the inlining (promote first, then inline against frozen
     decisions) needs the size and run-time study; not done.

   **Built (ME-R4.12): the lowering jobs' plans: 37,843 builds to 31,268, of which 19,518 are whole (was 37,843); the plan's walks
   cut by 23%.** Measured with a local walk probe (never landed: a count of each walk over a body's block list, and the exclusive
   thread time of named scopes; f449, JIT CLI, one run, so the times include JIT and are noisy, the walks are exact).
   - Why 37,843 builds for 17,991 jobs: each job's build (17,991); in 6,783 inlining jobs the plan was thrown away at the splice
     and the spliced body planned again (Canon.Run; Step takes one step per caller, so at most once); 1,319 re-plans after slot
     promotion (130) and redundant loads (1,189); and 11,750 builds of the inliner's prototypes (MakeProtos), whose plans were
     read only for their Own facts (Inline.SourceFactOf) and stripped.
   - Now: an inlining job takes the step before the plan when it is the step the planned body would take (sites, every candidate
     within the cap of the unplanned body; a plan only adds nodes the cap counts), so the spliced body is planned once: 6,575 of
     the 6,783 jobs (the other 208, where the cap binds, run as before). A prototype's plan stops once the kinds are final
     (PlanContext.OwnOnly: after ArmCounts; nothing later changes a kind, and the strip takes out all it would add). A plan's owner
     flow makes only what the plan's queries read (its events, classes, provenances, takes): the Writes, Stores, Passes,
     DoubleStores and Copies are the solve's flows' (flow events 3.2 s -> 1.0-1.3 s of thread time). The borrows ask once per body
     whether it holds counts (37,257 walks -> 11,729). Redundant loads leave a body that loads no field twice (1.17 s -> 0.74 s).
   - The bytes: 155 of 156 modules unchanged. fw.f01_generic_virtual -27 bytes: in IEnumerableSelectIterator<int,string>.MoveNext,
     with Dispose inlined, the load of _enumerator before `_enumerator.Dispose(); _enumerator = null` is now a borrow. The plan's
     owner flow is made on first ask per plan context; before, the first build made it over the body before the splice, so the
     canon build saw every spliced node as unknown (Top). The one build now makes it over the body that is lowered. The 208 jobs
     that still plan twice keep the old flow (its unknown nodes are conservative). A Canon.Run or Replan after a change of the
     body still reads the flow of the first build (and keeps that build's DeadVars): exact, never wrong, but less precise.
   - The inventory (walks over a body's block list; thread ms), before -> after:

     | scope | walks before | ms | walks after | ms |
     |---|---|---|---|---|
     | all plan scopes (plan, ownership, borrows, owner flows) | 1,678,084 | 15,375 | 1,297,664 | 11,807 |
     | plan.kinds | 202,490 | 716 | 167,185 | 448 |
     | owner flows: fix / events / classes / local | 97,592 / 71,156 / 51,532 / 59,482 | 650 / 3,212 / 66 / 121 | 98,101 / 60,370 / 51,532 / 59,482 | 903 / 1,291 / 68 / 120 |
     | ownership liveness + plan liveness | 151,372 | 2,177 | 101,572 | 1,742 |
     | plan.insert | 37,843 | 1,602 | 19,518 | 1,127 |
     | plan.initstores / moves.prepare | 83,744 / 75,686 | 149 / 298 | 68,857 / 62,536 | 130 / 333 |
     | borrows (pre, info, stats, decide, live ranges, has counts) | 228,777 | 1,117 | 170,161 | 1,050 |
     | inline steps (prestep + step) | 90,713 | 693 | 108,473 | 1,025 |
     | redundant loads | 19,180 | 1,172 | 19,180 | 744 |
     | function lowering | 141,662 | 4,424 | 141,647 | 4,746 |

     A build walked the body about 44 times, its owner flow and borrows included (kinds 5-6, the two liveness solves 4, initstores
     2-3, prepare 2, findbases 1-2 twice, borrows 6, the owner flow 8-10 when the plan makes it, one each for the rest); an own-only
     build leaves out the takes, bases, second liveness, insertion, result, dead variables, frame objects and immortal walks (about 10).
   - Timed (AOT CLI, f449 at 16 workers, medians of 10 alternating with 18f2d485): wall 8,682 -> 8,587 ms, CPU 51,250 -> 48,016 ms,
     allocated 12,022 -> 11,100 MB, peak 2,612 -> 2,569 MB; the plan's CPU 8,662 -> 5,862 ms, lowering 2,960 -> 3,107 ms; the
     "r1 lower" phase 13,250 -> 11,109 ms CPU, 1,108 -> 951 ms wall. At 1/4/8 workers (medians of 3): wall 22,509 -> 21,564,
     10,991 -> 10,544, 9,434 -> 8,965 ms; plan CPU 3,457 -> 2,381, 4,483 -> 3,315, 5,046 -> 4,041 ms. f179 1,113 -> 1,099 ms,
     hello 195 -> 188 ms. The final byte set is bytes-r412 (156 modules, 55,782,117 bytes).
   - What a lowering job costs now (f449 thread ms): function lowering 4.7 s (141,647 walks, about 8 per body: the held and
     must-be-set fixed points of FunctionLowering.Plan.cs and the emission), the owner flows 2.5 s (4.3 s before), the plan's insert and two
     liveness solves 2.9 s, the inline pre-step 0.9 s (the candidates are asked of every body), redundant loads 0.7 s.
   - Not done: the two liveness solves per whole build (Ownership's naive one over Keep's bases, which the borrows and variants
     read, and the planner's after the takes) could share their gen/def scans but not their result; the kinds' 5-6 walks fused;
     the plan made before redundant loads instead of again after them (the loads it merges across a keeper's take would be
     wrong); the prototype's owner flow (a plan of its own) built from the callee's held flow.

   **Built (ME-R4.13): the serial stretches measured on a wall timeline; the released types, the signatures' local facts and the
   data packer on every core.** No byte changed: the 156 closed modules are bytes-r412 at every commit.
   - The timeline. A local probe (never landed: a sampler thread every 1 ms reading the process's CPU time, the compile thread's and
     the GC's total pause, with end-of-stretch marks at the phase marks, the low passes' and back end's steps and about 40 more
     points; AOT CLI, f449, 16 workers, 3 runs each, medians). Windows moves CPU times in 15.6 ms ticks, so "busy" is taken over a
     60 ms window. Of the 8.15 s wall, 1.00 s is GC pause and 3.59 s is wall with fewer than 4 cores busy outside a pause (after:
     7.93 s, 1.00 s and 3.34 s). By stretch, wall ms / cores busy, before -> after (a stretch ends at its mark):

     | stretch | before | after | why serial |
     |---|---|---|---|
     | type sets' walk | 451 / 2.0 | 452 / 2.5 | one worklist over shared state, variable ids in visit order |
     | groups: ScanBodies' proofs | 330 / 1.0 | 321 / 1.0 | BodyScan per body writes the builder's hubs, sites and closings in order |
     | groups: owners' components | 268 / 2.6 | 261 / 1.7 | interns keys, writes shared memos (R4.11) |
     | groups: owners' ParamProv + SolveShared (2 passes) | 124 / 1.0 | 124 / 1.0 | worklists over the solve's tables |
     | groups: graph and the rest | 157 | 153 | the hub graph is built in order |
     | low: frame slots (+ again) | 438 / 2.1 | 440 / 3.5 | one recursion's members in list order (R4.10, R4.11) |
     | lower parts: request loop | 272 / 2.6 | 256 / 2.8 | MembersOf makes functions on demand; their order is the output's |
     | engine: fixed point steps (4) | 186 / 1.0 | 234 / 1.0 | FixedPointSteps: the final view's rules and the records' flow over the live set |
     | layout (data packing in it) | 149 / 1.0 | 35 / 1.1 (packing 16 / 15) | the packer: one parse with hash chains |
     | low: finish bodies, spill exits | 170 / 3.8 | 158 / 1.1 | FinishCode makes nodes, whose hashes follow the thread's sequence |
     | released | 136 / 2.8 | 60 / 9.8 | done below |
     | signatures | 124 / 1.0 | 54 / 0.9 | done below; left: the two call-graph fixed points |
     | pre-create | 123 / 2.9 | 130 / 3.1 | functions and variants made in the live list's order |
     | late: groups late | 122 / 0.9 | 122 / 1.0 | the arenas' per-type functions (86 ms) and their dispatch: made on demand |
     | late: destroy switch and the rest | 91 / 1.0 | 100 / 0.9 | its cases' bodies make module functions on first ask |
     | r1 reach | 68 / 2.3 | 90 / 1.0 | |
     | lower parts: dispatch, finish | 65 / 1.2 | 66 / 1.9 | |
     | merge again; back end's live, indices; debug sections; write | 139 | 134 | |

     The numbers move by 10-50 ms between runs (the fixed point steps' 186 -> 234 is noise: no commit touches the engine).
   - The released types (Solver.Solve, 136 -> 60 ms). ReleasedTypes asks the type sets what a field or an element type holds
     (FieldHolds, ElementsHold), and before the freeze such an ask makes the key's variable when no operation named it, so the asks'
     order is the solve's. Now each body's walks run on every core recording their asks (the answers are not read to decide what is
     asked next), the asks are answered on this thread in the order the bodies one after the other made them, and the walks run again
     on every core reading their answers (ProgramSolution.HoldsAsk; a replay that asks a different number of answers throws). The
     released sets are set in method order as before.
   - The signatures (124 -> 54 ms). Each body's local facts (Signatures.Analyze) on every core; the borrowed return (ReturnPath, which
     interns its keys) after, on this thread in MethodId order. The two fixed points over the call graph are as they were.
   - The data packer (DataCompression.Compress: layout's 3.0 MB data segment 126 ms -> 16-18 ms; the debug sections' and the
     assemblies' records use it too). A step of its parse (greedy, one byte of lazy look-ahead, the longest of the last 64 candidates
     with the same four bytes) is a function of its position alone: its candidates are every earlier position with the key, whatever
     the parse did. So the chains are made by parts on every core (a part's first position of a key looks it up in the parts before
     it), every 64 KB segment is parsed from its own start on every core, and the one parse is stitched on this thread: where it enters
     a segment at a position that segment's parse stepped on, the rest of that segment's steps are its own; before that it steps itself.
     The match length is Span.CommonPrefixLength. The output is the one parse from the start, byte for byte.
   - Not done, with why:
     - Type sets (452 ms), the owners' components (261 ms) and ScanBodies' proofs (321 ms): not attempted in this slice's time. ScanBodies'
       BodyScan.Run writes the group builder's hubs, sites and closings as it walks; a split into a per-body proof on the pool (what
       OwnedStores answers) and an in-order apply needs the proofs' reads audited against the owners' solve, which runs lazily inside the
       first body's scan.
     - Frame slots (440 ms): as R4.11.
     - The late per-type functions (groups late 122 ms, destroy 100 ms, type tables 44 ms, array functions 21 ms) and pre-create's
       functions and variants (130 ms): each makes module functions on demand, and the functions' order is the module's. Making them
       first in order and writing their bodies on the pool needs every on-demand ask a body makes known beforehand.
     - Finish bodies and the try exits' spill (158 ms): FinishCode makes nodes whose hashes follow the thread's sequence; per-body seeds
       (as the type tests' HashSeq.Seed) would change the hashes, which the merges' buckets read.
     - The engine's fixed point steps (4 x 50-60 ms): FixedPointSteps' loops over the live set and the records' flow resolution;
       not measured inside.
   - Timed (at 12b2b526 vs 51c7dd7d, AOT CLI, alternating, medians of 10): f449 wall 8,372 -> 8,139 ms, CPU 47.9 -> 47.3 s, allocated
     11,096 -> 11,238 MB (the packer's step lists and the released step's second walk; the two last commits, 2a06960a the packer's
     segments keeping their matches only and e6db0727 the recording walks sorting nothing, halve it: at e6db0727, medians of 10,
     f449 wall 8,380 -> 8,223 ms, CPU 47,984 -> 47,750 ms, allocated 11,097 -> 11,160 MB, peak 2,595 -> 2,571 MB), peak 2,525 -> 2,577 MB; f179 1,105 ->
     1,056; hello 185 -> 182. f449 at 1 / 4 / 8 / 16 workers (medians of 3): 21,323 -> 21,700, 10,636 -> 10,379, 9,031 -> 8,491, 8,628 ->
     8,464. Phases (medians of 5): released 134 -> 50 ms, signatures 109 -> 53, layout 198 -> 35. GC pause unchanged (1.0 s).
   **Built (ME-R4.14): the low passes' walks cut by a third, no byte changed.** Measured with the R4.9 probe again (a local branch, never
   landed: every enumeration of a low body's block list a walk, exclusive thread time per named scope; JIT CLI, f449, 16 workers). The
   156 closed modules are bytes-r412 at every commit, also under IL2NATIVE_VALIDATE (which checks the kept scans and runs every skipped
   pass to show it would change nothing).
   - *Inventory, before (827a03af) -> after (e176851b)*, walks (per live function):

     | step | before | after |
     |---|---|---|
     | dead functions | 45,536 (1.4) | 45,536 (1.4) |
     | forwarders, merge | 266,245 (13.5) | 160,246 (8.1) |
     | inline | 106,676 (5.4) | 94,576 (4.8) |
     | inline again | 56,082 (2.8) | 42,742 (2.2) |
     | count fast paths | 31,226 | 31,226 |
     | merge again | 12,137 | 7,786 |
     | share constants | 241,167 (11.7) | 229,187 (11.1) |
     | frame slots | 116,816 (5.7) | 86,903 (4.2) |
     | count pairs | 132,031 (6.4) | 53,101 (2.6) |
     | fresh | 112,133 (5.5) | 43,373 (2.1) |
     | frame slots again | 48,060 | 35,262 |
     | loop loads, static loads, count pairs again | 35,792 | 33,421 |
     | the checks group | 223,968 (10.9) | 106,660 (5.2) |
     | null checks expanded | 40,517 | 33,166 |
     | float stores | 34,904 | 34,904 |
     | same base loads | 20,957 | 20,957 |
     | no return | 50,088 | 37,856 |
     | count constants, if convert | 41,164 (2.0) | 20,649 (1.0) |
     | all | 1,615,499 (79) | 1,117,551 (54) |

     By helper, all steps: remove dead 169,959 -> 71,617 walks (25,368 calls: 6.7 -> 2.8 a call), call scans 149,178 -> 70,145, use counts
     48,866 -> 14,686, const locals 30,383 -> 19,868; by pass: count pairs 95,543 -> 34,623, const branches 51,776 -> 41,685 (its
     look included), count constants 41,122 -> 20,640, null checks 26,674 -> 7,121, small blocks 20,561 -> 2,290, init checks 20,561 -> 0
     (the scan answers; a scan made there counts under call scans). Loops (79,036) and simplify (45,768) are unchanged.
   - What was done, each byte-identical:
     1. RemoveDead (Graph.cs) counts the uses and each variable's loads in one walk, then takes out what is dead with a worklist: a node
        that goes takes one use from each operand (and a load from its variable), and what reaches zero goes too; one more walk cuts the
        code lists. The rounds it replaces found the same set: a node dead in a body stays dead as others go (they only take uses and
        loads away), so the order in which the dead go does not change what goes. A body whose nodes share an id, or whose code holds
        a node twice, runs the rounds as before.
     2. The body's scan (Graph.Scan) is one walk (it was two for a body that calls), and the walk that marks the dead functions at the
        passes' start (LowModule.Reachable) makes every body's scan as it goes (it walked every body already).
     3. Passes that start only from a call ask the body's scan instead of walking: count pairs (a retain or a release), fresh's rewrite
        (an allocation), init checks (an initializer), null checks and their expansion (a check, or the null exception's helper). In a
        per-function group a pass that changed the body now lets its scan go at once (LowPasses.T, and the loop loads' group), so a later
        pass of the same group never reads a scan of the body as it was; the group's Touch at its end is as before.
     4. Looks before walks: const branches walks once for what any of its three steps could start from (a variable that is read and
        stored only constants, a select or operation on constants, a branch on one) before its three walks and the rounds' dominators;
        the same walk sees whether the body has a memory copy or fill, without which small blocks is not run (none of the passes between
        makes one); count constants sees in its own walk whether the fold has anything to start from.
     5. Fresh: the use counts made only when a body allocates; its local facts in three walks (the first two were one condition and a
        collection), the fourth only when a null check's value was found.
     6. A callee's roles by name (retain, release, null check, null throw, initializer, allocation) are found once per function
        (Opt/Roles.cs, LowFunction.RoleBits; a function's name does not change): count pairs, null checks and count constants asked
        StartsWith/EndsWith of every call node they visited, null checks' transfer once per block per fixed-point turn.
     7. The merge's and the sharing's keys (BodyKey.Walk, ShareConstants.Key) write their numbers into a value-type sink (a hash or a
        list) instead of a delegate call per number; the merge's key numbers the blocks and places the nodes in one walk.
   - Not done, and what blocks going lower than 54 (the brief's goal was 30):
     - Share constants (229,187 walks, about 11 a function, and the most CPU of any step: about 2.7 s of the JIT CLI's 16 s low-pass CPU
       sum): two runs, each a key of every live body (three walks: blocks, node order, the key), the members' keys again for the class
       compare, the loop calls (79,036 loop computations over all steps, 30,780 here, each with its dominators). The plan's item 3 (one
       canonical key per body version shared by the merge and the sharing, the constants and callees as holes) is the way; it needs the
       two keys' rules made one and its equality shown, more than this slice had.
     - Loops and dominators (79,036 + the dominators, which LowVerifier.Dominators computes with index loops the probe does not count):
       every pass that wants them makes them. Keeping them on the scan would be exact by the scan's contract, but the Loop objects are
       mutable sets that passes extend (a preheader goes into its loop), so sharing them needs copy-on-write or a read-only form first.
     - The inliner's rounds (inline 94,576, inline again 42,742), frame slots (86,903 + 35,262) and no return (37,856): their rewrites by
       call-graph level; each is about one walk a body a round now, plus their RemoveDead, simplify and const locals.
     - Count pairs (34,623 walks where a body has counts, and about 0.7 s of thread time): its four rewrites (pairs, transfers, zero
       releases, borrows) each see the one before applied; fusing them into one walk changes what each sees, to be shown per rewrite.
     - The checks group's must-analyses (null checks 0.8 s of thread time in the bodies that have checks, init checks): the fused
       forward walk of the plan's item 4 may change bytes and needs the numbers gate.
     - Simplify (45,768) and the per-body groups' own first walks: each a pass that rewrites in place.
     The walks counted are the block list's enumerations; an index loop over the blocks (the dominators, the expansions' splitting
     loops) is not counted, as in R4.9.
   - Timed on the final tree (e176851b vs 827a03af, AOT CLI, alternating, medians of 10): f449 wall 8,182 -> 8,247 ms (noise: the phase
     tool's medians of 5 give 8,145 -> 7,943), CPU 47,703 -> 46,516 ms, allocated 11,163 -> 11,028 MB, peak 2,550 -> 2,558 MB, GCs
     56/27/13 -> 54/26/12, pause 1,001 -> 1,005 ms; the low passes' CPU 10,906 -> 9,936 ms (phase tool: wall 1,899 -> 1,811 ms, CPU
     11,562 -> 11,016 ms, allocated 2,087 -> 1,947 MB); f179 1,054 -> 1,032 ms (CPU 4,938 -> 4,500); hello 183 -> 185. f449 at 1 / 4 / 8 /
     16 workers (medians of 3): wall 20,978 -> 20,629, 10,377 -> 10,022, 8,563 -> 8,448, 8,385 -> 8,407 ms; CPU 34.0 -> 33.0, 36.7 -> 36.9,
     39.5 -> 40.1, 47.3 -> 46.0 s. A third of the walks is about 1 s of CPU, a tenth of the step: the walks left are the expensive ones
     (the share and merge keys, the must-analyses, the inliner's rewrites), and the step's CPU is a third GC-thread time (3.5 of 11.0 s).
     Going to 30 walks will not by itself bring the low passes near the 2 s of CPU the 20 s budget leaves them: the cost per walk of the
     keys and the dataflows (allocation, dictionaries of nodes) is the larger part.

   **Built (ME-R4.15): four serial stretches off the compile thread, about 0.6 s of f449's wall; no byte changed.** The 156 closed
   modules are bytes-r412 at every commit, also under IL2NATIVE_VALIDATE. Measured with R4.13's wall-timeline sampler (a local branch,
   never landed) plus per-scope thread-time accumulators (AOT CLI, f449, 16 workers, 3 runs each, medians).
   - The serial table, wall ms / cores busy, before (2976758b) -> after (f52812a8):

     | stretch | before | after | what was done |
     |---|---|---|---|
     | engine: fixed point steps (4) | 236 / 1.1 | 132 / 4.9 | the final view's questions and the live set on every core (below) |
     | groups: ScanBodies' proofs | 342 / 2.2 | 165 / 1.1 | the body facts made for 12 bodies, not 1,135 (below) |
     | finish bodies, spill exits (in "touchall") | 147 / 2.7 | 30 / 15.9 | on the pool, seeded hashes (below) |
     | type sets' walk | 467 / 1.6 | 439 / 1.7 | not done |
     | groups: owners' components | 231 / 1.0 | 261 / 2.4 | not done |
     | groups: ParamProv + SolveShared | 129 | 131 | not done |
     | groups: graph | 84 | 83 | not done |
     | low: frame slots (+ again) | 292 + 113 | 285 + 91 | not done |
     | lower parts: request loop | 296 / 3.2 | 294 / 3.8 | not done |
     | late: destroy switch; groups late's per-type functions | 93; 86 | 99; 87 | not done |
     | r1 reach; pre-create's functions | 63; 41 | 76; 42 | not done |
     | all stretches under 2.5 cores busy (smp.mjs) | 2,232-3,155 | 1,910-2,349 | |
     | sampler's total wall / wall under 4 cores | 8,037 / 3,244 | 7,460 / 2,997 | |

   - ScanBodies' proofs. The accumulators split the stretch: the scans' own walks 24 ms, their fresh flows 45 ms, the owned arrays 3 ms,
     and the body facts (OwnerFacts.Body: a query flow over the held body, under the owners' lock) 263 ms for 1,135 bodies. OwnedSteps
     made them before its first two cases, which read none of them: Tree (the call targets' method facts) and BackBelow (the type
     graph's back keys). Asked after those, 12 bodies need them (the other 1,123 stores were decided by Tree or refused by BackBelow).
     The facts are a memo, the same flow whenever made, so every store's reason is the same; the keys those flows would have interned
     are interned later or not at all, which moved no id any closed module reads. What is left in the stretch is the 12 flows (about
     130 ms, a few large bodies) and the scans themselves.
   - Finish bodies and the try exits' spill. LowModule.FinishBodies closed each open body (FinishCode) on the compile thread in the
     functions' order because the nodes it makes took their hashes from that thread's running sequence; the spill (Graph.SpillTryExits)
     ran after it the same way. Each touches only its own function and body. Both run on the pool now, each body under
     HashSeq.Seed(LowModule.BodySeed(index, step)): its new nodes' hashes are a function of the function's place and the step, whatever
     worker runs it. No order the later passes keep reads a node's hash (the spill's own table is insertion-ordered), so no byte moved.
   - The fixed point steps. Each step's final view (the receivers and arguments no way in passed) spent about 33 ms, most of it in
     Result.LiveNodes: Engine.Live, a depth-first walk of the last dependencies on one thread. The live set is the least set holding the
     roots and closed under the edges (a conditional edge once its condition is in): it does not depend on the order the edges are
     followed in. It is now grown a frontier at a time on the pool, a node claimed by one atomic change, a conditional edge whose
     condition is not yet in kept and looked at again whenever the frontiers run out until none adds a node; every reader asks
     membership or walks the nodes in id order. The two rules' questions (cells and marks, which nothing writes at the fixed point) are
     asked per live method on the pool and the nodes added after in the live list's order, as before. 134 -> 45 ms over the four steps.
   - Not done, each with what blocks it:
     - Type sets (439 ms). One worklist over shared state: Evaluate writes the State in place (VarId interning, Write's joins, Notify,
       the readers' lists, alias lists, slot-like keys, the escape keys, the per-method states it keeps between evaluations). A round of
       Jacobi-style evaluations into per-method buffers, merged in method order, would reach the same least fixed point where the system
       is monotone, but every write of the 2,400-line solver has to become a buffered one first, and the reads of keys with no variable
       (InitOf) with them; not started in this slice's time.
     - The owners' components (261 ms) and ScanBodies' last body facts. A body flow (BodyFlow) can be made under the JobLayer only after
       the freeze: before it the type sets' reads still make variables and slot-like keys, the key table is not frozen (a new key's id
       would be the race's), the set pools are not per worker and the held local part (FlowLocal) fills itself lazily with keys. Making
       them early on the pool needs the freeze's parts (FreezeReads, Keys.FreezeForJobs, WorkerPools) moved before the groups step and
       shown not to change the answers, the audit R4.11 named.
     - Frame slots (285 + 91 ms). The time is in the one large strongly connected unit (1,804 member runs that changed a body, 263 ms;
       10,053 that did not, 16 ms). A member reads a fellow's body when it inlines it, as that fellow is at that moment, so the members'
       order is part of the result; an exact parallel schedule needs each member's reads known before it runs (they follow from its own
       rounds of inlining), and a snapshot schedule changes the code (R4.11).
     - The request loop's member records (187 ms of the loop's 294). MembersOf took 124 ms of it, of which the records' makers (thunks,
       type ids, attributes) 74 ms, which must stay in order; the rest, the member selection, reads the live functions the makers add to
       (WantedMethod's Live), so it can run ahead only with its asks recorded and checked at the in-order replay: about 50 ms to win.
     - The destroy switch, groups late's per-type functions, the graph, r1 reach, pre-create (each 40-100 ms): not measured inside.
   - Timed on the final tree (f52812a8 vs 2976758b, AOT CLI, alternating, medians of 10): f449 wall 8,229 -> 7,718 ms, CPU 47,969 ->
     46,422 ms, allocated 11,026 -> 10,976 MB, peak 2,572 -> 2,511 MB, GC pause 1,016 -> 961 ms; f179 1,049 -> 1,033 ms; hello 186 ->
     182 ms. f449 at 1 / 4 / 8 / 16 workers (medians of 3): wall 21,194 -> 20,593, 10,230 -> 9,887, 8,553 -> 8,153, 8,301 -> 7,793 ms;
     CPU 34.3 -> 33.1, 36.3 -> 36.8, 38.1 -> 39.4, 46.2 -> 48.0 s. Phases (medians of 5, wall): the fixed point steps 239 -> 130 ms,
     groups 898 -> 738, low passes 1,808 -> 1,672 (the finish and spill before them), total 7,882 -> 7,541. The serial part left is
     about 1.9-2.3 s: the type sets, the owners, frame slots and the late on-demand functions above.
   **Built (ME-R4.16): the type-set solve in rounds on every core; one module's bytes changed (f176 -478).** Measured first (a
   probe branch): f449's serial worklist made 44,705 evaluations of 19,665 bodies in 406 ms (setup 79, first evaluations 173, later
   ones 140), and taken in FIFO generations it has only 13 (19,665, 7,045, 6,971, 5,859, 3,713, 730, ... 2): few enough for rounds.
   - The rounds (Memory/TypeSetsRounds.cs). Phase A, on the pool: each queued method is evaluated against the round's starting
     state; it writes nothing shared. Its joins and writes go to its own Effects; a variable that is none yet gets a pending handle
     with InitOf's set; the lazy caches it fills are its worker's layer (JobLayer). Phase B, on the compile thread, in the methods'
     order: every read registered first (the pending variables made in the order asked, the readers and read keys noted), then the
     changes applied in order. A method whose evaluation needed something only the compile thread may make (a new key, pseudo id or
     address site: those throw SerialOnly in phase A) is evaluated again whole at its place. Then the read keys' alias lists are
     brought up to date on the pool. The next round is the methods notified, in the methods' order. Before the rounds, the lazy
     tables are made, and the keys the bodies name (addresses, taken frame variables, array data references) are interned in the
     methods' order.
   - Same result at every worker count: phase A reads only the round's state and writes only its own buffers, and phase B runs in one
     fixed order. The cap is checked on the union, so it does not depend on the order of the joins. VarId now notifies the readers of
     the keys a slot-like key aliases when that key is made with something in it. Without that, a read made before the key existed
     missed its contents, and the result depended on order.
   - The byte change. ReadElemsOf reads a key with all its aliases while its receivers' set is still empty, which is wider than the
     read once the receivers are known. In the serial order, DynTypes.ContextFor first copied s_contexts' elements when Elem string
     already held a string, so Elem object kept {DynContext, string}. In the rounds, Elem string is still empty at that point, and
     Elem object is {DynContext}; s_contexts only ever holds DynContexts. The Type[] stores whose reads alias Elem object now see
     only immortal types, so f176 loses five old-element loads and releases. Both results are fixed points of every method's
     evaluation; the new one is the smaller of the two.
   - f449 (AOT): type sets 406 -> about 270-285 ms. 15 rounds and 57,154 evaluations, against 44,705 serially: a round's method sees
     the others' changes only in the next round. 155 methods are evaluated again on the compile thread: 73 address sites, 59 pseudo
     ids, 23 new keys. Prepare takes 22 ms and the pool 77-90 ms. Phase B: register 20, apply 45-59, again 4, alias lists 5 ms.
   - Not done: the owners' solve. A first step moved SolveShared's rules 1-3 onto the pool, each method's Share requests recorded and
     taken in method order. It measured slower: f449 JIT, Shared 329-359 ms against 127-158 serial (ParamProv 120-133 both). Why was
     not measured (the merge of the requests is serial, and a method that fails is done again serially). It was dropped. The components level by level need the
     freeze's parts before the groups step, as R4.15 says; that was not started.
   **Built (ME-R4.17): frame slots' recursions in rounds on every core and one quadratic step gone (f449's frame slots 366-392 ->
   96-166 ms, again 81-98 -> 44-56); the arenas' per-type bodies and dispatchers on every core; 92 modules' bytes changed, the total
   55,781,639 -> 55,776,096 (-5,543).** Measured with dotnet-trace (sampling, JIT CLI, f449, 16 workers; a speedscope file read by a
   small script for the inclusive time under a frame on every thread) and IL2NATIVE_TIMES / IL2NATIVE_IL_PHASES (AOT CLI).
   - Frame slots, first attempt: rounds against the round's start. Each framed member of a recursion ran on the pool, the members
     running in the round (busy) never read, its new body its own; a member whose frame went in a round could be inlined in the next
     by a fellow that still had a frame and called it, which ran again. Faster (the step 229-300 ms against 287-392), but +2,417 bytes
     over 92 modules: a member that ran before the fellow it would inline promoted its other slots first, and its second run inlined
     the fellow into a body whose copies were already loads and stores of whole words, which then overlapped the copy's cells and kept
     the slot in memory (CompareInfo.IsPrefix kept its 64-byte frame). Dropped.
   - Frame slots, as built (FrameSlots.Run): a level's functions in rounds, each round on every core. The units of one run in the
     first. A framed member of a recursion (one this pass may change; the others it leaves as they are) runs in the first round after
     every framed fellow it calls has run, so it reads them as they leave the pass, as it did serially when they came before it in
     the list; where framed fellows call each other round, the first of them in list order runs alone and reads the others as they
     are (with their frames, none can be inlined), as it did serially when it came first. No member reads one running in its round;
     the others do not change in it. Each round's inline scopes are made the module's in list order after it. Same output at every
     worker count: the rounds follow from the list order, the call graph and the framed flags as the pass starts; stress passes.
   - The bytes (all from the order, none from the rounds' parallelism): a member now inlines a framed fellow that came after it in
     the list (serially it read that fellow with its frame). f449 -506 bytes, one function fewer (WriteUInt64BigEndian inlined at
     every site and gone; Exception.ToString -204, GetEnvironmentVariableCore -111); the ArrayPool<T> static constructors trade
     sizes (+210, -251, +129, -124, +86, -75: which instance keeps the shared body); f179 -135 (3 functions). The 92 modules that
     changed share some of the CoreLib functions in those recursions (DateTimeFormatInfo.GetFormat -20, MissingMemberException's -4).
   - The quadratic step. The trace put one worker at 420 ms in one member's Rewrite: In(from, to), the cells a copy covers, walked
     every cell of the frame per call (SortedDictionary.Values, Where, ToList) inside the loops over the copies. A cell is at most
     8 bytes, so those reaching into [from, to) start in [from - 7, to): found by offset (the walk kept for a copy wider than four
     times the cells). The same list in the same order: no byte changed.
   - The arenas' per-type functions (EmitGroupsLate; the trace: 161 ms, the visit bodies 75 and the five dispatchers 65). The loop
     makes every function in its order as before; a type's visit and is_slot bodies, which ask for no function to be made (their
     runtime helpers, Rt.ArenaVisit and ArenaVisitElement, are made before and looked up as they are), are written after the loop on
     every core, each into its own functions under a seeded hash sequence, and the asks they would have made are made after, in
     the types' order. Universal, universal-array and rank-generic layouts stay in the loop, and every type when a helper is not made
     yet or the count notes are on. The five dispatchers (clear, free, visit, finalize, is_slot), each its own function reading the
     per-type functions, are written on every core. No byte changed. The phase tool cannot see it through the noise (generate late
     521 -> 493 ms, medians of 5).
   - Timed on the final tree (86fc2fb6 vs 0e3d87e4, AOT CLI, alternating, medians of 10): f449 wall 7,549 -> 7,306 ms, CPU 47,453 ->
     48,062 ms, allocated 11,131 -> 11,121 MB, peak 2,530 -> 2,511 MB, GC pause 992 -> 1,005 ms; f179 1,016 -> 993 ms; hello 184 ->
     182 ms. f449 at 1 / 4 / 8 / 16 workers (medians of 3): 21,132 -> 21,173, 9,824 -> 9,372, 7,880 -> 7,680, 7,650 -> 7,403 ms. Phases
     (medians of 5): low passes 1,599 -> 1,511 ms, total 7,573 -> 7,283. The steps (IL2NATIVE_TIMES, f449 16 workers): frame slots
     287-392 -> 96-166 ms, frame slots again 81-98 -> 44-56 ms.
   - Run time (tools/bench's nine programs, bench-ab built by each tree, two alternations of 5 rounds, best ms): base / mine within
     0.5% each way (dictionary 6.50-6.54 / 6.52-6.53, list_sort 30.20 / 30.27-30.50, linq 24.76-25.08 / 24.41-25.05, tree 12.55-12.56
     / 12.56-12.72, nbody 1.81-1.84 / 1.81-1.84); the bench module is 319,504 bytes on both sides: its code has no recursion whose
     inlining the order changed, so this shows no regression, not a gain. The changed functions are CoreLib's (exception text, dates
     and time zones, the array pools' static constructors), most of them smaller.
   - Gates on the final tree: closed 154 of 155 (f1001 only), also under IL2NATIVE_VALIDATE (its bytes the same); workers PASS;
     plugins 33/33 shipped and checked; AOT publish 0 warnings; stress 1 distinct on every program; suite: f1001, f670, fil06 (known)
     and t631 shipped (passed alone 3 times). bytes-r417 saved.
   - Not done, with what the trace shows (JIT CLI, compile thread, inclusive; Array.Copy under List growth is mostly the GC's pauses
     landing on the allocating frame, not copying):
     - The destroy switch (112 ms): SameCases emits every case into rt.destroy's own builder to compare it (51 ms) and the first of each
       class again; the cases' bodies make functions on first ask (rt.release_struct, the ranges, the held-field releases), so the
       trials cannot leave the one builder before those asks are known. The pattern above (a case that asks for nothing new written
       elsewhere, the asks replayed in order) applies once the case bodies take their builder as an argument.
     - Pre-create (172 ms in the trace, 142-155 AOT): MakeFunction 59, MakeVariant 41 (almost all the variant map's first identity
       hashes), the sort by name 31, PreMake 27. The order is already a stable sort of the keys; the functions' declarations could be
       made on the pool and added in that order, not tried.
     - The request loop's member records (RequestMemberRecords 311 ms, 212 on the compile thread): MembersOf 117, ResolveMemberQueries
       59 (the flow solver's Resolve). As R4.15.
     - Frame slots: what is left of the step is the levels' barriers (one Work.Each a level and a round) and the ConstLocals group.

   **Built (ME-R4.18): f449 allocates 1.58 GB less (11,122 -> 9,543 MB) and uses 2.7 s less CPU; the groups phase ~30 ms shorter,
   not the 400 ms asked; no byte changed.** Measured with dotnet-trace gc-verbose on the JIT CLI (f449, 16 workers; the allocation
   ticks summed by type, by the first compiler frames and inclusively under a frame, by a small TraceEvent tool) and with
   IL2NATIVE_TIMES / IL2NATIVE_IL_PHASES (AOT CLI) for the steps and each phase's allocation.
   - Groups (Solve's "groups" mark, serial; f449 ~700 ms). By step: OwnerFacts.Solve ~360 ms (body flows 146, their write replays
     46, ParamProv 82, Shared 50), the method facts ~100, BuildGraph 60-100 (the immortal types' lazies ~45, PrepareDestroys ~40).
     Built: ParamProv's worklist by component, callers first (77,536 dequeues -> 44,896), its unused callers table gone; Shared takes
     a key once and makes no reason for a key already shared; AliasesByShape walks only the slot's own shape when another does not
     alias; the method facts' release sets keyed by their arrays, not strings, sorted in a reused list, the solve's closure no
     longer made on every Facts query; the reflection thunk test by type (it printed every method's name); the immortal instances
     read a type's attributes once. The phase: 698 -> 667 ms wall, 466 -> 427 MB (medians of 5).
   - Tried and dropped: the owners' components by call-graph level on the pool. Three things stop it as the solve stands. (1) 2,495
     body flows read the summary of a callee outside the call graph's edges (delegate and virtual targets); 2,442 of them read a
     later component at a lower level, 9 an earlier one at the same or a higher level, so a level is not a closed set (a snapshot at
     the pass's start with deferred readers could order them). (2) The flows read the type sets before FreezeForJobs (after groups),
     whose Holds/Exact memos and lazy variables are written on read: not safe on two threads. (3) The key and type interning would
     need serial fallbacks, and a serial rerun moves the key ids (and with them the order of the answers). Not built.
   - Allocation (f449, IL2NATIVE_IL_PHASES, medians of 5): lowering 3,307 -> 2,587 MB, low passes 1,910 -> 1,591, back end 1,687 ->
     1,195, groups 466 -> 427; total 11,122 -> 9,543. The sites, each the same work with fewer objects: the live sets read in place
     as bit rows (LiveMap; a HashSet per block before); Phis.Concat(Code) as a struct walk (22 sites); closures made at a method's
     entry on every call moved into methods of their own (EmitOp's handler lookup, DebugInfo's stand-ins, Inline.StepCore's skip,
     the planner's bases, NullChecks' per-block actions); tables presized (the planner's nodes and keeps, Moves, IfConversion's
     users, NodeTable in one step); successors once each without Distinct; MayThrow's callers as flat arrays; ConstLocals gathers
     only variables whose every store is a constant; CountPairs' states as bit rows; NullChecks' per-block tables from a thread
     pool; Peephole, Locals and LowStructure build into the worker's list and copy the body out at its size (the body's list grown
     by doublings was most of the emission's allocation); the slots' interference as bit rows in the thread's array.
   - Timed on the final tree (b322e08c vs 1c83a8eb, AOT CLI, alternating, medians of 10): f449 wall 7,354 -> 7,414 ms, CPU 49,234
     -> 46,547 ms, allocated 11,122 -> 9,543 MB, peak 2,534 -> 2,481 MB, GC pause 1,000 -> 924 ms; f179 988 -> 960 ms (1,490 ->
     1,252 MB); hello 181 -> 179 ms. f449 at 1 / 4 / 8 / 16 workers (medians of 3): 20,734 -> 20,509, 9,598 -> 9,530, 7,817 ->
     7,658, 7,548 -> 7,538 ms. The phases' total wall 7,215 -> 7,216 ms (medians of 5). The wall does not follow the CPU: the cut
     allocation is on the workers, and the wall is set by the serial stretches.
   - Gates on the final tree: closed 154 of 155 (f1001 only), also under IL2NATIVE_VALIDATE, bytes identical to bytes-r417 (156
     modules, 55,776,096 bytes) both ways; workers PASS; plugins 33/33 shipped and checked; AOT publish 0 warnings; stress 1
     distinct on every program; suite: f1001, f670, fil06 (known), no flake. bytes-r418 saved. No run-time bench: no output
     changed.
   - Not done: the groups phase is still serial and ~670 ms. What is left: the owners' body flows (146 ms) need the type sets
     frozen first (or reads that write nothing) and a level order that holds for the non-graph callees; the immortal types' lazies
     and PrepareDestroys (~85 ms in the JIT trace) were not touched. Allocation: the low builder's Node and list growth, Stackify's
     tuples and tables (~78 MB), CountUses' dictionaries (56 MB), StructLevel's GroupBy (~42 MB).

   **Built (ME-R4.19): the engine's lock contention mostly gone (f449: 14,368 -> 2,265 contentions), a solve answered by the one
   before when its questions get the same answers, the low passes' dominators kept while the graph is the same; no byte changed.
   The goals (engine CPU -3 s, wall -250 ms, low passes -2.5 s, ~30 walks per function) were not reached: the wall is flat (f449
   7,161 -> 7,210 ms, medians of 10; 7,572 -> 7,292 in the other set of 5).** Measured on the JIT CLI (dotnet-trace sampling and
   contention events) and the AOT CLI (IL2NATIVE_TIMES, IL2NATIVE_IL_PHASES; a thread-cycle probe and a block-walk probe, not kept).
   - Why Sccp runs 69,650 times for ~33,000 methods: 32,539 + 14,851 + 2,596 + 12 engine solves over the rounds and 19,665 in the
     specialisation. Of the 36,612 engine re-solves, 8,397 ask the same questions and get the same answers (the rest: an argument
     changed 8,134, a call's value 10,471, an instance field 2,668, a static 550); the specialisation's 19,664 all do. A solve's own
     steps are small: most of its time is its oracle's (ProgramFacts.Call ~64% of Sccp.Solve in the JIT trace: PureCalls' nested
     solves and raw imports, and a virtual call's walk over every implementation's return: 2.85 M Return reads in round 2 alone).
     Built and taken out again: Sccp.Replay (the recorded questions asked again in order; the solve taken when every answer is the
     same: it is then the solve that would be made; the specialisation replaying the engine's last solve). The replay asks the same
     oracle questions, so it saved the solve's own steps only: Sccp time did not fall measurably, its records added ~50 MB and the
     engine's CPU read slightly higher. A memo is worth it only where it answers without asking (the oracle's answers versioned).
   - Contention (JIT trace, round 1: 17,627 contentions, 2,284 ms waited): the work pool's lock 12,999 / 878 ms, MethodSource.Slot's
     constructed-types lock 1,388 / 443 ms, then ImplementationOn, PreinitManager.StaticValue, ShareConstants.Order, GeneratorNeeds,
     KeptBodies' lazies. Built: the pool lock-free for workers (jobs published copy-on-write, claimed by a count, one wake per
     worker); Slot extends the index under the lock only when the published count is short and reads the candidates outside it
     (DispatchIndex.Synced). AOT f449 contentions 14,368 -> 2,265; round 1 7,715 -> 1,188. CPU unchanged within noise.
   - Low passes: 1,129,314 block walks for ~20,561 live functions (~55 each); share constants 11.15, forwarders/merge 8.09, the check
     group 5.63, inline 4.78, frame slots 4.34. Built: share constants keeps the first run's node orders for the second and skips the
     call rewrite in bodies whose scan calls no shared member (11.15 -> 9.45); Graph.Dominators kept on the body with a copy of the
     graph it read and used again while the graph is exactly that one (95,765 -> 32,202 made). Low passes alloc 1,590 -> 1,455 MB;
     CPU within noise. Not built: check-pass fusion, more changed-since stamps (count pairs has one already), a CFG version stamp
     (the successor lists are written in too many places to trust one: the memo compares instead).
   - Timed (AOT, alternating, medians of 10): f449 wall 7,161 -> 7,210 ms, CPU 47,000 -> 46,422, allocated 9,539 -> 9,409 MB, GC
     pause 972 -> 1,038 ms; f179 972 -> 952 ms; hello 178 -> 186 ms. f449 at 1/4/8/16 workers: 20,018 -> 20,021, 9,322 -> 9,061,
     7,482 -> 7,746, 7,567 -> 7,365 ms.
   - Gates on the final tree: closed 154 of 155 (f1001 only), also under IL2NATIVE_VALIDATE, bytes identical to bytes-r418 (156
     modules, 55,776,096 bytes) both ways; workers PASS; plugins 33/33 shipped and checked; AOT publish 0 warnings; stress 1
     distinct on every program; suite: f1001, f25, f670, fil06 (known). bytes-r419 saved. No run-time bench: no output changed.
   - Left: the oracle's cost (PureCalls' nested solves, the per-implementation return reads of virtual calls; a per-batch memo of a
     slot's meet would need the reads logged per reader), the walks.
   Built (ME-R4.20): the stretches of the pooled phases where few workers are busy. No output byte changed.
   - Why: per phase, f449's wall at 1 / 8 / 16 workers was engine 4,913 / 1,493 / 1,470 ms and low passes 4,073 / 1,464 / 1,698:
     about 3x on 8 cores. A busy-worker sampler per step (local branch probe20, not merged) gave the low passes at 16 workers
     1,765 ms with 869 ms serial: inline again 225 ms at 1.1 busy, share constants 452 at 3.3, forwarders/merge 167 at 5.3,
     frame slots again 120 at 1.5, count pairs 114, loop/static loads 105.
   - Low passes, built: count pairs' ZeroReleases keeps its states as words (114 -> 24-61 ms; loop loads 105 -> 14); MayThrow and
     CallCounts find a function by a place number on it, not a dictionary (227-412 -> ~105 ms in all); ShareConstants.Slots compares
     values in place before making a column, the plans' reads on the pool (74 -> ~40 ms). After: 1,100-1,150 ms at 16 workers,
     serial 418; 1,153-1,247 at 8 (16 no longer slower than 8).
   - Engine, found: the re-solves are the same at 1 and 16 workers (690 batches, 115,768 processings, 50,990 redone: the batches
     are Jacobi), so no order avoids any. CPU 7.0 -> 12.7 s from 1 to 16 workers is ~1.6x per item on hyperthreads, GC pauses
     stalling every busy worker, and the GC threads (2.0 -> 2.7 s). A batch waits for its longest node: 248 of 331 pooled batches
     are bound by one node (570 ms in all), the reflection flow nodes processed again 25-34 times at up to ~30 ms each.
   - Engine, built: the batches start their longest processings first (by the ticks of each node's last processing; the order
     changes no context or merge) and a small batch with two long ones goes to the pool; GeneratorNeeds without its lock (its lazy
     tables safe to fill from any thread; ~566 ms of waits in the JIT trace); the reflection flows' ByName sorts positions, not
     tuples (670 of Flow's 1,012 ms). Engine + fixed points ~1,604 -> ~1,480 ms: the 1,200 goal not reached.
   - Dropped (measured): small batches to the pool by total cost >= 1 ms (no gain); read count as the cost guess (does not track
     time).
   - Timed (AOT, alternating, medians of 10): f449 wall 7,340 -> 6,677 ms, CPU 46,859 -> 45,312; f179 949 -> 929; hello 179 -> 170.
     f449 at 1/4/8/16 workers: 20,582 -> 20,060, 9,607 -> 8,726, 7,766 -> 7,306, 7,253 -> 6,713 ms.
   - Gates on the final tree: closed 154 of 155 (f1001 only), also under IL2NATIVE_VALIDATE, bytes identical to bytes-r419 both
     ways; workers PASS; plugins 33/33; AOT publish 0 warnings; stress 1 distinct on every program; suite: f1001, f670, fil06,
     f25 (known). bytes-r420 saved.
   - Left: the reflection flow nodes' repeated processing (process what changed, not the node whole); the fixed-point steps
     (~110 ms serial); the per-round MayThrow; frame slots' thin rounds; share constants' serial 110 ms; GC pauses inside pooled
     steps (allocation); lower, back end, groups, generate late and lower parts, which were not looked at here.
   Built (ME-R4.21, stopped early by the owner for other priorities; three commits landed): no output byte changed.
   - Lower parts: the core methods, the template dispatch and the member records' query walks looked up once; the records' plans
     on the pool. Pre-create: the declarations and the variants' lists on the pool; the variant and job slot marks kept on the
     function; the job roots' edges on the pool. Back end: the verifier's edge check linear, its scratch sets sized to the
     function; large functions' locals over bit rows; the large bodies first in the pooled steps.
   - Timed (AOT, alternating, medians of 10): f449 wall 6,806 -> 6,327 ms, CPU 45,969 -> 45,984, allocated 9,318 -> 9,177 MB;
     f179 928 -> 895; hello 167 -> 167. f449 at 1/4/8/16 workers (medians of 3): 19,723 -> 18,786, 8,733 -> 8,179,
     7,246 -> 6,661, 6,956 -> 6,178 ms.
   - Gates: closed 154 of 155 (f1001 only), also under IL2NATIVE_VALIDATE, bytes identical to bytes-r420; workers PASS; plugins
     33/33; AOT publish 0 warnings; stress 1 distinct on every program; suite: f1001, f670, fil06 (known) and checked
     f69_weak_idiom once under load (3 of 3 passes alone: a load flake, new to the list).
   - Not done: the destroy switch on the pool, lower's own timeline, a per-step timeline of the back end; an uncommitted
     CanonicalSpecs change was left in a stash.
   - From here the measure is wall at 1, 2, 4 and 8 workers (16 as a check), not 16 alone: a slice may not be worse at any
     count, and the low counts weigh most. Timings and the suite's program compiles use the NativeAOT-published compiler.
   Built (T2): the IL suite's program compiles go through the compiler compiled ahead of time against NativeAOT (the
   apples-to-apples build, until the self-hosted compiler exists). A harness change: no compiler source changed, no module byte.
   - Commands: `node tools/il-tests.mjs [--modes shipped,checked] [--jobs N] [--threads N] [--heavy-threads N] [--with-off]
     [--no-csharp-cache] [prefixes]` (the chain's suite step: `--no-build --modes shipped,checked`). It needs
     artifacts/il2native-aot/il2native.exe newer than src/Il2Native and src/Il2Native.Cli (`dotnet publish src/Il2Native.Cli -c
     Release -r win-x64 -p:Aot=true -o artifacts/il2native-aot`); without --no-build it publishes it, with --no-build a missing
     or stale one ends the run: there is no fallback to the in-process compiler. Homelab chain: tests/out/middle/all422.ps1
     (build, AOT publish first, the closed set under IL2NATIVE_VALIDATE, chain422: base AOT, closed set + bytes vs bytes-r420,
     workers, plugins off, stress, A/B, f449 at 1/2/4/8/16 workers, gc, phases; suite422; then t422: 10-run A/B f449, f179 and
     hello 5, phases).
   - What runs where: a process of il2native.exe (tests/Il2Native.IL.Tests/AotCompiler.cs) for every program compiled to a
     module: FrameworkPrograms, CyclePrograms, ThreadPrograms, RuntimePrograms and the exports program, both builds; the
     assembly alone in its directory; --checked, --no-threads, --gc-stress, --keep-metadata from the program's comments, the
     leak check's IL2NATIVE_IL_COUNT_OBJECTS and IL2NATIVE_MEMSTATS in its environment. No CLI option was added. In the workers'
     process: the groups of checks that call the compiler's API (types ... lowfold, determinism, platform, size, speedswitches),
     Programs (the stub CoreLib's 9: their leak counter, IlCompiler.LiveCounter, is a test hook no command line has), and a
     second compile of the 255 programs whose checks read the compiler's state (EndToEnd.NeedsState: the type table behind a
     cycle or thread program's "// live: n", the escape, owners, idiom, groups, tokens ... comments); that compile's module must
     equal the AOT one (a check of its own). Byte identity: closed set through the new runner 156 of 156 identical to
     bytes-r420 (55,776,096 bytes); checked build, the same 156 against the in-process compiler's (53,568,757 bytes).
   - Off: the plugins group (PluginChecks, PluginFeatureChecks, 33 checks a build; NativeAOT loads no plugin): tools/il-tests.mjs
     OFF, reported as "off: need the self-hosted compiler: 2 jobs"; take it out of OFF, or --with-off, to run it.
   - Kept from the stopped T1 work: the C# compile cache (IL2NATIVE_CSHARP_CACHE, tests/out/csharp-cache) and each job's time
     report ("job time in all", "compiles:", tests/out/il-tests/jobs.json). Not kept: its JIT settings and experiments.
   - Concurrency (homelab, 16 logical cores, full suite both builds; jobs x threads a compile, wall, job-seconds): 16x1 861 s,
     10,299; 16x2 870 s, 10,785; 8x2 809 s, 6,337; 8x4 811 s, 6,258. Default 8x2 (half the cores; a heavy job 8 threads; at the
     tail a job gets the cores the running ones leave). The machine is CPU-bound: of 6,362 job-seconds, 3,465 are il2native
     processes and 2,116 the in-process compiles for the compiler's state.
   - Suite, before -> after: wall 1,899 -> 821 s, job-seconds 23,365 -> 6,362, C# compiles 4,038 -> 61 s (cached).
   - A broken compiler is still caught: Rt.Checked's signed remainder lowered as a division (homelab only, never committed)
     failed f166 and f168 in both builds and t021 by its byte check; reverted, all passed.
   - Gates (final tree): closed 154 of 155 (f1001), also under IL2NATIVE_VALIDATE, bytes identical to bytes-r420; workers
     PASS; AOT publish 0 warnings; stress 1 distinct on every program; plugins off; suite: f1001, f670, fil06 (known) in
     both builds. f449 base vs mine at 1/2/4/8/16 workers (medians of 3): 18,934/18,805, 12,184/12,016, 8,191/8,244,
     6,747/6,546, 6,334/6,280 ms (one compiler: noise).
   Built (ME-S1, no-test period: build, AOT publish, compiles of hello/f179/f449 and timings only). No module byte changed:
   hello 18,040, f179 626,352, f449 4,266,942 bytes before and after, each identical to the base's.
   - One solve per method. The engine keeps each method's last evaluation (its Sccp and import decisions:
     KeptBody.SetLast in MethodSource.Method); ProgramFacts.Specialise takes it (KeptBody.TakeLast) instead of solving the raw
     body again. Invariant: a method's node is evaluated again whenever a cell it read descends or a coarse question it asked
     changes answer (Engine.Changed/Wake), and Engine.Run returns only with nothing queued, so the last evaluation was made
     under the final cells through the same Optimistic view the specialisation sets (SpecialiseCells = the engine's Result).
     Only a method the engine never evaluated is solved again (f449: 1). Specialisation solves: 19,665 -> 1. Sccp solves in
     all: 69,663 -> 49,999.
   - At most one more import. The directed import is made only when it can differ from the raw one: decisions the importer reads
     (ImportFacts not IsEmpty: decided branches and NoWay, folded calls and objects, devirtualized calls, proven casts,
     fact-directed format calls), a plugin Rewrite hook, or a call where ConsoleIdiom.SiteRule holds; otherwise the frozen raw
     body is the specialised body (ProgramFacts.SameAsRaw). Those constructs keep the re-import because Importer.Run reshapes the
     pruned graph (trivial phis, bool threading, foreach lists, memory idioms) and numbers it anew. IL imports on f449:
     19,851 raw + 19,666 specialised -> 19,851 + 1,664 (hello 73, f179 362 of the specialisations). Variants and inline callees
     already read the kept body (R1, ClosedPath's check); nothing changed there.
   - Verification out of the shipping path: Module.ValidateAlways = Checked; the low verifier (17,025 calls on f449) and the
     WASM validator's two module walks run only in a checked build or under IL2NATIVE_VALIDATE. The back end's second MarkDead
     reads each body's kept LowCallScan (now with Others: functions named other than by a call) and walks only the bodies
     changed since (LowModule.MarkDeadAgain; invariant: every pass that changes a body in place calls Graph.Touch, checked by
     Graph.CheckKept under IL2NATIVE_VALIDATE; AfterOptimize hooks and RcStats touch all). The encoder's may-throw facts are
     made per body in the peephole pass's trip through the pool (WasmModule.ScanThrows), so ComputeMayThrow no longer walks
     the module.
   - Identical bodies before lowering: not built. No key over what lowering reads is known sound: FunctionLowering and its
     plan (about 11,000 lines) read the frozen facts by method and node id (solution types, exact types, callees' functions by
     name, type ids, statics, frame names and positions). Measured instead (IL2NATIVE_TIMES line at the low passes' first
     merge): 11,714 functions merged into 798 classes, of which 2,965 were lowered from IL (400 classes); their lowering was
     about 5% of lowering's CPU (324 to 499 ms of 8.2 to 9.6 s at 16 workers). That is the most such a key could save. Tried
     and taken back: merging before the first low-pass group (it found 11,726 of the 11,740) cost 669 to 759 ms at one
     worker against 534 to 564 ms. MergeIdenticalBodies still forwards 11,714, plus 5 after the inliner.
   - Timed (AOT, homelab, base c47e6fcd = d341edf7's compiler). f449 at 1/2/4/8/16 workers, wall (medians of 3):
     19,112 -> 18,299, 12,266 -> 11,567, 8,291 -> 7,949, 6,624 -> 6,434, 6,396 -> 6,175 ms; CPU 30,922 -> 30,594,
     32,922 -> 31,781, 33,469 -> 33,234, 36,250 -> 36,656, 44,953 -> 43,375 ms. A/B at 16 (medians of 10): wall 6,379 ->
     6,211 ms, CPU 45,701 -> 43,720 ms, allocated 9,172 -> 8,846 MB, GC pause 993 -> 963 ms. f179 912 -> 876 ms, hello 172 ->
     166 ms. One worker, per phase (one run each): specialise 835 -> under 40 ms wall; back end 1,951 -> 1,596 ms.
   - Left: the expected cut (30 s to 22 s of CPU) did not come: the specialisation and the verifier were about 1.5 s of
     30 s at one worker. The large items are the engine (about 7 s), lowering's plan (about 5.5 s of lowering's 8 s CPU at
     16 workers) and the low passes (about 6 s).
   Built (ME-S2, no-test period; partly: point 1 of the stage and parts of 2 and 4). No module byte changed: hello 18,040, f179
   626,352, f449 4,266,942 bytes, each identical to the base's (cebddbc4) at every step.
   - The low body is flat. LowBuilder writes an FBody (Core/Ir/Flat.cs) directly: nodes, blocks and regions are rows, lists are
     segments of one int pool, and handles (FNode, FBlock, FRegion) are a body and a row index. The low fields (position, inline
     scope, count cause and probes, LOp) are in the node row; a region carries its tag and CatchRef. Every low pass, the inliner,
     LowVerifier, the low text form and LowStructure read and edit it. The low Node form is deleted (Node.L/Pos/Scope/Cause/
     Probes, Region.Tag/CatchRef, Body.Function, Body.DomMemo). A low body has its own small arrays, not a thread's arena: about
     46,000 bodies live from lowering to the back end. Invariants: a row is never reused, so a handle is one node for the body's
     life (a trial's rows stay, in no list: a trial key that names a construct's end by identity stays distinct, as the Node
     form's new objects were; truncating them changed rt.destroy's switch classes, f179 -25,894 bytes, and was taken out); every
     list and block edit checks the handle's body; a null compare of a handle is a compile error (CS0472, CS8073).
   - Dominators are cached on the body's shape version (FBody.LowDominance); every edit of a region, a block's region, a region
     list or the root bumps it. The whole-graph compare (DomMemo) is gone.
   - Per-node tables by row: Graph.UseCounts, and LowStructure's locals, users, use counts, stack marks, skips, slots (with the
     slotted nodes kept in insertion order, which fixes the order locals are made), pre-pushes and code positions. A branch's
     operands are copied into one list per function. FList is an ICollection (a List of it is one copy). CloneBody's body is made
     at the source's size.
   - Timed (AOT, homelab, base cebddbc4). f449 at 1/2/4/8/16 workers, wall (medians of 3): 17,829 -> 17,163, 11,570 -> 11,310,
     7,972 -> 7,684, 6,554 -> 6,309, 6,298 -> 5,656 ms; CPU 30,125 -> 25,625, 31,297 -> 27,484, 32,703 -> 28,531, 34,578 ->
     31,062, 43,844 -> 36,266 ms. A/B at 16 (medians of 10): wall 6,173 -> 5,834 ms, CPU 43,234 -> 38,188 ms, allocated 8,844 ->
     9,437 MB, GC pause 960 -> 732 ms. f179 866 -> 851 ms (allocated 1,146 -> 1,230 MB), hello 166 -> 166 ms. One worker, per
     phase (one run each, wall/CPU): low passes 3,788/6,422 -> 3,425/4,625 ms; back end 1,591/2,797 -> 1,361/1,797 ms (translate
     883 -> 651 ms); lower 3,606/6,641 -> 3,614/5,062 ms.
   - Allocation rose by about 600 MB on f449: a handle is 16 bytes where a reference was 8 (every dictionary and list of nodes
     doubles), a body's rows and pool grow by doubling and keep the old segments, and a trial's rows stay. CPU fell anyway: fewer
     objects to trace, so less GC CPU and pause.
   - Not built: the passes fused (still about 55 walks per function; no walk count or dominator-build count was measured), loops,
     liveness and may-throw kept valid across passes, one canonical key for merge and share, the back end reading the flat body
     without its Wasm Instr copy (Peephole and Locals still run twice), and per-node dictionaries in about 25 pass files.
   Built (ME-S2b, no-test period; part A of its work order built except reclaiming a trial's rows; parts B and C not started). No
   module byte changed at any step: hello 18,040, f179 626,352, f449 4,266,942 bytes, identical to c6028417's and cebddbc4's.
   - A lowering job's low body is built in the thread's arena (FArena, as the high bodies are) and settled when the job ends
     (FBody.Settle): segments compacted into one pool, rows copied into arrays of the body's own with a quarter's room, the arena's
     arrays given back. Invariant: a job's body is finished on the thread that rented the arena; the body that outlives the job
     owns its arrays.
   - The hot passes' tables are by row: FNodeMap and FRowSet (one body's nodes or blocks, the thread's arrays, cleared on Dispose)
     and FRowTable (a copy's source rows to its rows) replace dictionaries and sets of handles in ForwardStores, SingleStores,
     ZeroReleases and the count-pair rewrites, NullChecks (canon, per-block facts, ranks, reverse post order), SameBaseLoads,
     LoopLoads, the constant-locals pass and the inliner's copy and per-job replacement table. Merge and share keys are kept as
     exact long[] arrays, and a key is compared with a kept one by a sink that compares as it goes (no list); share constants' key
     places nodes as it walks instead of caching a node order for every body (142 MB). Invariant: a table is read only for the
     body it was rented for (FNodeMap refuses another body's handle).
   - The inliner's cleaned measure (size, locals) is read off the callee's body with no copy (Inliner.CleanedMeasure): the reads
     ForwardStores would forward, the nodes and stores RemoveDead would take out (the same fixed point in any order), the
     variables CompactVars would keep. IL2NATIVE_VALIDATE compares it with the copy's measure (Cleaned); it passed on the three
     programs.
   - Timed (AOT, homelab; c6028417 -> this, cebddbc4 in brackets). f449 at 1/2/4/8/16 workers, wall (medians of 3): 17,006 ->
     16,485 (17,884), 11,000 -> 10,831 (11,502), 7,670 -> 7,540 (8,132), 6,141 -> 5,971 (6,499), 5,909 -> 5,679 (6,169) ms; CPU
     25,750 -> 24,531 (29,469), 26,453 -> 27,125 (32,438), 28,438 -> 27,625 (32,469), 32,281 -> 30,359 (35,859), 38,250 -> 36,469
     (44,266) ms. A/B at 16 (medians of 10): wall 5,804 -> 5,771 (6,066) ms, CPU 37,203 -> 37,766 (43,719) ms, allocated 9,441 ->
     8,618 (8,840) MB, GC pause 732 -> 711 (976) ms. f179 865 -> 840 (855) ms, hello 163 -> 165 (163) ms. One worker, per phase
     (wall/CPU/MB): lower 3,538/6,062/2,793 -> 3,441/4,969/2,405; low passes 3,379/4,922/1,617 -> 3,051/3,625/1,159; back end
     1,403/2,641/971 -> 1,385/2,062/971.
   - Not built: a trial's rows reclaimed (a trial key names a construct's end by its row; reused rows make two keys equal, as the
     f179 rt.destroy change showed; a few hundred rows in one function), part B (the back end from the flat body, Peephole and
     Locals once) and part C (the passes fused to about 10 walks, one key for merge and share, kept analyses). Walks per function
     unchanged (about 55, not counted).
   Built (ME-S2c, no-test period; part B built in its nearest whole form, part C partly). Module bytes: hello 18,040 -> 18,038,
   f179 626,352 and f449 4,266,942 the same sizes, other bytes (below); every other step byte-identical with 66f9181e's.
   - Walks of a low body's block list per live function on f449 (19,801 functions after the first merge; counted with a temporary
     IL2NATIVE_WALKS, taken out after): 56.6 -> 40.0. By pass, before -> after: mark dead 2.30 -> 2.30; simplify 1.71 -> 1.71;
     forwards 1.08 -> 1.08; merge 5.31 -> 5.31; inline 4.78 -> 3.38; loops built 3.99 -> 1.65; dominators built 1.67 -> 1.67; may
     throw 0.94 -> 0.93; inline again 1.74 -> 1.26; count fast paths 1.58 -> 1.04; merge again 0.39 -> 0.39; share constants 7.16 ->
     5.11, its lending run 3.63 -> 1.86; frame slots 4.40 -> 3.54; count pairs 2.68 -> 2.01; fresh 2.19 -> 2.19; frame slots again
     1.73 -> 1.14; loop and static loads 1.10 -> 0.13; count pairs again 0.58 -> 0.45; checks group 5.84 -> 4.26; null checks
     expanded 1.67 -> 0.78; float stores 1.76 -> 0.11; same base loads 1.06 -> 0.39; no return 1.91 -> 0.66; count constants 1.04 ->
     0.01; the census itself (new) 5.74.
   - A body's census (Core/Ir/Low/Census.cs, LowCensus): one walk per body version (FBody.LowCensus, keyed on shape and value) makes
     its scan (throws, calls, other symbols: Graph.Scan and MarkDead read it) and the facts the passes start from (operations
     present, loads, stores, a float store, a constant store or branch, a foldable variable, an uncounted call, the inliner's size
     and flags, written and read-unwritten fields, loop calls). A pass whose start fact is absent returns at once: ConstBranches,
     CountConstants, SameBaseLoads, FloatStores, NoReturn, RcFastPaths, CountPairs' rewrites, ConstLocals, FoldConstBranches,
     ConstBranches.Fold; the inliner reads callees' facts off it. Invariant: every gate is exact (the pass would change nothing);
     IL2NATIVE_VALIDATE compares a kept census with a fresh one. Loops are kept on the shape version (read only; NullChecks copies
     its set). Share constants' key hash (without the frame name) and callees are kept on the census for the lending run, valid
     while the body, its frame flag and name, and each callee's candidacy are the same.
   - Body keys number blocks and regions by row in stamped per-thread arrays (dictionaries before).
   - Back end (part B, nearest form): a translated body's peephole and may-throw scan run on the pool right after its translation;
     locals, the variable copies (the helper made once before the trip), cold exits, the last tidy and the final coalescing run in
     one trip per function; bodies are encoded with the worker's reused writer (a byte array, not a MemoryStream). Peephole and
     Locals each run once per trip as before. The one byte change: the final coalescing now runs while the may-throw summary is set
     (it ran with none before, every call an edge to a handler), so it reads exactly what Locals.Run reads: hello one local fewer
     (-2 bytes), f179 and f449 different local numbering at the same size. With the summary cleared for that call the three modules
     were byte-identical to the base, which is how the change was isolated.
   - Timed (AOT, homelab, base 66f9181e, medians of 3). f449 at 1/2/4/8/16 workers, wall: 16,641 -> 16,891, 10,947 -> 10,806, 7,351
     -> 7,440, 5,988 -> 5,981, 5,701 -> 5,621 ms; CPU 24,750 -> 25,938, 27,266 -> 26,781, 28,047 -> 27,266, 30,281 -> 29,141,
     37,984 -> 37,859 ms. A 7-run A/B at 1 and 8 (same binary) gave 16,762 -> 16,524 and 6,126 -> 6,041 ms: the 1 and 4 worker
     medians of 3 are within the run-to-run spread, not a measured gain. A/B at 16 (medians of 10): wall 5,763 -> 5,634 ms, CPU
     37,375 -> 36,844 ms, allocated 8,618 -> 8,508 MB, GC pause 724 -> 702 ms. f179 835 -> 842 ms, hello 161 -> 162 ms. One worker,
     per phase (wall/CPU/MB): low passes 3,156/4,484/1,160 -> 2,954/3,938/1,076; back end 1,346/2,141/971 -> 1,397/2,469/953.
   - Measured lesson: walks are not where the low passes' time is. A third fewer walks bought about 0.2 s of 3.1 s; a sampled profile
     puts the rest in per-call scratch (clearing and growing arrays, stacks, dictionaries) in ConstLocals, ZeroReleases, FrameSlots'
     rewrite, and the keys' node emission.
   - Not built: the fused driver with a worklist (the second runs already skip a body left unchanged, from S2b; frame slots again
     was not made incremental: its inlining reads callees and a new may-throw set, and an exact skip rule was not found), one key for
     merge and share (their callee naming differs: order versus candidacy), kept liveness and use counts, the back end reading the
     flat body with a per-thread instruction array (the may-throw summary between peephole and locals, and frames, live functions and
     indices after them, are module-wide, so bodies stay per-function lists). About 10 walks per function is not reached (40).
 once f449 is under 10 s; then the plugin interface on the stage-to-stage form.

## 6. Risks and open points

- **Templates are the unproven part.** The memory model's facts (ownership, groups, type sets) must be shown to be
  either independent of a hole or a split cause; a fact missed is wrong code, not slow code. The proofs of the memory
  model have to be restated over templates. Smallest first step: templates for definitions whose instantiations
  already end as one body today (the measured 4,788-body set), checked by comparing with today's output.
- **The decide pass** duplicates analysis the job does today (liveness at last use); it only pays if apply becomes
  cheap. Measured before it is committed to.
- **Per-body cost of 0.8 ms** is an estimate from walk and allocation counts, not a measurement.
- Even if the full target is missed, each stage is a gain on its own: no dead work (−8 s CPU), templates (about half
  the bodies), flat IR (allocation and walks).
