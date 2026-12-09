# IL2Native: specification

IL2Native is a compiler that takes **.NET IL assemblies** (ECMA-335, from any language compiler that produces them)
and compiles them ahead of time to a small, fast program with **no garbage collector and no .NET runtime**. Its first
and main target is one WebAssembly module; native executables are targets of the same compiler, planned for V2
(section 13.1). The compiler knows IL, never a source language or a project format.

**This document is the single source of truth for what IL2Native is supposed to be.** The code is the source of truth
for what it currently is. There are no other design, plan or state documents: requirements and binding design rules
live here, explanations of mechanisms live in code comments next to the code, and history lives in git. Only the owner
changes this document.

**Licence:** MIT.

Words used throughout:

- **the compiler**: IL2Native;
- **the program**: the IL assemblies being compiled, with every assembly they reference (package assemblies included);
- **a target**: what a back end emits (the WASM module; later a native executable or library);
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
| Targets | **WASM is the main and first back end:** one 32-bit core WebAssembly module (plus the native libraries' WASM it links), not a component, not WasmGC. **Native executables and libraries are V2** back ends (Windows x64, Linux x64, macOS arm64, Linux and Windows arm64); V1 has the WASM back end only (section 13.1) |
| Pipeline | IL2Native compiles IL to the target. No other compiler in the path for .NET code (no LLVM, no C) |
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
       middle end: reachability (a dataflow fixed point from the roots); whole-program analyses (call graph,
                   ownership and aliasing, cycles, thread escape, def-use, closed forms); plugin passes; the memory
                   plan; specialization and every target-independent optimization
       back end:   lowering of the optimized IR to the target, target-specific code generation and cleanup, debug
                   information, linking of native libraries, the output file
   ──> output (module.wasm + native libraries' WASM + loader + source map + diagnostics; later an executable)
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

The middle end runs four stages in a fixed order. Each stage is a function of the frozen result of the stage before
it. Nothing runs twice, and no stage sends work back to an earlier one.

```
scan ──> freeze ──> solve ──> plan, lower, encode
```

- **Scan: the program is built once.**
  - Each method is imported from IL to the IR exactly once. Import depends only on the IL and the type system, never
    on a fact, a feature or a build mode, so it runs on every core and its result can be kept between builds.
  - Reachability and the facts that change it are one fixed point, after NativeAOT's dependency analysis, Dart's type
    flow analysis and GraalVM Native Image's points-to analysis. A method is evaluated again when a fact it read
    changes; the evaluation walks its kept IR and never returns to the IL.
  - Only facts that change what is reached are in this fixed point: constructed types, exact receivers, constant
    statics, feature switches, preinitialized values. Large sets saturate to "unknown" instead of growing.
  - A feature of the build (threads, generations, first-chance handlers, frames) is a fact of this fixed point. It is
    never a global setting found late, and it never restarts a compile.
  - Everything a later stage may ask for is declared here, by the same code that later asks for it: one function
    decides a need, and both the scan and lowering call it. A second, approximate copy of lowering's rules is a defect.
- **Freeze: the program is closed.**
  - After the scan the set of methods, types and dispatch slots is immutable, with dense ids in a stable order
    (by name and token, never by the order work finished in).
  - After the freeze the program only shrinks. A later stage may find code dead; it may never find code, a type or a
    helper the scan did not mark. A request for something unmarked is a compiler bug that fails the build. It is
    never a resume, a round or a restart.
  - **Helpers may be over-marked; constructed types never.** Where the scan cannot know which runtime helper the
    memory plan will pick, it marks the candidates, with their argument facts declared by the compiler. Only what
    lowering asks for is emitted, so an unused helper costs no output. A constructed type is declared exactly: an
    extra one adds dispatch cases, defeats devirtualization and weakens the memory proofs.
- **Solve: the memory model, once.** Section 5 defines what is proved. The solve is layered, cheapest first, and each
  layer works only on what the layers before it left open:
  1. signatures and per-method ownership (after Lobster and Lean 4: owned or borrowed, per parameter and result);
  2. type-level facts for the whole program (which types can form a cycle, which can reach another thread);
  3. site-level proofs for what remains. This layer is required: the goal of section 5 is not traded for build time.

  The whole-program part reads per-method summaries, bottom-up over the call graph's components (after Go's escape
  analysis and LLVM's ThinLTO), so summaries are made in parallel and can be kept between builds.
- **Plan, lower, encode: per method.** A method's plan, its optimization and its lowering are a function of its IR
  and the frozen solution. Methods are processed on every core, and their output is placed by id. Facts that cannot
  change reachability (ranges, null facts, bounds) are computed here, after the freeze.
- **State.** One compilation object owns all state of a compile. The compiler has no mutable static state; a stage
  hands the next one frozen data. This is what makes the stages parallel, and what lets two compiles share a process.
- **Storage.** Method bodies are flat arrays addressed by ids, not object graphs with back-pointers (after Zig and
  Cranelift): less build memory, frozen data shared across threads without copying, and a compiler that its own
  memory model compiles well (section 14).
- **Gates.** A change to the middle end is measured on the benchmarks and the frames programs against the compiler
  before it: the share of count operations removed, peak memory, the worst frame, output size, and build time and
  build memory. A change that passes the tests and loses a proof is not done.
- **Determinism (section 8) is of one compiler version:** the same inputs and the same compiler give the same bytes,
  on every machine and with any number of threads. Two versions of the compiler need not give the same bytes.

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
  - On WASM pointers are 32-bit: `IntPtr.Size` and `sizeof(nint)` are 4, as on 32-bit .NET, and where output depends on
    the pointer size the oracle is 32-bit .NET (x86).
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

### 5.2 Values

- Structs are inline values, stored in their parent, copied on assignment and mutable, as the CLR defines them.
- A struct that contains references carries their ownership with it.
- Boxing allocates an owned object like any other.

### 5.3 Cycles

- The compiler builds the graph of which types can hold references to which. **Types on a cycle in that graph are
  cycle-capable**; others never pay for cycle handling.
- **Groups.** Objects of cycle-capable types join groups when stored into each other.
  - References inside a group follow the ownership structure: an owner chain, with references back up it uncounted.
  - So a subtree cut from a living structure is destroyed **at the store that cuts it**, and a group nothing outside
    refers to goes whole.
- **Nothing is freed later than the statement that makes it unreachable.** There is no run-time walk of the heap, no
  deferred free and no work moved to a later time.
- **The proofs are the core.** Compile-time proofs take types or stores out of the group machinery where they hold: a
  back reference to the owner, an exclusive part, a store that goes down a structure, a static hand-off.
- **The run-time group structure is the fallback** where the proofs do not hold. It keeps:
  - the drop check, which is all-or-nothing: a merged group is never partly dropped, and merged groups get a static
    fix instead;
  - the owner-chain search, bounded at 8 steps.

  No other run-time scheme, and no regions.
- **The fallback is measured.** No run-time scheme can free an arbitrary cut-off mutable cycle at the cutting statement
  in bounded work (Sotoudeh 2025). So the proofs carry the design. How many stores they cover, and what the fallback
  costs, are measured on the self-hosted compiler and the largest test programs. The cases left are brought to the owner with those
  numbers before any other rule is adopted for them.
- **Persistent static graphs** are never freed, and their finalizers never run, as under .NET.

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
  - On WASM, each thread is a Web Worker running an instance of the module on the same shared memory (WASM threads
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

  No external optimizer is required. On WASM, the engine's optimizing tier does register allocation.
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

### 11.1 WASM (the main back end)

#### 11.1.1 The module

- **The module itself:** 32-bit core WASM; native WASM exception handling (`exnref`); threads with atomics.
- **Memory:** imported from the host, shared when the program has threads, and started large, because growing memory is
  slow in browsers. A module built without threads (`--no-threads`) has unshared memory.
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
- **So a host can snapshot an instance** by copying its memory, and restore it by copying it back (section 12.2).
- **Keep the heap compact** (reuse freed space): a snapshot costs in proportion to the memory in use.

#### 11.1.4 Unsafe code

- A pointer is an offset into the module's own linear memory, which the WASM sandbox confines.
- A pointer into an object (`fixed`, a `ref` to a field) keeps the object alive and in place for its scope.
- A span or `ref` into a collection's storage keeps that storage alive, as .NET does.

#### 11.1.5 Size

- A hello-world module is smaller than NetWasm's: under 25,691 bytes raw (its Console.WriteLine(42), 2026-12-08).
- Size gains come from structural changes, never from shrinking defaults (stack size, memory) to hit a number.

### 11.2 Native back ends (V2)

- **Outputs:** executables and shared libraries for Windows x64, Linux x64, macOS arm64, and Linux and Windows arm64.
- **Same compiler, new back end:** each uses the same front end, middle end and target-independent runtime, and adds
  its own code generation, platform layer (the full .NET platform, section 10), and binary and debug formats.
- **Bars:** the output must beat NativeAOT's native executable of the same program in speed, size and peak memory,
  with no spikes. It must be as deterministic as section 8 requires.
- **How machine code is generated is decided when the first native back end is built.** It must keep the pipeline free
  of other compilers, keep self-hosting, compile speed and determinism, and port solved back-end work (RyuJIT, MIT)
  where it fits.

---

## 12. Plugins, snapshot and partial runs

### 12.1 Plugin passes

Some libraries and platforms need a whole-program analysis of the kind the compiler already does (section 19 has an
example). Doing that as a separate tool would repeat the analysis and lose the compiler's precise aliasing. So the
compiler has a **plugin pass interface** and stays general-purpose; such a platform ships its plugin as a .NET library.

A plugin pass runs after the whole-program analyses and before specialization and optimization. It can:

- **read the analyses:**
  - the call graph, with devirtualized targets;
  - reachability;
  - ownership and aliasing;
  - thread escape and scheduling-dependent values;
  - def-use chains and control-flow graphs per method;
  - closed forms of loop-carried values;
- **map everything back to source:** every IR operation knows the IL instruction, member and source location it came
  from, so a plugin reports in the developer's terms;
- **change the program:**
  - instrument chosen operations;
  - add functions, which may be exported;
  - clone a method with calls to chosen imports suppressed;
  - emit custom sections and diagnostics.

Plugins are .NET libraries written against the compiler's versioned plugin interface. They are loaded in-process, and
compiled into the toolchain module when the compiler is self-hosted.

### 12.2 Snapshot, restore and partial runs (WASM)

- **A module's whole state** is its memory plus its mutable globals. The compiler exports what a host needs to save and
  restore an instance completely.
- **A host may re-run code** from a restored state and discard the result.
- **With threads running,** a snapshot of live memory happens only with worker threads parked. The module supports
  parking every worker at a safe point on the host's request, and resuming them.

---

## 13. Using it

- **What a user needs:** the .NET SDK (the version the repository's `global.json` pins) and Node.
- **Compiling:** `il2native <assemblies> -o out.wasm` compiles assemblies already built.
- **From a .NET project:** the build integration (section 2) makes `dotnet publish` build the project and call the
  compiler, as `PublishAot` does for NativeAOT.
- **Running the output:** the repository's `host/` runs a module headless in Node (`host/run.mjs`) and in a page (its
  loader). A host provides the imports of section 10.

### 13.1 Versions

- **V1:** everything in this document except sections 11.2 and 13.2, with the WASM back end as the only back end. The NuGet package (section 2's
  build integration) makes `dotnet publish` produce the WASM output.
- **V2:** the native back ends (section 11.2) and the one-click speed boost below.

### 13.2 The V2 product: one package

**The goal of V2:** a developer finds IL2Native on NuGet, installs it into an existing .NET project, and the next
`dotnet publish` produces output that is faster, smaller and uses less memory than before, with no other change to the
project and no code changes. That is the demo.

- The package carries the compiler, the build integration (section 2) and the native back end for the project's
  platform; installing it is the whole setup.
- It works on any project, as requirement 1 demands, and the result beats NativeAOT for the same target, as
  requirement 4 demands. An install that makes a project slower, larger or broken is a bug.
- Defaults need no configuration. Options (the target, `--no-determinism`, keeping metadata) are MSBuild properties.

---

## 14. Hosting and self-hosting

- **In the browser.** A whole .NET toolchain runs in a Web Worker as WASM, fetched on the first build and cached. It
  covers, each as a separate program compiled by IL2Native:
  - MSBuild's restore and build of a project, with NuGet fetching and caching packages;
  - the language compiler, source generators and analyzers;
  - IL2Native itself.

  Users of a built program never download the toolchain.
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
  largest test programs), on CI runners, with ratios against a baseline taken on the same runners.
- **A change that slows a benchmark or adds a frame spike is not done.**
- **Compile time and memory** are first-class. The bar is the whole compilation: faster and in less memory than
  NativeAOT's compilation of the same program for the same target. No change may regress compile time beyond a few
  percent without the owner's say-so.

---

## 16. Testing and evidence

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
  under load, the memory model's edge cases, the import cache and parallel compilation (each mode byte-identical to the
  plain compile), plugins, and determinism in both modes.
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
- **Heavy runs go on CI**: suites, benchmarks, the self-host. Local runs are small repros, one heavy job at a time,
  with a capped heap.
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

These are separate projects, not part of IL2Native, and they exist or would exist without it. Each is an ordinary .NET
library or application; the compiler knows nothing about any of them. IL2Native makes programs built on them run
faster, smaller and leaner, and they are good real-world tests, but no requirement in sections 1–18 depends on them.

- **libgodot through 2dog:** a NuGet package that embeds libgodot (Godot built as a library) as a native library and
  ships its C# bindings; a game is a .NET program that references it. 2dog works under .NET without IL2Native;
  IL2Native compiles such a game, with libgodot's WASM build, to run in a browser.
- **Bazoodle:** a game platform whose API and web UI are libraries a game uses. Its networking (the "Invisible API")
  is an example plugin pass (section 12.1): for every property, its readers and writers, the condition each read runs
  under, which writes depend on input or hidden values, and which per-tick code has a closed formula of time.
- **A web framework:** a library that gives C# code the page (DOM, events, HTML and CSS) through host imports, so a
  site or web app is a .NET program compiled to WASM plus plain HTML and CSS, with no runtime and no garbage collector.
- **A desktop app framework** in the manner of Tauri: one language for both ends, the web front end compiled to WASM and
  the back end compiled to a native executable, both with the speed usually reached only by a low-level language.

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
