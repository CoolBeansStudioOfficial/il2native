# IL2Native against NativeAOT and NetWasm: what is novel, what is a mistake

2026-12-15. Sources: dotnet/runtime `main` and the installed ILCompiler 11.0.0 package (NativeAOT); NetWasm's public
repository and docs at github.com/zion-sati/NetWasm (0.17); this repository's code, SPEC.md, MIDDLE-END-REARCH.md,
MIDDLE-END-PLAN.md, MIDDLE-END-PROFILE.md. Numbers for IL2Native are f449 (about 18,000 bodies compiled): 6.3 s wall on
8 cores, 18.8 s on one thread, about 30 s CPU on one thread, about 9 GB allocated. NativeAOT: 1.57 s wall, same machine.

## 1. How the three compilers are built

| | NativeAOT (ilc) | NetWasm | IL2Native today |
|---|---|---|---|
| Whole-program pre-pass | IL scanner: one linear pass per method, no evaluation stack, no IR, records dependencies only | Reachability rebuilt after each round of reductions until the program stops growing | Engine: SSA import, then constant propagation per method inside a Jacobi fixed point (about 2.5 evaluations per method; 115,768 processings, 50,990 redone) |
| Facts handed to codegen | A few frozen sets: constructed types, sealed, implementers, vtable slots, dictionary layouts, preinitialised statics | Dispatch targets, allocated types (reused between rounds since 0.16.1) | The engine's cells, then recomputed in specialise, type sets, site tokens and lowering's request loop |
| Times a body is compiled | Once | Not documented | Imported 2–3 times; planned about 1.7 times at about 44 walks; about 55 low-pass walks |
| Interprocedural optimisation | Inlining only (100 IL bytes, depth 20) | Inlining, argument specialisation, escape analysis and scalar replacement | Constant propagation into import, pure-call evaluation, type sets, ownership, groups, thread escape, two inliners |
| Generics | Shared canonical body for reference types | Every instantiation compiled | Every instantiation compiled; 11,723 bodies then found identical and forwarded |
| Compiler's own IR | None: RyuJIT imports IL directly | Not documented | Two (flat high IR, object-graph low IR) plus a third copy as a WASM module |
| Memory during compile | JIT IR in a native per-method arena, freed after each method | 11–16 GiB on a large app | About 9 GB of managed allocation |
| Memory model of the output | Moving generational GC | One of four linked collectors in linear memory | No GC: ownership, borrows, cycle groups |
| Parallelism | Serial marking; method batches in parallel; determinism by one sort before emission | Some analyses on all cores since 0.16.1 | Pooled phases with results replayed in fixed order on the compile thread; several serial whole-program stages |
| Published compile speed | 1.57 s here; 40–57 s for crossgen2 | 13.8–19.2 s for a 6.6 MB module; 34–62 s with Binaryen | 6.3 s |

Two things follow. First, NetWasm is not a compile-speed bar: it has the same expensive shape we do (iterated
whole-program analysis, full monomorphisation, escape analysis) and is slower than we are. NativeAOT is the bar, and it is
fast because of what it refuses to compute. Second, the 1.57 s is x64 code from RyuJIT with shared generics; NativeAOT's
own route to WebAssembly (NativeAOT-LLVM, then emcc at -O3) is a different and much slower pipeline. The target stands,
but it is a target against a compiler doing less work per program, not the same work faster.

Per body, ilc's own cost model is about 0.2 ms for a small method. We spend about 1.7 ms of CPU per body. Reaching
1.57 s on 8 cores needs about 10 s of total CPU: roughly 0.5 ms per body at today's body count, or fewer bodies.

## 2. Novel: what IL2Native does that neither competitor does, and must keep

1. **No garbage collector.** Single owner with borrows, owned and lent signature variants, cycle groups with owner-chain
   proofs, static thread escape, finalizers run inline (SPEC 5, 6). Neither competitor attempts this; NetWasm ships a
   collector and NativeAOT a full GC. This is the product. Its irreducible cost is one whole-program solve over method
   summaries and one ownership plan per body. What it costs today is more than that, for reasons listed in section 3
   (flows rebuilt per analysis, the plan rebuilt 1.7 times per job, prototypes planned and thrown away), not because
   the model needs it.
2. **Exact generic instantiations with no runtime lookups** (SPEC 2.1, 3). NetWasm does the same; NativeAOT shares
   code and pays at run time. Keep. The cost is the number of bodies, and the answer is to know before compiling which
   instantiations will be identical, not to compile all of them and merge afterwards.
3. **Whole-program value knowledge feeding code generation**: constants and exact types known across calls, code that
   cannot run never imported, pure calls evaluated at compile time (SPEC 7). NativeAOT has only preinitialised statics.
   The capability is novel and is part of why output can be smaller and faster. The mechanism that delivers it today
   is in section 3.
4. **Byte-identical output per compiler version** (SPEC 8). NativeAOT gets the same property; see section 3 for how.
5. **No runtime, own CoreLib, the size bar** (SPEC 11). Shared with NetWasm in approach.

## 3. Mistakes: divergences that buy nothing the product promises

Each is a place where the norm is right and we differ by accident or history.

1. **Iterating whole method solves to a fixed point.** ilc processes every node once on a monotone worklist with
   conditional edges; nothing is re-analysed. Our engine re-runs a full constant-propagation solve of a method when any
   input changes: 69,650 solves for about 33,000 methods, reflection flow nodes reprocessed 25–34 times, slot-use nodes
   about 16 times. The value knowledge of section 2.3 does not require this shape. It can be had from a once-per-method
   scan that records dependencies and a summary, followed by one propagation over call-graph components.
2. **Computing the same fact in several stages.** Constant propagation in the engine and again in specialise (all
   19,664 specialise solves reproduced an answer the engine already had; since ME-S1 specialise takes the engine's last
   evaluation and solves 1). Reflection flow resolved three times.
   Constructed types and receivers computed three times (engine cells, type sets, site tokens). Lowering's needs
   declared in the engine, then rediscovered by lowering's own request/dispatch fixed point. May-throw computed about
   three times in the middle end and again in the back end. SPEC 2.1 already calls a second copy a defect.
3. **Importing a body more than once.** Twice for every method, three times for variants, with nine or more walks per
   import. SPEC 2.1 says exactly once. (Since ME-S1: 1,664 of 19,665 methods on f449 are imported a second time, those
   whose decisions change the body; variants read the kept body.)
4. **Doing work and then discovering it was unnecessary.** 11,723 function bodies compiled and then forwarded as
   identical (ME-S1 measured 11,714; only 2,965 of them are lowered from IL, about 5% of lowering's CPU); 9,031 share stubs made after the fact; about 3,500 functions optimised and then dropped; inline
   prototypes cloned, planned, stripped and re-planned at each call site; 31,268 plan builds for 17,991 jobs.
5. **An optimiser organised as many passes over an object graph.** About 55 block walks per function in the low
   passes; forwards and merge three times, share constants twice, frame slots twice, count pairs twice, checks twice,
   the inliner three times; dominators rebuilt per pass; a Node object per operation on the managed heap. RyuJIT does
   comparable work in a per-method arena with analyses built once mid-pipeline. Having our own IR is forced (no JIT can
   be borrowed for a GC-free WASM or LLVM target, and the compiler must self-host). Its shape is not.
6. **WebAssembly in the middle end.** The low IR's operations are WASM's instruction set, its builder is WASM's
   structured control flow, function lowering emits stack-pointer and memory.fill code, and several middle-end passes
   exist because of V8's behaviour. The back end then copies the whole module into a second object model and runs its
   own optimiser twice over. This blocks the LLVM back end and doubles work.
7. **Restarting the whole compile.** A late discovery of threads, generations or frames throws and re-runs scan
   through lowering, steered by mutable statics. SPEC 2.1 forbids both. ilc handles a failing method by giving it a
   throwing body and never restarts anything.
8. **Determinism by serialising.** We obtain identical bytes by replaying results on one thread in a fixed order and by
   creating functions in a fixed order, which is the source of most serial stretches. ilc compiles in any order from
   inputs frozen beforehand and sorts once before emission.
9. **Verifying in the shipping path.** The low verifier is always on in emit and the WASM validator runs before and
   after optimisation; the verifier was measured at 22.8 % of the back end. A verifier belongs in a checked build.
   (Since ME-S1 both run only in a checked build or under IL2NATIVE_VALIDATE; f449's back end at one worker 1,951 ->
   1,596 ms.)
10. **Switches the spec says do not exist**: IL2NATIVE_MEM_NAIVE, IL2NATIVE_IL_NO_OPT, IL2NATIVE_PARALLEL_FROM,
    RcFastPaths modes, WasmOptions.Optimize.
11. **Reflection analysis on every method.** ilc runs its reflection dataflow only on methods flagged as touching
    annotated or interesting members; we build flow nodes broadly and reprocess them.
12. **Plugins by running scan and solve a second time** on a separate compiler and converting bodies back to the old
    Node form.

## 4. Not yet decidable without a measurement

1. **How much the engine's interprocedural constants actually buy.** Output size and run time of the closed set with
   the engine's value facts limited to what an ilc-style scan gives (constructed types, sealed, implementers,
   preinitialised statics). If the gain is small, item 3 of section 2 shrinks to a much cheaper analysis.
2. **Two inliners** (high IR before the plan, low IR after). One may be subsumed by the other.
3. **Share constants.** It recovers size lost to exact generics; if identical instantiations are found before
   compilation, some of it may be unnecessary.
4. **Body count.** How many of the 18,000 bodies are instantiations that end up byte-identical, i.e. how far "decide
   before compiling" can cut work without sharing code at run time.

## 5. What the comparison implies for the middle end

The shape that keeps section 2 and removes section 3:

- One scan per method, in the manner of ilc's scanner but producing a summary as well as dependencies; reachability as
  a monotone worklist; value and memory-model facts solved once over call-graph components from the summaries; then
  frozen. No stage after the freeze discovers a new need.
- One trip per body after the freeze: import once (directed by the frozen facts), plan ownership once, optimise in a
  small fixed number of walks on a flat, arena-allocated IR with analyses built once, lower to a target-neutral low IR,
  hand to the back end. Nothing kept per body afterwards except its code and relocations.
- Instantiations that will be identical are recognised before any of them is compiled.
- Any order of compilation; one sort before emission for determinism.
- The low IR carries nothing of WebAssembly; the WASM and LLVM back ends are peers below it.
- Verification, restarts, and switches leave the shipping path.

This is SPEC 2.1 as written. The code has drifted from it; the comparison says the spec was right.
