# The IL front end: a map of the compiler

How the compiler in `src/Il2Wasm/IL` is laid out and how a compile runs. The design is docs/SPEC.md (sections 1, 2, 9
and 12) and docs/MEMORY-IR.md; this is the map from those to the files. The current state and the checks are in
docs/STATUS.md.

## 1. The shape

A compile is `Il2WasmCompiler.Compile(CompileOptions)` (`Il2WasmCompiler.cs`): it loads the program's assemblies and
the framework (`tools/build-corelib.mjs` builds the framework directory: docs/CORELIB.md) into an `IlContext`
(`Types/IlContext.cs`, over NativeAOT's type system in `TypeSystem/`, MIT, see its README), loads the plugins, and calls
`IlCompiler.Compile` (`Lower/IlCompiler.cs`), which roots the entry point and the
`[UnmanagedCallersOnly(EntryPoint = ...)]` exports and runs the plugins (docs/PLUGINS.md). The result is the module's
bytes, diagnostics, a source map and the files a host needs beside the module. `src/Il2Wasm.Cli` is the command line over this call.

| Directory | What it holds |
|---|---|
| `TypeSystem/` | NativeAOT's type system and IL reader, with il2wasm's changes. |
| `Types/` | `IlContext`: the loaded assemblies, the object header (count, type id, hash code: 12 bytes), and the switches the type system reads. |
| `Ir/` | The importer from IL to the SSA IR (`Importer.cs`, `Ir.cs`) and the passes over it: constant folding and branch threading, if-conversion, devirtualization (`GuardedDevirt.cs`), the inliner (`Inline.cs`), the naive ownership plan (`Ownership.cs`), pinning, box folds, bounds facts. |
| `Reach/` | Whole-program facts: type flow (`TypeFlow.cs`, after ILLink's and NativeAOT's dataflow), constant propagation (`Sccp.cs`), non-null returns, pure calls evaluated at compile time, ILLink substitutions and feature switches, the compile-time folding of resource strings, and the import cache. `RoundFacts.cs` is what one round hands the next. |
| `Memory/` | The memory model (docs/MEMORY-IR.md): `Summary.cs` per-method summaries, `Solver.cs` the whole-program fixed point, `Signatures.cs` ownership signatures and the call rule, `Threads.cs` thread escape, `Groups.cs` cycle groups, `Idioms.cs` the idiom rules (docs/IDIOMS.md), `Plan.cs` places the retains and releases, `Canon.cs` re-plans after inlining, `Verify.cs` checks the plan. |
| `Lower/` | Lowering to WASM: `IlCompiler.cs` and `Phases.cs` (the compile, its rounds and phases), `FunctionLowering*.cs` (a method's plan to WASM), and the generated parts: dispatch, delegates, finalizers, statics, exports, reflection records, attributes, marshalling, native libraries, the module's sections, debug info. `Preinit/` interprets static constructors at compile time (docs/PREINIT.md). |
| `Plugins/` | The plugin interface (docs/PLUGINS.md). |

Below the IL compiler, `src/Il2Wasm/Wasm` is the back end: the instruction list (`WasmModule`, `Emitter`), its passes
(peephole, inlining, local and frame slot allocation, counts' fast paths, load and null-check elimination), the encoder
and the validator. It knows nothing of IL. `src/Il2Wasm/Upstream` is the runtime and the core library's changes
(docs/UPSTREAM.md).

## 2. How a compile runs

By default `IlCompiler.CompileDataflow` (`Lower/Dependencies.cs`) reaches the whole program once with the dataflow engine
(`Reach/Dataflow/`, docs/design/SHIFT-6.md): every method, constructed type, slot use and lowering need is a node, every
fact a cell that only descends, and the engine runs to its fixed point. The reach, solve and lower phases below then run
once over its final facts, read-only; the memory plan's helpers and anything lowering imports late are roots the engine
resumes from (SHIFT-6.md 2.5). `IL2WASM_DATAFLOW_CHECK=1|log` checks lowering's requests and the sources' monotonicity
against the fixed point, `IL2WASM_DATAFLOW_TRACE=1` prints its runs, `IL2WASM_DATAFLOW_GRAPH=file` writes its graph.

`IL2WASM_NO_DATAFLOW=1` keeps the round loop instead, until the testing step has compared the two (then it goes,
SHIFT-6.md 4.1 step 4): `IlCompiler.Compile` makes rounds over the whole program. Each round reaches the program with
what the round before proved of it (constant arguments and returns, type flow, which fields hold what), and stops when nothing more is proved;
the last round's module is the one encoded. By default there are at most 8 rounds (`IL2WASM_IL_ROUNDS`, in
`Reach/RoundFacts.cs`) and a few more when the last solve was too optimistic (`Solver.NeedsAnotherRound`). Passes that
only shape the encoded module run in the last round alone (`PlanContext.FinalRound`). `IL2WASM_IL_WORKLIST=1` replaces
the rounds by one monotone worklist (`Lower/Worklist.cs`), and `IL2WASM_IL_SOLVE_ROUNDS=1|2` makes the early rounds
solve-only; both are experiments. `IL2WASM_IL_ROUNDS_TRACE=1` prints each round.

A round has three phases (`Lower/IlCompiler.cs`, with `ImportMethod` and `PlanMethod` in `Lower/Phases.cs`;
docs/MEMORY-IR.md 1.2):

1. **Reach** (`ReachPhase`). From the roots, every reachable method is imported (`ImportMethod`: IL to the SSA IR, the
   constant propagation, the import's facts) and summarized. Nothing is lowered. Intrinsics, P/Invokes and
   runtime-implemented methods have no import.
2. **Solve** (`SolvePhase`). `Memory/Solver.cs` computes the program's solution: ownership signatures, thread escape,
   cycle groups, which stores are inside a group.
3. **Lower** (`LowerPhase`). Starting from main and the exports, each method is planned (`PlanMethod`: `Plan.Build`,
   then the IR inliner with `Canon` after each step, `RedundantLoads`, `Verify`) and lowered with the body the reach
   phase imported. The queue then drains the generated parts and what they reach (dispatch, destroy functions,
   reflection records, delegate thunks, attributes) until nothing new is asked for. What lowering asks for that the IR
   does not show is recorded in `Lower/Need.cs` and seeds the next round.

After the last round, `Emit` generates the late parts (type tables, finalizers, preinitialized statics, plugin
sections), lays out memory, adds the module's custom sections (`Lower/Sections.cs`), encodes with the back end's
passes, validates, and adds the debug sections. The module bytes are the same on every run and machine (SPEC 7).

## 3. Switches

Environment variables the compiler reads. The ones that change behaviour are measurement aids only.

| Variable | Effect |
|---|---|
| `IL2WASM_MEM_NAIVE=1` | The naive ownership plan (`Ir/Ownership.cs`) instead of the planner: the baseline the removal share is measured against. Not shipped. |
| `IL2WASM_NO_IR_INLINE=1` | No IR inliner. |
| `IL2WASM_VERIFY=1` | The pairing verifier (always on in a Debug build of the compiler). |
| `IL2WASM_IL_CHECKED=1` | The checked build (`Lower/Checks.cs`); read by the test harness, the compiler's switch is `CompileOptions.Checked`. |
| `IL2WASM_NO_CANONICAL=1` | No shared canonical generics (section 4). |
| `IL2WASM_IL_NO_OPT=1` | Skip the back end's passes. |
| `IL2WASM_IL_BODY=name` | Print the WASM bodies of the functions whose name contains `name`. |
| `IL2WASM_NO_DATAFLOW=1` | The round loop instead of the dataflow engine (section 2). |
| `IL2WASM_IL_ROUNDS`, `IL2WASM_IL_ROUNDS_TRACE`, `IL2WASM_IL_WORKLIST`, `IL2WASM_IL_SOLVE_ROUNDS` | The round loop, as in section 2 (with `IL2WASM_NO_DATAFLOW=1`). |
| `IL2WASM_PREINIT_ONLY=text` | Preinitialize only the types whose name contains `text` (docs/PREINIT.md). |

Each Memory pass has its own `IL2WASM_NO_*` switch, named where the pass is (`Memory/Signatures.cs`,
`Memory/Groups.cs`, `Memory/Pipeline.cs`).

## 4. Shared canonical generics (`__Canon`)

A generic type or method made at run time over reference-type arguments the compiler cannot know (`MakeGenericType`,
`MakeGenericMethod` over a type found by name or a flow the analysis does not follow) runs on shared code, ported from
NativeAOT (ILCompiler, MIT). `IL2WASM_NO_CANONICAL=1` turns it off (`IlContext.CanonEnabled`); with no template made, the
output is byte-identical to the switch off (hello, bench).

**Scheme.**
- *Template*: the instance over `__Canon` (`Repo<__Canon>`), compiled as an ordinary constructed type. A partly canonical
  form (`Dictionary<__Canon,int>`) has at least one `__Canon` and concrete other arguments; shared generic structs likewise.
- *Exact ids*: a class template has a hidden 4-byte word after its fields holding the exact type id
  (`IlContext.HiddenIdOffset`); the header id is the template, so dispatch, destroy and static casts need no per-instance
  tables. `rt.exact_tid(obj)` reads the exact id. Ids at or above the static count are dynamic
  (`src/Il2Wasm/Upstream/System.Private.CoreLib/Boundary/DynTypes.cs`).
- *Records*: one per (definition, arguments), interned, in raw memory; the program own instance is preferred. The
  `CanonInfo` blob lists the templates and, per definition, a type-expression spec (type parameter, constant id, instance,
  array, method parameter) for base and interfaces. The table functions `rt.type_<kind>_by_id` fall back to `DynTypes.Entry`
  for dynamic ids.
- *Lookups*: type-dependent operations in shared code (`typeof`, cast, `isinst`, `newobj`, `newarr`, statics, generic
  calls) carry a runtime-determined form (`RdRegistry`, `Node.I`) and evaluate its expression over the exact instance
  (`DynTypes.Lookup`, `LookupOn` in static methods, `LookupGM` for generic methods and structs). They are made once at
  method entry (`PrepareRdLookups`).
- *`__canon_ctx`*: a mutable wasm global (so per thread). A static method of a template reads the instance id at entry; a
  generic method or shared struct reads an interned record chain (owner, count, three ids, next link), set by the caller.
- *Statics*: per exact instance (`EnsureStatics`), with the ordinary static-constructor protocol (`rt.cctor_enter/exit`).
- *Stubs*: a delegate over a static template method or generic method has a hidden `DynContext` target the thunk sets
  (`Delegate.Target` hides it; equality and hash as .NET). Instance generic methods use a `DynClosure`. Reflection
  `Invoke` thunks set the context and check canonical-typed arguments.
- *Fat pointers*: a function pointer to such a method has the high bit set and points to a cached {function, context}
  record; `calli` tests the bit only for signatures in `FatSigPossible`.
- *Arrays*: the program `__Canon[]` is the template of every array of a made instance; the exact array id is a word after
  the elements. Struct elements use the array of the struct template. Stores are checked against the exact element type.
  `DynTypes.ArrayFor` interns the array type on demand (no array type is built ahead for named types).
- The IR inliner never inlines into canonical bodies (the context global would be the caller own). Statics of canonical
  owners are always shared in the thread-escape analysis.

**When templates are made (the soundness rule).** The compile-time closure (`OpenGenerics.cs`) already instantiates open
definitions over the reference types the program names. A template is added for a definition only when the flow cannot
prove the closure covers every instance: `Facts.Flow.OpenDefs` (a `MakeGenericType` whose definition or arguments are
unknown), or, when the definitions are unknown, those whose base or an interface is a generic type the program names.
Generic method definitions are templates only for `MakeGenericMethod` calls reaching a method named by a string
(`OpenMethodDefs`). Narrowing further (for example to by-name lookups only) would throw where .NET succeeds, so it is not
done.

**Supported:** class templates of 1 and 2 type parameters and their statics, generic methods (up to any number of
arguments), shared generic structs and partly canonical forms, arrays of made instances (rank 1), delegates and function
pointers to static and generic methods, instance generic methods as delegate targets, reflection on made types and
methods, per-thread contexts, cycles (canonical-typed values are unknown reference types). Tests: f177 to f189, f193,
f197, f198, f200, f213, c220, t201 to t204.

**Not supported (a clear `PlatformNotSupportedException`, never a wrong result):** value-type arguments not known at compile
time (as in NativeAOT); arrays of value-type elements of non-canonical structs and arrays above rank one; raw function
pointers to instance generic methods (thread-static fields of made instances are supported: one block per thread and instance, released when the thread ends); other type-dependent operations in shared
code that have no lookup yet ("shared generic code: ... not supported yet").

**Cost.** A program that uses open generics whose arguments the analysis cannot follow grows by the shared code it needs
(measured on the DI-container test programs: under 3% of the module, including the dynamic-type runtime and
`rt.program_statics`, an if-chain with an inlined static-constructor check per exact instance of a templated definition).
A program with no template is byte-identical with and without the switch (hello and the benchmarks). NativeAOT shares the
code of exact instances with the template; here exact instances keep their own code (sharing would need the hidden id
word in every exact instance), which is the remaining duplicate.
