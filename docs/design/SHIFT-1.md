# Shift 1: compile time — memoized per-method work, cached across builds, lowered in parallel

Design lead: `design-lead-1`. Branch: `work/shift-1`. Thread: `shift-1`. Test range: 500–549 (all prefixes).
This file is the single source of truth for the shift; implementers ask in `shift-1-<piece>` and the answers land here.

## 1. The problem, measured

### 1.1 How it was measured

Container: 4 cores, 15 GB, Linux, .NET SDK 11.0.100, Node 24, main at defd846, framework from
`node tools/build-corelib.mjs`. Every compile ran alone, with `IL2WASM_IL_PHASES=1 IL2WASM_IL_ROUNDS_TRACE=1` and a
heap cap of `DOTNET_GCHeapHardLimit=0x300000000`; wall, CPU and peak RSS come from `getrusage` of the child
(`/usr/bin/time` is not in the image; the wrapper is in §9).

- hello: `Console.WriteLine("Hello, World!")`, through `Il2Wasm.IL.Tests framework <fw> hello.cs hello.wasm`.
- bench: `tools/bench/Programs.cs` plus `Bench.RunAll()` as Main, the same way (what `tools/bench.mjs` builds).
- self: `il2wasm src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll -o self.wasm --max-pages 65536` (SELFHOST-IL.md).

### 1.2 Numbers

| | hello | bench | self |
|---|---|---|---|
| wall | 13.5 s | 22.9 s | see §1.4 |
| CPU (user) | 15.6 s | 29.4 s | |
| peak RSS | 328 MB | 428 MB | |
| rounds | 8 (cap hit; never stable) | 8 (cap hit) | |
| methods reached, round 1 → encoded round | 1409 → 732 | 2970 → 2064 | |
| module | 216,645 B | 556,130 B | |

Per phase, summed over the rounds (ms):

| phase | hello | bench |
|---|---|---|
| reach (import + SCCP + summaries, all rounds) | 2,259 | 4,515 |
| solve (summaries, type sets, groups, released, signatures) | ~2,300 | ~2,600 |
| lower, rounds 0..6 (output **thrown away**) | 5,369 | 8,704 |
| lower, encoded round 7 (planner + IR inliner) | 822 | 1,252 |
| generate late + layout | 140 | ~200 |
| encode (back end) | 1,452 | 2,464 |

### 1.3 What the numbers say (the structural causes)

1. **Rounds multiply everything, and most of each round is discarded.** `IlCompiler.CompileOnce` runs up to
   `RoundFacts.Rounds` = 8 whole rounds. Every round reaches, imports, solves *and lowers* every reached method, but
   only the last round's module is encoded. Rounds 0..6 are lowered only to learn the three things lowering knows and
   the IR does not: the methods it imports late, the types it constructs, and the methods it marks indirect (`NeedLog`,
   `SeedNext`, `Facts.MarkIndirect`). That is **40% of hello's wall time and 38% of bench's** spent producing code
   that is dropped. Non-final rounds lower the *naive* plan (`PlanMethod`: `Pipeline.Planned` gates the planner and
   the inliner to `FinalRound`), so their lowering is a function of the imported body and of compiler state, not of the
   solve.
2. **Nothing is reused across builds.** CoreLib and the stock libraries are imported, summarized and lowered from IL on
   every build, although their IL changes only when the framework does. In hello essentially every reached method is a
   framework method.
3. **Within a build, reuse already works — for imports only.** `Reach/ImportCache.cs` keeps each method's import with
   the list of round facts it read and their answers; a later round reuses it when every read answers the same
   (round 2 of hello: 1393 kept, 165 made). This is the right mechanism; it is limited to one compile and to imports.
4. **Only the back end is parallel.** CPU/wall is 1.15 (hello) and 1.28 (bench) on 4 cores: import, solve and lowering
   are serial; only `WasmModule.EachFunction` passes run on several threads.
5. **Restart on a late discovery.** A program whose reach finds `Threads.SpawnCore` (or `GC.GetGeneration`) is
   compiled again from scratch with the switch on (`Lower/Threads.cs`). The self-build is one: its first 24.5 s of
   reach are thrown away (§1.4).

### 1.4 The self-build

<!-- filled from the measurement run; see the STATUS message in shift-1 for the raw log -->
Run in progress at the time of the first push; the table is completed in the next commit. Seen so far: round 0's reach
takes 24.5 s and 1.4 GB, then the threaded restart, round 0 again 21.3 s to 2.0 GB, signatures 3.3 s at 2.3 GB.

## 2. Why not "compile CoreLib to an object file once"

Separate compilation of the framework (a per-assembly object, linked per program) cannot keep the output
byte-identical, and the owner's rules make byte-identity non-negotiable. Every lowered framework body depends on
facts of the whole program:

- unwritten statics, constant arguments, return values, field value sets and slot implementations (`RoundFacts`):
  they delete branches and calls inside CoreLib methods;
- the ownership solution (`ProgramSolution`: summaries of callees, type sets, cycle groups, released types,
  signatures): it decides every retain and release the plan places;
- devirtualization over the constructed types; the IR inliner's choices; type ids and the dispatch layout.

So the unit of reuse is not an assembly but **one per-method computation, reused whenever every whole-program fact
it read has the same answer**. For framework methods most answers are the same from one program to the next (a
CoreLib method rarely reads a fact the program changes), so in practice each is computed once and reused across
programs; when a fact does change, only the methods that read it are recomputed, and the output is exactly what a
from-scratch compile makes. The *per-assembly* part of the plan survives as the cache's **invalidation tier**: a
framework method's entries are keyed by the framework's content hash; a program method's by the program's.

## 3. The design

One mechanism, used at three places, plus parallelism on top of it.

### 3.1 Memoized queries with recorded reads

A **query** is a per-method computation that must be a pure function of:

- its **content key**: the method's stable identity (§4.1) and the content hashes of the tiers it can read
  (framework tier: `framework.txt`'s hash; program tier: the hash of the program's assemblies, in order) and the
  **configuration fingerprint** (compiler assembly MVID, runtimeconfig feature switches, `Constants.Threads`,
  `Checked`, `CountObjects`, every `IL2WASM_*` switch that is read at all, `MaxPages`);
- the **whole-program facts it reads**, every one through a tracked accessor that appends `(kind, key, answer)` to
  the query's read log.

A cached result is reused when re-asking each logged question in the current compile gives the logged answer. This
is ImportCache's rule (it already holds in production across all suites); the shift makes it general, persistent, and
applies it to lowering.

**Byte-identity by construction, checked by verify mode.** If every input is tracked, a hit returns what recomputing
would. An untracked input is a bug, and `IL2WASM_CACHE=verify` finds it: every hit is recomputed and compared
(serialized form), and a mismatch fails the build naming the method and the first differing field. The shift's tests
(§6, range 500–549) compile every IL test program cold, warm and verify, and require identical module bytes.

### 3.2 Where it is used

| Query | Inputs (beyond the content key) | Result | Saves |
|---|---|---|---|
| **Q1 import** (exists, in-compile) | `RoundFacts` reads (exists); substitutions and switches (config key); `PureCalls` answers (order-free memo, keyed by call) | `ImportFacts`, `MethodSummary` | SCCP + first import, every round, every build |
| **Q2 naive lowering effects** (new) | Q1's result (the body is a function of it); the compiler-state reads lowering makes (§4.3) | the **effect log**: functions asked for (`FunctionFor`, `DispatchFor`, `GuardFallback`, …), types constructed, methods marked indirect, late imports, literals, warnings | lowering of every method in rounds 0..n-1 |
| **Q3 final lowering** (new, after Q2) | Q1's result; the solution reads the planner and the IR inliner make, through a tracked view of `ProgramSolution` (§4.4) | the lowered `WasmFunction` (symbolic: §4.2) plus its effect log | the encoded round's lowering, across builds |

Q2 is the first deliverable and the biggest single win: rounds 0..6 stop lowering at all for every method whose
import is a hit and whose effect log is known, and replay the log instead. In-compile alone that removes most of the
5.4 s (hello) and 8.7 s (bench) of discarded lowering, because from round 2 on almost every import is a hit. Across
builds (persisted), round 0 benefits too.

The back end's per-function passes (a content-addressed cache of a function's optimized body) are **not** in this
shift's first cut: the back end alternates whole-module steps (identical-body merge, the inliner, `Fresh`) with
per-function ones, so a per-function result is only reusable after the whole-module inputs are fixed. Measured first
on the self-build (§1.4); if encode dominates there, it becomes piece 6.

### 3.3 Persistence

`CacheStore` (§4.5) keeps entries in `$IL2WASM_CACHE_DIR` (default `<framework dir>/../il2wasm-cache` next to the
framework, else `$XDG_CACHE_HOME/il2wasm`). Layout: one directory per configuration fingerprint, one append-only
segment file per tier per compile, an index loaded lazily. Writes go to a temp file and are renamed, so a killed
compile never leaves a torn entry; concurrent compiles (the test runner's shards) write separate segments and never
lock each other. A size cap (default 2 GB) drops whole old segments. Entries are versioned by the compiler MVID, so a
rebuilt compiler starts cold — the cache can never mix two compilers.

A **framework warm-up**: `node tools/build-corelib.mjs --warm` compiles hello and the bench into the store right
after the framework is laid out, so the first real build already finds CoreLib's common methods.

### 3.4 Parallelism

Both phases that are serial today become wave-parallel with a deterministic merge:

- **Reach (imports).** `ImportMethod` already has "no effect on the module" (Phases.cs). The reach worklist takes all
  pending methods as one wave, imports them on `Environment.ProcessorCount` workers, and merges the results serially
  in the worklist's order. Shared state touched by an import is made thread-safe: `PureCalls` memo (lock-striped,
  answers are order-free), the read logs (per query), the NativeAOT type system (its hashtables are
  `LockFreeReaderHashtable`, built for ILC's parallel compile — audit `IlContext`'s own additions).
- **Lowering.** With Q2/Q3's effect log, lowering a method no longer mutates the compiler: it writes a body with
  symbolic references (§4.2) and an effect log. A wave is the queue's current content; its methods are lowered in
  parallel, then their logs are applied serially in queue order. Applying in queue order makes exactly the function,
  type and literal orders the serial loop makes, so the module is byte-identical to the serial build.

Determinism is checked by the same tests with `IL2WASM_PARALLEL=1` vs `0` and by `tools/determinism.sh`.

### 3.5 Rounds and restarts (driver changes)

- Non-final rounds call Q2 instead of lowering (above).
- The threads/generations restart keeps every cached query whose configuration key does not involve the switch.
  Threads changes `Constants.Threads`, which is in the configuration key, so after the restart the threaded
  configuration's entries are used; with the persistent store, a warm self-build pays neither configuration's imports
  from scratch.
- Not in this shift: changing the round algorithm itself (the worklist, solve-only rounds). They change the facts and
  so the output; Shift 1 keeps output identical to today.

## 4. Interfaces

### 4.1 Stable references (`src/Il2Wasm/IL/Cache/SymbolCodec.cs`)

```csharp
namespace Il2Wasm.IL.Cache;

/// A type-system entity as bytes that mean the same in another compile of the same inputs: module MVID + metadata
/// token for definitions; the definition plus encoded instantiation for instances; a tag for compiler-made methods
/// (ArrayMethod, ILStubMethod, unsafe accessors, variants) with their own stable parts.
public sealed class SymbolCodec
{
    public SymbolCodec(Il2Wasm.IL.Types.IlContext ctx);
    public void Write(ref CacheWriter w, TypeDesc t);
    public void Write(ref CacheWriter w, MethodDesc m);
    public void Write(ref CacheWriter w, FieldDesc f);
    public TypeDesc ReadType(ref CacheReader r);
    public MethodDesc ReadMethod(ref CacheReader r);
    public FieldDesc ReadField(ref CacheReader r);
    /// The tier a symbol belongs to: Framework when its module and every instantiation argument are framework modules.
    public Tier TierOf(MethodDesc m);
}
public enum Tier : byte { Framework, Program }
public ref struct CacheWriter { /* LEB128 ints, strings, byte spans; Span-based, no allocation per call */ }
public ref struct CacheReader { /* the inverse; throws CacheFormatException on a malformed entry */ }
```

### 4.2 Symbolic lowered bodies (`src/Il2Wasm/IL/Cache/LoweredCodec.cs`)

A lowered body's instructions already refer to `WasmFunction`, `WasmGlobal`, `IAddress` objects rather than indices;
the remaining raw numbers are type ids (`IlCompiler.TypeId`, remapped at encode by `Module.TypeIdMap`) and literal
indices. Lowering emits those through `ISymbols` so the codec can write them by symbol:

```csharp
public interface ISymbols
{
    WasmFunction Function(MethodDesc m);            // FunctionFor
    WasmFunction Dispatch(MethodDesc slot);          // DispatchFor
    WasmFunction Generated(GeneratedKey key);        // IsInst/Cast/Unbox/Init/GuardFallback/thunks: one key type
    int TypeId(TypeDesc t);                          // provisional id; written to the cache as the TypeDesc
    IAddress Literal(string s);
}
public readonly record struct GeneratedKey(GeneratedKind Kind, TypeDesc? Type, MethodDesc? Method, string? Extra);

public static class LoweredCodec
{
    public static void Write(ref CacheWriter w, SymbolCodec s, WasmFunction f);            // locals + body, symbols by key
    public static void Read(ref CacheReader r, SymbolCodec s, ISymbols into, WasmFunction f);
}
```

### 4.3 The effect log (`src/Il2Wasm/IL/Lower/Effects.cs`)

```csharp
/// What lowering one method asked of the compiler, in the order it asked. Replaying it on the compiler is the same as
/// the lowering having run, apart from the body.
public sealed class EffectLog
{
    public readonly List<Effect> Items = [];
    public readonly List<(char Kind, object Key, string Answer)> Reads = [];   // compiler-state questions, as ImportCache
}
public enum EffectKind : byte { Function, Dispatch, Generated, Constructed, Indirect, LateImport, Literal, Warning, TypeId }
public readonly record struct Effect(EffectKind Kind, TypeDesc? Type, MethodDesc? Method, GeneratedKey Generated, string? Text);

public sealed partial class IlCompiler
{
    /// The sink lowering writes to: today's direct mutation (serial, no log), a recording sink (memo), or a buffered
    /// sink (parallel; applied at the wave's end in queue order).
    internal ILoweringSink Sink;
    internal void Replay(EffectLog log, MethodDesc by);
}
```

Compiler-state questions lowering asks (is a type preinitialized, `Implementation(t, slot)`, a type's layout, …) are
recorded in `EffectLog.Reads` with their answers, exactly like `RoundFacts.Answer`; the first implementer task in
piece 3 is the inventory of those reads (grep of `_c.` in `FunctionLowering*.cs` and the helpers it calls).

### 4.4 The tracked solution view (`src/Il2Wasm/IL/Memory/SolutionReads.cs`)

```csharp
/// ProgramSolution's read surface as the planner and the inliner use it, each read logged with its answer, so Q3 can
/// tell whether the solution a method saw is the same. Answers are canonical strings or hashes (sorted sets).
public interface ISolutionView
{
    MethodSummary? Summary(MethodDesc m);
    IEnumerable<MethodDesc> Targets(MethodDesc slot);
    bool Covers(MethodDesc m);
    // … the rest of the surface Plan.cs, Borrows.cs, Canon.cs, Inline.cs, Signatures.cs read; the inventory is piece 5's first step
}
```

### 4.5 The store (`src/Il2Wasm/IL/Cache/CacheStore.cs`)

```csharp
public sealed class CacheStore : IDisposable
{
    public static CacheStore? Open(string? dir, ConfigKey config);   // null: caching off (IL2WASM_CACHE=off)
    public bool TryGet(QueryKind q, Tier tier, ReadOnlySpan<byte> key, out ReadOnlyMemory<byte> value);
    public void Put(QueryKind q, Tier tier, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);  // buffered; flushed at Dispose
    public CacheStats Stats { get; }
}
public enum QueryKind : byte { Import = 1, Effects = 2, Lowered = 3 }
public sealed record ConfigKey(Guid CompilerMvid, string FrameworkHash, string ProgramHash, string Switches);
```

Switches: `IL2WASM_CACHE=off|on|verify` (default `on` once piece 6 shows it never changes bytes on the full suites;
`off` until then), `IL2WASM_CACHE_DIR`, `IL2WASM_PARALLEL=0|1|n`, `IL2WASM_CACHE_STATS=1` (hits/misses per query and
tier on stderr).

## 5. Migration plan (what replaces what)

1. `Reach/ImportCache.cs` becomes Q1 on top of `CacheStore`: its in-memory `Entry` stays the hot path, misses fall
   back to the store, new entries are written to it. `RoundFacts.Answer` stays the read log.
2. `IlCompiler.CompileMethodCore` in a non-final round: Q2 lookup → `Replay` on a hit; on a miss, lower with a
   recording sink and store the log. The body of a non-final round is no longer built on a hit. `NeedLog` is fed by
   `Replay` as it is fed by lowering today.
3. `IlCompiler.TypeId/Constructed/FunctionFor/DispatchFor/...` go through `ILoweringSink`; the default sink is
   today's code, so behaviour is unchanged until a piece switches the sink.
4. The final round: Q3 lookup → `LoweredCodec.Read` + `Replay`; miss → lower, store.
5. The reach loop in `Memory/Solver.cs` becomes wave-parallel; `LowerPhase`'s queue loop becomes wave-parallel over a
   buffered sink.
6. Nothing is deleted until the shift is verified; the old paths stay reachable with `IL2WASM_CACHE=off
   IL2WASM_PARALLEL=0` and are removed in the shift's last commit.

## 6. Pieces

No two pieces own the same file. Each piece's tests live in its sub-range; "the cache tests" are the runner mode in
piece 4.

| # | Piece (thread) | Owns | Depends on | Tested by | Range |
|---|---|---|---|---|---|
| 1 | **store** (`shift-1-store`) | new `src/Il2Wasm/IL/Cache/SymbolCodec.cs`, `CacheStore.cs`, `ConfigKey.cs`, `CacheWriter/Reader.cs`, `LoweredCodec.cs` | — | unit checks in a new `tests/Il2Wasm.IL.Tests/CacheChecks.cs`: every symbol and lowered function of hello and bench round-trips; two processes writing the store at once; a torn segment is ignored | 500–509 |
| 2 | **import** (`shift-1-import`) | `Reach/ImportCache.cs`, `Reach/RoundFacts.cs`, `Reach/PureCalls.cs`, `Ir/ImportFacts.cs`, `Memory/Summary.cs` (their serialization) | 1's interfaces (stubs until 1 lands) | Q1 persisted; verify mode clean on the default suite; hit rates hello→bench, bench→hello reported | 510–519 |
| 3 | **effects** (`shift-1-effects`) | `Lower/IlCompiler.cs`, `Lower/Need.cs`, new `Lower/Effects.cs`, `Lower/Threads.cs` (the restart) | 1 | Q2: non-final rounds replay; same bytes cold/warm/verify on all suites; hello and bench time per round | 520–529 |
| 4 | **measure** (`shift-1-measure`) | new `tools/compile-bench.mjs`, new runner mode `cache` in `tests/Il2Wasm.IL.Tests/Program.cs` + new `tests/Il2Wasm.IL.Tests/CacheMode.cs`, `tools/build-corelib.mjs` (`--warm`), `tools/determinism.sh` | — (uses the switches as they appear) | the tool itself on main; then every piece's numbers | 530–539 |
| 5 | **parallel** (`shift-1-parallel`) | `Memory/Solver.cs` (reach waves), `Lower/FunctionLowering*.cs`, new `Memory/SolutionReads.cs`, `Ir/Importer.cs` thread-safety | 3 (the sink) for the lowering half; the reach half is independent | `IL2WASM_PARALLEL=0` vs `1` byte-identical on all suites; wall time hello, bench, self | 540–549 |

Q3 (final-round lowering cached) is split between pieces 3 (the driver: lookup and replay) and 5 (the tracked
solution view); it is the shift's last step, started when 2, 3 and the reach half of 5 are merged.

Sequencing: 1 and 4 start at once; 2, 3 and the reach half of 5 start at once against 1's interfaces (§4 is fixed, so
they code against it while 1 is built); the lowering half of 5 starts when 3's sink is merged.

## 7. Targets

Measured with `tools/compile-bench.mjs` in the same container as §1, against main:

- hello: 13.5 s → under 4 s warm, under 8 s cold; bench: 22.9 s → under 7 s warm.
- self-build: under half of today's wall time warm, peak memory not above today's.
- Cold (empty cache), serial: no slower than today by more than 3% (the cost of recording).
- Output: byte-identical to main's for every IL test program, cold, warm, verify, parallel and serial.
- Speed and size of the output: unchanged by construction (same bytes); `bench-ab`/`frames-ab` run once at the end as
  the AGENTS.md check.

## 8. Risks

| Risk | Mitigation |
|---|---|
| An untracked input makes a hit wrong (output differs from a cold compile) | verify mode recomputes every hit; the cache tests run cold/warm/verify on every IL test program; the cache stays `off` by default until piece 4 shows the full suites clean |
| Lowering's compiler-state reads are many and scattered, so Q2's read inventory misses one | the sink makes every mutation explicit; reads are found by verify mode; Q2 is first applied only to non-final rounds, whose output is never encoded — a wrong Q2 hit can only change seeds, and verify catches the change in the facts |
| `PureCalls` and preinit read static values that differ by program | they are already order-free within a compile; across builds their answers are recorded as reads (piece 2), not trusted |
| The parallel reach finds a thread-unsafe corner of the type system | waves are merged serially; `IL2WASM_PARALLEL=0` is the fallback; the determinism test runs both |
| Memory: a persisted cache adds an index, parallel lowering holds a wave of bodies | the index is loaded lazily per tier; waves are capped in size; peak RSS is a target in §7 |
| Stale cache after a compiler rebuild | the compiler MVID is in the configuration key |
| The threaded restart doubles the self-build's import work | the threaded configuration's entries are persisted; a warm self-build pays neither |

## 9. Measurement wrapper

```python
# rtime.py: wall, CPU and peak RSS of a child process
import sys, subprocess, resource, time
t=time.time(); p=subprocess.run(sys.argv[1:]); w=time.time()-t
r=resource.getrusage(resource.RUSAGE_CHILDREN)
sys.stderr.write(f"WALL {w:.1f} s  USER {r.ru_utime:.1f} s  SYS {r.ru_stime:.1f} s  MAXRSS {r.ru_maxrss//1024} MB  exit {p.returncode}\n")
```

Piece 4 replaces it with `tools/compile-bench.mjs`.
