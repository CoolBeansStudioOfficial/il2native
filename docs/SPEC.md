# IL2Native specification

IL2Native compiles .NET programs ahead of time into small, fast programs with no garbage collector and no .NET
runtime. A developer installs one package. The next publish runs faster, is smaller, uses less memory, and behaves
the same.

This document defines what IL2Native is. It is the only source of design instructions.

---

## 0. How to read this document

**Kinds of statement.** Unmarked statements are **laws**: they hold in every commit. A **target** is a measured
result that a gate requires (section 18). A **hypothesis** is believed but unproven. Section 19 lists every
hypothesis, the experiment that settles it, and what happens if it fails.

**When statements conflict**, the earlier in this list wins, and the conflict is reported to the owner:

1. The first law (section 1.2) and memory safety.
2. No garbage collector.
3. Determinism.
4. The architecture (sections 7 to 9).
5. Speed, frame times, size and memory of the output.
6. Build speed and build memory.
7. The order in which features arrive.

**Authority.** Only the owner changes this document. A ruling takes effect when it is written here. A ruling that
exists only in a chat, a plan, a memory file or a code comment is not in force.

**Silence is a question.** If this document does not settle something that would be costly to reverse, stop and ask.

**Terms**

| Term | Meaning |
|---|---|
| **Stock .NET** | What the same project gives when built and run with Microsoft's SDK and runtime, without IL2Native |
| **Program** | The IL assemblies being compiled, including every assembly they reference |
| **Target** | The architecture, platform, ABI and features the output is for |
| **Output** | What a build produces for one target |
| **Host** | What loads and calls a WASM module: a page, a WASM runtime or an application |
| **Native library** | Code that is not .NET, shipped for the target |
| **Definition** | The single description of the compiler, written as rules (section 8) |
| **Executor** | What runs the definition on one kind of device: GPU, multicore SIMD, single-core SIMD or scalar |
| **Attempt** | One run of the whole pipeline on one executor |

---

## 1. Purpose

### 1.1 What it is for

C# is absent from many places because of its runtime and garbage collector, not because of the language. IL2Native
removes both without asking anyone to rewrite code. It makes .NET a practical choice for games, web pages, desktop
applications, services, and libraries called from other languages.

It is a general compiler. It knows no engine, framework, product or library by name.

### 1.2 The first law

**Installing IL2Native never introduces an error, a warning or a behaviour that stock .NET would not have given.**

- **Nothing is asked of the programmer.** No attributes, annotations, configuration, code changes or special
  knowledge. Whatever a program needs is detected and included automatically.
- **Behaviour is what the developer told the program to do.** How and when the runtime does its own work is not
  behaviour. If IL2Native can do what was asked faster, it does.
- **IL2Native may differ only where .NET itself makes no promise**, such as when an unreachable object is finalized,
  the value of an object's hash code, or the last digit of a trigonometric function.
- **Succeeding where stock .NET fails is allowed.** The law forbids being worse, not being better.
- **Build notes are informational.** Anything IL2Native has to say appears as an information message or in the build
  report, never as a warning or error, because many projects treat warnings as errors. Errors are reserved for input
  that is invalid or missing, where the stock build would also fail.
- **One exception.** A native publish produces output for one platform. Where a stock publish without a runtime
  identifier gives an `App.dll` that runs on any platform with .NET installed, IL2Native's runs on the build
  machine's platform, as NativeAOT's does.
- **A program stock .NET runs and IL2Native does not is a defect in IL2Native.** There is no second compiler or
  runtime to fall back to.

### 1.3 Requirements

| | Requirement | Section |
|---|---|---|
| **R1** | Every program stock .NET runs on a target compiles for that target and behaves the same | 3 |
| **R2** | No garbage collector of any kind. Memory is managed by ownership decided at compile time | 5 |
| **R3** | The output beats NativeAOT on speed, frame times, size and peak memory | 15 |
| **R4** | The compiler is one massively parallel pipeline, and builds faster than NativeAOT | 7, 8, 15 |
| **R5** | Output is identical for identical inputs, and programs compute identical results on every machine | 4 |
| **R6** | Platforms can extend the compiler with whole-program analyses | 12 |
| **R7** | The compiler compiles itself and the .NET build toolchain, and runs in a browser | 14 |

### 1.4 Out of scope

- Reading source code or project files. The compiler takes IL.
- .NET Framework, and .NET versions older than section 10 reaches.
- Debugging, profiling and hot reload of the output beyond section 3.8. Developers do these on stock .NET, which
  `dotnet build`, `dotnet run` and `dotnet test` continue to use unchanged.
- WasmGC, WASI and the WASM component model.

### 1.5 Versions

- **V1:** the in-house WASM back end, native output through LLVM, and the package.
- **V2:** in-house native back ends that replace LLVM one platform at a time, behind the same interfaces.

---

## 2. The compiler from outside

### 2.1 Inputs and outputs

The compiler is a library. It takes assemblies, native libraries, portable PDBs, a target description, options and
plugins. It returns output files, diagnostics, a source map and a build report. A command line (`il2native
<assemblies> -o <output>`) and the package (section 13) are thin layers over it.

The caller supplies bytes. Containers such as NuGet packages and compressed embedded PDBs are unpacked before the
build starts.

**All input is untrusted.** Malformed input gives a diagnostic, never a crash, a hang or an out-of-range access.

### 2.2 Target description

One resolved description fixes the architecture, pointer width, ABI, data layout, features, output kind and host
interface. Every feature is **required**, **permitted** or **forbidden**. The build never infers the target's
features from the machine doing the build. If two settings are incompatible, the diagnostic names both. The compiler
never silently weakens semantics or uses a forbidden instruction.

### 2.3 Options

Every option has a default that needs no attention. These are all of them:

| Option | Default | Effect |
|---|---|---|
| Target, output kind, features | From the project | Section 2.2 |
| Determinism | On | Off removes the run-time rules of section 4.2 |
| Strict trimming | Off | Trims where reflection cannot be followed, and accepts the difference |
| Memory limits | The target's | Initial and maximum memory |
| Checked build | Off | Verifies counts and poisons freed memory at run time, for testing |
| Debug information | On | Section 3.8 |
| Plugins | None | Section 12 |

There is no option for an individual optimization or for choosing an executor. Settings that stock .NET already
defines, such as invariant globalization or threads in the browser, are read from the project and honoured.

### 2.4 Build report

Each build can produce a report listing what was kept and why, the size of each part, places where reflection could
not be followed, whether the program is open (section 3.6), allocations and stores that no ownership proof covered,
and the executor used. Diagnostics have a stable id, a severity, a message and a source location or member.

---

## 3. Behaviour

### 3.1 Coverage

IL2Native implements ECMA-335 as the CLR runs it: every type, instruction, generic form, exception construct and
metadata feature, from any language compiler. Each program uses the libraries of the .NET version it targets.
Section 10 says which versions are covered.

Stock .NET is the oracle. For each input, a program's console and file output, calls to hosts and native libraries,
exceptions with their types and messages, reflection results and exit code match stock .NET's.

### 3.2 Numbers and layout

Integer and floating-point operations are the CLR's. Layout and pointer width are the target's, and match stock .NET
for that target. Where stock .NET has no build for a target, layout follows NativeAOT's rules for its pointer width.

### 3.3 Exceptions

- Exceptions run in .NET's two passes. Filters run before the `finally` blocks they would unwind.
- Code that does not throw pays almost nothing for exception support.
- An exception that escapes the program is reported as .NET reports it, with a stack trace.
- Exhausted memory throws `OutOfMemoryException`. Stack overflow ends the program.

### 3.4 Static constructors

They follow .NET's rules for timing, single execution and thread safety. The compiler may run an initializer at
build time when it can prove that nobody could observe the difference.

### 3.5 Reflection

The compiler keeps every type and member that reflection can be shown to reach, honouring the trimming annotations
libraries already carry. When it cannot follow a use of reflection, it does not guess. The program becomes open.

### 3.6 Open programs

Most programs are **closed**: everything that can run is known at build time. A program is **open** if it can reach
an operation whose code cannot be known until run time:

- loading an assembly the build cannot identify;
- generating code with `Reflection.Emit` or `DynamicMethod`;
- reflection whose possible targets cannot be bounded;
- making a generic instance whose arguments cannot be bounded, when shared code cannot serve it.

The compiler detects this itself. An open program also carries:

- the metadata and unused IL of every assembly stock publish would make available to it, including the parts of
  .NET's own libraries it does not use, so any member can still be found and run;
- a way to run that IL. This is **IL2Native itself** on WASM, and on native targets with an in-house back end. On V1
  native targets it is an **IL interpreter**. The interpreter is removed from each platform when its in-house back
  end arrives, except where the platform forbids programs from creating code.

In an open program, every type and member that added code could use keeps its full .NET meaning: it may be
subclassed, called, read or written by code that arrives later. Optimization assumes nothing that such code could
break. Code added at run time is compiled against the running program's recorded facts and does not restart or
recompile it. On WASM, every worker has an added module in the same table positions before it can call into it.

Openness must be detected precisely, because .NET's own libraries contain these operations on paths most programs
never take. A branch on `RuntimeFeature.IsDynamicCodeSupported` takes the path that generates no code, which its
author wrote to do the same work. Any other use of that value reads what stock .NET gives. `Expression.Compile` uses
the expression interpreter in .NET's own libraries.

### 3.7 Platform features

A program gets what stock .NET gives it on that target.

- **P/Invoke** follows the CLR's marshalling rules, generated at build time. A library missing at run time fails as
  it does under .NET.
- **COM** works on Windows, in both its built-in and source-generated forms. It is included only when used.
- **C++/CLI** assemblies work on Windows. The build splits each one. Its IL is compiled like any other. Its machine
  code becomes a native library with the IL removed, and calls in both directions are connected through the
  assembly's own transition tables.
- **Globalization.** The invariant culture is built in. Other culture data, and the current culture, come from the
  operating system on native targets and from the browser's internationalization APIs on WASM. None is shipped with
  the program.
- **`Assembly.Location`** gives the path stock publish would give. If the program can read that file, it is shipped
  there.

### 3.8 Debug information

Every emitted instruction maps to its source file and line. Stack traces show methods, files and lines when PDBs
were supplied. WASM output has a name section and a source map. Native output has the platform's debug format.

---

## 4. Determinism

### 4.1 Builds

The same assemblies, target, options, plugins and compiler version give the same bytes. The machine, operating
system, executor, worker count, load and available memory never affect them.

### 4.2 Programs

With determinism on, which is the default, a program given the same inputs computes the same results on every
machine that runs that output:

- Floating-point results are bit-identical. Relaxed instructions are not used. A NaN produced by arithmetic has the
  bits of .NET's `double.NaN` or `float.NaN`. Loading, storing, copying and reinterpreting a value never changes its
  bits.
- Math functions are IL2Native's own code, never the platform's.
- String hash codes use a fixed seed. Object hash codes come from a counter.
- Nothing IL2Native adds depends on a memory address.
- When an object dies is decided by the program's statements (section 5), not by load or timing.

These are inputs, not results: time, randomness, the current culture and all culture data except the invariant
culture's, time zones, environment, files, the network and the host.

These stay outside the guarantee: the outcome of a data race and anything derived from thread order; the depth at
which the stack overflows; the point at which memory runs out; addresses the program itself reads; and hardware
instructions the program calls that are defined as approximate. Permitted features are chosen at build time. Code
that asks at run time which instructions exist gets the target's answer, not the machine's.

Turning determinism off removes only the first three rules. Behaviour is then still what .NET allows.

---

## 5. Memory

### 5.1 The guarantee

- **An object dies at the statement that removes the last path to it.** There is no collector, no background work,
  and no deferred freeing. Nothing ever scans the heap to find garbage. The only search is the local decision of
  section 5.6.
- **Proofs remove the cost.** The compiler proves at build time who keeps each object alive. A reference count
  exists only where a proof does not. The target is to remove nearly all count operations.
- **A failed proof costs time, never correctness.** No program is rejected or changed because it is hard to analyse.
- **No spikes from the memory system.** Destroying objects the program let go of is the program's work, and takes
  time in proportion to their number. Time spent *deciding* whether something is dead is IL2Native's, and section
  5.6 says how it is held down.

### 5.2 Ownership

- Each heap object has owners. An **owner** keeps it alive. A **borrow** uses it at no cost while an owner is known
  to exist.
- Every operation states whether it owns or borrows each operand and its result. Every method has such a contract
  for each parameter and its result. Where two sides disagree, the compiler inserts a count.
- **Keepers.** Every borrow names what keeps its object alive and what would end that. If a statement could end the
  keeper while the borrow is in use, the borrow first becomes an owner.
- **Last use.** A local or argument stops being a path after the last use of its value in the method's IL. Ownership
  belongs to the value, not to the slot that holds it. An owner at its last use passes its ownership on instead of
  counting. Inlining and optimization never move a death the program can observe.
- **Variants.** A method may be compiled more than once for different ownership contracts when that pays. Its public
  entry keeps one standard contract.
- **Exceptions count as paths.** Borrows hold through filters, handlers and unwinding.
- **Order.** A store secures the new value before releasing the old one. A release may run user code, so it is
  treated as a call.
- No run-time test decides whether something may be borrowed.

### 5.3 Values

Structs are stored inline and copied as the CLR defines. One that contains references carries their ownership.
Boxing allocates an object. An object that never leaves its method needs no heap allocation.

### 5.4 Verification

Every method's ownership is checked on every path, in every build, before code is emitted: each owned value is
released exactly once, and each borrow has a live keeper. A failure is a compiler defect and stops the build.

### 5.5 Cycles: proofs

The compiler finds which types can hold references that lead back to themselves. Other types pay nothing.

For the rest, it proves properties that make cycle checks unnecessary. The families are: objects still under
construction; parts held by exactly one owner; references that only point down a structure; references from a part
back to its owner; reversing or splicing a chain; data that is never written after it is built; and data that lives
as long as the program. Each omitted count records the proof that replaces it and what would invalidate it. A count
may be omitted only if, for the reference's whole life, a counted keeper protects its target, or its holder is
certain to be among the objects section 5.6 examines.

### 5.6 Cycles: where no proof applies

When a counted reference to an object of a cyclic type is removed, and no proof shows that the object survives or
that it is not on a cycle, the statement decides at once:

1. Consider only objects reachable from the one cut loose, through types that can lie on a cycle with it.
2. The object is dead when nothing outside its own cycle, and no root, refers to that cycle. References whose counts
   were omitted are included.
3. If it is dead, destroy the cycle, and apply the same rule to what it referred to. Otherwise change nothing.

Cuts are decided one at a time. A dependent handle keeps its value alive only while both the handle and its key are
alive by other means, and the decision treats it that way rather than as an ordinary reference.

This is always correct. It can be slow, and no run-time method can be both immediate and fast for every possible
program. So decision time is treated as follows:

- The build report names each store that can reach this path and the proof that failed.
- **Target:** programs in the corpus (section 15.1) spend no measurable frame time deciding.
- A real program that does is a defect in the proofs. The fix is a proof for that class of program, never an
  exception to this section and never a deferred check.

### 5.7 Destruction

Destruction never recurses on the machine stack. A dead object's children are released in field order. Freed memory
is reused, and the heap stays compact.

### 5.8 Finalizers

- A finalizer runs once, when its object dies, at the statement that caused it. Objects still alive at exit are not
  finalized.
- **One finalizer runs at a time** in a program, in order of death, as on .NET's single finalizer thread. If another
  is running or waiting, a later one runs as soon as the earlier ones finish. `GC.WaitForPendingFinalizers` waits
  for all of them.
- It sees what it would see on .NET's finalizer thread: that thread's identity, thread-local and async-local state.
  It does not hold the interrupted code's locks.
- **If it has to wait**, it does what its code says: it waits. The interrupted code continues. If the wait was for a
  lock that code holds, the finalizer continues at the statement that releases it. Otherwise, it continues when what
  it waits for happens. Sleeping, yielding, and looping until other code changes something all count as waiting. A
  finalizer that could wait is compiled so that it can pause and resume, which needs nothing from the browser.
- When a cycle dies, its short weak references are cleared, its finalizers run, and what they did not revive is
  freed.
- An exception that escapes a finalizer ends the program, as under .NET.

### 5.9 Weak references and GC APIs

Weak references, GC handles, `ConditionalWeakTable` and dependent handles keep their .NET meaning. A short weak
reference reads empty before any finalizer of the objects that died with its target runs. GC APIs keep their
documented effects and report IL2Native's allocator where they return figures.

### 5.10 Unsafe code

Objects never move. A pointer, `ref` or span into an object keeps it alive for as long as .NET would. Pinning is
therefore free.

---

## 6. Threads

- **Threads are real.** On native targets they are the platform's. On WASM they are workers sharing one memory, used
  when the project enables threads as stock .NET defines. Without them, a program behaves as .NET's single-threaded
  browser build does, except that waits it would refuse can suspend instead (section 6.1).
- **Code that shares nothing pays nothing.** The compiler proves which objects, statics and allocation sites a
  second thread can reach. Only those use atomic operations. A program that only one thread can enter contains none.
  On native targets, exports and callbacks given to native code can be entered from any thread.
- **Reading a shared reference is safe.** Loading it and securing its object is one indivisible step with respect to
  any store that replaces it. Nothing is freed late to achieve this.
- **Targets:** enabling threads does not slow single-threaded code. Independent work on N threads approaches N times
  the speed.
- **.NET's memory model and synchronization apply.** Racy code stays memory-safe, never hangs because of IL2Native,
  and finalizes each object once.
- **Shared cycles.** The decision of section 5.6 on objects that several threads can reach excludes changes to the
  references and counts it examines. It cannot deadlock with itself or with user locks.
- **Async** follows .NET: a continuation runs where its synchronization context or scheduler puts it.

### 6.1 Waiting on a browser's main thread

A page's main thread may not sleep. When C# there waits for something unfinished:

1. **It suspends** if only WASM code lies between the wait and the entry from the page. The page stays live.
   Completions and queued continuations are delivered. User input events are held until the wait ends. If the page's
   own code calls an export meanwhile, it runs at once on its own stack.
2. **Otherwise, with threads enabled, it spins.** Timers, network and file operations complete on workers. While
   spinning, it carries out work that workers send to the main thread.
3. **Otherwise nothing could finish the work**, and the program gets the exception stock .NET gives in the browser.

Each suspended entry has its own stack in linear memory. An export the host calls synchronously stays synchronous.
Entries that may suspend are called through an asynchronous form.

---

## 7. Architecture

### 7.1 Principles

- **One definition.** The compiler is described once, as rules over tables. Every executor runs that description.
- **Parallel first.** The pipeline is shaped for thousands of simultaneous operations. A scalar run is slower than a
  compiler designed for one core would be. That is the accepted price. No rule, stage or algorithm is changed or
  duplicated to help scalar.
- **One program.** The whole compiler, from input bytes to output bytes, is expressed in a few general parallel
  forms (section 8.3) and compiled as a single program. Stages say what must be true, not where kernels begin and
  end.
- **Straight through.** Each stage is a function of the previous stage's output, which carries forward everything
  still needed. No stage reads another's private state, and none runs twice in an attempt. This is what allows
  everything else: stages that are pure functions can be merged, started early, retried and compared across
  executors. One hidden dependency on an earlier stage loses all four.
- **One submission.** On a GPU, a WASM build is a single operation: the assemblies and the complete list of kernels
  go in, and the finished program comes out. The CPU makes no decision in between. This is why Canopy exists and why
  the WASM back end is written in it.
- **Resident.** Once the input is on the device, everything stays there until the pipeline publishes.
- **Three parts.** Only the front end knows IL. Only a back end knows its target. The middle end knows neither.

### 7.2 The pipeline

```text
load → outline → import → scan → freeze → solve → select → plan → lower → encode → link → publish
└──────── front ────────┘ └────────────── middle ──────────────┘ └──────── back ────────┘
```

| Stage | Produces |
|---|---|
| **Load** | Metadata tables for every assembly, with resolved references between them |
| **Outline** | For every method body, what it could refer to. Then the set of definitions that could possibly be reached. This deliberately over-estimates, and works on definitions, never on generic instances |
| **Import** | Typed SSA for every body in that set, each imported once, with generic operations left symbolic |
| **Scan** | The program's exact contents: reached methods, constructed types, generic instances, dispatch targets, features used, and whether it is open |
| **Freeze** | An immutable **Program** with a final identity for everything in it |
| **Solve** | One **Solution**: ownership, aliasing, effects, escape, thread sharing, cycles and value facts |
| **Select** | The transformations plugins chose, checked against the Solution |
| **Plan** | Which bodies to emit, in which variants, what to inline, and what can share code |
| **Lower** | Optimized low IR, with every count, check and runtime call explicit |
| **Encode** | Code fragments with symbolic references. On native targets, LLVM IR |
| **Link** | Final addresses and the finished file |
| **Publish** | Output, diagnostics, source map and report, delivered together or not at all |

The type system, including layout, generics and dispatch, is part of the definition. Its algorithms are ported from
NativeAOT, whose own implementation is used only as a test oracle.

### 7.3 Closed world

- Scan finds everything by one fixed point over reachability and the facts that affect it. Nothing is guessed later.
- Each operation has one rule that declares everything it might need. Later stages use the same rule to choose among
  those alternatives.
- After Freeze, stages only narrow. A stage that needs something undeclared has found a compiler defect: the build
  stops and names the item, the operation and the rule. **Nothing resumes, retries or goes back to supply it.**
- A type counts as constructed only where something constructs it. Being mentioned in metadata, or being a possible
  dispatch target, is not enough.
- Sets that grow too large become "unknown", which includes every possibility. A limit may lose precision, never
  behaviour.
- Generic instances are created only when reached. Endless families, and instances that do not pay for their own
  code, use shared code with run-time type records.

### 7.4 Program representation

- Everything is a row in a typed table: assemblies, types, methods, blocks, operations, values, facts, fragments.
- Identity comes from meaning: assembly, member, type arguments and generated origin. Arrival order, addresses and
  hashes never decide an identity or an order.
- Every operation keeps its origin: the IL instruction and source position, or the rule and operations that
  generated it.
- One IR covers the pipeline in three forms: typed SSA, SSA with ownership, and low IR. Each has a verifier and a
  text form generated from its table declarations.
- A frozen table is never changed. A transformation writes new rows and maps them to the old ones.
- Limits follow the input's size or a published format, never a convenient bit width.
- There is no process-wide mutable state. Concurrent builds in one process cannot affect each other.

### 7.5 Solve before change

- The Solution fixes method contracts and whole-program facts. It is published once and complete.
- Facts that depend on each other are solved together. An unfinished proof is never used as evidence, including for
  itself.
- After inlining and optimization, Lower places counts once per method, using that method's final code and the
  Solution's contracts.
- Any later edit keeps the proof valid or is not made.

---

## 8. Rules and executors

### 8.1 Canopy

Rules are written in **Canopy**, a rule language in C# with its own compiler. It is a separate project that
IL2Native depends on, specified in `docs/CANOPY.md`. It knows nothing about IL or compilers, and lives in this
repository until gate 0 closes and its interface is stable.

A rule reads tables and selects facts:

```csharp
// A call in a live method makes its target live.
[Rule]
static Facts<Live> CallsReach(Table<Call> calls) =>
    from call in calls
    where call.Caller.Live
    select new Live(call.Target);
```

- **Rules have no side effects.** Each is a function of the facts it reads, as each stage is of the one before.
- **Rules contain no layout and no device code**, and no hints for a particular device.
- **Rules are reviewable.** Someone who knows IL and SSA but not GPUs can check a rule against this document.
- If a rule cannot be expressed or is too slow, Canopy is improved, on every device. The rule is never worked
  around.
- In scalar mode, rules run as the C# they are written in and can be stepped through.

### 8.2 Parallel by design

- **Every rule takes one of the forms in section 8.3.** One that seems to need another is a design question for the
  owner.
- **The unit of parallelism is the row**: an instruction, value, block, method, type or call. Compiling several
  programs at once is not a substitute.
- **Depth is known.** It is the longest chain of steps that must wait for each other. Every repeat names what bounds
  it, and Canopy derives the rest. Depth may grow with the logarithm of the row count or with a named structure of
  the program, such as call depth. It may not grow with the number of rows.
- **A sequential loop** stays within one row and below a stated small bound.
- **Work stays within a stated factor** of the best sequential algorithm's.

### 8.3 The general forms

Compilers are traditionally written as branches: look at one thing, decide, move to the next. Here every rule
becomes one of five forms, each of which runs in parallel over whole tables. **There is no sixth form and no stage
is exempt.**

| Form | Replaces | How it runs |
|---|---|---|
| **Lookup** | A branch on what a row is | The decision is data. Every row reads its answer from a table, computes both sides and selects, or is grouped with rows of its kind |
| **Join** | Following references one at a time | Every reference is matched to its target at once |
| **Tree** | A chain of steps, each needing the last | Solve for every possible input, combine up a tree, select on the way down |
| **Rounds** | A worklist | Every known fact spreads at once, until nothing changes |
| **Placement** | Appending to a growing output | Compute all sizes, then all positions, then write everything at once |

**Tree is the preferred form for any dependency.** A chain of n steps takes about log n rounds. It applies when:

- the possible states are few, or split into small independent facts such as "this parameter is owned or borrowed";
- combining two answers is associative and gives one of bounded size;
- the tree comes from real structure: a sequence, loop and handler nesting, dominators, inheritance, or the call
  graph after recursive groups are collapsed. Something shared is computed once. A shared graph is never copied out
  into a tree;
- edges outside the tree are named, and the rule says how they are resolved.

**Rounds is the form for what cannot be a tree**, such as reachability, where conditions depend on each other. The
rule names what bounds the number of rounds and how long chains are shortened. Where a device cannot loop by itself,
a repeat records a fixed number of rounds in advance, and unused rounds do no work. The last one also checks whether
anything changed. If something did, the attempt publishes nothing and starts again from the inputs with a larger
bound. A bound never cuts an answer short.

The whole pipeline in these forms:

| Stage | Main problem | Form |
|---|---|---|
| Load | Finding rows and names in metadata | Placement, join |
| Outline | Finding where instructions start; what could be reached | Tree over bytes; rounds |
| Import | Stack contents, then SSA | Tree over each block's stack effects; tree over dominators |
| Scan | Reachability, types and generic instances together | Rounds |
| Freeze | Final identities | Sort, then placement |
| Solve | Ownership, effects, aliasing, escape, cycles | Tree over collapsed call groups; rounds inside a group and for facts with many states |
| Select | Choosing among plugin transformations | Join, lookup |
| Plan | Inlining, variants, shared bodies | Tree over call groups; sort and join |
| Lower | Rewriting operations; placing counts; packing locals | Lookup; tree over control flow; tree over dominators |
| Encode | Instruction selection; structured control flow | Lookup; tree over dominators |
| Link | Sizes, addresses and references | Placement, join |

Running a static constructor at build time is the only step that simulates a program. Each one is a row, limited to
a stated number of steps. One that needs more runs when the program does.

### 8.4 Compiling the pipeline into kernels

Canopy sees every rule of every stage at once, with the plugins', and generates kernels from the whole.

- **Kernels ignore stage boundaries.** Steps are merged wherever that is faster, including across stages. For
  example, one kernel may import a method body, compute its local facts and prepare its lowering.
- **Tables exist only when needed.** A table that merged steps pass between them is never stored. Tests, reports and
  plugins that ask for one cause it to be stored, and doing so changes no result.
- **Repeats merge too.** Fixed points over the same rows share their rounds, and one kernel may run several rounds.
- **Work may start before it is known to be needed.** A step may run for every candidate, with the unneeded results
  dropped once a later step decides. This is the tree form applied to the pipeline itself. It is done only where the
  estimated waste costs less than the wait it saves. Dropped results leave no trace.
- **Meaning never depends on merging.** The rules define the result. Every way of dividing them into kernels gives
  the same facts, diagnostics and bytes, and section 7's laws hold for the rules whatever the kernels look like. A
  stage still runs once: merging changes where its work happens, not what it may read.
- **Merging has natural limits.** Sorts, joins and combined results need all their input first. A device limits a
  kernel's size, bindings and memory. Canopy works within these. A rule's author never has to.
- **Division is chosen from measurements** on real programs for each kind of device, when IL2Native is built. The
  unmerged form is always available for debugging, and tests compare the two.
- **Plugins** are merged with each other and the compiler's rules when a plugin's kernels are built, never by
  editing a rule. If a combination has not been built before, its rules run as kernels of their own beside the
  compiler's.

### 8.5 Executors

| Preference | Executor | Notes |
|---|---|---|
| 1 | GPU | Through CUDA on NVIDIA hardware where that is faster, and WebGPU everywhere else, browsers included |
| 2 | Multicore SIMD | Generated from the same plan as the GPU's kernels |
| 3 | Single-core SIMD | The same code with one worker |
| 4 | Scalar | The rules as written. The reference for tests |

- **One executor runs the whole pipeline**, chosen before it starts by estimated total time for this build on this
  machine, including transfers and setup. When estimates are missing or close, the table's order decides.
- An executor is eligible only if the device can hold the build. Eligibility also covers the caller: compiling added
  code inside a synchronous call (section 3.6) needs an executor that can finish synchronously.
- An executor supplies the vocabulary and knows no compiler rule or table by name.
- **The whole attempt is recorded before it starts**, repeats included. How much work each kernel does is decided on
  the device, from counts earlier kernels wrote. The host never reads a result to decide what happens next. If a
  device's time limit forces the recording to be split, the parts are submitted together and nothing is read between
  them.
- **Memory.** The attempt gets one allowance. Each table takes exactly its size from it once the device has computed
  that size, so only the total can run out. The size actually needed is reported.
- **Failure.** If the device is lost or runs out of room, the attempt is discarded and the build starts again from
  its inputs, with more room or on the next eligible executor. Partial results are never moved or published.
- **Executors agree.** Every executor gives the same facts, diagnostics and bytes. Any difference is a defect.

### 8.6 The native back end and the CPU

On native targets the pipeline runs on the selected executor through Encode, which produces LLVM IR. That is
transferred to the CPU once, where LLVM and the platform linker finish the build. This is the only point at which
work leaves the device, it happens only for LLVM, and nothing returns. The cost is part of the executor estimate.
The WASM back end stays on the device to the end.

---

## 9. Optimization

- Target-independent optimization happens in the middle end, for every target: inlining, devirtualization, escape
  analysis, specialization, constant evaluation, redundant load and check removal, dead code removal, vectorization,
  and running initializers at build time.
- A back end improves only what is specific to its target.
- Only reached code is emitted. Every emitted body has a recorded reason.
- Bodies are shared when they are proved equal in everything that matters. A hash suggests candidates and proves
  nothing.
- No optimization changes behaviour, and none has a switch.
- Optimizations match patterns of IL or IR. None names a library's type or method, except through the intrinsic
  table, where each entry states its reason.

---

## 10. Libraries

- **.NET's libraries are Microsoft's**, compiled like any other IL, in the version the program targets.
- **CoreLib changes** exist only where the runtime differs, or where a change makes output better without changing
  behaviour. Other libraries change only at the runtime boundary.
- **One set of changes serves every version.** A change names the members it applies to and gives replacement C#,
  with conditions where versions differ. A generator applies the set to each covered version's assemblies. Nobody
  edits a version by hand.
- **New .NET versions are picked up automatically.** The generator runs on each new release. A change that no longer
  matches exactly what it expects stops that version and names the member. It is never applied approximately or
  skipped.
- **How far back.** Every version Microsoft supports is covered. Older ones are added from newest to oldest,
  stopping at the first for which more than one change in ten needs a condition of its own. That is where automatic
  upkeep stops being automatic. Nothing before .NET 5 is considered.
- **Versions the package has not seen.** A project on a newer servicing release uses the newest prepared release of
  the same version. For a project on a version that is not covered, the package does nothing, says so in an
  information message, and leaves the stock publish as it was.
- **The runtime** covers allocation, counts, cycles, exceptions, threads, type records and finalizers. It is written
  in C#, compiled with the program, and contains only what the program uses.
- **The platform layer** is the only target-specific part of the runtime. On native targets it uses the platform's C
  library and .NET's own portable native sources. On WASM it uses host imports.

---

## 11. Back ends

Every back end consumes the same verified low IR and target description. Adding one changes nothing in the front or
middle end.

### 11.1 WASM

- **Module.** The back end writes one core WASM module for wasm32 or wasm64, linking native libraries built for
  WASM. No external optimizer is needed. A native library shares the program's memory, or has its own with values
  copied across, as its build requires. Every form of native input stock browser projects accept is accepted.
  Imports are the host's functions and native libraries' exports.
- **Features** follow section 2.2. Exceptions use native WASM exception handling. A target without it uses an
  equivalent lowering.
- **State.** All program state is in linear memory and mutable globals. Code added at run time (section 3.6) is the
  one exception. The program keeps an ordered list of added modules in linear memory.
- **Exports.** `[UnmanagedCallersOnly]` methods become exports. An exception that escapes one ends the program, as
  under .NET, after its type, message and stack trace are reported to the host.
- **Host interface.** IL2Native implements .NET's own browser host interface: its loader API, `[JSImport]` and
  `[JSExport]`. Any program or framework written against that interface works, with no knowledge of it in the
  compiler. Programs may also be loaded directly through a small documented set of imports.
- **Version.** Each module records its compiler and ABI versions. A host refuses one it does not understand.
- **Target:** a program that prints one line is under 25,691 bytes before compression.

### 11.2 Native through LLVM

- **There is no list of supported platforms.** IL2Native emits LLVM IR for the requested target. A platform is
  available when LLVM can target it and .NET's portable native sources build for it. No rule names a platform beyond
  its target description.
- Output is an executable or a shared library.
- LLVM receives finished decisions about ownership and semantics. The back end tells it only what the compiler has
  proved. LLVM must preserve releases, checks, floating-point results and ordering.
- LLVM, its options and the linker are pinned inputs.
- A WASM build needs no LLVM.

### 11.3 In-house native back ends (V2)

Each replaces LLVM for one platform and runs on every executor, like the WASM back end. It must pass the same tests
and beat the LLVM back end's build time without producing slower programs. The low IR contract, text form and
conformance tests are published so others can write one.

---

## 12. Plugins

A plugin teaches the compiler about a platform. It is a .NET library with a versioned interface and three parts:

| Part | Written in | Runs | May do |
|---|---|---|---|
| **Declare** | C# | Before the pipeline | Supply options and tables, and name every root, import, export and function (as IL) that its rules may add. Outline treats all of them as possibly reached |
| **Rules** | Canopy | Inside the pipeline, on any executor | See below |
| **Finish** | C# | After publication | Turn the plugin's published tables into extra files |

Plugin rules join the pipeline at two points:

- **In Scan**, they add declared roots, imports and exports, and possible transformations, as operations are
  reached. They state each one's effects. They cannot rely on something *not* being reached.
- **In Select**, they read the Program and Solution, compute their own facts, and choose among the declared
  transformations. They may also produce diagnostics and custom sections for the output file. Every choice is
  checked against the facts it depends on, including the effects of other choices.

Plugins can read reachability, call targets, reads and writes, aliasing, ownership, escape, control conditions,
thread sharing, values that depend on scheduling, loop recurrences and source origins. "Unknown" is distinct from
"none".

A plugin cannot add undeclared code after Freeze, change the compiler's own facts, or alter behaviour outside its
declared transformations. An invalid declaration is reported with the reason it fails. A build with plugins uses the
same pipeline and executors as one without.

---

## 13. The package

- **One step.** The developer adds the package to a project. The next `dotnet publish` uses IL2Native. Nothing else
  to install or configure. The package supplies the compiler, LLVM, the linker and everything needed to link, for
  every target it offers, from any build machine.
- **Projects of every kind stock .NET can publish** work: console, service, web server, desktop, browser and
  library. Publish settings already in the project keep their meaning.
- **Shape of the output.** Files are where stock publish puts them. Where stock publish gives `App.dll` to be
  started with `dotnet App.dll`, that command still works on the target platform, through a small starter.
- **Default target.** The project's runtime identifier, or the build machine's if none is given. Browser projects
  use the WASM back end.
- **Removing the package** restores the stock result completely.
- Building, running, testing and debugging are untouched. Developers work on stock .NET and publish with IL2Native.

---

## 14. Running the compiler anywhere

- IL2Native is written in C# and compiles itself to WASM. It also compiles the parts of Roslyn, MSBuild and NuGet
  that a project build needs.
- A web page can therefore restore, compile and run a .NET project with no server and no .NET runtime. The toolchain
  is downloaded once and cached. Users of the finished program never receive it. An open program (section 3.6)
  carries IL2Native alone.
- Build-time code such as source generators runs inside the WASM sandbox.
- The same toolchain runs headless on servers. Anyone can rebuild a program from its source and check that the bytes
  match.

### 14.1 Snapshots

- A host can save and restore a running WASM program: its linear memory, mutable globals and list of added modules,
  which are instantiated again in the same order.
- A snapshot is taken when all workers are parked at a point whose state is entirely in linear memory, no entry is
  suspended, no host operation is pending and no code is running.
- Objects the host holds are recorded as handles. The host says how each is restored, and a handle it does not
  restore is reported when used.
- Restoring does not undo effects outside the module. The host is responsible for those.
- The toolchain may start from a snapshot of itself. The result must be byte-identical to a fresh start, and a
  snapshot that does not match its inputs is refused.

---

## 15. Performance

### 15.1 The corpus

The **corpus** is a pinned set of real programs: benchmarks, frame-timed scenes, services, desktop and browser
applications, Roslyn, the self-hosted toolchain, and a Stride game. A manifest pins sources, inputs, versions,
settings and reference machines.

"Better than NativeAOT" means **every program in the corpus wins on every measure**. If a program outside it is
found to lose, that is a defect, and the program joins the corpus. Programs are never removed for losing.

### 15.2 Measures

Speed, median, 99th percentile and worst frame time, output size and peak memory are compared with NativeAOT for the
same target on the same machine. For WASM the comparison is NativeAOT-LLVM's WebAssembly build in the same engine.
Where NativeAOT cannot build a program and run it correctly, the comparison is a self-contained stock publish
including its runtime, and the build-speed target does not apply.

Count operations removed and time spent deciding under section 5.6 are recorded for every program.

### 15.3 Build speed

- **Target:** on GPU, multicore SIMD and single-core SIMD, a whole build is faster and uses less memory than
  NativeAOT's build of the same program for the same target on the same machine. LLVM, linking and transfers are
  included.
- Scalar must be correct. Its time is recorded and has no bar.
- The self-hosted compiler is compared with NativeAOT-LLVM's build of the same compiler, using the same executor.
- The public claim is "faster than NativeAOT". A claim against stock publish, which may generate no machine code, is
  made only for cases where it has been measured.

### 15.4 Demonstration

The README shows a playable Stride game, compiled from unmodified release assemblies, against stock .NET and
NativeAOT on one machine. It gives frame times, memory, settings, raw samples and the commands to repeat it, after
verifying that simulation and rendering match.

---

## 16. Testing

- **Stock .NET is the oracle.** Every test program runs under stock .NET and IL2Native, and what they do must match.
- **Upstream suites:** Roslyn's tests that compile and run a program, and dotnet/runtime's runtime and library
  tests, for every covered version. A case is excluded only if stock .NET cannot run it on that target. The reason
  is recorded.
- **Own tests** cover what those do not: ownership, cycles, finalizers, weak references, threads under load, open
  programs, main-thread waits, plugins, determinism, hostile input and packages on clean machines.
- **Executors:** every fixture gives the same facts, diagnostics and bytes on every executor, including after forced
  device loss and exhausted capacity.
- **Order:** results do not change with discovery order, worker count or concurrent builds.
- **Precision:** ordinary programs do not become open, use atomics without threads, or contain code with no reason.
  CI checks named examples of each.
- **Self-hosting:** the self-hosted compiler and the .NET-hosted one give identical bytes.
- **Checked builds** run the whole suite with counts verified and freed memory poisoned.
- **A test is never weakened, skipped or deleted to make a change pass.** One that asserts something .NET does not
  promise may be corrected, with the reason recorded.
- **Claims need evidence.** Report failures and losses as they came out. Label anything unmeasured as unmeasured.

---

## 17. Development

### 17.1 Laws a machine checks

These run on every change, allow no exemptions, and fail the build:

1. The compiler reads no environment variable. Options arrive through one typed record.
2. Dependencies between the three parts point one way. Canopy references nothing in IL2Native.
3. Every stage runs once per attempt.
4. There is no mutable static state.
5. Rules contain no layout, device code or device hints.
6. No rule names a library's type or member outside the intrinsic table.
7. Every repeat names what bounds it, and measured depth and work stay within section 8.2.
8. An undeclared need after Freeze stops the build. No path recovers from it.
9. Executors agree on every fixture, and so do merged and unmerged kernels. A GPU attempt reads nothing back before
   it finishes.
10. The time budgets below hold.

A change to one of these checks contains nothing else and needs the owner's approval.

### 17.2 Feedback speed

Slow feedback is a defect.

| Loop | Budget |
|---|---|
| Build the compiler and run focused checks on a developer's machine | 60 seconds |
| Everything required to merge | 20 minutes |
| One test program, compiled and run | 20 seconds |
| Doubling a stage's input | At most 2.2 times its time and memory |

Meet a budget by fixing the cause, sharing builds or running parts in parallel. Never raise it to let a change
through. Heavy suites, benchmarks and self-hosting run on the owner's homelab, not on the owner's PC.

From gate 0 on, every stage that exists runs over all of Roslyn's assemblies, and its time and memory are recorded.

### 17.3 When to stop

- **A second case of the same kind** ends case-by-case fixing. State the general rule, find everything it covers,
  and implement that.
- **A third fix to one mechanism** means the mechanism is wrong. Bring the owner a design.
- **Twenty commits without movement** on the current gate's measure stops work for review.
- **A placeholder** is allowed only behind the final interface, is listed in the current gate, and is gone before
  the gate closes.
- **An experiment** lives on a branch, answers one written question, and is deleted when answered.

### 17.4 Changes

- Every change names the requirement it serves, the class of input it covers and the measure it moves. Work that
  cannot does not start.
- Replacing something deletes the old version in the same change.
- Nothing known to be broken is merged.
- **Three reference changes** are kept as exercises: add an IL instruction, add an ownership proof, add a target
  instruction. Each touches only its rule, any new table declaration, and its tests. If one needs more, feature work
  stops until it does not.
- No plan, status, handoff or design document is kept in the repository. The one other design document is
  `docs/CANOPY.md`, which covers only that project. CI reports progress from the code.

### 17.5 Prior work

- The codebase starts empty. No code, tests, tools or documents from before this specification are brought in.
- Solved problems are ported from their best source: NativeAOT and ILLink for .NET semantics and trimming, RyuJIT
  for code generation, Lobster and Swift for ownership. Licences are checked and recorded. IL2Native is
  MIT-licensed.
- NetWasm's code may be read. It is never copied.

---

## 18. Gates

Work proceeds one gate at a time, riskiest first. A gate closes when a clean checkout reproduces its evidence and
the owner accepts it. Later work does not begin early. Input that is not supported yet stops the build and names the
operation. Such stops are counted over Roslyn and Stride, so coverage is one falling number. A release has none.

| Gate | Proves | Closes when |
|---|---|---|
| **0. Rules** | Rules are cheap to write and truly parallel | Canopy's own order of work is complete. Roslyn loads, outlines and imports within budget. Reachability in rounds, and ownership by solving all and selecting, run over Roslyn's real call graph and meet section 8.2. All are timed on every executor, with kernels merged and unmerged. On the GPU they run as one submission. The reference changes for an IL instruction and an ownership proof pass |
| **1. Cycles** | The memory model suits real programs | Allocation and pointer-write traces of Roslyn and a Stride game, recorded under stock .NET, are replayed offline. The report counts the deaths and checks that no proof in section 5.5 covers. The owner accepts it |
| **2. Thin whole** | The architecture holds end to end | One WASM program with classes, strings, virtual calls, a cycle, a finalizer and a caught exception matches stock .NET on every executor, using the real memory model. On the GPU, the build is one submission from assemblies to finished module. All three reference changes pass |
| **3. Scale** | The design survives size | Roslyn scans, freezes and solves within budget with no undeclared need. Counts removed are reported |
| **4. Coverage** | Any program compiles to WASM | The upstream suites pass on WASM for the newest .NET version, except cases that need threads or open programs. Roslyn compiles and runs. The size target of section 11.1 is met |
| **5. Threads, plugins, openness** | They fit without changing the pipeline | Section 6's targets are met. A plugin that finds every write that depends on user input works on every executor. An assembly added at run time works. The upstream cases gate 4 left out pass |
| **6. Native and package** | One package serves both outputs | Section 13 holds on clean machines for every kind of project and every covered .NET version. The upstream suites pass on native targets |
| **7. Release** | The claims are true | Self-hosting, the corpus and the demonstration meet sections 14 and 15 |

---

## 19. Hypotheses

| | Believed | Settled by | If it fails |
|---|---|---|---|
| **H1** | One parallel pipeline builds real programs faster than any existing compiler | Gate 0, then every later gate | The owner decides whether the pipeline's shape or its goal changes |
| **H2** | Proofs cover the cycles of real programs, so deciding costs no visible time | Gate 1 | New proof families are designed before the memory model is built |
| **H3** | Ownership can be solved by solving all and selecting, at Roslyn's size | Gate 0 | It is solved in rounds, with its depth measured |
| **H4** | Nearly all count operations can be removed | Gate 3 | The remaining classes are brought to the owner with their cost |
| **H5** | Reading shared references, and deciding cycles on shared objects, stay cheap and free of deadlock | Gate 5 | A new design for shared cycles is brought to the owner |
| **H6** | A native build that goes through LLVM still beats NativeAOT, which does not use LLVM | Gate 6 | The owner decides between less LLVM optimization, earlier in-house back ends, or a WASM-only claim for V1 |
| **H7** | Single-core SIMD beats NativeAOT's build despite a pipeline shaped for parallel devices | Gate 0, then gate 7 | The owner decides whether its bar stays |
| **H8** | Every stage fits the forms of section 8.3, and merging kernels across stages is a large gain | Gate 0 for the first stages, gate 2 for all | A stage that does not fit is brought to the owner. Without the gain, kernels follow stages and nothing else changes |

---

## 20. Examples

These are ordinary programs to the compiler. It contains no knowledge of any of them.

- **Stride:** an existing C# engine and its games, made faster by recompiling.
- **Godot through 2dog:** a game that references Godot as a native library, running in a browser.
- **Bazoodle:** a platform where people make, share and play networked games in a browser. Its plugin derives
  networking from ordinary game code.
- **A web framework:** C# that works directly with the page.
- **A desktop framework:** a native C# program using a browser engine for its interface, sharing its code with a
  website.

## Sources

- ECMA-335, and the CLR's documented additions to it
- dotnet/runtime: NativeAOT, ILLink, RyuJIT, the libraries and their tests
- dotnet/roslyn and its tests
- Lobster memory management: <https://aardappel.github.io/lobster/memory_management.html>
- Swift's ownership SSA
- Sotoudeh, "Pathological Cases for a Class of Reachability-Based Garbage Collectors", OOPSLA 2025:
  <https://arxiv.org/abs/2504.11654>. The basis for section 5.6: no run-time method working from pointer updates
  avoids both long pauses and delays in every case
- WebAssembly: exception handling, threads, memory64 and JavaScript Promise Integration
- WebGPU
