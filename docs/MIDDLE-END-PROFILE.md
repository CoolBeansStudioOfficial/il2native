# Middle-end profile (ME-M)

These are measurements of the compiler as of `5fb1ae7b` on the `middle-end` branch, followed by a ranked proposal for making it faster.

How the numbers were taken:
- **Machine:** the homelab (Ryzen 7 7800X3D, 8 cores / 16 threads, 32 GB). The cache was off and nothing else was running.
- **Compiler:** unless a table says otherwise, the NativeAOT-published CLI (`artifacts\il2native-aot\il2native.exe`), with server and concurrent GC and 16 workers.
- **Wall and CPU:** wall times come from AOT runs. Each figure is the best or typical of 2-3 runs; f449 varies by about ±0.5 s.
- **Attribution:** where code is named as the cause, it comes from EventPipe traces of the JIT-hosted CLI. Those traces use sampled CPU ("own method" means exclusive time plus the BCL code it calls), GC allocation ticks, and contention events. They also use temporary counters that have since been removed (nodes created, node and block hash calls, full-body walks, BodyCopy, IL instructions, and sampled callers).

The switches used: `IL2NATIVE_IL_PHASES=1` gives per-stage wall time, CPU split by main thread / workers / GC threads, allocation, pauses and contention. `IL2NATIVE_TIMES=1` gives step times and the dead-job report. ME-M.1 adds three things to these reports, all free when the switches are off:
- the bytes each job allocates;
- the number of live functions after each low-pass step;
- live, dead and forwarded counts at the back end.

It also names the CLI's threads, so the AOT CLI's phase lines split CPU by thread the way the tests' host does.

## 1. Fixed costs

| Program | AOT CLI wall (CPU) | JIT CLI wall (CPU) | tests host (JIT) | NativeAOT ilc + link |
|---|---|---|---|---|
| hello | 0.24-0.26 s (0.8-1.2 s) | 1.12-1.42 s (2.4-2.9 s) | – | 0.515 + 0.127 = 0.64 s |
| f10 | 0.26-0.29 s | 1.18 s | 2.49 s | 0.51 + 0.13 = 0.64 s |
| f179 | 1.47-1.60 s (7.4-8.5 s) | 3.30 s (11-13 s) | 4.09 s | 0.94 + 0.15 = 1.08 s |
| f449 | 16.8-17.9 s (80-83 s) | 19.5 s (94-95 s) | 20.4-20.9 s (96-98 s) | 1.40 + 0.17 = **1.57 s** |

Start-up of the AOT CLI:
- main is reached at 11 ms after the process starts;
- compile starts at 12 ms;
- the first import happens at 18 ms.

On hello, the AOT run spends 0.23 s in total, the largest stage being the scan at 0.12 s. The JIT CLI spends 1.11 s on the same program. Its scan alone takes 0.40 s, because 2,141 methods are jitted during the engine. Across the whole hello run, the JIT compiles about 9,000 methods.

The fixed cost is therefore already below NativeAOT's: 0.24 s against 0.64 s on hello. The JIT host adds about 0.9 s at hello size and 2.6-3.5 s at f449 size (on f449 the JIT spends 6.3 s of CPU on 33,701 methods). Any goal timing should use the AOT CLI. Section 5 deals with the rest of the gap, which is per-method work.

NativeAOT's ilc in more detail:
- **f449:** its CPU is 4.6-6.6 s. With `--parallelism:1` it takes 3.09 s wall and 3.83 s CPU.
- **f179:** 1.94 s wall and 2.28 s CPU at parallelism 1.
- **hello:** 0.94 s wall and 1.16 s CPU at parallelism 1.

## 2. f449 by stage (AOT, 16 workers)

| Stage | Wall s | CPU s | Main s | Workers s | GC thr s | Alloc MB | Pause ms |
|---|---|---|---|---|---|---|---|
| scan | 3.41 | 20.5 | 1.86 | 9.5 | 9.1 | 6,572 | 488 |
| specialise | 0.27 | 2.8 | 0.03 | 1.7 | 1.1 | 778 | 105 |
| solve (reach..flows) | 0.79 | 1.1 | 0.75 | – | – | 419 | – |
| groups | 2.55 | 3.8 | 2.45 | – | – | 638 | – |
| signatures, plan facts | 0.28 | – | 0.28 | – | – | 161 | – |
| pre-create | 0.10 | – | 0.10 | – | – | 150 | – |
| lower (jobs + join) | 1.70 | 21.0 | 0.19 | 15.5 | 5.4 | 7,058 | 404 |
| late generation | 2.82 | 5.4 | 2.69 | – | – | 1,169 | – |
| low passes | 3.42 | 16.9 | 2.08 | 11.6 | 3.3 | 5,531 | – |
| back end | 1.54 | 9.6 | 0.17 | 6.7 | 2.8 | 4,186 | – |
| **total** | **16.88** | **81.5** | **10.58** | **45.0** | **26.0** | **26,662** | **1,679** |

There were 10,913 contention events. The serial stretches (solve, groups, signatures, pre-create and late generation) take **6.5 s** of wall time, and every one of them runs on the main thread alone. The parallel stages add another 4.1 s on the main thread, mostly the scan engine's driver (1.86 s) and the low passes' module-wide steps (2.08 s).

Timers inside the stages:
- **Lowering:** LowerPlan takes 16.6 s over 27,086 calls (0.61 ms each), and LowerCode 4.0 s (0.16 ms each). The jobs total 21.35 s.
- **Scan:** Sccp takes 7.0 s over 49,998 runs, EngineMethod 10.1 s, EngineOther 5.8 s, and Il 1.0 s. Specialise's Sccp adds 2.35 s.
- **Low passes:** the slowest steps (wall / CPU ms) are:
  - forwarders and merge: 510 / 1,891;
  - share constants: 633 / 3,328;
  - frame slots: 481 / 1,609;
  - merge again: 192 / 875;
  - the const-branches group: 157 / 2,031.
- **Back end:** verify 384 ms, translate 707 ms, encode 343 ms.

### f179 (AOT): 1.45 s

| Stage | Wall s | CPU s | Alloc MB |
|---|---|---|---|
| scan | 0.44 | 1.0 | 538 |
| lower | 0.19 | 1.9 | 833 |
| low passes | 0.37 | 2.3 | 783 |
| late generation | 0.12 | – | 61 |
| back end | 0.10 | 1.0 | 614 |
| the rest | 0.23 | – | – |

f179 allocates 3.1 GB in total and needs 3,233 jobs, of which 574 are variants.

## 3. Where the time goes, by stage (f449 traces)

### Scan
- **Allocation:** Op[] 1,973 MB and Read[] 1,175 MB, both engine bookkeeping. By site, Engine Ctx.Add is 988 MB, Ctx.Value 607 MB, Register 565 MB, Contribute 509 MB, Static 428 MB, and the Sccp constructor 344 MB.
- **Main thread:** Engine.Register takes 28% and Replay 17%.
- **Contention:** 8,316 events, 1.77 s blocked in total. Pool.Loop accounts for 57%, MethodSource.Slot 14.5%, GeneratorNeeds 12.2%, and KeptBodies.Get 4.9%.
- **Evaluations:** 49,957 evaluations of 19,825 imported methods, about 2.5 per method. The histogram:

  | Evaluations | 0 | 1 | 2 | 3 | 4 | 5 | 6+ (max 36) |
  |---|---|---|---|---|---|---|---|
  | Methods | 121 | 6,863 | 7,279 | 2,708 | 1,468 | 457 | about 930 |

- **Why methods are re-evaluated:** MethodNode re-processings were caused by "r" 37.5% of the time, "a own" 25.9%, "i" 21.8% and "f" 9.1%. SlotUseNode is processed 13,277 times for 804 nodes, 90.7% of those caused by "x all". FlowNode is processed 6,484 times for 1,397 nodes.

### Groups (2.55 s, serial)
- **CPU:** BodyFlow.WildUnionCore takes 25.9% (unions of a `HashSet<int[]>`), CalleeWrites 12.6%, Store 6.7%, Event 3.6%, and JoinedWild 3.1%.
- **Allocation:** 631 MB. CalleeWrites allocates 88 MB and MayRepeat 39 MB.

### Lowering (1.70 s; 21 s CPU)
- **The plan dominates:** Plan.Build accounts for about 4,508 of the 5,930 RunJob samples (76%), and Inline.MakeProtos for about 1,118.
- **CPU by own method:** Planner.Insert 6.3%, InitStores.Find 6.2%, Later 4.9%, ProgramBorrows.Aliases 4.6%, BodyFlow.CalleeWrites 3.8%, Liveness K 3.7%, KeeperCalls 3.0%, LiveSets.Solve 3.0%, ReceiverTypes 2.8%, and FindUnwindFree 2.6%.
- **Contention:** 3,618 events, 2.1 s blocked. **InitStores.Find causes 74%** of them, and InitStores.KeepsThis 6.6%.
- **Allocation by type:** Int32[] 772 MB, Node 458 MB, MemKey entries 340 MB, `HashSet<Node>` 260 MB, and the ByRefLikeLocalWrites iterator 245 MB.
- **Allocation by site:** ProgramBorrows.Aliases (from Analyzer.Decide) 482 MB, FindUnwindFree 349 MB, CalleeWrites 252 MB, LiveSets.Solve 246 MB, ByRefLikeLocalWrites 220 MB, and SetPool.Of 198 MB.

### Late generation (2.82 s, serial)
- **CPU:**
  - LowBuilder.Add 12.6%;
  - **LowBuilder.Place 10.7%**;
  - LowCompare.Same 10.2%;
  - Body.Nodes 9.6%;
  - **LowBuilder.End 8.1%**, which goes through EndBlock into Place;
  - DataCompression.Find 6.9%;
  - LowTrial.Equals 5.5%.
- **Why Place is slow:** `Place` tests `Body.Blocks.Contains(b)`, a linear search of a list, so a large generated function (dispatch, templates, records) costs time proportional to its blocks squared.
- **Allocation:** 1,153 MB, of which `LowCompare.Same` allocates **477 MB (41%)**, mostly `Dictionary<Node,int>` entries (303 MB).

### Low passes (3.42 s; main 2.08 s)
- **Main-thread CPU:** Forwards.ResolveForwards 25.6%, LowBuilder.Prune 11.6%, Graph.MayThrow 7.4%, Graph.Uses 5.4%, FrameSlots.Rewrite 5.4%, and Graph.SpillTryExits 5.1%.
- **CPU on all threads:** Pool.Loop idle 14.2%, ResolveForwards 9.0%, Graph.Dominates 8.6%, Graph.Uses 6.0%, CountPairs.ZeroReleases 5.4%, and LowVerifier.Dominators 5.0%.
- **Block hashes:** there are 157 M of them. **LowVerifier.Dominators makes 47.5% and Graph.Dominates 37.5%.** Both rebuild dominators in `Dictionary<Block,…>` form, function after function and step after step.
- **Node hashes:** 68 M, of which Graph.Uses makes 37.8%, BodyKey.Walk 15%, RemoveDead 8.8%, and ShareConstants.Key 13%.
- **Allocation by site:** 5,551 MB in total. Graph.Uses 840 MB, LowVerifier.Dominators 830 MB, CountPairs.ZeroReleases 365 MB, NullChecks.Facts copies 521 MB, and BodyKey.Walk 259 MB.

### Back end (1.54 s)
- **CPU:** LowVerifier.CheckOrThrow 22.8%, LowStructure.AllocateLocals 20.1%, Locals.Analyze 6.9%, and Stackify 5.4%. The main thread runs Validator.Check serially (50% of the main thread's samples).
- **Allocation:** 4,218 MB. Locals.Analyze allocates 1,055 MB, AllocateLocals 594 MB, and Stackify 516 MB.

### Whole compile
JIT hosting under the tests' host costs 6.33 s of CPU. The process allocates 26.3 GB, and its GC threads use 24.6 s of CPU (16.5 s server GC, 8.2 s background GC).

## 4. Work counts (f449, temporary counters)

| Stage | Nodes created | Node hash | Block hash | Full-body walks |
|---|---|---|---|---|
| scan | 427,823 | 29.8 M | 14.4 M | 494,574 |
| specialise | 415,986 | 9.6 M | 5.3 M | 313,932 |
| solve | 0 | 0.1 M | 0.7 M | 233,733 |
| groups | 0 | 0.3 M | 0.4 M | 295,820 |
| signatures | 0 | 0 | 0.6 M | 54,473 |
| lower | 4,243,461 | 43.0 M | 18.2 M | 2,407,219 |
| late generation | 951,987 | 5.7 M | 2.4 M | 72,280 |
| low passes | 578,202 | 68.0 M | 157.0 M | 2,384,772 |
| back end | 0 | 25.1 M | 41.9 M | 236,212 |
| **total** | **6.62 M** | **181.7 M** | **240.8 M** | **6.51 M** |

Here, "node hash" and "block hash" count calls to `Node.GetHashCode` and `Block.GetHashCode`. Each one is a lookup in a dictionary or set keyed by node or block. A "walk" is one enumeration of `Body.Blocks`.

Sizes:
- **IL instructions:** 449,782 (19,798 raw imports). A raw import makes 0.95 nodes per IL instruction.
- **Lowering:** makes **9.4 nodes per IL instruction**. The compile as a whole makes 14.7.
- **BodyCopy:** 27,086 copies of 519,971 nodes, which is 8% of all nodes created. The copy itself is not a large cost.

Walks:
- **Lowering:** about **89 per job**. The top callers are Planner.Kinds 10.6%, Inline.Clone 4.9%, InitStores.Analyze 4.6%, Planner.Run 4.2%, and LiveSets.Solve 4.2%. Twenty more callers have 2% each, eleven of them in Planner and Moves. Each step of the plan walks the body again.
- **Low passes:** 77-120 per function.
- **Scan:** about 10 per evaluation.

Who makes the hashes:
- **Lowering node hashes:** Planner.Insert 14%, LiveSets.Solve 10.4%, FindUnwindFree 9.7%, Planner.KindOf 9.3%, and Liveness K 6.3%.
- **Lowering block hashes:** LiveSets.Solve 17.4%, FindUnwindFree 14.0%, Analyzer.LiveRange 9.9%, and GuardedDevirt.LoopBlocks 7.7%.
- **Late-generation node hashes:** LowCompare.Same makes 81%.
- **Back end node hashes:** LowVerifier.CheckOrThrow 23.7% and Stackify 15.4%.

Import sizes: 19% of imported methods have at most 8 bytes of IL, 37% at most 16 bytes, and 62% at most 32 bytes.

## 5. Dead work and method count

**Jobs.** f449 runs 27,147 jobs (7,421 of them variants) for 19,726 methods. After lowering, **10,487 jobs are dead** (6,165 of them variants). Together they cost **8.0 s of job CPU and 2.2 GB**; the variants account for 5.8 s and 1.5 GB of that. All jobs together allocate 6.3 GB.

| Dead jobs by kind | Count | ms |
|---|---|---|
| variant owned, referenced by no function | 5,070 | 3,984 |
| method (call), referenced by no function | 2,830 | 1,257 |
| method (implementation) | 768 | 186 |
| variant owned, referenced by dead functions only | 767 | 1,122 |
| variant borrowed return | 327 | 88 |
| method (call), referenced by dead functions only | 272 | 634 |
| reflected | about 370 | small |

**Low passes.** The number of live functions changes as the passes run:
1. 31,565 live after dead marking (10,880 dead);
2. 19,801 after forwarders and merge (11,764 forwarded or merged);
3. 20,561 after share constants.

The back end then ends with 17,026 live and 14,417 dead. About **3,500 functions are optimised by the passes and then dropped**.

**Method count compared with NativeAOT (f449).** We lower **19,785** functions. NativeAOT emits **6,816** MethodCode (3,607 ConstructedEEType).

| Assembly | ours | NativeAOT |
|---|---|---|
| CoreLib | 15,040 | 4,059 (482 of them `__Canon`) |
| System.Linq.Expressions | 2,352 | 1,460 |
| System.Linq | 2,225 | 123 |
| the program | 19 | 14 |

11,759 of our functions are generic instantiations. If every instantiation over reference types shared one body (as NativeAOT does with `__Canon`), a name-based estimate leaves 13,144 distinct bodies, 34% fewer. The rest of the gap comes from other sources:
- variants;
- whole-program devirtualisation keeping more targets;
- System.Linq being expanded per element type: 2,225 functions against 123.

## 6. Scaling and GC

### Workers (f449, AOT, `IL2NATIVE_PROCESSORS`)

| P | Wall s | CPU s | Main s | Workers s | GC s | Contentions |
|---|---|---|---|---|---|---|
| 1 | 39.23 | 60.1 | 17.19 | 20.4 | 22.5 | 0 |
| 2 | 29.18 | 66.9 | | | | 500 |
| 4 | 19.95 | 63.4 | | | | 1,181 |
| 8 | 17.62 | 70.3 | | | | 3,704 |
| 16 | 17.18 | 82.1 | 10.83 | 43.8 | 27.5 | 11,016 |

How each stage scales from 1 to 16 workers:
- **Scan:** 8.53 → 3.83 s. It is best at 8 workers (3.54 s).
- **Lowering:** 9.72 → 1.64 s (5.9 times faster).
- **Low passes:** 9.20 → 3.56 s.
- **Back end:** 4.00 → 1.50 s.
- **Serial stages:** groups, late generation, solve and signatures stay flat at about 6.3 s.

Mutator CPU grows from 37.6 s at 1 worker to 55.6 s at 16, an inflation of 48% that comes from contention, memory bandwidth and SMT. Above 8 workers, the wall time hardly changes.

### GC settings (f449 wall)

| Setting | Wall s |
|---|---|
| default (server, concurrent, DATAS) | 16.9-17.2 |
| gcConcurrent=0 | 18.4-19.2 (pause 3.3 s) |
| workstation | 26.0-26.2 (pause 8.5 s) |
| workstation, non-concurrent | 27.1 (pause 12.3 s) |
| DATAS off | 17.0-17.4 |
| gen0size 256 MB | 18.6-19.3 |
| gen0size 256 MB, DATAS off | 17.0-17.4 |
| gen0size 64 MB, DATAS off | 16.85 |

No GC setting helps. The GC's 22-28 s of CPU follows the volume allocated (26.7 GB), so the remedy is to allocate less.

## 7. f501

f501 compiles in **58.9 s** on the AOT CLI. The figure of about 110 s seen before came from the tests' host or the gate. In more detail:
- 265 s of CPU and 53.7 GB allocated, with 141 s of CPU on the GC threads;
- 53,944 jobs (17,136 variants), of which 23,533 are dead, costing 18.8 s of CPU.

**The stage that makes it slow is late generation:** 11.2 s (10.8 s under trace), all of it serial on the main thread. Its CPU breaks down as follows:
- LowBuilder.Place 23.2%;
- LowBuilder.End 16.3% (through EndBlock into Place);
- LowBuilder.Add 13.3%;
- LowCompare.Same 9.6%;
- LowTrial.Equals 7.5%;
- RequestMemberRecords 4.2%.

The cost grows with the square of the function size: Place searches `Body.Blocks` with `List.Contains`, and the generated dispatch and record functions in f501 are large.

The other stages of f501:
- low passes: 9.7-10.2 s, of which 6.6 s is on the main thread;
- scan: 8.5-10.1 s, with 22,696 contention events and 5.4 s blocked;
- solve: 5.9 s serial. ProgramSolution.Evaluate takes 22% and TokenCone 10%; this is where the site tokens take 3.9 s;
- lowering: 3.2-3.8 s;
- back end: 3.1 s;
- groups: 2.1-2.6 s.

## 8. Ranked proposal

The savings below are for f449 (AOT, 16 workers, 16.9 s). They are estimates from the shares above. Where several items touch the same stage, each saving is counted from the state after the earlier items.

| # | What | Saves (f449) | How | Risk | Size | Depends on |
|---|---|---|---|---|---|---|
| 1 | **Late generation: Place in O(1), and LowCompare without dictionaries** (candidate f) | 1.3 s wall, 0.5 GB; f501 about 6-7 s | Place tests membership by the block's index (`b.Id < Count && Blocks[b.Id] == b`) instead of `List.Contains`. LowCompare.Same and LowTrial.Equals pair nodes by their dense Id in arrays instead of `Dictionary<Node,int>`. | low | small | – |
| 2 | **InitStores lock** (f) | 0.4 s wall | 74% of lowering's contention. Compute InitStores.Find / KeepsThis's facts before the jobs (they depend on the frozen solution), or give each worker its own memo. | low | small | – |
| 3 | **Low passes: dominators and uses in arrays, computed once per change** (a, part) | 1.6 s wall, about 1.7 GB | Dominators by Cooper-Harvey-Kennedy over block Ids, cached on the body until its graph changes; LowVerifier and Graph share them. Graph.Uses as a use count per node Id. ResolveForwards resolves only the functions whose callees were forwarded. MayThrow and SpillTryExits on workers. | medium | medium | – |
| 4 | **Groups: memoised wild unions, parallel per method** (f) | 1.8 s wall | WildUnionCore makes the same unions repeatedly. Intern the `int[]` sets (SetPool already exists) and memoise unions by pair. BodyFlow per method on the pool, with a deterministic join. | medium | medium | – |
| 5 | **Plan: dense side tables, fewer walks** (a, part) | 0.7 s wall, about 8 s CPU, 2 GB | The plan is 76% of a job. It does about 89 walks per job, and Insert, KindOf, Liveness and LiveSets make 40% of lowering's node hashes. Use arrays indexed by Node.Id / Block.Id instead of `Dictionary<Node,…>` / `HashSet<Node>`, and merge the plan's single-purpose walks (Kinds, Variants, InsertTakes, ArmCounts, DeadVars, InsertReloads, Result, Strip) into fewer passes. | medium | medium | – |
| 6 | **Back end: one verification, parallel validation** (f) | 0.5 s wall, 1 GB | LowVerifier.CheckOrThrow (23%) recomputes dominators; it can share #3's. Run Validator.Check, now serial on main, per function on the pool. Locals.Analyze and AllocateLocals can use bit sets per block in place of `List<int>` / `HashSet<int>`. | low | small | 3 |
| 7 | **Scan: engine bookkeeping and re-evaluation** (e, f) | 1.2 s wall, 3 GB | Op[] and Read[] (3.1 GB) can be pooled per evaluation. Register and Replay take 45% of the main thread. "x all" causes 91% of SlotUseNode's 13,277 processings; replace it with precise dependents. Reduce the lock in MethodSource.Slot and GeneratorNeeds. | medium | large | – |
| 8 | **Decide variants and inlining before the jobs** (c, d) | 0.8 s wall, 8 s CPU, 2.2 GB | 10,487 of 27,147 jobs are dead, 5,070 of them owned variants no function references. Choose the variants a site uses, and which callees are inlined at every site (including the 37% of methods with at most 16 bytes of IL), from plan facts before pre-create. Then only the chosen ones become jobs. Also stop the ~3,500 functions optimised and then dropped (dead marking again after forwarders and merge). | medium-high | large | 5 |
| 9 | **Allocation (arenas)** (g) | 0.4 s wall beyond 1-8 | Once 1-8 have removed about 10 GB, pool per worker the remaining per-function scratch: NullChecks.Facts, CountPairs, BodyKey. Larger GC settings do not help (section 6). | low | small | 1-8 |
| 10 | **Share reference-type generic instantiations** (i) | about 1.5 s wall (34% fewer bodies in lowering, low passes and back end) | NativeAOT's `__Canon` model. This conflicts with the exact-type specialisation the plan relies on, so it is a design change. | high | very large | 5, 8 |
| – | Flat IR (a) | (counted in 3 and 5) | Replacing Node/Block objects with arrays changes every pass. Dense-Id side tables (3, 5) give most of the benefit while keeping the IR. As a whole rewrite, its own gain beyond 3 and 5 cannot be measured from here. | high | very large | – |
| – | Remove BodyCopy (b) | under 0.1 s | 0.52 M nodes of 6.6 M; not worth doing alone. | low | small | – |
| – | Fixed costs (h) | 0 | The AOT CLI starts in 12 ms and does hello in 0.24 s (NativeAOT: 0.64 s). Measure goals with the AOT CLI: the JIT host adds 2.6-3.5 s on f449. | – | – | – |

### Sequence with expected f449 wall time

| Step | Saving s | f449 wall s |
|---|---|---|
| start | | 16.9 |
| 1. late generation | -1.3 | 15.6 |
| 2. InitStores lock | -0.4 | 15.2 |
| 3. low-pass dominators and uses | -1.6 | 13.6 |
| 4. groups | -1.8 | 11.8 |
| 5. plan tables | -0.7 | 11.1 |
| 6. back end | -0.5 | 10.6 |
| 7. scan bookkeeping | -1.2 | 9.4 |
| 8. variants and inlining before jobs | -0.8 | 8.6 |
| 9. pools | -0.4 | 8.2 |
| 10. shared generics | -1.5 | 6.7 |

The savings in each step are derived as follows:

1. The share of late generation's 2.82 s spent in Place, End, Same and LowTrial, about 35%, plus the 0.5 GB of GC work → 1.3 s.
2. Most of the 2.1 s blocked across 16 threads in lowering → 0.4 s of wall.
3. Dominators and Uses are about 20% of low-pass CPU (a saving of about 3.4 s of CPU spread over the workers, about 0.4 s of wall). ResolveForwards, Prune and MayThrow take 0.68 s of the main thread's 2.08 s. Moving MayThrow, SpillTryExits and FrameSlots' work off the main thread saves another 0.5 s → 1.6 s.
4. WildUnionCore and CalleeWrites are 38% of groups. Memoised and then spread over 8 cores, groups falls from 2.55 to about 0.75 s → 1.8 s.
5. The plan is 76% of 21 s of job CPU. Halving it saves about 8 s of CPU, or 0.7 s of wall at the measured 5.9-times parallel speed-up of lowering.
6. Validator.Check on the main thread is about 0.2 s; verifier and locals work is about 25% of 6.7 s of worker CPU → 0.5 s.
7. Register and Replay take 45% of the scan's main thread (1.86 s); about 0.8 s of that goes, plus 0.4 s from fewer evaluations.
8. 38% of the remaining lowering CPU and its GC → 0.8 s.
10. 34% of what remains of lower, low passes and back end (about 4.4 s at that point) → 1.5 s.

## 9. Is 1.57 s reachable?

**Not with the work as it is structured now, and not with the steps above. They lead to about 8 s without shared generics and about 6.5-7 s with them.** The reasons, from the measurements:

- **Total work.** At one worker, f449 needs 37.6 s of mutator CPU plus 22.5 s of GC. NativeAOT's ilc does f449 in 3.8 s of CPU on one thread. To reach 1.57 s at the 8 cores' real throughput (scaling stops at about 6 times here), the whole compile would need to fit in about 9 s of CPU including GC. That is a 6.7-times cut from 60 s.
- **Serial work.** The serial stretches are 6.5 s today, plus 4.1 s of main-thread work inside the parallel stages. Even after steps 1-9 they are about 2.5 s, so by Amdahl's law they alone exceed 1.57 s. The design of scanning, solving and lowering everything once, with groups and late generation as whole-program steps on one thread, sets that floor until those steps are parallel or incremental.
- **Work per method.** We make 9.4 nodes per IL instruction in lowering and walk each body about 89 times per job. NativeAOT makes one pass through RyuJIT per method.
- **Method count.** We have 19,785 functions against 6,816 (2.9 times as many), and System.Linq alone has 18 times as many.

Reaching 1.57 s would take all of the following together:
- a flat IR with a fixed number of passes, at about 10 walks per function instead of 89-120;
- shared generics, or another way to cut the bodies to about 7,000;
- deciding variants and inlining before lowering, so no work is dead;
- groups and late generation parallel, or computed incrementally per method.

That is a re-architecture of the middle end and back end, not a sequence of optimisations. A realistic target for the plan above is **8 s at step 9** and **under 7 s with shared generics**. The largest single fix for f501 is step 1 (late generation, about 6-7 s of its 59 s).

**After steps 1, 2, 3 and 6 (ME-S.5; AOT CLI, phases on, median of 3; modules byte-identical):** f449 17.97 → 15.88 s,
f179 1.54 → 1.41 s, f501 49.7 → 39.0 s. Step 1 gave most of it (late generation), step 3 the low passes' share; steps 2
and 6 cut contention and CPU but not wall. Steps 4, 5 and 7-10 were dropped for the re-architecture.
