# Shift 6: size through one optimistic whole-program dataflow

Design lead: `design-lead-6`. Branch: `work/shift-6`. Thread: `shift-6`. Tests: 750–799.
Status: **approved** (lead, 2026-12-05; work/size-hello merged in as the base). Prototype on this branch: the engine core (`src/Il2Wasm/IL/Reach/Dataflow/`) and its checks (`tests/Il2Wasm.IL.Tests/DataflowChecks.cs`, group `dataflow`, 750–755).

This file is the single source of truth for the shift. Implementers read all of it, then their piece (section 6).

## 1. The problem, measured

### 1.1 Numbers

Container measurements, 2026-12-05, on `work/size-hello` (bc6f2391, main plus that branch's five rules), .NET SDK
11.0.100-rc.3, Node 24, 4 cores. `tools/hello42.cs` (`Console.WriteLine(42)`), compiled with
`dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework artifacts/framework tools/hello42.cs out.wasm`,
run with `node host/run.mjs` (all print 42). Sizes with `IL2WASM_NAMES=1 IL2WASM_IL_REACH=… IL2WASM_SIZES_FILE=…`, read
with `tools/il-reach.mjs` and `tools/size-report.mjs`.

| Build | Module | Compile (wall) | Reach |
|---|---:|---:|---|
| main (STATUS, SIZE-HELLO.md) | 220,088 B | | |
| size-hello, default (8 rounds; settles at round 7) | **88,754 B** | 10.3 s | round 1: 1,408 methods at 5.4 s … round 7: 369 methods at 9.4 s |
| size-hello, `IL2WASM_IL_WORKLIST=1` (the existing optimistic experiment) | 122,770 B | 8.7 s | worklist 0: **430 methods at 0.8 s**; its whole round's lowering seeds 1,139; worklist 1: 1,256 |
| size-hello, `IL2WASM_RANGES=1 IL2WASM_NATIVE_FACTS=1 IL2WASM_IL_ROUNDS=10` (SIZE-HELLO.md 9) | 66,740 B | | rounds settle at 8, then one more |
| NetWasm (SPEC 9 goal) | 28,383 B | | |

The 88,754 B module: code 67,725 B in 396 functions, data 32,108 B unpacked (31,432 B of it 482 literals; ~11 KB
packed), frames ~5 KB, inline map ~3 KB.

### 1.2 What keeps the bytes (default build, first-reach tree; upper bounds)

| Kept by | Bytes | Why it is kept | What proves it dead |
|---|---:|---|---|
| `BrowserConsoleStream.Write` → `Interop.GetIOException` → `StrError` → `CreateStringFromEncoding` → UTF-8 decode | 13,160 | `Interop.Sys.Write` could return < 0 | `SystemNative_Write` returns ≥ 0 on the console handle: a 9-link chain of facts (handle field, `DangerousGetHandle`, marshaller, P/Invoke argument and return), **one link per round** |
| `Utf8Encoder.GetBytes` → `ThrowHelpers.InvalidCast` → `string.Concat` → `Type.FromId` → `RuntimeType.Make` | 6,815 | the cast `(EncoderNLS)encoder` can fail | the encoder value is only ever an `EncoderNLS` (a value's type set, not a type's constructed subtypes) |
| `NumberFormatInfo.GetInstance` → `CultureInfo.GetFormat` → `CultureData` | 6,432 | `int.ToString` formats a negative number with the culture's sign | 42 reaches `TextWriter.Write(int)` through the `TextWriter.WriteLine(int)` dispatch: a constant argument through a devirtualized call |
| `ThrowHelpers.NullReference` → exception allocation, `ReportUnhandled`, `Exception.Message` | 4,830 + 4,800 | null checks the facts do not discharge | partly real .NET error paths (keep); partly non-null facts that need the same fused propagation |
| Real work: StreamWriter, UTF-8 encoder, `UInt32ToDecChars`, runtime (`rt.*`, allocator, ~18 KB) | the rest | .NET's path for `Console.WriteLine(42)` with the stock Console (owner ruling D2) | not this shift's: planned next from `tools/size-keep.mjs`'s dominator tree |

Before size-hello's typed holes, the largest item was **the formatting web** (SIZE-HELLO.md 9): `string.Format` →
`IFormattable.ToString` on int → `FormatInt32Slow` → `ValueListBuilder.Grow` → `ArrayPool.Rent` → `ThrowNegative` →
`string.Format`, about 51 KB, with every entry into it made by facts that code inside it produced.

### 1.3 The causes

Each item in 1.2 is the same three structural causes. A local rule removes one item.

1. **The rounds are pessimistic.** Round 1 reaches everything that any call could reach under no facts (1,408 methods)
   and each later round only *removes* code, using the facts of the round before (`Reach/RoundFacts.cs`). A web whose
   way in is made by facts from code inside it, like the formatting web, keeps itself alive: round *n* reached it, so
   round *n*'s facts include its own contributions, so round *n*+1 reaches it again. No number of rounds drops it.
   ILLink (MarkStep) and NativeAOT (DependencyAnalysisFramework, ILScanner) are both **optimistic**: nothing is
   reached until a reached thing marks it, so a web that only reaches itself is never entered.
2. **The facts are not fused.** Constant arguments, returns, field values, ranges, native facts and devirtualization
   are each computed in one round and read in the next. A chain of *k* facts needs *k* rounds (the console error path
   needs 9; the default cap is 8 and 12 was rejected for compile time). In one interprocedural fixed point (Wegman–
   Zadeck SCCP over the call graph, as NativeAOT's scanner and RyuJIT's whole-program devirtualization share) a callee's
   return is used by its callers in the same pass, so chain length costs nothing extra.
3. **The analysis does not know what lowering needs.** Lowering asks for methods and types the IR's summaries do not
   show (`Lower/Need.cs`: 879 late imports in the worklist build of hello) — generated parts (dispatch, destroy,
   delegate thunks, reflection records, attributes, marshalling), runtime helpers that the memory plan picks (arena,
   group links), inliner callees, and the bodies of idioms. These come back as *seeds with unknown callers*, so their
   arguments are Bottom. That is why the existing optimistic worklist is *larger* (122,770 B): its first pass reaches
   430 methods, then one whole pessimistic round of lowering seeds 1,139, and it also runs with the fact-guarded
   idioms off (`ProgramFacts.NoIdioms`), so the formatting web gets in through the untyped `string.Format`. NativeAOT
   solves this by making the scanner declare every dependency codegen will have (each node's static, conditional and
   dynamic dependencies) and checking codegen against the scanner's result.

## 2. The design

**One optimistic, monotone, interprocedural fixed point that is the only reach of the program**, ported from
NativeAOT's DependencyAnalysisFramework and ILScanner and ILLink's MarkStep and trim dataflow (dotnet/runtime v11.0.0,
MIT; notices in THIRD-PARTY-NOTICES.md), on il2wasm's IR. It replaces the rounds, `Lower/Worklist.cs` and
`Lower/Need.cs`. Lowering runs once, over its result.

### 2.1 The graph

The program is a set of **nodes** (2.3). The engine starts from the roots (main, exports, plugin roots, the runtime's
entry points) and marks nodes. Marking a node asks its **dependency source** for the node's dependencies:

- **static**: `n` needs `m` (a call, a constructed type, a static constructor, a generated part);
- **conditional**: `n` needs `m` once `c` is marked too (NativeAOT's `CombinedDependencyListEntry`): a virtual slot
  use × a constructed type → that type's implementation; a constructed type × its finalizer; a reflected type × a
  member kind → the members; a generic virtual slot use × an instantiation → the instantiated implementation;
- **dynamic**: found only once more of the graph is marked (NativeAOT's `HasDynamicDependencies`): a slot's
  implementations over the constructed types, a reflection sink over the Type values that reach it, a generic virtual
  method over the instantiations that reach it.

Nothing is reached unless a marked node depends on it. A web that only depends on itself is never marked (cause 1).

### 2.2 Facts in the same fixed point

Every fact is a lattice **cell** that starts at Top (optimistic: "no contribution yet") and only descends as reached
code contributes (meet). The cells:

| Cell | Key | Lattice | Contributed by |
|---|---|---|---|
| argument | (method, index) | `Val` (Top, Const, NonNull, Typed/exact, Range, Bottom) | each executable call site the import saw; an indirect root contributes Bottom |
| return | method | `Val` | each executable return |
| instance field | field | `Val` | each executable store; address taken → Bottom |
| static written | field | bool | stsfld, address taken |
| value types | (method, index) / return / field | `TypeSet`: ≤ 4 exact types, else Bottom | as `Val`, from `newobj`, casts, returns (new, closes the `InvalidCast` path) |
| slot implementations | slot | set of methods | conditional dependencies as types are constructed |
| constructed under a base | type | set of types | `ConstructedNode`s |
| Type values | `FlowLoc` | `FlowExpr` (Reach/TypeFlow.cs) | typeof, GetType, DAM-annotated places |

A method's **import** (IL → IR, SCCP, the import's facts, the fact-guarded idioms) reads cells through a recorded view
(`IFactView`, 3.2). When a cell descends, every import that read it is redone, and only those (the reader tracking
`Lower/Worklist.cs` and `Reach/ImportCache.cs` already do). The redone import's contributions are met into the cells
again; its dependencies are added to the graph.

**Monotonicity is the invariant**: a weaker fact can only give an import *more* code (more dependencies, weaker
contributions), never less. Then every cell descends, the marked set only grows, and the fixed point is the unique
greatest one, whatever the order. Every fact-guarded rewrite must keep this (a rule that adds code under a *stronger*
fact is not allowed); the engine checks it in `IL2WASM_DATAFLOW_CHECK=1` builds (a redone import's dependencies ⊇ the
previous ones; its contributions ⊑ the previous ones).

**The first allowed loss (ruled 2026-12-05 on impl-6-core's measurement): a call replaced by its callee's value.** To
know a callee's return the callee must be marked; once the return is known the caller may fold the call (a constant
return, a pure call), and the caller no longer depends on the callee. That is inherent to fused returns. So:
- the check accepts that a node processed again loses `MethodNode(c)` **only** when the node read c's return cell
  (`'r'`, or the pure-call cell) in that processing and the cell is no longer Top; any other loss stays an error;
- `Result.IsLive(n)`: the nodes the roots reach through each node's **last** dependencies. A node marked earlier and no
  longer depended on is not live; its contributions stay in the cells (that only weakens facts, so it is sound);
  lowering lowers the live set, the graph writes not-live nodes as `L` lines, size-keep ignores them;
- folding a call away is allowed only where it is today (the callee's value is its value at every return and the call
  has no other effect: PureCalls, constant returns of side-effect-free bodies); the engine does not widen that.
**The second allowed loss (ruled 2026-12-05 on impl-6-idioms' ask): a fact-guarded replacement whose guard fails.** A
rule "call c becomes helper h while guard G holds" (the console encoder and UTF-8 decoder idioms, format lowering and
typed holes) depends on h under G and on c under not-G. G must itself be monotone: true at Top, and once false never true
again as facts descend; so each replacement flips at most once, from h to c, never back. Then:
- the source declares h through `IDepSink.Replacement(DepNode target, string reason)` (Static plus the permission);
  the idioms record the helpers they introduced in an ambient per-import list, which `MethodSource` maps to
  `Replacement` (core's files);
- the check accepts that a node processed again loses a target its previous processing declared as a Replacement, only
  when this processing read a cell that changed since; any other loss stays an error;
- h stays marked, drops out of `Result.IsLive`, and lowering does not lower it. Declaring h always instead would lower
  it in every program whose guard fails (a size regression), so the loss is the right shape.
The idioms run inside the engine always (no `NoIdioms`) once this is in: measured on hello, 895 → 434 methods marked and
1.8 → 0.8 s.

**Companions of the two losses (ruled 2026-12-06).** Both only touch values; a lost dependency is never let through
except by the two losses above. A cell is the meet of every contribution ever made to it, so a contribution that rises
cannot raise the cell: it costs precision, not soundness (the batch order keeps the history deterministic).
- A callee's argument contribution may narrow or go when the node read that callee's `'r'`/`'h'` and the answer is not
  Top (the first loss's companion: one of the calls folded).
- In a processing where a Replacement was lost and a read answer changed, a rise in any value or type contribution of
  that node is accepted ("value rise downstream of a lost replacement", listed under `CHECK=log` and counted by the
  probe). Example: format lowered to Concat8 folds to `""` and feeds a first-body Concat; when the hole's fact falls,
  `SR.Format` returns with a Top `'r'` and the Concat argument rises.
- A call the final body makes and the first body does not is fact-introduced and is declared with `Replacement`
  (implicitly, beside the FactGuarded list). What a node declares is only what its final body does in executable code.

The two other kinds impl-6-core found are not exceptions; they are sources reading Top pessimistically, fixed at the
source (`values`): a branch whose condition is Top is not executable (the import keeps neither arm until it is
decided), and a call on a receiver that is Top is not executable (no object yet), so a slot use never turns into a
direct call by descending.

**Ranges** need a widening to terminate: a range cell that descends more than 3 times goes to Bottom (or to the type's
full range), as RyuJIT's assertion prop and SCCP implementations do. Because widening is order-dependent, the engine's
order is deterministic (2.6).

### 2.3 Node kinds

| Node | Marked when | Its dependencies |
|---|---|---|
| `MethodNode(m)` | called, ldftn'd, a slot's implementation is selected, a root | the import's calls, constructs, slot uses, initializers, field accesses, generated parts its lowering will need (2.4) |
| `ConstructedNode(t)` | `newobj`, box, array, the runtime allocates one, preinit leaves one | its type record, destroy part (by the memory plan, 2.5), finalizer (conditional on `Finalize` overridden), conditional slot implementations |
| `SlotUseNode(slot)` | a virtual or interface call is executable | dynamic: the implementations over constructed types the receiver's `TypeSet` admits |
| `GvmUseNode(slot, inst)` | a generic virtual call | dynamic: instantiated implementations (NativeAOT `GVMDependenciesNode`) |
| `InitNode(t)` | a static access that may start the cctor | the cctor `MethodNode`, unless preinit runs it at compile time (then the objects it leaves are `ConstructedNode`s and its stores are field contributions) |
| `GeneratedNode(kind, key)` | asked by another node (2.4) | the runtime helpers and methods the generated code calls |
| `ReflectedNode(t, members)` | a Type value reaches a sink (DAM, GetMethod("name"), Activator, …) | the members asked for, their records (ILLink `ReflectionMarker`) |
| `RuntimeHelperNode(name)` | a node's lowering will call `Il2Wasm.Runtime.*`/`rt.*` | the helper's `MethodNode` |

### 2.4 What lowering needs, declared up front

Every request lowering makes today without the IR showing it becomes a dependency declared by the node whose
lowering makes it, computed from the same inputs lowering uses (the import, the type, the final facts). A method's own calls are those of its **final** import (the body lowering emits) in the blocks that import's SCCP
found executable; the first import (without facts) never decides what is skipped (ruled 2026-12-05, test 785). The
inventory (from `NeedLog` callers and the 879 late imports of hello's worklist build):

- generated parts: dispatch stubs and shared dispatch cases, destroy/retain/release/copy functions, delegate invoke
  thunks and reverse thunks, reflection records, attribute blobs, marshalling stubs, static blocks and initializers,
  exports, unsafe accessors, frame methods;
- runtime helpers picked by the IR shape (allocation, casts, throw helpers, bounds, checked arithmetic, string
  literals, stackalloc, unwinding) and by the memory plan (arena, group link and join, finalizer phases);
- the inliner's callees (always a subset of the import's calls: no new dependency, but they must be the import's
  calls under the final facts);
- idioms' helpers (`Utf8Encoder`, `Utf8Decoder`, `FormatHole`, `string.Concat` from format lowering).

Measured on the prototype (hello42, `IL2WASM_DATAFLOW=1 IL2WASM_DATAFLOW_GRAPH=g.txt`, compared with the rounds'
`IL2WASM_IL_REACH` list): 198 of the module's 427 methods are not marked by the probe. By kind: runtime helpers (`Rt`,
`Engine`, object marks, return keepers) 29; P/Invoke servers (`Il2Wasm.Runtime.Natives`, `Interop+Sys`) 11; throw
helpers 6 and the exception constructors they call 19; idiom helpers (`Utf8Encoder`, `Utf8Decoder`) 6; and 127 library
methods reached through those, or through objects that preinitialized statics leave (`CultureInfo`, `CultureData`,
`NumberFormatInfo`: types constructed at compile time that the probe does not mark yet). That list is `needs`' and
`core`'s (preinit) to drive to zero; regenerate it with the commands in section 8.

**After the fixed point lowering runs once**, and every request it makes is checked against the result (NativeAOT
compares codegen with the scanner). A request for an unmarked node is a compiler bug: under
`IL2WASM_DATAFLOW_CHECK=1` (on in the test runner) it fails the compile naming the request and its requester; in a
shipped compile it is served soundly — imported late with every fact it would read at Bottom — and counted in a
diagnostic, so behaviour never depends on the bug. The tests assert zero such requests.

### 2.5 The memory plan

`Memory/Solver.cs` (ownership signatures, thread escape, cycle groups) runs on the marked set after the fixed point,
unchanged. The helpers its plan selects (arena, group links) are dependencies of `GeneratedNode(destroy, t)` and of
the methods whose plan uses them, so they are added as **roots of the same engine** after the solve; the engine resumes
(facts only descend, the marked set only grows) and the solve runs again only if the marked set changed. This replaces
`Solver.NeedsAnotherRound` and the extra rounds. Expected: zero or one resume on every test program; measured per test.

### 2.6 Determinism and compile time

- The engine is single-threaded in its marking and meeting; imports may run in parallel in batches, but their results
  are merged in node-id order, and node ids are assigned in a deterministic order (root order, then dependency order
  within a node). Same input, same order, same widening, same module bytes (tools/determinism.sh).
- Cost model: the worklist experiment reached hello's fixed point in **0.8 s against 9.4 s** for the rounds, and redid
  739 imports of 430 methods. Each method is imported once plus once per change of a fact it read (bounded by the
  lattice height times its reads). The import cache keeps working (its key is the reads' answers). Target: no
  program compiles more than 3% slower than main; hello and the large library program
  (`library-System.ComponentModel.Tests`) faster.

### 2.7 Devirtualization and casts from the result

The final cells are the program's facts for lowering, as `RoundFacts` is today: exact receivers, value `TypeSet`s
(cast and type-test folding, guarded devirtualization over ≤ 4 types, `GuardedDevirt.cs`), constant arguments
through dispatch (a slot with one implementation at a call site is a direct call, so its argument facts flow; that is
what closes the culture path in 1.2), unwritten statics, constant returns. NativeAOT's `DevirtualizationManager` from
scanner results is the model: devirtualize only on whole-program facts that the marking proved.

### 2.8 Reflection, DAM and generics

`Reach/TypeFlow.cs` already follows ILLink's trim analysis (HandleCallAction, intrinsics, DAM on parameters,
receivers, fields, returns, generic parameters); today its solve runs once per round after reach. It becomes the
dependency source of `ReflectedNode` and Type-value cells inside the same fixed point: a Type value reaching a sink is a
dynamic dependency, as in ILLink's MarkStep loop. The rule that a call it cannot follow keeps the members of the
constructed types stays (il2wasm's documented difference from ILLink, which warns and keeps nothing).
Generic instantiation: generic virtual methods are `GvmUseNode`s; canonical (shared) code's dictionary lookups are
dependencies of the exact instantiation's node (NativeAOT's `GenericLookupResult` dependencies). Shift 4 (universal
canonical form) owns the generic lowering; this shift owns only the node kinds and their dependency source, through
`IInstantiationSource` (3.5).

### 2.9 What stays as it is

The importer, SCCP's intraprocedural core, the memory model and its rules (docs/MEMORY-IR.md section 11), lowering,
the back end. The fact-guarded rules that keep .NET's behaviour exactly (SR folding, format lowering and typed holes,
the console and UTF-8 idioms, substitutions and feature switches) stay; they move inside the fixed point (piece
`idioms`). `IL2WASM_SIZE_CUT` stays as a measurement aid.

## 3. Interfaces

Namespace `Il2Wasm.IL.Reach.Dataflow`, new folder `src/Il2Wasm/IL/Reach/Dataflow/`. The prototype on `work/shift-6`
holds these as compiling stubs before any piece starts.

### 3.1 Nodes, cells and sources (as built: `Reach/Dataflow/Nodes.cs`, `Cells.cs`)

Nodes are records (equal keys are the same node), named `DepNode` because `Il2Wasm.IL.Ir.Node` is the IR's node:

```csharp
public abstract record DepNode;
public sealed record MethodNode(MethodDesc Method) : DepNode;
public sealed record ConstructedNode(TypeDesc Type) : DepNode;
public sealed record SlotUseNode(MethodDesc Slot) : DepNode;
public sealed record GvmUseNode(MethodDesc Slot, Instantiation Inst) : DepNode;
public sealed record InitNode(TypeDesc Type) : DepNode;
public sealed record ReflectedNode(TypeDesc Type, int Members, string? Name = null) : DepNode;
public enum GenKind : byte { Dispatch, Destroy, Retain, Release, Copy, DelegateInvoke, ReverseThunk, ReflectionRecord,
    Attribute, Marshal, Statics, Export, UnsafeAccessor, FrameMethod, Dictionary, UnivDescriptor, UnivAdapter }
public sealed record GeneratedNode(GenKind Kind, object Key) : DepNode;
public sealed record RuntimeHelperNode(MethodDesc Helper) : DepNode;
public sealed record RootNode(string Name) : DepNode;
public sealed record KeyNode(string Key) : DepNode;          // plugin parts, the engine's checks

public readonly record struct Cell(char Kind, object Key, int Index = 0);
    // 'a' arg (method, index), 'r' return, 'f' field value, 'w' static written, 't' value types of a place,
    // 'i' slot implementations, 'c' constructed under a base, 'y' Type values (FlowLoc), 'm' a node is marked, 'x' other
public readonly struct TypeSet { Top; Bottom; Of(t); Meet(o); IsExact(out t); Types; }   // ≤ 4 exact types

public interface IFactView
{
    Val Value(Cell c);                                 // value cells (Val.Meet)
    TypeSet Types(Cell c);                             // type-set cells
    IReadOnlyCollection<object> Set(Cell c);           // grow-only set cells, in insertion order
    bool IsMarked(DepNode n);
    Val Arg(MethodDesc m, int i); Val Return(MethodDesc m); Val Field(FieldDesc f); bool Written(FieldDesc f);
    bool Reached(MethodDesc m);                        // defaults over the four above
}
public interface IDepSink
{
    void Static(DepNode target, string reason);
    void Conditional(DepNode condition, DepNode target, string reason);
    void Contribute(Cell c, Val v);
    void ContributeTypes(Cell c, TypeSet t);
    void Add(Cell c, object member);
}
public interface IDependencySource
{
    bool Handles(DepNode n);
    void Dependencies(DepNode n, IFactView facts, IDepSink sink);   // called at first mark and again when a fact it read descends
}
```

**Coarse reads** (asked by shift 1, accepted for `core`): readers ask the question they use, and the engine records
that question's answer, not the whole set; a reader is processed again only when *its answer* changes (an early
cutoff: fewer redone imports, fewer cache misses).

```csharp
    MethodDesc? SingleImplementation(MethodDesc slot);   // answer "one X" / "none" / "many"
    bool Implements(MethodDesc slot, MethodDesc impl);   // "yes" / "no"
    TypeDesc? SingleConstructed(TypeDesc baseType);      // "one X" / "none" / "many"
    bool IsConstructed(TypeDesc t);                      // "yes" / "no"
```

The engine keeps, per (reader, cell), the derived answers it gave; when the cell changes it recomputes each and
requeues the reader only if one differs. The full-set accessors stay for readers that use the set.

**Several sources per node (ruled 2026-12-05 when needs and reflect started).** The engine calls *every* source whose
`Handles(n)` is true, in the order the sources were given (MethodSource first), with one context: their dependencies,
reads and contributions are one processing for the check. A source that needs a method's import (the IR and summary
the fixed point made) does not import again; it registers an **import facet** on MethodSource:

```csharp
public interface IImportFacet            // Reach/Dataflow/Cells.cs (core); called on the import's thread, before the body is dropped
{
    void Imported(MethodDesc m, ImportedMethod u, MethodSummary s, IFactView facts, IDepSink sink);
}
// MethodSource.Facets: IReadOnlyList<IImportFacet>, in a fixed order: needs (lowering's dependencies from the IR shape),
// reflect (the method's Type flow), shift 4's instantiation dependencies.
```

Node kinds of a piece's own live in its own files (DepNode is open: reflect's `FlowNode`, `GenericDamNode`). Cell kind
`'u'`: a method reached other than by a call an import saw (MethodSource contributes Bottom); readers such as reflect
read it instead of hooking MethodSource. An instantiated generic virtual slot is a `GvmUseNode(definition, inst)`,
not a `SlotUseNode` (core changes MethodSource; reflect's Generics.cs resolves it and adds each implementation to
`Cell('i', slot)`). `IInstantiationSource` is declared in reflect's `Generics.cs` (as 3.5 writes it); shift 4 implements
it and deletes its own declaration; the instance comes through `partial void MakeInstantiationSource(ref
IInstantiationSource? source)` in IlCompiler.cs (needs adds it), null meaning no generic dictionaries declared.

"Dynamic" dependencies (2.1) need no API of their own: a source reads a set cell (a slot's implementations, the types
constructed under a base, the Type values at a place), and the engine processes it again when the set grows.

**The rule every source keeps (monotone in what it reads): Top means "no contribution yet" and is read as the
optimistic end** — an argument that is Top satisfies every guard (nothing negative, nothing null, the one type); a
source never adds code because a value is Top. A source that does (for example "error unless the return is 7", read
while the return is still Top) marks code the fixed point does not need, and the check reports it when the fact later
settles. Prototype test 751 was first written that way and failed; it is the mistake to expect.

### 3.2 Facts

`RoundFacts` becomes the final, read-only `IFactView` (`Result.Facts`); `ProgramFacts` keeps the meet logic and
becomes the cell store. The importer and SCCP already read facts only through `RoundFacts` accessors (`ISccpOracle`);
they are switched to `IFactView` with no change of meaning.

### 3.3 The engine

```csharp
public sealed class EngineOptions { public bool Check; public int RangeWidening = 3; public bool Trace; }
public sealed class Engine                                // as built in the prototype (Reach/Dataflow/Engine.cs)
{
    public Engine(IReadOnlyList<IDependencySource> sources, EngineOptions? options = null);
    public void Root(DepNode n, string reason);
    public Result Run();                                  // to the fixed point; callable again after more Root()s (resume)
}
public sealed class Result : IFactView                    // the final facts, read-only
{
    public IEnumerable<DepNode> Nodes { get; }            // in id order
    public IEnumerable<T> NodesOf<T>() where T : DepNode;
    public void WriteGraph(TextWriter w);                 // every node, every edge with its reason: IL2WASM_DATAFLOW_GRAPH=file
    // added by `core`: public MethodSummary Summary(MethodDesc m);  the import the fixed point last made (lowering lowers it)
}
```

Lowering's check: `IlCompiler.Require(DepNode n)` replaces `Needs.Method` / `Needs.Type`: marked → nothing; unmarked →
the 2.4 rule.

### 3.4 Measurement: what keeps each byte

`IL2WASM_DATAFLOW_GRAPH=file` writes every node with its own size (from `IL2WASM_SIZES_FILE`) and every edge with its
reason. `tools/size-keep.mjs file sizes` computes the **dominator tree** of the graph from the roots (Lengauer–Tarjan)
and prints, per node, the bytes that removing it alone would remove (exact, unlike il-reach's first-reach upper
bound), plus `--path node`: every root-to-node path, shortest first. This replaces the manual call-edge diffs
SIZE-HELLO.md 9 describes.

### 3.5 Generics (the seam with shift 4; lead DECISION 2026-12-05)

```csharp
public interface IInstantiationSource           // ONE implementation: shift 4 piece A, Reach/Dataflow/Instantiation.cs
{
    void Dependencies(MethodDesc exactOrCanonical, IFactView facts, IDepSink sink);   // dictionary slots, lookups
    void OpenDefinition(TypeDesc? def, IFactView facts, IDepSink sink);               // an unfollowed MakeGenericType (null: unknown)
    void OpenMethodDefinition(MethodDesc? def, IFactView facts, IDepSink sink);       // an unfollowed MakeGenericMethod
}
public interface IDispatchCases                 // shift 4, Lower/DispatchCases.cs; called by shift 6's dispatch writer
{
    IReadOnlyList<(int[] TypeIds, WasmFunction Fn)> Cases(MethodDesc slot, IReadOnlyList<(TypeDesc Type, MethodDesc Impl)> candidates);
}                                               // default (shift 6, until shift 4's lands): one case per candidate
```

Shift 6 writes no default of `IInstantiationSource`: shift 4 pushes early a version that declares what
`Lower/CanonicalLookups.cs` and `CanonicalSpecs.cs` ask today. Shift 6's `reflect` piece owns `Reach/Dataflow/Generics.cs`
(GvmUseNode's source and the calls into `IInstantiationSource`, including OpenDefinition/OpenMethodDefinition when it
marks an unfollowed MakeGenericType/MakeGenericMethod). `needs` calls `IDispatchCases` from the dispatch writer in
`IlCompiler.cs`.

### 3.7 The seam with shift 1 (caching and parallelism)

Shift 1 owns `Reach/ImportCache.cs` and `src/Il2Wasm/IL/Cache/`. Shift 6 provides (text agreed in the `lead` thread):

```csharp
public readonly record struct FactRead(Cell Cell, string Answer);   // Answer: RoundFacts.Answer's canonical text today;
                                                                    // sets and type sets: sorted stable names
// ImportCache (shift 1's file; the engine calls only these):
//   (ImportFacts? Facts, MethodSummary Summary, IReadOnlyList<FactRead> Reads)? Hit(MethodDesc m, IFactView facts);
//   void Put(MethodDesc m, IReadOnlyList<FactRead> reads, ImportFacts? facts, MethodSummary summary);
public interface IImportExecutor { void Run(IReadOnlyList<MethodNode> batch, Action<MethodNode> importOne); }  // default serial
```

- `core`: the engine records each MethodNode import's reads **in order** as `FactRead`s (including the reads PureCalls
  and preinit make during the import, which go through the same `IFactView`); on a cache hit it takes the returned
  reads as the import's reads. `Result.Summary(m)` returns the summary the last import made (or the cached one).
  `EngineOptions.ImportConfig` (string): every switch an import depends on that is not a fact (feature switches,
  substitutions, `Constants.Threads`, Checked, and each plugin's path and content hash with the registration state that
  changes an import, since plugins rewrite imports through ProgramFacts.Rewrite), for the persisted key.
- Batches: the engine may hand all queued MethodNodes to `IImportExecutor` at once; the batch is the whole queue at
  that point (never sized by the thread count) and the results are applied in node-id order, so the module bytes do
  not depend on the executor.
- `needs`: lowering reads facts only through `Result` (an `IFactView`), and `IlCompiler` gets one `ISymbols` field
  (interface in shift 1's `Cache/Symbols.cs`; default: today's FunctionFor/DispatchFor/TypeId/Constructed/StringLiteral/
  static-address methods) through which lowering's requests are routed.
- **ISymbols is where lowering's requests are checked** (agreed with shift 1, 2026-12-05; shape in shift 1's
  `src/Il2Wasm/IL/Cache/Symbols.cs`, work/shift-1-parallel 0bbb7e5): `IlCompiler.SymbolsFor(MethodDesc at)` gives the
  object one method's lowering makes every symbol through (Function, Variant, Dispatch, GuardFallback, Generated by
  SymbolKind family, OwnFunction, TypeId, Constructed, Literal, StaticAddress, Data, Global, TableSlot, LinkSite and
  EhSite as addresses, Position, InlineScope, Note, Warn); the helpers that emit (CctorCheck, EmitStaticAddr,
  ReleaseField, TryIntrinsic, …) take it as a parameter; LoweringPos travels with it; `_compiling` is read by no maker.
  `needs` adds one rule: each request maps to a `DepNode` (Function/Variant → MethodNode; Dispatch, GuardFallback →
  GeneratedNode(Dispatch, slot); CoreRuntime and named rt.* parts → RuntimeHelperNode or GeneratedNode; IsInst/Cast/
  Unbox/LinkedStruct/MdArrayCtor/DelegateInvoke/… → GeneratedNode of their kind; Constructed → ConstructedNode), and the
  default implementation calls `Require(node)` (2.4) before doing what the maker does today. So the dependency
  inventory of 2.4 *is* the SymbolKind list, and shift 1's waves replay requests through the same check. Also `needs`':
  `Groups` made before lowering starts, `_linksLeaves` concurrent, `Facts.MarkIndirect` only through SymbolsFor.
- **Batch order is the engine's only order** (shift 1's audit, accepted 2026-12-05): the queue is taken whole as a
  batch; each node runs its source with a buffering context (reads answered from the cells as they stand at the
  batch's start and logged; sink calls recorded, not applied); then, serially, every batch node's reads are registered
  (ascending id) and every node's sink calls replayed (ascending id). Node ids are interned only in the replay. The
  serial executor gives the same graph as the parallel one. Nothing implementing `IFactView` may write on read
  (today's RoundFacts memos `_implsText`, `_thisTypes`, `_liveImplArrays`, `_verified` and its one `Log` field go:
  `core`).
- Done on `work/shift-6` before the pieces started (design lead, 2026-12-05): the three changes below. The pieces
  inherit them.
- Thread safety of import, from shift 1 piece 5's audit (work/shift-1-parallel c9a6003): `values` applies the PureCalls
  patch (`docs/design/shift-1-parallel/purecalls-threads.patch` there: memo and bodies concurrent, first writer wins;
  evaluation state per thread; counters interlocked); `needs` makes `IReachHost.LoweredInline`'s `_inline` map in
  `Lower/Phases.cs` concurrent; `idioms` makes `Reach/Substitutions.cs`' loading atomic (the table filled before it is
  published). Sccp.cs and ImportFacts need nothing.

### 3.6 Switches

| Switch | Meaning |
|---|---|
| `IL2WASM_DATAFLOW=1` | the new engine (during the shift); becomes the default at step 4 of 4.1, then the switch is removed |
| `IL2WASM_DATAFLOW_CHECK=1` | lowering's requests checked against the result (hard error); monotonicity checks; on in the test runner |
| `IL2WASM_DATAFLOW_GRAPH=file` | the dependency graph for `tools/size-keep.mjs` |
| `IL2WASM_DATAFLOW_TRACE=1` | marks, redone imports, resumes, timings |

## 4. Migration plan

1. **Prototype (design lead, now):** the folder and stubs of section 3, the engine core over the existing summaries
   (MethodNode, ConstructedNode, SlotUseNode, InitNode with the worklist's reader tracking), wired behind
   `IL2WASM_DATAFLOW=1` in `IlCompiler.Compile` with lowering still fed by today's final round. Pieces branch from it.
2. **Pieces (section 6)**, each behind `IL2WASM_DATAFLOW=1`, each adding its node kinds or cells, merged one by one.
   The default build is untouched until step 4, so main stays green throughout.
3. **Parity:** under `IL2WASM_DATAFLOW=1 IL2WASM_DATAFLOW_CHECK=1` every suite passes shipped and checked (default,
   cycles, threads, plugins), zero lowering-check violations, determinism holds, and every measured program is no
   larger and compiles no more than 3% slower than the default build.
4. **Switch:** the engine becomes the default. Removed in the same change: the round loop in `IlCompiler.Compile`
   (`IL2WASM_IL_ROUNDS`, `IL2WASM_IL_SOLVE_ROUNDS`, `ExtraRounds`, `Solver.NeedsAnotherRound`), `Lower/Worklist.cs`
   (`IL2WASM_IL_WORKLIST*`), `Lower/Need.cs`, `RoundFacts`' fingerprint and `Optimistic` mode, `ProgramFacts.NoIdioms`.
   Ranges and native facts are on by default inside the engine (their cost was rounds, not the analysis; measured
   before the switch). docs/IL-FRONTEND.md section 2 is rewritten.
5. **Docs:** SIZE-HELLO.md and IL-FRONTEND.md updated with the new measurements; IDIOMS.md notes each rule's
   monotonicity.

What replaces what:

| Today | After |
|---|---|
| `IlCompiler.Compile` round loop, `Phases.cs` ReachPhase per round | `Engine.Run()` once (plus resumes after the memory solve) |
| `Lower/Worklist.cs` (experiment) | `Reach/Dataflow/Engine.cs` |
| `Lower/Need.cs`, late imports as seeds with unknown callers | declared dependencies (2.4) + `IlCompiler.Require` check |
| `RoundFacts` per round | `Result.Facts` (final, read-only) |
| `ImportCache` across rounds | the same cache, across redone imports (and, with shift 1, across builds) |
| TypeFlow's per-round solve | `ReflectedNode` and Type-value cells in the engine |
| `Solver.NeedsAnotherRound` | resume after solve (2.5) |

## 5. Expected result

Upper bounds measured (1.2): the console error path 13.2 KB (the fused chain; 66,740 B measured with 10 rounds),
`InvalidCast` 6.8 KB (type sets), culture 6.4 KB (constant through dispatch). **Hello milestone for the shift: ≤ 60 KB** (the project's goal stays below NetWasm's 28,383 B; `tools/size-keep.mjs` must show what remains and why, to plan the next step)
with the stock Console, compile ≤ 6 s (from 10.3 s). On main without size-hello's typed holes the formatting web must
fall out by the engine alone: measured with `IL2WASM_NO_TYPED_HOLES=1`, which must give the same module size within
1 KB. Bench module: no larger than today; measured by bench.mjs's size column.

## 6. Pieces

Five pieces. No two own the same file. Each works on `work/shift-6-<piece>`, branched from `work/shift-6` after the
prototype lands, posts in `shift-6-<piece>`, and verifies as docs/AGENTS.md section 3 says, **in both modes**: the
default build (must be unchanged) and `IL2WASM_DATAFLOW=1 IL2WASM_DATAFLOW_CHECK=1`. Every piece reports hello's size
and compile time, and the bench module's size, in both modes.

### 6.1 `core`: the engine (depends on: the prototype)

- Owns: `src/Il2Wasm/IL/Reach/Dataflow/Engine.cs`, `Nodes.cs`, `Cells.cs`, `Result.cs`, `GraphWriter.cs`, `MethodSource.cs`;
  `src/Il2Wasm/IL/Reach/RoundFacts.cs`, `Reach/ProgramFacts.cs`, `Lower/Worklist.cs` (to delete at step 4);
  `tools/size-keep.mjs`. (Not `Reach/ImportCache.cs`: shift 1's; call its Hit/Put only, 3.7.)
- Builds: the marking loop (static, conditional, dynamic), interning and deterministic ids, the cell store with reader
  tracking and redo, widening, the monotonicity check, the resume API, the graph writer and `size-keep.mjs`.
- Tests: 750–759: engine unit programs (a self-sustaining web is not marked: the formatting web's shape in user code
  — a method that is only entered through a fact its own callee produces; a 12-link fact chain resolved in one run; a
  conditional dependency fired by a type constructed late; widening terminates). `tools/determinism.sh` in both modes.

### 6.2 `needs`: lowering's dependencies declared (depends on: core's interfaces; also the shift 1 and shift 4 hooks in IlCompiler.cs, 3.5, 3.7)

- Owns: `src/Il2Wasm/IL/Lower/IlCompiler.cs`, `Lower/Phases.cs`, `Lower/Need.cs` (deleted at step 4), new
  `Lower/Dependencies.cs` (the `IDependencySource` for MethodNode's lowering needs, ConstructedNode, GeneratedNode,
  RuntimeHelperNode, InitNode).
- Builds: the 2.4 inventory as dependencies, `IlCompiler.Require` and the check, the memory-plan resume (2.5), the step-4
  removal of the round loop.
- Tests: 760–769, plus the whole suite under `IL2WASM_DATAFLOW_CHECK=1` with zero violations (the main test of this
  piece). Report the violation count per suite as it falls.

### 6.3 `values`: fused interprocedural facts (depends on: core)

- Owns: `src/Il2Wasm/IL/Reach/Sccp.cs`, `Reach/NonNullReturns.cs`, `Reach/PureCalls.cs`, `src/Il2Wasm/IL/Ir/ImportFacts.cs`,
  `Ir/GuardedDevirt.cs`, `Ir/BoxFolds.cs`, `Ir/BoundsFacts.cs`, new `Reach/Dataflow/TypeSets.cs`.
- Builds: SCCP reading `IFactView`; returns, ranges and native facts as cells (on in the engine); value `TypeSet`s for
  casts, type tests and devirtualization; constant arguments through single-implementation dispatch.
- Tests: 770–779: the console error path shape (a P/Invoke's return proved ≥ 0 through a 9-link chain), a cast proved by a
  type set, a constant through a virtual call, plus negative tests that keep the error path when a second
  implementation or a negative return exists (behaviour identical to .NET in each).

### 6.4 `idioms`: fact-guarded rules inside the fixed point (depends on: core)

- Owns: `src/Il2Wasm/IL/Ir/Importer.cs`, `Lower/ConsoleIdiom.cs`, `Reach/ResourceStrings.cs`, `Reach/Substitutions.cs`,
  `docs/IDIOMS.md`.
- Builds: every fact-guarded rule (format lowering and typed holes, the console encoder and UTF-8 decoder idioms, SR
  folding, substitutions) reads facts through `IFactView` and declares its helpers as dependencies, so it runs in the
  live fixed point (no `NoIdioms`); each rule's monotonicity argued in IDIOMS.md and checked by `IL2WASM_DATAFLOW_CHECK`.
- Tests: 780–789 (f790–f793 stay as size-hello numbered them): each rule on and off in the engine, the formatting web
  shape falling out with typed holes off.

### 6.5 `reflect`: DAM, Type flow and generic instantiation as nodes (depends on: core)

- Owns: `src/Il2Wasm/IL/Reach/TypeFlow.cs`, new `Reach/Dataflow/Reflection.cs`, new `Reach/Dataflow/Generics.cs`
  (`GvmUseNode`'s source and the calls into shift 4's `IInstantiationSource`, 3.5; no default of its own).
- Builds: `ReflectedNode` and Type-value cells (ILLink MarkStep's dynamic dependencies), GVM resolution, generic
  dictionary dependencies through the shift-4 seam.
- Tests: 794–799: DAM on a parameter, a field and a generic parameter; `GetMethod("name")` with a constant and a flowing
  name; a GVM called on a type constructed late; MakeGenericType. Behaviour compared with .NET as every test is.

### Order

The prototype first (design lead). Then all five in parallel; `needs` and `values` give most of the size, `core`
blocks the others only through its interfaces, which the prototype fixes. Parity (4.3) and the switch (4.4) are done by
`needs` with the design lead, after the other four are merged.

## 7. Risks

- **Canonical forms in type sets** (lead DECISION 2026-12-06 00:20): `Solver.ConeOf(__Canon)` is empty today (shift 2
  fixes it). Every type-set filter in shift 6 treats a canonical form (`__Canon`, any canonical subtype, universal canon)
  as `object`: no narrowing, and never an empty set from a canonical target.
- **Soundness of optimism.** An optimistic fact is only true at the fixed point. Lowering must use only the final
  facts and only the import the fixed point last made (`Result.Summary`); the inliner's callees must be the import's
  calls. A lowering request outside the graph is served pessimistically and counted (2.4); the tests require zero.
- **Non-monotone rules.** A rule that adds code under stronger facts breaks termination or uniqueness. The check
  catches it at test time; IDIOMS.md must argue each.
- **Compile time on large programs.** Redone imports could exceed today's rounds on programs whose facts churn. The
  bound is the lattice height; widening caps ranges; the import cache keeps each import cheap. Measured on the large
  library program and the self-build before the switch; a regression over 3% blocks the switch.
- **Memory.** The engine keeps summaries, not IR (as the worklist does); peak must not exceed main's (`/usr/bin/time`
  max RSS, and the self-build's 8 GB cap).
- **Determinism** under parallel imports: merge in id order; tested by determinism.sh in both modes.
- **Shift 1 (per-assembly caching).** The cacheable unit is a method's import keyed by its IL and the answers of its
  fact reads (ImportCache's key today), and the per-assembly part must not assume facts: a cached import is a function
  of the reads. The engine is the whole-program part shift 1 runs per build. To be agreed in the `lead` thread before
  `core` freezes `Result.Summary` and the cell API.
- **Shift 4 (generics).** Owns canonical lowering and `IInstantiationSource`'s implementation; this shift owns the node kinds, the calls and the dispatch writer's `IDispatchCases` call (3.5).
- **Shift 2 (ownership inference) and the memory solver** read the marked set and the final facts; they do not change
  (2.5). If shift 2 makes the solver's helper choices depend on new facts, they are dependencies of the same nodes.
- **Base branch.** size-hello is merged into `work/shift-6` (lead, 2026-12-05); `idioms` ports its rules into the engine.

## 8. How to measure

```bash
F=artifacts/framework   # node tools/build-corelib.mjs
T="dotnet tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll framework $F tools/hello42.cs"
IL2WASM_NAMES=1 IL2WASM_IL_REACH=def.reach IL2WASM_SIZES_FILE=def.sizes $T def.wasm   # the rounds (default)
node tools/il-reach.mjs def.reach def.sizes --tree 1500                                # first-reach tree, upper bounds
IL2WASM_DATAFLOW=1 IL2WASM_DATAFLOW_GRAPH=g.txt IL2WASM_IL_ROUNDS=1 $T q.wasm          # the engine (prints "dataflow: ...")
grep -P '^N\t' g.txt | sed -n 's/^N\t[0-9]*\tmethod //p' | sort > probe.methods
awk -F'\t' '$1=="M"{print $2}' def.reach | sort > round.methods
comm -13 probe.methods round.methods                                                    # in the module, not marked
IL2WASM_IL_ROUNDS_TRACE=1 $T x.wasm                                                     # each round's reach and time
```
