# IL2Native specification

IL2Native is a compiler that takes **.NET IL assemblies** (ECMA-335, from any language compiler that produces them)
and compiles them ahead of time to a small, fast program with **no garbage collector and no .NET runtime**. WebAssembly
is the main target. V1 also produces native executables and libraries through LLVM (section 13.1).
The compiler knows IL, never a source language or a project format.

This specification defines a ground-up implementation. Existing compiler internals and plugin interfaces
do not constrain the design. Section 5.3 states a required result whose general proof remains open.

**This document is the single source of truth for what IL2Native is supposed to be.** The code is the source of truth
for what it currently is. This specification supersedes earlier plans and review drafts. Binding design rules live here.
Explain mechanisms in code comments and keep history in git. Changes require owner approval.

**Licence:** MIT.

Words used throughout:

- **the compiler**: IL2Native;
- **the program**: the IL assemblies being compiled, with every assembly they reference (package assemblies included);
- **a target**: the architecture, platform, ABI and features for which the compiler produces output.
- **a back end**: the implementation that emits code for a target. Several back ends may serve the same target.
- **the output**: the compiler's result for one target;
- **the host**: whatever loads and calls a WASM module (a browser page, a WASM runtime, an application's loader);
- **a native library**: code that is not .NET (a C library, a game engine built as a library), shipped for the target;
- **the platform layer**: the bottom of the compiler's runtime, written once per target, through which everything
  target-specific at run time goes: getting memory from the system, atomics and waiting, starting threads, walking
  the stack for stack traces, and the outside world (files, sockets, console, time, randomness). On WASM it is host
  imports and WASM instructions; on a native target it is the operating system's calls. It plays the part of
  NativeAOT's platform abstraction layer and `System.Native` shims (section 2).

IL2Native is a general compiler, tied to no engine, framework or product. Section 19 lists examples of programs it
compiles; none of them is part of the compiler, and nothing in sections 1–18 depends on them.

---

## 1. Requirements

The five requirements. Each is a bar the output is measured against, not an aspiration.

1. **Any .NET program compiles.** Every program .NET runs compiles, whatever language produced its IL, with the same
   observable behaviour as under .NET (section 4). Where the compiler cannot prove something cheap, it pays a run-time
   cost; it never rejects a program for being hard to analyse.
2. **No garbage collector of any kind.** No tracing collector, no background collector, no whole-heap scan, no deferred
   freeing, no GC emulation. Memory is reference counting decided at compile time (section 5).
3. **Plugins.** Platforms extend the compiler with whole-program analysis passes shipped as .NET libraries (section 12).
4. **Faster, smaller and leaner than NativeAOT, always, with no spikes.** Anything IL2Native compiles runs faster, is
   smaller and uses less peak memory than the same program under .NET NativeAOT for the same target, and has no frame
   spikes. For WASM the comparison is NativeAOT-LLVM's WebAssembly build run in the same engine; for a native target it
   is NativeAOT's native executable. Run time, frame times, output size and peak memory are each measured on real
   programs (section 15).
5. **Self-hosting.** The compiler is written in C#; it compiles itself, and the build toolchain it needs, to WASM, and
   the self-hosted toolchain is faster than NativeAOT-LLVM's build of the same toolchain (section 14).

### 1.1 Fixed decisions

| Topic | Decision |
|---|---|
| Input | **IL assemblies** (ECMA-335): the program's assemblies and every assembly they reference, with their metadata and portable PDBs where present. The compiler is language-agnostic: it never reads source code or project files. Producing the assemblies (a language compiler, MSBuild, NuGet restore) happens before the compiler and is not part of it |
| Targets | V1 includes configurable core WASM (wasm32 and wasm64) and native executables and shared libraries. V2 adds optimized back ends for each supported platform. |
| Execution | One executor runs the complete pipeline (section 2.2). Selection depends on the build host and whole-build cost. |
| Pipeline | IL2Native owns IL semantics, whole-program analysis, optimization and memory management. Its in-house WASM back end emits directly. The V1 native back end translates the final IR to LLVM IR for machine code generation. |
| Architecture | A compiler cleanly separated into a front end, a middle end and back ends (section 2) |
| Correctness | The same observable behaviour as the program under .NET (section 4) |
| Memory | Compile-time reference counting after Lobster (section 5) |
| Determinism | A hard requirement of what the compiler can do, and on by default: bit-identical results on every machine, every run, under any load; byte-identical output from the same inputs. A build option turns the run-time rules off for programs that do not need them (section 8) |
| Threads | Real threads. A program that uses threads never runs slower than the same program without them, and work split over N threads finishes faster than on one (section 6) |
| Whole program | Every assembly the program references is present at the final build; whole-program analysis is allowed and expected |
| Compile time | Build time and build memory are first-class: the whole compilation is faster and uses less memory than NativeAOT's compilation of the same program for the same target (section 15). This is the only bar; no part of the compiler has a budget of its own |

### 1.2 Philosophy

- **Real translations, not imitations.** Find real translations of .NET concepts into the target, not workarounds.
  Run-time machinery that imitates what the .NET runtime does is a sign the real translation has not been found yet.
- **Copy designs that are already refined** rather than invent new ones: Lobster for memory, ECMA-335 and NativeAOT for
  IL semantics, trimming and the type system, RyuJIT for back-end techniques, NetWasm for its own CoreLib and for package and P/Invoke
  handling. Only the memory model is original.
- **Root causes over patches.** When a design hits a hard case, look for a different translation before accepting a
  loss, and say plainly when none has been found.
- **Patch by pattern.** A fix targets a class of IL or IR shapes, or the compiler's own CoreLib and runtime; never one
  method of one library, and never a modified copy of a library above CoreLib beyond the runtime boundary (section 10).

---

## 2. Architecture

```
(before IL2Native, not part of it: any language compiler and build system that produces IL)
IL assemblies + portable PDBs
   ──> IL2Native
       front end:  load the assemblies and the compiler's core library (section 10); IL to the IR (stack to SSA,
                   exception regions, value types, generics); source facts from IL patterns and PDBs
       middle end: scan with plugin declarations, freeze, solve effects and ownership, validate plugin choices,
                   plan demanded implementations, optimize and lower to target-neutral operations
       back end:   lowering of the optimized IR to the target, target-specific code generation and cleanup, debug
                   information, linking of native libraries, the output file
   ──> output (module.wasm + native libraries' WASM + loader + source map + diagnostics, or a native executable or library)
```

- **Three parts, cleanly separated.**
  - The **front end** is the only part that knows IL.
  - The **middle end** is target-independent: it works only on the compiler's IR, and holds every analysis, the memory
    model and every optimization that is not specific to one target.
  - A **back end** knows one target. It consumes the optimized IR through a defined interface and does only what is
    specific to its target: instruction selection, the target's calling and exception conventions, register or local
    allocation where the target needs it, target-specific peephole cleanup, the binary format and its debug
    information.
  - Adding a back end means writing a back end, not changing the front or middle end. Nothing outside a back end
    assumes a particular target.
- **The runtime is layered the same way.**
  - The target-independent runtime is the allocator, counting, groups, finalizers, weak references, exceptions and
    threads' logic. It is written once, in C#, compiled by the compiler.
  - Each target supplies a thin platform layer beneath it (defined at the top of this document). Nothing above the
    platform layer knows the target.
- **An in-process API first.**
  - The compiler is a library called with a set of assemblies, a target and options. It returns the output bytes,
    diagnostics and a source map.
  - A command line (`il2native <assemblies> -o out`) wraps it.
  - Build-system integration (an MSBuild package, so `dotnet publish` produces the output) is a separate, thin layer
    that builds the assemblies and calls the compiler. The compiler itself never sees the build system.
- **The IR is the compiler's own, purpose-built at the level this compiler needs: one representation, lowered in
  stages.**
  - It holds SSA values with their .NET types, explicit control flow and exception regions, and explicit ownership,
    and it keeps each operation's IL instruction, member and source location through every stage.
  - Middle-end passes lower operations in place (dispatch, casts, allocation, checks, and the memory plan as explicit
    count operations), with layouts computed for the target's pointer size. The runtime's helpers are ordinary methods
    in it.
  - The final stage is the only interface to back ends. A back end translates it into its target's own format
    (instruction selection, control-flow structure, exception mechanism, registers or locals, vector width, binary and
    debug formats) and adds nothing target-independent.
  - Each stage's operations and invariants are defined once in code and checked by a verifier between phases, and the
    IR has a text form for tests.
  - Refined designs are copied: RyuJIT's in-place lowering, and Swift SIL's ownership rules.
- **The type system is NativeAOT's**, the MIT-licensed one in dotnet/runtime (`ILCompiler.TypeSystem`), over
  System.Reflection.Metadata: types, layouts, generics, virtual and interface resolution, as NativeAOT computes them for
  the target.
- **Source facts come from IL and PDBs.** What the analyses need to know (a loop walks a list, a getter returns its
  field, a method is an async state machine) is recovered from IL patterns, compiler-generated attributes and names,
  and the PDB, never by decompiling to a source language.

### 2.1 The middle end

A compilation builds one semantic program. Three questions have distinct answers. The scan determines which
behaviours are possible. The solve establishes which transformations are sound. The plan decides which bodies
must actually be emitted.

```text
scan ──> freeze ──> solve ──> plan, lower, encode and link
```

Each stage runs once per attempt (section 2.2). A stage may iterate its own equations to convergence. No stage can restart a predecessor.
This applies to builds with plugins, to libraries without a Main and to the self-hosted compiler.

#### 2.1.1 Representation and state

- One compilation owns its identities, features, facts, queues and storage. There is no mutable static compiler
  state. A worker receives its context explicitly. Concurrent builds in one process cannot affect one another.
- A **definition** identifies an IL body by its assembly, module, member and version. A **template** holds the
  immutable meaning of that body. An **instance** binds type and method arguments, constraints and layout to
  the template. Distinct instances can share implementation work without sharing observable identity.
- Method bodies use flat arrays addressed by local ids. Blocks name operation ranges, arguments, successors and
  exception regions. A storage location records its base, projections, possible overlap and lifetime. A byref
  keeps the identity of its backing storage. An operation's origin survives edits, inlining and specialization.
  Generated operations identify the generating rule and the operations that caused them.
- The same IR progresses from typed SSA through bound operations and explicit ownership to target-neutral low
  operations. Each transformation edits private rows. Facts keyed to an old row apply to a new one only through
  a checked mapping of their premises. Release scratch after its last consumer. A shared template is never edited.

#### 2.1.2 Scan

1. Start with the entry point if present, exports, initializers, native callbacks, reflection obligations and
   plugin declarations (section 12). Import a reached IL definition exactly once through the front end. Import
   depends only on IL and the type system. It cannot consult build features, optimization choices or value facts.
   Keep generic operations symbolic where their meaning depends on a substitution. Import can run on every core.
2. Derive each template's guarded dependencies and local transfer rules once. Instantiate the relevant rules for
   each context. Bind a rule to the facts it reads. A new subscriber sees the current value and every later
   change. Reevaluate affected uses or blocks when those inputs change, without decoding IL again.
3. Reachability and the facts that affect it form one fixed point. These include constructed types, receivers,
   constant statics, preinitialization, feature switches, threads, generations, first-chance handlers and frames.
   Purely local range, null and bounds facts wait until planning unless they affect closure.
4. A call site and a compatible receiver can arrive in either order. A provisional singleton can widen. Retain
   the general rule until closure. Large sets saturate deterministically to unknown, which includes every
   compatible possibility. A possible dispatch target or a metadata record does not establish construction.
5. A single rule declares the alternatives an operation can need and selects among them later. This covers
   runtime helpers, initialization, dispatch, generated records, thunks, interpreter boundaries and plugin code.
   Helpers may be over-marked. Constructed types require a real construction witness. An unused helper must not
   introduce a fictitious receiver. Preserve guarded alternatives or resolve the choice before closure.
6. Describe open-ended generic or interpreted behaviour through validated families with declared operations
   and effects. A limit on analysis must never discard possible behaviour. Opaque operations carry conservative
   contracts for mutation, capture, callbacks, exceptions and scheduling.

#### 2.1.3 Freeze

Close the program when no producer or fact change remains outstanding. Resolve guards from justified roots.
Freeze methods, types, slots, construction witnesses, feature facts, target sets, summaries and alternatives.
Assign dense ids by stable semantic keys including module identity, token, substitution and generated origin.
Work completion order and object hashes cannot decide an id.

The resulting **Program** has no dependency on the scanner's mutable state. Subsequent selection can only
narrow the possibilities it describes. An undeclared request is a compiler error. Report the missing item,
the originating operation and the responsible declaration rule. Never resume compilation from the miss.

#### 2.1.4 Solve

Compute one **Solution** over Program. Register intrinsic and external effects before using them. Build local
summaries in parallel. Index reads, writes, aliases, calls, escapes, returns, exceptions, releases and possible
callbacks. Prefer the cheapest proof that settles each question.

1. Solve signatures and per-method ownership, including borrowing, transfer, dispatch groups, exceptional
   continuations and the observable effects of release.
2. Establish whole-program type relations, possible cycles, thread publication and shared state.
3. Prove the remaining obligations at individual allocations, calls and stores. This layer is required.
   Losing a proof to save compilation time does not meet section 5.

Use bottom-up call components for callee effects. Include reverse dependencies for demands and publication.
Where layers depend on one another, solve the mutually dependent facts together before exposing an answer.
A tentative proof cannot remove its own counterexample. The complete solution is published once, including
signatures and every fact needed by jobs. Optional queries may cache answers entailed by that solution.
Their order must not change any answer. Templates and summaries may be reused across builds only when all
semantic inputs of the reused computation match.

#### 2.1.5 Plan, lower, encode and link

- Validate plugin selections and select guarded dependencies. Distinguish metadata, invocation, standalone
  callable code and address identity. Trace selected edges from roots. A cycle of calls without a root does
  not demand code. Every emitted body has a reason.
- Choose ownership variants and inline sites using summaries and stable costs. Bound recursive inlining.
  An inlined callee passes its obligations to its caller. Its own entry survives if any independent use remains.
  Do not build and discard an ownership plan to estimate an inline.
- Share compilation when equality of all relevant inputs is established. Check layout, dispatch, conventions,
  ownership, exceptions, initialization, substitutions and instrumentation. Hashes identify candidates only.
  Symbolic relocations may differ when they cannot alter decisions. Preserve observable identity, statics,
  reflection and debug information. Compile independently where equivalence is unknown.
- Commit an ordered job list. In parallel, specialize the retained IR, optimize and inline, finish local
  lifetime analysis, place ownership operations once, verify and lower. Jobs may drop work. They cannot
  discover new semantic dependencies. The back end encodes fragments with symbolic references.
- Link in deterministic order, then finish maps and diagnostics. Scheduling and available memory may affect
  concurrency only. For a given compiler version the same inputs yield the same bytes on every machine and
  at every worker count. Different versions need not emit identical bytes.
- Measure each middle-end change against the previous compiler on the benchmarks and frames programs using
  section 15. Tests alone cannot establish that an optimization preserved the memory proofs.

### 2.2 One pipeline, one executor

Select one executor before IL import and keep it through final emission and linking. Each stage computes
its output from the state handed to it by its predecessor. That state includes unchanged inputs, stable
identities and earlier facts still needed downstream. Stages can share storage, iterate to convergence,
run independent jobs concurrently and reclaim storage after its last use.

```text
immutable inputs and configuration
    → select one eligible executor
    → import IL → scan → freeze → solve → validate selections
    → plan → lower → encode → link → publish artifacts and diagnostics
```

**One implementation.** Define the entire compiler once as a functional dataflow. For a given build,
every eligible executor runs that same definition. It specifies each operation, its inputs and outputs,
dependencies, guards, effects and convergence rules. A shared list of stages calling separately written
CPU and GPU passes violates this requirement even if their results agree.

Executors implement general computational primitives and map the shared definition to their devices.
They may specialize storage, vectorization, scheduling, synchronization and dispatch, or generate
device-specific code from the definition. They must contain no compiler-specific decisions about IL,
SSA, reachability, ownership, optimization, plugins, target encoding or linking. Target-specific rules
belong to the shared compiler. For example, changing an ownership rule changes one definition and takes
effect on every eligible executor. Only a new computational primitive can require new executor support
for that rule.

**Selection.** The preference order for the complete pipeline is:

1. GPU
2. Multicore SIMD
3. Single-core SIMD
4. Scalar

Eligibility requires support for the entire build, including its plugins, back end, operations, address
ranges and storage. Choose automatically using estimated whole-build latency on the host. Use the preference
order when estimates are unavailable or indistinguishable. Include input size, cold or cached setup,
worker availability, memory pressure, transfers, synchronization and result delivery. Estimates can use
input metadata and prior measurements without a preliminary program analysis. No stage revisits the choice.
There is no public optimization switch for placement.

Build execution is independent of the output target. A scalar host can emit SIMD instructions, and GPU
compilation can produce a scalar program. The application acquires no dependency on the build executor.
Scalar runs the complete shared definition and serves as the reference for differential tests. It uses the
same dataflow even where a scalar-specific algorithm would be faster.

**Residency.** On GPU, transfer inputs once at entry. Keep all intermediate program data, decisions, work
queues, proof records and output fragments on the device through completion. Return final artifacts and
diagnostics at publication. The host may prepare resources, submit commands and receive completion or
failure signals. It cannot inspect intermediate facts, compute the next worklist, decide convergence or run
a compiler pass on behalf of the GPU. Multiple dispatches and device-side synchronization are permitted.

All required plugin operations, code generation and linking must run on the selected executor. A build
requiring a host-only LLVM invocation cannot select GPU for its earlier stages. A plugin requiring a host
callback to inspect intermediate facts likewise excludes GPU. The host may supply declarations before
entry and deliver completed files afterward. Moving a compiler pass outside this boundary is forbidden.

**Shared rules.** Express transfers over typed, numbered facts with explicit dependencies, joins and
termination conditions. Use compact sparse rows or packed dense ranges. Avoid a global value-by-type matrix.
Share equivalent questions only when all premises, constraints, costs and tie-breaks match. Map answers back
to the original identities, source locations and witnesses. Collapse recursive components to one answer only
when the transfers justify that equality. Substitution and conditional effects may require distinct answers.

Independent candidates may be evaluated together. Validate each against the frozen program and observable
ordering constraints. Choose among legal candidates by deterministic cost and stable tie-breaks. Speculation
cannot publish effects. A component is complete only when every contribution has been applied and no fact
can change. Use checked indexing and exact set operations. Arrival order, vector width, resource limits and
worker scheduling cannot change widening, proof choices or diagnostics.

**Failure and publication.** All intermediate state is private to the attempt. On device loss or exhaustion
of executor capacity, abandon the attempt and retry from the original immutable inputs on another eligible
executor. Never resume a partial compilation on another device. Each attempt obeys section 2.1. If no
eligible mode remains, report failure without publishing partial output. An invariant violation, invalid
kernel or disagreement between executors is a compiler defect and must be reported. Successful attempts
with the same inputs, target and back end agree on the solution, proofs, diagnostics, manifests, source
maps and output bytes. No process-wide mutable semantic state is shared between compilations.

---

## 3. Coverage

The compiler implements **ECMA-335 as .NET 11 runs it**: everything IL can express, as the CLR defines it. Language
features (async, iterators, lambdas, pattern matching, records, LINQ) arrive already lowered by the language compiler;
the compiler recognises the shapes the C# compiler produces where that lets it do better.

- **Types:** classes, structs (including byref-like and `readonly`), interfaces with default and static abstract
  members, enums, delegates, generics with constraints, nullable value types, function pointers, fixed buffers, inline
  arrays.
- **Generics:** instantiated per type where it pays (value types always), with code shared between reference-type
  instantiations where it does not; generic virtual methods and the full set of constraints.
- **Exceptions:** `try`/`catch`/`finally`/`fault`/filters, with .NET's two-pass order where it is observable (a filter
  runs before the `finally` blocks of the frames it would unwind).
- **Static constructors** with .NET's rules (`beforefieldinit`, first access, once per program, thread-safe). The
  compiler preinitializes what it can prove has no observable effect.
- **Unsafe code:** pointers, `Unsafe`, `MemoryMarshal`, spans over any memory (section 11.1.4).
- **Reflection** over the metadata kept (section 4.3), and `dynamic` through the C# runtime binder on it.
- **Runtime code generation:** `Reflection.Emit`, `DynamicMethod` and `Expression.Compile` run on a bundled IL
  interpreter, linked in only when the program uses it.
- **Async follows .NET's threading.** A continuation runs where the current `SynchronizationContext` posts it, as in
  .NET (a library may install its own, so code returns to that library's thread after `await`). `Task.Run`, the
  thread pool, `Parallel` and `Thread` run on real worker threads.

---

## 4. Semantics and correctness

- **The same observable behaviour as .NET.** Observable behaviour is what the program does to the outside world:
  console and file output, the calls it makes to the host's imports and to native libraries and their arguments, and
  its exit.
  - This includes error paths, exception types and messages, `GetType()` and reflection results.
  - The only allowed differences are named in this document: finalizer timing (section 5.4), invariant globalization
    (section 10), the platform a target offers (section 10), and the determinism rules (section 8), which only remove
    variation .NET allows.
- **No optimization may change behaviour.**
- **An exception that escapes** an exported entry point or `Main` reaches the host or the process as .NET reports it:
  type, message and a stack trace with file and line.
- **Stack overflow ends the program**, as under .NET.
- **Out of memory** throws `OutOfMemoryException` when the memory limit is reached.
- **Integer and floating-point semantics** are the CLR's: wrapping and checked arithmetic, division by zero throws,
  IEEE 754. Determinism rules are in section 8.
- **Pointer size and layout are the target's.**
  - On wasm32, pointers, `nint` and `IntPtr` are four bytes. On wasm64 they are eight. Select layout before
    binding generic instances or folding size-dependent expressions. Compare pointer-dependent behaviour with
    .NET of the corresponding width, accounting for the target ABI's explicit layout rules.
  - On WASM, fields of 8-byte types (`long`, `ulong`, `double`) are 8-byte aligned in classes and structs, as in
    NativeAOT's WASM build and 32-bit ARM .NET, because WASM atomics need natural alignment. Where a struct's size or
    field offsets are observable, the expected value is that layout's.
  - A native target uses its platform's pointer size and NativeAOT's layout for it.

### 4.1 Diagnostics

Compiler diagnostics are reported like MSBuild's and Roslyn's: severity, a stable id, message, and the source location
(from the PDB) or the assembly and member.

### 4.2 Debug information

- **Source positions survive.** Every emitted instruction maps back to its source file and line, from the portable PDB.
  The WASM back end emits the `name` section and a source map.
- **Stack traces at run time:** an exception's `StackTrace` gives methods with file and line, as .NET does with PDBs
  present. Paths that do not throw pay nearly nothing for it.

### 4.3 Reflection and trimming

The compiler keeps the types, members and attributes the program's reflection can be proven to reach. It does this
with NativeAOT's trimming analysis, honouring the trimming attributes packages already carry, and it warns at each spot
it cannot follow. A build setting keeps an assembly's or a type's metadata whole. Only what the roots reach is
emitted.

---

## 5. Memory: compile-time reference counting

The model is copied from the Lobster compiler: <https://aardappel.github.io/lobster/memory_management.html>.

- **The goal is as near 100% as possible** of reference-count operations removed at compile time. Lobster reports
  about 95% in its tests; that is a reference point, not the target.
- **Garbage collection is ruled out** because its pauses (measured at 47 ms native and 64 ms in Chrome with a 64 MB
  heap) are unacceptable for games and interactive programs on throttled devices.
- **The analysis is compile-time only.** No run-time "is this shared" check decides a borrow. Thread escape is a static
  analysis too.

### 5.1 Ownership and borrowing

- **Every heap allocation has a single owner**, usually the first local, field or element it is stored in. Every other
  use is a **borrow**, with no run-time cost.
- **Each operation declares** whether it owns or borrows each operand and whether its result is owned or borrowed.
  Where the two sides disagree, the compiler inserts a count increase, or holds a temporary until the end of its scope.
- **Locals.** In SSA, ownership is a property of the value, not of the IL local slot.
  - An assigned value owns what it holds.
  - A value that is never reassigned borrows from its source for its live range.
- **Retroactive owners.** If a borrowing value's source is written while the borrow is live, the value becomes an owner
  instead. Behaviour never changes, only cost.
- **Specialization by ownership.** A function is specialized for the ownership its callers need.
  - Large functions and virtual-dispatch groups get one shared, borrow-first specialization.
  - Return values are owned. A specialization may return a borrow where every one of its callers borrows the result,
    while the method's own entry still returns owned.
  - Size decides specialization, deterministically. Executed counts may only tune the size caps.
- **The call rule.** A call is the statement that ends a last-use argument's life.
  - By default the caller lends the argument and releases it right after the call returns.
  - When the callee keeps running after its own last use of the argument (a loop or further calls follow that use),
    the caller hands its ownership over instead, so the object is freed at the callee's last use.
  - An inlined call and a cheap intrinsic are not further calls; exceptional paths are.
  - The rule covers `this` and structs that contain references.
- **Nothing is rejected.** Where Lobster reports an ownership error, the compiler inserts a run-time count increase.
- **A verifier and a checked build.** Every method's ownership plan passes a pairing verifier before lowering. A
  checked build (freed memory poisoned, counts verified at run time) is available for testing.

A borrow must stay protected through normal and exceptional uses, including filters before unwind. A store
establishes new support before losing old support and preserves the required order of visible effects. Handle
failed atomic updates, overlapping copies and returned old values according to their IL semantics. A release
can invoke user code. Final placement follows transformations that change liveness. The pairing verifier checks
every path before lowering in every build. Later edits must preserve the proof and recheck affected paths.

### 5.2 Values

- Structs are inline values, stored in their parent, copied on assignment and mutable, as the CLR defines them.
- A struct that contains references carries their ownership with it.
- Boxing allocates an owned object like any other.

### 5.3 Cycles

The compiler builds the graph of which types can hold references to which. Types on a cycle are cycle-capable.
Other types pay nothing for cycle handling. A type cycle establishes possibility. Actual reclamation depends on
the references between objects.

**The reclamation rule.** At the statement that removes the last path to an object, the runtime must account
for its death and all resulting losses of support. A subtree cut from a living structure dies at the cut.
An independent reference to a descendant keeps everything reachable through it alive. Section 5.4 governs
weak references, finalization and resurrection. No whole-heap scan, deferred release or background work.

**Proofs first.** Prove properties of types, allocations and individual stores. These include fresh construction,
exclusive parts, downward stores, references to an owner, chain reversal, persistent roots and static handoff.
Every omitted count has a keeper or equivalent proof with explicit invalidation conditions. A new alias,
ownership change or publication must preserve the proof or establish replacement support before it fails.
Removing an old reference is an obligation even when the new value is null.

**Groups.** Objects of cycle-capable types can join groups when stored into each other. Within a group the
owner chain supports uncounted references to ancestors where the lifetime proof holds. Count or otherwise
protect the necessary ancestors when a descendant acquires outside support.

- An arena tracks membership. Membership alone cannot prove that all its members die together.
- A drop check is all-or-nothing for the set it proves dead. A living member elsewhere in the arena need not
  prevent the check. An inseparable merge requires a static proof that no permitted cut needs to separate
  those members, or a static transformation that avoids such a merge.
- The check must account for every incoming strong reference, including references whose physical counts
  were omitted. Internal counts do not establish outside support. A failed check on a larger set does not
  establish that every subset is live.
- Runtime owner-chain lookup is limited to eight steps. This limit does not bound a drop check or the work
  of destroying objects proved dead. No other runtime scheme and no regions.

**Single-cut correctness criterion.** Consider a quiescent, initially live graph of strong references, with no
callbacks, finalizers or dependent handles. After one edge or root to an object is removed, its target dies
exactly when the target's new strongly connected component has no incoming reference from outside and no root.
Every newly dead object is reachable from the target, but some reachable descendants may still be live. Apply
the resulting losses of support transitively. This criterion defines an offline oracle. It does not authorize
a graph traversal of the heap at runtime.

**Open proof obligation.** The rules above do not establish that the permitted fallback recognizes every
required cut in arbitrary mutable graphs. Measure proof coverage, unsuccessful checks, members visited,
hold repairs, destruction work and worst frame on the self-hosted compiler and the largest programs. Bring
unresolved cases and measured costs to the owner before adopting any other rule. A missed death, premature
free or rejection of difficult IL cannot count as a solution.

Persistent static graphs remain live and their finalizers never run, as under .NET.

### 5.4 Finalizers and weak references

- **Finalizers run** when an object's last owner releases it (or with its group), exactly once. Any timing the CLR
  allows is fine; a finalizer that never runs is a leak.
- **Finalizers run inline**, at the store or release that frees their object, never on a separate thread or later.
- **Inside a finalizer, the identity is emulated.**
  - `Thread.CurrentThread` reports a finalizer thread: `ManagedThreadId` 1 with the main thread 2, as under .NET 11;
    `Name` is null and `IsBackground` is true.
  - The finalizer has its own `[ThreadStatic]` and `AsyncLocal` state.
  - Locks the interrupted code holds are not the finalizer's own.
- **A finalizer that would block** on such a lock is reported and ends the program. So does an exception that escapes
  a finalizer, as it ends the process under .NET.
- **Order in a group:** clear the group's short weak references, run all its finalizers, keep the group if a finalizer
  gave it an outside reference again, otherwise free it.
- **Weak references** (`WeakReference`, `WeakReference<T>`, weak and resurrection-tracking `GCHandle`s,
  `ConditionalWeakTable`, `DependentHandle`) keep .NET's observable meaning: a short weak reference reads empty before
  any finalizer of the objects that became unreachable with its target runs.
- **GC APIs** (`GC.Collect`, `GC.KeepAlive`, `GC.SuppressFinalize`, `GC.ReRegisterForFinalize` and the rest) keep
  their observable meaning. A part may be a no-op only where that is unobservable and the measured cost of anything
  more is meaningful.

---

## 6. Threads

Threads are how a program gets the most out of a device, so programs have real ones.

- **Real threads on every target.**
  - In a browser, each WASM thread is a Web Worker running an instance of the module on the same shared memory (WASM threads
    with `SharedArrayBuffer`; the page must be cross-origin isolated).
  - On a native target, threads are the OS's.
  - `Thread`, the thread pool, `Task.Run` and `Parallel` run on a pool sized to the device's cores.
- **Threads must pay for themselves.** Two bars, both required:
  - a program that uses threads runs its single-threaded code **no slower than the same program built without
    threads**;
  - work split over N threads finishes faster than on one, near N times for independent work.
- **What a thread cannot share costs nothing extra.**
  - A static thread escape analysis finds the objects, groups, fields and allocation sites another thread can reach.
  - Everything else keeps plain counts and every single-thread path and optimization; there is no run-time mode bit.
  - Shared data pays for synchronization only where it is shared, and as little as the hardware allows: one lock or
    atomic per operation, never per member.
  - A program that never starts a thread has no atomics at all.
- **.NET's memory model and synchronization apply**: `lock`, `Monitor`, `Interlocked`, `volatile`, `SemaphoreSlim`,
  concurrent collections, `Task` joins.
  - Correctly synchronized code behaves exactly as under .NET.
  - Racy code stays memory-safe, never hangs, finalizes every object exactly once, and gives an outcome .NET allows.
  - Only racy releases of shared objects may free in a scheduling-dependent order.
- **The main thread is never blocked by the runtime.** A blocking wait on it is allowed by the language, and reported
  as a build notice where the compiler can see it. On WASM, a module built without threads runs on a page's event loop,
  as .NET's single-threaded browser build does.
- **Thread-local state** (`[ThreadStatic]`, `ThreadLocal<T>`, `AsyncLocal<T>`) works.
- **Calls into a native library from worker threads** follow that library's own rules.

---

## 7. Optimization

- **Optimization is the compiler's own, on its IR, in the middle end:**
  - inlining and devirtualization;
  - escape analysis: an object that never escapes needs no heap allocation;
  - ownership and specialization (section 5);
  - redundant-load elimination by field identity;
  - dead-code removal, and constant folding and evaluation;
  - preinitialization;
  - reachability reduced to a fixed point.

  Every target gets them.
- **A back end's own passes** clean up only what is specific to its target. For WASM that is:
  - merging identical function bodies;
  - packing locals;
  - removing redundant pairs and simplifying branches;
  - ordering functions and globals by use;
  - packing data.

  The direct WASM path requires no external optimizer. On WASM, the engine's optimizing tier does register allocation.
- **Size matters as much as speed:** users download every module, so only what the roots reach is emitted.
- **Optimizations have no switches of their own.** The compiler's switches are its build options (section 13) and
  diagnostics (traces, dumps, statistics). An optimization is tested by programs whose behaviour or measured numbers
  depend on it, not by a switch that turns it off.
- **No optimization may change behaviour** (section 4).

---

## 8. Determinism (hard requirement, on by default)

Programs that run on several machines (networked games, server-side rebuilds, replays) rely on **bit-identical results
everywhere**, so the compiler must be able to guarantee them: it introduces no variation, and nothing it adds varies
with load or timing.

- **On by default.** A build option (`--no-determinism`) turns off the run-time rules below that cost speed (NaN
  canonicalization, the compiler's own math functions, the ban on relaxed instructions, fixed hash seeds) for programs
  that do not need cross-machine results. The output then still behaves as .NET allows; it is only no longer
  guaranteed bit-identical across machines.
- **Reproducible output is not optional.** The compiler's own output stays byte-identical from the same inputs in
  either mode.

The rules, in the default mode:

- **No relaxed or non-deterministic instructions** (no relaxed SIMD). Deterministic SIMD is fine.
- **NaN payloads never become observable.** Float stores canonicalize NaNs (x64 and arm64 produce different default
  NaNs); in the default mode this is never weakened for speed.
- **Hash codes are deterministic.** `string.GetHashCode` uses a fixed seed; `object.GetHashCode` and
  `RuntimeHelpers.GetHashCode` come from a per-instance counter, never from addresses.
- **Nothing depends on memory addresses** in observable output.
- **Math functions are computed by the compiler's own code, never imported from JavaScript or the platform's libm**,
  because those differ between engines and platforms. Only operations the target defines exactly use its instructions
  directly.
- **The runtime's behaviour does not depend on scheduling or load.**
  - When objects are freed, when finalizers run and what weak references read are decided by the program's statements,
    not by which thread got there first or how busy the machine is.
  - A difference that shows up in one loaded run in a thousand is a bug.
- **The output is reproducible.** The same assemblies, target, options and compiler give byte-identical output on every
  machine and operating system, in the browser and headless, whether built by the .NET-hosted or the self-hosted
  compiler.
- **Native libraries** linked into the output are built reproducibly too, pinned by version.
- **Time and randomness come only from the platform layer**; on WASM the host decides what they return.
- **Thread timing is visible to plugins.** The analyses mark every value that can depend on scheduling (a race, a float
  sum accumulated by several threads, the order of a concurrent collection), so a plugin can treat it as
  non-deterministic. Order-independent parallel work is deterministic and needs nothing.

---

## 9. Referenced assemblies and native libraries

- **Every referenced assembly is IL**, compiled like the program's own. Nothing about an assembly is special because of
  where it came from (a NuGet package, a project reference, a file).
- **P/Invoke** (`DllImport`, `LibraryImport`, and function pointers obtained from them) into a native library shipped
  for the target. The library's build for each target ships next to the assemblies that call it (in a NuGet package,
  as .NET's runtime-specific assets): WASM for the WASM back end, the platform's binary for a native one.
  - Each P/Invoke becomes a call to the library's export.
  - Marshalling is generated at compile time as the CLR's marshalling rules define it.
  - Callbacks into managed code (`UnmanagedCallersOnly`, delegates marshalled as function pointers) become exports the
    library calls.
- **On WASM, memory between the module and a native library** is either one shared linear memory or separate memories
  with explicit copies, as the library's build allows. The choice ships with the library, decided per library with
  call cost in mind: a boundary call should cost a few nanoseconds.
- **A P/Invoke into a library with no build for the target** compiles to what .NET does when the library is missing.
  The call throws `DllNotFoundException` (or `EntryPointNotFoundException` for a missing entry point) when it runs, and
  the build warns, naming the library and the assembly that needs it.
- **COM** is not supported (as on .NET outside Windows).

---

## 10. The core library and the platform

- **IL2Native ships its own CoreLib**, as NetWasm does and as NativeAOT has its own CoreLib build.
  `System.Private.CoreLib` is built from dotnet/runtime's sources at the pinned .NET version, compiled to IL for
  IL2Native's runtime.
  - The runtime boundary is the compiler's own: memory, counting, groups, exceptions, threads, and the platform layer.
  - Beyond that, CoreLib is changed **wherever a change makes the output faster, smaller or leaner**, as long as no
    behaviour changes (section 4). Each change is a source edit kept in the repository, so it is rebased with each .NET
    version.
- **The libraries above CoreLib are upstream's.**
  - They come as .NET's stock IL for the target, or built from upstream's sources where the runtime boundary needs it.
  - The only edits allowed are runtime-boundary edits, recorded per file. Their native calls (`libSystem.Native` and
    the like) are served by IL2Native's runtime.
- **Only what the program reaches is emitted**, and only the libraries the program uses are loaded.
- **Invariant globalization.**
  - Formatting, parsing, comparison and casing are culture-invariant on every machine, so every machine computes the
    same strings, and no ICU data is shipped.
  - Localized text is a library's concern.
  - `TimeZoneInfo.Local` takes its offset from the platform's clock.
- **The platform a program gets is the target's, the same for every program:**
  - **WASM:** what .NET's browser target gets, through host imports:
    - files over the host's file system;
    - HTTP and WebSockets through the host's fetch and sockets;
    - environment variables, console, time and randomness.

    What .NET's browser target does not support (processes, raw sockets, the registry) fails at run time with .NET's
    exception. There is no WASI layer.
  - **A native target:** the full .NET platform, as a NativeAOT executable has it (processes, sockets, the file system,
    OS APIs), through IL2Native's platform layer over the operating system.
- **No special treatment.** The compiler never cuts functionality for a kind of program. A host that wants a module to
  have less does it in what its imports do.

---

## 11. Back ends

The target description fixes architecture, pointer and index widths, platform ABI, data layout, host services,
feature policy and output kind. The library, CLI and build integration resolve the same description. It is a
semantic input to the build. Never infer emitted features from the machine compiling the program. A portable
default and named profiles provide starting points. Explicit settings refine them reproducibly.

Every back end consumes the same verified, target-neutral low IR with explicit ownership operations. The target
description supplies layout and capability queries. No middle-end operation depends on LLVM or WASM syntax.

### 11.1 WASM (the main back end)

#### 11.1.1 The module

- The in-house back end emits one core WebAssembly module plus the native WASM libraries it links. The default
  is wasm32. Selecting wasm64 uses memory64 for the program's linear memory. The host ABI is a separate choice.
  A target triple alone does not specify the full configuration.
- Each supported optional feature can be required, permitted or forbidden. Required features form a minimum
  host contract. Permitted features may be selected when useful. Forbidden features must be absent. These
  are target capabilities, independent of the optimization policy in section 7. Record the resolved ABI,
  address width, required capabilities and actual feature use alongside the output.
- Resolve dependencies against the host, linked libraries, determinism rules and program. For example, a
  scalar implementation may replace optional SIMD. A program needing real threads needs shared memory and
  atomics. Declaring atomics available does not add them to a threadless program. The default exception
  implementation uses native WASM exception handling (`exnref`). A profile excluding it needs a supported
  equivalent lowering when required. Report incompatible settings with the dependency that requires them.
  Never silently change target, weaken semantics or use a forbidden instruction.
- Memory is imported from the host by default. Initial and maximum sizes are configurable and checked against
  the selected address width, layout and host limits. A module built without threads has unshared memory.
- Carry pointer width through allocator metadata, stack and heap arithmetic, marshalling, exports, imports,
  callbacks, native libraries, snapshots and debug information. Keep fixed-width values at their declared
  widths. Table index widths follow the table ABI. Host bindings must round-trip addresses without loss.
  Require ABI-compatible libraries for direct memory access. Explicit copying needs a checked conversion.
- **Imports:** the host's functions and the native libraries' exports, nothing else.
- **Roots:** `Main` when the program has one, otherwise the exported entry points. Objects live between calls; a host or
  a native library holds some of them through handles.
- **Initialization:** an exported start function runs once before any other export (memory layout, statics that are
  not preinitialized, the thread pool). Worker instances have their own per-thread start export.
- **A version section** records the compiler version and the ABI version, so a host can refuse a module it does not
  understand. Custom sections supplied by the program or a plugin are written into the module as given.

#### 11.1.2 Exports

- A static method marked `[UnmanagedCallersOnly(EntryPoint = "name")]` becomes a WASM export with that name. Its
  parameters and result are WASM numbers and pointers into the module's memory.
- **No exception crosses an export.** Each export is wrapped: an exception that escapes it is reported through the
  host's exception-report import (type, message, stack trace), and the export returns its failure value.

#### 11.1.3 All state in linear memory

- **Everything a module instance knows lives in its linear memory and its mutable globals.** Nothing lives in
  JavaScript, in WasmGC objects, or in tables that change after start-up.
- **So a host can snapshot an instance** by saving and restoring both memory and mutable globals (section 12.2).
- **Keep the heap compact** (reuse freed space): a snapshot costs in proportion to the memory in use.

#### 11.1.4 Unsafe code

- A pointer is an offset into the module's own linear memory, which the WASM sandbox confines.
- A pointer into an object (`fixed`, a `ref` to a field) keeps the object alive and in place for its scope.
- A span or `ref` into a collection's storage keeps that storage alive, as .NET does.

#### 11.1.5 Size

- A hello-world module is smaller than NetWasm's: under 25,691 bytes raw (its Console.WriteLine(42), 2026-12-08).
- Size gains come from structural changes, never from shrinking defaults (stack size, memory) to hit a number.

### 11.2 Native executables and shared libraries

V1 native targets are Windows x64 and arm64, Linux x64 and arm64, and macOS arm64. Each target supplies
its platform layer (section 10), calling and exception conventions, object format, linking and debug information.
The same performance, memory, correctness and determinism requirements apply in both versions.

#### 11.2.1 V1 LLVM back end

Translate the final low IR directly to LLVM IR. Set the target triple and data layout explicitly. Map calls,
exceptions, atomics, arithmetic, memory effects and source origins to their target representations. Emit
objects and link them with the platform runtime and native dependencies. Pin the code generator, linker
and effective options as reproducible build inputs. Include both generation and linking in build measurements.

Keep the translation small. LLVM receives the ownership decisions and runtime operations already made by
IL2Native. It must preserve observable releases, null checks, overflow, floating-point rules and ordering.
Only assert LLVM optimization preconditions proved by the compiler. No LLVM dependency is required to build
WASM output or run the self-hosted compiler when targeting WASM.

#### 11.2.2 V2 optimized platform back ends

Each supported platform gets an optimized back end. Publish the low IR contract, target integration points,
text fixtures and conformance harness so contributors can implement a back end independently. A platform
implementation may share architecture-specific machinery across operating systems. It must pass the same
semantic, ABI, reproducibility and performance checks as the LLVM path. Adding one requires no redesign of
the front end, whole-program analyses, plugins or memory model.

---

## 12. Plugins, snapshot and partial runs

### 12.1 Plugin passes

A plugin is a .NET library using a versioned interface. It runs in process and is compiled into the toolchain
module when self-hosted. The compiler supplies general program facts. The plugin defines the platform's
semantics. A plugin build uses the same scan and solve as any other build.

**Declare during scan.** Register roots, host readers, typed functions, hooks, value replacements, clones,
imports, exports and alternatives. Declarations may respond to newly reached operations. They cannot rely on
a provisional absence. The compiler checks the operations and their possible effects, including mutation,
capture, initialization, allocation, exceptions, callbacks, release and thread publication. A clone suppressing
an import accounts for its results and exceptional paths. Distinct construction effects must be settled before
freeze or represented by sound guarded alternatives.

**Inspect after solve.** The plugin can query immutable indexed views of the program and solution.

- Reachability, call sites, possible targets, exact receivers and devirtualization.
- Ownership, possible and definite aliasing, field and indexed storage paths, and escape.
- Control flow, exceptional continuations, def-use chains, access conditions and creation sites.
- Thread publication, scheduling-dependent values, recurrences and closed forms of loop-carried values.
- Member, IL operation and source origins, including the causes of generated operations and uncertainty.

Distinguish missing bodies, unknown facts and compiler failures. A recognized algebraic formula is an exact
substitution only when it preserves overflow, rounding, exceptions, intermediate observations and the first
event tick. Otherwise retain exact execution. Platform-defined time semantics must be explicit.

**Select before planning.** Bind data, select declared transformations, emit diagnostics and custom sections,
and refer to declared functions by stable identity. Validate the combined choices in deterministic order.
Every choice must preserve the premises used to select it. A hook that stores an argument cannot use a proof
that the argument does not escape unless that proof remains valid with the hook. Preserve declared observation
points through optimization.

A plugin cannot submit arbitrary new source after solving. General source generation producing assemblies
belongs before IL2Native. Within the compiler, generated code uses typed templates and verified bindings.
Report an invalid plugin contract at its declaration with the failed premise. Never run a second compiler to
repair an invalid declaration.

### 12.2 Snapshot, restore and partial runs (WASM)

- A snapshot contains the complete instance memory and mutable globals at a safe point. Park all workers.
  No active frame, pending continuation, queue or mutable table may contain required state outside the image.
  Resume workers only after the snapshot or restore is consistent.
- The host may rerun from a saved image and discard speculative results. External resources and effects
  require a host contract. Restoring the module cannot undo a file write, network send or external mutation.
  Suppress, record or reconcile such effects explicitly when running speculative code.

---

## 13. Using it

- **What a user needs:** the .NET SDK (the version the repository's `global.json` pins) and, for the Node WASM host, Node.
- **Compiling:** `il2native <assemblies> -o out.wasm` compiles assemblies already built.
- **From a .NET project:** the build integration (section 2) makes `dotnet publish` build the project and call the
  compiler, as `PublishAot` does for NativeAOT.
- **Running the output:** the repository's `host/` runs a module headless in Node (`host/run.mjs`) and in a page (its
  loader). A host provides the imports of section 10.

### 13.1 Versions

- **V1** ships the configurable in-house WASM back end, LLVM-based native output and the one-package
  publishing experience below.
- **V2** adds optimized platform back ends behind the same target and publishing interfaces.

### 13.2 One package from V1

A developer installs IL2Native from NuGet into an existing .NET project. The next `dotnet publish` produces
native output for the project's target without source changes or manual toolchain setup. An explicit WASM
target selects the in-house emitter. Both paths use the same project integration.

- The package resolves the compiler, build integration, selected back end and required tools for the build
  host and target. A WASM build does not need LLVM. A native publish needs no separate LLVM installation.
- It works on any project, as requirement 1 demands, and the result beats NativeAOT for the same target, as
  requirement 4 demands. An install that makes a project slower, larger or broken is a bug.
- Defaults need no configuration. Options (the target, WASM profile, feature policy, determinism and metadata) are MSBuild properties.

---

## 14. Hosting and self-hosting

- **In the browser.** A whole .NET toolchain for WASM output runs in a Web Worker as WASM, fetched on the first build and cached. It
  covers, each as a separate program compiled by IL2Native:
  - MSBuild's restore and build of a project, with NuGet fetching and caching packages;
  - the language compiler, source generators and analyzers;
  - IL2Native itself.

  Users of a built program never download the toolchain.
- **Browser execution.** Apply section 2.2 to the complete compilation. Consider WebGPU alongside the
  available WASM execution modes. Include adapter setup and browser communication costs. A missing adapter,
  unavailable shared memory or unsupported SIMD excludes only modes requiring that capability. Keep the
  event loop available for asynchronous completion and device loss. Reuse compatible pipelines and buffers
  after clearing private state. A snapshot contains no device handles. Finish the attempt before snapshotting
  or abandon it and preserve the original inputs for a fresh attempt on restore.
- **Self-hosting.** IL2Native is written in C#, so it compiles itself to WASM. It also compiles the rest of the
  toolchain it needs (Roslyn, and the parts of MSBuild and NuGet a build uses), so the browser needs no .NET runtime at
  all. Roslyn is the largest and most demanding test the memory model gets.
- **The bar is pass or fail.**
  - The self-hosted toolchain must build at least as fast as NativeAOT-LLVM's build of it, and in less memory.
  - Its runs are cut off at NativeAOT-LLVM's time. How much slower a failing run is is never measured.
  - A small project builds in a few seconds.
- **Snapshots.** Starting a build from a snapshot of an earlier build's memory is allowed when the result is
  byte-identical to a build from the start. A stale snapshot is always refused.
- **Headless too.** The same toolchain runs in a WASM runtime for server-side builds (for example, a platform that
  rebuilds every published project and compares the result with its creator's build).
  - Output is byte-identical wherever it runs.
  - Build-time code (source generators, analyzers, MSBuild tasks) stays inside the WASM sandbox.

---

## 15. Performance and measurement

- **Always against NativeAOT for the same target, in the same engine.**
  - For WASM: NativeAOT-LLVM's WebAssembly build, run in the same engine (never the native executable).
  - For a native target: NativeAOT's native executable.
- **What is measured:**
  - run time;
  - frame times (no spikes: the worst frame matters, not only the mean);
  - output size;
  - peak memory;
  - reference-count operations removed;
  - build time and build memory.
- **Where it is measured:** on real programs (the benchmarks, the frames programs, the self-hosted toolchain, the
  largest test programs), on the owner's homelab, with ratios against a baseline taken on the same machines.
- **A change that slows a benchmark or adds a frame spike is not done.**
- **Compile time and memory** are first-class. The bar is the whole compilation: faster and in less memory than
  NativeAOT's compilation of the same program for the same target. No change may regress compile time beyond a few
  percent without the owner's say-so.

---

## 16. Testing and evidence

### 16.1 Stride flagship demonstration

Compile a game and the managed code of the Stride engine together from ordinary release assemblies.
Use the same unmodified C# sources, assets and native dependencies as the baseline. No Stride-specific
compiler rules, hand-tuned replacement code or changes to the game are allowed to obtain the result.
Exercise a playable scene with a reproducible input trace. Verify equivalent simulation and rendered
output before comparing performance.

Publish a README graph of frame times for IL2Native and standard .NET on the same machine. Include the
NativeAOT comparison required by section 15 where supported and document any unavailable baseline.
Pin the engine revision, scene, target, runtime versions, graphics settings, warm-up and measurement
interval. Report median, p99 and worst frame time, peak memory and variation across repeated runs.
Separate CPU frame work from GPU rendering and frame pacing. Link the reproduction commands and raw
samples. Report measured gains or regressions without assuming a speedup.

### 16.2 Compiler checks

- **Single implementation** checks that each production compiler operation traces to one shared
  definition across executors. Audit device-specific code for independently authored compiler rules.
  Exercise a change to a shared rule using existing primitives and verify that every eligible executor
  picks it up without executor source edits. Independent test oracles cannot serve as production passes.
- **Executor equivalence** compares complete compilations from identical inputs in every eligible mode
  (section 2.2). Check facts, proofs, selected bodies, diagnostics, manifests, source maps and bytes.
  Separate test runs may return audit records at completion. Exercise sparse and dense regions, recursive
  substitutions, empty sets, saturation and resource limits. Force device loss during scan, solve and
  emission. Verify a fresh attempt, one publication and no duplicate external effects. Test unavailable
  WebGPU, hosts without shared memory, CPU-only plugins and back ends, and snapshot restoration.
- **Acceleration evidence** compares cold and warm whole builds against the fastest eligible CPU mode on
  native hosts and in the self-hosted browser worker. Measure setup, preparation, execution, queue time,
  transfers, waits, final delivery, retries and peak host and device storage. Trace transfers to verify
  residency. Include small edits and clean builds. Report stage timings separately. A faster kernel alone
  cannot establish a compilation speedup.
- **Backend coverage** includes wasm32 and wasm64, address round trips above 4 GiB on wasm64, feature
  inclusion and exclusion, incompatible ABI diagnostics, native calls and exceptions, and package-only publish
  on clean hosts. Compare different back ends by behaviour for the same target. Require byte reproducibility
  for repeated builds using the same back end and inputs.

- **Architectural checks** cover a late receiver, an exported library without Main, mutually recursive
  generics, a borrow across a throwing mutation, an escaping plugin hook and a cut with and without an
  independent root. Include arrays, overlapping stores, weak observers, resurrection and publication.
  Compare discovery orders, concurrent builds and reversed build order in one process. Check output bytes,
  diagnostics, manifests and source maps.
- **Structural counters** distinguish decoded definitions, instances, changed facts, transfer evaluations,
  widened sets, proof failures, ownership placements, demanded jobs, merged bodies, fully inlined bodies and
  discarded work. Include verification and linking in build numbers. Report compiler revision, target,
  framework, host, worker count, cache setting and variation between runs. These counters explain costs.
  They do not replace the whole-program measurements in section 15.

- **The oracle is .NET.** Test programs run under .NET and through the compiler, and their output (console output, or
  the logged sequence of import and native-library calls) must match exactly:
  - in the shipped build and in the checked build;
  - under heavy machine load.
- **The conformance suites are upstream's** (MIT), run from pinned checkouts with .NET as the oracle:
  - **Roslyn's executing tests:** every Roslyn test that compiles a program and checks its output (`CompileAndVerify`
    with an expected output), C# and Visual Basic. It is the closest thing to a standard conformance test for the
    languages, and it covers everything the languages can express.
  - **dotnet/runtime's runtime tests** (`src/tests`): IL, type-system, exception, generics, interop and threading
    tests, many written in IL directly. They test the runtime semantics the compiler implements, and NativeAOT is
    checked with them.
  - **Every case must pass**; no failure is acceptable. A case is excluded only when .NET itself cannot run it on the
    target's platform (for example, a test of the JIT or of COM), and the exclusion list says why for each.
- **The compiler's own tests** cover what the upstream suites do not: cycles, finalizers, weak references, threads
  under load, the memory model's edge cases, parallel compilation (byte-identical to the compile with one worker),
  plugins, and determinism in both modes.
- **Determinism is tested.** The same commit compiled on Linux and on Windows gives byte-identical output.
- **Native-library oracles are .NET with the native build.** A program that calls a native library must make the same
  sequence of calls under .NET with the library's native build as compiled with the library's build for the target.
- **The self-hosted compiler is a correctness check.** Changes to the runtime, the IR or code generation are checked by
  building the self-hosted toolchain and comparing its output with the .NET-hosted compiler's, byte for byte, on
  programs larger than hello world.
- **Tests are never weakened or deleted.** A test may change only if it prints something .NET itself does not
  guarantee, and the change says why.
- **Evidence rules:**
  - claim nothing that has not been tested;
  - label anything unmeasured as unmeasured;
  - report numbers and failures as they came out, including results that hurt the design.
- **Proofs, in order:**
  1. **Console programs** (math, collections, strings, LINQ, async, exceptions, threads): output equals .NET.
  2. **Real packages:** a program using real NuGet packages (a serializer, a collections library, a math library) and a
     P/Invoke into a small native library shipped as WASM. Output equals .NET.
  3. **Self-hosting:** the compiler compiles itself and its toolchain, and the self-hosted toolchain is faster, smaller
     and leaner than NativeAOT-LLVM's build of it, measured on fixed projects.
  4. **A web page:** a program that drives a page through host imports, built in the browser, runs with no runtime.
  5. **A game:** a program that embeds a native game engine library, built in the browser, played.

---

## 17. Development rules

- **Fix forward, fix first.** A change that gains but has a flaw is fixed, not abandoned or reverted. The fix must
  exist before the change reaches main: nothing known to be broken lands on main.
- **No new switch for a transformation** (section 7), and no second path kept beside a new one: the old path is
  deleted in the change that replaces it.
- **Heavy runs go to the owner's homelab.** Run full suites, benchmarks and self-host builds there over SSH,
  one heavy job at a time with a capped heap. Keep local runs to focused checks and small reproductions.
- **Port solved work.** Port from NativeAOT, ILLink and RyuJIT (MIT). NetWasm's code may be read; it is never pasted.
- **The earlier C#-source front end (cs2wasm) is retired for good.** It is never restored or ported from; CI checks
  that none of it returns.
- **No state documents.** Progress lives in git and in the code. This document changes only with the owner.

---

## 18. Not in scope

- A .NET runtime, a JIT, a garbage collector of any kind, WasmGC, the WASM component model.
- Hot reload, for V1 (a host may swap whole modules and carry state across).
- Reading source code or project files (section 1.1).
- Decompiling IL to a source language.
- COM.

---

## 19. Examples of programs it compiles

These independent projects use the ordinary .NET compilation path. The compiler has no project-specific knowledge.

- **Stride** is the flagship proof of the performance available to an existing C# game engine and its games
  through recompilation alone. Section 16.1 defines the demonstration and the README graph.

- **libgodot through 2dog:** a NuGet package that embeds libgodot (Godot built as a library) as a native library and
  ships its C# bindings; a game is a .NET program that references it. 2dog works under .NET without IL2Native;
  IL2Native compiles such a game, with libgodot's WASM build, to run in a browser.
- **Bazoodle:** a game platform whose API and web UI are libraries a game uses. Its networking (the "Invisible API")
  is an example plugin pass (section 12.1): for every property, its readers and writers, the condition each read runs
  under, which writes depend on input or hidden values, and which per-tick code has a closed formula of time.
- **A web framework:** a library that gives C# code the page (DOM, events, HTML and CSS) through host imports, so a
  site or web app is a .NET program compiled to WASM plus plain HTML and CSS, with no runtime and no garbage collector.
- **A desktop app framework** with CEF rendering uses native C# for both UI logic and application services.
  The native Web API bridge communicates with the renderer. The same C# bindings can target WASM in a browser.

## Sources

- Lobster memory management: <https://aardappel.github.io/lobster/memory_management.html>
- ECMA-335, Common Language Infrastructure
- NativeAOT (dotnet/runtime `src/coreclr/nativeaot`, `src/coreclr/tools/aot`): IL compilation, trimming, the type
  system, CoreLib for an AOT runtime
- RyuJIT (dotnet/runtime `src/coreclr/jit`): back-end techniques
- NetWasm (github.com/zion-sati/NetWasm): its own CoreLib, package and P/Invoke handling
- Roslyn (dotnet/roslyn) and dotnet/runtime `src/tests`: the conformance suites
- WebAssembly exception handling and threads proposals
- Sotoudeh 2025: on freeing cut-off cycles in bounded work
