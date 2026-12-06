# Shift 4: generics, full shared code

Design lead: `design-lead-4`. Branch `work/shift-4`, thread `shift-4`. Status: **APPROVED** by the lead 2026-12-05 (coord/shift-4/20261205-212230-lead.md), pieces A–D, both section 8
decisions as recommended. Tests 650–699 (all prefixes). This file is the single source of truth for the shift; implementers ask in
`shift-4-<piece>` and the answers land here.

## 1. The problem, measured

Measured on main defd846 in a Linux container (.NET SDK 11.0.100, Node 24.23), compiler built Release, framework
from `node tools/build-corelib.mjs`. Probes are in section 9 (they become tests f650–f653).

### 1.1 Programs that do not run (breaks "every project compiles")

| Probe | .NET | il2wasm today |
|---|---|---|
| `typeof(Cell<>).MakeGenericType(Type.GetType("Point"))`, `Point` a struct with a string field, then `Activator.CreateInstance`, `Add` by reflection | `Point:(0,0,):1` | `PlatformNotSupportedException: il2wasm: Cell`1[T] over the value type Point is not a type the program makes (no code exists for it)` |
| the same over `System.Int32` | `Int32:0:1` | the same exception |
| `Array.CreateInstance(Type.GetType("Pt"), 3)` (program never writes `Pt[]`) | `Pt[] 4` | `NotSupportedException: il2wasm: Array.CreateInstance of an array type the program never makes is not supported yet` |
| `Array.CreateInstance(typeof(Apple), 2, 3)` (no `Apple[,]` in the program) | `Apple[,] 6` | the same `NotSupportedException` |
| shared code over a made instance: `new T[n, n]`, a `T` whose exact instance the closure did not make | `T[,]` | `PlatformNotSupportedException` (docs/IL-FRONTEND.md section 4, "arrays above rank one") |

Every throw site: `Boundary/DynTypes.cs` lines 323, 559, 633 ("a type over a value-type argument"), 776 (array of a
type the program does not make), `RuntimeType.Mono.cs` 2066 (array rank), and the `NotSupportedException` of
`Array.CreateInstance`. (A side finding, not this shift's: `Type.GetType("System.Guid")` returns null when the program
names no Guid; that is reflection metadata, shift 6.)

### 1.2 Exact instances keep their own code

`tools/fnsizes`-style listing (IL2WASM_NAMES=1) of each module's code section, functions grouped by name with every
reference-type argument replaced by one placeholder; "removable" is the bytes of every group above its largest
member. Script: `docs/design/shift-4-probes/generic-dups.mjs <fnlist> <regex of the argument names>` over `name\tsize` rows (piece D turns it into `tools/generic-dups.mjs`).

| Module | code bytes | functions | code of instances over reference arguments | removable by sharing |
|---|---|---|---|---|
| p3 (7 reference instantiations of List, Dictionary, HashSet, Queue, Sort, LINQ Where/Select) | 395,135 | 1,607 | 90,965 | **33,883 (8.6%)**, 159 functions |
| tools/bench (`Bench.RunAll`) | 457,338 | 2,130 | 88,925 | 380 (0.1%) |

What the duplicates are (p3, the top of the list): `ArraySortHelper<R>.IntroSort` 7 × 829 B, `Enumerable.Select<R,int>`
7 × 616, `Array.Reverse<R>` 7 × 451, `SizeOptIListWhereIterator<R>.MoveNext` 7 × 433, `HashSet<R>.UnionWith` 7 × 310, …
They are the same size because they are the same code except for **which instance of a sibling they call or which
type id they name**. `Wasm/ShareConstants.cs` already merges bodies that differ only in i32 constants and callee
class (partition refinement), so these survive it for a reason the pass has (the frame names of a trace, `#fam`
indirect families, exports, positions): piece D finds which (IL2WASM_SHARE_WHY=1) and removes it at the root, by
sharing before lowering, not by loosening the pass.

**Root cause found (design lead, after approval):** `WasmFunction.Family` and `RefFamily` (Wasm/Ir.cs 156–158) are read
by ShareConstants (`#fam` indirect families, `Why`) but **set nowhere on main**: their only setter was in the
operation-tree front end deleted in 35226009 ("Remove the operation-tree front end"). The IL front end never tags a
function with its generic family, so the family sharing and the IL2WASM_SHARE_WHY report are dead code today. Piece D
starts by setting them from the lowered method (its canonical form as the family key, `RefFamily` for instances over
reference arguments), then measures what remains.

The benchmark has almost none because it instantiates each generic over one or two types. Real programs (DI
containers, ASP.NET-style services, the self-hosted compiler) look like p3, not like the bench. Piece D measures the
self-build and a package probe too.

### 1.3 Speed

Nothing in this shift may slow `tools/bench-ab.mjs` or `tools/frames-ab.mjs`. Universal shared code (section 2.2) runs
only for instances that exist at run time only; exact code is never replaced by it. Sharing of exact instances
(section 2.4) only merges code that is identical after lowering, so it is speed-neutral by construction; the second
phase (one compile per canonical form) is gated on bench-ab.

## 2. The design

Four parts, each ported from NativeAOT where NativeAOT solved it. Note on sources: today's dotnet/runtime ILCompiler
keeps only the **type-system half** of universal canonical code (`CanonicalFormKind.Universal`, `__UniversalCanon`,
`UniversalCanonLayoutAlgorithm`, which il2wasm already carries under `IL/TypeSystem`). The **code-generation half**
(the generic dictionary slots `TypeSize`, `FieldOffset`, `AllocateArray`, `CastClass`, `IsInst`,
`CallingConventionConverter`, `VTableOffset` and the type loader's run-time layout) was removed from dotnet/runtime
and lives in the MIT archive dotnet/corert (`ILCompiler.Compiler/.../NativeLayoutVertexNode.cs`,
`System.Private.TypeLoader`). We port the slot vocabulary and the run-time layout rules from CoreRT; RyuJIT never
generated universal code (ProjectN's UTC did), so the lowering is ours, written against il2wasm's IR.

### 2.1 Generic dictionaries (replaces the interpreted lookups)

Today a type-dependent node of shared code (`typeof(T)`, a cast, `newobj`, `newarr`, a static, a generic call)
evaluates a spec-language expression over the exact instance at method entry (`DynTypes.Lookup`, `LookupOn`,
`LookupGM`, `PrepareRdLookups`). That interprets the spec blob on every call of every shared method.

New: NativeAOT's generic dictionary. Each canonical owner (a template type, a canonical generic method, a shared
struct) has a **dictionary layout**: an ordered list of slots, fixed at compile time. Each exact instance (program
type, made type, or method instantiation record) has a **dictionary**: an i32 array, one entry per slot.

- Program instances that may run shared code: dictionaries precomputed in a data segment; `rt.dict_of(tid)` is
  `tid < staticCount ? i32.load(dictTable + 4*tid) : DynDict.Of(tid)`.
- Made instances: `DynDict.Of(tid)` builds the dictionary once (evaluating each slot's spec expression, the code
  `Lookup` has today), interns it in the instance's record, immortal like the record.
- Shared code reads `dict` once at entry (from `rt.exact_tid(this)` for instance methods; from `__canon_ctx` for
  static methods, generic methods and shared structs, as now) and each slot is `i32.load offset=4*slot (dict)`.

The universal parts (2.2, 2.3) add slot kinds; the dictionary is how every piece talks to the run time.

### 2.2 Universal canonical code (`__UniversalCanon`)

A definition reached by an unfollowed `MakeGenericType`/`MakeGenericMethod` (the `Facts.Flow.OpenDefs` /
`OpenMethodDefs` rule of IL-FRONTEND section 4, unchanged) whose parameter is not constrained to `class` gets, besides
its `__Canon` template, a **universal template** `Cell<__UniversalCanon>`. An instance over a value-type argument the
program does not compile (`Cell<Point>`, `Cell<int>`, `Dictionary<__Canon,Point>`, `KeyValuePair<Point,int>`) is a
made instance whose code is the universal template's. Instances the program compiles keep their exact code; `Intern`
already prefers them.

**Values of universal type.** A value whose type contains a universal parameter by value (`T`,
`KeyValuePair<T,int>`, `Nullable<T>`) has a size known only at run time. In the IR it is `VK.Struct` whose type holds `__UniversalCanon`
(`Kinds.IsUniversal`): it lives at an address, exactly as structs do today, in a frame slot whose size comes from the dictionary
(`TypeSize` slot). The frame of a universal method is laid out at entry: fixed slots first, then the universal slots,
the stack pointer bumped by the sum read from the dictionary.

A reference-type argument is a universal value too (size 4, one reference at offset 0), so a universal template also
serves reference arguments if a definition has no `__Canon` template.

**Operations** (lowering, `Lower/UniversalLowering.cs`), each a call into the runtime or an inline loop over the
descriptor, with the value's **descriptor** (2.2.1) from a dictionary slot:

| IR | universal lowering |
|---|---|
| copy into a fresh slot (ldloc, ldarg, ldfld, ldelem of a universal value) | `rt.univ_copy(dst, src, desc)`: memcpy, retain each reference |
| move (last use, the planner's move) | `rt.univ_move(dst, src, desc)`: memcpy, no counts |
| store over an old value (stloc, stfld, stelem, stsfld) | `rt.univ_assign(dst, src, desc)`: release the old references, copy |
| release at a value's end | `rt.univ_release(addr, desc)` |
| `initobj`, `default(T)` | memset 0 of `size` |
| field of a universal-layout object or struct | address `obj + FieldOffset slot` |
| `box` | `rt.univ_box(src, desc)`: the reference itself for a reference type, a new box of `desc.BoxedId` otherwise, `Nullable` boxing rules (null when no value) |
| `unbox.any`, `isinst`/`castclass` to T | `rt.univ_unbox(obj, dst, desc)`: .NET's exceptions and messages (`InvalidCastException`, `NullReferenceException`, Nullable unboxing) |
| `constrained. T callvirt` (Equals, GetHashCode, ToString, `IEquatable<T>.Equals`, `IComparable<T>.CompareTo`, any interface method) | `ConstrainedMethod` slot: the function index of an adapter (2.2.3) taking the receiver by address |
| `sizeof(T)` | `TypeSize` slot |
| `newarr T`, `ldelema T` | `ArrayOf` slot; element address `arr + 16 + i * size` |
| calls to other universal code | the callee's context from a `MethodContext` slot, as generic calls do today |

**Ownership and reference counts through universal code.** The plan of a universal body treats a universal value as
an unknown counted struct: its references are what `__Canon`-typed fields are in today's templates (unknown reference
types: the conservative group and thread paths, plain counts never assumed). Every count operation the planner places
on a universal value becomes the descriptor walk above, so the counts are exactly those of the exact code's struct
helpers (`rt.retain_struct T`, `rt.release_struct T`) for the same value. Nothing is deferred and nothing is walked at
run time beyond the value itself; the memory-model rules (MEMORY-IR section 11) are untouched, because universal code
uses only operations the model already has, with addresses and sizes from the dictionary.

#### 2.2.1 Descriptors (`Boundary/DynLayout.cs`)

```csharp
// one per type id that can be a universal argument or element; immortal; address in a dictionary slot (kind Desc)
struct UnivDesc
{
    int Size;        // bytes of a value (4 for a reference type)
    int Align;       // 1, 2, 4 or 8
    int Flags;       // 1 reference type, 2 has references, 4 Nullable<>, 8 enum, 16 byref-like (never made: TypeLoadException as .NET)
    int TypeId;      // the exact type's id
    int BoxedId;     // the id of its box (TypeId for a reference type)
    int RefCount;    // references in a value
    int RefOffsets0; // RefCount offsets follow (nested structs flattened, inline arrays expanded)
}
```

- Compile time: a descriptor for every value type that has a Type object the flow sees (`Facts.TypeObjects`) and
  every primitive, emitted only when a universal template exists (no template: byte-identical module).
- Run time: a made value type (`KeyValuePair<Point,int>`) gets its layout and descriptor from `DynLayout.Compute`,
  which ports CoreRT's run-time field layout (TypeLoader `NativeLayoutFieldAlgorithm` over
  `MetadataFieldLayoutAlgorithm`'s auto layout: sequential by size class, 8-byte fields 8-aligned per SPEC 3). Only
  universal code and the runtime ever touch a made layout, so it needs to be self-consistent, not equal to a layout
  the compiler would pick; reflection (`FieldInfo.GetValue`) reads offsets from the same record.

#### 2.2.2 Calling convention of universal methods

- Each parameter of universal kind: an i32 address of a value the caller owns (borrowed: the callee copies what it
  keeps), the convention `VK.Struct` parameters already use.
- A universal return: a hidden first parameter, the address of the caller's slot, which the callee fills with an
  owned value.
- The context: `this`'s exact id for instance methods, `__canon_ctx` otherwise (unchanged).

#### 2.2.3 Adapters (CoreRT's CallingConventionConverter, made at compile time)

wasm cannot make code at run time, so CoreRT's run-time converter thunks become compile-time adapters
(`Lower/UniversalAdapters.cs`), one per (exact signature, universal callee) pair that can meet:

- **dispatch:** a slot `IList<int>.get_Item(int) -> int` whose candidate types include a universal template gets a
  case calling `usg adapter <slot> -> <impl>`: a frame slot for the return, the call, the load. The slot set is what
  `DispatchIndex` already enumerates; a universal template is a candidate of a slot when its universal form can cast
  to the slot's owner.
- **reflection and delegates:** `ReflectionThunk` and `DelegateThunks` gain the same adapter for universal targets
  (arguments arrive boxed or exact; the adapter unboxes into frame slots).
- **constrained calls from universal code:** for each value type with a descriptor and each constrained method a
  universal body uses, an adapter taking the receiver by address and arguments in universal form, calling the exact
  method (or the boxed `object` method, as .NET does when the type does not override it).

The adapter count is bounded by (slots reached × universal templates implementing them); piece B reports it.

### 2.3 Arrays of any element and any rank

- **Made arrays of value types.** `ArrayFor(elem)` for a value type the program makes no array of: a made array type
  whose template is the program's **universal array** (`__UniversalCanon[]`, compiled only when needed). The element
  size and references come from the element's descriptor; the exact id is the word after the elements (as made
  arrays of references have today). Destroy, clone, `Array.Copy`, `GetValue`/`SetValue`, `IList<T>` members and
  covariance checks read the descriptor through the exact id.
- **Md-array layout (ruled 2026-12-05, shift-4-arrays):** `[header 16][lengths 4r][lower bounds 4r][exact id 4]`, data at
  `round8(20 + 8r)`. Every md-array stores its id there (a program one its own id, a made one its made id), so .NET's
  lower bounds work everywhere and a made md-array's id needs no element size. SZ arrays do not change. Byte-identical
  for programs without md-arrays.
- **Made SZ arrays of universal elements:** exact id after the elements as for other made arrays; their element size
  is found through a side table in `DynArrays` (array address -> exact id, an open-addressing table in raw memory under
  the DynTypes lock, the entry removed by the universal array's destroy). Internal only, never observable; only
  universal SZ arrays pay it. (Rejected: an exact `E[]` per value type with a Type object: size grows with every Type
  object, and run-time-made structs still need a universal array.)
- **Made arrays without canonical code (ruled 2026-12-05):** the made-type machinery (DynTypes records, Entry tables,
  `rt.exact_tid` in `Rt.TypeId`) is also on when the flow cannot follow the element of a reached array creator
  (`Array.CreateInstance*`, `MakeArrayType*`): `MadeTypesActive = CanonActive || that fact`. Canonical templates are
  still made only by the OpenDefs rule; the machinery adds no byte to hello or bench. (Ruled 2026-12-05: piece C's
  .NET-behaviour fixes in code hello and bench already reach, array assignability, GetLowerBound/GetLength/Rank
  errors, the exact name in InvalidCast, the Array.Copy bounds check, are accepted ungated: hello +788 B, bench about
  +2.2 KB on piece C's measurement. Known wrong behaviour is not kept to save bytes.)
- **Rank above one.** `Array.CreateInstance(t, a, b)`, `MakeArrayType(2)` and `new T[n, m]` in shared code make an
  md-array record (definition `ArrayDef`, element id, rank) with the program's md-array layout (bounds and lengths
  after the header) and the exact id after the elements. Element access in shared code: `rt.md_addr(arr, i, j, ...,
  elemSize)`, with .NET's `IndexOutOfRangeException`. The template is the program's `__Canon[,...]` of that rank for
  references, the universal md-array for values.

### 2.4 Exact instances share code

Two phases:

1. **Merge at the root of ShareConstants' misses** (piece D). Find, with IL2WASM_SHARE_WHY, why `IntroSort<A..F>`
   survive the existing partition refinement, and fix it at the cause: trace frame names (all members of a generic
   instantiation family report the same .NET frame name modulo type arguments, which .NET's own stack trace prints,
   so the frame must carry the exact name: a name table indexed by the stub, not a body per name), `#fam` indirect
   families, and dispatch and destroy cases of instances of one canonical form (one case per class of identical
   bodies, the type ids as a range or list). Target: p3 removes ≥ 30 KB of its 33.9 KB, the bench unchanged in speed.
2. **Compile once per canonical form** (piece D, after phase 1 lands and is measured). An exact instance whose
   lowered plan would equal its siblings' is not lowered: the compiler lowers the canonical body once, with its type
   constants as dictionary slots (2.1) of the exact instance, and points the instance's dispatch, destroy and direct
   calls at it. Equality is decided by a **plan fingerprint** (the IR with types canonicalized, every plan table, the
   callee classes) computed before lowering, so ownership facts stay per exact instance: two instances share only
   when their reference-count plans are identical. This is what keeps RC correct through shared code without
   coarsening the analysis (a `List<Node>` whose `Node` is acyclic does not share with a `List<Graph>` whose plan has
   group operations). It saves compile time too (shift 1 benefits). When shift 2's inference lands, the fingerprint
   becomes its per-argument summary.

Objects keep their exact type id in the header; nothing changes in object layout for exact instances (no hidden word
in every object, the cost IL-FRONTEND section 4 names).

## 3. Interfaces

```csharp
// Types/IlContext.cs
public static readonly bool UniversalEnabled;               // IL2WASM_NO_UNIVERSAL=1: off (PNSE as today)
public static bool IsUniversalTemplate(TypeDesc t);          // Cell<__UniversalCanon> and partly universal forms
public override bool SupportsUniversalCanon => UniversalEnabled;

// Ir/Kinds.cs (piece B)
public static bool IsUniversal(TypeDesc t);   // a VK.Struct whose type holds __UniversalCanon by value: size from a TypeSize slot

// Lower/Dictionaries.cs (piece A)
enum DictSlotKind : byte { TypeId = 1, TypeSize, FieldOffset, ArrayOf, MdArrayOf, StaticBase, ThreadStaticBase,
                           MethodEntry, MethodContext, ConstrainedMethod, Desc, IsInstTarget }
readonly record struct DictSlot(DictSlotKind Kind, TypeDesc RdType, int Extra); // Extra: field index, rank, method token
sealed class DictionaryLayout { public int SlotFor(DictSlot s); public IReadOnlyList<DictSlot> Slots { get; } }
DictionaryLayout IlCompiler.DictLayoutOf(TypeDesc owner | MethodDesc canonicalMethod);
int FunctionLowering.DictSlotLocal(DictSlot s); // an i32 local loaded from dict at entry

// Boundary/DynDict.cs (piece A, CoreLib)
public static int Of(int exactId);       // dictionary of a type instance
public static int OfMethod(int ctxRec);  // dictionary of a generic method instantiation record
// wasm: rt.dict_of(tid) -> address

// Boundary/DynLayout.cs (piece B, CoreLib)
public static int DescOf(int typeId);                  // UnivDesc address; made on demand for made value types
public static void Copy(int dst, int src, int desc);   // rt.univ_copy
public static void Move(int dst, int src, int desc);
public static void Assign(int dst, int src, int desc);
public static void Release(int addr, int desc);
public static object Box(int src, int desc);
public static void Unbox(object? o, int dst, int desc);

// Boundary/DynArrays.cs (piece C, CoreLib; the array half of DynTypes.cs moves here)
public static int ArrayFor(int elem, int rank);        // rank 0: SZ array
public static int NewMdArray(int arrayId, int[] lengths, int[]? lowerBounds);
public static int MdAddress(int arr, int elemSize, int i0, int i1 /*, ... */);
```

### 3.1 The seam with shift 6 (reach and the round loop's replacement)

Shift 6 replaces the rounds with one optimistic fixed point and owns `Lower/IlCompiler.cs`, the node kinds and
`IInstantiationSource` (docs/design/SHIFT-6.md 3.1, 3.5; lead DECISION 2026-12-05 point 5). Shift 4 implements the
source and never edits shift 6's files. What shift 4 declares through it:

```csharp
// shift 6's interface (3.5), implemented by shift 4 in new Reach/Dataflow/Instantiation.cs (piece A owns the file)
void Dependencies(MethodDesc exactOrCanonical, IFactView facts, IDepSink sink);
//  - canonical/universal method: one Static dependency per dictionary slot target (the exact type's ConstructedNode
//    for AllocateObject, InitNode for StaticBase, MethodNode for MethodEntry, GeneratedNode(Dictionary, owner)),
//    as NativeAOT's GenericLookupResult dependencies;
//  - universal method: GeneratedNode(UnivDescriptor, T) per value type with a Type object (Conditional on the
//    template being constructed) and GeneratedNode(UnivAdapter, (slot, impl)) per marked SlotUseNode the template can
//    implement (Dynamic: asked again when new slots are marked).
```

Asked of shift 6 (in the lead thread, 2026-12-05), three additions:

1. `GenKind` gains `Dictionary`, `UnivDescriptor`, `UnivAdapter`.
2. A trigger for templates: the reflection piece (shift 6 `reflect`, TypeFlow) calls
   `IInstantiationSource.OpenDefinition(TypeDesc? def, IFactView, IDepSink)` and
   `OpenMethodDefinition(MethodDesc? def, IFactView, IDepSink)` when it marks an unfollowed `MakeGenericType` /
   `MakeGenericMethod` (null: the definition itself is unknown). Shift 4 answers with the template ConstructedNodes
   (`__Canon` and `__UniversalCanon`), the rule of IL-FRONTEND section 4, which today sits in `OpenGenerics.cs`.
3. A dispatch-case hook in shift 6's dispatch writer:
   `interface IDispatchCases { IReadOnlyList<(int[] typeIds, WasmFunction fn, bool box)> Cases(MethodDesc slot, IReadOnlyList<(TypeDesc type, MethodDesc impl)> candidates); }`,
   implemented by shift 4 in `Lower/DispatchCases.cs`: it merges candidates whose implementation shares one body
   (piece D) and adds universal templates' adapter cases (piece B). `typeIds` are final ids (the writer's `Final`);
   `box`: the implementation is a value type's, so the writer passes the box's value (`this + ObjectHeader`), as today.
   Default: one case per implementation, as today. Shift 6 reaches it the way it reaches `SetFamilyHook`, by a partial
   method declared in `IlCompiler.cs` (2026-12-06 amendment: shift 6's branch compiles without shift 4's files):
   `partial void DispatchCasesHook(MethodDesc slot, List<(TypeDesc type, MethodDesc impl)> candidates, ref IReadOnlyList<(int[] typeIds, WasmFunction fn, bool box)>? cases);`
   the writer builds `candidates` (the list it groups today, templates' non-generic-method cases included), calls the
   hook, and uses `cases` when it is set, else its own grouping. Shift 4 implements the hook in `DispatchCases.cs` in
   the commit where the branches meet (a partial method's implementation needs its declaration).

**Hooks in files other shifts own.** `Lower/FunctionLowering*.cs` belongs to shift 1's `parallel` piece and
`Ir/Importer.cs` to shift 6's `idioms` piece. Shift 4 adds no importer change (a universal value is recognised in
lowering from its type: a `VK.Struct` whose type contains `__UniversalCanon` by value; `Ir/Kinds.cs` answers that and
belongs to piece B). Lowering reaches shift 4's code through one call per node kind that today goes to
`CanonicalLookups.cs` (`RdTypeOf`, `PrepareRdLookups`): those two entry points keep their names and signatures, and
piece B adds `bool TryLowerUniversal(Node n)` in its own `Lower/UniversalLowering.cs`, called from the one place in
`FunctionLowering.cs` that switches on `n.Op`. That single call line is written by shift 1's `parallel` owner (lead DECISION: a hook
in another shift's file is written by that file's owner); asked in `shift-1`'s thread. Until it lands, B tests through
a local, uncommitted line and never pushes a change to `FunctionLowering.cs`.

Spec-language tags (one registry; new tags are allocated here): 0 type parameter, 1 constant id, 2 instance, 3 SZ
array, 4 unused (reserved), 5 method parameter, **6 md-array `[rank, expression]`** (piece C, ruled 2026-12-05).

Spec blob (`CanonInfo`): gains, per canonical owner, its dictionary layout (slot kind, spec expression, extra), so
`DynDict.Of` builds made instances' dictionaries from the same expressions the compiler used.

## 4. Migration

| Today | Replaced by | Piece |
|---|---|---|
| `DynTypes.Lookup`, `LookupOn`, `LookupGM` evaluated at every shared method entry | `rt.dict_of` + slot loads | A |
| `FunctionLowering.PrepareRdLookups` / `RdTidNow` | `DictSlotLocal` | A |
| the three `"a type over a value-type argument is not supported"` throws | universal made instances | B |
| `OpenGenerics.OpenGenericInstances`: `__Canon` template only | plus the universal template for unconstrained parameters | B |
| `DynTypes.ArrayFor` and the array section | `DynArrays` (any element, any rank) | C |
| `RuntimeType.Mono.cs` 2066 and `Array.CreateInstance`'s NotSupportedException | `DynArrays.ArrayFor(elem, rank)` | C |
| ShareConstants' misses on instance families | sharing at the cause, then compile once | D |
| IL-FRONTEND section 4 "Not supported" list | rewritten by each piece as it lands | all |

Switches: `IL2WASM_NO_UNIVERSAL=1` (B, C universal arrays), `IL2WASM_NO_DICT=1` (A: the old lookups, until D's phase 2
depends on dictionaries, then removed), `IL2WASM_NO_SHARE_INSTANCES=1` (D). A program with no template stays
byte-identical with the switches on and off (hello, bench), except D's merges, which are measured.

## 5. Pieces

| Piece | Thread / branch | Owns (no file in two pieces) | Depends on | Tests |
|---|---|---|---|---|
| **A. dict**: generic dictionaries | `shift-4-dict`, `work/shift-4-dict` | new `Lower/Dictionaries.cs`, new `Boundary/DynDict.cs`, `Lower/CanonicalLookups.cs`, `Lower/CanonicalSpecs.cs`, new `Reach/Dataflow/Instantiation.cs` (the `IInstantiationSource` of 3.1; until shift 6's engine lands, the dependencies stay where the rounds ask for them today) | none | f650–f657: every lookup kind of f177–f189 through dictionaries, made and program instances, per thread; checked mode; a speed check of a shared method called in a loop (old vs new) |
| **B. univ**: universal canonical code | `shift-4-univ`, `work/shift-4-univ` | new `Lower/UniversalLowering.cs`, new `Lower/UniversalAdapters.cs`, new `Boundary/DynLayout.cs`, `Types/IlContext.cs`, `Lower/OpenGenerics.cs`, `Boundary/DynTypes.cs` (Intern, MakeGeneric, the value-type throws), `Lower/ReflectionThunk.cs`, `Lower/DelegateThunks.cs`, `Ir/Kinds.cs`, `Lower/Activation.cs`, `Memory/IntrinsicSignatures.cs`, and in `Lower/MemberRecords.cs` (shared by line with shift 5's checked-build assert) only the template tests of RecordedSignature, RecordedFieldType and OpenOf | A's interfaces (section 3); can start on the descriptor and layout runtime at once | f660–f674: probes p1 (struct, int, Nullable, enum, a struct with references in a cycle group, generic struct over a value), `EqualityComparer<T>.Default.GetType()` and `Comparer<T>` over a made value type, boxing and unboxing errors, statics of universal instances, thread statics, delegates and function pointers to universal methods, `Dictionary<,>` made over `(string, Point)`; c660–c662 (cycles through universal fields), t660–t662 (threads) |
| **C. arrays**: any element, any rank | `shift-4-arrays`, `work/shift-4-arrays` | new `Boundary/DynArrays.cs`, the array section moved out of `Boundary/DynTypes.cs` (B owns the rest of the file; C deletes the moved lines in its first commit, B rebases), `RuntimeType.Mono.cs` array creation, `Runtime/System/Array.Mono.cs`, `Boundary/Arrays.cs`, `Lower/MdArrays.cs`, `Lower/Runtime2.cs`, `Lower/Assemblies.cs`, `Boundary/TypeInfo.cs`, `Runtime/System/Reflection/TypeNameResolver.Mono.cs` (array names in Type.GetType, 2026-12-06: no other owner), and in the shared `Boundary/Runtime.cs` only the type name in `Rt.InvalidCast` (C writes hooks others need there, e.g. B's), new `Lower/CanonicalArrays.cs` | A for the `ArrayOf`/`MdArrayOf` slots; B's `DescOf` for made value types (C uses compile-time descriptors until B lands) | f675–f684: probe p2, `Array.CreateInstance` of struct, rank 2 and 3, lower bounds, `new T[n,m]` in shared code, `Array.Copy`/`Clone`/`GetValue` on made arrays, covariance errors, `IList<T>` on made SZ arrays of values; c675 (a made array of structs holding a cycle) |
| **D. share**: exact instances share code | `shift-4-share`, `work/shift-4-share` | `Wasm/ShareConstants.cs`, `Wasm/WasmModule.cs` (the sharing call site), `Lower/DestroyDepth.cs`, new `Lower/DispatchCases.cs` (the `IDispatchCases` hook of section 3.1, called from shift 6's dispatch writer in `Lower/IlCompiler.cs`, which shift 4 does not edit), new `tools/generic-dups.mjs`; phase 2: new `Lower/InstanceSharing.cs` | none for phase 1; A for phase 2 | f685–f694: p3 and variants print the same; trace frames of shared instances name the exact instance (`Environment.StackTrace`, exception `StackTrace`) as .NET does; size table in this file for p3, bench, hello, the DI tests and the self-build; bench-ab and frames-ab against main |

The design lead keeps 695–699 for integration tests across pieces.

Every piece: full suites (default, `cycles`, `threads`, shipped and checked) against main's result in the same
container; `bench-ab` and `frames-ab` before and after; the determinism check (`tools/determinism.sh`) for D.

## 5.1 Hooks in other shifts' files (tracked for READY TO MERGE)

Shift 4's pieces work with these lines locally; each is written by its file's owner. Shift 4 is ready to merge only
when each listed commit is on main or merged together in `work/integrate`.

| Hook | File (owner) | For | Commit |
|---|---|---|---|
| T[*] name in TypeName | Lower/IlCompiler.cs (shift 6) | C | work/shift-6 6774976 |
| B item 4 (DynLayout.Info, type test, TryUniversalDestroy, TryUniversalRetainFields, FillUnivInfo) and RequestUniversalCases: six partials | Lower/IlCompiler.cs (shift 6) | B, C | work/shift-6 df6be74 (cherry-pick of work/shift-6-needs 4dacf4f61f; byte-identical without shift 4); B's own copies of the six declarations are deleted in the meeting commit (CS0756) |
| B item 1 (RdIndexOf) | Ir/Importer.cs (shift 6, impl-6-idioms) | B | work/shift-6 d36d17e (cherry-pick of work/shift-6-idioms 82292e1; RdIndexOf and CanonicalCallee partials) |
| DispatchCasesHook declaration and call in the dispatch writer (3.1 item 3, amended 2026-12-06) | Lower/IlCompiler.cs (shift 6) | B, D | work/shift-6 26d7e8d (cherry-pick of work/shift-6-needs 8cf51d3535; byte-identical without shift 4); D's implementation goes in the meeting commit |
| SetFamilyHook declaration and calls | Lower/IlCompiler.cs (shift 6) | D | work/shift-6 edb789c6; D's implementation line goes in the meeting commit |
| MdNew partial | Lower/FunctionLowering.cs (shift 1) | C | work/shift-1-parallel b817e3b |
| B item 5 (universal sizes, slots, frame) | Lower/FunctionLowering.cs (shift 1) | B | work/shift-1-parallel c526b932 |
| B item 6 (UniversalLocked; the IsUniversal guard lives in B's implementation) | Lower/FunctionLowering.Threads.cs (shift 3) | B | work/shift-3-counts b0da651 |
| B item 11 (no frame object for universal) | Memory/Plan.cs (shift 2; its owner delegated this one line to B, own commit on work/shift-4-univ) | B | B writes it |
| B item 9 (SizeOfAny 0 for a universal value) | Lower/Runtime2.cs (piece C) | B | work/shift-4-arrays a2bfbe1b |
| B item 8 (template tests in RecordedSignature, RecordedFieldType, OpenOf) | Lower/MemberRecords.cs (shift 4 after shift 5 reflect's MERGED; lead DECISION: disjoint hunks, no merge of work/shift-5) | B | unblocked: shift 5 reflect MERGED (work/shift-5 872db6a); B's own commit on work/shift-4-univ |
| B: UniversalStore partial in StoreStruct (universal stores in cycle-group builds) | Lower/FunctionLowering.cs (shift 1) | B | work/shift-1-parallel 655f6677, on work/shift-1 at 2f50edb (byte-identical without shift 4) |
| B: universal arena clear/visit/is_slot, struct node, leaf targets, cone (c660-c662); design lead recommends partial methods, cone hook only if the ConeOf fix does not cover it | Lower/Groups.cs, Memory/Groups.cs, Memory/StoreKinds.cs, Memory/Solver.cs (shift 2) | B | accepted by design-lead-2 01:47 as partial methods; B writes the hook commit, shift 2 reviews and merges; Solver hook waits for c660 against shift 2's cone fix |
| B: box of __UniversalCanon may be null (sites 1-2: BoxNeverNull, Sccp Opc.Box) | Ir/BoxFolds.cs, Reach/Sccp.cs (shift 6 values) | B | work/shift-6-values 28135659 (inline form) |
| B: same fix, sites 3-4 (IsKnownNonNull; NullFacts' Box case) | Ir/Inline.cs, Lower/NullFacts.cs (no owner in any design; B writes the lines in its own commit) | B | B's commit pending |
| shift 6 prototype 6a32af3 | Reach/Dataflow/* (shift 6) | A | merged into work/shift-4-dict |
| IInstantiationSource declared by shift 6 (same three members, same namespace); shift 4 deletes its own declaration (Instantiation.cs, the interface block only) in the commit that meets work/shift-6, whichever lands second | Reach/Dataflow/Generics.cs (shift 6); Reach/Dataflow/Instantiation.cs (shift 4, A) | A | work/shift-6-reflect f851d26b |

## 6. Risks

- **Universal code is slow** (a descriptor walk per copy, a frame laid out at entry). It runs only for instances that
  exist only at run time; exact code is never replaced by it. B reports a micro-benchmark (Cell<int> universal vs
  exact) so the cost is known.
- **Size of adapters** (2.2.3) grows with slots × universal templates. Mitigation: universal templates are made only
  for definitions the flow names, as `__Canon` templates are; adapters only for slots with a universal candidate.
- **Ownership precision.** Universal and canonical bodies see their type arguments as unknown; that is why exact
  instances are never replaced by universal code and why D's phase 2 shares only on equal plans. A program with no
  template is byte-identical.
- **Frame names** (D): .NET prints the exact instance in traces; merging must keep that (a per-stub name, not a body
  per name). This is the likely reason ShareConstants keeps the families apart today.
- **Shift 6's engine** replaces the rounds while this shift is built. Pieces code against `IInstantiationSource` and
  `IDispatchCases` (3.1); until shift 6 lands, A's source is called from where `CanonicalLookups`/`CanonicalSpecs`
  declare needs today, so no piece waits on shift 6.
- **Overlap with shift 2** (one ownership inference): D's phase-2 fingerprint is a stand-in for shift 2's
  per-argument summary. Overlap with shift 6 (trimming dataflow): which definitions get templates is the flow's
  `OpenDefs`; shift 6 owns making that flow precise, shift 4 consumes it.
- **Overlap with shift 1** (per-assembly caching): dictionaries and descriptors are whole-program data (they depend
  on type ids); per-assembly code must refer to them by slot, never by id constant. A's slot loads are already that.
- **DynTypes.cs is shared by B and C.** Handled by C moving the array section out first (section 5).

## 7. Prototype (design lead, while waiting)

The descriptor runtime (`DynLayout.Copy/Release/Box/Unbox` over `UnivDesc`) and a dictionary built from the existing
spec expressions, behind `IL2WASM_UNIVERSAL_PROTO=1`, to check the interfaces of section 3 before implementers start.

## 8. Decisions (approved 2026-12-05)

1. Universal templates for every unconstrained definition the flow names (as `__Canon` templates), not only when a
   value-type `Type` object exists: recommended, because narrowing would throw where .NET succeeds.
2. D's phase 2 (compile once) only after phase 1 is measured: recommended. The plan fingerprint sits behind one
   function (`InstanceSharing.Fingerprint`) so shift 2's per-argument summary can replace it locally.
3. (lead) `IInstantiationSource` has one implementation, piece A's `Reach/Dataflow/Instantiation.cs`. Piece A's
   **first milestone** is a version declaring exactly what `CanonicalLookups.cs`/`CanonicalSpecs.cs` ask today, pushed
   early so shift 6 can run IL2WASM_DATAFLOW=1 over generic programs.
4. (lead) Shift 6 adds `GenKind` Dictionary/UnivDescriptor/UnivAdapter, `OpenDefinition`/`OpenMethodDefinition` and
   calls `IDispatchCases` from its dispatch writer (SHIFT-6.md section 3).
5. (lead) Piece A must make shared code faster (an interpreted lookup per entry goes): report bench-ab and frames-ab
   gains, not only "no slower".

## 9. Probes

`p1_valuetype_arg.cs`, `p2_arrays.cs`, `p3_share.cs` and `generic-dups.mjs` are in `docs/design/shift-4-probes/`. Build one: `Il2Wasm.IL.Tests framework artifacts/framework p.cs p.wasm`, run: `node host/run.mjs p.wasm`. ShareConstants on p3 today (IL2WASM_SHARE_STATS=1): 105 groups of 679 functions, 602 call a shared body, 644 lend; piece D starts from why the instance families above remain.
