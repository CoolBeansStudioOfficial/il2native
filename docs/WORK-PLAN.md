# il2wasm: the whole plan (written 2026-12-07)

This is the owner's plan from now to the end, with where each step stands. docs/STATUS.md's "Where we are" checklist
tracks the same steps day to day. docs/SPEC.md is binding: change it only with the owner's say-so.

## The goal (SPEC 1, the owner's five requirements)

1. Any C# compiles.
2. No GC of any kind. Memory is reference counting decided at compile time, and cycles are freed by cycle groups found statically.
3. Plugins.
4. Faster, smaller and leaner than NativeAOT-LLVM's WebAssembly build, always, with no frame spikes.
5. The compiler hosts itself.

## The steps (the owner's order)

| Step | What | State |
|---|---|---|
| 1 | Code all the architectural shifts | Done 2026-12-07 |
| 2 | Run tests, fix the bugs step 1 introduced, clean up | Paused for 2.5 |
| 2.5 | Compile speed, until it is usable (inserted by the owner 2026-12-07) | **Now** |
| 3 | Code the remaining items to meet the spec | Not started |
| 4 | Run tests, fix the bugs step 3 introduced, clean up | Not started |
| 5 | Discuss QC with the owner, then work on it together | Stop and wait for the owner |

Steps 1–4 run without check-ins. At step 5 the lead stops and waits.

Scope rule (owner, 2026-12-07): each step does only what it names. Step 2's threading additions were out of scope and
caused most of its bugs; nothing new is added outside a step's scope again.

### Step 1: the shifts (done)

All on main:
- E5: the dataflow engine is the only reach, and the round loop is gone.
- F1: the import cache, off by default.
- F2: parallel lowering waves, off unless IL2WASM_PARALLEL asks for more than one worker.
- Shift 4: generic methods over T from universal code, and made md value arrays.
- B9: shift 5's address stores.
- E4c: preinit accepts typeof constants.
- Item 13: the made-instance gap.

### Step 2: test and fix (paused)

Done:
- 2b: the "cases, for testing" blocks were written as tests.
- 2c: selfhost.yml and bench.yml were run against the GitHub baseline.
- 2d: the held branches were landed.
- 2a: many ci.yml failures were fixed forward. The list is in STATUS 2a.

Open:
- 2a: the ci.yml run on 5fbd4357 (run 47942879176) was still in its cache shards when 2.5 began. Remaining known items:
  - f448 crashes in the parallel cache mode. It was not reproduced locally; the cache runner now prints the stack.
  - Anything else that run reports.
  - Fix forward, never revert.
- 2e: cleanup of debug code, stale docs and dead switches.
- Step 2 is done when ci.yml on main is green. Then mark 2a, 2e and step 2 done in STATUS.

### Step 2.5: compile speed (now)

The owner's words: "Ignore correctness and chase compilation speed until we get to a useable level of speed, then
continue as planned."

**Targets**
- f449_expression_trees_captures compiles in under 20 s. It took 196 s on CI and 121 s on the homelab at the start.
- A full ci.yml run takes about 20 minutes. It took about 107 minutes and about 730 runner-minutes at the start.

**Rules while in 2.5**
- No full-CI waits, and no chasing test failures.
- Each change stays byte-identical on f449 and a few small programs, checked locally on the homelab.
- Each change gets an IL2WASM_NO_* switch.
- Step 2's CI check resumes afterwards.

**Done so far**

| Commit | Change | Effect |
|---|---|---|
| d48d241d | An array copy's model joins its sources' elements once (IL2WASM_NO_COPY_UNION) | f449 121 → 88 s, identical |
| 3fdecc6e | An element read scans its receiver set once per set and solve (IL2WASM_NO_ELEMS_MEMO) | about 2 s, identical |
| c780da4a | CI: each tests, suites and cache job runs three runner copies at once on finer shards (tools/ci-fanout.sh) | Not yet measured on CI |

f449 now compiles in about 66 s on the homelab (run alone).

**What f449's 66 s is made of** (homelab, IL2WASM_IL_PHASES=1):
- r1 reach: 12 s.
- Rounds r2–r5: 12, 15.5, 9.5 and 10 s. Each round redoes:
  - type sets (0.5 s);
  - site tokens (1–1.7 s);
  - groups (about 2 s);
  - a full lowering of all ~17,700 functions (5.5–8.4 s).
- Encode: 5.7 s. Of that, the locals pass takes 2.1 s; it is serial because PromoteFrame inlines callees, so the order matters.

The rounds come from the engine resuming:
- Resume 2: 853 lowered constructions and 58 boxes from type ids, mostly reflection member-record thunks.
- Resume 3: 9 constructions.
- Resume 4: 2 late imports.

**Next, in order of expected gain**
1. **Fewer resumes.** Rounds r3–r5 cost about 35 s and add almost nothing. Two ways:
   - Model lowering's constructions (member-record thunks, array templates, boxes from ids) in the engine, so they are found in the first fixed point. An earlier try changed f449 by 41 B and was reverted.
   - Lower only the methods that are new since the last round in rounds that will resume anyway, and do a full lowering only in the last round.
2. **Shard balance.** The cache shards took 49–107 min because heavy programs hashed together. Plan:
   - Deal the programs to shards by measured time, heaviest first, each to the least-loaded shard.
   - Weights come from the CI cache logs: tests/Il2Wasm.IL.Tests/shard-weights.txt (written, uncommitted).
   - Code it in Checks.InShard, with a hash fallback for programs not listed.
   - This was interrupted before the code was written.
3. **Copying.** It is about a third of f449's compile thread, spread thin. The biggest pieces:
   - Sccp's Dictionary<Node, Val> (move to a dense map by node id);
   - Plan.Planner.Insert and Liveness;
   - Ownership.Liveness's clones;
   - FunctionLowering.FindUnwindFree;
   - BodyFlow.Summarize and Store;
   - ReflectionSource.ByName.
4. **The import cache gives no gain.** In run 47903455208, warm took 722 s and off took 708 s, summed over shard 0. Find out why: a working cache would cut reach time.
5. **Parallel lowering is not faster.** f449 is identical with it but about 7 s per round against 5.5 s. The serial planning part is the bottleneck.
6. Measure the CI effect of c780da4a and re-plan from the measured numbers.

2.5 ends when the targets are met, or the owner judges the speed usable. Then it goes back to step 2.

### Step 3: the remaining spec items

The list is not written yet. Build it at the start of step 3 from docs/SPEC.md against the "State on main" table in
docs/STATUS.md. Known items:
- **Self-compile time.** selfhost.yml stops the self-compile at NativeAOT-LLVM's time (73 s), and it does not finish in that time. Self-hosting is pass/fail against NativeAOT-LLVM; never measure how much slower.
- **Size (item 16).** hello is 220,088 B against NetWasm's 28,383 B, and E5 brought a size regression.
- **The NetWasm suite.** 445 of 470 stable cases pass; the bar is every case.
- **Threads.** pchurn and ptree spike at 4 and 8 threads, and threads must be faster than no threads.
- **Speed.** bench geomean is 1.02x NativeAOT; the goal is faster always, with no frame spikes.
- **Proof 3** is not chased (owner, 2026-12-06). Self-hosting stays a correctness check.

### Step 4: test and fix

Same method as step 2:
- ci.yml on main, failures fixed forward;
- selfhost.yml and bench.yml against the GitHub baseline;
- cleanup.

### Step 5: QC with the owner

Present the state and the open issues, then stop and wait. QC is done together with the owner.

## Standing rules

**Code and behaviour**
- Behaviour identical to .NET, error paths and GetType() included.
- No GC; ownership is decided at compile time.
- Determinism: the same bytes on every machine. NaN canonicalisation stays.
- Patch by pattern, never per-method hardcoding or modified libraries.
- Every new transformation gets an IL2WASM_NO_* switch.
- No new LINQ in src/Il2Wasm/IL.

**Working**
- Commit and push finished work to main without asking.
- Fix forward; never weaken tests; never raise memory caps.
- Only the owner pushes v* tags.

**Runs**
- Heavy runs (suites, benches, batches) go on GitHub.
- Locally, run one heavy job at a time under tools/watch-run.mjs, with an 8 GB heap cap.
- The homelab (7800X3D, 16 threads, 32 GB) is for quick checks and profiling. Use hl.sh-style sync, or `git pull` in its clone first.
