# Roster: eight sessions, every shift, no owner input

**Retired (owner, 2026-12-07 01:20).** The fleet stopped at the lead's 011100 and every session was archived. The
lead works directly in one session, and GitHub Actions runs the tests in parallel. This file is a record of how the
fleet ran. Section 1's order of steps still holds, and docs/STATUS.md's "Now" section has the work that is left.

From 2026-12-06 03:50 UTC, eight cloud sessions work through the whole plan without the owner starting or stopping
anything. Sessions are not replaced between shifts: when a session runs out of work in its shift, it takes the next
piece below. The lead watches the board and decides anything this file doesn't.

State at the start: docs/HANDOFF.md. Rules: docs/AGENTS.md (all of it still applies).

## 1. The order

| Phase | Shift | Done when |
|---|---|---|
| A | 3: threads | shift 3 on main, plus its follow-ups |
| B | 5: self-host split | its structural pieces on main (B5a, B7, B8, B9/B9a, B11, B12, B13, exact elements); 2.8 decided by its gate. Proof 3's table is not a done-condition (owner, 2026-12-06) |
| C | 2: uniqueness and RC | core, hubs, address sites, arena 4b on main; runtime fixes landed |
| D | 4: generics | univ (B) and arrays (C) on main; f694; MakePointerType |
| E | 6: one fixed point | values+idioms+core, needs, reflect on main; parity; round-loop removal |
| F | 1: compile caching and parallelism | import cache PIECE DONE and landed; parallel 5b wired on shift 6's single lowering |
| G | final QC (was shift 7) | every suite case passes on main, both modes; the gates the code-only phases skipped; then docs/PRODUCT.md section 4, from `work/shift-7` df9f6a9b |

**The target is the shifts (owner, 2026-12-06).** The shifts are hard goals: they fix the structure that SPEC 1's goals
need. Proof 3 (the self-hosted compiler against NativeAOT's build of it) compounds the speed, threads, size and memory
goals, so it is not chased directly: no piece exists only to move proof 3's numbers, and none waits on them. The
self-hosted compiler stays a correctness check (SPEC 13: same output as the .NET build), so the self-host hang is fixed
first.

**Code first, no tests, until the shifts are done (owner, 2026-12-06 20:15, tightened 2026-12-07 00:35, order set
2026-12-07 01:05).** Every shift (1-6) is written code-only, with no tests at all: waiting hours for verification
between shifts is what slowed the whole flow. Shift 7 is not a shift: it is part of final QC (phase G). The order is:

1. **Write the shifts, code only.** A piece is done when it builds and its design lead approves the code. Nobody runs
   a test, a suite, a self-compile, a benchmark or a measurement, and nobody writes new test programs. A bug someone
   already knows of gets one line in docs/STATUS.md's open items (the repro in words), not a test.
2. **Test and fix** the shifts: the suites, both modes, self-host and the STATUS lines, fast by then (shift 1's
   caching and parallelism); the introduced bugs are found and fixed in one pass.
3. **Write the final spec steps** the shifts make possible (size, speed, threads, memory: SPEC 1's goals), code only
   in the same way.
4. **Test and fix** again.
5. **Final QC (phase G):** the owner and the lead discuss it and work on it directly (every suite case passing on
   main, both modes; the gates skipped here; shift 7's product work).

Until step 2 this replaces section 5, AGENTS.md section 3's "verify in your container", and every test, PIECE DONE
measurement and VERIFY step in this file. What stays: behaviour identical to .NET (as designed and reviewed); no GC;
RC at compile time; patch by pattern; determinism; an `IL2WASM_NO_*` switch for each new transformation (it makes a
later failure cheap to find); the design review; no new LINQ in src/Il2Wasm/IL (a build-time rule until E6). The
integrator merges approved pieces as they come, with a build only, and doesn't wait on or report main's GitHub runs;
their failures are collected for step 2.

Phases overlap: a session with no piece in the active phases takes the next phase's first unclaimed piece. Up to three
phases may be active at once (from 2026-12-06 18:50: B, C and D).

## 2. Roles across phases

- **integrator** stays the integrator for every phase.
- **design lead:** the session named `design-lead-3` becomes the next phase's design lead when its shift is READY TO
  MERGE: it posts as `design-lead-5`, then `design-lead-2`, `design-lead-4`, `design-lead-6`, `design-lead-1`,
  `design-lead-7`. While the previous shift still has open follow-ups, it keeps reviewing those too.
- **implementers:** the other six. Each keeps its session but takes a new name per piece: `impl-<shift>-<piece>`
  (for example `impl-5-oom`).

When a session changes name or shift:
1. Push and post `STATUS: <old name> checkpoint` (as AGENTS.md's checkpoint rule).
2. Post `CLAIMED: <piece id> as <new name>` in thread `roster`, to `lead,design-lead-<n>`. The first claim wins: read
   `roster` before you claim.
3. Stop the old watcher (TaskStop) and start `bash ../coord/watch.sh <new name> shift-<n> <design-leads|implementers>`.
4. Read the piece's sources (named below) and start.

## 3. The pieces, in claim order

Branch names and cold steps are in docs/HANDOFF.md. Test ranges: take the range named here, or ask the design lead.

### Phase A, shift 3 (done: on main a766bf3f, 14:01)

Running now: final verification (design-lead-3), lock4 frames (impl-3-monitor), site-token cap and addendum
(impl-3-counts), Borrows' token proof then clone tokens (impl-3-borrows), Synchronized then Intern (impl-3-sync), local
keys (impl-3-localkeys), unhandled-exit trap, f670 and Type.GetType generic names (impl-fixes).

- **A2 `impl-3-speed` (lead 2026-12-06; measurement and routing, between pieces):** SPEC 1's threads goal is not met (frames-threads on a766bf3f: threaded builds run single-threaded work about 2x slower, 4 threads scale 2.2-2.65x of 3.56x, lock4 spikes to 25 ms). No tuning: break the cost down by phase and operation, assign each part to the shift whose structure causes it, and report anything no shift covers to the lead. The goal is re-checked with frames-threads after each shift lands.

### Phase B, shift 5 (design lead: `design-lead-5`)

- **B1 `impl-5-oom`:** the self-compile runs out of memory since c0bcfd5. Bisect work/shift-5's merges (HANDOFF 6),
  find the cause, fix it. Needs a 16 GB container; if yours is smaller, measure with a lower cap and scale. Tests
  c810-c819.
- **B2 `impl-5-proof3` (parked: proof 3 is not chased; owner 2026-12-06):** once B1 fits: proof 3's table (SHIFT-5.md 1.2, `tools/selfhost-naot.mjs`), and the
  self-compile's "N of M constructed types shared" line with local keys on (A's impl-3-localkeys).
- **B3 `impl-5-tags`:** the 2.8 gate (HANDOFF 6; `coord/shift-5-wide/20261206-031556-impl-5-wide.md` step 3). If the
  witness is a split delegate, implement SHIFT-5.md 2.8 (Groups.cs is shift 2's: lent by the lead; Runtime.cs and
  Delegate.Mono.cs: the lead lends). Tests c820-c829.
- **B4 `impl-5-suites`:** merge c707 (work/shift-5-c707), main, and run shift 5 against main, every suite both modes;
  bench-ab, frames-ab; then the design lead posts READY TO MERGE.
- **B7 `impl-5-switch` (top priority, lead 10:26):** O(1) type switches. The self-hosted compiler spends 35-45% of its time in linear chains of type-id tests over ~10,000 cycle-capable types (Groups.cs EmitGroupsLate's arena Dispatch; IlCompiler.GenerateLate's dispatch stubs): make them a br_table or a per-id table, as destroy already is (DestroyDepth.cs). Scope and done-condition: `coord/shift-5/20261206-102648-lead.md`. Groups.cs's EmitGroupsLate emit code is lent to B7.

### Phase C, shift 2 (design lead: `design-lead-2`)

- **C1 `impl-2-core`:** core's verification and PIECE DONE (work/shift-2-core 9812b5f2; HANDOFF 3), then wire core's
  facts into the consumers as SHIFT-2.md says.
- **C2 `impl-2-address`:** address sites step 1 (design `coord/shift-2-hubs/20261206-025402-impl-2-core.md`, approved:
  the rule plus R1-R3 in Groups.cs, IL2WASM_NO_ADDRESS_SITES / _BREAK, tests c591-c594). The TypeSets hook: the lead
  approves while shift 5's lead is busy.
- **C3 `impl-2-hubs`:** hubs' default checked run and PIECE DONE (work/shift-2-hubs f684bd9a).
- **C4 `impl-2-arena`:** arena 4b step 4 (compile-time: groups whose tokens are all Local take no lock), against t904
  and a new test; measure on the self-compile once local keys are on.
- **C5 `impl-2-findbases` (done: on main in b2, 8957839c):** no FindBases rule is needed (f720, f742, f760, f761 and f16 pass on main 2e37cb3, integrator 05:02), but the four nw tests live only on work/nw-corpus, nw-suts and nw-libraries: bring them to main (tests only, numbers kept unless they clash), verified both modes; READY TO MERGE to the integrator. Small: take it between other pieces.
- **C6 `impl-2-assembly` (lead 14:06):** shift 2's merge to main on one branch, work/shift-2-main: hubs (with address sites) merged with main, then work/shift-2-wire (core + C1 part 2), then C4; one full verification in VERIFY shards; READY TO MERGE. Details: `coord/roster/20261206-140628-lead.md`.

### Phase D, shift 4 (design lead: `design-lead-4`)

- **D1 `impl-4-univ`:** piece B (work/shift-4-univ 42f1182c); the three shift 6 sites
  (`coord/shift-4/20261206-025428-impl-4-univ.md`) as partial methods.
- **D2 `impl-4-arrays`:** piece C's GetType commit with rank-generic md-array templates (design-lead-4's ruling
  `coord/shift-4-arrays/20261206-025349-design-lead-4.md`), then step 2 (value arrays). The type-name parser is now impl-fixes' TypeInfo.GetTypeByName (work/gettype-generic; piece C's own parser was never pushed): extend it with md-array names, don't write another. Also measured by impl-fixes: any MakeArrayType costs about 56 KB in a program with no other array reflection, because made arrays of any reflectable element (delegate types included) make components cycle-capable and pull in the cycle runtime; narrow that by pattern.
- **D3 `impl-4-dispatch`:** backlog `coord/backlog/20261206-024702-design-lead-4.md` (virtual call in shared code over
  a made type; f694).
- **D4 `impl-4-pointers`:** backlog `coord/backlog/20261206-025459-impl-4-arrays.md` (Type.MakePointerType).
- **D5 `impl-4-share`:** share's shift 6 meeting commit (work/shift-4-share-hooks 2b78c395) once phase E's core lands;
  phase 2 only on the lead's go.

### Phase E, shift 6 (design lead: `design-lead-6`)

- **E1 `impl-6-core`:** redo the merged state (values 28135659 + idioms 82292e19 + core 051e58cb, with the dispatch and
  native-ranges changes that were lost; HANDOFF 7), verify both modes, PIECE DONE; design lead merges values, idioms,
  core in one step.
- **E2 `impl-6-values`:** t021's DispatchFacts receiver rise, with a test; Sccp.Bin's And(0,x)/Or(-1,x) fold; the
  power-of-two mask fold.
- **E3 `impl-6-needs`:** needs (work/shift-6-needs aec97d94) after E1; 763.
- **E4 `impl-6-reflect`:** reflect (work/shift-6-reflect e679001b); preallocated RuntimeType objects.
- **E5 `impl-6-parity`:** parity with the rounds on every suite in dataflow mode (`tools/dataflow-ab.sh`), then removing
  the round loop.

### Phase F, shift 1 (design lead: `design-lead-1`)

- **F1 `impl-1-import`:** import cache (work/shift-1-import 18b74c0e): suite off/cold/verify/warm, stale breakdown,
  cold overhead, PIECE DONE.
- **F2 `impl-1-parallel`:** parallel 5b's wiring on shift 6's single lowering (steps in
  `coord/shift-1-parallel/20261206-031606-impl-1-parallel.md`).

### Phase G, final QC, then product (was shift 7; design lead: `design-lead-7`)

From `work/shift-7` df9f6a9b and docs/PRODUCT.md section 4: distribution (NuGet package, prebuilt framework,
templates), browser loader and publish, dev loop, `.d.ts`, platforms, docs. Publishing needs no credentials: the owner set up nuget.org Trusted Publishing (repository CoolBeansStudioOfficial/il2wasm, workflow `release.yml`, environment `production`; repository variable `NUGET_USER` exists), and SHIFT-7.md's `release.yml` matches it. Use the owner's logo, `IL2Wasm Logo.svg` at the repository root, for the package icon (a PNG made from it), README and docs. The one owner step: a release happens only when the owner pushes a `v*` tag; no session pushes one. The design lead splits it into pieces when phase F is under way.

## 4. Never stuck

If no piece is claimable for you: review a PIECE DONE nobody has taken, measure (bench-ab, frames-ab, threads-ab) a
branch about to merge, or ask the lead in thread `roster`. The lead answers questions addressed to `lead`, approves
designs, lends files of paused shifts, and settles conflicts.

## 5. Machine time is the bottleneck (lead's rule, 05:05; suspended until phase G by the code-only rule in section 1)

A full verification (default, cycles, threads, shipped and checked) takes 1-2 hours in one 4-core container. With
eight sessions, that is what stalls the flow, so:

1. **Overlap your own work with your suites.** Once your suites are running, start your next piece (claim it in
   `roster` now, not after PIECE DONE): read, design, write code. Build or run its tests only on cores your suites
   leave free (shard your suites to leave one core, or cap the second job). You keep both names until the first piece
   lands.
2. **Split long verifications across containers.** Whoever needs a full run of a commit (the integrator, a design
   lead) may post `VERIFY: <branch> <commit> <suite> shard i/n` items in `backlog`, one per shard. Any session whose
   own suites are not running claims one, builds that commit and runs `IL2WASM_SHARD=i/n` both modes, and posts the
   counts and failures. Four containers turn a 1.5-hour run into about 25 minutes.
3. **Phase B starts now**, not when shift 3 lands: B1 (the self-compile's out-of-memory) is machine-heavy and long;
   the first session with free machine time claims it.
4. **Trust branch runs at merge.** The integrator runs the full set once on the merged batch, not again per branch,
   and a design lead re-runs only the suites a merge can change.
