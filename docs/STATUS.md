# il2wasm: status and handoff (2026-12-07)

Read this first if you are picking the project up with no other context. It says what il2wasm is, what works, what
is open, how to build and check everything, the rules the owner set, and where everything is. The design is
docs/SPEC.md (read-only: change it only with the owner's say-so).

## Where we are (kept current: check here first)

The owner's five steps. Steps 1-4 run without check-ins; at step 5 the lead stops and waits for the owner.

- [x] **1. Code all architectural shifts** (done 2026-12-07)
- [ ] **2. Run tests, fix the bugs step 1 introduced, clean up** (paused for 2.5; open: the ci.yml run on 5fbd4357, f448)
  - [ ] 2a. Fix ci.yml failures on main forward. Done so far: f241 (ForeachList), B11d canon boxes (f177/f178/f193),
        import codec v4 (510/511), CacheChecks (501-504), replaced slot sets (770-787), c205 (refused preinit resumes the
        engine), f120 (Delegate base fields), f125 (late imports rooted with box resumes), c660 (universal templates
        constructed + UniversalConeHook), c712 (ShareConstants: a callee's reordered columns left callers' call maps stale),
        f174 (lowered constructions root the engine), c208 (B9 rule 2 skips struct fields); from bad87e89's run:
        f138/f900 (generated-code helpers resume the engine), f178 (canonical templates' reflected members), f596/t649
        (no SCCP fold of casts to canonical types), f598 (canonical slots' implementations), f200 (a derived template laid
        out as its exact twin), f467 (attribute fields), f670 (native heap exports CoreIndirect), c909 (expectations: now
        .NET's answers), t688 (late-requesters is a rounds check), f449 (a record's invoke thunk has unknown arguments: IL2WASM_NO_THUNK_ARGS).
        The cache job: parallel lowering plans one method at a time in queue order and makes new static, flag and thread-local blocks serially; FrozenMayAlias handles a frame variable's key; the import cache keeps each read once and records the view's mode (store hits need the same mode; lowering's in-memory reuse of the engine's imports ignores it). f120, f121, f129, f130, f158, f183, f200, c553, c702 pass every cache mode locally. From a0809363's run: f555 (an address-taken variable's read joins what was stored into it: IL2WASM_NO_ADDRESSED_VAR_STORES), 761 (counts every lowering's misses: the engine resumes from them), t483 (no box from an id of a universal value template: IL2WASM_NO_BOXID_UNIVERSAL_SKIP), f200 (expected text is .NET's browser target's), f218/f448 (string.ToUpper through the binder: f449's fix). From 61210474's run (the parallel mode, 35 programs): a wave method's body is taken at its planning turn (the inliner copies held bodies as the serial loop sees them; prototypes are made in turn order), a method lowered again serially lowers a copy of the reach's body (Ir/BodyCopy.cs), its facts and its inlined callees' are merged at its turn, a plan that falls back ends the wave, the universal arena's request is a note, and the thread escape analysis is made at the solve's freeze (made on first use it missed the bodies lowered before: IL2WASM_NO_ESCAPE_AT_FREEZE). f16, f417, f489, f501, t282, t416, t613, t672 pass off/parallel locally. From 536424ac's run (13 programs, parallel): the field plans' first request is serial in a wave (t494: the earlier methods had not noted their boxes), a throw site's note is serial (f547: numbered in lowering order), and a site-token query (TokScope swaps the solution's store, which every thread reads) is serial in a wave, its field and element answers memoized (t644). All 13 match serial locally. Open: the next ci.yml run.
  - [x] 2b. Write the "cases, for testing" blocks as tests: f920-f924, c927-c929 (shift 4's md value arrays and
        universal shapes, the made-instance guard, B11d, E4c, B9, the invoker gate, D5), each matching .NET locally;
        they found two bugs, fixed (a made value array of a struct named by a string; Array.Empty<T> in universal code).
        Item 15 checked (f794 has no Flush losses). F1/F2's checks (cache, parallel) and OnThrow's t-tests run in ci.yml.
  - [x] 2c. selfhost.yml and bench.yml against the GitHub baseline (items 15, 16). bench.yml on a63fad29: time geomean
        1.02x NativeAOT, the baseline's. Item 15: f794 reports no losses. selfhost.yml is pass/fail against NativeAOT-LLVM
        (the owner, 2026-12-07: faster or it fails, how much slower is never measured): it times NativeAOT-LLVM's build of
        il2wasm (73 s on 61210474) and stops the self-compile there, and selfhost-naot.mjs stops the self-hosted compiler at
        NativeAOT-LLVM's time per sample. On 61210474 the self-compile is stopped at 73 s: compile time is a step 3 item. Item 16 (size) is a step 3 item.
  - [x] 2d. Land the held branches: E4b's tests (on main already), the restart fix (31e16efb) and E5 step B (merged
        3da75aa9: the round loop and IL2WASM_NO_DATAFLOW are gone, the dataflow engine is the only reach; byte-identical)
  - [ ] 2e. Cleanup: debug code, stale docs, dead switches. Done so far: the monotone worklist (IL2WASM_IL_WORKLIST) and
        its hooks (3f52f004)
- [ ] **2.5. Compile speed** <- NOW (owner, 2026-12-07: CI took ~107 min, the cache job compiles 835 programs 5 times and 17
      expression/dynamic programs take 1-3 min each). Done when f449 compiles in under 20 s and a ci.yml run takes about 20 min.
      Correctness is not chased meanwhile: each change keeps a few programs byte-identical locally, no full CI.
- [ ] **3. Code the remaining items to meet the spec**
- [ ] **4. Run tests, fix the bugs step 3 introduced, clean up**
- [ ] **5. Discuss QC with the owner, then work on it together** (stop and wait)

**Now (2026-12-07): no fleet, the lead works directly.** The owner's order is: write the shifts (code only, no
tests), test and fix, write the final spec steps, test and fix, then final QC, which the owner and the lead do
together (docs/ROSTER.md section 1). The 8-session fleet is retired, and docs/AGENTS.md's rules section still applies.
GitHub runs the suites, the self-host and the benches. Locally, run only small repros, one heavy job at a time, under
tools/watch-run.mjs.

**Step 1 (writing the shifts) is done (2026-12-07).** Everything written is on main: E5 step A (dataflow is the default;
step B, merged 3da75aa9, deleted the rounds), F1 (the import cache, off by default), F2 (parallel lowering waves, off unless
IL2WASM_PARALLEL asks for more than one worker), shift 4's generic methods over T from universal code and made md value
arrays, B9 (shift 5's address stores), E4c (preinit accepts typeof constants), and the made-instance gap (item 13,
IL2WASM_NO_NESTED_CANON). Every new transformation has its IL2WASM_NO_* switch.

**Step 2 (test and fix) is in progress** (the checklist above is current), in this order:
1. ci.yml on main: the default suites and the IL tests (the tests that came with F1's merge, CacheChecks, ImportCacheChecks,
   CacheMode, ParallelChecks, have never run). Every failure is fixed forward; a fix that changes a module says which switch
   bisects it.
2. The "cases, for testing" blocks below, each written as tests where a suite can hold them: the reflection invoker gate,
   E4c's, B9's, F2's (every suite byte-identical with IL2WASM_PARALLEL=1/2/8), F1's (off, cold, warm, verify byte-identical),
   md value arrays and c909's shapes, item 13's guard case, B11d's, E6's, OnThrow precision's.
3. selfhost.yml and bench.yml against the GitHub baseline (speed ratios, sizes; items 15 and 16 below: the f794 loss under
   dataflow, E5's size regression).
4. The held branches: done (E4b's tests, the restart fix 31e16efb, E5 step B 3da75aa9).

- Known open: the self-hosted hello runs past 20 minutes (the self-compile exits 0 in 1,917 s at a peak of 12.8 GB).
  Inline.PreinitedType's [ThreadStatic] Func (Lower/Phases.cs) holds the last compile's compiler until the next one sets it
  (rounds are gone; a restart's compiler only). f501's peak is unmeasured since b10. E6's merge commit 84f9a36a has the wrong subject (the STATUS
  row is right).
- The stale branches were archived as `archive/*` tags (50 of them), and the merged branches were deleted. The board
  (branch coord) is kept as a record.

**Next phase (2026-12-05): read docs/PLAN.md.** It holds the owner's direction (fix root causes through six architectural
shifts, fanned out wide), how the work runs now, and every branch the 2026-12-05 fleet left. "Landed on main" below lists
what the integrator has merged since.

## What it is

il2wasm compiles a .NET project (what `dotnet build` produces, NuGet packages included) to one core WebAssembly
module, with no garbage collector and no .NET runtime. Memory is reference counting decided at compile time: the
compiler inserts the retains and releases (docs/MEMORY-IR.md), and cycles are freed by cycle groups found statically.
Finalizers run inline at the last release (SPEC 4.4). Threads use shared memory and wasm atomics. The core library
is dotnet/runtime's own sources at v11.0.0, built with il2wasm's runtime boundary (`src/Il2Wasm/Upstream`).

The goals in SPEC 1: anything compiles; no GC of any kind; plugins; faster, smaller and leaner than NativeAOT-LLVM's
WebAssembly build, with no frame spikes; the compiler self-hosts.

## State on main

Figures are from the last measured runs (2026-12-04 and the finish-frontend-4 merge, d993e472).

| Check | Result |
|---|---|
| Integrator's container run (Linux, 4 cores; 2026-12-06, batch b3 on work/integrate-b3) | default 987 passed, 2 failed, shipped and checked alike: f448 and f451 compile in more than the 3 GB shard cap; cycles 209/209 both modes; threads 409/409 both modes. Programs that compile in more than the 3 GB shard cap (f448, f449, f451, f501: Microsoft.CSharp and expression trees, 3.6-6.5 GB) are run alone at the documented 8 GB and pass in both modes. f670 passes with Emscripten 3.1.56 installed. |
| IL tests, default and checked (`Il2Wasm.IL.Tests`, all) | 650 passed, 2 failed at 89bf75f2; both fixed since (f218 needed the oracle's Microsoft.CSharp; the f199 leak was fixed in finish-frontend-4). CI runs both modes on every push to main. |
| IL tests `cycles` | 88 passed, 0 failed |
| IL tests `threads` | 132 passed, 1 failed. The failure was t023_concurrent, a false report from the heap check, fixed in finish-frontend-3. |
| IL tests `plugins` | 21 passed, 0 failed |
| NetWasm suite (`tools/netwasm-suite.mjs`, shipped mode) | 445 of 470 stable cases pass. The bar is every case (see "Open"). |
| bench.mjs vs NativeAOT-LLVM wasm (GitHub baseline, bench.yml run 47549098189, 2026-12-05) | time geometric mean 1.02x (slowest: linked_list 1.30x, tree 1.28x; fastest: linq 0.70x, list_sort 0.79x); peak memory 16.0 MB vs 71.3 MB; size 500.5 KB vs 1328.4 KB plus 170 KB of JavaScript |
| frames.mjs (same run) | mean frame 0.84x NativeAOT's (geometric mean), medians 1.21x; worst frames 0.16x to 0.83x of NativeAOT's (no spikes) |
| frames-threads.mjs (same run) | threads scale 1.8x on 2 threads; pchurn/ptree at 4 and 8 threads spike (19 to 60 ms worst) on the 4-core runner, where arithmetic alone scales 2.85x/3.38x; the tree's replace part is 10x NativeAOT's |
| Self-hosting | il2wasm compiles itself to a 13 MB module, and the self-hosted build's output matches the .NET build's byte for byte (docs/SELFHOST-IL.md) |
| Determinism | the same module bytes on every run and machine (tools/determinism.sh; SPEC 7). CI's `determinism` job compiles hello, hello42, bench and five test programs on Linux and Windows and requires the same framework and module bytes: identical since work/linux-ci (CoreLib had differed through Windows' CRLF checkouts). |
| A page's main thread | a module with one thread (`--no-threads`) on a host whose main thread must not block is driven by the host's event loop, as .NET's single-threaded browser build (host/README.md, "A page's main thread"): f224-f226 (`// no-block`), the page variant of host-imports-check and tools/page-check.mjs (Chromium) pass, shipped and checked |

## Landed on main (integrator)

| Date | What | Verified |
|---|---|---|
| 2026-12-06 | batch b6 (work/integrate-b6), code-only rules: shift 5 step 2 (work/shift-5 0b9db95f: B7a, B7b's type switches, IdSwitch.cs; the NativeAOT-LLVM compile fix, Compile's attempt as CompileOnce; exact elements, c863-c869; B12 closed without code); the self-host hang's fix, fast lane (work/recheck-gate 06aa2e55: a top whose drop check failed is walked again only after its number changes; c802; open item 10). | Build clean. The pieces' own tests, shipped: cycles 408/408 (c584, c585, c588, c801, c802, c863-c869 among them); idswitch 11/11; t684. impl-bisect's run: c802, c584, c585, c588 and c801 pass, shipped and checked. main's selfhost.yml couldn't confirm the hang fix: its self-compile runs out of memory first (open item 12). |
| 2026-12-06 | batch b7 (work/integrate-b7), code-only rules: C6's fixes (work/shift-2-c6-fixes bac77230: an owned parameter is a parameter to the path alias test, and an Any container may be the statics; f579, f564, and f628, which b5's ci also failed); D2 steps 1 and 3 (work/shift-4-arrays 1b59a35c, with work/shift-4's dictionaries and data-flow reach: rank-generic md templates, IL2WASM_NO_RANK_GENERIC=1; Array.FastCopy T[*] and T[], by-ref array names, Type.GetType of md names no longer folded, md arrays as vector elements; no new LINQ); D3 closes as a test (work/shift-4-dispatch d5479158: f694). | Build clean. The pieces' own tests: f564, f579, f628, borrows 62, groups 25, solver 44, f55x-f58x 91, shipped and checked; f65x 18, f67x 14, f68x 16, f69x 10, t650 5, cycles c910-c913 12 (also under IL2WASM_NO_RANK_GENERIC=1), shipped; f694 shipped and checked. f501 alone: 7,986 MB peak (up from 5.7-7.1 GB), 471 s. |
| 2026-12-06 | work/no-linq-analysis (ced68b2f, impl-bisect, lead 215544): C6's LINQ sites as loops; LinqChecks (the tests' "linq" group) holds the calls into Enumerable in src/Il2Wasm/IL at 1,898; Engine.NodesOf as a loop (b7's one added call). | Build clean. Shipped: dataflow 10, linq 1, groups 25, split 36, borrows 62, f564, f579, f628, f65x-f69x, cycles 420/420. The self-compile still runs out of memory (open item 12). |
| 2026-12-06 | batch b8 (work/integrate-b8), code-only rules: work/shift-5 31725ede (B5a StaticLoads' pre list from the instruction's slot; B6 PreinitManager via ImplementationOn; B8 delegate targets and lists, IL2WASM_DELEGATE_PSEUDO=0, IL2WASM_NO_DELEGATE_VIRT, IL2WASM_NO_DELEGATE_LIST_FACTS, c840-c844; B9a exact element reads, IL2WASM_NO_EXACT_READS, c880-c884; sv, ViewOfExactElements keeps a Slot key; B11a InternalBox reads through the ref, t689); D4 (work/shift-4-pointers f55ba335: Type.MakePointerType, the program's pointer type or a made one, IL2WASM_NO_MADE_POINTERS=1, f695). | Build clean, linq 1/1. Shipped: cycles 450/450, groups 25, dataflow 10, f12x 22, f17x 20, f18x 22, types 35, f65x 18, f67x 14, f68x 16, f69x 14, t689 4; f695 shipped and checked. f501 is measured on b9. |
| 2026-12-06 | batch b9 (work/integrate-b9), code-only rules: D1 (work/shift-4-univ b9fd669a, impl-4-univ, lead 233725): universal canonical code, with the gate (UniversalRefusal: a body over arrays of a universal element throws PlatformNotSupportedException at entry until D2 step 2), the audit's conservative lines (PureCalls' GenericsTest no longer folds IsNullable over a universal T), the dispatch adapters (one universal case per template; three null folds ask Kinds.BoxMayBeNull, f665). | Build clean, linq 1/1. Shipped: cycles c905-c909, c910-c913, c920-c924 57/57; f660, f661, f662, f663, f664, f665, t660, t661, t662; D2's f65x 18, f67x 14, f68x 16, f69x 14; f695. |
| 2026-12-07 | batch b10 (work/integrate-b10), code-only rules, phase E alone (lead 230823): E1 (work/shift-6-merged f5c10f9e, impl-6-core: shift 6's engine core, values and idioms; thirteen IL2WASM_NO_* switches; hello42 88,646 B against 215,164 B; default output changes by design, so the tests check behaviour); E2 (work/shift-6-values-e2 be0ccd1c, impl-6-values: DispatchFacts' receiver rise, Sccp.Bin's absorbing operands and mask fold, f779); E3 (work/shift-6-needs-e3 97a48b7a, impl-6-needs: needs; default output unchanged, f794's violations under IL2WASM_DATAFLOW=1 are a follow-up); E4 (work/shift-6-reflect-e4 b4a29fd6, impl-6-reflect: reflect). Conflicts with D1 resolved by the integrator: BoxFolds.BoxNeverNull (D1's line, equivalent), IlCompiler's hook declarations (both), Sccp's Box case (Kinds.BoxMayBeNull plus E1's exact box). | Build clean, linq 1/1. Shipped, with and without IL2WASM_DATAFLOW=1: dataflow 104, dataflow-values 69, dataflow-idioms 67, needs 7, reflect 26. Shipped by name: f750, f760, f761, f770, f772, f774, f776-f779, f794-f797, f579, f564, f694, f129, f586, f587, f660, f663, f665; f12x 22, f17x 20, f65x 18. f501 alone: 7,307 MB on b9, 7,801 MB on b10 (limit 8 GB). |
| 2026-12-07 | batch b11 (work/integrate-b11), landed on a build alone (roster 003556: code first, no tests): SetValue links (work/shift-5-setvalue-links c7de8c18, impl-5-retain: the run-time linked assign and the groups site for [RawStores("modeled")] calls; c925, c926); hidden effects (work/hidden-effects 1f59cd55, impl-3-sync: a throw's lowering calls are call edges in the summaries when FirstChance, IL2WASM_NO_THROW_EDGES=1; t804-t809); D2 step 2 (work/shift-4-arrays-values 5788d6df, impl-5-retain: made vectors of value types over __UniversalCanon[], IL2WASM_NO_UNIVERSAL_ARRAYS); the round memory (work/round-memory 7a7a12f4, impl-bisect: the CountWithoutLoop static removed, so an abandoned round's state is no longer kept). | Build clean (compiler, tests, CoreLib). No tests run, by the owner's rule; main's GitHub runs are collected for testing (roster step 3). |
| 2026-12-07 | E4's follow-up (work/shift-6-reflect-e4 84f18f05, impl-6-reflect, lead 003729): f794's violations under IL2WASM_DATAFLOW=1 (ed5d80ea) and the ByRef fold test (84f18f05), on a build. | Build clean. |
| 2026-12-07 | the allocation guard, fast lane (work/shift-4-alloc-guard f8f0bbee, impl-4-univ, lead 003125): DynTypes.Allocate no longer writes past a block, no switch. | Build clean (compiler, CoreLib). |
| 2026-12-07 | B11d (work/shift-5-boxfromid d6a3a6c5, impl-5-tags, design-lead-5 004435): a box from a type id of a value type the program never boxes gets its dispatch cases; CheckEncodable keeps a round's two reasons apart. Its cases are in open items, for testing. | Build clean (compiler, CoreLib). |
| 2026-12-07 | D1 part C (work/shift-4-univ f6009067, impl-4-univ, lead 004842): universal templates that universal code names (new X<T>(), X<T>'s statics, EqualityComparer<T>.Default, Comparer<T>.Default). | Build clean (compiler, CoreLib). |
| 2026-12-07 | B11b (work/shift-5-leaftop a9085af6, impl-5-tags, design-lead-5 005208), with B11d's follow-up (with no round after this one, a type declaring virtual methods is the gap error). | Build clean (compiler, CoreLib). |
| 2026-12-07 | E4b (work/shift-6-rtprealloc f4ccb07d, impl-6-rtprealloc, lead 005553: preallocated RuntimeType objects, a binary-searched (id, address) list; its tests commit f5f8854c waits for testing) and D5 (work/shift-4-share-meet a7fa72dd, impl-4-share: share's meeting commit, instance families reach ShareConstants and dispatch stubs merge identical implementations; open item 14). | Build clean (compiler, CoreLib). |
| 2026-12-07 | E6 (work/shift-6-gvm bf390bf7, impl-bisect, lead 010024): size-optimized LINQ as .NET's browser target (System.Linq.Enumerable.IsSizeOptimized=true) and [FeatureSwitchDefinition] getters folded from the feature switches, IL2WASM_NO_FEATURE_SWITCH_DEFS=1; its cases are in open items, for testing. | Build clean (compiler, CoreLib). |
| 2026-12-07 | OnThrow precision (work/onthrow-precise f5f3f3f6, impl-bisect, design-lead-3 011045): a [DeclaredEffects] host import takes its declared effects, IL2WASM_NO_DECLARED_IMPORTS=1 for Wild as before; Engine.StackDepth and Rt.TraceText declared. | Build clean (compiler, CoreLib). |
| 2026-12-06 | batch b5 (work/integrate-b5), the first under the code-only rules (ROSTER 1, owner 20:15: a build and the pieces' own tests; main's GitHub runs are the verification): C6, shift 2's merge to main (work/shift-2-main d821520b: hubs and address sites, wire with core and C1 part 2, C4); B13 (work/shift-5-immortal e8f0410d: lowering's own counts of immortal-only values pass the plan's mark; a marked class can have no subclass). | Build clean. The pieces' own tests, shipped: f550-f581 and f564 pass except f579 (known, open item 11); t564, t570, t686, t686n, t686s, t687 pass; cycles 383/383 (c591-c598, c801 among them); groups 25/25 (LocalGroupChecks). |
| 2026-12-06 | batch b4 (work/integrate-b4): shift 5 step 1 (work/shift-5 4e90aa54: split, holder, reflect, delegates, roots; B4, c707; B7-cwt/C2, c835-c838; B12's tests c870, c871; B10, RootKind.Next, c860-c862, t681), on main 39a9f7c7. B7a/B7b, B8, B5a, B9, B11, B12's code, B13 and functargets are step 2. | Shift 5's own runs (design-lead-5 173330; ROSTER 5.4, trusted): default 1044 passed, 2 failed in both modes (f449 and f451, the heavy pair under the 3 GB shard cap) on 53d5b833, B10's branch 1036/2 in both modes; cycles 362/362 and threads 412/412 in both modes on 4e90aa54. After the merge with main, what main's commits can change: threads 421/421 in both modes (design-lead-5, backlog 173451-173502); t687, t688, t800 checked 3 times each: pass. selfhost.yml not a gate for b4 (lead 181733): main's own self-hosted compiler has hung on hello since b2 (open item 10). bench-ab against main 39a9f7c7, 3 interleaved runs of 5 rounds: every benchmark's median at or below main's except linq 1.012x, within the rounds' spread (geomean of medians 0.968x, of bests 0.983x). frames-ab, 2 interleaved runs: medians within the spread, no new spike; tree's p99.9 2.1-2.4 ms against 2.6 ms. Size: bench -1,751 B, frames -1,761 B. f501 shipped alone at 8 GB, one run each, back to back: main 7.1 GB, b4 5.7 GB; its peak varies between about 5.7 and 7.1 GB from run to run of the same tree (backlog 172350). |
| 2026-12-06 | work/gc-tests-stable 89c73e99, with t800's landing: f155 and t292 print only what .NET guarantees about GC.GetGeneration (each generation between 0 and GC.MaxGeneration); .NET's own side varied from run to run (lead 162651, design-lead-5's review). | f155 and t292, 3 runs each, both modes: pass. |
| 2026-12-06 | work/t800-lowering-roots 5d6e14d0, fast lane (work/integrate-t800): the thread escape analysis sees lowering's own calls (Type.FromId's late imports and their requesters, Activation's get_TypeId, P/Invoke's string converters), so a type's count is not a plain increment lost between threads; t800's intermittent out-of-bounds trap in the checked build (impl-5-b7's find, design-lead-3's review); t687, t688. | Default 987 passed, 2 failed, shipped and checked (f448 and f451, OutOfMemory under the 3 GB shard cap, as on main); threads 418/418 and cycles 209/209, both modes (impl-3-sync, VERIFY 155210 and 155212); t800 checked alone 10 times under the suites' load: all pass. The heavy group alone at 8 GB, shipped: f448, f449, f451, f501 pass (peaks 5.0, 3.7, 5.4, 7.1 GB; f501's peak varies from 6.5 to 7.1 GB between runs of the same tree); checked: impl-2-core's run (VERIFY 155217) was still going at the landing (lead 172216); b3's checked runs of the four passed. bench and frames modules byte-identical to main's. The audit's follow-up 2 (effects that lowering's calls hide from the caller) is a backlog correctness item for impl-3-sync. |
| 2026-12-06 | batch b3 (work/integrate-b3): shift 3, threads (work/shift-3 e57b58e9: all five pieces and follow-ups, clone-token prediction, Borrows' token proof; t600-t653, t670-t672; t622 counts only the objects that are the same on every run, lead's DECISION coord/integration 085633); TypeSets per-local keys on by default (work/local-keys, IL2WASM_LOCAL_KEYS=0 turns them off; c800, t690, t691 from work/local-keys-t691); an address given to a delegate's Invoke escapes (work/ref-escape-external, c903, c904); string.Intern and IsInterned as .NET's pool (work/intern-final, f802, t802); GetType's names of generic instances (work/gettype-generic, f822-f824); an ANSI ByValArray of chars marshaled as .NET does on Unix (work/marshal-ansi-chars, f144 passes, f825); tools/bench-naot-wasm/peak.cjs (work/peak-cjs). | Container runs, 4 shards each, both modes: default 987 passed, 2 failed (f448 and f451, OutOfMemory under a 3 GB shard cap; both are over it on main too: f448 4.8 GB on main, 5.1 GB here); cycles 209/209; threads 409/409. The heavy group alone at the documented 8 GB, both modes: f448, f449, f451, f501 pass (peaks 5.3, 4.3, 4.7, 6.5 GB). f501 compiles in more memory than on main: 6.5 GB shipped and 6.5-7.1 GB checked (two runs), against 5.8 and 5.9 GB on main 533194cf. bench-ab against main 533194cf, 2 interleaved runs of 5 rounds: every benchmark's median of 10 at or below main's (geomean of medians 0.974x, of bests 0.967x; linked_list median 0.959x). frames-ab interleaved, 2 runs: medians and p99.9 within the rounds' spread, no new spike. Size: bench +84 B, frames +227 B. |
| 2026-12-06 | batch b2 (work/integrate-b2): PLAN 3.2's correctness batch (work/integrate-next: dynamic-reflection, frames-firstchance, groups-arrays, nw-extract, linux-ci, docs-polish, proof4, proof5, and nw-libraries' attribute-argument members f744 and merge-oracle fix); shift 2's runtime fixes with their speed fix 5a638433 (work/shift-2-runtime: c584, c585, c588); the __Canon empty-cone fix (work/canon-cone, f596-f598); hook E's per-D union (9d4cfde3); [MethodImpl(Synchronized)] in lock's shape (f800, f801, t800, t801, t803); the heap report's trap after an unhandled exception and .NET's exit code 134 (f820, f821); the four nw tests f720, f742, f760, f761; ddc0f23 (the heap report sizes its mark bitmap after the workers park: the LifoBlockerNode exit-check flake, open item 6). Shift 3 was taken out of b2 (lead 080405): with integrate-next its t622 keeps 6 or 7 objects, varying by run, where shift 3 alone keeps 8 and integrate-next alone 0; design-lead-3 owns it. | Container runs, 4 shards each, both modes: default 976 passed, 3 failed (f144, fails on main; f449 and f451, new with dynamic-reflection, compile in 3.3-4.4 GB and pass alone at the documented 8 GB cap in both modes, OutOfMemory under a 3 GB shard cap); cycles 200/200 (impl-5-suites); threads 230/230 shipped and, with ddc0f23, checked (without it t035, t536, t537 hit the exit-check flake once each); default on 8957839c by impl-5-suites (0/2 shipped 610/0) and impl-5-oom (1/2: 370/1 both modes, f144), and default 0/2 checked on the landed tip here (608/1: f501, new with dynamic-reflection, OutOfMemory under the 3 GB shard cap; alone at 8 GB it passes, peak 5.9 GB RSS). bench-ab against main e76becf9, 5 interleaved runs of 5 rounds: every benchmark's median of 25 at or below main's (geomean of bests 0.974x; linked_list median 0.987x). frames-ab interleaved, 2 full and 3 churn/collections runs: medians and p99.9 within the rounds' spread, no new spike. Size: bench +2,166 B, frames +1,756 B (SyncTextWriter's Monitor, the runtime fixes). |
| 2026-12-06 | work/json-quote 50faa665 (B1): the compiler writes JSON string literals with JsonQuote (JsonEncodedText) instead of the reflection-based JsonSerializer; WebBindingJs.Lit was the last caller, and it made the serializer's reflection reachable in the self-compile (r0 lowering 4,220 s, 678,079 late imports, 13.4 GB: the out-of-memory on every main self-compile since 979b0a6). With ba1d723e (tools/selfhost-il.mjs: a .NET install on another drive than the repository is copied next to the output). | VERIFY shards on 50faa665: default 0/2 588/0 and 1/2 343/1 (f144), threads 0/2 101/0 and 1/2 114/0 checked, 113/1 shipped (t292, fails on main), both modes; web-binding output byte-identical to main; GitHub selfhost.yml run 47625910770: self-compile 1,230 s, 22,049,727 B, hello and mix built by the self-hosted compiler byte-identical to the .NET build; impl-5-oom's container self-compile (with local keys): peak 6,621 MB, 23 min |
| 2026-12-06 | work/integrate i5: the LINQ-in-a-loop fix (a call on a span local's address writes it only when it can; f586, f918), CoreCLR's Unix ANSI marshalling and field marshalling errors (f722-f724), hook E (work/shift-2-acyclic: owned depth and back fields, c900-c902; delegate pseudo-types still off), the renames c581-c583 to c900-c902 and f587 to f918, docs/GETTING-STARTED.md, CI for the web stack (web.yml, tools/web-checks.mjs), the README rewritten for users (links GETTING-STARTED; the self-hosted compiler 22-25x slower than NativeAOT-LLVM's wasm build of it, 3-4x the memory). | the run in "State on main"; tools/web-checks.mjs all passed; bench-ab against main bfd497f (5 rounds, best): geometric mean about 0.97x, no benchmark slower beyond round noise (list_sort 41.55 vs 41.13 ms); frames-ab interleaved main/i5 twice: medians and p99.9 equal or lower (tree p99.9 2.24/2.26 vs 2.40/2.48 ms), no new spike; bench module -708 B, frames -10 B |
| 2026-12-06 | work/integrate: brotli (Brotli over libbrotli as a side module; needs Emscripten at framework build, else Brotli stays PlatformNotSupported), heapcheck-flake, finalizer-identity (SPEC 4.4: finalizer thread 1, main 2), port-a/b/c/d (231 of 233 old conformance programs), nw-gcroots, ci.yml (no CI on work/** pushes), the host writing output whole; and work/uaf-spans (spans and refs into a collection's storage keep the old storage; replaceable chains reloaded by callers; the keeper ring per thread), which replaces a7092221's returned-address keepers (those cost dictionary 1.8x and word_count 2x in bench-ab). Test fixes: f660 and t482 printed what .NET does not fix across OSes (thread ids; Math.Cbrt's last bit). | the run in "State on main"; bench-ab and frames-ab against main within main's own round-to-round noise |

## Open

The bar is that every NetWasm case passes, apart from timing the spec allows. Open items, in the owner's order
(correctness before new subsystems):

- **Step 3, compile time (in progress, 2026-12-07).** The self-compile is stopped at NativeAOT-LLVM's build time (110 s on
  the runner) before lowering starts: all of it is the reach, the dataflow fixed point, which alone ran past 15 minutes
  locally. Measured with dotnet-trace (sampled) and IL2WASM_DATAFLOW_TRACE=1 IL2WASM_DATAFLOW_TRACE_EVERY=10 (each batch's
  time, imports so far, nodes marked). Fixed so far, each with its switch and none changing the fixed point (the batch
  trajectory is the same with and without): the import cache's read log joined every implementation's name of a slot on
  each read (now memoized per set size, IL2WASM_NO_IMPLS_MEMO); PureCalls ran the constant propagation of callees whose
  always-run blocks hold a node it never allows (IL2WASM_NO_PURE_ENTRY_CHECK); the engine asked every asker of a set cell
  again at each addition (now a Contains asker wakes only when its member is added, and a saturated answer is not asked
  again: AskHint, IL2WASM_NO_ASK_HINTS); Sccp's tables are sized once; PureCalls refuses at once a callee it refuses for any
  arguments; a virtual call's value asks first an implementation already found Bottom whatever the arguments (each call walked
  about 100 implementations; IL2WASM_NO_BOTTOM_IMPL, the bench build byte-identical with and without). Batch 130 of the
  self-compile: 143 s, then 73 s, then 44 s. Then the order: a batch takes
  the nodes never processed first and the ones to process again only when none are left (EngineOptions.FreshFirst,
  IL2WASM_NO_FRESH_FIRST): the whole reach finishes in 53 s locally (296,000 imports). The fixed point depends on the order
  only where ranges widen and values rise (f549: one more box from a type id, 314 B; the bench byte-identical). And the
  restarts: the self-compile was compiled four times (single-threaded, threaded, then again for AppContext's first-chance
  handlers), each a whole reach; now a compile stops when its reach marks the method that restarts it (Threads.SpawnCore,
  GC.GetGeneration, add_FirstChanceException, Meta.FrameMethod), and Compile compiles again with no early stop if no solve
  then found it (Threads.cs EarlyStop, IL2WASM_NO_EARLY_STOPS; the modules of the tests that restart byte-identical). The
  self-compile now does one whole reach. After it (local, phases at IL2WASM_IL_PHASES=2): lowering's reach of round 1 about
  60 s more, then round 2's type sets 11 s, site tokens 18 s, groups 50 s (was 89 s: the owners' solve joins a callee's Writes
  past the cap whole, IL2WASM_NO_WILD_JOIN; arrays indexed by their definitions in DispatchIndex, IL2WASM_NO_ARRAY_DEFS; the
  cast memo lock-free), then an OutOfMemoryException at the 8 GB heap cap after round 2's signatures. Next: lowering's
  round-1 reach over the engine's imports, the groups, the memory.
  Next: the remaining profile (Sccp in imports, re-imports: imports run about twice the methods marked), then lowering.
  The engine's executor seam (SHIFT-6.md 3.7) is wired (2026-12-07) but OFF by default: IL2WASM_ENGINE_WORKERS=n runs a batch's imports
  on ParallelImportExecutor's threads, their results applied in node-id order. On by default (eeb582dd, 42dd4f25) ci failed
  scattered programs: imports are not thread-safe (f125 a collection changed concurrently, f208 an invalid module, f197/f504/f547
  wrong output). Finding those races is step 3 work. The
  self-compile's engine: 53 s serial, 31.8 s on 4 workers, 28 s on 12, the same 146,148 marked nodes; 13 suite programs
  byte-identical. What stays serial in a batch (registering reads, replaying sink calls, the other nodes) is about 20 s. Lowering's
  reach (Solver.Reach) imports its queue on the same threads and takes each in its turn (IL2WASM_NO_REACH_WORKERS=1: one at a
  time): the self-compile's r1 reach 114 s -> 62 s; then type sets 11 s, site tokens 18 s, groups 51 s -> 29 s (ReinterpretAliases
  by per-container bit masks over the list, IL2WASM_NO_REINTERPRET_INDEX=1: the loop), and OutOfMemory at 8 GB after the r2 signatures.
  For step 3 (found 2026-12-07, not acted on): the self-compile runs the engine four times. The early stops fire at
  SpawnCore (4.7 s), SpawnCore again (7.9 s), FrameMethod (9.0 s), then add_FirstChanceException at 31.1 s, after a run had
  done 242,000 of 293,000 imports: about 25 s thrown away. Reaching the feature methods sooner, or keeping the imports a
  feature does not change across the restart, is the next lever. After it: OwnerFacts/BodyFlow in groups (29 s), site tokens,
  type sets, and the memory peak.
- **Step 3, also done:** MethodBase.GetMethodFromHandle and FieldInfo.GetFieldFromHandle check the declaring type as CoreCLR
  does (an unrelated type, a generic field without its type, a derived type for a field: ArgumentException; a method of
  another instance of its generic type is bound to it), and methods with pointer parameters are listed in the records
  (IL2WASM_NO_POINTER_MEMBERS=1: not). Test f926 (NetWasm's rtti.member-handles scenarios, written anew).
- **Step 3, done:** RuntimeMethodHandle.GetFunctionPointer and GetNativeCode give the method's own function (its table slot, as
  ldftn does): rt.method_pointer maps a record entry to it (Lower/MethodPointers.cs), and the reach needs a reflected body once
  either is marked, as with the invoker. A made generic instance's, a shared generic, abstract or delegate method still throws
  NotSupportedException. Test f925; IL2WASM_NO_METHOD_POINTERS=1 restores the throw.

1. **NetWasm failures (25 of 470).**
   - Three fail only because finalizers run inline (SPEC 4.4): DelegateInvocationGc, RuntimeCloneRootsGc and
     YoungCollectionGc. These are allowed, not bugs.
   - 17 cases now have a second .NET answer from the linux-x64 oracle (the netwasm-oracle workflow). Rerun them
     against the merged oracle: some may pass now.
   - Compile timeouts on the ComponentModel, Runtime and Text.Json library cases.
   - ImageSharp's WebP output: check it against 64-bit .NET.
   - Cases that need native libraries.
   - 27 cases the extractor used to leave out (work/nw-extract: the RuntimeJit corpus, the complexity-growth programs
     and the 10 emitted-IL fixtures) pass on linux-x64 except 4 emitted fixtures: rtti.rank-one-operations,
     rtti.rank-one-zero-bound and rtti.rank-one-nonzero-address (rank-one `T[*]` arrays: CoreCLR makes an SZARRAY of
     a zero-lower-bound one, and Address checks the exact element type), and rtti.member-handles (ldtoken of a method
     or field and Method/FieldBase.GetXFromHandle: "The handle is invalid"). Their win-x86 oracle records are not
     made yet (the netwasm-oracle workflow). Left out still: System.Net.Http.Desktop.Tests (an xUnit project over
     NetWasm's own System.Net.Http sources).

   `node tools/netwasm-triage.mjs <results.json>` sorts the failures of a run (the suite's work directory, or the
   netwasm workflow's artifacts).
2. **Ported old-suite programs that fail.** 231 of tests/Conformance's 233 programs are ported into the IL tests
   (072_http and 145_size_hello are not). Two programs are parked in tests/Il2Wasm.IL.Tests/PendingPrograms (c618, a revival in the cycle fallback; f666, a made
   Dictionary<string, Point>, which needs a two-parameter universal template), which no
   suite runs, each with its cause in a PENDING line: make one pass, then move it to its suite's directory
   (c222 and c560 pass now and are back in CyclePrograms, 2026-12-07).
3. **Leaks still open:** the f69 leak of the self-hosted compiler, and the ParameterInfo leaks in naive mode. Naive
   mode is a measurement mode, not shipped.
4. **Proofs for the owner:** proof 4 (self-hosting as a product) and proof 5 (the Godot game, tests/Godot,
   tests/Godot/*/README.md). Proof 5 on the IL front end (work/proof5, 2026-12-05): the stock Godot 4.7.2 .NET project
   compiled by il2wasm from its project and played in the stock web template in headless Chromium, its engine-call log
   equal to stock Godot .NET's (`node tools/proof5.mjs ci`). Still open for it: the build in the browser, a speed
   comparison with NativeAOT, the error output's stack-trace details, the module's size (24 MB); its README lists them.
   Also open: MSBuild restore in the browser.
5. **Finalizer thread identity (SPEC 4.4)** is implemented (Boundary/FinalizerThread.cs, docs/MEMORY-IR.md 6.9; tests
   f660-f664, t660); ids as .NET 11's (finalizer 1, main 2; SPEC 4.4). Open: thread statics of shared canonical code are not exchanged; with
   threads, a finalizer that waits for a lock held by a thread waiting to run a finalizer waits for ever.
6. **The exit heap check's LifoBlockerNode flake** is rarer since heapcheck-flake (the workers parked before the mark
   pass) but not gone: under load (4 test processes on 4 cores) t035 checked reports a `LowLevelLifoSemaphore+LifoBlockerNode`
   unreachable in about 1 run of 6, on main before the merge as after it (t598 once too). Not yet diagnosed further.
7. **The page's event loop, what is left** (host/README.md, "A page's main thread"):
   - The web checks run in CI's `web.yml` (tools/web-checks.mjs) from its merge on; its first run on a Windows runner is
     the first run of these checks off Linux.
   - Pre-existing on main, Node's loop inside waits (a one-thread build where the main thread may block): a wait nested in a
     wait the loop runs (a continuation that waits, run from the wait of `HandleAsyncEntryPoint`) ends the outer wait with
     `ThreadInterruptedException` (both use the thread's one `WaitSubsystem.ThreadWaitInfo`). The page mode does not nest waits.
8. **The network in a build with one thread whose main thread may block.** HttpClient and ClientWebSocket work on every
   host for a module with threads and for a module with one thread driven by the host's event loop (a page's own
   thread, `host/run.mjs --no-block`): .NET's browser builds over the host's fetch and WebSocket (docs/CORELIB.md 5.1,
   host/README.md "HTTP and WebSockets"; tests f240 to f243, f243 under `--no-block`; `tools/web-net-check.mjs` in a
   headless browser runs threaded modules in the page's workers and one-thread modules on the page's own thread through
   `run-page.mjs` and `pageNet`, against the Node host). A one-thread build run where the main thread may block (plain Node without
   `--no-block`) has no completion path: the pump thread cannot start, so its first request throws
   `PlatformNotSupportedException`. Serving it would mean polling the completions inside EventLoop.Wait32's pump.
9. **Frames of library methods have no method.** Lower/FrameMethods.cs maps the program's frames (and the [StackTraceHidden]
   throwers' throw sites) to their methods, so StackFrame.GetMethod is null for a frame of a library method, and
   Exception.TargetSite and Source are null and `<unknown>` for an exception a library method throws outside such a helper,
   where .NET gives the method and "System.Private.CoreLib". Listing the library's frames costs a record per method on any
   stack; measure before adding them. A frame of a static constructor has no method yet.
10. **The self-hosted compiler's hang on hello since b2 (fixed forward: work/recheck-gate, impl-bisect, landed with b6;
    main's selfhost.yml can't confirm it until item 12 is fixed).** The cause was 76518ef1 in work/shift-2-runtime (merged as 2f9bc7fb; bisect: cbb3ba19
    passes with hello 213.5 s and mix 611.5 s, 2f9bc7fb times out). Its DyingNote queued a failed top at every destruction
    inside the top's tree, and DrainKills walked the compiler's whole live state each time (integrator's profile 194937).
    Now a top whose drop check failed is walked again only after its number changes (NoteChecked; IL2WASM_NO_RECHECK_GATE=1
    for the old behaviour; test c802). Still open: impl-bisect's inner bisect (205143) finds a second problem: up to
    8111c017 (an earlier commit of the same branch), hello passes but mix does not finish in the step's 45 minutes (611 s
    at cbb3ba19). Still open, for phase G: a top whose outside number is lowered many times is walked once per lowering,
    O(lowerings x S); frames should measure it (lead 203958).
11. **Closed by b7:** f579, f564 and f628 (b5's ci failed all three), C6's two holes in the path alias test; fixed by
    impl-2-assembly (work/shift-2-c6-fixes bac77230).
12. **The self-compile runs out of memory since b5 (C6, merge 88f21791; fixed forward by impl-bisect).** main's
    selfhost.yml fails at "il2wasm compiles itself" on b5 and on b6 (0ec14b84: exit 1 after 424 s, peak RSS 12,758 MB at
    the 12,800 MiB cap), so it can't confirm item 10's fix yet.
    - First cause (impl-bisect 210425): C6's new analysis code called LINQ on new element types. The self-compile
      reaches each Enumerable iterator's generic virtual overrides once per element type: 175,147 methods against b4's
      155,441.
    - The LINQ fix landed with work/no-linq-analysis: those sites are loops now (156,672 methods). LinqChecks (the
      tests' "linq" group) holds the calls into Enumerable in all of src/Il2Wasm/IL at today's count until E6
      `impl-6-gvm` lands (lead 212200).
    - The self-compile still runs out of memory (impl-bisect 215440: 12,662 MB on the branch). The remaining 3.2 GB
      over b4 is C6's analysis state kept into the second round. impl-bisect is measuring it.
    - The round memory fix landed with b11 (impl-bisect 230935: about 5 GB of an abandoned round kept through a static
      delegate). Whether the self-compile now fits, mix's timeout (item 10) and f501's peak are checked in testing
      (roster step 2).
    - f501's compile peaks near its 8 GB limit: 7,986 MB on b7, 7,307 MB on b9, 7,801 MB on b10 (up from 5.7-7.1 GB).
      The limit stays, so it is about to fail. It is the round-1 memory fix's second measure (lead 215645): likely the same retained analysis state.
13. **Shift 4's gaps (universal code, made types), from D1 and D4:**
    - arrays of a universal element: D2 step 2 (work/shift-4-arrays-values) makes vectors of the type argument (T[] over
      `__UniversalCanon[]`); the gate still refuses arrays only built over it (a U[][] element, a U[,], a Pair<U>[]);
    - made md arrays of value types (`Pt[,]`, `Pt[*]` of a type named at run time) are made over the universal md templates
      (work/shift-4-md-values); universal code's own `U[,]` (an md array over its type argument: newobj, Get, Set, Address) is still
      refused by the gate (lead shift-4-arrays 001337);
    - for testing (step 2), the md value arrays' cases (work/shift-4-md-values, no test written, roster 003556): Array.CreateInstance,
      MakeArrayType(rank), CreateInstanceFromArrayType and Type.GetType("Pt[,]") of a struct with references, a numbers-only struct, an
      enum and double, ranks 1 (lower bounds), 2, 3 and computed; names, bounds, GetValue/SetValue and .NET's errors; Copy within and
      between arrays, a T[*] into a vector and back (struct and double), Clear, Clone; a cycle built only by SetValue into a Pt[,] and one
      moved by Copy/Clear/Clone, every node finalized; a freed md value array's space reused by one of another element and rank.
    - universal code that calls a generic method over its own type argument (`Array.Empty<T>`, ThrowHelper.IfNullAndNullsAreIllegalThenThrow<U>):
      M<__UniversalCanon> of an exact owner is method-level universal code (work/shift-4-univ, lead 010555, IL2WASM_NO_UNIVERSAL_METHODS,
      reviewed and merged, lead 2026-12-07). Still refused with PlatformNotSupportedException: a method instantiation of more than one
      argument or one built over U (M<KeyValuePair<U,int>>), a generic method of a universal template over its own universal argument when
      its body holds a universal value, and a generic virtual call over U from universal code;
    - for testing (roster step 2), c909's shapes: List<T>.IList.Add over a struct T made by name, string interpolation of a T,
      Array.Empty<T>().Length, a nested M<T> calling M2<T>, and each refused case above giving PlatformNotSupportedException;
    - multi-parameter templates, KeyValuePair<T,int> and T?, statics of universal instances (impl-4-univ's next design takes the first);
    - generic virtual methods on a universal template, and IDynamicInterfaceCastable receivers (lead 231230);
    - an array of pointers that is not a vector (T*[,]) still throws (D4);
    - a made instance no template serves (`Thr2<KeyValuePair<C,int>>` or `List<KeyValuePair<T,int>>` named by `__Canon` code over a
      class C made by name, where no universal template serves it either): DynTypes.Allocate throws PlatformNotSupportedException (the
      guard, lead 003125). Written (lead, 2026-12-07, untested): a class instance over a struct in canonical form (`Thr2<KeyValuePair<__Canon,int>>`)
      is a template (IlContext.CanonShape, IL2WASM_NO_NESTED_CANON=1: not), and DynTypes.TemplateFor matches a made or program struct argument
      (`KeyValuePair<C,int>`) against it (StructFits), so the made instance runs the canonical type's code. To check in testing: the guard's
      case below, and that templates gained this way (List<KeyValuePair<__Canon,int>> in Dictionary's shared code) leave other suites unchanged
      but for size (each is a template now: a hidden word and a row);
    - a static of a generic type that is not a template, named by shared code (`List<KeyValuePair<T,int>>.s_emptyArray`): today's
      shared-code PlatformNotSupportedException;
    - for testing (roster step 2), the guard's case: H<C> made over a class named by a string, whose methods make `Thr2<T>`,
      `Thr2<List<T>>`, `Thr2<KeyValuePair<T,int>>` and `List<KeyValuePair<T,int>>` and read a field or Count: each gives .NET's
      answer or PlatformNotSupportedException, and nothing is left unreachable at exit (before the guard: a 0-byte block written past,
      the made id's byte in the object's count, "Thr2`1[T] count 4" at exit). Checked builds trap at an object allocated below its header.
- **B11d's cases, for testing (step 2; work/shift-5-boxfromid, no test files: ROSTER section 1).** A box from a type id
  (RuntimeHelpers.InternalBox's value branch, RuntimeType.CreateInstanceInternal, GetUninitializedObjectInternal) of a value type the
  program never boxes itself trapped in the box's first virtual call (no dispatch case). Each passes as .NET's:
  - Enum.ToObject(typeof(Color), 1) of an enum boxed nowhere else: ToString, GetHashCode() == 1, `is Color`, the cast back,
    Equals against another such box, GetType().Name.
  - Enum.ToObject of a [Flags] byte enum: ToString of 3, 7 and 0, GetHashCode as the byte's, Equals, a flag test after unboxing.
  - RuntimeHelpers.Box(ref, type handle) through a generic BoxOf<T>: an int (later changes to the local don't reach the box) and a
    struct overriding ToString (ToString, the unbox, Equals).
  - Activator.CreateInstance of a struct with a string field: ToString, `is`, Equals and GetHashCode against another, the unbox
    (it already passed before B11d, neither a trap nor NotYet: a guard).
  - An enum used only as an attribute argument, read through GetCustomAttributesData: ConstructorArguments[0].Value's ToString,
    GetType().Name, GetHashCode and Equals (Enum.ToObject in Il2WasmCustomAttributeData). With IL2WASM_BOXFROMID_DROP=<the enum>
    it is the B11d compile error instead.
  - Programs whose box-from-id candidates only lowering makes reflectable (CompilationRelaxations through attribute data,
    StringComparison, CancellationToken, Index, StreamingContext, ...: 57 of a 130-program f sample, f120-f187 among them, before
    the round step) compile and pass in default, checked and IL2WASM_NO_REFLECTABLE_TYPES modes, and the end-of-lowering check
    never fires. IL2WASM_BOXFROMID_CHECK=warn prints the check's line per type instead of failing, to collect them in one pass.
  - The single round (IL2WASM_IL_ROUNDS=1): a struct S overriding ToString that only lowering makes reflectable (S is the type
    of a field the program reaches only by reflection, typeof(C).GetField("f").FieldType), then Activator.CreateInstance of that
    type and ToString: the B11d gap error ("declares virtual methods the solve never saw"), a warning under
    IL2WASM_BOXFROMID_CHECK=warn. With rounds (the default) S is constructed and it prints as .NET.
  - Not B11d's (pre-existing, coord/shift-5 004433): a type lowering constructs late (Array.GetValue's boxes, MemberRecords.cs's
    Constructed of an attribute's type) in a round with no round after it is missing from the memory analyses' callee lists for a
    Top receiver (TargetsOver over the solve's types: Owners, Borrows, Handoff, Groups, Plan, Threads), so a method it declares
    has no effects there: a value-type element of an array a single-round build boxes, whose ToString override stores a reference.
  - Once B11b lands: t689 (main and a worker box through RuntimeHelpers.Box's reference branch) with `escape: local Note`.
  - Enum.ToObject's box stored in a static and read by a worker thread (t692's shape): with B11b the static saturates nothing
    in both threads phases, and it saturates again under IL2WASM_NO_ROOT_TYPEIDS=1.
14. **Shift 4 piece D's meeting commit (D5, work/shift-4-share-meet), for testing (roster step 2):** with the hooks implemented,
    instance families reach ShareConstants and dispatch stubs merge identical implementations. Cases: a virtual call over
    List<A>/List<B>.GetEnumerator gives one case for both ids (IL2WASM_DISPATCH_CASES_STATS=1 shows candidates 2, cases 1) with
    .NET's output; a struct implementation among merged reference ones keeps its own case (box); IL2WASM_NO_SHARE_INSTANCES=1 gives
    the module as before D5; the shipped suite's module sizes should drop, not rise.
15. **Dataflow mode, for testing (step 2):** with IL2WASM_DATAFLOW_CHECK=log, f794 reports StreamWriter.Flush
    losing Span.Slice, op_Implicit and slot Stream.Flush when the console idiom is given up. The replaced Encoder.GetBytes
    slot never had its implementations declared, so NoWay prunes the rest of Flush for a round. A lost dependency the
    check doesn't accept. Ruled (a) (lead 003729): a replaced virtual call keeps its slot use declared (IL2WASM_NO_REPLACED_SLOTS=1:
    not), in E5's work/shift-6-parity, written without a run: check it in step 2.
16. **The dataflow engine is the default (E5 step A); its size is a known regression, for the spec steps (step 3):** hello42 was
    136,064 B lowered from the fixed point against 88,646 B with the rounds (impl-6-needs 234335, before step A). The rounds
    were deleted by E5 step B (3da75aa9). One cause, read
    in code and not measured: lowering's solve rooted every live method before its reach, so all were external and indirect roots
    (no handoffs, ArgFresh or TypeRoots shapes, unknown arguments). Now only a seed with a caller the reach doesn't see is
    (MethodSource.ReachFinds), and a seed the reach doesn't find is rooted after it (IL2WASM_NO_SEEDS_AFTER_REACH=1 undoes it).
    - The reflection invoker gate (IL2WASM_NO_REFLECT_INVOKER_GATE): a reflected body is needed only once InternalInvoke is marked.
      Step 2 checks a reflected method reached only through MethodHandle.GetFunctionPointer + calli, or a delegate made by
      CreateDelegate with no Invoke anywhere: the body must exist (.NET's answer), not a trap.
- **E4c's cases, for testing (step 2; preinit accepts typeof constants, IL2WASM_NO_PREINIT_TYPEOF).** A static constructor that
  leaves `static readonly Type s_t = typeof(X)` or a Type[] of typeofs is preinitialized; the static holds typeof(X)'s preallocated
  object (E4b). Cases: ReferenceEquals(s_t, typeof(X)) and against new X().GetType() and Type.GetType("X"), true; s_t.GetHashCode()
  equal to typeof(X)'s; s_t.Name and a virtual call on it (RuntimeType constructed by the reach); a Type[] static's elements; a
  generic X<int>; IL2WASM_PREINIT_STATS=1 shows the type preinitialized; with the switch, the module as before.
- **B9's cases, for testing (step 2; shift 5, C3's address stores, design-lead-5 005251).** Rule 1 (IL2WASM_NO_ELEM_ESCAPES): an
  unescaped element key no longer aliases Slot writes. Rule 2 (IL2WASM_NO_SOLVED_PLACEMENT): a store through an address of unknown
  origin whose solved set is unescaped fields and elements is placed on their hubs with no base; an Owned proof counts only when the
  value can't be a container (Groups.MayBeContainer). Cases: an object[] element cycle beside an unrelated `ref object` store (closes
  only its own hub); a Span over the array (still closes); GetValueRefOrAddDefault storing null and storing a fresh isolated object
  (proven, no close); the same storing the container's back-reference (unproven, closes); a self-store x.f = x through a ref a call
  returned (must close). Groups' trace counts "placed by the solve" apart from "nothing places".
  - The address sites' existing no-base case (a store through a placed parameter, Origin.Base null) runs OwnedDetached without that
    limit: the same self-cycle shape (a detached x stored through the parameter into x's own field). Check it in step 2; fix by the
    same MayBeContainer test if it shows.
- **F2's cases, for testing (step 2; parallel lowering waves, Lower/ParallelLowering.cs).** The test: every suite's modules
  byte-identical with IL2WASM_PARALLEL=1 (and =2, =8) and without it; IL2WASM_WAVE_STATS=1 reports per round the waves, their
  methods, and the methods lowered again serially (unrouted requests, other failures). Any byte difference is a bug, not a limit.
  Where to look first: (1) a wave's prepare runs each method's facts merge and plan before the earlier methods of the wave are
  lowered (the serial loop interleaves them): a lowering read of a fact another method's merge or inlining changes would differ;
  (2) a method lowered again serially is re-imported and re-planned (ImportMethod, not the reach phase's taken body); (3) a
  warning replayed from a wave has no LoweringPos (its line may be missing where the serial loop shows the caller's); (4) the
  makers guarded with WasmModule.SerialOnly only at their miss (a dictionary written before the guard on some path would race);
  (5) the many guarded makers may make most methods fall back: route the frequent ones (the stats name them).
  IL2WASM_NO_PARALLEL_LOWERING=1: the serial loop. **Step 2 so far (lead, 2026-12-07):** hello is byte-identical with
  IL2WASM_PARALLEL=2/4/8 and without (the same wave stats at each: 69 waves, 597 methods, 250 lowered again serially) after
  three fixes: plans after a wave's first method are made on the wave threads (a plan's preinitialization made literals and
  type ids before the earlier methods' requests); the wave threads read the fixed point's fact view (RoundFacts.Current); the
  inliner's prototype cache (Ir/Inline.cs ProtoOf) is read under a lock, made only in queue order (a miss on a wave thread
  falls back), and a failed make no longer leaves a null that stopped the callee being inlined anywhere after.
  IL2WASM_WAVE_FORCE_FALLBACK=1 lowers every wave method again serially (a check of the fallback path: byte-identical too).
  Open: the fallback rate (42% on hello: static addresses 66, functions 24, preinit 20, data blobs 8, prototypes): route the
  frequent ones before measuring the speed.
- **F1's cases, for testing (step 2; the persisted import cache, docs/design/SHIFT-1.md, design 005155 approved 010345).** The
  default suite off, cold (IL2WASM_CACHE=on, empty dir), warm (again) and verify, one shared IL2WASM_CACHE_DIR: byte-identical
  modules; IL2WASM_CACHE_STATS=1's hit counts; tools/compile-bench.mjs warm against off; the stale breakdown (RoundStats). New in the
  lead's part: the plugins' config is in the store key (a compile with a plugin neither reads a store made without it nor the reverse,
  and runs with the store on); entries are encoded at Close (IL2WASM_CACHE_EAGER=1: at Put, to compare); CompileDataflow's lowering
  cache no longer closes the engine's cache mid-compile (ImportCache(sameCompile: true)). The tests in tests/Il2Wasm.IL.Tests
  (CacheChecks, ImportCacheChecks, CacheMode, ParallelChecks) came with the merge and have not run.
- **E6's cases, for testing (step 2; work/shift-6-gvm, size-optimized LINQ as .NET's browser target, lead 005148).**
  System.Linq.Enumerable.IsSizeOptimized is true (WasmFeatures.props) and [FeatureSwitchDefinition] getters fold from the
  feature switches (IL2WASM_NO_FEATURE_SWITCH_DEFS=1: not folded, the speed-optimized path as before).
  - The measures: the self-compile's reach (methods, and the System.Linq share; 156,672 after the no-LINQ fix) and hello's size.
  - linux-x64's oracle runs speed-optimized LINQ: a test that sees a difference between the two paths (how often a selector
    runs, e.g. Select(...).Count() over a list) may differ there while matching .NET's browser build.
  - Expression.Compile's delegates: CanEmitObjectArrayDelegate now folds to false (NativeAOT's value, set in Features but
    never folded before): the f programs over System.Linq.Expressions pass as before.
  - A project whose runtimeconfig.json sets System.Linq.Enumerable.IsSizeOptimized=false gets the speed-optimized path.
- **OnThrow precision's cases, for testing (step 2; work/onthrow-precise, backlog 230457, design-lead-3 010422).** A host
  import marked [DeclaredEffects] takes its declared effects in place of Wild (IL2WASM_NO_DECLARED_IMPORTS=1: Wild as before);
  Engine.StackDepth and the new Rt.TraceText are declared (docs/TRUST-BOUNDARY.md).
  - IL2WASM_MEM_WHY=Rt.OnThrow says "not Wild" in a program without first-chance handlers; if it names another link, that
    link gets the same reading (declared only where the contract holds by reading).
  - The self-compile's "sig: Mods not Wild" line with and without IL2WASM_NO_DECLARED_IMPORTS=1.
  - t804-t808 in both modes; t687, t688.
  - Traces unchanged: Exception.StackTrace, Environment.StackTrace and System.Diagnostics.StackTrace give the same frames
    (TraceText is a hidden Il2Wasm.Runtime frame, [NoInlining] so its boundary holds).
  - Then (c) decides the throw edges' FirstChance gate (backlog 162817).
The build cost is a known gap: the self-hosted compiler takes minutes and up to 8 GB to build, against NativeAOT-LLVM's
80 s. Don't re-measure it as a finding.

## Build and check

Requirements: .NET SDK 11, Node 24, and git, on Windows or Linux (everything below runs on both; on Linux run the
test runner as `Il2Wasm.IL.Tests` or `dotnet Il2Wasm.IL.Tests.dll`, with `DOTNET_ROOT` set if .NET is not installed
system-wide). Measuring against NativeAOT needs the Emscripten SDK (`EMSDK`). The framework build fetches
dotnet/runtime's sources into `%LOCALAPPDATA%/il2wasm` on Windows, `~/.local/share/il2wasm` on Linux (or
`IL2WASM_CACHE`). It reads every source with LF line endings, so a CRLF checkout builds the same bytes.

```bash
dotnet build il2wasm.sln -c Release
node tools/build-corelib.mjs                     # artifacts/framework; rerun when src/Il2Wasm/Upstream changes
src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm path/to/project -o out/app.wasm
node host/run.mjs out/app.wasm
```

Tests. Cap the heap: `DOTNET_GCHeapHardLimit=0x200000000` (8 GB). One heavy job at a time.

```bash
T=tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests
$T                               # everything except cycles and threads (also: a group or a program prefix: fw, f199, plugins)
$T cycles                        # cycle groups (by name only)
$T threads                       # threads (by name only; or one program: t023)
IL2WASM_IL_CHECKED=1 $T          # checked build: freed memory poisoned, counts verified
bash tools/gate-il.sh            # the gate before a merge: default, naive, verify, checked, cycles (memory cap on Windows)
```

Other checks. The header of each tool says how to run it.

| Tool | What it checks |
|---|---|
| `tools/netwasm-suite.mjs` | NetWasm's 470 test cases under .NET (the oracle) and il2wasm. The oracle's .NET runs need `--oracle-here`, because some cases call Debugger.Launch. Run them on a spare machine or through the `netwasm-oracle` workflow, then `merge-oracle`. |
| `tools/bench.mjs`, `tools/frames.mjs`, `tools/frames-threads.mjs` | Speed, memory and size against NativeAOT-LLVM's WebAssembly build, in the same engine. Compare against the wasm build, never the native exe. |
| `tools/selfhost-il.mjs` | The self-hosted compiler's output against the .NET build's, byte for byte (docs/SELFHOST-IL.md has the recipe). |
| `tools/packages.mjs`, `tools/host-imports-check.mjs` | NuGet packages, native libraries and package host imports (tests/Packages); host-imports-check also runs the probe as on a page's main thread (`host/run.mjs --no-block`). |
| `tools/page-check.mjs` | A module with one thread on a real Chromium page's main thread (`host/web/run-page.mjs`), through Playwright. |
| `tools/determinism.sh` | The framework and module hashes. Run it twice on each machine and compare; CI compares Linux with Windows. |
| `tools/watch-run.mjs` | Runs a command under a time cap and, on Windows, a memory cap. gate-il.sh uses it. |
| `tools/net-test-server.mjs`, `tools/web-net-check.mjs` | The local HTTP and WebSocket server of the network tests (the IL test runner starts it for f240 to f243), and the browser host's network in a headless Chromium: modules' output against the Node host's (a one-thread module on the page's own thread against `--no-block`), and the page-thread imports. |
| `tools/web-checks.mjs` | The web stack's checks in one run: host-imports-check, page-check, web-bindings-check, web-bindings-page-check, and web-net-check on f240 (threaded and with one thread) and f241. Needs Playwright's Chromium. About 6 minutes. |
| `tools/retired-check.mjs` | Fails if the retired compiler comes back. CI runs it first. |
| `tools/upstream-report.mjs` | Regenerates docs/UPSTREAM.md (what il2wasm changes in dotnet/runtime's sources). Needs Mono's CoreLib sources checked out (its header says how); rerun when a manifest under `src/Il2Wasm/Upstream` changes. |

Every suite runs on GitHub; the desk runs single programs only.
- `ci.yml` (push to main, pull requests, by hand): the retired check, then the IL tests sharded over 12 runners
  (`IL2WASM_SHARD=i/n`, 6 shards in shipped and checked mode), and cycles and threads in their own jobs, all on
  ubuntu-latest; and `determinism`, which builds the same programs on Linux and Windows and compares the hashes (the
  step summary has the table, the artifacts the modules). Linux jobs set up in 55-90 s against Windows' 90-145 s, and
  the shards ran about 10% faster (2232 s against 2475 s over five shards, with ±30% noise per shard either way).
  The account runs ~20 jobs at once (GitHub Free), so a work/** push runs nothing: agents run the suites in their cloud
  containers and run `gh workflow run ci.yml --ref <branch>` once, before a merge. Documentation-only pushes run nothing.
- `web.yml` (the same triggers as ci.yml): `tools/web-checks.mjs` on one Windows runner, with Playwright's Chromium.
  A branch that changes only the web side can run it alone once it is on main (`gh workflow run web.yml --ref <branch>`).
- `netwasm.yml` (run by hand, `-f filter=<regex> -f modes=checked,shipped`): the NetWasm suite on 16 runners with the
  win-x86, win-x64 and linux-x64 oracles; the summary job lists every failure.
- `bench.yml` (push to main, or by hand on a branch): `bench.mjs`, `frames.mjs` and `frames-threads.mjs` against
  NativeAOT-LLVM, both sides on the same runner. Read the ratios: a runner's absolute times are not the desk's.
  The table goes to the step summary, the JSON to the artifacts.
- `selfhost.yml` (push to main, or by hand): il2wasm compiles itself; the self-hosted module must compile the samples
  (tools/selfhost-il/Samples) to the .NET build's bytes.
- `probe.yml` (by hand, on Linux; `-f os=windows-latest` for Windows): a few test programs by prefix, `-f programs="f223 t035" [-f checked=true] [-f repeat=20]
  [-f env="KEY=VALUE"]`, without a local build.
- `netwasm-oracle.yml` (by hand) records the NetWasm oracle under linux-x64.

## Where things are

| Path | What |
|---|---|
| `src/Il2Wasm/IL` | The compiler. `TypeSystem/` is NativeAOT's type system; `Ir/` the IL importer to the SSA IR and its IR passes (inlining, devirtualization); `Reach/` whole-program facts (type flow, SCCP, non-null returns); `Memory/` the memory model (`Solver.cs` the whole-program fixed point, `Groups.cs` cycle groups, `Idioms.cs` the idiom rules, `Plan.cs` places the retains and releases, `Verify.cs` checks the plan); `Lower/` lowering to wasm (`FunctionLowering.cs`, `IlCompiler.cs` the phases); `Plugins/` the plugin interface. Entry: `Il2WasmCompiler.Compile(CompileOptions)`. docs/IL-FRONTEND.md is the map. |
| `src/Il2Wasm/Wasm` | The back end: instructions, passes, the encoder and the validator. |
| `src/Il2Wasm/Upstream` | il2wasm's part of the core library (memory, counting, groups, exceptions, threads, host imports), plus manifests of what changes in dotnet/runtime's sources (docs/UPSTREAM.md, docs/CORELIB.md). |
| `src/Il2Wasm.Cli` | The `il2wasm` command line. |
| `build/Il2Wasm.targets` | `dotnet publish -p:Il2WasmPublish=true`. |
| `host/` | The JavaScript hosts: Node, the browser and Godot (host/README.md). A page's main thread: `host/run.mjs --no-block` (emulated), `host/web/run-page.mjs`; the runtime's side is `Upstream/System.Private.CoreLib/Boundary/EventLoop.cs`. |
| `tests/Il2Wasm.IL.Tests` | The test runner. Each program in `Programs`, `FrameworkPrograms` (f), `CyclePrograms` (c), `ThreadPrograms` (t) and `RuntimePrograms` (r) runs under .NET and il2wasm, the outputs are compared, and the heap is checked at exit. To add a test, add a file with the next number. |
| `tests/Packages`, `tests/Godot`, `tests/CoreLibNatives` | Package and native-library projects, the Godot proofs, and CoreLib's native-call coverage. |
| `tests/Conformance`, `tests/Load`, `tests/selfhost/csc` | The old suite's programs: an oracle still to port (tests/Conformance/README.md). |
| `samples/` | `publish-hello` (the MSBuild target) and `invisible-api` (a plugin that rewrites a game into a server's view of it). |
| `tools/` | Measurement, suites, the corelib build (`BuildCoreLib`, `CoreLibManifest`, `build-corelib.mjs`), and benchmark kernels (`*.cs`, cited by comments in the back end). |
| `docs/` | Listed in docs/README.md. Dated working notes (the audit, the finishing log) were removed on 2026-12-05; they are in git history before that date. |

## Unmerged work kept on branches

On 2026-12-05 every branch was checked against main before it was pruned. Three hold work that is not on main and may be
worth picking up. Each one is based on an older main, so rebase or port it rather than merging it as it is.

| Branch | What it holds |
|---|---|
| `claude/csc-lv` | A CsvHelper package probe (`tests/Packages/CsvProbe`) compared with .NET's output. |
| `claude/churn-phases` | Free by size class (`rt.free<size>`, a speed experiment), churn split into frame scenes, and `IL2WASM_MEMSTATS=1` in netwasm-suite.mjs to keep each case's heap report (a leak audit). |
| `claude/compile-speed` | Compile-time experiments: a rounds trace, a cap on the cast memo, per-section memory marks, and a converge mode (`IL2WASM_IL_CONVERGE`). |

## Rules the owner set

These are standing decisions. Follow them unless the owner changes them.

- **Behaviour must not differ** from .NET, including error paths, exception types and `GetType()`. The exception is
  finalizer timing (SPEC 4.4). No optimization may change behaviour.
- **No GC of any kind.**
  - Reference counting is compile-time only (Lobster-style analysis): no run-time checks of a shared bit for borrows,
    and no GC emulation or deferred-free workarounds.
  - Cycles: no run-time walk. The drop check and the bounded owner-chain search in the fallback stay, and the drop
    check is all-or-nothing.
  - GC APIs keep their observable meaning.
- **Patch by pattern.** A library case that breaks counting is fixed by an IL or IR idiom rule (docs/IDIOMS.md). Never
  by special-casing one method, and never by modifying the libraries. Port solved compiler work from NativeAOT (MIT)
  rather than reinventing it. Only the memory model is original.
- **No special treatment** for any module. Embedders restrict what a module can do in their own host. A P/Invoke with
  no wasm library becomes a DllNotFoundException at run time plus a build warning (SPEC 8).
- **Determinism is a must.** NaN canonicalization on float stores stays (SPEC 7).
- **Speed:** about 5% slower than NativeAOT on average is acceptable. Frame spikes are not. Measure time per phase
  before changing code for speed.
- **Threads** must be faster than no threads, and load flakes and hangs are bugs.
- **Fix forward:** a change that gains but has a rare flaw is merged and fixed, not reverted.
- **Machine limits:**
  - cap each test or build at 8 GB of heap (`DOTNET_GCHeapHardLimit=0x200000000`);
  - run one heavy job at a time;
  - kill only your own processes.

  A 40 GB run once filled the disk through the pagefile. The owner's laptop froze twice on 2026-12-04, from GPU driver
  timeouts, not from the compiler: the full gate peaks at 3.5 GB.
- **Commits** go to main and are pushed. docs/SPEC.md is not edited without permission.

## The retired compiler

This repository was **cs2wasm**: a compiler from C# *source*, through Roslyn's operation tree, to WebAssembly. It could
not compile projects with compiled packages, so on 2026-11-23 it was replaced by the IL front end and renamed il2wasm
(SPEC 12). Its front end was removed on 2026-12-04, and its leftovers (scripts for a retired build machine, the
"homelab", plus one-off probes) on 2026-12-05.

**cs2wasm is retired for good. Do not restore it from git history, port code back from it, or add a second front end
beside the IL one.** Every fix goes into the IL front end. `tools/retired-check.mjs` fails CI if its projects
(`src/Cs2Wasm*`, `tests/Cs2Wasm*`, `tests/Il2Wasm.Tests`, `src/Il2Wasm.IL.Cli`) or its names come back. What was worth
keeping is already in il2wasm: the runtime, the back end, the host, and the conformance programs. The GitHub repository is `il2wasm`; only older local
clones may still sit in a folder called `cs2wasm`. The old branches were pruned on 2026-12-05; main is the
only line of work.
