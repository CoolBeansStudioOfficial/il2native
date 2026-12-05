# il2wasm: the plan for the next lead (2026-12-05)

Read docs/STATUS.md first (state, owner rules, code map, workflows), then this file. It covers:

- the owner's direction for the next phase;
- how the work runs;
- every branch the 2026-12-05 fleet left;
- the six architectural shifts to fan out on;
- the web-framework groundwork;
- the correctness backlog.

docs/SPEC.md is binding. Edit it only with the owner's say-so.

## 1. The owner's direction

The goal is to fix the core problems at the root, quickly, with a wide fanout of agents, instead of many patchwork
fixes. On 2026-12-05 the owner stopped the whole fleet of about 28 cloud sessions to restructure it around this. Most
of those sessions were adding local proofs and special cases (four-step borrow paths, tree-store proofs, strict
groups, typed format holes, one-off size rules). Each gained a little; together they hid the structural causes.

The lead's job is to run the six shifts in section 4. Each shift gets a design first, then several implementers on
independent pieces. Correctness and the web groundwork continue alongside.

## 2. How the work runs (owner decisions, 2026-12-05)

**docs/AGENTS.md is the brief every session follows** (roles, rules, verification, the coordination channel on branch `coord`). The points below are its summary.

- **Where agents run:** cloud sessions on Opus, never the owner's desk.
- **Verification:** in the agent's own container. That means the full suites (default, `cycles`, `threads`), shipped
  and checked, plus `tools/bench-ab.mjs` and `tools/frames-ab.mjs` before and after for anything that can move speed.
  A push to `work/**` runs no GitHub CI.
- **Merging:** an integrator session merges finished branches into `work/integrate`, runs every suite in its
  container, rejects slowdowns, and fast-forwards main. A red main is fixed forward, never reverted.
- **GitHub (Free, about 20 jobs at once):** the full set (ci, bench, selfhost) on every push to main. Also what a
  container cannot do: `netwasm.yml`, which needs the win-x86 oracle, and the official `bench.yml` ratios, which need
  the same runner as the baseline in STATUS.
- **Commits:** unfinished commits start with "WIP:", so the integrator skips them. A session's report goes in its last
  commit message and in docs/STATUS.md, because nobody reads its final chat message.
- **Briefs:** each brief is self-contained, because cloud sessions cannot see the desk. Give the toolchain setup
  (.NET 11 preview via dotnet-install.sh, Node 24, `dotnet build il2wasm.sln -c Release`,
  `node tools/build-corelib.mjs`), the owner rules, the branch name, and the files the session owns.

## 3. What the fleet left (branches on origin)

Main is still 3985bde5. Nothing from 2026-12-05 has been merged.

### 3.1 Ready to merge: `work/integrate`

Main plus brotli, heapcheck-flake, finalizer-identity (with the owner-approved SPEC 4.4 edit: the finalizer thread is
1, main is 2), port-a/b/c/d (231 of 233 old conformance programs ported, 24 parked in PendingPrograms), nw-gcroots, the
ci.yml change (no CI on work/** pushes), and two fixes found while integrating (a7092221 returned addresses get a
keeper; 2bb149ba the host writes output whole).

Its container run was cut off by the stop, so it has not been verified. Verify it first and then fast-forward main. A
GitHub run (47565737327) was dispatched on an earlier commit of it.

### 3.2 Finished or nearly finished correctness and features: merge after verification

| Branch | What it holds |
|---|---|
| `work/dynamic-reflection` | f448, f460, f463, t487 and f501 pass: dynamic indexing ([DefaultMember]), Assembly.GetTypes, Linq.Expressions from source, by-ref delegate thunks, objects made without a constructor, and finalizer values not handed over in a callee. Contains port-a/b. |
| `work/frames-firstchance` | AppDomain.FirstChanceException (f546), frame methods (Lower/FrameMethods.cs), trace frame names as .NET writes them. Contains port-c. |
| `work/groups-arrays` | Cycle groups: a grown list's items go to its new array, multi-dimensional arrays are members, cut pairs are checked. Contains port-d. |
| `work/uaf-spans` | Spans and refs into a collection's storage keep the old storage; array copies of shared references go through the place locks; replaceable chains are reloaded. |
| `work/nw-corpus` | Plan.FindBases fix (span locals), GetObjectValue copies boxed structs, CoreCLR's Unix ANSI marshalling and field marshalling errors, the merge-oracle path fix. The last commit is WIP (STATUS). |
| `work/nw-libraries` | System.Text.Json and Http.Json property names fixed (Plan: a value is never released before its block makes it), attribute-named types keep their DynamicallyAccessedMembers, merge-oracle fails on 0 records, compile timeout. Findings in its STATUS commit. |
| `work/nw-suts` | Plan: a byref-like local's base must reach the read; a value made later in a block is not a keep of an earlier node (ImageSharp's ArrayPool failure). The last commit is WIP (a switch). The ImageSharp lossless WebP NullReferenceException is still open (passes with IL2WASM_NO_IR_INLINE=1 or NO_SCCP=1). |
| `work/nw-extract` | 27 more NetWasm cases extracted (RuntimeJit corpus, complexity fixtures, emitted-IL fixtures); importer fixes for ldfld on static fields and open instance delegates. |
| `work/linux-ci` | The framework is the same bytes on Linux and Windows; IL tests, cycles and threads on ubuntu-latest; a cross-OS determinism job. Important now that verification runs in Linux containers. |
| `work/docs-polish` | Docs and tool headers checked against the code; UPSTREAM.md regenerated; README quick start verified in a fresh Linux container. |
| `work/proof4` | Self-hosting as a product: NuGet restore without .NET (host/nuget.mjs), project build without MSBuild (host/project.mjs, build.mjs), a sample with packages, docs/SELFHOST-PROJECT.md. Notes an open miscompile in GroupBuilder (IL2WASM_NO_CTOR_INIT=1 works around it). |
| `work/proof5` | The Godot game on the IL front end with stock Godot 4.7.2's web export. The owner says this is low priority: it is a plan for using the tool, not something the tool depends on. |

Overlaps: several branches carry the same port commits; they merge cleanly through `work/integrate`. Plan.FindBases
was fixed separately on nw-corpus, nw-suts and nw-libraries. Merge them one at a time, keep every test, and check that
the combined rule still holds.

### 3.3 Web-framework groundwork: continue (section 5)

| Branch | What it holds |
|---|---|
| `work/web-eventloop` (contained in web-http) | A module with one thread driven by the host's event loop on a page's main thread; the one-thread pool as ThreadPool.Wasi/Browser; a page host and a Chromium check; host/README.md protocol. |
| `work/web-http` | HttpClient and ClientWebSocket on every host: System.Net.Http and System.Net.WebSockets.Client built from source (their browser builds, upstream managed code unchanged), with JavaScript interop replaced by il2wasm imports. Open item: page-thread completions through the export-driven path. |
| `work/boundary-cost` | A boundary micro-benchmark against NativeAOT-LLVM (tools/boundary) and cheaper crossings: pinned LPWStr, UTF-8 on the stack, SuppressFinalize as a header bit, an unrolled finalizer swap. Numbers in docs/SPEED.md's boundary section. |
| web-bindings | Never pushed. Restart from docs/WEB-BINDINGS.md, the design the owner approved. |

### 3.4 Patchwork superseded by the shifts: read for findings, do not merge as is

| Branch | Read it for | Feeds shift |
|---|---|---|
| `work/speed-churn` | Exact release ranges, CopyThis, four-step borrow paths, plain stores into struct-array elements; SPEED.md's churn and strings medians by phase | 2, 3 |
| `work/speed-dispatch` | Strict groups, preinitialized comparer statics devirtualized, arguments inlined, null-split inlining; the dictionary, enumeration and shapes findings | 2, 6 |
| `work/speed-tree` | Tree-store builder proofs, TypeSets alias narrowing; the finding that the bench's tree cost is allocation, and that cycle-capable trees fall to the arena (3–5x slower) | 2, 3 |
| `work/speed-threads` | Four-step borrows for leaf values, plain counts inline | 3 |
| `work/rc-elision` | Unwinding only what a throw finds held, casts forward their counts, destroy effects from exact element sets | 2 |
| `work/size-code` | Back-end passes: branch tidy, null locals, shared dispatch cases, copy coalescing, sinking, shared unwind functions. docs/SIZE-CODE.md has the measurements; bench code went 460 to about 405 KB | 6 (the passes themselves may be worth keeping: verify) |
| `work/size-hello` | hello 220,088 to 88,754 B: Utf8Encoder message, getenv, a stackalloc-after-catch correctness fix (3bfa9a1e: merge that one regardless), the UTF-8 decoder idiom, typed format holes. SIZE-HELLO.md: the self-sustaining formatting cycle | 6 |
| `work/selfhost-perf` | WIP: a NativeAOT-LLVM wasm build of il2wasm (tools/selfhost-naot) and a three-way time and memory comparison tool. Never run to completion | 5 |
| compile-time, leaks | Never pushed; nothing to read | 1, 5 |

Correctness fixes inside these branches must not be lost when the patchwork is dropped. Known ones: size-hello's
3bfa9a1e, and speed-churn's b456784e (counted frees in leak-checked builds). Look for others.

### 3.5 Older branches, not from this fleet

`claude/churn-phases`, `claude/compile-speed`, `claude/csc-lv` (CsvHelper probe; MakeGenericType answered at compile
time; CustomAttributeData), `claude/nw-sidemodule` (superseded by brotli). These are 4–6 days behind main. Check
`claude/csc-lv` for work worth keeping.

## 4. The six architectural shifts

For each shift, start one design lead. Its first deliverable, within about 90 minutes, is `docs/design/<SHIFT>.md`:

- the problem, measured;
- the design;
- the interfaces;
- the migration plan;
- 3–5 independent pieces with the files each owns and how each is tested;
- the risks.

Then start one implementer per piece. The memory-model rules hold throughout: docs/MEMORY-IR.md section 11 (no partial
drop, the drop check all-or-nothing, the 8-step owner-chain search stays), no GC, no deferred frees, no run-time cycle
walk beyond what exists, reference counting decided at compile time, behaviour identical to .NET, and deterministic
bytes.

### Shift 1: compile time, per-assembly compilation and caching

- **Now:** every build compiles the program together with all the framework code it reaches, from scratch. Building
  il2wasm itself takes 7–20 minutes and 8–14 GB; NativeAOT-LLVM builds the same project in 80 s.
- **Target:** analyse and lower CoreLib and the stock libraries once, cache the result, and do per build only the
  whole-program work that depends on the program (reachability, the ownership plan across the boundary,
  devirtualization). Lower in parallel. The developer loop of the owner's web framework depends on this.
- **Pieces:** the cache format and its invalidation; splitting passes into per-assembly and whole-program;
  parallel lowering; measurement on hello, bench, the self-build and a package probe.

### Shift 2: one ownership and uniqueness inference

- **Now:** the share of reference-count operations removed stalls at 53–57% against Lobster's 95% (the owner's target:
  as near 100% as possible). Gains since have come from a dozen local proofs (section 3.4). Types that could form
  cycles fall back to the arena.
- **Target:** one field-level ownership, uniqueness and acyclicity inference that every pass uses, replacing the local
  proofs. The patchwork branches give its requirements.
- **Pieces:** the inference core; then porting each existing proof onto it and measuring its share
  (`IL2WASM_MEM_NAIVE=1` is the baseline); the acyclicity side, so cycle-capable types leave the arena.

### Shift 3: threads, the shared-heap protocol

- **Now:** at 4–8 threads, frames spike to 19–60 ms on the 4-core runner; a tree replace is 10x NativeAOT's and a
  build 3.7x. The cost is in part lists and group locks.
- **Target:** a statically proven ownership handoff between threads, so objects one thread owns pay nothing for the
  shared protocol, plus a cheaper protocol for objects that really are shared. The owner's rule: threads slower than no
  threads are useless.
- **Pieces:** the escape and handoff proof; the cheaper protocol; the frames-threads benchmarks.

### Shift 4: generics, full shared code

- **Now:** a value-type argument not known at compile time (MakeGenericType with a struct), arrays of non-canonical
  structs, and arrays above rank one throw PlatformNotSupportedException (docs/IL-FRONTEND.md section 4). That breaks
  "every project compiles". Exact instances keep their own code instead of sharing the template's.
- **Target:** NativeAOT's universal canonical form, plus exact instances sharing code with the template. This also
  helps size.

### Shift 5: the self-hosted compiler's memory and speed against NativeAOT

- **Now:** no comparison with NativeAOT-LLVM's build of il2wasm exists (SPEC proof 3). The self-hosted compiler keeps
  every round's objects until exit, because the rounds and the type system sit in one cycle group. Narrowing value
  sources alone cannot split that group; typed edges are the lead. Large programs (f69) exhaust 4 GiB. GitHub's
  selfhost.yml ran for hours.
- **Target:** finish selfhost-perf's measurement; split the group statically, or free each round at its end; fix the
  workflow.

### Shift 6: size, trimming dataflow ported from NativeAOT

- **Now:** hello world shrinks one rule at a time (88.8 KB on size-hello; NetWasm's is 28 KB). A closed formatting web
  (string.Format → IFormattable.ToString → FormatInt32Slow → … → ThrowNegative) holds most of it.
- **Target:** port ILLink's and NativeAOT's whole-program dataflow (generic instantiation, devirtualization,
  DynamicallyAccessedMembers) under their MIT licence, so whole closed webs fall out at once. Keep behaviour exactly as
  .NET's, including error paths.

## 5. The web framework (the owner's next project, a separate repository)

Pipeline: W3C WebIDL → Weedle → a C# bindings generator → a C# Web API package → il2wasm → module ↔ glue ↔ browser.

The Web API package and il2wasm stay separate. il2wasm holds no WebIDL and no web knowledge. What il2wasm owes the
framework:

1. **The binding stage**, as designed in docs/WEB-BINDINGS.md (approved). Declarations are target-neutral; a
   replaceable binding backend connects them, today a JS glue backend that generates one file holding only the reached
   imports, later a native backend.
2. **The page-thread event loop** (work/web-eventloop, done in its first form).
3. **Browser HTTP and WebSockets** (work/web-http).
4. **Cheap boundary crossings** (work/boundary-cost).

## 6. Correctness backlog

- **NetWasm:** about 22 real failures of 470, besides the three that differ only by finalizer timing (allowed). Open:
  - ImageSharp lossless WebP and SimdCodecs (exit 3);
  - crypto answers (AesGcm.IsSupported, CryptoConfig names);
  - HttpModern needs libzstd as a side module (build it like brotli);
  - compile timeouts on large library cases;
  - the merged linux-x64 oracle (first real merge after the merge-oracle fix).
- **Findings for the owner** (not compiler bugs):
  - XmlSerializer in reflection-only mode behaves the same under .NET;
  - raw sockets throw PlatformNotSupportedException, which SPEC 9 allows;
  - IsDynamicCodeSupported is false, as under NativeAOT;
  - FormattedClass needs Windows-only marshalling;
  - ImageSharp's `webp lossy` line depends on the hardware: il2wasm prints what .NET prints with hardware intrinsics
    off.
- **PendingPrograms:** 24 parked old-suite programs, each with its cause.

## 7. First steps for the lead (the lead is the owner's coordinating session itself: a cloud lead cannot start sessions)

1. Start the integrator: verify `work/integrate` in a container and fast-forward main. Then merge the section 3.2
   branches one by one, plus the correctness fixes listed in section 3.4.
2. Start the six design leads (section 4) at once. Point each at its section 3.4 branches for findings.
3. Restart web-bindings from docs/WEB-BINDINGS.md, and continue web-http's page-thread completions.
4. When a design lands, start its implementers, one per piece, each owning its files.
5. Keep docs/STATUS.md current after every merge to main.

## 8. Coordinator notes (standing owner decisions not written elsewhere)

These were kept in the previous coordinator's local notes and are recorded here for the lead in the cloud. docs/STATUS.md's
"Rules the owner set" section still applies in full.

- **Keep going.** Work through the spec without stopping after each feature, until the spec is met. Stop early only
  for an owner decision or an action that needs permission.
- **What "beat NativeAOT" means:** compare against NativeAOT-LLVM's WebAssembly build in the same engine, never the
  native exe. All output must be faster, smaller and use less memory, with no frame spikes. Steer by frame times
  (tools/frames.mjs), not by the self-hosted compiler alone.
- **Reference-count removal:** aim for as near 100% as possible (95% is only Lobster's figure). Finish ownership
  before tuning the runtime. When asked whether the target is met, answer yes or no first.
- **NetWasm bar:** every case passes. The only exception is a difference in finalizer timing. Never call a failure
  acceptable.
- **Size:** the goal is below NetWasm's hello world (28,383 B raw). Never shrink a default (stack size, memory limits)
  to hit a number; find the structural fix. Don't spend days on a lever worth a few KB, and don't lose compile time
  for size.
- **Compile time and RAM are first-class.** Cap big builds, and form a hypothesis before running an experiment.
- **Quality first:** fix wrong behaviour before building new subsystems. In a merged cycle group, use a static fix,
  never a partial drop.
- **Memory-model rulings (2026-11-23):**
  - the call hand-off rule;
  - cycles: measure, then decide;
  - finalizers run inline, with the finalizer thread's identity emulated (now the .NET 11 ids: finalizer 1, main 2).
- **System.Console** stays stock IL; its write path is lowered by an IL pattern rule.
- **Agents:** use Opus, and run every agent as a cloud session. Briefs are self-contained, because a cloud session
  sees only the repository: the task, the files it owns, `work/<task>`, the toolchain setup, the owner rules, verifying
  in the container, "WIP:" for unfinished commits, and the report in the commit message and STATUS. Cloud sessions
  send nothing back when they finish; read their branches.
- **Git:** never force-push another session's branch. `backup/*` branches hold commits that existed only on the old
  desk: `backup/csc-lv-ff339ba5` (a checked-mode use-after-free fix, on top of `claude/csc-lv`) and
  `backup/speed-dispatch-8f68d299` (the original WIP of speed-dispatch, before that session split it into commits).
