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
| **Function** | A set of Canopy rules compiled as one: tables and bytes in, tables and bytes out, nothing remembered |
| **Attempt** | One run of one function on one executor. A build without plugins is one function (section 7.2) |
| **Shell** | The application around the compiler (section 13.1) |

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
  that is invalid or missing, where the stock build would also fail, and for what a plugin the developer chose refuses
  (section 12).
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
| **R7** | IL2Native compiles its own shell and the .NET build toolchain, and runs in a browser | 14 |

### 1.4 Out of scope

- Reading source code or project files. The compiler takes IL.
- .NET Framework, and .NET versions older than section 10 reaches.
- Debugging and profiling of the output beyond section 3.8. Developers do these on stock .NET, which `dotnet build`,
  `dotnet run` and `dotnet test` continue to use unchanged. The shell's live mode (section 13.1) is opt-in and
  replaces none of them.
- WasmGC, WASI and the WASM component model.

### 1.5 Versions

- **V1:** the in-house WASM back end, native output through LLVM, and the package.
- **V2:** in-house native back ends that replace LLVM one platform at a time, behind the same interfaces.

---

## 2. The compiler from outside

### 2.1 Inputs and outputs

The compiler is a pure function written in Canopy (section 8.1). It takes assemblies, native libraries, portable PDBs,
a target description and options. It returns output files, diagnostics, a source map, a build report and, for a live
build, a layout map. It remembers nothing from one build to the next.

Everything around it is the shell (section 13.1), which also runs the plugins. A command line (`il2native <assemblies>
-o <output>`) and the package (section 13) are ways to start the shell.

The shell supplies bytes. Containers such as NuGet packages and compressed embedded PDBs are unpacked before the build
starts.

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
| Determinism | On | Off removes the first three rules of section 4.2 |
| Strict trimming | Off | Trims where reflection cannot be followed, and accepts the difference |
| Memory limits | The target's | Initial and maximum memory |
| Checked build | Off | Verifies counts and poisons freed memory at run time, for testing |
| Debug information | On | Section 3.8 |
| Live build | Off | Adds what hot reload needs (section 13.2). Changes no behaviour |
| Plugins | None | Section 12 |

There is no option for an individual optimization or for choosing an executor. Settings that stock .NET already
defines, such as invariant globalization or threads in the browser, are read from the project and honoured.

### 2.4 Build report

Each build can produce a report listing what was kept and why, the size of each part, places where reflection could
not be followed, whether the program is open (section 3.6), allocations and stores that no ownership proof covered,
and sets that reached a limit (section 7.3). The shell adds the executor used. Diagnostics have a stable id, a
severity, a message and a source location or member.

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
- **Target:** support for exceptions makes a program that throws none at most 1 % slower, over the corpus
  (section 15.1).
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
- a way to run that IL. This is **IL2Native itself** on WASM, and on native targets with an in-house back end, where
  the program's runtime does for it what the shell does for a build. On V1 native targets it is an **IL interpreter**.
  The interpreter is removed from each platform when its in-house back end arrives, except where the platform forbids
  programs from creating code.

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

The same assemblies, target, options, plugins with their files, and compiler version give the same bytes. The machine,
operating system, executor, worker count, load and available memory never affect them.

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
  exists only where a proof does not. **Target:** at least 95 % of count operations are removed, over the corpus. That
  is measured on those a program executes, against counting every copy and every end of a reference.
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
- **Target:** programs in the corpus (section 15.1) spend less than 0.1 ms deciding in every frame.
- A real program that spends more is a defect in the proofs. The fix is a proof for that class of program, never an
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

Objects never move while the program runs. A pointer, `ref` or span into an object keeps it alive for as long as .NET
would. Pinning is therefore free.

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
- **Targets:** enabling threads does not slow single-threaded code. Independent work on N threads runs at least 0.8 × N
  times as fast as on one, for every N up to the number of physical cores.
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

**Suspending uses JavaScript Promise Integration.** For a target without it, such as an older browser, the methods
that could be running at such a wait are compiled so that they can pause and resume, as finalizers are (section 5.8).
The program behaves the same either way. Only its size and speed may differ.

Each suspended entry has its own stack in linear memory. An export the host calls synchronously stays synchronous.
Entries that may suspend are called through an asynchronous form.

---

## 7. Architecture

### 7.1 Principles

- **One definition.** The compiler is described once, as rules over tables. Every executor runs that description.
- **Pure Canopy.** The compiler is written in Canopy and nothing else. What cannot be a function, because it touches
  files, devices or processes or remembers something, belongs to the shell.
- **Parallel first.** The pipeline is shaped for thousands of simultaneous operations. A scalar run is slower than a
  compiler designed for one core would be. That is the accepted price. No rule, stage or algorithm is changed or
  duplicated to help scalar.
- **One program.** The whole compiler, from input bytes to output bytes, is expressed in a few general parallel
  forms (section 8.2) and compiled as a single function. Stages say what must be true, not where kernels begin and
  end. Plugins split it at one point (section 7.2).
- **Straight through.** Each stage is a function of the previous stage's output, which carries forward everything
  still needed. No stage reads another's private state, and none runs twice in an attempt. This is what allows
  everything else: stages that are pure functions can be merged, started early, retried and compared across
  executors. One hidden dependency on an earlier stage loses all four.
- **One submission.** On a GPU, a WASM build without plugins is a single operation: the assemblies and the complete
  list of kernels go in, and the finished program comes out. The CPU makes no decision in between. This is why Canopy
  exists and why the WASM back end is written in it. With plugins, each function is one submission.
- **Resident.** Once the input is on the device, everything stays there until the function ends. **Target:** tables
  that one function hands to the next stay there too.
- **Three parts.** Only the front end knows IL. Only a back end knows its target. The middle end knows neither: it
  reads pointer width, layout and features as data from the target description.

### 7.2 The pipeline

```text
load → outline → import → scan → freeze → solve → plan → lower → encode → link → publish
└──────── front ────────┘ └────────── middle ───────────┘ └──────── back ────────┘
```

| Stage | Produces |
|---|---|
| **Load** | Metadata tables for every assembly, with resolved references between them |
| **Outline** | For every method body, what it could refer to. Then the set of definitions that could possibly be reached. This deliberately over-estimates, and works on definitions, never on generic instances |
| **Import** | Typed SSA for every body in that set, each imported once, with generic operations left symbolic |
| **Scan** | The program's exact contents: reached methods, constructed types, generic instances, dispatch targets, features used, and whether it is open |
| **Freeze** | An immutable **Program** with a final identity for everything in it |
| **Solve** | One **Solution**: ownership, aliasing, effects, escape, thread sharing, cycles and value facts |
| **Plan** | Which bodies to emit, in which variants, what to inline, and what can share code |
| **Lower** | Optimized low IR, with every count, check and runtime call explicit |
| **Encode** | Code fragments with symbolic references. On native targets, LLVM IR |
| **Link** | Final addresses and the finished file. On native targets, LLVM and the linker do this (section 8.4) |
| **Publish** | Output, diagnostics, source map, report and a live build's layout map, delivered together or not at all |

**With plugins**, the same stages are compiled as two functions, and each plugin's own function runs between them:

| Function | Stages | Gives |
|---|---|---|
| **Analyse** | Load to Solve | The typed program and its Solution, with the facts of section 12 |
| **Plugin** | The plugin's rules | What it changes and adds, as the tables of section 12 |
| **Build** | Scan to Publish | The finished output |

Build is given the analysed program and those tables. It puts the changes into the program and scans, freezes and
solves it afresh, because changed code can invalidate any fact about the old one. Nothing it emits rests on a fact
from before the change. However the stages are divided into functions, their rules are the same ones, and a plugin
that declares and changes nothing gives the same bytes as no plugin. Section 12.8 says how several plugins run.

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
- A set of possibilities, such as the types a variable may hold, becomes "unknown" when it grows past a limit. Unknown
  includes every possibility, so a limit may cost speed or size, never behaviour. Limits are fixed numbers, the same on
  every machine. They stand in one table in the source, are chosen by measuring the corpus, and the build report says
  where one was reached.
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

- The Solution fixes method contracts and whole-program facts. An attempt publishes it once and complete.
- Facts that depend on each other are solved together. An unfinished proof is never used as evidence, including for
  itself.
- After inlining and optimization, Lower places counts once per method, using that method's final code and the
  Solution's contracts.
- Any later edit keeps the proof valid or is not made.

---

## 8. Rules and executors

### 8.1 Canopy

Rules are written in **Canopy**, a rule language in C# with its own compiler. It is a separate project that
IL2Native depends on, and it knows nothing about IL or compilers. Its own specification defines the language, how
rules become kernels, and how they run on each device. This document says only what IL2Native asks of its rules.

A rule reads tables and selects facts:

```csharp
// A call in a live method makes its target live.
[Rule]
static Facts<Live> CallsReach(Table<Call> calls) =>
    from call in calls
    where call.Caller.Live
    select new Live(call.Target);
```

- **Rules are reviewable.** Someone who knows IL and SSA but not GPUs can check a rule against this document.
- **Rules contain no memory layout of tables, no device code and no hints** for a particular device.
- If a rule cannot be expressed or is too slow, Canopy is improved, on every device. The rule is never worked
  around.

### 8.2 Parallel by design

Compilers are traditionally written as branches: look at one thing, decide, move to the next. Here every stage is
expressed in Canopy's five general forms, each of which runs over whole tables at once. **No stage is exempt.** One
that seems to need something else is a design question for the owner.

| Stage | Main problem | Form |
|---|---|---|
| Load | Finding rows and names in metadata | Placement, join |
| Outline | Finding where instructions start; what could be reached | Tree over bytes; rounds |
| Import | Stack contents, then SSA | Tree over each block's stack effects; tree over dominators |
| Scan | Reachability, types and generic instances together | Rounds |
| Freeze | Final identities | Sort, then placement |
| Solve | Ownership, effects, aliasing, escape, cycles | Tree over collapsed call groups; rounds inside a group and for facts with many states |
| Plan | Inlining, variants, shared bodies | Tree over call groups; sort and join |
| Lower | Rewriting operations; placing counts; packing locals | Lookup; tree over control flow; tree over dominators |
| Encode | Instruction selection; structured control flow | Lookup; tree over dominators |
| Link | Sizes, addresses and references | Placement, join |
| Publish | Gathering what the stages report | Placement |

- **The unit of parallelism is the row**: an instruction, value, block, method, type or call. Compiling several
  programs at once is not a substitute.
- **Tree is preferred for any dependency.** Rounds are for what cannot be a tree, such as reachability, where
  conditions depend on each other.
- **Depth**, the longest chain of steps that must wait for each other, may grow with the logarithm of the row count or
  with a named structure of the program, such as call depth. It may not grow with the number of rows.

### 8.3 Executors

| Preference | Executor | Notes |
|---|---|---|
| 1 | GPU | Through CUDA on NVIDIA hardware where that is faster, and WebGPU everywhere else, browsers included |
| 2 | Multicore SIMD | |
| 3 | Single-core SIMD | The same code with one worker |
| 4 | Scalar | The rules as written. The reference for tests |

- **One executor runs a whole attempt**, chosen by the shell before it starts, by estimated total time for this build
  on this machine, including transfers and setup. When estimates are missing or close, the table's order decides.
- An executor is eligible only if the device can hold the build. Eligibility also covers the caller: compiling added
  code inside a synchronous call (section 3.6) needs an executor that can finish synchronously.
- **Failure.** If the device is lost, or the attempt needs more room or more rounds, it is discarded and the shell runs
  the same function again from its inputs, with what it lacked or on the next eligible executor. Partial results are
  never moved or published.
- **Executors agree.** Every executor gives the same facts, diagnostics and bytes. Any difference is a defect.

### 8.4 The native back end and the CPU

On native targets the pipeline runs on the selected executor through Encode, which produces LLVM IR. That is
transferred to the CPU once, where the shell has LLVM and the platform linker finish the build. This is the only point
at which compiling continues off the device, it happens only for LLVM, and nothing returns. The cost is part of the
executor estimate. Addresses that only the linker knows, in a plugin's files and a live build's layout map, are left
open by the compiler, and the shell fills them in from the linker's result. The WASM back end stays on the device to
the end.

---

## 9. Optimization

- Target-independent optimization happens in the middle end, for every target: inlining, devirtualization, escape
  analysis, specialization, constant evaluation, redundant load and check removal, dead code removal, vectorization,
  and running initializers at build time.
- **Running an initializer at build time** is the only step that simulates a program. One that needs more than 100,000
  IL instructions runs when the program does.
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
  in C#, compiled with the program, and contains only what the program uses. Like the CoreLib changes, it is input to
  the compiler and not part of it.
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
- **Features** follow section 2.2. By default a module may use what the current stable releases of Chrome, Firefox and
  Safari all supported when that version of IL2Native was released. The list is fixed in each version. A project
  reaches older browsers by naming a target without the newer features. Exceptions use native WASM exception handling,
  and waits on a page's main thread use JavaScript Promise Integration. A target without one of them uses an
  equivalent lowering.
- **State.** All program state is in linear memory and mutable globals. Code added at run time (section 3.6) is the
  one exception. The program keeps an ordered list of added modules in linear memory.
- **Exports.** `[UnmanagedCallersOnly]` methods become exports. An exception that escapes one ends the program, as
  under .NET, after its type, message and stack trace are reported to the host.
- **Host interface.** IL2Native implements .NET's own browser host interface: its loader API, `[JSImport]` and
  `[JSExport]`. Any program or framework written against that interface works, with no knowledge of it in the
  compiler. Programs may also be loaded directly through a small documented set of imports.
- **Version.** Each module records its compiler and ABI versions and the features it requires. A host refuses one it
  does not understand, or whose features it lacks, and says which.
- **Target:** a program that prints one line is under 25,691 bytes before compression.

### 11.2 Native through LLVM

- **The LLVM IR is platform-agnostic.** The back end has one form of output and no rule for any processor, operating
  system or object format. LLVM turns that IR into code for the requested platform.
- **What differs between platforms is input.** It is .NET's own assemblies and the runtime's platform layer (section
  10) for the platform, and the target description's pointer width, layout, features and way of passing arguments to
  native code. Where these are equal, the IR is the same, byte for byte, whatever the platform. A processor's own
  instructions appear in it only where the IL calls them by name.
- **There is no list of supported platforms.** A platform is available when LLVM can target it and .NET's portable
  native sources build for it.
- **Processor features** are the project's, or else the least that the program's .NET version requires on the
  platform. Where .NET has no build for the platform, they are LLVM's default. LLVM gets the same ones as the target
  description.
- Output is an executable, a shared library or a static library.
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

A plugin teaches the compiler about a platform. **A plugin is one Canopy function and nothing else.** It has no C# of
its own, no code that runs before or after it, and no access to files, clocks, networks, devices or earlier builds.

This section is the whole contract. What it does not grant, a plugin cannot do. The declarations below are the ones
that plugins are compiled against, and CI fails if they differ from the source by a character.

### 12.1 What a plugin consists of

- **The function:** a Canopy pipeline marked `[Plugin]`. It runs once in a build, between Analyse and Build
  (section 7.2).
- **Constants** in that mark and beside it, which the shell reads without running anything:

  | Constant | Says |
  |---|---|
  | `Contract` | The number of the contract it is written for (section 12.9) |
  | `Files` | Patterns of the project's files it is given, such as `**/*.tscn` |
  | `Options` | Names of the project's properties it is given |
  | `Texts` | Constant texts, numbered from 0. Rules cannot make text, so names come from here or from the program |
  | `[Message(number, severity, text)]` | A diagnostic it can give. `{0}` to `{9}` stand for arguments |

- **A library, if it needs code in the program.** That is an ordinary .NET assembly in the same package, which the
  project references like any other. It is part of the program being compiled and not of the plugin. Every public
  member of it counts as reached in Analyse. In Build it counts only where something reaches it.

A project uses a plugin by referencing its package. Nothing else turns one on, and none is built in.

### 12.2 What it is given

A plugin lists the tables it reads as the inputs of its pipeline. There are no others than these, those of section
12.3 and those of section 12.4.

```csharp
[Table] public readonly partial record struct PluginTarget(
    Range<byte> Name, bool IsWasm, int PointerSize, bool IsOpen, bool HasThreads, bool IsDeterministic);
[Table] public readonly partial record struct PluginOption(Range<byte> Name, Range<byte> Value);
[Table] public readonly partial record struct PluginFile(Range<byte> Path, Range<byte> Content);
[Table] public readonly partial record struct PluginText(int Number, Range<byte> Text);
```

- `PluginTarget` has one row: the target's name and pointer size in bytes (section 2.2), whether the program is open
  (section 3.6), whether it may have threads, and whether determinism is on (section 4.2).
- `PluginOption` has a row for each name in `Options` that the project sets. Name and value are UTF-8.
- `PluginFile` has a row for each file that `Files` matches, in the order of the paths' bytes. A path is relative to
  the project, in UTF-8, with `/` between its parts.
- `PluginText` has the constants in `Texts`. Where a column wants text and there is none, a rule gives `text.Part(0, 0)`
  of any text.
- A plugin is never told the executor, the machine, the time, the environment or which other plugins there are.

### 12.3 The program

The program as Import made it: typed SSA, before any inlining, with generic code once and symbolic.

```csharp
public enum TypeKind : byte { Class, Struct, Enum, Interface, Delegate, Instance, Array, Pointer, Reference, Function, Parameter }
public enum MemberKind : byte { Instance, Static, Virtual, Abstract, Literal }
public enum RegionKind : byte { Catch, Filter, Finally, Fault }
public enum ValueKind : byte { Parameter, Result }

[Fact(Combine.Any)] public readonly partial record struct Assembly(Range<byte> Name, int Place);
[Fact(Combine.Any, Nesting = 64)] public readonly partial record struct ProgramType(
    TypeKind Kind, Ref<Assembly>? Assembly, Range<byte> Name, Ref<ProgramType>? Of, int Number);
[Fact(Combine.Any)] public readonly partial record struct TypeArgument(
    Ref<ProgramType> Type, int Place, Ref<ProgramType> Argument);
[Fact(Combine.Any)] public readonly partial record struct Inherits(
    Ref<ProgramType> Type, Ref<ProgramType> Base);
[Fact(Combine.Any, Nesting = 1)] public readonly partial record struct Field(
    Ref<ProgramType> In, Range<byte> Name, MemberKind Kind, Ref<ProgramType> Type, long Constant,
    Ref<Field>? Of);
[Fact(Combine.Any, Nesting = 2)] public readonly partial record struct Method(
    Ref<ProgramType> In, Range<byte> Name, MemberKind Kind, Ref<ProgramType>? Returns, int Place,
    Ref<Method>? Of, int Number);
[Fact(Combine.Any)] public readonly partial record struct MethodArgument(
    Ref<Method> Method, int Place, Ref<ProgramType> Argument);
[Fact(Combine.Any)] public readonly partial record struct Parameter(
    Ref<Method> Method, int Place, Range<byte> Name, Ref<ProgramType> Type);
[Fact(Combine.Any)] public readonly partial record struct Overrides(Ref<Method> Method, Ref<Method> Overridden);
[Fact(Combine.Any)] public readonly partial record struct Export(Ref<Method> Method, Range<byte> Name);
[Fact(Combine.Any)] public readonly partial record struct Import(
    Ref<Method> Method, Range<byte> Module, Range<byte> Name);
[Fact(Combine.Any)] public readonly partial record struct Annotation(
    Ref<ProgramType>? OnType, Ref<Field>? OnField, Ref<Method>? OnMethod, Ref<Method> Constructor,
    Range<byte> Value);
[Fact(Combine.Any)] public readonly partial record struct Body(Ref<Method> Method);
[Fact(Combine.Any)] public readonly partial record struct Local(
    Ref<Body> Body, int Place, Ref<ProgramType> Type);
[Fact(Combine.Any)] public readonly partial record struct Region(
    Ref<Body> Body, int Place, RegionKind Kind, int Outer, Ref<ProgramType>? Catches);
[Fact(Combine.Any)] public readonly partial record struct Block(
    Ref<Body> Body, long Place, Ref<Region>? Region);
[Fact(Combine.Any)] public readonly partial record struct Handler(
    Ref<Region> Region, Ref<Block> Handles, Ref<Block>? Filters);
[Fact(Combine.Any)] public readonly partial record struct Value(
    Ref<Block> Block, long Place, ValueKind Kind, Ref<ProgramType> Type);
[Fact(Combine.Any)] public readonly partial record struct Op(
    Ref<Block> Block, long Place, OpKind Kind, Ref<Value>? Result, Ref<ProgramType>? Type, Ref<Field>? Field,
    Ref<Method>? Method, long Constant, Range<byte> Text, Ref<Source>? Source);
[Fact(Combine.Any)] public readonly partial record struct Operand(Ref<Op> Op, int Place, Ref<Value> Value);
[Fact(Combine.Any)] public readonly partial record struct Edge(Ref<Op> Op, int Place, Ref<Block> To);
[Fact(Combine.Any)] public readonly partial record struct EdgeOperand(
    Ref<Edge> Edge, int Place, Ref<Value> Value);
[Fact(Combine.Any)] public readonly partial record struct Source(Range<byte> File, int Line, int Column);
```

- **It holds everything Outline found possible**, not only what is reached. That set is closed: whatever code in it
  refers to is in it. So code that refers only to rows of these tables never needs something that is missing.
- **Order.** Rows are in the order of their columns, as every fact's are. `Place` orders the rows that belong to one
  owner. Places are unique there and need not follow each other. The block with the lowest place is where a body begins,
  and its parameters are those of the method, with `this` first.
- **Types.** `Of` is the definition of an `Instance`, and what an `Array`, `Pointer` or `Reference` is of.
  `TypeArgument` has an instance's arguments, and for a `Function` what it returns at place 0 and then its parameters.
  Names are written as in ECMA-335: with the namespace, `+` before a nested type, `!0` and `!!0` for type parameters,
  and `[]` or `[,]` for arrays. `Inherits` has the base type and every interface.
- **`Number`** tells apart types, or methods, that are the same in all other columns and differ in their arguments, such
  as `List<int>` and `List<string>`. It means nothing else. Two types with one definition and the same arguments are one
  type, also where a plugin makes one that the program has.
- **Members.** `Of` is the definition when `In` is an instance, or when a generic method has arguments. A method's
  `Place` is its number among the methods of its type. A `Literal` field has its bits in `Constant`. Properties and
  events are their methods.
- **Operations.** `OpKind` has one member for each opcode in `System.Reflection.Emit.OpCodes`, under its name there,
  and means what ECMA-335 says of it, except:
  - Opcodes that only move values are gone: `Ldarg`, `Starg`, `Ldloc`, `Stloc`, `Dup`, `Pop`, `Nop` and `Break`.
  - A short form is the long form. A constant is `Ldc_I4`, `Ldc_I8`, `Ldc_R4` or `Ldc_R8`, with its bits in
    `Constant`.
  - Prefixes are bits of `Constant` on the operation they stand before: 1 `volatile`, 2 `unaligned`, 4 `tail`,
    8 `readonly`. The type of `constrained` is in `Type`.
  - A variable whose address is taken, or that lives into a handler, is a `Local`. `Ldloca` gives its address, with the
    local's place in `Constant`, also for an argument, which is stored in one first.
  - `Ldstr` has its UTF-16 in `Text`, the low byte first.
- **Control.** The last operation of a block is the only one with edges. Place 0 is the edge taken when a condition
  holds, and 1 when it does not. A switch has its cases in order and then its default. `EdgeOperand` gives the
  parameters of the block it leads to. Edges to handlers are not written: `Region` and `Handler` say them. A handler's
  first parameter is the exception. `Outer` is the place of the region around it, or -1.
- **Source** is missing where no PDB says it. A line of 0 means the compiler made the code.

### 12.4 Facts

```csharp
public enum EffectKind : byte { Reads, Writes, Calls }

[Fact(Combine.Any)] public readonly partial record struct Reached(Ref<Method> Method);
[Fact(Combine.Any)] public readonly partial record struct Constructed(Ref<ProgramType> Type);
[Fact(Combine.Any)] public readonly partial record struct Calls(Ref<Op> Op, Ref<Method>? Target);
[Fact(Combine.Any)] public readonly partial record struct PointsTo(Ref<Value> Value, Ref<Op>? Site);
[Fact(Combine.Any)] public readonly partial record struct Holds(
    Ref<Op>? Site, Ref<Field>? Field, Ref<Op>? Held);
[Fact(Combine.Any)] public readonly partial record struct Effect(
    Ref<Method> Method, EffectKind Kind, Ref<Op>? Site, Ref<Field>? Field);
[Fact(Combine.Any)] public readonly partial record struct DependsOn(Ref<Block> Block, Ref<Edge> Edge);
[Fact(Combine.Any)] public readonly partial record struct Between(Ref<Value> Value, long Least, long Most);
[Fact(Combine.Any)] public readonly partial record struct StateTerm(
    Ref<Op> Store, int Number, int Sign, Ref<Field>? From);
[Fact(Combine.Any)] public readonly partial record struct StateFactor(
    Ref<StateTerm> Term, int Place, Ref<Value> Value);
[Fact(Combine.Any)] public readonly partial record struct LoopTerm(
    Ref<Value> Value, int Number, int Sign, Ref<Value>? From);
[Fact(Combine.Any)] public readonly partial record struct LoopFactor(
    Ref<LoopTerm> Term, int Place, Ref<Value> Value);
[Fact(Combine.Any)] public readonly partial record struct Scheduled(Ref<Value> Value);
[Fact(Combine.Any)] public readonly partial record struct Awaited(Ref<Value> Value, Ref<Block> Resumes);
[Fact(Combine.Any)] public readonly partial record struct WrittenIn(Ref<Method> Method, Ref<Method> Source);
[Fact(Combine.Any)] public readonly partial record struct Escapes(Ref<Op> Site);
[Fact(Combine.Any)] public readonly partial record struct Shared(Ref<Op>? Site, Ref<Field>? Static);
[Fact(Combine.Any)] public readonly partial record struct Unfollowed(Ref<Op> Op);
```

Every fact is true of the program as the plugin is given it, for every run of that program. Facts about a generic
definition are about all its instances together.

| Fact | Says |
|---|---|
| `Reached` | The method may run |
| `Constructed` | An object of the type may exist |
| `Calls` | The operation may call the method. Without a target: it may call something that is not in the program |
| `PointsTo` | The value may be, or point into, an object that the operation `Site` created. Without a site: any object |
| `Holds` | The field of an object from `Site` may refer to one from `Held`. A static field has no site. Elements of an array have no field |
| `Effect` | The method, or anything it calls, may read or write the field of an object from `Site`, or call outside the program. Without a field or site: any |
| `DependsOn` | The block runs only if the edge was taken (control dependence, Ferrante 1987). All rows of a block, with those of the calls that reach its method, are the full condition under which it runs |
| `Between` | The value, if it is a whole number, is never outside these bounds |
| `StateTerm`, `StateFactor` | The store gives its field the sum of these terms. Each is `Sign` times the value that the field `From` of the same object had when the entry point was called, or times 1 without one, times all its factors. Factors do not depend on fields the entry point writes. This is algebra and not bit-exact. Without rows, no such form is known |
| `LoopTerm`, `LoopFactor` | The same for a parameter of a loop's first block, from one round to the next |
| `Scheduled` | The value may depend on the order in which threads run |
| `Awaited` | The value is the result of an `await`, and `Resumes` is where the method goes on with it |
| `WrittenIn` | The C# compiler generated the method from code in `Source`: a lambda, an iterator or an async method |
| `Escapes` | The object may outlive the call that created it |
| `Shared` | Two threads may reach the object, or the static field |
| `Unfollowed` | The compiler cannot tell what this operation reaches, as with reflection on a computed name |

- **"May" facts are complete.** If a row is missing, the thing cannot happen. A row may be there although it never
  happens, and later versions may have fewer. A plugin has to be right for every complete answer.
- **"Unknown" is a row**, as said above, and never a missing one.
- Facts follow values and control through state machines and closures.
- **Ownership is not among them.** It is decided in Build, for the program as the plugins left it.

### 12.5 Changing the program

A plugin gives rows of these tables. A table it does not list among its outputs has no rows.

```csharp
[Fact(Combine.Any)] public readonly partial record struct NewType(
    TypeKind Kind, Range<byte> Name, long Number, Ref<ProgramType>? Of);
[Fact(Combine.Any)] public readonly partial record struct NewTypeArgument(
    Ref<NewType> Type, int Place, Ref<ProgramType>? Argument, Ref<NewType>? NewArgument);
[Fact(Combine.Any)] public readonly partial record struct NewInherits(
    Ref<NewType> Type, Ref<ProgramType>? Base, Ref<NewType>? NewBase);
[Fact(Combine.Any)] public readonly partial record struct NewField(
    Ref<ProgramType>? In, Ref<NewType>? NewIn, Range<byte> Name, long Number, MemberKind Kind,
    Ref<ProgramType>? Type, Ref<NewType>? NewType, Ref<Field>? Of);
[Fact(Combine.Any)] public readonly partial record struct NewMethod(
    Ref<ProgramType>? In, Ref<NewType>? NewIn, Range<byte> Name, long Number, MemberKind Kind,
    Ref<ProgramType>? Returns, Ref<NewType>? NewReturns, Ref<Method>? Of);
[Fact(Combine.Any)] public readonly partial record struct NewMethodArgument(
    Ref<NewMethod> Method, int Place, Ref<ProgramType>? Argument, Ref<NewType>? NewArgument);
[Fact(Combine.Any)] public readonly partial record struct NewParameter(
    Ref<NewMethod> Method, int Place, Ref<ProgramType>? Type, Ref<NewType>? NewType);
[Fact(Combine.Any)] public readonly partial record struct NewOverrides(
    Ref<NewMethod> Method, Ref<Method> Overridden);
[Fact(Combine.Any)] public readonly partial record struct NewExport(
    Range<byte> Name, long Number, Ref<Method>? Method, Ref<NewMethod>? NewMethod);
[Fact(Combine.Any)] public readonly partial record struct NewImport(
    Ref<NewMethod> Method, Range<byte> Module, Range<byte> Name);
[Fact(Combine.Any)] public readonly partial record struct NewBody(
    Ref<Method>? Method, Ref<NewMethod>? NewMethod);
[Fact(Combine.Any)] public readonly partial record struct NewLocal(
    Ref<NewBody> Body, int Place, Ref<ProgramType>? Type, Ref<NewType>? NewType);
[Fact(Combine.Any)] public readonly partial record struct NewRegion(
    Ref<NewBody> Body, int Place, RegionKind Kind, int Outer, Ref<ProgramType>? Catches,
    Ref<NewType>? NewCatches);
[Fact(Combine.Any)] public readonly partial record struct NewBlock(
    Ref<NewBody> Body, long Place, Ref<NewRegion>? Region);
[Fact(Combine.Any)] public readonly partial record struct NewHandler(
    Ref<NewRegion> Region, Ref<NewBlock> Handles, Ref<NewBlock>? Filters);
[Fact(Combine.Any)] public readonly partial record struct NewValue(
    Ref<NewBlock> Block, long Place, ValueKind Kind, Ref<ProgramType>? Type, Ref<NewType>? NewType);
[Fact(Combine.Any)] public readonly partial record struct NewOp(
    Ref<NewBlock> Block, long Place, OpKind Kind, Ref<NewValue>? Result, Ref<ProgramType>? Type,
    Ref<NewType>? NewType, Ref<Field>? Field, Ref<NewField>? NewField, Ref<Method>? Method,
    Ref<NewMethod>? NewMethod, long Constant, Range<byte> Text, Ref<Op>? Origin);
[Fact(Combine.Any)] public readonly partial record struct NewOperand(
    Ref<NewOp> Op, int Place, Ref<NewValue> Value);
[Fact(Combine.Any)] public readonly partial record struct NewEdge(Ref<NewOp> Op, int Place, Ref<NewBlock> To);
[Fact(Combine.Any)] public readonly partial record struct NewEdgeOperand(
    Ref<NewEdge> Edge, int Place, Ref<NewValue> Value);
```

- **Columns mean what they mean in section 12.3.** Where there are two columns, such as `Type` and `NewType`, one names
  a row of the program and the other a row the plugin makes. Exactly one of them is set, or neither where the program's
  own column may be empty.
- **Names** are the text, followed by `Number` in decimal unless it is negative. They show in stack traces and reports.
  Except for exports and imports they need not be unique, and the plugin's name is put before them where they are not.

It can do exactly this:

| | |
|---|---|
| **Replace a body** | `NewBody` with `Method`. All of the old body goes. This is allowed for every method that has one, those of .NET's libraries included, except for IL2Native's own runtime |
| **Add a method** | To a new type or an existing one. On an existing type it is `Instance` or `Static`. It has a `NewBody`, or a `NewImport`, or `Of` |
| **Add a field** | To a new type, to a class as an instance field, or to any type as a static one. Not as an instance field to a struct, or to a type with sequential or explicit layout |
| **Add a type** | Of any kind, with everything a type can have |
| **Use a generic** | An instance of any generic type or method, with arguments from the program or its own. It is a `NewType` of kind `Instance`, or a `NewMethod` or `NewField` with `Of` |
| **Add an export or an import** | |

It cannot remove anything, change a signature, or change the facts. What nothing reaches any more is not emitted.

- **New code may refer to** any row of the program and any row the plugin makes. Nothing else can be written down, so
  nothing undeclared can be needed.
- **Reflection in the program does not see** what a plugin adds, except in the plugin's own library.
- **Code the plugin did not replace** behaves as it would without the plugin.
- **`Origin`** is the operation that new code stands for. Diagnostics, stack traces and debug information show its
  source. Without one they show the plugin and the method.

### 12.6 Files, sections and diagnostics

```csharp
public enum DocumentKind : byte { File, Section }
public enum PieceKind : byte { Number, Text, Function, FieldOffset, StaticAddress, TypeAddress }

[Fact(Combine.Any)] public readonly partial record struct Document(
    DocumentKind Kind, Range<byte> Name, long Number);
[Fact(Combine.Any)] public readonly partial record struct Piece(
    Ref<Document> Document, long Place, PieceKind Kind, int Width, long Number, Range<byte> Text,
    Ref<ProgramType>? Type, Ref<NewType>? NewType, Ref<Field>? Field, Ref<NewField>? NewField,
    Ref<Method>? Method, Ref<NewMethod>? NewMethod);
[Fact(Combine.Any)] public readonly partial record struct Diagnostic(
    int Message, int Number, Ref<Op>? Op, Ref<ProgramType>? Type, Ref<Field>? Field, Ref<Method>? Method,
    Ref<PluginFile>? File, int Offset);
[Fact(Combine.Any)] public readonly partial record struct DiagnosticArgument(
    Ref<Diagnostic> Diagnostic, int Place, Ref<ProgramType>? Type, Ref<Field>? Field, Ref<Method>? Method,
    long Number, Range<byte> Text);
```

- **A document** is its pieces in the order of their places.

  | Piece | Writes |
  |---|---|
  | `Number` | `Number` in `Width` bytes, 1, 2, 4 or 8, the lowest first |
  | `Text` | The bytes of `Text` |
  | `Function` | WASM: the method's index in the function table. Native: its offset from the start of the image |
  | `FieldOffset` | Where the field is, in bytes from the start of its object or struct |
  | `StaticAddress` | WASM: the address of the static field. Native: its offset from the start of the image |
  | `TypeAddress` | The same for the type's record |

- The last four are 4 or 8 bytes, by `Width`. They are filled in when the final addresses are known (section 8.4).
  **What a piece names is kept**, as an export is.
- **A `File`** is written beside the output, at the path its name gives. The path stays inside the output folder.
- **A `Section`** is a custom section of the WASM module. Native targets have none.
- **Diagnostics.** `Message` is the number of a `[Message]`. Its id is the plugin's package name, a dash and that
  number. It is shown at the operation, member or file position given, or at the project if none is. `Number` tells
  apart several with the same message at one place. An argument shows a name, a number or a text, in that order of
  preference.
- **An error stops the build**, and nothing is published. Warnings and information do not. The first law does not
  limit what a plugin says, because the developer chose the plugin.

### 12.7 What is checked

Build checks everything a plugin gives before it uses any of it. Each of these is an error that names the plugin, the
row and the rule it breaks:

1. Two columns set where one may be, or none where one must be.
2. Two rows with one place under one owner, or two bodies, parameters or exports where there can be one.
3. A block that does not end in an operation that leaves it, or has one before its end.
4. A value used where the operation that makes it has not always run.
5. An operation whose operands, result, type or member do not fit its kind, by ECMA-335's rules for correct code.
   Unsafe code is as free as in C#.
6. Something section 12.5 does not allow.
7. A name or path that another document, export or the compiler uses already, or a path that leaves the folder.
8. A number that does not fit its width, a field or type that the finished program does not have, a static of a
   thread, or a section on a native target.
9. A reference, by reflection with a constant name, to something that is not in the program's tables.

Ownership, contracts, layout and everything else are then worked out for the changed program by the same rules as for
any other. **A plugin can give a program different behaviour. It cannot make the compiler unsafe.**

If a run of the plugin ends with Canopy's **Defect**, the build stops and names the plugin. Every other way a run can
end is handled as for the compiler's own functions (section 8.3).

### 12.8 Order

- Several plugins run one after another. One whose package depends on another's comes after it. Otherwise they run in
  the order of their package names, compared byte by byte.
- Each is given the program as the one before it left it, with new facts: Scan to Solve, compiled as a function of
  their own, run again in between. What was new is then an ordinary row of the program.
- A plugin sees only code of another, never its files, tables or diagnostics.
- A plugin that gives no rows leaves every byte of the output as it is without the plugin, also if its library is
  referenced and nothing uses it.
- Code that arrives at run time (section 3.6) is not given to plugins.
- The report lists for each plugin its version, time, memory, and what it changed and added. The targets of section 15
  are measured without plugins.

### 12.9 Versions

- This is **contract 1**. Any change to sections 12.1 to 12.8 makes it contract 2, and is the owner's.
- A release says which contracts it accepts. V1 accepts 1. A plugin for another one is refused with both numbers.
- Tables and columns are never added to a contract that was released. More exact facts are not a change.

---

## 13. The package

- **One step.** The developer adds the package to a project. The next `dotnet publish` uses IL2Native. Nothing else
  to install or configure. The package supplies the compiler, LLVM, the linker and everything needed to link, for
  every platform of section 11.2, from any build machine.
- **Projects of every kind stock .NET can publish** work: console, service, web server, desktop, browser and
  library. Publish settings already in the project keep their meaning.
- **Shape of the output.** Files are where stock publish puts them. Where stock publish gives `App.dll` to be
  started with `dotnet App.dll`, that command still works on the target platform, through a small starter.
- **Default target.** The project's runtime identifier, or the build machine's if none is given. Browser projects
  use the WASM back end.
- **Removing the package** restores the stock result completely.
- Building, running, testing and debugging are untouched. Developers work on stock .NET and publish with IL2Native.

### 13.1 The shell

The shell is the application around the compiler. It is a separate component that depends on IL2Native, and the only
part of the project that keeps state.

- **It does what a function cannot.** It reads and unpacks files, chooses the executor, calls the functions in order,
  runs one again that needs more room, starts LLVM and the linker, and writes the output.
- **It decides nothing about the output.** Everything that affects the output is a rule in the compiler or an input to
  it. The same inputs give the same bytes whatever the shell remembers.
- **For a publish**, it runs once and ends.
- **For development**, it can stay alive. This live mode has its own command and starts in no other way. It watches a
  project, runs the whole build again on every change, and puts the result into the running program (section 13.2). It
  keeps the device, its kernels, the last inputs and the room they needed, which saves time and never affects a
  result.
- **No build is incremental.** The compiler is a function from IL to native code. One that is given an earlier build or
  a running program is no longer that, and code that must stay replaceable cannot be inlined or used in whole-program
  facts. What exists only to support development is the shell's work.
- **LLVM's results may be reused** in live mode for parts of the IR that are the same, byte for byte. The compiler has
  done its whole build by then.
- **It is thin beside the compiler.** It is the packaging around it, for what needs state. Turning IL into output is
  the compiler's work alone.

### 13.2 Hot reload

In live mode, the shell moves the running program from its old build to the new one, and the program keeps its state.
**That state is described in IL terms**: its objects and statics, and for every thread the position in each method and
the values of its locals. The old build's layout map turns memory into that state, and the new build's turns it back.
Code of two builds never runs side by side.

**The compiler's part** is the live build option. The build is a whole one with every optimization, and the compiler
does not know that a program is running. A live build differs from a published one only in this:

- **Pause points** are in every loop, recursive method and wait, and after every call to native code. At one, a thread
  can write out its state in IL terms, and go on from such a state.
- **Everything written is kept**, including fields and statics that nothing reads.
- **Native libraries are linked apart** from the program's own code, so that they stay when it is replaced.
- **The LLVM IR is in parts** that LLVM compiles one by one, on native targets.
- **The layout map** says where the output keeps its statics, types, fields, type records, functions and paused
  threads, and which references it counts.

**The shell's part** is everything else:

1. It runs the project's own build, which gives IL, and then the compiler. If the C# or the build has an error, the
   old program goes on.
2. It pauses every thread. One that is in native code is not waited for: its C# wrote out its state before the call,
   and goes on in the new code when the call returns.
3. It matches the two builds and plans the whole change before it makes any of it. Types and members match by their
   identity. What the C# compiler generated, such as lambdas, matches by the method it belongs to, its order and its
   content.
4. It changes only what differs between the maps: statics, objects, references to what moved, counts and threads.
5. It calls the program's `MetadataUpdateHandler` methods, as stock .NET does, and lets the threads go on.

**What the program sees**

- Every value is what it was, and all code is the new code.
- A static or field that the edit added has its type's default value. Constructors and initializers that ran do not
  run again.
- A method that was running goes on at the same statement of its new version. So does a suspended `async` method or
  iterator.
- An object that only a removed field or static kept alive dies at the reload.
- Native libraries are loaded once and stay. Functions that native code or the host holds lead to the new code.
- If a file or section that the host has read changed, the host is told, and can accept it.

**The shell never guesses.** It restarts the program with the new build, and says why, only if:

- an object is pinned and its layout changed;
- an object's type no longer exists;
- the program has code that was added at run time (section 3.6);
- a running method's statement no longer exists, or needs a local that has no value yet;
- something the C# compiler generated, and the program still holds, has no single match;
- the host does not accept a changed file or section.

---

## 14. Running the compiler anywhere

- **The shell compiles itself.** It is C#, so IL2Native compiles it like any other program, to WASM or to native code.
  It compiles the parts of Roslyn, MSBuild and NuGet that a project build needs in the same way.
- **The compiler is converted, not compiled.** It is written in Canopy, which turns it into kernels for WebGPU and CUDA.
  In a browser the shell runs as WASM and starts the compiler on the GPU through WebGPU.
- **Without a usable GPU**, the compiler runs as SIMD code on every core. Canopy makes that from the same rules, as C#,
  so it is compiled together with the shell. In a browser it uses WASM's SIMD instructions and one worker per core, or
  a single core on a page that may not share memory between workers.
- **The build speed comes from Canopy** on every platform, with a GPU or without.
- A web page can therefore restore, compile and run a .NET project with no server and no .NET runtime. The toolchain
  is downloaded once and cached. Users of the finished program never receive it. An open program (section 3.6)
  carries only the compiler and what its runtime needs to start it.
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
  included. Memory is the build's peak of main memory and GPU memory added together.
- Scalar must be correct. Its time is recorded and has no bar.
- The self-compiled shell, running the compiler's CPU form, is compared with NativeAOT-LLVM's build of the same code.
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
- **Plugins:** for every table, piece, check and limit of section 12 a plugin that uses it, and one that breaks it.
- **Own tests** cover what those do not: ownership, cycles, finalizers, weak references, threads under load, open
  programs, main-thread waits with and without JavaScript Promise Integration, plugins, determinism, hostile input and
  packages on clean machines.
- **Executors:** every fixture gives the same facts, diagnostics and bytes on every executor, including after forced
  device loss and exhausted capacity.
- **Hot reload:** the suites run while the program is reloaded again and again at pause points with the same code and a
  layout that was shuffled. Nothing they do may change. Edits that stock .NET can hot reload give what they give there,
  except where section 13.2 says otherwise.
- **Order:** results do not change with discovery order, worker count or concurrent builds.
- **Precision:** ordinary programs do not become open, use atomics without threads, or contain code with no reason.
  CI checks named examples of each.
- **Self-hosting:** the shell compiled by IL2Native and the shell run by .NET give identical bytes on every executor.
- **Checked builds** run the whole suite with counts verified and freed memory poisoned.
- **A test is never weakened, skipped or deleted to make a change pass.** One that asserts something .NET does not
  promise may be corrected, with the reason recorded.
- **Claims need evidence.** Report failures and losses as they came out. Label anything unmeasured as unmeasured.

---

## 17. Development

### 17.1 Laws a machine checks

These run on every change, allow no exemptions, and fail the build:

1. The compiler reads no environment variable. Options arrive through one typed record.
2. Dependencies between the three parts point one way. The shell depends on the compiler, and the compiler on Canopy,
   never the reverse.
3. Every stage runs once per attempt.
4. The compiler has no mutable static state.
5. The compiler contains only Canopy. Rules contain no memory layout of tables, device code or device hints.
6. No rule names a library's type or member outside the intrinsic table.
7. The measured depth of every stage stays within section 8.2.
8. An undeclared need after Freeze stops the build. No path recovers from it.
9. Executors agree on every fixture. A GPU attempt reads nothing back before it finishes.
10. The time budgets below hold.
11. The plugin contract in section 12 and its source are the same.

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
through. When one is exceeded, its cause is fixed at the source before other work continues, in Canopy if it lies there.
Heavy suites, benchmarks and self-hosting run on the owner's homelab, not on the owner's PC.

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
- No plan, status, handoff or other design document is kept in the repository. Canopy's specification is in Canopy's.
  CI reports progress from the code.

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

**The budget of gates 0 and 3** is for the stages each names, over all of Roslyn's assemblies on the corpus's
reference machine for builds (section 15.1): 0.25 seconds on the GPU, 1 second on multicore SIMD and 5 seconds on
single-core SIMD.

| Gate | Proves | Closes when |
|---|---|---|
| **0. Rules** | Rules are cheap to write and truly parallel | Canopy's own order of work is complete. Roslyn loads, outlines and imports within budget. Reachability in rounds, and ownership by solving all and selecting, run over Roslyn's real call graph and meet section 8.2. All are timed on every executor. On the GPU they run as one submission. The reference changes for an IL instruction and an ownership proof pass |
| **1. Cycles** | The memory model suits real programs | Allocation and pointer-write traces of Roslyn and a Stride game, recorded under stock .NET, are replayed offline. The report counts the deaths and checks that no proof in section 5.5 covers. The owner accepts it |
| **2. Thin whole** | The architecture holds end to end | One WASM program with classes, strings, virtual calls, a cycle, a finalizer and a caught exception matches stock .NET on every executor, using the real memory model. On the GPU, the build is one submission from assemblies to finished module. All three reference changes pass |
| **3. Scale** | The design survives size | Roslyn scans, freezes and solves within budget with no undeclared need. Counts removed are reported |
| **4. Coverage** | Any program compiles to WASM | The upstream suites pass on WASM for the newest .NET version, except cases that need threads or open programs. Roslyn compiles and runs, also as a live build (section 13.2), and both times are reported. The size target of section 11.1 is met |
| **5. Threads, plugins, openness** | They fit without changing the pipeline | Section 6's targets are met. A test plugin finds every write that depends on user input, changes those writes, adds a function derived from the program's own code, and publishes a table that refers to it. It gives the same bytes on every executor. An assembly added at run time works. The upstream cases gate 4 left out pass |
| **6. Native and package** | One package serves both outputs | Section 13 holds on clean machines for every kind of project and every covered .NET version. The upstream suites pass on two platforms with different processors and operating systems, with nothing in the compiler changed between them |
| **7. Release** | The claims are true | Self-hosting, the corpus and the demonstration meet sections 14 and 15. Every target in this document is met |

---

## 19. Hypotheses

| | Believed | Settled by | If it fails |
|---|---|---|---|
| **H1** | One parallel pipeline builds real programs faster than any existing compiler | Gate 0, then every later gate | The owner decides whether the pipeline's shape or its goal changes |
| **H2** | Proofs cover the cycles of real programs, so deciding stays within the target of section 5.6 | Gate 1 | New proof families are designed before the memory model is built |
| **H3** | Ownership can be solved by solving all and selecting, at Roslyn's size | Gate 0 | It is solved in rounds, with its depth measured |
| **H4** | At least 95 % of count operations can be removed (section 5.1) | Gate 3 by their number in the code, gate 4 by those Roslyn executes | The remaining classes are brought to the owner with their cost |
| **H5** | Reading shared references, and deciding cycles on shared objects, stay cheap and free of deadlock | Gate 5 | A new design for shared cycles is brought to the owner |
| **H6** | A native build that goes through LLVM still beats NativeAOT, which does not use LLVM | Gate 6 | The owner decides between less LLVM optimization, earlier in-house back ends, or a WASM-only claim for V1 |
| **H7** | Single-core SIMD beats NativeAOT's build despite a pipeline shaped for parallel devices | Gate 0, then gate 7 | The owner decides whether its bar stays |
| **H8** | Every stage fits the forms of section 8.2 | Gate 0 for the first stages, gate 2 for all | A stage that does not fit is brought to the owner |
| **H9** | One form of LLVM IR serves every platform, exceptions included | Gate 6 | What cannot be shared is brought to the owner |
| **H10** | A live build runs nearly as fast as a published one | Gate 4, on Roslyn | The owner decides where pause points may be left out |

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
